// Everything that talks to FFmpeg. No UI code in here.
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;

namespace TinyTrim
{
    public class VideoInfo
    {
        public string Path;
        public double Duration;          // seconds
        public double StartTime;         // container timestamp of the first moment; UI times are relative to it
        public double Fps = 30;
        public int VideoIndex = -1;
        public string PixFmt = "";
        public int Width, Height;
        public int Rotation;
        public double PixelAspect = 1;
        public bool Uneven;              // variable frame rate
        public bool Regular;             // known for sure: every frame sits exactly on the n / Fps grid
        public bool DurationWasMissing;
        public List<int> Audio = new List<int>();
        public List<int> Subtitles = new List<int>();
        public Dictionary<int, double> StreamStart = new Dictionary<int, double>();

        public double Frame { get { return 1.0 / Fps; } }
        public string Ext { get { return System.IO.Path.GetExtension(Path).ToLowerInvariant(); } }
    }

    public class TrimException : Exception
    {
        public TrimException(string message) : base(message) { }
    }

    public static class Engine
    {
        static readonly CultureInfo Inv = CultureInfo.InvariantCulture;
        static string ffmpeg, ffprobe;

        // ---------------------------------------------------------------- locating ffmpeg

        public static bool FindTools()
        {
            ffmpeg = Find("ffmpeg.exe");
            ffprobe = Find("ffprobe.exe");
            return ffmpeg != null && ffprobe != null;
        }

        static string Find(string exe)
        {
            var dirs = new List<string>();
            dirs.Add(AppDomain.CurrentDomain.BaseDirectory);
            foreach (var target in new[] { EnvironmentVariableTarget.Process, EnvironmentVariableTarget.User, EnvironmentVariableTarget.Machine })
                dirs.AddRange((Environment.GetEnvironmentVariable("PATH", target) ?? "").Split(';'));
            string local = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
            dirs.Add(System.IO.Path.Combine(local, @"Microsoft\WinGet\Links"));

            foreach (var d in dirs)
            {
                try
                {
                    string dir = Environment.ExpandEnvironmentVariables(d.Trim().Trim('"'));
                    if (dir.Length == 0 || !System.IO.Path.IsPathRooted(dir)) continue;
                    string p = System.IO.Path.Combine(dir, exe);
                    if (File.Exists(p)) return p;
                }
                catch (ArgumentException) { }   // malformed PATH entry
            }

            try
            {
                string packages = System.IO.Path.Combine(local, @"Microsoft\WinGet\Packages");
                if (Directory.Exists(packages))
                    foreach (var d in Directory.GetDirectories(packages, "*FFmpeg*"))
                    {
                        var hit = Directory.GetFiles(d, exe, SearchOption.AllDirectories).FirstOrDefault();
                        if (hit != null) return hit;
                    }
            }
            catch (IOException) { }
            catch (UnauthorizedAccessException) { }
            return null;
        }

        // ---------------------------------------------------------------- reading a file

