using Squirrel.Core;

namespace Squirrel.Tests;

/// <summary>
/// The shared RecallStore suite (D102, D103, docs/pipeline-contract.md "Recall store"). One ranked search over the
/// caller's items, the text artifact and the knowledge rows: the same terms, the same weights (A above B above C)
/// and the same deterministic order on every adapter. Owners A and B seed the cases: only the caller's rows answer.
/// </summary>
public abstract class RecallStoreContract
{
    /// <summary>The stores of one empty deployment: the capture store (which also holds the texts), the knowledge store and the recall store under test.</summary>
    protected abstract Task<RecallStores> EmptyStoresAsync();

    protected sealed record RecallStores(ICaptureStore Items, IContentStore Contents, IKnowledgeStore Knowledge, IRecallStore Recall);

    private static readonly ItemOwner OwnerA = new("test", "a");

    private static readonly OwnerScope ScopeA = new(OwnerA, IncludeUnowned: false);

    private static readonly KnowledgeOwner KnowledgeA = new("test", "a");

    private static readonly CancellationToken Ct = CancellationToken.None;

    private static CaptureItem Item(string id, ItemOwner? owner = null, string? title = null, string? note = null, string? summary = null,
        IReadOnlyList<string>? tags = null, string? displayTitle = null, string capturedAt = "2026-12-01T00:00:00.000Z", bool archived = false) =>
        new(id, 2, "https://example.com/" + id, title, null, note, "web", "summarised", capturedAt, capturedAt, "pwa/1", summary, [], tags ?? [],
            archived ? capturedAt : null, capturedAt, DisplayTitle: displayTitle)
        {
            Owner = owner ?? OwnerA,
        };

    private static async Task SeedAsync(RecallStores stores, CaptureItem item, string? text = null)
    {
        await stores.Items.CreateIfAbsentAsync(item, Ct);
        if (text is not null)
        {
            Assert.True(await stores.Contents.SaveAsync(item.Id, Artifacts.Text, text, Ct));
        }
    }

    private static Task<RecallResult> SearchAsync(RecallStores stores, string query, int limit = 20, OwnerScope? scope = null) =>
        stores.Recall.SearchAsync(scope ?? ScopeA, new RecallQuery(query, limit), Ct);

    [Fact]
    public async Task A_word_only_in_the_text_artifact_is_found_and_reported_in_matchedIn()
    {
        var stores = await EmptyStoresAsync();
        await SeedAsync(stores, Item("quiet"), text: "The quantum field theory explains the behaviour.");

        var result = await SearchAsync(stores, "quantum");

        var hit = Assert.Single(result.Items);
        Assert.Equal("quiet", hit.Id);
        Assert.Equal(["text"], hit.MatchedIn);
        Assert.Contains("quantum", hit.Excerpt, StringComparison.OrdinalIgnoreCase);
        Assert.Empty(result.Claims);
        Assert.Empty(result.Entities);
        Assert.Empty(result.Topics);
    }

    [Fact]
    public async Task A_title_match_ranks_above_a_text_only_match()
    {
        var stores = await EmptyStoresAsync();
        await SeedAsync(stores, Item("in-title", title: "Distributed systems"));
        await SeedAsync(stores, Item("in-text"), text: "A book about distributed systems.");

        var result = await SearchAsync(stores, "distributed");

        Assert.Equal(["in-title", "in-text"], result.Items.Select(item => item.Id));
        Assert.True(result.Items[0].Score > result.Items[1].Score);
    }

    [Fact]
    public async Task A_multi_term_query_finds_the_terms_across_the_fields_of_one_item()
    {
        var stores = await EmptyStoresAsync();
        await SeedAsync(stores, Item("cross-field", title: "Distributed systems", note: "Notes on Martin Kleppmann"));

        var result = await SearchAsync(stores, "distributed kleppmann");

        // The terms in different fields match the row together, as websearch_to_tsquery ANDs them over one vector.
        var hit = Assert.Single(result.Items);
        Assert.Equal("cross-field", hit.Id);
        Assert.Equal(["title", "note"], hit.MatchedIn);
    }

    [Fact]
    public async Task Terms_split_between_the_title_and_the_text_artifact_match_together()
    {
        var stores = await EmptyStoresAsync();
        await SeedAsync(stores, Item("split", title: "Martin Kleppmann"), text: "A book about replication.");

        // One term of the query sits in the title, the other in the text artifact: the row matches when the terms
        // match the combined item, the vector the rank runs over, and not one stored vector at a time.
        var result = await SearchAsync(stores, "kleppmann replication");

        var hit = Assert.Single(result.Items);
        Assert.Equal("split", hit.Id);
        Assert.Equal(["title", "text"], hit.MatchedIn);
    }

    [Fact]
    public async Task A_punctuated_word_is_split_into_its_tokens()
    {
        var stores = await EmptyStoresAsync();
        await SeedAsync(stores, Item("hyphen", title: "Designing data-intensive applications"));

        // The parser splits the word on its punctuation into the terms data and intensive; "#!" holds no token.
        var result = await SearchAsync(stores, "data-intensive #!");

        var hit = Assert.Single(result.Items);
        Assert.Equal("hyphen", hit.Id);
        Assert.Equal(["title"], hit.MatchedIn);
    }

