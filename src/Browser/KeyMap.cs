using System.Collections.Generic;
using Xilium.CefGlue;

namespace IngameComputer.Browser
{
    /// <summary>
    /// Turns the game's keys (Vintage Story GlKeys numbers) into the Windows virtual-key codes Chromium expects
    /// for keyboard events on every platform. No Vintage Story references: the numbers are copied from GlKeys.
    /// </summary>
    public static class KeyMap
    {
        private static readonly Dictionary<int, int> vk = Build();

        private static Dictionary<int, int> Build()
        {
            var m = new Dictionary<int, int>();
            for (int i = 0; i < 26; i++) m[83 + i] = 0x41 + i;          // A..Z
            for (int i = 0; i < 10; i++) m[109 + i] = 0x30 + i;         // Number0..9
            for (int i = 0; i < 24; i++) m[10 + i] = 0x70 + i;          // F1..F24
            for (int i = 0; i < 10; i++) m[67 + i] = 0x60 + i;          // Keypad0..9
            m[1] = 0x10; m[2] = 0x10;                                   // shift
            m[3] = 0x11; m[4] = 0x11;                                   // control
            m[5] = 0x12; m[6] = 0x12;                                   // alt
            m[7] = 0x5B; m[8] = 0x5C; m[9] = 0x5D;                      // win, menu
            m[45] = 0x26; m[46] = 0x28; m[47] = 0x25; m[48] = 0x27;     // up down left right
            m[49] = 0x0D; m[50] = 0x1B; m[51] = 0x20; m[52] = 0x09;     // enter escape space tab
            m[53] = 0x08; m[54] = 0x2D; m[55] = 0x2E;                   // backspace insert delete
            m[56] = 0x21; m[57] = 0x22; m[58] = 0x24; m[59] = 0x23;     // pgup pgdn home end
            m[60] = 0x14; m[61] = 0x91; m[62] = 0x2C; m[63] = 0x13; m[64] = 0x90;
            m[77] = 0x6F; m[78] = 0x6A; m[79] = 0x6D; m[80] = 0x6B; m[81] = 0x6E; m[82] = 0x0D;
            m[119] = 0xC0; m[120] = 0xBD; m[121] = 0xBB; m[122] = 0xDB; m[123] = 0xDD;
            m[124] = 0xBA; m[125] = 0xDE; m[126] = 0xBC; m[127] = 0xBE; m[128] = 0xBF; m[129] = 0xDC;
            return m;
        }

        public const int GlEnter = 49, GlKeypadEnter = 82, GlEscape = 50;

        /// <summary>Windows virtual-key code for a GlKeys number, or 0 if unknown.</summary>
        public static int ToVirtualKey(int glKey) => vk.TryGetValue(glKey, out int v) ? v : 0;

        public static CefEventFlags Modifiers(bool shift, bool ctrl, bool alt)
        {
            var f = CefEventFlags.None;
            if (shift) f |= CefEventFlags.ShiftDown;
            if (ctrl) f |= CefEventFlags.ControlDown;
            if (alt) f |= CefEventFlags.AltDown;
            return f;
        }

        /// <summary>A key went down: RawKeyDown, plus the Char event Chromium needs for Enter.</summary>
        public static void KeyDown(WebBrowser b, int glKey, CefEventFlags mods)
        {
            int code = ToVirtualKey(glKey);
            if (code == 0) return;
            b.SendKey(new CefKeyEvent { EventType = CefKeyEventType.RawKeyDown, WindowsKeyCode = code, Modifiers = mods, IsSystemKey = false });
            if (glKey == GlEnter || glKey == GlKeypadEnter)
                b.SendKey(new CefKeyEvent { EventType = CefKeyEventType.Char, WindowsKeyCode = '\r', Character = '\r', UnmodifiedCharacter = '\r', Modifiers = mods });
        }

