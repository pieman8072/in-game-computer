using System;
using System.Collections.Generic;
using System.Runtime.InteropServices;
using System.Threading;
using Xilium.CefGlue;

namespace IngameComputer.Browser
{
    /// <summary>
    /// One off-screen Chromium browser. Paints into a BGRA pixel buffer the game uploads as a texture, and hands its
    /// sound to the game as 16-bit PCM instead of playing it through the speakers. Every CEF callback arrives on a
    /// CEF thread; everything the game reads is copied under a lock. No Vintage Story references.
    /// </summary>
    public sealed class WebBrowser : IPageBrowser, IDisposable
    {
        public readonly int Width, Height;

        private readonly object frameLock = new object();
        private int[] view;          // latest view paint
        private int[] popup;         // <select> dropdowns etc.
        private CefRectangle popupRect;
        private bool popupShown;
        private bool frameDirty;
        private long frameCount;

        private CefBrowser browser;
        private readonly Client client;
        private string pendingUrl;
        private bool disposed;
        private volatile string gestureUrl;
        /// <summary>Tests only: switch off our own rule for frames, to see what Chromium does by itself.</summary>
        public static volatile bool FrameRuleOff;
        private int localFramesRefused;
        /// <summary>How often a page from the internet tried to show an address on this PC or network in a frame (refused).</summary>
        public int LocalFramesRefused => Volatile.Read(ref localFramesRefused);
        private int popupRequests, modeRestarts, permissionsRefused;
        private volatile string lastPermission = "";
        /// <summary>How often a page asked for a new window (they open in this screen instead).</summary>
        public int PopupRequests => Volatile.Read(ref popupRequests);
        /// <summary>How often this screen's page process was replaced because safe mode was switched.</summary>
        public int ModeRestarts => Volatile.Read(ref modeRestarts);
        /// <summary>How often a page asked for a permission (all refused), and what the last one was.</summary>
        public int PermissionsRefused => Volatile.Read(ref permissionsRefused);
        public string LastPermission => lastPermission;

        public volatile string Address = "";
        public volatile string Title = "";
        string IPageBrowser.Address => Address;
        string IPageBrowser.Title => Title;
        /// <summary>When the player last really clicked or typed on the page.</summary>
        public ClickWindow Clicks { get; } = new ClickWindow();
        public volatile bool IsLoading;
        public volatile bool CanGoBack, CanGoForward;
        public volatile string LastError;

        /// <summary>Main-frame address changed (link clicked, redirect...). Called on a CEF thread.</summary>
        public event Action<string> AddressChanged;

        /// <summary>Sound coming out of the page, or null when sound capture is off.</summary>
        public readonly AudioCapture Audio;

        public long FramesPainted => System.Threading.Interlocked.Read(ref frameCount);
        /// <summary>Mouse/key events handed to Chromium, and how many were dropped because the browser wasn't there yet.</summary>
        public int InputSent, InputDropped;
        /// <summary>Called on a CEF thread when the browser exists (for logging).</summary>
        public event Action Created;
        /// <summary>The page's renderer process died (reason), on a CEF thread. The browser reloads itself.</summary>
        public event Action<string> RendererGone;

        /// <summary>
        /// Asked (on CEF's UI thread) before the page goes anywhere, redirects included: (url, user gesture) -> allow?
        /// Null allows every web address. Addresses that aren't web pages (file:, chrome: ...) never get this far.
        /// </summary>
        public Func<string, bool, bool> NavigationFilter;
        /// <summary>A navigation the filter refused (CEF thread).</summary>
        public event Action<string> NavigationBlocked;
        /// <summary>
        /// Asked (on CEF's threads) for each page and redirect that is about to be requested: must the site's name be
        /// looked up first (<see cref="HostCheck"/>)? The request waits for the answer; nobody else does. Null: never.
        /// </summary>
        private readonly Func<string, bool> hostCheckNeeded;
        /// <summary>A page was not requested because its name leads into the player's own network, or because that
        /// couldn't be found out (any thread).</summary>
        public event Action<string, HostAnswer> HostRefused;
        /// <summary>Goes up with every page change, so a late answer about an earlier page changes nothing.</summary>
        private int navigation;
        /// <summary>The page last stopped because of its name, until the browser goes somewhere else.</summary>
        private volatile string refusedUrl;
        public volatile int RendererRestarts;
        public bool IsCreated => browser != null;

