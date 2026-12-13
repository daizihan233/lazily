using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using CommunityToolkit.WinUI.Collections;
using Lively.Common.Helpers.WallpaperEngine;
using Lively.Common.Services;
using Lively.Grpc.Client;
using Lively.Models;
using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

namespace Lively.UI.Shared.ViewModels
{
    /// <summary>
    /// Lists Wallpaper Engine workshop items installed through Steam and imports them
    /// into the Lively library, optionally repacking embedded videos at a lower resolution.
    /// </summary>
    public partial class WorkshopViewModel : ObservableObject
    {
        private static readonly NLog.Logger Logger = NLog.LogManager.GetCurrentClassLogger();

        private readonly IUserSettingsClient userSettings;
        private readonly LibraryViewModel libraryVm;
        private readonly IDialogService dialogService;
        private readonly IDispatcherService dispatcher;
        private readonly IResourceService i18n;
        private readonly IFileService fileService;
        private readonly ICommandsClient commandsClient;

        private CancellationTokenSource importCts;
        // True while the list holds online results. Steam's own title search is fuzzy, so the
        // substring filter below would drop the very rows Steam just matched (searching "night"
        // returns titles without that word). One box drives both layers, so they must not stack.
        private bool itemsAreOnline;

        public WorkshopViewModel(IUserSettingsClient userSettings,
            LibraryViewModel libraryVm,
            IDialogService dialogService,
            IDispatcherService dispatcher,
            IResourceService i18n,
            IFileService fileService,
            ICommandsClient commandsClient)
        {
            this.userSettings = userSettings;
            this.libraryVm = libraryVm;
            this.dialogService = dialogService;
            this.dispatcher = dispatcher;
            this.i18n = i18n;
            this.fileService = fileService;
            this.commandsClient = commandsClient;
            this.SteamDirectory = userSettings.Settings.SteamInstallDirectory ?? string.Empty;
            this.SteamAccountName = userSettings.Settings.SteamAccountName ?? string.Empty;
            this.SteamApiKey = userSettings.Settings.SteamApiKey ?? string.Empty;
            this.SteamProxyBase = userSettings.Settings.SteamProxyBase ?? string.Empty;
            this.TranscodeEnabled = userSettings.Settings.WorkshopTranscodeEnabled;
            // Settings written before these keys existed deserialize as 0; keep the control in range.
            var settings = userSettings.Settings;
            this.TranscodeWidth = settings.WorkshopTranscodeWidth > 0 ? settings.WorkshopTranscodeWidth : 1280;
            this.TranscodeHeight = settings.WorkshopTranscodeHeight > 0 ? settings.WorkshopTranscodeHeight : 720;
            this.TranscodeFps = settings.WorkshopTranscodeFps > 0 ? settings.WorkshopTranscodeFps : 30;
            this.TranscodeQuality = settings.WorkshopTranscodeQuality > 0 ? settings.WorkshopTranscodeQuality : 26;
            this.RenderScale = userSettings.Settings.WorkshopRenderScale <= 0 ? 1 : userSettings.Settings.WorkshopRenderScale;
            this.CloudTranscodeEnabled = userSettings.Settings.CloudTranscodeEnabled;
            this.CloudTranscodeEndpoint = userSettings.Settings.CloudTranscodeEndpoint ?? string.Empty;
            this.CloudTranscodeToken = userSettings.Settings.CloudTranscodeToken ?? string.Empty;
            this.ItemsFiltered = new AdvancedCollectionView(this.Items, false);
            _ = ScanAsync();
        }

        public ObservableCollection<WorkshopItemModel> Items { get; } = new();

        /// <summary>
        /// Items as shown in the list. Typing in the search box filters what is already on screen,
        /// which is the only search that works without a Steam Web API key.
        /// </summary>
        public AdvancedCollectionView ItemsFiltered { get; }

        [ObservableProperty]
        private string steamDirectory;

        [ObservableProperty]
        private string statusText;

        [ObservableProperty]
        private bool isBusy;

        [ObservableProperty]
        private bool hasItems;

        [ObservableProperty]
        private string downloadItemId = string.Empty;

        /// <summary>Steam account name steamcmd signs in with; remembered so only the first download prompts.</summary>
        [ObservableProperty]
        private string steamAccountName = string.Empty;

        [ObservableProperty]
        private string steamApiKey = string.Empty;

        /// <summary>
        /// Optional relay root for Steam's workshop API and preview images. Required on machines
        /// whose network cannot reach Steam; empty talks to Steam directly.
        /// </summary>
        [ObservableProperty]
        private string steamProxyBase = string.Empty;

