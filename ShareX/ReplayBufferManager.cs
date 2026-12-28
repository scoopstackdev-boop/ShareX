#region License Information (GPL v3)

/*
    ShareX - A program that allows you to take screenshots and share any file type
    Copyright (c) 2007-2026 ShareX Team

    This program is free software; you can redistribute it and/or
    modify it under the terms of the GNU General Public License
    as published by the Free Software Foundation; either version 2
    of the License, or (at your option) any later version.

    Optionally you can also view the license at <http://www.gnu.org/licenses/>.
*/

#endregion License Information (GPL v3)

using ShareX.HelpersLib;
using ShareX.UploadersLib;
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Forms;

namespace ShareX
{
    // Rolling capture: ddagrab hands GPU frames straight to NVENC, ffmpeg writes short
    // MPEG-TS segments, old segments are deleted, and saving is a stream copy of the newest ones.
    public static class ReplayBufferManager
    {
        public const int SegmentSeconds = 2;
        private const string SegmentPrefix = "rb_";

        public static bool IsRunning
        {
            get
            {
                Process p = process;
                return p != null && !p.HasExited;
            }
        }

        public static bool IsWaiting => waitTimer != null;

        public static bool IsActive => IsRunning || IsWaiting;

        public static event Action StateChanged;

        private static readonly object processLock = new object();
        private static Process process;
        private static string segmentFolder;
        private static int keepSegments;
        private static System.Threading.Timer pruneTimer;
        private static bool stopping;
        private static int savesInProgress;
        private static string lastError = "";
        private static IntPtr jobHandle = IntPtr.Zero;
        private static System.Threading.Timer waitTimer;
        private static DateTime startTime;
        private static readonly Dictionary<string, bool> windowCaptureSupport = new Dictionary<string, bool>(StringComparer.OrdinalIgnoreCase);

        private const string WaitForApp = "wait";

        // Detected once per session: probing encoders spawns ffmpeg a few times
        private static readonly Dictionary<string, ReplayBufferEncoder> detectedEncoders = new Dictionary<string, ReplayBufferEncoder>(StringComparer.OrdinalIgnoreCase);

        // Set when the zero-copy GPU path fails to start, frames are then copied to system memory first
        private static bool compatibilityMode;
        private static ReplayBufferEncoder currentEncoder = ReplayBufferEncoder.NVIDIA;
        private static string currentFFmpegPath;
        private static Rectangle currentCaptureArea;
        private static AppAudioCapture appAudio;

        private class CaptureTarget
        {
            public string Input;
            public int Width;
            public int Height;
            public bool NeedsWindowCapture;

            // Screen coordinates of what is recorded
            public Rectangle ScreenArea;
            public int FPS;
        }

        private static ReplayBufferSettings Settings
        {
            get
            {
                if (Program.Settings.ReplayBufferSettings == null)
                {
                    Program.Settings.ReplayBufferSettings = new ReplayBufferSettings();
                }

                return Program.Settings.ReplayBufferSettings;
            }
        }

        public static void Toggle()
        {
            if (IsActive)
            {
                Stop();
                TaskHelpers.ShowNotificationTip("Replay buffer stopped.", "ShareX - Replay buffer", 2000);
            }
            else
            {
                Start(true);
            }
        }

        public static void OpenSettings()
        {
            using (ReplayBufferSettingsForm form = new ReplayBufferSettingsForm(Settings))
            {
                if (form.ShowDialog() == DialogResult.OK)
                {
                    SettingManager.SaveApplicationConfigAsync();
                    ResetFallback();
                    Restart();
                }
            }
        }

        public static void AutoStart()
        {
            if (Settings.StartWithShareX && !IsActive)
            {
                Start(false);
            }
        }

        public static bool Start(bool notify)
        {
            lock (processLock)
            {
                if (IsRunning) return true;

                ReplayBufferSettings s = Settings;
                string ffmpegPath = GetFFmpegPath(s);

                if (!File.Exists(ffmpegPath))
                {
                    TaskHelpers.ShowNotificationTip("ffmpeg.exe not found: " + ffmpegPath, "ShareX - Replay buffer", 5000);
                    return false;
                }

                string targetError = ResolveTarget(s, out CaptureTarget target);

                if (targetError == WaitForApp)
                {
                    BeginWait(notify);
                    return false;
                }

                if (targetError != null)
                {
                    TaskHelpers.ShowNotificationTip(targetError, "ShareX - Replay buffer", 5000);
                    return false;
                }

                if (target.NeedsWindowCapture && !SupportsWindowCapture(ffmpegPath))
                {
                    TaskHelpers.ShowNotificationTip("ffmpeg build has no window capture support: " + ffmpegPath, "ShareX - Replay buffer", 6000);
                    return false;
                }

                try
                {
                    segmentFolder = GetBufferFolder(s);
                    Directory.CreateDirectory(segmentFolder);
                    DeleteSegments();
                }
                catch (Exception e)
                {
                    TaskHelpers.ShowNotificationTip("Buffer folder error: " + e.Message, "ShareX - Replay buffer", 5000);
                    return false;
                }

                currentFFmpegPath = ffmpegPath;
                currentCaptureArea = target.ScreenArea;
                currentEncoder = ResolveEncoder(s, ffmpegPath);

                keepSegments = (int)Math.Ceiling(Math.Max(s.BufferSeconds, s.ClipSeconds) / (double)SegmentSeconds) + 2;
                lastError = "";
                stopping = false;

                StopAppAudio();

                if (s.DesktopAudio != DesktopAudioMode.Device)
                {
                    if (AppAudioCapture.IsSupported)
                    {
                        appAudio = new AppAudioCapture(s.DesktopAudio, AppAudioCapture.ParseApps(s.AudioApps));
                        appAudio.Start();

                        AppAudioCapture started = appAudio;
                        Task.Delay(4000).ContinueWith(_ =>
                        {
                            if (started == appAudio && started.Error != null)
                            {
                                TaskHelpers.ShowNotificationTip("PC sound capture failed: " + started.Error, "ShareX - Replay buffer", 5000);
                            }
                        });
                    }
                    else
                    {
                        TaskHelpers.ShowNotificationTip("Per-app sound needs Windows 10 version 2004 or newer. Recording without PC sound.", "ShareX - Replay buffer", 5000);
                    }
                }

                ProcessStartInfo psi = new ProcessStartInfo()
                {
                    FileName = ffmpegPath,
                    Arguments = BuildArguments(s, segmentFolder, target, currentEncoder),
                    UseShellExecute = false,
                    CreateNoWindow = true,
                    RedirectStandardInput = true,
                    RedirectStandardError = true,
                    RedirectStandardOutput = false,
                    WorkingDirectory = segmentFolder
                };

                DebugHelper.WriteLine("Replay buffer: ffmpeg " + psi.Arguments);

                Process p = new Process() { StartInfo = psi, EnableRaisingEvents = true };
                p.ErrorDataReceived += (sender, e) =>
                {
                    if (!string.IsNullOrWhiteSpace(e.Data))
                    {
                        lastError = e.Data.Trim();
                        DebugHelper.WriteLine("Replay buffer ffmpeg: " + lastError);
                    }
                };
                p.Exited += Process_Exited;

                try
                {
                    p.Start();
                }
                catch (Exception e)
                {
                    p.Dispose();
                    StopAppAudio();
                    TaskHelpers.ShowNotificationTip("ffmpeg failed to start: " + e.Message, "ShareX - Replay buffer", 5000);
                    return false;
                }

                AttachToJob(p);

                try
                {
                    // Keeps capture smooth when a game saturates the CPU
                    p.PriorityClass = ProcessPriorityClass.AboveNormal;
                }
                catch
                {
                }

                SetGpuPriority(p);

                p.BeginErrorReadLine();
                process = p;
                startTime = DateTime.UtcNow;

                pruneTimer = new System.Threading.Timer(_ => PruneSegments(), null, SegmentSeconds * 1000, SegmentSeconds * 1000);
            }

            if (notify)
            {
                TaskHelpers.ShowNotificationTip($"Replay buffer started ({FormatDuration(Settings.BufferSeconds)}, {GetEncoderName(currentEncoder)}).", "ShareX - Replay buffer", 2000);
            }

            StateChanged?.Invoke();
            return true;
        }