        /// <param name="navigationFilter">Set before the browser exists, so it also sees the very first load and its redirects.</param>
        /// <param name="hostCheckNeeded">The same goes for this one.</param>
        public WebBrowser(string url, int width, int height, int frameRate, bool captureAudio, Func<string, bool, bool> navigationFilter = null,
            Func<string, bool> hostCheckNeeded = null)
        {
            if (CefEnvironment.State != EngineState.Ready) throw new InvalidOperationException("CEF is not ready");
            NavigationFilter = navigationFilter;
            this.hostCheckNeeded = hostCheckNeeded;
            Width = width;
            Height = height;
            view = new int[width * height];
            Audio = captureAudio ? new AudioCapture() : null;
            client = new Client(this);

            var info = CefWindowInfo.Create();
            info.SetAsWindowless(IntPtr.Zero, false);
            var bs = new CefBrowserSettings
            {
                WindowlessFrameRate = Math.Clamp(frameRate, 1, 60),
                BackgroundColor = new CefColor(255, 255, 255, 255),
            };
            pendingUrl = null;
            string first = UrlRules.IsBrowsable(url) ? url : "about:blank";
            // Just after a switch of safe mode the old page processes are still leaving: start once they are gone.
            int hold = CefEnvironment.PageHoldMs;
            if (hold <= 0) CefBrowserHost.CreateBrowser(info, client, bs, first);
            else CefEnvironment.PostUi(() => { if (!disposed) CefBrowserHost.CreateBrowser(info, client, bs, first); }, hold);
        }

        // ------------------------------------------------------------------ frames

        /// <summary>Copy the newest frame into <paramref name="target"/> (Width*Height BGRA ints). False if nothing new.</summary>
        public bool TakeFrame(int[] target)
        {
            lock (frameLock)
            {
                if (!frameDirty) return false;
                frameDirty = false;
                Array.Copy(view, target, view.Length);
                if (popupShown && popup != null)
                {
                    var r = popupRect;
                    for (int y = 0; y < r.Height; y++)
                    {
                        int ty = r.Y + y;
                        if (ty < 0 || ty >= Height) continue;
                        int x0 = Math.Max(0, -r.X), x1 = Math.Min(r.Width, Width - r.X);
                        if (x1 > x0) Array.Copy(popup, y * r.Width + x0, target, ty * Width + r.X + x0, x1 - x0);
                    }
                }
                return true;
            }
        }

        /// <summary>Last painted size, and how many paints came at a size other than ours (scaled to fit).</summary>
        public volatile int PaintWidth, PaintHeight, ResizedPaints;

        private unsafe void OnPaint(CefPaintElementType type, IntPtr buffer, int w, int h)
        {
            lock (frameLock)
            {
                if (type == CefPaintElementType.View)
                {
                    PaintWidth = w;
                    PaintHeight = h;
                    if (w == Width && h == Height) Marshal.Copy(buffer, view, 0, w * h);
                    else
                    {
                        // Display scaling can make Chromium paint at another size: scale it to ours instead of
                        // dropping it (dropping every frame froze the screen at 150 % Windows scaling).
                        ResizedPaints++;
                        int* src = (int*)buffer;
                        for (int y = 0; y < Height; y++)
                        {
                            int sy = Math.Min(h - 1, y * h / Height);
                            int* row = src + sy * w;
                            int o = y * Width;
                            for (int x = 0; x < Width; x++) view[o + x] = row[Math.Min(w - 1, x * w / Width)];
                        }
                    }
                }
                else
                {
                    if (popup == null || popup.Length != w * h) popup = new int[w * h];
                    Marshal.Copy(buffer, popup, 0, w * h);
                }
                frameDirty = true;
            }
            System.Threading.Interlocked.Increment(ref frameCount);
        }

        // ------------------------------------------------------------------ navigation

