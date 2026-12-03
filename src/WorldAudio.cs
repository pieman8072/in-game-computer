using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Runtime.InteropServices;
using IngameComputer.Browser;

namespace IngameComputer
{
    /// <summary>
    /// Plays a browser's sound from a point in the world through the OpenAL device the game already opened,
    /// so it fades with distance and comes from the screen's direction. Main thread only.
    /// </summary>
    public sealed class WorldAudio : IDisposable
    {
        private uint source;
        private readonly Queue<uint> freeBuffers = new Queue<uint>();
        private readonly uint[] allBuffers = new uint[12];
        /// <summary>Frames in each buffer queued on the source, oldest first (to know how much sound is still ahead).</summary>
        private readonly Queue<int> queuedSizes = new Queue<int>();
        private int queuedFrames;
        private bool disposed;

        /// <summary>
        /// Sound kept queued in OpenAL, seconds. Every bit of it is delay behind the picture, so keep it small: enough
        /// to survive one slow game frame. (1.0.11 and older queued up to 12 chunks plus 1 s waiting: video and sound
        /// drifted apart after every hitch and never caught up.)
        /// </summary>
        public const float TargetSeconds = 0.10f;
        /// <summary>Sound still waiting in the capture queue beyond this (seconds) is dropped, so a hitch can't add lasting delay.</summary>
        public const float MaxWaitingSeconds = 0.05f;
        public long DroppedFrames;

        public static bool Available => OpenAL.Ready;

        /// <summary>The OpenAL context this sound lives in. The game makes a new one when sound settings change
        /// (e.g. directional audio on/off); our source then no longer exists and must be made again.</summary>
        public readonly IntPtr Context;

        /// <summary>False once the game switched OpenAL context or our source vanished: make a new WorldAudio.</summary>
        public bool StillValid
        {
            get
            {
                IntPtr cur = OpenAL.alcGetCurrentContext();
                return cur != IntPtr.Zero && cur == Context && OpenAL.alIsSource(source) != 0;
            }
        }

        public WorldAudio()
        {
            Context = OpenAL.alcGetCurrentContext();
            if (Context == IntPtr.Zero) throw new InvalidOperationException("no current OpenAL context");
            OpenAL.alGetError();
            OpenAL.alGenSources(1, out source);
            OpenAL.alGenBuffers(allBuffers.Length, allBuffers);
            foreach (uint b in allBuffers) freeBuffers.Enqueue(b);
            OpenAL.alSourcei(source, OpenAL.AL_SOURCE_RELATIVE, 1);
            OpenAL.alSourcef(source, OpenAL.AL_ROLLOFF_FACTOR, 0f);
            OpenAL.alSourcef(source, OpenAL.AL_GAIN, 0f);
            OpenAL.alSource3f(source, OpenAL.AL_POSITION, 0, 0, 0);
            int err = OpenAL.alGetError();
            if (err != 0) throw new InvalidOperationException("OpenAL error " + err);
        }

        /// <param name="cap">The browser's captured sound.</param>
        /// <param name="listenerSpace">Where the screen is, in the listener's frame (x right, y up, -z forward), blocks.</param>
        /// <param name="gain">0..1 loudness after distance fade.</param>
        public void Update(AudioCapture cap, float x, float y, float z, float gain)
        {
            if (disposed) return;
            // Recycle finished buffers.
            OpenAL.alGetSourcei(source, OpenAL.AL_BUFFERS_PROCESSED, out int done);
            while (done-- > 0)
            {
                uint b = 0;
                OpenAL.alSourceUnqueueBuffers(source, 1, ref b);
                freeBuffers.Enqueue(b);
                if (queuedSizes.Count > 0) queuedFrames -= queuedSizes.Dequeue();
            }
            // Feed new sound, but only up to the target delay.
            int rate = Math.Max(8000, cap.SampleRate);
            int target = (int)(rate * TargetSeconds);
            short[] chunk;
            while (freeBuffers.Count > 0 && (queuedFrames < target || queuedSizes.Count < 2) && (chunk = cap.Take()) != null)
            {
                uint b = freeBuffers.Dequeue();
                // OpenAL only places mono sound in 3D, so mix the page's stereo down.
                var mono = new short[chunk.Length / 2];
                for (int i = 0; i < mono.Length; i++) mono[i] = (short)((chunk[i * 2] + chunk[i * 2 + 1]) / 2);
                OpenAL.alBufferData(b, OpenAL.AL_FORMAT_MONO16, mono, mono.Length * 2, cap.SampleRate);
                OpenAL.alSourceQueueBuffers(source, 1, ref b);
                queuedSizes.Enqueue(mono.Length);
                queuedFrames += mono.Length;
            }
            // Whatever is still waiting beyond a little is late already: drop it instead of playing it late.
            DroppedFrames += cap.DropOldest((int)(rate * MaxWaitingSeconds));
            // Direction comes from the position; distance fade is in the gain (rolloff is off).
            OpenAL.alSource3f(source, OpenAL.AL_POSITION, x, y, z);
            OpenAL.alSourcef(source, OpenAL.AL_GAIN, Math.Clamp(gain, 0f, 1f));

            OpenAL.alGetSourcei(source, OpenAL.AL_SOURCE_STATE, out int st);
            OpenAL.alGetSourcei(source, OpenAL.AL_BUFFERS_QUEUED, out int queued);
            if (st != OpenAL.AL_PLAYING && queued >= 2) OpenAL.alSourcePlay(source);
        }

