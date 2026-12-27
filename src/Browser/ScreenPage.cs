using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;

namespace IngameComputer.Browser
{
    /// <summary>What <see cref="ScreenPage"/> needs from the browser it steers (<see cref="WebBrowser"/>, or a stand-in in the tests).</summary>
    public interface IPageBrowser
    {
        string Address { get; }
        string Title { get; }
        ClickWindow Clicks { get; }
        void LoadUrl(string url);
        void Reload();
        void GoBack();
        void GoForward();
    }

    /// <summary>
    /// Which page one screen shows on this player's PC: what to do when the server changes the address, when the page
    /// moves, when something is refused, and when the player clicks a question. The rules themselves are in
    /// <see cref="PageGate"/>. No Vintage Story references. Everything runs on the game's main thread, except
    /// <see cref="MayNavigate"/> and <see cref="NeedsHostCheck"/> (the browser's threads).
    /// </summary>
    public sealed class ScreenPage
    {
        /// <summary>At most this often (ms) the server hears about a new address.</summary>
        public const int ShareEveryMs = 250;
        private const int CatchUpMs = 10000, RefusedAgainMs = 15000;

        private readonly PageGate gate;
        private readonly Func<string> openedBy;
        private readonly Action<string> share, askServer;
        /// <summary>The clock (ms). Tests put their own here.</summary>
        public Func<long> Now = () => Environment.TickCount64;
        private volatile IPageBrowser browser;
        /// <summary>Set as soon as it exists; <see cref="Start"/> gives the address to create it with.</summary>
        public IPageBrowser Browser { get => browser; set => browser = value; }

        /// <summary>The address the server last gave for this screen.</summary>
        private string requestedUrl;
        /// <summary>A page this player didn't open that waits for them to allow it (a notice shows instead).</summary>
        public string PendingUrl { get; private set; }
        /// <summary>The address a notice of any kind stands in for (waiting, own-network or not a web page), or null.</summary>
        private string noticeUrl;
        /// <summary>The notice is there because of where the name leads, which the rules alone can't see.</summary>
        private bool noticeFromLookup;
        private NoticePage notice;
        private volatile bool mine;
        /// <summary>
        /// The page on this screen is one this player asked for in this game session (typed it, pressed Home, or browsed
        /// on from such a page), as this game itself recorded it. Read by the browser's thread.
        /// </summary>
        public bool Mine => mine;

        private long driveUntilMs;
        /// <summary>This player is using the screen (window open or touched lately).</summary>
        public bool Driving => Now() < Interlocked.Read(ref driveUntilMs);
        public void Drive(long ms) => Interlocked.Exchange(ref driveUntilMs, Now() + ms);

        private bool asked;
        private readonly SentAddresses sent = new SentAddresses();
        private string outbox, checking, lastRefusedHost;
        private bool outboxIsCheck;
        private long lastShareMs = long.MinValue / 2, lastRefusedMs, catchUpAt;

        /// <param name="openedBy">Name the server gives for who opened the page (shown only).</param>
        /// <param name="share">Tells the server the address the page went to.</param>
        /// <param name="askServer">Asks the server whether a site is allowed at all, without changing the shared page.</param>
        public ScreenPage(PageGate gate, Func<string> openedBy, Action<string> share, Action<string> askServer)
        {
            this.gate = gate;
            this.openedBy = openedBy;
            this.share = share;
            this.askServer = askServer;
        }

        /// <summary>The first address to load, for the address the server has.</summary>
        public string Start(string serverUrl)
        {
            requestedUrl = string.IsNullOrEmpty(serverUrl) ? "about:blank" : serverUrl;
            return PageFor(requestedUrl);
        }

        /// <summary>The page's title for the window; a notice's own title while one is up.</summary>
        public string Title => notice != null ? notice.Title : browser?.Title;

        // ------------------------------------------------------------------ asked by the browser (its own threads)

        public bool MayNavigate(string url, bool userGesture)
        {
            IPageBrowser b = browser;
            long now = Now();
            if (!gate.MayNavigate(url, mine, Driving, userGesture, b != null && b.Clicks.IsOpen(now), b?.Address)) return false;
            b?.Clicks.Moved(now);
            return true;
        }

        public bool NeedsHostCheck(string url) => gate.NeedsHostCheck(url, mine);

        // ------------------------------------------------------------------ the server

        /// <summary>This player asked for a page (typed an address, pressed Home): the server's answer counts, even if it
        /// names the address the screen already had (the page may have failed, or gone somewhere else since).</summary>
        public void Requested()
        {
            asked = true;
            outbox = null; // whatever the old page did last doesn't matter any more
        }

