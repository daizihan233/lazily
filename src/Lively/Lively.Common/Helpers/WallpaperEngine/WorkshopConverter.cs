using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Lively.Common.Helpers.Files;
using Lively.Models;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;

namespace Lively.Common.Helpers.WallpaperEngine
{
    /// <summary>
    /// Turns a Wallpaper Engine workshop item into a Lively wallpaper folder.
    /// Source files are only ever read; everything written goes under the output folder.
    /// </summary>
    public static class WorkshopConverter
    {
        public const string RendererFileName = "webwallgl.global.min.js";
        public const string SidecarFileName = "we2lively.json";

        public sealed class Options
        {
            /// <summary>Copy and repack scene.pkg with transcoded videos instead of linking the original.</summary>
            public bool Transcode;
            public string FfmpegPath;
            /// <summary>Target width/height; defaults follow the preserve-aspect source scale.</summary>
            public int Width = 2560;
            public int Height = 1440;
            public int Fps = 30;
            public int Quality = 28;
            /// <summary>WebGL render scale; below 1 trades sharpness for a large synthetic-fill win.</summary>
            public double RenderDpr = 1;
            public bool AutoQuality = true;
            public string RendererPath;
            public Action<string> Log;
            /// <summary>Send the repack to a self-hosted worker instead of running ffmpeg here.</summary>
            public string CloudEndpoint;
            public string CloudToken;
            /// <summary>
            /// No local workshop folder: the worker's bundle is the only source. Set when the
            /// cloud path is configured and the item was never downloaded to this machine.
            /// </summary>
            public bool CloudOnly;
        }

        public sealed class Result
        {
            public bool Ok;
            public string Folder;
            public string Reason;
            public long OutputBytes;
        }