        public void Dispose()
        {
            if (disposed) return;
            disposed = true;
            // In another context (the game's sound restarted) our ids mean nothing or something else: leave them.
            if (OpenAL.alcGetCurrentContext() != Context) return;
            try
            {
                OpenAL.alSourceStop(source);
                OpenAL.alSourcei(source, OpenAL.AL_BUFFER, 0);
                OpenAL.alDeleteSources(1, ref source);
                OpenAL.alDeleteBuffers(allBuffers.Length, allBuffers);
            }
            catch { }
        }
    }

    /// <summary>
    /// The few OpenAL calls we need, bound to the OpenAL library the game itself loaded (same device and context).
    /// </summary>
    internal static class OpenAL
    {
        private const string Lib = "igc-openal";
        public const int AL_SOURCE_RELATIVE = 0x202, AL_POSITION = 0x1004, AL_GAIN = 0x100A, AL_BUFFER = 0x1009,
            AL_SOURCE_STATE = 0x1010, AL_PLAYING = 0x1012, AL_BUFFERS_QUEUED = 0x1015, AL_BUFFERS_PROCESSED = 0x1016,
            AL_ROLLOFF_FACTOR = 0x1021, AL_FORMAT_MONO16 = 0x1101;

        private static IntPtr handle;
        private static bool tried;
        public static bool Ready { get; private set; }
        public static string Problem { get; private set; } = "not checked";

        /// <summary>Find the game's OpenAL and check it has a current context. Call once CEF's resolver is installed.</summary>
        public static bool TryInit()
        {
            if (tried) return Ready;
            tried = true;
            try
            {
                foreach (ProcessModule m in Process.GetCurrentProcess().Modules)
                {
                    string n = (m.ModuleName ?? "").ToLowerInvariant();
                    // Native OpenAL only (the list also holds managed DLLs such as OpenTK.Audio.OpenAL.dll).
                    if (n == "openal32.dll" || n == "soft_oal.dll" || n.StartsWith("libopenal.so"))
                    {
                        handle = NativeLibrary.Load(m.FileName);
                        break;
                    }
                }
                if (handle == IntPtr.Zero) { Problem = "the game's OpenAL library is not loaded"; return false; }
                var prev = NativeResolvers.Extra;
                NativeResolvers.Extra = name => name == Lib ? handle : prev(name);
                if (alcGetCurrentContext() == IntPtr.Zero) { Problem = "no current OpenAL context"; return false; }
                Ready = true;
                Problem = null;
            }
            catch (Exception e)
            {
                Problem = e.Message;
                Ready = false;
            }
            return Ready;
        }

        [DllImport(Lib)] public static extern IntPtr alcGetCurrentContext();
        [DllImport(Lib)] public static extern int alGetError();
        [DllImport(Lib)] public static extern byte alIsSource(uint source);
        [DllImport(Lib)] public static extern void alGenSources(int n, out uint source);
        [DllImport(Lib)] public static extern void alDeleteSources(int n, ref uint source);
        [DllImport(Lib)] public static extern void alGenBuffers(int n, [Out] uint[] buffers);
        [DllImport(Lib)] public static extern void alDeleteBuffers(int n, uint[] buffers);
        [DllImport(Lib)] public static extern void alBufferData(uint buffer, int format, short[] data, int size, int freq);
        [DllImport(Lib)] public static extern void alSourceQueueBuffers(uint source, int n, ref uint buffer);
        [DllImport(Lib)] public static extern void alSourceUnqueueBuffers(uint source, int n, ref uint buffer);
        [DllImport(Lib)] public static extern void alGetSourcei(uint source, int param, out int value);
        [DllImport(Lib)] public static extern void alSourcei(uint source, int param, int value);
        [DllImport(Lib)] public static extern void alSourcef(uint source, int param, float value);
        [DllImport(Lib)] public static extern void alSource3f(uint source, int param, float x, float y, float z);
        [DllImport(Lib)] public static extern void alSourcePlay(uint source);
        [DllImport(Lib)] public static extern void alSourceStop(uint source);
    }
}
