namespace Cms.Studio.Web.Infrastructure;

/// <summary>
/// Host normalization: the site lives on the apex domain (e.g. https://techbeggar.com).
/// Serving the same pages on both the apex and the www. host splits Google's indexing
/// between two identical copies — whichever variant gets indexed first leaves the other
/// one out ("Duplicate, submitted URL not selected as canonical"). Every www. request is
/// 301'd to the apex host before anything else runs, so static files, feeds, Markdown
/// mirrors and article pages all consolidate onto a single host.
/// </summary>
public class CanonicalHostMiddleware
{
    private const string WwwPrefix = "www.";

    private readonly RequestDelegate _next;

    public CanonicalHostMiddleware(RequestDelegate next) => _next = next;

    public async Task InvokeAsync(HttpContext context)
    {
        var host = context.Request.Host; // HostString: host name + optional port
        if (!host.Host.StartsWith(WwwPrefix, StringComparison.OrdinalIgnoreCase))
        {
            await _next(context);
            return;
        }

        // Always https: the site is HSTS-prefloaded (max-age=15552000) and serves no plain
        // http content, so this is the final URL — one hop, no redirect chain.
        // Path, query string and (in local dev) the port are preserved.
        var apex = host.Host[WwwPrefix.Length..] + (host.Port is int port ? $":{port}" : "");
        var target = $"https://{apex}{context.Request.PathBase}{context.Request.Path}{context.Request.QueryString}";
        context.Response.Redirect(target, permanent: true); // 301 — passes full signal to the apex URL
    }
}
