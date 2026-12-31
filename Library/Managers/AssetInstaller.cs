#nullable enable
using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Linq;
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
        var safeVersion = string.Join("_", version.Split(Path.GetInvalidFileNameChars(), StringSplitOptions.RemoveEmptyEntries));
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
            Files = files
        });
        db.SaveChanges();
    }

    private static string NormalizeDir(string path) => Path.GetFullPath(path).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);

    #endregion
}