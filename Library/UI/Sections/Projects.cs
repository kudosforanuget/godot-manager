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
        // The button opens its popup menu; each item routes to its own flow.
        // MenuButton itself exposes no item-click event in the 4.6 bindings,
        // so the signal is taken from its popup menu (item ids 0-5).
        CreateProject.GetPopup().IdPressed += OnNewProjectMenuItem;
        AddRepository.Pressed += OpenRepositoryCloneDialog;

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

    #region New Project menu

    /// <summary>
    /// Routes the items of the New Project popup menu: 0 New, 1 New with
    /// Project Name (from settings), 2 Existing Project Directory...,
    /// 3 Clone an Existing Project, 4 Project Manager Settings, 5 About Godot.
    /// </summary>
    private void OnNewProjectMenuItem(long id)
    {
        switch (id)
        {
            case 0:
                ShowNewProjectDialog();
                break;
            case 1:
                CreateProjectFromSettings();
                break;
            case 2:
                PickExistingProjectDirectory();
                break;
            case 3:
                PickCloneSource();
                break;
            case 4:
                SettingsDialog.Show();
                break;
            case 5:
                OS.ShellOpen("https://godotengine.org");
                break;
        }
    }

    /// <summary>
    /// "New": the Godot-editor-style create dialog - project name plus folder,
    /// with no template browsing in the way. A secondary button still opens
    /// the store-template browser for projects that start from a template.
    /// </summary>
    private void ShowNewProjectDialog()
    {
        var win = new Window
        {
            Title = "New Project",
            Size = new Vector2I(540, 320),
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

        form.AddChild(new Label { Text = "Create an empty Godot project." });

        form.AddChild(new Label { Text = "Project name:" });
        var nameEdit = new LineEdit { PlaceholderText = "MyProject" };
        form.AddChild(nameEdit);

        form.AddChild(new Label { Text = "Project location:" });
        var locationRow = new HBoxContainer();
        locationRow.AddThemeConstantOverride("separation", 8);
        var dirEdit = new LineEdit { SizeFlagsHorizontal = Control.SizeFlags.ExpandFill };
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
        var templateButton = new Button { Text = "From Store Template..." };
        var cancelButton = new Button { Text = "Cancel" };
        buttonRow.AddChild(createButton);
        buttonRow.AddChild(new Control { SizeFlagsHorizontal = Control.SizeFlags.ExpandFill });
        buttonRow.AddChild(templateButton);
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

        templateButton.Pressed += () =>
        {
            win.QueueFree();
            OpenStoreTemplateDialog(
                string.IsNullOrWhiteSpace(nameEdit.Text) ? null : nameEdit.Text.Trim());
        };

        createButton.Pressed += () =>
        {
            var err = CreateBlankProjectAndRegister(dirEdit.Text.Trim(), nameEdit.Text.Trim(), out _);
            if (err != null)
            {
                statusLabel.Text = err;
                return;
            }
            win.QueueFree();
        };
    }

    /// <summary>
    /// Opens the store-template browser.
    /// <paramref name="prefilledName"/> pre-fills the project name in its
    /// create step; null keeps the template's name there.
    /// </summary>
    private void OpenStoreTemplateDialog(string? prefilledName)
    {
        var dlg = NewProject.Instantiate();
        if (!string.IsNullOrWhiteSpace(prefilledName)) dlg.PrefilledName = prefilledName;
        MainWindow.GetInstance()!.AddChild(dlg);
        // Custom models cannot travel through Godot signals, so the dialog
        // emits a plain ProjectCreated event and the list is re-queried.
        dlg.ProjectCreated += Populate;
    }

    /// <summary>
    /// "New with Project Name (from settings)": creates the project straight
    /// away at the configured location with the configured name - no dialog.
    /// </summary>
    private void CreateProjectFromSettings()
    {
        var err = CreateBlankProjectAndRegister(
            GlobalSettings.DefaultProjectLocation,
            GlobalSettings.DefaultProjectName,
            out var target);
        if (err != null) OS.Alert(err, "Project Not Created");
        else OS.Alert($"Created the project at {target}.", "Project Created");
    }

    /// <summary>
    /// Creates a blank project folder with a minimal project.godot - the way
    /// the editor's New Project dialog does - and registers it in the list.
    /// Returns null on success or the error message to show.
    /// </summary>
    private string? CreateBlankProjectAndRegister(string parent, string name, out string target)
    {
        target = string.Empty;
        if (string.IsNullOrWhiteSpace(name)) return "Enter a project name.";
        if (name.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0)
            return "The project name contains invalid characters.";
        if (string.IsNullOrWhiteSpace(parent)) return "Choose a folder for the project.";
        if (!Directory.Exists(parent)) return $"The folder \"{parent}\" does not exist.";

        target = Path.Join(parent, name);
        if (Directory.Exists(target)) return $"The folder \"{target}\" already exists.";

        try
        {
            Directory.CreateDirectory(target);
            File.WriteAllText(
                Path.Join(target, ProjectScanner.ProjectConfigFileName),
                BlankProjectConfig(name));
        }
        catch (Exception ex)
        {
            return $"The project folder could not be created: {ex.Message}";
        }

        var db = MainWindow.GetInstance()?.Context;
        if (db == null) return null;
        try
        {
            db.ProjectFiles.Add(new ProjectFile
            {
                Name = name,
                Path = target,
                ProjectFilePath = Path.Join(target, ProjectScanner.ProjectConfigFileName),
            });
            db.SaveChanges();
        }
        catch (Exception ex)
        {
            GD.PrintErr($"Could not save the new project: {ex}");
            return $"The project was created, but saving its record failed: {ex.Message}";
        }

        Populate();
        return null;
    }

    /// <summary>
    /// The minimal project.godot for a blank project, in the editor's format.
    /// </summary>
    private static string BlankProjectConfig(string name) =>
        "; Engine configuration file.\n" +
        "; It's best edited using the editor UI and not directly,\n" +
        "; rather than by editing the file directly.\n" +
        "\n" +
        "; Format:\n" +
        ";   [section] ; section goes between []\n" +
        ";   param=value ; assign values to parameters\n" +
        "\n" +
        "config_version=5\n" +
        "\n" +
        "[application]\n" +
        "\n" +
        $"config/name=\"{name}\"\n";

    /// <summary>
    /// "Existing Project Directory...": picks a folder and registers it when
    /// it contains a project.godot file.
    /// </summary>
    private void PickExistingProjectDirectory()
    {
        var picker = new FileDialog
        {
            Access = FileDialog.AccessEnum.Filesystem,
            FileMode = FileDialog.FileModeEnum.OpenDir,
            Title = "Choose the folder of an existing Godot project"
        };
        AddChild(picker);
        picker.DirSelected += path =>
        {
            picker.QueueFree();
            RegisterProjectDirectory(path);
        };
        picker.PopupCentered(new Vector2I(760, 520));
    }

    /// <summary>
    /// Registers a folder as a project when it holds a project.godot file and
    /// is not in the list yet.
    /// </summary>
    private void RegisterProjectDirectory(string path)
    {
        var db = MainWindow.GetInstance()?.Context;
        if (db == null) return;

        var normalized = NormalizeDir(path);
        if (normalized == null || !Directory.Exists(normalized))
        {
            OS.Alert($"\"{path}\" is not a valid folder.", "Invalid Folder");
            return;
        }
        if (!ProjectScanner.IsProjectFolder(normalized))
        {
            OS.Alert(
                $"\"{normalized}\" does not contain a {ProjectScanner.ProjectConfigFileName} file, so it is not a Godot project.",
                "Not a Godot Project");
            return;
        }
        // Materialized first: SameDirectory cannot be translated to SQL.
        if (db.ProjectFiles.ToList().Any(p => SameDirectory(p.Path, normalized)))
        {
            OS.Alert("That project is already in the list.", "Already Registered");
            return;
        }

        try
        {
            db.ProjectFiles.Add(new ProjectFile
            {
                Name = Path.GetFileName(normalized),
                Path = normalized,
                ProjectFilePath = Path.Join(normalized, ProjectScanner.ProjectConfigFileName),
            });
            db.SaveChanges();
        }
        catch (Exception ex)
        {
            GD.PrintErr($"Could not register the project: {ex}");
            OS.Alert($"The project record could not be saved: {ex.Message}", "Registration Failed");
            return;
        }

        Populate();
    }

    #endregion

    #region Clone an Existing Project

    /// <summary>
    /// "Clone an Existing Project" step 1: picks the source folder, which must
    /// contain a project.godot file. Step 2 asks for the name and destination.
    /// </summary>
    private void PickCloneSource()
    {
        var picker = new FileDialog
        {
            Access = FileDialog.AccessEnum.Filesystem,
            FileMode = FileDialog.FileModeEnum.OpenDir,
            Title = "Choose the folder of the project to clone"
        };
        AddChild(picker);
        picker.DirSelected += path =>
        {
            picker.QueueFree();
            if (!ProjectScanner.IsProjectFolder(path))
            {
                OS.Alert(
                    $"\"{path}\" does not contain a {ProjectScanner.ProjectConfigFileName} file, so it cannot be cloned.",
                    "Not a Godot Project");
                return;
            }
            ShowCloneWindow(path);
        };
        picker.PopupCentered(new Vector2I(760, 520));
    }

    private void ShowCloneWindow(string source)
    {
        var win = new Window
        {
            Title = "Clone Project",
            Size = new Vector2I(540, 360),
            MinSize = new Vector2I(460, 300)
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

        form.AddChild(new Label
        {
            Text = $"Copy {source} to a new location.",
            AutowrapMode = TextServer.AutowrapMode.Word
        });

        form.AddChild(new Label { Text = "New project name:" });
        var sourceNormalized = NormalizeDir(source) ?? source;
        var nameEdit = new LineEdit { Text = Path.GetFileName(sourceNormalized) };
        form.AddChild(nameEdit);

        form.AddChild(new Label { Text = "Destination folder:" });
        var locationRow = new HBoxContainer();
        locationRow.AddThemeConstantOverride("separation", 8);
        var dirEdit = new LineEdit { SizeFlagsHorizontal = Control.SizeFlags.ExpandFill };
        // Prefer the configured default location, else clone next to the source.
        if (Directory.Exists(GlobalSettings.DefaultProjectLocation))
            dirEdit.Text = GlobalSettings.DefaultProjectLocation;
        else
        {
            var sourceParent = Directory.GetParent(sourceNormalized)?.FullName;
            if (!string.IsNullOrEmpty(sourceParent)) dirEdit.Text = sourceParent;
        }
        locationRow.AddChild(dirEdit);
        var browseButton = new Button { Text = "Browse..." };
        locationRow.AddChild(browseButton);
        form.AddChild(locationRow);

        var statusLabel = new Label { AutowrapMode = TextServer.AutowrapMode.Word };
        form.AddChild(statusLabel);

        var buttonRow = new HBoxContainer();
        buttonRow.AddThemeConstantOverride("separation", 8);
        var cloneButton = new Button { Text = "Clone Project" };
        var cancelButton = new Button { Text = "Cancel" };
        buttonRow.AddChild(cloneButton);
        buttonRow.AddChild(new Control { SizeFlagsHorizontal = Control.SizeFlags.ExpandFill });
        buttonRow.AddChild(cancelButton);
        vbox.AddChild(buttonRow);

        cancelButton.Pressed += () => win.QueueFree();

        var dirPicker = new FileDialog
        {
            Access = FileDialog.AccessEnum.Filesystem,
            FileMode = FileDialog.FileModeEnum.OpenDir
        };
        AddChild(dirPicker);
        dirPicker.DirSelected += path => dirEdit.Text = path;
        browseButton.Pressed += () =>
        {
            dirPicker.Title = "Choose the folder that will contain the clone";
            dirPicker.PopupCentered(new Vector2I(760, 520));
        };

        cloneButton.Pressed += () =>
            StartClone(win, sourceNormalized, nameEdit, dirEdit, statusLabel, cloneButton);
    }

    private async void StartClone(Window win, string source, LineEdit nameEdit, LineEdit dirEdit, Label statusLabel, Button cloneButton)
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

        string destParent;
        try
        {
            destParent = Path.GetFullPath(dirEdit.Text.Trim());
        }
        catch (Exception)
        {
            statusLabel.Text = $"\"{dirEdit.Text}\" is not a valid folder path.";
            return;
        }
        if (!Directory.Exists(destParent))
        {
            statusLabel.Text = $"The folder \"{destParent}\" does not exist.";
            return;
        }

        var target = Path.Join(destParent, name);
        if (Directory.Exists(target))
        {
            statusLabel.Text = $"The folder \"{target}\" already exists.";
            return;
        }

        cloneButton.Disabled = true;
        statusLabel.Text = $"Cloning to {target}...";

        try
        {
            // The copy runs on a thread pool task (pure System.IO); the record
            // is written afterwards on the main thread, like every other
            // database write.
            await Task.Run(() => CopyProjectFolder(source, target));
        }
        catch (Exception ex)
        {
            GD.PrintErr($"Clone failed: {ex}");
            statusLabel.Text = $"Clone failed: {ex.Message}";
            cloneButton.Disabled = false;
            // A partially copied target would confuse the next attempt.
            TryDeleteDirectory(target);
            return;
        }

        var db = MainWindow.GetInstance()?.Context;
        if (db == null)
        {
            cloneButton.Disabled = false;
            return;
        }

        try
        {
            db.ProjectFiles.Add(new ProjectFile
            {
                Name = name,
                Path = target,
                ProjectFilePath = Path.Join(target, ProjectScanner.ProjectConfigFileName),
            });
            db.SaveChanges();
        }
        catch (Exception ex)
        {
            GD.PrintErr($"Could not save the cloned project: {ex}");
            statusLabel.Text = $"The clone was copied, but saving its record failed: {ex.Message}";
            cloneButton.Disabled = false;
            return;
        }

        Populate();
        win.QueueFree();
    }

    /// <summary>
    /// Recursive project copy that skips .godot cache folders: they are
    /// regenerated by the editor on first open. Junction points are not
    /// followed so link loops cannot make the copy run away.
    /// </summary>
    private static void CopyProjectFolder(string source, string target)
    {
        Directory.CreateDirectory(target);
        foreach (var dir in Directory.GetDirectories(source))
        {
            var dirName = Path.GetFileName(dir);
            if (string.Equals(dirName, ".godot", StringComparison.OrdinalIgnoreCase)) continue;
            if ((new DirectoryInfo(dir).Attributes & FileAttributes.ReparsePoint) != 0) continue;
            CopyProjectFolder(dir, Path.Join(target, dirName));
        }
        foreach (var file in Directory.GetFiles(source))
            File.Copy(file, Path.Join(target, Path.GetFileName(file)));
    }

    private static void TryDeleteDirectory(string path)
    {
        try
        {
            if (Directory.Exists(path)) Directory.Delete(path, true);
        }
        catch (Exception ex)
        {
            GD.PrintErr($"Could not clean up the incomplete copy at {path}: {ex.Message}");
        }
    }

    #endregion

    #region Add from Repository (git clone)

    /// <summary>
    /// "Add from Repository": clones a git repository into the destination
    /// folder and registers it when it contains a project.godot file. git must
    /// be installed and on PATH; a missing git is reported, not crashed on.
    /// </summary>
    private void OpenRepositoryCloneDialog()
    {
        var win = new Window
        {
            Title = "Add from Repository",
            Size = new Vector2I(560, 360),
            MinSize = new Vector2I(460, 300)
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

        form.AddChild(new Label
        {
            Text = $"Clone a git repository as a new project. The repository must contain a {ProjectScanner.ProjectConfigFileName} file.",
            AutowrapMode = TextServer.AutowrapMode.Word
        });

        form.AddChild(new Label { Text = "Repository URL:" });
        var urlEdit = new LineEdit { PlaceholderText = "https://github.com/user/repository.git" };
        form.AddChild(urlEdit);

        form.AddChild(new Label { Text = "Destination folder:" });
        var locationRow = new HBoxContainer();
        locationRow.AddThemeConstantOverride("separation", 8);
        var dirEdit = new LineEdit { SizeFlagsHorizontal = Control.SizeFlags.ExpandFill };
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
        var cloneButton = new Button { Text = "Clone Repository" };
        var cancelButton = new Button { Text = "Close" };
        buttonRow.AddChild(cloneButton);
        buttonRow.AddChild(new Control { SizeFlagsHorizontal = Control.SizeFlags.ExpandFill });
        buttonRow.AddChild(cancelButton);
        vbox.AddChild(buttonRow);

        cancelButton.Pressed += () => win.QueueFree();

        var dirPicker = new FileDialog
        {
            Access = FileDialog.AccessEnum.Filesystem,
            FileMode = FileDialog.FileModeEnum.OpenDir
        };
        AddChild(dirPicker);
        dirPicker.DirSelected += path => dirEdit.Text = path;
        browseButton.Pressed += () =>
        {
            dirPicker.Title = "Choose the folder that will contain the repository";
            dirPicker.PopupCentered(new Vector2I(760, 520));
        };

        cloneButton.Pressed += () => StartGitClone(win, urlEdit, dirEdit, statusLabel, cloneButton);
    }

    private async void StartGitClone(Window win, LineEdit urlEdit, LineEdit dirEdit, Label statusLabel, Button cloneButton)
    {
        var url = urlEdit.Text.Trim();
        if (url.Length == 0)
        {
            statusLabel.Text = "Enter a repository URL.";
            return;
        }

        // git names the folder after the last URL segment without ".git".
        var trimmedUrl = url.TrimEnd('/', '\\');
        var slash = Math.Max(trimmedUrl.LastIndexOf('/'), trimmedUrl.LastIndexOf('\\'));
        var name = slash >= 0 ? trimmedUrl[(slash + 1)..] : trimmedUrl;
        if (name.EndsWith(".git", StringComparison.OrdinalIgnoreCase)) name = name[..^4];
        if (name.Length == 0 || name.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0)
        {
            statusLabel.Text = "The repository URL does not end with a usable folder name.";
            return;
        }

        string destParent;
        try
        {
            destParent = Path.GetFullPath(dirEdit.Text.Trim());
        }
        catch (Exception)
        {
            statusLabel.Text = $"\"{dirEdit.Text}\" is not a valid folder path.";
            return;
        }
        if (!Directory.Exists(destParent))
        {
            statusLabel.Text = $"The folder \"{destParent}\" does not exist.";
            return;
        }

        var target = Path.Join(destParent, name);
        if (Directory.Exists(target))
        {
            statusLabel.Text = $"The folder \"{target}\" already exists.";
            return;
        }

        cloneButton.Disabled = true;
        statusLabel.Text = "Cloning...";

        int exitCode;
        string output;
        try
        {
            var psi = new ProcessStartInfo
            {
                FileName = "git",
                ArgumentList = { "clone", url, target },
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                UseShellExecute = false,
                CreateNoWindow = true,
            };
            using var process = new Process { StartInfo = psi };
            process.Start();
            // Both streams are drained concurrently so a chatty clone cannot
            // deadlock on a full pipe buffer.
            var stdoutTask = process.StandardOutput.ReadToEndAsync();
            var stderrTask = process.StandardError.ReadToEndAsync();
            await process.WaitForExitAsync();
            var stdout = await stdoutTask;
            var stderr = await stderrTask;
            exitCode = process.ExitCode;
            output = string.IsNullOrWhiteSpace(stderr) ? stdout : stderr;
        }
        catch (Exception ex)
        {
            // Win32Exception when git is not installed or not on PATH.
            GD.PrintErr($"git clone could not start: {ex}");
            statusLabel.Text = $"Could not run git: {ex.Message}. Is git installed and on PATH?";
            cloneButton.Disabled = false;
            return;
        }

        if (exitCode != 0)
        {
            statusLabel.Text = $"git clone failed (exit code {exitCode}): {Elide(output.Trim(), 300)}";
            cloneButton.Disabled = false;
            // git may have left a partial folder behind.
            TryDeleteDirectory(target);
            return;
        }

        if (!ProjectScanner.IsProjectFolder(target))
        {
            statusLabel.Text = $"Cloned into {target}, but it contains no {ProjectScanner.ProjectConfigFileName} file, so it was not added to the list.";
            cloneButton.Disabled = false;
            return;
        }

        var db = MainWindow.GetInstance()?.Context;
        if (db == null)
        {
            cloneButton.Disabled = false;
            return;
        }

        try
        {
            db.ProjectFiles.Add(new ProjectFile
            {
                Name = name,
                Path = target,
                ProjectFilePath = Path.Join(target, ProjectScanner.ProjectConfigFileName),
            });
            db.SaveChanges();
        }
        catch (Exception ex)
        {
            GD.PrintErr($"Could not save the cloned repository: {ex}");
            statusLabel.Text = $"The repository was cloned, but saving its record failed: {ex.Message}";
            cloneButton.Disabled = false;
            return;
        }

        Populate();
        win.QueueFree();
    }

    #endregion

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