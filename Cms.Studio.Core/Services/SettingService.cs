using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Caching.Memory;
using Cms.Studio.Core.Data;
using Cms.Studio.Core.Domain;

namespace Cms.Studio.Core.Services;

/// <summary>Site settings stored in the Setting table with a small in-memory cache.</summary>
public class SettingService
{
    public const string SiteTitleKey = "SiteTitle";
    public const string SiteDescriptionKey = "SiteDescription";
    public const string SiteBaseUrlKey = "SiteBaseUrl";
    public const string PostsPerPageKey = "PostsPerPage";
    public const string AuthorNameKey = "AuthorName";
    public const string AuthorBioKey = "AuthorBio";
    public const string AuthorAvatarKey = "AuthorAvatar";
    public const string AuthorSocialLinksKey = "AuthorSocialLinks";
    public const string SiteLogoKey = "SiteLogo";
    public const string SiteBrandTextKey = "SiteBrandText";
    public const string ArticleStyleKey = "ArticleStyle";
    public const string ArticleTemplateKey = "ArticleTemplate";

    private readonly CmsDbContext _db;
    private readonly IMemoryCache _memoryCache;
    private static readonly Dictionary<string, string> Cache = new();
    private static readonly object Lock = new();

    public SettingService(CmsDbContext db, IMemoryCache memoryCache)
    {
        _db = db;
        _memoryCache = memoryCache;
    }

    public async Task<string> GetAsync(string key, string defaultValue = "")
    {
        lock (Lock)
        {
            if (Cache.TryGetValue(key, out var cached))
                return cached;
        }

        var setting = await _db.Settings.FirstOrDefaultAsync(s => s.Key == key);
        var value = setting?.Value ?? defaultValue;

        lock (Lock)
        {
            Cache[key] = value;
        }
        return value;
    }

    public async Task SetAsync(string key, string value)
    {
        var setting = await _db.Settings.FirstOrDefaultAsync(s => s.Key == key);
        if (setting == null)
            _db.Settings.Add(new Setting { Key = key, Value = value });
        else
            setting.Value = value;

        await _db.SaveChangesAsync();

        lock (Lock)
        {
            Cache[key] = value;
        }

        // Site title / description / base URL appear in llms.txt and the ARD manifest —
        // drop the machine discovery documents so they pick up the new values at once.
        MachineDocsCache.Evict(_memoryCache);
    }

    public Task<string> GetSiteTitleAsync() => GetAsync(SiteTitleKey, "Cms.Studio");
    public Task<string> GetSiteDescriptionAsync() => GetAsync(SiteDescriptionKey, "");
    /// <summary>
    /// Public base URL for every absolute link the site emits (canonical, sitemap, RSS,
    /// llms.txt, JSON-LD). Normalized to the apex host: a www. base URL would put all of
    /// those URLs on the duplicate host and split indexing between www and non-www.
    /// (The request-level 301 lives in CanonicalHostMiddleware.)
    /// </summary>
    public async Task<string> GetBaseUrlAsync() => StripWwwHost(await GetAsync(SiteBaseUrlKey, ""));

    /// <summary>https://www.example.com → https://example.com (host only; path preserved).</summary>
    private static string StripWwwHost(string baseUrl)
    {
        var value = (baseUrl ?? "").Trim().TrimEnd('/');
        if (Uri.TryCreate(value, UriKind.Absolute, out var uri) &&
            uri.Host.StartsWith("www.", StringComparison.OrdinalIgnoreCase))
        {
            var builder = new UriBuilder(uri) { Host = uri.Host[4..] };
            return builder.Uri.AbsoluteUri.TrimEnd('/');
        }
        return value;
    }
    public Task<string> GetAuthorNameAsync() => GetAsync(AuthorNameKey, "Admin");

    /// <summary>Author bio shown on the author page — the "about the writer" block Google's
    /// quality raters look for when assessing E-E-A-T.</summary>
    public Task<string> GetAuthorBioAsync() => GetAsync(AuthorBioKey, "");

    /// <summary>Author avatar URL (empty → the author page renders without a photo).</summary>
    public Task<string> GetAuthorAvatarAsync() => GetAsync(AuthorAvatarKey, "");

    /// <summary>Author profile links (one URL per line or comma separated) — used for
    /// schema.org Person.sameAs and the rel="me" links on the author page.</summary>
    public async Task<List<string>> GetAuthorSocialLinksAsync() =>
        (await GetAsync(AuthorSocialLinksKey, ""))
            .Split(new[] { '\n', ',', ';' }, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Where(u => u.StartsWith("http://", StringComparison.OrdinalIgnoreCase) ||
                        u.StartsWith("https://", StringComparison.OrdinalIgnoreCase))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();

    /// <summary>Uploaded brand logo URL (empty → the default CSS mark is shown).</summary>
    public Task<string> GetSiteLogoAsync() => GetAsync(SiteLogoKey, "");

    /// <summary>Brand text in the header. Falls back to the classic "Cms.Studio" logo text when unset/blank.</summary>
    public async Task<string> GetSiteBrandTextAsync()
    {
        var value = await GetAsync(SiteBrandTextKey, "Cms.Studio");
        return string.IsNullOrWhiteSpace(value) ? "Cms.Studio" : value.Trim();
    }

    /// <summary>Article reading style preset: default | comfy | paper | large (classic template only).</summary>
    public async Task<string> GetArticleStyleAsync()
    {
        var value = await GetAsync(ArticleStyleKey, "default");
        return value is "comfy" or "paper" or "large" ? value : "default";
    }

    /// <summary>Article display template: classic (original site style) | huashu (花叔 editorial).</summary>
    public async Task<string> GetArticleTemplateAsync()
    {
        var value = await GetAsync(ArticleTemplateKey, "classic");
        return value == "huashu" ? "huashu" : "classic";
    }

    public async Task<int> GetPostsPerPageAsync()
    {
        var raw = await GetAsync(PostsPerPageKey, "10");
        return int.TryParse(raw, out var size) && size > 0 ? size : 10;
    }
}
