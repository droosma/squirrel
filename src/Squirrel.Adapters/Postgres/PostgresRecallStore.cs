using System.Globalization;
using System.Text;
using Microsoft.EntityFrameworkCore;
using Squirrel.Adapters.Postgres.Migrations;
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
/// <remarks>
/// Every query has the same shape. Candidates come from the GIN indexes, one predicate per term to match. The match
/// is then the parsed query of <see cref="RecallTerms"/> (the clauses the in-memory adapter evaluates): a word is
/// matched against the combined vector of the row, so terms split between fields or tables match; a quoted phrase
/// and an excluded term are matched field by field, so neither can match across a field boundary. The full-text
/// query of the terms to match only ranks and excerpts.
/// </remarks>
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

        // Items: the captures row with its text artifact joined in. The candidate pass collects the ids whose
        // captures vector or text vector holds any term of the query (the GIN indexes serve it), and the full
        // query is rechecked against the combined vector the rank uses, so terms split between the two vectors
        // match and an excluded term in either vector excludes the item.
        var rows = new Dictionary<string, RecallItemRow>(StringComparer.Ordinal);
        foreach (var row in await db.Database.SqlQuery<RecallItemRow>(ItemQuery(scope, query)).ToListAsync(cancellationToken))
        {
            rows[row.Id] = row;
        }

        // The graph queries return every hit, so each one counts for its items; the groups are cut to the limit below.
        // Claims: a claim hit scores its source item at the claim's score (an item keeps its highest score).
        var claims = new List<RecallClaimRow>();
        var bestClaim = new Dictionary<string, RecallClaimRow>(StringComparer.Ordinal);
        foreach (var row in await db.Database.SqlQuery<RecallClaimRow>(ClaimsQuery(scope, query)).ToListAsync(cancellationToken))
        {
            claims.Add(row);
            bestClaim.TryAdd(row.ItemId, row); // the claims come in score order: the first is the item's highest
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

        // An item that only a claim, an entity or a topic found still answers, at the score it receives. Every hit
        // is ranked on its id, score and capture time; the fields and excerpts are read for the returned rows only.
        var candidates = rows.Keys.ToHashSet(StringComparer.Ordinal);
        candidates.UnionWith(bestClaim.Keys);
        candidates.UnionWith(entityScore.Keys);
        candidates.UnionWith(topicScore.Keys);
        var capturedAt = rows.Values.ToDictionary(row => row.Id, row => row.CapturedAt, StringComparer.Ordinal);
        var missing = candidates.Except(rows.Keys, StringComparer.Ordinal).ToArray();
        if (missing.Length > 0)
        {
            foreach (var row in await db.Database.SqlQuery<RecallItemKeyRow>(GraphItemKeysQuery(scope, missing)).ToListAsync(cancellationToken))
            {
                capturedAt[row.Id] = row.CapturedAt;
            }
        }

        var scores = new Dictionary<string, double>(StringComparer.Ordinal);
        foreach (var id in capturedAt.Keys) // an item out of the scope (a claim or link of another owner's item) has none
        {
            var score = rows.TryGetValue(id, out var row) ? row.Score : 0;
            score = Math.Max(score, bestClaim.TryGetValue(id, out var claim) ? claim.Score : 0);
            score = Math.Max(score, entityScore.GetValueOrDefault(id));
            score = Math.Max(score, topicScore.GetValueOrDefault(id));
            if (score > 0)
            {
                scores[id] = score;
            }
        }

        var ranked = scores.Keys
            .OrderByDescending(id => scores[id])
            .ThenByDescending(id => CaptureValidator.FormatTimestamp(capturedAt[id]), StringComparer.Ordinal)
            .ThenBy(id => id, StringComparer.Ordinal)
            .ToArray();

        // The exclusions of an item only the graph found need its text, so they are checked in rank order, only
        // until the page is full. The batch doubles, so many excluded items cost few round trips.
        var page = new List<string>();
        for (int start = 0, size = query.Limit; start < ranked.Length && page.Count < query.Limit; start += size, size *= 2)
        {
            var batch = ranked.Skip(start).Take(size).ToArray();
            var graphBatch = batch.Where(id => !rows.ContainsKey(id)).ToArray(); // the item query applied the exclusions to its rows
            var kept = graphBatch.Length == 0
                ? []
                : (await db.Database.SqlQuery<RecallItemKeyRow>(NotExcludedQuery(scope, query, graphBatch)).ToListAsync(cancellationToken))
                    .Select(row => row.Id)
                    .ToHashSet(StringComparer.Ordinal);
            page.AddRange(batch.Where(id => rows.ContainsKey(id) || kept.Contains(id)).Take(query.Limit - page.Count));
        }

        var graphOnly = page.Where(id => !rows.ContainsKey(id)).ToArray();
        if (graphOnly.Length > 0)
        {
            foreach (var row in await db.Database.SqlQuery<RecallItemRow>(GraphItemQuery(scope, query, graphOnly)).ToListAsync(cancellationToken))
            {
                rows[row.Id] = row;
            }
        }

        // The text and excerpt of a claim: for the claims returned and for the best claim of each returned item.
        var excerptIds = claims.Take(query.Limit).Select(claim => claim.Id)
            .Concat(page.Where(bestClaim.ContainsKey).Select(id => bestClaim[id].Id))
            .Distinct(StringComparer.Ordinal)
            .ToArray();
        var claimTexts = new Dictionary<string, RecallClaimTextRow>(StringComparer.Ordinal);
        if (excerptIds.Length > 0)
        {
            foreach (var row in await db.Database.SqlQuery<RecallClaimTextRow>(ClaimTextsQuery(query, excerptIds)).ToListAsync(cancellationToken))
            {
                claimTexts[row.Id] = row;
            }
        }

        var hits = new List<RecallItemHit>();
        foreach (var id in page)
        {
            if (!rows.TryGetValue(id, out var row))
            {
                continue; // deleted between the queries
            }

            // Only a row that matches by itself reports its own fields and an excerpt of them.
            var matchedIn = row.OwnMatch ? OwnFields(terms, row) : [];
            var itemExcerpt = matchedIn.Count > 0
                ? row.Excerpt
                : bestClaim.TryGetValue(id, out var claim) ? claimTexts.GetValueOrDefault(claim.Id)?.Excerpt : null;
            if (bestClaim.ContainsKey(id))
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

            var excerpt = ClipExcerpt(itemExcerpt);
            hits.Add(new RecallItemHit(row.Id, row.DisplayTitle ?? row.Title, row.SourceType, CaptureValidator.FormatTimestamp(row.CapturedAt),
                row.ArchivedAt is not null, scores[id], matchedIn, excerpt)
            { Highlights = terms.Highlight(excerpt) });
        }

        var claimHits = new List<RecallClaimHit>();
        foreach (var claim in claims.Take(query.Limit))
        {
            if (claimTexts.TryGetValue(claim.Id, out var text))
            {
                claimHits.Add(new RecallClaimHit(claim.ItemId, text.Text, claim.Score));
            }
        }

        return new RecallResult(
            hits,
            claimHits,
            entities.Take(query.Limit).ToList(),
            topics.Take(query.Limit).ToList());
    }

    /// <summary>
    /// The EXPLAIN of the item query, with the same parameters the search runs (the #469 proof: the item query
    /// uses the GIN index on captures.search).
    /// </summary>
    internal async Task<IReadOnlyList<string>> ExplainItemQueryAsync(OwnerScope scope, RecallQuery query, CancellationToken cancellationToken)
    {
        await using var db = await contexts.CreateDbContextAsync(cancellationToken);
        var select = ItemQuery(scope, query);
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

    /// <summary>A <see cref="FormattableString"/> built from a SQL format string with {0}, {1}, ... placeholders
    /// and the values of the placeholders: the recall queries carry one tsquery parameter per term of the
    /// query, a count one interpolated string cannot express.</summary>
    private sealed class ParameterizedQuery(string format, object?[] arguments) : FormattableString
    {
        public override string Format => format;

        public override object?[] GetArguments() => arguments;

        public override int ArgumentCount => arguments.Length;

        public override object? GetArgument(int index) => arguments[index];

        public override string ToString(IFormatProvider? provider) => string.Format(provider, format, arguments);
    }

    /// <summary>Accumulates the format string and the argument values of a dynamic query: <see cref="Add"/> writes
    /// the next placeholder and records the value, so every value of the query stays a parameter.</summary>
    private sealed class QueryBuilder
    {
        private readonly StringBuilder format = new();
        private readonly List<object?> arguments = [];

        public QueryBuilder Append(string sql)
        {
            format.Append(sql);
            return this;
        }

        public QueryBuilder Add(object? value)
        {
            format.Append('{').Append(arguments.Count).Append('}');
            arguments.Add(value);
            return this;
        }

        public FormattableString Build() => new ParameterizedQuery(format.ToString(), [.. arguments]);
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

    /// <summary>The fields of one item, each matched alone. The text artifact holds the same bounded prefix the
    /// search column indexes.</summary>
    private static readonly string ItemFields =
        "SELECT unnest(ARRAY[c.title, c.display_title, c.note, c.summary, left(cc.text, "
        + RecallSearch.MaxIndexedTextChars.ToString(CultureInfo.InvariantCulture) + ")]::text[] || c.tags)";

    private const string ItemVector = "(c.search || COALESCE(cc.search, ''::tsvector))";

    private const string EntityFields = "SELECT e.name UNION ALL SELECT a.alias FROM entity_aliases a WHERE a.entity_id = e.id";

    private const string EntityVector =
        "(e.search || setweight(to_tsvector('simple', COALESCE((SELECT string_agg(a.alias, ' ') FROM entity_aliases a WHERE a.entity_id = e.id), '')), 'A'))";

    /// <summary>The full-text query that ranks and excerpts: the terms to match of every clause. The exclusions are
    /// left to the match predicate, which applies them field by field.</summary>
    private static string RankText(RecallTerms terms) => string.Join(
        " or ",
        terms.Clauses.Select(clause => string.Join(' ', clause.Literals.Where(literal => !literal.Negated).Select(literal => literal.Query))));

    private static void AddTsQuery(QueryBuilder sql, string text)
    {
        sql.Append("websearch_to_tsquery('simple', ");
        sql.Add(text);
        sql.Append(")");
    }

    /// <summary>The <c>q.tsq</c> join of a query: the rank query of the terms.</summary>
    private static void AddRankJoin(QueryBuilder sql, RecallTerms terms)
    {
        sql.Append(" CROSS JOIN LATERAL (SELECT ");
        AddTsQuery(sql, RankText(terms));
        sql.Append(" AS tsq) q ");
    }

    /// <summary>The candidate predicates of one stored vector, one per term to match, each served by the GIN index
    /// of the column. Every row that matches holds at least one of them in one of its vectors.</summary>
    private static void AddCandidates(QueryBuilder sql, RecallTerms terms, string column)
    {
        var separator = "(";
        foreach (var literal in terms.Clauses.SelectMany(clause => clause.Literals).Where(literal => !literal.Negated))
        {
            sql.Append(separator).Append(column).Append(" @@ ");
            AddTsQuery(sql, literal.Query);
            separator = " OR ";
        }

        sql.Append(")");
    }

    /// <summary>
    /// The match predicate of one row: some clause holds. <paramref name="vector"/> is the combined vector of the
    /// row, <paramref name="fields"/> selects its fields one by one for the phrases and the exclusions.
    /// </summary>
    private static void AddMatch(QueryBuilder sql, RecallTerms terms, string vector, string fields)
    {
        var or = "(";
        foreach (var clause in terms.Clauses)
        {
            sql.Append(or).Append("(");
            var and = "";
            foreach (var literal in clause.Literals)
            {
                sql.Append(and);
                if (literal.Negated)
                {
                    sql.Append("NOT ");
                    AddInAnyField(sql, literal, fields);
                }
                else if (literal.Phrase)
                {
                    AddInAnyField(sql, literal, fields);
                }
                else
                {
                    sql.Append(vector).Append(" @@ ");
                    AddTsQuery(sql, literal.Query);
                }

                and = " AND ";
            }

            sql.Append(")");
            or = " OR ";
        }

        sql.Append(")");
    }

    /// <summary>True for a row that some clause does not exclude (<see cref="RecallTerms.IsExcludedIn"/>): the
    /// filter of the items a claim, an entity or a topic found.</summary>
    private static void AddNotExcluded(QueryBuilder sql, RecallTerms terms, string fields)
    {
        sql.Append("(FALSE");
        foreach (var clause in terms.Clauses)
        {
            sql.Append(" OR (TRUE");
            foreach (var literal in clause.Literals.Where(literal => literal.Negated))
            {
                sql.Append(" AND NOT ");
                AddInAnyField(sql, literal, fields);
            }

            sql.Append(")");
        }

        sql.Append(")");
    }

    private static void AddInAnyField(QueryBuilder sql, RecallLiteral literal, string fields)
    {
        sql.Append("EXISTS (SELECT 1 FROM (").Append(fields).Append(") AS f(value) WHERE to_tsvector('simple', f.value) @@ ");
        AddTsQuery(sql, literal.Query);
        sql.Append(")");
    }

    /// <summary>The columns of an item row, up to the own-match flag.</summary>
    private static void AddItemColumns(QueryBuilder sql, string score)
    {
        sql.Append("c.id AS id, c.title AS title, c.display_title AS display_title, c.note AS note, c.summary AS summary, ");
        sql.Append("c.tags AS tags, c.source_type AS source_type, c.captured_at AS captured_at, c.archived_at AS archived_at, ");
        sql.Append("cc.text AS text, ").Append(score).Append(" AS score, ");
        sql.Append("ts_headline('simple', COALESCE(c.title, '') || ' ' || COALESCE(c.display_title, '') || ' ' || COALESCE(c.note, '') || ' ' ");
        sql.Append("|| COALESCE(c.summary, '') || ' ' || array_to_string(c.tags, ' ') || ' ' || COALESCE(cc.text, ''), q.tsq, ");
        sql.Add(HeadlineOptions);
        sql.Append(") AS excerpt, ");
    }

    /// <summary>The item query: the candidates of the captures vector and of the text vector, then the match and
    /// the rank over the captures row joined with its text artifact.</summary>
    private static FormattableString ItemQuery(OwnerScope scope, RecallQuery query)
    {
        var terms = RecallTerms.Parse(query.Text);
        var sql = new QueryBuilder();
        sql.Append("WITH cand(item_id) AS (SELECT c.id FROM captures c WHERE ");
        AddOwner(sql, scope);
        sql.Append(" AND ");
        AddCandidates(sql, terms, "c.search");
        sql.Append(" UNION SELECT cc.item_id FROM capture_contents cc JOIN captures c ON c.id = cc.item_id WHERE cc.name = 'text' AND ");
        AddOwner(sql, scope);
        sql.Append(" AND ");
        AddCandidates(sql, terms, "cc.search");
        sql.Append(") SELECT ");
        AddItemColumns(sql, "ts_rank_cd(" + ItemVector + ", q.tsq)");
        sql.Append("TRUE AS own_match FROM cand JOIN captures c ON c.id = cand.item_id ");
        sql.Append("LEFT JOIN capture_contents cc ON cc.item_id = c.id AND cc.name = 'text'");
        AddRankJoin(sql, terms);
        sql.Append("WHERE ");
        AddMatch(sql, terms, ItemVector, ItemFields);
        sql.Append(" ORDER BY score DESC, c.captured_at DESC, c.id COLLATE \"C\" ASC LIMIT ");
        sql.Add(query.Limit);
        return sql.Build();
    }

    /// <summary>The ids and capture times of the items a claim, an entity or a topic found but the item query did not
    /// return: enough to rank them. It does not read their text.</summary>
    private static FormattableString GraphItemKeysQuery(OwnerScope scope, string[] ids)
    {
        var sql = new QueryBuilder();
        sql.Append("SELECT c.id AS id, c.captured_at AS captured_at FROM captures c WHERE ");
        AddOwner(sql, scope);
        sql.Append(" AND c.id = ANY(");
        sql.Add(ids);
        sql.Append(")");
        return sql.Build();
    }

    /// <summary>Those of the ranked graph items that no excluded term puts out.</summary>
    private static FormattableString NotExcludedQuery(OwnerScope scope, RecallQuery query, string[] ids)
    {
        var sql = new QueryBuilder();
        sql.Append("SELECT c.id AS id, c.captured_at AS captured_at FROM captures c ");
        sql.Append("LEFT JOIN capture_contents cc ON cc.item_id = c.id AND cc.name = 'text' ");
        AddGraphItemFilter(sql, scope, RecallTerms.Parse(query.Text), ids);
        return sql.Build();
    }

    private static void AddGraphItemFilter(QueryBuilder sql, OwnerScope scope, RecallTerms terms, string[] ids)
    {
        sql.Append("WHERE ");
        AddOwner(sql, scope);
        sql.Append(" AND c.id = ANY(");
        sql.Add(ids);
        sql.Append(") AND ");
        AddNotExcluded(sql, terms, ItemFields);
    }

    /// <summary>The rows of the returned items the item query did not return. The own-match flag says whether the item matches by itself (the item query's
    /// limit can leave such a row out). The score is zero: the hit takes the score of what found it.</summary>
    private static FormattableString GraphItemQuery(OwnerScope scope, RecallQuery query, string[] ids)
    {
        var terms = RecallTerms.Parse(query.Text);
        var sql = new QueryBuilder();
        sql.Append("SELECT ");
        AddItemColumns(sql, "0::double precision");
        AddMatch(sql, terms, ItemVector, ItemFields);
        sql.Append(" AS own_match FROM captures c LEFT JOIN capture_contents cc ON cc.item_id = c.id AND cc.name = 'text'");
        AddRankJoin(sql, terms);
        AddGraphItemFilter(sql, scope, terms, ids);
        return sql.Build();
    }

    /// <summary>The owner filter of the captures row alias <c>c</c>: the caller's rows, and the unowned rows when
    /// the scope holds them.</summary>
    private static void AddOwner(QueryBuilder sql, OwnerScope scope)
    {
        sql.Append("((c.owner_provider = ");
        sql.Add(scope.Owner.Provider);
        sql.Append(" AND c.owner_user_id = ");
        sql.Add(scope.Owner.UserId);
        sql.Append(") OR (");
        sql.Add(scope.IncludeUnowned);
        sql.Append(" AND c.owner_provider IS NULL))");
    }

    /// <summary>The <c>provider</c> and <c>user_id</c> filter of a knowledge row.</summary>
    private static void AddKnowledgeOwner(QueryBuilder sql, OwnerScope scope, string alias)
    {
        sql.Append(alias).Append(".provider = ");
        sql.Add(scope.Owner.Provider);
        sql.Append(" AND ").Append(alias).Append(".user_id = ");
        sql.Add(scope.Owner.UserId);
    }

    /// <summary>The ids of the scope's items linked to a graph row, as the <c>lnk</c> join.</summary>
    private static void AddLinkedItems(QueryBuilder sql, OwnerScope scope, string kind, string node)
    {
        sql.Append("LEFT JOIN LATERAL (SELECT array_agg(c.id ORDER BY c.id COLLATE \"C\") AS item_ids FROM links l JOIN captures c ON c.id = l.from_id WHERE ");
        AddKnowledgeOwner(sql, scope, "l");
        sql.Append(" AND l.kind = '").Append(kind).Append("' AND l.to_id = ").Append(node).Append(" AND ");
        AddOwner(sql, scope);
        sql.Append(") lnk ON TRUE ");
    }

    /// <summary>The claim query: the claim text is one group B field. It reads ids and scores only,
    /// as it returns every hit.</summary>
    private static FormattableString ClaimsQuery(OwnerScope scope, RecallQuery query)
    {
        var terms = RecallTerms.Parse(query.Text);
        var sql = new QueryBuilder();
        sql.Append("SELECT cl.id AS id, cl.item_id AS item_id, ts_rank_cd(cl.search, q.tsq) AS score FROM claims cl JOIN captures c ON c.id = cl.item_id");
        AddRankJoin(sql, terms);
        sql.Append("WHERE ");
        AddKnowledgeOwner(sql, scope, "cl");
        sql.Append(" AND ");
        AddOwner(sql, scope); // the source item is the caller's too: the instance owner's graph holds other users' claims (D97)
        sql.Append(" AND ");
        AddCandidates(sql, terms, "cl.search");
        sql.Append(" AND ");
        AddMatch(sql, terms, "cl.search", "VALUES (cl.text)");
        sql.Append(" ORDER BY score DESC, cl.id COLLATE \"C\" ASC"); // no LIMIT: every hit counts for its items
        return sql.Build();
    }

    /// <summary>The text and excerpt of the claims the claim query found and the response shows.</summary>
    private static FormattableString ClaimTextsQuery(RecallQuery query, string[] ids)
    {
        var sql = new QueryBuilder();
        sql.Append("SELECT cl.id AS id, cl.text AS text, ts_headline('simple', cl.text, q.tsq, ");
        sql.Add(HeadlineOptions);
        sql.Append(") AS excerpt FROM claims cl");
        AddRankJoin(sql, RecallTerms.Parse(query.Text));
        sql.Append("WHERE cl.id = ANY(");
        sql.Add(ids);
        sql.Append(")");
        return sql.Build();
    }

    /// <summary>
    /// The entity query: the name and the aliases are one group A field set. The candidates come from the two GIN
    /// indexes, on entities.search and on entity_aliases.search, and the match runs over the name and every alias
    /// together. A merged entity answers through its target: the merged name is an alias of it and the links moved
    /// to it.
    /// </summary>
    private static FormattableString EntitiesQuery(OwnerScope scope, RecallQuery query)
    {
        var terms = RecallTerms.Parse(query.Text);
        var sql = new QueryBuilder();
        sql.Append("WITH cand(entity_id) AS (SELECT e.id FROM entities e WHERE ");
        AddKnowledgeOwner(sql, scope, "e");
        sql.Append(" AND ");
        AddCandidates(sql, terms, "e.search");
        sql.Append(" UNION SELECT a.entity_id FROM entity_aliases a JOIN entities e ON e.id = a.entity_id WHERE ");
        AddKnowledgeOwner(sql, scope, "e");
        sql.Append(" AND ");
        AddCandidates(sql, terms, "a.search");
        sql.Append(") SELECT e.id AS id, e.name AS name, e.type AS type, ts_rank_cd(").Append(EntityVector).Append(", q.tsq) AS score, ");
        sql.Append("COALESCE(lnk.item_ids, ARRAY[]::text[]) AS item_ids FROM cand JOIN entities e ON e.id = cand.entity_id");
        AddRankJoin(sql, terms);
        AddLinkedItems(sql, scope, "item-entity", "e.id");
        sql.Append("WHERE e.merged_into IS NULL AND ");
        AddMatch(sql, terms, EntityVector, EntityFields);
        sql.Append(" ORDER BY score DESC, e.id COLLATE \"C\" ASC"); // no LIMIT: every hit counts for its items
        return sql.Build();
    }

    /// <summary>The topic query: the name is group A, the description and the digest are group B, in one vector.</summary>
    private static FormattableString TopicsQuery(OwnerScope scope, RecallQuery query)
    {
        var terms = RecallTerms.Parse(query.Text);
        var sql = new QueryBuilder();
        sql.Append("SELECT t.id AS id, t.name AS name, COALESCE(lnk.item_ids, ARRAY[]::text[]) AS item_ids, ts_rank_cd(t.search, q.tsq) AS score FROM topics t");
        AddRankJoin(sql, terms);
        AddLinkedItems(sql, scope, "item-topic", "t.id");
        sql.Append("WHERE ");
        AddKnowledgeOwner(sql, scope, "t");
        sql.Append(" AND ");
        AddCandidates(sql, terms, "t.search");
        sql.Append(" AND ");
        AddMatch(sql, terms, "t.search", "VALUES (t.name), (t.description), (t.digest)");
        sql.Append(" ORDER BY score DESC, t.id COLLATE \"C\" ASC"); // no LIMIT: every hit counts for its items
        return sql.Build();
    }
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
    public bool OwnMatch { get; set; }
}

/// <summary>One claim row of the recall claim query.</summary>
public sealed class RecallClaimRow
{
    public string Id { get; set; } = null!;
    public string ItemId { get; set; } = null!;
    public double Score { get; set; }
}

/// <summary>The text and excerpt of one returned claim.</summary>
public sealed class RecallClaimTextRow
{
    public string Id { get; set; } = null!;
    public string Text { get; set; } = null!;
    public string? Excerpt { get; set; }
}

/// <summary>The sort keys of one item only the graph found.</summary>
public sealed class RecallItemKeyRow
{
    public string Id { get; set; } = null!;
    public DateTimeOffset CapturedAt { get; set; }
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