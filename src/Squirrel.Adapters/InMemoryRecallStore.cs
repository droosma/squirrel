using Squirrel.Core;

namespace Squirrel.Adapters;

/// <summary>
/// RecallStore adapter in process memory (D102, D103): term matching over the in-memory capture, content and
/// knowledge stores. It matches the same terms with the same weights as the PostgreSQL full-text search and keeps
/// the same deterministic order (docs/pipeline-contract.md "Recall store"). Thread-safe through the stores it reads.
/// </summary>
public sealed class InMemoryRecallStore(InMemoryCaptureStore items, InMemoryKnowledgeStore knowledge) : IRecallStore
{
    /// <summary>The three weight groups (docs/pipeline-contract.md "Recall store"): A weighs above B, B above C.
    /// A: item title, displayTitle and note, topic name, entity name and aliases. B: item summary and tags, claim
    /// text, topic description and digest. C: the text artifact.</summary>
    private const double WeightA = 1.0;

    private const double WeightB = 0.4;

    private const double WeightC = 0.2;

    /// <summary>The excerpt holds at most 200 characters (capture contract v9 "GET /api/recall").</summary>
    private const int MaxExcerptLength = 200;

    public async Task<RecallResult> SearchAsync(OwnerScope scope, RecallQuery query, CancellationToken cancellationToken)
    {
        var terms = RecallTerms.Parse(query.Text);
        if (terms.Required.Count == 0)
        {
            return new RecallResult([], [], [], []);
        }

        var rows = await ReadRowsAsync(scope, cancellationToken);
        var inScope = rows.ToDictionary(row => row.Item.Id, StringComparer.Ordinal);
        var snapshot = knowledge.Snapshot(new KnowledgeOwner(scope.Owner.Provider, scope.Owner.UserId));

        // The items an item-graph node links to: existing items of the scope, id ascending.
        var linkedItems = new Dictionary<string, List<string>>(StringComparer.Ordinal);
        foreach (var link in snapshot.Links)
        {
            if (link.Kind is not ("item-entity" or "item-topic") || !inScope.ContainsKey(link.FromId))
            {
                continue;
            }

            if (!linkedItems.TryGetValue(link.ToId, out var ids))
            {
                linkedItems[link.ToId] = ids = [];
            }

            if (!ids.Contains(link.FromId))
            {
                ids.Add(link.FromId);
            }
        }

        foreach (var ids in linkedItems.Values)
        {
            ids.Sort(StringComparer.Ordinal);
        }

        // Claims: the claim text is one group B field. A claim hit scores its source item at full value.
        var claimMatches = snapshot.Claims
            .Where(claim => inScope.ContainsKey(claim.ItemId) && terms.Matches(claim.Text))
            .Select(claim => new ClaimMatch(claim, terms.CoverDensity([(claim.Text, WeightB)]), terms.MatchField(claim.Text)))
            .OrderByDescending(match => match.Score)
            .ThenBy(match => match.Claim.Id, StringComparer.Ordinal)
            .ToList();

        // Entities: name and aliases are group A. The items linked to a hit take half its score.
        var entityMatches = snapshot.Entities
            .Select(entity => (Entity: entity, Hit: terms.MatchFields([entity.Name, ..entity.Aliases])))
            .Where(match => match.Hit.Matched)
            .Select(match => new RecallEntityHit(match.Entity.Id, match.Entity.Name, match.Entity.Type,
                linkedItems.GetValueOrDefault(match.Entity.Id) ?? [],
                terms.CoverDensity([(match.Entity.Name, WeightA), ..match.Entity.Aliases.Select(alias => ((string?)alias, WeightA))])))
            .OrderByDescending(hit => hit.Score)
            .ThenBy(hit => hit.Id, StringComparer.Ordinal)
            .ToList();

        // Topics: the name is group A, the description and digest are group B. The items linked to a hit take half its score.
        var topicMatches = snapshot.Topics
            .Select(topic => (Topic: topic, Hit: terms.MatchFields([topic.Name, topic.Description, topic.Digest])))
            .Where(match => match.Hit.Matched)
            .Select(match => new RecallTopicHit(match.Topic.Id, match.Topic.Name,
                linkedItems.GetValueOrDefault(match.Topic.Id)?.Count ?? 0,
                terms.CoverDensity([(match.Topic.Name, WeightA), (match.Topic.Description, WeightB), (match.Topic.Digest, WeightB)])))
            .OrderByDescending(hit => hit.Score)
            .ThenBy(hit => hit.Id, StringComparer.Ordinal)
            .ToList();

        var hits = new List<ScoredItem>();
        foreach (var row in rows)
        {
            var item = row.Item;
            if (terms.IsExcludedIn([item.Title, item.DisplayTitle, item.Note, item.Summary, row.Text, ..item.Tags]))
            {
                continue;
            }

            // The row matches when it satisfies a clause of the query over all of its fields.
            List<string?> ownFields = [item.Title, item.DisplayTitle, item.Note, item.Summary, row.Text, ..item.Tags];
            var ownMatch = terms.MatchFields(ownFields).Matched;

            var title = MatchTitle(terms, item.Title, item.DisplayTitle);
            var tags = MatchTags(terms, item.Tags);
            var fields = new List<(string Name, FieldHit Hit, string? Text)>
            {
                (RecallFields.Title, title.Hit, title.Text),
                (RecallFields.Note, terms.MatchAny(item.Note), item.Note),
                (RecallFields.Summary, terms.MatchAny(item.Summary), item.Summary),
                (RecallFields.Tags, tags.Hit, tags.Tag),
                (RecallFields.Text, terms.MatchAny(row.Text), row.Text),
            };

            // The row scores over all of its fields as one run of words, but only when the row itself matches.
            List<(string Name, FieldHit Hit, string? Text)> matched = ownMatch ? fields.Where(field => field.Hit.Matched).ToList() : [];
            var score = ownMatch
                ? terms.CoverDensity([(item.Title, WeightA), (item.DisplayTitle, WeightA), (item.Note, WeightA), (item.Summary, WeightB),
                    ..item.Tags.Select(tag => ((string?)tag, WeightB)), (row.Text, WeightC)])
                : 0;
            var matchedIn = matched.Select(field => field.Name).ToList();

            var itemClaims = claimMatches.Where(match => match.Claim.ItemId == item.Id).ToList();
            if (itemClaims.Count > 0)
            {
                score = Math.Max(score, itemClaims.Max(match => match.Score));
                matchedIn.Add(RecallFields.Claim);
            }

            var entityScore = entityMatches.Where(hit => hit.ItemIds.Contains(item.Id)).Select(hit => hit.Score).DefaultIfEmpty(0).Max() / 2;
            if (entityScore > 0)
            {
                score = Math.Max(score, entityScore);
                matchedIn.Add(RecallFields.Entity);
            }

            var topicScore = topicMatches.Where(hit => linkedItems.GetValueOrDefault(hit.Id)?.Contains(item.Id) == true)
                .Select(hit => hit.Score).DefaultIfEmpty(0).Max() / 2;
            if (topicScore > 0)
            {
                score = Math.Max(score, topicScore);
                matchedIn.Add(RecallFields.Topic);
            }

            if (score <= 0)
            {
                continue;
            }

            hits.Add(new ScoredItem(item, score, matchedIn, Excerpt(matched, itemClaims)));
        }

        return new RecallResult(
            hits.OrderByDescending(hit => hit.Score)
                .ThenByDescending(hit => hit.Item.CapturedAt, StringComparer.Ordinal)
                .ThenBy(hit => hit.Item.Id, StringComparer.Ordinal)
                .Take(query.Limit)
                .Select(hit => new RecallItemHit(hit.Item.Id, hit.Item.DisplayTitle ?? hit.Item.Title, hit.Item.SourceType, hit.Item.CapturedAt,
                    hit.Item.ArchivedAt is not null, hit.Score, hit.MatchedIn, hit.Excerpt)
                { Highlights = terms.Highlight(hit.Excerpt) })
                .ToList(),
            claimMatches.Take(query.Limit).Select(match => new RecallClaimHit(match.Claim.ItemId, match.Claim.Text, match.Score)).ToList(),
            entityMatches.Take(query.Limit).ToList(),
            topicMatches.Take(query.Limit).ToList());
    }

