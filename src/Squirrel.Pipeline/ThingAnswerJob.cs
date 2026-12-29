using System.Text.Json;
using Squirrel.Core;

namespace Squirrel.Pipeline;

public sealed class ThingAnswerJob(ICaptureStore items, IStepStore steps, IContentStore content, FoundItems found, TimeProvider time) : IKindJob
{
    public string Kind => JobKinds.ThingAnswer;

    public async Task<KindJobResult> RunAsync(ProcessingMessage message, bool finalAttempt, CancellationToken cancellationToken)
    {
        if (await items.GetAsync(message.ItemId, cancellationToken) is not { } item)
        {
            return KindJobResult.Done;
        }

        var context = new PipelineContext(item);
        if (await content.ReadAsync(item.Id, Artifacts.Text, cancellationToken) is { } text)
        {
            context.Text = text;
        }

        var startedAt = CaptureValidator.FormatTimestamp(time.GetUtcNow());
        var outcome = await found.RunAsync(context, cancellationToken);
        var result = outcome.Result is null ? (JsonElement?)null : JsonSerializer.SerializeToElement(outcome.Result);
        await steps.AddAsync(item.Id, new CaptureStep(found.Step, found.Name, found.Version, outcome.Status, startedAt,
            CaptureValidator.FormatTimestamp(time.GetUtcNow()), result, outcome.Error, Guid.NewGuid().ToString(), StepConfig.Hash(found)), cancellationToken);
        return KindJobResult.Done;
    }
}