        public static void Stop()
        {
            Process p;
            System.Threading.Timer timer;

            CancelWait();

            lock (processLock)
            {
                p = process;
                timer = pruneTimer;
                process = null;
                pruneTimer = null;
                stopping = true;
            }

            timer?.Dispose();

            if (p != null)
            {
                try
                {
                    if (!p.HasExited)
                    {
                        // q makes ffmpeg finish the current segment cleanly
                        p.StandardInput.WriteLine("q");
                        p.StandardInput.Flush();

                        if (!p.WaitForExit(3000))
                        {
                            p.Kill();
                            p.WaitForExit(2000);
                        }
                    }
                }
                catch (Exception e)
                {
                    DebugHelper.WriteException(e);
                }
                finally
                {
                    p.Dispose();
                }
            }

            StopAppAudio();

            if (Volatile.Read(ref savesInProgress) == 0)
            {
                DeleteSegments();
            }

            StateChanged?.Invoke();
        }

        public static void Restart()
        {
            if (IsActive)
            {
                Stop();
                Start(false);
            }
        }

        public static void Save(TaskSettings taskSettings)
        {
            if (!IsRunning)
            {
                TaskHelpers.ShowNotificationTip("Replay buffer is not running.", "ShareX - Replay buffer", 2000);
                return;
            }

            ReplayBufferSettings s = Settings;
            if (taskSettings == null) taskSettings = TaskSettings.GetDefaultTaskSettings();

            // Stops the pruner deleting segments while they are being copied
            Interlocked.Increment(ref savesInProgress);

            string[] segments;

            try
            {
                int wanted = (int)Math.Ceiling(s.ClipSeconds / (double)SegmentSeconds) + 1;
                segments = GetSegments().Where(x => new FileInfo(x).Length > 0).ToArray();
                segments = segments.Skip(Math.Max(0, segments.Length - wanted)).ToArray();
            }
            catch (Exception e)
            {
                DebugHelper.WriteException(e);
                segments = new string[0];
            }

            if (segments.Length == 0)
            {
                Interlocked.Decrement(ref savesInProgress);
                TaskHelpers.ShowNotificationTip("Replay buffer is empty.", "ShareX - Replay buffer", 2000);
                return;
            }

            TaskMetadata metadata = new TaskMetadata();
            string outputPath = null;
            string error = null;
            string watermarkError = null;
            string tempPath = null;
            Rectangle captureArea = currentCaptureArea;
            string ffmpegPath = GetFFmpegPath(s);
            string outputFolder = string.IsNullOrWhiteSpace(s.OutputFolder) ? TaskHelpers.GetScreenshotsFolder(taskSettings, metadata) : FileHelpers.GetAbsolutePath(s.OutputFolder);

            Task.Run(() =>
            {
                string listPath = null;

                try
                {
                    Directory.CreateDirectory(outputFolder);
                    string fileName = "Replay_" + DateTime.Now.ToString("yyyy-MM-dd_HH-mm-ss", CultureInfo.InvariantCulture) + ".mp4";
                    outputPath = Path.Combine(outputFolder, fileName);

                    for (int i = 2; File.Exists(outputPath); i++)
                    {
                        outputPath = Path.Combine(outputFolder, Path.GetFileNameWithoutExtension(fileName) + "_" + i + ".mp4");
                    }

                    // Written to a temp file first so the clip only shows up in the folder once it is finished
                    tempPath = Path.Combine(segmentFolder ?? Path.GetTempPath(), "save_" + Guid.NewGuid().ToString("N") + ".mp4");

                    listPath = Path.Combine(segmentFolder ?? Path.GetTempPath(), "save_" + Guid.NewGuid().ToString("N") + ".txt");
                    File.WriteAllText(listPath, string.Join("\n", segments.Select(x => x.Replace("\\", "/"))) + "\n");

                    // MPEG-TS segments are one continuous stream split into files, so they are joined byte for byte.
                    // MPEG-TS cannot carry AV1, those segments are Matroska and go through the concat demuxer.
                    bool matroska = segments[0].EndsWith(".mkv", StringComparison.OrdinalIgnoreCase);

                    if (matroska)
                    {
                        File.WriteAllText(listPath, string.Join("\n", segments.Select(x => "file '" + x.Replace("\\", "/").Replace("'", "'\\''") + "'")) + "\n");
                    }

                    string input = matroska ? $"-f concat -safe 0 -i \"{listPath.Replace("\\", "/")}\"" : $"-f mpegts -i \"concatf:{listPath.Replace("\\", "/")}\"";
                    string args = $"-hide_banner -loglevel error -nostdin -y {input} -map 0 -c copy -bsf:a aac_adtstoasc -avoid_negative_ts make_zero -movflags +faststart \"{tempPath}\"";

                    ProcessStartInfo psi = new ProcessStartInfo(ffmpegPath, args)
                    {
                        UseShellExecute = false,
                        CreateNoWindow = true,
                        RedirectStandardError = true
                    };

                    using (Process p = Process.Start(psi))
                    {
                        string stderr = p.StandardError.ReadToEnd();
                        p.WaitForExit();

                        if (!File.Exists(tempPath) || new FileInfo(tempPath).Length == 0)
                        {
                            error = string.IsNullOrWhiteSpace(stderr) ? "ffmpeg exit code " + p.ExitCode : stderr.Trim().Lines().LastOrDefault();
                            outputPath = null;
                        }
                    }
                }
                catch (Exception e)
                {
                    error = e.Message;
                    outputPath = null;
                }
                finally
                {
                    if (listPath != null)
                    {
                        try { File.Delete(listPath); } catch { }
                    }

                    Interlocked.Decrement(ref savesInProgress);
                }

                if (outputPath != null)
                {
                    string trimError = TrimToLength(ffmpegPath, tempPath, s.ClipSeconds);

                    if (trimError != null)
                    {
                        DebugHelper.WriteLine("Replay clip length check failed: " + trimError);
                    }
                }

                // After the segments are released, so the buffer keeps pruning during the re-encode
                if (outputPath != null && (WatermarkManager.ApplyToClips || s.MaxClipSizeMB > 0))
                {
                    watermarkError = WatermarkManager.ProcessVideo(tempPath, captureArea, WatermarkManager.ApplyToClips, s.MaxClipSizeMB);
                }

                if (outputPath != null)
                {
                    try
                    {
                        File.Move(tempPath, outputPath);
                    }
                    catch (Exception e)
                    {
                        error = e.Message;
                        outputPath = null;
                    }
                }

                if (outputPath == null && tempPath != null)
                {
                    FileHelpers.DeleteFile(tempPath);
                }
            }).ContinueInCurrentContext(() =>
            {
                if (outputPath == null)
                {
                    TaskHelpers.ShowNotificationTip("Replay save failed: " + error, "ShareX - Replay buffer", 5000);
                    return;
                }

                if (watermarkError != null)
                {
                    TaskHelpers.ShowNotificationTip("Watermark or size limit not applied: " + watermarkError, "ShareX - Replay buffer", 5000);
                }

                TaskHelpers.PlayNotificationSoundAsync(NotificationSound.ActionCompleted, taskSettings);

                if (s.RunAfterCaptureTasks)
                {
                    WorkerTask task = WorkerTask.CreateFileJobTask(outputPath, metadata, GetClipTaskSettings(s, taskSettings));

                    if (task != null)
                    {
                        TaskManager.Start(task);
                    }
                }
                else
                {
                    TaskHelpers.ShowNotificationTip("Replay saved: " + Path.GetFileName(outputPath), "ShareX - Replay buffer", 3000);
                }
            });
        }