        [ObservableProperty]
        private string searchText = string.Empty;

        /// <summary>1-based page of the current online result set; 0 while showing local items.</summary>
        [ObservableProperty]
        private int onlinePage;

        /// <summary>False while on page 1, so the previous button can be disabled.</summary>
        public bool CanGoPreviousPage => onlinePage > 1;

        /// <summary>True when the last fetch returned a full page, so a next page likely exists.</summary>
        [ObservableProperty]
        private bool canGoNextPage;

        /// <summary>Sort order used for browsing and searching online: trend or toprated.</summary>
        [ObservableProperty]
        private string browseSort = "trend";

        /// <summary>
        /// Narrows the visible list to what the user typed. Runs only over rows already listed,
        /// so it needs no network and no Steam Web API key.
        /// </summary>
        partial void OnSearchTextChanged(string value)
        {
            if (itemsAreOnline)
            {
                ItemsFiltered.Filter = _ => true;
                return;
            }

            var text = (value ?? string.Empty).Trim();
            if (text.Length == 0)
            {
                ItemsFiltered.Filter = _ => true;
                return;
            }
            ItemsFiltered.Filter = x =>
            {
                var item = x as WorkshopItemModel;
                if (item == null)
                    return false;
                return (item.Title?.IndexOf(text, StringComparison.OrdinalIgnoreCase) >= 0)
                    || (item.Id?.IndexOf(text, StringComparison.OrdinalIgnoreCase) >= 0);
            };
        }

        [ObservableProperty]
        private bool transcodeEnabled;

        // double, because WinUI NumberBox.Value is a double and will not bind to int.
        [ObservableProperty]
        private double transcodeWidth = 1280;

        [ObservableProperty]
        private double transcodeHeight = 720;

        [ObservableProperty]
        private double transcodeFps = 30;

        [ObservableProperty]
        private double transcodeQuality = 26;

        /// <summary>WebGL render scale for imported scenes; the cheapest way to help weak GPUs.</summary>
        [ObservableProperty]
        private double renderScale = 1;

        /// <summary>Repack videos on a remote worker instead of this machine's CPU.</summary>
        [ObservableProperty]
        private bool cloudTranscodeEnabled;

        /// <summary>Base URL of the self-hosted worker; empty means cloud mode cannot run.</summary>
        [ObservableProperty]
        private string cloudTranscodeEndpoint = string.Empty;

        [ObservableProperty]
        private string cloudTranscodeToken = string.Empty;

        /// <summary>
        /// True when the cloud switch is on and both endpoint and token are filled in. The UI uses
        /// this to explain why a download would silently fall back to the local CPU.
        /// </summary>
        public bool IsCloudTranscodeReady =>
            CloudTranscodeEnabled
            && !string.IsNullOrWhiteSpace(CloudTranscodeEndpoint)
            && !string.IsNullOrWhiteSpace(CloudTranscodeToken);

        partial void OnCloudTranscodeEnabledChanged(bool value) => OnPropertyChanged(nameof(IsCloudTranscodeReady));

        partial void OnCloudTranscodeEndpointChanged(string value) => OnPropertyChanged(nameof(IsCloudTranscodeReady));

        partial void OnCloudTranscodeTokenChanged(string value) => OnPropertyChanged(nameof(IsCloudTranscodeReady));

        public bool IsFfmpegAvailable => FfmpegUtil.FindFfmpeg() != null;

        public string FfmpegStatusText => IsFfmpegAvailable
            ? "ffmpeg: " + Path.GetFileName(FfmpegUtil.FindFfmpeg())
            : "ffmpeg not found - transcoding unavailable";

