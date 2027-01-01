#nullable enable
using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using Godot;
using GodotManager.Library.Database;
using GodotManager.Library.Models;
using GodotManager.Library.Network.Store;
using GodotManager.Library.Util;
using AppContext = GodotManager.Library.Database.AppContext;

namespace GodotManager.Library.Managers;

/// <summary>
/// Downloads and installs store assets (addons and templates) into Godot projects.
/// Release archives are cached using the "publisher--asset" identity so reinstalls
/// work offline. Installation records every written file so uninstall can remove
/// exactly those files and nothing else.
/// </summary>
public class AssetInstaller
{
    public record InstallResult(bool Success, string Message, List<string> InstalledFiles)
    {
        public InstallResult(bool success, string message) : this(success, message, []) { }
        public static InstallResult Fail(string message) => new(false, message);
        public static InstallResult Ok(List<string> files) => new(true, "Installed successfully.", files);
    }

    public static string ZipCachePath => Path.Join(StoreClient.CacheRoot, "zips");

    public static string GetZipPath(string fileTag, string version)
    {
        var safeVersion = SanitizeForFileName(version);
        return Path.Join(ZipCachePath, $"{fileTag}--{safeVersion}.zip");
    }

    /// <summary>
    /// Makes sure the release archive is available locally, downloading it if needed.
    /// Download URLs are presigned and expire quickly, so call this right after
    /// fetching the release list.
    /// </summary>
    public async Task<string> EnsureZipAsync(StoreAsset asset, StoreRelease release, CancellationToken cancellationToken = default)
    {
        var zipPath = GetZipPath(asset.FileTag, release.Version);
        if (File.Exists(zipPath) && new FileInfo(zipPath).Length > 0)
            return zipPath;

        if (string.IsNullOrWhiteSpace(release.DownloadUrl))
            throw new InvalidOperationException("Release has no download URL.");

        GD.Print($"Downloading {asset.Name} {release.Version}...");
        await StoreClient.Instance.DownloadFileAsync(release.DownloadUrl, zipPath, cancellationToken);
        return zipPath;
    }

    /// <summary>
    /// Installs an addon release into an existing project (the project directory
    /// must contain project.godot). Files are merged into the project root, e.g.
    /// "addons/..." paths are kept as-is.
    /// </summary>
    public async Task<InstallResult> InstallAddonAsync(
        AppContext db,
        StoreAssetDetail asset,
        StoreRelease release,
        string projectPath,
        IProgress<double>? progress = null,
        CancellationToken cancellationToken = default)
    {
        var projectDir = NormalizeDir(projectPath);
        if (!File.Exists(Path.Join(projectDir, "project.godot")))
            return InstallResult.Fail("The target directory is not a Godot project (project.godot not found).");

        try
        {
            var zipPath = await EnsureZipAsync(asset, release, cancellationToken);
            var files = await ExtractAndInstallAsync(zipPath, projectDir, overwriteExisting: true, progress, cancellationToken);
            RecordInstall(db, asset, release, projectDir, projectDir, files);
            return InstallResult.Ok(files);
        }
        catch (OperationCanceledException)
        {
            return InstallResult.Fail("Installation cancelled.");
        }
        catch (Exception ex)
        {
            GD.PrintErr($"Failed to install {asset.FileTag}: {ex}");
            return InstallResult.Fail($"Installation failed: {ex.Message}");
        }
    }

