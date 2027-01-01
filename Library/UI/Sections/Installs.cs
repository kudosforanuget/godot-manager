using Godot;
using System;
using System.IO;
using System.Linq;
using GodotManager;
using GodotManager.Library.Models;
using GodotManager.Library.UI.Dialog;
using GodotManager.Library.Util;
using Microsoft.EntityFrameworkCore;

namespace GodotManager.Library.UI.Sections;

[SceneTree(root: "Nodes")]
public partial class Installs : PanelContainer
{
    public override partial void _Ready();
    
    [GodotOverride]
    public void OnReady()
    {
        InstallEngine.Pressed += () =>
        {
            var dlg = InstallGodotEditor.Instantiate();
            dlg.NewInstallCompleted += () =>
            {
                RefreshInstalls();
            };
            MainWindow.GetInstance()!.AddChild(dlg);
        };

        TabBar.TabChanged += _ => RefreshInstalls();
        Search.TextChanged += _ => RefreshInstalls();
        LocateEngine.Pressed += LocateEnginesFolder;

        RefreshInstalls();
    }

    /// <summary>
    /// Opens the folder all engines are installed into.
    /// </summary>
    private void LocateEnginesFolder()
    {
        var dir = GlobalSettings.EnginePath;
        if (!Directory.Exists(dir))
            Directory.CreateDirectory(dir);
        OS.ShellOpen(dir);
    }

    private void RefreshInstalls()
    {
        var context = MainWindow.GetInstance().Context;
        // Sorted in memory: the Version column is stored as a string, which
        // would order "4.10.0" before "4.9.0" in SQL.
        var engines = context.EngineVersions
            .Include(e => e.Release)
            .ToList()
            .Where(e => e.Release != null)
            .Where(MatchesFilters)
            .OrderByDescending(e => e.Release.Version)
            .ToList();

        InstallList.QueueFreeAllChildren();
        ItemListHeader? lastHeader = null;
        foreach (var engine in engines)
        {
            if (lastHeader == null || $"Godot {engine.Release.Version.Major}" != lastHeader.Header)
            {
                lastHeader = ItemListHeader.Instantiate($"Godot {engine.Release.Version.Major}");
                InstallList.AddChild(lastHeader);
            }

            var line = EngineLineItem.Instantiate(engine);
            line.ListChanged += RefreshInstalls;
            InstallList.AddChild(line);
        }
    }

    /// <summary>
    /// Applies the active tab (All / Official Releases / Pre-releases) and the
    /// search box to a single install.
    /// </summary>
    private bool MatchesFilters(EngineVersion engine)
    {
        var release = engine.Release;

        // Tab: Official Releases shows stable versions only, Pre-releases the
        // dev/alpha/beta/rc ones.
        var tab = TabBar.CurrentTab;
        if (tab == 1 && release.IsPrerelease) return false;
        if (tab == 2 && !release.IsPrerelease) return false;

        // Search box: match against the version, e.g. "4.6", "4.6.1" or
        // "4.6.1-stable".
        var query = Search.Text.Trim();
        if (query.Length > 0)
        {
            var normalized = release.Version.ToNormalizedString();
            var tag = release.GetTagName();
            if (!normalized.Contains(query, StringComparison.OrdinalIgnoreCase) &&
                !tag.Contains(query, StringComparison.OrdinalIgnoreCase))
                return false;
        }

        return true;
    }
}
