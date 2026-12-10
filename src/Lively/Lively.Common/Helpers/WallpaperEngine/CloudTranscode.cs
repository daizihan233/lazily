using System;
using System.IO;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;
using Newtonsoft.Json.Linq;

namespace Lively.Common.Helpers.WallpaperEngine
{
    /// <summary>
    /// Client half of cloud transcoding. It never uploads the workshop source: the worker runs
    /// steamcmd against the item id, encodes, and publishes the result. Uploading hundreds of
    /// megabytes from a weak machine would just trade a CPU bottleneck for an upstream one.
    ///
    /// The endpoint is the resource path itself, so the edge function can answer in one of two
    /// ways without a separate private API:
    ///
    ///   GET  {endpoint}/video.mp4   missing -> 202 {state:"queued", statusUrl}
    ///                               present -> 200 mp4 bytes
    ///   GET  {statusUrl}            {"status":"starting|downloading|transcoding|done|failed"}
    ///
    /// Ceiling: polling is fixed-interval with no backoff, and a worker crash only surfaces as
    /// the status object going stale. Both are acceptable for a single-user deployment; every
    /// failure path returns null so the caller can encode locally instead of failing the import.
    /// </summary>
    public static class CloudTranscode
    {
        private static readonly HttpClient http = new HttpClient { Timeout = TimeSpan.FromMinutes(30) };

