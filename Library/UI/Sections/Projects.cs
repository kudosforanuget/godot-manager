#nullable enable
using Godot;
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using GodotManager.Library.Managers;
using GodotManager.Library.Models;
using GodotManager.Library.Network.Store;
using GodotManager.Library.Util;
using Microsoft.EntityFrameworkCore;

namespace GodotManager.Library.UI.Sections;

[GlobalClass, Tool, SceneTree(root: "Nodes")]
public partial class Projects : PanelContainer
{
    public override partial void _Ready();

    /// <summary>
    /// Id of the project whose details panel is currently shown, or null when
    /// the panel is closed. Stored as an Id so the selection survives list
    /// rebuilds: Populate() re-resolves it after repopulating.
    /// </summary>
    private int? _selectedProjectId;
    private ProjectFile? _panelProject;
    private ConfirmationDialog? _confirmDialog;
    private InstalledStoreAsset? _pendingUninstall;

    /// <summary>
    /// True while a directory scan is running, so repeated "Scan Directories
    /// Now" clicks cannot start overlapping scans.
    /// </summary>
    private bool _scanning;

    /// <summary>
    /// The row built for each project in the list, keyed by project Id, so
    /// post-install/uninstall updates can refresh a row's plugin badge
    /// without rebuilding the whole list.
    /// </summary>
    private readonly Dictionary<int, ProjectLineItem> _linesById = new();

    [GodotOverride]
    public void OnReady()
    {
        CreateProject.Pressed += () =>
        {
            var dlg = NewProject.Instantiate();
            MainWindow.GetInstance()!.AddChild(dlg);
            // Custom models cannot travel through Godot signals, so the dialog
            // emits a plain ProjectCreated event and the list is re-queried.
            dlg.ProjectCreated += Populate;
        };

        AddPlugin.Pressed += OpenAddPluginDialog;
        OpenGodot.Pressed += OpenSelectedProject;

        Populate();

        // Once per startup, look for projects in the configured folders when
        // auto-scan is enabled. Runs in the background; the list refreshes
        // itself when new projects show up.
        if (GlobalSettings.EnableAutoScan && GlobalSettings.ScanDirs.Count > 0)
            AutoScanOnStartup();
    }

    /// <summary>
    /// Startup auto-scan: registers projects found in the configured scan
    /// directories without bothering the user with a dialog.
    /// </summary>
    private async void AutoScanOnStartup()
    {
        try
        {
            var added = await ScanNowAsync();
            if (added > 0)
                GD.Print($"Project auto-scan registered {added} new project(s).");
        }
        catch (Exception ex)
        {
            GD.PrintErr($"Project auto-scan failed: {ex}");
        }
    }

    /// <summary>
    /// Scans folders for projects and refreshes the list when anything new
    /// was found. Returns the number of newly registered projects, or -1 when
    /// a scan is already running. <paramref name="directories"/> overrides the
    /// configured scan dirs; used by the settings dialog ("Scan Directories
    /// Now"), which scans its unsaved edit, and by the startup auto-scan.
    /// </summary>
    public async Task<int> ScanNowAsync(IEnumerable<string>? directories = null)
    {
        var db = MainWindow.GetInstance()?.Context;
        if (db == null || _scanning) return -1;

        _scanning = true;
        try
        {
            var added = await ProjectScanner.ScanDirectoriesAsync(db, directories ?? GlobalSettings.ScanDirs);
            if (added > 0) Populate();
            return added;
        }
        finally
        {
            _scanning = false;
        }
    }

    public void Clear()
    {
        ProjectList.Clear();
    }

    /// <summary>
    /// Rebuilds the project list from the database, most recently created first.
    /// </summary>
    public void Populate()
    {
        var db = MainWindow.GetInstance()?.Context;
        if (db == null) return;

        ProjectList.Clear();
        _linesById.Clear();

        // Installed-plugin counts per project folder, for the row badges.
        var addonCounts = new Dictionary<string, int>();
        foreach (var record in db.InstalledStoreAssets.Where(r => r.Type == 0).ToList())
        {
            var dir = NormalizeDir(record.ProjectPath);
            if (dir == null) continue;
            addonCounts[dir] = addonCounts.GetValueOrDefault(dir) + 1;
        }

        var projects = db.ProjectFiles
            .Include(p => p.EngineVersion)
            .ThenInclude(e => e.Release)
            .OrderByDescending(p => p.Id)
            .ToList();
        foreach (var project in projects)
        {
            var projectDir = NormalizeDir(project.Path);
            var line = ProjectLineItem.Instantiate(project);
            line.SetAddonCount(projectDir != null ? addonCounts.GetValueOrDefault(projectDir) : 0);
            line.ProjectSelected += () => ToggleDetails(project.Id);
            _linesById[project.Id] = line;
            ProjectList.AddItem(line);
        }

        // Re-resolve the open panel: keep it when the project still exists,
        // close it otherwise (e.g. it was removed in another view).
        if (_selectedProjectId == null) return;
        var selected = projects.FirstOrDefault(p => p.Id == _selectedProjectId);
        if (selected == null)
            CloseDetails();
        else
            ShowProjectDetails(selected);
    }

