using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Text;
using Lively.Common.Helpers.Files;
using Microsoft.Win32;
using Newtonsoft.Json;

namespace Lively.Common.Helpers.WallpaperEngine
{
    /// <summary>
    /// Locates Steam and enumerates Wallpaper Engine (appid 431960) workshop items.
    /// The install directory is never hard-coded as the only option: a user supplied
    /// path takes priority, then registry, then environment, then default locations.
    /// </summary>
    public static class SteamLibrary
    {
        public const string WallpaperEngineAppId = "431960";

        public sealed class SteamRoot
        {
            public string Path;
            /// <summary>Where the path came from: user, registry, env or default.</summary>
            public string Source;
        }

        public sealed class WorkshopItem
        {
            public string Id;
            public string Directory;
            public string LibraryRoot;
            public string Title;
            public string ProjectFile;
            public string ProjectType;
            public string PreviewFile;
            public List<string> Tags = new List<string>();
            /// <summary>video, web, scene or unknown.</summary>
            public string Kind;
            public long SizeBytes;
        }

        public static List<SteamRoot> FindSteamRoots(string explicitDirectory)
        {
            var found = new List<SteamRoot>();
            Add(found, explicitDirectory, "user");
            Add(found, ReadRegistry(@"HKEY_CURRENT_USER\Software\Valve\Steam", "SteamPath"), "registry");
            Add(found, ReadRegistry(@"HKEY_LOCAL_MACHINE\SOFTWARE\WOW6432Node\Valve\Steam", "InstallPath"), "registry");
            Add(found, ReadRegistry(@"HKEY_LOCAL_MACHINE\SOFTWARE\Valve\Steam", "InstallPath"), "registry");
            Add(found, Environment.GetEnvironmentVariable("STEAM_PATH"), "env");
            Add(found, @"C:\Program Files (x86)\Steam", "default");
            Add(found, @"C:\Program Files\Steam", "default");
            return found;
        }

        private static void Add(List<SteamRoot> found, string path, string source)
        {
            if (string.IsNullOrWhiteSpace(path))
                return;
            string full;
            try
            {
                full = Path.GetFullPath(path.Trim().Trim('"').Replace('/', '\\'));
            }
            catch { return; }
            if (!Directory.Exists(full))
                return;
            foreach (var item in found)
                if (string.Equals(item.Path, full, StringComparison.OrdinalIgnoreCase))
                    return;
            found.Add(new SteamRoot { Path = full, Source = source });
        }

        private static string ReadRegistry(string key, string value)
        {
            try
            {
                var isMachine = key.StartsWith("HKEY_LOCAL_MACHINE", StringComparison.OrdinalIgnoreCase);
                var root = isMachine ? Registry.LocalMachine : Registry.CurrentUser;
                var prefix = isMachine ? "HKEY_LOCAL_MACHINE\\" : "HKEY_CURRENT_USER\\";
                var subKey = key.Substring(prefix.Length);
                using (var opened = root.OpenSubKey(subKey))
                    return opened?.GetValue(value) as string;
            }
            catch { return null; }
        }

        /// <summary>
        /// Expands steamapps/libraryfolders.vdf into every library root.
        /// </summary>
        public static List<string> GetLibraryFolders(string steamRoot)
        {
            var roots = new List<string>();
            var vdf = Path.Combine(steamRoot, "steamapps", "libraryfolders.vdf");
            if (File.Exists(vdf))
            {
                string text;
                try { text = File.ReadAllText(vdf); }
                catch { text = null; }
                if (text != null)
                {
                    foreach (var path in ParseVdfPaths(text))
                    {
                        if (Directory.Exists(path) && !Contains(roots, path))
                            roots.Add(path);
                    }
                }
            }
            if (roots.Count == 0 && Directory.Exists(Path.Combine(steamRoot, "steamapps")))
                roots.Add(steamRoot);
            if (!Contains(roots, steamRoot))
                roots.Insert(0, steamRoot);
            return roots;
        }