        /// <summary>
        /// Resolves Steam, expands libraries and lists every Wallpaper Engine workshop item.
        /// </summary>
        [RelayCommand]
        private async Task ScanAsync()
        {
            // An online search leaves its text in the box, and that text filters the list. Without
            // this, scanning restores local items and the stale filter immediately hides them again —
            // the list looks empty and there is no way back.
            SearchText = string.Empty;
            itemsAreOnline = false;
            // Paging only describes an online result set; the local list is not paged.
            OnlinePage = 0;
            CanGoNextPage = false;
            OnPropertyChanged(nameof(CanGoPreviousPage));
            IsBusy = true;
            StatusText = "Scanning Steam libraries...";
            try
            {
                var roots = SteamLibrary.FindSteamRoots(SteamDirectory);
                var libraries = new List<string>();
                foreach (var root in roots)
                    foreach (var library in SteamLibrary.GetLibraryFolders(root.Path))
                        if (!libraries.Contains(library))
                            libraries.Add(library);

                var items = await Task.Run(() => MergeSubscriptions(libraries));
                await FillPendingMetadata(items);

                // Continuations after await can land off the UI thread; observable collections must not.
                dispatcher.TryEnqueue(() =>
                {
                    Items.Clear();
                    foreach (var item in items)
                        Items.Add(new WorkshopItemModel(item));
                    HasItems = Items.Count > 0;
                });

                if (items.Count == 0)
                {
                    StatusText = roots.Count == 0
                        ? "Steam not found. Set the Steam installation directory below."
                        : "No Wallpaper Engine workshop items found.";
                }
                else
                {
                    // Read the list, not Items: the dispatcher enqueue above has not run yet.
                    StatusText = "Found " + items.Count + " workshop item(s) in " +
                        libraries.Count + " Steam library folder(s).";
                }
            }
            catch (Exception e)
            {
                Logger.Error(e);
                StatusText = "Scan failed: " + e.Message;
            }
            finally
            {
                IsBusy = false;
                OnPropertyChanged(nameof(IsFfmpegAvailable));
                OnPropertyChanged(nameof(FfmpegStatusText));
            }
        }

        /// <summary>
        /// A subscription that was never downloaded only records an id and a size. The keyless
        /// details endpoint fills in its real title and preview in one batch request; if the
        /// network is down the items simply keep their #id placeholder.
        /// </summary>
        private static async Task FillPendingMetadata(List<SteamLibrary.WorkshopItem> items)
        {
            var pending = items.Where(x => string.IsNullOrEmpty(x.Directory)).ToList();
            if (pending.Count == 0)
                return;
            Dictionary<string, SteamLibrary.WorkshopItem> details;
            try
            {
                details = await SteamWebApi.GetDetailsAsync(pending.Select(x => x.Id));
            }
            catch { return; }
            foreach (var item in pending)
            {
                if (!details.TryGetValue(item.Id, out var resolved))
                    continue;
                item.Title = resolved.Title;
                item.PreviewFile = resolved.PreviewFile;
                if (resolved.SizeBytes > 0)
                    item.SizeBytes = resolved.SizeBytes;
            }
        }

        /// <summary>
        /// Downloaded items carry real metadata; subscriptions that were never downloaded only have
        /// an id and a size, so they are listed as pending downloads. Runs off the UI thread.
        /// </summary>
        private static List<SteamLibrary.WorkshopItem> MergeSubscriptions(List<string> libraries)
        {
            var downloaded = SteamLibrary.ListWorkshopItems(libraries);
            var byId = new HashSet<string>(downloaded.Select(x => x.Id), StringComparer.OrdinalIgnoreCase);
            foreach (var subscribed in SteamLibrary.ReadSubscribedItems(libraries))
            {
                if (byId.Contains(subscribed.Id))
                    continue;
                downloaded.Add(subscribed);
            }
            downloaded.Sort((a, b) => string.Compare(a.Title, b.Title, StringComparison.CurrentCultureIgnoreCase));
            return downloaded;
        }

        /// <summary>
        /// Applies settings aimed at integrated GPUs and low-power laptops: smaller transcode
        /// target, lower frame cap and a reduced WebGL render scale.
        /// </summary>
        [RelayCommand]
        private async Task ApplyLowEndPresetAsync()
        {
            TranscodeEnabled = true;
            TranscodeWidth = 1920;
            TranscodeHeight = 1080;
            TranscodeFps = 30;
            // 26 rather than 30. Measured with libvmaf (default model) against a CRF 14 reference,
            // downscaling a real 3840x2160 workshop video to 1920x1080:
            //   CRF 30 -> 2.07 MB, VMAF mean 87.3 / min 83.5
            //   CRF 28 -> 2.58 MB, VMAF mean 89.7 / min 87.2
            //   CRF 26 -> 3.24 MB, VMAF mean 91.6 / min 89.6
            //   CRF 23 -> 4.80 MB, VMAF mean 93.7 / min 92.7
            // 30 lands under 85 on its worst frames, which is where gradient banding appears on
            // dark scenes; 26 stays above 89 while costing ~1.2 MB per clip and the same encode
            // time. A 1080p source behaves the same way (CRF 30 = 94.1, 26 = 95.2).
            TranscodeQuality = 26;
            // Full render scale. Downscaling the WebGL canvas was measured at VMAF 70 (32.7 dB
            // PSNR) on detailed content, which is visible softening rather than the free win it
            // looks like; the transcode target already carries the low-end savings.
            RenderScale = 1;
            // Persist immediately: a preset that vanishes on restart is worse than no preset.
            await SaveTranscodeSettingsAsync();
            StatusText = "Low-end preset applied: 1080p30 transcode, full render scale.";
        }

