using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Net.Http;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using Xilium.CefGlue;

namespace IngameComputer.Browser
{
    public enum EngineState { NotStarted, Downloading, Extracting, Starting, Ready, Failed, Unsupported }

    /// <summary>One nuget.org package of the browser engine, with the SHA-512 nuget.org publishes for it (base64).</summary>
    public sealed class EnginePackage
    {
        public readonly string Id, Version, Sha512;
        public readonly long Size;
        public EnginePackage(string id, string version, long size, string sha512) { Id = id; Version = version; Size = size; Sha512 = sha512; }
    }

    /// <summary>
    /// Owns the one Chromium (CEF) runtime of this process: downloads the matching CEF build from nuget.org on first use,
    /// checks it against the pinned hash, unpacks the helper subprocess and starts CEF. CEF can only be started once per
    /// process, so this is static and survives leaving and re-joining worlds. Has no Vintage Story references (CI tests
    /// it outside the game).
    /// </summary>
    public static class CefEnvironment
    {
        /// <summary>
        /// CEF build the bindings (CefGlue, pinned in tools/fetch_cefglue.sh) were generated for. To update the engine,
        /// change this, the CefGlue commit, <see cref="PackagesFor"/> (sizes and hashes) and CEF_VERSION in build.yml
        /// together.
        /// </summary>
        public const string CefVersion = "154.0.34";

        private static readonly object sync = new object();
        private static volatile EngineState state = EngineState.NotStarted;
        private static Action<string> log = _ => { };

        public static EngineState State => state;
        /// <summary>0..1 while downloading or extracting.</summary>
        public static volatile float Progress;
        public static long DownloadBytes, DownloadTotal;
        public static string Error { get; private set; }
        /// <summary>
        /// The last try failed before Chromium itself was touched (no internet, a full disk...), so it may be tried
        /// again. Once Chromium has been loaded into the game that is over: it starts only once per process.
        /// </summary>
        public static bool CanRetry { get; private set; }

        /// <summary>Folder with libcef, its resources and locales, once ready.</summary>
        public static string CefDir { get; private set; }
        public static string ResourcesDir { get; private set; }
        public static string LocalesDir { get; private set; }
        public static string HelperPath { get; private set; }
        public static string DataDir { get; private set; }
        /// <summary>The unpacked engine's own folder (cef-&lt;version&gt;-&lt;platform&gt;) inside <see cref="DataDir"/>.</summary>
        public static string EngineRoot { get; private set; }
        /// <summary>The browser profile this process uses (logins, cookies). A second game on the same data folder gets its own.</summary>
        public static string ProfileDir { get; private set; }

        /// <summary>
        /// "firefox": the browser says it is Firefox (user agent, no Chromium client hints). Google refuses sign-ins from
        /// embedded Chromium; this sometimes gets past that. Anything else: Chromium's normal user agent.
        /// Read once when the engine starts (it can't change until the game restarts).
        /// </summary>
        public static string UserAgentMode = "";
        /// <summary>
        /// Encrypted DNS (DNS over HTTPS) for the in-game browser only: "" = the PC's normal DNS, a preset name from
        /// <see cref="DnsPresets"/>, or a custom https:// DoH address. Can change while running (<see cref="ApplyDns"/>).
        /// </summary>
        public static volatile string DnsMode = "";
        /// <summary>Result of the last DNS change, for the settings window.</summary>
        public static volatile string DnsStatus = "";

        public static readonly (string code, string name, string url)[] DnsPresets =
        {
            ("", "Your PC's normal DNS", null),
            ("cloudflare", "Cloudflare (fast, private)", "https://cloudflare-dns.com/dns-query"),
            ("cloudflare-malware", "Cloudflare: block malware", "https://security.cloudflare-dns.com/dns-query"),
            ("cloudflare-family", "Cloudflare: block malware + adult", "https://family.cloudflare-dns.com/dns-query"),
            ("adguard", "AdGuard: block ads + trackers", "https://dns.adguard-dns.com/dns-query"),
        };

        /// <summary>The DoH address for a mode, or null for the normal DNS.</summary>
        public static string DnsTemplate(string mode)
        {
            mode = (mode ?? "").Trim();
            if (mode.StartsWith("https://", StringComparison.OrdinalIgnoreCase)) return mode;
            foreach (var p in DnsPresets) if (string.Equals(p.code, mode, StringComparison.OrdinalIgnoreCase)) return p.url;
            return null;
        }

        /// <summary>Switch DNS now (if the engine runs) or once it starts.</summary>
        public static void ApplyDns(string mode)
        {
            DnsMode = mode ?? "";
            if (state == EngineState.Ready) CefRuntime.PostTask(CefThreadId.UI, new ActionTask(ApplyDnsNow));
        }

        /// <summary>CEF UI thread. Chromium's own DoH settings live in its global ("local state") preferences.</summary>
        internal static void ApplyDnsNow()
        {
            try
            {
                var pm = CefPreferenceManager.GetGlobalPreferenceManager();
                if (pm == null) { DnsStatus = "no global preferences"; return; }
                string tpl = DnsTemplate(DnsMode);
                string err = SetPref(pm, "dns_over_https.templates", tpl ?? "")
                    ?? SetPref(pm, "dns_over_https.mode", tpl == null ? "automatic" : "secure");
                DnsStatus = err ?? (tpl == null ? "normal DNS" : "encrypted DNS via " + tpl);
                log("DNS: " + DnsStatus);
            }
            catch (Exception e) { DnsStatus = e.Message; log("DNS change failed: " + e.Message); }
        }

        private static string SetPref(CefPreferenceManager pm, string name, string value)
        {
            var v = CefValue.Create();
            v.SetString(value);
            return pm.SetPreference(name, v, out string error) ? null : $"{name}: {error}";
        }