    #region Details panel

    /// <summary>
    /// Row clicks toggle: clicking the already-selected project closes the
    /// panel, clicking any other project (re)opens it for that project.
    /// </summary>
    private void ToggleDetails(int projectId)
    {
        if (_selectedProjectId == projectId)
        {
            CloseDetails();
            return;
        }

        var db = MainWindow.GetInstance()?.Context;
        if (db == null) return;
        var project = db.ProjectFiles
            .Include(p => p.EngineVersion)
            .ThenInclude(e => e.Release)
            .FirstOrDefault(p => p.Id == projectId);
        if (project == null)
        {
            CloseDetails();
            return;
        }

        ShowProjectDetails(project);
    }

    private void CloseDetails()
    {
        _selectedProjectId = null;
        _panelProject = null;
        ProjectDetails.Visible = false;
    }

    private void ShowProjectDetails(ProjectFile project)
    {
        _selectedProjectId = project.Id;
        _panelProject = project;

        ProjectName.Text = string.IsNullOrWhiteSpace(project.Name) ? project.Path : project.Name;
        ProjectPath.Text = project.Path;
        ProjectPath.TooltipText = project.Path;

        // Same badge logic as the row: normalized version plus a MONO marker
        // when a .NET editor is linked. Stays blank when no engine is linked.
        var engine = project.EngineVersion;
        var release = engine?.Release;
        EngineLabel.Text = release == null
            ? ""
            : "Engine: " + release.Version.ToNormalizedStringNoSpecial() +
              (!string.IsNullOrEmpty(engine!.DotnetEditor) ? " - MONO" : "");

        var exe = GetEngineExe(engine);
        OpenGodot.Disabled = exe == null;
        OpenGodot.TooltipText = exe == null
            ? "No engine executable is available for this project."
            : "";

        BuildPluginList(project);
        ProjectDetails.Visible = true;
    }

    private static string? GetEngineExe(EngineVersion? engine)
    {
        if (engine == null) return null;
        // Prefer the .NET editor when installed: it opens both C# and GDScript
        // projects, while the standard editor cannot open C# ones.
        var exe = !string.IsNullOrEmpty(engine.DotnetEditor) ? engine.DotnetEditor : engine.StandardEditor;
        return exe != "" && File.Exists(exe) ? exe : null;
    }

    private void OpenSelectedProject()
    {
        var project = _panelProject;
        if (project == null) return;

        var exe = GetEngineExe(project.EngineVersion);
        if (exe == null)
        {
            GD.PrintErr("Cannot open the project: no engine executable found.");
            OS.Alert("The engine executable was not found. It may have been moved or deleted.",
                "Open in Godot");
            return;
        }

        try
        {
            Process.Start(new ProcessStartInfo
            {
                FileName = exe,
                WorkingDirectory = exe.GetBaseDir(),
                UseShellExecute = false,
                ArgumentList = { "--path", project.Path },
            });
        }
        catch (Exception ex)
        {
            GD.PrintErr($"Failed to launch Godot: {ex.Message}");
        }
    }

