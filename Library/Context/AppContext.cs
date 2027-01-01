using System;
using System.Collections.Generic;
using System.Data;
using System.Linq;
using System.Text.Json;
using Godot;
using GodotManager.Library.Models;
using GodotManager.Library.Util;
using Microsoft.EntityFrameworkCore;

namespace GodotManager.Library.Database;

public class AppContext : DbContext
{
    public virtual DbSet<AuthorInfo> AuthorInfo { get; set; }
    public virtual DbSet<ProjectFile> ProjectFiles { get; set; }
    public virtual DbSet<EngineVersion> EngineVersions { get; set; }
    public virtual DbSet<EngineRelease> EngineReleases { get; set; }
    public virtual DbSet<Template> Templates { get; set; }
    public virtual DbSet<InstalledStoreAsset> InstalledStoreAssets { get; set; }
    public virtual DbSet<LibraryAsset> LibraryAssets { get; set; }

    private string _path;

    public AppContext(string path)
    {
        _path = path;
    }

    public static AppContext InitDatabase(string path)
    {
        var context = new AppContext(path);
        context.Database.EnsureCreated();
        context.Database.ExecuteSqlRaw("PRAGMA journal_mode='DELETE';");
        Migrate(context);
        return context;
    }

    /// <summary>
    /// In-place schema migrations for databases created by older versions of
    /// the app. <see cref="Microsoft.EntityFrameworkCore.Database.EnsureCreated"/>
    /// only generates the schema for fresh databases, so columns added later
    /// have to be applied manually here (deleting the database would wipe the
    /// user's installed-version and project records).
    /// </summary>
    private static void Migrate(AppContext context)
    {
        var connection = context.Database.GetDbConnection();
        var wasOpen = connection.State == ConnectionState.Open;
        if (!wasOpen) connection.Open();
        try
        {
            if (!ColumnExists(connection, "EngineReleases", "IsPrerelease"))
            {
                context.Database.ExecuteSqlRaw(
                    "ALTER TABLE \"EngineReleases\" ADD COLUMN \"IsPrerelease\" INTEGER NOT NULL DEFAULT 0;");
                // Backfill from the stored version tags (e.g. "4.9.0-dev1", "4.8.0-rc3").
                context.Database.ExecuteSqlRaw(
                    "UPDATE \"EngineReleases\" SET \"IsPrerelease\" = 1 " +
                    "WHERE \"Version\" LIKE '%-dev%' OR \"Version\" LIKE '%-alpha%' " +
                    "OR \"Version\" LIKE '%-beta%' OR \"Version\" LIKE '%-rc%';");
                GD.Print("Migrated EngineReleases: added IsPrerelease column.");
            }

            if (!ColumnExists(connection, "EngineVersions", "IsDefault"))
            {
                context.Database.ExecuteSqlRaw(
                    "ALTER TABLE \"EngineVersions\" ADD COLUMN \"IsDefault\" INTEGER NOT NULL DEFAULT 0;");
                GD.Print("Migrated EngineVersions: added IsDefault column.");
            }

            // Installed records gained a Source flag once the plugin library existed,
            // so older databases have installs with no way to tell library copies apart.
            if (!ColumnExists(connection, "InstalledStoreAssets", "Source"))
            {
                context.Database.ExecuteSqlRaw(
                    "ALTER TABLE \"InstalledStoreAssets\" ADD COLUMN \"Source\" INTEGER NOT NULL DEFAULT 0;");
                GD.Print("Migrated InstalledStoreAssets: added Source column.");
            }

            // The plugin/template library is a newer concept than the per-project
            // install records, so older databases have no LibraryAssets table yet.
            if (!TableExists(connection, "LibraryAssets"))
            {
                context.Database.ExecuteSqlRaw(
                    "CREATE TABLE \"LibraryAssets\" (" +
                    "\"Id\" INTEGER NOT NULL CONSTRAINT \"PK_LibraryAssets\" PRIMARY KEY AUTOINCREMENT, " +
                    "\"Publisher\" TEXT NULL, " +
                    "\"Slug\" TEXT NULL, " +
                    "\"Type\" INTEGER NOT NULL, " +
                    "\"Name\" TEXT NULL, " +
                    "\"Description\" TEXT NULL, " +
                    "\"Version\" TEXT NULL, " +
                    "\"LibraryPath\" TEXT NULL, " +
                    "\"ZipPath\" TEXT NULL, " +
                    "\"Thumbnail\" TEXT NULL, " +
                    "\"StoreUrl\" TEXT NULL, " +
                    "\"SizeBytes\" INTEGER NOT NULL, " +
                    "\"IsLocal\" INTEGER NOT NULL, " +
                    "\"LocalSourcePath\" TEXT NULL, " +
                    "\"AddedAt\" TEXT NOT NULL);");
                GD.Print("Migrated: created LibraryAssets table.");
            }
        }
        finally
        {
            if (!wasOpen) connection.Close();
        }
    }