    [Fact]
    public async Task A_claim_match_returns_the_claim_and_its_item()
    {
        var stores = await EmptyStoresAsync();
        await SeedAsync(stores, Item("item-x", title: "Designing data-intensive applications"));
        var claim = (await stores.Knowledge.AddClaimAsync(KnowledgeA, "item-x", "The service uses event sourcing", null, null, Ct))!;

        var result = await SearchAsync(stores, "event sourcing");

        var claimHit = Assert.Single(result.Claims);
        Assert.Equal((claim.ItemId, claim.Text), (claimHit.ItemId, claimHit.Text));

        // An item that only a claim found carries the claim's score and reports the claim in matchedIn.
        var item = Assert.Single(result.Items);
        Assert.Equal("item-x", item.Id);
        Assert.Contains("claim", item.MatchedIn);
        Assert.Equal(claimHit.Score, item.Score);
    }

    [Fact]
    public async Task Excluded_graph_items_that_rank_first_do_not_take_places_in_the_limit()
    {
        var stores = await EmptyStoresAsync();
        // The claims score alike, so the newer items rank first; an excluded term in their text puts them out.
        for (var day = 1; day <= 9; day++)
        {
            var id = "item-" + day;
            await SeedAsync(stores, Item(id, capturedAt: $"2026-12-0{day}T00:00:00.000Z"), text: day > 2 ? "An obsolete draft." : "A current draft.");
            await stores.Knowledge.AddClaimAsync(KnowledgeA, id, "The service uses event sourcing", null, null, Ct);
        }

        var result = await SearchAsync(stores, "sourcing -obsolete", limit: 2);

        Assert.Equal(["item-2", "item-1"], result.Items.Select(item => item.Id));
    }

