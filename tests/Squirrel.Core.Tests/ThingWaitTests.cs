using System.Text.Json;
using Microsoft.Extensions.Logging.Abstractions;
using Squirrel.Core;

namespace Squirrel.Tests;

/// <summary>A yes that waits (docs/pipeline-contract.md "Answers on a guess").</summary>
public class ThingWaitTests
{
    private const string Url = "https://example.com/dune";
    private const string Today = "2026-12-29T01:00:00.000Z";
    private static readonly DateTimeOffset Now = new(2026, 12, 29, 10, 0, 0, TimeSpan.Zero);
    private static readonly StoredThing Thing = new("book", "Dune", null, null, null, [], ToolStatus.Confirmed, Url, null,
        new Dictionary<string, JsonElement>(), null, null);
    private static readonly ThingAnswer Yes = new("book", "Dune", null, Url, null, ThingAnswer.Yes, 2, Today);

    private static CaptureStep Step(string? result, string status = StepStatus.Done, string? finishedAt = Today) =>
        new(PipelineSteps.Found, "FoundItems", "1", status, null, finishedAt,
            result is null ? null : JsonDocument.Parse(result).RootElement, null);

    [Theory]
    [InlineData(null)]
    [InlineData("[]")]
    [InlineData("{}")]
    [InlineData("""{"found":{}}""")]
    [InlineData("""{"found":[1,{},{"kind":"book"},{"kind":"book","name":"Emma","itemId":"x"}]}""")]
    [InlineData("""{"found":[],"answersSeen":"2"}""")]
    [InlineData("""{"found":[],"answersSeen":1}""")]
    public void A_result_that_does_not_settle_the_answer_leaves_it_waiting(string? result) =>
        Assert.Equal(new ThingWait(Yes, false), Thing.Waiting([Yes], Step(result), Now));

    [Fact]
    public void Without_a_result_or_with_a_failed_one_the_answer_waits()
    {
        Assert.Equal(new ThingWait(Yes, false), Thing.Waiting([Yes], null, Now));
        Assert.Equal(new ThingWait(Yes, false), Thing.Waiting([Yes], Step("""{"found":[],"answersSeen":2}""", StepStatus.Failed), Now));
        Assert.Null(Thing.Waiting([Yes], Step("""{"found":[],"answersSeen":2}"""), Now));
    }

    [Theory]
    [InlineData(Today, true)]
    [InlineData("2026-12-28T23:59:00.000Z", false)]
    [InlineData(null, false)]
    public void The_limit_of_the_day_counts_only_on_its_day(string? finishedAt, bool limited) =>
        Assert.Equal(new ThingWait(Yes, limited), Thing.Waiting([Yes],
            Step("""{"found":[{"kind":"book","name":"Dune","skipped":"daily-limit"}],"answersSeen":2}""", finishedAt: finishedAt), Now));

    [Fact]
    public async Task An_answer_on_an_item_that_is_deleted_during_the_write_is_not_found()
    {
        var store = new InMemoryCaptureStore();
        var service = new CaptureService(store, new FakeProcessingQueue(), TimeProvider.System, NullLogger<CaptureService>.Instance, store,
            thingLabels: new ThingLabels(new Dictionary<string, string> { ["book"] = "Books" }));
        await service.CaptureAsync(CaptureValidatorTests.Valid(), new ItemOwner("test", "test"), CancellationToken.None);
        var id = CaptureValidatorTests.Id;
        var things = JsonSerializer.SerializeToElement(new { things = new[] { new { kind = "book", name = "Dune", status = ToolStatus.Guess, url = Url } } });
        await store.AddAsync(id, new CaptureStep(PipelineSteps.Things, "Things", "1", StepStatus.Done, null, null, things, null), CancellationToken.None);
        store.BeforeAddIfCount = () => store.Items.Remove(id);

        var outcome = await service.AnswerThingAsync(new OwnerScope(new ItemOwner("test", "test"), IncludeUnowned: true), id,
            new ThingAnswerRequest("book", "Dune", null, Url, ThingAnswer.Yes), CancellationToken.None);

        Assert.Equal(ThingAnswerOutcome.NotFound, outcome);
    }
}