        /// <summary>
        /// CEF UI thread, once the browser context exists. Chromium normally opens connections to a site as soon as a
        /// page starts to go there, before anyone had a say; here nothing is contacted until our rules have allowed it.
        /// </summary>
        internal static void ApplyProfileSettings()
        {
            try
            {
                var v = CefValue.Create();
                v.SetInt(2); // "never predict network actions": no speculative lookups, connections or page preloads
                if (!CefRequestContext.GetGlobalContext().SetPreference("net.network_prediction_options", v, out string error))
                    log("Could not turn off connection prediction: " + error);
            }
            catch (Exception e) { log("Could not turn off connection prediction: " + e.Message); }
        }

        private sealed class ActionTask : CefTask
        {
            private readonly Action action;
            public ActionTask(Action action) { this.action = action; }
            protected override void Execute() => action();
        }

        // ------------------------------------------------------------------ safe mode

        private static readonly object modeLock = new object();
        private static volatile bool safeMode;
        /// <summary>Goes up each time safe mode changes while the engine runs. Each page process knows the number it
        /// was started under and leaves when the number in <see cref="pageFile"/> is another one.</summary>
        private static int pageGeneration = 1;
        private static string pageFile;
        private static long lastSwitchTicks = long.MinValue / 2;
        private static int pageLaunches;
        private static int lastLaunchSafe = -1;

        /// <summary>
        /// Safe mode: pages run JavaScript without V8's JIT compilers (--jitless). Many real attacks on Chromium go
        /// through the JIT. The flag is given to each page (renderer) process when Chromium starts it, so it can change
        /// while the engine runs: use <see cref="SetSafeMode"/> for that. Setting it directly is for before the engine
        /// starts.
        /// </summary>
        public static bool SafeMode { get => safeMode; set => SetSafeMode(value); }

        /// <summary>How many page processes Chromium has started (for the tests and the log).</summary>
        public static int PageProcessLaunches => Volatile.Read(ref pageLaunches);

        /// <summary>
        /// Turn safe mode on or off now. If the engine is running, no page process keeps the old setting: each one
        /// checks <see cref="pageFile"/> a few times a second and leaves when the number in it has moved on (this also
        /// catches the spare page process Chromium keeps ready, which belongs to no screen). Open pages reload in a new
        /// process by themselves, and new screens wait out <see cref="PageHoldMs"/> first.
        /// </summary>
        public static void SetSafeMode(bool on)
        {
            lock (modeLock)
            {
                if (safeMode == on) return;
                safeMode = on;
                if (pageFile == null) return; // nothing has been started yet (or see StartPageGenerations)
                pageGeneration++;
                Interlocked.Exchange(ref lastSwitchTicks, Environment.TickCount64);
                bool written = CefFlags.WritePageGeneration(pageFile, pageGeneration);
                log("Safe mode " + (on ? "on (pages run without the JavaScript JIT)" : "off") + (written
                    ? ": the page processes restart"
                    : ": new page processes start with it, but the ones already running could not be told to restart (" + pageFile + " can't be written)"));
            }
        }

        /// <summary>Before the engine starts: the file the page processes watch (in this game's own profile folder).</summary>
        private static void StartPageGenerations(string profile)
        {
            lock (modeLock)
            {
                string file = Path.Combine(profile, CefFlags.PageFileName);
                pageGeneration = 1;
                if (CefFlags.WritePageGeneration(file, pageGeneration)) pageFile = file;
                else
                {
                    pageFile = null;
                    log("Could not write " + file + ": a change of safe mode will only reach pages opened after it");
                }
            }
        }

        /// <summary>True for a few seconds after safe mode was switched: a page process ending then is no crash.</summary>
        public static bool RestartingPages => Environment.TickCount64 - Interlocked.Read(ref lastSwitchTicks) < 5000;

        /// <summary>
        /// How long (ms) a new page should still wait after a switch of safe mode, so it doesn't start in a page process
        /// that is about to leave. 0 when nothing was switched lately.
        /// </summary>
        public static int PageHoldMs
        {
            get
            {
                long left = Interlocked.Read(ref lastSwitchTicks) + CefFlags.PagePollMs * 3 - Environment.TickCount64;
                return left > 0 && left <= CefFlags.PagePollMs * 3 ? (int)left : 0;
            }
        }

        /// <summary>Run something on CEF's UI thread, after <paramref name="delayMs"/> if that is above 0.</summary>
        internal static void PostUi(Action action, int delayMs = 0)
        {
            if (delayMs > 0) CefRuntime.PostTask(CefThreadId.UI, new ActionTask(action), delayMs);
            else CefRuntime.PostTask(CefThreadId.UI, new ActionTask(action));
        }

        // ------------------------------------------------------------------ logins

        private static int savePlanned, loginSaves;
        /// <summary>How often Chromium reported that its cookies are on disk (for the tests).</summary>
        public static int LoginSaves => Volatile.Read(ref loginSaves);

        /// <summary>
        /// Write logins to disk in a moment. Chromium does that every 30 seconds by itself, and only a clean shutdown
        /// (which can't be done here) would write the rest: signing in and quitting right away lost the login.
        /// </summary>
        public static void SaveLoginsSoon()
        {
            if (state != EngineState.Ready || Interlocked.Exchange(ref savePlanned, 1) != 0) return;
            PostUi(() => { Volatile.Write(ref savePlanned, 0); SaveLogins(); }, 2000);
        }

        /// <summary>Write logins to disk now (returns at once, Chromium does it in the background).</summary>
        public static void SaveLogins()
        {
            if (state != EngineState.Ready) return;
            try { CefCookieManager.GetGlobal(null)?.FlushStore(new LoginsSaved()); }
            catch (Exception e) { log("Could not save logins: " + e.Message); }
        }

        private sealed class LoginsSaved : CefCompletionCallback
        {
            protected override void OnComplete() => Interlocked.Increment(ref loginSaves);
        }

