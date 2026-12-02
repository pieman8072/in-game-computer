using System;
using System.Diagnostics;
using System.Runtime.InteropServices;
using IngameComputer.Browser;
using Vintagestory.API.Client;

namespace IngameComputer
{
    /// <summary>
    /// Updates a browser texture in place with glTexSubImage2D, through the OpenGL library the game already loaded.
    /// The game's own LoadOrUpdateTextureFromBgra only showed the first frame (a white page) and leaves stale mipmaps,
    /// so the game creates the texture once and every later frame is written here, without mipmaps.
    /// </summary>
    internal static class GlUpload
    {
        private const string Lib = "igc-opengl";
        private const int GL_TEXTURE_2D = 0x0DE1, GL_BGRA = 0x80E1, GL_UNSIGNED_BYTE = 0x1401,
            GL_TEXTURE_MIN_FILTER = 0x2801, GL_TEXTURE_MAG_FILTER = 0x2800, GL_LINEAR = 0x2601,
            GL_UNPACK_ALIGNMENT = 0x0CF5, GL_UNPACK_ROW_LENGTH = 0x0CF2;

        private static IntPtr handle;
        private static bool tried;
        public static bool Ready { get; private set; }
        public static string Problem { get; private set; } = "not checked";

        public static bool TryInit()
        {
            if (tried) return Ready;
            tried = true;
            try
            {
                foreach (ProcessModule m in Process.GetCurrentProcess().Modules)
                {
                    string n = (m.ModuleName ?? "").ToLowerInvariant();
                    if (n == "opengl32.dll" || n.StartsWith("libgl.so") || n.StartsWith("libopengl.so"))
                    {
                        handle = NativeLibrary.Load(m.FileName);
                        break;
                    }
                }
                if (handle == IntPtr.Zero) { Problem = "the game's OpenGL library is not loaded"; return false; }
                var prev = NativeResolvers.Extra;
                NativeResolvers.Extra = name => name == Lib ? handle : prev(name);
                Ready = true;
                Problem = null;
            }
            catch (Exception e) { Problem = e.Message; }
            return Ready;
        }

        /// <summary>Write a full BGRA frame into the texture (bound through the game, so its bind cache stays right).</summary>
        public static void Update(ICoreClientAPI capi, LoadedTexture tex, int[] pixels, int w, int h, bool first)
        {
            capi.Render.BindTexture2d(tex.TextureId);
            if (first)
            {
                glTexParameteri(GL_TEXTURE_2D, GL_TEXTURE_MIN_FILTER, GL_LINEAR);
                glTexParameteri(GL_TEXTURE_2D, GL_TEXTURE_MAG_FILTER, GL_LINEAR);
            }
            glPixelStorei(GL_UNPACK_ALIGNMENT, 4);
            glPixelStorei(GL_UNPACK_ROW_LENGTH, 0);
            glTexSubImage2D(GL_TEXTURE_2D, 0, 0, 0, w, h, GL_BGRA, GL_UNSIGNED_BYTE, pixels);
        }

        [DllImport(Lib)] private static extern void glTexSubImage2D(int target, int level, int x, int y, int w, int h, int format, int type, int[] pixels);
        [DllImport(Lib)] private static extern void glTexParameteri(int target, int pname, int param);
        [DllImport(Lib)] private static extern void glPixelStorei(int pname, int param);
    }
}
