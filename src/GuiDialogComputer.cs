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
        private const double PageW = 960, PageH = 540;

        private readonly ScreenManager manager;
        private readonly BlockEntityComputer be;
        private readonly long tickId;
        private ElementBounds pageBounds;
        private bool pageFocused;
        private bool mouseDownInPage;
        private long lastClickMs;
        private int lastClickX, lastClickY, clickCount;
        private string lastShownAddress;
        private GuiDialogComputerSounds sounds;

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
            ElementBounds url = ElementBounds.Fixed(164, top, 506, bh);
            ElementBounds go = ElementBounds.Fixed(676, top, 40, bh);
            ElementBounds snd = ElementBounds.Fixed(722, top, 80, bh);
            ElementBounds vol = ElementBounds.Fixed(810, top + 3, 150, 20);
            pageBounds = ElementBounds.Fixed(0, top + bh + 8, PageW, PageH);
            ElementBounds status = ElementBounds.Fixed(0, top + bh + 8 + PageH + 6, PageW, 20);

            ElementBounds bg = ElementBounds.Fill.WithFixedPadding(GuiStyle.ElementToDialogPadding);
            bg.BothSizing = ElementSizing.FitToChildren;
            bg.WithChildren(back, fwd, reload, home, url, go, snd, vol, pageBounds, status);
            ElementBounds dialogBounds = ElementStdBounds.AutosizedMainDialog.WithAlignment(EnumDialogArea.CenterMiddle);

            CairoFont small = CairoFont.WhiteSmallText();
            SingleComposer = capi.Gui.CreateCompo("ingamecomputer-" + be.Pos, dialogBounds)
                .AddShadedDialogBG(bg)
                .AddDialogTitleBar(Lang.Get("ingamecomputer:gui-title"), () => TryClose())
                .BeginChildElements(bg)
                    .AddSmallButton("<", () => { Session?.Browser.GoBack(); return true; }, back, EnumButtonStyle.Small, "back")
                    .AddSmallButton(">", () => { Session?.Browser.GoForward(); return true; }, fwd, EnumButtonStyle.Small, "fwd")
                    .AddSmallButton("@", () => { Session?.Browser.Reload(); return true; }, reload, EnumButtonStyle.Small, "reload")
                    .AddSmallButton(Lang.Get("ingamecomputer:gui-home"), () => { manager.Send(be.Pos, BlockEntityComputer.PacketNavigate, ""); return true; }, home, EnumButtonStyle.Small, "home")
                    .AddTextInput(url, _ => { }, small, "url")
                    .AddSmallButton(Lang.Get("ingamecomputer:gui-go"), () => { Navigate(); return true; }, go, EnumButtonStyle.Small, "go")
                    .AddSmallButton(Lang.Get("ingamecomputer:gui-sounds"), () => { OpenSounds(); return true; }, snd, EnumButtonStyle.Small, "sounds")
                    .AddSlider(OnVolume, vol, "volume")
                    .AddInset(pageBounds, 2, 0.6f)
                    .AddDynamicText("", small, status, "status")
                .EndChildElements()
                .Compose();

            SingleComposer.GetSlider("volume").SetValues(be.Volume, 0, 100, 1, "%");
            SingleComposer.GetTextInput("url").SetPlaceHolderText(Lang.Get("ingamecomputer:gui-urlhint"));
            SingleComposer.GetTextInput("url").SetValue(be.Url ?? "");
            lastShownAddress = be.Url;
        }

        private ScreenSession Session => manager.SessionAt(be.Pos);

        private bool OnVolume(int v)
        {
            manager.Send(be.Pos, BlockEntityComputer.PacketVolume, v.ToString());
            return true;
        }

        private void Navigate()
        {
            string text = SingleComposer.GetTextInput("url").GetText();
            manager.Send(be.Pos, BlockEntityComputer.PacketNavigate, text);
            SingleComposer.GetTextInput("url").SetValue(text);
            FocusPage();
        }

        private void OpenSounds()
        {
            if (sounds != null && sounds.IsOpened()) { sounds.TryClose(); return; }
            sounds = new GuiDialogComputerSounds(capi, manager, be);
            sounds.TryOpen();
        }

        /// <summary>Keep the address bar, title and status line up to date.</summary>
        private void Refresh()
        {
            if (!IsOpened()) return;
            var s = Session;
            string status;
            if (!manager.Cfg.EnableBrowser) status = Lang.Get("ingamecomputer:status-disabled");
            else if (CefEnvironment.State != EngineState.Ready) status = CefEnvironment.StatusText();
            else if (s == null) status = Lang.Get("ingamecomputer:status-starting");
            else if (s.Browser.IsLoading) status = Lang.Get("ingamecomputer:status-loading");
            else status = string.IsNullOrEmpty(s.Browser.Title) ? "" : s.Browser.Title;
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

        // ------------------------------------------------------------------ the page

        public override void OnRenderGUI(float deltaTime)
        {
            base.OnRenderGUI(deltaTime);
            var tex = Session?.Texture;
            if (tex == null || tex.TextureId == 0) return;
            capi.Render.Render2DTexture(tex.TextureId, (float)pageBounds.renderX, (float)pageBounds.renderY,
                (float)pageBounds.OuterWidth, (float)pageBounds.OuterHeight, 80);
        }

        private bool InPage(int x, int y) =>
            x >= pageBounds.renderX && x < pageBounds.renderX + pageBounds.OuterWidth &&
            y >= pageBounds.renderY && y < pageBounds.renderY + pageBounds.OuterHeight;

        private void ToPage(WebBrowser b, int x, int y, out int px, out int py)
        {
            px = (int)((x - pageBounds.renderX) / pageBounds.OuterWidth * b.Width);
            py = (int)((y - pageBounds.renderY) / pageBounds.OuterHeight * b.Height);
            px = GameMath.Clamp(px, 0, b.Width - 1);
            py = GameMath.Clamp(py, 0, b.Height - 1);
        }

        private void FocusPage()
        {
            pageFocused = true;
            SingleComposer.UnfocusOwnElements();
            Session?.Browser.Focus(true);
        }

        private static CefMouseButtonType ToCef(EnumMouseButton b) =>
            b == EnumMouseButton.Right ? CefMouseButtonType.Right : b == EnumMouseButton.Middle ? CefMouseButtonType.Middle : CefMouseButtonType.Left;

        private CefEventFlags Mods()
        {
            var k = capi.Input.KeyboardKeyStateRaw;
            return KeyMap.Modifiers(k[(int)GlKeys.LShift] || k[(int)GlKeys.RShift],
                k[(int)GlKeys.LControl] || k[(int)GlKeys.RControl], k[(int)GlKeys.LAlt] || k[(int)GlKeys.RAlt]);
        }

        public override void OnMouseDown(MouseEvent args)
        {
            var b = Session?.Browser;
            if (b != null && InPage(args.X, args.Y))
            {
                FocusPage();
                ToPage(b, args.X, args.Y, out int px, out int py);
                long now = Environment.TickCount64;
                clickCount = now - lastClickMs < 400 && Math.Abs(px - lastClickX) < 6 && Math.Abs(py - lastClickY) < 6 ? Math.Min(clickCount + 1, 3) : 1;
                lastClickMs = now; lastClickX = px; lastClickY = py;
                b.MouseButton(px, py, ToCef(args.Button), false, clickCount, Mods());
                mouseDownInPage = true;
                args.Handled = true;
                return;
            }
            pageFocused = false;
            Session?.Browser.Focus(false);
            base.OnMouseDown(args);
        }

        public override void OnMouseUp(MouseEvent args)
        {
            var b = Session?.Browser;
            if (b != null && mouseDownInPage)
            {
                mouseDownInPage = false;
                ToPage(b, args.X, args.Y, out int px, out int py);
                b.MouseButton(px, py, ToCef(args.Button), true, clickCount, Mods());
                args.Handled = true;
                return;
            }
            base.OnMouseUp(args);
        }

        private bool hovering;

        public override void OnMouseMove(MouseEvent args)
        {
            var b = Session?.Browser;
            if (b != null && (InPage(args.X, args.Y) || mouseDownInPage))
            {
                hovering = true;
                ToPage(b, args.X, args.Y, out int px, out int py);
                var mods = Mods();
                if (mouseDownInPage) mods |= CefEventFlags.LeftMouseButton;
                b.MouseMove(px, py, mods);
            }
            else if (hovering)
            {
                hovering = false;
                b?.MouseLeave();
            }
            base.OnMouseMove(args);
        }

        public override void OnMouseWheel(MouseWheelEventArgs args)
        {
            var b = Session?.Browser;
            if (b != null && InPage(capi.Input.MouseX, capi.Input.MouseY))
            {
                ToPage(b, capi.Input.MouseX, capi.Input.MouseY, out int px, out int py);
                b.MouseWheel(px, py, 0, (int)(args.deltaPrecise * 100), Mods());
                args.SetHandled(true);
                return;
            }
            base.OnMouseWheel(args);
        }

        // ------------------------------------------------------------------ keyboard

        public override bool CaptureAllInputs() => IsOpened() && Focused;

        public override void OnKeyDown(KeyEvent args)
        {
            if (args.KeyCode == (int)GlKeys.Escape) { base.OnKeyDown(args); return; }
            var b = Session?.Browser;
            if (pageFocused && b != null)
            {
                KeyMap.KeyDown(b, args.KeyCode, KeyMap.Modifiers(args.ShiftPressed, args.CtrlPressed, args.AltPressed));
                args.Handled = true;
                return;
            }
            var input = SingleComposer.GetTextInput("url");
            if (input.HasFocus && (args.KeyCode == (int)GlKeys.Enter || args.KeyCode == (int)GlKeys.KeypadEnter))
            {
                Navigate();
                args.Handled = true;
                return;
            }
            base.OnKeyDown(args);
        }

        public override void OnKeyPress(KeyEvent args)
        {
            var b = Session?.Browser;
            if (pageFocused && b != null)
            {
                KeyMap.Char(b, args.KeyChar, KeyMap.Modifiers(args.ShiftPressed, args.CtrlPressed, args.AltPressed));
                args.Handled = true;
                return;
            }
            base.OnKeyPress(args);
        }

        public override void OnKeyUp(KeyEvent args)
        {
            var b = Session?.Browser;
            if (pageFocused && b != null)
            {
                KeyMap.KeyUp(b, args.KeyCode, KeyMap.Modifiers(args.ShiftPressed, args.CtrlPressed, args.AltPressed));
                args.Handled = true;
                return;
            }
            base.OnKeyUp(args);
        }

        // ------------------------------------------------------------------ closing

        public override void OnGuiClosed()
        {
            base.OnGuiClosed();
            pageFocused = false;
            mouseDownInPage = false;
            Session?.Browser.Focus(false);
            Session?.Browser.MouseLeave();
            sounds?.TryClose();
            capi.Event.UnregisterGameTickListener(tickId);
            manager.DialogClosed(this);
        }
    }
}
