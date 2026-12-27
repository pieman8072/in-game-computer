using System;

namespace IngameComputer.Browser
{
    /// <summary>
    /// Checks of the address rules and the page gate that need neither a game nor a browser. The server self-test
    /// runs them inside the game, the CI browser test runs them on Windows and Linux. No Vintage Story references.
    /// </summary>
    public static partial class SafetyChecks
    {
        /// <param name="check">(name, passed, detail shown on failure)</param>
        public static void Run(Action<string, bool, string> check)
        {
            Addresses(check);
            SearchesAndLongLinks(check);
            LocalAddresses(check);
            Gate(check);
            Lookups(check);
            Screens(check);
            SmallRules(check);
            DamagedSettings(check);
        }

        private static void Addresses(Action<string, bool, string> check)
        {
            void Canon(string input, string expected)
            {
                string got = UrlRules.Canonical(input);
                check($"address {Show(input)} is read as {expected ?? "not a web address"}", got == expected, got ?? "not a web address");
            }
            Canon("https://example.com", "https://example.com/");
            Canon("HTTPS://EXAMPLE.COM:443/a b", "https://example.com/a%20b");
            Canon("https://example.com:8443/x?y=1#z", "https://example.com:8443/x?y=1#z");
            // The part before "@" is not the site: only the real host is kept.
            Canon("https://youtube.com@evil.example/", "https://evil.example/");
            Canon("https://b\u00fccher.de/", "https://xn--bcher-kva.de/");
            // Look-alike spellings a browser would quietly turn into something else.
            Canon("https://\uFF39\uFF2F\uFF35\uFF34\uFF35\uFF22\uFF25.com/", "https://youtube.com/");
            Canon("https://\uFF11\uFF12\uFF17.\uFF10.\uFF10.\uFF11/", "https://127.0.0.1/");
            Canon("http://2130706433/", "http://127.0.0.1/");
            Canon("http://0x7f.1/", "http://127.0.0.1/");
            Canon("http://[::FFFF:C0A8:0101]/", "http://[::ffff:192.168.1.1]/");
            // Spellings that two programs could read as two different sites are refused outright.
            Canon("https://evil.example\\@youtube.com/", null);
            Canon("https://evil.example\uFF0F.youtube.com/", null);
            Canon("https://evil.example\uFF03.youtube.com/", null);
            Canon("https://youtube.com%2eevil.example/", null);
            Canon("https://youtube.com\t.evil.example/", null);
            Canon("http://256.1.1.1/", null);
            Canon("http://1.2.3.4.5/", null);
            Canon("https://example.com:0/", null);
            // Not web pages.
            foreach (string s in new[] { "file:///etc/passwd", "chrome://version/", "javascript:alert(1)", "data:text/html,hi", "ftp://example.com/", "steam://run/1", "about:blank", "", null })
                Canon(s, null);

            foreach (string s in new[] { "https://example.com/", "http://192.168.1.1/", "about:blank" })
                check($"a server may put {s} on a screen (as far as the address goes)", UrlRules.Loadable(s) != null, "refused");
            foreach (string s in new[] { "file:///C:/Windows/win.ini", "chrome://settings/", "data:text/html,<script>1</script>", "javascript:1", "about:version", "view-source:https://example.com/", "blob:https://example.com/1", "ms-settings:display" })
                check($"a server can never put {s} on a screen", UrlRules.Loadable(s) == null, UrlRules.Loadable(s));

            foreach (string s in new[] { "https://example.com/", "data:text/html,notice", "about:blank", "blob:https://example.com/1-2" })
                check($"the browser itself may open {s}", UrlRules.IsBrowsable(s), "refused");
            foreach (string s in new[] { "file:///etc/passwd", "chrome://quit/", "chrome://inducebrowsercrashforrealz/", "devtools://devtools/", "view-source:https://example.com/", "steam://run/1", "ms-msdt:/id", "blob:file:///x", "about:version", "chrome-extension://abc/x.html" })
                check($"the browser itself never opens {s}", !UrlRules.IsBrowsable(s), "allowed");

            check("host of an address", UrlRules.Host("https://WWW.Example.com./x") == "www.example.com", UrlRules.Host("https://WWW.Example.com./x"));
            check("host of something that isn't a web address is empty", UrlRules.Host("data:text/html,hi") == "" && UrlRules.Host("nonsense") == "", "");
            check("a host typed into a list", UrlRules.HostEntry(" YouTube.com ") == "youtube.com" && UrlRules.HostEntry("https://www.Example.com/x") == "www.example.com", UrlRules.HostEntry(" YouTube.com "));
        }

