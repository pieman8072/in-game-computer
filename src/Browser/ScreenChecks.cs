using System;
using System.Collections.Generic;
using System.Linq;

namespace IngameComputer.Browser
{
    /// <summary>Checks of what a screen does (<see cref="ScreenPage"/>) against a made-up browser and server, and of the small rules.</summary>
    public static partial class SafetyChecks
    {
        /// <summary>One screen with a stand-in for Chromium, the game's clock and the server. The CI test does the same with the real browser.</summary>
        private sealed class Sim : IPageBrowser
        {
            public readonly PageGate Gate = new PageGate();
            public readonly ScreenPage Page;
            public readonly List<string> Loads = new List<string>(), Shared = new List<string>(), Checked = new List<string>();
            /// <summary>Sites that can't be reached, and where names lead (public unless named here).</summary>
            public readonly HashSet<string> Down = new HashSet<string>();
            public readonly Dictionary<string, HostAnswer> Names = new Dictionary<string, HostAnswer>();
            public long Clock = 1000000;
            public string Address { get; private set; } = "";
            public string Title { get; private set; } = "";
            public ClickWindow Clicks { get; } = new ClickWindow();
            private string failed;

            public Sim(string serverUrl, params string[] trusted)
            {
                Gate.SetTrustedHosts(trusted);
                Page = new ScreenPage(Gate, () => "Bob", u => Shared.Add(u), s => Checked.Add(s)) { Now = () => Clock };
                string first = Page.Start(serverUrl);
                Page.Browser = this;
                Go(first, false);
            }

            public void LoadUrl(string url) { failed = null; Go(url, false); }
            public void Reload() { if (failed != null) LoadUrl(failed); else Go(Address, false); }
            public void GoBack() { }
            public void GoForward() { }

            /// <summary>The page goes somewhere (a link, a script, or told to): the same steps as in <see cref="WebBrowser"/>.</summary>
            public void Go(string url, bool gesture)
            {
                Loads.Add(url);
                if (!UrlRules.IsBrowsable(url) || !Page.MayNavigate(url, gesture)) { Page.Blocked(url); return; }
                if (Page.NeedsHostCheck(url) && Names.TryGetValue(UrlRules.Host(url), out var leads) && leads != HostAnswer.Public) { Page.NotOpened(url, leads); return; }
                if (Down.Contains(UrlRules.Host(url))) { Address = "data:text/html,error"; Title = ""; failed = url; return; }
                Address = url;
                Title = "a page";
                if (Page.Driving) Page.Moved(url);
            }

            /// <summary>The notice paints itself and is on the screen for a while, drawn every 20 ms.</summary>
            public void Look(int ms)
            {
                string html = Uri.UnescapeDataString(Address);
                int at = html.IndexOf("document.title='", StringComparison.Ordinal);
                if (at >= 0) Title = html.Substring(at + 16, html.IndexOf('\'', at + 16) - at - 16);
                for (int t = 0; t < ms; t += 20) { Clock += 20; Page.Drawn(20); Page.Tick(); }
            }

            public bool Notice => Address.StartsWith("data:") && Page.Title != "" && Page.Title != "a page";
            public string Where => $"on '{(Address.Length > 60 ? Address.Substring(0, 60) + "..." : Address)}', title '{Page.Title}', waiting for '{Page.PendingUrl}', shared {string.Join(" ", Shared)}";
        }

        private static void Lookups(Action<string, bool, string> check)
        {
            HostAnswer J(params string[] ips) => HostCheck.Judge(true, ips);
            check("a name that leads to the internet is public", J("93.184.216.34", "2606:2800:220:1:248:1893:25c8:1946") == HostAnswer.Public, "");
            foreach (string ip in new[] { "127.0.0.1", "192.168.1.1", "10.1.2.3", "::1", "fe80::1", "::ffff:192.168.1.1", "0.0.0.0", "169.254.169.254" })
                check($"a name that leads to {ip} is local, also if it has public addresses as well", J(ip) == HostAnswer.Local && J("93.184.216.34", ip) == HostAnswer.Local, J(ip).ToString());
            check("no answer, an empty or a strange one is never public", HostCheck.Judge(false, new[] { "93.184.216.34" }) == HostAnswer.Unknown && J() == HostAnswer.Unknown
                && HostCheck.Judge(true, null) == HostAnswer.Unknown && J("93.184.216.34", "nonsense") == HostAnswer.Unknown, "");

            var g = new PageGate();
            g.SetTrustedHosts(new[] { "nas.example" });
            check("names in other people's pages are looked up, also after a click allowed the site", g.NeedsHostCheck("https://example.org/", false), "");
            g.ApproveSite("https://example.org/");
            g.AskBeforeOthersPages = false;
            check("and also with asking off", g.NeedsHostCheck("https://example.org/", false), "");
            check("not for the player's own pages, their own list, or IP addresses", !g.NeedsHostCheck("https://example.org/", true) && !g.NeedsHostCheck("http://nas.example/", false)
                && !g.NeedsHostCheck("http://93.184.216.34/", false) && !g.NeedsHostCheck("http://[2606:2800::1]/", false) && !g.NeedsHostCheck("data:text/html,x", false), "");
            check("nor alone in a single-player world", !new PageGate { Alone = true }.NeedsHostCheck("https://example.org/", false), "");
        }