    /// <summary>
    /// Installs a template release as a new project. Fails when the destination
    /// already contains a project.godot so existing projects are never touched.
    /// </summary>
    public async Task<InstallResult> InstallTemplateAsync(
        AppContext db,
        StoreAssetDetail asset,
        StoreRelease release,
        string projectPath,
        IProgress<double>? progress = null,
        CancellationToken cancellationToken = default)
    {
        var projectDir = NormalizeDir(projectPath);
        if (File.Exists(Path.Join(projectDir, "project.godot")))
            return InstallResult.Fail("The destination already contains a Godot project (project.godot).");
        if (Directory.Exists(projectDir) && Directory.EnumerateFileSystemEntries(projectDir).Any())
            return InstallResult.Fail("The destination directory is not empty.");

        try
        {
            var zipPath = await EnsureZipAsync(asset, release, cancellationToken);
            Directory.CreateDirectory(projectDir);
            var files = await ExtractAndInstallAsync(zipPath, projectDir, overwriteExisting: false, progress, cancellationToken);
            RecordInstall(db, asset, release, projectDir, projectDir, files);
            return InstallResult.Ok(files);
        }
        catch (OperationCanceledException)
        {
            return InstallResult.Fail("Installation cancelled.");
        }
        catch (Exception ex)
        {
            GD.PrintErr($"Failed to install template {asset.FileTag}: {ex}");
            return InstallResult.Fail($"Installation failed: {ex.Message}");
        }
    }

    /// <summary>
    /// Removes only the files recorded for the given install record and deletes the record.
    /// </summary>
    public static void Uninstall(AppContext db, InstalledStoreAsset record)
    {
        var root = NormalizeDir(record.InstallRoot);
        foreach (var file in record.Files)
        {
            var target = ResolveUnder(root, file);
            if (target == null)
            {
                GD.PrintErr($"Skipping unsafe recorded path: {file}");
                continue;
            }

            try
            {
                if (File.Exists(target)) File.Delete(target);
            }
            catch (Exception ex)
            {
                GD.PrintErr($"Could not delete {target}: {ex.Message}");
            }
        }

        PruneEmptyDirectories(root, record.Files);

        db.InstalledStoreAssets.Remove(record);
        db.SaveChanges();
    }

    #region Plugin library

    /// <summary>Root folder that holds extracted library assets of the given type.</summary>
    public static string LibraryRoot(bool isTemplate) =>
        isTemplate ? GlobalSettings.TemplateLibraryPath : GlobalSettings.AssetLibraryPath;

    /// <summary>Directory a library asset is extracted into: {root}/{fileTag}/{version}.</summary>
    public static string GetLibraryDir(bool isTemplate, string fileTag, string version)
    {
        var safeVersion = SanitizeForFileName(string.IsNullOrWhiteSpace(version) ? "local" : version);
        return Path.Join(LibraryRoot(isTemplate), fileTag, safeVersion);
    }

    private static string SanitizeForFileName(string value) =>
        string.Join("_", value.Split(Path.GetInvalidFileNameChars(), StringSplitOptions.RemoveEmptyEntries));

    /// <summary>
    /// Downloads the release if it is not cached yet, extracts it into the library and
    /// records it, so the asset can be installed into projects later without
    /// re-downloading. Throws on failure; callers should surface the message.
    /// </summary>
    public async Task<LibraryAsset> AddToLibraryAsync(
        AppContext db,
        StoreAssetDetail asset,
        StoreRelease release,
        IProgress<double>? progress = null,
        CancellationToken cancellationToken = default)
    {
        var isTemplate = asset.AssetType == StoreAssetType.Template;
        var zipPath = await EnsureZipAsync(asset, release, cancellationToken);
        var libraryDir = GetLibraryDir(isTemplate, asset.FileTag, release.Version);

        // Re-extract only when the library copy is missing or empty, so re-adding the
        // same version is cheap and keeps any files the user may have inspected.
        if (!Directory.Exists(libraryDir) || !Directory.EnumerateFileSystemEntries(libraryDir).Any())
        {
            Directory.CreateDirectory(libraryDir);
            await ExtractAndInstallAsync(zipPath, libraryDir, overwriteExisting: true, progress, cancellationToken);
            if (!isTemplate) NormalizeAddonLayout(libraryDir, asset.Slug);
        }

        var existing = db.LibraryAssets
            .FirstOrDefault(x => x.Publisher == asset.Publisher.Slug && x.Slug == asset.Slug && x.Version == release.Version);
        if (existing != null) db.LibraryAssets.Remove(existing);

        var record = new LibraryAsset
        {
            Publisher = asset.Publisher.Slug,
            Slug = asset.Slug,
            Type = asset.Type,
            Name = asset.Name,
            Description = asset.Description,
            Version = release.Version,
            LibraryPath = libraryDir,
            ZipPath = zipPath,
            Thumbnail = asset.Thumbnail,
            StoreUrl = asset.StoreUrl,
            SizeBytes = DirectorySizeBytes(libraryDir),
            IsLocal = false,
            AddedAt = DateTime.UtcNow
        };
        db.LibraryAssets.Add(record);
        db.SaveChanges();
        return record;
    }