        /// <summary>CEF calls this (any thread) for every child process it starts: <paramref name="type"/> is its --type.</summary>
        internal static void OnChildLaunch(string type, CefCommandLine commandLine)
        {
            if (type != "renderer") return;
            bool safe;
            lock (modeLock)
            {
                safe = safeMode;
                if (pageFile != null)
                {
                    commandLine.AppendSwitch(CefFlags.PageFileSwitch, pageFile);
                    commandLine.AppendSwitch(CefFlags.PageGenerationSwitch, pageGeneration.ToString());
                }
            }
            // Firefox mode: the helper takes navigator.userAgentData away from pages (see CefFlags.IdentitySwitch).
            if (FirefoxMode) commandLine.AppendSwitch(CefFlags.IdentitySwitch, "firefox");
            if (safe)
            {
                // Page processes take the V8 flags from their own command line. Keep any flags that are already there.
                string flags = commandLine.GetSwitchValue("js-flags");
                if (string.IsNullOrWhiteSpace(flags)) flags = "--jitless";
                else if (!flags.Contains("--jitless")) flags += ",--jitless";
                commandLine.AppendSwitch("js-flags", flags);
            }
            Interlocked.Increment(ref pageLaunches);
            if (Interlocked.Exchange(ref lastLaunchSafe, safe ? 1 : 0) != (safe ? 1 : 0))
                log(safe ? "Page processes now start in safe mode (no JavaScript JIT)" : "Page processes now start normally (JavaScript JIT on)");
        }

        // ------------------------------------------------------------------ user agent

        public static bool FirefoxMode => FirefoxModeFor(UserAgentMode);
        public static bool FirefoxModeFor(string mode) => string.Equals(mode?.Trim(), "firefox", StringComparison.OrdinalIgnoreCase);
        /// <summary>
        /// Current Firefox release, worked out from today's date (146 came out 2025-12-09, a new one every 4 weeks), so
        /// the browser never looks out of date to sites (Google refuses old browsers too).
        /// </summary>
        public static int FirefoxVersion
        {
            get
            {
                int days = (int)(DateTime.UtcNow - new DateTime(2025, 12, 9, 0, 0, 0, DateTimeKind.Utc)).TotalDays;
                return 146 + Math.Max(0, days) / 28;
            }
        }
        public static string FirefoxUserAgent
        {
            get
            {
                string v = FirefoxVersion + ".0";
                return IsWindows
                    ? $"Mozilla/5.0 (Windows NT 10.0; Win64; x64; rv:{v}) Gecko/20100101 Firefox/{v}"
                    : $"Mozilla/5.0 (X11; Linux x86_64; rv:{v}) Gecko/20100101 Firefox/{v}";
            }
        }

        // ------------------------------------------------------------------ platform and packages

        public static string Rid
        {
            get
            {
                bool x64 = RuntimeInformation.ProcessArchitecture == Architecture.X64;
                if (RuntimeInformation.IsOSPlatform(OSPlatform.Windows)) return x64 ? "win-x64" : null;
                if (RuntimeInformation.IsOSPlatform(OSPlatform.Linux)) return x64 ? "linux-x64" : null;
                return null; // macOS and ARM: not supported yet
            }
        }

        /// <summary>
        /// The nuget.org packages holding the native CEF files for a platform: unmodified official CEF builds, repackaged
        /// by the CefSharp project (Windows) and by Space Station 14's engine team (Linux, with libcef stripped).
        /// Size and SHA-512 are the ones nuget.org lists for each package (catalog "packageSize" / "packageHash"); a
        /// download that doesn't match is thrown away.
        /// </summary>
        public static EnginePackage[] PackagesFor(string rid)
        {
            switch (rid)
            {
                case "win-x64":
                    return new[]
                    {
                        new EnginePackage("chromiumembeddedframework.runtime.win-x64", CefVersion, 183571287,
                            "MnHgTXjzGD4nuaNByVcPCcOnVVDBJ5c/cA4BDVwdm5eBnChDTpaUp/uYpozffVOkvRBjXwCpfmsI8OSdfLH3ig=="),
                    };
                case "linux-x64":
                    return new[]
                    {
                        new EnginePackage("Robust.Natives.Cef.linux-x64", CefVersion, 141528449,
                            "2Q3JKWdTnoUCAzbXt9NERKHDfx+fYmcyUZr7+mnZIsgstHXgwHI+PWINZj/g6lCcaKhYDU5yLvXmL/b3d3uAXw=="),
                    };
                default:
                    return new EnginePackage[0];
            }
        }

        public static string PackageUrl(string id, string version) =>
            $"https://api.nuget.org/v3-flatcontainer/{id.ToLowerInvariant()}/{version}/{id.ToLowerInvariant()}.{version}.nupkg";

        public static bool IsWindows => RuntimeInformation.IsOSPlatform(OSPlatform.Windows);
        public static string LibCefName => IsWindows ? "libcef.dll" : "libcef.so";
        public static string HelperFileName => IsWindows ? "IngameComputer.CefHelper.exe" : "IngameComputer.CefHelper";

        // ------------------------------------------------------------------ crash guard

        private const string GuardFile = "engine-starting.txt";
        private static Timer healthyTimer;

        /// <summary>
        /// True if the engine was started last time and never got as far as running for a while: the game most likely
        /// crashed while the browser started. The game then leaves the engine off until the player opens a computer,
        /// so a browser that can't start on this PC can't crash the game every time a world with a screen loads.
        /// </summary>
        public static bool StartedButNeverRan(string dataDir)
        {
            try { return File.Exists(Path.Combine(dataDir, GuardFile)); } catch (Exception) { return false; }
        }

