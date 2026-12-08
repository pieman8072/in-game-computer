using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Text;
using IngameComputer.Browser;
using Vintagestory.API.Client;
using Vintagestory.API.Common;
using Vintagestory.API.Config;
using Vintagestory.API.MathTools;
using Vintagestory.API.Util;
using Xilium.CefGlue;

namespace IngameComputer
{
    /// <summary>
    /// Client side: runs a browser for each nearby computer (nearest first, up to MaxActiveScreens), draws it on the
    /// screen in the world and in the computer's window, and plays its sound from the screen.
    /// </summary>
    public sealed class ScreenManager : IRenderer
    {
        private readonly ICoreClientAPI capi;
        private readonly Mod mod;
        private readonly Dictionary<BlockPos, BlockEntityComputer> known = new Dictionary<BlockPos, BlockEntityComputer>();
        private readonly Dictionary<BlockPos, ScreenSession> sessions = new Dictionary<BlockPos, ScreenSession>();
        private readonly long tickId;
        private MeshRef quad;
        private GuiDialogComputer dialog;
        private bool audioChecked;
        private bool disposed;

        public string DataDir { get; }
        public double RenderOrder => 0.5;
        public int RenderRange => 64;
        public ClientConfig Cfg => IngameComputerModSystem.ClientSettings;

        public ScreenManager(ICoreClientAPI capi, Mod mod)
        {
            this.capi = capi;
            this.mod = mod;
            DataDir = Path.Combine(GamePaths.DataPath, "ingamecomputer");
            isSinglePlayer = capi.IsSinglePlayer;
            capi.Event.RegisterRenderer(this, EnumRenderStage.Opaque, "ingamecomputer-screens");
            tickId = capi.Event.RegisterGameTickListener(_ => UpdateSessions(), 500);
            capi.Event.LeaveWorld += Dispose;
            // Ask about safety once, a while after the world has loaded (not during the busy start).
            capi.Event.LevelFinalize += () =>
            {
                if (!Cfg.SafetyChosen && Cfg.EnableBrowser)
                    capi.Event.RegisterCallback(_ => { if (!Cfg.SafetyChosen) ShowSafety(true); }, 45000);
            };

            MeshData m = QuadMeshUtil.GetQuad();
            m.Uv = new float[] { 0, 1, 1, 1, 1, 0, 0, 0 }; // u flipped vs. the sign renderer: pages showed mirrored
            m.Rgba = new byte[16];
            m.Rgba.Fill((byte)255);
            quad = capi.Render.UploadMesh(m);
        }

        // ------------------------------------------------------------------ computers coming and going

        public void Register(BlockEntityComputer be)
        {
            if (disposed) return;
            known[be.Pos.Copy()] = be;
            // Same computer, new block entity object (e.g. the chunk was sent again): keep its browser running.
            if (sessions.TryGetValue(be.Pos, out var s)) s.Computer = be;
        }

        public void Unregister(BlockPos pos)
        {
            known.Remove(pos);
            if (sessions.TryGetValue(pos, out var s)) { s.Dispose(); sessions.Remove(pos); }
            if (dialog != null && dialog.Pos.Equals(pos)) dialog.TryClose();
        }

        /// <summary>The server changed a computer's page: load it on our side.</summary>
        public void OnServerUrl(BlockEntityComputer be)
        {
            if (sessions.TryGetValue(be.Pos, out var s)) s.ServerUrlChanged(be.Url);
        }

        /// <summary>Only who opened the page changed (e.g. this player opened the same address): a waiting page may load now.</summary>
        public void OnServerOpener(BlockEntityComputer be)
        {
            if (sessions.TryGetValue(be.Pos, out var s) && s.PendingUrl != null && s.PendingUrl == be.Url && MayLoad(be, be.Url)) s.Approve();
        }

        // ------------------------------------------------------------------ the window

        public void OpenDialog(BlockEntityComputer be)
        {
            if (disposed) return;
            if (dialog != null && dialog.IsOpened()) dialog.TryClose();
            dialog = new GuiDialogComputer(capi, this, be);
            dialog.TryOpen();
            if (Cfg.EnableBrowser) StartEngine();
            UpdateSessions();
        }

