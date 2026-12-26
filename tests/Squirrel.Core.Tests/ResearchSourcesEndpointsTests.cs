using Squirrel.Adapters;
using Squirrel.Core;
using Captures = Squirrel.Adapters.InMemoryCaptureStore;

namespace Squirrel.Tests;

/// <summary>Keep, skip, look and the switch "web" (capture contract v19) on the in-memory stores.</summary>
public class ResearchSourcesEndpointsTests
{
    private static readonly CallerIdentity A = new("github", "11111111", "instance owner");
    private static readonly CallerIdentity B = new("github", "22222222", "second user");
    private static readonly KnowledgeOwner Mine = new("github", "11111111");
    private static readonly ItemOwner MyItems = new("github", "11111111");
    private static readonly OwnerScope Everything = new(MyItems, true);

    /// <summary>Lets a test act between the search for a saved item and the decision, or take the id first.</summary>
    private sealed class HookedCaptures(Captures inner) : ICaptureStore
    {
        public Func<CaptureItem, Task>? BeforeCreate { get; set; }

        public async Task<CreateResult> CreateIfAbsentAsync(CaptureItem item, CancellationToken ct)
        {
            if (BeforeCreate is { } act)
            {
                BeforeCreate = null;
                await act(item);
            }

            return await inner.CreateIfAbsentAsync(item, ct);
        }

        public Task<CapturePage> ListAsync(OwnerScope scope, CaptureQuery query, CancellationToken ct) => inner.ListAsync(scope, query, ct);
        public Task<CapturePage> ListAsync(CaptureQuery query, CancellationToken ct) => inner.ListAsync(query, ct);
        public Task<CaptureCounts> CountAsync(OwnerScope scope, CaptureQuery query, CancellationToken ct) => inner.CountAsync(scope, query, ct);
        public Task<CaptureItem?> UpdateAsync(OwnerScope scope, string id, Func<CaptureItem, CaptureItem> change, CancellationToken ct) => inner.UpdateAsync(scope, id, change, ct);
        public Task<CaptureItem?> GetAsync(string id, CancellationToken ct) => inner.GetAsync(id, ct);
        public Task<CaptureItem?> GetAsync(OwnerScope scope, string id, CancellationToken ct) => inner.GetAsync(scope, id, ct);
        public Task<CaptureItem?> UpdatePipelineAsync(string id, Func<CaptureItem, CaptureItem> change, CancellationToken ct) => inner.UpdatePipelineAsync(id, change, ct);
        public Task<bool> DeleteAsync(OwnerScope scope, string id, CancellationToken ct) => inner.DeleteAsync(scope, id, ct);
        public Task<IReadOnlyList<TagSummary>> ListTagsAsync(OwnerScope scope, CancellationToken ct) => inner.ListTagsAsync(scope, ct);
        public Task<int> AssignMissingOwnerAsync(ItemOwner owner, int max, CancellationToken ct) => inner.AssignMissingOwnerAsync(owner, max, ct);
    }

    private readonly Captures captures = new();
    private readonly HookedCaptures hooked;
    private readonly InMemoryKnowledgeStore knowledge;
    private readonly InMemoryResearchStore research = new(TimeProvider.System);
    private readonly FakeProcessingQueue queue = new();
    private readonly ResearchEndpoints endpoints;

    public ResearchSourcesEndpointsTests()
    {
        hooked = new(captures);
        knowledge = new(captures);
        endpoints = new(research, knowledge, hooked, queue, AllowList.Parse("github:11111111,github:22222222"),
            OwnerPolicy.FromConfiguration("github:11111111", null), TimeProvider.System, new ListLogger<ResearchEndpoints>());
    }

    private static ResearchView View(EndpointResult result) => Assert.IsType<ResearchView>(result.Body);

    private static void Refused(EndpointResult result, int status, string code)
    {
        Assert.Equal(status, result.StatusCode);
        Assert.Equal(code, Assert.IsType<ErrorResponse>(result.Body).Error);
    }

    private static string Kept(EndpointResult result)
    {
        Assert.Equal(200, result.StatusCode);
        return Assert.IsType<KeptSourceResponse>(result.Body).ItemId;
    }

    private async Task<ResearchView> Start(string body = """{"question":"Can I run AI at home?"}""", CallerIdentity? caller = null) =>
        View(await endpoints.CreateAsync(caller ?? A, body, default));

    private async Task<ResearchView> Read(string id) => View(await endpoints.GetAsync(A, id, default));

    private async Task<string> Suggest(string id, string url = "https://github.com/acme/widget")
    {
        Assert.Equal(1, await research.AddSuggestionsAsync(id, [new ResearchSuggestion("", "Widget", url, "github", "It helps.", "", "", null)], 5, default));
        return (await research.ListSuggestionsAsync(Mine, id, default))![^1].Id;
    }

