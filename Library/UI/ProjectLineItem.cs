using Godot;
using System;
using System.IO;
using GodotManager.Library.Models;

namespace GodotManager.Library.UI;

[GlobalClass, Tool, SceneTree(root: "Nodes")]
public partial class ProjectLineItem : PanelContainer
{
    private const string StarGlyph = "󰓎";
    private const string LinkGlyph = "󰌷";
    private const string UnlinkGlyph = "󰌸";

    private ProjectFile? _project;

    [OnInstantiate]
    public void Initialize(ProjectFile project)
    {
        _project = project;
    }

    [GodotOverride]
    public void OnReady()
    {
        if (_project == null) return;

        ProjectName.Text = string.IsNullOrWhiteSpace(_project.Name) ? _project.Path : _project.Name;
        ProjectLocation.Text = _project.Path;
        ProjectLocation.TooltipText = _project.Path;
        LastModified.Text = Directory.Exists(_project.Path)
            ? RelativeTime(Directory.GetLastWriteTime(_project.Path))
            : "Folder missing";

        // Engine badge like "4.5.0 - MONO". Stays blank when no engine is
        // linked: the EngineVersionId column is nullable.
        var engine = _project.EngineVersion;
        var release = engine?.Release;
        EngineVersion.Text = release == null
            ? ""
            : release.Version.ToNormalizedStringNoSpecial() +
              (!string.IsNullOrEmpty(engine!.DotnetEditor) ? " - MONO" : "");
    }

    public override partial void _Ready();

    private static string RelativeTime(DateTime when)
    {
        var span = DateTime.Now - when;
        if (span.TotalMinutes < 1) return "just now";
        var minutes = (int)span.TotalMinutes;
        if (minutes < 60) return Pluralize(minutes, "minute");
        var hours = (int)span.TotalHours;
        if (hours < 24) return Pluralize(hours, "hour");
        var days = (int)span.TotalDays;
        if (days < 30) return Pluralize(days, "day");
        var months = (int)(days / 30);
        if (months < 12) return Pluralize(months, "month");
        return Pluralize((int)(days / 365), "year");
    }

    private static string Pluralize(int amount, string unit) =>
        $"{amount} {unit}{(amount == 1 ? "" : "s")} ago";
}
