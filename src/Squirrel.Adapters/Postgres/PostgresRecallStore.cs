using Microsoft.EntityFrameworkCore;
using Squirrel.Core;

namespace Squirrel.Adapters.Postgres;

/// <summary>
/// RecallStore adapter: PostgreSQL full-text search (D102, D103, docs/pipeline-contract.md "Recall store"). The
/// migration <c>RecallSearch</c> adds the weighted <c>tsvector</c> columns and the GIN indexes this adapter queries;
/// the columns are not mapped in the model, so every read here is raw SQL with parameters. The query is
/// <c>websearch_to_tsquery('simple', q)</c>, the rank is one <c>ts_rank_cd</c> over the weighted vector of the row,
/// the excerpt is <c>ts_headline</c> at most 200 characters. The weights (A above B above C), the graph expansion
/// (entities and topics at half the hit's score, claims at full value) and the order (score descending, then
/// capturedAt descending, then id ascending) match the in-memory adapter, so every adapter passes the shared suite.
/// </summary>
public sealed class PostgresRecallStore(IDbContextFactory<SquirrelDbContext> contexts) : IRecallStore
{
    private const string HeadlineOptions = "MaxFragments=1,MaxWords=30";

    /// <summary>The excerpt holds at most 200 characters (capture contract v9 "GET /api/recall").</summary>
    private const int MaxExcerptLength = 200;

