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

            var artifactUrl = BuildArtifactUrl(endpoint, itemId, width, height, fps, quality, artifact);
            try
            {
                say("Requesting cloud " + artifact + " for workshop item " + itemId + "...");
                HttpResponseMessage first;
                try
                {
                    first = await GetAsync(artifactUrl, token, ct);
                }
                catch (Exception e) when (!(e is OperationCanceledException))
                {
                    return Fail("the cloud endpoint could not be reached (" + e.Message + ")");
                }

                string statusUrl;
                using (first)
                {
                    // Already encoded: the edge function streams the finished file.
                    if (first.StatusCode == HttpStatusCode.OK)
                    {
                        say("Cloud worker already had this result; downloading...");
                        return new CloudResult { Bytes = await first.Content.ReadAsByteArrayAsync() };
                    }

                    var body = await first.Content.ReadAsStringAsync();
                    if (first.StatusCode != HttpStatusCode.Accepted)
                        return Fail(DescribeRejection(first.StatusCode, body));

                    try { statusUrl = JObject.Parse(body)["statusUrl"]?.ToString(); }
                    catch { statusUrl = null; }
                    if (string.IsNullOrWhiteSpace(statusUrl))
                        return Fail("the cloud endpoint accepted the job but returned no status url; " +
                                    "the deployed function does not match this client. Body: " + Snip(body));
                }

                say("Waiting for the cloud worker...");
                var started = DateTime.UtcNow;
                var deadline = started.AddMinutes(30);
                var lastChange = (DateTime?)null;
                var lastLine = string.Empty;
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

                say("Downloading the transcoded file...");
                using var result = await GetAsync(artifactUrl, token, ct);
                if (result.StatusCode != HttpStatusCode.OK)
                    return Fail("the worker reported done but its result could not be downloaded " +
                                "(" + (int)result.StatusCode + ")");
                return new CloudResult { Bytes = await result.Content.ReadAsByteArrayAsync() };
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
                    Error = json["error"]?.ToString(),
                };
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
