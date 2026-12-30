using Microsoft.Extensions.Logging;
using Squirrel.Core;

namespace Squirrel.Pipeline;

/// <summary>
/// The job <c>reading-backfill</c> (docs/pipeline-contract.md "Reading version"): makes the reading version of each saved <c>web</c> item from its
/// stored page, without a request to the site. It writes the artifact <c>reading</c> only.
/// </summary>
public sealed class ReadingBackfillJob(ICaptureStore captures, IContentStore content, ReadabilityExtract extract, ILogger<ReadingBackfillJob> logger) : IKindJob
{
    public string Kind => JobKinds.ReadingBackfill;

    public async Task<KindJobResult> RunAsync(ProcessingMessage message, bool finalAttempt, CancellationToken cancellationToken)
    {
        var made = 0;
        await foreach (var item in MissingAsync(cancellationToken))
        {
            try
            {
                if (await MakeAsync(item, cancellationToken))
                {
                    made++;
                }
            }
            catch (Exception ex) when (!cancellationToken.IsCancellationRequested)
            {
                logger.LogWarning(ex, "{ItemId}: the reading version could not be made; the next start tries again.", item.Id);
            }
        }

        logger.LogInformation("Reading versions made for {Count} saved items.", made);
        return KindJobResult.Done;
    }

    /// <summary>True when a saved item has a page and no reading version.</summary>
    public async Task<bool> HasWorkAsync(CancellationToken cancellationToken)
    {
        await foreach (var _ in MissingAsync(cancellationToken))
        {
            return true;
        }

        return false;
    }

    private async IAsyncEnumerable<CaptureItem> MissingAsync([System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken cancellationToken)
    {
        var query = new CaptureQuery([], [], null, CaptureQuery.MaxPageSize) { Archived = ArchivedFilter.All };
        do
        {
            var page = await captures.ListAsync(query, cancellationToken);
            foreach (var item in page.Items.Where(i => Takes(i.SourceType, i.Status)))
            {
                if (await IsMissingAsync(item.Id, cancellationToken)
                    && await content.ReadAsync(item.Id, Artifacts.Html, cancellationToken) is not null
                    && await captures.GetAsync(item.Id, cancellationToken) is { } stored && Takes(stored.SourceType, stored.Status))
                {
                    yield return stored;
                }
            }

            query = query with { ContinuationToken = page.ContinuationToken };
        }
        while (query.ContinuationToken is not null);
    }

    private static bool Takes(string sourceType, string status) =>
        sourceType == SourceTypes.Web && status is not (CaptureStatus.Captured or CaptureStatus.Processing);

    // An empty value is what a failed run leaves instead of an older reading version.
    private async Task<bool> IsMissingAsync(string itemId, CancellationToken cancellationToken) =>
        string.IsNullOrEmpty(await content.ReadAsync(itemId, Artifacts.Reading, cancellationToken));

    private async Task<bool> MakeAsync(CaptureItem item, CancellationToken cancellationToken)
    {
        var context = new PipelineContext(item);
        foreach (var name in extract.Inputs)
        {
            if (await content.ReadAsync(item.Id, name, cancellationToken) is not { } value)
            {
                return false;
            }

            context.Set(name, value);
        }

        var outcome = await extract.RunAsync(context, cancellationToken);
        if (context.Get(Artifacts.Reading) is not { Length: > 0 } reading)
        {
            logger.LogWarning("{ItemId}: the reading version could not be made: {Error}", item.Id,
                (string?)outcome.Result!["reading"]?["error"] ?? outcome.Error);
            return false;
        }

        // A run can have started, or stored its own reading version, while the page was parsed.
        return await captures.GetAsync(item.Id, cancellationToken) is { } now && Takes(now.SourceType, now.Status)
            && await IsMissingAsync(item.Id, cancellationToken)
            && await content.SaveAsync(item.Id, Artifacts.Reading, reading, cancellationToken);
    }
}
