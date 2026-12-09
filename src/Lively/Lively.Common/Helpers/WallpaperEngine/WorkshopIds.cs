using System;
using System.Linq;

namespace Lively.Common.Helpers.WallpaperEngine
{
    /// <summary>
    /// Parses user supplied workshop references. A bare id or a pasted shared-files link both
    /// resolve to the same item id, and neither needs a Steam Web API key.
    /// </summary>
    public static class WorkshopIds
    {
        /// <summary>
        /// Returns the numeric item id in <paramref name="text"/>, or null when it is not one.
        /// </summary>
        public static string Extract(string text)
        {
            if (string.IsNullOrWhiteSpace(text))
                return null;
            var trimmed = text.Trim();
            if (trimmed.All(char.IsDigit))
                return trimmed;

            // .../sharedfiles/filedetails/?id=123, .../workshop/filedetails/?id=123&searchtext=...
            var marker = trimmed.IndexOf("id=", StringComparison.OrdinalIgnoreCase);
            if (marker < 0)
                return null;
            var digits = new string(trimmed.Substring(marker + 3).TakeWhile(char.IsDigit).ToArray());
            return digits.Length == 0 ? null : digits;
        }
    }
}
