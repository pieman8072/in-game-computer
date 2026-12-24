using System;
using System.Diagnostics;
using System.Linq;
using System.Threading;
using IngameComputer.Browser;
using Xilium.CefGlue;

namespace IngameComputer.CefHelper
{
    /// <summary>
    /// Chromium runs its renderer, GPU and network parts in child processes. CEF starts this small program for each
    /// one (CefSettings.BrowserSubprocessPath). The game passes where libcef lives with --igc-cef-dir and its own
    /// process id with --igc-parent.
    /// </summary>
    internal static class Program
    {
        private static int Main(string[] args)
        {
            string cefDir = Switch(args, CefFlags.CefDirSwitch);
            if (string.IsNullOrEmpty(cefDir))
            {
                Console.Error.WriteLine("IngameComputer.CefHelper is started by the In-Game Computer mod, not by hand.");
                return 1;
            }
            FollowParent(Switch(args, CefFlags.ParentSwitch));
            FollowPages(Switch(args, CefFlags.PageFileSwitch), Switch(args, CefFlags.PageGenerationSwitch));
            CefEnvironment.InstallNativeResolver(cefDir);
            if (CefEnvironment.IsWindows) CefRuntime.Load(cefDir); else CefRuntime.Load();
            var mainArgs = new CefMainArgs(new[] { "IngameComputer.CefHelper" }.Concat(args).ToArray());
            bool firefox = string.Equals(Switch(args, CefFlags.IdentitySwitch), "firefox", StringComparison.OrdinalIgnoreCase);
            return CefRuntime.ExecuteProcess(mainArgs, new HelperApp(firefox), IntPtr.Zero);
        }

        private static string Switch(string[] args, string name)
        {
            string prefix = "--" + name + "=";
            return args.FirstOrDefault(a => a.StartsWith(prefix))?.Substring(prefix.Length)?.Trim('"');
        }

        /// <summary>
        /// If the game crashes or is killed, Chromium's child processes don't always notice and would stay behind,
        /// holding the browser profile's files. Watch the game's process and leave shortly after it does.
        /// </summary>
        private static void FollowParent(string pidText)
        {
            if (!int.TryParse(pidText, out int pid) || pid <= 0) return;
            Process parent;
            try { parent = Process.GetProcessById(pid); }
            catch (Exception) { return; } // already gone: Chromium's own channel error handling ends us
            var t = new Thread(() =>
            {
                try { parent.WaitForExit(); } catch (Exception) { return; }
                Thread.Sleep(3000);
                Environment.Exit(0);
            }) { IsBackground = true, Name = "igc-parent-watch" };
            t.Start();
        }

        /// <summary>
        /// Page processes only. Safe mode (JavaScript without the JIT) is a start-up flag of this process, so it can't
        /// be changed here afterwards. When the game switches it, it puts a new number in the file; this process was
        /// started under the old number and ends itself, and Chromium starts a new one with the new flag for the page.
        /// Ending has to look like a failure (not exit code 0), or the game is never told that the page is gone.
        /// </summary>
        private static void FollowPages(string file, string generationText)
        {
            if (string.IsNullOrEmpty(file) || !int.TryParse(generationText, out int mine) || mine <= 0) return;
            var t = new Thread(() =>
            {
                while (true)
                {
                    Thread.Sleep(CefFlags.PagePollMs);
                    int now = CefFlags.ReadPageGeneration(file);
                    if (now <= 0 || now == mine) continue;
                    try { Process.GetCurrentProcess().Kill(); } catch (Exception) { }
                    Environment.Exit(3);
                }
            }) { IsBackground = true, Name = "igc-page-watch" };
            t.Start();
        }

        private sealed class HelperApp : CefApp
        {
            private readonly CefRenderProcessHandler pages;
            public HelperApp(bool firefox) { pages = firefox ? new FirefoxPages() : null; }
            protected override CefRenderProcessHandler GetRenderProcessHandler() => pages;
        }

        /// <summary>
        /// Firefox mode (page processes only): Firefox has no navigator.userAgentData, and Chromium's would say
        /// "Chromium". Take it away in every page and frame before any of the page's own scripts run. (Workers can't
        /// be reached from here; there the hints are empty instead, see CefFlags.Apply.)
        /// </summary>
        private sealed class FirefoxPages : CefRenderProcessHandler
        {
            protected override void OnContextCreated(CefBrowser browser, CefFrame frame, CefV8Context context)
            {
                try
                {
                    context.TryEval("delete Navigator.prototype.userAgentData;", "", 1, out CefV8Value result, out CefV8Exception error);
                    result?.Dispose();
                    error?.Dispose();
                }
                catch (Exception) { }
            }
        }
    }
}
