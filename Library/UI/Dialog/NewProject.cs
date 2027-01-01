using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Godot;
using GodotManager;
using GodotManager.Library.Database;
using GodotManager.Library.Network;
using GodotManager.Library.Network.Store;
using GodotManager.Library.Util;
using Microsoft.EntityFrameworkCore;
using AppContext = GodotManager.Library.Database.AppContext;
using Timer = Godot.Timer;

[SceneTree(root: "Nodes")]
public partial class NewProject : PanelContainer
{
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
        for (var i = 0; i < versions.Count; i++)
        {
            EngineVersion.AddItem(versions[i].VersionTag, versions[i].Id);
            // Preselect the engine marked as default in the installs list.
            if (versions[i].IsDefault)
                EngineVersion.Select(i);
        }

        CloseButton.Pressed += QueueFree;
        Cancel.Pressed += QueueFree;

        _searchTimer = new Timer { OneShot = true, WaitTime = 0.4 };
        AddChild(_searchTimer);
        _searchTimer.Timeout += () => RunSearch(1);

        AllTemplates.Pressed += () => SetCategory("");
        CoreTemplates.Pressed += () => SetCategory("core");
        Samples.Pressed += () => SetCategory("sample");
        Learn.Pressed += () => SetCategory("learn");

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

    #endregion

    #region Details

    private async void ShowTemplateDetails(StoreAsset asset)
    {
        var generation = ++_detailGeneration;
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

    private bool IsNodeUsable() => GodotObject.IsInstanceValid(this) && !IsQueuedForDeletion();

    private void LoadTemplateShot(StoreAsset asset)
    {
        if (string.IsNullOrWhiteSpace(asset.Thumbnail) ||
            !Uri.TryCreate(asset.Thumbnail, UriKind.Absolute, out var uri) ||
            !uri.Scheme.StartsWith("http"))
            return;

        var fileName = asset.Thumbnail.GetFile();
        if (string.IsNullOrEmpty(fileName)) fileName = "thumbnail";
        var target = GlobalSettings.StoreImageCachePath.PathJoin($"{asset.FileTag}--{fileName}");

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
}