    public async Task<RecallResult> SearchAsync(OwnerScope scope, RecallQuery query, CancellationToken cancellationToken)
    {
        // A query with no term to match (only punctuation, or only negated terms) answers no group.
        var terms = RecallTerms.Parse(query.Text);
        if (terms.Required.Count == 0)
        {
            return new RecallResult([], [], [], []);
        }

        await using var db = await contexts.CreateDbContextAsync(cancellationToken);

        // Items: the item fields (A and B) and the text artifact (C) are two GIN queries over the same weighted
        // vector; an item that matches both keeps the one row of the first query.
        var rows = new Dictionary<string, RecallItemRow>(StringComparer.Ordinal);
        foreach (var row in await db.Database.SqlQuery<RecallItemRow>(ItemFieldsQuery(scope, query)).ToListAsync(cancellationToken))
        {
            rows[row.Id] = row;
        }

        foreach (var row in await db.Database.SqlQuery<RecallItemRow>(ItemTextQuery(scope, query)).ToListAsync(cancellationToken))
        {
            rows.TryAdd(row.Id, row);
        }

        // Claims: a claim hit scores its source item at the claim's score (an item keeps its highest score).
        var claims = new List<RecallClaimHit>();
        var claimScore = new Dictionary<string, double>(StringComparer.Ordinal);
        var claimExcerpt = new Dictionary<string, string?>(StringComparer.Ordinal);
        foreach (var row in await db.Database.SqlQuery<RecallClaimRow>(ClaimsQuery(scope, query)).ToListAsync(cancellationToken))
        {
            claims.Add(new RecallClaimHit(row.ItemId, row.Text, row.Score));
            claimScore.TryAdd(row.ItemId, row.Score); // the claims come in score order: the first is the item's highest
            claimExcerpt.TryAdd(row.ItemId, row.Excerpt);
        }

        // Entities: an entity hit scores the items linked to it at half its score.
        var entities = new List<RecallEntityHit>();
        var entityScore = new Dictionary<string, double>(StringComparer.Ordinal);
        foreach (var row in await db.Database.SqlQuery<RecallEntityRow>(EntitiesQuery(scope, query)).ToListAsync(cancellationToken))
        {
            entities.Add(new RecallEntityHit(row.Id, row.Name, row.Type, row.ItemIds, row.Score));
            foreach (var itemId in row.ItemIds)
            {
                entityScore[itemId] = Math.Max(entityScore.GetValueOrDefault(itemId), row.Score / 2);
            }
        }

        // Topics: as entities; the hit carries the number of items it holds.
        var topics = new List<RecallTopicHit>();
        var topicScore = new Dictionary<string, double>(StringComparer.Ordinal);
        foreach (var row in await db.Database.SqlQuery<RecallTopicRow>(TopicsQuery(scope, query)).ToListAsync(cancellationToken))
        {
            topics.Add(new RecallTopicHit(row.Id, row.Name, row.ItemIds.Length, row.Score));
            foreach (var itemId in row.ItemIds)
            {
                topicScore[itemId] = Math.Max(topicScore.GetValueOrDefault(itemId), row.Score / 2);
            }
        }

        // An item that only a claim, an entity or a topic found still answers, at the score it receives.
        var candidates = rows.Keys.ToHashSet(StringComparer.Ordinal);
        candidates.UnionWith(claimScore.Keys);
        candidates.UnionWith(entityScore.Keys);
        candidates.UnionWith(topicScore.Keys);
        var missing = candidates.Except(rows.Keys, StringComparer.Ordinal).ToArray();
        if (missing.Length > 0)
        {
            foreach (var row in await db.Database.SqlQuery<RecallGraphItemRow>(GraphItemQuery(scope, missing)).ToListAsync(cancellationToken))
            {
                rows[row.Id] = new RecallItemRow { Id = row.Id, Title = row.Title, SourceType = row.SourceType, CapturedAt = row.CapturedAt, ArchivedAt = row.ArchivedAt };
            }
        }

        var hits = new List<RecallItemHit>();
        foreach (var id in candidates)
        {
            if (!rows.TryGetValue(id, out var row))
            {
                continue; // the item is out of the scope (a claim or link of another owner's item)
            }

            var matchedIn = OwnFields(terms, row);
            if (claimScore.ContainsKey(id))
            {
                matchedIn.Add(RecallFields.Claim);
            }

            if (entityScore.ContainsKey(id))
            {
                matchedIn.Add(RecallFields.Entity);
            }

            if (topicScore.ContainsKey(id))
            {
                matchedIn.Add(RecallFields.Topic);
            }

            var score = row.Score;
            if (claimScore.TryGetValue(id, out var claim))
            {
                score = Math.Max(score, claim);
            }

            if (entityScore.TryGetValue(id, out var entity))
            {
                score = Math.Max(score, entity);
            }

            if (topicScore.TryGetValue(id, out var topic))
            {
                score = Math.Max(score, topic);
            }

            if (score <= 0)
            {
                continue;
            }

            hits.Add(new RecallItemHit(row.Id, row.Title, row.SourceType, CaptureValidator.FormatTimestamp(row.CapturedAt),
                row.ArchivedAt is not null, score, matchedIn, ClipExcerpt(row.Excerpt) ?? (claimExcerpt.TryGetValue(id, out var excerpt) ? ClipExcerpt(excerpt) : null)));
        }

        return new RecallResult(
            hits.OrderByDescending(hit => hit.Score)
                .ThenByDescending(hit => hit.CapturedAt, StringComparer.Ordinal)
                .ThenBy(hit => hit.Id, StringComparer.Ordinal)
                .Take(query.Limit)
                .ToList(),
            claims,
            entities,
            topics);
    }

    /// <summary>
    /// The EXPLAIN of the item-fields query, with the same parameters the search runs (the #469 proof: the item query
    /// uses the GIN index on captures.search).
    /// </summary>
    internal async Task<IReadOnlyList<string>> ExplainItemQueryAsync(OwnerScope scope, RecallQuery query, CancellationToken cancellationToken)
    {
        await using var db = await contexts.CreateDbContextAsync(cancellationToken);
        var select = ItemFieldsQuery(scope, query);
        return await db.Database.SqlQuery<string>(new PrefixedQuery("EXPLAIN ", select)).ToListAsync(cancellationToken);
    }

    /// <summary>A <see cref="FormattableString"/> that prefixes a fixed SQL keyword to another one: the EXPLAIN of
    /// the item query keeps every value of the inner query a parameter (the analyzer cannot see through the prefix).</summary>
    private sealed class PrefixedQuery(string prefix, FormattableString inner) : FormattableString
    {
        public override string Format => prefix + inner.Format;

