using System;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using Godot;
using GodotManager.Library.Models;
using GodotManager.Library.Util;
using Octokit;

namespace GodotManager.Library.Managers;

public class GithubManager
{
    public static async Task FetchReleases(string org, string repo)
    {
        var context = MainWindow.GetInstance()!.Context;
        var conn = new Connection(
            new ProductHeaderValue($"GodotManager.0.3.0"));
        var client = new GitHubClient(conn);

        // The full release history is downloaded once per repository (it
        // powers the Pre-releases and Archives tabs); afterwards the first
        // page is enough to pick up newly published releases.
        var marker = Path.Join(GlobalSettings.CacheDir, $"releases-history-{repo}.fetch");
        var stored = context.EngineReleases.ToDictionary(x => ReleaseKey(x.Repo, x.Version));
        var page = 1;
        while (!File.Exists(marker) || page == 1)
        {
            var options = new ApiOptions { StartPage = page, PageSize = 100 };
            var res = await client.Repository.Release.GetAll(org, repo, options);
            if (res.Count == 0) break;

            foreach (var er in res.Select(x => EngineRelease.FromRelease(x, repo)))
            {
                var key = ReleaseKey(er.Repo, er.Version);
                if (stored.TryGetValue(key, out var existing))
                {
                    // Refresh rows written by older versions of the app: they
                    // may predate the prerelease flag, and their download URLs
                    // were gathered without filtering debug-symbol archives.
                    existing.IsPrerelease = er.IsPrerelease;
                    existing.ReleaseId = er.ReleaseId;
                    existing.StandardUrls = er.StandardUrls;
                    existing.DotnetUrls = er.DotnetUrls;
                    existing.Sha512Sum = er.Sha512Sum;
                    continue;
                }

                context.EngineReleases.Add(er);
                stored[key] = er;
            }

            await context.SaveChangesAsync();

            if (res.Count < options.PageSize)
            {
                // Reached the end of the release list; remember so the full
                // history is not downloaded again on the next start.
                if (!File.Exists(marker))
                {
                    Directory.CreateDirectory(GlobalSettings.CacheDir);
                    File.WriteAllText(marker, DateTime.UtcNow.ToString("O"));
                }

                break;
            }

            page++;
        }
    }

    private static string ReleaseKey(string repo, SemanticVersion version) =>
        $"{repo}|{version.ToNormalizedString()}";
}
