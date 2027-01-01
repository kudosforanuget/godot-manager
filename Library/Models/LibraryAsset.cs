using System;
using GodotManager.Library.Util;

namespace GodotManager.Library.Models;

/// <summary>
/// Record of an asset that has been downloaded into the plugin/template library and
/// extracted, ready to be installed into any number of projects without re-downloading.
/// Kept separate from <see cref="InstalledStoreAsset"/>, which tracks a single
/// per-project installation. The library is the reusable "download cache"; a project
/// install is a copy of it.
/// </summary>
public class LibraryAsset
{
    public int Id { get; set; }

    /// <summary>Publisher slug, e.g. "ramokz", or "local" for assets imported from disk.</summary>
    public string Publisher { get; set; } = "";

    /// <summary>Asset slug, e.g. "phantom-camera", or the folder/zip name for local imports.</summary>
    public string Slug { get; set; } = "";

    /// <summary>0 = addon, 1 = template. Mirrors the store API asset type.</summary>
    public int Type { get; set; }

    /// <summary>Human readable name shown in the library list.</summary>
    public string Name { get; set; } = "";

    /// <summary>Short description / summary, used for tooltips.</summary>
    public string Description { get; set; } = "";

    /// <summary>Version of the cached release, e.g. "v0.12.1.1" or "local".</summary>
    public string Version { get; set; } = "";

    /// <summary>Directory the asset is extracted into; the source for project installs.</summary>
    public string LibraryPath { get; set; } = "";

    /// <summary>Cached archive the asset was extracted from, when one exists.</summary>
    public string ZipPath { get; set; } = "";

    /// <summary>Store thumbnail URL, copied into the image cache by the UI.</summary>
    public string Thumbnail { get; set; } = "";

    /// <summary>Store page URL, empty for locally imported assets.</summary>
    public string StoreUrl { get; set; } = "";

    /// <summary>Size of the extracted library folder in bytes.</summary>
    public long SizeBytes { get; set; }

    /// <summary>True when the asset was imported from a local zip/folder rather than the store.</summary>
    public bool IsLocal { get; set; }

    /// <summary>Original path the asset was imported from, for local imports.</summary>
    public string LocalSourcePath { get; set; } = "";

    public DateTime AddedAt { get; set; } = DateTime.UtcNow;

    /// <summary>Store identity key, e.g. "ramokz/phantom-camera".</summary>
    [System.ComponentModel.DataAnnotations.Schema.NotMapped]
    public string Key => $"{Publisher}/{Slug}";

    /// <summary>Identity used in file/folder names, e.g. "ramokz--phantom-camera".</summary>
    [System.ComponentModel.DataAnnotations.Schema.NotMapped]
    public string FileTag => $"{Publisher}--{Slug}";

    /// <summary>True when this library entry is a project template.</summary>
    [System.ComponentModel.DataAnnotations.Schema.NotMapped]
    public bool IsTemplate => Type == 1;

    /// <summary>Library root folder for this entry's type.</summary>
    [System.ComponentModel.DataAnnotations.Schema.NotMapped]
    public string LibraryRoot => IsTemplate ? GlobalSettings.TemplateLibraryPath : GlobalSettings.AssetLibraryPath;
}