        /// <summary>
        /// Go to an address. Only web pages, blank pages and our own notice pages (see <see cref="UrlRules.IsBrowsable"/>);
        /// anything else is ignored here, whatever the caller checked.
        /// </summary>
        public void LoadUrl(string url)
        {
            if (!UrlRules.IsBrowsable(url)) { LastRefused = url ?? ""; return; }
            failedUrl = null;
            Interlocked.Increment(ref navigation);
            if (browser == null) { pendingUrl = url; return; }
            browser.GetMainFrame()?.LoadUrl(url);
        }

        /// <summary>The last address this browser refused to open at all (wrong kind of address), for logs and tests.</summary>
        public volatile string LastRefused;

        public void GoBack() => browser?.GoBack();
        public void GoForward() => browser?.GoForward();
        /// <summary>The address that failed while our "could not be opened" page stands in for it, else null.</summary>
        private volatile string failedUrl;

        /// <summary>Load the page again; on an error page that is the page that failed, not the error page.</summary>
        public void Reload()
        {
            string failed = failedUrl;
            if (failed != null) LoadUrl(failed);
            else browser?.Reload();
        }

        public void Stop() => browser?.StopLoad();

        private volatile bool muted;

        /// <summary>Also counts for a browser that is still being created.</summary>
        public void SetMuted(bool on)
        {
            muted = on;
            browser?.GetHost().SetAudioMuted(on);
        }

        /// <summary>Chromium turns the sound back on at every new page (its own sound setting per site), so this has to be
        /// said again after each one.</summary>
        private void StayMuted(CefBrowser b)
        {
            if (muted) b.GetHost().SetAudioMuted(true);
        }

        /// <summary>Tests only: ask Chromium itself (answers on its UI thread).</summary>
        public void AskMuted(Action<bool> answer) => CefEnvironment.PostUi(() => answer(browser?.GetHost().IsAudioMuted == true));

        /// <summary>Tell Chromium nobody is looking (it then stops painting and throttles timers).</summary>
        public void SetHidden(bool hidden) => browser?.GetHost().WasHidden(hidden);

        /// <summary>Page zoom (1 = 100 %), like Ctrl +/- in a browser: makes text and buttons bigger or smaller.</summary>
        public double Zoom { get; private set; } = 1.0;

        public void SetZoom(double factor)
        {
            Zoom = Math.Clamp(factor, 0.25, 5.0);
            ApplyZoom(browser);
        }

        /// <summary>Chromium's zoom level is log base 1.2 of the factor. Re-applied after each load (Chromium keeps zoom per site).</summary>
        private void ApplyZoom(CefBrowser b)
        {
            var host = b?.GetHost();
            if (host == null) return;
            double level = Math.Abs(Zoom - 1.0) < 1e-6 ? 0 : Math.Log(Zoom) / Math.Log(1.2);
            // (GetZoomLevel only answers on CEF's UI thread, so just set it.)
            host.SetZoomLevel(level);
        }

        public void ExecuteJavaScript(string code) => browser?.GetMainFrame()?.ExecuteJavaScript(code, "about:blank", 0);

        // ------------------------------------------------------------------ input (coordinates in browser pixels)

        private CefBrowserHost Host()
        {
            var h = browser?.GetHost();
            if (h == null) InputDropped++; else InputSent++;
            return h;
        }

        public void MouseMove(int x, int y, CefEventFlags mods) =>
            Host()?.SendMouseMoveEvent(new CefMouseEvent(x, y, mods), false);

        public void MouseLeave() =>
            Host()?.SendMouseMoveEvent(new CefMouseEvent(0, 0, CefEventFlags.None), true);

        public void MouseButton(int x, int y, CefMouseButtonType button, bool up, int clickCount, CefEventFlags mods)
        {
            if (!up) Clicks.Clicked(Environment.TickCount64);
            Host()?.SendMouseClickEvent(new CefMouseEvent(x, y, mods), button, up, clickCount);
        }

        public void MouseWheel(int x, int y, int dx, int dy, CefEventFlags mods) =>
            Host()?.SendMouseWheelEvent(new CefMouseEvent(x, y, mods), dx, dy);

        public void Focus(bool focus) => Host()?.SetFocus(focus);

        public void SendKey(CefKeyEvent e)
        {
            if (e.EventType != CefKeyEventType.KeyUp) Clicks.Clicked(Environment.TickCount64);
            Host()?.SendKeyEvent(e);
        }

