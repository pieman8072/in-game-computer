using System;
using System.Linq;
using IngameComputer.Browser;
using Vintagestory.API.Client;
using Vintagestory.API.MathTools;

namespace IngameComputer
{
    /// <summary>One running browser for one computer on this client: its picture as a texture and its sound.</summary>
    public sealed class ScreenSession : IDisposable
    {
        private readonly ICoreClientAPI capi;
        private readonly ScreenManager manager;
        private readonly int[] pixels;
        private WorldAudio audio;
        private bool disposed;
        public bool Disposed => disposed;
        private string requestedUrl;
        /// <summary>A page this player didn't open that waits for them to allow it (a notice shows instead).</summary>
        public string PendingUrl { get; private set; }
        /// <summary>The address a notice of any kind stands in for (waiting, own-network or not a web page), or null.</summary>
        private string noticeUrl;
        private volatile bool mine;
        /// <summary>
        /// The page on this screen is one this player asked for in this game session (typed it, pressed Home, or browsed
        /// on from such a page), as this game itself recorded it. Read by the browser's thread.
        /// </summary>
        public bool Mine => mine;

        private long driveUntilMs;
        /// <summary>This player is using the screen (window open or touched lately): its pages go where they like.</summary>
        public bool Driving => Environment.TickCount64 < System.Threading.Interlocked.Read(ref driveUntilMs);
        public void Drive(long ms) => System.Threading.Interlocked.Exchange(ref driveUntilMs, Environment.TickCount64 + ms);

        public readonly BlockPos Pos;
        /// <summary>The game may swap the block entity object (chunk re-sent); the session follows it.</summary>
        public BlockEntityComputer Computer;
        public readonly WebBrowser Browser;
        public LoadedTexture Texture;
        public readonly Matrixf ModelMat = new Matrixf();

        /// <summary>Where the picture is drawn (refreshed by the manager; same size for the session's life).</summary>
        public DisplayInfo Display;

        public ScreenSession(ICoreClientAPI capi, ScreenManager manager, DisplayInfo display)
        {
            this.capi = capi;
            this.manager = manager;
            Display = display;
            var be = display.Owner;
            Computer = be;
            Pos = display.Origin.Copy();
            var cfg = manager.Cfg;
            display.PixelSize(cfg, out int w, out int h);
            pixels = new int[w * h];
            bool worldSound = manager.InWorldSound;
            requestedUrl = string.IsNullOrEmpty(be.Url) ? "about:blank" : be.Url;
            // Every page change (the first load, links, scripts, redirects) passes the player's own safety rules.
            Browser = new WebBrowser(PageFor(requestedUrl), w, h, cfg.FrameRate, worldSound,
                (url, gesture) => manager.Gate.MayNavigate(url, mine, Driving, gesture));
            Browser.SetZoom(display.Zoom(cfg));
            Browser.NavigationBlocked += url => capi.Event.EnqueueMainThreadTask(() =>
            {
                if (!disposed) Blocked(url);
            }, "ingamecomputer-blocked");
            Browser.RendererGone += why => capi.Logger.Warning("[ingamecomputer] The page renderer for the computer at {0} stopped ({1}); reloading the page", Pos, why);
            Browser.Created += () => capi.Logger.Notification("[ingamecomputer] Browser for the computer at {0} is ready ({1}x{2})", Pos, w, h);
            Browser.AddressChanged += url => capi.Event.EnqueueMainThreadTask(() =>
            {
                if (!disposed) manager.OnBrowserAddress(this, url);
            }, "ingamecomputer-address");
            if (worldSound)
            {
                try { audio = new WorldAudio(); }
                catch (Exception e) { capi.Logger.Warning("[ingamecomputer] No in-world sound for this screen: {0}", e.Message); }
            }
        }

        /// <summary>The server says this computer shows a new page.</summary>
        public void ServerUrlChanged(string url)
        {
            if (string.IsNullOrEmpty(url) || url == requestedUrl) return;
            requestedUrl = url;
            // Our own page went there by itself (a link, a redirect) and told the server: nothing to load.
            string page = UrlRules.Loadable(url);
            if (page != null && page != "about:blank" && page == UrlRules.Loadable(Browser.Address))
            {
                PendingUrl = noticeUrl = null;
                return;
            }
            Browser.LoadUrl(PageFor(url));
        }

