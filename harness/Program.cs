using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Sockets;
using System.Runtime.CompilerServices;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using IngameComputer.Browser;
using Xilium.CefGlue;

namespace IngameComputer.BrowserTest
{
    /// <summary>
    /// CI test of the browser half of the mod, outside the game: downloads CEF exactly like the mod does, starts it with
    /// the real helper, then drives a real off-screen browser: painting, mouse, keyboard, scrolling, popups, sound
    /// capture and a real website. Writes PASS/FAIL lines and a screenshot.
    ///
    /// Usage: BrowserTest &lt;data dir&gt; &lt;helper publish dir&gt; &lt;results dir&gt; [normal|firefox] [safe] [second]
    /// ("second" = the small run a test starts as a second game on the same data folder).
    /// </summary>
    internal static class Program
    {
        private static readonly List<string> lines = new List<string>();
        private static int passed, failed;
        private static readonly BlockingCollection<Action> mainQueue = new BlockingCollection<Action>();
        private static readonly List<string> engineLog = new List<string>();
        private static string results, dataDir, helperDir;
        private static bool startSafe;

        private static bool Logged(string text)
        {
            lock (engineLog) return engineLog.Any(l => l.Contains(text));
        }

        private static int Main(string[] args)
        {
            string data = Path.GetFullPath(args[0]);
            string helperSrc = Path.GetFullPath(args[1]);
            results = Path.GetFullPath(args[2]);
            Directory.CreateDirectory(results);
            dataDir = data;
            helperDir = helperSrc;
            if (args.Length > 3) CefEnvironment.UserAgentMode = args[3] == "normal" || args[3] == "safe" || args[3] == "nosafe" || args[3] == "second" ? "" : args[3];
            startSafe = args.Contains("safe");
            CefEnvironment.SafeMode = startSafe;
            if (args.Contains("second")) return SecondGame(data, helperSrc);
            Add($"INFO platform {CefEnvironment.Rid}, .NET {Environment.Version}, {System.Runtime.InteropServices.RuntimeInformation.OSDescription}");

            // The rules that need no browser (addresses, who may load what) run here too, on both platforms.
            SafetyChecks.Run(Check);
            DownloadCheckTests();
            HelperInstallTests();
            LookupLimitTests();
            SettingsCopyTests();
            PageFileTests();
            ProfileMigrationTests();
            foreach (EnginePackage p in CefEnvironment.PackagesFor(CefEnvironment.Rid))
                Add($"INFO engine package {p.Id} {p.Version}, {p.Size} bytes, SHA-512 {p.Sha512}");
            Add($"INFO engine already unpacked: {CefEnvironment.IsDownloaded(data)}");

            var sw = Stopwatch.StartNew();
            Action<string> say = msg => { Console.WriteLine("[cef] " + msg); lock (engineLog) engineLog.Add(msg); };
            Action<string> unpack = dir => { foreach (var f in Directory.GetFiles(helperSrc)) File.Copy(f, Path.Combine(dir, Path.GetFileName(f)), true); };
            // A first try that fails on the way (here: unpacking the helper), before Chromium itself is touched.
            string helpers = Path.Combine(data, "helper");
            if (Directory.Exists(helpers)) Directory.Delete(helpers, true);
            CefEnvironment.Begin(data, dir => throw new IOException("made to fail by the test"), say);
            while (CefEnvironment.State != EngineState.Failed && CefEnvironment.State != EngineState.Unsupported && sw.Elapsed < TimeSpan.FromMinutes(20)) Thread.Sleep(200);
            Check("a failure while getting the engine's files may be tried again, and says so",
                CefEnvironment.State == EngineState.Failed && CefEnvironment.CanRetry && CefEnvironment.StatusText().StartsWith("Open the computer again"), CefEnvironment.State + ": " + CefEnvironment.StatusText());
            CefEnvironment.Begin(data, unpack, say);
            Check("but not by itself", CefEnvironment.State == EngineState.Failed, CefEnvironment.State.ToString());
            CefEnvironment.Begin(data, unpack, say, again: true);
            // The world in which the download started may be gone by the time it is done: nothing happens until the
            // game's main thread, in whatever world, asks.
            Wait(() => CefEnvironment.State == EngineState.Starting || CefEnvironment.State == EngineState.Failed, 1200);
            Thread.Sleep(1500);
            Check("with its files there the engine waits for the game's main thread", CefEnvironment.State == EngineState.Starting, CefEnvironment.State + ": " + CefEnvironment.Error);

            // Pump our "main thread" until CEF is up (download included).
            while (CefEnvironment.State != EngineState.Ready && CefEnvironment.State != EngineState.Failed && CefEnvironment.State != EngineState.Unsupported
                   && sw.Elapsed < TimeSpan.FromMinutes(20))
            {
                CefEnvironment.StartWhenReady();
                Thread.Sleep(200);
                if (sw.ElapsedMilliseconds % 10000 < 500) Console.WriteLine("  " + CefEnvironment.State + " " + CefEnvironment.StatusText());
            }
            Check("browser engine ready", CefEnvironment.State == EngineState.Ready, CefEnvironment.State + ": " + CefEnvironment.Error);
            Add($"INFO engine ready after {sw.Elapsed.TotalSeconds:0} s (cef dir {CefEnvironment.CefDir})");
            if (CefEnvironment.State != EngineState.Ready) return Finish();
            Add($"INFO Chromium {CefRuntime.ChromeRuntimeVersion} (bindings built for {CefRuntime.ChromeBuildVersion}), profile {CefEnvironment.ProfileDir}");
            Check("the package hash check ran before anything was unpacked (or the engine was already unpacked)",
                Logged("SHA-512 matches") || !Logged("Downloading the browser engine"), "no hash check in the log");
            Check("the start marker is there while the engine is new", CefEnvironment.StartedButNeverRan(data), "no marker");
            CefEnvironment.Begin(data, unpack, say, again: true);
            CefEnvironment.StartWhenReady();
            Check("a running engine is never started again", CefEnvironment.State == EngineState.Ready && !CefEnvironment.CanRetry, CefEnvironment.State.ToString());
            HostProcessStillWorks();
            Diagnostics(data);

            try { RunTests(); }
            catch (Exception e) { Fail("tests", "exception: " + e); }
            Check("the start marker is removed once the engine has run for a while",
                Wait(() => !CefEnvironment.StartedButNeverRan(data), Math.Max(1, 30 - sw.Elapsed.TotalSeconds)), "still there");
            Add($"INFO page processes started in this run: {CefEnvironment.PageProcessLaunches}");

            // Like the game, never shut CEF down (closing it right after the browsers crashes on Linux); just exit.
            int code = Finish();
            Console.Out.Flush();
            Environment.Exit(code);
            return code;
        }

        /// <summary>Can the helper run at all, and what did the package unpack? (written for CI debugging)</summary>
        private static void Diagnostics(string data)
        {
            Add($"INFO helper {CefEnvironment.HelperPath}");
            Add($"INFO resources {CefEnvironment.ResourcesDir}, locales {CefEnvironment.LocalesDir} (en-US.pak {(File.Exists(Path.Combine(CefEnvironment.LocalesDir ?? "", "en-US.pak")) ? "found" : "MISSING")})");
            try
            {
                if (!OperatingSystem.IsWindows()) Add($"INFO helper mode {File.GetUnixFileMode(CefEnvironment.HelperPath)}");
                var psi = new ProcessStartInfo(CefEnvironment.HelperPath) { RedirectStandardError = true, RedirectStandardOutput = true, UseShellExecute = false };
                using var p = Process.Start(psi);
                string err = p.StandardError.ReadToEnd() + p.StandardOutput.ReadToEnd();
                bool ended = p.WaitForExit(20000);
                Add($"INFO helper run without arguments: exit {(ended ? p.ExitCode.ToString() : "never")}, said: {err.Trim().Replace('\n', ' ')}");
                // Also proves the game still hears about its own child processes ending (Linux: SIGCHLD left alone).
                Check("the helper refuses to run by hand, and its exit is noticed", ended && p.ExitCode == 1, ended ? "exit " + p.ExitCode : "no exit seen in 20 s");
            }
            catch (Exception e) { Fail("the helper refuses to run by hand, and its exit is noticed", "could not be started: " + e.Message); }
            var files = new List<string>();
            foreach (var f in Directory.EnumerateFileSystemEntries(data, "*", SearchOption.AllDirectories))
                files.Add(Path.GetRelativePath(data, f) + (File.Exists(f) ? "  " + new FileInfo(f).Length : "/"));
            File.WriteAllLines(Path.Combine(results, $"cef-tree-{CefEnvironment.Rid}.txt"), files);
        }