        // ------------------------------------------------------------------ lifetime

        public void Dispose()
        {
            if (disposed) return;
            disposed = true;
            AddressChanged = null;
            RendererGone = null;
            HostRefused = null;
            var b = browser;
            browser = null;
            try { b?.GetHost().CloseBrowser(true); } catch { }
            Audio?.Clear();
        }

        private void OnCreated(CefBrowser b)
        {
            if (disposed) { b.GetHost().CloseBrowser(true); return; }
            browser = b;
            try { Created?.Invoke(); } catch { }
            if (pendingUrl != null) { b.GetMainFrame()?.LoadUrl(pendingUrl); pendingUrl = null; }
            ApplyZoom(b);
            StayMuted(b);
        }

        // ------------------------------------------------------------------ CEF handlers

        private sealed class Client : CefClient
        {
            private readonly WebBrowser owner;
            private readonly RenderHandler render;
            private readonly LifeSpan life;
            private readonly Display display;
            private readonly Load load;
            private readonly Dialogs dialogs;
            private readonly Menu menu;
            private readonly AudioHandler audio;
            private readonly Requests requests;
            private readonly Downloads downloads = new Downloads();
            private readonly Permissions permissions;

            public Client(WebBrowser owner)
            {
                this.owner = owner;
                permissions = new Permissions(owner);
                render = new RenderHandler(owner);
                life = new LifeSpan(owner);
                display = new Display(owner);
                load = new Load(owner);
                dialogs = new Dialogs();
                menu = new Menu();
                audio = owner.Audio != null ? new AudioHandler(owner.Audio) : null;
                requests = new Requests(owner);
            }

            protected override CefRenderHandler GetRenderHandler() => render;
            protected override CefLifeSpanHandler GetLifeSpanHandler() => life;
            protected override CefDisplayHandler GetDisplayHandler() => display;
            protected override CefLoadHandler GetLoadHandler() => load;
            protected override CefJSDialogHandler GetJSDialogHandler() => dialogs;
            protected override CefContextMenuHandler GetContextMenuHandler() => menu;
            protected override CefAudioHandler GetAudioHandler() => audio;
            protected override CefRequestHandler GetRequestHandler() => requests;
            protected override CefDownloadHandler GetDownloadHandler() => downloads;
            protected override CefPermissionHandler GetPermissionHandler() => permissions;
        }

        /// <summary>
        /// If the page's renderer process dies (Chromium can shut one down that another screen was sharing), the page
        /// would freeze on its last picture: reload it so it comes back.
        /// </summary>
        private sealed class Requests : CefRequestHandler
        {
            private readonly WebBrowser o;
            private readonly PageRequests pages;
            public Requests(WebBrowser o) { this.o = o; pages = new PageRequests(o); }

            protected override CefResourceRequestHandler GetResourceRequestHandler(CefBrowser browser, CefFrame frame, CefRequest request,
                bool isNavigation, bool isDownload, string requestInitiator, ref bool disableDefaultHandling)
            {
                if (request.ResourceType == CefResourceType.MainFrame) return pages;
                return CefEnvironment.FirefoxMode && !ClientHintsLeftOn ? NoClientHints.Instance : null;
            }

            protected override bool OnBeforeBrowse(CefBrowser browser, CefFrame frame, CefRequest request, bool userGesture, bool isRedirect)
            {
                string url = request.Url ?? "";
                if (!frame.IsMain)
                {
                    // A frame inside a page: a page from the internet may not pull in something from the player's own
                    // PC or home network (their router's pages, a program listening on this PC). A page that is
                    // itself there may. Chromium has its own check for this; this one doesn't depend on it.
                    if (FrameRuleOff || !UrlRules.IsLocalWebAddress(url)) return false;
                    if (UrlRules.IsLocalWebAddress(browser.GetMainFrame()?.Url ?? "")) return false;
                    Interlocked.Increment(ref o.localFramesRefused);
                    return true;
                }
                Interlocked.Increment(ref o.navigation);
                o.refusedUrl = null;
                // A link the player clicked that wanted a new window arrives here as a plain load (see OnBeforePopup).
                if (url == o.gestureUrl) { userGesture = true; o.gestureUrl = null; }
                bool allow = UrlRules.IsBrowsable(url);
                if (!allow) o.LastRefused = url;
                else
                {
                    var filter = o.NavigationFilter;
                    try { allow = filter == null || filter(url, userGesture); } catch { allow = false; }
                }
                if (allow) return false;
                try { o.NavigationBlocked?.Invoke(url); } catch { }
                return true; // cancel
            }