        /// <summary>
        /// What to load for an address the server sent: the page itself if this player's own rules allow it, otherwise
        /// a notice. The server only supplies the address; whether it loads is decided here (see <see cref="PageGate"/>).
        /// </summary>
        private string PageFor(string serverUrl)
        {
            PageVerdict verdict = manager.Gate.Judge(serverUrl, out string page);
            PendingUrl = noticeUrl = null;
            mine = verdict == PageVerdict.Load && manager.Gate.IsOwn(page);
            string by = Computer?.OpenedBy;
            // The name comes from the server: shown for information only, never used to decide anything.
            string who = string.IsNullOrWhiteSpace(by) || by == BlockEntityComputer.UnknownOpener ? "Someone" : by.Trim();
            if (who.Length > 32) who = who.Substring(0, 32) + "...";
            switch (verdict)
            {
                case PageVerdict.Load:
                    return page;
                case PageVerdict.Ask:
                    PendingUrl = noticeUrl = page;
                    return Page("&#128274;", who + " opened " + UrlRules.Host(page),
                        "Pages you didn't open in this game session only load when you allow them.<br>Click here (or right-click the screen) to load it.", true);
                case PageVerdict.LocalOnly:
                    noticeUrl = page;
                    return Page("&#127968;", who + " opened an address on your own network",
                        UrlRules.Host(page) + " is on your PC or home network. Addresses like that only load when you type them in yourself.", false);
                default:
                    noticeUrl = serverUrl;
                    return Page("&#9940;", "This address can't be shown", "It isn't a web page address.", false);
            }
        }

        /// <summary>The player allowed the waiting page (clicked it): load it, and trust its site for this game session.</summary>
        public bool Approve()
        {
            if (PendingUrl == null) return false;
            string url = PendingUrl;
            PendingUrl = noticeUrl = null;
            manager.Gate.ApproveSite(url);
            Browser.LoadUrl(url);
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
            if (manager.Gate.Judge(url, out _) != PageVerdict.Load) return;
            Browser.LoadUrl(PageFor(url));
        }

        /// <summary>The page tried to go somewhere the safety rules don't allow (a redirect, a script, a short link).</summary>
        private void Blocked(string url)
        {
            if (manager.Cfg.BlockLinkShorteners && UrlRules.IsLinkShortener(url))
            {
                PendingUrl = noticeUrl = null;
                Browser.LoadUrl(Page("&#9940;", "Short links are turned off", UrlRules.Host(url) +
                    " hides where a link really goes.<br>You can turn this off under Settings, Safety.", false));
                return;
            }
            switch (manager.Gate.WhyBlocked(url))
            {
                case PageVerdict.Ask:
                    PendingUrl = noticeUrl = UrlRules.Canonical(url);
                    Browser.LoadUrl(Page("&#128274;", "The page tried to open " + UrlRules.Host(url),
                        "Pages you didn't open only go where you allow.<br>Click here (or right-click the screen) to load it.", true));
                    break;
                case PageVerdict.LocalOnly:
                    PendingUrl = null;
                    noticeUrl = UrlRules.Canonical(url);
                    Browser.LoadUrl(Page("&#127968;", "The page tried to open an address on your own network",
                        UrlRules.Host(url) + " is on your PC or home network. That only loads when you ask for it yourself.", false));
                    break;
                // Not a web address at all (a link that starts another program, a browser-internal page...): the
                // browser already refused it; the page stays as it is.
            }
        }

        /// <summary>A notice page. <paramref name="title"/> is encoded; <paramref name="html"/> must be safe already
        /// apart from the host names put in by the callers, which are encoded here too.</summary>
        private static string Page(string icon, string title, string html, bool clickable)
        {
            string t = System.Net.WebUtility.HtmlEncode(title);
            string body = string.Join("<br>", html.Split(new[] { "<br>" }, StringSplitOptions.None).Select(System.Net.WebUtility.HtmlEncode));
            return "data:text/html;charset=utf-8," + Uri.EscapeDataString(
                "<html><body style='margin:0;height:100vh;display:flex;align-items:center;justify-content:center;" +
                "font-family:sans-serif;background:#1d2733;color:#e8eef5;cursor:" + (clickable ? "pointer" : "default") + ";text-align:center'><div>" +
                "<div style='font-size:7vh'>" + icon + "</div><h1 style='font-size:5vh'>" + t + "</h1>" +
                "<p style='font-size:3vh;color:#9fb3c8'>" + body + "</p></div></body></html>");
        }

