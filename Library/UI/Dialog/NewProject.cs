using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Godot;
using GodotManager;
using GodotManager.Library.Database;
using GodotManager.Library.Managers;
using GodotManager.Library.Network;
using GodotManager.Library.Network.Store;
using GodotManager.Library.Util;
using Microsoft.EntityFrameworkCore;
using AppContext = GodotManager.Library.Database.AppContext;
using EngineVersionModel = GodotManager.Library.Models.EngineVersion;
using LibraryAssetModel = GodotManager.Library.Models.LibraryAsset;
using ProjectFileModel = GodotManager.Library.Models.ProjectFile;
using Timer = Godot.Timer;

[SceneTree(root: "Nodes")]
public partial class NewProject : PanelContainer
{
    /// <summary>
    /// Emitted after a project has been created from a store or library template,
    /// so the Projects section can refresh its list. Custom classes cannot travel
    /// through Godot signals, so listeners re-query the database.
    /// </summary>
    [Signal]
    public delegate void ProjectCreatedEventHandler();

    /// <summary>
    /// When set, the create dialog starts with this project name instead of
    /// the template's name. Set from the name typed in the New Project
    /// dialog when its store-template button is used.
    /// </summary>
    public string? PrefilledName { get; set; }

    /// <summary>Sentinel category that lists locally available library templates.</summary>
    private const string LibraryCategory = "__library__";

    private AppContext _appContext;
    private Timer _searchTimer = null!;
    private CancellationTokenSource? _searchCts;
    private int _searchGeneration;
    private int _detailGeneration;
    private string _categoryQuery = "";
    private int _currentPage;
    private long _totalCount;
    private readonly List<ImageDownloader> _imageDownloads = [];
    private Button? _showMoreButton;
    private readonly List<EngineVersionModel> _engineModels = [];
    private StoreAsset? _selectedStoreHit;
    private LibraryAssetModel? _selectedLibraryTemplate;

    public override partial void _Ready();

    [OnInstantiate]
    private void OnInitialize()
    {
    }

    [GodotOverride]
    private void OnReady()
    {
        _appContext = MainWindow.GetInstance()!.Context;
        EngineVersion.Clear();
        // Sorted in memory: the Version column is stored as a string, which
        // would order "4.10.0" before "4.9.0" in SQL.
        var versions = _appContext.EngineVersions
            .Include(e => e.Release)
            .ToList()
            .Where(e => e.Release != null)
            .OrderByDescending(e => e.Release.Version)
            .ToList();
        // Kept next to the OptionButton so the creation flow can map the
        // selection back to a model (and its SemanticVersion) later.
        _engineModels.AddRange(versions);
        for (var i = 0; i < versions.Count; i++)
        {
            EngineVersion.AddItem(versions[i].VersionTag, versions[i].Id);
            // Preselect the engine marked as default in the installs list.
            if (versions[i].IsDefault)
                EngineVersion.Select(i);
        }

        CloseButton.Pressed += QueueFree;
        Cancel.Pressed += QueueFree;
        Next.Pressed += OnNextPressed;

        _searchTimer = new Timer { OneShot = true, WaitTime = 0.4 };
        AddChild(_searchTimer);
        _searchTimer.Timeout += () => RunSearch(1);

        AllTemplates.Pressed += () => SetCategory("");
        CoreTemplates.Pressed += () => SetCategory("core");
        Samples.Pressed += () => SetCategory("sample");
        Learn.Pressed += () => SetCategory("learn");
        Library.Pressed += () => SetCategory(LibraryCategory);

        Search.TextChanged += _ => _searchTimer.Start();
        Search.TextSubmitted += _ =>
        {
            _searchTimer.Stop();
            RunSearch(1);
        };

        TemplateShot.CustomMinimumSize = new Vector2(0, 120);
        TemplateDesc.FitContent = true;
        TemplateDesc.BbcodeEnabled = true;
        TemplateDesc.Text = "Select a template to see its description.";

        RunSearch(1);
    }

    public override void _ExitTree()
    {
        _searchCts?.Cancel();
        _searchCts?.Dispose();
        _searchCts = null;
        foreach (var download in _imageDownloads)
        {
            try
            {
                download.CancelDownload();
                download.Dispose();
            }
            catch (Exception ex)
            {
                GD.PrintErr($"Failed to cancel template thumbnail download: {ex.Message}");
            }
        }
        _imageDownloads.Clear();
    }