    /// <summary>
    /// Rebuilds the plugin rows of the open panel. Only addon installs are
    /// listed: template installs record the whole project tree under the
    /// project folder, and uninstalling such a record would delete the
    /// project itself.
    /// </summary>
    private void BuildPluginList(ProjectFile project)
    {
        var db = MainWindow.GetInstance()?.Context;
        if (db == null) return;

        // Free previously built rows but keep the NoPlugins placeholder, which
        // is part of the scene rather than a built row.
        foreach (Node child in PluginList.GetChildren())
        {
            if (child == NoPlugins) continue;
            PluginList.RemoveChild(child);
            child.QueueFree();
        }

        var records = db.InstalledStoreAssets
            .ToList()
            .Where(r => r.Type == 0 && SameDirectory(r.ProjectPath, project.Path))
            .OrderByDescending(r => r.InstalledAt)
            .ToList();

        // Keep the row badge in sync with the records just listed.
        if (_linesById.TryGetValue(project.Id, out var line))
            line.SetAddonCount(records.Count);

        if (records.Count == 0)
        {
            NoPlugins.Visible = true;
            return;
        }
        NoPlugins.Visible = false;

        foreach (var record in records)
        {
            var name = StoreClient.TryGetCachedDisplayName(record.Publisher, record.Slug) ?? record.Key;
            var source = record.Source == 1 ? "from library" : "downloaded";
            var meta = string.IsNullOrWhiteSpace(record.ReleaseVersion)
                ? source
                : $"{record.ReleaseVersion} · {source}";

            var row = new HBoxContainer();
            row.AddThemeConstantOverride("separation", 8);

            var info = new VBoxContainer();
            info.AddThemeConstantOverride("separation", 2);
            info.SizeFlagsHorizontal = Control.SizeFlags.ExpandFill;

            info.AddChild(new Label
            {
                Text = Elide(name, 36),
                TooltipText = name,
            });
            var metaLabel = new Label { Text = meta };
            metaLabel.AddThemeColorOverride("font_color", new Color(0.62f, 0.62f, 0.62f));
            info.AddChild(metaLabel);

            row.AddChild(info);

            var uninstall = new Button { Text = "Uninstall", SizeFlagsVertical = Control.SizeFlags.ShrinkCenter };
            uninstall.Pressed += () => ConfirmUninstall(record, name);
            row.AddChild(uninstall);

            PluginList.AddChild(row);
        }
    }

    private void ConfirmUninstall(InstalledStoreAsset record, string displayName)
    {
        _pendingUninstall = record;
        var dialog = EnsureConfirmDialog();
        dialog.DialogText =
            $"Uninstall {displayName} ({record.ReleaseVersion})?\n\n" +
            $"Only files installed by the store will be removed from:\n{record.ProjectPath}";
        dialog.PopupCentered();
    }

