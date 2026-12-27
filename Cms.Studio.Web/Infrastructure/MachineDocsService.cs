using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;
using Microsoft.Extensions.Caching.Memory;
using Cms.Studio.Core.Services;
using Cms.Studio.Web.Helpers;

namespace Cms.Studio.Web.Infrastructure;

/// <summary>
/// Machine-facing discovery documents: <c>/llms.txt</c> (llmstxt.org site summary),
/// <c>/llms-full.txt</c> (full-text Markdown mirror) and the ARD / AI-Catalog manifest
/// (<c>/.well-known/ai-catalog.json</c>).
///
/// Two hard requirements shape the implementation:
/// <list type="bullet">
///   <item>
///     <b>Never fail.</b> Lighthouse's Agent Discoverability audits flag server errors and
///     fetch timeouts, so every endpoint answers with a valid document (always with the
///     required H1 header) even when the database is slow or down.
///   </item>
///   <item>
///     <b>Stay fast.</b> Documents are cached and pre-warmed at startup, and generation is
///     bounded by a strict time budget — a crawler can never end up waiting on the database.
///     A build that outlives its budget keeps running in the background and fills the cache.
///   </item>
/// </list>
/// </summary>
public class MachineDocsService
{
    /// <summary>How long a rendered document is cached (matches the RSS / sitemap window).</summary>
    private static readonly TimeSpan CacheTtl = TimeSpan.FromMinutes(10);

    /// <summary>How long the minimal fallback is cached when the full build is slow (keeps the endpoint instant).</summary>
    private static readonly TimeSpan FallbackTtl = TimeSpan.FromSeconds(60);

    private static readonly TimeSpan LlmsBudget = TimeSpan.FromSeconds(3);
    private static readonly TimeSpan CatalogBudget = TimeSpan.FromSeconds(3);
    private static readonly TimeSpan CorpusBudget = TimeSpan.FromSeconds(20);

    private const int ArticleLimit = 100;
    private const int CorpusLimit = 500;
    private const int TagLimit = 30;

    private readonly IServiceScopeFactory _scopes;
    private readonly IMemoryCache _cache;

    public MachineDocsService(IServiceScopeFactory scopes, IMemoryCache cache)
    {
        _scopes = scopes;
        _cache = cache;
    }

    // ---------- public surface (called by FeedController and the warm-up service) ----------

    /// <summary>llms.txt — curated, llmstxt.org-conformant site index.</summary>
    public Task<string> GetLlmsTxtAsync(string? requestBaseUrl) =>
        GetOrBuildAsync(MachineDocsCache.Llms, CacheTtl, LlmsBudget,
            () => BuildLlmsAsync(requestBaseUrl), () => LlmsFallback(requestBaseUrl));

    /// <summary>llms-full.txt — the article corpus in Markdown.</summary>
    public Task<string> GetLlmsFullAsync(string? requestBaseUrl) =>
        GetOrBuildAsync(MachineDocsCache.LlmsFull, CacheTtl, CorpusBudget,
            () => BuildLlmsFullAsync(requestBaseUrl), () => LlmsFullFallback(requestBaseUrl));

    /// <summary>ARD / AI-Catalog manifest (/.well-known/ai-catalog.json, /.well-known/ard.json).</summary>
    public Task<string> GetAiCatalogAsync(string? requestBaseUrl) =>
        GetOrBuildAsync(MachineDocsCache.AiCatalog, CacheTtl, CatalogBudget,
            () => BuildCatalogAsync(requestBaseUrl), () => CatalogJson("Cms.Studio", ResolveBaseUrl(null, requestBaseUrl)));

    // ---------- cache + time budget ----------

    private async Task<string> GetOrBuildAsync(string key, TimeSpan ttl, TimeSpan budget,
        Func<Task<string>> build, Func<string> fallback)
    {
        if (_cache.TryGetValue<string>(key, out var cached) && !string.IsNullOrEmpty(cached))
            return cached;

        // Content/settings may change while the build runs; a generation mismatch at write
        // time means the result would be stale, so it is dropped and rebuilt on the next call.
        var generation = MachineDocsCache.Generation;
        var buildTask = build();
        var winner = await Task.WhenAny(buildTask, Task.Delay(budget));

        if (winner == buildTask && buildTask.Status == TaskStatus.RanToCompletion && buildTask.Result.Length > 0)
        {
            if (generation == MachineDocsCache.Generation)
                _cache.Set(key, buildTask.Result, ttl);
            return buildTask.Result;
        }

        // Budget exceeded or build faulted: keep watching in the background so a later
        // request (or the warm-up) can pick up the real document once it exists.
        _ = buildTask.ContinueWith(t =>
        {
            if (t.Status == TaskStatus.RanToCompletion && t.Result.Length > 0 && generation == MachineDocsCache.Generation)
                _cache.Set(key, t.Result, ttl);
            else if (t.IsFaulted)
                _ = t.Exception; // observe — the fallback below is the user-visible result
        }, TaskScheduler.Default);

        var body = fallback();
        _cache.Set(key, body, FallbackTtl); // skeleton carries no content — safe across an eviction
        return body;
    }