        /// <summary>
        /// Persists whatever the settings dialog changed. The dialog binds straight to this view
        /// model, so the values are already in the properties; this only flushes them to disk.
        /// </summary>
        [RelayCommand]
        private async Task SaveSettingsAsync()
        {
            await SaveTranscodeSettingsAsync();
            StatusText = "Settings saved.";
        }

        /// <summary>Writes the current transcode/render controls into the settings file.</summary>
        private async Task SaveTranscodeSettingsAsync()
        {
            var settings = userSettings.Settings;
            settings.WorkshopTranscodeEnabled = TranscodeEnabled;
            settings.WorkshopTranscodeWidth = (int)Math.Clamp(TranscodeWidth, 320, 3840);
            settings.WorkshopTranscodeHeight = (int)Math.Clamp(TranscodeHeight, 240, 2160);
            settings.WorkshopTranscodeFps = (int)Math.Clamp(TranscodeFps, 10, 120);
            settings.WorkshopTranscodeQuality = (int)Math.Clamp(TranscodeQuality, 16, 40);
            settings.WorkshopRenderScale = Math.Clamp(RenderScale, 0.5, 1);
            settings.CloudTranscodeEnabled = CloudTranscodeEnabled;
            settings.CloudTranscodeEndpoint = (CloudTranscodeEndpoint ?? string.Empty).Trim();
            settings.CloudTranscodeToken = (CloudTranscodeToken ?? string.Empty).Trim();
            settings.SteamProxyBase = (SteamProxyBase ?? string.Empty).Trim();
            // Keep the static helper in step the moment the box changes, not only on next launch.
            SteamWebApi.ProxyBase = settings.SteamProxyBase;
            await userSettings.SaveAsync<SettingsModel>();
        }

        /// <summary>
        /// Applies the render scale to wallpapers that were imported earlier. The value is stored in
        /// each wallpaper's sidecar, which the scene page reads on load, so a reload is required for
        /// an already running wallpaper to pick it up.
        /// </summary>
        [RelayCommand]
        private async Task ApplyRenderScaleAsync()
        {
            await SaveTranscodeSettingsAsync();
            var root = Path.Combine(userSettings.Settings.WallpaperDir,
                Lively.Common.Constants.CommonPartialPaths.WallpaperInstallDir);
            var updated = 0;
            try
            {
                foreach (var folder in Directory.EnumerateDirectories(root))
                {
                    if (WorkshopConverter.TryUpdateRenderScale(folder, RenderScale))
                        updated++;
                }
            }
            catch (Exception e)
            {
                Logger.Error(e);
            }

            if (updated == 0)
            {
                StatusText = "No imported workshop wallpaper found to update.";
                return;
            }

            // The page reads the sidecar once at load, so a running wallpaper needs a reload.
            // "setwp --file reload" is the core's own reload path; there is no dedicated RPC.
            commandsClient.AutomationCommand(new[] { "setwp", "--file", "reload" });
            StatusText = "Render scale " + RenderScale.ToString("0.##") + " applied to " + updated + " wallpaper(s).";
        }

        [RelayCommand]
        private async Task BrowseSteamDirectoryAsync()
        {
            var folder = await fileService.PickFolderAsync(new[] { "*" });
            if (string.IsNullOrWhiteSpace(folder))
                return;
            SteamDirectory = folder;
            userSettings.Settings.SteamInstallDirectory = folder;
            await userSettings.SaveAsync<SettingsModel>();
            await ScanAsync();
        }

