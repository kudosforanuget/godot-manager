#nullable enable
using Godot;
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using GodotManager;
using GodotManager.Library.Managers;
using GodotManager.Library.Models;
using GodotManager.Library.Network;
using GodotManager.Library.Network.Store;
using GodotManager.Library.Util;
using Microsoft.EntityFrameworkCore;
using Timer = Godot.Timer;

/// <summary>
/// The Asset Library section. Browses addons and templates from the official Godot
/// store (https://store.godotengine.org/api/v1), installs them into projects and
/// merges the plugin library with the per-project install list into a single
/// Assets tab. Addons and templates share one StoreClient and differ only by the
/// API "type" filter and the unpack destination.
/// </summary>
public partial class AssetLib : PanelContainer
{
    private const string CardScenePath = "res://Library/UI/Card.tscn";
    private const int PrevPageId = 4;
    private const int NextPageId = 5;
    private const int ImportZipId = 6;
    private const int ImportFolderId = 7;

    private static readonly (string Key, string Label, int Id)[] SortOptions =
    [
        ("relevance", "Relevance", 0),
        ("updated_desc", "Newest", 1),
        ("updated_asc", "Oldest", 2),
        ("reviews_desc", "Top Rated", 3)
    ];

    private TabBar _tabBar = null!;
    private LineEdit _search = null!;
    private Button _options = null!;
    private HFlowContainer _flow = null!;
    private Label _status = null!;
    private PackedScene _cardScene = null!;

    private PopupMenu _optionsMenu = null!;
    private int _prevItemIndex = -1;
    private int _nextItemIndex = -1;
    private FileDialog _dirDialog = null!;
    private ConfirmationDialog _confirmDialog = null!;
    private Timer _searchTimer = null!;
    private Button _import = null!;
    private PopupMenu _importMenu = null!;
    private FileDialog _importZipDialog = null!;
    private ConfirmationDialog _libraryRemoveDialog = null!;

    private readonly List<ImageDownloader> _imageDownloads = [];
    private CancellationTokenSource? _searchCts;
    private int _searchGeneration;
    private int _currentPage;
    private long _totalCount;
    private string _sortKey = "relevance";

    /// <summary>
    /// Engine version used for release compatibility checks. There is no project
    /// registry yet, so the newest engine version known to the manager is used.
    /// </summary>
    private SemanticVersion? _engineVersion;

    private Action<string>? _directoryPicked;
    private InstalledStoreAsset? _pendingUninstall;
    private LibraryAsset? _pendingLibraryRemove;

    public override void _Ready()
    {
        _tabBar = GetNode<TabBar>("%TabBar");
        _search = GetNode<LineEdit>("%Search");
        _options = GetNode<Button>("%Options");
        _import = GetNode<Button>("%Import");
        _flow = GetNode<HFlowContainer>("%HFlowContainer");
        _status = GetNode<Label>("%Status");
        _cardScene = GD.Load<PackedScene>(CardScenePath);

        BuildOptionsMenu();
        BuildDirDialog();
        BuildConfirmDialog();
        BuildImportControls();

        _searchTimer = new Timer { OneShot = true, WaitTime = 0.4 };
        AddChild(_searchTimer);
        _searchTimer.Timeout += () => RunSearch(1);

        _tabBar.TabChanged += OnTabChanged;
        _search.TextChanged += _ => OnSearchChanged();
        _search.TextSubmitted += _ =>
        {
            _searchTimer.Stop();
            if (_tabBar.CurrentTab == 2) ShowAssetsTab(_search.Text.Trim());
            else RunSearch(1);
        };
        _options.Pressed += ShowOptionsMenu;
        _import.Pressed += ShowImportMenu;

        Callable.From(async void () =>
        {
            while (MainWindow.GetInstance() == null)
                await ToSignal(GetTree(), SceneTree.SignalName.ProcessFrame);
            _engineVersion = GetLatestEngineVersion();
            if (_tabBar.CurrentTab != 2)
                RunSearch(1);
        }).CallDeferred();
    }

    public override void _ExitTree()
    {
        _searchCts?.Cancel();
        _searchCts?.Dispose();
        _searchCts = null;
    }

    #region Search

    private void OnTabChanged(long index)
    {
        _searchCts?.Cancel();
        _searchTimer.Stop();
        ClearFlow();

        var assets = index == 2;
        _options.Visible = !assets;
        _import.Visible = assets;
        if (assets)
            ShowAssetsTab(_search.Text.Trim());
        else
            RunSearch(1);
    }