    #region Search

    private void SetCategory(string query)
    {
        if (_categoryQuery == query) return;
        _categoryQuery = query;
        RunSearch(1);
    }

    private string CurrentQuery()
    {
        var text = Search.Text.Trim();
        return string.IsNullOrWhiteSpace(text) ? _categoryQuery : text;
    }

    private void RunSearch(int page)
    {
        _searchCts?.Cancel();
        var cts = new CancellationTokenSource();
        _searchCts = cts;
        var ct = cts.Token;
        var generation = ++_searchGeneration;
        page = Math.Max(1, page);

        // A fresh first page replaces the whole visible list, so any previous
        // template selection no longer applies.
        if (page == 1)
        {
            _selectedStoreHit = null;
            _selectedLibraryTemplate = null;
            TemplateShot.Texture = null;
            TemplateDesc.Text = "Select a template to see its description.";
        }

        if (_categoryQuery == LibraryCategory)
        {
            // The library is local: no network round trip, just filter what has
            // been downloaded. Everything is shown at once, so there is no paging.
            var filter = Search.Text.Trim();
            Callable.From(() =>
            {
                if (!IsNodeUsable()) return;
                RenderLibraryTemplates(filter);
            }).CallDeferred();
            return;
        }

        var query = CurrentQuery();

        _ = Task.Run(async () =>
        {
            try
            {
                // Templates are browsed unfiltered: the store's compatibility filter
                // hides most assets, and compatibility is enforced at install time.
                var response = await StoreClient.Instance.SearchAsync(query, StoreAssetType.Template, "relevance", page, cancellationToken: ct);
                if (ct.IsCancellationRequested || generation != _searchGeneration) return;
                _currentPage = page;
                _totalCount = response.Count;
                Callable.From(() =>
                {
                    if (!IsNodeUsable()) return; // The dialog may have been closed.
                    RenderTemplates(response, page);
                }).CallDeferred();
            }
            catch (OperationCanceledException)
            {
                // Superseded by a newer search.
            }
            catch (Exception ex)
            {
                if (ct.IsCancellationRequested || generation != _searchGeneration) return;
                GD.PrintErr($"Template search failed: {ex}");
                Callable.From(() =>
                {
                    if (!IsNodeUsable()) return; // The dialog may have been closed.
                    ClearTemplateList();
                    TemplateList.AddChild(new Label
                    {
                        Text = $"Search failed: {ex.Message}",
                        AutowrapMode = TextServer.AutowrapMode.Word
                    });
                    UpdateShowMoreButton();
                }).CallDeferred();
            }
        });
    }

    private void RenderTemplates(StoreSearchResponse response, int page)
    {
        if (page == 1) ClearTemplateList();
        if (response.Hits.Count == 0 && page == 1)
        {
            TemplateList.AddChild(new Label { Text = "No templates found." });
            UpdateShowMoreButton();
            return;
        }

        foreach (var hit in response.Hits)
            AddTemplateRow(hit.Asset);
        UpdateShowMoreButton();
    }

    private void ClearTemplateList()
    {
        foreach (var child in TemplateList.GetChildren())
        {
            if (child == _showMoreButton) continue;
            TemplateList.RemoveChild(child);
            child.QueueFree();
        }
    }

    private void UpdateShowMoreButton()
    {
        var totalPages = _totalCount <= 0 ? 0 : (int)Math.Ceiling((double)_totalCount / StoreClient.ResultsPerPage);
        if (_showMoreButton == null)
        {
            _showMoreButton = new Button { Text = "Show more..." };
            _showMoreButton.Pressed += () => RunSearch(_currentPage + 1);
        }

        var hasMore = totalPages > 0 && _currentPage < totalPages;
        if (hasMore && _showMoreButton.GetParent() == null)
            TemplateList.AddChild(_showMoreButton);
        else if (!hasMore && _showMoreButton.GetParent() != null)
            TemplateList.RemoveChild(_showMoreButton);
    }

    private void AddTemplateRow(StoreAsset asset)
    {
        var row = new Button
        {
            Text = asset.Name,
            Alignment = HorizontalAlignment.Left,
            SizeFlagsHorizontal = Control.SizeFlags.ExpandFill
        };
        row.Pressed += () => ShowTemplateDetails(asset);
        TemplateList.AddChild(row);
    }

