using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using Godot;
using GodotManager.Library.Database;
using AppContext = GodotManager.Library.Database.AppContext;
using ProjectFileModel = GodotManager.Library.Models.ProjectFile;

namespace GodotManager.Library.Managers;

/// <summary>
/// Searches configured folders recursively for Godot projects - folders that
/// contain a project.godot file - and registers the ones that are not in the
/// database yet. Mirrors the directory scan of the original manager.
/// </summary>
public static class ProjectScanner
{
    public const string ProjectConfigFileName = "project.godot";

    /// <summary>True when the folder contains a project.godot file.</summary>
    public static bool IsProjectFolder(string path) =>
        !string.IsNullOrWhiteSpace(path) && File.Exists(Path.Join(path, ProjectConfigFileName));

    /// <summary>
    /// Scans the given directories for projects and adds database records for
    /// the ones that are not registered yet. The file search runs on a thread
    /// pool task (pure System.IO, no Godot objects); database writes happen on
    /// the calling thread. Returns the number of newly registered projects.
    /// </summary>
    public static async Task<int> ScanDirectoriesAsync(AppContext db, IEnumerable<string> directories)
    {
        // Snapshot the registered project folders on the calling thread so the
        // background search can dedupe against them without touching EF Core.
        var known = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var project in db.ProjectFiles.Select(p => p.Path).ToList())
        {
            var normalized = NormalizeDir(project);
            if (normalized != null) known.Add(normalized);
        }

        var roots = new List<string>();
        foreach (var dir in directories)
        {
            var normalized = NormalizeDir(dir);
            if (normalized == null || !Directory.Exists(normalized)) continue;
            if (roots.Any(r => string.Equals(r, normalized, StringComparison.OrdinalIgnoreCase))) continue;
            roots.Add(normalized);
        }

        var found = await Task.Run(() => FindProjectFolders(roots));

        var added = 0;
        foreach (var folder in found)
        {
            // Add returns false when the folder was already registered or seen
            // earlier in this scan (overlapping scan dirs).
            if (!known.Add(folder)) continue;
            db.ProjectFiles.Add(new ProjectFileModel
            {
                Name = Path.GetFileName(folder),
                Path = folder,
                ProjectFilePath = Path.Join(folder, ProjectConfigFileName),
            });
            added++;
        }

        if (added > 0) db.SaveChanges();
        return added;
    }

    /// <summary>
    /// Recursively searches the root folders for folders containing a
    /// project.godot file. Unreadable folders are skipped with a log line
    /// instead of aborting the whole scan, and junction points are not
    /// followed so link loops cannot hang the search.
    /// </summary>
    private static List<string> FindProjectFolders(IEnumerable<string> roots)
    {
        var results = new List<string>();
        var pending = new Stack<string>(roots);
        while (pending.Count > 0)
        {
            var dir = pending.Pop();

            try
            {
                foreach (var file in Directory.GetFiles(dir, ProjectConfigFileName))
                {
                    var folder = Path.GetDirectoryName(file);
                    if (folder != null) results.Add(folder);
                }
            }
            catch (Exception ex)
            {
                GD.Print($"Project scan: skipped \"{dir}\": {ex.Message}");
            }

            try
            {
                foreach (var sub in Directory.GetDirectories(dir))
                {
                    var name = Path.GetFileName(sub);
                    // Hidden folders (.godot caches, .git, ...) never hold projects.
                    if (name.StartsWith(".")) continue;
                    // Junctions/symlinks can point back into the tree.
                    if (IsReparsePoint(sub)) continue;
                    pending.Push(sub);
                }
            }
            catch (Exception ex)
            {
                GD.Print($"Project scan: skipped the subfolders of \"{dir}\": {ex.Message}");
            }
        }

        return results;
    }

    private static bool IsReparsePoint(string path)
    {
        try
        {
            return (File.GetAttributes(path) & FileAttributes.ReparsePoint) != 0;
        }
        catch (Exception)
        {
            // Attributes unreadable: treat the folder as a normal one.
            return false;
        }
    }

    /// <summary>
    /// Absolute path without a trailing separator, so registered folders match
    /// no matter how a path was written. Null when it cannot be normalized.
    /// </summary>
    private static string? NormalizeDir(string path)
    {
        if (string.IsNullOrWhiteSpace(path)) return null;
        try
        {
            return Path.GetFullPath(path).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        }
        catch (Exception)
        {
            return null;
        }
    }
}