        private static void Screens(Action<string, bool, string> check)
        {
            const string A = "https://a.example/", B = "https://b.example/", C = "https://c.example/";
            string[] all = { "a.example", "b.example", "c.example" };

            // A page that failed can be asked for again.
            var s = new Sim(A, all);
            s.Down.Add("b.example");
            s.Gate.NoteOwn(B); s.Page.Requested(); s.Page.ServerSays(B);
            bool failed = s.Address.StartsWith("data:");
            s.Down.Clear();
            s.Page.ServerSays(B);
            check("other changes to a computer don't reload a page that failed", s.Address.StartsWith("data:"), s.Where);
            s.Page.Requested(); s.Page.ServerSays(B);
            check("asking again for an address that failed loads it", failed && s.Address == B, s.Where);
            int n = s.Loads.Count;
            s.Page.Requested(); s.Page.ServerSays(B);
            check("asking for the page that is there doesn't reload it", s.Loads.Count == n, s.Where);
            s = new Sim(A, all);
            s.Down.Add("a.example"); s.Page.Reload(); s.Down.Clear(); s.Page.Reload();
            check("the reload button on an error page loads the page that failed", s.Address == A, s.Where);
            s = new Sim(A, all);
            s.Go(C, true); // nobody told the server
            s.Page.Requested(); s.Page.ServerSays(A);
            check("Home works when the page went elsewhere without the server knowing", s.Address == A, s.Where);

            // A server that refuses.
            s = new Sim(A, all);
            s.Page.Drive(60000);
            s.Go(B, true);
            s.Page.Refused(B);
            check("a page the server refuses doesn't stay open on the player's own screen", s.Shared.SequenceEqual(new[] { B }) && s.Address == A, s.Where);
            s = new Sim(A, all);
            s.Page.Requested(); s.Page.Refused("https://typed.example/");
            check("a typed address it refuses changes nothing", s.Address == A && s.Loads.Count == 1, s.Where);
            s = new Sim(A, all);
            s.Page.Drive(60000);
            s.Go(B, true); s.Clock += 300; s.Go(C, true);
            s.Page.Refused(B);
            bool stays = s.Address == C;
            s.Page.ServerSays(C);
            check("a refusal of a page they have left again doesn't disturb the next one", stays && s.Address == C, s.Where);
            s = new Sim(A, all);
            s.Page.Drive(60000);
            s.Go(B + "?1", true); s.Page.Refused(B + "?1"); s.Clock += 500;
            s.Go(B + "?2", false); s.Page.Refused(B + "?2");
            check("a page that keeps going where the server refuses it stops at a notice", s.Notice && s.Page.Title.Contains("b.example"), s.Where);
            s.Page.Requested(); s.Page.ServerSays(A);
            check("and Home gets out of there", s.Address == A, s.Where);

            // Addresses too long to share.
            string longB = B + "?" + new string('x', 4000);
            s = new Sim(A, all);
            s.Page.Drive(60000);
            s.Go(longB, true);
            check("an address too long to share stays on this screen, and the server is asked about its site", s.Address == longB && s.Shared.Count == 0 && s.Checked.SequenceEqual(new[] { B }), s.Where);
            s.Page.Refused(B);
            check("which it can refuse", s.Address == A, s.Where);

            // Two changes within one trip to the server and back.
            s = new Sim(A, all);
            s.Page.Drive(60000);
            s.Go(B, true); s.Clock += 300; s.Go(C, true);
            n = s.Loads.Count;
            s.Page.ServerSays(B);
            check("the server repeating an earlier page doesn't throw the player back", s.Address == C && s.Loads.Count == n, s.Where);
            s.Page.ServerSays(C);
            s.Look(12000);
            check("and all is settled after its answer to the last", s.Address == C && s.Loads.Count == n && s.Shared.SequenceEqual(new[] { B, C }), s.Where);
            s.Page.ServerSays(A);
            check("someone else's page still comes through right after", s.Address == A, s.Where);
            s = new Sim(A, all);
            s.Page.Drive(60000);
            s.Go(B, true); s.Clock += 300; s.Go(C, true); s.Page.ServerSays(C);
            check("the server may leave out the first of two", s.Address == C, s.Where);
            s = new Sim(A, all);
            s.Page.Drive(60000);
            s.Go(B, true); s.Clock += 300; s.Go(C, true); s.Page.ServerSays(B);
            s.Look(12000);
            check("if the answer to the last never comes, the screen goes by what the server has", s.Address == B, s.Where);
            s = new Sim(A, all);
            s.Page.Drive(60000);
            for (int i = 0; i < 100; i++) { s.Go(B + i, true); s.Clock += 10; s.Page.Tick(); }
            s.Look(1000);
            check("a page that rewrites its address all the time sends a few, the last one included", s.Shared.Count <= 6 && s.Shared.Last() == B + 99, s.Where);
            s = new Sim(A, all);
            s.Page.Drive(60000);
            s.Go(B, true); s.Clock += 10; s.Go(C, true); // C waits to be sent
            s.Gate.NoteOwn(A); s.Page.Requested(); s.Look(1000);
            check("what an old page did last isn't sent after an address the player asked for", s.Shared.SequenceEqual(new[] { B }), s.Where);

            // Questions.
            const string U = "https://unknown.example/";
            s = new Sim(A, all);
            s.Page.ServerSays(U);
            bool handled = s.Page.Click(true);
            check("a click meant for the page before a question doesn't answer it (and reaches no page)", handled && s.Page.PendingUrl == U && s.Gate.Judge(U, out _) == PageVerdict.Ask, s.Where);
            s.Look(500);
            s.Page.Click(true);
            check("nor does one right after it appears", s.Notice && s.Page.PendingUrl == U, s.Where);
            for (int i = 0; i < 4; i++) s.Page.Drawn(5000); // the game hangs
            check("time in which the game hangs doesn't count", s.Page.Click(true) && s.Page.PendingUrl != null, s.Where);
            s.Look(1000);
            s.Page.Click(false);
            check("another mouse button doesn't answer it", s.Page.PendingUrl == U, s.Where);
            s.Page.ServerSays("https://second.example/");
            s.Page.Click(true); s.Look(300); s.Page.Click(true);
            check("a new question needs its own time", s.Page.PendingUrl == "https://second.example/" && s.Gate.Judge("https://second.example/", out _) == PageVerdict.Ask, s.Where);
            s.Look(1200);
            check("a click on a question that could be read loads the page", s.Page.Click(true) && s.Address == "https://second.example/", s.Where);
            check("without a question the click is for the page", !s.Page.Click(true), "");

            // Pages that move by themselves.
            s = new Sim(A, all);
            s.Page.Drive(60000);
            s.Go(U, false);
            check("a page in use that jumps to an unknown site asks first", s.Notice && s.Page.PendingUrl == U && s.Shared.Count == 0, s.Where);
            s = new Sim(A, all);
            s.Page.Drive(60000);
            s.Clicks.Clicked(s.Clock);
            s.Clock += 8000; s.Go(U, false);
            s.Clock += 8000; s.Go("https://second.example/", false);
            check("sign-in: after a real click it may forward, more than once", s.Address == "https://second.example/", s.Where);
            s.Clock += 8000; s.Go("https://third.example/", false);
            s.Clock += 8000; s.Go("https://fourth.example/", false);
            check("but not without end", s.Notice && s.Page.PendingUrl == "https://fourth.example/", s.Where);
            s = new Sim(A, all);
            s.Page.Drive(60000);
            s.Clicks.Clicked(s.Clock);
            s.Page.ServerSays(B); s.Go(U, false);
            check("a click on the page before doesn't count for a page someone else opens", s.Notice && s.Page.PendingUrl == U, s.Where);
            s = new Sim(A, all);
            s.Page.Drive(60000);
            s.Clicks.Clicked(s.Clock); s.Go(U, true); s.Clock += 60000; s.Page.Drive(60000);
            s.Page.Reload();
            check("the reload button never asks about the page that is there", s.Address == U, s.Where);

            // Names that lead into the player's network.
            s = new Sim(A, all);
            s.Names["unknown.example"] = HostAnswer.Local;
            s.Page.ServerSays(U); s.Look(1200); s.Page.Click(true);
            check("a name that leads into the player's network doesn't open, not even with a click", s.Notice && s.Page.PendingUrl == null && s.Page.Title.Contains("leads to your own network"), s.Where);
            n = s.Loads.Count;
            s.Page.ServerSays(U); s.Page.Recheck();
            check("and isn't tried again and again", s.Loads.Count == n, s.Where);
            s.Gate.NoteOwn(U); s.Page.Requested(); s.Page.Recheck(); s.Page.ServerSays(U);
            check("until the player types it themselves", s.Address == U && s.Page.Mine, s.Where);
            s = new Sim(A, all);
            s.Gate.AskBeforeOthersPages = false;
            s.Names["unknown.example"] = HostAnswer.Unknown;
            s.Page.ServerSays(U);
            check("a name that can't be looked up doesn't open by itself", s.Notice && s.Page.PendingUrl == U, s.Where);
            s.Look(1200); s.Page.Click(true);
            check("a click tries again, and again only opens it if the answer is good", s.Notice && s.Page.PendingUrl == U, s.Where);
            s.Names.Clear(); s.Look(1200); s.Page.Click(true);
            check("then it loads", s.Address == U, s.Where);
        }