        public static void AddDefaultHotkeys(List<HotkeySettings> hotkeys)
        {
            ReplayBufferSettings s = Settings;

            if (s.DefaultHotkeysAdded || hotkeys == null) return;

            if (!hotkeys.Any(x => x.TaskSettings != null && x.TaskSettings.Job == HotkeyType.SaveReplayBuffer))
            {
                hotkeys.Add(new HotkeySettings(HotkeyType.SaveReplayBuffer, Keys.Control | Keys.Alt | Keys.F10));
            }

            if (!hotkeys.Any(x => x.TaskSettings != null && x.TaskSettings.Job == HotkeyType.ToggleReplayBuffer))
            {
                hotkeys.Add(new HotkeySettings(HotkeyType.ToggleReplayBuffer, Keys.Control | Keys.Alt | Keys.Shift | Keys.F10));
            }

            s.DefaultHotkeysAdded = true;
        }

        public static string FormatDuration(int seconds)
        {
            TimeSpan t = TimeSpan.FromSeconds(seconds);
            if (t.TotalHours >= 1) return $"{(int)t.TotalHours}h {t.Minutes:00}m";
            if (t.Minutes > 0) return t.Seconds > 0 ? $"{t.Minutes}m {t.Seconds:00}s" : $"{t.Minutes} min";
            return $"{t.Seconds}s";
        }

        public static string GetBufferFolder(ReplayBufferSettings s)
        {
            if (!string.IsNullOrWhiteSpace(s.BufferFolder))
            {
                return Path.Combine(FileHelpers.GetAbsolutePath(s.BufferFolder), "ShareX-ReplayBuffer");
            }

            return Path.Combine(Path.GetTempPath(), "ShareX-ReplayBuffer");
        }

        public static Screen[] GetScreens()
        {
            // Same ordering ShareX uses for ddagrab output_idx
            return Screen.AllScreens.OrderBy(x => !x.Primary).ToArray();
        }