            protected override void OnRenderProcessTerminated(CefBrowser browser, CefTerminationStatus status, int errorCode, string errorString)
            {
                // Left on purpose (safe mode was switched): not a crash, just load the page again in a new process,
                // once the other old page processes have left too.
                if (!CefEnvironment.RestartingPages)
                {
                    o.RendererRestarts++;
                    try { o.RendererGone?.Invoke($"{status}, code {errorCode}{(string.IsNullOrEmpty(errorString) ? "" : " " + errorString)}"); } catch { }
                }
                else Interlocked.Increment(ref o.modeRestarts);
                if (o.disposed || o.RendererRestarts > 20) return;
                int hold = CefEnvironment.PageHoldMs;
                if (hold <= 0) browser.Reload();
                else CefEnvironment.PostUi(() => { if (!o.disposed) browser.Reload(); }, hold);
            }
        }

        /// <summary>Tests only: leave Chromium's identity headers on in Firefox mode, to see what would go out otherwise.</summary>
        public static volatile bool ClientHintsLeftOn;

        /// <summary>
        /// Firefox mode: next to the User-Agent header that says Firefox, Chromium names itself in "Sec-CH-UA" headers
        /// on every request (Firefox sends none). Take them off. Until Chromium 120 a switch did this; see CefFlags.Apply.
        /// </summary>
        private sealed class NoClientHints : CefResourceRequestHandler
        {
            public static readonly NoClientHints Instance = new NoClientHints();

            protected override CefCookieAccessFilter GetCookieAccessFilter(CefBrowser browser, CefFrame frame, CefRequest request) => null;

            protected override CefReturnValue OnBeforeResourceLoad(CefBrowser browser, CefFrame frame, CefRequest request, CefCallback callback)
            {
                TakeOff(request);
                return CefReturnValue.Continue;
            }

            public static void TakeOff(CefRequest request)
            {
                try
                {
                    if (!request.IsReadOnly)
                    {
                        var headers = request.GetHeaderMap();
                        bool changed = false;
                        foreach (string name in headers.AllKeys)
                        {
                            if (name == null || !name.StartsWith("sec-ch-ua", StringComparison.OrdinalIgnoreCase)) continue;
                            headers.Remove(name);
                            changed = true;
                        }
                        if (changed) request.SetHeaderMap(headers);
                    }
                }
                catch (Exception) { }
            }
        }

        /// <summary>
        /// The request for the page itself (each redirect comes by here again). If the site's name must be looked up
        /// first, the request is held until the answer is there: nothing has been asked of the site until then.
        /// </summary>
        private sealed class PageRequests : CefResourceRequestHandler
        {
            private readonly WebBrowser o;
            public PageRequests(WebBrowser o) { this.o = o; }

            protected override CefCookieAccessFilter GetCookieAccessFilter(CefBrowser browser, CefFrame frame, CefRequest request) => null;

            protected override CefReturnValue OnBeforeResourceLoad(CefBrowser browser, CefFrame frame, CefRequest request, CefCallback callback)
            {
                if (CefEnvironment.FirefoxMode && !ClientHintsLeftOn) NoClientHints.TakeOff(request);
                string url = request.Url ?? "";
                bool check;
                try { check = o.hostCheckNeeded?.Invoke(url) == true; } catch (Exception) { check = true; }
                if (!check) return CefReturnValue.Continue;
                int asked = Volatile.Read(ref o.navigation);
                HostCheck.Look(url, answer =>
                {
                    if (answer == HostAnswer.Public) { callback.Continue(); return; }
                    o.refusedUrl = url;
                    callback.Cancel();
                    if (o.disposed || asked != Volatile.Read(ref o.navigation)) return; // the screen is on its way elsewhere by now
                    try { o.HostRefused?.Invoke(url, answer); } catch { }
                });
                return CefReturnValue.ContinueAsync;
            }
        }