    private Task<EndpointResult> Keep(string id, string sid, CallerIdentity? caller = null) => endpoints.KeepSuggestionAsync(caller ?? A, id, sid, default);

    private Task<EndpointResult> Skip(string id, string sid, CallerIdentity? caller = null) => endpoints.SkipSuggestionAsync(caller ?? A, id, sid, default);

    private Task<EndpointResult> Look(string id, string qid, CallerIdentity? caller = null) => endpoints.LookAsync(caller ?? A, id, qid, default);

    private async Task<string> Question(string id, string text = "What does it cost?") =>
        (await research.AddQuestionAsync(Mine, id, text, default))!.Id;

    private async Task<IReadOnlyList<CaptureItem>> Items()
    {
        var page = await captures.ListAsync(Everything, new CaptureQuery([], [], null, CaptureQuery.MaxPageSize), default);
        return [.. await Task.WhenAll(page.Items.Select(async i => (await captures.GetAsync(i.Id, default))!))];
    }

    private async Task<string> Save(string url)
    {
        var item = new CaptureItem("saved", 2, url, null, null, null, "github", "summarised", "2026-11-01T00:00:00.000Z",
            "2026-11-01T00:00:00.000Z", "pwa/1", null, [], [], null, "2026-11-01T00:00:00.000Z")
        {
            Owner = MyItems,
        };
        await captures.CreateIfAbsentAsync(item, default);
        return item.Id;
    }

    [Fact]
    public async Task A_kept_source_is_one_item_on_the_topic_with_one_capture_job()
    {
        var id = (await Start()).Id;
        var sid = await Suggest(id);
        queue.Messages.Clear();

        var first = Kept(await Keep(id, sid));
        var second = Kept(await Keep(id, sid));

        Assert.Equal(first, second);
        var item = Assert.Single(await Items());
        Assert.Equal((first, "research/1", "https://github.com/acme/widget", "captured", (string?)null, MyItems),
            (item.Id, item.Client, item.Url, item.Status, item.Note, item.Owner));
        var view = await Read(id);
        Assert.Equal(first, Assert.Single(view.Sources).Id);
        Assert.Empty(view.Suggestions);
        var job = Assert.Single(queue.Messages);
        Assert.Equal((first, "captured", (string?)null, (string?)null), (job.ItemId, job.Reason, job.Kind, job.Lane));
        Refused(await Skip(id, sid), 409, "already-decided");
    }

    [Fact]
    public async Task A_kept_video_goes_to_the_media_lane()
    {
        var id = (await Start()).Id;
        var sid = await Suggest(id, "https://youtu.be/dQw4w9WgXcQ");
        queue.Messages.Clear();

        Kept(await Keep(id, sid));

        Assert.Equal("media", Assert.Single(queue.Messages).Lane);
        Assert.Equal("https://www.youtube.com/watch?v=dQw4w9WgXcQ", Assert.Single(await Items()).Url);
    }

    [Fact]
    public async Task A_kept_page_inside_a_repository_is_saved_and_not_the_repository()
    {
        var id = (await Start()).Id;
        await Save("https://github.com/acme/widget");
        var sid = await Suggest(id, "https://github.com/acme/widget/issues/12");

        var itemId = Kept(await Keep(id, sid));

        Assert.NotEqual("saved", itemId);
        Assert.Equal("https://github.com/acme/widget/issues/12", (await captures.GetAsync(itemId, default))!.Url);
    }

    [Fact]
    public async Task A_second_keep_after_a_failed_link_adds_the_link_and_renews_the_answer()
    {
        var id = (await Start()).Id;
        var sid = await Suggest(id);
        await Save("https://github.com/acme/widget");
        var run = (await research.BeginRunAsync(id, default))!.Value;
        await research.FinishRunAsync(id, run, new ResearchResult("Yes.", [], [], [], []), default);
        // The state after a first call that stored its decision and then failed to link.
        await research.DecideAsync(Mine, id, sid, SuggestionState.Kept, "saved", default);
        queue.Messages.Clear();

        Assert.Equal("saved", Kept(await Keep(id, sid)));
        Assert.Equal("saved", Kept(await Keep(id, sid)));

        Assert.Equal("saved", Assert.Single((await Read(id)).Sources).Id);
        var job = Assert.Single(queue.Messages);
        Assert.Equal((id, "research-run"), (job.ItemId, job.Kind));
    }

    [Fact]
    public async Task A_keep_that_decides_on_another_item_first_leaves_no_second_item()
    {
        var id = (await Start()).Id;
        var sid = await Suggest(id);
        queue.Messages.Clear();
        hooked.BeforeCreate = async _ =>
        {
            await Save("https://github.com/acme/widget");
            Kept(await Keep(id, sid));
            queue.Messages.Clear();
        };

        Assert.Equal("saved", Kept(await Keep(id, sid)));

        Assert.Equal("saved", Assert.Single(await Items()).Id);
        Assert.DoesNotContain(queue.Messages, m => m.Kind is null);
    }

