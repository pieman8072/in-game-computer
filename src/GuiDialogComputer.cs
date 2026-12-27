using System;
using IngameComputer.Browser;
using Vintagestory.API.Client;
using Vintagestory.API.Common;
using Vintagestory.API.Config;
using Vintagestory.API.MathTools;
using Xilium.CefGlue;

namespace IngameComputer
{
    /// <summary>
    /// The computer's window: address bar, back/forward/reload/home, volume, the Sounds app, and the live page,
    /// which takes the mouse and keyboard once you click into it.
    /// </summary>
    public class GuiDialogComputer : GuiDialog
    {
        private const double PageW = 960;
        /// <summary>Page area height: follows the screen's shape (touch-screen walls aren't all 16:9).</summary>
        private double pageH = 540;

        private readonly ScreenManager manager;
        private readonly BlockEntityComputer be;
        private readonly long tickId;
        private ElementBounds pageBounds;
        private string lastShownAddress;
        private GuiDialogComputerSounds sounds;
        private GuiDialogComputerSettings settings;

        public BlockPos Pos => be.Pos;
        public override string ToggleKeyCombinationCode => null;
        public override bool PrefersUngrabbedMouse => true;
        public override EnumDialogType DialogType => EnumDialogType.Dialog;

        public GuiDialogComputer(ICoreClientAPI capi, ScreenManager manager, BlockEntityComputer be) : base(capi)
        {
            this.manager = manager;
            this.be = be;
            Compose();
            tickId = capi.Event.RegisterGameTickListener(_ => Refresh(), 200);
        }

        private void Compose()
        {
            double top = GuiStyle.TitleBarHeight + 6;
            const double bh = 26;
            ElementBounds back = ElementBounds.Fixed(0, top, 32, bh);
            ElementBounds fwd = ElementBounds.Fixed(36, top, 32, bh);
            ElementBounds reload = ElementBounds.Fixed(72, top, 32, bh);
            ElementBounds home = ElementBounds.Fixed(108, top, 50, bh);
            ElementBounds url = ElementBounds.Fixed(164, top, 420, bh);
            ElementBounds go = ElementBounds.Fixed(590, top, 40, bh);
            ElementBounds snd = ElementBounds.Fixed(636, top, 80, bh);
            ElementBounds set = ElementBounds.Fixed(722, top, 80, bh);
            ElementBounds vol = ElementBounds.Fixed(810, top + 3, 150, 20);
            double pageW = PageW;
            var display = be.GetDisplay(capi.World.BlockAccessor);
            if (display != null)
            {
                display.PixelSize(manager.Cfg, out int pw, out int ph);
                double aspect = (double)pw / ph;
                pageH = GameMath.Clamp(PageW / aspect, 200, 720);
                pageW = Math.Min(PageW, pageH * aspect);
            }
            pageBounds = ElementBounds.Fixed((PageW - pageW) / 2, top + bh + 8, pageW, pageH);
            ElementBounds status = ElementBounds.Fixed(0, top + bh + 8 + pageH + 6, PageW, 20);

            ElementBounds bg = ElementBounds.Fill.WithFixedPadding(GuiStyle.ElementToDialogPadding);
            bg.BothSizing = ElementSizing.FitToChildren;
            bg.WithChildren(back, fwd, reload, home, url, go, snd, set, vol, pageBounds, status);
            ElementBounds dialogBounds = ElementStdBounds.AutosizedMainDialog.WithAlignment(EnumDialogArea.CenterMiddle);

            CairoFont small = CairoFont.WhiteSmallText();
            SingleComposer = capi.Gui.CreateCompo("ingamecomputer-" + be.Pos, dialogBounds)
                .AddShadedDialogBG(bg)
                .AddDialogTitleBar(Lang.Get("ingamecomputer:gui-title"), () => TryClose())
                .BeginChildElements(bg)
                    .AddSmallButton("<", () => { Session?.Page.Back(); return true; }, back, EnumButtonStyle.Small, "back")
                    .AddSmallButton(">", () => { Session?.Page.Forward(); return true; }, fwd, EnumButtonStyle.Small, "fwd")
                    .AddSmallButton("@", () => { Session?.Page.Reload(); return true; }, reload, EnumButtonStyle.Small, "reload")
                    .AddSmallButton(Lang.Get("ingamecomputer:gui-home"), () => { manager.RequestPage(be.Pos, ""); return true; }, home, EnumButtonStyle.Small, "home")
                    .AddTextInput(url, _ => { }, small, "url")
                    .AddSmallButton(Lang.Get("ingamecomputer:gui-go"), () => { Navigate(); return true; }, go, EnumButtonStyle.Small, "go")
                    .AddSmallButton(Lang.Get("ingamecomputer:gui-sounds"), () => { OpenSounds(); return true; }, snd, EnumButtonStyle.Small, "sounds")
                    .AddSmallButton(Lang.Get("ingamecomputer:gui-settings"), () => { OpenSettings(); return true; }, set, EnumButtonStyle.Small, "settings")
                    .AddSlider(OnVolume, vol, "volume")
                    .AddInset(pageBounds, 2, 0.6f)
                    .AddInteractiveElement(new GuiElementBrowserView(capi, pageBounds, () => Session), "page")
                    .AddDynamicText("", small, status, "status")
                .EndChildElements()
                .Compose();

            SingleComposer.GetSlider("volume").SetValues(be.Volume, 0, 100, 1, "%");
            SingleComposer.GetTextInput("url").SetPlaceHolderText(Lang.Get("ingamecomputer:gui-urlhint"));
            SingleComposer.GetTextInput("url").SetValue(be.Url ?? "");
            lastShownAddress = be.Url;
        }