        /// <summary>The server sent this screen's state: the address it now has (often still the same one).</summary>
        public void ServerSays(string url)
        {
            if (string.IsNullOrEmpty(url)) return;
            bool wasAsked = asked;
            asked = false;
            SentAddresses.Echo echo = sent.Answered(url, Now());
            if (url == requestedUrl)
            {
                if (wasAsked) BackToServer();
                else Recheck();
                return;
            }
            requestedUrl = url;
            if (echo != SentAddresses.Echo.NotOurs && !wasAsked)
            {
                // Our own page went there and told the server: nothing to load, it may even have moved on since. If it
                // did, the server hears that next; should that never arrive, go by what the server has (see Tick).
                catchUpAt = echo == SentAddresses.Echo.Newest ? 0 : Now() + CatchUpMs;
                return;
            }
            sent.Clear();
            outbox = null;
            if (IsOn(url)) { Forget(); return; }
            Load(url);
        }

        /// <summary>The server refused what this player sent. If their page is already there, bring it back.</summary>
        public void Refused(string text)
        {
            asked = false;
            if (text == checking) checking = null;
            else if (!sent.Refused(text)) return; // only typed, or the page has moved on and the server hears that next
            string host = UrlRules.Host(text);
            bool again = host.Length > 0 && host == lastRefusedHost && Now() - lastRefusedMs < RefusedAgainMs;
            lastRefusedHost = host;
            lastRefusedMs = Now();
            if (!again) { BackToServer(); return; }
            // The shared page goes there by itself: loading it again would go round in circles.
            sent.Clear();
            outbox = null;
            Show(new NoticePage("&#9940;", host + " can't be opened here", "The server doesn't allow it, and the page keeps going there.<br>Press Home or type another address.", false));
        }

        /// <summary>The page went to a new address while this player uses the screen: tell the server.</summary>
        public void Moved(string url)
        {
            string page = UrlRules.Canonical(url);
            bool check = false;
            if (page == null)
            {
                // Too long to share: it stays on this screen, if the server allows its site at all.
                page = UrlRules.Site(url);
                if (page == null || page == checking) return;
                check = true;
            }
            else if (page == (sent.NewestAddress ?? UrlRules.Canonical(requestedUrl))) { outbox = null; return; }
            // Browsing on from a page this player opened is still this player's doing.
            else if (mine) gate.NoteOwn(page);
            outbox = page;
            outboxIsCheck = check;
            ShareNow();
        }

        /// <summary>Call often (every frame): sends what is waiting to be sent.</summary>
        public void Tick()
        {
            ShareNow();
            if (catchUpAt == 0 || Now() < catchUpAt) return;
            catchUpAt = 0;
            if (noticeUrl == null) BackToServer();
        }

        private void ShareNow()
        {
            if (outbox == null || Now() - lastShareMs < ShareEveryMs) return;
            lastShareMs = Now();
            string text = outbox;
            outbox = null;
            if (outboxIsCheck) { checking = text; askServer(text); }
            else { sent.Add(text, Now()); share(text); }
        }

        private bool IsOn(string url)
        {
            string page = UrlRules.Loadable(url);
            return page != null && page != "about:blank" && page == UrlRules.Loadable(browser.Address);
        }

        /// <summary>Show what the server has for this screen, unless it is up already.</summary>
        private void BackToServer()
        {
            sent.Clear();
            outbox = null;
            catchUpAt = 0;
            if (!IsOn(requestedUrl)) Load(requestedUrl);
        }

        /// <summary>Load an address the server gave. Clicks on the page before it don't count for this one.</summary>
        private void Load(string url)
        {
            browser.Clicks.Close();
            browser.LoadUrl(PageFor(url));
        }

        // ------------------------------------------------------------------ questions and notices

        private void Forget()
        {
            PendingUrl = noticeUrl = null;
            noticeFromLookup = false;
            notice = null;
            catchUpAt = 0;
        }

        private void Show(NoticePage page)
        {
            Forget();
            notice = page;
            browser.LoadUrl(page.Url);
        }