        private static void WriteGuard()
        {
            try { File.WriteAllText(Path.Combine(DataDir, GuardFile), $"Browser engine {CefVersion} started {DateTime.UtcNow:u}; removed once it has run for a while.\n"); }
            catch (Exception e) { log("Could not write the start marker: " + e.Message); }
        }

        private static void ClearGuard()
        {
            try { if (DataDir != null) File.Delete(Path.Combine(DataDir, GuardFile)); } catch (Exception) { }
        }

        // ------------------------------------------------------------------ start

        /// <summary>
        /// Start getting CEF ready in the background. Safe to call often: only the first call does anything, and with
        /// <paramref name="again"/> one after a failure that <see cref="CanRetry"/>. When the files are there,
        /// <see cref="StartWhenReady"/> does the rest.
        /// </summary>
        /// <param name="dataDir">Our folder for CEF files, the helper and the browser profile.</param>
        /// <param name="installHelper">Writes the helper subprocess files for <see cref="Rid"/> into the given folder.</param>
        public static void Begin(string dataDir, Action<string> installHelper, Action<string> logger, bool again = false)
        {
            lock (sync)
            {
                if (state != EngineState.NotStarted && !(again && state == EngineState.Failed && CanRetry)) return;
                CanRetry = false;
                Error = null;
                Progress = 0;
                DownloadTotal = 0;
                log = logger ?? (_ => { });
                DataDir = dataDir;
                if (Rid == null || PackagesFor(Rid).Length == 0)
                {
                    Fail(EngineState.Unsupported, false, $"The web browser needs 64-bit Windows or Linux (this is {RuntimeInformation.OSDescription}, {RuntimeInformation.ProcessArchitecture}).");
                    return;
                }
                state = EngineState.Downloading;
            }

            Task.Run(() =>
            {
                try
                {
                    string cefRoot = Path.Combine(dataDir, "cef-" + CefVersion + "-" + Rid);
                    EnsureCefFiles(cefRoot);
                    RemoveOldEngines(dataDir, cefRoot);
                    string helperDir = Path.Combine(dataDir, "helper", HelperStamp());
                    InstallHelper(helperDir, installHelper);
                    HelperPath = Path.Combine(helperDir, HelperFileName);
                    if (!File.Exists(HelperPath)) throw new FileNotFoundException("Browser helper was not unpacked", HelperPath);
                    if (!IsWindows) TryMakeExecutable(HelperPath);

                    state = EngineState.Starting;
                }
                catch (Exception e)
                {
                    Fail(EngineState.Failed, true, "Getting the browser engine failed: " + e.Message);
                    log(e.ToString());
                }
            });
        }

        /// <summary>Set for good just before Chromium is loaded into the process.</summary>
        private static bool chromiumTouched;

        /// <summary>
        /// Call often, on the game's main thread, where CEF must be initialised: starts it once its files are ready.
        /// Whichever world the player is in by then does it, so leaving a world during the download doesn't matter.
        /// </summary>
        public static void StartWhenReady()
        {
            if (state != EngineState.Starting || chromiumTouched) return;
            try { Initialize(); }
            catch (Exception e)
            {
                ClearGuard(); // it failed, it didn't crash: trying again next time is fine
                Fail(EngineState.Failed, !chromiumTouched, "Starting the browser engine failed: " + e.Message);
                log(e.ToString());
            }
        }

        private const string HelperList = ".complete";

        /// <summary>
        /// Unpack the helper, unless every file of it is there with the right size. It is put together in another folder
        /// first, so a start that is cut off never leaves half a helper behind.
        /// </summary>
        internal static void InstallHelper(string dir, Action<string> unpack)
        {
            if (IsWholeHelper(dir)) return;
            string staging = dir + ".tmp-" + Environment.ProcessId;
            if (Directory.Exists(staging)) Directory.Delete(staging, true);
            Directory.CreateDirectory(staging);
            try
            {
                unpack(staging);
                File.WriteAllLines(Path.Combine(staging, HelperList), Directory.GetFiles(staging).Select(f => new FileInfo(f).Length + " " + Path.GetFileName(f)));
                if (!IsWholeHelper(dir)) // another game may have done it meanwhile
                {
                    if (Directory.Exists(dir)) Directory.Delete(dir, true);
                    Directory.Move(staging, dir);
                }
            }
            finally { if (Directory.Exists(staging)) try { Directory.Delete(staging, true); } catch (Exception) { } }
        }

        private static bool IsWholeHelper(string dir)
        {
            string list = Path.Combine(dir, HelperList);
            if (!File.Exists(list)) return false;
            string[] files = File.ReadAllLines(list);
            return files.Any(l => l.EndsWith(" " + HelperFileName)) && files.All(l =>
            {
                string[] sizeAndName = l.Split(' ', 2);
                var f = new FileInfo(Path.Combine(dir, sizeAndName[sizeAndName.Length - 1]));
                return f.Exists && f.Length.ToString() == sizeAndName[0];
            });
        }

        private static string HelperStamp()
        {
            // New helper folder whenever the mod's assembly changes, so updates never run an old helper.
            var asm = typeof(CefEnvironment).Assembly;
            return (asm.GetName().Version?.ToString() ?? "0") + "-" + asm.ManifestModule.ModuleVersionId.ToString("N").Substring(0, 8);
        }

        private static void Fail(EngineState s, bool canRetry, string message)
        {
            Error = message;
            CanRetry = canRetry;
            state = s;
            log(message);
        }

        // ------------------------------------------------------------------ download