        public static VideoInfo Probe(string path)
        {
            string err;
            var kv = new Dictionary<string, string>();
            int code = Run(ffprobe,
                "-v error -show_entries format=duration,start_time:stream=index,codec_type,codec_name,pix_fmt,width,height,start_time,sample_aspect_ratio,avg_frame_rate,r_frame_rate" +
                ":stream_disposition=attached_pic:stream_side_data=rotation -of flat=s=. " + Q(path),
                line =>
                {
                    int eq = line.IndexOf('=');
                    if (eq > 0) kv[line.Substring(0, eq)] = line.Substring(eq + 1).Trim('"');
                },
                CancellationToken.None, out err);
            if (code != 0) throw new TrimException("This file can't be read as a video.\n" + LastLines(err));

            var info = new VideoInfo { Path = path };
            double videoStart = 0;
            for (int n = 0; kv.ContainsKey("streams.stream." + n + ".index"); n++)
            {
                string s = "streams.stream." + n + ".";
                int index = int.Parse(kv[s + "index"], Inv);
                string type = Get(kv, s + "codec_type"), codec = Get(kv, s + "codec_name");
                if (Num(Get(kv, s + "start_time")) != 0) info.StreamStart[index] = Num(kv[s + "start_time"]);
                bool known = codec != "" && codec != "unknown" && codec != "none";
                if (type == "video" && info.VideoIndex < 0 && known && Get(kv, s + "disposition.attached_pic") != "1")
                {
                    info.VideoIndex = index;
                    info.PixFmt = Get(kv, s + "pix_fmt");
                    int.TryParse(Get(kv, s + "width"), out info.Width);
                    int.TryParse(Get(kv, s + "height"), out info.Height);
                    // With a variable frame rate the average is coarser than the real frame spacing, so prefer the
                    // base rate, unless it is nonsense or just counts the two fields of interlaced video.
                    double avg = Ratio(Get(kv, s + "avg_frame_rate")), rate = Ratio(Get(kv, s + "r_frame_rate"));
                    if (!(rate >= 1 && rate <= 240) || Math.Abs(rate - 2 * avg) < 0.01) rate = avg;
                    if (rate >= 1 && rate <= 1000) info.Fps = rate;
                    info.Uneven = Math.Abs(rate - avg) >= avg * 1e-5;
                    // Only MP4 headers state a measured average; elsewhere it is a claim that gaps can break.
                    info.Regular = !info.Uneven && Mp4Exts.Contains(info.Ext);
                    videoStart = Num(Get(kv, s + "start_time"));
                    double sar = Ratio(Get(kv, s + "sample_aspect_ratio").Replace(':', '/'));
                    if (sar > 0.1 && sar < 10) info.PixelAspect = sar;
                    foreach (var k in kv.Where(p => p.Key.StartsWith(s) && p.Key.EndsWith(".rotation")))
                        info.Rotation = (((int)Math.Round(Num(k.Value)) % 360) + 360) % 360;
                }
                else if (type == "audio" && known) info.Audio.Add(index);
                else if (type == "subtitle" && known) info.Subtitles.Add(index);
            }
            if (info.VideoIndex < 0) throw new TrimException("There is no video in this file.");

            info.StartTime = Num(Get(kv, "format.start_time"));
            if (Math.Abs(videoStart - info.StartTime) > 0.001) info.Regular = false;
            info.Duration = Num(Get(kv, "format.duration"));
            if (info.Duration <= 0)
            {
                // Browser/screen recordings often have no duration in the header: read it off the last frame.
                info.DurationWasMissing = true;
                double last = -1;
                foreach (var p in ReadPackets(info, null, null)) last = Math.Max(last, p.Time);
                if (last < 0) throw new TrimException("Couldn't work out how long this video is.");
                info.Duration = last - info.StartTime + info.Frame;
            }
            return info;
        }

        struct Packet { public double Time, DecodeTime; public bool Key; }

        static List<Packet> ReadPackets(VideoInfo v, double? from, double? to)
        {
            var list = new List<Packet>();
            string interval = "";
            if (from != null || to != null)
                interval = "-read_intervals " + (from != null ? T(from.Value) : "") + "%" + (to != null ? T(to.Value) : "") + " ";
            string err;
            Run(ffprobe, "-v error -select_streams " + v.VideoIndex + " -show_entries packet=pts_time,dts_time,flags -of csv=p=0 " + interval + Q(v.Path),
                line =>
                {
                    var f = line.Split(',');
                    if (f.Length < 3) return;
                    double show, decode;
                    bool hasShow = double.TryParse(f[0], NumberStyles.Float, Inv, out show), hasDecode = double.TryParse(f[1], NumberStyles.Float, Inv, out decode);
                    if (!hasShow && !hasDecode) return;
                    if (!hasShow) show = decode;
                    if (!hasDecode) decode = show - 3 * v.Frame;
                    list.Add(new Packet { Time = show, DecodeTime = decode, Key = f[2].StartsWith("K") });
                },
                CancellationToken.None, out err);
            return list;
        }

        /// <summary>
        /// Real timestamp of the frame on screen at <paramref name="t"/>, or of the last keyframe at or before it.
        /// </summary>
        public static double Snap(VideoInfo v, double t, bool keyframe)
        {
            double decode;
            return Snap(v, t, keyframe, out decode);
        }

        static double Snap(VideoInfo v, double t, bool keyframe, out double decode)
        {
            decode = 0;
            if (t < v.Frame / 2) return 0;
            double abs = t + v.StartTime, tolerance = Math.Min(v.Frame / 4, 0.01);
            foreach (double back in new[] { 0.0, 5, 30, double.MaxValue })
            {
                double? from = abs - back > v.StartTime ? abs - back : (double?)null;
                // Read a little past the target: frames are stored out of display order.
                var hits = ReadPackets(v, from, abs + 1).Where(p => p.Time <= abs + tolerance && (p.Key || !keyframe)).ToList();
                if (hits.Count > 0)
                {
                    var hit = hits.OrderByDescending(p => p.Time).First();
                    decode = Math.Max(0, hit.DecodeTime - v.StartTime);
                    return Math.Max(0, hit.Time - v.StartTime);
                }
                if (from == null) break;
            }
            return decode = keyframe ? 0 : t;
        }