    /// <summary>The search box filters store results on the browse tabs and
    /// asset rows locally on the assets tab.</summary>
    private void OnSearchChanged()
    {
        if (_tabBar.CurrentTab == 2)
        {
            _searchTimer.Stop();
            ShowAssetsTab(_search.Text.Trim());
        }
        else
        {
            _searchTimer.Start();
        }
    }

    private void RunSearch(int page)
    {
        _searchCts?.Cancel();
        var cts = new CancellationTokenSource();
        _searchCts = cts;
        var ct = cts.Token;
        var generation = ++_searchGeneration;
        page = Math.Max(1, page);

        SetStatus("Loading...");
        _ = Task.Run(async () =>
        {
            try
            {
                var type = _tabBar.CurrentTab == 1 ? StoreAssetType.Template : StoreAssetType.Addon;
                var query = _search.Text.Trim();
                var response = await StoreClient.Instance.SearchAsync(query, type, _sortKey, page, cancellationToken: ct);
                if (ct.IsCancellationRequested || generation != _searchGeneration) return;
                _currentPage = page;
                _totalCount = response.Count;
                Callable.From(() => RenderResults(response, page)).CallDeferred();
            }
            catch (OperationCanceledException)
            {
                // Superseded by a newer search.
            }
            catch (Exception ex)
            {
                if (ct.IsCancellationRequested || generation != _searchGeneration) return;
                GD.PrintErr($"Store search failed: {ex}");
                Callable.From(() => SetStatus($"Search failed: {ex.Message}")).CallDeferred();
            }
        });
    }

    private void RenderResults(StoreSearchResponse response, int page)
    {
        ClearFlow();
        if (response.Hits.Count == 0)
        {
            SetStatus(page == 1 ? "No results found." : "No results on this page.");
            return;
        }

        _status.Visible = false;
        foreach (var hit in response.Hits)
            AddAssetCard(hit.Asset, hit.Highlights);
    }

    private void SetStatus(string text)
    {
        _status.Text = text;
        _status.Visible = !string.IsNullOrEmpty(text);
    }

    private int GetTotalPages() =>
        _totalCount <= 0 ? 0 : (int)Math.Ceiling((double)_totalCount / StoreClient.ResultsPerPage);

    #endregion

    #region Options menu

    private void BuildOptionsMenu()
    {
        _optionsMenu = new PopupMenu();
        AddChild(_optionsMenu);
        foreach (var option in SortOptions)
            _optionsMenu.AddItem(option.Label, option.Id);
        _optionsMenu.AddSeparator();
        _optionsMenu.AddItem("Previous Page", PrevPageId);
        _optionsMenu.AddItem("Next Page", NextPageId);
        // Separators occupy an index slot, so the page items sit right after
        // the sort options plus the separator.
        _prevItemIndex = SortOptions.Length + 1;
        _nextItemIndex = SortOptions.Length + 2;
        _optionsMenu.IdPressed += HandleOptionSelected;
    }

    private void ShowOptionsMenu()
    {
        for (var i = 0; i < SortOptions.Length; i++)
            _optionsMenu.SetItemChecked(i, SortOptions[i].Key == _sortKey);

        var totalPages = GetTotalPages();
        _optionsMenu.SetItemDisabled(_prevItemIndex, _currentPage <= 1);
        _optionsMenu.SetItemDisabled(_nextItemIndex, totalPages == 0 || _currentPage >= totalPages);

        var pos = _options.GetGlobalPosition();
        _optionsMenu.Position = new Vector2I((int)pos.X, (int)(pos.Y + _options.Size.Y) + 2);
        _optionsMenu.Popup();
    }

    private void HandleOptionSelected(long id)
    {
        var sort = SortOptions.FirstOrDefault(o => o.Id == id);
        if (sort.Key != null)
        {
            if (_sortKey != sort.Key)
            {
                _sortKey = sort.Key;
                RunSearch(1);
            }
            return;
        }

        switch (id)
        {
            case PrevPageId:
                if (_currentPage > 1) RunSearch(_currentPage - 1);
                break;
            case NextPageId:
                var totalPages = GetTotalPages();
                if (totalPages > 0 && _currentPage < totalPages) RunSearch(_currentPage + 1);
                else SetStatus("You are on the last page.");
                break;
        }
    }

    #endregion

    #region Cards and thumbnails

    private void ClearFlow()
    {
        foreach (var child in _flow.GetChildren())
        {
            if (child == _status) continue;
            _flow.RemoveChild(child);
            child.QueueFree();
        }
    }