        public void DialogClosed(GuiDialogComputer d)
        {
            if (dialog == d) dialog = null;
        }

        /// <summary>Close every running browser; they start again (with the current settings) within half a second.</summary>
        public void RestartScreens()
        {
            foreach (var s in sessions.Values) s.Dispose();
            sessions.Clear();
            UpdateSessions();
        }

        // ------------------------------------------------------------------ safety

        private readonly HashSet<string> approvedSites = new HashSet<string>();

        /// <summary>
        /// May this player's browser load <paramref name="url"/> without asking? Yes for their own pages, the server's home
        /// page, trusted and already allowed sites, single player (if trusted) or when asking is turned off.
        /// </summary>
        public bool MayLoad(BlockEntityComputer be, string url)
        {
            if (string.IsNullOrEmpty(url) || url == "about:blank") return true;
            if (TrustsEverything) return true;
            string by = be?.OpenedBy ?? "";
            if (by.Length == 0 || by == myName) return true;
            return SiteTrusted(url);
        }

        /// <summary>
        /// May a running page go to <paramref name="url"/> (link, script, redirect)? Called on CEF's thread, so it only
        /// reads settings and thread-safe state. Short links are refused when that's on; otherwise the same rules as
        /// <see cref="MayLoad"/>, and anything goes while this player is using the screen.
        /// </summary>
        public bool MayNavigate(ScreenSession s, string url)
        {
            if (url.StartsWith("data:") || url.StartsWith("about:")) return true;
            if (Cfg.BlockLinkShorteners && UrlRules.IsLinkShortener(url)) return false;
            if (TrustsEverything || s.Driving) return true;
            string by = s.Computer?.OpenedBy ?? "";
            if (by.Length == 0 || by == myName) return true;
            return SiteTrusted(url);
        }

        private bool TrustsEverything => (isSinglePlayer && Cfg.TrustAllInSinglePlayer) || !Cfg.AskBeforeOthersPages;
        private readonly bool isSinglePlayer;
        private volatile string myName = "";

        private bool SiteTrusted(string url)
        {
            if (BlockEntityComputer.HostMatches(url, Cfg.TrustedHosts)) return true;
            lock (approvedSites) return approvedSites.Contains(UrlRules.Host(url));
        }

        public void ApproveSite(string url)
        {
            string host = UrlRules.Host(url);
            if (host.Length > 0) lock (approvedSites) approvedSites.Add(host);
        }

        /// <summary>The safety settings changed: waiting pages that are now allowed load.</summary>
        public void SafetyChanged()
        {
            foreach (var s in sessions.Values)
                if (s.PendingUrl != null && MayLoad(s.Computer, s.PendingUrl)) s.Approve();
        }

        public void ShowSafety(bool firstTime)
        {
            if (disposed) return;
            safety?.TryClose();
            safety = new GuiDialogComputerSafety(capi, this, firstTime);
            safety.TryOpen();
        }

        private GuiDialogComputerSafety safety;

        /// <summary>Apply the page zoom setting to every running page.</summary>
        public void ApplyZoom()
        {
            foreach (var s in sessions.Values) s.Browser.SetZoom(s.Display.Zoom(Cfg));
        }

        /// <summary>Reload every running page (e.g. after a DNS change).</summary>
        public void ReloadScreens()
        {
            foreach (var s in sessions.Values) s.Browser.Reload();
        }

        /// <summary>Every picture found in the last update (computers and screen walls).</summary>
        public List<DisplayInfo> Displays { get; private set; } = new List<DisplayInfo>();

        private bool IsDialogOn(BlockPos origin) => dialog != null && dialog.Pos.Equals(origin);

        public ScreenSession SessionAt(BlockPos pos) => sessions.TryGetValue(pos, out var s) ? s : null;

        /// <summary>Send something to the server for this computer.</summary>
        public void Send(BlockPos pos, int packetId, string text)
        {
            capi.Network.SendBlockEntityPacket(pos, packetId, Encoding.UTF8.GetBytes(text ?? ""));
        }

