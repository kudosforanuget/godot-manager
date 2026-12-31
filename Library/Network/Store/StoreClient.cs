#nullable enable
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Threading;
using System.Threading.Tasks;
using Godot;
using GodotManager.Library.Util;
using HttpClient = System.Net.Http.HttpClient;

namespace GodotManager.Library.Network.Store;

public enum StoreAssetType
{
    Addon = 0,
    Template = 1
}

#region API Data Transfer Objects

public class StorePublisher
{
    [JsonPropertyName("name")] public string Name { get; set; } = "";
    [JsonPropertyName("slug")] public string Slug { get; set; } = "";
    [JsonPropertyName("store_url")] public string StoreUrl { get; set; } = "";
    [JsonPropertyName("thumbnail")] public string Thumbnail { get; set; } = "";
    [JsonPropertyName("verified")] public bool Verified { get; set; }
}

public class StoreTag
{
    [JsonPropertyName("display_name")] public string DisplayName { get; set; } = "";
    [JsonPropertyName("featured")] public bool Featured { get; set; }
    [JsonPropertyName("slug")] public string Slug { get; set; } = "";
}

public class StoreAsset
{
    [JsonPropertyName("name")] public string Name { get; set; } = "";
    [JsonPropertyName("slug")] public string Slug { get; set; } = "";
    [JsonPropertyName("description")] public string Description { get; set; } = "";
    [JsonPropertyName("license_type")] public string LicenseType { get; set; } = "";
    [JsonPropertyName("license_url")] public string LicenseUrl { get; set; } = "";
    [JsonPropertyName("store_url")] public string StoreUrl { get; set; } = "";
    [JsonPropertyName("reviews_score")] public int ReviewsScore { get; set; }
    [JsonPropertyName("thumbnail")] public string Thumbnail { get; set; } = "";
    [JsonPropertyName("publisher")] public StorePublisher Publisher { get; set; } = new();
    [JsonPropertyName("tags")] public List<StoreTag> Tags { get; set; } = [];
    [JsonPropertyName("type")] public int Type { get; set; }
    [JsonPropertyName("price_cent")] public int PriceCent { get; set; }
    [JsonPropertyName("uses_ai")] public bool UsesAi { get; set; }

    [JsonIgnore] public StoreAssetType AssetType => Type == 1 ? StoreAssetType.Template : StoreAssetType.Addon;

    /// <summary>Stable identity used for file names and cache keys, e.g. "ramokz--phantom-camera".</summary>
    [JsonIgnore] public string FileTag => $"{Publisher.Slug}--{Slug}";
}

public class StoreAssetDetail : StoreAsset
{
    [JsonPropertyName("body_bbcode")] public string BodyBbcode { get; set; } = "";
    [JsonPropertyName("body_html")] public string BodyHtml { get; set; } = "";
    // The API returns non-ISO formats like "04/29/2025 22:15:41", so dates are kept as raw strings.
    [JsonPropertyName("created")] public string Created { get; set; } = "";
    [JsonPropertyName("last_updated")] public string LastUpdated { get; set; } = "";
    [JsonPropertyName("media")] public List<string> Media { get; set; } = [];
    [JsonPropertyName("source")] public string Source { get; set; } = "";
    [JsonPropertyName("documentation_url")] public string DocumentationUrl { get; set; } = "";
    [JsonPropertyName("donation_text")] public string DonationText { get; set; } = "";
    [JsonPropertyName("donation_url")] public string DonationUrl { get; set; } = "";
    [JsonPropertyName("featured")] public bool Featured { get; set; }
    [JsonPropertyName("featured_thumbnail")] public string FeaturedThumbnail { get; set; } = "";
    [JsonPropertyName("uses_ai_reason")] public string UsesAiReason { get; set; } = "";
    [JsonPropertyName("video_embed_url")] public string VideoEmbedUrl { get; set; } = "";
    [JsonPropertyName("video_id")] public string VideoId { get; set; } = "";
    [JsonPropertyName("video_playback_url")] public string VideoPlaybackUrl { get; set; } = "";
    [JsonPropertyName("video_thumbnail_url")] public string VideoThumbnailUrl { get; set; } = "";
}