        private static string BuildArguments(ReplayBufferSettings s, string folder, CaptureTarget target, ReplayBufferEncoder vendor)
        {
            CultureInfo ci = CultureInfo.InvariantCulture;
            StringBuilder args = new StringBuilder("-hide_banner -loglevel error -nostats ");

            // Desktop sound first, then the mic
            List<string> audioDevices = new List<string>();
            string desktopDevice = s.DesktopAudio == DesktopAudioMode.Device ? s.DesktopAudioDevice : null;

            if (appAudio != null)
            {
                audioDevices.Add($"-f f32le -ar {AppAudioCapture.SampleRate} -ac {AppAudioCapture.Channels} -i \"{appAudio.PipePath}\" ");
            }
            else if (!string.IsNullOrWhiteSpace(desktopDevice))
            {
                audioDevices.Add($"-f dshow -rtbufsize 64M -audio_buffer_size 50 -i audio={Helpers.EscapeCLIText(desktopDevice)} ");
            }

            if (!string.IsNullOrWhiteSpace(s.MicrophoneDevice) && !s.MicrophoneDevice.Equals(desktopDevice, StringComparison.Ordinal))
            {
                audioDevices.Add($"-f dshow -rtbufsize 64M -audio_buffer_size 50 -i audio={Helpers.EscapeCLIText(s.MicrophoneDevice)} ");
            }

            foreach (string audioInput in audioDevices)
            {
                args.Append(audioInput);
            }

            // Frames stay on the GPU for NVIDIA and AMD, Intel maps them to QSV, CPU and compatibility mode copy them out
            string input = target.Input;

            if (vendor == ReplayBufferEncoder.CPU)
            {
                input += ",hwdownload,format=bgra,format=yuv420p";
            }
            else if (compatibilityMode)
            {
                input += ",hwdownload,format=bgra,format=nv12";
            }
            else if (vendor == ReplayBufferEncoder.Intel)
            {
                input += ",hwmap=derive_device=qsv,format=qsv";
            }

            // Every input starts at 0. Screen capture stamps frames with time since boot while the audio pipe starts at 0,
            // and without this the gap between them ends up in the clip as hours of length.
            input += ",setpts=PTS-STARTPTS";

            args.Append("-f lavfi ");
            args.Append($"-i {input} ");

            int videoInput = audioDevices.Count;
            args.Append($"-map {videoInput}:v ");

            if (audioDevices.Count > 0)
            {
                StringBuilder graph = new StringBuilder();

                for (int i = 0; i < audioDevices.Count; i++)
                {
                    graph.Append($"[{i}:a]asetpts=PTS-STARTPTS[a{i}];");
                }

                if (audioDevices.Count == 2 && !s.MicrophoneSeparateTrack)
                {
                    graph.Append("[a0][a1]amix=inputs=2:duration=longest:dropout_transition=0:normalize=0[aout]");
                    args.Append($"-filter_complex \"{graph}\" -map \"[aout]\" ");
                }
                else
                {
                    args.Append($"-filter_complex \"{graph.ToString().TrimEnd(';')}\" ");

                    for (int i = 0; i < audioDevices.Count; i++)
                    {
                        args.Append($"-map \"[a{i}]\" ");
                    }
                }
            }

            ResolveEncoding(s, target.Width, target.Height, out ReplayBufferCodec codec, out int bitrate, out int preset);
            int fps = target.FPS > 0 ? target.FPS : GetFPS(s);

            int gop = fps * SegmentSeconds;
            int maxrate = bitrate * 3 / 2;
            int bufsize = bitrate * 2;
            string codecName = codec == ReplayBufferCodec.HEVC ? "hevc" : codec == ReplayBufferCodec.AV1 ? "av1" : "h264";

            switch (vendor)
            {
                case ReplayBufferEncoder.AMD:
                    string quality = preset <= 3 ? "speed" : preset <= 5 ? "balanced" : "quality";
                    args.Append($"-c:v {codecName}_amf -usage transcoding -quality {quality} -rc vbr_peak ");
                    break;
                case ReplayBufferEncoder.Intel:
                    string[] qsvPresets = { "veryfast", "veryfast", "faster", "fast", "medium", "slow", "slower" };
                    args.Append($"-c:v {codecName}_qsv -preset {qsvPresets[preset - 1]} ");
                    break;
                case ReplayBufferEncoder.CPU:
                    // HEVC and AV1 are too slow on the CPU for live capture
                    codec = ReplayBufferCodec.H264;
                    string[] x264Presets = { "ultrafast", "superfast", "veryfast", "veryfast", "faster", "fast", "medium" };
                    args.Append($"-c:v libx264 -preset {x264Presets[preset - 1]} -tune zerolatency ");
                    break;
                default:
                    args.Append($"-c:v {codecName}_nvenc -preset p{preset} -tune hq -rc vbr -forced-idr 1 ");
                    break;
            }

            args.Append(string.Format(ci, "-b:v {0}k -maxrate {1}k -bufsize {2}k ", bitrate, maxrate, bufsize));
            // Screen capture already delivers a steady frame rate, passthrough keeps ffmpeg from padding gaps with repeated frames
            args.Append("-fps_mode passthrough ");
            // A keyframe at every segment start so any run of segments joins cleanly
            args.Append($"-g {gop} -force_key_frames \"expr:gte(t,n_forced*{SegmentSeconds})\" ");

            if (codec == ReplayBufferCodec.HEVC)
            {
                args.Append("-tag:v hvc1 ");
            }

            if (audioDevices.Count > 0)
            {
                args.Append(string.Format(ci, "-c:a aac -b:a {0}k -ac 2 ", Math.Max(64, s.AudioBitrateKbps)));
            }

            string pattern = Path.Combine(folder, SegmentPrefix + "%08d" + (codec == ReplayBufferCodec.AV1 ? ".mkv" : ".ts")).Replace("\\", "/");
            string segmentFormat = codec == ReplayBufferCodec.AV1 ? "matroska" : "mpegts";
            args.Append($"-f segment -segment_time {SegmentSeconds} -segment_format {segmentFormat} -reset_timestamps {(codec == ReplayBufferCodec.AV1 ? 1 : 0)} \"{pattern}\"");

            return args.ToString();
        }

        // Safety net: a clip longer than the setting means broken timestamps, keep only its last part
        private static string TrimToLength(string ffmpegPath, string path, int clipSeconds)
        {
            TimeSpan duration = WatermarkManager.GetDuration(ffmpegPath, path);
            int allowed = clipSeconds + SegmentSeconds * 3;

            if (duration.TotalSeconds <= allowed)
            {
                return null;
            }

            DebugHelper.WriteLine($"Replay clip is {duration} long for a {clipSeconds}s setting, trimming");

            string trimmed = Path.Combine(Path.GetDirectoryName(path), Path.GetFileNameWithoutExtension(path) + "-trim.mp4");
            string args = $"-hide_banner -loglevel error -nostdin -y -sseof -{clipSeconds + SegmentSeconds} -i \"{path}\" -map 0 -c copy " +
                $"-bsf:v setts=ts=PTS-STARTPTS -bsf:a setts=ts=PTS-STARTPTS -avoid_negative_ts make_zero -movflags +faststart \"{trimmed}\"";

            try
            {
                ProcessStartInfo psi = new ProcessStartInfo(ffmpegPath, args)
                {
                    UseShellExecute = false,
                    CreateNoWindow = true,
                    RedirectStandardError = true
                };

                using (Process p = Process.Start(psi))
                {
                    string stderr = p.StandardError.ReadToEnd();
                    p.WaitForExit();

                    if (p.ExitCode != 0 || !File.Exists(trimmed) || new FileInfo(trimmed).Length == 0)
                    {
                        FileHelpers.DeleteFile(trimmed);
                        return string.IsNullOrWhiteSpace(stderr) ? "ffmpeg exit code " + p.ExitCode : stderr.Trim().Lines().LastOrDefault();
                    }
                }

                File.Delete(path);
                File.Move(trimmed, path);
            }
            catch (Exception e)
            {
                FileHelpers.DeleteFile(trimmed);
                return e.Message;
            }

            return null;
        }

