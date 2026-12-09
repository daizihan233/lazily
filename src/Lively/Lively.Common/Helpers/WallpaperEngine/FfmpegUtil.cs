using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;

namespace Lively.Common.Helpers.WallpaperEngine
{
    /// <summary>
    /// Locates the ffmpeg binary. Bundled build is preferred so the feature works on
    /// machines without ffmpeg installed and without network access.
    /// </summary>
    public static class FfmpegUtil
    {
        public const string ExecutableName = "ffmpeg.exe";

        public static string FindFfmpeg(string explicitPath = null)
        {
            var baseDir = AppDomain.CurrentDomain.BaseDirectory;
            var candidates = new[]
            {
                explicitPath,
                // Bundle next to the running executable (plugins/UI when installed).
                Path.Combine(baseDir, "plugins", "ffmpeg", ExecutableName),
                // Core install root, two levels up from plugins/UI.
                Path.Combine(baseDir, "..", "..", "plugins", "ffmpeg", ExecutableName),
                Environment.GetEnvironmentVariable("FFMPEG_PATH"),
            };
            foreach (var candidate in candidates)
            {
                if (!string.IsNullOrWhiteSpace(candidate) && File.Exists(candidate))
                    return Path.GetFullPath(candidate);
            }
            var pathVar = Environment.GetEnvironmentVariable("PATH") ?? string.Empty;
            foreach (var dir in pathVar.Split(Path.PathSeparator))
            {
                if (string.IsNullOrWhiteSpace(dir))
                    continue;
                try
                {
                    var candidate = Path.Combine(dir.Trim(), ExecutableName);
                    if (File.Exists(candidate))
                        return candidate;
                }
                catch { }
            }
            return null;
        }

        /// <summary>Outcome of a transcode: byte size plus the dimensions actually produced.</summary>
        public sealed class TranscodeResult
        {
            public long Bytes;
            public int Width;
            public int Height;
        }

        /// <summary>
        /// Video stream dimensions and frame rate, read back from ffmpeg probe output.
        /// </summary>
        public sealed class VideoInfo
        {
            public int Width;
            public int Height;
            public double Fps;
        }

        /// <summary>
        /// Reads width/height/fps without decoding. ffmpeg exits non-zero when it has no output
        /// file, so the exit code is deliberately ignored and only the stream line is parsed.
        /// </summary>
        public static async Task<VideoInfo> ProbeAsync(string ffmpegPath, string input, CancellationToken token)
        {
            var info = new System.Diagnostics.ProcessStartInfo
            {
                FileName = ffmpegPath,
                Arguments = "-hide_banner -nostdin -i \"" + input + "\"",
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardError = true,
                RedirectStandardOutput = true,
            };

            using (var process = new System.Diagnostics.Process { StartInfo = info })
            {
                process.Start();
                var errorTask = process.StandardError.ReadToEndAsync();
                process.StandardOutput.ReadToEnd();
                while (!process.WaitForExit(250))
                {
                    if (token.IsCancellationRequested)
                    {
                        try { process.Kill(); } catch { }
                        token.ThrowIfCancellationRequested();
                    }
                }
                var output = await errorTask;

                // "Stream #0:0: Video: h264 ..., 1920x1080 [SAR 1:1 DAR 16:9], 30 fps, ..."
                foreach (var line in output.Split(new[] { '\n' }, StringSplitOptions.RemoveEmptyEntries))
                {
                    if (line.IndexOf("Video:", StringComparison.Ordinal) < 0)
                        continue;
                    var size = Regex.Match(line, @"(\d{2,5})x(\d{2,5})");
                    if (!size.Success)
                        continue;
                    var fps = Regex.Match(line, @"([\d.]+)\s*fps");
                    return new VideoInfo
                    {
                        Width = int.Parse(size.Groups[1].Value),
                        Height = int.Parse(size.Groups[2].Value),
                        Fps = fps.Success ? double.Parse(fps.Groups[1].Value, CultureInfo.InvariantCulture) : 0,
                    };
                }
            }
            return null;
        }

