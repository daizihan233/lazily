using Lively.Common;
using Lively.Common.Helpers;
using Lively.Common.Helpers.WallpaperEngine;
using Microsoft.Web.WebView2.Core;
using Newtonsoft.Json.Linq;
using System;
using System.IO;
using System.Text;
using WebView = Microsoft.Web.WebView2.WinForms.WebView2;

namespace Lively.Player.WebView2.Extensions.WebView2
{
    /// <summary>
    /// Serves an imported Wallpaper Engine project straight out of the Steam workshop folder.
    /// WebView2 virtual host mappings do not follow NTFS junctions, so the files cannot simply be
    /// linked next to the page; instead a request handler feeds them from their real location.
    /// The page and the assets share one origin, so relative fetches inside the scene keep working.
    /// </summary>
    public static class WorkshopSourceExtensions
    {
        public const string SidecarFileName = "we2lively.json";
        public const string SourcePrefix = "__src/";
        // Mirrors the renderer's local asset endpoint; the Wallpaper Engine install ships the
        // shader fonts scenes reference but never embed.
        public const string LocalAssetsRoot = "/api/local-assets";
        private const string LocalAssetsPrefix = "api/local-assets/";
        private const string LocalAssetsRootId = "we";

        // A reload navigates the same control again; without this the old handler stays
        // subscribed and every asset request would be served twice. Held weakly per control.
        private static readonly System.Runtime.CompilerServices.ConditionalWeakTable<WebView, HandlerHolder> handlers =
            new System.Runtime.CompilerServices.ConditionalWeakTable<WebView, HandlerHolder>();

        private sealed class HandlerHolder
        {
            public EventHandler<CoreWebView2WebResourceRequestedEventArgs> Handler;
            public bool PropertiesInstalled;
        }

        /// <summary>
        /// True when the folder holds a we2lively.json pointing at a readable source directory.
        /// </summary>
        public static bool TryGetSourceDirectory(string pagePath, out string sourceDirectory)
        {
            sourceDirectory = null;
            try
            {
                var folder = Path.GetDirectoryName(pagePath);
                var sidecar = Path.Combine(folder, SidecarFileName);
                if (!File.Exists(sidecar))
                    return false;
                var json = JObject.Parse(File.ReadAllText(sidecar));
                var dir = (string)json["sourceDir"];
                if (string.IsNullOrWhiteSpace(dir) || !Directory.Exists(dir))
                    return false;
                sourceDirectory = Path.GetFullPath(dir);
                return true;
            }
            catch
            {
                return false;
            }
        }