        public override object?[] GetArguments() => inner.GetArguments();

        public override int ArgumentCount => inner.ArgumentCount;

        public override object? GetArgument(int index) => inner.GetArgument(index);

        public override string ToString(IFormatProvider? provider) => string.Format(provider, Format, GetArguments());
    }

    /// <summary>
    /// The fields of the row that hold a term of the query, in the contract's order. A displayTitle match is the
    /// title field; the terms of the query are matched as the in-memory adapter matches them (any term, a phrase
    /// within one field).
    /// </summary>
    private static List<string> OwnFields(RecallTerms terms, RecallItemRow row)
    {
        var fields = new List<string>();
        if (terms.MatchAny(row.Title).Matched || terms.MatchAny(row.DisplayTitle).Matched)
        {
            fields.Add(RecallFields.Title);
        }

        if (terms.MatchAny(row.Note).Matched)
        {
            fields.Add(RecallFields.Note);
        }

        if (terms.MatchAny(row.Summary).Matched)
        {
            fields.Add(RecallFields.Summary);
        }

        if (row.Tags is { } tags && tags.Any(tag => terms.MatchAny(tag).Matched))
        {
            fields.Add(RecallFields.Tags);
        }

        if (terms.MatchAny(row.Text).Matched)
        {
            fields.Add(RecallFields.Text);
        }

        return fields;
    }

    /// <summary>The ts_headline excerpt without its highlight tags, at most 200 characters.</summary>
    private static string? ClipExcerpt(string? headline)
    {
        if (headline is null)
        {
            return null;
        }

        var text = headline.Replace("<b>", "").Replace("</b>", "").Trim();
        return text.Length <= MaxExcerptLength ? text : text[..MaxExcerptLength].Trim();
    }

    /// <summary>
    /// The item query over the item fields: the captures row with its text artifact joined in, so the rank is one
    /// ts_rank_cd over the weighted vector of the whole row. The GIN index on captures.search serves the match.
    /// </summary>
    private static FormattableString ItemFieldsQuery(OwnerScope scope, RecallQuery query) =>
        $"""
        SELECT c.id AS id, c.title AS title, c.display_title AS display_title, c.note AS note, c.summary AS summary,
               c.tags AS tags, c.source_type AS source_type, c.captured_at AS captured_at, c.archived_at AS archived_at,
               cc.text AS text,
               ts_rank_cd(c.search || COALESCE(cc.search, ''::tsvector), q.tsq) AS score,
               ts_headline('simple',
                           COALESCE(c.title, '') || ' ' || COALESCE(c.display_title, '') || ' ' || COALESCE(c.note, '') || ' '
                           || COALESCE(c.summary, '') || ' ' || array_to_string(c.tags, ' ') || ' ' || COALESCE(cc.text, ''),
                           q.tsq, {HeadlineOptions}) AS excerpt
        FROM captures c
        LEFT JOIN capture_contents cc ON cc.item_id = c.id AND cc.name = 'text'
        CROSS JOIN LATERAL (SELECT websearch_to_tsquery('simple', {query.Text}) AS tsq) q
        WHERE ((c.owner_provider = {scope.Owner.Provider} AND c.owner_user_id = {scope.Owner.UserId}) OR ({scope.IncludeUnowned} AND c.owner_provider IS NULL))
          AND c.search @@ q.tsq
        ORDER BY score DESC, c.captured_at DESC, c.id COLLATE "C" ASC
        LIMIT {query.Limit}
        """;