    private void AddAssetCard(StoreAsset asset, StoreSearchHighlights? highlights)
    {
        var card = _cardScene.Instantiate<PanelContainer>();
        var cover = card.GetNode<TextureRect>("%CoverImage");
        var header = card.GetNode<Label>("%Header");
        var description = card.GetNode<Label>("%Description");

        header.Text = asset.Name;
        var text = !string.IsNullOrWhiteSpace(highlights?.Description) ? highlights.Description : asset.Description;
        description.Text = string.IsNullOrWhiteSpace(text) ? "No description provided." : text;

        LoadThumbnail(cover, asset);

        card.MouseFilter = Control.MouseFilterEnum.Stop;
        card.MouseDefaultCursorShape = Control.CursorShape.PointingHand;
        card.GuiInput += ev =>
        {
            if (ev is InputEventMouseButton { Pressed: true, ButtonIndex: MouseButton.Left })
                ShowAssetDetails(asset);
        };
        _flow.AddChild(card);
    }

    private void LoadThumbnail(TextureRect cover, StoreAsset asset)
    {
        if (string.IsNullOrWhiteSpace(asset.Thumbnail) ||
            !Uri.TryCreate(asset.Thumbnail, UriKind.Absolute, out var uri) ||
            !uri.Scheme.StartsWith("http"))
            return; // Keep the placeholder art from Card.tscn.

        var fileName = asset.Thumbnail.GetFile();
        if (string.IsNullOrEmpty(fileName)) fileName = "thumbnail";
        var target = GlobalSettings.StoreImageCachePath.PathJoin($"{asset.FileTag}--{fileName}");

        if (File.Exists(target))
        {
            QueueTextureLoad(cover, target);
            return;
        }

        var existing = _imageDownloads.FirstOrDefault(x => x.Tag == target);
        if (existing != null)
        {
            AttachThumbnailCallback(existing, cover, target);
            return;
        }

        var download = new ImageDownloader(uri, target, target) { Tag = target };
        AttachThumbnailCallback(download, cover, target);
        download.DownloadImage();
        _imageDownloads.Add(download);
    }

    private void AttachThumbnailCallback(ImageDownloader download, TextureRect cover, string target)
    {
        // The event fires on a background thread; all node access is deferred.
        download.DownloadCompleted += (_, path) => QueueTextureLoad(cover, path, download);
    }

    private void QueueTextureLoad(Control target, string path, ImageDownloader? source = null)
    {
        Callable.From(async void () =>
        {
            if (source != null) _imageDownloads.Remove(source);
            if (!GodotObject.IsInstanceValid(target)) return;
            var texture = await ImageUtils.LoadImage(path);
            if (texture != null && GodotObject.IsInstanceValid(target) && target is TextureRect rect)
                rect.Texture = texture;
        }).CallDeferred();
    }

    #endregion

    #region Details dialog

    private async void ShowAssetDetails(StoreAsset asset)
    {
        if (MainWindow.GetInstance() == null) return;

        SetStatus("Loading details...");
        StoreAssetDetail detail;
        List<StoreRelease> releases;
        try
        {
            detail = await StoreClient.Instance.GetAssetAsync(asset.Publisher.Slug, asset.Slug);
            releases = await StoreClient.Instance.GetReleasesAsync(asset.Publisher.Slug, asset.Slug);
        }
        catch (Exception ex)
        {
            GD.PrintErr($"Failed to load store asset details: {ex}");
            RunOnUiThread(() => SetStatus($"Could not load details: {ex.Message}"));
            return;
        }

        RunOnUiThread(() =>
        {
            SetStatus("");
            BuildDetailsDialog(detail, releases);
        });
    }