        /// <summary>Downloads have nowhere to go on a screen in a game: never start one.</summary>
        private sealed class Downloads : CefDownloadHandler
        {
            protected override bool CanDownload(CefBrowser browser, string url, string requestMethod) => false;
        }

        /// <summary>
        /// Pages asking for more than a web page gets (your location, notifications, the clipboard, devices on your own
        /// network, camera and microphone...): there is nobody to ask on a screen in a game, so the answer is no.
        /// Answering also lets the page carry on, instead of waiting forever for a question nobody sees.
        /// </summary>
        private sealed class Permissions : CefPermissionHandler
        {
            private readonly WebBrowser o;
            public Permissions(WebBrowser o) { this.o = o; }

            protected override bool OnRequestMediaAccessPermission(CefBrowser browser, CefFrame frame, string requestingOrigin,
                CefMediaAccessPermissionTypes requestedPermissions, CefMediaAccessCallback callback)
            {
                o.lastPermission = "media " + requestedPermissions;
                Interlocked.Increment(ref o.permissionsRefused);
                callback.Cancel();
                return true;
            }

            protected override bool OnShowPermissionPrompt(CefBrowser browser, ulong promptId, string requestingOrigin,
                CefPermissionRequestTypes requestedPermissions, CefPermissionPromptCallback callback)
            {
                o.lastPermission = PermissionName(requestedPermissions);
                Interlocked.Increment(ref o.permissionsRefused);
                callback.Continue(CefPermissionRequestResult.Deny);
                return true;
            }

            /// <summary>Chromium's newer kinds have no name in the bindings yet (bits 25-28 of cef_permission_request_types_t).</summary>
            private static string PermissionName(CefPermissionRequestTypes types)
            {
                uint bits = (uint)types;
                var names = new List<string>();
                if ((bits & (1u << 25)) != 0) names.Add("LocalNetworkAccess");
                if ((bits & (1u << 26)) != 0) names.Add("LocalNetwork");
                if ((bits & (1u << 27)) != 0) names.Add("LoopbackNetwork");
                if ((bits & (1u << 28)) != 0) names.Add("Sensors");
                uint rest = bits & ~(0xFu << 25);
                if (rest != 0 || names.Count == 0) names.Add(((CefPermissionRequestTypes)rest).ToString());
                return string.Join(", ", names);
            }
        }

        private sealed class RenderHandler : CefRenderHandler
        {
            private readonly WebBrowser o;
            public RenderHandler(WebBrowser o) { this.o = o; }

            protected override CefAccessibilityHandler GetAccessibilityHandler() => null;

            protected override void GetViewRect(CefBrowser browser, out CefRectangle rect) => rect = new CefRectangle(0, 0, o.Width, o.Height);

            protected override bool GetScreenInfo(CefBrowser browser, CefScreenInfo screenInfo)
            {
                screenInfo.DeviceScaleFactor = 1f;
                screenInfo.Rectangle = new CefRectangle(0, 0, o.Width, o.Height);
                screenInfo.AvailableRectangle = screenInfo.Rectangle;
                return true;
            }

            protected override void OnPopupSize(CefBrowser browser, CefRectangle rect)
            {
                lock (o.frameLock) o.popupRect = rect;
            }

            protected override void OnPopupShow(CefBrowser browser, bool show)
            {
                lock (o.frameLock)
                {
                    o.popupShown = show;
                    if (!show) { o.popup = null; o.frameDirty = true; }
                }
            }

            protected override void OnPaint(CefBrowser browser, CefPaintElementType type, CefRectangle[] dirtyRects, IntPtr buffer, int width, int height)
                => o.OnPaint(type, buffer, width, height);

            protected override void OnAcceleratedPaint(CefBrowser browser, CefPaintElementType type, CefRectangle[] dirtyRects, in CefAcceleratedPaintInfo info) { }
            protected override void OnScrollOffsetChanged(CefBrowser browser, double x, double y) { }
            protected override void OnImeCompositionRangeChanged(CefBrowser browser, CefRange selectedRange, CefRectangle[] characterBounds) { }
        }

        private sealed class LifeSpan : CefLifeSpanHandler
        {
            private readonly WebBrowser o;
            public LifeSpan(WebBrowser o) { this.o = o; }