    private void RenderLibraryTemplates(string filter)
    {
        _currentPage = 1;
        _totalCount = 0; // The local list is shown without paging.
        ClearTemplateList();

        var matches = _appContext.LibraryAssets
            .ToList()
            .Where(a => a.IsTemplate)
            .Where(a => string.IsNullOrWhiteSpace(filter) ||
                a.Name.Contains(filter, StringComparison.OrdinalIgnoreCase) ||
                a.Description.Contains(filter, StringComparison.OrdinalIgnoreCase))
            .OrderBy(a => a.Name, StringComparer.OrdinalIgnoreCase)
            .ToList();

        if (matches.Count == 0)
        {
            TemplateList.AddChild(new Label
            {
                Text = _appContext.LibraryAssets.Any(a => a.IsTemplate)
                    ? "No library templates match the search."
                    : "No library templates yet. Add one from the store details dialog, or import a .zip/folder in AssetLib > Library."
            });
            UpdateShowMoreButton();
            return;
        }

        foreach (var template in matches)
            AddLibraryRow(template);
        UpdateShowMoreButton();
    }

    private void AddLibraryRow(LibraryAssetModel template)
    {
        var row = new Button
        {
            Text = template.Name,
            Alignment = HorizontalAlignment.Left,
            SizeFlagsHorizontal = Control.SizeFlags.ExpandFill
        };
        row.Pressed += () => ShowLibraryTemplateDetails(template);
        TemplateList.AddChild(row);
    }

    #endregion

    #region Details

    private async void ShowTemplateDetails(StoreAsset asset)
    {
        var generation = ++_detailGeneration;
        _selectedStoreHit = asset;
        _selectedLibraryTemplate = null;
        TemplateShot.Texture = null;
        TemplateDesc.Text = "Loading...";
        LoadTemplateShot(asset);

        try
        {
            var detail = await StoreClient.Instance.GetAssetAsync(asset.Publisher.Slug, asset.Slug);
            if (generation != _detailGeneration || !IsNodeUsable()) return;

            var body = !string.IsNullOrWhiteSpace(detail.BodyBbcode) ? detail.BodyBbcode : detail.Description;
            var publisher = string.IsNullOrWhiteSpace(detail.Publisher.Name) ? detail.Publisher.Slug : detail.Publisher.Name;
            TemplateDesc.Text =
                $"[b]{detail.Name}[/b] by {publisher}\n\n" +
                (string.IsNullOrWhiteSpace(body) ? "No description provided." : body);
        }
        catch (Exception ex)
        {
            if (generation != _detailGeneration || !IsNodeUsable()) return;
            GD.PrintErr($"Failed to load template details: {ex}");
            TemplateDesc.Text = $"Could not load details: {ex.Message}";
        }
    }

    private void ShowLibraryTemplateDetails(LibraryAssetModel template)
    {
        _detailGeneration++; // Invalidate any in-flight store detail load.
        _selectedLibraryTemplate = template;
        _selectedStoreHit = null;
        TemplateShot.Texture = null;

        var version = string.IsNullOrWhiteSpace(template.Version) ? "" : $" ({template.Version})";
        var source = template.Publisher == "local" ? "imported from disk" : $"by {template.Publisher}";
        TemplateDesc.Text =
            $"[b]{template.Name}[/b] {source}{version}\n\n" +
            (string.IsNullOrWhiteSpace(template.Description) ? "No description provided." : template.Description);

        LoadShot(template.Thumbnail, template.FileTag);
    }

    private bool IsNodeUsable() => GodotObject.IsInstanceValid(this) && !IsQueuedForDeletion();

    private void LoadTemplateShot(StoreAsset asset) => LoadShot(asset.Thumbnail, asset.FileTag);

    private void LoadShot(string thumbnail, string fileTag)
    {
        if (string.IsNullOrWhiteSpace(thumbnail) ||
            !Uri.TryCreate(thumbnail, UriKind.Absolute, out var uri) ||
            !uri.Scheme.StartsWith("http"))
            return;

        var fileName = thumbnail.GetFile();
        if (string.IsNullOrEmpty(fileName)) fileName = "thumbnail";
        var target = GlobalSettings.StoreImageCachePath.PathJoin($"{fileTag}--{fileName}");

        if (File.Exists(target))
        {
            QueueShotLoad(target);
            return;
        }

        var existing = _imageDownloads.FirstOrDefault(x => x.Tag == target);
        if (existing != null)
        {
            AttachShotCallback(existing);
            return;
        }

        var download = new ImageDownloader(uri, target, target) { Tag = target };
        AttachShotCallback(download);
        download.DownloadImage();
        _imageDownloads.Add(download);
    }