        // ------------------------------------------------------------------ engine

        public void StartEngine()
        {
            if (!Cfg.EnableBrowser || CefEnvironment.State != EngineState.NotStarted) return;
            Directory.CreateDirectory(DataDir);
            mod.Logger.Notification("Starting the web browser engine (data in {0})", DataDir);
            CefEnvironment.UserAgentMode = Cfg.UserAgent ?? "";
            CefEnvironment.DnsMode = Cfg.Dns ?? "";
            CefEnvironment.SafeMode = Cfg.SafeMode;
            CefEnvironment.Begin(DataDir, InstallHelper,
                action => capi.Event.EnqueueMainThreadTask(action, "ingamecomputer-cef"),
                msg => mod.Logger.Notification("[browser] {0}", msg));
        }

        /// <summary>Unpack the Chromium helper program for this platform from our DLL.</summary>
        private void InstallHelper(string dir)
        {
            string res = "ingamecomputer.cefhelper-" + CefEnvironment.Rid + ".zip";
            using Stream s = typeof(ScreenManager).Assembly.GetManifestResourceStream(res)
                ?? throw new FileNotFoundException("The mod has no browser helper for " + CefEnvironment.Rid, res);
            using var zip = new ZipArchive(s, ZipArchiveMode.Read);
            zip.ExtractToDirectory(dir, true);
        }

        // ------------------------------------------------------------------ which screens run a browser

        private void UpdateSessions()
        {
            if (disposed) return;
            EntityPlayer me = capi.World.Player?.Entity;
            if (me == null) return;
            Vec3d eye = me.Pos.XYZ;
            myName = capi.World.Player?.PlayerName ?? "";
            double range = Cfg.ScreenRange;

            // Stale entries: the block entity object was replaced (keep the browser) or the computer is gone.
            foreach (var pos in known.Where(kv => capi.World.BlockAccessor.GetBlockEntity(kv.Key) != kv.Value).Select(kv => kv.Key).ToList())
            {
                var cur = capi.World.BlockAccessor.GetBlockEntity(pos);
                if (cur is BlockEntityComputer now) Register(now);
                // Only drop it when a different block is really there; a block entity that is briefly missing
                // while the game reloads the chunk must not restart the page (unload/remove events cover the rest).
                else if (cur != null || !(capi.World.BlockAccessor.GetBlock(pos) is BlockComputer)) Unregister(pos);
            }

            // Every picture: each computer, and each wall of joined screen panels (once, through its bottom-left panel).
            var displays = new List<DisplayInfo>();
            var inWall = new HashSet<BlockPos>();
            IBlockAccessor ba = capi.World.BlockAccessor;
            foreach (var be in known.Values)
            {
                if (be is BlockEntityScreen panel)
                {
                    if (inWall.Contains(be.Pos)) continue;
                    var g = panel.Group(ba);
                    foreach (var p in g.Members) inWall.Add(p);
                    if (!g.Valid) continue;
                    if (!(ba.GetBlockEntity(g.Origin) is BlockEntityScreen owner)) continue;
                    displays.Add(ScreenLayout.Display(g, owner));
                }
                else displays.Add(DisplayInfo.ForComputer(be));
            }
            Displays = displays;

            // New browsers start within ScreenRange. With KeepRunning, one that's already running carries on after you
            // walk away (the video keeps playing, its sound fades out) until its chunk unloads or nearer screens need
            // the slot (MaxActiveScreens).
            bool keep = Cfg.KeepRunning;
            var wanted = displays
                .Select(d => (d, dist: d.Center.DistanceTo(eye)))
                .Select(t => (t.d, t.dist, near: t.dist <= range + Math.Max(t.d.Width, t.d.Height) / 2))
                .Where(t => t.near || IsDialogOn(t.d.Origin) || (keep && sessions.ContainsKey(t.d.Origin)))
                .OrderBy(t => IsDialogOn(t.d.Origin) ? -1 : t.near ? t.dist : 100000 + t.dist)
                .Take(Math.Max(1, Cfg.MaxActiveScreens))
                .Select(t => t.d)
                .ToList();

            // A wall that changed size needs a browser of the new size.
            foreach (var w in wanted)
            {
                if (!sessions.TryGetValue(w.Origin, out var cur)) continue;
                if (cur.Display.SizeKey != w.SizeKey) { cur.Dispose(); sessions.Remove(w.Origin); }
                else { cur.Display = w; cur.Computer = w.Owner; }
            }

            // Turn off what's no longer wanted.
            foreach (var pos in sessions.Keys.Where(p => !wanted.Any(w => w.Origin.Equals(p))).ToList())
            {
                sessions[pos].Dispose();
                sessions.Remove(pos);
            }

            if (!Cfg.EnableBrowser || wanted.Count == 0) return;
            // Walking up to a computer starts the engine only if it's already downloaded; opening one downloads it.
            if (CefEnvironment.State == EngineState.NotStarted && CefEnvironment.IsDownloaded(DataDir)) StartEngine();
            if (CefEnvironment.State != EngineState.Ready) return;

            WatchHelpers();

            if (!audioChecked && Cfg.InWorldSound)
            {
                audioChecked = true;
                if (!OpenAL.TryInit())
                    mod.Logger.Warning("In-world web sound is off ({0}); pages play through your speakers instead.", OpenAL.Problem);
            }

            foreach (var d in wanted)
            {
                if (sessions.ContainsKey(d.Origin)) continue;
                try
                {
                    sessions[d.Origin.Copy()] = new ScreenSession(capi, this, d);
                    // One new browser per update (every 0.5 s): starting several at once is a noticeable hitch.
                    break;
                }
                catch (Exception e)
                {
                    mod.Logger.Error("Could not start a browser for the screen at {0}: {1}", d.Origin, e);
                    break;
                }
            }
        }