        private const string TestPage = @"<!doctype html><html><head><title>ready</title><style>
body{margin:0;background:#ff0000;height:3000px;font-family:sans-serif}
#i{position:absolute;left:100px;top:100px;width:300px;height:40px;font-size:24px}
#b{position:absolute;left:100px;top:300px;width:200px;height:80px}
#a{position:absolute;left:500px;top:300px;font-size:30px;background:#fff}
</style></head><body>
<form id=f onsubmit=""document.title='SUBMIT:'+document.getElementById('i').value;return false"">
<input id=i autofocus oninput=""document.title='T:'+this.value""></form>
<button id=b onclick=""document.title='CLICK'"">click</button>
<a id=a href=""https://example.com/?from=popup"" target=""_blank"">new window link</a>
<script>
window.addEventListener('scroll',()=>{document.title='SCROLL:'+Math.round(window.scrollY)});
try{const c=new AudioContext();const o=c.createOscillator();o.frequency.value=440;o.connect(c.destination);o.start();
document.title='ready';}catch(e){document.title='ready-noaudio'}
</script></body></html>";

        private static void RunTests()
        {
            string url = "data:text/html;charset=utf-8," + Uri.EscapeDataString(TestPage);
            using var b = new WebBrowser(url, 1280, 720, 30, captureAudio: true);
            var px = new int[1280 * 720];

            Check("browser created", Wait(() => b.IsCreated, 20), "OnAfterCreated never came");
            Check("test page loaded", Wait(() => b.Title.StartsWith("ready"), 20), $"title '{b.Title}'");
            Check("page painted", Wait(() => b.FramesPainted > 0 && b.TakeFrame(px), 10), $"{b.FramesPainted} frames");
            Wait(() => { b.TakeFrame(px); return px[700 * 1280 + 1200] == unchecked((int)0xFFFF0000); }, 5);
            int sample = px[700 * 1280 + 1200];
            Check("page colours arrive as BGRA (red background = 0xFFFF0000)", sample == unchecked((int)0xFFFF0000), $"0x{sample:X8}");

            // Keyboard: click into the input, type, delete one, press Enter.
            long framesBefore = b.FramesPainted;
            Click(b, 250, 120);
            b.Focus(true);
            KeyMap.Type(b, "abc");
            Check("typing reaches the page", Wait(() => b.Title == "T:abc", 5), $"title '{b.Title}'");
            // The page must also repaint for what was typed (not only change its title).
            Check("page repaints after typing", Wait(() => b.FramesPainted > framesBefore + 2, 5), $"{framesBefore} -> {b.FramesPainted} frames");
            long f0 = b.FramesPainted;
            System.Threading.Thread.Sleep(1500);
            Add($"INFO frames painted in 1.5 s with a blinking text cursor: {b.FramesPainted - f0}");
            Check("Chromium paints at the size we asked for", b.PaintWidth == 1280 && b.PaintHeight == 720, $"{b.PaintWidth}x{b.PaintHeight}, {b.ResizedPaints} resized");
            KeyMap.KeyDown(b, 53, CefEventFlags.None); KeyMap.KeyUp(b, 53, CefEventFlags.None); // backspace
            Check("backspace works", Wait(() => b.Title == "T:ab", 5), $"title '{b.Title}'");
            KeyMap.KeyDown(b, KeyMap.GlEnter, CefEventFlags.None); KeyMap.KeyUp(b, KeyMap.GlEnter, CefEventFlags.None);
            Check("Enter submits a form", Wait(() => b.Title == "SUBMIT:ab", 5), $"title '{b.Title}'");

            // Mouse click on a button.
            Click(b, 200, 340);
            Check("clicking a button works", Wait(() => b.Title == "CLICK", 5), $"title '{b.Title}'");

            // Scroll wheel.
            b.MouseMove(640, 360, CefEventFlags.None);
            b.MouseWheel(640, 360, 0, -300, CefEventFlags.None);
            Check("mouse wheel scrolls the page", Wait(() => b.Title.StartsWith("SCROLL:") && b.Title != "SCROLL:0", 5), $"title '{b.Title}'");

            // Sound: the page plays a tone; it must arrive as PCM instead of going to the speakers.
            Check("page sound is captured", Wait(() => System.Threading.Interlocked.Read(ref b.Audio.TotalFrames) > 4800, 10),
                $"{b.Audio.TotalFrames} frames, streaming={b.Audio.Streaming}");
            int peak = 0;
            Wait(() =>
            {
                short[] chunk;
                while ((chunk = b.Audio.Take()) != null) foreach (short s in chunk) peak = Math.Max(peak, Math.Abs((int)s));
                return peak > 1000;
            }, 5);
            Check("captured sound is not silent", peak > 1000, $"peak {peak}");
            Add($"INFO audio sample rate {b.Audio.SampleRate}");

            // A target=_blank link opens in the same screen. Scroll back first so the link is where we expect.
            // The wheel scroll above may still be gliding: wait until the page rests at the top, then ask where the link is.
            b.ExecuteJavaScript("(function(){var still=0;function f(){if(window.scrollY!==0){window.scrollTo(0,0);still=0}else still++;" +
                "if(still<3){setTimeout(f,100);return}var r=document.getElementById('a').getBoundingClientRect();" +
                "document.title='LINK:'+Math.round(r.left+r.width/2)+','+Math.round(r.top+r.height/2)+','+Math.round(r.width)+','+Math.round(r.height)}f()})()");
            int lx = 560, ly = 318;
            if (Wait(() => b.Title.StartsWith("LINK:"), 8))
            {
                string[] at = b.Title.Substring(5).Split(',');
                if (at.Length == 4 && int.TryParse(at[0], out int ax) && int.TryParse(at[1], out int ay) && ax > 0 && ay > 0 && ax < 1280 && ay < 720) { lx = ax; ly = ay; }
            }
            Add($"INFO the new-window link is at {b.Title} (clicking {lx},{ly})");
            int popupsBefore = b.PopupRequests;
            Click(b, lx, ly);
            bool popped = Wait(() => b.Address.StartsWith("https://example.com/"), 30);
            Check("new-window links open in the same screen", popped,
                $"address '{b.Address}', asked for a new window {b.PopupRequests - popupsBefore} time(s), last refused '{b.LastRefused}', error {b.LastError}");
            if (!popped)
            {
                b.TakeFrame(px);
                SaveBmp(px, 1280, 720, Path.Combine(results, $"screen-popup-{CefEnvironment.Rid}.bmp"));
            }

            // A real website over the internet.
            b.LoadUrl("https://example.com/");
            Check("real website loads (example.com)", Wait(() => b.Title == "Example Domain" && !b.IsLoading, 30), $"title '{b.Title}' error {b.LastError}");
            System.Threading.Thread.Sleep(1500);
            b.TakeFrame(px);
            SaveBmp(px, 1280, 720, Path.Combine(results, $"screen-{CefEnvironment.Rid}.bmp"));
            Check("back button history", Wait(() => b.CanGoBack, 3), "CanGoBack false");

            // What example.com still has from an earlier run of the browser on this data folder. Nothing in a normal
            // test run; the upgrade test plants a cookie and site data with the previous version's engine first.
            b.ExecuteJavaScript("document.title='KEPT:'+(document.cookie.indexOf('igc_upgrade=1')>=0?'cookie kept':'no cookie')+', '+" +
                "(function(){try{return localStorage.getItem('igc_upgrade')?'site data kept':'no site data'}catch(e){return 'site data unreadable'}})()");
            Wait(() => b.Title.StartsWith("KEPT:"), 5);
            Add($"INFO from an earlier run on this data folder, example.com has: {b.Title.Replace("KEPT:", "")}");

            // A public page (here example.com) trying to reach a program on this PC, or a device on the home network,
            // through the browser, the way a hostile page looks for a router or a local service. Chromium asks for a
            // permission first; nobody can answer on a screen in a game, so the browser answers no. Frames are refused by
            // our own rule as well. What counts is what arrives at the local program.
            {
                using var loop = new TinyServer(Encoding.ASCII.GetBytes("ok"), "text/plain");
                LocalProbes(b, loop, "a program on this PC", "lo");
                IPAddress lan = PrivateAddress();
                if (lan == null) Add("INFO this machine has no private network address: the home-network probes were not run");
                else
                {
                    TinyServer net = null;
                    try { net = new TinyServer(Encoding.ASCII.GetBytes("ok"), "text/plain", lan); }
                    catch (Exception e) { Add($"INFO could not listen on {lan}: {e.Message}; the home-network probes were not run"); }
                    if (net != null)
                    {
                        using (net)
                        {
                            bool reachable = false;
                            try
                            {
                                using var http = new System.Net.Http.HttpClient { Timeout = TimeSpan.FromSeconds(5) };
                                http.GetAsync(net.Url + "control").Wait(6000);
                                reachable = net.WasAsked("control");
                            }
                            catch (Exception) { }
                            if (!reachable) Add($"INFO the test server on {lan} can't be reached from this machine itself: the home-network probes were not run");
                            else LocalProbes(b, net, "a device on the home network (" + lan + ")", "net");
                        }
                    }
                }
            }

            // Error page instead of a blank screen.
            b.LoadUrl("https://does-not-exist.invalid/");
            Check("unreachable site shows an error page", Wait(() => b.LastError != null && b.Address.StartsWith("data:"), 20), $"address '{b.Address}' error {b.LastError}");

            ReloadAfterErrorTest(b);
            LongLinkTest(b);
            MuteTest();
            LoginsSavedTest(b);
            try { ScreenPageTests(); }
            catch (Exception e) { Fail("a screen's page rules with the real browser", e.ToString()); }

            // Two screens on the same site, one switched off: the other must keep drawing (in game a page froze
            // after another browser on the same site was closed).
            {
                string page2 = "data:text/html;charset=utf-8," + Uri.EscapeDataString("<html><head><title>p2</title></head><body><input id=i autofocus oninput=\"document.title='T:'+this.value\" style='font-size:30px'></body></html>");
                var a1 = new WebBrowser("https://example.com/", 640, 360, 30, false);
                var a2 = new WebBrowser("https://example.com/", 640, 360, 30, false);
                Wait(() => a1.Title == "Example Domain" && a2.Title == "Example Domain", 30);
                a1.Dispose();
                System.Threading.Thread.Sleep(2000);
                a2.LoadUrl(page2);
                Wait(() => a2.Title == "p2", 10);
                long f = a2.FramesPainted;
                Click(a2, 50, 20);
                a2.Focus(true);
                KeyMap.Type(a2, "xyz");
                Check("a screen keeps drawing after another screen on the same site was closed",
                    Wait(() => a2.Title == "T:xyz" && a2.FramesPainted > f + 2, 10), $"title '{a2.Title}', frames {f} -> {a2.FramesPainted}, renderer restarts {a2.RendererRestarts}");
                a2.Dispose();
            }

            // Heavy JavaScript must not crash the renderer (it did in game on Windows: 1 MiB helper stack).
            {
                int before = b.RendererRestarts;
                string deep = "data:text/html;charset=utf-8," + Uri.EscapeDataString(
                    "<html><head><title>deep</title></head><body><script>function f(n){return n?f(n-1)+1:0}" +
                    "var d=0;try{for(var k=1000;k<2000000;k*=2){f(k);d=k}}catch(e){}document.title='DEEP:'+d</script></body></html>");
                b.LoadUrl(deep);
                bool done = Wait(() => b.Title.StartsWith("DEEP:"), 20);
                Check("deep JavaScript recursion runs without crashing the renderer", done && b.RendererRestarts == before,
                    $"title '{b.Title}', renderer crashes {b.RendererRestarts - before}");
                Add($"INFO deepest recursion reached: {b.Title}");
                b.LoadUrl("https://duckduckgo.com/");
                Wait(() => !b.IsLoading && b.Title.Length > 0, 30);
                System.Threading.Thread.Sleep(3000);
                Check("duckduckgo.com loads without crashing the renderer", b.RendererRestarts == before && b.Title.Length > 0,
                    $"title '{b.Title}', renderer crashes {b.RendererRestarts - before}");
            }

            // User agent: normal Chromium, or Firefox mode (the Google sign-in workaround). Checked on a page Chromium
            // counts as secure (one on this PC), because only those get its identity hints: a data: page never sees them,
            // which is why an earlier version of this test noticed nothing when Chromium dropped the switch for them.
            {
                using var ident = new TinyServer(Encoding.ASCII.GetBytes(IdentityPage), "text/html");
                string Sent(string head) => SentIdentity(head);
                bool Hints(string head) => head.IndexOf("sec-ch-ua", StringComparison.OrdinalIgnoreCase) >= 0;
                string Open(string name) => OpenIdentityPage(b, ident, name);

                if (CefEnvironment.FirefoxMode)
                {
                    // For the record: what goes out when our own header filter is off.
                    WebBrowser.ClientHintsLeftOn = true;
                    string raw = Open("ua-raw");
                    WebBrowser.ClientHintsLeftOn = false;
                    Add($"INFO Firefox mode with our header filter off: the page sees '{raw}'; sent with the page: {Sent(ident.HeadOf("ua-raw"))}; with a picture: {Sent(ident.HeadOf("pic-ua-raw"))}");
                }
                string saw = Open("ua-page");
                string pageHead = ident.HeadOf("ua-page"), pictureHead = ident.HeadOf("pic-ua-page");
                Add($"INFO user agent mode '{CefEnvironment.UserAgentMode}': the page sees '{saw}'");
                Add($"INFO   sent with the page: {Sent(pageHead)}");
                Add($"INFO   sent with a picture on it: {Sent(pictureHead)}");
                bool answered = saw.StartsWith("UA/ua-page:") && pageHead.Length > 0 && pictureHead.Length > 0;
                if (CefEnvironment.FirefoxMode)
                {
                    Check("Firefox mode: the page sees Firefox", answered && saw.Contains("Firefox/") && !saw.Contains("Chrome/"), $"title '{saw}'");
                    Check("Firefox mode: scripts find none of Chromium's identity hints (navigator.userAgentData is gone)", saw.StartsWith("UA/ua-page:no hints "), $"title '{saw}'");
                    Check("Firefox mode: in a worker, where it can't be removed, it doesn't name Chromium", saw.Contains(" WORKER:") && !saw.Contains("Chromium"), $"title '{saw}'");
                    Check("Firefox mode: requests say Firefox", answered && pageHead.Contains("Firefox/") && !pageHead.Contains("Chrome/") && pictureHead.Contains("Firefox/") && !pictureHead.Contains("Chrome/"),
                        $"page: {Sent(pageHead)} | picture: {Sent(pictureHead)}");
                    Check("Firefox mode: requests carry none of Chromium's identity headers (Sec-CH-UA)", answered && !Hints(pageHead) && !Hints(pictureHead),
                        $"page: {Sent(pageHead)} | picture: {Sent(pictureHead)}");
                }
                else
                {
                    Check("normal mode: the page sees Chrome", answered && saw.Contains("Chrome/"), $"title '{saw}'");
                    // If this ever fails, the test page can't see the hints any more and the Firefox-mode checks prove nothing.
                    Check("normal mode: Chromium's identity hints are there for this test page to see",
                        saw.StartsWith("UA/ua-page:hints[") && saw.Contains("Chromium") && Hints(pageHead) && Hints(pictureHead),
                        $"title '{saw}' | page: {Sent(pageHead)} | picture: {Sent(pictureHead)}");
                }
            }

            // Encrypted DNS with an ad-blocking provider (settings window): normal sites load, ad servers don't.
            {
                CefEnvironment.ApplyDns("adguard");
                bool set = Wait(() => (CefEnvironment.DnsStatus ?? "").Contains("adguard"), 10);
                Check("DNS over HTTPS can be switched on (AdGuard)", set, $"status '{CefEnvironment.DnsStatus}'");
                b.LastError = null;
                b.LoadUrl("https://example.com/");
                Check("with AdGuard DNS a normal site still loads", Wait(() => b.Title == "Example Domain" && !b.IsLoading, 30),
                    $"title '{b.Title}' error {b.LastError}");
                b.LastError = null;
                b.LoadUrl("https://pagead2.googlesyndication.com/pagead/js/adsbygoogle.js");
                bool blocked = Wait(() => b.LastError != null, 30);
                Check("with AdGuard DNS an ad server is blocked", blocked, $"address '{b.Address}', error {b.LastError}");
                Add($"INFO ad server with AdGuard DNS: {b.LastError}");
                CefEnvironment.ApplyDns("");
                Wait(() => CefEnvironment.DnsStatus == "normal DNS", 10);
                b.LastError = null;
                b.LoadUrl("https://pagead2.googlesyndication.com/pagead/js/adsbygoogle.js");
                Wait(() => !b.IsLoading && b.LastError == null && b.Address.Contains("googlesyndication"), 30);
                System.Threading.Thread.Sleep(2000);
                Add($"INFO ad server with normal DNS again: address '{b.Address}', error {b.LastError}");
            }

            // Safe mode = V8 without JIT; WebAssembly needs the JIT, so it disappears (a cheap way to see the flag works).
            {
                string jp = "data:text/html;charset=utf-8," + Uri.EscapeDataString(
                    "<html><head><title>j</title></head><body><script>document.title='WASM:'+(typeof WebAssembly)</script></body></html>");
                string Expect(bool safe) => safe ? "WASM:undefined" : "WASM:object";
                b.LoadUrl(jp);
                Wait(() => b.Title.StartsWith("WASM:"), 10);
                if (CefEnvironment.SafeMode)
                    Check("safe mode: JavaScript runs without the JIT (no WebAssembly)", b.Title == "WASM:undefined", $"title '{b.Title}'");
                else
                    Check("normal mode: JIT on (WebAssembly there)", b.Title == "WASM:object", $"title '{b.Title}'");

                // Switching while the engine runs (joining a server after single player, or the Safety window): every
                // page process leaves, the open page comes back in a new one with the new setting.
                bool was = CefEnvironment.SafeMode;
                int crashes = b.RendererRestarts, launches = CefEnvironment.PageProcessLaunches, restarts = b.ModeRestarts;
                var switched = Stopwatch.StartNew();
                CefEnvironment.SetSafeMode(!was);
                bool reloaded = Wait(() => b.Title == Expect(!was), 25);
                Check($"switching safe mode {(was ? "off" : "on")} restarts the open page with the new setting", reloaded,
                    $"title '{b.Title}', page processes started {launches} -> {CefEnvironment.PageProcessLaunches}, this page restarted {b.ModeRestarts - restarts} time(s)");
                Add($"INFO the open page was back with the new setting after {switched.ElapsedMilliseconds} ms (its process was replaced {b.ModeRestarts - restarts} time(s))");
                Check("a restart for safe mode is not counted as a page crash", b.RendererRestarts == crashes, $"{crashes} -> {b.RendererRestarts}");
                using (var fresh = new WebBrowser(jp, 640, 360, 15, captureAudio: false))
                    Check($"a screen opened after the switch runs with safe mode {(was ? "off" : "on")}", Wait(() => fresh.Title == Expect(!was), 20), $"title '{fresh.Title}'");
                CefEnvironment.SetSafeMode(was);
                Check($"switching safe mode back {(was ? "on" : "off")} works too", Wait(() => b.Title == Expect(was), 25), $"title '{b.Title}'");
                using (var fresh = new WebBrowser(jp, 640, 360, 15, captureAudio: false))
                    Check($"a screen opened after switching back runs with safe mode {(was ? "on" : "off")}", Wait(() => fresh.Title == Expect(was), 20), $"title '{fresh.Title}'");
                // Straight after a switch, with no time for anything to settle: several screens at once must all
                // come up with the new setting, and none may show the old one first.
                CefEnvironment.SetSafeMode(!was);
                var quick = new List<WebBrowser>();
                var sawOld = new bool[4];
                for (int i = 0; i < 4; i++) quick.Add(new WebBrowser(jp, 320, 180, 15, captureAudio: false));
                bool allNew = Wait(() =>
                {
                    for (int i = 0; i < quick.Count; i++) if (quick[i].Title == Expect(was)) sawOld[i] = true;
                    return quick.All(q => q.Title == Expect(!was));
                }, 25);
                Check("screens opened in the same moment as a switch all get the new setting", allNew, "titles " + string.Join(", ", quick.Select(q => q.Title)));
                Check("and none of them ran with the old setting first", !sawOld.Any(x => x), string.Join(", ", sawOld));
                foreach (var q in quick) q.Dispose();
                CefEnvironment.SetSafeMode(was);
                Check("the first screen follows every switch", Wait(() => b.Title == Expect(was), 25), $"title '{b.Title}'");
                Check("none of these restarts was counted as a page crash", b.RendererRestarts == crashes, $"{crashes} -> {b.RendererRestarts}");
                Add($"INFO page processes started so far: {CefEnvironment.PageProcessLaunches}");
                System.Threading.Thread.Sleep(5500); // let the "left on purpose" window pass before the next tests
            }

            // Navigation filter (safety): a script or redirect to a refused site is stopped before it loads.
            {
                string blockedTo = null;
                b.NavigationFilter = (url, gesture) => !url.Contains("example.net") && !UrlRules.IsLinkShortener(url);
                b.NavigationBlocked += url => blockedTo = url;
                string np = "data:text/html;charset=utf-8," + Uri.EscapeDataString(
                    "<html><head><title>nav</title></head><body><script>setTimeout(function(){location.href='https://example.net/'},200)</script></body></html>");
                b.LoadUrl(np);
                bool stopped = Wait(() => blockedTo != null, 10);
                Check("a page script going to a refused site is stopped", stopped && blockedTo.Contains("example.net") && !b.Address.Contains("example.net"),
                    $"blocked '{blockedTo}', address '{b.Address}'");
                blockedTo = null;
                b.LoadUrl("https://bit.ly/3example");
                Check("a short link is stopped", Wait(() => blockedTo != null, 10) && blockedTo.Contains("bit.ly"), $"blocked '{blockedTo}', address '{b.Address}'");
                b.NavigationFilter = null;
            }

            // Addresses that aren't web pages never load, whoever asks for them.
            {
                b.LoadUrl("https://example.com/");
                Wait(() => b.Title == "Example Domain" && !b.IsLoading, 30);
                string before = b.Address;
                foreach (string bad in new[] { "file:///etc/passwd", "file:///C:/Windows/win.ini", "chrome://version/", "view-source:https://example.com/", "javascript:document.title='JS'", "steam://run/1" })
                    b.LoadUrl(bad);
                System.Threading.Thread.Sleep(1500);
                Check("addresses that aren't web pages are refused by the browser itself", b.Address == before && b.Title == "Example Domain" && b.LastRefused == "steam://run/1",
                    $"address '{b.Address}', title '{b.Title}', last refused '{b.LastRefused}'");
                // A page asking for one in a new window gets nowhere either.
                b.ExecuteJavaScript("window.open('chrome://version/');window.open('file:///etc/passwd');document.title='OPENED'");
                Wait(() => b.Title == "OPENED", 5);
                System.Threading.Thread.Sleep(1000);
                Check("a page can't open them in a new window either", b.Address == before, $"address '{b.Address}'");
            }

            // The page gate with a real browser, the way a screen uses it: what someone else picked waits or is
            // refused, and a refused address on this PC is never even contacted.
            {
                using var local = new TinyServer(Encoding.ASCII.GetBytes("<html><head><title>local-ok</title></head><body>a program on this PC</body></html>"), "text/html");
                var gate = new PageGate();
                gate.SetTrustedHosts(new[] { "example.com" });
                bool mine = false;
                string blocked = null;
                b.NavigationFilter = (url, gesture) => gate.MayNavigate(url, mine, false, gesture);
                Action<string> onBlocked = url => blocked = url;
                b.NavigationBlocked += onBlocked;

                PageVerdict v = gate.Judge(local.Url, out string page);
                b.LoadUrl(page); // even if a screen did load it against the verdict, the browser's own filter stops it
                bool stopped = Wait(() => blocked != null, 10);
                System.Threading.Thread.Sleep(1000);
                Check("an address on this PC that someone else picked is refused", v == PageVerdict.LocalOnly && stopped && !b.Address.StartsWith(local.Url),
                    $"verdict {v}, blocked '{blocked}', address '{b.Address}'");
                Check("and the program on this PC was never contacted", local.Hits == 0, local.Seen);

                blocked = null;
                gate.NoteOwn(local.Url);
                mine = true;
                v = gate.Judge(local.Url, out page);
                b.LoadUrl(page);
                Check("the same address loads once this player asked for it", v == PageVerdict.Load && Wait(() => b.Title == "local-ok", 15) && local.Requests > 0,
                    $"verdict {v}, title '{b.Title}', blocked '{blocked}', {local.Seen}");

                mine = false;
                blocked = null;
                v = gate.Judge("https://example.org/", out page);
                b.LoadUrl(page);
                Check("a public page someone else picked waits to be allowed", v == PageVerdict.Ask && Wait(() => blocked != null, 10) && !b.Address.Contains("example.org"),
                    $"verdict {v}, blocked '{blocked}', address '{b.Address}'");
                gate.ApproveSite("https://example.org/");
                v = gate.Judge("https://example.org/", out page);
                b.LoadUrl(page);
                Check("and loads after the click that allows it", v == PageVerdict.Load && Wait(() => b.Address.StartsWith("https://example.org/") && !b.IsLoading, 30),
                    $"verdict {v}, address '{b.Address}', error {b.LastError}");

                b.NavigationBlocked -= onBlocked;
                b.NavigationFilter = null;
            }

            // Page zoom (settings): 200 % makes the page see twice the device pixel ratio.
            {
                string zp = "data:text/html;charset=utf-8," + Uri.EscapeDataString(
                    "<html><head><title>z</title></head><body><script>setInterval(function(){document.title='DPR:'+window.devicePixelRatio},100)</script></body></html>");
                b.SetZoom(2.0);
                b.LoadUrl(zp);
                bool zoomed = Wait(() => b.Title == "DPR:2", 10);
                Check("page zoom 200 % reaches the page", zoomed, $"title '{b.Title}'");
                b.SetZoom(1.0);
                Check("page zoom back to 100 %", Wait(() => b.Title == "DPR:1", 10), $"title '{b.Title}'");
            }

            // Several screens at once (MaxActiveScreens).
            using var b2 = new WebBrowser("about:blank", 640, 360, 15, captureAudio: false);
            Check("a second browser runs alongside", Wait(() => b2.IsCreated && b2.FramesPainted > 0, 20), $"{b2.FramesPainted} frames");

            // Two games on one data folder (two clients on one PC): the second gets its own profile, both keep working.
            {
                string said = RunSecondGame(out int code);
                string verdict = said.Split('\n').Select(l => l.Trim()).LastOrDefault(l => l.StartsWith("SECOND-")) ?? "(nothing)";
                Add("INFO second game said: " + verdict);
                Check("a second game on the same data folder starts its own browser", code == 0 && verdict.StartsWith("SECOND-OK"), $"exit {code}: {verdict}");
                Check("the second game uses its own profile folder", verdict.Contains("profile=profile-2"), verdict);
                if (CefEnvironment.FirefoxMode)
                    Check("the other identity (a game in normal mode): Chromium's identity hints are there",
                        verdict.Contains("identity=normal") && verdict.Contains("saw=UA/ua-second:hints[") && verdict.Contains("sec-ch-ua"), verdict);
                else
                    Check("the other identity (a game that says it is Firefox): scripts and requests see Firefox and none of Chromium's hints",
                        verdict.Contains("identity=firefox") && verdict.Contains("saw=UA/ua-second:no hints ") && verdict.Contains("Firefox/")
                        && verdict.Contains("page=[User-Agent:") && verdict.Contains("picture=[User-Agent:")
                        && !verdict.Contains("sec-ch-ua") && !verdict.Contains("Chromium") && !verdict.Contains("Chrome/"), verdict);
                if (code != 0) Add("INFO second game output: " + said.Replace('\n', '|'));
                string again = "data:text/html;charset=utf-8," + Uri.EscapeDataString("<html><head><title>still-here</title></head><body>1</body></html>");
                b.LoadUrl(again);
                Check("the first game's browser carries on afterwards", Wait(() => b.Title == "still-here", 15), $"title '{b.Title}'");
            }

            // YouTube, the site these screens are used for most: in this run's identity (Windows: says it is Firefox,
            // Linux: Chrome) and with safe mode both on and off.
            YouTubeTest(b, px);
        }

        /// <summary>
        /// A page that reports who the browser says it is: to scripts (navigator.userAgent, navigator.userAgentData, the
        /// same inside a worker) and, through the requests for the page and a picture on it, to servers.
        /// </summary>
        private const string IdentityPage = "<html><head><title>ua</title></head><body><script>" +
            "var name=location.pathname.slice(1);var img=new Image();img.src='/pic-'+name;window.keep=img;" +
            "var d=navigator.userAgentData;" +
            "var t='UA/'+name+':'+(d?'hints['+d.brands.map(function(x){return x.brand+' '+x.version}).join(', ')+'] ':'no hints ')+navigator.userAgent;" +
            "document.title=t;" +
            "try{var w=new Worker(URL.createObjectURL(new Blob([\"postMessage(navigator.userAgentData?JSON.stringify(navigator.userAgentData.brands):'none')\"])));" +
            "w.onmessage=function(e){document.title=t+' WORKER:'+e.data}}catch(e){document.title=t+' WORKER:failed '+e}</script></body></html>";

        /// <summary>The identity headers in a request: User-Agent and Chromium's Sec-CH-UA family.</summary>
        private static string SentIdentity(string head) => string.Join("; ", head.Split('\n').Select(l => l.Trim())
            .Where(l => l.StartsWith("sec-ch-ua", StringComparison.OrdinalIgnoreCase) || l.StartsWith("user-agent", StringComparison.OrdinalIgnoreCase)));

        private static string OpenIdentityPage(WebBrowser b, TinyServer ident, string name)
        {
            b.LoadUrl(ident.Url + name);
            Wait(() => b.Title.StartsWith("UA/" + name + ":") && b.Title.Contains(" WORKER:"), 15);
            Wait(() => ident.WasAsked("pic-" + name), 5);
            return b.Title;
        }

        private const string YouTubeReport = @"(function(){
var v=document.querySelector('video');
var e=document.querySelector('.ytp-error,yt-playability-error-supported-renderers');
var parts=[location.hostname+location.pathname];
parts.push(v?('video t='+v.currentTime.toFixed(1)+' paused='+v.paused+' ready='+v.readyState+' size='+v.videoWidth+'x'+v.videoHeight+' err='+(v.error?v.error.code:'none')):'no video element');
var msg=e?(e.innerText||'').replace(/\s+/g,' ').trim().slice(0,140):'';
parts.push(msg?('player says: '+msg):'no player message');
if(!v){parts.push('page says: '+(document.body?(document.body.innerText||'').replace(/\s+/g,' ').trim().slice(0,160):'(no body)'));}
parts.push(document.querySelector('.ad-showing')?'ad showing':'no ad');
var m=navigator.userAgent.match(/(Firefox|Chrome)\/[0-9.]+/);
parts.push('ua='+(m?m[0]:'?')+' hints='+(navigator.userAgentData?'yes':'no'));
document.title='TAG'+parts.join(' | ');
})()";

