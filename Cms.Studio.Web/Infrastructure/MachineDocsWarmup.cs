namespace Cms.Studio.Web.Infrastructure;

/// <summary>
/// Pre-builds the machine discovery documents (llms.txt, llms-full.txt, ARD manifest) shortly
/// after startup. Lighthouse's Agent Discoverability audits fetch these files with a short
/// timeout, so serving the very first fetch from a warm cache keeps that request instant.
/// Best-effort: a failure here is logged and the endpoints still answer with their fallbacks.
/// </summary>
public class MachineDocsWarmup : BackgroundService
{
    /// <summary>Give DbInitializer / first-run seeding a moment before warming the cache.</summary>
    private static readonly TimeSpan WarmupDelay = TimeSpan.FromSeconds(2);

    private readonly MachineDocsService _docs;
    private readonly ILogger<MachineDocsWarmup> _log;

    public MachineDocsWarmup(MachineDocsService docs, ILogger<MachineDocsWarmup> log)
    {
        _docs = docs;
        _log = log;
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        try
        {
            await Task.Delay(WarmupDelay, stoppingToken);
            await _docs.GetLlmsTxtAsync(null);
            await _docs.GetAiCatalogAsync(null);
            await _docs.GetLlmsFullAsync(null);
            _log.LogInformation("Machine discovery documents warmed up: /llms.txt, /llms-full.txt, /.well-known/ai-catalog.json");
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
        {
            // normal shutdown
        }
        catch (Exception ex)
        {
            _log.LogWarning(ex, "Machine discovery document warm-up failed; the endpoints still serve their fallbacks.");
        }
    }
}