    private void BuildDetailsDialog(StoreAssetDetail detail, List<StoreRelease> releases)
    {
        var isTemplate = detail.AssetType == StoreAssetType.Template;
        var win = new Window
        {
            Title = detail.Name,
            Size = new Vector2I(720, 560),
            MinSize = new Vector2I(520, 420)
        };
        AddChild(win);
        win.CloseRequested += () => win.QueueFree();

        var margin = new MarginContainer();
        win.AddChild(margin);
        margin.SetAnchorsPreset(Control.LayoutPreset.FullRect);
        margin.AddThemeConstantOverride("margin_left", 20);
        margin.AddThemeConstantOverride("margin_right", 20);
        margin.AddThemeConstantOverride("margin_top", 16);
        margin.AddThemeConstantOverride("margin_bottom", 16);

        var vbox = new VBoxContainer();
        margin.AddChild(vbox);
        vbox.AddThemeConstantOverride("separation", 10);

        var titleLabel = new Label { Text = detail.Name };
        titleLabel.AddThemeFontSizeOverride("font_size", 22);
        vbox.AddChild(titleLabel);

        var publisherLabel = new Label
        {
            Text = $"by {detail.Publisher.Name}{(detail.Publisher.Verified ? "  (verified)" : "")}"
        };
        vbox.AddChild(publisherLabel);

        var body = new RichTextLabel
        {
            BbcodeEnabled = true,
            FitContent = false,
            ScrollActive = true,
            SizeFlagsHorizontal = Control.SizeFlags.ExpandFill,
            SizeFlagsVertical = Control.SizeFlags.ExpandFill
        };
        var bodyText = !string.IsNullOrWhiteSpace(detail.BodyBbcode) ? detail.BodyBbcode : detail.Description;
        body.Text = string.IsNullOrWhiteSpace(bodyText) ? "No description provided." : bodyText;
        vbox.AddChild(body);

        vbox.AddChild(new HSeparator());

        var releaseRow = new HBoxContainer();
        releaseRow.AddThemeConstantOverride("separation", 8);
        releaseRow.AddChild(new Label { Text = "Release:" });
        var releaseOption = new OptionButton { SizeFlagsHorizontal = Control.SizeFlags.ExpandFill };
        releaseRow.AddChild(releaseOption);
        vbox.AddChild(releaseRow);

        var compatLabel = new Label { AutowrapMode = TextServer.AutowrapMode.Word };
        vbox.AddChild(compatLabel);

        var statusLabel = new Label { AutowrapMode = TextServer.AutowrapMode.Word };
        vbox.AddChild(statusLabel);

        var buttonRow = new HBoxContainer();
        buttonRow.AddThemeConstantOverride("separation", 8);
        var installButton = new Button { Text = isTemplate ? "Install Template" : "Install Addon" };
        var libraryButton = new Button
        {
            Text = "Add to Library",
            TooltipText = "Cache this release in the plugin library so it can be installed into projects without downloading again."
        };
        var storeButton = new Button { Text = "View on Store" };
        buttonRow.AddChild(installButton);
        buttonRow.AddChild(libraryButton);
        buttonRow.AddChild(new Control { SizeFlagsHorizontal = Control.SizeFlags.ExpandFill });
        buttonRow.AddChild(storeButton);
        vbox.AddChild(buttonRow);

        for (var i = 0; i < releases.Count; i++)
            releaseOption.AddItem(FormatReleaseLabel(releases[i]), i);

        void UpdateCompatLabel()
        {
            if (releaseOption.Selected < 0 || releaseOption.Selected >= releases.Count) return;
            compatLabel.Text = FormatCompatibilityInfo(releases[releaseOption.Selected], _engineVersion);
        }
        releaseOption.ItemSelected += _ => UpdateCompatLabel();

        var best = StoreClient.SelectBestRelease(releases, _engineVersion);
        if (best != null)
            releaseOption.Selected = releases.IndexOf(best);
        UpdateCompatLabel();

        storeButton.Pressed += () =>
        {
            try
            {
                OS.ShellOpen(detail.StoreUrl);
            }
            catch (Exception ex)
            {
                GD.PrintErr($"Could not open the store page: {ex.Message}");
            }
        };

        installButton.Pressed += () =>
        {
            if (releaseOption.Selected < 0 || releaseOption.Selected >= releases.Count)
            {
                statusLabel.Text = "No release selected.";
                return;
            }

            var release = releases[releaseOption.Selected];
            if (_engineVersion != null && !StoreClient.IsReleaseCompatible(release, _engineVersion))
            {
                statusLabel.Text = $"{release.Version} is not compatible with Godot {_engineVersion.Major}.{_engineVersion.Minor}. Please pick another release.";
                return;
            }

            statusLabel.Text = "Choosing a destination folder...";
            PickInstallDirectory(isTemplate, detail, release, statusLabel);
        };

        libraryButton.Pressed += () =>
        {
            if (releaseOption.Selected < 0 || releaseOption.Selected >= releases.Count)
            {
                statusLabel.Text = "No release selected.";
                return;
            }

            // The library is a cache, not an install: no compatibility gate here.
            StartAddToLibrary(detail, releases[releaseOption.Selected], statusLabel);
        };

        win.PopupCentered(new Vector2I(520, 420));
    }

    private static string FormatReleaseLabel(StoreRelease release)
    {
        var stability = release.Stable ? "stable" : "unstable";
        var size = release.Size > 0 ? $" - {release.Size:F1} MB" : "";
        return $"{release.Version} ({stability}){size}";
    }