        // ------------------------------------------------------------------ crash diagnostics

        private readonly HashSet<int> watchedHelpers = new HashSet<int>();
        private int helperExitsLogged;

        /// <summary>Log how Chromium's helper processes end, so a crash has a name (exit code) in the client log.</summary>
        private void WatchHelpers()
        {
            if (helperExitsLogged > 20) return;
            try
            {
                foreach (var p in System.Diagnostics.Process.GetProcessesByName("IngameComputer.CefHelper"))
                {
                    if (!watchedHelpers.Add(p.Id)) { p.Dispose(); continue; }
                    p.EnableRaisingEvents = true;
                    p.Exited += (_, __) =>
                    {
                        try
                        {
                            int code = p.ExitCode;
                            if (code != 0 && helperExitsLogged++ <= 20)
                                mod.Logger.Warning("[browser] A Chromium helper process ended with exit code 0x{0:X8} ({1})", code, ExitCodeName(code));
                        }
                        catch { }
                    };
                }
            }
            catch { }
        }

        private static string ExitCodeName(int code)
        {
            switch ((uint)code)
            {
                case 0xC0000005: return "access violation";
                case 0xC00000FD: return "stack overflow";
                case 0xC0000409: return "fail-fast / stack buffer overrun (also CET shadow stack violation)";
                case 0xE0434352: return ".NET exception";
                case 0x80000003: return "breakpoint (Chromium CHECK failure)";
                case 0xC0000135: return "DLL not found";
                case 0xC000001D: return "illegal instruction";
                default: return "unknown";
            }
        }

        public bool InWorldSound => Cfg.InWorldSound && OpenAL.Ready;

        /// <summary>A page asked to go somewhere: only the player using the computer's window tells the server.</summary>
        public void OnBrowserAddress(ScreenSession s, string url)
        {
            bool usingWindow = dialog != null && dialog.Pos.Equals(s.Pos) && dialog.IsOpened();
            bool touchedLately = lastTouchMs.TryGetValue(s.Pos, out long t) && Environment.TickCount64 - t < TouchDriveMs;
            if (!usingWindow && !touchedLately) return;
            if (url.StartsWith("data:") || url == s.Computer.Url) return;
            if (UrlRules.Normalize(url) == null) return;
            Send(s.Pos, BlockEntityComputer.PacketNavigate, url);
        }

