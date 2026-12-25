using Squirrel.Core;

namespace Squirrel.Pipeline;

/// <summary>The sources of a research call, by the one evidence rule of runs and chat turns (docs/pipeline-contract.md "Research", "Evidence").</summary>
public sealed class ResearchEvidence(IKnowledgeStore knowledge, IRecallStore recall, ICaptureStore items, IContentStore content, OwnerPolicy owners)
{
    public const int MaxTopicItems = 30;
    public const int MaxRecallItems = 20;
    public const int MaxSummaryLength = 1000;
    public const int MaxClaims = 10;
    public const int MaxTextLength = 3000;
    public const int MaxTotalLength = 80_000;

    /// <param name="research">The research; only items that its owner can see are read.</param>
    /// <param name="withRecall">A run also searches for items outside the topic. A chat turn does not.</param>
    /// <param name="ct">Cancels the reads.</param>
    public async Task<IReadOnlyList<ResearchSource>> ReadAsync(Research research, bool withRecall, CancellationToken ct)
    {
        var scope = owners.ScopeFor(new CallerIdentity(research.Owner.Provider, research.Owner.UserId, null));
        var chosen = await TopicItemsAsync(research, scope, ct);
        if (withRecall)
        {
            chosen.AddRange(await RecallItemsAsync(research.Question, scope, chosen.Select(i => i.Id).ToHashSet(StringComparer.Ordinal), ct));
        }

        var left = MaxTotalLength;
        string? Cut(string? value)
        {
            if (string.IsNullOrEmpty(value) || left == 0)
            {
                return null;
            }

            var cut = CaptureValidator.Truncate(value, left)!;
            left -= cut.Length;
            return cut.Length == 0 ? null : cut;
        }

        var sources = new List<ResearchSource>();
        foreach (var item in chosen)
        {
            var title = item.DisplayTitle ?? item.Title ?? item.Url;
            if (title.Length > left)
            {
                continue;
            }

            left -= title.Length;
            var summary = Cut(CaptureValidator.Truncate(item.Summary, MaxSummaryLength));
            var claims = new List<string>();
            foreach (var claim in (await knowledge.ListClaimsAsync(research.Owner, item.Id, ct)).Take(MaxClaims))
            {
                if (Cut(claim.Text) is { } text)
                {
                    claims.Add(text);
                }
            }

            sources.Add(new ResearchSource(item.Id, title, summary, claims, null));
        }

        // The texts come last, so a long text never pushes out the summary of a later item.
        for (var i = 0; i < sources.Count && left > 0; i++)
        {
            var text = await content.ReadAsync(sources[i].Id, Artifacts.Text, ct);
            sources[i] = sources[i] with { Text = Cut(CaptureValidator.Truncate(text, MaxTextLength)) };
        }

        return sources;
    }

    private async Task<List<CaptureItem>> TopicItemsAsync(Research research, OwnerScope scope, CancellationToken ct)
    {
        var linked = (await knowledge.ListItemsAfterAsync(research.Owner, research.TopicId, null, ct))
            .OrderByDescending(i => i.CapturedAt, StringComparer.Ordinal)
            .ThenBy(i => i.Id, StringComparer.Ordinal);
        var visible = new List<CaptureItem>();
        foreach (var candidate in linked)
        {
            if (visible.Count == MaxTopicItems)
            {
                break;
            }

            if (await items.GetAsync(scope, candidate.Id, ct) is { } item)
            {
                visible.Add(item);
            }
        }

        return visible;
    }

    private async Task<List<CaptureItem>> RecallItemsAsync(string question, OwnerScope scope, HashSet<string> known, CancellationToken ct)
    {
        var found = new List<CaptureItem>();
        var query = AskAnswerJob.SearchText(question);
        if (query.Length == 0)
        {
            return found;
        }

        foreach (var hit in (await recall.SearchAsync(scope, new RecallQuery(query, MaxRecallItems), ct)).Items)
        {
            if (!known.Contains(hit.Id) && await items.GetAsync(scope, hit.Id, ct) is { } item)
            {
                found.Add(item);
            }
        }

        return found;
    }
}