    /// <summary>Every item of the scope with its text artifact, paged through the capture store.</summary>
    private async Task<List<RecallRow>> ReadRowsAsync(OwnerScope scope, CancellationToken cancellationToken)
    {
        var rows = new List<RecallRow>();
        var query = new CaptureQuery([], [], null, CaptureQuery.MaxPageSize) { Archived = ArchivedFilter.All };
        while (true)
        {
            var page = await items.ListAsync(scope, query, cancellationToken);
            foreach (var item in page.Items)
            {
                rows.Add(new RecallRow(item, await items.ReadAsync(item.Id, Artifacts.Text, cancellationToken)));
            }

            if (page.ContinuationToken is null)
            {
                return rows;
            }

            query = query with { ContinuationToken = page.ContinuationToken };
        }
    }

    /// <summary>The title field: the title or the displayTitle, reported as one field. The first that holds a term feeds the excerpt.</summary>
    private static (FieldHit Hit, string? Text) MatchTitle(RecallTerms terms, string? title, string? displayTitle)
    {
        foreach (var text in new[] { title, displayTitle })
        {
            var hit = terms.MatchAny(text);
            if (hit.Matched)
            {
                return (hit, text);
            }
        }

        return (default, null);
    }

    /// <summary>The tags field: any term in any tag, a phrase within one tag. The first tag that holds a term feeds the excerpt.</summary>
    private static (FieldHit Hit, string? Tag) MatchTags(RecallTerms terms, IReadOnlyList<string> tags)
    {
        foreach (var candidate in tags)
        {
            var hit = terms.MatchAny(candidate);
            if (hit.Matched)
            {
                return (hit, candidate);
            }
        }

        return (default, null);
    }

