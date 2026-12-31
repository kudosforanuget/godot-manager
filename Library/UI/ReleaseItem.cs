using Godot;
using System;
using System.Collections.Generic;
using GodotManager.Library.Models;

namespace GodotManager.Library.UI;

/// <summary>
/// Which editor build a release row downloads:
/// the GDScript (standard) editor only, the C#/.NET editor only, or both.
/// </summary>
public enum EngineFlavor
{
    Standard,
    Dotnet,
    Both
}

[SceneTree(root: "Nodes"), Tool, GlobalClass]
public partial class ReleaseItem : MarginContainer
{
    [Signal] public delegate void InstallEngineEventHandler(ReleaseItem release);
    
    [Notify] public partial EngineRelease Release { get; set; }
    
    [Notify] public partial bool LatestRelease { get; set; }
    
    /// <summary>What this row's Install button should fetch (default: GDScript editor only).</summary>
    public EngineFlavor Flavor { get; set; } = EngineFlavor.Standard;
    
    private bool _flavorWired;
    
    [OnInstantiate]
    public void Initialize(EngineRelease release)
    {
        Release = release;
    }
    
    public override partial void _Ready();
    
    [GodotOverride]
    public void OnReady()
    {
        ReleaseChanged += UpdateReleaseUi;
        UpdateReleaseUi();
        Install.Pressed += HandleInstall;
        if (Recommended != null)
            Recommended.Visible = LatestRelease;
        LatestReleaseChanged += () =>
        {
            if (Recommended != null)
                Recommended.Visible = LatestRelease;
        };
    }
    
    /// <summary>
    /// Keeps the badge row and the download-flavor selector in sync with the release:
    /// prerelease/channel badges, editor availability, and which builds can be
    /// fetched for the current platform.
    /// </summary>
    private void UpdateReleaseUi()
    {
        if (Release == null)
        {
            EngineVersion.Text = "Godot 4.5.1";
            Meta.Visible = false;
            FlavorButton.Visible = false;
            return;
        }
        
        EngineVersion.Text = "Godot " + Release.Version.ToString();
        
        var badges = new List<string>();
        if (Release.IsPrerelease)
            badges.Add($"Pre-release ({Release.ReleaseType})");
        badges.Add("GDScript");
        if (Release.HasDotnet)
            badges.Add(Release.IsGodot3() ? "Mono" : ".NET");
        Meta.Text = string.Join(" · ", badges);
        Meta.Visible = true;
        
        // Only offer a flavor choice when a C# build exists for this platform.
        var hasDotnet = Release.DotnetUrl != "";
        FlavorButton.Visible = hasDotnet;
        if (!hasDotnet) return;
        
        if (!_flavorWired)
        {
            // Rebuild the items so the C# label matches the engine generation
            // (the scene's placeholder items are only for the editor preview).
            _flavorWired = true;
            FlavorButton.Clear();
            FlavorButton.AddItem("Standard");
            FlavorButton.AddItem(Release.IsGodot3() ? "Mono" : ".NET");
            FlavorButton.AddItem("Both");
            FlavorButton.Selected = (int)Flavor;
            FlavorButton.ItemSelected += index => Flavor = (EngineFlavor)index;
        }
        else
        {
            FlavorButton.Selected = (int)Flavor;
        }
    }

    private void HandleInstall()
    {
        EmitSignalInstallEngine(this);
    }
}