    [Fact]
    public async Task An_item_the_claim_found_outside_the_item_limit_keeps_its_own_fields()
    {
        var stores = await EmptyStoresAsync();
        // The limit leaves the claim item out of the item queries: two tag matches fill the item-fields query and
        // two dense text matches fill the text query, and the claim item ranks below them in both.
        await SeedAsync(stores, Item("b1", title: "Report", tags: ["wachtrij"], capturedAt: "2026-12-01T00:00:00.000Z"));
        await SeedAsync(stores, Item("b2", title: "Report", tags: ["wachtrij"], capturedAt: "2026-12-01T00:00:00.000Z"));
        await SeedAsync(stores, Item("t1", capturedAt: "2026-12-02T00:00:00.000Z"), text: "wachtrij wachtrij page text");
        await SeedAsync(stores, Item("t2", capturedAt: "2026-12-02T00:00:00.000Z"), text: "wachtrij wachtrij page text");
        await SeedAsync(stores, Item("graph-hit", capturedAt: "2026-12-03T00:00:00.000Z"), text: "wachtrij deep");
        await stores.Knowledge.AddClaimAsync(KnowledgeA, "graph-hit", "wachtrij", null, null, Ct);

        var result = await SearchAsync(stores, "wachtrij", limit: 2);

        // The claim item keeps the field its own text matches and the claim, with an excerpt of its own text.
        Assert.Equal(2, result.Items.Count);
        var hit = result.Items.Single(item => item.Id == "graph-hit");
        Assert.Equal(["text", "claim"], hit.MatchedIn);
        Assert.Contains("wachtrij", hit.Excerpt, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task An_entity_match_lists_the_items_linked_to_it()
    {
        var stores = await EmptyStoresAsync();
        await SeedAsync(stores, Item("item-x", title: "Designing data-intensive applications"));
        await SeedAsync(stores, Item("item-y", title: "Database Internals"));
        var entity = await stores.Knowledge.UpsertEntityAsync(KnowledgeA, "person", "Martin Kleppmann", [], Ct);
        Assert.True(await stores.Knowledge.AddLinkAsync(KnowledgeA, new KnowledgeLink("item-entity", "item-x", entity.Id, "owner"), Ct));
        Assert.True(await stores.Knowledge.AddLinkAsync(KnowledgeA, new KnowledgeLink("item-entity", "item-y", entity.Id, "owner"), Ct));

        var result = await SearchAsync(stores, "kleppmann");

        var hit = Assert.Single(result.Entities);
        Assert.Equal(("Martin Kleppmann", "person"), (hit.Name, hit.Type));
        Assert.Equal(["item-x", "item-y"], hit.ItemIds);

        // The items linked to the hit are found at half its score and report the entity in matchedIn.
        Assert.Equal(["item-x", "item-y"], result.Items.Select(item => item.Id));
        Assert.All(result.Items, item =>
        {
            Assert.Equal(["entity"], item.MatchedIn);
            Assert.Equal(hit.Score / 2, item.Score);
        });
    }

    [Fact]
    public async Task Another_owners_item_is_not_found()
    {
        var stores = await EmptyStoresAsync();
        await SeedAsync(stores, Item("b-item", owner: new ItemOwner("test", "b"), note: "The wachtrij was long."));
        var ownerB = new KnowledgeOwner("test", "b");
        await stores.Knowledge.CreateTopicAsync(ownerB, "wachtrij", "topic", "active", null, null, Ct);
        await stores.Knowledge.UpsertEntityAsync(ownerB, "person", "Wachtrijman", [], Ct);
        await stores.Knowledge.AddClaimAsync(ownerB, "b-item", "wachtrij", null, null, Ct);

        var result = await SearchAsync(stores, "wachtrij");

        Assert.Empty(result.Items);
        Assert.Empty(result.Claims);
        Assert.Empty(result.Entities);
        Assert.Empty(result.Topics);
    }

    [Fact]
    public async Task An_archived_item_is_found_and_flagged()
    {
        var stores = await EmptyStoresAsync();
        await SeedAsync(stores, Item("old-item", title: "The wachtrij reform", archived: true));

        var result = await SearchAsync(stores, "wachtrij");

        var hit = Assert.Single(result.Items);
        Assert.True(hit.Archived);
    }

    [Fact]
    public async Task A_word_in_the_note_is_found()
    {
        var stores = await EmptyStoresAsync();
        await SeedAsync(stores, Item("note-item", note: "De wachtrij voor het station was lang."));

        var result = await SearchAsync(stores, "wachtrij");

        var hit = Assert.Single(result.Items);
        Assert.Equal("note-item", hit.Id);
        Assert.Contains("note", hit.MatchedIn);
    }

    [Fact]
    public async Task Each_group_holds_at_most_the_limit_and_ties_break_deterministically()
    {
        var stores = await EmptyStoresAsync();
        await SeedAsync(stores, Item("z-newest", title: "wachtrij", capturedAt: "2026-12-02T00:00:00.000Z"));
        await SeedAsync(stores, Item("b-same", title: "wachtrij", capturedAt: "2026-12-01T00:00:00.000Z"));
        await SeedAsync(stores, Item("a-same", title: "wachtrij", capturedAt: "2026-12-01T00:00:00.000Z"));

        var limited = await SearchAsync(stores, "wachtrij", limit: 1);
        Assert.Equal("z-newest", Assert.Single(limited.Items).Id); // the same score: the newest capturedAt first

        var all = await SearchAsync(stores, "wachtrij");
        Assert.Equal(["z-newest", "a-same", "b-same"], all.Items.Select(item => item.Id)); // then the id ascending
    }

    [Fact]
    public async Task A_topic_match_reports_the_item_count_and_finds_the_linked_items()
    {
        var stores = await EmptyStoresAsync();
        await SeedAsync(stores, Item("item-x", title: "Designing data-intensive applications"));
        var topic = (await stores.Knowledge.CreateTopicAsync(KnowledgeA, "Distributed systems", "topic", "active", null, null, Ct))!;
        Assert.True(await stores.Knowledge.AddLinkAsync(KnowledgeA, new KnowledgeLink("item-topic", "item-x", topic.Id, "owner"), Ct));

        var result = await SearchAsync(stores, "distributed");

        var hit = Assert.Single(result.Topics);
        Assert.Equal(("Distributed systems", 1), (hit.Name, hit.ItemCount));

        // The items linked to the hit are found at half its score and report the topic in matchedIn.
        var item = Assert.Single(result.Items);
        Assert.Equal("item-x", item.Id);
        Assert.Equal(["topic"], item.MatchedIn);
        Assert.Equal(hit.Score / 2, item.Score);
    }

    [Fact]
    public async Task A_dashed_term_excludes_the_rows_that_hold_it()
    {
        var stores = await EmptyStoresAsync();
        await SeedAsync(stores, Item("plain", note: "De wachtrij was lang."));
        await SeedAsync(stores, Item("druk", note: "De wachtrij was druk."));

        var result = await SearchAsync(stores, "wachtrij -druk");

        Assert.Equal(["plain"], result.Items.Select(item => item.Id));
    }

    [Fact]
    public async Task A_quoted_phrase_matches_only_together()
    {
        var stores = await EmptyStoresAsync();
        await SeedAsync(stores, Item("together", note: "The service uses event sourcing for state."));
        await SeedAsync(stores, Item("apart", note: "Events arrive and sourcing decides."));

        var result = await SearchAsync(stores, "\"event sourcing\"");

        Assert.Equal(["together"], result.Items.Select(item => item.Id));
    }

    [Fact]
    public async Task A_phrase_does_not_match_across_two_fields()
    {
        var stores = await EmptyStoresAsync();
        await SeedAsync(stores, Item("boundary", title: "Distributed systems", note: "design notes"));

        // The quoted phrase matches within one field: 'systems' ends the title and 'design' starts the note, and
        // the concatenated vector of the captures row would otherwise let the phrase match across the boundary.
        var result = await SearchAsync(stores, "\"systems design\"");

        Assert.Empty(result.Items);
    }

    [Fact]
    public async Task An_exact_phrase_with_an_excluded_term_follows_the_websearch_rules()
    {
        var stores = await EmptyStoresAsync();
        await SeedAsync(stores, Item("quiet", note: "The report holds an exact phrase only."));
        await SeedAsync(stores, Item("noisy", note: "The report holds an exact phrase and noise."));
        await SeedAsync(stores, Item("other", note: "The report holds an exact wording only."));

        // "exact phrase" matches as a phrase and -noise excludes every row that holds the term, as
        // websearch_to_tsquery builds the query and the code adapters parse it.
        var result = await SearchAsync(stores, "\"exact phrase\" -noise");

        Assert.Equal(["quiet"], result.Items.Select(item => item.Id));
    }

    [Fact]
    public async Task An_excluded_term_in_another_field_still_excludes_the_row()
    {
        var stores = await EmptyStoresAsync();
        await SeedAsync(stores, Item("noisy-note", note: "The report holds an exact phrase only."), text: "The text holds noise.");
        await SeedAsync(stores, Item("noisy-title", title: "noise", note: "The report holds an exact phrase only."));
        await SeedAsync(stores, Item("quiet", note: "The report holds an exact phrase only."));

        // The exclusion holds across the fields of the row: the phrase in one field and the excluded term in
        // another excludes the row, as the combined vector of the row does.
        var result = await SearchAsync(stores, "\"exact phrase\" -noise");

        Assert.Equal(["quiet"], result.Items.Select(item => item.Id));
    }

    [Fact]
    public async Task A_word_in_a_tag_is_found_and_reported_in_matchedIn()
    {
        var stores = await EmptyStoresAsync();
        await SeedAsync(stores, Item("tagged", title: "Notulen", tags: ["wachtrij", "rekenen"]));

        var result = await SearchAsync(stores, "wachtrij");

        var hit = Assert.Single(result.Items);
        Assert.Equal("tagged", hit.Id);
        Assert.Equal(["tags"], hit.MatchedIn);
    }

    [Fact]
    public async Task A_displayTitle_match_is_reported_as_title()
    {
        var stores = await EmptyStoresAsync();
        await SeedAsync(stores, Item("display", displayTitle: "De wachtrij van vanavond"));

        var result = await SearchAsync(stores, "wachtrij");

        var hit = Assert.Single(result.Items);
        Assert.Equal("display", hit.Id);
        Assert.Equal(["title"], hit.MatchedIn);
    }

    [Fact]
    public async Task A_merged_entity_answers_through_its_target()
    {
        var stores = await EmptyStoresAsync();
        await SeedAsync(stores, Item("item-x"));
        var merged = await stores.Knowledge.UpsertEntityAsync(KnowledgeA, "person", "Kleppmann", [], Ct);
        var target = await stores.Knowledge.UpsertEntityAsync(KnowledgeA, "person", "Martin Kleppmann", [], Ct);
        Assert.True(await stores.Knowledge.MergeEntityAsync(KnowledgeA, merged.Id, target.Id, Ct));
        Assert.True(await stores.Knowledge.AddLinkAsync(KnowledgeA, new KnowledgeLink("item-entity", "item-x", merged.Id, "owner"), Ct));

        var result = await SearchAsync(stores, "kleppmann");

        // The merged entity is not returned; its target is, with the merged name as an alias and the link moved to it.
        var hit = Assert.Single(result.Entities);
        Assert.Equal(target.Id, hit.Id);
        Assert.Equal(["item-x"], hit.ItemIds);
        var item = Assert.Single(result.Items);
        Assert.Equal("item-x", item.Id);
        Assert.Equal(["entity"], item.MatchedIn);
    }

    [Fact]
    public async Task The_excerpt_holds_at_most_200_characters_around_the_match()
    {
        var stores = await EmptyStoresAsync();
        var filler = string.Concat(Enumerable.Repeat("word ", 100));
        await SeedAsync(stores, Item("long-text"), text: filler + "quantum " + filler);

        var result = await SearchAsync(stores, "quantum");

        var hit = Assert.Single(result.Items);
        Assert.NotNull(hit.Excerpt);
        Assert.True(hit.Excerpt.Length <= 200);
        Assert.Contains("quantum", hit.Excerpt, StringComparison.Ordinal);
        Assert.Equal(["quantum"], Marked(hit));
    }

    /// <summary>The marked parts of the excerpt, after a check that the ranges are in order, apart and inside it.</summary>
    private static List<string> Marked(RecallItemHit hit)
    {
        var done = 0;
        foreach (var range in hit.Highlights)
        {
            Assert.True(range.Start >= done && range.End > range.Start && range.End <= hit.Excerpt!.Length);
            done = range.End;
        }

        return [.. hit.Highlights.Select(range => hit.Excerpt![range.Start..range.End])];
    }

    [Fact]
    public async Task Highlights_mark_every_occurrence_of_each_term_as_a_whole_word_without_case()
    {
        var stores = await EmptyStoresAsync();
        await SeedAsync(stores, Item("item-x", note: "Kafka and replication, not kafkaesque: KAFKA."));

        var result = await SearchAsync(stores, "kafka replication -noise");

        Assert.Equal(["Kafka", "replication", "KAFKA"], Marked(Assert.Single(result.Items)));
    }

    [Fact]
    public async Task A_phrase_is_one_highlight_and_an_overlapping_word_joins_it()
    {
        var stores = await EmptyStoresAsync();
        await SeedAsync(stores, Item("item-x", note: "An exact phrase, then exact words."));

        var result = await SearchAsync(stores, "\"exact phrase\" or phrase");

        Assert.Equal(["exact phrase"], Marked(Assert.Single(result.Items)));
    }

    [Fact]
    public async Task Markup_in_a_field_is_no_highlight()
    {
        var stores = await EmptyStoresAsync();
        await SeedAsync(stores, Item("item-x", note: "<i>kafka</i> & more"));

        var result = await SearchAsync(stores, "kafka");

        Assert.Equal(["kafka"], Marked(Assert.Single(result.Items)));
    }

    [Fact]
    public async Task An_item_without_an_excerpt_has_no_highlights()
    {
        var stores = await EmptyStoresAsync();
        await SeedAsync(stores, Item("item-x"));
        var entity = await stores.Knowledge.UpsertEntityAsync(KnowledgeA, "person", "Martin Kleppmann", [], Ct);
        Assert.True(await stores.Knowledge.AddLinkAsync(KnowledgeA, new KnowledgeLink("item-entity", "item-x", entity.Id, "owner"), Ct));

        var hit = Assert.Single((await SearchAsync(stores, "kleppmann")).Items);

        Assert.Null(hit.Excerpt);
        Assert.Empty(hit.Highlights);
    }

    [Fact]
    public async Task A_phrase_joined_with_or_is_one_alternative()
    {
        var stores = await EmptyStoresAsync();
        await SeedAsync(stores, Item("word", note: "A note about kafka."));
        await SeedAsync(stores, Item("phrase", note: "The report holds an exact phrase."));
        await SeedAsync(stores, Item("boundary", title: "An exact", note: "phrase here"));

        var result = await SearchAsync(stores, "\"exact phrase\" OR kafka");

        Assert.Equal(["phrase", "word"], result.Items.Select(item => item.Id).Order(StringComparer.Ordinal));
    }

    [Fact]
    public async Task An_exclusion_belongs_to_its_own_alternative()
    {
        var stores = await EmptyStoresAsync();
        await SeedAsync(stores, Item("both", note: "kafka with noise"));
        await SeedAsync(stores, Item("noisy", note: "replication with noise"));

        var result = await SearchAsync(stores, "replication -noise or kafka");

        Assert.Equal(["both"], result.Items.Select(item => item.Id));
    }

    [Fact]
    public async Task An_excluded_phrase_does_not_match_across_two_fields()
    {
        var stores = await EmptyStoresAsync();
        await SeedAsync(stores, Item("boundary", title: "Distributed systems", note: "design notes"));
        await SeedAsync(stores, Item("within", title: "Distributed systems design"));

        var result = await SearchAsync(stores, "distributed -\"systems design\"");

        Assert.Equal(["boundary"], result.Items.Select(item => item.Id));
    }

    [Fact]
    public async Task A_topic_phrase_does_not_match_across_two_fields()
    {
        var stores = await EmptyStoresAsync();
        await SeedAsync(stores, Item("item-x"));
        var topic = (await stores.Knowledge.CreateTopicAsync(KnowledgeA, "Distributed systems", "topic", "active", "design notes", null, Ct))!;
        Assert.True(await stores.Knowledge.AddLinkAsync(KnowledgeA, new KnowledgeLink("item-topic", "item-x", topic.Id, "owner"), Ct));

        var result = await SearchAsync(stores, "\"systems design\"");

        Assert.Empty(result.Topics);
        Assert.Empty(result.Items);
    }

    [Fact]
    public async Task An_excluded_term_in_the_name_drops_the_entity_an_alias_matches()
    {
        var stores = await EmptyStoresAsync();
        await SeedAsync(stores, Item("item-x"));
        var entity = await stores.Knowledge.UpsertEntityAsync(KnowledgeA, "person", "Martin Kleppmann", ["Martin"], Ct);
        Assert.True(await stores.Knowledge.AddLinkAsync(KnowledgeA, new KnowledgeLink("item-entity", "item-x", entity.Id, "owner"), Ct));

        var result = await SearchAsync(stores, "martin -kleppmann");

        Assert.Empty(result.Entities);
        Assert.Empty(result.Items);
    }

    [Fact]
    public async Task Terms_split_between_an_entity_name_and_an_alias_match_together()
    {
        var stores = await EmptyStoresAsync();
        await stores.Knowledge.UpsertEntityAsync(KnowledgeA, "person", "Martin Kleppmann", ["DDIA author"], Ct);

        var result = await SearchAsync(stores, "kleppmann author");

        Assert.Equal("Martin Kleppmann", Assert.Single(result.Entities).Name);
    }

    [Fact]
    public async Task An_item_only_a_claim_found_takes_the_claims_excerpt()
    {
        var stores = await EmptyStoresAsync();
        await SeedAsync(stores, Item("item-x", title: "Designing data-intensive applications"));
        await stores.Knowledge.AddClaimAsync(KnowledgeA, "item-x", "The service uses event sourcing", null, null, Ct);

        var result = await SearchAsync(stores, "sourcing");

        var hit = Assert.Single(result.Items);
        Assert.Equal(["claim"], hit.MatchedIn);
        Assert.Contains("event sourcing", hit.Excerpt);
        Assert.Equal(["sourcing"], Marked(hit));
    }

    [Fact]
    public async Task A_claim_does_not_bring_back_an_excluded_item()
    {
        var stores = await EmptyStoresAsync();
        await SeedAsync(stores, Item("item-x", title: "noise"));
        await stores.Knowledge.AddClaimAsync(KnowledgeA, "item-x", "The service uses event sourcing", null, null, Ct);

        var result = await SearchAsync(stores, "sourcing -noise");

        Assert.Empty(result.Items);
    }

    [Fact]
    public async Task The_field_weights_give_the_same_scores_on_every_adapter()
    {
        var stores = await EmptyStoresAsync();
        await SeedAsync(stores, Item("a", title: "wachtrij"));
        await SeedAsync(stores, Item("b", summary: "wachtrij"));
        await SeedAsync(stores, Item("c"), text: "wachtrij");
        await SeedAsync(stores, Item("two-tags", tags: ["wachtrij", "de wachtrij"]));
        await stores.Knowledge.UpsertEntityAsync(KnowledgeA, "person", "Wachtrij", ["De wachtrij"], Ct);
        await stores.Knowledge.CreateTopicAsync(KnowledgeA, "Wachtrij", "topic", "active", "wachtrij", null, Ct);

        var result = await SearchAsync(stores, "wachtrij");

        Assert.Equal(["a", "two-tags", "b", "c"], result.Items.Select(item => item.Id));
        Assert.Equal([1.0, 0.8, 0.4, 0.2], result.Items.Select(item => Math.Round(item.Score, 5)));
        Assert.Equal(2.0, Math.Round(Assert.Single(result.Entities).Score, 5)); // name and alias, both A
        Assert.Equal(1.4, Math.Round(Assert.Single(result.Topics).Score, 5)); // name A and description B
    }

    [Fact]
    public async Task A_repeated_term_adds_its_weight_for_each_occurrence_on_every_adapter()
    {
        var stores = await EmptyStoresAsync();
        await SeedAsync(stores, Item("titled", title: "wachtrij"));
        await SeedAsync(stores, Item("repeated"), text: string.Join(' ', Enumerable.Repeat("wachtrij", 6)));
        await SeedAsync(stores, Item("claimed"));
        await stores.Knowledge.AddClaimAsync(KnowledgeA, "claimed", "wachtrij wachtrij", null, null, Ct);
        await stores.Knowledge.UpsertEntityAsync(KnowledgeA, "person", "Wachtrij wachtrij", [], Ct);
        await stores.Knowledge.CreateTopicAsync(KnowledgeA, "Rijen", "topic", "active", "wachtrij, wachtrij", null, Ct);

        var result = await SearchAsync(stores, "wachtrij");

        Assert.Equal(["repeated", "titled", "claimed"], result.Items.Select(item => item.Id));
        Assert.Equal([1.2, 1.0, 0.8], result.Items.Select(item => Math.Round(item.Score, 5)));
        Assert.Equal(2.0, Math.Round(Assert.Single(result.Entities).Score, 5));
        Assert.Equal(0.8, Math.Round(Assert.Single(result.Topics).Score, 5));
    }

    [Fact]
    public async Task Terms_further_apart_score_lower_on_every_adapter()
    {
        var stores = await EmptyStoresAsync();
        // "far" is the newest, so only its lower score puts it below "near".
        await SeedAsync(stores, Item("far", capturedAt: "2026-12-02T00:00:00.000Z"), text: "fencing one two three token");
        await SeedAsync(stores, Item("near"), text: "fencing token");
        await SeedAsync(stores, Item("twice"), text: "fencing token fencing");

        var result = await SearchAsync(stores, "fencing token");

        // Each shortest span that holds both terms counts: its weight, divided by 1 plus the other words in it.
        Assert.Equal(["twice", "near", "far"], result.Items.Select(item => item.Id));
        Assert.Equal([0.4, 0.2, 0.05], result.Items.Select(item => Math.Round(item.Score, 5)));
    }

    [Fact]
    public async Task Terms_in_different_fields_score_by_the_distance_across_them_on_every_adapter()
    {
        var stores = await EmptyStoresAsync();
        await SeedAsync(stores, Item("adjacent", title: "fencing"), text: "token");
        await SeedAsync(stores, Item("apart", title: "fencing", note: "one", summary: "two", tags: ["three"]), text: "token");

        var result = await SearchAsync(stores, "fencing token");

        // A span over weights A and C counts their harmonic mean, 1/3; three words lie between the terms of "apart".
        Assert.Equal(["adjacent", "apart"], result.Items.Select(item => item.Id));
        Assert.Equal([0.33333, 0.08333], result.Items.Select(item => Math.Round(item.Score, 5)));
    }

    [Fact]
    public async Task Distant_terms_score_lower_in_claims_entities_and_topics_on_every_adapter()
    {
        var stores = await EmptyStoresAsync();
        await SeedAsync(stores, Item("item-x"));
        await stores.Knowledge.AddClaimAsync(KnowledgeA, "item-x", "fencing one two token", null, null, Ct);
        await stores.Knowledge.UpsertEntityAsync(KnowledgeA, "person", "Fencing one token", [], Ct);
        await stores.Knowledge.CreateTopicAsync(KnowledgeA, "Fencing", "topic", "active", "one token", null, Ct);

        var result = await SearchAsync(stores, "fencing token");

        Assert.Equal(0.13333, Math.Round(Assert.Single(result.Claims).Score, 5));
        Assert.Equal(0.5, Math.Round(Assert.Single(result.Entities).Score, 5));
        Assert.Equal(0.28571, Math.Round(Assert.Single(result.Topics).Score, 5));
    }

    [Fact]
    public async Task An_entity_or_topic_outside_its_group_limit_still_counts_for_its_item()
    {
        var stores = await EmptyStoresAsync();
        await SeedAsync(stores, Item("via-entity"));
        await SeedAsync(stores, Item("via-topic"));
        // Two entities and two topics outscore the linked one of each group, so the limit of 2 cuts the linked ones.
        foreach (var number in new[] { "een", "twee" })
        {
            await stores.Knowledge.UpsertEntityAsync(KnowledgeA, "person", "Wachtrij " + number, ["De wachtrij " + number], Ct);
            await stores.Knowledge.CreateTopicAsync(KnowledgeA, "Wachtrij " + number, "topic", "active", "wachtrij", null, Ct);
        }

        var entity = await stores.Knowledge.UpsertEntityAsync(KnowledgeA, "person", "Oude wachtrij", [], Ct);
        var topic = (await stores.Knowledge.CreateTopicAsync(KnowledgeA, "Overig", "topic", "active", "wachtrij", null, Ct))!;
        Assert.True(await stores.Knowledge.AddLinkAsync(KnowledgeA, new KnowledgeLink("item-entity", "via-entity", entity.Id, "owner"), Ct));
        Assert.True(await stores.Knowledge.AddLinkAsync(KnowledgeA, new KnowledgeLink("item-topic", "via-topic", topic.Id, "owner"), Ct));

        var result = await SearchAsync(stores, "wachtrij", limit: 2);

        Assert.Equal(["via-entity", "via-topic"], result.Items.Select(item => item.Id));
        Assert.Equal(2, result.Entities.Count);
        Assert.DoesNotContain(result.Entities, hit => hit.Id == entity.Id);
        Assert.Equal(2, result.Topics.Count);
        Assert.DoesNotContain(result.Topics, hit => hit.Id == topic.Id);
    }

    [Fact]
    public async Task A_claim_outside_the_claim_limit_still_counts_for_its_item()
    {
        var stores = await EmptyStoresAsync();
        await SeedAsync(stores, Item("titled", title: "wachtrij"));
        await SeedAsync(stores, Item("other"));
        await stores.Knowledge.AddClaimAsync(KnowledgeA, "titled", "wachtrij", null, null, Ct);
        await stores.Knowledge.AddClaimAsync(KnowledgeA, "other", "wachtrij wachtrij", null, null, Ct);

        var result = await SearchAsync(stores, "wachtrij", limit: 1);

        Assert.Single(result.Claims);
        var item = Assert.Single(result.Items);
        Assert.Equal("titled", item.Id);
        Assert.Equal(["title", "claim"], item.MatchedIn);
    }

    [Fact]
    public async Task A_claim_from_another_owners_item_is_not_returned()
    {
        var stores = await EmptyStoresAsync();
        await SeedAsync(stores, Item("b-item", owner: new ItemOwner("test", "b")));
        // Every capture distils into the instance owner's graph (D97): the claim row is A's, its source item is not.
        Assert.NotNull(await stores.Knowledge.AddClaimAsync(KnowledgeA, "b-item", "wachtrij", null, null, Ct));

        var result = await SearchAsync(stores, "wachtrij");

        Assert.Empty(result.Claims);
        Assert.Empty(result.Items);
    }

    [Fact]
    public async Task An_item_hit_carries_the_display_title_when_the_item_has_one()
    {
        var stores = await EmptyStoresAsync();
        await SeedAsync(stores, Item("both", title: "watch?v=1", displayTitle: "De wachtrij uitgelegd", capturedAt: "2026-12-02T00:00:00.000Z"));
        await SeedAsync(stores, Item("plain", title: "De wachtrij"));

        var result = await SearchAsync(stores, "wachtrij");

        Assert.Equal(["De wachtrij uitgelegd", "De wachtrij"], result.Items.Select(item => item.Title));
    }

    /// <summary>The audit of the recall slice (#474): ten questions over a mixed library, each with the item it must find and its rank.</summary>
    [Fact]
    public async Task Ten_questions_over_a_realistic_library_find_the_expected_item_first()
    {
        var stores = await EmptyStoresAsync();
        await SeedLibraryAsync(stores);
        (string Query, string Expected, int Rank)[] questions =
        [
            ("kleppmann", "ddia", 1),
            ("idempotency retries", "stripe", 1),
            ("fencing token", "locking", 1),
            ("\"event sourcing\"", "fowler", 1),
            ("wachtrij gemeente", "wachtrij", 1),
            ("kubernetes -helm", "probes", 1),
            ("raft or paxos", "raft", 1),
            ("data-intensive", "ddia", 1),
            ("postgres full text search", "pgfts", 1),
            ("sourdough starter", "bread", 1),
        ];

        var actual = new List<(string Query, string Expected, int Rank)>();
        foreach (var question in questions)
        {
            var ids = (await SearchAsync(stores, question.Query)).Items.Select(item => item.Id).ToList();
            Assert.DoesNotContain("b-private", ids);
            actual.Add((question.Query, question.Expected, ids.IndexOf(question.Expected) + 1));
        }

        Assert.Equal(questions, actual);
    }

    private static async Task SeedLibraryAsync(RecallStores stores)
    {
        await SeedAsync(stores, Item("ddia", title: "Designing Data-Intensive Applications", summary: "A book on replication, partitioning and transactions.", tags: ["books", "databases"]),
            "The book covers replication lag, consensus and stream processing in data systems.");
        await SeedAsync(stores, Item("stripe", title: "Designing robust and predictable APIs", summary: "How an idempotency key makes a request safe to send again.", tags: ["api"]),
            "Networks fail. Clients need retries with backoff, and idempotency keys stop a second charge.");
        await SeedAsync(stores, Item("locking", title: "How to do distributed locking", note: "Read before we use Redis locks.", archived: true),
            "A lock with a timeout is not safe without a fencing token that the storage service checks.");
        await SeedAsync(stores, Item("fowler", title: "Event Sourcing", summary: "Store every change of state as an event.", tags: ["architecture"]),
            "Event sourcing keeps the log of events. The current state is a projection of that log.");
        await SeedAsync(stores, Item("cqrs", title: "CQRS", summary: "Separate the read model from the write model."),
            "Teams often pair it with an event log; sourcing the state from events is optional.");
        await SeedAsync(stores, Item("wachtrij", note: "Wachtrij bij de gemeente: eerst online een afspraak maken.", tags: ["prive"]));
        await SeedAsync(stores, Item("probes", title: "Kubernetes liveness and readiness probes", tags: ["kubernetes"]),
            "A readiness probe removes a pod from the service until it can take traffic.");
        await SeedAsync(stores, Item("helm", title: "Helm charts for Kubernetes", tags: ["kubernetes"]),
            "Helm packages Kubernetes manifests into a chart.");
        await SeedAsync(stores, Item("raft", title: "In Search of an Understandable Consensus Algorithm", summary: "Raft splits consensus into leader election and log replication."),
            "Raft is equivalent to multi-Paxos in fault tolerance.");
        await SeedAsync(stores, Item("pgfts", title: "Chapter 12", displayTitle: "PostgreSQL full text search", tags: ["postgres", "databases"]),
            "Full text search in Postgres uses tsvector and tsquery with a GIN index.");
        await SeedAsync(stores, Item("vacuum", title: "Routine vacuuming", tags: ["postgres"]),
            "Postgres needs vacuum to reclaim storage. Autovacuum does this in the background.");
        await SeedAsync(stores, Item("bread", title: "Weekend bread", note: "The sourdough starter needs a feed the night before."),
            "Mix flour, water and starter. Fold the dough four times.");
        await SeedAsync(stores, Item("b-private", owner: new ItemOwner("test", "b"), title: "Kleppmann on fencing token retries"),
            "kubernetes raft wachtrij gemeente sourdough starter");

        var kleppmann = await stores.Knowledge.UpsertEntityAsync(KnowledgeA, "person", "Martin Kleppmann", [], Ct);
        foreach (var id in new[] { "ddia", "locking" })
        {
            Assert.True(await stores.Knowledge.AddLinkAsync(KnowledgeA, new KnowledgeLink("item-entity", id, kleppmann.Id, "owner"), Ct));
        }

        var topic = (await stores.Knowledge.CreateTopicAsync(KnowledgeA, "Distributed systems", "topic", "active", "Consensus, locking and replication.", null, Ct))!;
        foreach (var id in new[] { "ddia", "locking", "raft" })
        {
            Assert.True(await stores.Knowledge.AddLinkAsync(KnowledgeA, new KnowledgeLink("item-topic", id, topic.Id, "owner"), Ct));
        }

        await stores.Knowledge.AddClaimAsync(KnowledgeA, "locking", "A distributed lock needs a fencing token to be safe.", null, null, Ct);
    }
}
