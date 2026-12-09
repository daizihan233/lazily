using Microsoft.Win32;
using System;
using System.IO;

namespace Lively.Common.Helpers.WallpaperEngine
{
    /// <summary>
    /// Locates the asset folder that ships with the local Wallpaper Engine install. Scenes ask
    /// for fonts and materials that are not inside their own scene.pkg (Segment7, Alcubierre,
    /// 8bitOperator and friends live in the engine), so those requests must resolve here.
    /// </summary>
    public static class WallpaperEngineAssets
    {
        private const string RegistryKeyPath = @"Software\WallpaperEngine";

        /// <summary>
        /// The engine "assets" directory, or null when Wallpaper Engine is not installed.
        /// </summary>
        public static string TryGetAssetsDirectory()
        {
            var installPath = TryGetInstallPath();
            if (string.IsNullOrWhiteSpace(installPath))
                return null;
            try
            {
                // installPath points at wallpaper64.exe inside the engine folder.
                var engineDir = Directory.Exists(installPath)
                    ? installPath
                    : Path.GetDirectoryName(installPath);
                if (string.IsNullOrWhiteSpace(engineDir))
                    return null;
                var assets = Path.Combine(engineDir, "assets");
                return Directory.Exists(assets) ? assets : null;
            }
            catch
            {
                return null;
            }
        }

        private static string TryGetInstallPath()
        {
            try
            {
                using var key = Registry.CurrentUser.OpenSubKey(RegistryKeyPath);
                if (key?.GetValue("installPath") is string value && !string.IsNullOrWhiteSpace(value))
                    return value;
            }
            catch
            {
                // Registry access can fail under restrictions; treat as "not installed".
            }
            return null;
        }
    }
}
