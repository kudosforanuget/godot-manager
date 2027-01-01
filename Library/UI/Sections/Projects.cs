#nullable enable
using Godot;
using System;
using System.Diagnostics;
using System.IO;
using System.Linq;
using GodotManager.Library.Managers;
using GodotManager.Library.Models;
using GodotManager.Library.Network.Store;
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

        OpenGodot.Pressed += OpenSelectedProject;

        Populate();
    }

    public void Clear()
    {
        ProjectList.Clear();
    }

    /// <summary>
    /// Rebuilds the project list from the database, most recently created first.
    /// </summary>
    private void Populate()
    {
        var db = MainWindow.GetInstance()?.Context;
        if (db == null) return;

        ProjectList.Clear();
        var projects = db.ProjectFiles
            .Include(p => p.EngineVersion)
            .ThenInclude(e => e.Release)
            .OrderByDescending(p => p.Id)
            .ToList();
        foreach (var project in projects)
        {
            var line = ProjectLineItem.Instantiate(project);
            line.ProjectSelected += () => ToggleDetails(project.Id);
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

    #region Helpers

    /// <summary>
    /// Mirrors AssetInstaller.NormalizeDir (private there): an absolute path
    /// without a trailing separator, so install records match the project no
    /// matter how either path was written.
    /// </summary>
    private static bool SameDirectory(string a, string b)
    {
        try
        {
            return Path.GetFullPath(a).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar)
                == Path.GetFullPath(b).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        }
        catch (Exception)
        {
            return false;
        }
    }

    private static string Elide(string text, int maxLength) =>
        string.IsNullOrEmpty(text) || text.Length <= maxLength ? text : text[..(maxLength - 1)] + "...";

    #endregion
}