#region License Information (GPL v3)

/*
    ShareX - A program that allows you to take screenshots and share any file type
    Copyright (c) 2007-2026 ShareX Team

    This program is free software; you can redistribute it and/or
    modify it under the terms of the GNU General Public License
    as published by the Free Software Foundation; either version 2
    of the License, or (at your option) any later version.

    This program is distributed in the hope that it will be useful,
    but WITHOUT ANY WARRANTY; without even the implied warranty of
    MERCHANTABILITY or FITNESS FOR A PARTICULAR PURPOSE.  See the
    GNU General Public License for more details.

    You should have received a copy of the GNU General Public License
    along with this program; if not, write to the Free Software
    Foundation, Inc., 51 Franklin Street, Fifth Floor, Boston, MA  02110-1301, USA.

    Optionally you can also view the license at <http://www.gnu.org/licenses/>.
*/

#endregion License Information (GPL v3)

using ShareX.HelpersLib;
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading.Tasks;
using System.Windows.Forms;

namespace ShareX.ScreenCaptureLib
{
    // Picks the lightest capture and encoder path that works on this PC. Every candidate is tested with real
    // screen frames, so hybrid laptops, old drivers and missing encoders fall through to the next one.
    public class AutoScreenRecording
    {
        private enum Vendor
        {
            NVIDIA,
            AMD,
            Intel,
            CPU
        }

        private class Candidate
        {
            public Vendor Vendor;

            // Frames stay on the GPU between capture and encoder
            public bool ZeroCopy;

            public bool AV1;

            public string Name => Vendor + (AV1 ? " AV1" : "") + (ZeroCopy ? " (GPU frames)" : " (copied frames)");
        }

        // GPU encoders reject very small frames, and H.264 on the GPU stops at 4096 pixels
        private const int MinGPUWidth = 256;
        private const int MinGPUHeight = 128;
        private const int MaxH264Size = 4096;

        private static readonly Candidate[] candidates =
        {
            // Smallest files, fails the test on cards without an AV1 encoder
            new Candidate { Vendor = Vendor.NVIDIA, ZeroCopy = true, AV1 = true },
            new Candidate { Vendor = Vendor.NVIDIA, ZeroCopy = true },
            new Candidate { Vendor = Vendor.AMD, ZeroCopy = true },
            new Candidate { Vendor = Vendor.Intel, ZeroCopy = true },
            new Candidate { Vendor = Vendor.NVIDIA },
            new Candidate { Vendor = Vendor.AMD },
            new Candidate { Vendor = Vendor.Intel },
            new Candidate { Vendor = Vendor.CPU }
        };

        private static readonly object detectLock = new object();
        private static readonly Dictionary<string, Candidate> detected = new Dictionary<string, Candidate>(StringComparer.OrdinalIgnoreCase);

        private readonly Candidate candidate;

        public string Name => candidate.Name;

        private AutoScreenRecording(Candidate candidate)
        {
            this.candidate = candidate;
        }

        // Webcams, custom commands, extra arguments and animated images keep the manual settings
        public static bool IsSupported(FFmpegOptions options)
        {
            return Helpers.IsWindows10OrGreater() && options.IsVideoSourceSelected && !options.IsAnimatedImage &&
                !options.UseCustomCommands && string.IsNullOrWhiteSpace(options.UserArgs) &&
                (options.VideoSource.Equals(FFmpegCaptureDevice.GDIGrab.Value, StringComparison.OrdinalIgnoreCase) ||
                options.VideoSource.Equals(FFmpegCaptureDevice.DDAGrab.Value, StringComparison.OrdinalIgnoreCase) ||
                options.VideoSource.Equals(FFmpegCaptureDevice.ScreenCaptureRecorder.Value, StringComparison.OrdinalIgnoreCase));
        }

        // Tests the encoders ahead of time so the first recording starts without a delay
        public static void Prepare(FFmpegOptions options)
        {
            if (IsSupported(options))
            {
                Task.Run(() =>
                {
                    try
                    {
                        Detect(options.FFmpegPath, 0);
                    }
                    catch (Exception e)
                    {
                        DebugHelper.WriteException(e);
                    }
                });
            }
        }