    // ---------- llms.txt ----------

    /// <summary>
    /// llms.txt follows llmstxt.org: an H1 site name, a blockquote summary, optional prose,
    /// then H2 sections of <c>- [link title](url): description</c> items. Essential sections
    /// come first; auxiliary links live under "## Optional".
    /// </summary>
    private async Task<string> BuildLlmsAsync(string? requestBaseUrl)
    {
        using var scope = _scopes.CreateScope();
        var sp = scope.ServiceProvider;
        var settings = sp.GetRequiredService<SettingService>();

        var siteTitle = SiteTitle(await settings.GetSiteTitleAsync());
        var description = await settings.GetSiteDescriptionAsync();
        var baseUrl = ResolveBaseUrl(await settings.GetBaseUrlAsync(), requestBaseUrl);

        var feed = await sp.GetRequiredService<PostService>().GetMachineFeedAsync(ArticleLimit);
        var categories = await sp.GetRequiredService<CategoryService>().GetAllAsync(showHidden: false);
        var seriesList = await sp.GetRequiredService<SeriesService>().GetAllAsync();
        var tagList = await sp.GetRequiredService<TagService>().GetAllAsync();

        var sb = new StringBuilder();
        sb.AppendLine($"# {MdText(siteTitle)}");
        sb.AppendLine();
        sb.AppendLine("> " + (string.IsNullOrWhiteSpace(description)
            ? $"Articles and guides published at {siteTitle}."
            : Clip(description, 300)));
        sb.AppendLine();
        sb.AppendLine($"Every article is also available as raw Markdown — append `.md` to its URL " +
                      $"(for example `/blog/{{slug}}.md`) — and the complete corpus is mirrored in one file at " +
                      $"{MdUrl(Ui.Absolute(baseUrl, "/llms-full.txt"))}.");
        sb.AppendLine();

        if (feed.Count > 0)
        {
            sb.AppendLine("## Articles");
            sb.AppendLine();
            foreach (var post in feed)
            {
                var summary = Clip(post.Summary, 200);
                var date = post.PublishedOnUtc?.ToString("yyyy-MM-dd");
                sb.Append($"- [{MdText(Clip(post.Title, 160))}]({MdUrl(Ui.Absolute(baseUrl, $"/blog/{post.Slug}"))})");
                if (summary.Length > 0 || date != null)
                {
                    sb.Append(": ");
                    if (summary.Length > 0) sb.Append(summary);
                    if (date != null) sb.Append(summary.Length > 0 ? $" (published {date})" : $"published {date}");
                }
                sb.AppendLine();
            }
            sb.AppendLine();
        }

        if (categories.Count > 0)
        {
            sb.AppendLine("## Categories");
            sb.AppendLine();
            foreach (var category in categories)
            {
                var description2 = Clip(category.Description, 200);
                sb.Append($"- [{MdText(category.Name)}]({MdUrl(Ui.Absolute(baseUrl, $"/category/{category.Slug}"))})");
                if (description2.Length > 0) sb.Append($": {description2}");
                sb.AppendLine();
            }
            sb.AppendLine();
        }

        if (seriesList.Count > 0)
        {
            sb.AppendLine("## Series");
            sb.AppendLine();
            foreach (var one in seriesList)
            {
                var description2 = Clip(one.Description, 200);
                sb.Append($"- [{MdText(one.Title)}]({MdUrl(Ui.Absolute(baseUrl, $"/series/{one.Slug}"))})");
                if (description2.Length > 0) sb.Append($": {description2}");
                sb.AppendLine();
            }
            sb.AppendLine();
        }

        if (tagList.Count > 0)
        {
            sb.AppendLine("## Tags");
            sb.AppendLine();
            foreach (var tag in tagList.Take(TagLimit))
                sb.AppendLine($"- [{MdText(tag.Name)}]({MdUrl(Ui.Absolute(baseUrl, $"/tag/{tag.Slug}"))})");
            sb.AppendLine();
        }

        sb.AppendLine("## Key pages");
        sb.AppendLine();
        sb.AppendLine($"- [Home]({MdUrl(Ui.Absolute(baseUrl, "/"))}): latest articles");
        sb.AppendLine($"- [Archive]({MdUrl(Ui.Absolute(baseUrl, "/archive"))}): articles by month");
        sb.AppendLine($"- [Search]({MdUrl(Ui.Absolute(baseUrl, "/search"))}): full-text search");
        sb.AppendLine($"- [Daily ranking]({MdUrl(Ui.Absolute(baseUrl, "/rank/daily"))}): most read today");
        sb.AppendLine($"- [Weekly ranking]({MdUrl(Ui.Absolute(baseUrl, "/rank/weekly"))}): most read this week");
        sb.AppendLine($"- [Monthly ranking]({MdUrl(Ui.Absolute(baseUrl, "/rank/monthly"))}): most read this month");
        sb.AppendLine();

        sb.AppendLine("## Optional");
        sb.AppendLine();
        sb.AppendLine($"- [Full-text Markdown mirror]({MdUrl(Ui.Absolute(baseUrl, "/llms-full.txt"))}): every article's Markdown body in one file");
        sb.AppendLine($"- [RSS feed]({MdUrl(Ui.Absolute(baseUrl, "/rss"))}): newest articles");
        sb.AppendLine($"- [sitemap.xml]({MdUrl(Ui.Absolute(baseUrl, "/sitemap.xml"))}): URL list for crawlers");
        sb.AppendLine($"- [robots.txt]({MdUrl(Ui.Absolute(baseUrl, "/robots.txt"))}): crawler policy");
        sb.AppendLine($"- [AI resource manifest (ARD)]({MdUrl(Ui.Absolute(baseUrl, "/.well-known/ai-catalog.json"))}): machine-readable catalog of the site's agentic resources");
        sb.AppendLine($"- [Article API spec]({MdUrl(Ui.Absolute(baseUrl, "/openapi.json"))}): OpenAPI 3.0 for the token-authenticated publishing API");

        return sb.ToString();
    }