    private static bool TableExists(System.Data.Common.DbConnection connection, string table)
    {
        using var command = connection.CreateCommand();
        command.CommandText = "SELECT COUNT(*) FROM sqlite_master WHERE type='table' AND name=@name;";
        var parameter = command.CreateParameter();
        parameter.ParameterName = "@name";
        parameter.Value = table;
        command.Parameters.Add(parameter);
        return Convert.ToInt64(command.ExecuteScalar()) > 0;
    }

    private static bool ColumnExists(System.Data.Common.DbConnection connection, string table, string column)
    {
        using var command = connection.CreateCommand();
        command.CommandText = $"PRAGMA table_info('{table}');";
        using var reader = command.ExecuteReader();
        while (reader.Read())
        {
            if (reader.GetString(1) == column) return true;
        }

        return false;
    }

    private readonly Dictionary<string, EngineRelease> _latestStableByRepo = new();

    public bool IsLatestVersion(EngineRelease release)
    {
        if (!_latestStableByRepo.TryGetValue(release.Repo, out var latest))
        {
            // Sort in memory: the Version column is stored as a string, which
            // would order "4.10.0" before "4.9.0" in SQL.
            latest = EngineReleases
                .Where(x => x.Repo == release.Repo && !x.IsPrerelease)
                .ToList()
                .OrderByDescending(x => x.Version)
                .FirstOrDefault();
            if (latest == null) return false;
            _latestStableByRepo[release.Repo] = latest;
        }

        return release.Version >= latest.Version;
    }

    protected override void OnConfiguring(DbContextOptionsBuilder optionsBuilder) =>
        optionsBuilder.UseSqlite($"Data Source={_path}");

    protected override void OnModelCreating(ModelBuilder modelBuilder)
    {
        // EngineRelease data object
        modelBuilder.Entity<EngineRelease>()
            .Property(e => e.Version)
            .HasConversion(v => v.ToNormalizedString(),
                v => SemanticVersion.Parse(v)
            );
        modelBuilder.Entity<EngineRelease>()
            .Property(e => e.StandardUrls)
            .HasConversion(
                v => JsonSerializer.Serialize(v, JsonSerializerOptions.Default),
                v => JsonSerializer.Deserialize<Dictionary<PlatformType, VersionUrl>>(v, JsonSerializerOptions.Default)
            );
        modelBuilder.Entity<EngineRelease>()
            .Property(e => e.DotnetUrls)
            .HasConversion(
                v => JsonSerializer.Serialize(v, JsonSerializerOptions.Default),
                v => JsonSerializer.Deserialize<Dictionary<PlatformType, VersionUrl>>(v, JsonSerializerOptions.Default)
            );
        modelBuilder.Entity<EngineRelease>()
            .Property(e => e.Sha512Sum)
            .HasConversion(
                v => JsonSerializer.Serialize(v, JsonSerializerOptions.Default),
                v => JsonSerializer.Deserialize<VersionUrl>(v, JsonSerializerOptions.Default)
            );
        modelBuilder.Entity<EngineVersion>()
            .Navigation(e => e.Release)
            .AutoInclude();
    }
}