public class StoreRelease
{
    [JsonPropertyName("id")] public long Id { get; set; }
    /// <summary>Version string as returned by the API, may carry a "v" prefix, e.g. "v0.12.1.1".</summary>
    [JsonPropertyName("version")] public string Version { get; set; } = "";
    [JsonPropertyName("stable")] public bool Stable { get; set; }
    /// <summary>Presigned URL, expires roughly 10 minutes after it is issued. Download immediately.</summary>
    [JsonPropertyName("download_url")] public string DownloadUrl { get; set; } = "";
    [JsonPropertyName("min_godot_version")] public string MinGodotVersion { get; set; } = "";
    [JsonPropertyName("max_godot_version")] public string MaxGodotVersion { get; set; } = "";
    [JsonPropertyName("changes_bbcode")] public string ChangesBbcode { get; set; } = "";
    [JsonPropertyName("changes_html")] public string ChangesHtml { get; set; } = "";
    [JsonPropertyName("created")] public string Created { get; set; } = "";
    [JsonPropertyName("notes")] public string Notes { get; set; } = "";
    /// <summary>Archive size in megabytes.</summary>
    [JsonPropertyName("size")] public double Size { get; set; }

    [JsonIgnore]
    public SemanticVersion ParsedVersion
    {
        get
        {
            try
            {
                return SemanticVersion.Parse(Version.TrimStart('v', 'V'));
            }
            catch (Exception)
            {
                // The parameterless SemanticVersion leaves Version null, which would break
                // sorting and comparisons; use an explicit 0.0.0.0 fallback instead.
                return new SemanticVersion(0, 0, 0, 0);
            }
        }
    }
}

public class StoreSearchHighlights
{
    [JsonPropertyName("name")] public string Name { get; set; } = "";
    [JsonPropertyName("body")] public string Body { get; set; } = "";
    [JsonPropertyName("description")] public string Description { get; set; } = "";
    [JsonPropertyName("publisher_name")] public string PublisherName { get; set; } = "";
}

public class StoreSearchHit
{
    [JsonPropertyName("asset")] public StoreAsset Asset { get; set; } = new();
    [JsonPropertyName("highlights")] public StoreSearchHighlights Highlights { get; set; } = new();
}

public class StoreTagFilter
{
    [JsonPropertyName("count")] public long Count { get; set; }
    [JsonPropertyName("tag")] public StoreTag Tag { get; set; } = new();
}

public class StoreSearchResponse
{
    // The API serializes count as a string, hence AllowReadingFromString on the options.
    [JsonPropertyName("count")] public long Count { get; set; }
    [JsonPropertyName("hits")] public List<StoreSearchHit> Hits { get; set; } = [];
    [JsonPropertyName("scroll")] public string Scroll { get; set; } = "";
    [JsonPropertyName("tag_filters")] public List<StoreTagFilter> TagFilters { get; set; } = [];
}

public class StoreLicense
{
    [JsonPropertyName("count")] public long Count { get; set; }
    [JsonPropertyName("type")] public string Type { get; set; } = "";
}

#endregion

/// <summary>
/// Client for the official Godot Asset Store API (https://store.godotengine.org/api/v1).
/// Responses are cached on disk so search results, asset details and release lists
/// remain available offline.
/// </summary>
public class StoreClient
{
    public const string DefaultStoreUrl = "https://store.godotengine.org/api/v1/";

    private static StoreClient? _instance;
    public static StoreClient Instance => _instance ??= new StoreClient();

    public static int ResultsPerPage => 24;