        /// <summary>Copy a new frame (if any) into the texture. Main thread.</summary>
        public void UploadFrame()
        {
            if (disposed || !Browser.TakeFrame(pixels)) return;
            bool first = Texture == null;
            if (first)
            {
                // The game creates the texture; later frames are written straight into it (see GlUpload).
                Texture = new LoadedTexture(capi, 0, Browser.Width, Browser.Height);
                capi.Render.LoadOrUpdateTextureFromBgra(pixels, true, 0, ref Texture);
            }
            if (GlUpload.TryInit()) GlUpload.Update(capi, Texture, pixels, Browser.Width, Browser.Height, first);
            else
            {
                if (first) capi.Logger.Warning("[ingamecomputer] Direct texture updates unavailable ({0}); using the game's upload.", GlUpload.Problem);
                if (!first) capi.Render.LoadOrUpdateTextureFromBgra(pixels, true, 0, ref Texture);
            }
        }

        /// <summary>Feed the page's sound to OpenAL, from the screen's position relative to the camera.</summary>
        public void UpdateSound(Vec3d cam, float[] view)
        {
            if (disposed) return;
            var cfg = manager.Cfg;
            Vec3d c = Display.Center;
            double dx = c.X - cam.X, dy = c.Y - cam.Y, dz = c.Z - cam.Z;
            double dist = Math.Sqrt(dx * dx + dy * dy + dz * dz);
            float range = Math.Max(1f, cfg.SoundRange);

            if (Browser.Audio == null)
            {
                // Sound goes straight to the speakers: at least stop hearing it from far away.
                bool muted = dist > range || cfg.Volume <= 0 || Computer.Volume <= 0;
                if (muted != lastMuted) { Browser.SetMuted(muted); lastMuted = muted; }
                return;
            }

            if (audio != null && !audio.StillValid)
            {
                // The game restarted its sound (e.g. directional audio toggled in the settings): our source is gone.
                audio.Dispose();
                audio = null;
                restartLogged = false;
            }
            if (audio == null)
            {
                Browser.Audio.Clear();
                if (Environment.TickCount64 < nextAudioTry || OpenAL.alcGetCurrentContext() == IntPtr.Zero) return;
                nextAudioTry = Environment.TickCount64 + 1000;
                try
                {
                    audio = new WorldAudio();
                    if (!restartLogged) capi.Logger.Notification("[ingamecomputer] In-world sound for the computer at {0} (re)started", Pos);
                    restartLogged = true;
                }
                catch (Exception e)
                {
                    if (!restartLogged) capi.Logger.Warning("[ingamecomputer] Could not start in-world sound yet: {0}", e.Message);
                    restartLogged = true;
                    return;
                }
            }

            float fade = (float)Math.Max(0, 1 - dist / range);
            float gain = fade * fade * GameMath.Clamp(cfg.Volume, 0, 1) * Computer.Volume / 100f
                * GameMath.Clamp(capi.Settings.Int.Get("soundLevel", 100), 0, 100) / 100f;
            // Into the listener's frame (camera space: x right, y up, -z ahead); only the direction matters.
            float ex = (float)(view[0] * dx + view[4] * dy + view[8] * dz);
            float ey = (float)(view[1] * dx + view[5] * dy + view[9] * dz);
            float ez = (float)(view[2] * dx + view[6] * dy + view[10] * dz);
            float len = Math.Max(1f, (float)Math.Sqrt(ex * ex + ey * ey + ez * ez));
            audio.Update(Browser.Audio, ex / len, ey / len, ez / len, gain);
        }

        private bool lastMuted;
        private long nextAudioTry;
        private bool restartLogged = true;

        public void Dispose()
        {
            if (disposed) return;
            disposed = true;
            Browser.Dispose();
            audio?.Dispose();
            Texture?.Dispose();
            Texture = null;
        }
    }
}
