using System;
using IngameComputer.Browser;
using Vintagestory.API.Client;
using Vintagestory.API.Common;
using Vintagestory.API.MathTools;
using Xilium.CefGlue;

namespace IngameComputer
{
    /// <summary>
    /// The live page inside the computer's window, as a normal GUI element: the game's composer routes mouse
    /// events to it when the pointer is over it, and keyboard events while it has focus (click into it to focus).
    /// </summary>
    public class GuiElementBrowserView : GuiElement
    {
        private readonly Func<ScreenSession> session;
        private bool mouseDown;
        private CefMouseButtonType downButton;
        private bool hovering;
        private long lastClickMs;
        private int lastX, lastY, clickCount;
        private int loggedClicks;

        public override bool Focusable => true;

        public GuiElementBrowserView(ICoreClientAPI capi, ElementBounds bounds, Func<ScreenSession> session) : base(capi, bounds)
        {
            this.session = session;
        }

        private WebBrowser Browser => session()?.Browser;

        public override void RenderInteractiveElements(float deltaTime)
        {
            var tex = session()?.Texture;
            if (tex == null || tex.TextureId == 0) return;
            api.Render.Render2DTexture(tex.TextureId, (float)Bounds.renderX, (float)Bounds.renderY,
                (float)Bounds.OuterWidth, (float)Bounds.OuterHeight, 50);
        }

        private void ToPage(WebBrowser b, int x, int y, out int px, out int py)
        {
            px = GameMath.Clamp((int)((x - Bounds.renderX) / Bounds.OuterWidth * b.Width), 0, b.Width - 1);
            py = GameMath.Clamp((int)((y - Bounds.renderY) / Bounds.OuterHeight * b.Height), 0, b.Height - 1);
        }

        private static CefMouseButtonType ToCef(EnumMouseButton b) =>
            b == EnumMouseButton.Right ? CefMouseButtonType.Right : b == EnumMouseButton.Middle ? CefMouseButtonType.Middle : CefMouseButtonType.Left;

        private CefEventFlags Mods()
        {
            var k = api.Input.KeyboardKeyStateRaw;
            return KeyMap.Modifiers(k[(int)GlKeys.LShift] || k[(int)GlKeys.RShift],
                k[(int)GlKeys.LControl] || k[(int)GlKeys.RControl], k[(int)GlKeys.LAlt] || k[(int)GlKeys.RAlt]);
        }

        public override void OnMouseDownOnElement(ICoreClientAPI capi, MouseEvent args)
        {
            base.OnMouseDownOnElement(capi, args); // marks it handled, so the composer gives us focus
            // A page another player opened: a left click allows it. No click on the question ever reaches a page.
            if (session()?.Page.Click(args.Button == EnumMouseButton.Left) == true) return;
            var b = Browser;
            loggedClicks++;
            if (b == null)
            {
                if (loggedClicks <= 5) api.Logger.Notification("[ingamecomputer] Click on the page, but no browser runs for this computer yet");
                return;
            }
            ToPage(b, args.X, args.Y, out int px, out int py);
            if (loggedClicks <= 5)
                api.Logger.Notification("[ingamecomputer] Click at {0},{1} -> page {2},{3} (browser created {4}, events sent {5}, dropped {6}, frames {7})",
                    args.X, args.Y, px, py, b.IsCreated, b.InputSent, b.InputDropped, b.FramesPainted);
            long now = Environment.TickCount64;
            clickCount = now - lastClickMs < 400 && Math.Abs(px - lastX) < 6 && Math.Abs(py - lastY) < 6 ? Math.Min(clickCount + 1, 3) : 1;
            lastClickMs = now; lastX = px; lastY = py;
            downButton = ToCef(args.Button);
            b.Focus(true);
            b.MouseMove(px, py, Mods());
            b.MouseButton(px, py, downButton, false, clickCount, Mods());
            mouseDown = true;
        }

        public override void OnMouseUp(ICoreClientAPI capi, MouseEvent args)
        {
            if (!mouseDown) { base.OnMouseUp(capi, args); return; }
            mouseDown = false;
            var b = Browser;
            if (b == null) return;
            ToPage(b, args.X, args.Y, out int px, out int py);
            b.MouseButton(px, py, downButton, true, clickCount, Mods());
            args.Handled = true;
        }

        public override void OnMouseMove(ICoreClientAPI capi, MouseEvent args)
        {
            var b = Browser;
            if (b == null) return;
            if (IsPositionInside(args.X, args.Y) || mouseDown)
            {
                hovering = true;
                ToPage(b, args.X, args.Y, out int px, out int py);
                var mods = Mods();
                if (mouseDown)
                {
                    mods |= downButton == CefMouseButtonType.Left ? CefEventFlags.LeftMouseButton
                        : downButton == CefMouseButtonType.Right ? CefEventFlags.RightMouseButton : CefEventFlags.MiddleMouseButton;
                }
                b.MouseMove(px, py, mods);
            }
            else if (hovering)
            {
                hovering = false;
                b.MouseLeave();
            }
        }

        public override void OnMouseWheel(ICoreClientAPI capi, MouseWheelEventArgs args)
        {
            var b = Browser;
            if (b == null || !IsPositionInside(capi.Input.MouseX, capi.Input.MouseY)) return;
            ToPage(b, capi.Input.MouseX, capi.Input.MouseY, out int px, out int py);
            b.MouseWheel(px, py, 0, (int)(args.deltaPrecise * 100), Mods());
            args.SetHandled(true);
        }

        public override void OnKeyDown(ICoreClientAPI capi, KeyEvent args)
        {
            var b = Browser;
            if (!HasFocus || b == null || args.KeyCode == (int)GlKeys.Escape) return;
            KeyMap.KeyDown(b, args.KeyCode, KeyMap.Modifiers(args.ShiftPressed, args.CtrlPressed, args.AltPressed));
            args.Handled = true;
        }

        public override void OnKeyPress(ICoreClientAPI capi, KeyEvent args)
        {
            var b = Browser;
            if (!HasFocus || b == null) return;
            KeyMap.Char(b, args.KeyChar, KeyMap.Modifiers(args.ShiftPressed, args.CtrlPressed, args.AltPressed));
            args.Handled = true;
        }

        public override void OnKeyUp(ICoreClientAPI capi, KeyEvent args)
        {
            var b = Browser;
            if (!HasFocus || b == null || args.KeyCode == (int)GlKeys.Escape) return;
            KeyMap.KeyUp(b, args.KeyCode, KeyMap.Modifiers(args.ShiftPressed, args.CtrlPressed, args.AltPressed));
            args.Handled = true;
        }

        public override void OnFocusGained()
        {
            base.OnFocusGained();
            Browser?.Focus(true);
        }

        public override void OnFocusLost()
        {
            base.OnFocusLost();
            Browser?.Focus(false);
        }

        /// <summary>The window closed: let go of everything.</summary>
        public void Release()
        {
            mouseDown = false;
            hovering = false;
            Browser?.Focus(false);
            Browser?.MouseLeave();
        }
    }
}