    private readonly HttpClient _client;

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNameCaseInsensitive = true,
        NumberHandling = JsonNumberHandling.AllowReadingFromString,
        ReadCommentHandling = JsonCommentHandling.Skip,
        AllowTrailingCommas = true
    };

    public StoreClient()
    {
        if (GlobalSettings.UseProxy)
        {
            _client = new HttpClient(new HttpClientHandler()
            {
                Proxy = new WebProxy(GlobalSettings.ProxyHost, GlobalSettings.ProxyPort),
                UseProxy = true
            });
        }
        else
        {
            _client = new HttpClient();
        }

        _client.DefaultRequestHeaders.UserAgent.Add(new ProductInfoHeaderValue("GodotManager", $"{GlobalSettings.GodotManagerVersion}"));
        _client.DefaultRequestHeaders.UserAgent.Add(new ProductInfoHeaderValue($"(Platform: {Platform.GetName()})"));
        _client.DefaultRequestHeaders.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
    }

    public static string CacheRoot => Path.Join(GlobalSettings.CacheDir, "store");

    #region Endpoints

    /// <summary>
    /// Searches the store. The API requires the query parameter even when empty.
    /// Tags can be appended to the query with "#" syntax, e.g. "camera#3d".
    /// </summary>
    public async Task<StoreSearchResponse> SearchAsync(
        string query = "",
        StoreAssetType type = StoreAssetType.Addon,
        string sort = "relevance",
        int page = 1,
        SemanticVersion? compatibility = null,
        IEnumerable<string>? licenses = null,
        CancellationToken cancellationToken = default)
    {
        var parts = new List<string>
        {
            $"query={Uri.EscapeDataString(query)}",
            $"type={(int)type}",
            $"sort={Uri.EscapeDataString(sort)}",
            $"page={Math.Max(1, page)}"
        };
        if (compatibility is { } ver)
            parts.Add($"compatibility={FormatCompatibility(ver)}");
        if (licenses != null)
            foreach (var license in licenses)
                parts.Add($"licenses={Uri.EscapeDataString(license)}");

        var resource = $"search/query/?{string.Join("&", parts)}";
        var json = await FetchCachedAsync(resource, $"search/{StableHash(resource)}.json", cancellationToken);
        return JsonSerializer.Deserialize<StoreSearchResponse>(json, JsonOptions) ?? new StoreSearchResponse();
    }

    public async Task<StoreAssetDetail> GetAssetAsync(string publisher, string slug, CancellationToken cancellationToken = default)
    {
        var resource = $"assets/{Uri.EscapeDataString(publisher)}/{Uri.EscapeDataString(slug)}/";
        var json = await FetchCachedAsync(resource, $"details/{publisher}--{slug}.json", cancellationToken);
        return JsonSerializer.Deserialize<StoreAssetDetail>(json, JsonOptions) ?? throw new InvalidDataException($"Invalid asset payload for {publisher}/{slug}");
    }

    /// <summary>
    /// Fetches the release list for an asset. The returned download URLs are presigned
    /// and expire quickly, so downloads should be started immediately after fetching.
    /// </summary>
    public async Task<List<StoreRelease>> GetReleasesAsync(string publisher, string slug, CancellationToken cancellationToken = default)
    {
        var resource = $"releases/{Uri.EscapeDataString(publisher)}/{Uri.EscapeDataString(slug)}/";
        var json = await FetchCachedAsync(resource, $"releases/{publisher}--{slug}.json", cancellationToken);
        return JsonSerializer.Deserialize<List<StoreRelease>>(json, JsonOptions) ?? [];
    }

    public async Task<List<StoreTag>> GetTagsAsync(bool featuredOnly = false, CancellationToken cancellationToken = default)
    {
        var resource = $"tags/?featured_only={(featuredOnly ? "true" : "false")}";
        var json = await FetchCachedAsync(resource, $"tags/{(featuredOnly ? "featured" : "all")}.json", cancellationToken);
        return JsonSerializer.Deserialize<List<StoreTag>>(json, JsonOptions) ?? [];
    }

    public async Task<List<StoreLicense>> GetLicensesAsync(CancellationToken cancellationToken = default)
    {
        var json = await FetchCachedAsync("licenses/", "licenses.json", cancellationToken);
        return JsonSerializer.Deserialize<List<StoreLicense>>(json, JsonOptions) ?? [];
    }

    #endregion

    #region Downloads

    /// <summary>
    /// Downloads a file (e.g. a presigned release archive) to the given path.
    /// Uses the shared client so proxy and user-agent settings apply.
    /// </summary>
    public async Task DownloadFileAsync(string url, string savePath, CancellationToken cancellationToken = default)
    {
        var dir = Path.GetDirectoryName(savePath);
        if (!string.IsNullOrEmpty(dir) && !Directory.Exists(dir)) Directory.CreateDirectory(dir);

        using var response = await _client.GetAsync(url, HttpCompletionOption.ResponseHeadersRead, cancellationToken);
        response.EnsureSuccessStatusCode();
        await using var content = await response.Content.ReadAsStreamAsync(cancellationToken);
        await using var file = File.Create(savePath);
        await content.CopyToAsync(file, cancellationToken);
    }

    #endregion

    #region Compatibility

    /// <summary>Formats a version for the API compatibility filter, e.g. "4.3" or "4.3.0.1".</summary>
    public static string FormatCompatibility(SemanticVersion version)
    {
        var text = $"{version.Major}.{version.Minor}";
        if (version.Build != 0) text += $".{version.Build}";
        return text;
    }

    private static int CompareVersionParts(string a, string b)
    {
        var pa = ParseParts(a);
        var pb = ParseParts(b);
        for (var i = 0; i < 3; i++)
        {
            var cmp = pa[i].CompareTo(pb[i]);
            if (cmp != 0) return cmp;
        }

        return 0;
    }

    private static int[] ParseParts(string version)
    {
        var parts = new int[3];
        var pieces = version.TrimStart('v', 'V').Split('.');
        for (var i = 0; i < pieces.Length && i < 3; i++)
            int.TryParse(new string(pieces[i].TakeWhile(char.IsDigit).ToArray()), out parts[i]);
        return parts;
    }

    /// <summary>
    /// Checks a release's min/max Godot version bounds against an engine version,
    /// comparing major.minor.patch component-wise like the Godot editor does.
    /// </summary>
    public static bool IsReleaseCompatible(StoreRelease release, SemanticVersion engine)
    {
        if (!string.IsNullOrWhiteSpace(release.MinGodotVersion) &&
            CompareVersionParts(release.MinGodotVersion, $"{engine.Major}.{engine.Minor}.{engine.Build}") < 0)
            return false;

        if (!string.IsNullOrWhiteSpace(release.MaxGodotVersion) &&
            CompareVersionParts(release.MaxGodotVersion, $"{engine.Major}.{engine.Minor}.{engine.Build}") > 0)
            return false;

        return true;
    }

    /// <summary>
    /// Picks the best release for an engine version: newest stable compatible release,
    /// falling back to the newest compatible release of any stability.
    /// The API does not guarantee any ordering, so the list is sorted here.
    /// </summary>
    public static StoreRelease? SelectBestRelease(IEnumerable<StoreRelease> releases, SemanticVersion? engine = null)
    {
        var candidates = releases
            .Where(r => engine == null || IsReleaseCompatible(r, engine))
            .OrderByDescending(r => r.ParsedVersion)
            .ToList();
        return candidates.FirstOrDefault(r => r.Stable) ?? candidates.FirstOrDefault();
    }

    #endregion

    #region Caching

    private static string StableHash(string text)
    {
        var hash = SHA256.HashData(Encoding.UTF8.GetBytes(text));
        return Convert.ToHexString(hash, 0, 8).ToLowerInvariant();
    }

    /// <summary>
    /// Reads an asset's display name from the on-disk cache without any network access,
    /// so the Manage tab can show friendly names offline. Returns null when the asset
    /// was never fetched or the cache file is unreadable.
    /// </summary>
    public static string? TryGetCachedDisplayName(string publisher, string slug)
    {
        try
        {
            var path = Path.Join(CacheRoot, StableHash(GlobalSettings.StoreUrl.TrimEnd('/')), $"details/{publisher}--{slug}.json");
            if (!File.Exists(path)) return null;
            var detail = JsonSerializer.Deserialize<StoreAssetDetail>(File.ReadAllText(path), JsonOptions);
            return string.IsNullOrWhiteSpace(detail?.Name) ? null : detail.Name;
        }
        catch (Exception)
        {
            return null;
        }
    }

    /// <summary>
    /// Fetches a resource and stores the raw JSON in the cache directory.
    /// When the network request fails, a previously cached copy is returned instead.
    /// </summary>
    private async Task<string> FetchCachedAsync(string resource, string cacheFile, CancellationToken cancellationToken)
    {
        // The store URL is a setting, so cache files are namespaced by a hash of it;
        // changing the setting therefore invalidates stale cached responses.
        var path = Path.Join(CacheRoot, StableHash(GlobalSettings.StoreUrl.TrimEnd('/')), cacheFile);
        try
        {
            var url = new Uri(new Uri(GlobalSettings.StoreUrl.TrimEnd('/') + "/"), resource);
            using var response = await _client.GetAsync(url, cancellationToken);
            response.EnsureSuccessStatusCode();
            var json = await response.Content.ReadAsStringAsync(cancellationToken);
            var dir = Path.GetDirectoryName(path);
            if (!string.IsNullOrEmpty(dir) && !Directory.Exists(dir)) Directory.CreateDirectory(dir);
            await File.WriteAllTextAsync(path, json, cancellationToken);
            return json;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            GD.PrintErr($"Store request failed ({resource}): {ex.Message}. Falling back to cache.");
            if (File.Exists(path))
                return await File.ReadAllTextAsync(path, cancellationToken);
            throw;
        }
    }

    #endregion
}