    /// <summary>The excerpt of the first matched field with text, else of the highest claim, around its match and at most 200 characters.</summary>
    private static string? Excerpt(List<(string Name, FieldHit Hit, string? Text)> matched, List<ClaimMatch> claims)
    {
        foreach (var field in matched)
        {
            if (field.Text is { Length: > 0 } text)
            {
                return Window(text, field.Hit.Start, field.Hit.End);
            }
        }

        return claims.Count > 0 ? Window(claims[0].Claim.Text, claims[0].Hit.Start, claims[0].Hit.End) : null;
    }

    private static string? Window(string text, int? start, int? end)
    {
        var at = Math.Clamp(start ?? 0, 0, Math.Max(0, text.Length - 1));
        var to = Math.Clamp(end ?? at, at, text.Length);
        var from = Math.Max(0, at - MaxExcerptLength / 2);
        var length = Math.Min(MaxExcerptLength, text.Length - from);
        var window = text.Substring(from, length);
        var matchEnd = to - from;
        if (from > 0 && window.IndexOf(' ') is >= 0 and < MaxExcerptLength / 2)
        {
            var cut = window.IndexOf(' ') + 1;
            window = window[cut..];
            matchEnd -= cut;
        }

        if (from + length < text.Length)
        {
            // Trim the partial word at the end of the window, but never cut into the match.
            var lastSpace = window.LastIndexOf(' ');
            if (lastSpace >= matchEnd)
            {
                window = window[..lastSpace];
            }
        }

        return window.Trim();
    }

    private sealed record RecallRow(CaptureListItem Item, string? Text);

    private sealed record ClaimMatch(KnowledgeClaim Claim, double Score, FieldHit Hit);