    /// <summary>Minimal but fully valid llms.txt (H1 included) — served when the database is slow or down.</summary>
    private string LlmsFallback(string? requestBaseUrl)
    {
        var baseUrl = ResolveBaseUrl(null, requestBaseUrl);
        var sb = new StringBuilder();
        sb.AppendLine("# Cms.Studio");
        sb.AppendLine();
        sb.AppendLine("> A lightweight blog / CMS publishing technical articles for humans and machines.");
        sb.AppendLine();
        sb.AppendLine("The full site index is generated at runtime; this minimal copy is served while the content database is unavailable.");
        sb.AppendLine();
        sb.AppendLine("## Key pages");
        sb.AppendLine();
        sb.AppendLine($"- [Home]({MdUrl(Ui.Absolute(baseUrl, "/"))})");
        sb.AppendLine($"- [Full-text Markdown mirror]({MdUrl(Ui.Absolute(baseUrl, "/llms-full.txt"))})");
        sb.AppendLine($"- [RSS feed]({MdUrl(Ui.Absolute(baseUrl, "/rss"))})");
        return sb.ToString();
    }

    // ---------- llms-full.txt ----------

    private async Task<string> BuildLlmsFullAsync(string? requestBaseUrl)
    {
        using var scope = _scopes.CreateScope();
        var sp = scope.ServiceProvider;
        var settings = sp.GetRequiredService<SettingService>();

        var siteTitle = SiteTitle(await settings.GetSiteTitleAsync());
        var description = await settings.GetSiteDescriptionAsync();
        var baseUrl = ResolveBaseUrl(await settings.GetBaseUrlAsync(), requestBaseUrl);
        var corpus = await sp.GetRequiredService<PostService>().GetMachineCorpusAsync(CorpusLimit);

        var sb = new StringBuilder();
        sb.AppendLine($"# {MdText(siteTitle)} — full content");
        sb.AppendLine();
        sb.AppendLine("> " + (string.IsNullOrWhiteSpace(description)
            ? $"Articles and guides published at {siteTitle}."
            : Clip(description, 300)));
        sb.AppendLine();

        foreach (var post in corpus)
        {
            sb.AppendLine("---");
            sb.AppendLine();
            sb.AppendLine($"## {MdText(post.Title)}");
            sb.AppendLine();
            var date = post.PublishedOnUtc?.ToString("yyyy-MM-dd");
            sb.AppendLine($"*{date ?? post.CreatedOnUtc.ToString("yyyy-MM-dd")} · {MdText(post.CategoryName)} · " +
                          $"[original]({MdUrl(Ui.Absolute(baseUrl, $"/blog/{post.Slug}"))})*");
            sb.AppendLine();
            sb.AppendLine(string.IsNullOrWhiteSpace(post.ContentMd) ? post.Summary : post.ContentMd);
            sb.AppendLine();
        }

        return sb.ToString();
    }

