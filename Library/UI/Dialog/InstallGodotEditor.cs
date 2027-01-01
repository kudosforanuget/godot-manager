#nullable enable
using System.Collections.Generic;
using System.Linq;
using System.Runtime.InteropServices;
using System.Text;
using Godot;
using GodotManager.Library.Database;
using GodotManager.Library.Managers;
using GodotManager.Library.Models;
using GodotManager.Library.Util;

namespace GodotManager.Library.UI.Dialog;

[SceneTree(root: "Nodes")]
public partial class InstallGodotEditor : PanelContainer
{
    private AppContext _appContext;
    private TabBar _tabBar;
    private EngineRelease? _selectedRelease;
    private EngineFlavor _selectedFlavor = EngineFlavor.Standard;
    private FeatureOption? _templatesFeature;
    private FeatureOption? _selfContained;
    // Filter menu state: the C#/Mono toggle is independent, the release
    // type items behave like radio buttons ("All Release Types" clears them).
    private bool _monoOnlyFilter;
    private string? _releaseTypeFilter;

    [Signal]
    public delegate void NewInstallCompletedEventHandler();
    
    [OnInstantiate]
    public void Initialize()
    {
        _appContext = MainWindow.GetInstance()!.Context;
    }
    
    public override partial void _Ready();
    
    [GodotOverride]
    public void OnReady()
    {
        InstallOptions.Visible = false;
        SelectVersion.Visible = true;
        CloseButton.Pressed += QueueFree;
        CloseButton2.Pressed += QueueFree;
        BackButton.Pressed += ResetStepOne;
        InstallButton.Pressed += HandleInstallQueue;

        _tabBar = GetNode<TabBar>("%TabBar");
        _tabBar.TabChanged += _ => RebuildReleaseList();
        SetupFilterMenu();
        RebuildReleaseList();
    }

    /// <summary>
    /// Builds the filter popup: an independent "Only C# / Mono builds" toggle
    /// plus single-select release type items (mirrors the old manager's
    /// TagSelection menu semantics).
    /// </summary>
    private void SetupFilterMenu()
    {
        var popup = FilterButton.GetPopup();
        popup.HideOnCheckableItemSelection = false;
        popup.AddCheckItem("Only C# / Mono builds", 0);
        popup.AddItem("Release Type", 1);
        popup.SetItemDisabled(1, true);
        popup.AddRadioCheckItem("All Release Types", 2);
        popup.AddRadioCheckItem("Stable", 3);
        popup.AddRadioCheckItem("Alpha", 4);
        popup.AddRadioCheckItem("Beta", 5);
        popup.AddRadioCheckItem("Release Candidate", 6);
        popup.AddRadioCheckItem("Dev", 7);
        popup.SetItemChecked(2, true);
        popup.IdPressed += HandleFilterIdPressed;
    }

    private void HandleFilterIdPressed(long id)
    {
        var popup = FilterButton.GetPopup();
        if (id == 0)
        {
            _monoOnlyFilter = !_monoOnlyFilter;
            popup.SetItemChecked(0, _monoOnlyFilter);
        }
        else if (id >= 2)
        {
            // Radio group: exactly one item stays checked.
            for (var i = 2; i < popup.ItemCount; i++)
                popup.SetItemChecked(i, i == id);

            _releaseTypeFilter = id switch
            {
                2 => null, // "All Release Types"
                _ => popup.GetItemText((int)id) == "Release Candidate" ? "RC" : popup.GetItemText((int)id),
            };
        }

        RebuildReleaseList();
    }

    /// <summary>
    /// Rebuilds the release list for the active tab, grouped into
    /// "Godot X.Y" foldable headers (the newest group starts unfolded).
    /// </summary>
    private void RebuildReleaseList()
    {
        ReleaseList.QueueFreeAllChildren();
        VBoxContainer latestContainer = new VBoxContainer();
        var discard = latestContainer;
        
        var lastVersion = SemanticVersion.Parse("0.0.0");
        
        foreach (var release in GetVisibleReleases())
        {
            if (lastVersion.Version.Major != release.Version.Major ||
                lastVersion.Version.Minor != release.Version.Minor)
            {
                lastVersion = release.Version;
                var header = new FoldableContainer();
                header.Title = $"Godot {lastVersion.Version.Major}.{lastVersion.Version.Minor}";
                latestContainer = new VBoxContainer();
                header.AddChild(latestContainer);

                header.Folded = !_appContext.IsLatestVersion(release);
                
                ReleaseList.AddChild(header);
            }

            var item = ReleaseItem.Instantiate(release);
            item.LatestRelease = _appContext.IsLatestVersion(release);
            latestContainer.AddChild(item);
            item.InstallEngine += HandleInstall;
        }
        discard.QueueFree();
    }