    /// <summary>
    /// Installs a library asset into a project by copying the extracted library folder.
    /// Nothing is downloaded: the library copy is the source. Addons merge into an
    /// existing project; templates require an empty or new destination folder.
    /// </summary>
    public async Task<InstallResult> InstallFromLibraryAsync(
        AppContext db,
        LibraryAsset libraryAsset,
        string projectPath,
        IProgress<double>? progress = null,
        CancellationToken cancellationToken = default)
    {
        var projectDir = NormalizeDir(projectPath);
        var isTemplate = libraryAsset.IsTemplate;

        if (isTemplate)
        {
            if (File.Exists(Path.Join(projectDir, "project.godot")))
                return InstallResult.Fail("The destination already contains a Godot project (project.godot).");
            if (Directory.Exists(projectDir) && Directory.EnumerateFileSystemEntries(projectDir).Any())
                return InstallResult.Fail("The destination directory is not empty.");
        }
        else if (!File.Exists(Path.Join(projectDir, "project.godot")))
        {
            return InstallResult.Fail("The target directory is not a Godot project (project.godot not found).");
        }

        if (!Directory.Exists(libraryAsset.LibraryPath))
            return InstallResult.Fail("The library copy is missing. Re-add the asset to the library.");

        try
        {
            Directory.CreateDirectory(projectDir);
            var files = await CopyDirectoryAsync(libraryAsset.LibraryPath, projectDir, skipImportFiles: false, progress, cancellationToken);
            RecordLibraryInstall(db, libraryAsset, projectDir, files);
            return InstallResult.Ok(files);
        }
        catch (OperationCanceledException)
        {
            return InstallResult.Fail("Installation cancelled.");
        }
        catch (Exception ex)
        {
            GD.PrintErr($"Failed to install library asset {libraryAsset.FileTag}: {ex}");
            return InstallResult.Fail($"Installation failed: {ex.Message}");
        }
    }

    /// <summary>
    /// Imports a local zip archive or folder into the library. The asset type is
    /// detected from its contents: a project.godot marks a template, a plugin.cfg
    /// marks an addon, and anything else defaults to an addon. Throws on failure.
    /// </summary>
    public async Task<LibraryAsset> ImportLocalAsync(
        AppContext db,
        string sourcePath,
        IProgress<double>? progress = null,
        CancellationToken cancellationToken = default)
    {
        var full = NormalizeDir(sourcePath);
        if (!Directory.Exists(full) && !File.Exists(full))
            throw new InvalidOperationException("The selected path does not exist.");

        var isZip = File.Exists(full) && full.EndsWith(".zip", StringComparison.OrdinalIgnoreCase);
        var isDirectory = Directory.Exists(full);
        var isTemplate = DetectIsTemplate(full, isZip);

        var baseName = isDirectory
            ? new DirectoryInfo(full).Name
            : Path.GetFileNameWithoutExtension(full);
        baseName = SanitizeForFileName(baseName);
        if (string.IsNullOrEmpty(baseName)) baseName = "import";

        const string publisher = "local";
        const string version = "local";
        var libraryDir = GetLibraryDir(isTemplate, $"{publisher}--{baseName}", version);

        // Start from a clean folder so repeated imports of the same name replace it.
        if (Directory.Exists(libraryDir)) Directory.Delete(libraryDir, true);
        Directory.CreateDirectory(libraryDir);

        if (isZip)
        {
            await ExtractAndInstallAsync(full, libraryDir, overwriteExisting: true, progress, cancellationToken);
        }
        else
        {
            // Directory imports skip .import files, matching the old manager.
            await CopyDirectoryAsync(full, libraryDir, skipImportFiles: true, progress, cancellationToken);
        }

        if (!isTemplate) NormalizeAddonLayout(libraryDir, baseName);

        var existing = db.LibraryAssets
            .FirstOrDefault(x => x.Publisher == publisher && x.Slug == baseName && x.Version == version);
        if (existing != null) db.LibraryAssets.Remove(existing);

        var record = new LibraryAsset
        {
            Publisher = publisher,
            Slug = baseName,
            Type = isTemplate ? 1 : 0,
            Name = baseName,
            Description = isTemplate ? "Imported template" : "Imported addon",
            Version = version,
            LibraryPath = libraryDir,
            ZipPath = isZip ? full : "",
            SizeBytes = DirectorySizeBytes(libraryDir),
            IsLocal = true,
            LocalSourcePath = full,
            AddedAt = DateTime.UtcNow
        };
        db.LibraryAssets.Add(record);
        db.SaveChanges();
        return record;
    }

