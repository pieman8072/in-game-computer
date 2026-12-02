using System;
using System.Linq;
using IngameComputer.Browser;
using Xilium.CefGlue;

namespace IngameComputer.CefHelper
{
    /// <summary>
    /// Chromium runs its renderer, GPU and network parts in child processes. CEF starts this small program for each
    /// one (CefSettings.BrowserSubprocessPath). The game passes where libcef lives with --igc-cef-dir.
    /// </summary>
    internal static class Program
    {
        private static int Main(string[] args)
        {
            string prefix = "--" + CefFlags.CefDirSwitch + "=";
            string cefDir = args.FirstOrDefault(a => a.StartsWith(prefix))?.Substring(prefix.Length)?.Trim('"');
            if (string.IsNullOrEmpty(cefDir))
            {
                Console.Error.WriteLine("IngameComputer.CefHelper is started by the In-Game Computer mod, not by hand.");
                return 1;
            }
            CefEnvironment.InstallNativeResolver(cefDir);
            if (CefEnvironment.IsWindows) CefRuntime.Load(cefDir); else CefRuntime.Load();
            var mainArgs = new CefMainArgs(new[] { "IngameComputer.CefHelper" }.Concat(args).ToArray());
            return CefRuntime.ExecuteProcess(mainArgs, new HelperApp(), IntPtr.Zero);
        }

        private sealed class HelperApp : CefApp { }
    }
}