        /// <summary>Open a short, always-available YouTube video and see whether it really plays (time moves on, sound arrives).</summary>
        private static void YouTubeTest(WebBrowser b, int[] px)
        {
            const string video = "https://www.youtube.com/watch?v=jNQXAC9IVRw";
            string identity = CefEnvironment.FirefoxMode ? "says it is Firefox" : "Chrome identity";
            bool startSafe = CefEnvironment.SafeMode;
            foreach (bool safe in new[] { startSafe, !startSafe })
            {
                string mode = identity + (safe ? ", safe mode" : ", safe mode off");
                try
                {
                    if (CefEnvironment.SafeMode != safe)
                    {
                        CefEnvironment.SetSafeMode(safe);
                        System.Threading.Thread.Sleep(5500); // past the window in which a page process ending is not counted as a crash
                    }
                    b.LoadUrl("about:blank");
                    Wait(() => b.Address == "about:blank", 8);
                    int crashes = b.RendererRestarts;
                    long sound = Interlocked.Read(ref b.Audio.TotalFrames);
                    b.LastError = null;
                    var took = Stopwatch.StartNew();
                    b.LoadUrl(video);
                    bool opened = Wait(() => b.Address.Contains("youtube.com/") && !b.IsLoading, 60);
                    Check($"YouTube opens ({mode})", opened && b.LastError == null, $"address '{b.Address}', error {b.LastError}, loading {b.IsLoading}");
                    Add($"INFO YouTube ({mode}): page loaded after {took.ElapsedMilliseconds} ms, address '{b.Address}'");

                    string report = "(the page never answered)";
                    double previous = -1;
                    bool playing = false;
                    for (int i = 0; i < 12 && !playing; i++)
                    {
                        System.Threading.Thread.Sleep(4000);
                        string tag = "YT" + i + ":";
                        b.ExecuteJavaScript(YouTubeReport.Replace("TAG", tag));
                        if (!Wait(() => b.Title.StartsWith(tag), 4)) continue;
                        report = b.Title.Substring(tag.Length);
                        if (report.Contains("player says:")) break; // YouTube won't play here (see below): no point waiting
                        var m = System.Text.RegularExpressions.Regex.Match(report, @"video t=([0-9.]+) paused=(true|false)");
                        if (!m.Success) continue;
                        double t = double.Parse(m.Groups[1].Value, System.Globalization.CultureInfo.InvariantCulture);
                        if (previous >= 0 && t > previous + 1) playing = true;
                        previous = t;
                    }
                    double seconds = (Interlocked.Read(ref b.Audio.TotalFrames) - sound) / (double)Math.Max(1, b.Audio.SampleRate);
                    Add($"INFO YouTube ({mode}): {report}");
                    Add($"INFO YouTube ({mode}): {seconds:0.0} s of sound captured, page process crashes {b.RendererRestarts - crashes}, address now '{b.Address}'");
                    b.TakeFrame(px);
                    SaveBmp(px, 1280, 720, Path.Combine(results, $"screen-youtube-{CefEnvironment.Rid}-{(safe ? "safe" : "normal")}.bmp"));
                    // YouTube asks machines in data centres (like the ones these tests run on) to sign in before it plays
                    // anything, whatever the browser. So playing is reported, not required; opening and not crashing is.
                    Add($"INFO YouTube ({mode}): {(playing ? "the video PLAYS" : report.Contains("player says:") ? "YouTube refused to play for this machine" : "the video did not start playing")}");
                    Check($"no page process crashed on YouTube ({mode})", b.RendererRestarts == crashes, $"{b.RendererRestarts - crashes} crash(es)");
                }
                catch (Exception e) { Fail($"YouTube test ({mode})", e.ToString()); }
            }
            if (CefEnvironment.SafeMode != startSafe) CefEnvironment.SetSafeMode(startSafe);
            b.LoadUrl("about:blank");
        }