        // ---------------------------------------------------------------- writing files

        static readonly string[] CopyExts = { ".mp4", ".m4v", ".mov", ".mkv", ".webm", ".avi", ".ts", ".mts", ".m2ts", ".mpg", ".mpeg", ".flv", ".wmv", ".3gp" };
        static readonly string[] Mp4Exts = { ".mp4", ".m4v", ".mov", ".3gp" };
        static readonly string[] IndexedExts = { ".mp4", ".m4v", ".mov", ".3gp", ".mkv", ".webm" };
        static readonly string[] MpegExts = { ".ts", ".mts", ".m2ts", ".mpg", ".mpeg", ".vob" };
        static readonly string[] ExactExts = { ".mp4", ".m4v", ".mov", ".mkv" };

        public static string OutputExt(VideoInfo v, bool fast)
        {
            if (fast) return CopyExts.Contains(v.Ext) ? v.Ext : ".mkv";
            return ExactExts.Contains(v.Ext) ? v.Ext : ".mp4";
        }

        /// <summary>Writes [start, end) of the video to output. Returns the length of the new file in seconds.</summary>
        public static double Trim(VideoInfo v, double start, double end, bool fast, string output, Action<double> progress, CancellationToken cancel)
        {
            if (string.Equals(System.IO.Path.GetFullPath(output), System.IO.Path.GetFullPath(v.Path), StringComparison.OrdinalIgnoreCase))
                throw new TrimException("Choose a different name: the original video is never overwritten.");

            double decode;
            start = Snap(v, start, fast, out decode);
            bool toEnd = end >= v.Duration - v.Frame / 2;
            double length = Math.Min(end, v.Duration) - start;
            if (length <= 0) throw new TrimException("The selection is empty.");

            string ext = System.IO.Path.GetExtension(output).ToLowerInvariant();
            var a = new StringBuilder("-hide_banner -nostdin -y -v error -progress pipe:1 ");
            // MP4-style files have an exact index, so FFmpeg can jump straight to the start. In other formats a jump
            // can land late (losing frames) or a keyframe early, so jump 10 s ahead of the start and drop the excess.
            double jump = Mp4Exts.Contains(v.Ext) ? start : Math.Max(0, start - 10);
            var used = new List<int>(v.Audio) { v.VideoIndex };
            double skew = Skew(v, used);
            if (jump <= skew && jump < start) jump = 0;
            // Half a millisecond early, so rounding can never drop the first frame.
            if (jump > 0) a.Append("-ss ").Append(T(jump == start && !fast ? start - 0.0005 : jump)).Append(' ');
            a.Append("-i ").Append(Q(v.Path)).Append(' ');
            // Copied packets are dropped by decode time, decoded frames by display time.
            double from = fast ? Math.Min(start, decode) : start;
            if (jump == 0) from -= skew;
            if (jump < start && from > jump) a.Append("-ss ").Append(T(Math.Max(0, from - jump - 0.002))).Append(' ');
            // 1 ms short, so rounding can never let one extra frame in.
            if (!toEnd) a.Append("-t ").Append(T(Math.Max(0.001, length - 0.001))).Append(' ');

            a.Append("-map 0:").Append(v.VideoIndex).Append(' ');
            foreach (int i in v.Audio) a.Append("-map 0:").Append(i).Append(' ');
            if (ext == v.Ext)
            {
                foreach (int i in v.Subtitles) a.Append("-map 0:").Append(i).Append(' ');
                // A caption still showing at the cut must not make the new file longer than its video.
                if (v.Subtitles.Count > 0 && !toEnd)
                    a.Append("-bsf:s \"setts=ts=max(TS\\,0):duration=max(0\\,min(TS+DURATION\\,floor(").Append(T(length)).Append("/TB))-max(TS\\,0))\" ");
                if (ext == ".mkv") a.Append("-map 0:t? ");
            }

            if (fast) a.Append("-c copy ");
            else
            {
                if (v.Uneven || v.Ext == ".flv" || MpegExts.Contains(v.Ext)) a.Append("-enc_time_base:v demux ");   // keep the exact frame times
                a.Append(VideoCodec(v)).Append("-c:a aac -b:a 256k -c:s copy ");
                if (ext == ".mkv") a.Append("-c:t copy ");
            }
            if (ext == ".mp4" || ext == ".m4v" || ext == ".mov") a.Append("-movflags +faststart ");
            if (ext == ".m4v") a.Append("-f mp4 ");

            // Write to a side file first, so a cancelled or failed save never leaves a broken video behind.
            string part = System.IO.Path.Combine(System.IO.Path.GetDirectoryName(System.IO.Path.GetFullPath(output)),
                "~" + Guid.NewGuid().ToString("N").Substring(0, 8) + ".tinytrim" + ext);
            try
            {
                Encode(a + Q(part), length, progress, cancel);
                double written;
                try { written = Probe(part).Duration; }
                catch (TrimException)
                {
                    throw new TrimException(fast ? "A fast cut doesn't work for this selection. Untick \"Fast cut\" and save again."
                                                 : "The new file didn't come out right, so it was not saved.");
                }
                if (File.Exists(output)) File.Delete(output);
                File.Move(part, output);
                return written;
            }
            finally { TryDelete(part); }
        }