    private void AttachShotCallback(ImageDownloader download)
    {
        // The event fires on a background thread; all node access is deferred.
        download.DownloadCompleted += (_, path) => QueueShotLoad(path, download);
    }

    private void QueueShotLoad(string path, ImageDownloader? source = null)
    {
        Callable.From(async void () =>
        {
            if (source != null) _imageDownloads.Remove(source);
            if (!IsNodeUsable()) return;
            var texture = await ImageUtils.LoadImage(path);
            if (texture != null && IsNodeUsable())
                TemplateShot.Texture = texture;
        }).CallDeferred();
    }

    #endregion

    #region Creation

    private void OnNextPressed()
    {
        if (IsLibraryMode)
        {
            if (_selectedLibraryTemplate == null)
            {
                OS.Alert("Select a template from the library first.", "No Template Selected");
                return;
            }
        }
        else if (_selectedStoreHit == null)
        {
            OS.Alert("Select a template first.", "No Template Selected");
            return;
        }

        BuildCreateDialog();
    }

    private bool IsLibraryMode => _categoryQuery == LibraryCategory;

    private void BuildCreateDialog()
    {
        var templateName = IsLibraryMode ? _selectedLibraryTemplate!.Name : _selectedStoreHit!.Name;

        var win = new Window
        {
            Title = "Create Project",
            Size = new Vector2I(540, 340),
            MinSize = new Vector2I(460, 280)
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

        // Embedded subwindows have no title bar, so the button row below is the
        // only way out: the form scrolls and the buttons stay pinned in view.
        var scroll = new ScrollContainer { SizeFlagsVertical = Control.SizeFlags.ExpandFill };
        vbox.AddChild(scroll);
        var form = new VBoxContainer { SizeFlagsHorizontal = Control.SizeFlags.ExpandFill };
        scroll.AddChild(form);
        form.AddThemeConstantOverride("separation", 10);

        form.AddChild(new Label { Text = $"Create a new project from \"{templateName}\"." });

        form.AddChild(new Label { Text = "Project name:" });
        var nameEdit = new LineEdit
        {
            Text = string.IsNullOrWhiteSpace(PrefilledName) ? templateName : PrefilledName
        };
        form.AddChild(nameEdit);

        form.AddChild(new Label { Text = "Project location:" });
        var locationRow = new HBoxContainer();
        locationRow.AddThemeConstantOverride("separation", 8);
        var dirEdit = new LineEdit
        {
            SizeFlagsHorizontal = Control.SizeFlags.ExpandFill,
            PlaceholderText = "Folder that will contain the project (defaults to your home folder)"
        };
        // Start from the configured default location when that folder exists.
        if (Directory.Exists(GlobalSettings.DefaultProjectLocation))
            dirEdit.Text = GlobalSettings.DefaultProjectLocation;
        locationRow.AddChild(dirEdit);
        var browseButton = new Button { Text = "Browse..." };
        locationRow.AddChild(browseButton);
        form.AddChild(locationRow);

        var statusLabel = new Label { AutowrapMode = TextServer.AutowrapMode.Word };
        form.AddChild(statusLabel);

        var buttonRow = new HBoxContainer();
        buttonRow.AddThemeConstantOverride("separation", 8);
        var createButton = new Button { Text = "Create Project" };
        var cancelButton = new Button { Text = "Cancel" };
        buttonRow.AddChild(createButton);
        buttonRow.AddChild(new Control { SizeFlagsHorizontal = Control.SizeFlags.ExpandFill });
        buttonRow.AddChild(cancelButton);
        vbox.AddChild(buttonRow);

        cancelButton.Pressed += () => win.QueueFree();

        // Godot 4 file dialogs cannot mix files and directories, so browsing
        // for the parent folder uses a dedicated OpenDir dialog.
        var dirPicker = new FileDialog
        {
            Access = FileDialog.AccessEnum.Filesystem,
            FileMode = FileDialog.FileModeEnum.OpenDir
        };
        AddChild(dirPicker);
        dirPicker.DirSelected += path => dirEdit.Text = path;
        browseButton.Pressed += () =>
        {
            dirPicker.Title = "Choose the folder that will contain the new project";
            dirPicker.PopupCentered(new Vector2I(760, 520));
        };

        createButton.Pressed += () => CreateProject(win, nameEdit, dirEdit, statusLabel, createButton);
    }

    private async void CreateProject(Window win, LineEdit nameEdit, LineEdit dirEdit, Label statusLabel, Button createButton)
    {
        var name = nameEdit.Text.Trim();
        if (string.IsNullOrWhiteSpace(name))
        {
            statusLabel.Text = "Enter a project name.";
            return;
        }
        if (name.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0)
        {
            statusLabel.Text = "The project name contains invalid characters.";
            return;
        }

        var parent = string.IsNullOrWhiteSpace(dirEdit.Text) ? DefaultProjectParent() : dirEdit.Text.Trim();
        if (!Directory.Exists(parent))
        {
            statusLabel.Text = $"The folder \"{parent}\" does not exist.";
            return;
        }
        var projectPath = Path.Join(parent, name);

        // The engine picked in the New Project dialog decides which release is
        // compatible; no selection means "no compatibility preference".
        EngineVersionModel? engine = null;
        if (EngineVersion.Selected >= 0 && EngineVersion.Selected < _engineModels.Count)
        {
            var id = (int)EngineVersion.GetItemId(EngineVersion.Selected);
            engine = _engineModels.FirstOrDefault(e => e.Id == id);
        }
        var engineVersion = engine?.Release?.Version;

        var libraryTemplate = IsLibraryMode ? _selectedLibraryTemplate : null;
        var storeHit = libraryTemplate == null ? _selectedStoreHit : null;

        createButton.Disabled = true;
        statusLabel.Text = libraryTemplate == null ? "Downloading the template..." : "Copying the library template...";

        AssetInstaller.InstallResult result;
        try
        {
            // Awaited directly, like AssetLib's install flow: continuations of an
            // async void handler resume on the UI thread, so the installer's
            // database writes stay single-threaded.
            result = await InstallChosenTemplateAsync(libraryTemplate, storeHit, projectPath, engineVersion);
        }
        catch (Exception ex)
        {
            GD.PrintErr($"Project creation failed: {ex}");
            statusLabel.Text = $"Project creation failed: {ex.Message}";
            createButton.Disabled = false;
            return;
        }

        if (!result.Success)
        {
            statusLabel.Text = result.Message;
            createButton.Disabled = false;
            return;
        }

        try
        {
            _appContext.ProjectFiles.Add(new ProjectFileModel
            {
                Name = name,
                Path = projectPath,
                ProjectFilePath = Path.Join(projectPath, "project.godot"),
                EngineVersion = engine
            });
            _appContext.SaveChanges();
        }
        catch (Exception ex)
        {
            GD.PrintErr($"Could not save the new project: {ex}");
            statusLabel.Text = $"The project was created, but saving its record failed: {ex.Message}";
            createButton.Disabled = false;
            return;
        }

        statusLabel.Text = $"Created {name}.";
        this.EmitSignalDeferred(SignalName.ProjectCreated);
        win.QueueFree();
        QueueFree();
    }

    private async Task<AssetInstaller.InstallResult> InstallChosenTemplateAsync(
        LibraryAssetModel? libraryTemplate,
        StoreAsset? storeHit,
        string projectPath,
        SemanticVersion? engineVersion)
    {
        var installer = new AssetInstaller();

        if (libraryTemplate != null)
            return await installer.InstallFromLibraryAsync(_appContext, libraryTemplate, projectPath);

        var detail = await StoreClient.Instance.GetAssetAsync(storeHit!.Publisher.Slug, storeHit.Slug);
        var releases = await StoreClient.Instance.GetReleasesAsync(storeHit.Publisher.Slug, storeHit.Slug);
        var release = StoreClient.SelectBestRelease(releases, engineVersion);
        if (release == null)
            return AssetInstaller.InstallResult.Fail(
                "No release of this template is compatible with the selected engine version.");
        return await installer.InstallTemplateAsync(_appContext, detail, release, projectPath);
    }

    private static string DefaultProjectParent()
    {
        var home = OS.GetEnvironment("HOME");
        if (string.IsNullOrWhiteSpace(home)) home = OS.GetEnvironment("USERPROFILE");
        return string.IsNullOrWhiteSpace(home) ? "." : home;
    }

    #endregion
}