        private static IEnumerable<string> ParseVdfPaths(string text)
        {
            const string key = "\"path\"";
            int index = 0;
            while ((index = text.IndexOf(key, index, StringComparison.OrdinalIgnoreCase)) >= 0)
            {
                index += key.Length;
                while (index < text.Length && char.IsWhiteSpace(text[index]))
                    index++;
                if (index >= text.Length || text[index] != '"')
                    continue;
                var end = text.IndexOf('"', index + 1);
                if (end < 0)
                    yield break;
                yield return text.Substring(index + 1, end - index - 1).Replace("\\\\", "\\");
                index = end + 1;
            }
        }

        private static bool Contains(List<string> list, string path)
        {
            foreach (var item in list)
                if (string.Equals(item, path, StringComparison.OrdinalIgnoreCase))
                    return true;
            return false;
        }

        public static List<WorkshopItem> ListWorkshopItems(IEnumerable<string> libraryRoots)
        {
            var items = new List<WorkshopItem>();
            var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var root in libraryRoots)
            {
                var contentDir = Path.Combine(root, "steamapps", "workshop", "content", WallpaperEngineAppId);
                if (!Directory.Exists(contentDir))
                    continue;
                foreach (var itemDir in Directory.GetDirectories(contentDir))
                {
                    var id = Path.GetFileName(itemDir);
                    if (!seen.Add(id))
                        continue;
                    var projectPath = Path.Combine(itemDir, "project.json");
                    if (!File.Exists(projectPath))
                        continue;
                    var item = ReadProject(itemDir, id);
                    if (item == null)
                        continue;
                    item.LibraryRoot = root;
                    items.Add(item);
                }
            }
            items.Sort((a, b) => string.Compare(a.Title, b.Title, StringComparison.CurrentCultureIgnoreCase));
            return items;
        }