        // Null means the manual settings are used
        public static AutoScreenRecording Create(FFmpegOptions options, Rectangle area)
        {
            if (!IsSupported(options) || !TryGetMonitor(area, out int monitorIndex, out _))
            {
                return null;
            }

            Candidate found = Detect(options.FFmpegPath, monitorIndex);

            if (found == null)
            {
                return null;
            }

            if (found.Vendor != Vendor.CPU && (area.Width < MinGPUWidth || area.Height < MinGPUHeight))
            {
                found = candidates.First(x => x.Vendor == Vendor.CPU);
            }

            return new AutoScreenRecording(found);
        }

        // Desktop duplication sees one unrotated monitor, so areas across two monitors are not covered
        private static bool TryGetMonitor(Rectangle area, out int monitorIndex, out Rectangle monitorArea)
        {
            // Same ordering the ddagrab output index uses elsewhere
            Screen[] screens = Screen.AllScreens.OrderBy(x => !x.Primary).ToArray();
            monitorIndex = Array.FindIndex(screens, x => x.Bounds.Contains(area));
            monitorArea = Rectangle.Empty;

            if (monitorIndex < 0 || screens[monitorIndex].Bounds.Height > screens[monitorIndex].Bounds.Width)
            {
                return false;
            }

            Rectangle bounds = screens[monitorIndex].Bounds;
            monitorArea = new Rectangle(area.X - bounds.X, area.Y - bounds.Y, area.Width - (area.Width % 2), area.Height - (area.Height % 2));
            return true;
        }

        private static Candidate Detect(string ffmpegPath, int monitorIndex)
        {
            if (!File.Exists(ffmpegPath)) return null;

            string key = ffmpegPath + "|" + monitorIndex;

            lock (detectLock)
            {
                if (detected.TryGetValue(key, out Candidate cached)) return cached;

                Candidate found = candidates.FirstOrDefault(x => Test(ffmpegPath, x, monitorIndex));

                DebugHelper.WriteLine($"Automatic recording settings, monitor {monitorIndex}: {found?.Name ?? "none"}");

                // A locked screen or a UAC prompt fails every test, so only a working result is kept
                if (found != null) detected[key] = found;

                return found;
            }
        }

        private static bool Test(string ffmpegPath, Candidate candidate, int monitorIndex)
        {
            string input = GetVideoInput(candidate, monitorIndex, null, 60, false);
            string args = $"-hide_banner -loglevel error -nostdin -f lavfi -i {input} -frames:v 5 {GetEncoderArgs(candidate, 1920, 1080, 60)}-f null -";

            try
            {
                using (Process p = Process.Start(new ProcessStartInfo(ffmpegPath, args)
                {
                    UseShellExecute = false,
                    CreateNoWindow = true,
                    RedirectStandardError = true
                }))
                {
                    p.ErrorDataReceived += (sender, e) => { };
                    p.BeginErrorReadLine();

                    if (!p.WaitForExit(8000))
                    {
                        try { p.Kill(); } catch { }
                        return false;
                    }

                    return p.ExitCode == 0;
                }
            }
            catch (Exception e)
            {
                DebugHelper.WriteException(e);
                return false;
            }
        }

        private static string GetVideoInput(Candidate candidate, int monitorIndex, Rectangle? area, int fps, bool drawCursor)
        {
            StringBuilder input = new StringBuilder();
            input.Append($"ddagrab=output_idx={monitorIndex}:draw_mouse={(drawCursor ? "true" : "false")}:framerate={fps}");

            if (area.HasValue)
            {
                Rectangle r = area.Value;
                input.Append($":offset_x={r.X}:offset_y={r.Y}:video_size={r.Width}x{r.Height}");
            }

            input.Append(":output_fmt=bgra");

            if (candidate.Vendor == Vendor.CPU)
            {
                input.Append(",hwdownload,format=bgra,format=yuv420p");
            }
            else if (!candidate.ZeroCopy)
            {
                input.Append(",hwdownload,format=bgra,format=nv12");
            }
            else if (candidate.Vendor == Vendor.Intel)
            {
                input.Append(",hwmap=derive_device=qsv,format=qsv");
            }

            // Capture timestamps count from boot, audio from its own clock. Both start at 0.
            input.Append(",setpts=PTS-STARTPTS");
            return input.ToString();
        }