        private static void EnsureCefFiles(string cefRoot)
        {
            string marker = Path.Combine(cefRoot, ".complete");
            if (!File.Exists(marker))
            {
                if (Directory.Exists(cefRoot)) Directory.Delete(cefRoot, true);
                string tmp = cefRoot + ".download";
                Directory.CreateDirectory(Path.GetDirectoryName(cefRoot));
                string staging = cefRoot + ".tmp";
                if (Directory.Exists(staging)) Directory.Delete(staging, true);
                foreach (EnginePackage package in PackagesFor(Rid))
                {
                    string url = PackageUrl(package.Id, package.Version);
                    log($"Downloading the browser engine (CEF {CefVersion}, {package.Size / 1048576} MB) from {url}");
                    state = EngineState.Downloading;
                    Progress = 0;
                    Download(url, tmp, package);
                    state = EngineState.Extracting;
                    Progress = 0;
                    ExtractNative(tmp, staging);
                    File.Delete(tmp);
                }
                Directory.Move(staging, cefRoot);
                File.WriteAllText(marker, CefVersion);
                log("Browser engine unpacked to " + cefRoot);
            }
            Locate(cefRoot);
        }

        /// <summary>
        /// Download a package and check it is byte for byte the one this mod was built for: nothing is unpacked, let
        /// alone run, unless its size and SHA-512 match the pinned values.
        /// </summary>
        internal static void Download(string url, string target, EnginePackage package)
        {
            try { DownloadChecked(url, target, package); }
            catch (Exception)
            {
                try { File.Delete(target); } catch (Exception) { }
                throw;
            }
        }

        /// <summary>A download that brings nothing at all for this long (ms) has failed.</summary>
        internal static int StallMs = 60000;

        private static void DownloadChecked(string url, string target, EnginePackage package)
        {
            using var stalled = new CancellationTokenSource(StallMs);
            try { DownloadChecked(url, target, package, stalled); }
            catch (OperationCanceledException) when (stalled.IsCancellationRequested)
            {
                throw new IOException($"nothing arrived for {StallMs / 1000} seconds");
            }
        }

        private static void DownloadChecked(string url, string target, EnginePackage package, CancellationTokenSource stalled)
        {
            using var http = new HttpClient { Timeout = Timeout.InfiniteTimeSpan };
            http.DefaultRequestHeaders.UserAgent.ParseAdd("IngameComputer-VintageStoryMod/1.0");
            using var resp = http.GetAsync(url, HttpCompletionOption.ResponseHeadersRead, stalled.Token).GetAwaiter().GetResult();
            resp.EnsureSuccessStatusCode();
            DownloadTotal = resp.Content.Headers.ContentLength ?? package.Size;
            DownloadBytes = 0;
            if (DownloadTotal != package.Size)
                throw new InvalidDataException($"{package.Id} {package.Version} is {DownloadTotal} bytes on the server, not the {package.Size} this mod expects. Nothing was installed.");
            using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA512);
            using (var src = resp.Content.ReadAsStreamAsync().GetAwaiter().GetResult())
            using (var dst = File.Create(target))
            {
                var buf = new byte[1 << 16];
                int n;
                while ((n = src.ReadAsync(buf, 0, buf.Length, stalled.Token).GetAwaiter().GetResult()) > 0)
                {
                    stalled.CancelAfter(StallMs); // something arrived: the wait starts over
                    DownloadBytes += n;
                    if (DownloadBytes > package.Size)
                        throw new InvalidDataException($"{package.Id} {package.Version} is bigger than the {package.Size} bytes this mod expects. Nothing was installed.");
                    hash.AppendData(buf, 0, n);
                    dst.Write(buf, 0, n);
                    Progress = (float)DownloadBytes / package.Size;
                }
            }
            string actual = Convert.ToBase64String(hash.GetHashAndReset());
            if (DownloadBytes != package.Size || !string.Equals(actual, package.Sha512, StringComparison.Ordinal))
                throw new InvalidDataException($"The downloaded {package.Id} {package.Version} is not the file this mod was built for " +
                    $"({DownloadBytes} bytes, SHA-512 {actual}; expected {package.Size} bytes, SHA-512 {package.Sha512}). Nothing was installed.");
            log($"{package.Id} {package.Version}: {DownloadBytes} bytes, SHA-512 matches");
        }

        /// <summary>
        /// Unpack only the native runtime files (skips NuGet metadata, other CPU types and the other languages' text
        /// files: the browser runs in en-US). Folder layout inside is kept.
        /// </summary>
        private static void ExtractNative(string nupkg, string tmpDir)
        {
            Directory.CreateDirectory(tmpDir);
            using (var zip = ZipFile.OpenRead(nupkg))
            {
                var entries = zip.Entries.Where(e => e.Length > 0 || !string.IsNullOrEmpty(e.Name)).ToList();
                int i = 0;
                foreach (var e in entries)
                {
                    i++;
                    Progress = (float)i / entries.Count;
                    string name = e.FullName.Replace('\\', '/');
                    if (name.StartsWith("_rels/") || name.StartsWith("package/") || name.EndsWith(".nuspec") ||
                        name == "[Content_Types].xml" || name.EndsWith("/")) continue;
                    // CefSharp's packages carry x86/x64/arm64 copies of some files: keep only ours.
                    if (name.StartsWith("CEF/win-") && !name.StartsWith("CEF/" + Rid + "/")) continue;
                    if (name.Contains("/locales/") && !Path.GetFileName(name).StartsWith("en-US")) continue;
                    string outPath = Path.GetFullPath(Path.Combine(tmpDir, name));
                    if (!outPath.StartsWith(Path.GetFullPath(tmpDir) + Path.DirectorySeparatorChar)) continue; // zip-slip guard
                    Directory.CreateDirectory(Path.GetDirectoryName(outPath));
                    e.ExtractToFile(outPath, true);
                }
            }
        }

        private static readonly Regex EngineFolder = new Regex(@"^cef-[0-9][0-9.]*-(win|linux)-x64(\.tmp|\.download)?$", RegexOptions.CultureInvariant);

