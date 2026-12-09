using Lively.Models;
using Lively.Models.Gallery.API;
using System.Collections;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;

namespace Lively.Common.Services
{
    public interface IDialogService
    {
        bool IsWorking { get; }

        Task ShowHelpDialogAsync();
        Task ShowControlPanelDialogAsync();
        Task ShowAboutDialogAsync();
        Task<DisplayMonitor> ShowDisplayChooseDialogAsync();
        Task<ApplicationModel> ShowApplicationPickerDialogAsync();
        Task ShowDialogAsync(string message, string title, string primaryBtnText);
        Task<DialogResult> ShowDialogAsync(object content,
            string title,
            string primaryBtnText,
            string secondaryBtnText,
            bool isDefaultPrimary = true);
        Task<bool> ShowConfirmationDialogAsync(string message);
        Task<string> ShowTextInputDialogAsync(string title, string placeholderText);
        Task ShowThemeDialogAsync();
        Task ShowWaitDialogAsync(object content, int seconds);
        /// <summary>
        /// Asks for Steam sign-in details only when a download actually needs them.
        /// Returns null when the user cancels.
        /// </summary>
        Task<SteamLoginInfo> ShowSteamLoginDialogAsync(string accountName);
        Task ShowShareWallpaperDialogAsync(LibraryModel obj);
        Task ShowAboutWallpaperDialogAsync(LibraryModel obj);
        Task<bool> ShowDeleteWallpaperDialogAsync(LibraryModel obj);
        Task ShowReportWallpaperDialogAsync(LibraryModel obj);
        Task ShowCustomiseWallpaperDialogAsync(LibraryModel obj);
        Task<LibraryModel> ShowDepthWallpaperDialogAsync(string imagePath);
        Task<(WallpaperAddType wallpaperType, List<string> wallpapers)> ShowAddWallpaperDialogAsync();
        Task<WallpaperCreateType?> ShowWallpaperCreateDialogAsync(string filePath);
        Task<WallpaperCreateType?> ShowWallpaperCreateDialogAsync();
        Task<bool> ShowWallpaperProjectDirectoryDialogAsync(string folderPath);
        Task<IEnumerable<GalleryModel>> ShowGalleryRestoreWallpaperDialogAsync(IEnumerable<WallpaperDto> wallpapers);
        Task ShowGalleryEditProfileDialogAsync();
        Task<bool> ShowCancellableProgressDialogAsync(string message, CancellationToken ct);
    }

    /// <summary>Transient steamcmd credentials; never persisted except the account name.</summary>
    public sealed class SteamLoginInfo
    {
        public string AccountName { get; set; } = string.Empty;
        public string Password { get; set; } = string.Empty;
        public string GuardCode { get; set; } = string.Empty;
    }

    public enum DialogResult
    {
        none,
        primary,
        seconday
    }

    public enum WallpaperAddType
    {
        url,
        files,
        create,
        none
    }
}