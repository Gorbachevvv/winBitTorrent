using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Text.Json.Nodes;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Controls.Primitives;
using Windows.ApplicationModel.DataTransfer;
using Windows.Storage;
using Windows.Storage.Pickers;
using WinBitTorrent.Core.Models;
using WinBitTorrent.Core.Services;
using WinBitTorrent.Services;
using WinBitTorrent.ViewModels;

namespace WinBitTorrent;

public sealed partial class AddTorrentWindow : Window
{
    private readonly MainViewModel _viewModel;
    private readonly List<string> _files;
    private readonly ObservableCollection<MetadataFileSelection> _metadataFiles = [];
    private readonly ObservableCollection<MetadataTreeNode> _visibleMetadataTree = [];
    private string? _metadataSource;
    private string? _metadataName;
    private JsonObject? _metadata;
    // XAML raises control events while InitializeComponent is still constructing the visual tree.
    // Handlers that coordinate several named controls must stay dormant until every control exists.
    private bool _viewReady;
    private bool _initialized;
    private bool _updatingPathControls;
    private string _defaultSavePath;
    private string _defaultDownloadPath = string.Empty;
    private bool _defaultUseDownloadPath;
    private string _manualSavePath;
    private string _manualDownloadPath = string.Empty;
    private bool _manualUseDownloadPath;
    private CancellationTokenSource? _previewLifetime;

    public AddTorrentWindow(IReadOnlyList<string> torrentFiles, IReadOnlyList<string> urls)
    {
        InitializeComponent();
        Title = Localizer.Get("WindowTitle_AddTorrent", "Add torrent");
        this.ConfigureOwned(1120, 720, minimumWidth: 860, minimumHeight: 580);
        _viewModel = App.Services.GetRequiredService<MainViewModel>();
        _files = torrentFiles.ToList();
        MetadataFilesTree.ItemsSource = _visibleMetadataTree;
        _defaultSavePath = DefaultDownloadsPath();
        _manualSavePath = _defaultSavePath;
        SavePathBox.Text = _defaultSavePath;
        SourcesBox.Text = string.Join(Environment.NewLine, torrentFiles.Concat(urls));
        RefreshFavoriteFolders();
        _viewReady = true;
        Activated += AddTorrentWindow_Activated;
        Activated += (_, args) =>
        {
            if (args.WindowActivationState != WindowActivationState.Deactivated)
                RefreshFavoriteFolders();
        };
        _viewModel.PropertyChanged += ViewModel_PropertyChanged;
        Closed += (_, _) => _viewModel.PropertyChanged -= ViewModel_PropertyChanged;
        Closed += (_, _) => _previewLifetime?.Cancel();
    }

    private List<FavoriteFolder> _favoriteFolders = [];

    private void RefreshFavoriteFolders()
    {
        var folders = ClientSettings.GetFavoriteFolders();
        if (_favoriteFolders.SequenceEqual(folders))
        {
            UpdateFavoriteFolderVisibility();
            return;
        }
        _favoriteFolders = folders;
        FavoriteFolderButtons.Children.Clear();
        foreach (var folder in folders)
        {
            var chip = new ToggleButton
            {
                Content = new TextBlock { Text = folder.Name, TextTrimming = TextTrimming.CharacterEllipsis },
                FontSize = 12, MaxWidth = 160, MinHeight = 26,
                Padding = new Thickness(10, 2, 10, 2), CornerRadius = new CornerRadius(13)
            };
            ToolTipService.SetToolTip(chip, folder.Path);
            Microsoft.UI.Xaml.Automation.AutomationProperties.SetName(chip, folder.Name);
            chip.Click += (_, _) =>
            {
                SavePathBox.Text = folder.Path;
                // A second click still selects this destination even when Text does not change.
                UpdateFavoriteFolderVisibility();
            };
            FavoriteFolderButtons.Children.Add(chip);
        }
        UpdateFavoriteFolderVisibility();
    }

    private void SavePath_Loaded(object sender, RoutedEventArgs args)
    {
        // Keep the native clear button accessible beside the overlaid favorite star.
        if (Microsoft.UI.Xaml.Media.VisualTreeHelper.GetChild(SavePathBox, 0) is FrameworkElement template
            && template.FindName("DeleteButton") is Button clear)
            clear.Margin = new Thickness(0, 0, 32, 0);
    }

    private void SavePath_TextChanged(object sender, TextChangedEventArgs args)
    {
        if (_viewReady)
            UpdateFavoriteFolderVisibility();
    }

    private static bool SameFolder(string left, string right)
    {
        if (left.StartsWith('/') && !left.StartsWith("//"))
            return left.TrimEnd('/') == right.TrimEnd('/');
        return string.Equals(Path.TrimEndingDirectorySeparator(left.Replace('/', '\\')),
            Path.TrimEndingDirectorySeparator(right.Replace('/', '\\')), StringComparison.OrdinalIgnoreCase);
    }

    private async void FavoriteStar_Click(object sender, RoutedEventArgs args)
    {
        var path = SavePathBox.Text.Trim();
        if (_favoriteFolders.Any(folder => SameFolder(folder.Path, path)))
        {
            try
            {
                var remaining = ClientSettings.GetFavoriteFolders();
                remaining.RemoveAll(folder => SameFolder(folder.Path, path));
                ClientSettings.SetValue(FavoriteFolder.SettingsKey, remaining);
                RefreshFavoriteFolders();
            }
            catch (Exception exception) { ShowError(exception); }
            return;
        }
        var leaf = path.TrimEnd('/', '\\').Split('/', '\\').Last();
        var name = new TextBox { Header = Localizer.Get("FavoriteFolders_Name", "Display name"), Text = leaf.Length > 0 ? leaf : path };
        var dialog = new ContentDialog
        {
            XamlRoot = SavePathBox.XamlRoot, RequestedTheme = SavePathBox.ActualTheme,
            Title = Localizer.Get("FavoriteFolders_Star", "Add folder to favorites"),
            Content = name, PrimaryButtonText = Localizer.Get("CommonAdd.Content", "Add"),
            CloseButtonText = Localizer.Get("CommonCancel.Content", "Cancel"), DefaultButton = ContentDialogButton.Primary
        };
        dialog.Opened += (_, _) => { name.Focus(FocusState.Programmatic); name.SelectAll(); };
        name.TextChanged += (_, _) => dialog.IsPrimaryButtonEnabled = !string.IsNullOrWhiteSpace(name.Text);
        if (await dialog.ShowAsync() != ContentDialogResult.Primary)
            return;
        try
        {
            var folders = ClientSettings.GetFavoriteFolders();
            if (!folders.Any(folder => SameFolder(folder.Path, path)))
            {
                folders.Add(new FavoriteFolder(name.Text.Trim(), path));
                ClientSettings.SetValue(FavoriteFolder.SettingsKey, folders);
            }
            RefreshFavoriteFolders();
        }
        catch (Exception exception) { ShowError(exception); }
    }