    private static string FormatCompatibilityInfo(StoreRelease release, SemanticVersion? engine)
    {
        var min = string.IsNullOrWhiteSpace(release.MinGodotVersion) ? null : release.MinGodotVersion;
        var max = string.IsNullOrWhiteSpace(release.MaxGodotVersion) ? null : release.MaxGodotVersion;
        string range;
        if (min == null && max == null) range = "Works with any Godot version";
        else if (max == null) range = $"Works with Godot {min} and newer";
        else if (min == null) range = $"Works with Godot up to {max}";
        else range = $"Works with Godot {min} to {max}";

        if (engine == null) return range;
        var compatible = StoreClient.IsReleaseCompatible(release, engine);
        return $"{range} - {(compatible ? "compatible" : "NOT compatible")} with Godot {engine.Major}.{engine.Minor}";
    }

    #endregion

    #region Installation

    private void BuildDirDialog()
    {
        _dirDialog = new FileDialog
        {
            Access = FileDialog.AccessEnum.Filesystem,
            FileMode = FileDialog.FileModeEnum.OpenDir
        };
        AddChild(_dirDialog);
        _dirDialog.DirSelected += path =>
        {
            var callback = _directoryPicked;
            _directoryPicked = null;
            callback?.Invoke(path);
        };
        _dirDialog.Canceled += () => _directoryPicked = null;
    }

    private void PickInstallDirectory(bool isTemplate, StoreAssetDetail detail, StoreRelease release, Label statusLabel) =>
        PickInstallTarget(isTemplate, path => StartInstall(detail, release, path, statusLabel));

    private void PickInstallTarget(bool isTemplate, Action<string> onPicked)
    {
        _directoryPicked = onPicked;
        _dirDialog.Title = isTemplate
            ? "Choose an empty folder for the new project"
            : "Choose the project folder to install into";
        _dirDialog.PopupCentered(new Vector2I(760, 520));
    }

    private async void StartInstall(StoreAssetDetail detail, StoreRelease release, string projectPath, Label statusLabel)
    {
        var db = MainWindow.GetInstance()?.Context;
        if (db == null)
        {
            RunOnUiThread(() => UpdateInstallStatus(statusLabel, "The database is not ready yet."));
            return;
        }

        RunOnUiThread(() => UpdateInstallStatus(statusLabel, $"Downloading {release.Version}..."));
        var installer = new AssetInstaller();
        AssetInstaller.InstallResult result;
        try
        {
            result = detail.AssetType == StoreAssetType.Template
                ? await installer.InstallTemplateAsync(db, detail, release, projectPath)
                : await installer.InstallAddonAsync(db, detail, release, projectPath);
        }
        catch (Exception ex)
        {
            GD.PrintErr($"Store installation failed: {ex}");
            RunOnUiThread(() => UpdateInstallStatus(statusLabel, $"Installation failed: {ex.Message}"));
            return;
        }

        RunOnUiThread(() =>
        {
            UpdateInstallStatus(statusLabel, result.Success
                ? $"Installed {result.InstalledFiles.Count} files into {projectPath}."
                : result.Message);
            if (result.Success && _tabBar.CurrentTab == 2)
            {
                ClearFlow();
                ShowAssetsTab(_search.Text.Trim());
            }
        });
    }

    private async void StartAddToLibrary(StoreAssetDetail detail, StoreRelease release, Label statusLabel)
    {
        var db = MainWindow.GetInstance()?.Context;
        if (db == null)
        {
            RunOnUiThread(() => UpdateInstallStatus(statusLabel, "The database is not ready yet."));
            return;
        }

        var alreadyCached = db.LibraryAssets.Any(x =>
            x.Publisher == detail.Publisher.Slug && x.Slug == detail.Slug && x.Version == release.Version);
        RunOnUiThread(() => UpdateInstallStatus(statusLabel,
            alreadyCached
                ? $"Refreshing the library copy of {release.Version}..."
                : $"Downloading {release.Version} into the library..."));

        var installer = new AssetInstaller();
        try
        {
            await installer.AddToLibraryAsync(db, detail, release);
        }
        catch (Exception ex)
        {
            GD.PrintErr($"Adding to the library failed: {ex}");
            RunOnUiThread(() => UpdateInstallStatus(statusLabel, $"Could not add to the library: {ex.Message}"));
            return;
        }

        RunOnUiThread(() => UpdateInstallStatus(statusLabel,
            $"{detail.Name} {release.Version} is ready in your library."));
    }

    private static void UpdateInstallStatus(Label label, string text)
    {
        if (GodotObject.IsInstanceValid(label)) label.Text = text;
    }

    #endregion

    #region Assets tab

