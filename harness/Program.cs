using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using IngameComputer.Browser;
using Xilium.CefGlue;

namespace IngameComputer.BrowserTest
{
    /// <summary>
    /// CI test of the browser half of the mod, outside the game: downloads CEF exactly like the mod does, starts it with
    /// the real helper, then drives a real off-screen browser: painting, mouse, keyboard, scrolling, popups, sound
    /// capture and a real website. Writes PASS/FAIL lines and a screenshot.
    ///
    /// Usage: BrowserTest &lt;data dir&gt; &lt;helper publish dir&gt; &lt;results dir&gt;
    /// </summary>
    internal static class Program
    {
        private static readonly List<string> lines = new List<string>();
        private static int passed, failed;
        private static readonly BlockingCollection<Action> mainQueue = new BlockingCollection<Action>();
        private static string results;

        private static int Main(string[] args)
        {
            string data = Path.GetFullPath(args[0]);
            string helperSrc = Path.GetFullPath(args[1]);
            results = Path.GetFullPath(args[2]);
            Directory.CreateDirectory(results);
            if (args.Length > 3) CefEnvironment.UserAgentMode = args[3] == "normal" ? "" : args[3];
            if (args.Length > 4 && args[4] == "safe") CefEnvironment.SafeMode = true;
            Add($"INFO platform {CefEnvironment.Rid}, .NET {Environment.Version}, {System.Runtime.InteropServices.RuntimeInformation.OSDescription}");

            var sw = Stopwatch.StartNew();
            CefEnvironment.Begin(data,
                dir => { foreach (var f in Directory.GetFiles(helperSrc)) File.Copy(f, Path.Combine(dir, Path.GetFileName(f)), true); },
                a => mainQueue.Add(a),
                msg => Console.WriteLine("[cef] " + msg));

            // Pump our "main thread" until CEF is up (download included).
            while (CefEnvironment.State != EngineState.Ready && CefEnvironment.State != EngineState.Failed && CefEnvironment.State != EngineState.Unsupported
                   && sw.Elapsed < TimeSpan.FromMinutes(20))
            {
                if (mainQueue.TryTake(out var a, 500)) a();
                if (sw.ElapsedMilliseconds % 10000 < 500) Console.WriteLine("  " + CefEnvironment.State + " " + CefEnvironment.StatusText());
            }
            Check("browser engine ready", CefEnvironment.State == EngineState.Ready, CefEnvironment.State + ": " + CefEnvironment.Error);
            Add($"INFO engine ready after {sw.Elapsed.TotalSeconds:0} s (cef dir {CefEnvironment.CefDir})");
            if (CefEnvironment.State != EngineState.Ready) return Finish();
            Diagnostics(data);

            try { RunTests(); }
            catch (Exception e) { Fail("tests", "exception: " + e); }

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
                p.WaitForExit(20000);
                Add($"INFO helper run without arguments: exit {p.ExitCode}, said: {err.Trim().Replace('\n', ' ')}");
            }
            catch (Exception e) { Add("INFO helper could not be started: " + e.Message); }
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
            b.ExecuteJavaScript("window.scrollTo(0,0)");
            System.Threading.Thread.Sleep(300);
            Click(b, 560, 318);
            Check("new-window links open in the same screen", Wait(() => b.Address.StartsWith("https://example.com/"), 30), $"address '{b.Address}'");

            // A real website over the internet.
            b.LoadUrl("https://example.com/");
            Check("real website loads (example.com)", Wait(() => b.Title == "Example Domain" && !b.IsLoading, 30), $"title '{b.Title}' error {b.LastError}");
            System.Threading.Thread.Sleep(1500);
            b.TakeFrame(px);
            SaveBmp(px, 1280, 720, Path.Combine(results, $"screen-{CefEnvironment.Rid}.bmp"));
            Check("back button history", Wait(() => b.CanGoBack, 3), "CanGoBack false");

            // Error page instead of a blank screen.
            b.LoadUrl("https://does-not-exist.invalid/");
            Check("unreachable site shows an error page", Wait(() => b.LastError != null && b.Address.StartsWith("data:"), 20), $"address '{b.Address}' error {b.LastError}");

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

            // User agent: normal Chromium, or Firefox mode (Google sign-in workaround).
            {
                string ua = "data:text/html;charset=utf-8," + Uri.EscapeDataString(
                    "<html><head><title>ua</title></head><body><script>document.title='UA:'+(navigator.userAgentData?'hints ':'')+navigator.userAgent</script></body></html>");
                b.LoadUrl(ua);
                Wait(() => b.Title.StartsWith("UA:"), 10);
                Add($"INFO user agent mode '{CefEnvironment.UserAgentMode}': {b.Title}");
                if (CefEnvironment.FirefoxMode)
                    Check("Firefox mode: the page sees Firefox and no Chromium client hints",
                        b.Title.StartsWith("UA:Mozilla/") && b.Title.Contains("Firefox/") && !b.Title.Contains("Chrome/"), $"title '{b.Title}'");
                else
                    Check("normal mode: the page sees Chrome", b.Title.Contains("Chrome/"), $"title '{b.Title}'");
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
                b.LoadUrl(jp);
                Wait(() => b.Title.StartsWith("WASM:"), 10);
                if (CefEnvironment.SafeMode)
                    Check("safe mode: JavaScript runs without the JIT (no WebAssembly)", b.Title == "WASM:undefined", $"title '{b.Title}'");
                else
                    Check("normal mode: JIT on (WebAssembly there)", b.Title == "WASM:object", $"title '{b.Title}'");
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

        private static void Fail(string name, string detail) { failed++; Add($"FAIL {name}: {detail}"); }

        private static void Add(string line)
        {
            lines.Add(line);
            Console.WriteLine(line);
        }

        private static int Finish()
        {
            Add($"DONE {passed} passed, {failed} failed");
            File.WriteAllLines(Path.Combine(results, $"browser-{CefEnvironment.Rid ?? "unknown"}.txt"), lines);
            return failed == 0 ? 0 : 1;
        }
    }
}
