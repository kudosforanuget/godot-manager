using System;
using System.Collections.Generic;
using System.ComponentModel.DataAnnotations.Schema;
using System.Text.Json;

namespace GodotManager.Library.Models;

/// <summary>
/// Record of a store asset (addon or template) installed into a project.
/// Uninstall only removes the files recorded here.
/// </summary>
public class InstalledStoreAsset
{
    public int Id { get; set; }

    /// <summary>Publisher slug, e.g. "ramokz".</summary>
    public string Publisher { get; set; } = "";

    /// <summary>Asset slug, e.g. "phantom-camera".</summary>
    public string Slug { get; set; } = "";

    /// <summary>0 = addon, 1 = template. Mirrors the store API asset type.</summary>
    public int Type { get; set; }

    /// <summary>Absolute path of the project the asset was installed into.</summary>
    public string ProjectPath { get; set; } = "";

    /// <summary>Version of the installed release, e.g. "v0.12.1.1".</summary>
    public string ReleaseVersion { get; set; } = "";

    /// <summary>Directory the recorded file paths are relative to.</summary>
    public string InstallRoot { get; set; } = "";

    /// <summary>JSON serialized list of file paths installed by this record.</summary>
    public string FilesJson { get; set; } = "[]";

    /// <summary>0 = downloaded straight from the store, 1 = copied from the plugin library.</summary>
    public int Source { get; set; }

    public DateTime InstalledAt { get; set; } = DateTime.UtcNow;

    /// <summary>Store identity key, e.g. "ramokz/phantom-camera".</summary>
    [NotMapped] public string Key => $"{Publisher}/{Slug}";

    /// <summary>Identity used in file names, e.g. "ramokz--phantom-camera".</summary>
    [NotMapped] public string FileTag => $"{Publisher}--{Slug}";

    [NotMapped]
    public List<string> Files
    {
        get
        {
            try
            {
                return JsonSerializer.Deserialize<List<string>>(FilesJson) ?? [];
            }
            catch (JsonException)
            {
                return [];
            }
        }
        set => FilesJson = JsonSerializer.Serialize(value);
    }
}