    private void BuildImportControls()
    {
        _importMenu = new PopupMenu();
        AddChild(_importMenu);
        _importMenu.AddItem("Import .zip file...", ImportZipId);
        _importMenu.AddItem("Import folder...", ImportFolderId);
        _importMenu.IdPressed += HandleImportSelected;

        _importZipDialog = new FileDialog
        {
            Access = FileDialog.AccessEnum.Filesystem,
            FileMode = FileDialog.FileModeEnum.OpenFile
        };
        _importZipDialog.AddFilter("Zip archives", "*.zip");
        AddChild(_importZipDialog);
        _importZipDialog.FileSelected += path => ImportLocal(path);

        _libraryRemoveDialog = new ConfirmationDialog();
        _libraryRemoveDialog.SetOkButtonText("Remove");
        _libraryRemoveDialog.SetCancelButtonText("Cancel");
        AddChild(_libraryRemoveDialog);
        _libraryRemoveDialog.Confirmed += () =>
        {
            var record = _pendingLibraryRemove;
            _pendingLibraryRemove = null;
            if (record == null) return;
            var db = MainWindow.GetInstance()?.Context;
            if (db == null) return;
            try
            {
                AssetInstaller.RemoveFromLibrary(db, record);
            }
            catch (Exception ex)
            {
                GD.PrintErr($"Removing from the library failed: {ex}");
            }
            if (_tabBar.CurrentTab == 2)
                ShowAssetsTab(_search.Text.Trim());
        };
        _libraryRemoveDialog.Canceled += () => _pendingLibraryRemove = null;
    }

    private void ShowImportMenu()
    {
        var pos = _import.GetGlobalPosition();
        _importMenu.Position = new Vector2I((int)pos.X, (int)(pos.Y + _import.Size.Y) + 2);
        _importMenu.Popup();
    }

    private void HandleImportSelected(long id)
    {
        switch (id)
        {
            case ImportZipId:
                _importZipDialog.Title = "Choose the zip archive to import";
                _importZipDialog.PopupCentered(new Vector2I(760, 520));
                break;
            case ImportFolderId:
                _directoryPicked = path => ImportLocal(path);
                _dirDialog.Title = "Choose the folder to import";
                _dirDialog.PopupCentered(new Vector2I(760, 520));
                break;
        }
    }

    private async void ImportLocal(string sourcePath)
    {
        var db = MainWindow.GetInstance()?.Context;
        if (db == null) return;

        var installer = new AssetInstaller();
        LibraryAsset record;
        try
        {
            record = await installer.ImportLocalAsync(db, sourcePath);
        }
        catch (Exception ex)
        {
            GD.PrintErr($"Library import failed: {ex}");
            OS.Alert(ex.Message, "Import failed");
            return;
        }

        RunOnUiThread(() =>
        {
            GD.Print($"Imported \"{record.Name}\" into the library.");
            if (_tabBar.CurrentTab == 2) ShowAssetsTab(_search.Text.Trim());
        });
    }

    /// <summary>
    /// One row of the merged assets list: the library cache entry for an asset
    /// (when it has one) merged with its per-project installations.
    /// </summary>
    private sealed record AssetEntry(LibraryAsset? Library, List<InstalledStoreAsset> Installs);

    private void ShowAssetsTab(string filter)
    {
        var db = MainWindow.GetInstance()?.Context;
        if (db == null)
        {
            SetStatus("The database is not ready yet.");
            return;
        }

        var library = db.LibraryAssets.ToList();
        var installs = db.InstalledStoreAssets.ToList();

        var installGroups = installs
            .GroupBy(r => (r.Publisher, r.Slug, r.Type))
            .ToDictionary(g => g.Key, g => g.OrderByDescending(r => r.InstalledAt).ToList());

        var rows = new List<AssetEntry>();
        var seen = new HashSet<(string, string, int)>();
        foreach (var asset in library.OrderByDescending(x => x.AddedAt))
        {
            var key = (asset.Publisher, asset.Slug, asset.Type);
            seen.Add(key);
            if (installGroups.TryGetValue(key, out var matching))
                rows.Add(new AssetEntry(asset, matching));
            else
                rows.Add(new AssetEntry(asset, []));
        }
        foreach (var pair in installGroups.OrderByDescending(p => p.Value.Max(r => r.InstalledAt)))
        {
            if (seen.Contains(pair.Key)) continue;
            rows.Add(new AssetEntry(null, pair.Value));
        }

        if (!string.IsNullOrEmpty(filter))
            rows = rows.Where(row => MatchesAssetFilter(row, filter)).ToList();

        ClearFlow();
        if (rows.Count == 0)
        {
            SetStatus(string.IsNullOrEmpty(filter)
                ? "No assets yet. Add them from the store, or import a zip or folder."
                : "No assets match the search.");
            return;
        }

        _status.Visible = false;
        foreach (var row in rows)
            AddAssetRow(row);
    }

