using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;

namespace Lively.Common.Helpers.WallpaperEngine
{
    /// <summary>
    /// Translates the Wallpaper Engine user properties of a workshop item into the
    /// LivelyProperties.json control format, so the existing customise panel can drive them.
    /// Wallpaper Engine types without a Lively equivalent are dropped rather than faked.
    /// </summary>
    public static class WorkshopProperties
    {
        public const string FileName = "LivelyProperties.json";

        /// <summary>Property names in panel order; Wallpaper Engine sorts by its numeric "order" field.</summary>
        public static List<string> GetOrderedNames(string projectJsonPath)
        {
            var properties = ReadProperties(projectJsonPath);
            if (properties == null)
                return new List<string>();
            return properties.Properties()
                .Select(p => new { p.Name, Order = GetInt(p.Value, "order") })
                .OrderBy(p => p.Order)
                .Select(p => p.Name)
                .ToList();
        }

        /// <summary>
        /// Writes LivelyProperties.json next to the generated wallpaper. Returns false when the
        /// project has no user properties, in which case no file is written at all.
        /// </summary>
        public static bool TryWrite(string projectJsonPath, string outputFolder)
        {
            var controls = Build(projectJsonPath);
            if (controls == null || controls.Count == 0)
                return false;
            File.WriteAllText(Path.Combine(outputFolder, FileName),
                JsonConvert.SerializeObject(controls, Formatting.Indented), Encoding.UTF8);
            return true;
        }

        /// <summary>
        /// Property type and combo-option maps for the property bridge. Lively sends a dropdown
        /// index and "#RRGGBB", while a Wallpaper Engine project expects the combo string and
        /// "r g b" floats, so the page must know which property is which.
        /// </summary>
        public static void BuildTypeMaps(string projectJsonPath, out string typesJson, out string combosJson)
        {
            var types = new JObject();
            var combos = new JObject();
            var properties = ReadProperties(projectJsonPath);
            if (properties != null)
            {
                foreach (var property in properties.Properties())
                {
                    var type = GetString(property.Value as JObject, "type");
                    if (string.IsNullOrEmpty(type))
                        continue;
                    var lowered = type.ToLowerInvariant();
                    types[property.Name] = lowered;
                    if (lowered != "combo")
                        continue;
                    var values = new JArray();
                    if (property.Value?["options"] is JArray options)
                        foreach (var option in options)
                            values.Add((string)option["value"]);
                    combos[property.Name] = values;
                }
            }
            typesJson = types.ToString(Formatting.None);
            combosJson = combos.ToString(Formatting.None);
        }

        /// <summary>
        /// Lively control dictionary keyed by property name. Values mirror the field names the
        /// Lively customise panel and player already understand (slider/checkbox/dropdown/color/textbox).
        /// </summary>
        public static Dictionary<string, object> Build(string projectJsonPath)
        {
            var properties = ReadProperties(projectJsonPath);
            if (properties == null)
                return null;

            var ordered = properties.Properties()
                .Select(p => new { p.Name, Value = p.Value, Order = GetInt(p.Value, "order") })
                .OrderBy(p => p.Order)
                .ToList();

            var controls = new Dictionary<string, object>();
            foreach (var entry in ordered)
            {
                var property = entry.Value as JObject;
                if (property == null)
                    continue;
                var control = Convert(property);
                if (control != null)
                    controls[entry.Name] = control;
            }
            return controls;
        }

        private static JObject ReadProperties(string projectJsonPath)
        {
            try
            {
                if (string.IsNullOrEmpty(projectJsonPath) || !File.Exists(projectJsonPath))
                    return null;
                var text = File.ReadAllText(projectJsonPath, Encoding.UTF8).TrimStart('\uFEFF');
                var root = JObject.Parse(text);
                return root["general"]?["properties"] as JObject;
            }
            catch { return null; }
        }