    /// <summary>The item query over the text artifact: the items whose text holds every term. The GIN index on capture_contents.search serves the match.</summary>
    private static FormattableString ItemTextQuery(OwnerScope scope, RecallQuery query) =>
        $"""
        SELECT c.id AS id, c.title AS title, c.display_title AS display_title, c.note AS note, c.summary AS summary,
               c.tags AS tags, c.source_type AS source_type, c.captured_at AS captured_at, c.archived_at AS archived_at,
               cc.text AS text,
               ts_rank_cd(c.search || cc.search, q.tsq) AS score,
               ts_headline('simple',
                           COALESCE(c.title, '') || ' ' || COALESCE(c.display_title, '') || ' ' || COALESCE(c.note, '') || ' '
                           || COALESCE(c.summary, '') || ' ' || array_to_string(c.tags, ' ') || ' ' || cc.text,
                           q.tsq, {HeadlineOptions}) AS excerpt
        FROM capture_contents cc
        JOIN captures c ON c.id = cc.item_id
        CROSS JOIN LATERAL (SELECT websearch_to_tsquery('simple', {query.Text}) AS tsq) q
        WHERE cc.name = 'text'
          AND cc.search @@ q.tsq
          AND ((c.owner_provider = {scope.Owner.Provider} AND c.owner_user_id = {scope.Owner.UserId}) OR ({scope.IncludeUnowned} AND c.owner_provider IS NULL))
        ORDER BY score DESC, c.captured_at DESC, c.id COLLATE "C" ASC
        LIMIT {query.Limit}
        """;

    /// <summary>The claim query: the claim text is one group B field. The excerpt of a claim-only item comes from here.</summary>
    private static FormattableString ClaimsQuery(OwnerScope scope, RecallQuery query) =>
        $"""
        SELECT cl.item_id AS item_id, cl.text AS text,
               ts_rank_cd(cl.search, q.tsq) AS score,
               ts_headline('simple', cl.text, q.tsq, {HeadlineOptions}) AS excerpt
        FROM claims cl
        CROSS JOIN LATERAL (SELECT websearch_to_tsquery('simple', {query.Text}) AS tsq) q
        WHERE cl.provider = {scope.Owner.Provider} AND cl.user_id = {scope.Owner.UserId}
          AND cl.search @@ q.tsq
        ORDER BY score DESC, cl.id COLLATE "C" ASC
        LIMIT {query.Limit}
        """;

    /// <summary>
    /// The entity query: the name is group A, the aliases are group A too (the combined vector ranks them together).
    /// A merged entity answers through its target: the merged name is an alias of it and the links moved to it.
    /// </summary>
    private static FormattableString EntitiesQuery(OwnerScope scope, RecallQuery query) =>
        $"""
        SELECT e.id AS id, e.name AS name, e.type AS type,
               ts_rank_cd(e.search || setweight(COALESCE(al."AliasVec", ''::tsvector), 'A'), q.tsq) AS score,
               COALESCE(lnk.item_ids, ARRAY[]::text[]) AS item_ids
        FROM entities e
        CROSS JOIN LATERAL (SELECT websearch_to_tsquery('simple', {query.Text}) AS tsq) q
        LEFT JOIN LATERAL (SELECT to_tsvector('simple', string_agg(a.alias, ' ')) AS "AliasVec" FROM entity_aliases a WHERE a.entity_id = e.id) al ON TRUE
        LEFT JOIN LATERAL (
            SELECT array_agg(c.id ORDER BY c.id COLLATE "C") AS item_ids
            FROM links l
            JOIN captures c ON c.id = l.from_id
            WHERE l.provider = {scope.Owner.Provider} AND l.user_id = {scope.Owner.UserId}
              AND l.kind = 'item-entity' AND l.to_id = e.id
              AND ((c.owner_provider = {scope.Owner.Provider} AND c.owner_user_id = {scope.Owner.UserId}) OR ({scope.IncludeUnowned} AND c.owner_provider IS NULL))
        ) lnk ON TRUE
        WHERE e.provider = {scope.Owner.Provider} AND e.user_id = {scope.Owner.UserId}
          AND e.merged_into IS NULL
          AND (e.search @@ q.tsq OR al."AliasVec" @@ q.tsq)
        ORDER BY score DESC, e.id COLLATE "C" ASC
        LIMIT {query.Limit}
        """;