    private string LlmsFullFallback(string? requestBaseUrl)
    {
        var baseUrl = ResolveBaseUrl(null, requestBaseUrl);
        var sb = new StringBuilder();
        sb.AppendLine("# Cms.Studio — full content");
        sb.AppendLine();
        sb.AppendLine("> The article corpus is generated at runtime; this minimal copy is served while the content database is unavailable.");
        sb.AppendLine();
        sb.AppendLine($"Per-article Markdown stays available at {MdUrl(Ui.Absolute(baseUrl, "/blog/{slug}.md"))}.");
        return sb.ToString();
    }

    // ---------- ARD / AI-Catalog manifest ----------

    /// <summary>
    /// Manifest per the ARD 1.0 / AI Catalog catalog format: a <c>specVersion</c>, a <c>host</c>
    /// naming the publisher and an <c>entries</c> array. Each entry carries the catalog's five
    /// required fields (identifier, displayName, type, url, description) plus ARD's discovery
    /// term <c>representativeQueries</c>.
    /// </summary>
    private async Task<string> BuildCatalogAsync(string? requestBaseUrl)
    {
        using var scope = _scopes.CreateScope();
        var settings = scope.ServiceProvider.GetRequiredService<SettingService>();

        var siteTitle = SiteTitle(await settings.GetSiteTitleAsync());
        var baseUrl = ResolveBaseUrl(await settings.GetBaseUrlAsync(), requestBaseUrl);
        return CatalogJson(siteTitle, baseUrl);
    }

    private static string CatalogJson(string siteTitle, string baseUrl)
    {
        var host = HostOf(baseUrl);
        var publisher = UrnToken(host);

        var manifest = new CatalogManifest
        {
            SpecVersion = "1.0",
            Host = new CatalogHost { DisplayName = siteTitle, Identifier = host },
            Entries = new[]
            {
                new CatalogEntry
                {
                    Identifier = $"urn:air:{publisher}:api:articles",
                    DisplayName = "Article Publishing API",
                    Type = "application/openapi+json",
                    Url = Ui.Absolute(baseUrl, "/openapi.json"),
                    Description = "Token-authenticated REST API for AI agents and automations to publish articles " +
                                  "on this blog: list, create and update posts, discover categories, tags and series, " +
                                  "and upload images. Endpoints live under /api (for example /api/posts); send the API " +
                                  "token as Authorization: Bearer <token> or X-Api-Key: <token>. Rate limit: 60 requests per minute.",
                    RepresentativeQueries = new[]
                    {
                        "publish a new article to this blog programmatically",
                        "create a blog post with markdown and images via API",
                        "upload an image for a blog article",
                        "list or update published articles with a script"
                    }
                },
                new CatalogEntry
                {
                    Identifier = $"urn:air:{publisher}:knowledge:llms-txt",
                    DisplayName = "Site knowledge index (llms.txt)",
                    Type = "text/markdown",
                    Url = Ui.Absolute(baseUrl, "/llms.txt"),
                    Description = "Curated Markdown index of the site's articles, categories, series and key pages, " +
                                  "formatted for AI agents (llmstxt.org).",
                    RepresentativeQueries = new[]
                    {
                        "what articles does this site have",
                        "find the technical articles on this site",
                        "summarize what this site writes about"
                    }
                },
                new CatalogEntry
                {
                    Identifier = $"urn:air:{publisher}:knowledge:llms-full-txt",
                    DisplayName = "Site full-text corpus (llms-full.txt)",
                    Type = "text/markdown",
                    Url = Ui.Absolute(baseUrl, "/llms-full.txt"),
                    Description = "The complete article corpus in one Markdown file — every published article's " +
                                  "full body, newest first, with its canonical URL.",
                    RepresentativeQueries = new[]
                    {
                        "get the full text of every article on this site in markdown",
                        "download all articles of this blog for analysis"
                    }
                }
            }
        };

        return JsonSerializer.Serialize(manifest, JsonOptions);
    }

