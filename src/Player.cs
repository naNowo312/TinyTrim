// Plays a stretch of video: FFmpeg decodes, Windows' waveOut plays the sound, and the sound card is the clock.
using System;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Threading;

namespace TinyTrim
{
    public static class Player
    {
        /// <summary>
        /// Plays [from, to) and returns when done or cancelled. Blocks, so call it off the UI thread.
        /// show(pixels, time) is called for each frame; the pixel buffer is reused afterwards.
        /// </summary>
        public static void Play(VideoInfo v, double from, double to, int w, int h, Action<byte[], double> show, CancellationToken cancel)
        {
            if (!v.Regular) from = Engine.Snap(v, from, false);
            double fps = Math.Min(v.Fps, 60), length = to - from;
            Process sound = null;
            Speaker speaker = null;
            using (var pictures = Engine.OpenPictures(v, from, length, w, h, fps))
            using (cancel.Register(() => Engine.Kill(pictures)))
            {
                try
                {
                    if (v.Audio.Count > 0) sound = Engine.OpenSound(v, from, length);
                    var stream = pictures.StandardOutput.BaseStream;
                    var pixels = new byte[w * h * 4];
                    var clock = new Stopwatch();
                    for (int n = 0; Engine.Fill(stream, pixels, pixels.Length) == pixels.Length; n++)
                    {
                        if (cancel.IsCancellationRequested) return;
                        if (n == 0)
                        {
                            if (sound != null) speaker = Speaker.TryStart(sound, cancel);   // null when there is no sound device
                            clock.Start();
                        }
                        double due = n / fps, now;
                        while ((now = speaker != null ? speaker.Time : clock.Elapsed.TotalSeconds) < due)
                            if (cancel.WaitHandle.WaitOne(Math.Max(1, Math.Min(15, (int)((due - now) * 1000))))) return;
                        if (now - due < 2 / fps || n % 8 == 0) show(pixels, from + due);   // running late: skip some pictures to catch up
                    }
                    // Hold the last frame for its full length.
                    if (!cancel.IsCancellationRequested) cancel.WaitHandle.WaitOne((int)(1000 / fps));
                }
                finally
                {
                    if (speaker != null) speaker.Stop();
                    if (sound != null) { Engine.Kill(sound); sound.Dispose(); }
                    Engine.Kill(pictures);
                }
            }
        }

        class Speaker
        {
            const int Buffers = 6, BufferBytes = 48000 * 4 / 20;    // 6 x 50 ms

            IntPtr device;
            Thread thread;
            volatile bool stop;
            readonly object gate = new object();
            readonly Stopwatch afterEnd = new Stopwatch();
            double endTime;

            public static Speaker TryStart(Process source, CancellationToken cancel)
            {
                var f = new WaveFormat { Tag = 1, Channels = 2, Rate = 48000, BytesPerSecond = 192000, Align = 4, Bits = 16 };
                IntPtr device;
                if (waveOutOpen(out device, -1, ref f, IntPtr.Zero, IntPtr.Zero, 0) != 0) return null;
                var s = new Speaker { device = device };
                s.thread = new Thread(() => s.Feed(source)) { IsBackground = true };
                s.thread.Start();
                return s;
            }

            /// <summary>Seconds played so far. Keeps counting if the sound ends before the picture.</summary>
            public double Time
            {
                get
                {
                    lock (gate)
                    {
                        if (afterEnd.IsRunning || device == IntPtr.Zero) return endTime + afterEnd.Elapsed.TotalSeconds;
                        return Position();
                    }
                }
            }

            double Position()
            {
                var t = new MmTime { Type = 4 };   // ask for bytes; drivers may answer in samples
                waveOutGetPosition(device, ref t, Marshal.SizeOf(typeof(MmTime)));
                return t.Type == 2 ? t.Value / 48000.0 : t.Value / 192000.0;
            }

            void Feed(Process source)
            {
                int headerSize = Marshal.SizeOf(typeof(WaveHeader)), flags = (int)Marshal.OffsetOf(typeof(WaveHeader), "Flags");
                var headers = new IntPtr[Buffers];
                var data = new IntPtr[Buffers];
                var chunk = new byte[BufferBytes];
                for (int i = 0; i < Buffers; i++)
                {
                    data[i] = Marshal.AllocHGlobal(BufferBytes);
                    headers[i] = Marshal.AllocHGlobal(headerSize);
                    Marshal.StructureToPtr(new WaveHeader { Data = data[i], Length = BufferBytes }, headers[i], false);
                    waveOutPrepareHeader(device, headers[i], headerSize);
                }
                Func<int, bool> queued = i => (Marshal.ReadInt32(headers[i], flags) & 16) != 0;   // WHDR_INQUEUE

                var stream = source.StandardOutput.BaseStream;
                for (int i = 0; !stop; i = (i + 1) % Buffers)
                {
                    while (queued(i) && !stop) Thread.Sleep(5);
                    int n = stop ? 0 : Engine.Fill(stream, chunk, BufferBytes);
                    if (n < 4 || stop) break;
                    Array.Clear(chunk, n, BufferBytes - n);
                    Marshal.Copy(chunk, 0, data[i], BufferBytes);
                    if (waveOutWrite(device, headers[i], headerSize) != 0) break;   // e.g. headphones unplugged
                }
                for (int i = 0; i < Buffers; i++)
                    while (queued(i) && !stop) Thread.Sleep(5);

                lock (gate)
                {
                    endTime = Position();
                    afterEnd.Start();
                    waveOutReset(device);
                    for (int i = 0; i < Buffers; i++)
                    {
                        waveOutUnprepareHeader(device, headers[i], headerSize);
                        Marshal.FreeHGlobal(headers[i]);
                        Marshal.FreeHGlobal(data[i]);
                    }
                    waveOutClose(device);
                    device = IntPtr.Zero;
                }
            }

            public void Stop()
            {
                stop = true;
                lock (gate) if (device != IntPtr.Zero) waveOutReset(device);   // silence at once; the feeder thread cleans up
            }
        }

        [StructLayout(LayoutKind.Sequential, Pack = 1)]
        struct WaveFormat { public ushort Tag, Channels; public uint Rate, BytesPerSecond; public ushort Align, Bits, Extra; }
        [StructLayout(LayoutKind.Sequential)]
        struct WaveHeader { public IntPtr Data; public int Length, Recorded; public IntPtr User; public int Flags, Loops; public IntPtr Next, Reserved; }
        [StructLayout(LayoutKind.Sequential, Pack = 1)]
        struct MmTime { public uint Type, Value, Unused; }

        [DllImport("winmm.dll")] static extern int waveOutOpen(out IntPtr device, int id, ref WaveFormat format, IntPtr callback, IntPtr instance, int flags);
        [DllImport("winmm.dll")] static extern int waveOutPrepareHeader(IntPtr device, IntPtr header, int size);
        [DllImport("winmm.dll")] static extern int waveOutUnprepareHeader(IntPtr device, IntPtr header, int size);
        [DllImport("winmm.dll")] static extern int waveOutWrite(IntPtr device, IntPtr header, int size);
        [DllImport("winmm.dll")] static extern int waveOutReset(IntPtr device);
        [DllImport("winmm.dll")] static extern int waveOutClose(IntPtr device);
        [DllImport("winmm.dll")] static extern int waveOutGetPosition(IntPtr device, ref MmTime time, int size);
    }
}