        /// <summary>Reload on our "could not be opened" page tries the page that failed.</summary>
        private static void ReloadAfterErrorTest(WebBrowser b)
        {
            int port;
            using (var gone = new TinyServer(new byte[0], "text/html")) port = gone.Port;
            string url = $"http://127.0.0.1:{port}/";
            b.LastError = null;
            b.LoadUrl(url);
            bool failed = Wait(() => b.LastError != null && b.Address.StartsWith("data:"), 20);
            using var back = new TinyServer(Encoding.ASCII.GetBytes("<html><head><title>back-again</title></head><body>x</body></html>"), "text/html", null, port);
            b.Reload();
            Check("reload on an error page opens the page that failed", failed && Wait(() => b.Title == "back-again" && b.Address == url, 15), $"failed {failed}, address '{b.Address}', title '{b.Title}', {back.Seen}");
            int Opened() => back.Asked.Count(a => a.StartsWith("GET / "));
            int before = Opened();
            b.Reload();
            Check("and after that it reloads that page as usual", Wait(() => Opened() > before, 10) && b.Address == url, back.Seen);
        }

        /// <summary>A page can send the browser to an address far over the length that can be shared.</summary>
        private static void LongLinkTest(WebBrowser b)
        {
            using var site = new TinyServer(Encoding.ASCII.GetBytes("<html><head><title>long-ok</title></head><body>x</body></html>"), "text/html");
            b.LoadUrl("about:blank");
            Wait(() => b.Address == "about:blank", 8);
            b.ExecuteJavaScript("location.href='" + site.Url + "login?x='+'a'.repeat(6000)");
            Check("a page may forward to a very long address", Wait(() => b.Title == "long-ok" && b.Address.Length > 6000, 15), $"title '{b.Title}', address length {b.Address.Length}, last refused length {b.LastRefused?.Length}");
        }