    private sealed record ScoredItem(CaptureListItem Item, double Score, IReadOnlyList<string> MatchedIn, string? Excerpt);
}

/// <summary>The result of matching one field: whether it matched and where its first match starts and ends (exclusive) in the field text.</summary>
internal readonly record struct FieldHit(bool Matched, int? Start, int? End);

/// <summary>
/// A parsed recall query (capture contract v9 "GET /api/recall"): whitespace separates terms, a quoted phrase
/// matches as a phrase, <c>-term</c> excludes a term and the word <c>or</c> separates alternatives (it binds weaker
/// than the implicit AND, as in <c>websearch_to_tsquery</c>). The query is therefore a list of clauses, one of which
/// a row must satisfy. A clause without a term to match is dropped. Both recall adapters evaluate these clauses:
/// this one in code, the PostgreSQL one in SQL.
/// </summary>
internal sealed class RecallTerms
{
    private RecallTerms(IReadOnlyList<RecallClause> clauses)
    {
        Clauses = clauses;
        Required = [.. clauses.SelectMany(clause => clause.Required)];
    }

    /// <summary>The alternatives of the query: a row matches when it satisfies one of them.</summary>
    public IReadOnlyList<RecallClause> Clauses { get; }

    /// <summary>The terms to match of every clause: the terms a field is reported and excerpted for.</summary>
    public IReadOnlyList<RecallTerm> Required { get; }

    public static RecallTerms Parse(string text)
    {
        var clauses = new List<RecallClause>();
        var literals = new List<RecallLiteral>();
        var i = 0;
        while (i < text.Length)
        {
            if (char.IsWhiteSpace(text[i]))
            {
                i++;
                continue;
            }

            var negated = false;
            if (text[i] == '-')
            {
                negated = true;
                i++;
                if (i >= text.Length || char.IsWhiteSpace(text[i]))
                {
                    continue; // a lone dash is no term
                }
            }

            string word;
            bool phrase;
            if (text[i] == '"')
            {
                i++;
                var start = i;
                while (i < text.Length && text[i] != '"')
                {
                    i++;
                }

                word = text[start..i];
                phrase = true;
                if (i < text.Length)
                {
                    i++; // the closing quote; an open quote runs to the end of the text
                }
            }
            else
            {
                var start = i;
                while (i < text.Length && !char.IsWhiteSpace(text[i]))
                {
                    i++;
                }

                word = text[start..i];
                phrase = false;
            }

            if (!phrase && !negated && word.Equals("or", StringComparison.OrdinalIgnoreCase))
            {
                CloseClause();
                continue;
            }

            if (Tokenize(word).Count == 0)
            {
                continue; // a word or phrase without a letter or digit is no term
            }

            // The parser splits an unquoted word on its punctuation: one term per token.
            IReadOnlyList<RecallTerm> terms = phrase
                ? [new RecallTerm(word, true)]
                : [.. Tokenize(word).Select(token => new RecallTerm(token.Word, false))];
            var query = phrase || word.Equals("or", StringComparison.OrdinalIgnoreCase) ? $"\"{word}\"" : word.Replace('"', ' ');
            literals.Add(new RecallLiteral(query, negated, phrase, terms));
        }

        CloseClause();
        return new RecallTerms(clauses);

        void CloseClause()
        {
            if (literals.Any(literal => !literal.Negated))
            {
                clauses.Add(new RecallClause([.. literals]));
            }

            literals.Clear();
        }
    }

    /// <summary>The ranges of every occurrence of a term to match in the excerpt, overlapping ones joined. Both
    /// adapters mark their excerpts here (capture contract v12 "Highlight marks").</summary>
    public IReadOnlyList<RecallHighlight> Highlight(string? excerpt)
    {
        if (excerpt is null)
        {
            return [];
        }

        var tokens = Tokenize(excerpt);
        var spans = new List<RecallHighlight>();
        for (var at = 0; at < tokens.Count; at++)
        {
            foreach (var term in Required.Where(term => term.StartsAt(tokens, at)))
            {
                var last = tokens[at + term.Words.Count - 1];
                var start = tokens[at].Start;
                var end = last.Start + last.Word.Length;
                if (spans.Count > 0 && start < spans[^1].End)
                {
                    spans[^1] = spans[^1] with { End = Math.Max(spans[^1].End, end) };
                }
                else
                {
                    spans.Add(new RecallHighlight(start, end));
                }
            }
        }

        return spans;
    }