            protected override void OnAfterCreated(CefBrowser browser) => o.OnCreated(browser);

            /// <summary>
            /// No extra windows: links that would open a new window/tab open in this screen instead, if they lead to a
            /// web page. The load then passes OnBeforeBrowse like any other.
            /// </summary>
            protected override bool OnBeforePopup(CefBrowser browser, CefFrame frame, int popupId, string targetUrl, string targetFrameName,
                CefWindowOpenDisposition targetDisposition, bool userGesture, CefPopupFeatures popupFeatures, CefWindowInfo windowInfo,
                ref CefClient client, CefBrowserSettings settings, ref CefDictionaryValue extraInfo, ref bool noJavascriptAccess)
            {
                Interlocked.Increment(ref o.popupRequests);
                string page = UrlRules.Canonical(targetUrl, UrlRules.MaxLinkLength);
                if (page != null)
                {
                    // Not from inside this callback: the page is still in the middle of asking for its window.
                    CefEnvironment.PostUi(() =>
                    {
                        if (o.disposed) return;
                        o.gestureUrl = userGesture ? page : null;
                        browser.GetMainFrame()?.LoadUrl(page);
                    });
                }
                return true;
            }
        }

        private sealed class Display : CefDisplayHandler
        {
            private readonly WebBrowser o;
            public Display(WebBrowser o) { this.o = o; }

            protected override void OnAddressChange(CefBrowser browser, CefFrame frame, string url)
            {
                if (!frame.IsMain) return;
                o.StayMuted(browser);
                o.Address = url ?? "";
                if (!o.Address.StartsWith("data:", StringComparison.OrdinalIgnoreCase) && url != o.failedUrl) o.failedUrl = null;
                CefEnvironment.SaveLoginsSoon();
                try { o.AddressChanged?.Invoke(o.Address); } catch { }
            }

            protected override void OnTitleChange(CefBrowser browser, string title) => o.Title = title ?? "";
        }

        private sealed class Load : CefLoadHandler
        {
            private readonly WebBrowser o;
            public Load(WebBrowser o) { this.o = o; }

            protected override void OnLoadingStateChange(CefBrowser browser, bool isLoading, bool canGoBack, bool canGoForward)
            {
                o.IsLoading = isLoading;
                o.ApplyZoom(browser);
                o.StayMuted(browser);
                o.CanGoBack = canGoBack;
                o.CanGoForward = canGoForward;
                if (!isLoading) CefEnvironment.SaveLoginsSoon();
            }

            protected override void OnLoadError(CefBrowser browser, CefFrame frame, CefErrorCode errorCode, string errorText, string failedUrl)
            {
                if (!frame.IsMain || errorCode == CefErrorCode.Aborted) return;
                if (o.refusedUrl != null && failedUrl == o.refusedUrl) return; // stopped by us: a notice says why
                o.LastError = $"{errorText} ({errorCode})";
                o.failedUrl = UrlRules.IsBrowsable(failedUrl) ? failedUrl : null;
                string safe = System.Net.WebUtility.HtmlEncode(failedUrl ?? "");
                string err = System.Net.WebUtility.HtmlEncode(errorText ?? errorCode.ToString());
                frame.LoadUrl("data:text/html;charset=utf-8," + Uri.EscapeDataString(
                    "<html><body style='font-family:sans-serif;background:#1d2733;color:#e8eef5;padding:40px'>" +
                    "<h2>This page could not be opened</h2><p>" + safe + "</p><p style='color:#9fb3c8'>" + err + "</p></body></html>"));
            }
        }

        /// <summary>alert/confirm/prompt have no window to show in: answer them silently.</summary>
        private sealed class Dialogs : CefJSDialogHandler
        {
            protected override bool OnJSDialog(CefBrowser browser, string originUrl, CefJSDialogType dialogType, string message_text,
                string default_prompt_text, CefJSDialogCallback callback, out bool suppress_message)
            {
                suppress_message = true;
                return false;
            }

            protected override bool OnBeforeUnloadDialog(CefBrowser browser, string messageText, bool isReload, CefJSDialogCallback callback)
            {
                callback.Continue(true, "");
                return true;
            }