        public static void KeyUp(WebBrowser b, int glKey, CefEventFlags mods)
        {
            int code = ToVirtualKey(glKey);
            if (code == 0) return;
            b.SendKey(new CefKeyEvent { EventType = CefKeyEventType.KeyUp, WindowsKeyCode = code, Modifiers = mods });
        }

        /// <summary>A typed character (already with shift/layout applied). Control characters are sent by KeyDown.</summary>
        public static void Char(WebBrowser b, char c, CefEventFlags mods)
        {
            if (c < 32 || c == 127) return;
            b.SendKey(new CefKeyEvent { EventType = CefKeyEventType.Char, WindowsKeyCode = c, Character = c, UnmodifiedCharacter = c, Modifiers = mods });
        }

        /// <summary>Type a whole string (used by the browser test).</summary>
        public static void Type(WebBrowser b, string text)
        {
            foreach (char c in text) Char(b, c, CefEventFlags.None);
        }
    }

    /// <summary>Address bar rules shared by the game and the test: what the user typed into something loadable.</summary>
    public static class UrlRules
    {
        public const int MaxLength = 2048;

        /// <summary>
        /// Turn address-bar text into a URL: adds https:// to bare addresses, turns other text into a search.
        /// Returns null for things a shared screen must never open (file:, javascript:, chrome: ...).
        /// </summary>
        public static string Normalize(string input, string searchUrl = "https://duckduckgo.com/?q=")
        {
            if (input == null) return null;
            string s = input.Trim();
            if (s.Length == 0) return null;
            if (s.Length > MaxLength) return null;
            string lower = s.ToLowerInvariant();
            if (lower.StartsWith("http://") || lower.StartsWith("https://"))
                return System.Uri.TryCreate(s, System.UriKind.Absolute, out _) ? s : null;
            if (lower == "about:blank") return "about:blank";
            int colon = lower.IndexOf(':');
            int slash = lower.IndexOf('/');
            if (colon > 0 && (slash < 0 || colon < slash))
            {
                // "localhost:8080" or "example.com:443/x" are host:port, anything else with a scheme is refused.
                bool hostPort = int.TryParse(lower.Substring(colon + 1).Split('/')[0], out _);
                if (!hostPort) return null;
            }
            bool looksLikeHost = !s.Contains(' ') && (s.Contains('.') || lower.StartsWith("localhost"));
            if (looksLikeHost)
            {
                string url = "https://" + s;
                return System.Uri.TryCreate(url, System.UriKind.Absolute, out _) ? url : null;
            }
            return searchUrl + System.Uri.EscapeDataString(s);
        }

        /// <summary>Host of a URL in lower case, or "".</summary>
        /// <summary>Link shorteners: the address doesn't show where the link really goes.</summary>
        public static readonly string[] LinkShorteners =
        {
            "bit.ly", "bitly.com", "tinyurl.com", "t.co", "goo.gl", "ow.ly", "is.gd", "v.gd", "buff.ly", "rebrand.ly",
            "cutt.ly", "shorturl.at", "tiny.cc", "rb.gy", "bl.ink", "s.id", "t.ly", "lnkd.in", "shorte.st", "adf.ly",
            "qrco.de", "tr.im", "short.io", "shorturl.com", "soo.gd", "clck.ru", "u.to", "x.co", "y2u.be", "shorturl.gg",
            "lnk.to", "trib.al", "dlvr.it", "rebrandly.com", "bitly.ws", "1url.com", "tny.im", "chilp.it",
        };

        public static bool IsLinkShortener(string url)
        {
            string h = Host(url);
            if (h.StartsWith("www.")) h = h.Substring(4);
            foreach (string s in LinkShorteners)
                if (h == s || h.EndsWith("." + s)) return true;
            return false;
        }

        public static string Host(string url) =>
            System.Uri.TryCreate(url ?? "", System.UriKind.Absolute, out var u) ? u.Host.ToLowerInvariant() : "";
    }
}