        private static string GetEncoderArgs(Candidate candidate, int width, int height, int fps)
        {
            bool hevc = candidate.Vendor != Vendor.CPU && (width > MaxH264Size || height > MaxH264Size);
            string codec = hevc ? "hevc" : "h264";
            string tag = hevc ? "-tag:v hvc1 " : "";

            // Quality target with a ceiling: still screens stay small, fast games get the bitrate they need
            double scale = width * (double)height / (1920 * 1080) * (fps / 60.0);
            int maxrate = Math.Max(6000, (int)(30000 * Math.Pow(scale, 0.75)));
            string limit = $"-maxrate {maxrate}k -bufsize {maxrate * 2}k ";
            string gop = $"-g {fps * 2} ";

            if (candidate.AV1)
            {
                int av1Maxrate = maxrate * 2 / 3;
                return $"-c:v av1_nvenc -preset p5 -tune hq -rc vbr -cq 32 -b:v 0 -spatial-aq 1 -maxrate {av1Maxrate}k -bufsize {av1Maxrate * 2}k {gop}";
            }

            switch (candidate.Vendor)
            {
                case Vendor.NVIDIA:
                    return $"-c:v {codec}_nvenc -preset p4 -tune hq -rc vbr -cq 23 -b:v 0 -spatial-aq 1 {limit}{gop}{tag}";
                case Vendor.AMD:
                    return $"-c:v {codec}_amf -usage transcoding -quality balanced -rc vbr_peak -b:v {maxrate * 2 / 3}k {limit}{gop}{tag}";
                case Vendor.Intel:
                    return $"-c:v {codec}_qsv -preset faster -b:v {maxrate * 2 / 3}k {limit}{gop}{tag}";
                default:
                    return $"-c:v libx264 -preset superfast -tune zerolatency -crf 23 -pix_fmt yuv420p {limit}{gop}";
            }
        }

        // Null when the area moved somewhere desktop duplication does not cover
        internal string GetArgs(ScreenRecordingOptions options)
        {
            if (!TryGetMonitor(options.CaptureArea, out int monitorIndex, out Rectangle area))
            {
                return null;
            }

            StringBuilder args = new StringBuilder();
            bool audio = options.FFmpeg.IsAudioSourceSelected;

            if (audio)
            {
                args.Append("-f dshow -rtbufsize 256M -audio_buffer_size 80 ");
                args.Append($"-i audio={Helpers.EscapeCLIText(options.FFmpeg.AudioSource)} ");
            }

            args.Append("-f lavfi ");
            args.Append($"-i {GetVideoInput(candidate, monitorIndex, area, options.FPS, options.DrawCursor)} ");
            args.Append(GetEncoderArgs(candidate, area.Width, area.Height, options.FPS));
            args.Append($"-r {options.FPS} ");

            if (audio)
            {
                // Named so the volume can be changed while ffmpeg is running
                args.Append($"-af asetpts=PTS-STARTPTS,volume@mute={(options.AudioMuted ? 0 : 1)} ");
                args.Append($"-c:a aac -ac 2 -b:a {Math.Max(160, options.FFmpeg.AAC_Bitrate)}k ");
            }

            args.Append("-movflags +faststart ");
            return args.ToString();
        }

        // A game at 100% GPU starves screen capture of GPU time, which shows up as dropped frames
        internal static void SetPriority(Process p)
        {
            try
            {
                p.PriorityClass = ProcessPriorityClass.AboveNormal;

                if (D3DKMTSetProcessSchedulingPriorityClass(p.Handle, 4) != 0)
                {
                    D3DKMTSetProcessSchedulingPriorityClass(p.Handle, 3);
                }
            }
            catch (Exception e)
            {
                DebugHelper.WriteException(e);
            }
        }

        // 3 = above normal, 4 = high
        [DllImport("gdi32.dll")]
        private static extern int D3DKMTSetProcessSchedulingPriorityClass(IntPtr hProcess, int priority);
    }
}