        // ------------------------------------------------------------------ touch screens

        /// <summary>After touching a screen, this player's page changes (link clicks) go to the server for this long.</summary>
        private const long TouchDriveMs = 60000;
        private readonly Dictionary<BlockPos, long> lastTouchMs = new Dictionary<BlockPos, long>();
        private ScreenSession hovered;
        private int hoverX = -1, hoverY = -1;

        /// <summary>Right-click on a screen panel: a click on the page there, or (sneaking, or no picture yet) the window.</summary>
        public void TouchOrOpen(BlockEntityScreen panel, BlockSelection sel, bool openWindow)
        {
            if (disposed) return;
            var g = panel.Group(capi.World.BlockAccessor);
            if (!g.Valid)
            {
                capi.TriggerIngameError(this, "ingamecomputer-screen", g.TooBig
                    ? Lang.Get("ingamecomputer:info-screen-toobig", ScreenLayout.MaxSide)
                    : Lang.Get("ingamecomputer:info-screen-notrect"));
                return;
            }
            if (!(capi.World.BlockAccessor.GetBlockEntity(g.Origin) is BlockEntityScreen owner)) return;
            var s = SessionAt(g.Origin);
            if (openWindow || s == null || !s.Browser.IsCreated)
            {
                OpenDialog(owner);
                return;
            }
            if (s.Approve()) return; // first touch on a waiting page loads it
            if (sel.Face != s.Display.Facing) return;
            Vec3d hit = sel.Position.ToVec3d().Add(sel.HitPosition);
            if (!s.Display.ToPixel(hit, s.Browser.Width, s.Browser.Height, out int px, out int py)) return;
            lastTouchMs[g.Origin.Copy()] = Environment.TickCount64;
            s.Drive(TouchDriveMs);
            var b = s.Browser;
            b.Focus(true);
            b.MouseMove(px, py, CefEventFlags.None);
            b.MouseButton(px, py, CefMouseButtonType.Left, false, 1, CefEventFlags.None);
            b.MouseButton(px, py, CefMouseButtonType.Left, true, 1, CefEventFlags.None);
        }

        /// <summary>Looking at a screen wall moves the page's mouse pointer there (hover menus, video controls).</summary>
        private void UpdateHover()
        {
            BlockSelection sel = capi.World.Player?.CurrentBlockSelection;
            ScreenSession over = null;
            int px = -1, py = -1;
            if (sel != null && !(dialog != null && dialog.IsOpened()))
            {
                foreach (var s in sessions.Values)
                {
                    var d = s.Display;
                    if (d.Members == null || sel.Face != d.Facing || !d.Members.Contains(sel.Position)) continue;
                    if (d.ToPixel(sel.Position.ToVec3d().Add(sel.HitPosition), s.Browser.Width, s.Browser.Height, out px, out py)) over = s;
                    break;
                }
            }
            if (hovered != over)
            {
                if (hovered != null && !hovered.Disposed) hovered.Browser.MouseLeave();
                hoverX = hoverY = -1; // coming back to the same spot must move the pointer again
            }
            hovered = over;
            if (over != null && (px != hoverX || py != hoverY))
            {
                over.Browser.MouseMove(px, py, CefEventFlags.None);
                hoverX = px; hoverY = py;
            }
        }

        // ------------------------------------------------------------------ drawing and sound