        static string VideoCodec(VideoInfo v)
        {
            string crop = v.Width % 2 != 0 || v.Height % 2 != 0 ? "-vf crop=trunc(iw/2)*2:trunc(ih/2)*2 " : "";
            // 10-bit (HDR phone) video stays 10-bit, otherwise its colours would wash out.
            if (Regex.IsMatch(v.PixFmt, "(10|12|14|16)(le|be)$"))
                return crop + "-c:v libx265 -preset fast -crf 18 -pix_fmt yuv420p10le -tag:v hvc1 -dolbyvision 0 -x265-params log-level=error ";
            return crop + "-c:v libx264 -preset fast -crf 18 -pix_fmt yuv420p ";
        }

        // ---------------------------------------------------------------- pictures and sound for the preview

        /// <summary>Preview size: the picture as it should look (rotated, square pixels), fitted into a box.</summary>
        public static void FitSize(VideoInfo v, int boxW, int boxH, out int w, out int h)
        {
            double dw = Math.Max(1, v.Width) * v.PixelAspect, dh = Math.Max(1, v.Height);
            if (v.Rotation == 90 || v.Rotation == 270) { double x = dw; dw = dh; dh = x; }
            double k = Math.Min(1, Math.Min(boxW / dw, boxH / dh));
            w = Math.Max(2, (int)Math.Round(dw * k));
            h = Math.Max(2, (int)Math.Round(dh * k));
        }

        /// <summary>The frame on screen at time t as BGRA pixels: exactly the frame an exact cut at t starts with.</summary>
        public static byte[] Still(VideoInfo v, double t, int w, int h, CancellationToken cancel)
        {
            byte[] pixels = v.Regular ? StillAt(v, t, w, h, cancel) : null;
            // Uneven frame times, or past the last picture because the sound runs longer: look the frame up.
            return pixels ?? StillAt(v, Snap(v, t, false), w, h, cancel);
        }

        static byte[] StillAt(VideoInfo v, double t, int w, int h, CancellationToken cancel)
        {
            using (var p = OpenPictures(v, t, null, w, h, 0))
            using (cancel.Register(() => Kill(p)))
            {
                var pixels = new byte[w * h * 4];
                bool got = Fill(p.StandardOutput.BaseStream, pixels, pixels.Length) == pixels.Length;
                Kill(p);
                cancel.ThrowIfCancellationRequested();
                return got ? pixels : null;
            }
        }

        /// <summary>Raw BGRA frames from t on. fps = 0 means just the first one.</summary>
        public static Process OpenPictures(VideoInfo v, double t, double? length, int w, int h, double fps)
        {
            string rate = fps > 0 ? "fps=fps=" + T(fps) + ":start_time=0," : "";
            return Open(Seek(v, t - Math.Min(v.Frame / 4, 0.01), v.VideoIndex) + Length(length) + "-map 0:" + v.VideoIndex + " -an -sn " + (fps > 0 ? "" : "-frames:v 1 ") +
                "-vf \"" + rate + "scale=" + w + ":" + h + ",format=bgra\" -f rawvideo pipe:1");
        }

        /// <summary>Raw 48 kHz 16-bit stereo sound from t on.</summary>
        public static Process OpenSound(VideoInfo v, double t, double length)
        {
            return Open(Seek(v, t, v.Audio[0]) + Length(length) + "-map 0:" + v.Audio[0] + " -vn -sn -af aresample=async=1:first_pts=0 -ar 48000 -ac 2 -f s16le pipe:1");
        }

        static string Length(double? seconds) { return seconds == null ? "" : "-t " + T(seconds.Value) + " "; }