    [Fact]
    public async Task An_address_the_user_saved_meanwhile_is_used_and_renews_the_answer()
    {
        var id = (await Start()).Id;
        var sid = await Suggest(id);
        await Save("https://github.com/Acme/Widget/");
        var run = (await research.BeginRunAsync(id, default))!.Value;
        await research.FinishRunAsync(id, run, new ResearchResult("Yes.", [], [], [], []), default);
        queue.Messages.Clear();

        Assert.Equal("saved", Kept(await Keep(id, sid)));

        Assert.Equal("pwa/1", Assert.Single(await Items()).Client);
        Assert.Equal("saved", Assert.Single((await Read(id)).Sources).Id);
        var job = Assert.Single(queue.Messages);
        Assert.Equal((id, "research-run"), (job.ItemId, job.Kind));
    }

    [Fact]
    public async Task A_deleted_item_is_not_made_again()
    {
        var id = (await Start()).Id;
        var sid = await Suggest(id);
        var itemId = Kept(await Keep(id, sid));
        await captures.DeleteAsync(Everything, itemId, default);

        Assert.Equal(itemId, Kept(await Keep(id, sid)));
        Assert.Empty(await Items());
    }

    [Fact]
    public async Task A_refused_queue_leaves_the_item_captured_and_answers_200()
    {
        var id = (await Start()).Id;
        var sid = await Suggest(id);
        queue.FailWith = new InvalidOperationException("queue down");

        var itemId = Kept(await Keep(id, sid));

        var item = Assert.Single(await Items());
        Assert.Equal((itemId, "captured"), (item.Id, item.Status));
    }

    [Fact]
    public async Task A_skipped_source_is_gone_and_cannot_be_kept()
    {
        var id = (await Start()).Id;
        var sid = await Suggest(id);

        Assert.Equal(204, (await Skip(id, sid)).StatusCode);
        Assert.Equal(204, (await Skip(id, sid)).StatusCode);

        Refused(await Keep(id, sid), 409, "already-decided");
        Assert.Empty(await Items());
        Assert.Empty((await Read(id)).Suggestions);
    }

    [Fact]
    public async Task A_skip_that_comes_in_between_removes_the_item_that_the_keep_made()
    {
        var id = (await Start()).Id;
        var sid = await Suggest(id);
        queue.Messages.Clear();
        hooked.BeforeCreate = _ => Skip(id, sid);

        Refused(await Keep(id, sid), 409, "already-decided");

        Assert.Empty(await Items());
        Assert.Empty(queue.Messages);
    }

    [Fact]
    public async Task An_id_that_another_owner_has_is_not_used()
    {
        var id = (await Start()).Id;
        var sid = await Suggest(id);
        hooked.BeforeCreate = item => captures.CreateIfAbsentAsync(item with { Owner = new ItemOwner("github", "22222222") }, default);

        await Assert.ThrowsAsync<InvalidOperationException>(() => Keep(id, sid));

        Assert.Single((await Read(id)).Suggestions);
    }

    [Fact]
    public async Task The_view_lists_the_waiting_suggestions_and_the_switch()
    {
        var created = await Start();
        var sid = await Suggest(created.Id);

        var view = await Read(created.Id);

        Assert.True(view.Web);
        Assert.NotNull(view.NextLookAt);
        var suggestion = Assert.Single(view.Suggestions);
        Assert.Equal((sid, "Widget", "https://github.com/acme/widget", "github", "It helps."),
            (suggestion.Id, suggestion.Title, suggestion.Url, suggestion.Place, suggestion.Reason));
    }

    [Fact]
    public async Task The_switch_is_set_at_the_start_and_by_a_patch()
    {
        var off = await Start("""{"question":"q","web":false}""");
        Assert.Equal((false, (string?)null), (off.Web, off.NextLookAt));
        queue.Messages.Clear();

        var on = View(await endpoints.PatchAsync(A, off.Id, """{"web":true}""", default));

        Assert.True(on.Web);
        Assert.NotNull(on.NextLookAt);
        Assert.Empty(queue.Messages);
        Assert.False(View(await endpoints.PatchAsync(A, off.Id, """{"web":false}""", default)).Web);
        Refused(await endpoints.PatchAsync(A, off.Id, """{"web":"yes"}""", default), 400, "invalid-body");
        Refused(await endpoints.CreateAsync(A, """{"question":"other","web":null}""", default), 400, "invalid-body");
        Assert.Single(await research.ListAsync(Mine, default));
    }

