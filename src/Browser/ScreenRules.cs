using System;
using System.Collections.Generic;
using System.Linq;

namespace IngameComputer.Browser
{
    /// <summary>
    /// How often one player may change things on computers (server side). Generous for a person, whose game sends at most
    /// a few changes a second; every change goes out to all players nearby, for a wall once per panel.
    /// </summary>
    public sealed class PacketLimit
    {
        private const double PerSecond = 10, AtOnce = 30;
        private readonly Dictionary<string, (double left, long ms)> players = new Dictionary<string, (double, long)>();

        public bool Allow(string player, long now)
        {
            player ??= "";
            double left = AtOnce;
            if (players.TryGetValue(player, out var p)) left = Math.Min(AtOnce, p.left + Math.Max(0, now - p.ms) * PerSecond / 1000);
            bool ok = left >= 1;
            players[player] = (ok ? left - 1 : left, now);
            return ok;
        }
    }

    /// <summary>
    /// Chromium keeps one zoom per site for all screens together. Screens of different sizes that show the same site must
    /// agree on one, or each page load changes the others: the screen in use decides, otherwise it stays as it is.
    /// </summary>
    public static class SharedZoom
    {
        public struct Screen
        {
            public string Host;
            /// <summary>The zoom this screen would like, and the one it has.</summary>
            public double Own, Current;
            public bool InUse;
        }

        /// <summary>The zoom for each screen. <paramref name="screens"/>: the nearest first.</summary>
        public static double[] Agree(IReadOnlyList<Screen> screens)
        {
            var zoom = screens.Select(s => s.Own).ToArray();
            for (int i = 0; i < zoom.Length; i++)
            {
                string host = screens[i].Host;
                if (string.IsNullOrEmpty(host)) continue;
                var same = screens.Where(s => s.Host == host).ToList();
                double now = same[0].Current;
                bool settled = same.All(s => Near(s.Current, now)) && same.Any(s => Near(s.Own, now));
                zoom[i] = same.Any(s => s.InUse) ? same.First(s => s.InUse).Own : settled ? now : same[0].Own;
            }
            return zoom;
        }

        public static bool Near(double a, double b) => Math.Abs(a - b) < 1e-6;
    }
}