        /// <summary>
        /// What to load for an address the server sent: the page itself if this player's own rules allow it, otherwise
        /// a notice. The server only supplies the address; whether it loads is decided here (see <see cref="PageGate"/>).
        /// </summary>
        private string PageFor(string serverUrl)
        {
            PageVerdict verdict = gate.Judge(serverUrl, out string page);
            Forget();
            mine = verdict == PageVerdict.Load && gate.IsOwn(page);
            // The name comes from the server: shown for information only, never used to decide anything.
            string by = openedBy();
            string who = string.IsNullOrWhiteSpace(by) ? "Someone" : by.Trim();
            if (who.Length > 32) who = who.Substring(0, 32) + "...";
            switch (verdict)
            {
                case PageVerdict.Load:
                    return page;
                case PageVerdict.Ask:
                    PendingUrl = noticeUrl = page;
                    notice = new NoticePage("&#128274;", who + " opened " + UrlRules.Host(page),
                        "Pages you didn't open in this game session only load when you allow them.<br>Click here (or right-click the screen) to load it.", true);
                    break;
                case PageVerdict.LocalOnly:
                    noticeUrl = page;
                    notice = new NoticePage("&#127968;", who + " opened an address on your own network",
                        UrlRules.Host(page) + " is on your PC or home network. Addresses like that only load when you type them in yourself.", false);
                    break;
                default:
                    noticeUrl = serverUrl;
                    notice = new NoticePage("&#9940;", "This address can't be shown", "It isn't a web page address.", false);
                    break;
            }
            return notice.Url;
        }

        /// <summary>The screen was drawn once more, <paramref name="ms"/> after the last time.</summary>
        public void Drawn(float ms) => notice?.Drawn(browser, ms);

        /// <summary>
        /// The player clicked the screen. False if there is no question on it: then the click is for the page. Otherwise
        /// the click never reaches the page, and if the question has been readable long enough it allows the site for
        /// this game session (<paramref name="canAnswer"/>: the kind of click that may).
        /// </summary>
        public bool Click(bool canAnswer)
        {
            if (PendingUrl == null) return false;
            if (!canAnswer || notice == null || !notice.CanBeAnswered(browser)) return true;
            string url = PendingUrl;
            Forget();
            gate.ApproveSite(url);
            browser.Clicks.Clicked(Now());
            browser.LoadUrl(url);
            return true;
        }

        /// <summary>
        /// The rules or this player's own requests changed: if a notice is showing for a page that may load now (the
        /// player just typed that address, changed a setting...), load it.
        /// </summary>
        public void Recheck()
        {
            if (noticeUrl == null) return;
            string url = noticeUrl;
            if (gate.Judge(url, out string page) != PageVerdict.Load) return;
            if (noticeFromLookup && gate.NeedsHostCheck(page, gate.IsOwn(page))) return; // it would only be stopped again
            if (page == UrlRules.Loadable(requestedUrl)) asked = false; // this is the page they asked for
            browser.LoadUrl(PageFor(url));
        }

        /// <summary>The page tried to go somewhere the safety rules don't allow (a redirect, a script, a short link).
        /// False if there is nothing to show for it: the browser refused it and the page stays as it is.</summary>
        public bool Blocked(string url)
        {
            string host = UrlRules.Host(url), page = UrlRules.Canonical(url, UrlRules.MaxLinkLength);
            if (gate.BlockLinkShorteners && UrlRules.IsLinkShortener(url))
            {
                Show(new NoticePage("&#9940;", "Short links are turned off", host +
                    " hides where a link really goes.<br>You can turn this off under Settings, Safety.", false));
                return true;
            }
            switch (gate.WhyBlocked(url))
            {
                case PageVerdict.Ask:
                    Show(new NoticePage("&#128274;", "The page tried to open " + host,
                        "Pages you didn't open only go where you allow.<br>Click here (or right-click the screen) to load it.", true));
                    PendingUrl = noticeUrl = page;
                    return true;
                case PageVerdict.LocalOnly:
                    Show(new NoticePage("&#127968;", "The page tried to open an address on your own network",
                        host + " is on your PC or home network. That only loads when you ask for it yourself.", false));
                    noticeUrl = page;
                    return true;
                default:
                    return false;
            }
        }

        /// <summary>The name in <paramref name="url"/> was looked up and the page was not loaded because of the answer.</summary>
        public void NotOpened(string url, HostAnswer why)
        {
            string host = UrlRules.Host(url), page = UrlRules.Canonical(url, UrlRules.MaxLinkLength);
            if (page == null || why == HostAnswer.Public) return;
            if (why == HostAnswer.Local)
                Show(new NoticePage("&#127968;", host + " leads to your own network",
                    "This name belongs to something on your PC or home network. Addresses like that only load when you type them in yourself.", false));
            else
            {
                Show(new NoticePage("&#128274;", host + " could not be checked",
                    "The site's name could not be looked up, so it wasn't opened.<br>Click here (or right-click the screen) to try again.", true));
                PendingUrl = page;
            }
            noticeUrl = page;
            noticeFromLookup = true;
        }

        // ------------------------------------------------------------------ the window's buttons (the player's own doing)

        public void Back() { browser.Clicks.Clicked(Now()); browser.GoBack(); }
        public void Forward() { browser.Clicks.Clicked(Now()); browser.GoForward(); }
        public void Reload() { browser.Clicks.Clicked(Now()); browser.Reload(); }
    }