        private static void SmallRules(Action<string, bool, string> check)
        {
            var limit = new PacketLimit();
            int through = 0;
            for (int i = 0; i < 1000; i++) if (limit.Allow("a", i)) through++;
            check("a flood of changes from one player is cut down", through <= 41, through + " in a second");
            check("another player isn't held up by it", limit.Allow("b", 1000), "");
            limit = new PacketLimit();
            bool ok = true;
            for (int t = 0; t < 60000; t += 125) ok &= limit.Allow("a", t);
            check("what a normal game sends always gets through", ok, "");

            SharedZoom.Screen Z(string host, double own, double current, bool use = false) => new SharedZoom.Screen { Host = host, Own = own, Current = current, InUse = use };
            string Agreed(params SharedZoom.Screen[] list) => string.Join(" ", SharedZoom.Agree(list).Select(z => z.ToString(System.Globalization.CultureInfo.InvariantCulture)));
            check("screens on different sites keep their own zoom", Agreed(Z("a", 1, 1), Z("b", 2, 1)) == "1 2", Agreed(Z("a", 1, 1), Z("b", 2, 1)));
            check("on the same site the screen in use decides", Agreed(Z("a", 1, 1), Z("a", 2, 2, true), Z("b", 3, 3)) == "2 2 3", "");
            check("otherwise the nearest, once", Agreed(Z("a", 1, 1), Z("a", 2, 2)) == "1 1", "");
            check("and it stays that way when they walk to the other", Agreed(Z("a", 2, 1), Z("a", 1, 1)) == "1 1", "");
            check("a changed zoom setting counts again", Agreed(Z("a", 1.5, 1), Z("a", 1.5, 1)) == "1.5 1.5", "");
        }

