using Microsoft.Extensions.Logging;
using Squirrel.Core;

namespace Squirrel.Pipeline;

/// <summary>
/// The research run (D809; docs/pipeline-contract.md "Research"): the evidence of the topic and of recall, one Claude Code call without tools,
/// the cited new items join the topic, and the result is written for the run number of this job. Without a source there is no call.
/// The job has no item, history or follow-up. A failure never removes the last good answer.
/// </summary>
public sealed class ResearchRunJob(IResearchStore research, IKnowledgeStore knowledge, ResearchEvidence evidence, IClaudeCli cli, ClaudeOptions claude,
    IProcessingQueue queue, ILogger<ResearchRunJob> log) : IKindJob
{
    public const int MaxErrorLength = 200;

    public string Kind => JobKinds.ResearchRun;

    public async Task<KindJobResult> RunAsync(ProcessingMessage message, bool finalAttempt, CancellationToken ct)
    {
        int? run = null;
        try
        {
            // Null: stopped, gone or done by another job.
            run = await research.BeginRunAsync(message.ItemId, ct);
            return run is { } number && await research.GetForWorkerAsync(message.ItemId, ct) is { } current
                ? await ResearchAsync(current, number, ct)
                : KindJobResult.Done;
        }
        catch (Exception ex) when (finalAttempt && !ct.IsCancellationRequested)
        {
            await FailAsync(message.ItemId, ex.Message, run, CancellationToken.None);
            throw;
        }
    }

    public async Task<bool> GiveUpAsync(ProcessingMessage message, CancellationToken ct)
    {
        if (await research.BeginRunAsync(message.ItemId, ct) is not { } run)
        {
            return false;
        }

        await FailAsync(message.ItemId, "The research stopped after too many attempts.", run, ct);
        return true;
    }

    private async Task<KindJobResult> ResearchAsync(Research current, int run, CancellationToken ct)
    {
        var sources = await evidence.ReadAsync(current, withRecall: true, ct);
        if (sources.Count == 0)
        {
            await FinishAsync(current, run, new ResearchResult(null, [], [], [], []), ct);
            return KindJobResult.Done;
        }

        var questions = await research.ListQuestionsAsync(current.Owner, current.Id, ct) ?? [];
        var openQuestions = questions.Select(q => q.Text).ToList();
        var sourceIds = sources.Select(s => s.Id).ToHashSet(StringComparer.Ordinal);
        var userQuestions = questions.Where(q => q.Origin == ResearchOrigin.User).Select(q => q.Text).ToList();
        var (result, ended) = await CallAsync(ResearchPrompt.Request, ResearchPrompt.Schema, null);
        // An answer with citations and no finding does not fit: one more call, then the findings come from the answer.
        if (result is { Answer: not null, Findings.Count: 0 })
        {
            var (second, secondEnded) = await CallAsync(ResearchPrompt.FindingsRequest, ResearchPrompt.FindingsSchema, result);
            result = second switch
            {
                { Findings.Count: 0 } => result with { Findings = ResearchPrompt.FindingsFromAnswer(result.Answer, result.Citations) },
                { Answer: null } => second with { Answer = result.Answer, Citations = result.Citations },
                _ => second,
            };
            ended = secondEnded;
        }

        if (result is null)
        {
            return ended;
        }

        // The store refuses a link that exists, so only the items that are new to the topic join it.
        foreach (var id in result.Citations.Concat(result.Findings.SelectMany(f => f.Citations)).Distinct(StringComparer.Ordinal))
        {
            await knowledge.AddLinkAsync(current.Owner, new KnowledgeLink("item-topic", id, current.TopicId, "model", id), ct);
        }

        await FinishAsync(current, run, result, ct);
        return KindJobResult.Done;

        // No result: the run ended here, and the job ends with the given outcome.
        async Task<(ResearchResult? Result, KindJobResult Ended)> CallAsync(string request, string schema, ResearchResult? earlier)
        {
            var input = ResearchPrompt.Input(current.Question, current.Answer, openQuestions, sources, SummaryPrompt.NewNonce(), earlier);
            var output = await cli.RunAsync(
                SummaryPrompt.Arguments(claude.Model, request, schema, ResearchPrompt.SystemPrompt), input, claude.Timeout, ct);
            var envelope = ClaudeOutput.ParseEnvelope(output);
            switch (envelope.Kind)
            {
                case ClaudeOutputKind.QuotaLimit:
                    await research.WaitRunAsync(current.Id, run, ct);
                    return (null, KindJobResult.BlockedQuota);
                case ClaudeOutputKind.AuthFailure or ClaudeOutputKind.Error when earlier is not null:
                    return (WithoutSecond(envelope.Error!), KindJobResult.Done);
                case ClaudeOutputKind.AuthFailure:
                    await FailAsync(current.Id, envelope.Error!, run, ct);
                    return (null, KindJobResult.Done);
                case ClaudeOutputKind.Error:
                    throw new InvalidOperationException(envelope.Error);
            }

            try
            {
                return (ResearchPrompt.Parse(output.Stdout, sourceIds, userQuestions), KindJobResult.Done);
            }
            catch (InvalidOperationException ex) when (earlier is not null)
            {
                return (WithoutSecond(ex.Message), KindJobResult.Done);
            }

            // The first answer is valid, so a one more call without a usable output does not fail the run.
            ResearchResult WithoutSecond(string error)
            {
                log.LogWarning("Research {ResearchId}: the call for the findings gave none: {Error}", current.Id, error);
                return earlier!;
            }
        }
    }

    private async Task FinishAsync(Research current, int run, ResearchResult result, CancellationToken ct)
    {
        if (await research.FinishRunAsync(current.Id, run, result, ct))
        {
            await QueueAgainAsync(current.Id);
        }
    }

    private async Task FailAsync(string id, string error, int? run, CancellationToken ct)
    {
        log.LogWarning("Research {ResearchId} failed: {Error}", id, error);
        if (await research.FailRunAsync(id, Short(error), run, ct))
        {
            await QueueAgainAsync(id);
        }
    }

    /// <summary>The store already marked the run as queued, so a shutdown must not drop the job.</summary>
    private async Task QueueAgainAsync(string id)
    {
        try
        {
            await queue.EnqueueAsync(ResearchJobs.Run(id),
                CancellationToken.None);
        }
        catch (Exception ex)
        {
            log.LogWarning(ex, "Research {ResearchId}: the next run could not be queued.", id);
            await research.FailRunAsync(id, "The next run could not be queued.", null, CancellationToken.None);
        }
    }

    private static string Short(string error) => CaptureValidator.Truncate(CaptureValidator.StripNul(error), MaxErrorLength)!;
}