    /// <summary>
    /// The releases shown on the active tab:
    /// Official Releases – the latest stable release of every version line,
    /// Pre-releases – all dev/alpha/beta/rc builds,
    /// Archives – older stable releases (superseded patches and legacy lines).
    /// The filter menu (C#/Mono only, release type) is applied on top.
    /// </summary>
    private List<EngineRelease> GetVisibleReleases()
    {
        // The same release can exist in both the godot and godot-builds
        // repositories; show it once, preferring the canonical godot entry.
        var releases = _appContext.EngineReleases
            .ToList()
            .GroupBy(x => x.Version.ToNormalizedString())
            .Select(group => group.OrderByDescending(x => x.Repo == "godot").First())
            .ToList();

        var stables = releases.Where(x => !x.IsPrerelease).ToList();
        var latestPerLine = stables
            .GroupBy(x => (x.Version.Major, x.Version.Minor))
            .Select(line => line.OrderByDescending(x => x.Version).First())
            .ToHashSet();

        var tabReleases = _tabBar.CurrentTab switch
        {
            1 => releases.Where(x => x.IsPrerelease).OrderByDescending(x => x.Version).ToList(),
            2 => stables.Where(x => !latestPerLine.Contains(x)).OrderByDescending(x => x.Version).ToList(),
            _ => latestPerLine.OrderByDescending(x => x.Version).ToList(),
        };

        // Apply the filter menu on top of the active tab.
        if (_monoOnlyFilter)
            tabReleases = tabReleases.Where(x => x.DotnetUrl != "").ToList();
        if (_releaseTypeFilter != null)
            tabReleases = tabReleases.Where(x => x.ReleaseType == _releaseTypeFilter).ToList();

        return tabReleases;
    }

    private void HandleInstallQueue()
    {
        // Check if we have a Release
        if (_selectedRelease == null) return;

        var tagBuilder = new StringBuilder();
        tagBuilder.Append($"{_selectedRelease.Version.Major}.{_selectedRelease.Version.Minor}");
        if (_selectedRelease.Version.Build > 0)
            tagBuilder.Append($".{_selectedRelease.Version.Build}");
        tagBuilder.Append($"-{_selectedRelease.Version.SpecialVersion}");
        // Get our Tag and Options
        var tag = tagBuilder.ToString();
        var path = GlobalSettings.EngineCache.PathJoin(tag);
        var csharp = _selectedFlavor != EngineFlavor.Standard;
        var templates = _templatesFeature?.Install.ButtonPressed ?? false;
        var sc = _selfContained?.Install.ButtonPressed ?? false;
        
        // Get our Output Path and File Names
        var stdPack = path.PathJoin(_selectedRelease.StandardUrl.GetFile());
        var csharpPack = path.PathJoin(_selectedRelease.DotnetUrl.GetFile());
        var tmplPack = path.PathJoin(_selectedRelease.TemplateUrl.GetFile());
        var csharpTmplPack = path.PathJoin(_selectedRelease.DotnetTemplateUrl.GetFile());
        
        // Queue up our Downloads
        DownloadManager.Instance.QueueDownload(tag, _selectedRelease.StandardUrl, _selectedRelease.StandardSize,
            stdPack);
        if (csharp)
            DownloadManager.Instance.QueueDownload(tag, _selectedRelease.DotnetUrl, _selectedRelease.DotnetSize,
                csharpPack);
        if (templates)
            DownloadManager.Instance.QueueDownload(tag, _selectedRelease.TemplateUrl, _selectedRelease.TemplateSize,
                tmplPack);
        if (templates && csharp)
            DownloadManager.Instance.QueueDownload(tag, _selectedRelease.DotnetTemplateUrl, _selectedRelease.DotnetTemplateSize,
                csharpTmplPack);
        
        // Queue up our Install
        InstallManager.Instance.QueueInstall(tag, stdPack, GlobalSettings.EnginePath.PathJoin(tag));
        if (csharp) InstallManager.Instance.QueueInstall(tag, csharpPack, GlobalSettings.EnginePath.PathJoin(tag + "-mono"));
        if (sc) InstallManager.Instance.QueueInstall(tag, "", GlobalSettings.EnginePath.PathJoin(tag).PathJoin("._sc_"));
        if (sc && csharp) InstallManager.Instance.QueueInstall(tag, "", GlobalSettings.EnginePath.PathJoin(tag + "-mono").PathJoin("._sc_"));
        if (templates) InstallManager.Instance.QueueInstall(tag, tmplPack, DirHelper.GetEditorDataPath(tag, sc).PathJoin("export_templates"));
        if (templates & csharp) InstallManager.Instance.QueueInstall(tag, csharpTmplPack, DirHelper.GetEditorDataPath(tag + "-mono", sc).PathJoin("export_templates"));
        Hide();
        InstallManager.Instance.InstallTagCompleted += OnInstallTagCompleted;
    }