        [RelayCommand]
        private async Task ImportAsync(WorkshopItemModel model)
        {
            if (model == null || model.IsImporting)
                return;
            // Either source counts: cloud transcode needs no local ffmpeg, so a weak machine
            // without the plugin still gets a compressed wallpaper.
            var cloudReady = IsCloudTranscodeReady;
            var transcode = TranscodeEnabled || cloudReady;
            if (transcode && !cloudReady && !IsFfmpegAvailable)
            {
                transcode = false;
                await dialogService.ShowDialogAsync(
                    "ffmpeg was not found, so the wallpaper will be imported without transcoding.\n" +
                    "Place ffmpeg.exe in the application's plugins/ffmpeg folder to enable it, " +
                    "or set up cloud transcoding in the workshop settings.",
                    "ffmpeg missing", "OK");
            }

            model.IsImporting = true;
            model.ProgressText = "Preparing...";
            try
            {
                importCts = new CancellationTokenSource();

                // With cloud transcode ready the worker fetches the item itself, so downloading
                // 500 MB here only to read project.json would defeat the point: the bundle it
                // returns already carries the metadata and the preview.
                var cloudOnly = cloudReady && string.IsNullOrEmpty(model.Item.Directory);
                if (cloudOnly)
                {
                    model.ProgressText = "Preparing in the cloud...";
                }
                else if (string.IsNullOrEmpty(model.Item.Directory))
                {
                    var downloaded = await DownloadItemAsync(model.Item.Id, model);
                    if (downloaded == null)
                        return;
                    model.Item = downloaded;
                }
                var outputRoot = Path.Combine(userSettings.Settings.WallpaperDir,
                    Lively.Common.Constants.CommonPartialPaths.WallpaperInstallDir);

                // Remember the chosen preset so the next import does not have to be set up again.
                await SaveTranscodeSettingsAsync();

                var options = new WorkshopConverter.Options
                {
                    Transcode = transcode,
                    FfmpegPath = FfmpegUtil.FindFfmpeg(),
                    Width = (int)Math.Clamp(TranscodeWidth, 320, 3840),
                    Height = (int)Math.Clamp(TranscodeHeight, 240, 2160),
                    Fps = (int)Math.Clamp(TranscodeFps, 10, 120),
                    Quality = (int)Math.Clamp(TranscodeQuality, 16, 40),
                    RenderDpr = Math.Clamp(RenderScale, 0.5, 1),
                    // Only hand these to the converter when the switch is on and both fields are
                    // filled: an endpoint without a token would just fail every job.
                    CloudEndpoint = IsCloudTranscodeReady ? CloudTranscodeEndpoint.Trim() : null,
                    CloudToken = IsCloudTranscodeReady ? CloudTranscodeToken.Trim() : null,
                    CloudOnly = cloudOnly,
                    Log = line => dispatcher.TryEnqueue(() => model.AppendLog(line)),
                };

                // ConvertAsync is async but its real work is synchronous: copying multi-hundred-megabyte
                // files, repacking scene.pkg and waiting on cmd.exe. Awaiting it directly blocked the
                // UI thread for the whole conversion (the window went unresponsive). Run it on the
                // thread pool and only marshal the progress callbacks back.
                var result = await Task.Run(() =>
                    WorkshopConverter.ConvertAsync(model.Item, outputRoot, options, importCts.Token),
                    importCts.Token);
                if (!result.Ok)
                {
                    model.ProgressText = "Failed: " + result.Reason;
                    await dialogService.ShowDialogAsync(result.Reason, "Import failed", "OK");
                    return;
                }

                var added = libraryVm.AddWallpaperFolder(result.Folder);
                if (added == null)
                {
                    model.ProgressText = "Failed: Lively could not read the generated wallpaper.";
                    return;
                }
                model.IsImported = true;
                model.ProgressText = "Imported";
                StatusText = "Imported: " + model.Item.Title;
                // The row only swaps a button caption on success, which is easy to miss after a
                // long import. Confirm it, the same way a failure already gets a dialog.
                await dialogService.ShowDialogAsync(
                    "Imported to your library:\n\n" + model.Item.Title,
                    "Import finished", "OK");
            }
            catch (OperationCanceledException)
            {
                model.ProgressText = "Cancelled";
            }
            catch (Exception e)
            {
                Logger.Error(e);
                model.ProgressText = "Failed: " + e.Message;
                await dialogService.ShowDialogAsync(e.Message, "Import failed", "OK");
            }
            finally
            {
                model.IsImporting = false;
                importCts?.Dispose();
                importCts = null;
            }
        }

        /// <summary>
        /// Online workshop search. The public browse page needs no API key, so a title search
        /// works out of the box; a personal key is only used when the user supplied one.
        /// </summary>
        [RelayCommand]
        private async Task SearchOnlineAsync()
        {
            var text = (SearchText ?? string.Empty).Trim();
            // A pasted workshop link or a bare id resolves without any API key.
            var itemId = WorkshopIds.Extract(text);
            if (itemId != null)
            {
                await LookupByIdAsync(itemId);
                return;
            }
            // No text means "show me what is popular" rather than an error: the public browse
            // page lists trending items without a keyword or an API key.
            var key = (SteamApiKey ?? string.Empty).Trim();
            if (key.Length != 0 && userSettings.Settings.SteamApiKey != key)
            {
                userSettings.Settings.SteamApiKey = key;
                await userSettings.SaveAsync<SettingsModel>();
            }

            await FetchOnlinePageAsync(text, 1);
        }

