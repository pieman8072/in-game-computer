using System;
using System.Collections.Generic;
using System.Net;
using System.Threading;
using Xilium.CefGlue;

namespace IngameComputer.Browser
{
    /// <summary>Where the name in an address leads.</summary>
    public enum HostAnswer
    {
        /// <summary>To the internet.</summary>
        Public,
        /// <summary>To the player's own PC or home network (at least one of its addresses does).</summary>
        Local,
        /// <summary>No answer, no usable answer, or none in time.</summary>
        Unknown,
    }

    /// <summary>
    /// Looks a site's name up before a page someone else chose is loaded: a name like "nice-site.example" can be set to
    /// lead to 192.168.1.1. Never blocks: the answer comes on another thread, at the latest after <see cref="LimitMs"/>.
    /// Whatever isn't clearly public must not be opened.
    /// </summary>
    public static class HostCheck
    {
        /// <summary>How long a lookup may take. Until then the page isn't contacted and the screen keeps what it shows.</summary>
        public static int LimitMs = 4000;

        /// <summary>Does the lookup: (site address, answer: found, IP addresses). Tests put their own here.</summary>
        public static Action<string, Action<bool, IEnumerable<string>>> Resolver = AskChromium;

        public static HostAnswer Judge(bool found, IEnumerable<string> addresses)
        {
            if (!found || addresses == null) return HostAnswer.Unknown;
            bool any = false, unclear = false;
            foreach (string a in addresses)
            {
                any = true;
                if (!IPAddress.TryParse(a, out IPAddress ip)) unclear = true;
                else if (UrlRules.IsLocalIp(ip)) return HostAnswer.Local;
            }
            return any && !unclear ? HostAnswer.Public : HostAnswer.Unknown;
        }

        /// <summary>Look the address's site up; <paramref name="done"/> is called exactly once, on any thread.</summary>
        public static void Look(string url, Action<HostAnswer> done)
        {
            int finished = 0;
            Timer limit = null;
            void Finish(HostAnswer answer)
            {
                if (Interlocked.Exchange(ref finished, 1) != 0) return;
                limit?.Dispose();
                try { done(answer); } catch (Exception) { }
            }
            string site = UrlRules.Site(url);
            if (site == null) { Finish(HostAnswer.Unknown); return; }
            limit = new Timer(_ => Finish(HostAnswer.Unknown), null, LimitMs, Timeout.Infinite);
            try { Resolver(site, (found, addresses) => Finish(Judge(found, addresses))); }
            catch (Exception) { Finish(HostAnswer.Unknown); }
        }

        /// <summary>Chromium's own lookup, so the DNS setting counts and the page load right after gets the same answer.</summary>
        private static void AskChromium(string site, Action<bool, IEnumerable<string>> answer) =>
            CefRequestContext.GetGlobalContext().ResolveHost(site, new Answer(answer));

        private sealed class Answer : CefResolveCallback
        {
            private readonly Action<bool, IEnumerable<string>> answer;
            public Answer(Action<bool, IEnumerable<string>> answer) { this.answer = answer; }
            protected override void OnResolveCompleted(CefErrorCode result, string[] resolvedIps) => answer(result == CefErrorCode.None, resolvedIps);
        }
    }
}
