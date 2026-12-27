using Microsoft.Extensions.Logging;
using Squirrel.Core;

namespace Squirrel.Pipeline;

/// <summary>
/// The chat turn of a research (D809; docs/pipeline-contract.md "Research"): the sources of the topic only, the last answered turns,
/// one Claude Code call without tools, and only citations of those sources. Without a source there is no call.
/// The job writes its own message, never the research.
/// </summary>
public sealed class ResearchChatJob(IResearchStore research, ResearchEvidence evidence, IClaudeCli cli, ClaudeOptions claude,
    ILogger<ResearchChatJob> log) : IKindJob
{
    public const string NoSourceAnswer = "The sources of this topic do not answer this question.";

    public const int MaxErrorLength = 200;

    public string Kind => JobKinds.ResearchChat;

    public async Task<KindJobResult> RunAsync(ProcessingMessage message, bool finalAttempt, CancellationToken ct)
    {
        try
        {
            // Gone or finished: a duplicate job.
            return await OpenAsync(message.ItemId, ct) is { } turn ? await AnswerAsync(turn, ct) : KindJobResult.Done;
        }
        catch (Exception ex) when (finalAttempt && !ct.IsCancellationRequested)
        {
            await FailAsync(message.ItemId, ex.Message, CancellationToken.None);
            throw;
        }
    }

    public async Task<bool> GiveUpAsync(ProcessingMessage message, CancellationToken ct)
    {
        if (await OpenAsync(message.ItemId, ct) is not { } turn)
        {
            return false;
        }

        await FailAsync(turn.Id, "The chat turn stopped after too many attempts.", ct);
        return true;
    }

    private async Task<ResearchMessage?> OpenAsync(string id, CancellationToken ct) =>
        await research.GetMessageForWorkerAsync(id, ct) is { Status: not (AskStatus.Answered or AskStatus.Failed) } turn ? turn : null;

    private async Task<KindJobResult> AnswerAsync(ResearchMessage turn, CancellationToken ct)
    {
        if (!await research.SetMessageStatusAsync(turn.Id, AskStatus.Answering, null, ct)
            || await research.GetForWorkerAsync(turn.ResearchId, ct) is not { } current)
        {
            return KindJobResult.Done; // finished or deleted meanwhile: no call
        }

        var sources = await evidence.ReadAsync(current, withRecall: false, ct, turn.Question);
        if (sources.Count == 0)
        {
            await research.CompleteMessageAsync(turn.Id, NoSourceAnswer, [], false, FindingKind.OneSource, ct);
            return KindJobResult.Done;
        }

        var findings = await research.ListFindingsAsync(current.Owner, current.Id, ct) ?? [];
        var earlier = (await research.ListMessagesAsync(current.Owner, current.Id, ct) ?? [])
            .TakeWhile(m => m.Id != turn.Id)
            .Where(m => m.Status == AskStatus.Answered)
            .TakeLast(ResearchChatPrompt.MaxTurns)
            .ToList();
        var output = await cli.RunAsync(
            SummaryPrompt.Arguments(claude.Model, ResearchChatPrompt.Request, ResearchChatPrompt.Schema, ResearchChatPrompt.SystemPrompt),
            ResearchChatPrompt.Input(turn.Question, current.Answer, current.Citations, findings, earlier, sources, SummaryPrompt.NewNonce()),
            claude.Timeout, ct);
        var envelope = ClaudeOutput.ParseEnvelope(output);
        switch (envelope.Kind)
        {
            case ClaudeOutputKind.QuotaLimit:
                await research.SetMessageStatusAsync(turn.Id, AskStatus.WaitingQuota, null, ct);
                return KindJobResult.BlockedQuota;
            case ClaudeOutputKind.AuthFailure:
                await FailAsync(turn.Id, envelope.Error!, ct);
                return KindJobResult.Done;
            case ClaudeOutputKind.Error:
                throw new InvalidOperationException(envelope.Error);
        }

        var result = ResearchChatPrompt.Parse(output.Stdout, sources.Select(s => s.Id).ToHashSet(StringComparer.Ordinal));
        await research.CompleteMessageAsync(turn.Id, result.Answer, result.Citations, result.Answered, result.Kind, ct);
        return KindJobResult.Done;
    }

    private async Task FailAsync(string id, string error, CancellationToken ct)
    {
        log.LogWarning("Chat turn {MessageId} failed: {Error}", id, error);
        await research.SetMessageStatusAsync(id, AskStatus.Failed, CaptureValidator.Truncate(CaptureValidator.StripNul(error), MaxErrorLength), ct);
    }
}