        /// <summary>Delete engine builds older versions of the mod left in our data folder (a few hundred MB each).</summary>
        private static void RemoveOldEngines(string dataDir, string keep)
        {
            try
            {
                string keepName = Path.GetFileName(keep);
                foreach (string path in Directory.GetFileSystemEntries(dataDir, "cef-*"))
                {
                    string name = Path.GetFileName(path);
                    if (name == keepName || !EngineFolder.IsMatch(name)) continue;
                    try
                    {
                        if (Directory.Exists(path)) Directory.Delete(path, true); else File.Delete(path);
                        log("Removed the old browser engine " + name);
                    }
                    catch (Exception e) { log($"Could not remove the old browser engine {name} (still in use?): {e.Message}"); }
                }
            }
            catch (Exception) { }
        }

        /// <summary>Find libcef, the .pak resources and the locales folder wherever the package keeps them.</summary>
        public static void Locate(string cefRoot)
        {
            string lib = Directory.EnumerateFiles(cefRoot, LibCefName, SearchOption.AllDirectories).FirstOrDefault()
                ?? throw new FileNotFoundException($"{LibCefName} not found in {cefRoot}");
            EngineRoot = cefRoot;
            CefDir = Path.GetDirectoryName(lib);
            string res = Directory.EnumerateFiles(cefRoot, "resources.pak", SearchOption.AllDirectories).FirstOrDefault();
            ResourcesDir = res != null ? Path.GetDirectoryName(res) : CefDir;
            var locs = Directory.EnumerateFiles(cefRoot, "en-US.pak", SearchOption.AllDirectories).ToList();
            string loc = locs.FirstOrDefault(p => p.Replace('\\', '/').Contains("/" + Rid + "/")) ?? locs.FirstOrDefault();
            LocalesDir = loc != null ? Path.GetDirectoryName(loc) : Path.Combine(ResourcesDir, "locales");

            // Chromium looks for these next to libcef, whatever CefSettings says.
            foreach (string f in new[] { "icudtl.dat", "v8_context_snapshot.bin", "resources.pak", "chrome_100_percent.pak", "chrome_200_percent.pak" })
            {
                string at = Path.Combine(CefDir, f);
                if (File.Exists(at)) continue;
                string found = Directory.EnumerateFiles(cefRoot, f, SearchOption.AllDirectories).FirstOrDefault();
                if (found != null) File.Copy(found, at);
            }
        }

        /// <summary>
        /// Chromium ends the whole process (here: the game) if one of these is missing when it starts, so check first
        /// and fail with a message instead.
        /// </summary>
        private static void CheckFiles()
        {
            var missing = new List<string>();
            foreach (string f in new[] { LibCefName, "icudtl.dat", "v8_context_snapshot.bin", "resources.pak", "chrome_100_percent.pak" })
                if (!File.Exists(Path.Combine(CefDir, f))) missing.Add(f);
            if (!File.Exists(Path.Combine(LocalesDir ?? "", "en-US.pak"))) missing.Add("locales/en-US.pak");
            if (IsWindows && !File.Exists(Path.Combine(CefDir, "chrome_elf.dll"))) missing.Add("chrome_elf.dll");
            if (missing.Count > 0)
                throw new FileNotFoundException("The browser engine's files are incomplete (" + string.Join(", ", missing) +
                    "). Delete the folder " + EngineRoot + " to have it downloaded again.");
        }

        private static void TryMakeExecutable(string path)
        {
            try
            {
                if (!OperatingSystem.IsWindows())
                    File.SetUnixFileMode(path, File.GetUnixFileMode(path) | UnixFileMode.UserExecute | UnixFileMode.GroupExecute | UnixFileMode.OtherExecute);
            }
            catch (Exception e) { log("Could not mark the helper executable: " + e.Message); }
        }

        // ------------------------------------------------------------------ start CEF

        private static bool resolverSet;

        /// <summary>Point CefGlue's "libcef" imports at our downloaded copy. Also used by the helper process.</summary>
        public static void InstallNativeResolver(string cefDir)
        {
            if (resolverSet) return;
            resolverSet = true;
            string libPath = Path.Combine(cefDir, IsWindows ? "libcef.dll" : "libcef.so");
            IntPtr handle = IntPtr.Zero;
            NativeLibrary.SetDllImportResolver(typeof(CefRuntime).Assembly, (name, asm, searchPath) =>
            {
                if (name == "libcef" || name == "libcef.dll" || name == "libcef.so")
                {
                    if (handle == IntPtr.Zero) handle = NativeLibrary.Load(libPath);
                    return handle;
                }
                return NativeResolvers.Resolve(name);
            });
        }

        /// <summary>True when an earlier session already downloaded and unpacked CEF (so starting it costs no download).</summary>
        public static bool IsDownloaded(string dataDir) =>
            Rid != null && File.Exists(Path.Combine(dataDir, "cef-" + CefVersion + "-" + Rid, ".complete"));

        private static FileStream profileLock;

        /// <summary>
        /// Chromium allows one running browser per profile folder; a second one would hand its start over to the first
        /// and stop. So each game process takes the first profile folder nobody else holds: "profile" normally,
        /// "profile-2" and so on when another game on the same data folder is already using the browser.
        /// </summary>
        /// <summary>
        /// Once, on the first start after an update from the old engine (CEF 120, the mod before 1.3.4). Chromium now
        /// always keeps the profile in "Default" inside the root folder. The old engine was told "default": the same
        /// folder on Windows, a different one where the file system tells them apart (Linux). There the old one is
        /// renamed, or what sites saved in it would be left behind unused (and never cleaned up).
        /// Saved logins don't survive the update either way: Chromium 154 only reads cookie databases written by
        /// version 123 or newer and starts an empty one otherwise (checked in its source and in CI's upgrade test;
        /// handing over the old engine's cookie key was tried and changes nothing).
        /// </summary>
        internal static void MigrateOldProfile(string profile)
        {
            try
            {
                string old = Path.Combine(profile, "default"), now = Path.Combine(profile, "Default");
                if (Directory.Exists(old) && !Directory.Exists(now))
                {
                    Directory.Move(old, now);
                    log("Browser profile: the old engine's folder is now Default");
                }
            }
            catch (Exception e) { log("Browser profile: could not take over the old engine's folder (" + e.Message + ")"); }
        }