    /// <summary>
    /// Removes a library entry and deletes its extracted folder. Per-project installs
    /// (InstalledStoreAsset records) are deliberately left untouched.
    /// </summary>
    public static void RemoveFromLibrary(AppContext db, LibraryAsset libraryAsset)
    {
        try
        {
            if (Directory.Exists(libraryAsset.LibraryPath))
                Directory.Delete(libraryAsset.LibraryPath, true);

            // Prune the now-empty per-asset folder left behind.
            var parent = Path.GetDirectoryName(libraryAsset.LibraryPath);
            if (parent != null && Directory.Exists(parent) && !Directory.EnumerateFileSystemEntries(parent).Any())
                Directory.Delete(parent);
        }
        catch (Exception ex)
        {
            GD.PrintErr($"Could not delete library folder {libraryAsset.LibraryPath}: {ex.Message}");
        }

        db.LibraryAssets.Remove(libraryAsset);
        db.SaveChanges();
    }

    /// <summary>
    /// When the extracted folder is a bare addon root (plugin.cfg at the top level with
    /// no addons/ tree), move everything under addons/&lt;name&gt;/ so project installs
    /// land at the conventional location. The name is detected from res://addons/...
    /// references in scripts when possible, matching the old manager's behaviour.
    /// Only ever call this on a freshly extracted library/import folder, never on a
    /// project directory (it would sweep unrelated project files into addons/).
    /// </summary>
    private static void NormalizeAddonLayout(string libraryDir, string fallbackName)
    {
        var hasPluginCfg = File.Exists(Path.Join(libraryDir, "plugin.cfg"));
        var hasAddonsTree = Directory.Exists(Path.Join(libraryDir, "addons"));
        if (!hasPluginCfg || hasAddonsTree) return;

        var folderName = DetectAddonFolderName(libraryDir) ?? fallbackName;
        folderName = SanitizeForFileName(folderName);
        if (string.IsNullOrEmpty(folderName)) folderName = "addon";

        var addonDir = Path.Join(libraryDir, "addons", folderName);
        Directory.CreateDirectory(addonDir);
        foreach (var entry in Directory.EnumerateFileSystemEntries(libraryDir).ToList())
        {
            var name = Path.GetFileName(entry);
            if (string.Equals(name, "addons", StringComparison.OrdinalIgnoreCase)) continue;
            var target = Path.Join(addonDir, name);
            if (Directory.Exists(entry)) Directory.Move(entry, target);
            else File.Move(entry, target);
        }
    }

    /// <summary>Finds the addon folder name most often referenced as res://addons/&lt;name&gt;/ in scripts.</summary>
    private static string? DetectAddonFolderName(string libraryDir)
    {
        var counts = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        var scripts = Directory.EnumerateFiles(libraryDir, "*.gd", SearchOption.AllDirectories)
            .Concat(Directory.EnumerateFiles(libraryDir, "*.cs", SearchOption.AllDirectories));
        foreach (var file in scripts)
        {
            try
            {
                var text = File.ReadAllText(file);
                foreach (Match match in Regex.Matches(text, @"res://addons/([\w\-\s.]+)/"))
                {
                    var name = match.Groups[1].Value;
                    counts[name] = counts.GetValueOrDefault(name) + 1;
                }
            }
            catch (Exception)
            {
                // Binary or unreadable script: skip.
            }
        }

        if (counts.Count == 0) return null;
        return counts.OrderByDescending(kv => kv.Value).First().Key;
    }