    /// <summary>
    /// The <c>ts_rank_cd</c> cover density of the weighted fields of one row (docs/pipeline-contract.md "Recall
    /// store"): each shortest span of words that holds every term of a clause adds the harmonic mean of the weights
    /// of its term occurrences, divided by 1 plus the number of other words in it.
    /// </summary>
    public double CoverDensity(IReadOnlyList<(string? Text, double Weight)> fields)
    {
        // The words that start a term, with their position in the run of all fields.
        var hits = new List<(int Position, double Weight, RecallTerm[] Terms)>();
        var position = 0;
        foreach (var (text, weight) in fields)
        {
            var tokens = Tokenize(text ?? "");
            for (var at = 0; at < tokens.Count; at++, position++)
            {
                RecallTerm[] found = [.. Required.Where(term => term.StartsAt(tokens, at))];
                if (found.Length > 0)
                {
                    hits.Add((position, weight, found));
                }
            }
        }

        var score = 0.0;
        var next = 0;
        while (true)
        {
            // The first hit from which on a clause is complete ends the cover; the latest start that keeps it
            // complete begins it.
            var seen = new HashSet<RecallTerm>();
            var end = next;
            while (end < hits.Count && !Completes(seen, hits[end].Terms))
            {
                end++;
            }

            if (end == hits.Count)
            {
                return score;
            }

            seen.Clear();
            var begin = end;
            while (!Completes(seen, hits[begin].Terms))
            {
                begin--;
            }

            var count = end - begin + 1;
            var others = hits[end].Position - hits[begin].Position - (end - begin);
            score += count / hits.GetRange(begin, count).Sum(hit => 1 / hit.Weight) / (1 + others);
            next = begin + 1;
        }

        bool Completes(HashSet<RecallTerm> seen, RecallTerm[] terms)
        {
            seen.UnionWith(terms);
            return Clauses.Any(clause => clause.Required.All(seen.Contains));
        }
    }

    /// <summary>True when the text satisfies a clause of the query.</summary>
    public bool Matches(string? text) => MatchFields([text]).Matched;

    /// <summary>The field hit for one text: null when there is no text.</summary>
    public FieldHit MatchField(string? text) => text is null ? default : MatchFields([text]);

    /// <summary>
    /// The field hit for one field holding any required term: a phrase still matches within the one field. The
    /// start and end are of the first term of the query the field holds.
    /// </summary>
    public FieldHit MatchAny(string? text)
    {
        if (text is null)
        {
            return default;
        }

        var tokens = Tokenize(text);
        foreach (var term in Required)
        {
            if (term.SpanIn(tokens) is { } span)
            {
                return new FieldHit(true, span.Start, span.End);
            }
        }

        return default;
    }

    /// <summary>
    /// The field hit for the fields of one row: some clause has every term to match in any field and no excluded
    /// term in any field, a phrase within one field. The start and end are of the first match found, in term order.
    /// </summary>
    public FieldHit MatchFields(IReadOnlyList<string?> fields)
    {
        var tokenized = TokenizeFields(fields);
        foreach (var clause in Clauses)
        {
            if (!clause.Excluded.Any(term => Find(term, tokenized) is not null)
                && clause.Required.All(term => Find(term, tokenized) is not null))
            {
                var match = Find(clause.Required.First(), tokenized)!.Value;
                return new FieldHit(true, match.Start, match.End);
            }
        }

        return default;
    }