    private static bool MatchesAssetFilter(AssetEntry row, string filter)
    {
        var asset = row.Library;
        if (asset != null)
        {
            return asset.Name.Contains(filter, StringComparison.OrdinalIgnoreCase)
                || asset.Slug.Contains(filter, StringComparison.OrdinalIgnoreCase)
                || asset.Publisher.Contains(filter, StringComparison.OrdinalIgnoreCase)
                || asset.Description.Contains(filter, StringComparison.OrdinalIgnoreCase);
        }

        foreach (var record in row.Installs)
        {
            var name = StoreClient.TryGetCachedDisplayName(record.Publisher, record.Slug) ?? record.Key;
            if (name.Contains(filter, StringComparison.OrdinalIgnoreCase)
                || record.Slug.Contains(filter, StringComparison.OrdinalIgnoreCase)
                || record.Publisher.Contains(filter, StringComparison.OrdinalIgnoreCase))
                return true;
        }
        return false;
    }

    private void AddAssetRow(AssetEntry row)
    {
        var library = row.Library;
        var installs = row.Installs;

        var kind = (library?.Type ?? installs[0].Type) == 1 ? "Template" : "Addon";
        var name = library != null
            ? library.Name
            : StoreClient.TryGetCachedDisplayName(installs[0].Publisher, installs[0].Slug) ?? installs[0].Key;

        var rowWidget = new HBoxContainer();
        rowWidget.AddThemeConstantOverride("separation", 12);
        rowWidget.CustomMinimumSize = new Vector2(0, 64);

        var info = new VBoxContainer();
        info.AddThemeConstantOverride("separation", 2);
        info.SizeFlagsVertical = Control.SizeFlags.ExpandFill;

        info.AddChild(new Label { Text = $"{name}  ({kind})" });

        var badges = new List<string>();
        if (library != null)
        {
            var source = library.IsLocal ? "imported" : $"by {library.Publisher}";
            badges.Add($"In library · {library.Version} · {source}");
        }
        if (installs.Count > 0)
            badges.Add(installs.Count == 1 ? "Installed in 1 project" : $"Installed in {installs.Count} projects");
        if (badges.Count > 0)
            info.AddChild(new Label { Text = string.Join("  ·  ", badges) });

        if (library != null)
        {
            info.AddChild(new Label
            {
                Text = $"{library.SizeBytes.FormatSize()}  ·  {Elide(library.LibraryPath, 60)}",
                TooltipText = library.LibraryPath
            });
        }

        foreach (var record in installs)
        {
            var projectLine = new HBoxContainer();
            projectLine.AddThemeConstantOverride("separation", 8);

            var projectName = GetProjectDisplayName(record.ProjectPath);
            var version = string.IsNullOrWhiteSpace(record.ReleaseVersion) ? "" : $" {record.ReleaseVersion}";
            var source = record.Source == 1 ? "from library" : "downloaded";
            projectLine.AddChild(new Label
            {
                Text = $"    {projectName}{version} · {source} · {Elide(record.ProjectPath, 50)}",
                TooltipText = record.ProjectPath,
                SizeFlagsVertical = Control.SizeFlags.ShrinkCenter
            });

            var uninstall = new Button { Text = "Uninstall", SizeFlagsVertical = Control.SizeFlags.ShrinkCenter };
            uninstall.Pressed += () => ConfirmUninstall(record, name);
            projectLine.AddChild(uninstall);

            info.AddChild(projectLine);
        }

        var rowStatus = new Label { AutowrapMode = TextServer.AutowrapMode.Word };
        info.AddChild(rowStatus);

        rowWidget.AddChild(info);

        if (library != null)
        {
            var asset = library;
            var install = new Button { Text = "Install to Project...", SizeFlagsVertical = Control.SizeFlags.ShrinkCenter };
            install.Pressed += () => PickInstallTarget(asset.IsTemplate, path => StartLibraryInstall(asset, path, rowStatus));

            var openFolder = new Button { Text = "Open Folder", SizeFlagsVertical = Control.SizeFlags.ShrinkCenter };
            openFolder.Pressed += () =>
            {
                try
                {
                    if (!Directory.Exists(asset.LibraryPath)) Directory.CreateDirectory(asset.LibraryPath);
                    OS.ShellOpen(asset.LibraryPath);
                }
                catch (Exception ex)
                {
                    GD.PrintErr($"Could not open the library folder: {ex.Message}");
                    RunOnUiThread(() => UpdateInstallStatus(rowStatus, $"Could not open the folder: {ex.Message}"));
                }
            };

            var remove = new Button { Text = "Remove", SizeFlagsVertical = Control.SizeFlags.ShrinkCenter };
            remove.Pressed += () => ConfirmLibraryRemove(asset);

            rowWidget.AddChild(install);
            rowWidget.AddChild(openFolder);
            rowWidget.AddChild(remove);
        }

        _flow.AddChild(rowWidget);
    }

