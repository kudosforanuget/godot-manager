using Godot;
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using GodotManager;
using GodotManager.Library.UI.Sections;
using GodotManager.Library.Util;

/// <summary>
/// Settings dialog opened from the gear button in the sidebar. The Projects
/// tab manages the folders the project scanner searches, the General tab
/// holds store, proxy and default-project settings. Built as a code Window
/// like the other dialogs; nothing is written to settings.json until Save is
/// pressed.
/// </summary>
public static class SettingsDialog
{
    private static Window? _openWindow;

    public static void Show()
    {
        var owner = MainWindow.GetInstance();
        if (owner == null) return;

        // One dialog at a time: a second gear click just refocuses the open one.
        if (_openWindow != null && GodotObject.IsInstanceValid(_openWindow))
        {
            _openWindow.GrabFocus();
            return;
        }

        var win = new Window
        {
            Title = "Settings",
            Size = new Vector2I(720, 560),
            MinSize = new Vector2I(580, 460),
        };
        _openWindow = win;
        owner.AddChild(win);

        void Close()
        {
            if (_openWindow == win) _openWindow = null;
            win.QueueFree();
        }
        win.CloseRequested += Close;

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

        var tabs = new TabContainer { SizeFlagsVertical = Control.SizeFlags.ExpandFill };
        vbox.AddChild(tabs);

        // Shared status line below the tabs, used by both of them.
        var status = new Label { AutowrapMode = TextServer.AutowrapMode.Word };
        vbox.AddChild(status);

        var footer = new HBoxContainer();
        footer.AddThemeConstantOverride("separation", 8);
        var saveButton = new Button { Text = "Save" };
        var cancelButton = new Button { Text = "Cancel" };
        footer.AddChild(saveButton);
        footer.AddChild(new Control { SizeFlagsHorizontal = Control.SizeFlags.ExpandFill });
        footer.AddChild(cancelButton);
        vbox.AddChild(footer);

        cancelButton.Pressed += Close;

        // One directory picker shared by both browse buttons; the pending
        // callback decides where the chosen path lands.
        var dirPicker = new FileDialog
        {
            Access = FileDialog.AccessEnum.Filesystem,
            FileMode = FileDialog.FileModeEnum.OpenDir,
        };
        win.AddChild(dirPicker);
        Action<string>? dirPicked = null;
        dirPicker.DirSelected += path =>
        {
            dirPicked?.Invoke(path);
            dirPicked = null;
        };

        void PickDirectory(Action<string> onPicked, string title)
        {
            dirPicked = onPicked;
            dirPicker.Title = title;
            dirPicker.PopupCentered(new Vector2I(760, 520));
        }

        static MarginContainer WrapTab(Control content)
        {
            var m = new MarginContainer();
            m.AddThemeConstantOverride("margin_left", 8);
            m.AddThemeConstantOverride("margin_right", 8);
            m.AddThemeConstantOverride("margin_top", 10);
            m.AddThemeConstantOverride("margin_bottom", 8);
            m.AddChild(content);
            return m;
        }

        static Projects? GetProjectsSection() =>
            MainWindow.GetInstance()?.GetNodeOrNull<Projects>("Root/HBoxContainer/Projects");

        #region Projects tab

        // Working copies: GlobalSettings is only touched when Save is pressed.
        var scanDirs = new List<string>(GlobalSettings.ScanDirs);

        var dirList = new ItemList
        {
            SelectMode = ItemList.SelectModeEnum.Single,
            SizeFlagsHorizontal = Control.SizeFlags.ExpandFill,
            SizeFlagsVertical = Control.SizeFlags.ExpandFill,
            CustomMinimumSize = new Vector2(0, 160),
        };

        void RebuildDirList()
        {
            dirList.Clear();
            foreach (var dir in scanDirs) dirList.AddItem(dir);
        }
        RebuildDirList();

        var projectsVbox = new VBoxContainer();
        projectsVbox.AddThemeConstantOverride("separation", 8);

        projectsVbox.AddChild(new Label { Text = "Folders searched for Godot projects:" });

        var listRow = new HBoxContainer();
        listRow.AddThemeConstantOverride("separation", 8);
        listRow.AddChild(dirList);

        var listButtons = new VBoxContainer();
        listButtons.AddThemeConstantOverride("separation", 6);
        var addFolderButton = new Button { Text = "+ Add Folder" };
        var removeFolderButton = new Button { Text = "Remove Selected" };
        listButtons.AddChild(addFolderButton);
        listButtons.AddChild(removeFolderButton);
        listRow.AddChild(listButtons);
        projectsVbox.AddChild(listRow);

        var pathRow = new HBoxContainer();
        pathRow.AddThemeConstantOverride("separation", 8);
        var pathEdit = new LineEdit
        {
            PlaceholderText = "Folder path, e.g. C:\\Projects",
            SizeFlagsHorizontal = Control.SizeFlags.ExpandFill,
        };
        var browseButton = new Button { Text = "..." };
        pathRow.AddChild(pathEdit);
        pathRow.AddChild(browseButton);
        projectsVbox.AddChild(pathRow);

        void AddScanDir(string raw)
        {
            var path = raw.Trim();
            if (path.Length == 0)
            {
                status.Text = "Enter a folder path first.";
                return;
            }

            string full;
            try
            {
                full = Path.GetFullPath(path).TrimEnd('\\', '/');
            }
            catch (Exception)
            {
                status.Text = $"\"{path}\" is not a valid path.";
                return;
            }

            if (!Directory.Exists(full))
            {
                status.Text = $"The folder \"{full}\" does not exist.";
                return;
            }
            if (scanDirs.Any(d => string.Equals(d, full, StringComparison.OrdinalIgnoreCase)))
            {
                status.Text = "That folder is already in the list.";
                return;
            }

            scanDirs.Add(full);
            pathEdit.Text = "";
            RebuildDirList();
            status.Text = "";
        }

        addFolderButton.Pressed += () => AddScanDir(pathEdit.Text);
        pathEdit.TextSubmitted += text => AddScanDir(text);
        browseButton.Pressed += () => PickDirectory(p => pathEdit.Text = p, "Choose a folder to scan");

        removeFolderButton.Pressed += () =>
        {
            // Reverse order so removing several rows keeps the indices valid.
            foreach (var index in dirList.GetSelectedItems().OrderDescending())
            {
                if (index >= 0 && index < scanDirs.Count) scanDirs.RemoveAt(index);
            }
            RebuildDirList();
        };

        projectsVbox.AddChild(new HSeparator());

        var autoScanCheck = new CheckBox
        {
            Text = "Auto-scan new projects",
            ButtonPressed = GlobalSettings.EnableAutoScan,
        };
        projectsVbox.AddChild(autoScanCheck);

        var scanRow = new HBoxContainer();
        scanRow.AddThemeConstantOverride("separation", 8);
        var scanButton = new Button { Text = "Scan Directories Now" };
        var refreshButton = new Button { Text = "Refresh Project List" };
        scanRow.AddChild(scanButton);
        scanRow.AddChild(refreshButton);
        projectsVbox.AddChild(scanRow);

        async void ScanNow()
        {
            var projects = GetProjectsSection();
            if (projects == null) return;

            scanButton.Disabled = true;
            status.Text = "Scanning folders...";
            // Scans the list as edited here, not the saved one, so the result
            // matches what the user sees.
            var added = await projects.ScanNowAsync(scanDirs);
            scanButton.Disabled = false;
            status.Text = added switch
            {
                < 0 => "A scan is already running.",
                0 => "No new projects found.",
                _ => $"Registered {added} new project(s); the list has been refreshed.",
            };
        }
        scanButton.Pressed += ScanNow;

        refreshButton.Pressed += () =>
        {
            GetProjectsSection()?.Populate();
            status.Text = "Project list refreshed.";
        };

        tabs.AddChild(WrapTab(projectsVbox));
        tabs.SetTabTitle(0, "Projects");

        #endregion

        #region General tab

        var generalVbox = new VBoxContainer();
        generalVbox.AddThemeConstantOverride("separation", 8);

        void AddRow(string labelText, Control field)
        {
            var row = new HBoxContainer();
            row.AddThemeConstantOverride("separation", 10);
            row.AddChild(new Label
            {
                Text = labelText,
                CustomMinimumSize = new Vector2(185, 0),
                SizeFlagsVertical = Control.SizeFlags.ShrinkCenter,
            });
            row.AddChild(field);
            generalVbox.AddChild(row);
        }

        var storeUrlEdit = new LineEdit
        {
            Text = GlobalSettings.StoreUrl,
            SizeFlagsHorizontal = Control.SizeFlags.ExpandFill,
        };
        AddRow("Store URL:", storeUrlEdit);

        var useProxyCheck = new CheckBox { ButtonPressed = GlobalSettings.UseProxy };
        AddRow("Use proxy:", useProxyCheck);

        var proxyHostEdit = new LineEdit
        {
            Text = GlobalSettings.ProxyHost,
            PlaceholderText = "127.0.0.1",
            SizeFlagsHorizontal = Control.SizeFlags.ExpandFill,
        };
        AddRow("Proxy host:", proxyHostEdit);

        var proxyPortEdit = new LineEdit
        {
            Text = GlobalSettings.ProxyPort > 0 ? GlobalSettings.ProxyPort.ToString() : "",
            PlaceholderText = "Port, e.g. 8080",
            SizeFlagsHorizontal = Control.SizeFlags.ExpandFill,
        };
        AddRow("Proxy port:", proxyPortEdit);

        var defaultLocationEdit = new LineEdit
        {
            Text = GlobalSettings.DefaultProjectLocation,
            SizeFlagsHorizontal = Control.SizeFlags.ExpandFill,
        };
        var locationRow = new HBoxContainer();
        locationRow.AddThemeConstantOverride("separation", 8);
        locationRow.AddChild(defaultLocationEdit);
        var locationBrowseButton = new Button { Text = "..." };
        locationRow.AddChild(locationBrowseButton);
        AddRow("Default project location:", locationRow);
        locationBrowseButton.Pressed += () =>
            PickDirectory(p => defaultLocationEdit.Text = p, "Choose the default folder for new projects");

        var defaultNameEdit = new LineEdit
        {
            Text = GlobalSettings.DefaultProjectName,
            SizeFlagsHorizontal = Control.SizeFlags.ExpandFill,
        };
        AddRow("Default project name:", defaultNameEdit);

        var generalHint = new Label
        {
            Text = "The default location pre-fills the folder in the New Project dialog; \"New with Project Name\" creates a project directly from both settings.",
            AutowrapMode = TextServer.AutowrapMode.Word,
            Modulate = new Color(1, 1, 1, 0.6f),
        };
        generalVbox.AddChild(generalHint);

        tabs.AddChild(WrapTab(generalVbox));
        tabs.SetTabTitle(1, "General");

        #endregion

        saveButton.Pressed += () =>
        {
            var portText = proxyPortEdit.Text.Trim();
            var port = 0;
            if (portText.Length > 0 && (!int.TryParse(portText, out port) || port < 0 || port > 65535))
            {
                status.Text = "The proxy port must be a number between 0 and 65535.";
                return;
            }

            var url = storeUrlEdit.Text.Trim();
            GlobalSettings.StoreUrl = url.Length == 0
                ? "https://store.godotengine.org/api/v1/"
                : url;
            GlobalSettings.UseProxy = useProxyCheck.ButtonPressed;
            GlobalSettings.ProxyHost = proxyHostEdit.Text.Trim();
            GlobalSettings.ProxyPort = port;
            if (!string.IsNullOrWhiteSpace(defaultLocationEdit.Text))
                GlobalSettings.DefaultProjectLocation = defaultLocationEdit.Text.Trim();
            if (!string.IsNullOrWhiteSpace(defaultNameEdit.Text))
                GlobalSettings.DefaultProjectName = defaultNameEdit.Text.Trim();
            GlobalSettings.ScanDirs = scanDirs;
            GlobalSettings.EnableAutoScan = autoScanCheck.ButtonPressed;
            GlobalSettings.SaveSettings();

            Close();
        };

        win.PopupCentered();
    }
}