        public void OnRenderFrame(float dt, EnumRenderStage stage)
        {
            if (disposed || sessions.Count == 0) return;
            IRenderAPI rpi = capi.Render;
            Vec3d cam = capi.World.Player.Entity.CameraPos;
            float[] view = rpi.CameraMatrixOriginf;
            UpdateHover();

            foreach (var s in sessions.Values)
            {
                bool inWindow = IsDialogOn(s.Pos) && dialog.IsOpened();
                if (inWindow) s.Drive(3000);
                s.UpdateSound(cam, view);
                DisplayInfo d = s.Display;
                Vec3d c = d.Center;
                // Far away or behind you: don't spend time copying its frames (it keeps running all the same),
                // unless its window is open (the window shows the same texture).
                double size = Math.Max(1, Math.Max(d.Width, d.Height));
                bool visible = c.DistanceTo(cam) <= RenderRange + size && rpi.DefaultFrustumCuller.SphereInFrustum(c.X, c.Y, c.Z, size);
                if (visible || inWindow) s.UploadFrame();
                if (!visible || s.Texture == null || s.Texture.TextureId == 0) continue;

                var prog = rpi.PreparedStandardShader((int)Math.Floor(c.X), (int)Math.Floor(c.Y), (int)Math.Floor(c.Z));
                prog.ViewMatrix = view;
                prog.ProjectionMatrix = rpi.CurrentProjectionMatrix;
                prog.NormalShaded = 0;
                prog.ExtraGodray = 0;
                prog.SsaoAttn = 0;
                prog.AlphaTest = 0f;
                prog.OverlayOpacity = 0;
                prog.RgbaLightIn = new Vec4f(1, 1, 1, 1); // the screen glows: it doesn't get darker at night
                prog.Tex2D = s.Texture.TextureId;
                prog.ModelMatrix = ScreenGeometry.ModelMatrix(s.ModelMat, d.Center, d.Facing, d.Width, d.Height, cam).Values;
                rpi.RenderMesh(quad);
                prog.Stop();
            }
        }

        public void Dispose()
        {
            if (disposed) return;
            disposed = true;
            capi.Event.LeaveWorld -= Dispose;
            capi.Event.UnregisterGameTickListener(tickId);
            capi.Event.UnregisterRenderer(this, EnumRenderStage.Opaque);
            foreach (var s in sessions.Values) s.Dispose();
            sessions.Clear();
            known.Clear();
            dialog?.TryClose();
            safety?.TryClose();
            quad?.Dispose();
            quad = null;
        }
    }

    /// <summary>Where the picture sits on the block model (shapes/block/computer.json, screen facing north).</summary>
    public static class ScreenGeometry
    {
        public const float Width = 14f / 16f, Height = 7.875f / 16f;
        public const float CenterY = 8.4375f / 16f;
        /// <summary>Distance of the picture in front of the block centre, towards the way it faces.</summary>
        public const float Front = 1.2f / 16f;

        /// <summary>Rotation (degrees) that turns the +Z facing quad to face <paramref name="facing"/>.</summary>
        public static float RotY(BlockFacing facing)
        {
            switch (facing.Code)
            {
                case "north": return 180;
                case "east": return 90;
                case "west": return 270;
                default: return 0;
            }
        }

        /// <summary>A picture of <paramref name="width"/> x <paramref name="height"/> blocks centred at <paramref name="center"/>.</summary>
        public static Matrixf ModelMatrix(Matrixf m, Vec3d center, BlockFacing facing, float width, float height, Vec3d cam)
        {
            return m.Identity()
                .Translate(center.X - cam.X, center.Y - cam.Y, center.Z - cam.Z)
                .RotateY(RotY(facing) * GameMath.DEG2RAD)
                .Scale(0.5f * width, 0.5f * height, 1f);
        }

        public static Matrixf ModelMatrix(Matrixf m, BlockPos pos, BlockFacing facing, Vec3d cam)
        {
            return m.Identity()
                .Translate(pos.X - cam.X + 0.5, pos.InternalY - cam.Y + CenterY, pos.Z - cam.Z + 0.5)
                .RotateY(RotY(facing) * GameMath.DEG2RAD)
                .Translate(0, 0, Front)
                .Scale(0.5f * Width, 0.5f * Height, 1f);
        }

        /// <summary>World position of the screen centre.</summary>
        public static Vec3d Center(BlockPos pos, BlockFacing facing)
        {
            return new Vec3d(pos.X + 0.5 + facing.Normalf.X * Front, pos.InternalY + CenterY, pos.Z + 0.5 + facing.Normalf.Z * Front);
        }
    }
}
