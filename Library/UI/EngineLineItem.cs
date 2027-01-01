using Godot;
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using GodotManager;
using GodotManager.Library.Models;
using GodotManager.Library.Util;

[SceneTree(root: "Nodes")]
public partial class EngineLineItem : PanelContainer
{
    /// <summary>
    /// Emitted after this install changed in a way that affects the whole list
    /// (uninstalled, or another engine became the default), so the installs
    /// section can rebuild itself.
    /// </summary>
    [Signal]
    public delegate void ListChangedEventHandler();

    private const int LaunchId = 0;
    private const int OpenFolderId = 1;
    private const int CopyLocationId = 2;
    private const int SetDefaultId = 3;
    private const int UninstallId = 4;

    private EngineVersion? Engine;
    private PopupMenu? _optionsMenu;
    private ConfirmationDialog? _confirmDialog;

    [OnInstantiate]
    public void Initialize(EngineVersion version)
    {
        Engine = version;
    }

    public override partial void _Ready();

    [GodotOverride]
    public void OnReady()
    {
        if (Engine == null || Engine.Release == null) return;
        var release = Engine.Release;
        var vers = release.Version;
        MajMinVersion.Text = $"Godot {vers.Major}.{vers.Minor}";
        FullVersion.Text = $"({vers.Major}.{vers.Minor}.{vers.Build}-{vers.SpecialVersion})";

        // Install details, old-manager style: where the archive came from, how
        // big it is and where the engine lives on disk. DotnetEditor is null
        // for GDScript-only installs.
        var hasDotnet = !string.IsNullOrEmpty(Engine.DotnetEditor);
        var source = release.StandardUrl != "" ? release.StandardUrl : release.DotnetUrl;
        SourceLabel.Text = source == "" ? "Source: Unknown" : $"Source: {source}";
        SourceLabel.TooltipText = SourceLabel.Text;
        var size = release.StandardSize + (hasDotnet ? release.DotnetSize : 0);
        SizeLabel.Text = size <= 0 ? "Size: Unknown" : $"Size: {size.FormatSize()}";
        LocationLabel.Text = Engine.StandardInstallPath;
        LocationLabel.TooltipText = Engine.StandardInstallPath;

        Tags.QueueFreeAllChildren();
        if (Engine.IsDefault)
            Tags.AddChild(Tag.Instantiate("Default"));
        var tag = Tag.Instantiate("Editor");
        Tags.AddChild(tag);
        if (hasDotnet)
        {
            tag = Tag.Instantiate(Engine.IsGodot4 ? "Dotnet" : "Mono");
            Tags.AddChild(tag);
        }

        if (Engine.HasTemplate)
        {
            tag = Tag.Instantiate("Standard Templates");
            Tags.AddChild(tag);
        }

        // HasDotnetTemplate walks the DotnetEditor path, which is null for
        // GDScript-only installs, so only ask when a .NET editor exists.
        if (hasDotnet && Engine.HasDotnetTemplate)
        {
            tag = Tag.Instantiate(Engine.IsGodot4 ? "Dotnet Templates" : "Mono Templates");
            Tags.AddChild(tag);
        }

        EngineOptions.TooltipText = "Engine options";
        BuildOptionsMenu();
        BuildConfirmDialog();
    }

    #region Options Menu

    private void BuildOptionsMenu()
    {
        _optionsMenu = new PopupMenu();
        AddChild(_optionsMenu);
        _optionsMenu.AddItem("Launch", LaunchId);
        _optionsMenu.AddItem("Open Folder", OpenFolderId);
        _optionsMenu.AddItem("Copy Location", CopyLocationId);
        _optionsMenu.AddItem("Set as Default", SetDefaultId);
        _optionsMenu.AddSeparator();
        _optionsMenu.AddItem("Uninstall", UninstallId);
        _optionsMenu.IdPressed += HandleOptionIdPressed;
        EngineOptions.Pressed += ShowOptionsMenu;
    }

    private void ShowOptionsMenu()
    {
        if (Engine == null) return;
        // Already the default: nothing to set.
        _optionsMenu.SetItemDisabled(SetDefaultId, Engine.IsDefault);
        var pos = EngineOptions.GetGlobalPosition();
        _optionsMenu.Position = new Vector2I((int)pos.X, (int)(pos.Y + EngineOptions.Size.Y) + 2);
        _optionsMenu.Popup();
    }

    private void HandleOptionIdPressed(long id)
    {
        if (Engine == null) return;
        switch (id)
        {
            case LaunchId:
                LaunchEngine();
                break;
            case OpenFolderId:
                OpenInstallFolder();
                break;
            case CopyLocationId:
                CopyLocation();
                break;
            case SetDefaultId:
                SetAsDefault();
                break;
            case UninstallId:
                ConfirmUninstall();
                break;
        }
    }

