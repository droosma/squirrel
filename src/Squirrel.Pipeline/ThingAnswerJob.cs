using System.Text.Json;
using Squirrel.Core;

namespace Squirrel.Pipeline;

public sealed class ThingAnswerJob(ICaptureStore items, IStepStore steps, IContentStore content, FoundItems found, TimeProvider time) : IKindJob
{
    public string Kind => JobKinds.ThingAnswer;

    public Task<KindJobResult> RunAsync(ProcessingMessage message, bool finalAttempt, CancellationToken cancellationToken) =>
        RunAsync(message, finalAttempt, _ => Task.CompletedTask, cancellationToken);

    public async Task<KindJobResult> RunAsync(ProcessingMessage message, bool finalAttempt, Func<CancellationToken, Task> confirmLease, CancellationToken cancellationToken)
    {
        if (await items.GetAsync(message.ItemId, cancellationToken) is not { } item)
        {
            return KindJobResult.Done;
        }

        var context = new PipelineContext(item) { LeaseCheck = confirmLease };
        if (await content.ReadAsync(item.Id, Artifacts.Text, cancellationToken) is { } text)
        {
            context.Text = text;
        }

        var startedAt = CaptureValidator.FormatTimestamp(time.GetUtcNow());
        var outcome = await found.RunAsync(context, cancellationToken);
        var result = outcome.Result is null ? (JsonElement?)null : JsonSerializer.SerializeToElement(outcome.Result);
        await context.ConfirmLeaseAsync(cancellationToken);
        await steps.AddAsync(item.Id, new CaptureStep(found.Step, found.Name, found.Version, outcome.Status, startedAt,
            CaptureValidator.FormatTimestamp(time.GetUtcNow()), result, outcome.Error, Guid.NewGuid().ToString(), StepConfig.Hash(found)), cancellationToken);
        return await LimitedAsync(item.Id, cancellationToken) ? KindJobResult.Later(UntilNextDay()) : KindJobResult.Done;
    }

    /// <summary>True when the limit of the day stopped the item of a thing that the user said yes to.</summary>
    private async Task<bool> LimitedAsync(string itemId, CancellationToken cancellationToken)
    {
        async Task<CaptureStep?> Latest(string step) => (await steps.LatestStepsAsync([itemId], step, cancellationToken)).GetValueOrDefault(itemId);
        var answers = await Latest(PipelineSteps.Answers);
        var given = ThingAnswer.Of(answers);
        var last = await Latest(PipelineSteps.Found);
        var now = time.GetUtcNow();
        return StoredThing.Of(await Latest(PipelineSteps.Things), await Latest(PipelineSteps.Repos), answers)
            .Any(t => t.Waiting(given, last, now) is { DailyLimit: true });
    }

    private TimeSpan UntilNextDay()
    {
        var now = time.GetUtcNow();
        return new DateTimeOffset(now.UtcDateTime.Date.AddDays(1), TimeSpan.Zero) - now;
    }
}