        public static string GetEncoderName(ReplayBufferEncoder encoder)
        {
            switch (encoder)
            {
                case ReplayBufferEncoder.NVIDIA: return "NVIDIA";
                case ReplayBufferEncoder.AMD: return "AMD";
                case ReplayBufferEncoder.Intel: return "Intel";
                case ReplayBufferEncoder.CPU: return "CPU";
                default: return "Auto";
            }
        }

        internal static ReplayBufferEncoder ResolveEncoder(ReplayBufferSettings s, string ffmpegPath)
        {
            if (s.Encoder != ReplayBufferEncoder.Auto)
            {
                return s.Encoder;
            }

            lock (detectedEncoders)
            {
                if (detectedEncoders.TryGetValue(ffmpegPath, out ReplayBufferEncoder cached)) return cached;
            }

            ReplayBufferEncoder found = ReplayBufferEncoder.CPU;
            (ReplayBufferEncoder vendor, string encoder)[] candidates =
            {
                (ReplayBufferEncoder.NVIDIA, "h264_nvenc"),
                (ReplayBufferEncoder.AMD, "h264_amf"),
                (ReplayBufferEncoder.Intel, "h264_qsv")
            };

            foreach ((ReplayBufferEncoder vendor, string encoder) in candidates)
            {
                if (TestEncoder(ffmpegPath, encoder))
                {
                    found = vendor;
                    break;
                }
            }

            DebugHelper.WriteLine("Replay buffer encoder: " + GetEncoderName(found));

            lock (detectedEncoders)
            {
                detectedEncoders[ffmpegPath] = found;
            }

            return found;
        }

