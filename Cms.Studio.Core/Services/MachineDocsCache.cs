using Microsoft.Extensions.Caching.Memory;

namespace Cms.Studio.Core.Services;

/// <summary>
/// Cache keys and invalidation for the machine discovery documents (llms.txt,
/// llms-full.txt and the ARD / AI-Catalog manifest).
///
/// The documents are generated from the site's content, so every content or settings
/// change drops them here and the next request rebuilds them immediately — instead of
/// serving a stale index until the TTL expires. On top of that, every program start
/// (deploy / update) re-warms them from the current database content via the warm-up
/// service in the web project.
/// </summary>
public static class MachineDocsCache
{
    public const string Llms = "machinedocs:llms";
    public const string LlmsFull = "machinedocs:llms-full";
    public const string AiCatalog = "machinedocs:catalog";

    private static long _generation;

    /// <summary>
    /// Bumped on every eviction. A generation that was captured when a build started and
    /// no longer matches when the build finishes means content changed mid-build, so the
    /// (now stale) result must not be written into the cache — the next request rebuilds.
    /// </summary>
    public static long Generation => Interlocked.Read(ref _generation);

    /// <summary>Drops all machine discovery documents (content or settings just changed).</summary>
    public static void Evict(IMemoryCache cache)
    {
        Interlocked.Increment(ref _generation);
        cache.Remove(Llms);
        cache.Remove(LlmsFull);
        cache.Remove(AiCatalog);
    }
}