        private static void SearchesAndLongLinks(Action<string, bool, string> check)
        {
            foreach (string s in new[] { "site:reddit.com vintage story", "site:reddit.com", "define: quern", "error: file not found", "10:30 train", "Dr. Who: episode 1", "note:" })
            {
                string got = UrlRules.Normalize(s);
                check($"'{s}' is searched for", got == UrlRules.Canonical("https://duckduckgo.com/?q=" + Uri.EscapeDataString(s)), got ?? "refused");
            }
            foreach (string s in new[] { "javascript:alert(1)", "JavaScript: alert(1)", "vbscript:x", "file:c", "file:///etc/passwd", "chrome://settings", "chrome:settings", "data:text/html,hi",
                "blob:https://example.com/1", "about:config", "view-source:example.com", "steam://run/1", "ftp://example.com/", "C:\\Windows", "c:/windows", "me:secret@example.com", "mailto:me@example.com" })
                check($"'{s}' is refused, and not sent to a search site", UrlRules.Normalize(s) == null, UrlRules.Normalize(s));
            check("host:port still works", UrlRules.Normalize("localhost:8080") == "https://localhost:8080/" && UrlRules.Normalize("example.com:8443/x") == "https://example.com:8443/x", UrlRules.Normalize("example.com:8443/x"));

            string tail = "/login?x=" + new string('a', 5000);
            string longLink = "https://accounts.example.com" + tail;
            check("a page may go to a very long address", UrlRules.IsBrowsable(longLink) && UrlRules.Host(longLink) == "accounts.example.com", UrlRules.Host(longLink));
            check("but it is not one to type, save or share", UrlRules.Canonical(longLink) == null && UrlRules.Loadable(longLink) == null, "");
            check("its site is", UrlRules.Site("https://me@Accounts.Example.com:8443" + tail) == "https://accounts.example.com:8443/", UrlRules.Site("https://me@Accounts.Example.com:8443" + tail));
            check("there is still a limit", !UrlRules.IsBrowsable("https://example.com/" + new string('a', UrlRules.MaxLinkLength)), "no limit");
            check("the length hides nothing: local addresses", UrlRules.IsLocalAddress("http://192.168.1.1" + tail) && !UrlRules.IsLocalAddress(longLink), "");
            check("the length hides nothing: short links", UrlRules.IsLinkShortener("https://bit.ly" + tail), "");
            check("nor other kinds of address", !UrlRules.IsBrowsable("file:///" + new string('a', 5000)), "");
            var g = new PageGate();
            check("a long address asks like any other", !g.MayNavigate(longLink, false, true, false) && g.MayNavigate(longLink, false, true, true)
                && !g.MayNavigate("http://192.168.1.1" + tail, false, true, false) && !g.MayNavigate("https://bit.ly" + tail, true, true, true), "");
        }

        private static void LocalAddresses(Action<string, bool, string> check)
        {
            foreach (string s in new[]
            {
                "http://localhost/", "http://localhost:8096/web", "https://LOCALHOST./", "http://127.0.0.1/", "http://127.9.9.9:8080/",
                "http://0.0.0.0/", "http://10.0.0.5/", "http://172.16.0.1/", "http://172.31.255.254/", "http://192.168.1.1/admin",
                "http://169.254.169.254/latest/meta-data", "http://100.64.0.1/", "http://[::1]/", "http://[fe80::1]/", "http://[fd12:3456::1]/",
                "http://[::ffff:10.0.0.1]/", "http://2130706433/", "http://0x7f.0.0.1/", "http://017700000001/", "https://\uFF11\uFF19\uFF12.168.1.1/",
                "http://router/", "http://nas.local/", "http://printer.lan/", "http://fritz.box/", "http://pc.home.arpa/", "http://app.localhost/",
            })
                check($"{Show(s)} is an address in the player's own network", UrlRules.IsLocalAddress(s), "counted as public");
            foreach (string s in new[]
            {
                "https://example.com/", "https://www.youtube.com/watch?v=x", "http://1.1.1.1/", "http://8.8.8.8/", "http://172.32.0.1/",
                "http://192.169.1.1/", "http://100.128.0.1/", "http://[2001:4860:4860::8888]/", "https://localhost.example.com/", "https://my-lan.example/",
                "about:blank",
            })
                check($"{s} is a public address", !UrlRules.IsLocalAddress(s), "counted as local");

            // Frames inside a page (addresses as Chromium spells them).
            foreach (string s in new[]
            {
                "http://192.168.1.1/", "http://127.0.0.1:8080/x?y#z", "https://user:pw@10.0.0.5:8443/", "http://[::1]/", "http://[fe80::1]:81/a",
                "http://localhost:3000/", "http://router/", "http://nas.local/x", "HTTP://192.168.1.1", "http://192.168.1.1?x", "http://192.168.1.1#x",
                "http://[::1", "http:///x",
            })
                check($"a frame to {s} counts as the player's own network", UrlRules.IsLocalWebAddress(s), "counted as public");
            foreach (string s in new[]
            {
                "https://example.com/", "https://www.youtube.com/embed/x?origin=http://192.168.1.1/", "https://example.com/#http://127.0.0.1/",
                "https://example.com:8443/127.0.0.1", "https://192.168.1.1.example.com/", "https://[2001:4860:4860::8888]/", "http://8.8.8.8/",
                "data:text/html,http://127.0.0.1/", "about:blank", "about:srcdoc", "blob:https://example.com/0b8a", "", null,
                "https://example.com/?q=" + new string('a', 5000),
            })
                check($"a frame to {(s == null ? "(nothing)" : s.Length > 80 ? s.Substring(0, 80) + "..." : s)} is not refused for being local", !UrlRules.IsLocalWebAddress(s), "counted as local");
        }

