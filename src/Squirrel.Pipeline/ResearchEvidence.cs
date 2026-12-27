using System.Text.RegularExpressions;
using Squirrel.Core;

namespace Squirrel.Pipeline;

/// <summary>The sources of a research call, by the one evidence rule of runs and chat turns (docs/pipeline-contract.md "Research", "Evidence").</summary>
public sealed partial class ResearchEvidence(IKnowledgeStore knowledge, IRecallStore recall, ICaptureStore items, IContentStore content, OwnerPolicy owners)
{
    public const int MaxTopicItems = 30;
    public const int MaxRecallItems = 20;
    public const int MaxSummaryLength = 1000;
    public const int MaxClaims = 10;
    public const int MaxTotalLength = 80_000;

    /// <param name="research">The research; only items that its owner can see are read.</param>
    /// <param name="withRecall">A run also searches for items outside the topic. A chat turn does not.</param>
    /// <param name="ct">Cancels the reads.</param>
    /// <param name="turnQuestion">The question of a chat turn. An item that it names gets its text first, like one that the research question names.</param>
    public async Task<IReadOnlyList<ResearchSource>> ReadAsync(Research research, bool withRecall, CancellationToken ct, string? turnQuestion = null)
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
        var named = new List<bool>();
        string[] questions = [research.Question, turnQuestion ?? ""];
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
            named.Add(questions.Any(q => Names(q, item)));
        }

        // The texts come last, so a long text never pushes out the summary of a later item.
        var texts = new List<(int Index, string Start, int Length)>();
        for (var i = 0; i < sources.Count && left > 0; i++)
        {
            // Only the start that can fit stays in memory.
            if (await content.ReadAsync(sources[i].Id, Artifacts.Text, ct) is { Length: > 0 } text)
            {
                texts.Add((i, CaptureValidator.Truncate(text, MaxTotalLength)!, text.Length));
            }
        }

        foreach (var group in new[] { true, false })
        {
            // The shortest first: what it does not use of an equal share goes to the longer ones.
            var shortestFirst = texts.Where(t => named[t.Index] == group).OrderBy(t => t.Length).ToList();
            for (var i = 0; i < shortestFirst.Count; i++)
            {
                var (index, start, length) = shortestFirst[i];
                var share = Math.Min(start.Length, left / (shortestFirst.Count - i));
                var cut = share == 0 ? "" : CaptureValidator.Truncate(start, share)!;
                left -= cut.Length;
                sources[index] = sources[index] with
                {
                    Text = cut.Length == 0 ? null : cut,
                    TextCut = cut.Length == length ? null : $"only the first {cut.Length} of {length} characters are here",
                };
            }
        }

        return sources;
    }

    /// <summary>The question holds the address of the item, or the words of its title in their order.</summary>
    private static bool Names(string question, CaptureItem item)
    {
        var address = Scheme().Replace(item.Url ?? "", "").TrimEnd('/');
        if (address.Length > 0 && Regex.IsMatch(question, $@"(?<![\w\-.])(?:www\.)?{Regex.Escape(address)}/?(?![\w\-/%=&#]|[.?]\w)",
            RegexOptions.IgnoreCase | RegexOptions.CultureInvariant))
        {
            return true;
        }

        var asked = $" {string.Join(' ', Words(question))} ";
        foreach (var title in new[] { item.DisplayTitle, item.Title })
        {
            // A title often ends with the name of its site, which a question does not repeat.
            var main = TitleSeparator().Split(title ?? "").Select(Words).MaxBy(words => words.Count)!;
            // One word is too common to name an item.
            if (main.Count > 1 && asked.Contains($" {string.Join(' ', main)} ", StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
        }

        return false;
    }

    private static List<string> Words(string text) => Word().Matches(text).Select(m => m.Value).ToList();

    [GeneratedRegex(@"^https?://(www\.)?", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex Scheme();

    [GeneratedRegex(@"\s+[|·—–-]\s+")]
    private static partial Regex TitleSeparator();

    [GeneratedRegex(@"[\p{L}\p{M}\p{Nd}]+")]
    private static partial Regex Word();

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