    /// <summary>True when every clause has an excluded term in the fields: no alternative can answer the row, so a
    /// claim, entity or topic does not bring it back.</summary>
    public bool IsExcludedIn(IReadOnlyList<string?> fields)
    {
        var tokenized = TokenizeFields(fields);
        return Clauses.All(clause => clause.Excluded.Any(term => Find(term, tokenized) is not null));
    }

    private static List<IReadOnlyList<(string Word, int Start)>> TokenizeFields(IReadOnlyList<string?> fields) =>
        [.. fields.Where(field => field is { Length: > 0 }).Select(field => Tokenize(field!))];

    private static (int Start, int End)? Find(RecallTerm term, List<IReadOnlyList<(string Word, int Start)>> fields) =>
        fields.Select(term.SpanIn).FirstOrDefault(span => span is not null);

    /// <summary>The words of a text as (word, start offset) pairs: runs of letters and digits, as the simple full-text parser splits.</summary>
    internal static IReadOnlyList<(string Word, int Start)> Tokenize(string text)
    {
        var tokens = new List<(string Word, int Start)>();
        var start = -1;
        for (var i = 0; i <= text.Length; i++)
        {
            var isWord = i < text.Length && char.IsLetterOrDigit(text[i]);
            if (isWord && start < 0)
            {
                start = i;
            }
            else if (!isWord && start >= 0)
            {
                tokens.Add((text[start..i], start));
                start = -1;
            }
        }

        return tokens;
    }
}

/// <summary>One alternative of a query: the literals that must all hold together.</summary>
internal sealed record RecallClause(IReadOnlyList<RecallLiteral> Literals)
{
    public IEnumerable<RecallTerm> Required => Literals.Where(literal => !literal.Negated).SelectMany(literal => literal.Terms);

    public IEnumerable<RecallTerm> Excluded => Literals.Where(literal => literal.Negated).SelectMany(literal => literal.Terms);
}

/// <summary>One word or quoted phrase as typed, without its dash. <see cref="Query"/> is its text for
/// <c>websearch_to_tsquery</c>; <see cref="Terms"/> are the terms the in-memory adapter matches.</summary>
internal sealed record RecallLiteral(string Query, bool Negated, bool Phrase, IReadOnlyList<RecallTerm> Terms);

/// <summary>One query term: a word, or a quoted phrase whose words must stay together.</summary>
internal sealed record RecallTerm(string Text, bool Phrase)
{
    /// <summary>The words to match: the tokens of a phrase, the term itself for a word.</summary>
    public IReadOnlyList<string> Words => Phrase ? [.. RecallTerms.Tokenize(Text).Select(token => token.Word)] : [Text];

    /// <summary>True when the term matches at the token <paramref name="at"/>: a phrase from that token on.</summary>
    public bool StartsAt(IReadOnlyList<(string Word, int Start)> tokens, int at)
    {
        var words = Words;
        if (words.Count == 0 || at + words.Count > tokens.Count)
        {
            return false;
        }

        for (var i = 0; i < words.Count; i++)
        {
            if (!string.Equals(tokens[at + i].Word, words[i], StringComparison.OrdinalIgnoreCase))
            {
                return false;
            }
        }

        return true;
    }

    /// <summary>
    /// Where the term first matches in the tokens: the start and end offsets (exclusive) in the text, or null when
    /// it does not match.
    /// </summary>
    public (int Start, int End)? SpanIn(IReadOnlyList<(string Word, int Start)> tokens)
    {
        if (Phrase)
        {
            for (var i = 0; i < tokens.Count; i++)
            {
                if (StartsAt(tokens, i))
                {
                    var last = tokens[i + Words.Count - 1];
                    return (tokens[i].Start, last.Start + last.Word.Length);
                }
            }

            return null;
        }

        foreach (var (word, start) in tokens)
        {
            if (string.Equals(word, Text, StringComparison.OrdinalIgnoreCase))
            {
                return (start, start + word.Length);
            }
        }

        return null;
    }
}