        // Encodes a few blank frames, fails fast when the GPU or driver lacks the encoder
        private static bool TestEncoder(string ffmpegPath, string encoder)
        {
            try
            {
                ProcessStartInfo psi = new ProcessStartInfo(ffmpegPath, $"-hide_banner -loglevel error -nostdin -f lavfi -i color=black:s=256x256:r=30 -frames:v 3 -c:v {encoder} -f null -")
                {
                    UseShellExecute = false,
                    CreateNoWindow = true,
                    RedirectStandardError = true
                };

                using (Process p = Process.Start(psi))
                {
                    Task<string> stderr = p.StandardError.ReadToEndAsync();

                    if (!p.WaitForExit(10000))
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

        // First failure: copy frames to system memory. Second, in Auto: encode on the CPU.
        private static bool TryFallback()
        {
            if (currentEncoder == ReplayBufferEncoder.CPU)
            {
                return false;
            }

            if (!compatibilityMode)
            {
                compatibilityMode = true;
                DebugHelper.WriteLine("Replay buffer: GPU frame path failed, using compatibility mode.");
                return true;
            }

            if (Settings.Encoder == ReplayBufferEncoder.Auto && currentFFmpegPath != null)
            {
                lock (detectedEncoders)
                {
                    detectedEncoders[currentFFmpegPath] = ReplayBufferEncoder.CPU;
                }

                compatibilityMode = false;
                TaskHelpers.ShowNotificationTip(GetEncoderName(currentEncoder) + " encoder failed. Using CPU encoding.", "ShareX - Replay buffer", 4000);
                return true;
            }

            return false;
        }

        private static void ResetFallback()
        {
            compatibilityMode = false;

            lock (detectedEncoders)
            {
                detectedEncoders.Clear();
            }
        }

        private static TaskSettings GetClipTaskSettings(ReplayBufferSettings s, TaskSettings taskSettings)
        {
            TaskSettings clipSettings = TaskSettings.GetSafeTaskSettings(taskSettings);

            switch (s.Upload)
            {
                case ReplayBufferUpload.Off:
                    clipSettings.UseDefaultAfterCaptureJob = false;
                    clipSettings.AfterCaptureJob &= ~AfterCaptureTasks.UploadImageToHost;
                    break;
                case ReplayBufferUpload.Destination:
                    clipSettings.UseDefaultAfterCaptureJob = false;
                    clipSettings.AfterCaptureJob |= AfterCaptureTasks.UploadImageToHost;
                    clipSettings.UseDefaultDestinations = false;
                    clipSettings.FileDestination = s.UploadDestination;

                    if (s.UploadDestination == FileDestination.CustomFileUploader)
                    {
                        clipSettings.OverrideCustomUploader = true;
                        clipSettings.CustomUploaderIndex = s.UploadCustomUploaderIndex;
                    }
                    break;
            }

            return clipSettings;
        }

        public static string GetFFmpegPath(ReplayBufferSettings s)
        {
            if (!string.IsNullOrWhiteSpace(s.FFmpegPath))
            {
                return FileHelpers.GetAbsolutePath(s.FFmpegPath);
            }

            // Newer ffmpeg installed by the mod script, needed for app and window capture
            string replayFFmpeg = Path.Combine(AppContext.BaseDirectory, "ffmpeg-replay", "ffmpeg.exe");

            if (File.Exists(replayFFmpeg))
            {
                return replayFFmpeg;
            }

            return Program.DefaultTaskSettings.CaptureSettings.FFmpegOptions.FFmpegPath;
        }

        // 0 = match the monitor's refresh rate, halved until it is 120 or less so frames stay evenly spaced
        public static int GetFPS(ReplayBufferSettings s, Screen screen = null)
        {
            if (s.FPS > 0)
            {
                return Math.Max(10, Math.Min(240, s.FPS));
            }

            int refresh = GetRefreshRate(screen ?? Screen.FromPoint(Cursor.Position));

            while (refresh > 120)
            {
                refresh /= 2;
            }

            return Math.Max(30, refresh);
        }

        public static int GetRefreshRate(Screen screen)
        {
            DEVMODE mode = new DEVMODE();
            mode.dmSize = (short)Marshal.SizeOf(typeof(DEVMODE));

            if (screen != null && EnumDisplaySettings(screen.DeviceName, ENUM_CURRENT_SETTINGS, ref mode) && mode.dmDisplayFrequency > 1)
            {
                return mode.dmDisplayFrequency;
            }

            return 60;
        }

        // Presets are tuned for 1080p60 and scaled by pixel count and frame rate
        public static void ResolveEncoding(ReplayBufferSettings s, int width, int height, out ReplayBufferCodec codec, out int bitrate, out int preset)
        {
            int baseBitrate;

            switch (s.Quality)
            {
                case ReplayBufferQuality.SmallFiles:
                    codec = ReplayBufferCodec.HEVC;
                    baseBitrate = 5000;
                    preset = 5;
                    break;
                case ReplayBufferQuality.BestQuality:
                    codec = ReplayBufferCodec.H264;
                    baseBitrate = 16000;
                    preset = 6;
                    break;
                case ReplayBufferQuality.Custom:
                    codec = s.Codec;
                    bitrate = Math.Max(500, s.BitrateKbps);
                    preset = Math.Max(1, Math.Min(7, s.Preset));
                    return;
                default:
                    codec = ReplayBufferCodec.H264;
                    baseBitrate = 8000;
                    preset = 4;
                    break;
            }

            double pixels = Math.Max(1, width) * (double)Math.Max(1, height);
            double scale = (pixels / (1920.0 * 1080.0)) * (GetFPS(s) / 60.0);
            // Bitrate needs grow slower than pixel count
            double kbps = baseBitrate * Math.Pow(Math.Max(0.1, scale), 0.75);
            bitrate = Math.Max(1500, (int)(Math.Round(kbps / 500) * 500));
        }

        public static Size GetTargetSize(ReplayBufferSettings s)
        {
            Screen[] screens = GetScreens();

            switch (s.CaptureMode)
            {
                case ReplayBufferCaptureMode.Area:
                    if (!s.Area.IsEmpty) return s.Area.Size;
                    break;
                case ReplayBufferCaptureMode.App:
                    IntPtr hwnd = FindAppWindow(s.AppExe);
                    if (hwnd != IntPtr.Zero && GetWindowRect(hwnd, out RECT r)) return new Size(r.Right - r.Left, r.Bottom - r.Top);
                    break;
                case ReplayBufferCaptureMode.Monitor:
                    if (s.MonitorIndex >= 0 && s.MonitorIndex < screens.Length) return screens[s.MonitorIndex].Bounds.Size;
                    break;
            }

            return Screen.FromPoint(Cursor.Position).Bounds.Size;
        }

        // Returns null on success, WaitForApp when the app has no window yet, otherwise the reason
        private static string ResolveTarget(ReplayBufferSettings s, out CaptureTarget target)
        {
            target = new CaptureTarget();
            Screen[] screens = GetScreens();
            string cursor = s.DrawCursor ? "1" : "0";

            switch (s.CaptureMode)
            {
                case ReplayBufferCaptureMode.App:
                case ReplayBufferCaptureMode.ActiveWindow:
                {
                    IntPtr hwnd;

                    if (s.CaptureMode == ReplayBufferCaptureMode.App)
                    {
                        if (string.IsNullOrWhiteSpace(s.AppExe)) return "No app selected.";
                        hwnd = FindAppWindow(s.AppExe);
                        if (hwnd == IntPtr.Zero) return WaitForApp;
                    }
                    else
                    {
                        hwnd = GetForegroundWindow();
                        if (hwnd == IntPtr.Zero || hwnd == GetShellWindow()) return "No active window.";
                    }

                    if (!GetWindowRect(hwnd, out RECT rect)) return "Window size unavailable.";

                    target.Width = rect.Right - rect.Left;
                    target.Height = rect.Bottom - rect.Top;
                    target.ScreenArea = new Rectangle(rect.Left, rect.Top, target.Width, target.Height);
                    target.NeedsWindowCapture = true;
                    // Windows Graphics Capture: only this window, even when covered, follows moves
                    target.FPS = GetFPS(s, Screen.FromHandle(hwnd));
                    target.Input = $"gfxcapture=hwnd={hwnd.ToInt64()}:max_framerate={target.FPS}:capture_cursor={cursor}:width=-2:height=-2";
                    return null;
                }
                case ReplayBufferCaptureMode.Area:
                {
                    if (s.Area.Width < 16 || s.Area.Height < 16) return "No area selected.";

                    int monitorIndex = 0;
                    Rectangle area = Rectangle.Empty;
                    int maxIntersection = 0;

                    for (int i = 0; i < screens.Length; i++)
                    {
                        Rectangle intersection = Rectangle.Intersect(screens[i].Bounds, s.Area);
                        int size = intersection.Width * intersection.Height;

                        if (size > maxIntersection)
                        {
                            maxIntersection = size;
                            monitorIndex = i;
                            area = new Rectangle(intersection.X - screens[i].Bounds.X, intersection.Y - screens[i].Bounds.Y, intersection.Width, intersection.Height);
                        }
                    }

                    if (maxIntersection == 0) return "Area is outside the screen.";

                    // Encoders need even dimensions
                    area.Width -= area.Width % 2;
                    area.Height -= area.Height % 2;

                    target.Width = area.Width;
                    target.Height = area.Height;
                    target.ScreenArea = new Rectangle(area.X + screens[monitorIndex].Bounds.X, area.Y + screens[monitorIndex].Bounds.Y, area.Width, area.Height);
                    target.FPS = GetFPS(s, screens[monitorIndex]);
                    target.Input = $"ddagrab=output_idx={monitorIndex}:draw_mouse={(s.DrawCursor ? "true" : "false")}:framerate={target.FPS}:offset_x={area.X}:offset_y={area.Y}:video_size={area.Width}x{area.Height}";
                    return null;
                }
                default:
                {
                    int monitorIndex = s.MonitorIndex;

                    if (monitorIndex < 0 || monitorIndex >= screens.Length)
                    {
                        Screen cursorScreen = Screen.FromPoint(Cursor.Position);
                        monitorIndex = Math.Max(0, Array.FindIndex(screens, x => x.DeviceName == cursorScreen.DeviceName));
                    }

                    target.Width = screens[monitorIndex].Bounds.Width;
                    target.Height = screens[monitorIndex].Bounds.Height;
                    target.ScreenArea = screens[monitorIndex].Bounds;
                    target.FPS = GetFPS(s, screens[monitorIndex]);
                    target.Input = $"ddagrab=output_idx={monitorIndex}:draw_mouse={(s.DrawCursor ? "true" : "false")}:framerate={target.FPS}";
                    return null;
                }
            }
        }

        public static IntPtr FindAppWindow(string exe)
        {
            if (string.IsNullOrWhiteSpace(exe)) return IntPtr.Zero;

            string name = Path.GetFileNameWithoutExtension(exe.Trim());

            foreach (Process p in Process.GetProcessesByName(name))
            {
                using (p)
                {
                    try
                    {
                        IntPtr hwnd = p.MainWindowHandle;
                        if (hwnd != IntPtr.Zero && IsWindowVisible(hwnd)) return hwnd;
                    }
                    catch
                    {
                    }
                }
            }

            return IntPtr.Zero;
        }

        // Apps with a visible main window, as (exe, title)
        public static List<KeyValuePair<string, string>> GetOpenApps()
        {
            List<KeyValuePair<string, string>> apps = new List<KeyValuePair<string, string>>();
            HashSet<string> seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            int ownId = Environment.ProcessId;

            foreach (Process p in Process.GetProcesses())
            {
                using (p)
                {
                    try
                    {
                        if (p.Id == ownId || p.MainWindowHandle == IntPtr.Zero || string.IsNullOrWhiteSpace(p.MainWindowTitle) || !IsWindowVisible(p.MainWindowHandle)) continue;

                        string exe = p.ProcessName + ".exe";
                        if (seen.Add(exe)) apps.Add(new KeyValuePair<string, string>(exe, p.MainWindowTitle));
                    }
                    catch
                    {
                    }
                }
            }

            return apps.OrderBy(x => x.Value, StringComparer.CurrentCultureIgnoreCase).ToList();
        }

        private static void BeginWait(bool notify)
        {
            if (waitTimer != null) return;

            string exe = Settings.AppExe;

            waitTimer = new System.Threading.Timer(_ =>
            {
                if (FindAppWindow(exe) != IntPtr.Zero)
                {
                    Program.MainForm?.InvokeSafe(() =>
                    {
                        if (waitTimer != null)
                        {
                            CancelWait();
                            Start(true);
                        }
                    });
                }
            }, null, 3000, 3000);

            if (notify)
            {
                TaskHelpers.ShowNotificationTip($"Waiting for {exe}.", "ShareX - Replay buffer", 3000);
            }

            StateChanged?.Invoke();
        }

        private static void CancelWait()
        {
            System.Threading.Timer timer = waitTimer;
            waitTimer = null;
            timer?.Dispose();
        }

        private static bool SupportsWindowCapture(string ffmpegPath)
        {
            lock (windowCaptureSupport)
            {
                if (windowCaptureSupport.TryGetValue(ffmpegPath, out bool cached)) return cached;
            }

            bool supported = false;

            try
            {
                ProcessStartInfo psi = new ProcessStartInfo(ffmpegPath, "-hide_banner -h filter=gfxcapture")
                {
                    UseShellExecute = false,
                    CreateNoWindow = true,
                    RedirectStandardOutput = true,
                    RedirectStandardError = true
                };

                using (Process p = Process.Start(psi))
                {
                    Task<string> stderr = p.StandardError.ReadToEndAsync();
                    string stdout = p.StandardOutput.ReadToEnd();
                    p.WaitForExit(5000);
                    supported = (stdout + stderr.Result).Contains("Filter gfxcapture", StringComparison.OrdinalIgnoreCase);
                }
            }
            catch (Exception e)
            {
                DebugHelper.WriteException(e);
            }

            lock (windowCaptureSupport)
            {
                windowCaptureSupport[ffmpegPath] = supported;
            }

            return supported;
        }

        private static string[] GetSegments()
        {
            string folder = segmentFolder;

            if (string.IsNullOrEmpty(folder) || !Directory.Exists(folder))
            {
                return new string[0];
            }

            // Zero padded numbers, so ordinal order is recording order
            return Directory.GetFiles(folder, SegmentPrefix + "*").Where(x => x.EndsWith(".ts", StringComparison.OrdinalIgnoreCase) ||
                x.EndsWith(".mkv", StringComparison.OrdinalIgnoreCase)).OrderBy(x => x, StringComparer.OrdinalIgnoreCase).ToArray();
        }

        private static void PruneSegments()
        {
            if (Volatile.Read(ref savesInProgress) > 0) return;

            try
            {
                string[] segments = GetSegments();

                for (int i = 0; i < segments.Length - keepSegments; i++)
                {
                    try { File.Delete(segments[i]); } catch { }
                }
            }
            catch (Exception e)
            {
                DebugHelper.WriteException(e);
            }
        }

        private static void DeleteSegments()
        {
            try
            {
                foreach (string file in GetSegments())
                {
                    try { File.Delete(file); } catch { }
                }
            }
            catch
            {
            }
        }

        private static void StopAppAudio()
        {
            AppAudioCapture capture = appAudio;
            appAudio = null;
            capture?.Dispose();
        }

        private static void Process_Exited(object sender, EventArgs e)
        {
            Process p = sender as Process;
            bool unexpected;

            lock (processLock)
            {
                unexpected = !stopping && ReferenceEquals(p, process);

                if (unexpected)
                {
                    process = null;
                    pruneTimer?.Dispose();
                    pruneTimer = null;
                    StopAppAudio();
                }
            }

            if (unexpected)
            {
                ReplayBufferSettings s = Settings;
                bool ranLongEnough = (DateTime.UtcNow - startTime).TotalSeconds > 10;

                if (!ranLongEnough && TryFallback())
                {
                    Program.MainForm?.InvokeSafe(() => Start(false));
                    StateChanged?.Invoke();
                    return;
                }

                if (s.CaptureMode == ReplayBufferCaptureMode.App && ranLongEnough)
                {
                    // The game closed or restarted: pick it up again when its window comes back
                    TaskHelpers.ShowNotificationTip($"{s.AppExe} closed. Waiting for it to open.", "ShareX - Replay buffer", 3000);
                    Program.MainForm?.InvokeSafe(() => BeginWait(false));
                }
                else
                {
                    string reason = string.IsNullOrWhiteSpace(lastError) ? "ffmpeg exited" : lastError;
                    TaskHelpers.ShowNotificationTip("Replay buffer stopped: " + reason, "ShareX - Replay buffer", 6000);
                }

                StateChanged?.Invoke();
            }
        }

        // A game at 100% GPU starves screen capture of GPU time, which shows up as dropped frames. Same approach as OBS.
        private static void SetGpuPriority(Process p)
        {
            try
            {
                int status = D3DKMTSetProcessSchedulingPriorityClass(p.Handle, D3DKMT_SCHEDULINGPRIORITYCLASS_HIGH);

                if (status != 0)
                {
                    status = D3DKMTSetProcessSchedulingPriorityClass(p.Handle, D3DKMT_SCHEDULINGPRIORITYCLASS_ABOVE_NORMAL);
                }

                DebugHelper.WriteLine("Replay buffer GPU priority status: 0x" + status.ToString("X"));
            }
            catch (Exception e)
            {
                DebugHelper.WriteException(e);
            }
        }

        private const int D3DKMT_SCHEDULINGPRIORITYCLASS_ABOVE_NORMAL = 3;
        private const int D3DKMT_SCHEDULINGPRIORITYCLASS_HIGH = 4;

        [DllImport("gdi32.dll")]
        private static extern int D3DKMTSetProcessSchedulingPriorityClass(IntPtr hProcess, int priority);

        private const int ENUM_CURRENT_SETTINGS = -1;

        [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
        private struct DEVMODE
        {
            [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 32)]
            public string dmDeviceName;
            public short dmSpecVersion;
            public short dmDriverVersion;
            public short dmSize;
            public short dmDriverExtra;
            public int dmFields;
            public int dmPositionX;
            public int dmPositionY;
            public int dmDisplayOrientation;
            public int dmDisplayFixedOutput;
            public short dmColor;
            public short dmDuplex;
            public short dmYResolution;
            public short dmTTOption;
            public short dmCollate;
            [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 32)]
            public string dmFormName;
            public short dmLogPixels;
            public int dmBitsPerPel;
            public int dmPelsWidth;
            public int dmPelsHeight;
            public int dmDisplayFlags;
            public int dmDisplayFrequency;
            public int dmICMMethod;
            public int dmICMIntent;
            public int dmMediaType;
            public int dmDitherType;
            public int dmReserved1;
            public int dmReserved2;
            public int dmPanningWidth;
            public int dmPanningHeight;
        }

        [DllImport("user32.dll", CharSet = CharSet.Unicode)]
        private static extern bool EnumDisplaySettings(string deviceName, int modeNum, ref DEVMODE devMode);

        #region Job object, so ffmpeg closes with ShareX even after a crash

        private static void AttachToJob(Process p)
        {
            try
            {
                if (jobHandle == IntPtr.Zero)
                {
                    IntPtr job = CreateJobObject(IntPtr.Zero, null);
                    if (job == IntPtr.Zero) return;

                    JOBOBJECT_EXTENDED_LIMIT_INFORMATION info = new JOBOBJECT_EXTENDED_LIMIT_INFORMATION();
                    info.BasicLimitInformation.LimitFlags = JOB_OBJECT_LIMIT_KILL_ON_JOB_CLOSE;
                    int length = Marshal.SizeOf(typeof(JOBOBJECT_EXTENDED_LIMIT_INFORMATION));

                    if (!SetInformationJobObject(job, JobObjectExtendedLimitInformation, ref info, (uint)length))
                    {
                        CloseHandle(job);
                        return;
                    }

                    jobHandle = job;
                }

                AssignProcessToJobObject(jobHandle, p.Handle);
            }
            catch (Exception e)
            {
                DebugHelper.WriteException(e);
            }
        }

        private const int JobObjectExtendedLimitInformation = 9;
        private const uint JOB_OBJECT_LIMIT_KILL_ON_JOB_CLOSE = 0x2000;

        [StructLayout(LayoutKind.Sequential)]
        private struct JOBOBJECT_BASIC_LIMIT_INFORMATION
        {
            public long PerProcessUserTimeLimit;
            public long PerJobUserTimeLimit;
            public uint LimitFlags;
            public UIntPtr MinimumWorkingSetSize;
            public UIntPtr MaximumWorkingSetSize;
            public uint ActiveProcessLimit;
            public UIntPtr Affinity;
            public uint PriorityClass;
            public uint SchedulingClass;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct IO_COUNTERS
        {
            public ulong ReadOperationCount;
            public ulong WriteOperationCount;
            public ulong OtherOperationCount;
            public ulong ReadTransferCount;
            public ulong WriteTransferCount;
            public ulong OtherTransferCount;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct JOBOBJECT_EXTENDED_LIMIT_INFORMATION
        {
            public JOBOBJECT_BASIC_LIMIT_INFORMATION BasicLimitInformation;
            public IO_COUNTERS IoInfo;
            public UIntPtr ProcessMemoryLimit;
            public UIntPtr JobMemoryLimit;
            public UIntPtr PeakProcessMemoryUsed;
            public UIntPtr PeakJobMemoryUsed;
        }

        [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        private static extern IntPtr CreateJobObject(IntPtr lpJobAttributes, string lpName);

        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern bool SetInformationJobObject(IntPtr hJob, int infoType, ref JOBOBJECT_EXTENDED_LIMIT_INFORMATION lpJobObjectInfo, uint cbJobObjectInfoLength);

        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern bool AssignProcessToJobObject(IntPtr hJob, IntPtr hProcess);

        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern bool CloseHandle(IntPtr hObject);

        [StructLayout(LayoutKind.Sequential)]
        private struct RECT
        {
            public int Left;
            public int Top;
            public int Right;
            public int Bottom;
        }

        [DllImport("user32.dll")]
        private static extern IntPtr GetForegroundWindow();

        [DllImport("user32.dll")]
        private static extern IntPtr GetShellWindow();

        [DllImport("user32.dll")]
        private static extern bool IsWindowVisible(IntPtr hWnd);

        [DllImport("user32.dll", SetLastError = true)]
        private static extern bool GetWindowRect(IntPtr hWnd, out RECT lpRect);

        #endregion
    }
}