    private async void AddTorrentWindow_Activated(object sender, WindowActivatedEventArgs args)
    {
        Activated -= AddTorrentWindow_Activated;
        if (_viewModel.Api is null)
            return;

        _viewModel.PropertyChanged -= ViewModel_PropertyChanged;
        await InitializeFromApiAsync();
    }

    private async void ViewModel_PropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName is not nameof(MainViewModel.IsConnected) and not nameof(MainViewModel.Api)
            || _viewModel.Api is null)
            return;

        _viewModel.PropertyChanged -= ViewModel_PropertyChanged;
        await InitializeFromApiAsync();
    }

    private async Task InitializeFromApiAsync()
    {
        if (_initialized)
            return;
        _initialized = true;

        try
        {
            var preferences = await _viewModel.Api!.Application.GetPreferencesAsync();
            var savePath = StringPreference(preferences, "save_path");
            if (string.IsNullOrWhiteSpace(savePath))
                savePath = await _viewModel.Api.Application.GetDefaultSavePathAsync();

            _defaultSavePath = string.IsNullOrWhiteSpace(savePath) ? DefaultDownloadsPath() : savePath.Trim();
            _defaultDownloadPath = StringPreference(preferences, "temp_path")?.Trim() ?? string.Empty;
            _defaultUseDownloadPath = BooleanPreference(preferences, "temp_path_enabled");
            _manualSavePath = _defaultSavePath;
            _manualDownloadPath = _defaultDownloadPath;
            _manualUseDownloadPath = _defaultUseDownloadPath;

            _updatingPathControls = true;
            AutoTmmModeBox.SelectedIndex = BooleanPreference(preferences, "auto_tmm_enabled") ? 1 : 0;
            _updatingPathControls = false;
            ApplyPathMode(restoreManualValues: true);
        }
        catch (Exception exception)
        {
            // Metadata preview can still work even if this older/remote backend did not expose
            // preferences. Keep the safe local fallback visible and surface the real API error.
            ShowError(exception);
        }

        UpdateFavoriteFolderVisibility();
        if (ParseSources().FirstOrDefault() is { } source)
            await PreviewSourceAsync(source);
    }

    private void AutoTmmModeBox_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (!_viewReady || _updatingPathControls)
            return;

        if (AutoTmmModeBox.SelectedIndex == 1)
        {
            _manualSavePath = SavePathBox.Text;
            _manualDownloadPath = TempPathBox.Text;
            _manualUseDownloadPath = UseTempPathBox.IsOn;
            ApplyPathMode(restoreManualValues: false);
        }
        else
        {
            ApplyPathMode(restoreManualValues: true);
        }
    }

    private void CategoryBox_TextChanged(object sender, TextChangedEventArgs e)
    {
        if (_viewReady && !_updatingPathControls && AutoTmmModeBox.SelectedIndex == 1)
            ShowAutomaticPaths();
    }

    private void ApplyPathMode(bool restoreManualValues)
    {
        var automatic = AutoTmmModeBox.SelectedIndex == 1;
        _updatingPathControls = true;
        SavePathBox.IsEnabled = !automatic;
        SavePathBrowseButton.IsEnabled = !automatic;
        UpdateFavoriteFolderVisibility();
        UseTempPathBox.IsEnabled = !automatic;
        if (automatic)
        {
            ShowAutomaticPaths();
        }
        else if (restoreManualValues)
        {
            SavePathBox.Text = string.IsNullOrWhiteSpace(_manualSavePath) ? _defaultSavePath : _manualSavePath;
            TempPathBox.Text = _manualDownloadPath;
            UseTempPathBox.IsOn = _manualUseDownloadPath;
            UpdateDownloadPathEditors();
        }
        _updatingPathControls = false;
    }

    private void UpdateFavoriteFolderVisibility()
    {
        var path = SavePathBox.Text.Trim();
        var selectedIndex = _favoriteFolders.FindIndex(folder => SameFolder(folder.Path, path));
        for (var index = 0; index < FavoriteFolderButtons.Children.Count; index++)
            ((ToggleButton)FavoriteFolderButtons.Children[index]).IsChecked = index == selectedIndex;
        var saved = selectedIndex >= 0;
        FavoriteStarIcon.Glyph = saved ? "\uE735" : "\uE734";
        FavoriteStar.IsEnabled = path.Length > 0 && AutoTmmModeBox.SelectedIndex != 1;
        var label = saved ? Localizer.Get("FavoriteFolders_Remove", "Remove folder from favorites")
            : Localizer.Get("FavoriteFolders_Star", "Add folder to favorites");
        ToolTipService.SetToolTip(FavoriteStar, label);
        Microsoft.UI.Xaml.Automation.AutomationProperties.SetName(FavoriteStar, label);
        FavoriteFolderStrip.Visibility = FavoriteFolderButtons.Children.Count > 0 && AutoTmmModeBox.SelectedIndex != 1
            ? Visibility.Visible : Visibility.Collapsed;
    }

    private void ShowAutomaticPaths()
    {
        var category = CategoryBox.Text.Trim();
        SavePathBox.Text = ResolveAutomaticSavePath(category);
        var hasCategoryDownloadPath = false;
        var categoryDownloadPath = _defaultDownloadPath;
        if (category.Length > 0
            && _viewModel.Categories.TryGetValue(category, out var categoryOptions)
            && !string.IsNullOrWhiteSpace(categoryOptions.DownloadPath))
        {
            hasCategoryDownloadPath = true;
            categoryDownloadPath = categoryOptions.DownloadPath;
        }
        TempPathBox.Text = categoryDownloadPath;
        UseTempPathBox.IsOn = hasCategoryDownloadPath
            || (_defaultUseDownloadPath && !string.IsNullOrWhiteSpace(categoryDownloadPath));
        UpdateDownloadPathEditors();
    }

    private string ResolveAutomaticSavePath(string category)
    {
        if (string.IsNullOrWhiteSpace(category))
            return _defaultSavePath;

        if (_viewModel.Categories.TryGetValue(category, out var options)
            && !string.IsNullOrWhiteSpace(options.SavePath))
        {
            return IsAbsoluteServerPath(options.SavePath)
                ? options.SavePath
                : CombineServerPath(_defaultSavePath, options.SavePath);
        }

        var separator = category.LastIndexOf('/');
        var parent = separator < 0 ? string.Empty : category[..separator];
        var leaf = separator < 0 ? category : category[(separator + 1)..];
        return string.IsNullOrWhiteSpace(leaf)
            ? ResolveAutomaticSavePath(parent)
            : CombineServerPath(ResolveAutomaticSavePath(parent), leaf);
    }

    private static bool IsAbsoluteServerPath(string path)
        => path.StartsWith("/", StringComparison.Ordinal)
            || path.StartsWith("\\\\", StringComparison.Ordinal)
            || (path.Length >= 3 && char.IsLetter(path[0]) && path[1] == ':' && path[2] is '\\' or '/');

    private static string CombineServerPath(string parent, string child)
    {
        if (string.IsNullOrWhiteSpace(parent))
            return child;
        var separator = parent.Contains('\\') && !parent.Contains('/') ? '\\' : '/';
        return $"{parent.TrimEnd('\\', '/')}{separator}{child.TrimStart('\\', '/')}";
    }

    private static string? StringPreference(JsonObject preferences, string key)
        => preferences[key] is JsonValue value && value.TryGetValue<string>(out var text) ? text : null;

    private static bool BooleanPreference(JsonObject preferences, string key)
        => preferences[key] is JsonValue value && value.TryGetValue<bool>(out var enabled) && enabled;

    private async void Browse_Click(object sender, RoutedEventArgs e)
    {
        var picker = new FileOpenPicker { SuggestedStartLocation = PickerLocationId.Downloads };
        picker.FileTypeFilter.Add(".torrent");
        WinRT.Interop.InitializeWithWindow.Initialize(picker, WinRT.Interop.WindowNative.GetWindowHandle(this));
        var picked = await picker.PickMultipleFilesAsync();
        var added = AddTorrentFiles(picked.OfType<StorageFile>());
        if (added.FirstOrDefault() is { } source)
            await PreviewSourceAsync(source);
    }

    private async void SavePathBrowse_Click(object sender, RoutedEventArgs e)
        => await BrowseFolderAsync(SavePathBox);

    private async void TempPathBrowse_Click(object sender, RoutedEventArgs e)
        => await BrowseFolderAsync(TempPathBox);

    private async Task BrowseFolderAsync(TextBox target)
    {
        var picker = new FolderPicker { SuggestedStartLocation = PickerLocationId.Downloads };
        picker.FileTypeFilter.Add("*");
        WinRT.Interop.InitializeWithWindow.Initialize(picker, WinRT.Interop.WindowNative.GetWindowHandle(this));
        var folder = await picker.PickSingleFolderAsync();
        if (folder is not null)
            target.Text = folder.Path;
    }

    private void UseTempPath_Checked(object sender, RoutedEventArgs e)
    {
        if (_viewReady && !_updatingPathControls)
            UpdateDownloadPathEditors();
    }

    private void UpdateDownloadPathEditors()
    {
        var enabled = AutoTmmModeBox.SelectedIndex != 1 && UseTempPathBox.IsOn;
        TempPathBox.IsEnabled = enabled;
        TempPathBrowseButton.IsEnabled = enabled;
    }

    private async void Preview_Click(object sender, RoutedEventArgs e)
    {
        if (ParseSources().FirstOrDefault() is { } source)
            await PreviewSourceAsync(source);
    }

    private async Task PreviewSourceAsync(string source)
    {
        if (_viewModel.Api is null || !PreviewButton.IsEnabled)
            return;

        _previewLifetime?.Cancel();
        _previewLifetime?.Dispose();
        _previewLifetime = new CancellationTokenSource();
        var cancellationToken = _previewLifetime.Token;

        PreviewButton.IsEnabled = false;
        SetPreviewBusy(true);
        MetadataSummary.Text = Localizer.Get("AddTorrent_LoadingMetadata", "Loading torrent metadata…");
        ErrorBar.IsOpen = false;
        try
        {
            var metadata = IsRemoteSource(source)
                ? await _viewModel.Api.Torrents.FetchMetadataAsync(source, cancellationToken)
                : await _viewModel.Api.Torrents.ParseMetadataAsync(source, cancellationToken);
            PopulateMetadata(source, metadata);
            MetadataText.Text = metadata.ToJsonString(new() { WriteIndented = true });
        }
        catch (OperationCanceledException)
        {
            // Either the user pressed Stop or the window is closing; a newer preview owns the UI now.
            if (cancellationToken == _previewLifetime?.Token)
                MetadataSummary.Text = Localizer.Get("AddTorrent_MetadataCancelled", "Metadata loading stopped.");
        }
        catch (Exception exception)
        {
            _metadataSource = null;
            _metadataName = null;
            _metadata = null;
            _metadataFiles.Clear();
            ClearMetadataTree();
            ClearTorrentInfo();
            MetadataSummary.Text = Localizer.Get("AddTorrent_MetadataFailed", "Torrent metadata could not be loaded.");
            ShowError(exception);
        }
        finally
        {
            PreviewButton.IsEnabled = true;
            SetPreviewBusy(false);
        }
    }

    private void SetPreviewBusy(bool busy)
    {
        MetadataProgress.IsActive = busy;
        MetadataProgress.Visibility = busy ? Visibility.Visible : Visibility.Collapsed;
        StopPreviewButton.Visibility = busy ? Visibility.Visible : Visibility.Collapsed;
    }

    private void StopPreview_Click(object sender, RoutedEventArgs e) => _previewLifetime?.Cancel();

    private async void Add_Click(object sender, RoutedEventArgs e)
    {
        var sources = ParseSources();
        var files = sources.Where(File.Exists).Concat(_files).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
        var urls = sources.Where(source => !File.Exists(source)).ToList();
        if (files.Count == 0 && urls.Count == 0)
        {
            ShowError(new InvalidOperationException(Localizer.Get("AddTorrent_SourceRequired", "Add at least one .torrent file, URL, or magnet link.")));
            return;
        }

        var automatic = AutoTmmModeBox.SelectedIndex == 1;
        if (!automatic && string.IsNullOrWhiteSpace(SavePathBox.Text))
        {
            ShowError(new InvalidOperationException(Localizer.Get("AddTorrent_SavePathRequired", "Select a save path.")));
            return;
        }
        if (!automatic && UseTempPathBox.IsOn && string.IsNullOrWhiteSpace(TempPathBox.Text))
        {
            ShowError(new InvalidOperationException(Localizer.Get("AddTorrent_DownloadPathRequired", "Select a path for incomplete torrent data.")));
            return;
        }

        AddButton.IsEnabled = false;
        try
        {
            int? downloadLimit = double.IsNaN(DownloadLimitBox.Value) || DownloadLimitBox.Value <= 0 ? null : checked((int)DownloadLimitBox.Value * 1024);
            int? uploadLimit = double.IsNaN(UploadLimitBox.Value) || UploadLimitBox.Value <= 0 ? null : checked((int)UploadLimitBox.Value * 1024);
            var requestedFilePriorities = GetRequestedFilePriorities(files, urls);
            var request = CreateAddRequest(files, urls, uploadLimit, downloadLimit);
            var previewSource = _metadataSource;
            var priorityHashes = _metadata is null ? null : TorrentIdentity.FromMetadata(_metadata);

            var pendingFiles = files.ToList();
            var pendingUrls = urls.Distinct(StringComparer.Ordinal).ToList();
            foreach (var duplicate in FindDuplicateSources(pendingFiles, pendingUrls))
            {
                if (duplicate.IsFile)
                    pendingFiles.RemoveAll(file => file.Equals(duplicate.Source, StringComparison.OrdinalIgnoreCase));
                else
                    pendingUrls.RemoveAll(url => url.Equals(duplicate.Source, StringComparison.Ordinal));

                if (duplicate.Existing.Model.IsPrivate)
                {
                    await TorrentDuplicateChecker.ShowPrivateDuplicateAsync(Root.XamlRoot, duplicate.Existing.Name);
                    continue;
                }

                if (await TorrentDuplicateChecker.AskToMergeDuplicateAsync(Root.XamlRoot, duplicate.Existing.Name))
                    await TorrentDuplicateChecker.MergeDuplicateAsync(_viewModel, duplicate.IsFile, duplicate.Source);
            }

            if (requestedFilePriorities is not null)
            {
                // A preview shows one torrent even when other sources were supplied.
                var previewFiles = pendingFiles.Where(file => string.Equals(file, previewSource, StringComparison.OrdinalIgnoreCase)).ToArray();
                var previewUrls = pendingUrls.Where(url => string.Equals(url, previewSource, StringComparison.Ordinal)).ToArray();
                if (previewFiles.Length + previewUrls.Length == 1)
                {
                    var previewRequest = request with { TorrentFiles = previewFiles, Urls = previewUrls };
                    if (_viewModel.CanUseLocalFiles && priorityHashes is { Count: > 0 })
                    {
                        previewRequest = previewRequest with
                        {
                            FilePriorities = requestedFilePriorities, FilePriorityInfoHashes = priorityHashes.ToArray()
                        };
                        await _viewModel.AddAsync(previewFiles, previewUrls, previewRequest);
                    }
                    else
                    {
                        var api = _viewModel.Api;
                        var hashes = ResolveAddedTorrentHashes(previewFiles, previewUrls);
                        await _viewModel.AddAsync(previewFiles, previewUrls, previewRequest with { StartTorrent = false });
                        if (!ReferenceEquals(api, _viewModel.Api))
                            throw new InvalidOperationException(Localizer.Get("AddTorrent_PriorityTorrentNotFound", "The torrent was added, but its file list is not available yet."));
                        await ApplyAddedFilePrioritiesAsync(hashes, requestedFilePriorities, request.StartTorrent);
                    }
                    RememberSourceFiles(previewFiles);
                    pendingFiles.RemoveAll(file => string.Equals(file, previewSource, StringComparison.OrdinalIgnoreCase));
                    pendingUrls.RemoveAll(url => string.Equals(url, previewSource, StringComparison.Ordinal));
                }
            }
            if (pendingFiles.Count > 0 || pendingUrls.Count > 0)
            {
                await _viewModel.AddAsync(pendingFiles, pendingUrls, request with { TorrentFiles = pendingFiles, Urls = pendingUrls });
                RememberSourceFiles(pendingFiles);
            }
            Close();
        }
        catch (Exception exception)
        {
            ShowError(exception);
        }
        finally
        {
            AddButton.IsEnabled = true;
        }
    }

    private IEnumerable<string> ParseSources()
        => SourcesBox.Text.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);

    // Lets the delete dialog later offer to remove the same .torrent file this torrent was added
    // from - qBittorrent itself never records that path once the torrent exists. The hash is
    // computed locally from the file's own bytes rather than trusted from qBittorrent's response,
    // so this works the same way for every file regardless of how the add itself was reported.
    private static void RememberSourceFiles(IReadOnlyList<string> files)
    {
        foreach (var file in files)
        {
            try
            {
                var hashes = TorrentIdentity.FromTorrentFile(file);
                TorrentSourceFileStore.Record(hashes, file);
            }
            catch (Exception exception) when (exception is IOException or InvalidDataException or UnauthorizedAccessException)
            {
                // A file that cannot be re-read or parsed just does not get tracked; the add
                // itself already succeeded and must not be rolled back over this.
            }
        }
    }

    private TorrentAddRequest CreateAddRequest(
        IReadOnlyList<string> files,
        IReadOnlyList<string> urls,
        int? uploadLimit,
        int? downloadLimit)
    {
        var automatic = AutoTmmModeBox.SelectedIndex == 1;
        var useDownloadPath = !automatic && UseTempPathBox.IsOn;
        return new(
            urls,
            files,
            automatic ? null : NullIfWhiteSpace(SavePathBox.Text),
            DownloadPath: useDownloadPath ? NullIfWhiteSpace(TempPathBox.Text) : null,
            UseDownloadPath: automatic ? null : useDownloadPath,
            Category: NullIfWhiteSpace(CategoryBox.Text),
            Tags: NullIfWhiteSpace(TagsBox.Text),
            StartTorrent: StartBox.IsChecked == true,
            SequentialDownload: SequentialBox.IsOn,
            FirstLastPiecePriority: FirstLastBox.IsOn,
            AutomaticTorrentManagement: automatic,
            SkipChecking: SkipCheckingBox.IsOn,
            UploadLimit: uploadLimit,
            DownloadLimit: downloadLimit);
    }

    private IReadOnlyDictionary<int, int>? GetRequestedFilePriorities(IReadOnlyList<string> files, IReadOnlyList<string> urls)
    {
        if (_metadataFiles.Count == 0 || !IsMetadataSource(files, urls))
            return null;

        var priorities = _metadataFiles.Where(static file => file.Priority != 1)
            .ToDictionary(static file => file.Index, static file => file.Priority);
        return priorities.Count > 0 ? priorities : null;
    }

    private async Task ApplyAddedFilePrioritiesAsync(
        IReadOnlySet<string> hashes,
        IReadOnlyDictionary<int, int> priorities,
        bool startAfterApplying)
    {
        var api = _viewModel.Api
            ?? throw new InvalidOperationException(Localizer.Get("Connection_NotConnected", "Not connected to a torrent backend."));
        TorrentRowViewModel? torrent = null;
        for (var attempt = 0; attempt < 24 && torrent is null; attempt++)
        {
            if (!ReferenceEquals(api, _viewModel.Api))
                break;
            torrent = _viewModel.FindDuplicateTorrent(hashes);
            if (torrent is null)
                await Task.Delay(250);
        }
        if (torrent is null)
            throw new InvalidOperationException(Localizer.Get("AddTorrent_PriorityTorrentNotFound", "The torrent was added, but its file list is not available yet."));

        IReadOnlyList<TorrentFile> torrentFiles = [];
        for (var attempt = 0; attempt < 24; attempt++)
        {
            torrentFiles = await api.Torrents.GetFilesAsync(torrent.Hash);
            if (torrentFiles.Count > 0)
                break;
            await Task.Delay(250);
        }
        var available = torrentFiles.Where(static file => !file.IsPadding).Select(static file => file.Index).ToHashSet();
        if (!priorities.Keys.All(available.Contains))
            throw new InvalidOperationException(Localizer.Get("AddTorrent_PriorityFilesUnavailable", "The torrent was added, but the backend did not return a compatible file list for applying priorities."));

        foreach (var group in priorities.GroupBy(static item => item.Value))
        {
            await api.Torrents.SetFilePriorityAsync(
                torrent.Hash, group.Select(static item => item.Key), group.Key);
        }

        for (var attempt = 0; attempt < 12; attempt++)
        {
            var applied = await api.Torrents.GetFilesAsync(torrent.Hash);
            var appliedPriorities = applied.ToDictionary(static file => file.Index, static file => file.Priority);
            if (priorities.All(item => appliedPriorities.TryGetValue(item.Key, out var priority) && priority == item.Value))
            {
                if (startAfterApplying)
                    await api.Torrents.ExecuteAsync(TorrentCommand.Start, torrent.Hash);
                return;
            }
            await Task.Delay(200);
        }

        throw new InvalidOperationException(Localizer.Get("AddTorrent_PriorityVerificationFailed", "The torrent was added, but the backend did not apply all selected file priorities."));
    }

    private IReadOnlySet<string> ResolveAddedTorrentHashes(IReadOnlyList<string> files, IReadOnlyList<string> urls)
    {
        var result = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        if (_metadata is not null && IsMetadataSource(files, urls))
            result.UnionWith(TorrentIdentity.FromMetadata(_metadata));
        if (files.FirstOrDefault() is { } file)
            result.UnionWith(TorrentIdentity.FromTorrentFile(file));
        if (urls.FirstOrDefault() is { } url)
            result.UnionWith(TorrentIdentity.FromMagnet(url));
        return result;
    }

    private IReadOnlyList<DuplicateSource> FindDuplicateSources(
        IReadOnlyList<string> files,
        IReadOnlyList<string> urls)
    {
        var duplicates = new List<DuplicateSource>();
        foreach (var file in files)
        {
            IReadOnlySet<string> hashes;
            try
            {
                hashes = TorrentIdentity.FromTorrentFile(file);
            }
            catch
            {
                hashes = IsMetadataSource([file], []) && _metadata is not null
                    ? TorrentIdentity.FromMetadata(_metadata)
                    : new HashSet<string>();
            }

            if (_viewModel.FindDuplicateTorrent(hashes) is { } existing)
                duplicates.Add(new DuplicateSource(file, true, existing));
        }

        foreach (var url in urls)
        {
            var hashes = TorrentIdentity.FromMagnet(url);
            if (hashes.Count == 0 && IsMetadataSource([], [url]) && _metadata is not null)
                hashes = TorrentIdentity.FromMetadata(_metadata);
            if (_viewModel.FindDuplicateTorrent(hashes) is { } existing)
                duplicates.Add(new DuplicateSource(url, false, existing));
        }

        return duplicates;
    }

    private void PopulateMetadata(string source, JsonObject metadata)
    {
        _metadataSource = source;
        _metadata = metadata;
        _metadataFiles.Clear();

        var info = metadata["info"] as JsonObject ?? metadata;
        if ((info["files"] ?? metadata["files"]) is JsonArray files)
        {
            for (var index = 0; index < files.Count; index++)
            {
                if (files[index] is not JsonObject file) continue;
                var path = MetadataPath(file["path"] ?? file["name"]);
                var length = MetadataLength(file["length"] ?? file["size"]);
                var fileIndex = file["index"] is JsonValue value && value.TryGetValue<int>(out var explicitIndex) ? explicitIndex : index;
                _metadataFiles.Add(new MetadataFileSelection(fileIndex, path, length));
            }
        }

        var name = MetadataPath(info["name"] ?? metadata["name"]);
        if (name == "(unnamed)")
            name = Path.GetFileName(source);
        _metadataName = name;
        var totalLength = MetadataLength(info["length"] ?? info["size"]);
        if (totalLength <= 0)
            totalLength = _metadataFiles.Sum(static file => file.Length);
        if (_metadataFiles.Count == 0 && totalLength > 0)
            _metadataFiles.Add(new MetadataFileSelection(0, name, totalLength));
        RefreshVisibleMetadataFiles();
        TorrentNameText.Text = name;
        TorrentSummaryText.Text = $"{ValueFormatter.Size(totalLength)} · {_metadataFiles.Count} {(_metadataFiles.Count == 1 ? Localizer.Get("AddTorrent_File", "file") : Localizer.Get("AddTorrent_Files", "files"))}";
        TorrentDateText.Text = MetadataDate(metadata["creation date"] ?? metadata["creation_date"] ?? info["creation date"] ?? info["creation_date"]);
        TorrentHashV1Text.Text = MetadataNodeText(metadata["infohash_v1"] ?? metadata["hash"] ?? metadata["info_hash"] ?? info["infohash_v1"]);
        TorrentHashV2Text.Text = MetadataNodeText(metadata["infohash_v2"] ?? info["infohash_v2"]);
        TorrentCommentText.Text = MetadataNodeText(metadata["comment"] ?? info["comment"]);
        MetadataSummary.Text = Localizer.Get(
            "AddTorrent_MetadataReady",
            "Metadata loaded. Select the files to download.");
    }

    private bool IsMetadataSource(IReadOnlyList<string> files, IReadOnlyList<string> urls)
    {
        if (string.IsNullOrWhiteSpace(_metadataSource))
            return false;
        return files.Any(file => string.Equals(file, _metadataSource, StringComparison.OrdinalIgnoreCase))
            || urls.Any(url => string.Equals(url, _metadataSource, StringComparison.Ordinal));
    }

    private void FilesFilter_TextChanged(object sender, TextChangedEventArgs e) => RefreshVisibleMetadataFiles();

    private void RefreshVisibleMetadataFiles()
    {
        var filter = FilesFilterBox.Text?.Trim();
        IEnumerable<MetadataFileSelection> visibleFiles = string.IsNullOrWhiteSpace(filter)
            || (_metadataName?.Contains(filter, StringComparison.CurrentCultureIgnoreCase) ?? false)
            ? _metadataFiles
            : _metadataFiles
                .Where(file => file.Path.Contains(filter, StringComparison.CurrentCultureIgnoreCase))
                .ToList();

        ClearMetadataTree();
        foreach (var root in MetadataTreeBuilder.Build(_metadataName, visibleFiles))
            _visibleMetadataTree.Add(root);
    }

    private void ClearMetadataTree()
    {
        foreach (var node in _visibleMetadataTree)
            node.Dispose();
        _visibleMetadataTree.Clear();
    }

    private static string MetadataPath(JsonNode? node)
    {
        if (node is JsonValue value && value.TryGetValue<string>(out var text) && !string.IsNullOrWhiteSpace(text))
            return text;
        if (node is JsonArray parts)
        {
            var path = string.Join('/', parts
                .Select(static part => part is JsonValue value && value.TryGetValue<string>(out var text) ? text : null)
                .Where(static part => !string.IsNullOrWhiteSpace(part)));
            if (!string.IsNullOrWhiteSpace(path))
                return path;
        }
        return "(unnamed)";
    }

    private static long MetadataLength(JsonNode? node)
    {
        if (node is not JsonValue value)
            return 0;
        if (value.TryGetValue<long>(out var longValue))
            return longValue;
        if (value.TryGetValue<int>(out var intValue))
            return intValue;
        return value.TryGetValue<double>(out var doubleValue) ? checked((long)doubleValue) : 0;
    }

    private static string MetadataNodeText(JsonNode? node)
    {
        if (node is JsonValue value)
        {
            if (value.TryGetValue<string>(out var text) && !string.IsNullOrWhiteSpace(text))
                return text;
            if (value.TryGetValue<long>(out var longValue))
                return longValue.ToString();
        }

        return NotAvailable();
    }

    private static string MetadataDate(JsonNode? node)
    {
        if (node is JsonValue value)
        {
            if (value.TryGetValue<long>(out var unixSeconds) && unixSeconds > 0)
                return DateTimeOffset.FromUnixTimeSeconds(unixSeconds).LocalDateTime.ToString("g");
            if (value.TryGetValue<string>(out var text) && !string.IsNullOrWhiteSpace(text))
                return text;
        }

        return NotAvailable();
    }

    private void ClearTorrentInfo()
    {
        TorrentNameText.Text = "—";
        TorrentSummaryText.Text = Localizer.Get("AddTorrent_MetadataNotLoaded", "Metadata not loaded");
        TorrentDateText.Text = string.Empty;
        TorrentHashV1Text.Text = string.Empty;
        TorrentHashV2Text.Text = string.Empty;
        TorrentCommentText.Text = string.Empty;
    }

    private static string NotAvailable() => Localizer.Get("CommonNotAvailable", "N/A");

    private static string DefaultDownloadsPath()
    {
        var userProfile = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        return string.IsNullOrWhiteSpace(userProfile)
            ? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Personal), "Downloads")
            : Path.Combine(userProfile, "Downloads");
    }

    private static bool IsRemoteSource(string source)
        => Uri.TryCreate(source, UriKind.Absolute, out var uri) && !uri.IsFile;

    private void Root_DragOver(object sender, DragEventArgs e)
    {
        if (!e.DataView.Contains(StandardDataFormats.StorageItems))
            return;

        e.AcceptedOperation = DataPackageOperation.Copy;
        e.DragUIOverride.Caption = "Add torrent files";
        e.DragUIOverride.IsCaptionVisible = true;
        TorrentDropOverlay.Visibility = Visibility.Visible;
        e.Handled = true;
    }

    private void Root_DragLeave(object sender, DragEventArgs e)
        => TorrentDropOverlay.Visibility = Visibility.Collapsed;

    private async void Root_Drop(object sender, DragEventArgs e)
    {
        TorrentDropOverlay.Visibility = Visibility.Collapsed;
        if (!e.DataView.Contains(StandardDataFormats.StorageItems))
            return;

        var deferral = e.GetDeferral();
        try
        {
            var items = await e.DataView.GetStorageItemsAsync();
            var added = AddTorrentFiles(items.OfType<StorageFile>());
            if (added.FirstOrDefault() is { } source)
                await PreviewSourceAsync(source);
        }
        finally
        {
            deferral.Complete();
        }
    }

    private List<string> AddTorrentFiles(IEnumerable<StorageFile> files)
    {
        var added = files
            .Where(static file => file.FileType.Equals(".torrent", StringComparison.OrdinalIgnoreCase))
            .Select(static file => file.Path)
            .Where(path => !_files.Contains(path, StringComparer.OrdinalIgnoreCase))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();
        _files.AddRange(added);
        SourcesBox.Text = string.Join(Environment.NewLine, ParseSources().Concat(_files).Distinct(StringComparer.OrdinalIgnoreCase));
        return added;
    }

    private void SelectAll_Click(object sender, RoutedEventArgs e) => SetAllMetadataFiles(true);
    private void SelectNone_Click(object sender, RoutedEventArgs e) => SetAllMetadataFiles(false);

    private void MetadataFileCheckBox_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not CheckBox { Tag: MetadataTreeNode node } checkBox)
            return;

        var newValue = node.IsChecked != true;
        checkBox.IsChecked = newValue;
        node.IsChecked = newValue;
    }

    private void SetAllMetadataFiles(bool selected)
    {
        foreach (var file in _metadataFiles)
            file.IsSelected = selected;
    }

    private static string? NullIfWhiteSpace(string value) => string.IsNullOrWhiteSpace(value) ? null : value.Trim();
    private void ShowError(Exception exception) { ErrorBar.Message = exception.Message; ErrorBar.IsOpen = true; }
    private void Cancel_Click(object sender, RoutedEventArgs e) => Close();

    private sealed record DuplicateSource(string Source, bool IsFile, TorrentRowViewModel Existing);
}