        private static string LockProfile(string dataDir)
        {
            for (int i = 1; i <= 8; i++)
            {
                string dir = Path.Combine(dataDir, i == 1 ? "profile" : "profile-" + i);
                try
                {
                    Directory.CreateDirectory(dir);
                    profileLock = new FileStream(Path.Combine(dir, "in-use.lock"), FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
                    if (i > 1) log($"Another game is using the browser profile: this one uses {Path.GetFileName(dir)} (its own logins)");
                    return dir;
                }
                catch (IOException) { }
                catch (UnauthorizedAccessException) { }
            }
            throw new IOException("Too many games are using the browser on this data folder at once.");
        }

        private static void Initialize()
        {
            CheckFiles();
            if (profileLock == null) ProfileDir = LockProfile(DataDir); // else: ours already, from a try that failed
            string profile = ProfileDir;
            MigrateOldProfile(profile);
            StartPageGenerations(profile);
            // From here on a failure can end the whole process instead of throwing: leave a marker (see StartedButNeverRan).
            WriteGuard();

            chromiumTouched = true;
            InstallNativeResolver(CefDir);
            // The helper is a framework-dependent .NET program: let it find the same .NET the game runs on.
            if (IsWindows && string.IsNullOrEmpty(Environment.GetEnvironmentVariable("DOTNET_ROOT")))
            {
                try
                {
                    // ...\dotnet\shared\Microsoft.NETCore.App\10.0.x\  ->  ...\dotnet\
                    var rt = new DirectoryInfo(System.Runtime.InteropServices.RuntimeEnvironment.GetRuntimeDirectory());
                    var root = rt.Parent?.Parent?.Parent;
                    if (root != null && root.GetDirectories("shared").Length > 0)
                        Environment.SetEnvironmentVariable("DOTNET_ROOT", root.FullName);
                }
                catch { }
            }
            if (IsWindows) CefRuntime.Load(CefDir); else CefRuntime.Load();

            var settings = new CefSettings
            {
                WindowlessRenderingEnabled = true,
                MultiThreadedMessageLoop = true,
                NoSandbox = true,
                // Linux: Chromium must leave the process's signal handlers alone. The .NET runtime needs its own (it
                // turns SIGSEGV into NullReferenceException, reaps child processes through SIGCHLD...).
                DisableSignalHandlers = true,
                BrowserSubprocessPath = HelperPath,
                ResourcesDirPath = ResourcesDir,
                LocalesDirPath = LocalesDir,
                RootCachePath = profile,
                // Chromium keeps the profile in "Default" inside the root folder whatever is named here (see MigrateOldProfile).
                CachePath = Path.Combine(profile, "Default"),
                PersistSessionCookies = true,
                Locale = "en-US",
                LogFile = Path.Combine(DataDir, "chromium.log"),
                LogSeverity = CefLogSeverity.Warning,
                BackgroundColor = new CefColor(255, 255, 255, 255),
            };
            if (FirefoxMode) settings.UserAgent = FirefoxUserAgent;
            var app = new IgcCefApp(CefDir);
            string exe = Environment.ProcessPath;
            CefRuntime.Initialize(new CefMainArgs(new[] { string.IsNullOrEmpty(exe) ? "VintageStory" : exe }), settings, app, IntPtr.Zero);
            state = EngineState.Ready;
            log($"Browser engine ready (Chromium {CefRuntime.ChromeRuntimeVersion}, CEF {CefVersion}{(FirefoxMode ? ", says it is Firefox" : "")}{(SafeMode ? ", safe mode: no JavaScript JIT" : "")})");

            // Still running in 20 s (or the game closes normally before that): the engine works on this PC.
            healthyTimer = new Timer(_ => ClearGuard(), null, 20000, Timeout.Infinite);
            AppDomain.CurrentDomain.ProcessExit += (_, __) => ClearGuard();
        }

        /// <summary>Human readable status for the GUI.</summary>
        public static string StatusText()
        {
            switch (state)
            {
                case EngineState.Downloading:
                    return DownloadTotal > 0
                        ? $"Downloading the browser engine: {Progress * 100:0}% of {DownloadTotal / 1048576} MB (only once)"
                        : "Downloading the browser engine (only once)...";
                case EngineState.Extracting: return $"Unpacking the browser engine: {Progress * 100:0}%";
                case EngineState.Starting: return "Starting the browser engine...";
                case EngineState.Failed: return (CanRetry ? "Open the computer again to retry. " : "Restart the game to try again. ") + Error;
                case EngineState.Unsupported: return Error;
                default: return "";
            }
        }
    }

    /// <summary>Other native libraries our assembly imports (OpenAL), resolved to whatever the game already loaded.</summary>
    public static class NativeResolvers
    {
        public static Func<string, IntPtr> Extra = _ => IntPtr.Zero;
        public static IntPtr Resolve(string name) => Extra(name);
    }

    /// <summary>The CefApp for the game (browser) process.</summary>
    public sealed class IgcCefApp : CefApp
    {
        private readonly string cefDir;
        private readonly Handler handler;

        public IgcCefApp(string cefDir)
        {
            this.cefDir = cefDir;
            handler = new Handler(cefDir);
        }

        protected override void OnBeforeCommandLineProcessing(string processType, CefCommandLine commandLine)
        {
            if (!string.IsNullOrEmpty(processType)) return;
            CefFlags.Apply(commandLine);
        }

        protected override CefBrowserProcessHandler GetBrowserProcessHandler() => handler;