        public static string GetRendererPath()
        {
            var candidates = new[]
            {
                Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "Assets", "we2lively", RendererFileName),
                Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "plugins", "we2lively", RendererFileName),
            };
            foreach (var candidate in candidates)
                if (File.Exists(candidate))
                    return candidate;
            return null;
        }

        public static async Task<Result> ConvertAsync(SteamLibrary.WorkshopItem item, string outputRoot,
            Options options, CancellationToken token)
        {
            options = options ?? new Options();
            var log = options.Log ?? (_ => { });
            if (item == null)
                return new Result { Ok = false, Reason = "No workshop item." };

            // Cloud-only import: the machine never ran steamcmd. The worker's bundle carries the
            // encoded artifact plus project.json and the preview, which is everything this folder
            // needs. Staging happens before anything reads item.Directory.
            var stagedFromCloud = false;
            if (options.CloudOnly &&
                !string.IsNullOrWhiteSpace(options.CloudEndpoint) && !string.IsNullOrWhiteSpace(options.CloudToken))
            {
                log("Preparing this wallpaper in the cloud (no local download)...");
                var staged = await CloudTranscode.FetchBundleAsync(options.CloudEndpoint, options.CloudToken,
                    item.Id, options.Width, options.Height, options.Fps, options.Quality, log, token);
                // Report what actually went wrong. Collapsing every cause into "the worker produced
                // nothing" is why a wrong token, a dead worker and a bad bundle were all the same
                // message with the same useless advice.
                if (!staged.Ok)
                {
                    log("Cloud import failed: " + staged.Error);
                    return new Result
                    {
                        Ok = false,
                        Reason = "Cloud transcode failed: " + staged.Error +
                                 ". Download the item locally first to import it without the cloud worker.",
                    };
                }

                var stagedItem = SteamLibrary.ReadProject(staged.Folder, item.Id);
                if (stagedItem == null)
                {
                    var projectPath = Path.Combine(staged.Folder, "project.json");
                    try { Directory.Delete(staged.Folder, true); } catch { }
                    return new Result
                    {
                        Ok = false,
                        Reason = "The cloud worker delivered a bundle without a readable project.json (" +
                                 projectPath + "). Download the item locally first to import it without " +
                                 "the cloud worker.",
                    };
                }
                item = stagedItem;
                stagedFromCloud = true;
            }
            if (item.Kind == "unknown")
                return new Result { Ok = false, Reason = "Unsupported project type: " + item.ProjectType };

            try
            {
                return await ConvertStagedAsync(item, outputRoot, options, log, token, stagedFromCloud);
            }
            finally
            {
                // The staged bundle is a temp folder: every needed file was copied into the
                // wallpaper folder, so leaving it behind would just leak disk space.
                if (stagedFromCloud && !string.IsNullOrEmpty(item.Directory))
                {
                    try { Directory.Delete(item.Directory, true); } catch { }
                }
            }
        }

        private static async Task<Result> ConvertStagedAsync(SteamLibrary.WorkshopItem item, string outputRoot,
            Options options, Action<string> log, CancellationToken token, bool stagedFromCloud)
        {
            log = log ?? (_ => { });
            var folderName = Sanitize(item.Title + " [" + item.Id + "]");
            var folder = Path.Combine(outputRoot, folderName);
            Directory.CreateDirectory(folder);

            var previewName = CopyPreview(item, folder);
            var info = new LivelyInfoModel
            {
                Title = item.Title,
                Thumbnail = previewName,
                Preview = previewName,
                Desc = "Wallpaper Engine workshop item " + item.Id + " (imported by Lively).\nSource: " + item.Directory,
                Author = "Steam Workshop / " + item.Id,
                License = string.Empty,
                Contact = string.Empty,
                IsAbsolutePath = false,
                // Deliberately null: a non-empty Id marks the item as a subscribed gallery
                // wallpaper in the library UI and unsubscribing would call the gallery API.
                Id = null,
                Tags = item.Tags ?? new List<string>(),
                Version = 1,
            };

            if (item.Kind == "video")
            {
                info.Type = Lively.Models.Enums.WallpaperType.video;
                var sourceVideo = Path.Combine(item.Directory, item.ProjectFile);
                var transcoded = false;
                // Local ffmpeg is optional when a cloud worker is configured: the whole point of
                // the cloud path is machines that cannot encode in reasonable time themselves.
                var canTranscode = !string.IsNullOrEmpty(options.FfmpegPath)
                    || (!string.IsNullOrWhiteSpace(options.CloudEndpoint) && !string.IsNullOrWhiteSpace(options.CloudToken));
                // A staged bundle is already encoded: running the worker again would re-encode
                // the same file for no reason.
                if (options.Transcode && canTranscode && !stagedFromCloud && File.Exists(sourceVideo))
                {
                    transcoded = await TryTranscodeVideoAsync(item, folder, sourceVideo, options, log, token);
                }
                if (transcoded)
                {
                    info.FileName = "src/" + Path.GetFileNameWithoutExtension(item.ProjectFile) + ".mp4";
                }
                else
                {
                    // Copy instead of linking. A junction into the steamcmd folder on another
                    // volume is what broke these wallpapers: the media player refused the file
                    // ("Invalid argument") and any directory walk over it failed with Win32 448
                    // (untrusted mount point). A real copy also survives Steam pruning the
                    // workshop cache, which the link did not.
                    var dataDir = Path.Combine(folder, "src");
                    CopyWorkshopFiles(item.Directory, dataDir);
                    info.FileName = "src/" + item.ProjectFile.Replace('\\', '/');
                    if (!File.Exists(Path.Combine(folder, info.FileName.Replace('/', Path.DirectorySeparatorChar))))
                        throw new InvalidOperationException("Video file missing after import: " + item.ProjectFile);
                }
            }
            else if (item.Kind == "web")
            {
                // Web projects are rendered by WebView2, whose host mapping does not follow
                // junctions: copy just the entry page and let the player serve the rest.
                var entry = Path.Combine(item.Directory, item.ProjectFile);
                if (!File.Exists(entry))
                    return new Result { Ok = false, Reason = "Entry page not found: " + entry };
                File.Copy(entry, Path.Combine(folder, "index.html"), true);
                info.Type = Lively.Models.Enums.WallpaperType.web;
                info.FileName = "index.html";
                WriteSidecar(folder, item, item.Directory, options);
                // Web projects read properties through the injected wallpaperPropertyListener,
                // but the panel still needs the control definitions to build itself.
                WorkshopProperties.TryWrite(Path.Combine(item.Directory, "project.json"), folder);
            }
            else
            {
                var renderer = options.RendererPath ?? GetRendererPath();
                if (string.IsNullOrEmpty(renderer) || !File.Exists(renderer))
                    return new Result { Ok = false, Reason = "Renderer library not found: " + RendererFileName };

                // Assets are served by the player from a source directory rather than linked:
                // WebView2 host mappings do not traverse junctions.
                string sourceDir;
                if (options.Transcode)
                {
                    var dataDir = Path.Combine(folder, "src");
                    if (stagedFromCloud)
                    {
                        // The bundle already holds the rebuilt scene.pkg; the temp folder it was
                        // unpacked into is deleted, so the assets have to be copied for real.
                        CopyWorkshopFiles(item.Directory, dataDir);
                    }
                    else
                    {
                        await BuildTranscodedSceneAsync(item, dataDir, options, log, token);
                    }
                    sourceDir = dataDir;
                }
                else
                {
                    sourceDir = item.Directory;
                }

                File.WriteAllText(Path.Combine(folder, "index.html"),
                    BuildScenePage(item.Title, Path.Combine(item.Directory, "project.json")), Encoding.UTF8);
                File.Copy(renderer, Path.Combine(folder, RendererFileName), true);
                WriteSidecar(folder, item, sourceDir, options);
                // Expose the workshop item's own user properties through the Lively customise panel.
                WorkshopProperties.TryWrite(Path.Combine(item.Directory, "project.json"), folder);
                info.Type = Lively.Models.Enums.WallpaperType.web;
                info.FileName = "index.html";
            }

            var infoPath = Path.Combine(folder, "LivelyInfo.json");
            File.WriteAllText(infoPath, JsonConvert.SerializeObject(info, Formatting.Indented), Encoding.UTF8);

            return new Result
            {
                Ok = true,
                Folder = folder,
                OutputBytes = GetDirectorySize(folder),
            };
        }

        private static async Task BuildTranscodedSceneAsync(SteamLibrary.WorkshopItem item, string dataDir,
            Options options, Action<string> log, CancellationToken token)
        {
            var sourcePkg = Path.Combine(item.Directory, "scene.pkg");
            if (!File.Exists(sourcePkg))
            {
                // Nothing to transcode: copy the assets so the wallpaper still works without
                // a cross-volume link (see CopyWorkshopFiles for why linking is avoided).
                CopyWorkshopFiles(item.Directory, dataDir);
                log("scene.pkg not found, linked the source folder instead.");
                return;
            }
            // ffmpeg is only needed for the local path below; requiring it up front would make
            // a cloud-only machine throw before the worker was ever asked.
            var ffmpeg = options.FfmpegPath ?? FfmpegUtil.FindFfmpeg();

            // Never reuse a junction here: a previous non-transcoded import may have left one,
            // and writing through it would corrupt the original Steam workshop files.
            EnsureRealDirectory(dataDir);

            // Cloud first for scenes too: the worker rebuilds scene.pkg itself, because a scene
            // loads a package of assets and a bare mp4 is useless to it.
            if (!string.IsNullOrWhiteSpace(options.CloudEndpoint) && !string.IsNullOrWhiteSpace(options.CloudToken))
            {
                log("Rebuilding scene.pkg in the cloud...");
                var cloudPkg = await CloudTranscode.TryTranscodeAsync(options.CloudEndpoint, options.CloudToken,
                    item.Id, options.Width, options.Height, options.Fps, options.Quality, "scene.pkg", log, token);
                if (cloudPkg.Ok && cloudPkg.Bytes != null && cloudPkg.Bytes.Length > 0)
                {
                    // Companion files (preview, fonts) still come from the workshop folder; only
                    // the package itself is replaced.
                    foreach (var file in Directory.GetFiles(item.Directory))
                    {
                        var name = Path.GetFileName(file);
                        if (string.Equals(name, "scene.pkg", StringComparison.OrdinalIgnoreCase))
                            continue;
                        if (new FileInfo(file).Length > 8L * 1024 * 1024)
                            continue;
                        File.Copy(file, Path.Combine(dataDir, name), true);
                    }
                    File.WriteAllBytes(Path.Combine(dataDir, "scene.pkg"), cloudPkg.Bytes);
                    log("scene.pkg rebuilt in the cloud: " + SteamLibrary.FormatSize(cloudPkg.Bytes.LongLength));
                    return;
                }
                log("Cloud scene rebuild unavailable (" + cloudPkg.Error + "); rebuilding locally instead.");
            }

            if (string.IsNullOrEmpty(ffmpeg))
                throw new InvalidOperationException("ffmpeg not found. Place " + FfmpegUtil.ExecutableName +
                    " in the application's plugins/ffmpeg folder.");

            // Copy the small companion files; the package is rebuilt separately.
            foreach (var file in Directory.GetFiles(item.Directory))
            {
                var name = Path.GetFileName(file);
                if (string.Equals(name, "scene.pkg", StringComparison.OrdinalIgnoreCase))
                    continue;
                var size = new FileInfo(file).Length;
                if (size > 8L * 1024 * 1024)
                    continue;
                File.Copy(file, Path.Combine(dataDir, name), true);
            }

            var archive = PkgArchive.Read(sourcePkg);
            var entries = new List<PkgArchive.PkgEntry>(archive.Entries.Count);
            var transcoded = 0;
            var skipped = 0;
            foreach (var entry in archive.Entries)
            {
                token.ThrowIfCancellationRequested();
                if (entry.Name.EndsWith(".tex", StringComparison.OrdinalIgnoreCase) && TexVideo.IsVideoTex(entry.Data))
                {
                    var video = TexVideo.ExtractVideo(entry.Data);
                    var tempIn = Path.Combine(Path.GetTempPath(), "lively_we_in_" + Guid.NewGuid().ToString("N") + ".mp4");
                    var tempOut = Path.Combine(Path.GetTempPath(), "lively_we_out_" + Guid.NewGuid().ToString("N") + ".mp4");
                    try
                    {
                        File.WriteAllBytes(tempIn, video);
                        // Leave clips that already fit the target alone: re-encoding them would
                        // spend time and detail to produce the same resolution.
                        var probe = await FfmpegUtil.ProbeAsync(ffmpeg, tempIn, token);
                        if (!FfmpegUtil.NeedsTranscode(probe, options.Width, options.Height, options.Fps))
                        {
                            entries.Add(entry);
                            skipped++;
                            continue;
                        }
                        var result = await FfmpegUtil.TranscodeAsync(ffmpeg, tempIn, tempOut,
                            options.Width, options.Height, options.Fps, options.Quality, token);
                        var newVideo = File.ReadAllBytes(tempOut);
                        // The tex header must describe the video that is actually inside it, which
                        // is no longer necessarily the configured size now that small sources are
                        // left at their own resolution instead of being upscaled.
                        entries.Add(new PkgArchive.PkgEntry
                        {
                            Name = entry.Name,
                            Data = TexVideo.Rebuild(entry.Data, newVideo, result.Width, result.Height),
                        });
                        transcoded++;
                        log(entry.Name + ": " + SteamLibrary.FormatSize(video.Length) + " -> " +
                            SteamLibrary.FormatSize(newVideo.Length) + " (" + result.Width + "x" + result.Height + ")");
                    }
                    finally
                    {
                        TryDelete(tempIn);
                        TryDelete(tempOut);
                    }
                }
                else
                {
                    entries.Add(entry);
                }
            }

            PkgArchive.Write(Path.Combine(dataDir, "scene.pkg"), archive.Version, entries);
            log("scene.pkg rebuilt: " + transcoded + " video(s) transcoded, " + skipped +
                " left as-is (already within target resolution).");
        }

        /// <summary>
        /// Copies a workshop item's folder into the wallpaper directory. Used where a junction
        /// would be the compact choice but cannot be used: import folders live under %LOCALAPPDATA%
        /// while steamcmd usually sits on another volume, and Windows refuses directory walks
        /// through such a link (ERROR_UNTRUSTED_MOUNT_POINT) — the media player trips over the
        /// same guard.
        /// </summary>
        private static void CopyWorkshopFiles(string sourceDir, string destinationDir)
        {
            EnsureRealDirectory(destinationDir);
            foreach (var file in Directory.GetFiles(sourceDir))
            {
                var target = Path.Combine(destinationDir, Path.GetFileName(file));
                File.Copy(file, target, true);
            }
            foreach (var dir in Directory.GetDirectories(sourceDir))
            {
                // Workshop assets do not normally nest, and following an inner link here would
                // reintroduce the same untrusted-mount-point failure one level down.
                if ((File.GetAttributes(dir) & FileAttributes.ReparsePoint) != 0)
                    continue;
                CopyWorkshopFiles(dir, Path.Combine(destinationDir, Path.GetFileName(dir)));
            }
        }

        private static void TryDelete(string path)
        {
            try { if (File.Exists(path)) File.Delete(path); } catch { }
        }

        private static string CopyPreview(SteamLibrary.WorkshopItem item, string folder)
        {
            if (string.IsNullOrEmpty(item.PreviewFile) || !File.Exists(item.PreviewFile))
                return null;
            var name = "preview" + Path.GetExtension(item.PreviewFile).ToLowerInvariant();
            File.Copy(item.PreviewFile, Path.Combine(folder, name), true);
            return name;
        }

        /// <summary>
        /// Creates an NTFS directory junction so multi-hundred-megabyte workshop folders
        /// are not duplicated. Junction creation does not require elevation.
        /// </summary>
        /// <summary>
        /// Creates a real directory, replacing a junction left by a previous non-transcoded import.
        /// Writing through that junction would overwrite the original files inside the Steam
        /// workshop folder, which is exactly what must never happen.
        /// </summary>
        private static void EnsureRealDirectory(string path)
        {
            if (Directory.Exists(path))
            {
                var attributes = File.GetAttributes(path);
                if ((attributes & FileAttributes.ReparsePoint) != 0)
                    Directory.Delete(path, false); // removes the link only, never the target
            }
            Directory.CreateDirectory(path);
        }

        /// <summary>
        /// Re-encodes a video wallpaper into the wallpaper folder. Returns false when ffmpeg fails so
        /// the caller can fall back to linking the original file instead of losing the import.
        /// </summary>
        private static async Task<bool> TryTranscodeVideoAsync(SteamLibrary.WorkshopItem item, string folder,
            string sourceVideo, Options options, Action<string> log, CancellationToken token)
        {
            var dataDir = Path.Combine(folder, "src");
            var output = Path.Combine(dataDir, Path.GetFileNameWithoutExtension(item.ProjectFile) + ".mp4");
            try
            {
                var source = new FileInfo(sourceVideo);
                var before = source.Length;
                var mtimeBefore = source.LastWriteTimeUtc;

                // A file that already fits the target is not worth re-encoding: crf is lossy, so
                // the result would be visibly worse at the same resolution for little gain.
                // Return false so the caller links the original instead.
                // ponytail: the skip check needs a local probe, so a machine with only cloud
                // transcoding configured re-encodes even an already-small source. Upgrade path:
                // have the worker report source dimensions and skip there.
                if (!string.IsNullOrEmpty(options.FfmpegPath))
                {
                    var probe = await FfmpegUtil.ProbeAsync(options.FfmpegPath, sourceVideo, token);
                    if (!FfmpegUtil.NeedsTranscode(probe, options.Width, options.Height, options.Fps))
                    {
                        log("Skipped transcode: " + Path.GetFileName(sourceVideo) + " is already " +
                            probe.Width + "x" + probe.Height + "@" + probe.Fps + "fps (within " +
                            options.Width + "x" + options.Height + "@" + options.Fps + "fps).");
                        return false;
                    }
                }

                EnsureRealDirectory(dataDir);

                // Cloud first when configured: a weak machine may take minutes per 100s of 1440p60,
                // and the worker returns the same file the local encoder would have produced.
                // Any remote failure falls through to ffmpeg, so this is never a hard dependency.
                if (!string.IsNullOrWhiteSpace(options.CloudEndpoint) && !string.IsNullOrWhiteSpace(options.CloudToken))
                {
                    // The worker pulls the item itself with steamcmd: sending the local path (or
                    // the file) would make this machine upload exactly the bytes it is trying to
                    // avoid processing.
                    log("Transcoding " + Path.GetFileName(sourceVideo) + " (" + SteamLibrary.FormatSize(before) + ") in the cloud...");
                    var cloud = await CloudTranscode.TryTranscodeAsync(options.CloudEndpoint, options.CloudToken,
                        item.Id, options.Width, options.Height, options.Fps, options.Quality, "video.mp4", log, token);
                    if (cloud.Ok && cloud.Bytes != null && cloud.Bytes.Length > 0)
                    {
                        File.WriteAllBytes(output, cloud.Bytes);
                        log("Cloud transcode finished: " + SteamLibrary.FormatSize(before) + " -> " +
                            SteamLibrary.FormatSize(cloud.Bytes.LongLength));
                        return true;
                    }
                    log("Cloud transcode failed: " + cloud.Error + ".");
                }

                // No local encoder to fall back to: the cloud attempt above already failed, so
                // return false and let the caller link the original file.
                if (string.IsNullOrEmpty(options.FfmpegPath))
                {
                    log("Cloud transcode failed and no local ffmpeg is available; linking the original video.");
                    return false;
                }

                log("Transcoding " + Path.GetFileName(sourceVideo) + " (" + SteamLibrary.FormatSize(before) + ")...");
                var result = await FfmpegUtil.TranscodeAsync(options.FfmpegPath, sourceVideo, output,
                    options.Width, options.Height, options.Fps, options.Quality, token);
                var after = result.Bytes;
                // Cheap insurance: the workshop source must never be touched. If it changed, the
                // output path resolved somewhere it should not have and the caller has to know.
                var sourceAfter = new FileInfo(sourceVideo);
                if (sourceAfter.Length != before || sourceAfter.LastWriteTimeUtc != mtimeBefore)
                {
                    log("WARNING: the source video changed during transcoding (" + before + " -> " +
                        sourceAfter.Length + "). Aborting this transcode.");
                    try { if (File.Exists(output)) File.Delete(output); } catch { }
                    return false;
                }
                log("Transcoded to " + result.Width + "x" + result.Height + "@" + options.Fps +
                    "fps: " + SteamLibrary.FormatSize(before) + " -> " + SteamLibrary.FormatSize(after));
                return true;
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch (Exception e)
            {
                // Keep the import working: a failed transcode is not a failed wallpaper.
                log("Transcode failed, linking the original video instead: " + e.Message);
                try { if (File.Exists(output)) File.Delete(output); } catch { }
                return false;
            }
        }

        public static bool LinkDirectory(string linkPath, string targetPath)
        {
            if (Directory.Exists(linkPath))
            {
                // A junction left by an earlier pass may point at a different workshop folder.
                // Leave real directories alone (a previous transcode output); rewrite only links.
                var attributes = File.GetAttributes(linkPath);
                if ((attributes & FileAttributes.ReparsePoint) != 0)
                    Directory.Delete(linkPath, false);
                else
                    return true;
            }
            Directory.CreateDirectory(Path.GetDirectoryName(linkPath));
            try
            {
                var startInfo = new System.Diagnostics.ProcessStartInfo
                {
                    FileName = "cmd.exe",
                    Arguments = "/c mklink /J \"" + linkPath + "\" \"" + targetPath + "\"",
                    UseShellExecute = false,
                    CreateNoWindow = true,
                    RedirectStandardOutput = true,
                    RedirectStandardError = true,
                };
                using (var process = System.Diagnostics.Process.Start(startInfo))
                {
                    process.WaitForExit(30000);
                }
                return Directory.Exists(linkPath);
            }
            catch
            {
                return false;
            }
        }

        /// <summary>
        /// Render scale recorded for an imported wallpaper, or null when the folder is not a WE
        /// import. The scene page reads it itself; the web player needs it up front to size its
        /// rasterization surface, since a third party index.html never looks at the sidecar.
        /// </summary>
        /// <summary>
        /// True when the page sits next to a we2lively.json, i.e. it is a converted workshop
        /// project rather than a plain web wallpaper. Used to decide whether the audio loopback
        /// capture is worth starting: only scenes consume the spectrum.
        /// </summary>
        public static bool IsWorkshopProject(string pagePath)
        {
            try
            {
                var folder = Path.GetDirectoryName(pagePath ?? string.Empty);
                return !string.IsNullOrEmpty(folder) &&
                    File.Exists(Path.Combine(folder, SidecarFileName));
            }
            catch
            {
                return false;
            }
        }

        public static double? TryGetRenderScale(string wallpaperFolder)
        {
            try
            {
                var sidecar = Path.Combine(wallpaperFolder ?? string.Empty, SidecarFileName);
                if (!File.Exists(sidecar))
                    return null;
                var value = (double?)JObject.Parse(File.ReadAllText(sidecar))["renderDpr"];
                if (value == null || value <= 0 || value > 1)
                    return null;
                return value;
            }
            catch
            {
                return null;
            }
        }

        /// <summary>
        /// Rewrites only the render tuning of an already imported wallpaper. The sidecar is read by
        /// the page at load time, so this is what makes the render-scale control apply to existing
        /// imports instead of only to new ones. Returns false when the folder is not a WE import.
        /// </summary>
        public static bool TryUpdateRenderScale(string wallpaperFolder, double renderDpr)
        {
            try
            {
                var sidecar = Path.Combine(wallpaperFolder, SidecarFileName);
                if (!File.Exists(sidecar))
                    return false;
                var json = JObject.Parse(File.ReadAllText(sidecar));
                // netstandard2.0 has no Math.Clamp.
                json["renderDpr"] = renderDpr < 0.25 ? 0.25 : (renderDpr > 1 ? 1 : renderDpr);
                File.WriteAllText(sidecar, json.ToString(Formatting.Indented), Encoding.UTF8);
                return true;
            }
            catch
            {
                return false;
            }
        }

        /// <summary>
        /// Records which folder the player must serve assets from. The scene page and the player
        /// both read it, so the path never has to be guessed at runtime.
        /// </summary>
        private static void WriteSidecar(string folder, SteamLibrary.WorkshopItem item,
            string sourceDir, Options options)
        {
            File.WriteAllText(Path.Combine(folder, SidecarFileName), JsonConvert.SerializeObject(new
            {
                steamId = item.Id,
                sourceDir = sourceDir,
                fps = options.Fps,
                renderDpr = options.RenderDpr,
                autoQuality = options.AutoQuality,
            }, Formatting.Indented), Encoding.UTF8);
        }

        private static string BuildScenePage(string title, string projectJsonPath)
        {
            var safeTitle = title.Replace("<", string.Empty).Replace(">", string.Empty)
                .Replace("&", string.Empty).Replace("\"", string.Empty);
            // Lively controls send a dropdown index and "#RRGGBB"; the scene expects the combo
            // string and "r g b" floats. Without this the shim parses "#FFFFFF" as NaN and draws
            // black, which is exactly how the scene text lost its colour.
            WorkshopProperties.BuildTypeMaps(projectJsonPath, out var typesJson, out var combosJson);
            return "<!doctype html>\n<html><head><meta charset=\"utf-8\">\n<title>" + safeTitle + "</title>\n" +
                "<style>html,body{margin:0;height:100%;overflow:hidden;background:#000}#wp{position:fixed;inset:0}</style>\n" +
                "</head><body><div id=\"wp\"></div>\n" +
                "<script src=\"./" + RendererFileName + "\"></script>\n" +
                "<script>\n" +
                "var pending = [];\n" +
                "var tm = " + typesJson + ", cb = " + combosJson + ";\n" +
                "function toEngineValue(name, value) {\n" +
                "  var t = tm[name] || '';\n" +
                "  if (t === 'combo') {\n" +
                "    var list = cb[name] || [];\n" +
                "    var picked = list[Number(value)];\n" +
                "    return picked !== undefined ? picked : value;\n" +
                "  }\n" +
                "  if (t === 'color') {\n" +
                "    var m = /^#?([0-9a-f]{2})([0-9a-f]{2})([0-9a-f]{2})$/i.exec(String(value));\n" +
                "    if (!m) return value;\n" +
                "    var f = function (h) { return Math.round(parseInt(h, 16) / 255 * 1000) / 1000; };\n" +
                "    return f(m[1]) + ' ' + f(m[2]) + ' ' + f(m[3]);\n" +
                "  }\n" +
                "  return value;\n" +
                "}\n" +
                // The host pushes the system audio spectrum as livelyAudioListener(double[128]):
                // 64 bands left then 64 right. Wallpaper Engine scenes consume it twice - through
                // the registered wallpaperRegisterAudioListener callback and through the shader
                // audio uniforms - so fill both: __wePushAudio for the callback, setAudio for the
                // renderer's band provider (which the uniform upload reads each frame).
                "var weAudio = { left: new Array(64).fill(0), right: new Array(64).fill(0) };\n" +
                "function livelyAudioListener(audioArray) {\n" +
                "  try {\n" +
                "    if (window.__wePushAudio) window.__wePushAudio(audioArray);\n" +
                "    if (!audioArray || audioArray.length < 128) return;\n" +
                "    for (var i = 0; i < 64; i++) {\n" +
                "      weAudio.left[i] = audioArray[i] || 0;\n" +
                "      weAudio.right[i] = audioArray[i + 64] || 0;\n" +
                "    }\n" +
                "  } catch (e) { }\n" +
                "}\n" +
                // SMTC bridge. The player pushes a NowPlayingEventArgs JSON blob through
                // livelyCurrentTrack; scenes read it through their mediaPropertiesChanged /
                // mediaPlaybackChanged / mediaThumbnailChanged script hooks, which the renderer
                // fires by diffing the media source handed to setMedia.
                "var weMediaState = { hasMedia: false, state: 0, title: '', artist: '', album: '',\n" +
                "  albumArtist: '', position: 0, duration: 0, hasThumbnail: false, thumbnail: '',\n" +
                "  primaryColor: { x: 0.18, y: 0.22, z: 0.3 },\n" +
                "  secondaryColor: { x: 0.08, y: 0.1, z: 0.16 },\n" +
                "  tertiaryColor: { x: 0.6, y: 0.66, z: 0.76 },\n" +
                "  textColor: { x: 0.96, y: 0.97, z: 1 },\n" +
                "  highContrastColor: { x: 1, y: 1, z: 1 },\n" +
                "  trackIndex: -1, lyricIndex: -1, lyricLine: '' };\n" +
                "var weMediaSource = {\n" +
                "  get snapshot() { return weMediaState; },\n" +
                "  update: function () { },\n" +
                "  skipNext: function () { }, skipPrevious: function () { },\n" +
                "  play: function () { }, pause: function () { }, playPause: function () { }\n" +
                "};\n" +
                "function livelyCurrentTrack(info) {\n" +
                "  try {\n" +
                "    var hadMedia = weMediaState.hasMedia;\n" +
                "    if (!info) {\n" +
                "      weMediaState.hasMedia = false;\n" +
                "      weMediaState.title = ''; weMediaState.artist = ''; weMediaState.album = '';\n" +
                "      weMediaState.albumArtist = ''; weMediaState.state = 0;\n" +
                "      weMediaState.hasThumbnail = false; weMediaState.thumbnail = '';\n" +
                "      weMediaState.trackIndex = -1;\n" +
                "      return;\n" +
                "    }\n" +
                "    var title = info.Title || info.title || '';\n" +
                "    var artist = info.Artist || info.artist || '';\n" +
                "    if (!title) { weMediaState.hasMedia = false; return; }\n" +
                "    weMediaState.hasMedia = true;\n" +
                "    weMediaState.title = title;\n" +
                "    weMediaState.artist = artist;\n" +
                "    weMediaState.album = info.AlbumTitle || info.album || '';\n" +
                "    weMediaState.albumArtist = info.AlbumArtist || info.albumArtist || artist;\n" +
                "    var art = info.Thumbnail || info.thumbnail || '';\n" +
                "    weMediaState.hasThumbnail = !!art;\n" +
                // The renderer fetches the artwork URL, so hand it a data URL.
                "    weMediaState.thumbnail = art && art.indexOf('data:') !== 0\n" +
                "      ? 'data:image/png;base64,' + art : art;\n" +
                "    var state = Number(info.PlaybackState);\n" +
                "    weMediaState.state = Number.isFinite(state) ? state : 1;\n" +
                "    if (!hadMedia) weMediaState.trackIndex = 0;\n" +
                "  } catch (e) { }\n" +
                "}\n" +
                "function livelyPropertyListener(name, value) {\n" +
                "  var patch = {};\n" +
                "  patch[name] = toEngineValue(name, value);\n" +
                "  if (window.__weScene) { try { window.__weScene.setProperties(patch); } catch (e) { } }\n" +
                "  else { pending.push(patch); }\n" +
                "}\n" +
                "(async function () {\n" +
                "  var opt = { fps: 30, renderDpr: 1, autoQuality: true };\n" +
                "  try {\n" +
                "    var r = await fetch('./" + SidecarFileName + "', { cache: 'no-store' });\n" +
                "    if (r.ok) opt = Object.assign(opt, await r.json());\n" +
                "  } catch (e) { /* defaults */ }\n" +
                "  try {\n" +
                "    var instance = await WebWallGL.mount(document.getElementById('wp'), {\n" +
                "      source: WebWallGL.httpSource('./__src'),\n" +
                "      fps: opt.fps, renderDpr: opt.renderDpr, autoQuality: opt.autoQuality !== false,\n" +
                // The renderer treats volume <= 0 as "muted" and never unmutes on its own:
                // every scene sound layer stayed silent. The host injects window.__livelyVolume
                // before the page loads, so mount with the real level and fall back to full.
                "      volume: (typeof window.__livelyVolume === 'number' ? window.__livelyVolume : 1),\n" +
                // Scenes reference engine fonts that are not inside their own scene.pkg
                // (Segment7, Alcubierre, 8bitOperator...). Asking for "fonts" makes the
                // renderer fetch them from the local Wallpaper Engine install through
                // /api/local-assets, which the player serves.
                "      localAssets: 'fonts'\n" +
                "    });\n" +
                "    // Lively pushes every saved control value once the page has loaded; buffer\n" +
                "    // anything that arrives before the scene is ready instead of dropping it.\n" +
                "    window.__weScene = instance;\n" +
                "    // Hand the renderer a live band source; without it the spectrum uniforms stay flat.\n" +
                "    try { instance.setAudio({ snapshot: function () { return weAudio; } }); } catch (e) { }\n" +
                "    try { instance.setMedia(weMediaSource); } catch (e) { }\n" +
                "    pending.forEach(function (p) { try { instance.setProperties(p); } catch (e) { } });\n" +
                "    pending.length = 0;\n" +
                "    // The shim only listens to the DOM when the host hands it a canvas, which a desktop\n" +
                "    // wallpaper never does. Feed it the cursor ourselves or every cursor-driven effect\n" +
                "    // (mouse trail, cursor wake, parallax) stays frozen at 0,0.\n" +
                "    var push = function (e) {\n" +
                "      try {\n" +
                "        instance.pushPointer(e.clientX / Math.max(1, window.innerWidth),\n" +
                "          e.clientY / Math.max(1, window.innerHeight), e.buttons || 0, 0);\n" +
                "      } catch (err) { }\n" +
                "    };\n" +
                "    window.addEventListener('mousemove', push, { passive: true });\n" +
                "    window.addEventListener('mousedown', push, { passive: true });\n" +
                "    window.addEventListener('mouseup', push, { passive: true });\n" +
                "    window.addEventListener('mouseleave', function () {\n" +
                "      try { instance.pointerLeave(); } catch (err) { }\n" +
                "    }, { passive: true });\n" +
                "  } catch (err) { console.error('[we2lively] mount failed', err); }\n" +
                "})();\n" +
                "</script></body></html>\n";
        }

        private static string Sanitize(string name)
        {
            var invalid = Path.GetInvalidFileNameChars();
            var builder = new StringBuilder(name.Length);
            foreach (var ch in name)
                builder.Append(Array.IndexOf(invalid, ch) >= 0 ? '_' : ch);
            var result = builder.ToString().Trim();
            return result.Length > 80 ? result.Substring(0, 80) : result;
        }

        private static long GetDirectorySize(string folder)
        {
            long total = 0;
            try
            {
                // Junction-aware: an untranscoded import keeps its assets behind a link into
                // steamcmd, and walking into it fails the whole enumeration (Win32 448).
                foreach (var file in FileUtil.GetFilesWithoutLinks(folder))
                {
                    try { total += new FileInfo(file).Length; }
                    catch { }
                }
            }
            catch { }
            return total;
        }
    }
}
