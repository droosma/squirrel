using System.Text.Json;
using Squirrel.Core;

namespace Squirrel.Tests;

/// <summary>The asks routes (capture contract v11).</summary>
public class AskEndpointsTests
{
    private static readonly CallerIdentity A = new("github", "11111111", "instance owner");
    private static readonly CallerIdentity B = new("github", "22222222", "second user");

    private readonly FakeAskStore store = new();
    private readonly FakeProcessingQueue queue = new();
    private readonly AskEndpoints endpoints;

    public AskEndpointsTests() =>
        endpoints = new AskEndpoints(store, queue, AllowList.Parse("github:11111111,github:22222222"),
            OwnerPolicy.FromConfiguration("github:11111111", null), new ListLogger<AskEndpoints>());

    /// <summary>Asks in creation order; the token is the offset. The shared adapter suite covers the real order and tokens.</summary>
    private sealed class FakeAskStore : IAskStore
    {
        private readonly List<Ask> asks = [];

        public Task<Ask> CreateAsync(ItemOwner owner, string question, CancellationToken ct)
        {
            var ask = new Ask($"ask-{asks.Count}", owner, question, AskStatus.Pending, null, [], null, "2026-12-01T00:00:00.000Z", null, null);
            asks.Add(ask);
            return Task.FromResult(ask);
        }

        public async Task<Ask?> GetAsync(ItemOwner owner, string id, CancellationToken ct) =>
            await GetForWorkerAsync(id, ct) is { } ask && ask.Owner == owner ? ask : null;

        public Task<Ask?> GetForWorkerAsync(string id, CancellationToken ct) => Task.FromResult(asks.SingleOrDefault(a => a.Id == id));

        public Task<AskPage> ListAsync(ItemOwner owner, string? continuationToken, int pageSize, CancellationToken ct)
        {
            var skip = 0;
            if (continuationToken is not null && !int.TryParse(continuationToken, out skip))
            {
                throw new InvalidContinuationTokenException();
            }

            var mine = asks.Where(a => a.Owner == owner).ToList();
            var next = skip + pageSize < mine.Count ? $"{skip + pageSize}" : null;
            return Task.FromResult(new AskPage([.. mine.Skip(skip).Take(pageSize)], next));
        }

        public Task<bool> SetStatusAsync(string id, string status, string? error, CancellationToken ct) =>
            Update(id, ask => ask with { Status = status, Error = error });

        public Task<bool> CompleteAsync(string id, string answer, IReadOnlyList<string> citations, string evidenceJson, CancellationToken ct) =>
            Update(id, ask => ask with { Status = AskStatus.Answered, Answer = answer, Citations = citations, EvidenceJson = evidenceJson, AnsweredAt = ask.CreatedAt });

        private Task<bool> Update(string id, Func<Ask, Ask> change)
        {
            var index = asks.FindIndex(a => a.Id == id);
            if (index >= 0)
            {
                asks[index] = change(asks[index]);
            }

            return Task.FromResult(index >= 0);
        }
    }

    private Task<EndpointResult> Create(CallerIdentity? caller, string question) =>
        endpoints.CreateAsync(caller, JsonSerializer.Serialize(new { question }), default);

    private async Task<AskView> Created(CallerIdentity caller, string question) =>
        Assert.IsType<AskView>((await Create(caller, question)).Body);

    private Task<EndpointResult> List(CallerIdentity? caller, params (string Name, string Value)[] query) =>
        endpoints.ListAsync(caller, name => query.Where(p => p.Name == name).Select(p => p.Value).ToList(), default);

    private static string Code(EndpointResult result) => Assert.IsType<ErrorResponse>(result.Body).Error;

    [Fact]
    public async Task Create_stores_a_pending_ask_and_queues_one_ask_job()
    {
        var result = await Create(A, "  What\0 do I know?  ");

        Assert.Equal(202, result.StatusCode);
        var view = Assert.IsType<AskView>(result.Body);
        Assert.Equal("What do I know?", view.Question);
        Assert.Equal(AskStatus.Pending, view.Status);
        Assert.Empty(view.Citations);
        Assert.Null(view.Answer);
        Assert.Null(view.Evidence);
        Assert.Equal(new ItemOwner("github", "11111111"), (await store.GetForWorkerAsync(view.Id, default))!.Owner);
        Assert.Equal(new ProcessingMessage(view.Id, ProcessingReason.Ask, Kind: JobKinds.Ask, Lane: QueueLanes.Ask), Assert.Single(queue.Messages));
    }

    [Theory]
    [InlineData(1, 202)]
    [InlineData(500, 202)]
    [InlineData(501, 400)]
    public async Task The_question_holds_1_to_500_characters_after_the_trim(int length, int status)
    {
        var result = await Create(A, $" {new string('q', length)} ");

        Assert.Equal(status, result.StatusCode);
        Assert.Equal(status == 202 ? 1 : 0, queue.Messages.Count);
    }

    [Theory]
    [InlineData("""{"question":""}""", "invalid-question")]
    [InlineData("""{"question":" \u0000 "}""", "invalid-question")]
    [InlineData("not json", "invalid-body")]
    [InlineData("[]", "invalid-body")]
    [InlineData("{}", "invalid-body")]
    [InlineData("""{"question":1}""", "invalid-body")]
    [InlineData("""{"question":"\ud800"}""", "invalid-body")]
    public async Task A_body_without_a_valid_question_is_400_and_nothing_is_stored(string body, string code)
    {
        var result = await endpoints.CreateAsync(A, body, default);

        Assert.Equal(400, result.StatusCode);
        Assert.Equal(code, Code(result));
        Assert.Empty(queue.Messages);
        Assert.Empty((await store.ListAsync(new ItemOwner("github", "11111111"), null, 10, default)).Items);
    }

