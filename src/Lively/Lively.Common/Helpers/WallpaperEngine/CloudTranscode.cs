using System;
using System.IO;
using System.Net;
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
    ///   GET  {statusUrl}            {"status":"starting|downloading|transcoding|done|failed","error":...}
    ///
    /// Every failure is reported as text instead of being swallowed: when all paths returned null,
    /// "wrong token", "worker never started" and "worker died mid-encode" reached the user as the
    /// same sentence and none of them could be acted on.
    ///
    /// Ceiling: polling is fixed-interval with no backoff, and a worker that keeps republishing an
    /// identical status forever still burns the full 30-minute deadline.
    /// </summary>
    public static class CloudTranscode
    {
        private static readonly HttpClient http = new HttpClient { Timeout = TimeSpan.FromMinutes(30) };

        // A container that never launched publishes nothing, so that case is decidable in minutes.
        // A worker that died mid-job leaves its last status object behind, so it is caught by the
        // same object never changing again. Both used to surface only as the 30-minute deadline,
        // which is indistinguishable from "still working".
        private static readonly TimeSpan StartupGrace = TimeSpan.FromMinutes(5);
        private static readonly TimeSpan StatusSilence = TimeSpan.FromMinutes(10);
        private static readonly TimeSpan PollInterval = TimeSpan.FromSeconds(3);

        /// <summary>
        /// Outcome of one cloud call. <see cref="Error"/> is null only when it succeeded, so the
        /// caller never has to guess why a step failed.
        /// </summary>
        public sealed class CloudResult
        {
            /// <summary>Encoded artifact bytes, or the unpacked folder for FetchBundleAsync.</summary>
            public byte[] Bytes;
            public string Folder;
            public string Error;

            public bool Ok => Error == null;
        }

        /// <summary>
        /// Returns the encoded bytes, or the reason the cloud path could not deliver them.
        /// </summary>
        public static Task<CloudResult> TryTranscodeAsync(string endpoint, string token, string itemId,
            int width, int height, int fps, int quality, string artifact, Action<string> log, CancellationToken ct)
        {
            return RunAsync(endpoint, token, itemId, width, height, fps, quality, artifact, log, ct);
        }

        /// <summary>
        /// Downloads and unpacks the worker's bundle into a fresh temp folder, so a machine that
        /// never ran steamcmd still has project.json, the preview and the encoded artifact.
        /// </summary>
        public static async Task<CloudResult> FetchBundleAsync(string endpoint, string token, string itemId,
            int width, int height, int fps, int quality, Action<string> log, CancellationToken ct)
        {
            var result = await RunAsync(endpoint, token, itemId, width, height, fps, quality,
                "bundle.zip", log, ct);
            if (!result.Ok)
                return result;
            if (result.Bytes == null || result.Bytes.Length == 0)
                return Fail("the worker returned an empty bundle");

            string zip = null;
            try
            {
                zip = Path.Combine(Path.GetTempPath(), "lively_we_bundle_" + Guid.NewGuid().ToString("N") + ".zip");
                File.WriteAllBytes(zip, result.Bytes);
                var dir = Path.Combine(Path.GetTempPath(), "lively_we_cloud_" + Guid.NewGuid().ToString("N"));
                Directory.CreateDirectory(dir);
                using (var archive = System.IO.Compression.ZipFile.OpenRead(zip))
                {
                    foreach (var entry in archive.Entries)
                    {
                        // Flat layout only: the worker writes file names, never nested paths, so
                        // stripping to the base name also stops a hostile entry escaping dir.
                        var name = Path.GetFileName(entry.FullName);
                        if (string.IsNullOrEmpty(name))
                            continue;
                        using var src = entry.Open();
                        using var dst = File.Create(Path.Combine(dir, name));
                        src.CopyTo(dst);
                    }
                }
                return new CloudResult { Folder = dir };
            }
            catch (Exception e)
            {
                return Fail("the bundle could not be unpacked (" + e.Message + ")");
            }
            finally
            {
                if (zip != null)
                {
                    try { File.Delete(zip); } catch { }
                }
            }
        }
        /// <summary>
        /// The one job: start (or find) the artifact, wait for the worker, download it.
        /// Every branch that cannot deliver bytes returns a reason instead of null.
        /// </summary>
        private static async Task<CloudResult> RunAsync(string endpoint, string token, string itemId,
            int width, int height, int fps, int quality, string artifact, Action<string> log, CancellationToken ct)
        {
            var say = log ?? (_ => { });
            if (string.IsNullOrWhiteSpace(endpoint) || string.IsNullOrWhiteSpace(token))
                return Fail("cloud transcode is not configured (endpoint or token missing)");
            if (string.IsNullOrWhiteSpace(itemId))
                return Fail("no workshop id to ask the cloud worker for");

            // status.json is the only endpoint this client talks to. It is the worker's own
            // status passed through — this client does not decide whether a result exists; it
            // reads what the worker last wrote. No redirect to follow, no artifact path to probe.
            var statusUrl = BuildStatusUrl(endpoint, itemId, width, height, fps, quality);
            try
            {
                say("Checking the cloud cache for workshop item " + itemId + "...");
                HttpResponseMessage first;
                try
                {
                    first = await GetAsync(statusUrl, token, ct);
                }
                catch (Exception e) when (!(e is OperationCanceledException))
                {
                    return Fail("the cloud endpoint could not be reached (" + e.Message + ")");
                }

                using (first)
                {
                    var body = await first.Content.ReadAsStringAsync();
                    if (first.StatusCode == HttpStatusCode.Unauthorized || first.StatusCode == HttpStatusCode.Forbidden)
                        return Fail(DescribeRejection(first.StatusCode, body));
                    // 404 means the deployment predates this contract; anything else non-2xx is a
                    // real rejection worth naming.
                    if (!first.IsSuccessStatusCode && first.StatusCode != HttpStatusCode.NotFound)
                        return Fail(DescribeRejection(first.StatusCode, body));

                    // The first answer may already be the finished state (cache hit) or a queued
                    // job (started by this request or by another one). Both are handled by the
                    // same loop below, so there is no separate cached path to keep in sync.
                    if (first.IsSuccessStatusCode)
                    {
                        var pending = ParseStatus(body);
                        if (pending != null && pending.ResultUrl != null && pending.State == "done")
                        {
                            say("Cloud worker already had this result; downloading...");
                            return new CloudResult { Bytes = await DownloadAsync(pending.ResultUrl, endpoint, token, say, ct) };
                        }
                    }
                }

                say("Waiting for the cloud worker...");
                var started = DateTime.UtcNow;
                var deadline = started.AddMinutes(30);
                var lastChange = (DateTime?)null;
                var lastLine = string.Empty;
                var resultUrl = (string)null;
                var done = false;
                while (DateTime.UtcNow < deadline)
                {
                    ct.ThrowIfCancellationRequested();
                    var state = await ReadStatusAsync(statusUrl, token, ct);
                    if (state != null)
                    {
                        if (state.State == "failed")
                            return Fail("the worker failed: " +
                                        (string.IsNullOrWhiteSpace(state.Error) ? state.Describe() : state.Error));
                        if (state.State == "done")
                        {
                            if (string.IsNullOrWhiteSpace(state.ResultUrl))
                                return Fail("the worker reported done but named no result; " +
                                            "the deployed function does not match this client");
                            resultUrl = state.ResultUrl;
                            done = true;
                            break;
                        }
                        // The worker already reports stage, current file and percent; forwarding
                        // it is the only way a user sees what the remote job is doing.
                        var line = state.Describe();
                        if (line != lastLine)
                        {
                            say("Cloud: " + line);
                            lastLine = line;
                            lastChange = DateTime.UtcNow;
                        }
                    }

                    var now = DateTime.UtcNow;
                    // Nothing published at all: the container never came up. Waiting the full
                    // deadline for that is what made every misconfiguration look like a slow job.
                    if (lastChange == null && now - started > StartupGrace)
                        return Fail("the worker never started: no status was published within " +
                                    StartupGrace.TotalMinutes + " minutes after the job was accepted. " +
                                    "The endpoint, its OSS credentials and the container image are the things to check.");
                    // Something was published but nothing moves any more: the worker died mid-job
                    // (spot eviction, out of disk, ffmpeg killed, or a scene.pkg it refused).
                    if (lastChange != null && now - lastChange.Value > StatusSilence)
                        return Fail("the worker stopped reporting for " + StatusSilence.TotalMinutes +
                                    " minutes; last state was \"" + lastLine + "\". It almost certainly died mid-job.");

                    await Task.Delay(PollInterval, ct);
                }
                if (!done)
                    return Fail("the cloud job did not finish within 30 minutes; last state was \"" + lastLine + "\"");

                say("Downloading the cloud result...");
                return new CloudResult { Bytes = await DownloadAsync(resultUrl, endpoint, token, say, ct) };
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch (Exception e)
            {
                return Fail("cloud transcode failed unexpectedly (" + e.Message + ")");
            }
        }

        private static CloudResult Fail(string error)
        {
            return new CloudResult { Error = error };
        }

        /// <summary>
        /// Downloads the artifact. The URL belongs to the CDN rather than the job API, so the
        /// token is only attached when the URL is on the endpoint itself — sending it to the CDN
        /// would hand the secret to a host that authenticates to OSS on its own.
        /// </summary>
        private static async Task<byte[]> DownloadAsync(string url, string endpoint, string token,
            Action<string> say, CancellationToken ct)
        {
            var onEndpoint = url.StartsWith(endpoint.TrimEnd('/') + "/", StringComparison.OrdinalIgnoreCase);
            using var response = await GetAsync(url, onEndpoint ? token : null, ct);
            if (response.StatusCode == HttpStatusCode.NotFound)
                throw new IOException("the result is missing at " + url);
            if (response.StatusCode != HttpStatusCode.OK)
                throw new IOException("result download failed (" + (int)response.StatusCode + ")");
            return await ReadWithProgressAsync(response, say, ct);
        }

        /// <summary>Status endpoint for one item/preset pair; the only URL this client needs.</summary>
        public static string BuildStatusUrl(string endpoint, string itemId,
            int width, int height, int fps, int quality)
        {
            return BuildArtifactUrl(endpoint, itemId, width, height, fps, quality, "status.json");
        }

        /// <summary>
        /// Reads a response body while reporting how much has arrived. A finished import
        /// downloads tens of megabytes and the old code awaited the whole thing silently, so the
        /// last thing the user saw was "Downloading..." with no sign of movement — long enough
        /// to look hung on a slow link.
        ///
        /// The progress line is only emitted when the rounded percentage changes, which keeps it
        /// to a handful of updates instead of one per chunk.
        /// </summary>
        private static async Task<byte[]> ReadWithProgressAsync(HttpResponseMessage response, Action<string> say, CancellationToken ct)
        {
            var total = response.Content.Headers.ContentLength;
            using var stream = await response.Content.ReadAsStreamAsync();
            // Unknown length: fall back to a growable buffer and report the running byte count.
            if (total == null || total <= 0)
            {
                using var unbounded = new MemoryStream();
                var buffer = new byte[81920];
                long received = 0;
                var lastReported = -1;
                int read;
                while ((read = await stream.ReadAsync(buffer, 0, buffer.Length, ct)) > 0)
                {
                    unbounded.Write(buffer, 0, read);
                    received += read;
                    var mb = (int)(received / (1024 * 1024));
                    if (mb != lastReported)
                    {
                        lastReported = mb;
                        say("Downloading the cloud result: " + mb + " MB...");
                    }
                }
                return unbounded.ToArray();
            }

            var bytes = new byte[total.Value];
            var offset = 0;
            var chunk = new byte[81920];
            var lastPercent = -1;
            while (offset < bytes.Length)
            {
                ct.ThrowIfCancellationRequested();
                var want = Math.Min(chunk.Length, bytes.Length - offset);
                var got = await stream.ReadAsync(chunk, 0, want, ct);
                if (got <= 0)
                    break; // truncated response: the caller sees a short array and fails loudly
                Buffer.BlockCopy(chunk, 0, bytes, offset, got);
                offset += got;
                var percent = (int)(offset * 100L / bytes.Length);
                if (percent != lastPercent)
                {
                    lastPercent = percent;
                    say("Downloading the cloud result: " + percent + "% (" +
                        SteamLibrary.FormatSize(offset) + " / " + SteamLibrary.FormatSize(bytes.Length) + ")");
                }
            }
            if (offset != bytes.Length)
                throw new IOException("download ended at " + offset + " of " + bytes.Length + " bytes");
            return bytes;
        }

        /// <summary>
        /// Turns the edge function's status code into something actionable. All of these used to
        /// be one sentence, and every one of them needs a different thing fixed.
        /// </summary>
        private static string DescribeRejection(HttpStatusCode code, string body)
        {
            var detail = Snip(body);
            switch ((int)code)
            {
                case 401:
                    return "the cloud endpoint rejected the token (401): the token here does not match " +
                           "the function's LAZILY_TOKEN variable";
                case 404:
                    return "the cloud endpoint rejected the request path (404): check the endpoint URL";
                case 500:
                    return "the cloud function is missing its configuration (500): " + detail;
                case 502:
                    return "the cloud function could not start a worker (502): " + detail;
                default:
                    return "the cloud endpoint refused the job (" + (int)code + "): " + detail;
            }
        }

        private static string Snip(string body)
        {
            var text = (body ?? string.Empty).Replace("\r", " ").Replace("\n", " ").Trim();
            return text.Length <= 200 ? text : text.Substring(0, 200);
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

        private static async Task<HttpResponseMessage> GetAsync(string url, string token, CancellationToken ct)
        {
            using var request = new HttpRequestMessage(HttpMethod.Get, url);
            // Null means "this hop is the CDN, not the edge function": the token authenticates
            // the job API only, and sending it to the CDN would hand the secret to a host that
            // does not need it.
            if (!string.IsNullOrEmpty(token))
                request.Headers.Add("X-Token", token);
            return await http.SendAsync(request, ct);
        }

        /// <summary>
        /// One status.json sample. The worker writes stage + detail + percent + position + error;
        /// keeping them together lets the caller log a readable line instead of a bare state name.
        /// </summary>
        private sealed class CloudStatus
        {
            public string State;
            public string Detail;
            public string Percent;
            public string Position;
            public string Error;
            public string ResultUrl;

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

        private static CloudStatus ParseStatus(string body)
        {
            try
            {
                var json = JObject.Parse(body);
                return new CloudStatus
                {
                    State = json["status"]?.ToString(),
                    Detail = json["detail"]?.ToString(),
                    Percent = json["percent"]?.ToString(),
                    Position = json["position"]?.ToString(),
                    Error = json["error"]?.ToString(),
                    ResultUrl = json["resultUrl"]?.ToString(),
                };
            }
            catch
            {
                return null;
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
                return ParseStatus(await response.Content.ReadAsStringAsync());
            }
            catch
            {
                // A status object that is briefly unreadable is not a failure: the worker may be
                // rewriting it. The silence checks above cover a worker that truly stopped.
                return null;
            }
        }
    }
}