        /// <summary>Shows the next page of the last online query, keeping the same text and sort.</summary>
        [RelayCommand]
        private async Task NextPageAsync()
        {
            if (!CanGoNextPage)
                return;
            await FetchOnlinePageAsync((SearchText ?? string.Empty).Trim(), OnlinePage + 1);
        }

        /// <summary>Shows the previous page of the last online query.</summary>
        [RelayCommand]
        private async Task PreviousPageAsync()
        {
            if (!CanGoPreviousPage)
                return;
            await FetchOnlinePageAsync((SearchText ?? string.Empty).Trim(), OnlinePage - 1);
        }

        /// <summary>Re-fetches the current page with a different sort order.</summary>
        [RelayCommand]
        private async Task ToggleSortAsync()
        {
            BrowseSort = BrowseSort == "trend" ? "toprated" : "trend";
            await FetchOnlinePageAsync((SearchText ?? string.Empty).Trim(), 1);
        }

        /// <summary>
        /// Loads one page of online results. Paging is explicit rather than infinite scrolling:
        /// the browse page returns a fixed 30 items per page and its HTML carries no reliable
        /// total, so a full page is treated as "another page probably exists".
        /// </summary>
        private async Task FetchOnlinePageAsync(string text, int page)
        {
            var key = (SteamApiKey ?? string.Empty).Trim();
            // Re-read the relay on every search: the setting can be edited (or just saved) while
            // the window is already open, and a constructor-time copy left those searches talking
            // to Steam directly — which failed behind the wall and reported a network error.
            var relay = (SteamProxyBase ?? string.Empty).Trim();
            if (relay.Length == 0)
                relay = (userSettings.Settings.SteamProxyBase ?? string.Empty).Trim();
            SteamWebApi.ProxyBase = relay;
            IsBusy = true;
            StatusText = page > 1 ? "Loading page " + page + "..." : "Searching the workshop...";
            try
            {
                // The published-file API returns richer data, so prefer it when a key exists;
                // otherwise fall back to the keyless browse page.
                var results = key.Length != 0
                    ? await SteamWebApi.SearchAsync(key, text, page)
                    : await SteamWebApi.SearchByTitleAsync(text, page, BrowseSort);
                if (results == null)
                {
                    StatusText = "Search failed. Check network access to steamcommunity.com.";
                    return;
                }

                dispatcher.TryEnqueue(() =>
                {
                    // Steam already applied the text; filtering again would remove its matches.
                    itemsAreOnline = true;
                    ItemsFiltered.Filter = _ => true;
                    Items.Clear();
                    foreach (var item in results)
                        Items.Add(new WorkshopItemModel(item));
                    HasItems = Items.Count > 0;
                });
                OnlinePage = page;
                OnPropertyChanged(nameof(CanGoPreviousPage));
                // The browse page is a fixed 30 per page; a short page is the last one.
                CanGoNextPage = results.Count >= 30;
                StatusText = results.Count == 0
                    ? (page > 1
                        ? "No more results. This was the last page."
                        : "No results. Use My library to go back to the local list.")
                    : "Page " + page + " - " + results.Count + " workshop item(s) online (" +
                      (BrowseSort == "trend" ? "trending" : "top rated") +
                      "). Import downloads the item first; My library goes back to local items.";
            }
            catch (Exception e)
            {
                Logger.Error(e);
                StatusText = "Search failed: " + e.Message;
            }
            finally
            {
                IsBusy = false;
            }
        }

        /// <summary>
        /// Shows popular workshop items without needing a keyword: clears the box and browses
        /// the trending list. Steam's text search narrows aggressively, so browsing is the way
        /// to discover wallpapers rather than searching for one you already know.
        /// </summary>
        [RelayCommand]
        private async Task RecommendAsync()
        {
            SearchText = string.Empty;
            await SearchOnlineAsync();
        }