    private void OnInstallTagCompleted(string tag)
    {
        var csharp = _selectedFlavor != EngineFlavor.Standard;
        var standard = GlobalSettings.EnginePath.PathJoin(tag);
        var dotnet = GlobalSettings.EnginePath.PathJoin(tag + "-mono");
#if GODOT_LINUXBSD || GODOT_WINDOWS
        var res = CheckExecutable(standard);
        if (res != "") standard = res;
        if (csharp)
        {
            res = CheckExecutable(dotnet);
            if (res != "") dotnet = res;
        }
#elif GODOT_MACOS
        standard = standard.PathJoin("Godot.app/Contents/MacOS/Godot");
        dotnet = dotnet.PathJoin("Godot_mono.app/Contents/MacOS/Godot");
#endif
        var engine = new EngineVersion();
        engine.StandardEditor = standard;
        if (csharp)
            engine.DotnetEditor = dotnet;
        engine.Release = _selectedRelease;
        // The first install becomes the default engine unless the user
        // already has one marked as default.
        engine.IsDefault = !_appContext.EngineVersions.Any(e => e.IsDefault);
        _appContext.EngineVersions.Add(engine);
        _appContext.SaveChanges();
        this.EmitSignalDeferred(SignalName.NewInstallCompleted);
        InstallManager.Instance.InstallTagCompleted -= OnInstallTagCompleted;
        QueueFree();
    }

    private string CheckExecutable(string path)
    {
        var arch = RuntimeInformation.OSArchitecture;
        foreach (var file in DirAccess.GetFilesAt(path))
        {
#if GODOT_LINUXBSD
            if (!file.StartsWith("Godot")) continue;
            if (arch == Architecture.X64)
            {
                if (!file.EndsWith(".x86_64") && !file.EndsWith(".64")) continue;
            }
            else if (arch == Architecture.X86)
            {
                if (!file.EndsWith(".x86_32") && !file.EndsWith(".32")) continue;
            }
            else if (arch == Architecture.Arm)
            {
                if (System.Environment.Is64BitProcess)
                {
                    if (!file.EndsWith(".arm64")) continue;
                }
                else
                {
                    if (!file.EndsWith(".arm32")) continue;
                }
            }
#elif GODOT_WINDOWS
            if (!file.StartsWith("Godot")) continue;
            if (!file.EndsWith(".exe")) continue;
#endif
            return path.PathJoin(file);
        }

        return "";
    }

    private void ResetStepOne()
    {
        InstallOptions.Visible = false;
        SelectVersion.Visible = true;
        _selectedRelease = null;
        _selectedFlavor = EngineFlavor.Standard;

        if (_templatesFeature != null)
        {
            _templatesFeature.QueueFree();
            _templatesFeature = null;
        }

        if (_selfContained != null)
        {
            _selfContained.QueueFree();
            _selfContained = null;
        }
    }

    private void HandleInstall(ReleaseItem item)
    {
        if (item.Release == null) return;
        
        _selectedRelease = item.Release;
        // The row's Standard/.NET/Both selector decides which editors get downloaded.
        _selectedFlavor = item.Flavor;
        SelectVersion.Visible = false;
        InstallOptions.Visible = true;
        
        InstallTitle.Text = $"Godot {_selectedRelease.Version}";
        
        if (_selectedRelease.TemplateUrl != "")
        {
            _templatesFeature = FeatureOption.Instantiate("Template Support", _selectedRelease.TemplateSize);
            _templatesFeature.Install.Pressed += UpdateBytes;
            _templatesFeature.HintTooltip = """
                                            Provides the standard template support, for exporting Godot Projects
                                             to their final executable format for distribution.
                                            """;
            AvailableFeatures.AddChild(_templatesFeature);
        }

        _selfContained = FeatureOption.Instantiate("Self Contained Install", -1);
        _selfContained.Install.ButtonPressed = true;
        _selfContained.HintTooltip = """
                                     Installs the Godot editor with a self-contained folder for editor data.
                                     When this is not enabled, Godot will store to the normal global configuration location.
                                     """;
        AvailableFeatures.AddChild(_selfContained);
        UpdateBytes();
    }

    private void UpdateBytes()
    {
        if (_selectedRelease == null) return;
        var initBytes = (decimal)_selectedRelease.StandardSize;
        // The row's flavor selector already decided on the .NET editor download.
        if (_selectedFlavor != EngineFlavor.Standard)
            initBytes += _selectedRelease.DotnetSize;

        if (_templatesFeature != null && _templatesFeature.Install.IsPressed())
        {
            initBytes += _selectedRelease.TemplateSize;
            if (_selectedFlavor != EngineFlavor.Standard)
                initBytes += _selectedRelease.DotnetTemplateSize;
        }

        RequiredSize.Text = initBytes.FormatSize();
    }
}