    [Fact]
    public async Task A_look_queues_one_job_and_a_second_call_queues_none()
    {
        var id = (await Start()).Id;
        var qid = await Question(id);
        queue.Messages.Clear();

        var first = await Look(id, qid);
        var second = await Look(id, qid);

        Assert.Equal((202, 202), (first.StatusCode, second.StatusCode));
        Assert.Equal((qid, "looking"), (Assert.IsType<ResearchQuestion>(first.Body).Id, ((ResearchQuestion)second.Body!).State));
        var job = Assert.Single(queue.Messages);
        Assert.Equal((qid, "research-look-question", "research-look", "knowledge"), (job.ItemId, job.Reason, job.Kind, job.Lane));
    }

    [Fact]
    public async Task A_look_is_refused_when_off_stopped_or_unknown()
    {
        var id = (await Start("""{"question":"q","web":false}""")).Id;
        var qid = await Question(id);
        queue.Messages.Clear();

        Refused(await Look(id, "unknown"), 404, "not-found");
        Refused(await Look("unknown", qid), 404, "not-found");
        Refused(await Look(id, qid), 409, "web-off");
        await endpoints.PatchAsync(A, id, """{"stopped":true}""", default);
        Refused(await Look(id, qid), 409, "research-stopped");
        Assert.Empty(queue.Messages);
    }

    [Fact]
    public async Task The_eleventh_look_of_a_day_is_refused()
    {
        var id = (await Start()).Id;
        for (var i = 0; i < 10; i++)
        {
            Assert.Equal(202, (await Look(id, await Question(id, $"Question {i}?"))).StatusCode);
        }

        var qid = await Question(id, "One more?");

        Refused(await Look(id, qid), 429, "too-many-looks");
    }

    [Fact]
    public async Task A_look_is_refused_and_not_counted_while_the_week_is_full()
    {
        var id = (await Start()).Id;
        var qid = await Question(id);
        var found = Enumerable.Range(0, 5)
            .Select(i => new ResearchSuggestion("", $"Found {i}", $"https://example.com/{i}", "github", "Why.", SuggestionState.Waiting, "", null))
            .ToList();
        Assert.Equal(5, await research.AddSuggestionsAsync(id, found, 5, default));
        var oldest = (await research.ListSuggestionsAsync(Mine, id, default))!.Min(s => CaptureValidator.ParseTimestamp(s.FoundAt)!.Value);
        queue.Messages.Clear();

        var refused = await Look(id, qid);

        Assert.Equal(429, refused.StatusCode);
        var body = Assert.IsType<WeekFullResponse>(refused.Body);
        Assert.Equal(("week-full", CaptureValidator.FormatTimestamp(oldest.AddDays(7))), (body.Error, body.LookAgainAt));
        Assert.Empty(queue.Messages);
        Assert.Equal("open", Assert.Single((await Read(id)).Questions).State);
        var other = (await Start("""{"question":"other"}""")).Id;
        for (var i = 0; i < 10; i++)
        {
            Assert.Equal(202, (await Look(other, await Question(other, $"Question {i}?"))).StatusCode);
        }
    }

    [Fact]
    public async Task A_look_that_cannot_be_queued_leaves_the_question_open()
    {
        var id = (await Start()).Id;
        var qid = await Question(id);
        queue.FailWith = new InvalidOperationException("queue down");

        await Assert.ThrowsAsync<InvalidOperationException>(() => Look(id, qid));

        Assert.Equal("open", Assert.Single((await Read(id)).Questions).State);
    }

    [Fact]
    public async Task The_sources_of_another_user_are_not_found()
    {
        var id = (await Start()).Id;
        var sid = await Suggest(id);
        var qid = await Question(id);
        var theirs = (await Start("""{"question":"theirs"}""", B)).Id;

        Refused(await Keep(id, sid, B), 404, "not-found");
        Refused(await Skip(id, sid, B), 404, "not-found");
        Refused(await Look(id, qid, B), 404, "not-found");
        Refused(await Keep(theirs, sid, B), 404, "not-found");
        Refused(await Skip(theirs, sid, B), 404, "not-found");
        Refused(await Look(theirs, qid, B), 404, "not-found");
        Assert.Single((await Read(id)).Suggestions);
    }

    [Fact]
    public async Task Without_a_login_or_a_listing_the_routes_refuse()
    {
        foreach (var (caller, status) in new (CallerIdentity?, int)[] { (null, 401), (new("github", "33", "stranger"), 403) })
        {
            Assert.Equal(status, (await endpoints.LookAsync(caller, "x", "y", default)).StatusCode);
            Assert.Equal(status, (await endpoints.KeepSuggestionAsync(caller, "x", "y", default)).StatusCode);
            Assert.Equal(status, (await endpoints.SkipSuggestionAsync(caller, "x", "y", default)).StatusCode);
        }
    }
}