    /// <summary>
    /// "Right after a real click": sign-in pages forward to the next site by themselves, sometimes more than once. That
    /// may go on for a while after the player clicked or typed on the page; a page nobody touches doesn't get that.
    /// </summary>
    public sealed class ClickWindow
    {
        /// <summary>How long after a click, and after each page change it led to; and how long all of it may take.</summary>
        public const int StepMs = 10000, WholeMs = 30000;

        private readonly object sync = new object();
        private long clickedAt, openUntil = long.MinValue;

        public void Clicked(long now) { lock (sync) { clickedAt = now; openUntil = now + StepMs; } }
        public bool IsOpen(long now) { lock (sync) return now < openUntil; }
        public void Moved(long now) { lock (sync) if (now < openUntil) openUntil = Math.Min(now + StepMs, clickedAt + WholeMs); }
        public void Close() { lock (sync) openUntil = long.MinValue; }
    }

    /// <summary>
    /// The addresses this game told the server and hasn't heard back about, oldest first. The server repeats each one to
    /// everybody, this game included: by then the page may be further along, and must not be thrown back.
    /// </summary>
    public sealed class SentAddresses
    {
        public enum Echo { NotOurs, Older, Newest }

        private const int KeepMs = 10000, MaxKept = 32;
        private readonly List<(string url, long ms)> sent = new List<(string, long)>();

        public string NewestAddress => sent.Count > 0 ? sent[sent.Count - 1].url : null;

        public void Add(string url, long now)
        {
            sent.Add((url, now));
            if (sent.Count > MaxKept) sent.RemoveAt(0);
        }

        public Echo Answered(string url, long now)
        {
            sent.RemoveAll(a => now - a.ms > KeepMs);
            int i = sent.FindIndex(a => a.url == url);
            if (i < 0) return Echo.NotOurs;
            sent.RemoveRange(0, i + 1); // the server answers in order, and leaves some out
            return sent.Count == 0 ? Echo.Newest : Echo.Older;
        }

        /// <summary>The server refused this one. True if it was the last the server heard: then nothing newer will follow.</summary>
        public bool Refused(string url)
        {
            int i = sent.FindIndex(a => a.url == url);
            if (i < 0) return false;
            sent.RemoveRange(0, i + 1);
            return sent.Count == 0;
        }

        public void Clear() => sent.Clear();
    }

    /// <summary>
    /// A page of our own that stands in for another one. It says so itself once it has been painted (its title changes),
    /// so a click that was meant for the page before it is never taken for an answer.
    /// </summary>
    public sealed class NoticePage
    {
        /// <summary>How long (ms) a question must have been on the screen before a click answers it.</summary>
        public const int ReadMs = 1000;
        /// <summary>One frame counts for at most this much: during a hitch nobody can read anything.</summary>
        private const float MaxFrameMs = 100;

        private static int serial;
        public readonly string Url, Title;
        private readonly string painted;
        private float shownMs;

        /// <param name="title">Encoded here.</param>
        /// <param name="text">Encoded here, apart from &lt;br&gt;.</param>
        public NoticePage(string icon, string title, string text, bool clickable)
        {
            Title = title;
            painted = "igc-notice-" + Interlocked.Increment(ref serial);
            string t = System.Net.WebUtility.HtmlEncode(title);
            string body = string.Join("<br>", text.Split(new[] { "<br>" }, StringSplitOptions.None).Select(System.Net.WebUtility.HtmlEncode));
            Url = "data:text/html;charset=utf-8," + Uri.EscapeDataString(
                "<html><head><title>" + t + "</title></head><body style='margin:0;height:100vh;display:flex;align-items:center;justify-content:center;" +
                "font-family:sans-serif;background:#1d2733;color:#e8eef5;cursor:" + (clickable ? "pointer" : "default") + ";text-align:center'><div>" +
                "<div style='font-size:7vh'>" + icon + "</div><h1 style='font-size:5vh'>" + t + "</h1>" +
                "<p style='font-size:3vh;color:#9fb3c8'>" + body + "</p></div>" +
                "<script>requestAnimationFrame(function(){requestAnimationFrame(function(){document.title='" + painted + "'})})</script></body></html>");
        }

        /// <summary>Has the browser painted this very notice, and is it still on it?</summary>
        public bool IsUp(IPageBrowser b) => b.Title == painted && (b.Address ?? "").StartsWith("data:", StringComparison.OrdinalIgnoreCase);

        public void Drawn(IPageBrowser b, float ms)
        {
            if (!IsUp(b)) shownMs = 0;
            else shownMs += Math.Max(0, Math.Min(ms, MaxFrameMs));
        }

        public bool CanBeAnswered(IPageBrowser b) => IsUp(b) && shownMs >= ReadMs;
    }
}