        private ScreenSession Session => manager.SessionAt(be.Pos);

        private int? volumeToSend;
        private long volumeSentMs;

        private bool OnVolume(int v)
        {
            volumeToSend = v;
            SendVolume(false);
            return true;
        }

        /// <summary>The slider reports every step while it is dragged; the server hears about it a few times a second at most.</summary>
        private void SendVolume(bool now)
        {
            if (volumeToSend == null || (!now && Environment.TickCount64 - volumeSentMs < 250)) return;
            volumeSentMs = Environment.TickCount64;
            manager.Send(be.Pos, BlockEntityComputer.PacketVolume, volumeToSend.Value.ToString());
            volumeToSend = null;
        }

        private void Navigate()
        {
            string text = SingleComposer.GetTextInput("url").GetText();
            manager.RequestPage(be.Pos, text);
            SingleComposer.GetTextInput("url").SetValue(text);
            FocusPage();
        }

        private void OpenSettings()
        {
            if (settings != null && settings.IsOpened()) { settings.TryClose(); return; }
            sounds?.TryClose();
            settings = new GuiDialogComputerSettings(capi, manager);
            settings.TryOpen();
        }

        private void OpenSounds()
        {
            if (sounds != null && sounds.IsOpened()) { sounds.TryClose(); return; }
            settings?.TryClose();
            sounds = new GuiDialogComputerSounds(capi, manager, be);
            sounds.TryOpen();
        }

        /// <summary>Keep the address bar, title and status line up to date.</summary>
        private long openedMs = Environment.TickCount64, framesAtOpen = -1;
        private bool loggedFrames;

        private void Refresh()
        {
            if (!IsOpened()) return;
            if (!be.InReach(capi.World.Player?.Entity?.Pos.XYZ)) { TryClose(); return; }
            SendVolume(false);
            var s = Session;
            // One line for bug reports: is the page still being repainted while the window is open?
            if (s != null && framesAtOpen < 0) { framesAtOpen = s.Browser.FramesPainted; openedMs = Environment.TickCount64; }
            if (s != null && !loggedFrames && Environment.TickCount64 - openedMs > 10000)
            {
                loggedFrames = true;
                capi.Logger.Notification("[ingamecomputer] Page repainted {0} times in the first 10 s of the window (input events sent {1}, painted at {2}x{3} for a {4}x{5} screen, {6} resized)",
                    s.Browser.FramesPainted - framesAtOpen, s.Browser.InputSent, s.Browser.PaintWidth, s.Browser.PaintHeight,
                    s.Browser.Width, s.Browser.Height, s.Browser.ResizedPaints);
            }
            string status;
            if (!manager.Cfg.EnableBrowser) status = Lang.Get("ingamecomputer:status-disabled");
            else if (CefEnvironment.State != EngineState.Ready) status = CefEnvironment.StatusText();
            else if (s == null) status = Lang.Get("ingamecomputer:status-starting");
            else if (s.Browser.IsLoading) status = Lang.Get("ingamecomputer:status-loading");
            else status = s.Page.Title ?? "";
            if (status.Length > 120) status = status.Substring(0, 117) + "...";
            SingleComposer.GetDynamicText("status").SetNewText(status);

            var input = SingleComposer.GetTextInput("url");
            string addr = s?.Browser.Address;
            if (string.IsNullOrEmpty(addr) || addr.StartsWith("data:")) addr = be.Url;
            if (!input.HasFocus && addr != lastShownAddress)
            {
                input.SetValue(addr ?? "");
                lastShownAddress = addr;
            }
        }

        private void FocusPage()
        {
            SingleComposer.FocusElement(SingleComposer.GetElement("page").TabIndex);
        }

        // ------------------------------------------------------------------ keyboard

        public override bool CaptureAllInputs() => IsOpened() && Focused;

        public override void OnKeyDown(KeyEvent args)
        {
            var input = SingleComposer.GetTextInput("url");
            if (input.HasFocus && (args.KeyCode == (int)GlKeys.Enter || args.KeyCode == (int)GlKeys.KeypadEnter))
            {
                Navigate();
                args.Handled = true;
                return;
            }
            base.OnKeyDown(args);
        }

        // ------------------------------------------------------------------ closing

        public override void OnGuiClosed()
        {
            base.OnGuiClosed();
            SendVolume(true);
            (SingleComposer.GetElement("page") as GuiElementBrowserView)?.Release();
            sounds?.TryClose();
            settings?.TryClose();
            capi.Event.UnregisterGameTickListener(tickId);
            manager.DialogClosed(this);
        }
    }
}