    #endregion

    #region Row Actions

    private void LaunchEngine()
    {
        if (Engine == null) return;
        // Prefer the .NET editor when installed: it opens both C# and GDScript
        // projects, while the standard editor cannot open C# ones.
        var exe = !string.IsNullOrEmpty(Engine.DotnetEditor) ? Engine.DotnetEditor : Engine.StandardEditor;
        if (exe == "" || !File.Exists(exe))
        {
            GD.PrintErr($"Cannot launch engine: executable not found ({exe}).");
            OS.Alert("The engine executable was not found. It may have been moved or deleted.",
                "Launch Engine");
            return;
        }

        try
        {
            Process.Start(new ProcessStartInfo
            {
                FileName = exe,
                WorkingDirectory = exe.GetBaseDir(),
                UseShellExecute = false,
            });
        }
        catch (Exception ex)
        {
            GD.PrintErr($"Failed to launch engine: {ex.Message}");
        }
    }

    private void OpenInstallFolder()
    {
        if (Engine == null) return;
        var dir = Engine.StandardInstallPath;
        if (!Directory.Exists(dir))
            Directory.CreateDirectory(dir);
        OS.ShellOpen(dir);
    }

    private void CopyLocation()
    {
        if (Engine == null) return;
        DisplayServer.ClipboardSet(Engine.StandardInstallPath);
        OS.Alert("Location copied to clipboard.", "Copy Engine Location");
    }

    private void SetAsDefault()
    {
        var db = MainWindow.GetInstance()?.Context;
        if (db == null || Engine == null) return;
        foreach (var other in db.EngineVersions.ToList())
            other.IsDefault = other.Id == Engine.Id;
        db.SaveChanges();
        this.EmitSignalDeferred(SignalName.ListChanged);
    }

    #endregion

    #region Uninstall

    private void BuildConfirmDialog()
    {
        _confirmDialog = new ConfirmationDialog();
        _confirmDialog.SetOkButtonText("Uninstall");
        _confirmDialog.SetCancelButtonText("Cancel");
        AddChild(_confirmDialog);
        _confirmDialog.Confirmed += HandleUninstallConfirmed;
    }

    private void ConfirmUninstall()
    {
        if (Engine == null) return;
        var text =
            $"Uninstall Godot {Engine.VersionTag}?\n\n" +
            $"This will remove the engine files from:\n{Engine.StandardInstallPath}";
        if (!string.IsNullOrEmpty(Engine.DotnetEditor))
            text += $"\n{Engine.DotnetInstallPath}";
        text += $"\n\nCached downloads in\n{GlobalSettings.EngineCache.PathJoin(Engine.VersionTag)} " +
                "will be removed as well.";
        _confirmDialog.DialogText = text;
        _confirmDialog.PopupCentered();
    }

    private void HandleUninstallConfirmed()
    {
        var db = MainWindow.GetInstance()?.Context;
        if (db == null || Engine == null) return;

        // Remove the installed engine folders. DirAccess has no recursive
        // delete, so System.IO is used here. DotnetInstallPath is only valid
        // when a .NET editor was installed.
        var dirs = new List<string> { Engine.StandardInstallPath };
        if (!string.IsNullOrEmpty(Engine.DotnetEditor))
            dirs.Add(Engine.DotnetInstallPath);
        var failed = new List<string>();
        foreach (var dir in dirs)
        {
            if (dir == "" || !Directory.Exists(dir)) continue;
            try
            {
                Directory.Delete(dir, true);
            }
            catch (Exception ex)
            {
                GD.PrintErr($"Failed to delete {dir}: {ex.Message}");
                failed.Add(dir);
            }
        }

        // The cached download archives are disposable; failures are only logged.
        var cacheDir = GlobalSettings.EngineCache.PathJoin(Engine.VersionTag);
        if (Directory.Exists(cacheDir))
        {
            try
            {
                Directory.Delete(cacheDir, true);
            }
            catch (Exception ex)
            {
                GD.PrintErr($"Failed to delete engine cache {cacheDir}: {ex.Message}");
            }
        }

        if (failed.Count > 0)
        {
            OS.Alert(
                "Could not remove all engine files. Close the engine and try again:\n" +
                string.Join("\n", failed),
                "Uninstall Engine");
            return;
        }

        db.EngineVersions.Remove(Engine);
        db.SaveChanges();
        this.EmitSignalDeferred(SignalName.ListChanged);
    }

    #endregion
}