public sealed class MetadataFileSelection(int index, string path, long length) : INotifyPropertyChanged
{
    private static readonly int[] PriorityValues = [0, 1, 6, 7];
    private int _priorityIndex = 1;

    public int Index { get; } = index;
    public string Path { get; } = path;
    public long Length { get; } = length;
    public string SizeText => ValueFormatter.Size(Length);
    public int Priority => PriorityValues[Math.Clamp(_priorityIndex, 0, PriorityValues.Length - 1)];

    public int PriorityIndex
    {
        get => _priorityIndex;
        set
        {
            var index = Math.Clamp(value, 0, PriorityValues.Length - 1);
            if (_priorityIndex == index)
                return;

            _priorityIndex = index;
            OnPropertyChanged(nameof(PriorityIndex));
            OnPropertyChanged(nameof(Priority));
            OnPropertyChanged(nameof(IsSelected));
        }
    }

    public bool IsSelected
    {
        get => PriorityIndex > 0;
        set
        {
            if (value == IsSelected)
                return;
            PriorityIndex = value ? 1 : 0;
        }
    }

    public event PropertyChangedEventHandler? PropertyChanged;

    private void OnPropertyChanged(string propertyName)
        => PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(propertyName));
}

public sealed class MetadataTreeNode : INotifyPropertyChanged, IDisposable
{
    private readonly MetadataFileSelection? _file;
    private MetadataTreeNode? _parent;
    private bool _isExpanded;
    private bool _disposed;