        /// <summary>
        /// Returns the encoded bytes, or null when the cloud path is unavailable or fails.
        /// </summary>
        public static async Task<byte[]> TryTranscodeAsync(string endpoint, string token, string itemId,
            int width, int height, int fps, int quality, string artifact, Action<string> log, CancellationToken ct)
        {
            var say = log ?? (_ => { });
            if (string.IsNullOrWhiteSpace(endpoint) || string.IsNullOrWhiteSpace(token))
                return null;
            if (string.IsNullOrWhiteSpace(itemId))
                return null;

            var videoUrl = BuildArtifactUrl(endpoint, itemId, width, height, fps, quality, artifact);
            try
            {
                say("Requesting cloud transcode for workshop item " + itemId + "...");
                var first = await GetAsync(videoUrl, token, ct);
                if (first == null)
                {
                    say("Cloud endpoint unreachable; encoding locally instead.");
                    return null;
                }

                // Already encoded: the edge function streams the finished file.
                if (first.StatusCode == System.Net.HttpStatusCode.OK)
                {
                    say("Cloud worker already had this result; downloading...");
                    return await first.Content.ReadAsByteArrayAsync();
                }

                var statusUrl = ParseStatusUrl(first);
                if (statusUrl == null)
                {
                    say("Cloud endpoint rejected the job (" + (int)first.StatusCode + "); encoding locally instead.");
                    return null;
                }
                first.Dispose();

                say("Waiting for the cloud worker...");
                var deadline = DateTime.UtcNow.AddMinutes(30);
                var lastLine = string.Empty;
                while (DateTime.UtcNow < deadline)
                {
                    ct.ThrowIfCancellationRequested();
                    var state = await ReadStatusAsync(statusUrl, token, ct);
                    if (state != null)
                    {
                        if (state.State == "done")
                            break;
                        if (state.State == "failed")
                        {
                            say("Cloud transcode failed; encoding locally instead.");
                            return null;
                        }
                        // The worker already reports stage, current file and percent; forwarding
                        // it is the only way a user sees what the remote job is doing.
                        var line = state.Describe();
                        if (line != lastLine)
                        {
                            say("Cloud: " + line);
                            lastLine = line;
                        }
                    }
                    // The first poll happens before the worker has written anything; that is not
                    // an error, it just means "still queued".
                    await Task.Delay(3000, ct);
                }

                say("Downloading the transcoded file...");
                using var result = await GetAsync(videoUrl, token, ct);
                if (result == null || result.StatusCode != System.Net.HttpStatusCode.OK)
                {
                    say("Cloud result download failed; encoding locally instead.");
                    return null;
                }
                return await result.Content.ReadAsByteArrayAsync();
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch (Exception e)
            {
                say("Cloud transcode unavailable (" + e.Message + "); encoding locally instead.");
                return null;
            }
        }

        /// <summary>
        /// Downloads and unpacks the worker's bundle into a fresh temp folder, so a machine that
        /// never ran steamcmd still has project.json, the preview and the encoded artifact.
        /// Returns the folder path, or null when the cloud path is unavailable.
        /// </summary>
        public static async Task<string> FetchBundleAsync(string endpoint, string token, string itemId,
            int width, int height, int fps, int quality, Action<string> log, CancellationToken ct)
        {
            var bytes = await TryTranscodeAsync(endpoint, token, itemId, width, height, fps, quality,
                "bundle.zip", log, ct);
            if (bytes == null || bytes.Length == 0)
                return null;
            try
            {
                var dir = Path.Combine(Path.GetTempPath(), "lively_we_cloud_" + Guid.NewGuid().ToString("N"));
                Directory.CreateDirectory(dir);
                using (var archive = System.IO.Compression.ZipFile.OpenRead(ToZipFile(bytes)))
                {
                    foreach (var entry in archive.Entries)
                    {
                        // Flat layout only: the worker writes file names, never nested paths, so
                        // stripping to the base name also stops a hostile entry escaping dir.
                        var name = Path.GetFileName(entry.FullName);
                        if (string.IsNullOrEmpty(name))
                            continue;
                        using (var src = entry.Open())
                        using (var dst = File.Create(Path.Combine(dir, name)))
                            src.CopyTo(dst);
                    }
                }
                return dir;
            }
            catch (Exception e)
            {
                (log ?? (_ => { }))("Cloud bundle could not be unpacked (" + e.Message + "); encoding locally instead.");
                return null;
            }
        }

        private static string ToZipFile(byte[] bytes)
        {
            var path = Path.Combine(Path.GetTempPath(), "lively_we_bundle_" + Guid.NewGuid().ToString("N") + ".zip");
            File.WriteAllBytes(path, bytes);
            return path;
        }

        /// <summary>
        /// {endpoint}/lazily/we/{itemId}/{w}x{h}f{fps}q{quality}/video.mp4 — the params key is
        /// part of the path so a different preset maps to a different cached result.
        /// </summary>
        public static string BuildArtifactUrl(string endpoint, string itemId,
            int width, int height, int fps, int quality, string artifact)
        {
            var root = (endpoint ?? string.Empty).TrimEnd('/');
            var name = string.IsNullOrEmpty(artifact) ? "video.mp4" : artifact;
            return root + "/lazily/we/" + itemId + "/" +
                   width + "x" + height + "f" + fps + "q" + quality + "/" + name;
        }

        private static async Task<System.Net.Http.HttpResponseMessage> GetAsync(string url, string token, CancellationToken ct)
        {
            using var request = new HttpRequestMessage(HttpMethod.Get, url);
            request.Headers.Add("X-Token", token);
            var response = await http.SendAsync(request, ct);
            return response;
        }

        private static string ParseStatusUrl(System.Net.Http.HttpResponseMessage response)
        {
            try
            {
                var body = response.Content.ReadAsStringAsync().GetAwaiter().GetResult();
                return JObject.Parse(body)["statusUrl"]?.ToString();
            }
            catch
            {
                return null;
            }
        }

        /// <summary>
        /// One status.json sample. The worker writes stage + detail + percent + position; keeping
        /// them together lets the caller log a readable line instead of a bare state name.
        /// </summary>
        private sealed class CloudStatus
        {
            public string State;
            public string Detail;
            public string Percent;
            public string Position;

            public string Describe()
            {
                var line = State ?? string.Empty;
                if (!string.IsNullOrEmpty(Detail))
                    line += " " + Detail;
                if (!string.IsNullOrEmpty(Percent))
                    line += " " + Percent + "%";
                if (!string.IsNullOrEmpty(Position))
                    line += " " + Position;
                return line.Trim();
            }
        }

        private static async Task<CloudStatus> ReadStatusAsync(string url, string token, CancellationToken ct)
        {
            try
            {
                using var request = new HttpRequestMessage(HttpMethod.Get, url);
                request.Headers.Add("X-Token", token);
                using var response = await http.SendAsync(request, ct);
                if (!response.IsSuccessStatusCode)
                    return null;
                var body = await response.Content.ReadAsStringAsync();
                var json = JObject.Parse(body);
                return new CloudStatus
                {
                    State = json["status"]?.ToString(),
                    Detail = json["detail"]?.ToString(),
                    Percent = json["percent"]?.ToString(),
                    Position = json["position"]?.ToString(),
                };
            }
            catch
            {
                return null;
            }
        }
    }
}