    private ConfirmationDialog EnsureConfirmDialog()
    {
        if (_confirmDialog != null) return _confirmDialog;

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
            // The project list itself does not change; just rebuild the rows.
            if (_panelProject != null) BuildPluginList(_panelProject);
        };
        _confirmDialog.Canceled += () => _pendingUninstall = null;
        return _confirmDialog;
    }

    #endregion

    #region Add plugin picker

    /// <summary>
    /// Opens the "Add Plugin" picker for the project shown in the details
    /// panel: lists the plugin library entries and installs the chosen one
    /// into the project. Built as a code Window like the AssetLib/NewProject
    /// dialogs; store search can be added as a second source later.
    /// </summary>
    private void OpenAddPluginDialog()
    {
        var project = _panelProject;
        if (project == null) return;

        var win = new Window
        {
            Title = $"Add Plugin - {GetProjectDisplayName(project)}",
            Size = new Vector2I(560, 480),
            MinSize = new Vector2I(440, 320)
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

        vbox.AddChild(new Label
        {
            Text = $"Install a plugin from the library into {GetProjectDisplayName(project)}.",
            AutowrapMode = TextServer.AutowrapMode.Word
        });

        var status = new Label
        {
            Visible = false,
            AutowrapMode = TextServer.AutowrapMode.Word
        };
        vbox.AddChild(status);

        var scroll = new ScrollContainer { SizeFlagsVertical = Control.SizeFlags.ExpandFill };
        vbox.AddChild(scroll);
        var listBox = new VBoxContainer { SizeFlagsHorizontal = Control.SizeFlags.ExpandFill };
        listBox.AddThemeConstantOverride("separation", 8);
        scroll.AddChild(listBox);

        var empty = new Label
        {
            Text = "The plugin library is empty. Download plugins from the Assets tab first.",
            Visible = false,
            AutowrapMode = TextServer.AutowrapMode.Word
        };
        listBox.AddChild(empty);

        var footer = new HBoxContainer();
        footer.AddChild(new Control { SizeFlagsHorizontal = Control.SizeFlags.ExpandFill });
        var close = new Button { Text = "Close" };
        close.Pressed += () => win.QueueFree();
        footer.AddChild(close);
        vbox.AddChild(footer);

        // (Re)build the row list; called once now and again after every
        // install attempt so the Installed states stay correct.
        void RebuildRows()
        {
            foreach (Node child in listBox.GetChildren())
            {
                if (child == empty) continue;
                listBox.RemoveChild(child);
                child.QueueFree();
            }

            var db = MainWindow.GetInstance()?.Context;
            if (db == null) return;

            var assets = db.LibraryAssets
                .Where(a => a.Type == 0)
                .OrderByDescending(a => a.AddedAt)
                .ToList();
            empty.Visible = assets.Count == 0;

            // Materialized first: SameDirectory cannot be translated to SQL.
            var projectRecords = db.InstalledStoreAssets
                .ToList()
                .Where(r => r.Type == 0 && SameDirectory(r.ProjectPath, project.Path))
                .ToList();

            foreach (var asset in assets)
            {
                var row = new HBoxContainer();
                row.AddThemeConstantOverride("separation", 8);

                var info = new VBoxContainer();
                info.AddThemeConstantOverride("separation", 2);
                info.SizeFlagsHorizontal = Control.SizeFlags.ExpandFill;

                var name = string.IsNullOrWhiteSpace(asset.Name) ? asset.Key : asset.Name;
                info.AddChild(new Label
                {
                    Text = Elide(name, 40),
                    TooltipText = string.IsNullOrWhiteSpace(asset.Description) ? name : asset.Description,
                });
                var version = string.IsNullOrWhiteSpace(asset.Version) ? "local" : asset.Version;
                var meta = asset.IsLocal ? $"{version} · imported from disk" : $"{version} · {asset.Publisher}";
                var metaLabel = new Label { Text = meta };
                metaLabel.AddThemeColorOverride("font_color", new Color(0.62f, 0.62f, 0.62f));
                info.AddChild(metaLabel);

                row.AddChild(info);

                // Already in this project? Keyed on publisher/slug/version
                // like the install records; note a second version install
                // replaces the record for the same publisher/slug.
                var installed = projectRecords.Any(r =>
                    r.Publisher == asset.Publisher
                    && r.Slug == asset.Slug
                    && r.ReleaseVersion == asset.Version);

                var install = new Button
                {
                    Text = installed ? "Installed" : "Install",
                    Disabled = installed,
                    SizeFlagsVertical = Control.SizeFlags.ShrinkCenter
                };
                if (!installed)
                    install.Pressed += () => StartPickerInstall(asset, project, status, RebuildRows);
                row.AddChild(install);

                listBox.AddChild(row);
            }
        }

        RebuildRows();
    }

    private async void StartPickerInstall(LibraryAsset asset, ProjectFile project, Label status, Action rebuildRows)
    {
        var db = MainWindow.GetInstance()?.Context;
        if (db == null) return;

        SetPickerStatus(status, $"Copying to {project.Path}...");
        var installer = new AssetInstaller();
        AssetInstaller.InstallResult result;
        try
        {
            result = await installer.InstallFromLibraryAsync(db, asset, project.Path);
        }
        catch (Exception ex)
        {
            GD.PrintErr($"Library installation failed: {ex}");
            SetPickerStatus(status, $"Installation failed: {ex.Message}");
            rebuildRows();
            return;
        }

        if (result.Success)
        {
            SetPickerStatus(status, $"Installed {result.InstalledFiles.Count} files into {project.Path}.");
            // Refresh the panel's plugin rows and the project row badge.
            if (_panelProject != null) BuildPluginList(_panelProject);
        }
        else
        {
            SetPickerStatus(status, result.Message);
        }
        rebuildRows();
    }

    private static void SetPickerStatus(Label status, string message)
    {
        status.Text = message;
        status.Visible = !string.IsNullOrEmpty(message);
    }

    #endregion

    #region Helpers

    /// <summary>
    /// Mirrors AssetInstaller.NormalizeDir (private there): an absolute path
    /// without a trailing separator, so install records match the project no
    /// matter how either path was written. Null when the path cannot be
    /// normalized.
    /// </summary>
    private static string? NormalizeDir(string path)
    {
        try
        {
            return Path.GetFullPath(path).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        }
        catch (Exception)
        {
            return null;
        }
    }

    private static bool SameDirectory(string a, string b)
    {
        var dirA = NormalizeDir(a);
        return dirA != null && dirA == NormalizeDir(b);
    }

    private static string Elide(string text, int maxLength) =>
        string.IsNullOrEmpty(text) || text.Length <= maxLength ? text : text[..(maxLength - 1)] + "...";

    /// <summary>
    /// Display name for a project: its Name when set, otherwise the last
    /// folder segment of its path (mirrors AssetLib.GetProjectDisplayName).
    /// </summary>
    private static string GetProjectDisplayName(ProjectFile project)
    {
        if (!string.IsNullOrWhiteSpace(project.Name)) return project.Name;
        if (string.IsNullOrWhiteSpace(project.Path)) return "Project";

        var trimmed = project.Path.TrimEnd('\\', '/');
        var index = Math.Max(trimmed.LastIndexOf('\\'), trimmed.LastIndexOf('/'));
        var name = index >= 0 ? trimmed[(index + 1)..] : trimmed;
        return string.IsNullOrEmpty(name) ? project.Path : name;
    }

    #endregion
}