    /// <summary>The topic query: the name is group A, the description and the digest are group B, in one vector.</summary>
    private static FormattableString TopicsQuery(OwnerScope scope, RecallQuery query) =>
        $"""
        SELECT t.id AS id, t.name AS name,
               COALESCE(lnk.item_ids, ARRAY[]::text[]) AS item_ids,
               ts_rank_cd(t.search, q.tsq) AS score
        FROM topics t
        CROSS JOIN LATERAL (SELECT websearch_to_tsquery('simple', {query.Text}) AS tsq) q
        LEFT JOIN LATERAL (
            SELECT array_agg(c.id ORDER BY c.id COLLATE "C") AS item_ids
            FROM links l
            JOIN captures c ON c.id = l.from_id
            WHERE l.provider = {scope.Owner.Provider} AND l.user_id = {scope.Owner.UserId}
              AND l.kind = 'item-topic' AND l.to_id = t.id
              AND ((c.owner_provider = {scope.Owner.Provider} AND c.owner_user_id = {scope.Owner.UserId}) OR ({scope.IncludeUnowned} AND c.owner_provider IS NULL))
        ) lnk ON TRUE
        WHERE t.provider = {scope.Owner.Provider} AND t.user_id = {scope.Owner.UserId}
          AND t.search @@ q.tsq
        ORDER BY score DESC, t.id COLLATE "C" ASC
        LIMIT {query.Limit}
        """;

    /// <summary>The rows of the items a claim, an entity or a topic found but the item queries did not return.</summary>
    private static FormattableString GraphItemQuery(OwnerScope scope, string[] ids) =>
        $"""
        SELECT c.id AS id, c.title AS title, c.source_type AS source_type, c.captured_at AS captured_at, c.archived_at AS archived_at
        FROM captures c
        WHERE ((c.owner_provider = {scope.Owner.Provider} AND c.owner_user_id = {scope.Owner.UserId}) OR ({scope.IncludeUnowned} AND c.owner_provider IS NULL))
          AND c.id = ANY({ids})
        """;
}

/// <summary>One item row of the recall item queries (raw SQL result shape, not a store row).</summary>
public sealed class RecallItemRow
{
    public string Id { get; set; } = null!;
    public string? Title { get; set; }
    public string? DisplayTitle { get; set; }
    public string? Note { get; set; }
    public string? Summary { get; set; }
    public string[]? Tags { get; set; }
    public string SourceType { get; set; } = null!;
    public DateTimeOffset CapturedAt { get; set; }
    public DateTimeOffset? ArchivedAt { get; set; }
    public string? Text { get; set; }
    public double Score { get; set; }
    public string? Excerpt { get; set; }
}

/// <summary>One item row of the graph item query: the metadata of an item that only a claim, an entity or a topic found.</summary>
public sealed class RecallGraphItemRow
{
    public string Id { get; set; } = null!;
    public string? Title { get; set; }
    public string SourceType { get; set; } = null!;
    public DateTimeOffset CapturedAt { get; set; }
    public DateTimeOffset? ArchivedAt { get; set; }
}

/// <summary>One claim row of the recall claim query.</summary>
public sealed class RecallClaimRow
{
    public string ItemId { get; set; } = null!;
    public string Text { get; set; } = null!;
    public double Score { get; set; }
    public string? Excerpt { get; set; }
}

/// <summary>One entity row of the recall entity query, with the ids of the items linked to it.</summary>
public sealed class RecallEntityRow
{
    public string Id { get; set; } = null!;
    public string Name { get; set; } = null!;
    public string Type { get; set; } = null!;
    public string[] ItemIds { get; set; } = [];
    public double Score { get; set; }
}

/// <summary>One topic row of the recall topic query, with the ids of the items it holds.</summary>
public sealed class RecallTopicRow
{
    public string Id { get; set; } = null!;
    public string Name { get; set; } = null!;
    public string[] ItemIds { get; set; } = [];
    public double Score { get; set; }
}