        /// <summary>
        /// Transcodes a video to a lighter H.264 file. Returns the output size in bytes.
        ///
        /// Never upscales: a 720p source stays 720p, because stretching it to the configured
        /// 1080p would only add pixels without detail and inflate the file. The target is a
        /// ceiling, not a fixed size. Frame rate is capped the same way, so a 24fps source is
        /// not resampled up to 30fps.
        /// </summary>
        public static async Task<TranscodeResult> TranscodeAsync(string ffmpegPath, string input, string output,
            int width, int height, int fps, int quality, CancellationToken token)
        {
            var source = await ProbeAsync(ffmpegPath, input, token);

            int outWidth = width, outHeight = height;
            if (source != null && source.Width > 0 && source.Height > 0)
            {
                // Fit inside the requested box without exceeding either axis, preserving aspect.
                var factor = Math.Min(1.0, Math.Min((double)width / source.Width, (double)height / source.Height));
                outWidth = MakeEven((int)Math.Round(source.Width * factor));
                outHeight = MakeEven((int)Math.Round(source.Height * factor));
            }

            var filters = new List<string>();
            if (source == null || outWidth != source.Width || outHeight != source.Height)
                filters.Add("scale=" + outWidth + ":" + outHeight + ":flags=lanczos");

            var rateArg = string.Empty;
            if (source == null || source.Fps <= 0 || source.Fps > fps)
                rateArg = "-r " + fps + " ";

            // Keep the audio track: Wallpaper Engine videos carry sound, and dropping it made every
            // transcoded wallpaper silent. "-map 0:a?" is optional so silent sources still transcode.
            var args = string.Format(
                "-hide_banner -nostdin -y -i \"{0}\" {1}-map 0:v:0 -map 0:a? -c:v libx264 -preset medium " +
                "-crf {2} -pix_fmt yuv420p -c:a aac -b:a 128k -movflags +faststart \"{3}\"",
                input,
                (filters.Count > 0 ? "-vf \"" + string.Join(",", filters) + "\" " : string.Empty) + rateArg,
                quality,
                output);

            var info = new System.Diagnostics.ProcessStartInfo
            {
                FileName = ffmpegPath,
                Arguments = args,
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardError = true,
                RedirectStandardOutput = true,
            };

            using (var process = new System.Diagnostics.Process { StartInfo = info })
            {
                process.Start();
                var errorTask = process.StandardError.ReadToEndAsync();
                process.StandardOutput.ReadToEnd();
                while (!process.WaitForExit(250))
                {
                    if (token.IsCancellationRequested)
                    {
                        try { process.Kill(); } catch { }
                        token.ThrowIfCancellationRequested();
                    }
                }
                var error = await errorTask;
                if (process.ExitCode != 0)
                    throw new InvalidOperationException("ffmpeg failed (" + process.ExitCode + "): " +
                        (error.Length > 600 ? error.Substring(error.Length - 600) : error));
                if (!File.Exists(output))
                    throw new InvalidOperationException("ffmpeg produced no output.");
                return new TranscodeResult
                {
                    Bytes = new FileInfo(output).Length,
                    Width = outWidth,
                    Height = outHeight,
                };
            }
        }

        /// <summary>
        /// True when the source actually exceeds the target box or frame rate, i.e. when
        /// re-encoding buys something. A source that already fits is left untouched:
        /// re-encoding it at the same resolution would only lose detail (crf is lossy) while
        /// saving little, which is exactly the pointless quality drain to avoid.
        /// </summary>
        public static bool NeedsTranscode(VideoInfo source, int width, int height, int fps)
        {
            if (source == null || source.Width <= 0 || source.Height <= 0)
                return true; // unknown source: assume it needs the configured treatment
            if (source.Width > width || source.Height > height)
                return true;
            if (source.Fps > 0 && source.Fps > fps)
                return true;
            return false;
        }

        /// <summary>
        /// h264 with yuv420p requires even dimensions.
        /// </summary>
        private static int MakeEven(int value)
        {
            if (value <= 2)
                return 2;
            return value % 2 == 0 ? value : value - 1;
        }
    }
}