using System;
using System.IO;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Threading;
using System.Threading.Tasks;
using Newtonsoft.Json.Linq;

namespace Lively.Common.Helpers.WallpaperEngine
{
    /// <summary>
    /// Offloads a video repack to a self-hosted worker: upload the source, poll the job, download
    /// the encoded result. The protocol is deliberately boring because the server side is a few
    /// dozen lines behind the same token.
    ///
    ///   POST {endpoint}/v1/jobs             raw body = source video, query = width/height/fps/quality
    ///                                       header X-Token -> {"id":"..."}
    ///   GET  {endpoint}/v1/jobs/{id}        -> {"status":"queued|running|done|failed"}
    ///   GET  {endpoint}/v1/jobs/{id}/result -> encoded mp4 bytes
    ///
    /// Ceiling: no resumable upload and no retry; a dropped connection restarts the whole job.
    /// Acceptable for a single-user worker. Every failure path returns null so the caller can
    /// fall back to encoding locally instead of failing the import.
    /// </summary>
    public static class CloudTranscode
    {
        private static readonly HttpClient http = new HttpClient { Timeout = TimeSpan.FromMinutes(10) };

        /// <summary>
        /// Returns the encoded bytes, or null when the worker is unreachable, rejects the job, or
        /// fails it. Never throws for a remote failure: the import must still succeed locally.
        /// </summary>
        public static async Task<byte[]> TryTranscodeAsync(string endpoint, string token, string sourcePath,
            int width, int height, int fps, int quality, Action<string> log, CancellationToken ct)
        {
            var say = log ?? (_ => { });
            if (string.IsNullOrWhiteSpace(endpoint) || string.IsNullOrWhiteSpace(token))
                return null;
            if (!File.Exists(sourcePath))
                return null;

            var baseUrl = endpoint.TrimEnd('/');
            try
            {
                var jobId = await SubmitAsync(baseUrl, token, sourcePath, width, height, fps, quality, say, ct);
                if (jobId == null)
                    return null;

                say("Waiting for the cloud worker...");
                var deadline = DateTime.UtcNow.AddMinutes(30);
                while (DateTime.UtcNow < deadline)
                {
                    ct.ThrowIfCancellationRequested();
                    var status = await GetStatusAsync(baseUrl, token, jobId, ct);
                    if (status == null)
                        return null;
                    if (status == "done")
                        break;
                    if (status == "failed")
                    {
                        say("Cloud transcode failed; encoding locally instead.");
                        return null;
                    }
                    await Task.Delay(3000, ct);
                }

                say("Downloading the transcoded file...");
                using var response = await http.GetAsync(baseUrl + "/v1/jobs/" + jobId + "/result", ct);
                if (!response.IsSuccessStatusCode)
                {
                    say("Cloud result download failed (" + (int)response.StatusCode + "); encoding locally instead.");
                    return null;
                }
                return await response.Content.ReadAsByteArrayAsync();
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

        private static async Task<string> SubmitAsync(string baseUrl, string token, string sourcePath,
            int width, int height, int fps, int quality, Action<string> log, CancellationToken ct)
        {
            log("Uploading " + Path.GetFileName(sourcePath) + " to the cloud worker...");
            using var content = new StreamContent(File.OpenRead(sourcePath));
            content.Headers.ContentType = new MediaTypeHeaderValue("application/octet-stream");
            using var request = new HttpRequestMessage(HttpMethod.Post,
                baseUrl + "/v1/jobs?width=" + width + "&height=" + height + "&fps=" + fps + "&quality=" + quality)
            {
                Content = content,
            };
            request.Headers.Add("X-Token", token);

            using var response = await http.SendAsync(request, ct);
            if (!response.IsSuccessStatusCode)
            {
                log("Cloud worker rejected the job (" + (int)response.StatusCode + "); encoding locally instead.");
                return null;
            }
            var body = await response.Content.ReadAsStringAsync();
            return JObject.Parse(body)["id"]?.ToString();
        }

        private static async Task<string> GetStatusAsync(string baseUrl, string token, string jobId, CancellationToken ct)
        {
            using var request = new HttpRequestMessage(HttpMethod.Get, baseUrl + "/v1/jobs/" + jobId);
            request.Headers.Add("X-Token", token);
            using var response = await http.SendAsync(request, ct);
            if (!response.IsSuccessStatusCode)
                return null;
            var body = await response.Content.ReadAsStringAsync();
            return JObject.Parse(body)["status"]?.ToString();
        }
    }
}
