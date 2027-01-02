using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using Godot;
using GodotManager.Library.FileIO;

namespace GodotManager.Library.Util;

public static class GlobalSettings
{
    public static string ProxyHost { get; set; } = "";
    public static int ProxyPort { get; set; } = 0;
    public static bool UseProxy { get; set; } = false;
    public static string StoreUrl { get; set; } = "https://store.godotengine.org/api/v1/";

    /// <summary>
    /// Folders the project scanner searches recursively for project.godot
    /// files. Configured in Settings > Projects.
    /// </summary&gt;
    public static List<string> ScanDirs { get; set; } = [];

    /// <summary>
    /// When true, the configured scan directories are searched for new
    /// projects once at startup.
    /// </summary&gt;
    public static bool EnableAutoScan { get; set; } = false;

    /// <summary>
    /// Folder new projects are created in by default (Documents\Projects on
    /// Windows, like the original manager).
    /// </summary&gt;
    public static string DefaultProjectLocation { get; set; } =
        Path.Join(DefaultDocumentsPath(), "Projects");

    /// <summary>
    /// Project name used by "New with Project Name" and as the default in the
    /// new-project dialog.
    /// </summary&gt;
    public static string DefaultProjectName { get; set; } = "NewProject";

    private static string DefaultDocumentsPath()
    {
        var docs = System.Environment.GetFolderPath(System.Environment.SpecialFolder.MyDocuments);
        if (!string.IsNullOrWhiteSpace(docs)) return docs;
        var home = OS.GetEnvironment("HOME") ?? OS.GetEnvironment("USERPROFILE");
        return string.IsNullOrWhiteSpace(home) ? "." : home;
    }

    public static string CacheDir { get; set; } = "user://cache".GlobalizePath();
    public static string NewsImagePath => Path.Join(CacheDir, "images", "news");
    public static string NewsAvatarImagePath => Path.Join(CacheDir, "images", "avatar");
    public static string StoreImageCachePath => Path.Join(CacheDir, "images", "store");
    public static string AssetLibraryPath => Path.Join(CacheDir, "assets");
    public static string TemplateLibraryPath => Path.Join(CacheDir, "templates");

    public static string EngineCache => Path.Join(CacheDir, "engines");
    
    public static string EnginePath = "user://versions".GlobalizePath();
    
    public static string NewsCachePath = Path.Join(CacheDir, "news.json");

    public static SemanticVersion GodotManagerVersion = new SemanticVersion(0, 3, 0, "dev");

    public static bool IsFirstRun = true;

    public static void LoadSettings()
    {
        if (File.Exists("user://central_store.json".GlobalizePath()))
        {
            MigrateFrom2X();
            return;
        }
        
        if (!File.Exists("user://settings.json".GlobalizePath()))
            return;
        
        var dict = Godot.Json.ParseString(File.ReadAllText("user://settings.json".GlobalizePath()))
            .AsGodotDictionary();
        if (new SemanticVersion(dict["GodotManagerVersion"].AsString()) < GodotManagerVersion)
        {
            UpgradeSettings();
        }
        
        ProxyHost = dict["ProxyHost"].AsString();
        ProxyPort = dict["ProxyPort"].AsInt32();
        UseProxy = dict["UseProxy"].AsBool();
        if (dict.ContainsKey("StoreUrl"))
            StoreUrl = dict["StoreUrl"].AsString();
        CacheDir = dict["CacheDir"].AsString();
        EnginePath = dict["EnginePath"].AsString();
        IsFirstRun = dict["IsFirstRun"].AsBool();
        // Keys added after the first release: only read them when present so
        // settings.json files written by older versions keep loading.
        if (dict.ContainsKey("ScanDirs"))
            ScanDirs = dict["ScanDirs"].AsGodotArray().Select(x => x.AsString()).ToList();
        if (dict.ContainsKey("EnableAutoScan"))
            EnableAutoScan = dict["EnableAutoScan"].AsBool();
        if (dict.ContainsKey("DefaultProjectLocation"))
            DefaultProjectLocation = dict["DefaultProjectLocation"].AsString();
        if (dict.ContainsKey("DefaultProjectName"))
            DefaultProjectName = dict["DefaultProjectName"].AsString();
    }

    public static void SaveSettings()
    {
        using var fh = File.Open("user://settings.json".GlobalizePath(), FileMode.Create);
        var dict = new Godot.Collections.Dictionary();
        dict["ProxyHost"] = ProxyHost;
        dict["ProxyPort"] = ProxyPort;
        dict["UseProxy"] = UseProxy;
        dict["StoreUrl"] = StoreUrl;
        dict["CacheDir"] = CacheDir;
        dict["EnginePath"] = EnginePath;
        dict["GodotManagerVersion"] = GodotManagerVersion.ToString();
        dict["IsFirstRun"] = IsFirstRun;
        dict["EnableAutoScan"] = EnableAutoScan;
        var scanDirs = new Godot.Collections.Array<string>();
        foreach (var dir in ScanDirs) scanDirs.Add(dir);
        dict["ScanDirs"] = scanDirs;
        dict["DefaultProjectLocation"] = DefaultProjectLocation;
        dict["DefaultProjectName"] = DefaultProjectName;
        fh.Write(Godot.Json.Stringify(dict).ToAsciiBuffer());
        fh.Close();
    }

    public static void EnsureDirectories()
    {
        if (!IsFirstRun)
            return;
        
        if (!Directory.Exists(NewsImagePath)) Directory.CreateDirectory(NewsImagePath);
        if (!Directory.Exists(NewsAvatarImagePath)) Directory.CreateDirectory(NewsAvatarImagePath);
        if (!Directory.Exists(EnginePath)) Directory.CreateDirectory(EnginePath);
        if (!Directory.Exists(AssetLibraryPath)) Directory.CreateDirectory(AssetLibraryPath);
        if (!Directory.Exists(TemplateLibraryPath)) Directory.CreateDirectory(TemplateLibraryPath);
        if (!Directory.Exists(EngineCache)) Directory.CreateDirectory(EngineCache);
    }

    private static void UpgradeSettings()
    {
        GD.Print("Upgrading Settings...");
    }

    public static void MigrateFrom2X()
    {
        GD.Print("Migrating from Godot Manager 2.x...");
    }
}