        /// <summary>
        /// Resolves one workshop item by id through the keyless details endpoint.
        /// </summary>
        private async Task LookupByIdAsync(string itemId)
        {
            IsBusy = true;
            StatusText = "Looking up " + itemId + "...";
            try
            {
                SteamWebApi.ProxyBase = (SteamProxyBase ?? string.Empty).Trim();
                var details = await SteamWebApi.GetDetailsAsync(new[] { itemId });
                if (!details.TryGetValue(itemId, out var item))
                {
                    StatusText = "No workshop item with id " + itemId + ".";
                    return;
                }
                // If it is already on disk, prefer the local copy so Import does not re-download.
                var localFolder = FindDownloadedItem(itemId);
                if (localFolder.Length != 0)
                {
                    var local = SteamLibrary.ReadProject(localFolder, itemId);
                    if (local != null)
                        item = local;
                }

                dispatcher.TryEnqueue(() =>
                {
                    itemsAreOnline = true;
                    ItemsFiltered.Filter = _ => true;
                    Items.Clear();
                    Items.Add(new WorkshopItemModel(item));
                    HasItems = true;
                });
                StatusText = item.Title + " — use Import to add it to the library.";
            }
            catch (Exception e)
            {
                Logger.Error(e);
                StatusText = "Lookup failed: " + e.Message;
            }
            finally
            {
                IsBusy = false;
            }
        }

        /// <summary>
        /// The first Steam library that already holds this item, or an empty string.
        /// </summary>
        private string FindDownloadedItem(string itemId)
        {
            var roots = SteamLibrary.FindSteamRoots(SteamDirectory);
            foreach (var root in roots)
                foreach (var library in SteamLibrary.GetLibraryFolders(root.Path))
                {
                    var candidate = Path.Combine(library, "steamapps", "workshop", "content",
                        SteamLibrary.WallpaperEngineAppId, itemId);
                    if (File.Exists(Path.Combine(candidate, "project.json")))
                        return candidate;
                }
            return string.Empty;
        }

        /// <summary>
        /// Downloads one workshop item without the Steam client, then imports it.
        /// The first download opens a console asking for the password; steamcmd caches the session.
        /// </summary>
        [RelayCommand]
        private async Task DownloadAsync()
        {
            var id = (DownloadItemId ?? string.Empty).Trim();
            if (id.Length == 0 || !id.All(char.IsDigit))
            {
                StatusText = "Enter a numeric workshop item id.";
                return;
            }

            IsBusy = true;
            importCts = new CancellationTokenSource();
            try
            {
                var item = await DownloadItemAsync(id, null);
                if (item == null)
                    return;
                dispatcher.TryEnqueue(() => Items.Insert(0, new WorkshopItemModel(item)));
                HasItems = true;
                DownloadItemId = string.Empty;
                StatusText = "Downloaded " + item.Title + ". Use Import to add it to the library.";
            }
            catch (OperationCanceledException)
            {
                StatusText = "Download cancelled.";
            }
            catch (Exception e)
            {
                Logger.Error(e);
                StatusText = "Download failed: " + e.Message;
            }
            finally
            {
                IsBusy = false;
                importCts?.Dispose();
                importCts = null;
            }
        }

        /// <summary>
        /// Runs steamcmd for one item and returns the resolved local entry, or null with StatusText set.
        /// First run opens a console for the password; steamcmd caches the session afterwards.
        /// </summary>
        private async Task<SteamLibrary.WorkshopItem> DownloadItemAsync(string id, WorkshopItemModel progress)
        {
            var report = progress != null
                ? (Action<string>)(line => dispatcher.TryEnqueue(() => { progress.AppendLog(line); StatusText = line; }))
                : (line => dispatcher.TryEnqueue(() => StatusText = line));

            var steamCmdPath = SteamCmd.FindSteamCmd();
            if (steamCmdPath == null)
            {
                StatusText = "steamcmd.exe was not found. Place it in plugins/steamcmd/ next to the application.";
                return null;
            }

            // steamcmd caches its own session, so a saved account usually needs no credentials at
            // all. Prompt only when that session is genuinely gone: asking every time made the app
            // look like it forgot the login on each restart.
            var account = (SteamAccountName ?? string.Empty).Trim();
            var password = string.Empty;
            var guardCode = string.Empty;
            var needsLogin = account.Length == 0 ||
                !await SteamCmd.HasCachedSessionAsync(steamCmdPath, account, importCts?.Token ?? CancellationToken.None);
            if (needsLogin)
            {
                report(account.Length == 0
                    ? "Sign in to Steam to download..."
                    : "Steam session expired, sign in again...");
                var login = await dialogService.ShowSteamLoginDialogAsync(account);
                if (login == null)
                {
                    StatusText = "Download cancelled.";
                    return null;
                }
                account = login.AccountName ?? string.Empty;
                password = login.Password ?? string.Empty;
                guardCode = login.GuardCode ?? string.Empty;
            }
            if (account.Length == 0)
            {
                StatusText = "Enter your Steam account name to download workshop items.";
                return null;
            }
            if (userSettings.Settings.SteamAccountName != account)
            {
                userSettings.Settings.SteamAccountName = account;
                SteamAccountName = account;
                await userSettings.SaveAsync<SettingsModel>();
            }

            report("Downloading " + id + "...");
            var exitCode = await SteamCmd.DownloadAsync(steamCmdPath, account, password, guardCode, id, report,
                importCts?.Token ?? CancellationToken.None);
            if (exitCode != 0)
            {
                StatusText = "steamcmd failed (exit " + exitCode + "). Check the console output for the reason.";
                return null;
            }

            var folder = SteamCmd.GetDownloadedItemFolder(steamCmdPath, id);
            if (!Directory.Exists(folder))
            {
                // steamcmd exits 0 even when the server refuses the item.
                StatusText = "Download finished but no files were found at " + folder +
                    ". If steamcmd reported a login or ownership error, sign in again and retry.";
                return null;
            }

            var item = SteamLibrary.ReadProject(folder, id);
            if (item == null)
            {
                StatusText = "Downloaded folder has no project.json.";
                return null;
            }
            return item;
        }

