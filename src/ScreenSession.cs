using System;
using IngameComputer.Browser;
using Vintagestory.API.Client;
using Vintagestory.API.Config;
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
        /// <summary>Which page this screen shows, and what waits for the player's OK.</summary>
        public readonly ScreenPage Page;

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
            Page = new ScreenPage(manager.Gate, () => Computer?.OpenedBy == BlockEntityComputer.UnknownOpener ? null : Computer?.OpenedBy,
                url => manager.Send(Pos, BlockEntityComputer.PacketNavigate, url),
                site => manager.Send(Pos, BlockEntityComputer.PacketCheckSite, site));
            // Every page change (the first load, links, scripts, redirects) passes the player's own safety rules.
            Browser = new WebBrowser(Page.Start(be.Url), w, h, cfg.FrameRate, worldSound, Page.MayNavigate, Page.NeedsHostCheck);
            Page.Browser = Browser;
            Browser.SetZoom(display.Zoom(cfg));
            Browser.NavigationBlocked += url => capi.Event.EnqueueMainThreadTask(() =>
            {
                if (disposed || Page.Blocked(url)) return;
                // Links that start other programs and the like are refused quietly, as before; a broken web address isn't.
                if (url.StartsWith("http", StringComparison.OrdinalIgnoreCase)) capi.TriggerIngameError(this, "ingamecomputer-url", Lang.Get("ingamecomputer:error-badlink"));
            }, "ingamecomputer-blocked");
            Browser.HostRefused += (url, why) => capi.Event.EnqueueMainThreadTask(() =>
            {
                if (!disposed) Page.NotOpened(url, why);
            }, "ingamecomputer-lookup");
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