    private MetadataTreeNode(string name, string fullPath, MetadataFileSelection? file)
    {
        Name = name;
        FullPath = fullPath;
        _file = file;
        if (_file is not null)
            _file.PropertyChanged += File_PropertyChanged;
    }

    public string Name { get; }
    public string FullPath { get; }
    public bool IsFolder => _file is null;
    public string IconGlyph => IsFolder ? "\uE8B7" : "\uE7C3";
    public Windows.UI.Text.FontWeight FontWeight => IsFolder
        ? Microsoft.UI.Text.FontWeights.SemiBold
        : Microsoft.UI.Text.FontWeights.Normal;
    public string MixedPriorityText => Localizer.Get("AddTorrent_PriorityMixed", "Mixed");
    public ObservableCollection<MetadataTreeNode> Children { get; } = [];
    public long Length => _file?.Length ?? Children.Sum(static child => child.Length);
    public string SizeText => ValueFormatter.Size(Length);

    public bool IsExpanded
    {
        get => _isExpanded;
        set
        {
            if (_isExpanded == value)
                return;
            _isExpanded = value;
            OnPropertyChanged(nameof(IsExpanded));
        }
    }

    public int PriorityIndex
    {
        get
        {
            if (_file is not null)
                return _file.PriorityIndex;
            if (Children.Count == 0)
                return 1;

            var priority = Children[0].PriorityIndex;
            return priority >= 0 && Children.Skip(1).All(child => child.PriorityIndex == priority)
                ? priority
                : -1;
        }
        set
        {
            if (value < 0)
                return;
            if (_file is not null)
            {
                _file.PriorityIndex = value;
                return;
            }

            foreach (var child in Children)
                child.PriorityIndex = value;
            RaiseStateChanged();
        }
    }