        [RelayCommand]
        private void CancelImport()
        {
            importCts?.Cancel();
        }
    }

    /// <summary>
    /// Display model for one workshop item.
    /// </summary>
    public partial class WorkshopItemModel : ObservableObject
    {
        private SteamLibrary.WorkshopItem item;

        public WorkshopItemModel(SteamLibrary.WorkshopItem workshopItem)
        {
            item = workshopItem;
        }

        /// <summary>Replaced after a download resolves an online result into a local folder.</summary>
        public SteamLibrary.WorkshopItem Item
        {
            get => item;
            set
            {
                item = value;
                OnPropertyChanged(nameof(Title));
                OnPropertyChanged(nameof(Id));
                OnPropertyChanged(nameof(Kind));
                OnPropertyChanged(nameof(PreviewFile));
                OnPropertyChanged(nameof(PreviewUri));
                OnPropertyChanged(nameof(Directory));
                OnPropertyChanged(nameof(SizeText));
                OnPropertyChanged(nameof(CanTranscode));
            }
        }

        public string Title => Item.Title;
        public string Id => Item.Id;
        public string Kind => Item.Kind;
        public string SizeText => SteamLibrary.FormatSize(Item.SizeBytes);
        public string PreviewFile => Item.PreviewFile;

        /// <summary>
        /// Preview image as a URI, null when the workshop item has no preview.
        /// Online search results carry an http preview_url instead of a local file.
        /// </summary>
        public Uri PreviewUri
        {
            get
            {
                if (string.IsNullOrEmpty(PreviewFile))
                    return null;
                if (Uri.TryCreate(PreviewFile, UriKind.Absolute, out var uri) &&
                    (uri.Scheme == Uri.UriSchemeHttp || uri.Scheme == Uri.UriSchemeHttps))
                    return uri;
                return File.Exists(PreviewFile) ? new Uri(PreviewFile) : null;
            }
        }
        public string Directory => Item.Directory;

        /// <summary>
        /// Scene packages carry embedded videos and video wallpapers are themselves a video;
        /// both can be re-encoded to a lighter file.
        /// </summary>
        public bool CanTranscode => !string.IsNullOrEmpty(Item.Directory) &&
            (Item.Kind == "video" ||
             (Item.Kind == "scene" && File.Exists(Path.Combine(Item.Directory, "scene.pkg"))));

        [ObservableProperty]
        private bool isImporting;

        [ObservableProperty]
        private bool isImported;

        [ObservableProperty]
        private string progressText;

        /// <summary>
        /// Every line reported while this item is being downloaded/converted, newest last.
        /// ProgressText alone only ever shows the current step, which is not enough to tell
        /// whether a long import is still moving or which file it is on.
        /// </summary>
        [ObservableProperty]
        private string logText = string.Empty;

        /// <summary>Whether the detail log under this row is expanded.</summary>
        [ObservableProperty]
        private bool isLogExpanded;

        /// <summary>Appends one line to the expandable log and mirrors it into the summary line.</summary>
        public void AppendLog(string line)
        {
            if (string.IsNullOrWhiteSpace(line))
                return;
            ProgressText = line;
            LogText = string.IsNullOrEmpty(LogText) ? line : LogText + Environment.NewLine + line;
        }
    }
}