    // ---------- shared helpers ----------

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = true,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
        // The manifest is served as application/json (never embedded in HTML), so keeping
        // +, <, > and ' literal makes the document readable without any XSS surface.
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping
    };

    private static readonly Regex Whitespace = new(@"\s+", RegexOptions.Compiled);
    private static readonly Regex UrnUnsafe = new(@"[^a-z0-9.\-]", RegexOptions.Compiled);

    /// <summary>Site title with a non-empty fallback — llms.txt must always contain a real H1 header.</summary>
    private static string SiteTitle(string? title) =>
        string.IsNullOrWhiteSpace(title) ? "Cms.Studio" : Clean(title);

    private static string ResolveBaseUrl(string? setting, string? requestBaseUrl)
    {
        var candidate = string.IsNullOrWhiteSpace(setting) ? requestBaseUrl : setting;
        return string.IsNullOrWhiteSpace(candidate) ? "http://localhost" : candidate.Trim().TrimEnd('/');
    }

    private static string HostOf(string baseUrl)
    {
        var host = Uri.TryCreate(baseUrl, UriKind.Absolute, out var uri) ? uri.Host : baseUrl;
        host = host.ToLowerInvariant();
        return host.StartsWith("www.") ? host[4..] : host;
    }

    private static string UrnToken(string host) => UrnUnsafe.Replace(host, "");

    /// <summary>Collapse all whitespace runs so every list item stays on a single line.</summary>
    private static string Clean(string? text) => Whitespace.Replace(text ?? "", " ").Trim();

    private static string Clip(string? text, int max)
    {
        var s = Clean(text);
        if (s.Length <= max) return s;
        var cut = s[..max];
        var lastSpace = cut.LastIndexOf(' ');
        if (lastSpace > max / 2) cut = cut[..lastSpace];
        return cut.TrimEnd(' ', ',', ';', ':') + "…";
    }

    /// <summary>Escape the characters that would break a Markdown link label.</summary>
    private static string MdText(string? text) =>
        Clean(text).Replace("\\", "\\\\").Replace("[", "\\[").Replace("]", "\\]");

    private static string MdUrl(string url) =>
        url.Replace(" ", "%20").Replace("(", "%28").Replace(")", "%29");
}

// ---------- ARD / AI-Catalog manifest DTOs ----------

internal sealed class CatalogManifest
{
    [JsonPropertyName("specVersion")]
    public string SpecVersion { get; set; } = "1.0";

    [JsonPropertyName("host")]
    public CatalogHost Host { get; set; } = new();

    [JsonPropertyName("entries")]
    public CatalogEntry[] Entries { get; set; } = Array.Empty<CatalogEntry>();
}

internal sealed class CatalogHost
{
    [JsonPropertyName("displayName")]
    public string DisplayName { get; set; } = string.Empty;

    /// <summary>Domain identifier of the publisher, e.g. <c>example.com</c>.</summary>
    [JsonPropertyName("identifier")]
    public string Identifier { get; set; } = string.Empty;
}

internal sealed class CatalogEntry
{
    /// <summary>JSON-LD context seam (ARD §4.1) so generic JSON-LD tooling can expand the entry.</summary>
    [JsonPropertyName("@context")]
    public string Context { get; set; } = "https://agenticresourcediscovery.org/context/v1";

    /// <summary>Discovery handle, <c>urn:air:<publisher>:<name></c> (ARD Appendix C).</summary>
    [JsonPropertyName("identifier")]
    public string Identifier { get; set; } = string.Empty;

    [JsonPropertyName("displayName")]
    public string DisplayName { get; set; } = string.Empty;

    /// <summary>Artifact type as an IANA / community media type (ARD §3.3).</summary>
    [JsonPropertyName("type")]
    public string Type { get; set; } = string.Empty;

    [JsonPropertyName("url")]
    public string Url { get; set; } = string.Empty;

    [JsonPropertyName("description")]
    public string Description { get; set; } = string.Empty;

    /// <summary>Sample natural-language queries this resource can serve (ARD discovery signal).</summary>
    [JsonPropertyName("representativeQueries")]
    public string[]? RepresentativeQueries { get; set; }
}
