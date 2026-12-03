using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Net.Http;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;
using Xilium.CefGlue;

namespace IngameComputer.Browser
{
    public enum EngineState { NotStarted, Downloading, Extracting, Starting, Ready, Failed, Unsupported }

    /// <summary>
    /// Owns the one Chromium (CEF) runtime of this process: downloads the matching CEF build from nuget.org on first use,
    /// unpacks the helper subprocess and starts CEF. CEF can only be started once per process, so this is static and
    /// survives leaving and re-joining worlds. Has no Vintage Story references (CI tests it outside the game).
    /// </summary>
    public static class CefEnvironment
    {
        /// <summary>CEF build the bindings (CefGlue, pinned in tools/fetch_cefglue.sh) were generated for.</summary>
        public const string CefVersion = "120.1.8";

        private static readonly object sync = new object();
        private static volatile EngineState state = EngineState.NotStarted;
        private static Action<string> log = _ => { };

        public static EngineState State => state;
        /// <summary>0..1 while downloading or extracting.</summary>
        public static volatile float Progress;
        public static long DownloadBytes, DownloadTotal;
        public static string Error { get; private set; }

        /// <summary>Folder with libcef, its resources and locales, once ready.</summary>
        public static string CefDir { get; private set; }
        public static string ResourcesDir { get; private set; }
        public static string LocalesDir { get; private set; }
        public static string HelperPath { get; private set; }
        public static string DataDir { get; private set; }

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

        private sealed class ActionTask : CefTask
        {
            private readonly Action action;
            public ActionTask(Action action) { this.action = action; }
            protected override void Execute() => action();
        }

        /// <summary>Safe mode: V8 without its JIT compilers (--jitless). Most real Chromium attacks go through the JIT. Read once at start.</summary>
        public static bool SafeMode;
        /// <summary>Whether the running engine started in safe mode.</summary>
        public static bool RunningSafeMode { get; private set; }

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

        /// <summary>The nuget.org package holding the native CEF files for this platform.</summary>
        public static string PackageId => Rid switch
        {
            "win-x64" => "chromiumembeddedframework.runtime.win-x64",
            "linux-x64" => "cef.redist.linux64",
            _ => null
        };

        /// <summary>Extra packages: on Windows the locale files (.pak) ship separately in CefSharp's base package.</summary>
        public static string[] ExtraPackageIds => Rid == "win-x64" ? new[] { "chromiumembeddedframework.runtime" } : new string[0];

        public static string PackageUrl(string id, string version) =>
            $"https://api.nuget.org/v3-flatcontainer/{id.ToLowerInvariant()}/{version}/{id.ToLowerInvariant()}.{version}.nupkg";

        public static bool IsWindows => RuntimeInformation.IsOSPlatform(OSPlatform.Windows);
        public static string LibCefName => IsWindows ? "libcef.dll" : "libcef.so";
        public static string HelperFileName => IsWindows ? "IngameComputer.CefHelper.exe" : "IngameComputer.CefHelper";

        /// <summary>
        /// Start getting CEF ready in the background. Safe to call often: only the first call does anything.
        /// </summary>
        /// <param name="dataDir">Our folder for CEF files, the helper and the browser profile.</param>
        /// <param name="installHelper">Writes the helper subprocess files for <see cref="Rid"/> into the given folder.</param>
        /// <param name="runOnMainThread">CEF must be initialised on the game's main thread.</param>
        public static void Begin(string dataDir, Action<string> installHelper, Action<Action> runOnMainThread, Action<string> logger)
        {
            lock (sync)
            {
                if (state != EngineState.NotStarted) return;
                log = logger ?? (_ => { });
                DataDir = dataDir;
                if (Rid == null || PackageId == null)
                {
                    Fail(EngineState.Unsupported, $"The web browser needs 64-bit Windows or Linux (this is {RuntimeInformation.OSDescription}, {RuntimeInformation.ProcessArchitecture}).");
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
                    string helperDir = Path.Combine(dataDir, "helper", HelperStamp());
                    if (!File.Exists(Path.Combine(helperDir, HelperFileName)))
                    {
                        Directory.CreateDirectory(helperDir);
                        installHelper(helperDir);
                    }
                    HelperPath = Path.Combine(helperDir, HelperFileName);
                    if (!File.Exists(HelperPath)) throw new FileNotFoundException("Browser helper was not unpacked", HelperPath);
                    if (!IsWindows) TryMakeExecutable(HelperPath);

                    state = EngineState.Starting;
                    runOnMainThread(() =>
                    {
                        try { Initialize(); }
                        catch (Exception e) { Fail(EngineState.Failed, "Starting the browser engine failed: " + e.Message); log(e.ToString()); }
                    });
                }
                catch (Exception e)
                {
                    Fail(EngineState.Failed, "Getting the browser engine failed: " + e.Message);
                    log(e.ToString());
                }
            });
        }

