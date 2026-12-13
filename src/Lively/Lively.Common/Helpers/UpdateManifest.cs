using Newtonsoft.Json.Linq;
using System;
using System.Net.Http;
using System.Threading.Tasks;

namespace Lively.Common.Helpers
{
    /// <summary>
    /// Reads the update manifest served from the project's own static host,
    /// used instead of the GitHub releases API when the host is reachable.
    /// Manifest shape: { "version": "2.2.0.0", "file": "lively_setup_x64_full_v2200.exe", "url": "https://...", "notes": "..." }
    /// </summary>
    public static class UpdateManifest
    {
        // ponytail: single hardcoded host; make it configurable if a second channel is ever needed.
        // The workflow uploads to "<prefix>/latest/latest.json"; a base without the trailing
        // segment made every check hit "<prefix>/latest.json" (404) and fall back to the
        // upstream GitHub release, which is always older than a rolling build.
        public const string DefaultBaseUrl = "https://static.getastra.cn/lazily/latest";

        /// <summary>
        /// Prefix of every update request's User-Agent. The manifest host and the installer
        /// download sit behind a WAF that must be able to allow this client specifically, and
        /// the default .NET agent is indistinguishable from every other tool on the network.
        /// Form: "Lazily-Updater/2026.12.13.3".
        /// </summary>
        public const string UserAgentPrefix = "Lazily-Updater";

        /// <summary>
        /// Full agent string, including the running version so a future WAF rule can allow a
        /// particular generation of the client instead of all of them.
        /// </summary>
        public static string UserAgent
        {
            get
            {
                var version = typeof(UpdateManifest).Assembly.GetName().Version;
                return UserAgentPrefix + "/" + (version?.ToString() ?? "0.0.0.0");
            }
        }

        private static readonly HttpClient http = CreateClient();

        private static HttpClient CreateClient()
        {
            // Follow redirects explicitly. The old host answers 308 to the new one, and
            // HttpClient does not chase 308 by default — every check then failed as if the host
            // were unreachable, regardless of whether the WAF allowed the request.
            var client = new HttpClient(new HttpClientHandler
            {
                AllowAutoRedirect = true,
                MaxAutomaticRedirections = 5,
            })
            { Timeout = TimeSpan.FromSeconds(15) };
            client.DefaultRequestHeaders.TryAddWithoutValidation("User-Agent", UserAgent);
            return client;
        }

        public sealed class Entry
        {
            public Uri Url;
            public string FileName;
            public Version Version;
            public string Notes;
        }

        /// <summary>
        /// Fetch and parse the manifest. Null on any network or format failure so the
        /// caller can fall back to another update source instead of reporting a broken update.
        /// </summary>
        public static async Task<Entry> GetLatest(string baseUrl)
        {
            try
            {
                var endpoint = (string.IsNullOrWhiteSpace(baseUrl) ? DefaultBaseUrl : baseUrl).TrimEnd('/') + "/latest.json";
                var json = await http.GetStringAsync(endpoint);
                var root = JObject.Parse(json);

                var versionText = (string)root["version"];
                if (string.IsNullOrWhiteSpace(versionText) ||
                    !Version.TryParse(versionText.Trim().TrimStart('v', 'V'), out var version))
                    return null;

                var link = (string)root["url"];
                if (string.IsNullOrWhiteSpace(link) || !Uri.TryCreate(link, UriKind.Absolute, out var url))
                    return null;

                var file = (string)root["file"];
                return new Entry
                {
                    Url = url,
                    FileName = string.IsNullOrWhiteSpace(file) ? System.IO.Path.GetFileName(url.LocalPath) : file,
                    Version = version,
                    Notes = (string)root["notes"],
                };
            }
            catch
            {
                return null;
            }
        }
    }
}