        private sealed class Handler : CefBrowserProcessHandler
        {
            private readonly string cefDir;
            public Handler(string cefDir) { this.cefDir = cefDir; }

            protected override void OnContextInitialized()
            {
                // Global preferences exist from here on.
                CefEnvironment.ApplyDnsNow();
                CefEnvironment.ApplyProfileSettings();
            }

            protected override void OnBeforeChildProcessLaunch(CefCommandLine commandLine)
            {
                // The helper needs to know where libcef is before it can do anything, and whom to follow out.
                commandLine.AppendSwitch(CefFlags.CefDirSwitch, cefDir);
                commandLine.AppendSwitch(CefFlags.ParentSwitch, Environment.ProcessId.ToString());
                CefEnvironment.OnChildLaunch(commandLine.GetSwitchValue("type") ?? "", commandLine);
            }

            /// <summary>Another process tried to start a browser on our profile folder: nothing to do here.</summary>
            protected override bool OnAlreadyRunningAppRelaunch(CefCommandLine commandLine, string currentDirectory) => true;
        }
    }

    public static class CefFlags
    {
        public const string CefDirSwitch = "igc-cef-dir";
        public const string ParentSwitch = "igc-parent";
        /// <summary>Page processes only: the file to watch and the number this process was started under.</summary>
        public const string PageFileSwitch = "igc-page-file";
        public const string PageGenerationSwitch = "igc-page-gen";
        public const string PageFileName = "page-generation.txt";
        /// <summary>Page processes only: "firefox" when the browser says it is Firefox (the helper then hides
        /// navigator.userAgentData from pages).</summary>
        public const string IdentitySwitch = "igc-identity";
        /// <summary>How often (ms) a page process looks at the file.</summary>
        public const int PagePollMs = 250;

        /// <summary>
        /// The number is written in place with a fixed width, and both sides open the file shared: a page process
        /// reading at the same moment never blocks the write, and never sees a half-written file as a real number of
        /// another length.
        /// </summary>
        public static bool WritePageGeneration(string file, int generation)
        {
            try
            {
                byte[] text = System.Text.Encoding.ASCII.GetBytes(generation.ToString("D10") + "\n");
                using var f = new FileStream(file, FileMode.OpenOrCreate, FileAccess.Write, FileShare.ReadWrite | FileShare.Delete);
                f.Write(text, 0, text.Length);
                f.SetLength(text.Length);
                return true;
            }
            catch (Exception) { return false; }
        }

        /// <summary>The number in the file, or 0 if it can't be read right now (never a reason to stop).</summary>
        public static int ReadPageGeneration(string file)
        {
            try
            {
                using var f = new FileStream(file, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
                var buf = new byte[16];
                int n = f.Read(buf, 0, buf.Length);
                if (n < 11 || buf[10] != (byte)'\n') return 0;
                int value = 0;
                for (int i = 0; i < 10; i++)
                {
                    if (buf[i] < (byte)'0' || buf[i] > (byte)'9') return 0;
                    value = checked(value * 10 + (buf[i] - '0'));
                }
                return value;
            }
            catch (Exception) { return 0; }
        }

        public static void Apply(CefCommandLine cl)
        {
            // Software rendering: Chromium must not fight the game over the GPU / GL context.
            cl.AppendSwitch("disable-gpu");
            cl.AppendSwitch("disable-gpu-compositing");
            cl.AppendSwitch("disable-gpu-vsync");
            // Videos and music start without needing a click first (it's a screen in a game world).
            cl.AppendSwitch("autoplay-policy", "no-user-gesture-required");
            // CalculateNativeWinOcclusion: Chromium decides an off-screen browser is "covered" while a full-screen game
            // window is in front and stops painting it (pages froze in game on Windows, only navigation repainted).
            cl.AppendSwitch("disable-features", "CalculateNativeWinOcclusion");
            // Firefox mode. Besides the User-Agent text, Chromium names itself in "client hints": Sec-CH-UA request
            // headers and navigator.userAgentData, which Firefox doesn't have at all. Up to Chromium 120 one switch
            // (--disable-features=UserAgentClientHint) turned both off; that switch no longer exists. Now:
            // - WebBrowser takes the headers off every request it sees (NoClientHints),
            // - the helper deletes navigator.userAgentData in every page and frame (IdentitySwitch),
            // - and for what neither reaches (workers, requests made by service workers), this feature makes the
            //   hints empty instead of saying "Chromium" when the user agent was set by us.
            if (CefEnvironment.FirefoxMode)
            {
                string on = cl.GetSwitchValue("enable-features");
                cl.AppendSwitch("enable-features", string.IsNullOrEmpty(on) ? "UACHOverrideBlank" : on + ",UACHOverrideBlank");
            }
            // Never slow a page down for being "in the background": it is always on a screen in the world.
            cl.AppendSwitch("disable-backgrounding-occluded-windows");
            cl.AppendSwitch("disable-renderer-backgrounding");
            cl.AppendSwitch("disable-background-timer-throttling");
            cl.AppendSwitch("disable-extensions");
            // (Safe mode's --js-flags=--jitless goes to each page process as it starts: CefEnvironment.OnChildLaunch.)
            // Windows display scaling (125 %, 150 %...) made Chromium paint bigger than the screen we asked for.
            cl.AppendSwitch("force-device-scale-factor", "1");
            cl.AppendSwitch("no-first-run");
            // Not "enable-begin-frame-scheduling": without an external frame clock Chromium then only repaints on
            // navigation, so typing, hovering and videos never showed (1.0.3 in game: 3 frames in total).
            // Linux: Chromium's zygote forks the helper to make child processes, which a .NET program can't survive.
            if (RuntimeInformation.IsOSPlatform(OSPlatform.Linux)) cl.AppendSwitch("no-zygote");
        }
    }
}
