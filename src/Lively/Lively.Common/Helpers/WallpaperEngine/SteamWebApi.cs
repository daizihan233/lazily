using System;
using System.Collections.Generic;
using System.Linq;
using System.Net.Http;
using System.Text.RegularExpressions;
using System.Threading.Tasks;
using Newtonsoft.Json.Linq;

namespace Lively.Common.Helpers.WallpaperEngine
{
    /// <summary>
    /// Optional online workshop browsing. Steam's public search endpoint requires a personal
    /// Web API key, so this is disabled until the user pastes one in settings.
    ///
    /// Every request goes through <see cref="ProxyBase"/> when one is configured: a machine
    /// behind an unreachable network can then browse the workshop without a proxy client, as
    /// long as it can reach the relay. The relay maps /api/ and /web/ back onto Steam; the
    /// image URLs it returns are rewritten to /img/ for the same reason, otherwise the result
    /// list renders as empty frames.
    /// </summary>
    public static class SteamWebApi
    {
        private static readonly HttpClient http = new HttpClient { Timeout = TimeSpan.FromSeconds(20) };

        public const string SearchEndpoint = "https://api.steampowered.com/IPublishedFileService/QueryFiles/v1/";


        public const string DetailsEndpoint = "https://api.steampowered.com/ISteamRemoteStorage/GetPublishedFileDetails/v1/";

        /// <summary>
        /// Public workshop browse page. Rendering it needs no API key, so title search falls back
        /// to scraping item ids out of the HTML and filling the metadata in through the keyless
        /// details endpoint.
        /// </summary>
        public const string BrowseEndpoint = "https://steamcommunity.com/workshop/browse/";

        /// <summary>
        /// Optional relay root, e.g. https://steam.example.workers.dev. Empty means talk to Steam
        /// directly. Set once per process from the saved settings.
        /// </summary>
        public static string ProxyBase { get; set; } = string.Empty;

