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
        /// <summary>A page another player opened that waits for this player to allow it (a notice shows instead).</summary>
        public string PendingUrl { get; private set; }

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
            Browser = new WebBrowser(PageFor(requestedUrl), w, h, cfg.FrameRate, worldSound);
            Browser.SetZoom(display.Zoom(cfg));
            // Every page change (links, scripts, redirects) passes the same safety rules as pages from the server.
            Browser.NavigationFilter = (url, gesture) => manager.MayNavigate(this, url);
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
            if (url == Browser.Address) { PendingUrl = null; return; } // our own page went there
            Browser.LoadUrl(PageFor(url));
        }

        /// <summary>The page itself, or (if this player hasn't allowed it) a notice saying who opened what.</summary>
        private string PageFor(string url)
        {
            if (manager.MayLoad(Computer, url)) { PendingUrl = null; return url; }
            PendingUrl = url;
            return Notice(url, Computer.OpenedBy);
        }

        /// <summary>The player allowed the waiting page (clicked it): load it, and trust its site for this game session.</summary>
        public bool Approve()
        {
            if (PendingUrl == null) return false;
            string url = PendingUrl;
            PendingUrl = null;
            manager.ApproveSite(url);
            Browser.LoadUrl(url);
            return true;
        }

        /// <summary>The page tried to go somewhere the safety rules don't allow (a redirect, a script, a short link).</summary>
        private void Blocked(string url)
        {
            if (manager.Cfg.BlockLinkShorteners && UrlRules.IsLinkShortener(url))
            {
                PendingUrl = null;
                Browser.LoadUrl(Page("&#9940;", "Short links are turned off", UrlRules.Host(url) +
                    " hides where a link really goes.<br>You can turn this off under Settings, Safety."));
                return;
            }
            PendingUrl = url;
            Browser.LoadUrl(Page("&#128274;", "The page tried to open " + UrlRules.Host(url),
                "Pages other players open only go where you allow.<br>Click here (or right-click the screen) to load it."));
        }

        public static string Notice(string url, string by) =>
            Page("&#128274;", (string.IsNullOrEmpty(by) || by == BlockEntityComputer.UnknownOpener ? "Someone" : by) + " opened " + UrlRules.Host(url),
                "Pages other players open only load when you allow them.<br>Click here (or right-click the screen) to load it.");

        /// <summary>A notice page. <paramref name="title"/> is encoded; <paramref name="html"/> must be safe already
        /// apart from the host names put in by the callers, which are encoded here too.</summary>
        private static string Page(string icon, string title, string html)
        {
            string t = System.Net.WebUtility.HtmlEncode(title);
            string body = string.Join("<br>", html.Split(new[] { "<br>" }, StringSplitOptions.None).Select(System.Net.WebUtility.HtmlEncode));
            return "data:text/html;charset=utf-8," + Uri.EscapeDataString(
                "<html><body style='margin:0;height:100vh;display:flex;align-items:center;justify-content:center;" +
                "font-family:sans-serif;background:#1d2733;color:#e8eef5;cursor:pointer;text-align:center'><div>" +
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
