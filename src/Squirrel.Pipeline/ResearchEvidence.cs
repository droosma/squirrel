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
    private const int MinTitleStart = 4;
    private const int MinTellingWords = 2;

    /// <param name="research">The research; only items that its owner can see are read.</param>
    /// <param name="withRecall">A run also searches for items outside the topic. A chat turn does not.</param>
    /// <param name="ct">Cancels the reads.</param>
    /// <param name="turnQuestion">The question of a chat turn. An item that it names gets its text first, like one that the research question names.</param>
    public async Task<IReadOnlyList<ResearchSource>> ReadAsync(Research research, bool withRecall, CancellationToken ct, string? turnQuestion = null)
    {
        var scope = owners.ScopeFor(new CallerIdentity(research.Owner.Provider, research.Owner.UserId, null));
        var chosen = await TopicItemsAsync(research, scope, ct);
        var topicCount = chosen.Count;
        if (withRecall)
        {
            chosen.AddRange(await RecallItemsAsync(research.Question, scope, chosen.Select(i => i.Id).ToHashSet(StringComparer.Ordinal), ct));
        }

        string[] questions = [research.Question, turnQuestion ?? ""];
        var byAddress = new bool[chosen.Count];
        var byWords = new string?[chosen.Count];
        for (var i = 0; i < chosen.Count; i++)
        {
            string?[] titles = [chosen[i].DisplayTitle, chosen[i].Title, await content.ReadAsync(chosen[i].Id, Artifacts.Title, ct)];
            byAddress[i] = questions.Any(q => HoldsAddress(q, chosen[i].Url));
            byWords[i] = questions.Select(q => TitleWordsIn(q, titles)).MaxBy(words => words?.Length ?? 0);
        }

        // Title words that are only a piece of the longer words of another item do not count. An address always counts.
        var named = byWords.Select((n, i) => byAddress[i]
            || (n is not null && !byWords.Any(other => other is not null && other.Length > n.Length && other.Contains(n, StringComparison.Ordinal)))).ToArray();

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

        // By the index of the item, so the order of the sources does not depend on the order in which they get room.
        var sources = new ResearchSource?[chosen.Count];

        async Task AddHeadsAsync(IEnumerable<int> indexes)
        {
            foreach (var i in indexes)
            {
                var item = chosen[i];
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

                sources[i] = new ResearchSource(item.Id, title, summary, claims, null);
            }
        }

        async Task AddTextsAsync(IEnumerable<int> indexes)
        {
            var texts = new List<(int Index, string Start, int Length)>();
            foreach (var i in indexes.Where(i => sources[i] is not null))
            {
                // Only the start that can fit stays in memory.
                if (await content.ReadAsync(chosen[i].Id, Artifacts.Text, ct) is { Length: > 0 } text)
                {
                    texts.Add((i, CaptureValidator.Truncate(text, MaxTotalLength)!, text.Length));
                }
            }

            // The shortest first: what it does not use of an equal share goes to the longer ones.
            var shortestFirst = texts.OrderBy(t => t.Length).ToList();
            for (var n = 0; n < shortestFirst.Count; n++)
            {
                var (index, start, length) = shortestFirst[n];
                var share = Math.Min(start.Length, left / (shortestFirst.Count - n));
                var cut = share == 0 ? "" : CaptureValidator.Truncate(start, share)!;
                left -= cut.Length;
                sources[index] = sources[index]! with
                {
                    Text = cut.Length == 0 ? null : cut,
                    TextCut = cut.Length == length ? null : $"only the first {cut.Length} of {length} characters are here",
                };
            }
        }

        var all = Enumerable.Range(0, chosen.Count).ToList();
        var first = all.Where(i => named[i]).ToList();
        var topic = all.Where(i => !named[i] && i < topicCount).ToList();
        var outside = all.Where(i => !named[i] && i >= topicCount).ToList();

        await AddHeadsAsync(first.Concat(topic));
        await AddTextsAsync(first);
        await AddTextsAsync(topic);
        await AddHeadsAsync(outside);
        await AddTextsAsync(outside);

        var single = first.Count == 1 ? sources[first[0]]?.Id : null;
        return sources.OfType<ResearchSource>().Select(s => s.Id == single ? s with { NamedByQuestion = true } : s).ToList();
    }

    private static bool HoldsAddress(string question, string? url)
    {
        var address = Scheme().Replace(url ?? "", "").TrimEnd('/');
        return address.Length > 0 && Regex.IsMatch(question, $@"(?<![\w\-.])(?:www\.)?{Regex.Escape(address)}/?(?![\w\-/%=&#]|[.?]\w)",
            RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
    }

    /// <summary>
    /// The longest words of one of the titles that the question holds, with a space at each end. Those are a whole part of a title or its first
    /// words. Null when the question holds none that name the item.
    /// </summary>
    private static string? TitleWordsIn(string question, IEnumerable<string?> titles)
    {
        var asked = Phrase(Words(question));
        bool Asked(IEnumerable<string> words) => asked.Contains(Phrase(words), StringComparison.Ordinal);

        var found = new List<string>();
        foreach (var title in titles)
        {
            var parts = TitleSeparator().Split(title ?? "").Select(Words).Where(part => part.Count > 0).ToList();
            var missing = parts.Where(part => !Asked(part)).Select(part => part.Count).DefaultIfEmpty(0).Max();
            // One word is too common to name an item, and so are two words of a title that the question holds only in part.
            var shortest = missing == 0 ? 2 : 3;
            found.AddRange(parts.Where(part => part.Count >= shortest && part.Count > missing && Asked(part)).Select(Phrase));

            var start = Words(title ?? "").Take(MinTitleStart).ToList();
            if (start.Count == MinTitleStart && start.Count(Telling) >= MinTellingWords && Asked(start))
            {
                found.Add(Phrase(start));
            }
        }

        return found.MaxBy(phrase => phrase.Length);
    }

    private static string Phrase(IEnumerable<string> words) => $" {string.Join(' ', words).ToLowerInvariant()} ";

    /// <summary>A word that says what a title is about, and not only how a question starts.</summary>
    private static bool Telling(string word) => word.ToLowerInvariant() is var lower && !AskAnswerJob.StopWords.Contains(lower) && lower is not ("best" or "way");

    private static List<string> Words(string text) => Word().Matches(text).Select(m => m.Value).ToList();

    [GeneratedRegex(@"^https?://(www\.)?", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex Scheme();

    [GeneratedRegex(@"\s+[|·—–/-]\s+|:\s+")]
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