        /// <summary>
        /// Items the user subscribed to, as recorded by Steam in appworkshop_431960.acf.
        /// This includes subscriptions that were never downloaded, which lets the UI offer
        /// them for download without any Web API key.
        /// </summary>
        public static List<WorkshopItem> ReadSubscribedItems(IEnumerable<string> libraryRoots)
        {
            var items = new List<WorkshopItem>();
            var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var root in libraryRoots)
            {
                var acf = Path.Combine(root, "steamapps", "workshop", "appworkshop_" + WallpaperEngineAppId + ".acf");
                if (!File.Exists(acf))
                    continue;
                string text;
                try { text = File.ReadAllText(acf); }
                catch { continue; }
                foreach (var entry in ParseAcfItems(text))
                {
                    if (!seen.Add(entry.Key))
                        continue;
                    items.Add(new WorkshopItem
                    {
                        Id = entry.Key,
                        Title = "#" + entry.Key,
                        SizeBytes = entry.Value,
                        LibraryRoot = root,
                        Kind = "unknown",
                    });
                }
            }
            return items;
        }

        /// <summary>
        /// Pulls id/size pairs out of the WorkshopItemsInstalled block of an appworkshop acf.
        /// The file is Valve KeyValues text; only the numeric item ids matter here.
        /// </summary>
        private static IEnumerable<KeyValuePair<string, long>> ParseAcfItems(string text)
        {
            var start = text.IndexOf("\"WorkshopItemsInstalled\"", StringComparison.OrdinalIgnoreCase);
            if (start < 0)
                yield break;
            // Stop at the next top level block so unrelated entries are not picked up.
            var end = text.IndexOf("\"WorkshopItemDetails\"", start, StringComparison.OrdinalIgnoreCase);
            if (end < 0)
                end = text.Length;

            // Each item is: "<id>" "{" "size" "<bytes>" "timeupdated" ... "}"
            var tokens = new List<string>(TokenizeQuoted(text.Substring(start, end - start)));
            for (var i = 0; i + 2 < tokens.Count; i++)
            {
                if (!IsAllDigits(tokens[i]) || tokens[i + 1] != "size")
                    continue;
                long size;
                long.TryParse(tokens[i + 2], out size);
                yield return new KeyValuePair<string, long>(tokens[i], size);
                i += 2;
            }
        }

        private static IEnumerable<string> TokenizeQuoted(string text)
        {
            var index = 0;
            while (index < text.Length)
            {
                var open = text.IndexOf('"', index);
                if (open < 0)
                    yield break;
                var close = text.IndexOf('"', open + 1);
                if (close < 0)
                    yield break;
                yield return text.Substring(open + 1, close - open - 1);
                index = close + 1;
            }
        }

        private static bool IsAllDigits(string value)
        {
            if (string.IsNullOrEmpty(value))
                return false;
            foreach (var c in value)
                if (c < '0' || c > '9')
                    return false;
            return true;
        }

        public static WorkshopItem ReadProject(string itemDir, string id)
        {
            var projectPath = Path.Combine(itemDir, "project.json");
            try
            {
                var text = File.ReadAllText(projectPath, Encoding.UTF8).TrimStart('\uFEFF');
                var raw = JsonConvert.DeserializeObject<Dictionary<string, object>>(text);
                if (raw == null)
                    return null;

                var item = new WorkshopItem { Id = id, Directory = itemDir };
                item.Title = GetString(raw, "title") ?? id;
                item.ProjectType = (GetString(raw, "type") ?? string.Empty).ToLowerInvariant();
                item.ProjectFile = GetString(raw, "file");
                var preview = GetString(raw, "preview");
                if (!string.IsNullOrEmpty(preview))
                {
                    var candidate = Path.Combine(itemDir, preview.Replace('/', '\\'));
                    if (File.Exists(candidate))
                        item.PreviewFile = candidate;
                }
                if (item.PreviewFile == null)
                {
                    foreach (var name in new[] { "preview.gif", "preview.jpg", "preview.png", "preview.jpeg" })
                    {
                        var candidate = Path.Combine(itemDir, name);
                        if (File.Exists(candidate))
                        {
                            item.PreviewFile = candidate;
                            break;
                        }
                    }
                }

                if (raw.TryGetValue("tags", out var tagsObj) && tagsObj is Newtonsoft.Json.Linq.JArray tagsArray)
                    foreach (var tag in tagsArray)
                        item.Tags.Add(tag.ToString());

                if (string.IsNullOrEmpty(item.ProjectFile))
                    item.ProjectFile = item.ProjectType == "scene" ? "scene.json" : "index.html";

                item.Kind = Classify(item);
                item.SizeBytes = GetDirectorySize(itemDir);
                return item;
            }
            catch
            {
                return null;
            }
        }

        private static string GetString(Dictionary<string, object> map, string key)
        {
            foreach (var pair in map)
                if (string.Equals(pair.Key, key, StringComparison.OrdinalIgnoreCase))
                    return pair.Value as string;
            return null;
        }

        /// <summary>
        /// The entry file decides the kind; the project type field is inconsistently cased
        /// across workshop items ("scene" and "Scene" both occur).
        /// </summary>
        public static string Classify(WorkshopItem item)
        {
            var file = item.ProjectFile ?? string.Empty;
            if (HasExtension(file, ".mp4", ".webm", ".mkv", ".avi", ".mov", ".wmv"))
                return "video";
            if (HasExtension(file, ".html", ".htm"))
                return "web";
            if (HasExtension(file, ".pkg", ".json"))
                return "scene";
            // Online search results have no local folder yet.
            if (!string.IsNullOrEmpty(item.Directory) &&
                File.Exists(Path.Combine(item.Directory, "scene.pkg")))
                return "scene";
            return "unknown";
        }

        private static bool HasExtension(string path, params string[] extensions)
        {
            foreach (var ext in extensions)
                if (path.EndsWith(ext, StringComparison.OrdinalIgnoreCase))
                    return true;
            return false;
        }

        private static long GetDirectorySize(string folder)
        {
            long total = 0;
            try
            {
                foreach (var file in FileUtil.GetFilesWithoutLinks(folder))
                {
                    try { total += new FileInfo(file).Length; }
                    catch { }
                }
            }
            catch { }
            return total;
        }

        public static string FormatSize(long bytes)
        {
            if (bytes >= 1024L * 1024 * 1024)
                return (bytes / (1024.0 * 1024 * 1024)).ToString("0.##", CultureInfo.InvariantCulture) + " GB";
            if (bytes >= 1024 * 1024)
                return (bytes / (1024.0 * 1024)).ToString("0.#", CultureInfo.InvariantCulture) + " MB";
            return (bytes / 1024.0).ToString("0", CultureInfo.InvariantCulture) + " KB";
        }
    }
}