    private async void StartLibraryInstall(LibraryAsset asset, string projectPath, Label rowStatus)
    {
        var db = MainWindow.GetInstance()?.Context;
        if (db == null) return;

        RunOnUiThread(() => UpdateInstallStatus(rowStatus, $"Copying to {projectPath}..."));
        var installer = new AssetInstaller();
        AssetInstaller.InstallResult result;
        try
        {
            result = await installer.InstallFromLibraryAsync(db, asset, projectPath);
        }
        catch (Exception ex)
        {
            GD.PrintErr($"Library installation failed: {ex}");
            RunOnUiThread(() => UpdateInstallStatus(rowStatus, $"Installation failed: {ex.Message}"));
            return;
        }

        RunOnUiThread(() =>
        {
            UpdateInstallStatus(rowStatus, result.Success
                ? $"Installed {result.InstalledFiles.Count} files into {projectPath}."
                : result.Message);
            if (result.Success && _tabBar.CurrentTab == 2)
            {
                ClearFlow();
                ShowAssetsTab(_search.Text.Trim());
            }
        });
    }

    private void ConfirmLibraryRemove(LibraryAsset asset)
    {
        _pendingLibraryRemove = asset;
        _libraryRemoveDialog.DialogText =
            $"Remove {asset.Name} ({asset.Version}) from the library?\n\n" +
            $"The cached folder will be deleted:\n{asset.LibraryPath}\n\n" +
            "Projects that already installed this asset are not affected.";
        _libraryRemoveDialog.PopupCentered();
    }

    private void BuildConfirmDialog()
    {
        _confirmDialog = new ConfirmationDialog();
        _confirmDialog.SetOkButtonText("Uninstall");
        _confirmDialog.SetCancelButtonText("Cancel");
        AddChild(_confirmDialog);
        _confirmDialog.Confirmed += () =>
        {
            var record = _pendingUninstall;
            _pendingUninstall = null;
            if (record == null) return;
            var db = MainWindow.GetInstance()?.Context;
            if (db == null) return;
            try
            {
                AssetInstaller.Uninstall(db, record);
            }
            catch (Exception ex)
            {
                GD.PrintErr($"Uninstall failed: {ex}");
            }
            ClearFlow();
            ShowAssetsTab(_search.Text.Trim());
        };
        _confirmDialog.Canceled += () => _pendingUninstall = null;
    }

    private void ConfirmUninstall(InstalledStoreAsset record, string displayName)
    {
        _pendingUninstall = record;
        _confirmDialog.DialogText =
            $"Uninstall {displayName} ({record.ReleaseVersion})?\n\n" +
            $"Only files installed by the store will be removed from:\n{record.ProjectPath}";
        _confirmDialog.PopupCentered();
    }

    private static string Elide(string text, int maxLength) =>
        string.IsNullOrEmpty(text) || text.Length <= maxLength ? text : text[..(maxLength - 1)] + "...";

    private static string GetProjectDisplayName(string projectPath)
    {
        if (string.IsNullOrWhiteSpace(projectPath)) return "Project";
        var trimmed = projectPath.TrimEnd('\\', '/');
        var index = Math.Max(trimmed.LastIndexOf('\\'), trimmed.LastIndexOf('/'));
        var name = index >= 0 ? trimmed[(index + 1)..] : trimmed;
        return string.IsNullOrEmpty(name) ? projectPath : name;
    }

    #endregion

    #region Helpers

    private void RunOnUiThread(Action action)
    {
        if (!GodotObject.IsInstanceValid(this)) return;
        Callable.From(() =>
        {
            if (GodotObject.IsInstanceValid(this)) action();
        }).CallDeferred();
    }

    private static SemanticVersion? GetLatestEngineVersion()
    {
        var db = MainWindow.GetInstance()?.Context;
        if (db == null) return null;
        try
        {
            // Sorted in memory: the Version column is stored as a string, which
            // would order "4.10.0" before "4.9.0" in SQL.
            return db.EngineVersions
                .Include(e => e.Release)
                .ToList()
                .Where(e => e.Release != null)
                .OrderByDescending(e => e.Release.Version)
                .FirstOrDefault()?.Release.Version;
        }
        catch (Exception ex)
        {
            GD.PrintErr($"Could not read engine versions: {ex.Message}");
            return null;
        }
    }

    #endregion
}