        private static string HelperStamp()
        {
            // New helper folder whenever the mod's assembly changes, so updates never run an old helper.
            var asm = typeof(CefEnvironment).Assembly;
            return (asm.GetName().Version?.ToString() ?? "0") + "-" + asm.ManifestModule.ModuleVersionId.ToString("N").Substring(0, 8);
        }

        private static void Fail(EngineState s, string message)
        {
            Error = message;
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
                foreach (string id in new[] { PackageId }.Concat(ExtraPackageIds))
                {
                    string url = PackageUrl(id, CefVersion);
                    log($"Downloading the browser engine (Chromium {CefVersion}) from {url}");
                    state = EngineState.Downloading;
                    Progress = 0;
                    Download(url, tmp);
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

        private static void Download(string url, string target)
        {
            using var http = new HttpClient { Timeout = TimeSpan.FromMinutes(30) };
            http.DefaultRequestHeaders.UserAgent.ParseAdd("IngameComputer-VintageStoryMod/1.0");
            using var resp = http.GetAsync(url, HttpCompletionOption.ResponseHeadersRead).GetAwaiter().GetResult();
            resp.EnsureSuccessStatusCode();
            DownloadTotal = resp.Content.Headers.ContentLength ?? 0;
            DownloadBytes = 0;
            using var src = resp.Content.ReadAsStreamAsync().GetAwaiter().GetResult();
            using var dst = File.Create(target);
            var buf = new byte[1 << 16];
            int n;
            while ((n = src.Read(buf, 0, buf.Length)) > 0)
            {
                dst.Write(buf, 0, n);
                DownloadBytes += n;
                if (DownloadTotal > 0) Progress = (float)DownloadBytes / DownloadTotal;
            }
        }

        /// <summary>Unpack only the native runtime files (skips NuGet metadata). Folder layout inside is kept.</summary>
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
                    // CefSharp's base package carries x86/x64/arm64 copies: keep only ours.
                    if (name.StartsWith("CEF/win-") && !name.StartsWith("CEF/" + Rid + "/")) continue;
                    string outPath = Path.GetFullPath(Path.Combine(tmpDir, name));
                    if (!outPath.StartsWith(Path.GetFullPath(tmpDir) + Path.DirectorySeparatorChar)) continue; // zip-slip guard
                    Directory.CreateDirectory(Path.GetDirectoryName(outPath));
                    e.ExtractToFile(outPath, true);
                }
            }
        }

        /// <summary>Find libcef, the .pak resources and the locales folder wherever the package keeps them.</summary>
        public static void Locate(string cefRoot)
        {
            string lib = Directory.EnumerateFiles(cefRoot, LibCefName, SearchOption.AllDirectories).FirstOrDefault()
                ?? throw new FileNotFoundException($"{LibCefName} not found in {cefRoot}");
            CefDir = Path.GetDirectoryName(lib);
            string res = Directory.EnumerateFiles(cefRoot, "resources.pak", SearchOption.AllDirectories).FirstOrDefault();
            ResourcesDir = res != null ? Path.GetDirectoryName(res) : CefDir;
            var locs = Directory.EnumerateFiles(cefRoot, "en-US.pak", SearchOption.AllDirectories).ToList();
            string loc = locs.FirstOrDefault(p => p.Replace('\\', '/').Contains("/" + Rid + "/")) ?? locs.FirstOrDefault();
            LocalesDir = loc != null ? Path.GetDirectoryName(loc) : Path.Combine(ResourcesDir, "locales");

            // Chromium looks for icudtl.dat and the V8 snapshots next to libcef.
            foreach (string f in new[] { "icudtl.dat", "snapshot_blob.bin", "v8_context_snapshot.bin" })
            {
                string at = Path.Combine(CefDir, f);
                if (File.Exists(at)) continue;
                string found = Directory.EnumerateFiles(cefRoot, f, SearchOption.AllDirectories).FirstOrDefault();
                if (found != null) File.Copy(found, at);
            }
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

        private static void Initialize()
        {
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

            string profile = Path.Combine(DataDir, "profile");
            Directory.CreateDirectory(profile);
            var settings = new CefSettings
            {
                WindowlessRenderingEnabled = true,
                MultiThreadedMessageLoop = true,
                NoSandbox = true,
                BrowserSubprocessPath = HelperPath,
                ResourcesDirPath = ResourcesDir,
                LocalesDirPath = LocalesDir,
                RootCachePath = profile,
                CachePath = Path.Combine(profile, "default"),
                PersistSessionCookies = true,
                Locale = "en-US",
                LogFile = Path.Combine(DataDir, "chromium.log"),
                LogSeverity = CefLogSeverity.Warning,
                BackgroundColor = new CefColor(255, 255, 255, 255),
            };
            if (FirefoxMode) settings.UserAgent = FirefoxUserAgent;
            RunningSafeMode = SafeMode;
            var app = new IgcCefApp(CefDir);
            string exe = Environment.ProcessPath;
            CefRuntime.Initialize(new CefMainArgs(new[] { string.IsNullOrEmpty(exe) ? "VintageStory" : exe }), settings, app, IntPtr.Zero);
            state = EngineState.Ready;
            log($"Browser engine ready (Chromium {CefRuntime.ChromeVersion}{(FirefoxMode ? ", says it is Firefox" : "")}{(SafeMode ? ", safe mode: no JavaScript JIT" : "")})");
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
                case EngineState.Failed:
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
            }

            protected override void OnBeforeChildProcessLaunch(CefCommandLine commandLine)
            {
                // The helper needs to know where libcef is before it can do anything.
                commandLine.AppendSwitch(CefFlags.CefDirSwitch, cefDir);
            }
        }
    }

    public static class CefFlags
    {
        public const string CefDirSwitch = "igc-cef-dir";

        public static void Apply(CefCommandLine cl)
        {
            // Software rendering: Chromium must not fight the game over the GPU / GL context.
            cl.AppendSwitch("disable-gpu");
            cl.AppendSwitch("disable-gpu-compositing");
            cl.AppendSwitch("disable-gpu-vsync");
            // Videos and music start without needing a click first (it's a screen in a game world).
            cl.AppendSwitch("autoplay-policy", "no-user-gesture-required");
            // CEF 120 crashes on some YouTube pages without this (chromiumembedded/cef#3643, same fix as CefGlue).
            // CalculateNativeWinOcclusion: Chromium decides an off-screen browser is "covered" while a full-screen game
            // window is in front and stops painting it (pages froze in game on Windows, only navigation repainted).
            // Firefox mode: also no Sec-CH-UA headers / navigator.userAgentData, which would still say "Chromium".
            cl.AppendSwitch("disable-features", "FirstPartySets,CalculateNativeWinOcclusion" + (CefEnvironment.FirefoxMode ? ",UserAgentClientHint" : ""));
            // Never slow a page down for being "in the background": it is always on a screen in the world.
            cl.AppendSwitch("disable-backgrounding-occluded-windows");
            cl.AppendSwitch("disable-renderer-backgrounding");
            cl.AppendSwitch("disable-background-timer-throttling");
            cl.AppendSwitch("disable-extensions");
            // Safe mode: no JavaScript JIT in the page processes (passed on to every renderer).
            if (CefEnvironment.SafeMode) cl.AppendSwitch("js-flags", "--jitless");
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