    public bool? IsChecked
    {
        get
        {
            if (_file is not null)
                return _file.IsSelected;
            if (Children.Count == 0)
                return false;

            var selectedCount = Children.Count(static child => child.IsChecked == true);
            if (selectedCount == Children.Count)
                return true;
            return selectedCount == 0 && Children.All(static child => child.IsChecked == false)
                ? false
                : null;
        }
        set
        {
            if (!value.HasValue)
                return;
            SetSelected(value.Value);
            RaiseStateChanged();
        }
    }

    internal static MetadataTreeNode Folder(string name, string fullPath)
        => new(name, fullPath, null);

    internal static MetadataTreeNode File(string name, string fullPath, MetadataFileSelection file)
        => new(name, fullPath, file);

    internal void AddChild(MetadataTreeNode child)
    {
        child._parent = this;
        Children.Add(child);
    }

    private void SetSelected(bool selected)
    {
        if (_file is not null)
        {
            if (!selected)
                _file.PriorityIndex = 0;
            else if (_file.PriorityIndex == 0)
                _file.PriorityIndex = 1;
            return;
        }

        foreach (var child in Children)
            child.SetSelected(selected);
    }

    private void File_PropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(MetadataFileSelection.PriorityIndex))
            RaiseStateChanged();
    }

    private void RaiseStateChanged()
    {
        OnPropertyChanged(nameof(PriorityIndex));
        OnPropertyChanged(nameof(IsChecked));
        _parent?.RaiseStateChanged();
    }

    public void Dispose()
    {
        if (_disposed)
            return;
        _disposed = true;
        if (_file is not null)
            _file.PropertyChanged -= File_PropertyChanged;
        foreach (var child in Children)
            child.Dispose();
    }

    public event PropertyChangedEventHandler? PropertyChanged;

    private void OnPropertyChanged(string propertyName)
        => PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(propertyName));
}