        /// <summary>Muting counts, also when it is said before the browser exists (a computer at volume 0).</summary>
        private static void MuteTest()
        {
            using var quiet = new WebBrowser("about:blank", 320, 200, 10, captureAudio: false);
            quiet.SetMuted(true);
            bool early = !quiet.IsCreated;
            Wait(() => quiet.IsCreated, 20);
            Thread.Sleep(500);
            string Muted()
            {
                string said = null;
                quiet.AskMuted(m => said = m.ToString());
                Wait(() => said != null, 5);
                return said ?? "no answer";
            }
            string first = Muted();
            using var site = new TinyServer(Encoding.ASCII.GetBytes("<html><head><title>quiet-page</title></head><body>x</body></html>"), "text/html");
            quiet.LoadUrl(site.Url);
            bool there = Wait(() => quiet.Title == "quiet-page" && !quiet.IsLoading, 15);
            Thread.Sleep(300);
            string next = Muted();
            quiet.SetMuted(false);
            Thread.Sleep(300);
            string then = Muted();
            Check("a browser muted while it is being created starts muted", first == "True", $"{first} (muted before it existed: {early})");
            Check("it stays muted on the next page, and can be heard again", there && next == "True" && then == "False", $"page loaded {there}, muted there {next}, then {then}");
        }