        private static void Gate(Action<string, bool, string> check)
        {
            const string site = "https://example.org/page";
            var g = new PageGate();
            g.SetTrustedHosts(new[] { "YouTube.com", "https://www.wikipedia.org/" });

            PageVerdict V(string url) => g.Judge(url, out _);
            check("a page nobody here asked for waits for a click", V(site) == PageVerdict.Ask, V(site).ToString());
            check("a site on the player's own list loads", V("https://music.youtube.com/x") == PageVerdict.Load && V("https://en.wikipedia.org/") == PageVerdict.Load, "");
            check("a look-alike of a listed site does not", V("https://notyoutube.com/") == PageVerdict.Ask && V("https://youtube.com.evil.example/") == PageVerdict.Ask, "");
            check("the part before @ can't borrow a listed site's name", V("https://youtube.com@evil.example/") == PageVerdict.Ask, V("https://youtube.com@evil.example/").ToString());
            g.Judge("https://youtube.com@evil.example/", out string shown);
            check("what would load is the real site's address", shown == "https://evil.example/", shown);
            check("about:blank loads", V("about:blank") == PageVerdict.Load, "");
            foreach (string s in new[] { "file:///etc/passwd", "chrome://quit/", "data:text/html,<script>1</script>", "javascript:alert(1)", "", null })
                check($"{Show(s)} from the server is refused", V(s) == PageVerdict.Refuse, V(s).ToString());
            foreach (string s in new[] { "http://192.168.1.1/", "http://localhost:8096/", "http://router/", "http://[::1]/", "http://2130706433/" })
                check($"{s} from someone else is never loaded, and can't be clicked through", V(s) == PageVerdict.LocalOnly, V(s).ToString());

            // The player's own requests.
            g.NoteOwn("https://example.org/page");
            check("an address this player asked for loads", V(site) == PageVerdict.Load && g.IsOwn(site), V(site).ToString());
            check("another page of the same site still asks", V("https://example.org/other") == PageVerdict.Ask, V("https://example.org/other").ToString());
            g.NoteOwn("http://192.168.1.50:8096/");
            check("a local address this player typed loads", V("http://192.168.1.50:8096/") == PageVerdict.Load, V("http://192.168.1.50:8096/").ToString());
            check("another local address still doesn't", V("http://192.168.1.51:8096/") == PageVerdict.LocalOnly, "");
            g.NoteOwn("file:///etc/passwd");
            check("asking for something that isn't a web page changes nothing", V("file:///etc/passwd") == PageVerdict.Refuse, "");

            // Clicking a waiting page trusts its site until the game closes.
            g.ApproveSite("https://example.net/a");
            check("a clicked-through site loads from then on", V("https://example.net/b") == PageVerdict.Load, V("https://example.net/b").ToString());
            g.ApproveSite("http://192.168.1.1/");
            check("a local address can't be approved by a click", V("http://192.168.1.1/x") == PageVerdict.LocalOnly, "");

            // Asking turned off: public pages load, the player's own network still doesn't.
            g.AskBeforeOthersPages = false;
            check("asking off: other players' public pages load", V("https://unknown.example/") == PageVerdict.Load, "");
            check("asking off: local addresses from others still don't", V("http://10.0.0.1/") == PageVerdict.LocalOnly, V("http://10.0.0.1/").ToString());
            check("asking off: non-web addresses still don't", V("chrome://version/") == PageVerdict.Refuse, "");
            g.AskBeforeOthersPages = true;

            // Where a running page may go: (mine, driving, user gesture).
            bool Nav(string url, bool mine = false, bool driving = false, bool gesture = false, bool afterClick = false, string from = null) =>
                g.MayNavigate(url, mine, driving, gesture, afterClick, from);
            check("our own notice pages may load", Nav("data:text/html,notice") && Nav("about:blank"), "");
            check("a page can't go to an unknown site by itself", !Nav("https://unknown.example/"), "");
            check("it can go to a listed or clicked-through site", Nav("https://www.youtube.com/") && Nav("https://example.net/z"), "");
            check("while the player uses the screen, links go anywhere on the web", Nav("https://unknown.example/", driving: true, gesture: true), "");
            check("but a page that jumps to an unknown site by itself asks, also then", !Nav("https://unknown.example/", driving: true, from: "https://www.youtube.com/"), "went there");
            check("unless the player clicked just before (sign-in pages)", Nav("https://unknown.example/", driving: true, afterClick: true), "");
            check("a click before they used this screen doesn't count", !Nav("https://unknown.example/", afterClick: true) && !Nav("https://unknown.example/", gesture: true), "");
            check("within the site it is on, a page in use moves freely", Nav("https://www.unknown.example/b", driving: true, from: "https://unknown.example/a")
                && !Nav("https://unknown.example/b", from: "https://unknown.example/a") && !Nav("https://other.unknown.example/", driving: true, from: "https://unknown.example/a"), "");
            check("only the click itself reaches the player's network, not what a page does after it", !Nav("http://192.168.1.1/", driving: true, afterClick: true)
                && !Nav("http://192.168.1.1/b", driving: true, from: "http://192.168.1.1/a"), "allowed");
            check("the player's own page goes where it likes", Nav("https://unknown.example/", mine: true) && Nav("http://192.168.1.1/", mine: true), "");
            check("someone else's page can't walk into the player's network", !Nav("http://192.168.1.1/") && !Nav("http://localhost:1234/", driving: true), "");
            check("unless the player clicks the link themselves", Nav("http://192.168.1.1/", driving: true, gesture: true), "");
            check("short links are refused even on the player's own page", !Nav("https://bit.ly/x", mine: true, driving: true, gesture: true), "");
            foreach (string s in new[] { "file:///etc/passwd", "chrome://quit/", "devtools://devtools/", "steam://run/1" })
                check($"no page may go to {s}, not even the player's own", !Nav(s, mine: true, driving: true, gesture: true), "allowed");
            check("a refused local address is explained as such", g.WhyBlocked("http://10.1.1.1/") == PageVerdict.LocalOnly && g.WhyBlocked("https://unknown.example/") == PageVerdict.Ask
                && g.WhyBlocked("chrome://quit/") == PageVerdict.Refuse, "");

            // Alone in a single-player world (and trusting it): everything on the web loads, nothing else does.
            var alone = new PageGate { Alone = true };
            check("alone: any web page loads, local ones too", alone.Judge("https://unknown.example/", out _) == PageVerdict.Load && alone.Judge("http://localhost:8096/", out _) == PageVerdict.Load, "");
            check("alone: non-web addresses are still refused", alone.Judge("file:///etc/passwd", out _) == PageVerdict.Refuse && !alone.MayNavigate("chrome://quit/", false, false, false), "");
            check("alone: short links are still refused when that's on", !alone.MayNavigate("https://tinyurl.com/x", true, true, true), "");

            // The list of own addresses doesn't grow without end.
            var many = new PageGate();
            many.NoteOwn("https://first.example/");
            for (int i = 0; i < 300; i++) many.NoteOwn("https://example.com/p" + i);
            check("only the latest few hundred own addresses are remembered", !many.IsOwn("https://first.example/") && many.IsOwn("https://example.com/p299"), "");
        }

        private static string Show(string s)
        {
            if (s == null) return "(nothing)";
            var sb = new System.Text.StringBuilder();
            foreach (char c in s) sb.Append(c < 32 || c > 126 ? "\\u" + ((int)c).ToString("X4") : c.ToString());
            return sb.Length == 0 ? "(empty)" : sb.ToString();
        }
    }
}