internal static class MetadataTreeBuilder
{
    public static IReadOnlyList<MetadataTreeNode> Build(
        string? torrentName,
        IEnumerable<MetadataFileSelection> files)
    {
        var fileList = files.ToList();
        if (fileList.Count == 0)
            return [];

        var paths = fileList
            .Select(file => (File: file, Parts: SplitPath(file.Path)))
            .ToList();
        var normalizedTorrentName = string.IsNullOrWhiteSpace(torrentName) ? null : torrentName.Trim();
        var shouldAddTorrentRoot = fileList.Count > 1
            && normalizedTorrentName is not null
            && paths.All(path => path.Parts.Length == 0
                || !path.Parts[0].Equals(normalizedTorrentName, StringComparison.CurrentCultureIgnoreCase));

        var roots = new List<MetadataTreeNode>();
        MetadataTreeNode? torrentRoot = null;
        if (shouldAddTorrentRoot)
        {
            torrentRoot = MetadataTreeNode.Folder(normalizedTorrentName!, normalizedTorrentName!);
            torrentRoot.IsExpanded = true;
            roots.Add(torrentRoot);
        }

        foreach (var (file, rawParts) in paths)
        {
            var parts = rawParts.Length == 0 ? [file.Path] : rawParts;
            IList<MetadataTreeNode> siblings = torrentRoot is null ? roots : torrentRoot.Children;
            MetadataTreeNode? parent = torrentRoot;
            var currentPath = torrentRoot?.FullPath ?? string.Empty;

            for (var index = 0; index < parts.Length - 1; index++)
            {
                var part = parts[index];
                currentPath = CombinePath(currentPath, part);
                var folder = siblings.FirstOrDefault(node => node.IsFolder
                    && node.Name.Equals(part, StringComparison.CurrentCultureIgnoreCase));
                if (folder is null)
                {
                    folder = MetadataTreeNode.Folder(part, currentPath);
                    folder.IsExpanded = parent is null || parent == torrentRoot;
                    if (parent is null)
                        roots.Add(folder);
                    else
                        parent.AddChild(folder);
                }

                parent = folder;
                siblings = folder.Children;
            }

            var fileName = parts[^1];
            var filePath = CombinePath(currentPath, fileName);
            var fileNode = MetadataTreeNode.File(fileName, filePath, file);
            if (parent is null)
                roots.Add(fileNode);
            else
                parent.AddChild(fileNode);
        }

        SortNodes(roots);
        return roots;
    }

    private static void SortNodes(IList<MetadataTreeNode> nodes)
    {
        foreach (var node in nodes)
            SortNodes(node.Children);

        var ordered = nodes
            .OrderByDescending(static node => node.IsFolder)
            .ThenBy(static node => node.Name, StringComparer.CurrentCultureIgnoreCase)
            .ToList();
        nodes.Clear();
        foreach (var node in ordered)
            nodes.Add(node);
    }

    private static string[] SplitPath(string path)
        => path.Split(['/', '\\'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);

    private static string CombinePath(string parent, string name)
        => string.IsNullOrEmpty(parent) ? name : $"{parent}/{name}";
}