        static string Seek(VideoInfo v, double t, int stream)
        {
            double jump = Math.Max(0, IndexedExts.Contains(v.Ext) ? t : t - 10), skew = Skew(v, new[] { stream });
            if (jump <= skew && !IndexedExts.Contains(v.Ext)) jump = 0;
            double rest = t - jump - (jump == 0 ? skew : 0);
            return (jump > 0 ? "-ss " + T(jump) + " " : "") + "-i " + Q(v.Path) + " " + (rest > 0.0001 ? "-ss " + T(rest) + " " : "");
        }

        /// <summary>In MPEG streams FFmpeg counts from the first stream actually used, not from the start of the file.</summary>
        static double Skew(VideoInfo v, IEnumerable<int> streams)
        {
            if (!MpegExts.Contains(v.Ext)) return 0;
            return Math.Max(0, streams.Min(i => v.StreamStart.ContainsKey(i) ? v.StreamStart[i] : v.StartTime) - v.StartTime);
        }
        static Process Open(string args)
        {
            var p = new Process();
            p.StartInfo = new ProcessStartInfo(ffmpeg, "-hide_banner -nostdin -v quiet " + args)
            {
                UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true
            };
            p.Start();
            return p;
        }

        /// <summary>Reads until the buffer is full or the stream ends. Returns how much was read.</summary>
        public static int Fill(Stream s, byte[] buffer, int count)
        {
            int n = 0;
            while (n < count)
            {
                int r = s.Read(buffer, n, count - n);
                if (r <= 0) break;
                n += r;
            }
            return n;
        }

        public static void Kill(Process p)
        {
            try { if (!p.HasExited) p.Kill(); }
            catch (InvalidOperationException) { }
            catch (System.ComponentModel.Win32Exception) { }
        }
        static void Encode(string args, double length, Action<double> progress, CancellationToken cancel)
        {
            string err;
            int code = Run(ffmpeg, args, line =>
            {
                double us;
                if (line.StartsWith("out_time_us=") && double.TryParse(line.Substring(12), NumberStyles.Float, Inv, out us))
                    progress(Math.Max(0, Math.Min(1, us / 1e6 / length)));
            }, cancel, out err);
            cancel.ThrowIfCancellationRequested();
            if (code != 0) throw new TrimException("FFmpeg couldn't process this video.\n" + LastLines(err));
        }

        public static void TryDelete(string path)
        {
            for (int i = 0; i < 10; i++)
            {
                try { if (File.Exists(path)) File.Delete(path); return; }
                catch (IOException) { Thread.Sleep(50); }              // just-killed ffmpeg still letting go
                catch (UnauthorizedAccessException) { Thread.Sleep(50); }
            }
        }

        // ---------------------------------------------------------------- helpers

        static int Run(string exe, string args, Action<string> onLine, CancellationToken cancel, out string errors)
        {
            cancel.ThrowIfCancellationRequested();
            var err = new StringBuilder();
            using (var p = new Process())
            {
                p.StartInfo = new ProcessStartInfo(exe, args)
                {
                    UseShellExecute = false, CreateNoWindow = true,
                    RedirectStandardOutput = true, RedirectStandardError = true,
                    StandardOutputEncoding = Encoding.UTF8, StandardErrorEncoding = Encoding.UTF8
                };
                p.ErrorDataReceived += (s, e) => { if (e.Data != null && err.Length < 20000) err.AppendLine(e.Data); };
                p.Start();
                p.BeginErrorReadLine();
                using (cancel.Register(() => Kill(p)))
                {
                    string line;
                    while ((line = p.StandardOutput.ReadLine()) != null) onLine(line);
                    p.WaitForExit();
                }
                errors = err.ToString();
                return p.ExitCode;
            }
        }

        static string Q(string path) { return "\"" + path + "\""; }   // Windows file names can't contain quotes
        static string T(double seconds) { return seconds.ToString("0.000000", Inv); }
        static string Get(Dictionary<string, string> d, string k) { string v; return d.TryGetValue(k, out v) ? v : ""; }
        static double Num(string s) { double d; return double.TryParse(s, NumberStyles.Float, Inv, out d) ? d : 0; }

        static double Ratio(string s)
        {
            var p = s.Split('/');
            if (p.Length != 2) return Num(s);
            double den = Num(p[1]);
            return den == 0 ? 0 : Num(p[0]) / den;
        }

        static string LastLines(string s)
        {
            var lines = s.Split(new[] { '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries);
            return string.Join("\n", lines.Skip(Math.Max(0, lines.Length - 3)));
        }
    }
}