        /// <summary>
        /// Navigates to a wallpaper page while routing /__src/* requests into the workshop folder.
        /// </summary>
        public static void NavigateToWorkshopProject(this WebView webView, string pagePath, string sourceDirectory)
        {
            if (!File.Exists(pagePath))
                throw new FileNotFoundException("Wallpaper page not found", pagePath);
            sourceDirectory = Path.GetFullPath(sourceDirectory);
            var folder = Path.GetFullPath(Path.GetDirectoryName(pagePath));
            var hostName = $"{LinkUtil.GetStableHostName(pagePath)}.localhost";
            var origin = $"https://{hostName}/";
            var core = webView.CoreWebView2;

            core.AddWebResourceRequestedFilter(origin + "*", CoreWebView2WebResourceContext.All);

            EventHandler<CoreWebView2WebResourceRequestedEventArgs> handler = (sender, args) =>
            {
                try
                {
                    var path = Uri.UnescapeDataString(new Uri(args.Request.Uri).AbsolutePath).TrimStart('/');
                    string full;
                    if (path == LocalAssetsRoot.TrimStart('/'))
                    {
                        // Handshake: the renderer asks which local asset roots exist before it
                        // fetches any engine font.
                        var root = WallpaperEngineAssets.TryGetAssetsDirectory();
                        var json = root == null
                            ? "{\"ok\":false,\"roots\":[]}"
                            : "{\"ok\":true,\"roots\":[{\"id\":\"" + LocalAssetsRootId + "\"}]}";
                        args.Response = core.Environment.CreateWebResourceResponse(
                            new MemoryStream(Encoding.UTF8.GetBytes(json)), 200, "OK",
                            "Content-Type: application/json\r\nCache-Control: no-store");
                        return;
                    }
                    if (path.StartsWith(LocalAssetsPrefix))
                    {
                        // /api/local-assets/<id>/<relative path> -> Wallpaper Engine assets folder.
                        // Scenes reference engine fonts and materials that never ship in their
                        // own scene.pkg, so those requests must resolve against the engine.
                        var root = WallpaperEngineAssets.TryGetAssetsDirectory();
                        // The URL is /api/local-assets/<rootId>/<relative>, so drop the root id
                        // the renderer echoed back from the handshake.
                        var relative = path.Substring(LocalAssetsPrefix.Length);
                        var slash = relative.IndexOf('/');
                        relative = slash >= 0 ? relative.Substring(slash + 1) : string.Empty;
                        if (root == null || relative.Length == 0)
                        {
                            args.Response = core.Environment.CreateWebResourceResponse(null, 404, "Not Found", string.Empty);
                            return;
                        }
                        var local = Path.GetFullPath(Path.Combine(root,
                            relative.Replace('/', Path.DirectorySeparatorChar)));
                        if (!local.StartsWith(root, StringComparison.OrdinalIgnoreCase) || !File.Exists(local))
                        {
                            args.Response = core.Environment.CreateWebResourceResponse(null, 404, "Not Found", string.Empty);
                            return;
                        }
                        var localMime = GetMimeType(local);
                        args.Response = core.Environment.CreateWebResourceResponse(
                            File.OpenRead(local), 200, "OK",
                            "Content-Type: " + localMime + "\r\nCache-Control: no-store");
                        return;
                    }
                    if (path.StartsWith(SourcePrefix))
                    {
                        // Join under the workshop folder and refuse escapes outside it.
                        full = Path.GetFullPath(Path.Combine(sourceDirectory,
                            path.Substring(SourcePrefix.Length).Replace('/', Path.DirectorySeparatorChar)));
                        if (!full.StartsWith(sourceDirectory, StringComparison.OrdinalIgnoreCase))
                        {
                            args.Response = core.Environment.CreateWebResourceResponse(null, 403, "Forbidden", string.Empty);
                            return;
                        }
                    }
                    else
                    {
                        // Page first, then the workshop folder: an imported web project keeps its
                        // own relative assets (images, css) next to the original entry page.
                        full = Path.GetFullPath(Path.Combine(folder, path.Replace('/', Path.DirectorySeparatorChar)));
                        if (!File.Exists(full))
                        {
                            var fromSource = Path.GetFullPath(Path.Combine(sourceDirectory,
                                path.Replace('/', Path.DirectorySeparatorChar)));
                            if (fromSource.StartsWith(sourceDirectory, StringComparison.OrdinalIgnoreCase) &&
                                File.Exists(fromSource))
                                full = fromSource;
                        }
                    }

                    if (!File.Exists(full))
                    {
                        args.Response = core.Environment.CreateWebResourceResponse(null, 404, "Not Found", string.Empty);
                        return;
                    }

                    var mime = GetMimeType(full);
                    var headers = "Content-Type: " + mime + "\r\nCache-Control: no-store";
                    args.Response = core.Environment.CreateWebResourceResponse(
                        File.OpenRead(full), 200, "OK", headers);
                }
                catch
                {
                    args.Response = core.Environment.CreateWebResourceResponse(null, 500, "Error", string.Empty);
                }
            };

            // Stays subscribed for the lifetime of the page: assets are requested long after the
            // document itself finishes loading. Replace any handler from a previous navigation.
            if (handlers.TryGetValue(webView, out var holder))
                core.WebResourceRequested -= holder.Handler;
            var current = new HandlerHolder { Handler = handler };
            handlers.Remove(webView);
            handlers.Add(webView, current);
            core.WebResourceRequested += handler;

            // Wallpaper Engine hands pages their saved settings through a global listener; without
            // it features that read user properties (video sources, colours) stay unset.
            // Document-created scripts persist for every later navigation, so install once.
            if (!current.PropertiesInstalled)
            {
                var propertiesScript = BuildPropertiesScript(sourceDirectory);
                if (propertiesScript != null)
                    _ = core.AddScriptToExecuteOnDocumentCreatedAsync(propertiesScript);
                current.PropertiesInstalled = true;
            }

            core.Navigate(origin + Path.GetFileName(pagePath));
        }