    /// <summary>Returns true when the path looks like a project template rather than an addon.</summary>
    private static bool DetectIsTemplate(string path, bool isZip)
    {
        List<string> relativePaths;
        if (isZip)
        {
            using var archive = ZipFile.OpenRead(path);
            relativePaths = archive.Entries
                .Where(e => !string.IsNullOrEmpty(e.Name))
                .Select(e => e.FullName.Replace('\\', '/'))
                .ToList();
        }
        else
        {
            relativePaths = Directory.EnumerateFiles(path, "*", SearchOption.AllDirectories)
                .Select(f => Path.GetRelativePath(path, f).Replace('\\', '/'))
                .ToList();
        }

        if (relativePaths.Any(p => p == "project.godot" || p.EndsWith("/project.godot"))) return true;
        if (relativePaths.Any(p => p == "plugin.cfg" || p.EndsWith("/plugin.cfg"))) return false;
        return false; // Unknown structure: treat as an addon (the common case).
    }

    private static long DirectorySizeBytes(string path)
    {
        if (!Directory.Exists(path)) return 0;
        try
        {
            return Directory.EnumerateFiles(path, "*", SearchOption.AllDirectories)
                .Sum(f => new FileInfo(f).Length);
        }
        catch (Exception)
        {
            return 0;
        }
    }

    #endregion

    #region Installation internals