        private static object Convert(JObject property)
        {
            var type = (GetString(property, "type") ?? string.Empty).ToLowerInvariant();
            var rawText = GetString(property, "text") ?? string.Empty;
            // "ui_browse_properties_scheme_color" and friends are Wallpaper Engine's own
            // localisation keys for browser chrome, not settings the user can change.
            if (rawText.StartsWith("ui_", StringComparison.OrdinalIgnoreCase))
                return null;
            var text = GetText(property);
            switch (type)
            {
                case "slider":
                    return new
                    {
                        type = "slider",
                        text,
                        min = GetDouble(property, "min"),
                        max = GetDouble(property, "max"),
                        step = GetDouble(property, "step") is var step && step > 0 ? step : 1,
                        value = GetDouble(property, "value"),
                    };
                case "bool":
                    return new
                    {
                        type = "checkbox",
                        text,
                        value = GetBool(property, "value"),
                    };
                case "textinput":
                    return new
                    {
                        type = "textbox",
                        text,
                        value = GetString(property, "value") ?? string.Empty,
                    };
                case "color":
                    return new
                    {
                        type = "color",
                        text,
                        value = ColorToHex(GetString(property, "value")),
                    };
                case "combo":
                {
                    var options = property["options"] as JArray;
                    if (options == null || options.Count == 0)
                        return null;
                    var labels = options.Select(o => GetString(o as JObject, "label") ?? string.Empty).ToArray();
                    var current = GetString(property, "value");
                    var index = 0;
                    for (var i = 0; i < options.Count; i++)
                        if (string.Equals(GetString(options[i] as JObject, "value"), current, StringComparison.Ordinal))
                        {
                            index = i;
                            break;
                        }
                    return new
                    {
                        type = "dropdown",
                        text,
                        value = index,
                        items = labels,
                    };
                }
                case "group":
                case "text":
                    // Wallpaper Engine section headers and rich text blocks; a Lively label is the only fit.
                    return new
                    {
                        type = "label",
                        text,
                        value = text,
                    };
                default:
                    // scenetexture and anything new has no Lively equivalent.
                    return null;
            }
        }

        /// <summary>Wallpaper Engine markup is HTML-ish; a Lively label shows plain text only.</summary>
        private static string GetText(JObject property)
        {
            var raw = GetString(property, "text") ?? string.Empty;
            var plain = new StringBuilder(raw.Length);
            var inTag = false;
            foreach (var ch in raw)
            {
                if (ch == '<')
                    inTag = true;
                else if (ch == '>')
                {
                    inTag = false;
                    plain.Append(' ');
                }
                else if (!inTag)
                    plain.Append(ch);
            }
            var value = plain.ToString()
                .Replace("&nbsp;", " ")
                .Replace("&amp;", "&")
                .Replace("&lt;", "<")
                .Replace("&gt;", ">")
                .Replace("&quot;", "\"");
            value = string.Join(" ", value.Split((char[])null, StringSplitOptions.RemoveEmptyEntries));
            return value.Length <= 160 ? value : value.Substring(0, 157) + "...";
        }

        /// <summary>Wallpaper Engine colors are "r g b" floats in 0..1; Lively wants "#RRGGBB".</summary>
        private static string ColorToHex(string value)
        {
            if (string.IsNullOrWhiteSpace(value))
                return "#FFFFFF";
            var parts = value.Split(new[] { ' ', '\t' }, StringSplitOptions.RemoveEmptyEntries);
            if (parts.Length < 3)
                return "#FFFFFF";
            var channels = new int[3];
            for (var i = 0; i < 3; i++)
            {
                double channel;
                if (!double.TryParse(parts[i], NumberStyles.Float, CultureInfo.InvariantCulture, out channel))
                    return "#FFFFFF";
                channels[i] = (int)Math.Round(Math.Min(1, Math.Max(0, channel)) * 255);
            }
            return "#" + channels[0].ToString("X2") + channels[1].ToString("X2") + channels[2].ToString("X2");
        }

        private static string GetString(JObject obj, string key)
        {
            if (obj == null)
                return null;
            var token = obj[key];
            return token == null || token.Type == JTokenType.Null ? null : token.ToString();
        }

        private static int GetInt(JToken token, string key)
        {
            var obj = token as JObject;
            if (obj == null)
                return 0;
            var value = obj[key];
            int result;
            return value != null && int.TryParse(value.ToString(), out result) ? result : 0;
        }

        private static double GetDouble(JObject obj, string key)
        {
            var value = obj?[key];
            if (value == null)
                return 0;
            double result;
            return double.TryParse(value.ToString(), NumberStyles.Float, CultureInfo.InvariantCulture, out result) ? result : 0;
        }

        private static bool GetBool(JObject obj, string key)
        {
            var value = obj?[key];
            if (value == null)
                return false;
            bool result;
            return bool.TryParse(value.ToString(), out result) && result;
        }
    }
}