        private static void DamagedSettings(Action<string, bool, string> check)
        {
            const string server = "{ \"HomePage\": \"http://localhost:80/\" \"BlockedHosts\": [], \"AllowedHosts\": [ ] }";
            check("a damaged server file with empty lists has none", SettingsFile.HasNoSiteLists(server) && SettingsFile.HasNoSiteLists("{ \"SoundRange\": 24 24 }"), "");
            foreach (string t in new[] { server.Replace("[ ]", "[ \"youtube.com\" ]"), server.Replace("[ ]", "\"youtube.com\""), server.Replace("[]", "[ \"x.example\", ]"), server.Replace("[ ]", "["),
                server.Replace("AllowedHosts", "AlowedHosts"), server.Replace("[ ]", ""), server.Replace("\"AllowedHosts\": [ ]", "AllowedHosts: [youtube.com]"), server + " // AllowedHosts was youtube.com",
                server.Replace("AllowedHosts", "allowedhosts").Replace("[ ]", "[\"a.example\"]"), server.Replace("Allowed", "\\u0041llowed"), null })
                check($"but in {(t == null ? "a file that can't be read" : t)} there may be one", !SettingsFile.HasNoSiteLists(t), "taken as none");

            bool On(string t) => SettingsFile.IsOnly(t, "EnableBrowser", "true\\b");
            check("a setting that is on, or not there, is known", On("{ \"EnableBrowser\": true, \"x\" 1 }") && On("{ \"EnableBrowser\": true \"x\": 1 }") && On("{ EnableBrowser: true }") && On("{ \"Dns\": \"\" "), "");
            check("one that is off, or can't be made out, counts as off", !On("{ \"EnableBrowser\": false \"x\": 1 }") && !On("{ \"enablebrowser\": flase }") && !On("{ \"EnableBrowser\": truefalse }")
                && !On("{ \"EnableBrowser\" true }") && !On("{ \"EnableBrowser\": true, \"EnableBrowser\": false, }") && !On("{ \"EnableBrowser\": \"true\" }") && !On(null), "");
            check("a longer name is another setting", SettingsFile.IsOnly("{ \"SafeModeOnServers\": true, }", "SafeMode", "false\\b"), "");
        }
    }
}