    private async Task<List<string>> ExtractAndInstallAsync(
        string zipPath,
        string destinationRoot,
        bool overwriteExisting,
        IProgress<double>? progress,
        CancellationToken cancellationToken)
    {
        var stagingDir = Path.Join(Path.GetTempPath(), "godot-manager-store", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(stagingDir);
        try
        {
            var relativePaths = await ExtractArchiveAsync(zipPath, stagingDir, progress, cancellationToken);

            // Validate every final path before writing anything into the project.
            var validated = new List<(string Relative, string Staging, string Target)>();
            foreach (var relative in relativePaths)
            {
                var stagingFile = ResolveUnder(stagingDir, relative);
                var target = ResolveUnder(destinationRoot, relative);
                if (stagingFile == null || target == null)
                    throw new InvalidDataException($"Archive contains an unsafe path: {relative}");
                validated.Add((relative, stagingFile, target));
            }

            foreach (var (_, stagingFile, target) in validated)
            {
                var dir = Path.GetDirectoryName(target);
                if (!string.IsNullOrEmpty(dir) && !Directory.Exists(dir)) Directory.CreateDirectory(dir);
                File.Move(stagingFile, target, overwriteExisting);
            }

            return validated.Select(v => v.Relative).ToList();
        }
        finally
        {
            try
            {
                if (Directory.Exists(stagingDir)) Directory.Delete(stagingDir, true);
            }
            catch (Exception ex)
            {
                GD.PrintErr($"Could not clean staging directory: {ex.Message}");
            }
        }
    }

    /// <summary>
    /// Extracts the archive into the staging directory, rejecting path traversal and
    /// stripping a single top-level wrapper folder unless it is "addons/".
    /// Returns the relative paths of all extracted files.
    /// </summary>
    private static async Task<List<string>> ExtractArchiveAsync(
        string zipPath,
        string stagingDir,
        IProgress<double>? progress,
        CancellationToken cancellationToken)
    {
        using var archive = ZipFile.OpenRead(zipPath);
        var fileEntries = archive.Entries
            .Where(e => !string.IsNullOrEmpty(e.Name) && !e.FullName.EndsWith('/'))
            .ToList();
        if (fileEntries.Count == 0)
            throw new InvalidDataException("Archive is empty.");

        var stripPrefix = GetWrapperPrefix(fileEntries.Select(e => e.FullName));

        var totalBytes = Math.Max(1, fileEntries.Sum(e => e.Length));
        var doneBytes = 0L;
        var results = new List<string>();

        foreach (var entry in fileEntries)
        {
            cancellationToken.ThrowIfCancellationRequested();

            var relative = entry.FullName.Replace('\\', '/');
            if (stripPrefix != null && relative.StartsWith(stripPrefix, StringComparison.Ordinal))
                relative = relative[stripPrefix.Length..];
            if (string.IsNullOrEmpty(relative) || relative.EndsWith('/'))
                continue;

            if (IsUnsafePath(relative))
                throw new InvalidDataException($"Archive contains an unsafe path: {entry.FullName}");

            var target = ResolveUnder(stagingDir, relative);
            if (target == null)
                throw new InvalidDataException($"Archive contains an unsafe path: {entry.FullName}");

            var dir = Path.GetDirectoryName(target);
            if (!string.IsNullOrEmpty(dir) && !Directory.Exists(dir)) Directory.CreateDirectory(dir);

            using var entryStream = entry.Open();
            await using var fileStream = File.Create(target);
            await entryStream.CopyToAsync(fileStream, 81920, cancellationToken);

            doneBytes += entry.Length;
            progress?.Report((double)doneBytes / totalBytes);

            results.Add(relative);
        }

        return results;
    }

    /// <summary>
    /// Returns the common top-level folder of all entries (with trailing slash) when
    /// every entry sits under exactly one folder, or null otherwise. The "addons/"
    /// prefix is never stripped, matching the Godot editor's asset installer.
    /// </summary>
    private static string? GetWrapperPrefix(IEnumerable<string> fullPaths)
    {
        string? prefix = null;
        foreach (var path in fullPaths)
        {
            var normalized = path.Replace('\\', '/');
            var slash = normalized.IndexOf('/');
            if (slash <= 0) return null; // File at the root: no wrapper.
            var segment = normalized[..slash];
            if (prefix == null) prefix = segment;
            else if (!string.Equals(prefix, segment, StringComparison.Ordinal)) return null;
        }

        if (prefix == null || prefix == "addons") return null;
        return prefix + "/";
    }

    private static bool IsUnsafePath(string relative)
    {
        if (string.IsNullOrWhiteSpace(relative)) return true;
        if (Path.IsPathRooted(relative)) return true;
        if (relative.Contains(':')) return true;
        if (relative.Split(['/', '\\']).Any(s => s == "..")) return true;
        return false;
    }

    /// <summary>Resolves a relative path under a root, returning null when it escapes the root.</summary>
    private static string? ResolveUnder(string root, string relative)
    {
        if (IsUnsafePath(relative)) return null;
        var full = Path.GetFullPath(Path.Combine(root, relative));
        var rootFull = Path.GetFullPath(root);
        if (!full.StartsWith(rootFull.EndsWith(Path.DirectorySeparatorChar) ? rootFull : rootFull + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase))
            return null;
        return full;
    }

    private static void PruneEmptyDirectories(string root, IEnumerable<string> files)
    {
        var dirs = files
            .Select(Path.GetDirectoryName)
            .Where(d => !string.IsNullOrEmpty(d))
            .Select(d => Path.Combine(root, d!))
            .Distinct()
            .OrderByDescending(d => d.Length);
        foreach (var dir in dirs)
        {
            try
            {
                if (Directory.Exists(dir) && !Directory.EnumerateFileSystemEntries(dir).Any())
                    Directory.Delete(dir);
            }
            catch (Exception)
            {
                // Ignore: directory may be in use or non-empty.
            }
        }
    }

    private static void RecordInstall(AppContext db, StoreAsset asset, StoreRelease release, string projectDir, string installRoot, List<string> files)
    {
        var existing = db.InstalledStoreAssets
            .FirstOrDefault(x => x.Publisher == asset.Publisher.Slug && x.Slug == asset.Slug && x.ProjectPath == projectDir);
        if (existing != null) db.InstalledStoreAssets.Remove(existing);

        db.InstalledStoreAssets.Add(new InstalledStoreAsset
        {
            Publisher = asset.Publisher.Slug,
            Slug = asset.Slug,
            Type = asset.Type,
            ProjectPath = projectDir,
            ReleaseVersion = release.Version,
            InstallRoot = installRoot,
            InstalledAt = DateTime.UtcNow,
            Source = 0,
            Files = files
        });
        db.SaveChanges();
    }

    /// <summary>Records a per-project install that was copied from the plugin library,
    /// so uninstall removes exactly the copied files like any store install.</summary>
    private static void RecordLibraryInstall(AppContext db, LibraryAsset libraryAsset, string projectDir, List<string> files)
    {
        var existing = db.InstalledStoreAssets
            .FirstOrDefault(x => x.Publisher == libraryAsset.Publisher && x.Slug == libraryAsset.Slug && x.ProjectPath == projectDir);
        if (existing != null) db.InstalledStoreAssets.Remove(existing);

        db.InstalledStoreAssets.Add(new InstalledStoreAsset
        {
            Publisher = libraryAsset.Publisher,
            Slug = libraryAsset.Slug,
            Type = libraryAsset.Type,
            ProjectPath = projectDir,
            ReleaseVersion = libraryAsset.Version,
            InstallRoot = projectDir,
            InstalledAt = DateTime.UtcNow,
            Source = 1,
            Files = files
        });
        db.SaveChanges();
    }

    /// <summary>
    /// Recursively copies a folder, validating every destination path. Returns the
    /// relative paths (with "/" separators) of all copied files. Empty source folders
    /// are recreated; when skipImportFiles is set, *.import files are left behind
    /// (used for directory imports, matching the old manager).
    /// </summary>
    private static async Task<List<string>> CopyDirectoryAsync(
        string sourceRoot,
        string destinationRoot,
        bool skipImportFiles,
        IProgress<double>? progress,
        CancellationToken cancellationToken)
    {
        if (!Directory.Exists(sourceRoot))
            throw new DirectoryNotFoundException($"Source folder does not exist: {sourceRoot}");

        // Recreate the directory structure first, including empty folders.
        foreach (var dir in Directory.EnumerateDirectories(sourceRoot, "*", SearchOption.AllDirectories))
        {
            var dirRelative = Path.GetRelativePath(sourceRoot, dir);
            var dirTarget = ResolveUnder(destinationRoot, dirRelative);
            if (dirTarget == null)
                throw new InvalidDataException($"Source folder contains an unsafe path: {dirRelative}");
            if (!Directory.Exists(dirTarget)) Directory.CreateDirectory(dirTarget);
        }

        var files = Directory.EnumerateFiles(sourceRoot, "*", SearchOption.AllDirectories)
            .Where(f => !skipImportFiles || !f.EndsWith(".import", StringComparison.OrdinalIgnoreCase))
            .ToList();

        var totalBytes = Math.Max(1, files.Sum(f => new FileInfo(f).Length));
        var doneBytes = 0L;
        var relativePaths = new List<string>();

        foreach (var file in files)
        {
            cancellationToken.ThrowIfCancellationRequested();

            var nativeRelative = Path.GetRelativePath(sourceRoot, file);
            var target = ResolveUnder(destinationRoot, nativeRelative);
            if (target == null)
                throw new InvalidDataException($"Source folder contains an unsafe path: {nativeRelative}");

            var dir = Path.GetDirectoryName(target);
            if (!string.IsNullOrEmpty(dir) && !Directory.Exists(dir)) Directory.CreateDirectory(dir);

            await using var sourceStream = new FileStream(file, FileMode.Open, System.IO.FileAccess.Read, System.IO.FileShare.Read);
            await using var targetStream = new FileStream(target, FileMode.Create, System.IO.FileAccess.Write);
            await sourceStream.CopyToAsync(targetStream, 81920, cancellationToken);

            doneBytes += new FileInfo(file).Length;
            progress?.Report((double)doneBytes / totalBytes);
            relativePaths.Add(nativeRelative.Replace('\\', '/'));
        }

        return relativePaths;
    }

    private static string NormalizeDir(string path) => Path.GetFullPath(path).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);

    #endregion
}