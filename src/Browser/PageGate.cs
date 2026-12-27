using System;
using System.Collections.Generic;

namespace IngameComputer.Browser
{
    /// <summary>What this player's browser does with an address the server put on a screen.</summary>
    public enum PageVerdict
    {
        /// <summary>Load it.</summary>
        Load,
        /// <summary>Show a notice; the player can click it to load the page.</summary>
        Ask,
        /// <summary>An address in the player's own network that the player didn't ask for: a notice, no click-through.</summary>
        LocalOnly,
        /// <summary>Not a web address at all: never loaded.</summary>
        Refuse,
    }

    /// <summary>
    /// The player's own safety decisions about pages, made on the player's PC. The server only says which address a
    /// screen shows; a server (or another player through it) can be wrong or hostile, so nothing here believes what the
    /// server says about who opened a page. "My own page" means: this game sent the request for exactly that address.
    /// Thread-safe (the browser asks from its own thread). No Vintage Story references.
    /// </summary>
    public sealed class PageGate
    {
        private const int MaxOwn = 256;

        private readonly object sync = new object();
        private readonly HashSet<string> own = new HashSet<string>();
        private readonly Queue<string> ownOrder = new Queue<string>();
        private readonly HashSet<string> approvedHosts = new HashSet<string>();
        private string[] trustedHosts = new string[0];

        /// <summary>Ask before loading pages this player didn't open (client setting).</summary>
        public volatile bool AskBeforeOthersPages = true;
        /// <summary>Refuse link shorteners (client setting).</summary>
        public volatile bool BlockLinkShorteners = true;
        /// <summary>
        /// The player is alone in this world (single player, not opened to others) and chose to trust everything
        /// there: every address is their own.
        /// </summary>
        public volatile bool Alone;

        /// <summary>The player's own list of sites that always load (hosts as typed; subdomains included).</summary>
        public void SetTrustedHosts(IEnumerable<string> hosts)
        {
            var list = new List<string>();
            if (hosts != null)
                foreach (string h in hosts)
                {
                    string e = UrlRules.HostEntry(h);
                    if (e.StartsWith("www.")) e = e.Substring(4);
                    if (e.Length > 0) list.Add(e);
                }
            lock (sync) trustedHosts = list.ToArray();
        }

        /// <summary>This player asked for exactly this address (typed it, pressed Home, or browsed there from their own page).</summary>
        public void NoteOwn(string url)
        {
            string page = UrlRules.Loadable(url);
            if (page == null || page == "about:blank") return;
            lock (sync)
            {
                if (!own.Add(page)) return;
                ownOrder.Enqueue(page);
                while (ownOrder.Count > MaxOwn) own.Remove(ownOrder.Dequeue());
            }
        }

        public bool IsOwn(string url)
        {
            string page = UrlRules.Loadable(url);
            if (page == null) return false;
            lock (sync) return own.Contains(page);
        }

        /// <summary>The player clicked a waiting page: its site loads without asking for the rest of this game session.</summary>
        public void ApproveSite(string url)
        {
            string host = UrlRules.Host(url);
            if (host.Length == 0 || UrlRules.IsLocalHost(host)) return;
            lock (sync) approvedHosts.Add(host);
        }

        /// <summary>Is the address's site on the player's own always-load list?</summary>
        public bool OnTrustedList(string url)
        {
            string host = UrlRules.Host(url);
            if (host.Length == 0) return false;
            lock (sync)
            {
                foreach (string h in trustedHosts)
                    if (host == h || host.EndsWith("." + h)) return true;
            }
            return false;
        }

        private bool Approved(string url)
        {
            string host = UrlRules.Host(url);
            lock (sync) return host.Length > 0 && approvedHosts.Contains(host);
        }

        /// <summary>
        /// Decide about an address that arrived from the server. <paramref name="page"/> is what to load for
        /// <see cref="PageVerdict.Load"/> (the canonical address, never the server's own spelling), and what a click
        /// would load for <see cref="PageVerdict.Ask"/>.
        /// </summary>
        public PageVerdict Judge(string serverUrl, out string page)
        {
            page = UrlRules.Loadable(serverUrl);
            if (page == null) return PageVerdict.Refuse;
            if (page == "about:blank") return PageVerdict.Load;
            if (Alone) return PageVerdict.Load;
            if (IsOwn(page)) return PageVerdict.Load;
            if (OnTrustedList(page)) return PageVerdict.Load;
            // Someone else's choice from here on.
            if (UrlRules.IsLocalAddress(page)) return PageVerdict.LocalOnly;
            if (!AskBeforeOthersPages) return PageVerdict.Load;
            return Approved(page) ? PageVerdict.Load : PageVerdict.Ask;
        }

        /// <summary>
        /// May a running page go to <paramref name="url"/> (link, script, redirect, the first load)? Asked on the
        /// browser's thread for every main-frame navigation.
        /// </summary>
        /// <param name="mine">The screen's current page is one this player asked for.</param>
        /// <param name="driving">This player is using the screen right now (window open, or touched it lately).</param>
        /// <param name="userGesture">The page says a click or key press started this navigation.</param>
        /// <param name="afterClick">The player really clicked or typed on the page a moment ago (see <see cref="ClickWindow"/>).</param>
        /// <param name="from">The address the page is on now.</param>
        public bool MayNavigate(string url, bool mine, bool driving, bool userGesture, bool afterClick = false, string from = null)
        {
            if (!UrlRules.IsBrowsable(url)) return false;
            if (!IsWeb(url)) return true;                       // our notice pages (data:), about:blank, blob:
            if (BlockLinkShorteners && UrlRules.IsLinkShortener(url)) return false;
            if (Alone || mine) return true;
            if (OnTrustedList(url)) return true;
            if (UrlRules.IsLocalAddress(url)) return driving && userGesture;   // only the player's own click goes into their network
            if (!AskBeforeOthersPages || Approved(url)) return true;
            // An unknown site: only where the player goes themselves. A page that jumps there by itself asks first.
            return driving && (userGesture || afterClick || UrlRules.SameSite(url, from));
        }

        /// <summary>
        /// Must the name in this address be looked up before anything is asked of it (<see cref="HostCheck"/>)? A public
        /// name can lead to an address in the player's own network. Not for pages the player asked for or trusts, and
        /// not for hosts written as an IP address, which <see cref="UrlRules.IsLocalAddress"/> already judged.
        /// </summary>
        public bool NeedsHostCheck(string url, bool mine)
        {
            if (!IsWeb(url) || Alone || mine || OnTrustedList(url)) return false;
            return !UrlRules.IsIpAddress(url);
        }

        /// <summary>Why <see cref="MayNavigate"/> said no, for the notice the screen shows instead.</summary>
        public PageVerdict WhyBlocked(string url)
        {
            if (!UrlRules.IsBrowsable(url) || !IsWeb(url)) return PageVerdict.Refuse;
            if (UrlRules.IsLocalAddress(url)) return PageVerdict.LocalOnly;
            return PageVerdict.Ask;
        }

        private static bool IsWeb(string url) =>
            url.StartsWith("http://", StringComparison.OrdinalIgnoreCase) || url.StartsWith("https://", StringComparison.OrdinalIgnoreCase);
    }
}