        /// <summary>
        /// Image host derived from <see cref="ProxyBase"/>. The relay serves images from a second
        /// hostname so a cached image can never be confused with an API response; when the base
        /// does not follow that shape the images simply ride on the same host through /img/.
        /// </summary>
        private static string ImageBase
        {
            get
            {
                if (!HasProxy)
                    return string.Empty;
                var root = ProxyBase.TrimEnd('/');
                // steam.example.cc -> steam-image.example.cc
                const string prefix = "https://steam.";
                if (root.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
                    return "https://steam-image." + root.Substring(prefix.Length);
                return root;
            }
        }

        private static readonly Regex BrowseItemId = new Regex(
            @"sharedfiles/filedetails/\?id=(\d+)", RegexOptions.IgnoreCase | RegexOptions.Compiled);

        private static bool HasProxy => !string.IsNullOrWhiteSpace(ProxyBase);

        /// <summary>
        /// Maps a direct Steam URL onto the relay. Returns the URL unchanged when no relay is
        /// configured, so the direct path keeps behaving exactly as before.
        /// </summary>
        private static string Via(string url)
        {
            if (!HasProxy || string.IsNullOrEmpty(url))
                return url;
            var root = ProxyBase.TrimEnd('/');

            if (url.StartsWith(SearchEndpoint, StringComparison.Ordinal))
                return root + "/api" + url.Substring("https://api.steampowered.com".Length);
            if (url.StartsWith(DetailsEndpoint, StringComparison.Ordinal))
                return root + "/api" + url.Substring("https://api.steampowered.com".Length);
            if (url.StartsWith(BrowseEndpoint, StringComparison.Ordinal))
                return root + "/web" + url.Substring("https://steamcommunity.com".Length);
            return url;
        }

        /// <summary>
        /// Rewrites an image URL returned by Steam onto the relay's /img/ route. Without this the
        /// search results carry hostnames the target machine cannot reach, and the whole grid
        /// renders empty even though the metadata arrived fine.
        /// </summary>
        private static string ViaImage(string url)
        {
            if (!HasProxy || string.IsNullOrWhiteSpace(url))
                return url;
            if (!Uri.TryCreate(url, UriKind.Absolute, out var uri))
                return url;
            if (uri.Scheme != Uri.UriSchemeHttp && uri.Scheme != Uri.UriSchemeHttps)
                return url;
            // Already pointing at the relay: leave it alone so a doubled prefix cannot appear.
            if (url.StartsWith(ProxyBase.TrimEnd('/') + "/img/", StringComparison.OrdinalIgnoreCase))
                return url;
            // A dedicated image host takes the bare `<host>/<path>`; otherwise the main host
            // needs the /img/ prefix to distinguish it from an API call.
            var imageBase = ImageBase;
            if (imageBase != ProxyBase.TrimEnd('/'))
                return imageBase + "/" + uri.Host + uri.PathAndQuery;
            return imageBase + "/img/" + uri.Host + uri.PathAndQuery;
        }

        /// <summary>
        /// Fills in title, preview and size for known ids. Unlike search this endpoint needs no
        /// API key, so subscriptions that were never downloaded can show real metadata.
        /// Returns the resolved items keyed by id; unknown ids are simply absent.
        /// </summary>
        public static async Task<Dictionary<string, SteamLibrary.WorkshopItem>> GetDetailsAsync(IEnumerable<string> ids)
        {
            var result = new Dictionary<string, SteamLibrary.WorkshopItem>(StringComparer.OrdinalIgnoreCase);
            var unique = new List<string>();
            foreach (var id in ids)
                if (!string.IsNullOrWhiteSpace(id) && !unique.Contains(id))
                    unique.Add(id);
            // The endpoint accepts a batch; keep it small enough to stay under URL/form limits.
            for (var offset = 0; offset < unique.Count; offset += 50)
            {
                var batch = unique.GetRange(offset, Math.Min(50, unique.Count - offset));
                var form = new List<KeyValuePair<string, string>>
                {
                    new KeyValuePair<string, string>("itemcount", batch.Count.ToString()),
                };
                for (var i = 0; i < batch.Count; i++)
                    form.Add(new KeyValuePair<string, string>("publishedfileids[" + i + "]", batch[i]));

                try
                {
                    using (var content = new FormUrlEncodedContent(form))
                    using (var response = await http.PostAsync(Via(DetailsEndpoint), content))
                    {
                        if (!response.IsSuccessStatusCode)
                            continue;
                        var details = JObject.Parse(await response.Content.ReadAsStringAsync())
                            ["response"]?["publishedfiledetails"] as JArray;
                        if (details == null)
                            continue;
                        foreach (var entry in details)
                        {
                            var id = (string)entry["publishedfileid"];
                            if (string.IsNullOrEmpty(id) || (int?)entry["result"] != 1)
                                continue;
                            result[id] = new SteamLibrary.WorkshopItem
                            {
                                Id = id,
                                Title = (string)entry["title"] ?? id,
                                PreviewFile = ViaImage((string)entry["preview_url"]),
                                SizeBytes = (long?)entry["file_size"] ?? 0,
                                // No local copy until it is downloaded.
                                Directory = null,
                            };
                        }
                    }
                }
                catch
                {
                    // Network trouble must not break the local listing; ids stay unresolved.
                }
            }
            return result;
        }

        /// <summary>
        /// Search Wallpaper Engine workshop items. Returns null when the call fails so the caller
        /// can distinguish "no results" from "not available".
        /// </summary>
        public static async Task<List<SteamLibrary.WorkshopItem>> SearchAsync(string apiKey, string query, int page = 1, int pageSize = 30)
        {
            if (string.IsNullOrWhiteSpace(apiKey))
                return null;
            try
            {
                var url = SearchEndpoint +
                    "?key=" + Uri.EscapeDataString(apiKey.Trim()) +
                    "&query_type=1" +
                    "&page=" + page +
                    "&numperpage=" + pageSize +
                    "&creator_appid=" + SteamLibrary.WallpaperEngineAppId +
                    "&appid=" + SteamLibrary.WallpaperEngineAppId +
                    "&filetype=0" +
                    "&return_short_description=true" +
                    "&return_previews=true" +
                    "&return_metadata=true" +
                    (string.IsNullOrWhiteSpace(query) ? string.Empty : "&search_text=" + Uri.EscapeDataString(query.Trim()));

                var json = await http.GetStringAsync(Via(url));
                var details = JObject.Parse(json)["response"]?["publishedfiledetails"] as JArray;
                var results = new List<SteamLibrary.WorkshopItem>();
                if (details == null)
                    return results;

                foreach (var entry in details)
                {
                    var id = (string)entry["publishedfileid"];
                    if (string.IsNullOrEmpty(id))
                        continue;
                    var fileName = (string)entry["filename"];
                    var item = new SteamLibrary.WorkshopItem
                    {
                        Id = id,
                        Title = (string)entry["title"] ?? id,
                        ProjectFile = fileName,
                        PreviewFile = ViaImage((string)entry["preview_url"]),
                        SizeBytes = (long?)entry["file_size"] ?? 0,
                        // No local folder until it is downloaded.
                        Directory = null,
                        LibraryRoot = null,
                    };
                    item.Kind = SteamLibrary.Classify(item);
                    if (item.Kind == "unknown")
                        item.Kind = "scene"; // most WE workshop items are scenes; download resolves the truth
                    results.Add(item);
                }
                return results;
            }
            catch
            {
                return null;
            }
        }

        /// <summary>
        /// Searches the public workshop page, which needs no API key, then hydrates title,
        /// preview and size through the keyless details endpoint. Returns null when the page
        /// cannot be read so the caller can report a real failure instead of "no results".
        /// An empty query browses the trending list instead of searching, so the page can show
        /// recommendations without the user typing anything.
        /// </summary>
        public static async Task<List<SteamLibrary.WorkshopItem>> SearchByTitleAsync(string query, int page = 1,
            string browseSort = "trend")
        {
            var text = (query ?? string.Empty).Trim();
            try
            {
                var url = BrowseEndpoint +
                    "?appid=" + SteamLibrary.WallpaperEngineAppId +
                    (text.Length == 0 ? string.Empty : "&searchtext=" + Uri.EscapeDataString(text)) +
                    "&browsesort=" + Uri.EscapeDataString(string.IsNullOrWhiteSpace(browseSort) ? "trend" : browseSort) +
                    "&section=readytouseitems&p=" + Math.Max(1, page);
                var html = await http.GetStringAsync(Via(url));
                var ids = new List<string>();
                foreach (Match match in BrowseItemId.Matches(html))
                    if (!ids.Contains(match.Groups[1].Value))
                        ids.Add(match.Groups[1].Value);
                if (ids.Count == 0)
                    return new List<SteamLibrary.WorkshopItem>();

                var details = await GetDetailsAsync(ids);
                var results = new List<SteamLibrary.WorkshopItem>();
                foreach (var id in ids)
                {
                    if (!details.TryGetValue(id, out var item))
                        continue;
                    item.Kind = "scene"; // the real type resolves once the item is downloaded
                    results.Add(item);
                }
                return results;
            }
            catch
            {
                return null;
            }
        }
    }
}