            protected override void OnResetDialogState(CefBrowser browser) { }
            protected override void OnDialogClosed(CefBrowser browser) { }
        }

        /// <summary>Right-click menus would need a native window: turn them off.</summary>
        private sealed class Menu : CefContextMenuHandler
        {
            protected override void OnBeforeContextMenu(CefBrowser browser, CefFrame frame, CefContextMenuParams state, CefMenuModel model) => model.Clear();
        }

        private sealed class AudioHandler : CefAudioHandler
        {
            private readonly AudioCapture cap;
            public AudioHandler(AudioCapture cap) { this.cap = cap; }

            protected override bool GetAudioParameters(CefBrowser browser, CefAudioParameters parameters)
            {
                parameters.ChannelLayout = CefChannelLayout.Stereo;
                parameters.SampleRate = 48000;
                return true;
            }

            protected override void OnAudioStreamStarted(CefBrowser browser, in CefAudioParameters parameters, int channels)
                => cap.Start(parameters.SampleRate, channels);

            protected override void OnAudioStreamPacket(CefBrowser browser, IntPtr data, int frames, long pts)
                => cap.Packet(data, frames);

            protected override void OnAudioStreamStopped(CefBrowser browser) => cap.Stop();

            protected override void OnAudioStreamError(CefBrowser browser, string message) => cap.Stop();
        }
    }

    /// <summary>
    /// PCM from the page, converted to interleaved 16-bit stereo chunks. Written on CEF's audio thread,
    /// read on the game's main thread.
    /// </summary>
    public sealed class AudioCapture
    {
        private readonly object sync = new object();
        private readonly Queue<short[]> chunks = new Queue<short[]>();
        private int channels = 2;
        private int queuedFrames;

        public volatile int SampleRate = 48000;
        public volatile bool Streaming;
        public long TotalFrames;

        /// <summary>Above this many queued frames (about 1 s) old audio is dropped so sound never lags far behind.</summary>
        public int MaxQueuedFrames => SampleRate;

        public void Start(int sampleRate, int ch)
        {
            lock (sync)
            {
                SampleRate = sampleRate > 0 ? sampleRate : 48000;
                channels = Math.Max(1, ch);
                Streaming = true;
            }
        }

        public void Stop() { Streaming = false; }

        public unsafe void Packet(IntPtr data, int frames)
        {
            if (frames <= 0 || data == IntPtr.Zero) return;
            float** planes = (float**)data;
            int ch;
            lock (sync) ch = channels;
            var pcm = new short[frames * 2];
            float* left = planes[0];
            float* right = ch > 1 ? planes[1] : planes[0];
            for (int i = 0; i < frames; i++)
            {
                pcm[i * 2] = ToShort(left[i]);
                pcm[i * 2 + 1] = ToShort(right[i]);
            }
            lock (sync)
            {
                chunks.Enqueue(pcm);
                queuedFrames += frames;
                while (queuedFrames > MaxQueuedFrames && chunks.Count > 1)
                    queuedFrames -= chunks.Dequeue().Length / 2;
            }
            System.Threading.Interlocked.Add(ref TotalFrames, frames);
        }

        private static short ToShort(float f)
        {
            if (f > 1f) f = 1f; else if (f < -1f) f = -1f;
            return (short)(f * 32767f);
        }

        /// <summary>Next stereo chunk or null.</summary>
        public short[] Take()
        {
            lock (sync)
            {
                if (chunks.Count == 0) return null;
                var c = chunks.Dequeue();
                queuedFrames -= c.Length / 2;
                return c;
            }
        }

        public void Clear()
        {
            lock (sync) { chunks.Clear(); queuedFrames = 0; }
        }

        /// <summary>
        /// Throw away the oldest waiting sound until at most <paramref name="maxFrames"/> wait (always keeps the newest
        /// chunk). Waiting sound is delay: Chromium times the video as if sound came out the moment it hands it over.
        /// </summary>
        public int DropOldest(int maxFrames)
        {
            int dropped = 0;
            lock (sync)
            {
                while (queuedFrames > maxFrames && chunks.Count > 1)
                {
                    int n = chunks.Dequeue().Length / 2;
                    queuedFrames -= n;
                    dropped += n;
                }
            }
            return dropped;
        }
    }
}