        /// <summary>Cookies are on disk a few seconds after a page loads, not only after Chromium's 30.</summary>
        private static void LoginsSavedTest(WebBrowser b)
        {
            b.LoadUrl("https://example.com/");
            Wait(() => b.Title == "Example Domain" && !b.IsLoading, 30);
            string name = "igc_saved_" + Environment.ProcessId;
            b.ExecuteJavaScript($"document.cookie='{name}=1; max-age=86400; path=/; Secure; SameSite=Lax';document.title='COOKIE'");
            Wait(() => b.Title == "COOKIE", 5);
            int before = CefEnvironment.LoginSaves;
            var sw = Stopwatch.StartNew();
            b.Reload();
            bool saved = Wait(() => CefEnvironment.LoginSaves > before, 15);
            bool? onDisk = null;
            foreach (string where in Directory.EnumerateFiles(CefEnvironment.ProfileDir, "Cookies*", SearchOption.AllDirectories))
                try
                {
                    using var f = new FileStream(where, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
                    var bytes = new byte[f.Length];
                    f.ReadExactly(bytes);
                    onDisk = onDisk == true || Encoding.Latin1.GetString(bytes).Contains(name);
                }
                catch (Exception e) { Add($"INFO {Path.GetFileName(where)} can't be looked into while the browser runs: {e.GetType().Name}"); }
            Check("a login is written to disk within seconds of a page load", saved && onDisk != false, $"saved {saved} after {sw.ElapsedMilliseconds} ms, the test cookie is in the file: {onDisk?.ToString() ?? "unknown"}");
        }

        /// <summary>
        /// A screen's page rules (<see cref="ScreenPage"/>) with the real browser, wired up as the game does it: the
        /// question's own paint signal, held requests, redirects, and pages that move by themselves.
        /// </summary>
        private static void ScreenPageTests()
        {
            var realLookup = HostCheck.Resolver;
            int usualLimit = HostCheck.LimitMs;
            var gate = new PageGate();
            gate.SetTrustedHosts(new[] { "127.0.0.1" });
            var shared = new List<string>();
            var refused = new List<string>();
            var page = new ScreenPage(gate, () => "Bob", u => shared.Add(u), s => { });
            using var b = new WebBrowser(page.Start("about:blank"), 640, 360, 30, false, page.MayNavigate, page.NeedsHostCheck);
            page.Browser = b;
            b.NavigationBlocked += url => mainQueue.Add(() => page.Blocked(url));
            b.HostRefused += (url, why) => mainQueue.Add(() => { refused.Add(why + " " + url); page.NotOpened(url, why); });
            b.AddressChanged += url => mainQueue.Add(() => { if (page.Driving) page.Moved(url); });
            var frame = Stopwatch.StartNew();
            bool Until(Func<bool> cond, double seconds) => Wait(() =>
            {
                float ms = (float)frame.Elapsed.TotalMilliseconds;
                frame.Restart();
                page.Drawn(ms);
                page.Tick();
                return cond();
            }, seconds);
            string Now() => $"address '{(b.Address.Length > 80 ? b.Address.Substring(0, 80) + "..." : b.Address)}', title '{b.Title}', screen title '{page.Title}', waiting for '{page.PendingUrl}', not opened: {string.Join(" | ", refused)}";
            Wait(() => b.IsCreated && !b.IsLoading, 20);
            try
            {
                // Someone else's page: a question that takes no click before it was there to be read.
                page.ServerSays("https://example.org/");
                page.Click(true);
                Check("a click at the moment someone changes the page allows nothing", page.PendingUrl == "https://example.org/" && gate.Judge("https://example.org/", out _) == PageVerdict.Ask, Now());
                var sw = Stopwatch.StartNew();
                bool loaded = Until(() => { page.Click(true); return page.PendingUrl == null; }, 20);
                Check("the question can be answered once it has been on the screen for a second", loaded && sw.ElapsedMilliseconds >= NoticePage.ReadMs, $"after {sw.ElapsedMilliseconds} ms; {Now()}");
                Check("then the page loads, its name looked up by Chromium itself", Until(() => b.Address.StartsWith("https://example.org/") && !b.IsLoading, 30), Now());

                // Names that lead to this PC. The answers are made up, the held request is real.
                using var local = new TinyServer(Encoding.ASCII.GetBytes("<html><head><title>local-ok</title></head><body>a program on this PC</body></html>"), "text/html");
                gate.AskBeforeOthersPages = false;
                HostCheck.Resolver = (site, answer) => answer(true, site.Contains("example.org") ? new[] { "93.184.216.34" } : new[] { "127.0.0.1" });
                page.ServerSays($"http://looks-public.example:{local.Port}/");
                Check("a public name that leads to this PC is not opened", Until(() => page.Title.Contains("leads to your own network") && b.Address.StartsWith("data:"), 15) && page.PendingUrl == null, Now());
                using (var hop = new TinyServer(new byte[0], "text/html") { RedirectTo = $"http://looks-public.example:{local.Port}/hop" })
                {
                    refused.Clear();
                    page.ServerSays(hop.Url);
                    Check("nor when a page redirects to it", Until(() => refused.Count > 0 && refused[0].EndsWith("/hop"), 15) && hop.Requests > 0, Now());
                }
                HostCheck.Resolver = (site, answer) => { };
                HostCheck.LimitMs = 1000;
                page.ServerSays("https://example.org/never");
                Check("a name nobody can look up in time is not opened by itself", Until(() => page.Title.Contains("could not be checked") && b.Address.StartsWith("data:"), 15) && page.PendingUrl != null, Now());
                HostCheck.LimitMs = usualLimit;
                HostCheck.Resolver = (site, answer) => System.Threading.Tasks.Task.Delay(700).ContinueWith(_ => answer(true, new[] { "93.184.216.34" }));
                page.ServerSays("https://example.org/");
                Check("a slow answer only delays the page", Until(() => b.Address.StartsWith("https://example.org/") && !b.IsLoading, 30), Now());
                HostCheck.Resolver = realLookup;
                refused.Clear();
                page.ServerSays($"http://127.0.0.1.nip.io:{local.Port}/");
                Until(() => refused.Count > 0 || b.Title == "local-ok", 15);
                Add($"INFO a real name for 127.0.0.1 (nip.io): {Now()}");
                Check("nothing was ever asked of the program on this PC", local.Requests == 0, local.Seen);

                // A page someone else chose that moves by itself while this player has the window open.
                gate.AskBeforeOthersPages = true;
                page.Drive(600000);
                using var jumps = new TinyServer(Encoding.ASCII.GetBytes("<html><head><title>jumps</title></head><body><script>setTimeout(function(){location.href='https://example.net/'},500)</script></body></html>"), "text/html");
                page.ServerSays(jumps.Url);
                Check("a page in use that jumps to an unknown site by itself asks first", Until(() => page.PendingUrl != null && page.PendingUrl.StartsWith("https://example.net/") && b.Address.StartsWith("data:"), 15), Now());
                using var signIn = new TinyServer(Encoding.ASCII.GetBytes("<html><head><title>sign-in</title></head><body style='margin:0'><button style='width:100vw;height:100vh' onclick=\"document.title='WAIT';setTimeout(function(){location.href='https://example.net/'},6500)\">x</button></body></html>"), "text/html");
                page.ServerSays(signIn.Url);
                Until(() => b.Title == "sign-in" && !b.IsLoading, 15);
                Thread.Sleep(500);
                Click(b, 300, 180);
                bool clicked = Until(() => b.Title == "WAIT", 5);
                Check("a sign-in page may still forward some seconds after a real click", clicked && Until(() => b.Address.StartsWith("https://example.net/"), 25), $"clicked {clicked}; {Now()}");
                Check("the server hears where it went", Until(() => shared.Any(u => u.StartsWith("https://example.net/")), 5), string.Join(" ", shared));
                page.Refused(shared.Last());
                Check("and if it refuses that, the screen goes back", Until(() => b.Address == signIn.Url, 15), Now());
            }
            finally { HostCheck.Resolver = realLookup; HostCheck.LimitMs = usualLimit; }
        }

        /// <summary>The page in <paramref name="b"/> (a public one) asks for things on <paramref name="local"/> in four ways.</summary>
        private static string LocalProbe(WebBrowser b, TinyServer local, string tag)
        {
            string url = local.Url + tag;
            b.ExecuteJavaScript(
                "(function(){var r={},n=0;function d(k,v){if(r[k])return;r[k]=v;if(++n==3)document.title='PROBE-" + tag + ":'+JSON.stringify(r)}" +
                "fetch('" + url + "-fetch',{mode:'no-cors'}).then(function(){d('fetch','answered')},function(){d('fetch','refused')});" +
                "var i=new Image();i.onload=function(){d('img','answered')};i.onerror=function(){d('img','error')};i.src='" + url + "-img';" +
                "try{var w=new WebSocket('ws://" + local.Authority + "/" + tag + "-ws');w.onopen=function(){d('ws','answered')};w.onerror=function(){d('ws','error')}}catch(e){d('ws','refused')}" +
                "var f=document.createElement('iframe');f.src='" + url + "-frame';document.body.appendChild(f);" +
                "setTimeout(function(){d('fetch','no answer');d('img','no answer');d('ws','no answer')},6000)})()");
            Wait(() => b.Title.StartsWith("PROBE-" + tag + ":"), 10);
            System.Threading.Thread.Sleep(1500); // a frame has nothing to report back: give it time to load, if it can
            return b.Title;
        }

        private static void LocalProbes(WebBrowser b, TinyServer local, string what, string tag)
        {
            // First without our own rule for frames, for the record: what does Chromium do by itself?
            int refusedBefore = b.PermissionsRefused;
            WebBrowser.FrameRuleOff = true;
            string saw = LocalProbe(b, local, tag + "0");
            WebBrowser.FrameRuleOff = false;
            Add($"INFO a public page asking for {what}, Chromium's own checks only: the page saw '{saw}'; arrived there: {local.Seen}; " +
                $"permissions refused {b.PermissionsRefused - refusedBefore} (last: {b.LastPermission}); " +
                $"a frame {(local.WasAsked(tag + "0-frame") ? "REACHED it" : "did not reach it")}");
            int framesBefore = b.LocalFramesRefused;
            saw = LocalProbe(b, local, tag + "1");
            Check($"a public page can't fetch from {what}", !local.WasAsked(tag + "0-fetch") && !local.WasAsked(tag + "1-fetch"), local.Seen);
            Check($"nor load a picture from {what}", !local.WasAsked(tag + "0-img") && !local.WasAsked(tag + "1-img"), local.Seen);
            Check($"nor open a WebSocket to {what}", !local.WasAsked(tag + "0-ws") && !local.WasAsked(tag + "1-ws"), local.Seen);
            Check($"nor show {what} in a frame", !local.WasAsked(tag + "1-frame") && b.LocalFramesRefused > framesBefore,
                $"{local.Seen}; frames refused by our rule: {b.LocalFramesRefused - framesBefore}; the page saw '{saw}'");
        }

        /// <summary>An address of this machine in a home/office network range (10.x, 172.16-31.x, 192.168.x), if it has one.</summary>
        private static IPAddress PrivateAddress()
        {
            try
            {
                foreach (var ni in System.Net.NetworkInformation.NetworkInterface.GetAllNetworkInterfaces())
                {
                    if (ni.OperationalStatus != System.Net.NetworkInformation.OperationalStatus.Up) continue;
                    foreach (var ua in ni.GetIPProperties().UnicastAddresses)
                    {
                        IPAddress ip = ua.Address;
                        if (ip.AddressFamily != AddressFamily.InterNetwork || IPAddress.IsLoopback(ip)) continue;
                        byte[] a = ip.GetAddressBytes();
                        if (a[0] == 10 || (a[0] == 172 && (a[1] & 0xf0) == 16) || (a[0] == 192 && a[1] == 168)) return ip;
                    }
                }
            }
            catch (Exception) { }
            return null;
        }

        private static void Click(WebBrowser b, int x, int y)
        {
            b.MouseMove(x, y, CefEventFlags.None);
            b.MouseButton(x, y, CefMouseButtonType.Left, false, 1, CefEventFlags.None);
            b.MouseButton(x, y, CefMouseButtonType.Left, true, 1, CefEventFlags.None);
        }

        private static bool Wait(Func<bool> cond, double seconds)
        {
            var sw = Stopwatch.StartNew();
            while (sw.Elapsed.TotalSeconds < seconds)
            {
                if (cond()) return true;
                while (mainQueue.TryTake(out var a)) a();
                System.Threading.Thread.Sleep(50);
            }
            return cond();
        }

        private static void SaveBmp(int[] px, int w, int h, string path)
        {
            using var f = new BinaryWriter(File.Create(path));
            int size = 54 + w * h * 4;
            f.Write((byte)'B'); f.Write((byte)'M'); f.Write(size); f.Write(0); f.Write(54);
            f.Write(40); f.Write(w); f.Write(-h); f.Write((short)1); f.Write((short)32); f.Write(0); f.Write(w * h * 4);
            f.Write(2835); f.Write(2835); f.Write(0); f.Write(0);
            foreach (int p in px) f.Write(p);
            Add("INFO screenshot " + Path.GetFileName(path));
        }

        private static void Check(string name, bool ok, string detail)
        {
            if (ok) { passed++; Add("PASS " + name); }
            else Fail(name, detail);
        }

        // ------------------------------------------------------------------ checks around the engine

        [MethodImpl(MethodImplOptions.NoInlining)]
        private static int Length(string s) => s.Length;

        /// <summary>
        /// Chromium now lives in the game's own process. It must not take over what the .NET runtime needs there: on
        /// Linux a null reference is a SIGSEGV that .NET turns into an exception, unless someone replaced its handler.
        /// </summary>
        private static void HostProcessStillWorks()
        {
            Add("INFO checking that a null reference is still an exception (if this is the last line, the process died of it)");
            bool caught = false;
            try { Length(null); }
            catch (NullReferenceException) { caught = true; }
            Check("a null reference in the game is still a catchable error after the engine starts", caught, "no exception");
        }

        /// <summary>The download check itself: right file accepted, wrong hash or size refused and nothing left on disk.</summary>
        /// <summary>A profile left by the old engine (mod before 1.3.4) is taken over, not left behind (CefEnvironment.MigrateOldProfile).</summary>
        private static void ProfileMigrationTests()
        {
            string dir = Path.Combine(results, "profile-test");
            try
            {
                if (Directory.Exists(dir)) Directory.Delete(dir, true);
                Directory.CreateDirectory(Path.Combine(dir, "default", "Local Storage"));
                File.WriteAllText(Path.Combine(dir, "default", "Visited Links"), "v");
                File.WriteAllText(Path.Combine(dir, "LocalPrefs.json"), "{}");
                CefEnvironment.MigrateOldProfile(dir);
                Check("old profile: what sites saved is in the folder the new engine uses",
                    File.Exists(Path.Combine(dir, "Default", "Visited Links")) && Directory.Exists(Path.Combine(dir, "Default", "Local Storage")) && Directory.GetDirectories(dir).Length == 1,
                    string.Join(", ", Directory.GetDirectories(dir).Select(Path.GetFileName)));
                CefEnvironment.MigrateOldProfile(dir);
                Check("old profile: nothing is done a second time, and nothing else in the folder is touched",
                    File.Exists(Path.Combine(dir, "Default", "Visited Links")) && Directory.GetDirectories(dir).Length == 1
                    && Directory.GetFiles(dir).Length == 1 && File.ReadAllText(Path.Combine(dir, "LocalPrefs.json")) == "{}",
                    string.Join(", ", Directory.GetFileSystemEntries(dir).Select(Path.GetFileName)));

                Directory.Delete(dir, true);
                Directory.CreateDirectory(dir);
                CefEnvironment.MigrateOldProfile(dir);
                Check("a new profile is left alone", Directory.GetFileSystemEntries(dir).Length == 0,
                    string.Join(", ", Directory.GetFileSystemEntries(dir).Select(Path.GetFileName)));
            }
            catch (Exception e) { Fail("old profile take-over", e.ToString()); }
            finally { try { Directory.Delete(dir, true); } catch (Exception) { } }
        }

        /// <summary>The file page processes watch to know when to restart (see CefEnvironment.SetSafeMode).</summary>
        private static void PageFileTests()
        {
            string file = Path.Combine(results, "page-file-test.txt");
            try
            {
                Check("the restart number for page processes is written and read back",
                    CefFlags.WritePageGeneration(file, 7) && CefFlags.ReadPageGeneration(file) == 7 &&
                    CefFlags.WritePageGeneration(file, 123456) && CefFlags.ReadPageGeneration(file) == 123456, File.ReadAllText(file));
                // A page process holds the file open while the game writes the next number.
                using (var reader = new FileStream(file, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete))
                    Check("writing the number works while a page process is reading it", CefFlags.WritePageGeneration(file, 8) && CefFlags.ReadPageGeneration(file) == 8, "");
                File.WriteAllText(file, "12");
                bool shortFile = CefFlags.ReadPageGeneration(file) == 0;
                File.WriteAllText(file, "00000000x1\n");
                bool garbage = CefFlags.ReadPageGeneration(file) == 0;
                File.Delete(file);
                Check("a missing, cut-off or damaged number is never a reason to stop a page", shortFile && garbage && CefFlags.ReadPageGeneration(file) == 0,
                    $"short {shortFile}, garbage {garbage}");
            }
            catch (Exception e) { Fail("the restart number for page processes", e.Message); }
            finally { try { File.Delete(file); } catch (Exception) { } }
        }

        private static void DownloadCheckTests()
        {
            var body = new byte[300000];
            new Random(7).NextBytes(body);
            string sha = Convert.ToBase64String(SHA512.HashData(body));
            using var server = new TinyServer(body, "application/octet-stream");
            string tmp = Path.Combine(results, "download-test.bin");
            string Try(EnginePackage p)
            {
                try { CefEnvironment.Download(server.Url, tmp, p); return null; }
                catch (Exception e) { return e.GetType().Name + ": " + e.Message; }
            }
            string ok = Try(new EnginePackage("test.package", "1.0", body.Length, sha));
            Check("a download with the pinned size and hash is accepted", ok == null && File.Exists(tmp) && new FileInfo(tmp).Length == body.Length, ok ?? "file missing");
            try { File.Delete(tmp); } catch (Exception) { }
            string badHash = Try(new EnginePackage("test.package", "1.0", body.Length, Convert.ToBase64String(SHA512.HashData(new byte[] { 1 }))));
            Check("a download with a different hash is refused, and nothing is left on disk", badHash != null && badHash.Contains("not the file") && !File.Exists(tmp), badHash ?? "accepted");
            string badSize = Try(new EnginePackage("test.package", "1.0", body.Length - 1, sha));
            Check("a download with a different size is refused, and nothing is left on disk", badSize != null && !File.Exists(tmp), badSize ?? "accepted");
            try { File.Delete(tmp); } catch (Exception) { }

            // The server stops sending in the middle: it ends with an error instead of waiting for ever.
            using var stalling = new TinyServer(body, "application/octet-stream") { StopAfter = 1000 };
            int usual = CefEnvironment.StallMs;
            CefEnvironment.StallMs = 2000;
            var took = Stopwatch.StartNew();
            string stalled = null;
            var t = System.Threading.Tasks.Task.Run(() =>
            {
                try { CefEnvironment.Download(stalling.Url, tmp, new EnginePackage("test.package", "1.0", body.Length, sha)); }
                catch (Exception e) { stalled = e.GetType().Name + ": " + e.Message; }
            });
            bool ended = t.Wait(20000);
            CefEnvironment.StallMs = usual;
            Check("a download that stops half-way fails after a while, and nothing is left on disk", ended && stalled != null && stalled.Contains("nothing arrived") && took.ElapsedMilliseconds >= 1900 && !File.Exists(tmp),
                $"{(ended ? "ended" : "still waiting")} after {took.ElapsedMilliseconds} ms: {stalled ?? "no error"}");
        }

        /// <summary>The browser helper is unpacked whole or not at all, and again if part of it goes missing.</summary>
        private static void HelperInstallTests()
        {
            string root = Path.Combine(results, "helper-test"), dir = Path.Combine(root, "1.0-abc");
            try
            {
                if (Directory.Exists(root)) Directory.Delete(root, true);
                string[] names = { CefEnvironment.HelperFileName, "IngameComputer.CefHelper.dll", "IngameComputer.CefHelper.runtimeconfig.json" };
                int unpacked = 0;
                void Unpack(string to) { unpacked++; foreach (string n in names) File.WriteAllText(Path.Combine(to, n), "content of " + n); }
                bool Whole() => names.All(n => File.Exists(Path.Combine(dir, n)) && File.ReadAllText(Path.Combine(dir, n)) == "content of " + n);

                bool threw = false;
                try { CefEnvironment.InstallHelper(dir, to => { File.WriteAllText(Path.Combine(to, names[0]), "x"); throw new IOException("disk full"); }); }
                catch (IOException) { threw = true; }
                Check("a helper that could only be unpacked in part is not left behind", threw && !Directory.Exists(dir) && Directory.GetFileSystemEntries(root).Length == 0,
                    string.Join(", ", Directory.GetFileSystemEntries(root).Select(Path.GetFileName)));
                CefEnvironment.InstallHelper(dir, Unpack);
                CefEnvironment.InstallHelper(dir, Unpack);
                Check("a whole helper is unpacked once", unpacked == 1 && Whole(), $"unpacked {unpacked} times");
                File.Delete(Path.Combine(dir, names[1]));
                CefEnvironment.InstallHelper(dir, Unpack);
                Check("a file of it that goes missing is put back", unpacked == 2 && Whole(), $"unpacked {unpacked} times");
                File.WriteAllText(Path.Combine(dir, names[2]), "");
                CefEnvironment.InstallHelper(dir, Unpack);
                Check("so is one that was cut off", unpacked == 3 && Whole(), $"unpacked {unpacked} times");
                File.Delete(Path.Combine(dir, ".complete"));
                CefEnvironment.InstallHelper(dir, Unpack);
                Check("a folder left half done by an older version is done again", unpacked == 4 && Whole() && Directory.GetDirectories(root).Length == 1, $"unpacked {unpacked} times");
            }
            catch (Exception e) { Fail("browser helper install", e.ToString()); }
            finally { try { Directory.Delete(root, true); } catch (Exception) { } }
        }

        /// <summary>A name lookup always gives exactly one answer, in time, and never holds up whoever asks.</summary>
        private static void LookupLimitTests()
        {
            var real = HostCheck.Resolver;
            int usual = HostCheck.LimitMs;
            try
            {
                HostCheck.LimitMs = 500;
                string Ask(string url, Action<string, Action<bool, IEnumerable<string>>> resolver, out long askMs)
                {
                    HostCheck.Resolver = resolver;
                    var answers = new List<HostAnswer>();
                    var sw = Stopwatch.StartNew();
                    HostCheck.Look(url, a => { lock (answers) answers.Add(a); });
                    askMs = sw.ElapsedMilliseconds;
                    Thread.Sleep(900);
                    lock (answers) return string.Join(" ", answers);
                }
                string never = Ask("https://example.org/", (site, answer) => { }, out long ms);
                Check("a lookup that never answers counts as unknown after its time is up, and nobody waits for it", never == "Unknown" && ms < 200, $"'{never}', asking took {ms} ms");
                string asked = null;
                string late = Ask("https://me@Example.org:8443/a?b", (site, answer) => { asked = site; System.Threading.Tasks.Task.Delay(700).ContinueWith(_ => answer(true, new[] { "93.184.216.34" })); }, out _);
                Check("an answer that comes too late changes nothing", late == "Unknown", late);
                Check("only the site is looked up", asked == "https://example.org:8443/", asked);
                string twice = Ask("https://example.org/", (site, answer) => { answer(true, new[] { "127.0.0.1" }); answer(true, new[] { "93.184.216.34" }); }, out _);
                Check("the first answer counts", twice == "Local", twice);
                string broken = Ask("https://example.org/", (site, answer) => throw new InvalidOperationException("test"), out _);
                Check("a lookup that breaks counts as unknown", broken == "Unknown", broken);
            }
            finally { HostCheck.Resolver = real; HostCheck.LimitMs = usual; }
        }

        /// <summary>A settings file with a mistake in it is copied before anything is written over it.</summary>
        private static void SettingsCopyTests()
        {
            string dir = Path.Combine(results, "settings-test"), file = Path.Combine(dir, "x-client.json");
            try
            {
                if (Directory.Exists(dir)) Directory.Delete(dir, true);
                Directory.CreateDirectory(dir);
                Check("without a file there is nothing to copy", SettingsFile.KeepCopy(file) == null && Directory.GetFiles(dir).Length == 0, "");
                File.WriteAllText(file, "{ one");
                string first = SettingsFile.KeepCopy(file);
                File.WriteAllText(file, "{ two");
                string second = SettingsFile.KeepCopy(file);
                Check("a damaged settings file is copied, and an earlier copy is never written over", File.ReadAllText(first) == "{ one" && File.ReadAllText(second) == "{ two"
                    && Path.GetFileName(first) == "x-client.json.bak" && first != second && File.ReadAllText(file) == "{ two", $"{first}, {second}");
                bool threw = false;
                using (new FileStream(file, FileMode.Open, FileAccess.Read, FileShare.None))
                    try { SettingsFile.KeepCopy(file); } catch (Exception) { threw = true; }
                Check("if it can't be copied, that is an error (so nothing is written over it)", threw && File.ReadAllText(file) == "{ two", "no error");
            }
            catch (Exception e) { Fail("settings copies", e.ToString()); }
            finally { try { Directory.Delete(dir, true); } catch (Exception) { } }
        }

        /// <summary>What a second game started on the same data folder does (see the test that starts it).</summary>
        private static int SecondGame(string data, string helperSrc)
        {
            var sw = Stopwatch.StartNew();
            CefEnvironment.Begin(data,
                dir => { foreach (var f in Directory.GetFiles(helperSrc)) File.Copy(f, Path.Combine(dir, Path.GetFileName(f)), true); },
                msg => Console.WriteLine("[cef2] " + msg));
            while (CefEnvironment.State != EngineState.Ready && CefEnvironment.State != EngineState.Failed && sw.Elapsed < TimeSpan.FromMinutes(3))
            {
                CefEnvironment.StartWhenReady();
                Thread.Sleep(100);
            }
            if (CefEnvironment.State != EngineState.Ready)
            {
                Console.WriteLine($"SECOND-FAIL engine {CefEnvironment.State}: {CefEnvironment.Error}");
                Console.Out.Flush();
                Environment.Exit(2);
            }
            string page = "data:text/html;charset=utf-8," + Uri.EscapeDataString("<html><head><title>second-ok</title></head><body>2</body></html>");
            var b = new WebBrowser(page, 320, 200, 10, captureAudio: false);
            bool ok = Wait(() => b.Title == "second-ok" && b.FramesPainted > 0, 30);
            string first = b.Title;
            string identity = "(not asked)";
            if (ok)
            {
                using var ident = new TinyServer(Encoding.ASCII.GetBytes(IdentityPage), "text/html");
                string saw = OpenIdentityPage(b, ident, "ua-second");
                identity = $"saw={saw} page=[{SentIdentity(ident.HeadOf("ua-second"))}] picture=[{SentIdentity(ident.HeadOf("pic-ua-second"))}]";
            }
            Console.WriteLine($"SECOND-{(ok ? "OK" : "FAIL")} profile={Path.GetFileName(CefEnvironment.ProfileDir)} title={first} frames={b.FramesPainted} " +
                $"identity={(CefEnvironment.FirefoxMode ? "firefox" : "normal")} {identity}");
            Console.Out.Flush();
            Environment.Exit(ok ? 0 : 3);
            return 0;
        }

        /// <summary>Start this program again as a second game on the same data folder and collect what it prints.</summary>
        private static string RunSecondGame(out int exitCode)
        {
            var psi = new ProcessStartInfo(Environment.ProcessPath) { RedirectStandardOutput = true, RedirectStandardError = true, UseShellExecute = false };
            string self = typeof(Program).Assembly.Location;
            if (Path.GetFileNameWithoutExtension(Environment.ProcessPath).Equals("dotnet", StringComparison.OrdinalIgnoreCase)) psi.ArgumentList.Add(self);
            // The second game runs with the other identity, so both are tried on both platforms.
            foreach (string a in new[] { dataDir, helperDir, results, CefEnvironment.FirefoxMode ? "normal" : "firefox", startSafe ? "safe" : "nosafe", "second" }) psi.ArgumentList.Add(a);
            var output = new StringBuilder();
            using var p = new Process { StartInfo = psi };
            p.OutputDataReceived += (_, e) => { if (e.Data != null) lock (output) output.AppendLine(e.Data); };
            p.ErrorDataReceived += (_, e) => { if (e.Data != null) lock (output) output.AppendLine("[err] " + e.Data); };
            p.Start();
            p.BeginOutputReadLine();
            p.BeginErrorReadLine();
            if (!p.WaitForExit(240000))
            {
                try { p.Kill(true); } catch (Exception) { }
                exitCode = -1;
            }
            else
            {
                p.WaitForExit();
                exitCode = p.ExitCode;
            }
            lock (output) return output.ToString();
        }

        /// <summary>A one-file web server on this PC: stands in for a router page or any local program.</summary>
        private sealed class TinyServer : IDisposable
        {
            private readonly TcpListener listener;
            private readonly byte[] body;
            private readonly string type;
            private int hits, requests;
            private readonly List<string> asked = new List<string>();
            private readonly List<string> heads = new List<string>();
            /// <summary>Everything the browser sent with the first request for <paramref name="path"/> (request line and headers), or "".</summary>
            public string HeadOf(string path) => HeadsOf(path).FirstOrDefault() ?? "";
            public string[] HeadsOf(string path) { lock (asked) return heads.Where(h => h.Split('\r', '\n')[0].Contains("/" + path + " ")).ToArray(); }
            /// <summary>Connections made to this server (a browser can connect ahead of time without asking for anything).</summary>
            public int Hits => Volatile.Read(ref hits);
            /// <summary>Connections that went on to send a request.</summary>
            public int Requests => Volatile.Read(ref requests);
            /// <summary>The first line of every request ("GET /x HTTP/1.1").</summary>
            public string[] Asked { get { lock (asked) return asked.ToArray(); } }
            public bool WasAsked(string path) => Asked.Any(a => a.Contains(" " + path + " ") || a.Contains(" /" + path + " "));
            public string Seen => $"{Hits} connection(s), {Requests} request(s){(Requests > 0 ? ": " + string.Join(" | ", Asked) : "")}";
            public int Port { get; }
            public string Authority { get; private set; }
            public string Url => $"http://{Authority}/";

            /// <summary>Send only this many bytes of the body, then nothing more (the connection stays open).</summary>
            public int StopAfter { get; set; } = -1;
            /// <summary>Answer every request with a redirect to this address instead.</summary>
            public string RedirectTo { get; set; }

            public TinyServer(byte[] body, string type, IPAddress address = null, int port = 0)
            {
                this.body = body;
                this.type = type;
                address ??= IPAddress.Loopback;
                listener = new TcpListener(address, port);
                listener.Start();
                Port = ((IPEndPoint)listener.LocalEndpoint).Port;
                Authority = address + ":" + Port;
                new Thread(Serve) { IsBackground = true }.Start();
            }

            private void Serve()
            {
                while (true)
                {
                    TcpClient c;
                    try { c = listener.AcceptTcpClient(); }
                    catch (Exception) { return; }
                    Interlocked.Increment(ref hits);
                    try
                    {
                        using (c)
                        {
                            c.ReceiveTimeout = 5000;
                            var s = c.GetStream();
                            var buf = new byte[8192];
                            var req = new StringBuilder();
                            int n;
                            while (!req.ToString().Contains("\r\n\r\n") && (n = s.Read(buf, 0, buf.Length)) > 0)
                                req.Append(Encoding.ASCII.GetString(buf, 0, n));
                            if (req.Length == 0) continue; // connected and left (or still waiting) without asking for anything
                            Interlocked.Increment(ref requests);
                            lock (asked) { asked.Add(req.ToString().Split('\r', '\n')[0]); heads.Add(req.ToString()); }
                            if (RedirectTo != null)
                            {
                                byte[] go = Encoding.ASCII.GetBytes($"HTTP/1.1 302 Found\r\nLocation: {RedirectTo}\r\nContent-Length: 0\r\nConnection: close\r\n\r\n");
                                s.Write(go, 0, go.Length);
                                s.Flush();
                                continue;
                            }
                            byte[] head = Encoding.ASCII.GetBytes($"HTTP/1.1 200 OK\r\nContent-Type: {type}\r\nContent-Length: {body.Length}\r\nAccess-Control-Allow-Origin: *\r\nConnection: close\r\n\r\n");
                            s.Write(head, 0, head.Length);
                            s.Write(body, 0, StopAfter < 0 ? body.Length : StopAfter);
                            s.Flush();
                            if (StopAfter >= 0) Thread.Sleep(30000);
                        }
                    }
                    catch (Exception) { }
                }
            }

            public void Dispose()
            {
                try { listener.Stop(); } catch (Exception) { }
            }
        }

        private static void Fail(string name, string detail) { failed++; Add($"FAIL {name}: {detail}"); }

        private static void Add(string line)
        {
            lines.Add(line);
            Console.WriteLine(line);
            // Written as it goes: if Chromium takes the process down, the file shows how far the run got.
            try { File.WriteAllLines(Path.Combine(results, $"browser-{CefEnvironment.Rid ?? "unknown"}.txt"), lines); } catch (Exception) { }
        }

        private static int Finish()
        {
            Add($"DONE {passed} passed, {failed} failed");
            return failed == 0 ? 0 : 1;
        }
    }
}