    [Fact]
    public async Task An_ask_that_cannot_be_queued_is_failed()
    {
        queue.FailWith = new InvalidOperationException("queue down");

        await Assert.ThrowsAsync<InvalidOperationException>(() => Create(A, "question"));

        var ask = Assert.Single((await store.ListAsync(new ItemOwner("github", "11111111"), null, 10, default)).Items);
        Assert.Equal(AskStatus.Failed, ask.Status);
        Assert.NotNull(ask.Error);
    }

    [Fact]
    public async Task Get_returns_the_answer_citations_and_evidence_of_an_answered_ask()
    {
        var id = (await Created(A, "question")).Id;
        await store.CompleteAsync(id, "An answer [1]", ["item"], """{"items":[],"claims":[],"entities":[],"topics":[]}""", default);

        var result = await endpoints.GetAsync(A, id, default);

        Assert.Equal(200, result.StatusCode);
        var view = Assert.IsType<AskView>(result.Body);
        Assert.Equal(AskStatus.Answered, view.Status);
        Assert.Equal("An answer [1]", view.Answer);
        Assert.Equal(["item"], view.Citations);
        Assert.NotNull(view.AnsweredAt);
        Assert.Contains("\"evidence\":{\"items\":[]", JsonSerializer.Serialize(view, SquirrelJson.Options));
    }

    [Fact]
    public async Task List_get_and_rerun_see_only_the_callers_asks()
    {
        var mine = await Created(A, "mine");
        var theirs = await Created(B, "theirs");

        var listed = Assert.IsType<AskListResponse>((await List(A)).Body);
        Assert.Equal([mine.Id], listed.Items.Select(a => a.Id));
        foreach (var result in new[]
        {
            await endpoints.GetAsync(A, theirs.Id, default),
            await endpoints.RerunAsync(A, theirs.Id, default),
            await endpoints.GetAsync(A, "unknown", default),
        })
        {
            Assert.Equal(404, result.StatusCode);
            Assert.Equal("not-found", Code(result));
        }

        Assert.Equal(2, queue.Messages.Count);
    }

    [Fact]
    public async Task Rerun_makes_a_new_queued_ask_and_keeps_the_old_one()
    {
        var old = await Created(A, "question");
        await store.SetStatusAsync(old.Id, AskStatus.Failed, "boom", default);

        var result = await endpoints.RerunAsync(A, old.Id, default);

        Assert.Equal(202, result.StatusCode);
        var rerun = Assert.IsType<AskView>(result.Body);
        Assert.NotEqual(old.Id, rerun.Id);
        Assert.Equal("question", rerun.Question);
        Assert.Equal(AskStatus.Pending, rerun.Status);
        Assert.Equal(rerun.Id, queue.Messages[^1].ItemId);
        Assert.Equal(AskStatus.Failed, (await store.GetForWorkerAsync(old.Id, default))!.Status);
    }

    [Fact]
    public async Task List_pages_with_the_continuation_token()
    {
        for (var i = 0; i < 21; i++)
        {
            await Created(A, $"question {i}");
        }

        var first = Assert.IsType<AskListResponse>((await List(A, ("pageSize", ""))).Body);
        Assert.Equal(20, first.Items.Count);
        var second = Assert.IsType<AskListResponse>((await List(A, ("continuationToken", first.ContinuationToken!))).Body);
        Assert.Single(second.Items);
        Assert.Null(second.ContinuationToken);
        Assert.Equal(21, first.Items.Concat(second.Items).Select(a => a.Id).Distinct().Count());
    }

    [Theory]
    [InlineData("1", 1)]
    [InlineData("50", 50)]
    [InlineData("999999999999999999999", 50)]
    public async Task The_page_size_is_capped_at_50(string pageSize, int count)
    {
        for (var i = 0; i < 51; i++)
        {
            await Created(A, "question");
        }

        Assert.Equal(count, Assert.IsType<AskListResponse>((await List(A, ("pageSize", pageSize))).Body).Items.Count);
    }

    [Theory]
    [InlineData("pageSize", "0", "invalid-page-size")]
    [InlineData("pageSize", "-1", "invalid-page-size")]
    [InlineData("pageSize", "many", "invalid-page-size")]
    [InlineData("continuationToken", "!", "invalid-continuation-token")]
    public async Task A_bad_query_is_400(string name, string value, string code)
    {
        var result = await List(A, (name, value));

        Assert.Equal(400, result.StatusCode);
        Assert.Equal(code, Code(result));
    }

    [Theory]
    [InlineData(null, 401)]
    [InlineData("99999999", 403)]
    public async Task Every_route_refuses_a_caller_who_is_not_allowed(string? userId, int status)
    {
        var caller = userId is null ? null : new CallerIdentity("github", userId, "stranger");

        Assert.Equal(status, (await Create(caller, "question")).StatusCode);
        Assert.Equal(status, (await List(caller)).StatusCode);
        Assert.Equal(status, (await endpoints.GetAsync(caller, "id", default)).StatusCode);
        Assert.Equal(status, (await endpoints.RerunAsync(caller, "id", default)).StatusCode);
        Assert.Empty(queue.Messages);
    }
}