        /// <summary>
        /// Emulates Wallpaper Engine's user property handoff using the defaults declared in
        /// project.json. Returns null when the project declares no properties.
        /// </summary>
        private static string BuildPropertiesScript(string sourceDirectory)
        {
            try
            {
                var projectPath = Path.Combine(sourceDirectory, "project.json");
                if (!File.Exists(projectPath))
                    return null;
                var root = JObject.Parse(File.ReadAllText(projectPath));
                var properties = root["general"]?["properties"] as JObject;
                if (properties == null || properties.Count == 0)
                    return null;

                var defaults = new JObject();
                foreach (var property in properties.Properties())
                {
                    var value = property.Value?["value"];
                    if (value != null)
                        defaults[property.Name] = value;
                }

                // Lively control values (dropdown index, "#RRGGBB") differ from the Wallpaper
                // Engine forms this page expects (combo string, "r g b"), so the bridge needs
                // to know each property's type and combo values.
                var types = new JObject();
                var combos = new JObject();
                foreach (var property in properties.Properties())
                {
                    var type = (string)property.Value?["type"];
                    if (string.IsNullOrEmpty(type))
                        continue;
                    var lowered = type.ToLowerInvariant();
                    types[property.Name] = lowered;
                    if (lowered == "combo")
                    {
                        var values = new JArray();
                        if (property.Value?["options"] is JArray options)
                            foreach (var option in options)
                                values.Add((string)option["value"]);
                        combos[property.Name] = values;
                    }
                }

                var defaultsJson = defaults.ToString(Newtonsoft.Json.Formatting.None);
                var typesJson = types.ToString(Newtonsoft.Json.Formatting.None);
                var combosJson = combos.ToString(Newtonsoft.Json.Formatting.None);
                // The listener must be resolved on every call: Wallpaper Engine pages create
                // their own wallpaperPropertyListener after this script runs, which would
                // otherwise leave us talking to a replaced object.
                return "(function(){" +
                    "var d=" + defaultsJson + ",tm=" + typesJson + ",cb=" + combosJson + ";" +
                    "window.__weProperties=d;" +
                    "function L(){" +
                    "var l=window.wallpaperPropertyListener;" +
                    "if(!l||typeof l!=='object'){l=window.wallpaperPropertyListener={};}" +
                    "if(!l.applyUserProperties){l.applyUserProperties=function(){}};" +
                    "if(!l.applyGeneralProperties){l.applyGeneralProperties=function(){}};" +
                    "if(!l.setPaused){l.setPaused=function(){}};" +
                    "if(!l.setPlayback){l.setPlayback=function(){}};" +
                    "return l;}" +
                    "L();" +
                    "window.wallpaperRegisterAudioListener=window.wallpaperRegisterAudioListener||function(){};" +
                    "window.wallpaperRegisterMediaListener=window.wallpaperRegisterMediaListener||function(){};" +
                    "window.wallpaperRequestRandomFileForProperty=window.wallpaperRequestRandomFileForProperty||function(){};" +
                    "window.wallpaperMediaIntegration={PLAYBACK_PAUSED:0,PLAYBACK_PLAYING:1};" +
                    "window.addEventListener('DOMContentLoaded',function(){" +
                    "try{L().applyUserProperties(d);}catch(e){console.error('[we2lively] applyUserProperties',e);}" +
                    "});" +
                    // Lively's customise panel calls this one; translate it back into the
                    // Wallpaper Engine shape and forward it to the page's own listener.
                    "window.livelyPropertyListener=function(n,v){" +
                    "var t=tm[n]||'';var o={};" +
                    "if(t==='combo'){var c=cb[n]||[];o[n]={value:String(c[Number(v)]!==undefined?c[Number(v)]:v)};}" +
                    "else if(t==='color'){var m=/^#?([0-9a-f]{2})([0-9a-f]{2})([0-9a-f]{2})$/i.exec(String(v));" +
                    "if(m){var f=function(h){return Math.round(parseInt(h,16)/255*1000)/1000;};" +
                    "o[n]={value:f(m[1])+' '+f(m[2])+' '+f(m[3])};}else{o[n]={value:v};}}" +
                    "else{o[n]={value:v};}" +
                    "try{L().applyUserProperties(o);}catch(e){console.error('[we2lively] livelyPropertyListener',e);}" +
                    "};" +
                    "})();";
            }
            catch
            {
                return null;
            }
        }

        private static string GetMimeType(string path)
        {
            switch (Path.GetExtension(path).ToLowerInvariant())
            {
                case ".html": return "text/html";
                case ".js": return "text/javascript";
                case ".json": return "application/json";
                case ".css": return "text/css";
                case ".png": return "image/png";
                case ".jpg":
                case ".jpeg": return "image/jpeg";
                case ".gif": return "image/gif";
                case ".webp": return "image/webp";
                case ".mp3": return "audio/mpeg";
                case ".ogg": return "audio/ogg";
                case ".wav": return "audio/wav";
                case ".ttf": return "font/ttf";
                case ".otf": return "font/otf";
                default: return "application/octet-stream";
            }
        }
    }
}
