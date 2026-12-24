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
            CefEnvironment.InstallNativeResolver(cefDir);
            if (CefEnvironment.IsWindows) CefRuntime.Load(cefDir); else CefRuntime.Load();
            var mainArgs = new CefMainArgs(new[] { "IngameComputer.CefHelper" }.Concat(args).ToArray());
            return CefRuntime.ExecuteProcess(mainArgs, new HelperApp(), IntPtr.Zero);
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

        private sealed class HelperApp : CefApp { }
    }
}
