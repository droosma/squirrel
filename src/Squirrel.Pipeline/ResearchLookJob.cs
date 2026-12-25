using Microsoft.Extensions.Logging;
using Squirrel.Core;

namespace Squirrel.Pipeline;

/// <summary>
/// The look for new sources (D824; docs/pipeline-contract.md "New sources"): one Claude Code call writes short searches, the worker asks
/// the places, drops the addresses that the owner saved or the research has, and a second call chooses suggestions from titles and
/// descriptions. Both calls have no tools. A look never changes the answer, findings, status or error of the research, and queues no run.
/// </summary>
public sealed class ResearchLookJob(IResearchStore research, ICaptureStore items, OwnerPolicy owners, IReadOnlyList<ISourceSearch> places,
    IClaudeCli cli, ClaudeOptions claude, TimeProvider time, ILogger<ResearchLookJob> log) : IKindJob
{
    public string Kind => JobKinds.ResearchLook;

    private sealed record Found(FoundSource Source, string Place);

    public async Task<KindJobResult> RunAsync(ProcessingMessage message, bool finalAttempt, CancellationToken ct)
    {
        var questionId = QuestionId(message);
        try
        {
            var result = await LookAsync(message.ItemId, questionId, ct);
            // A look that waits for quota stays on.
            if (questionId is not null && result.Status == KindJobStatus.Done)
            {
                await research.EndLookAsync(questionId, ct);
            }

            return result;
        }
        catch (Exception) when (finalAttempt && questionId is not null && !ct.IsCancellationRequested)
        {
            await research.EndLookAsync(questionId, CancellationToken.None);
            throw;
        }
    }

    public async Task<bool> GiveUpAsync(ProcessingMessage message, CancellationToken ct)
    {
        if (QuestionId(message) is { } questionId)
        {
            await research.EndLookAsync(questionId, ct);
        }

        return true;
    }

    private static string? QuestionId(ProcessingMessage message) =>
        message.Reason == ProcessingReason.ResearchLookQuestion ? message.ItemId : null;

    /// <param name="id">The research id of a weekly look, else the question id.</param>
    /// <param name="questionId">Null in a weekly look.</param>
    /// <param name="ct">Cancels the look.</param>
    private async Task<KindJobResult> LookAsync(string id, string? questionId, CancellationToken ct)
    {
        var looking = questionId is null ? null : await research.GetQuestionForWorkerAsync(questionId, ct);
        if (questionId is not null && looking?.Question.State != QuestionState.Looking)
        {
            return KindJobResult.Done;
        }

        if (await OnAsync(looking?.ResearchId ?? id, ct) is not { } current
            || await research.ListSuggestionsAsync(current.Owner, current.Id, ct) is not { } known
            || !await HasRoomAsync(current, known, weekly: looking is null, ct))
        {
            return KindJobResult.Done;
        }

        var question = looking?.Question.Text ?? current.Question;
        var answer = looking is null ? current.Answer : null;
        var open = looking is null
            ? (await research.ListQuestionsAsync(current.Owner, current.Id, ct) ?? []).Select(q => q.Text).ToList()
            : null;

        var (output, blocked) = await CallAsync(current, ResearchLookPrompt.SearchRequest, ResearchLookPrompt.SearchSchema,
            ResearchLookPrompt.SearchSystemPrompt, ResearchLookPrompt.SearchInput(question, answer, open, SummaryPrompt.NewNonce()), ct);
        if (output is null)
        {
            return blocked;
        }

        var found = await SearchAsync(current.Id, ResearchLookPrompt.Searches(output, [current.Question, question]), ct);
        var candidates = found is null ? [] : await NewAsync(current, found, known, ct);
        if (candidates.Count == 0)
        {
            return KindJobResult.Done;
        }

        (output, blocked) = await CallAsync(current, ResearchLookPrompt.ChoiceRequest, ResearchLookPrompt.ChoiceSchema,
            ResearchLookPrompt.ChoiceSystemPrompt,
            ResearchLookPrompt.ChoiceInput(question, answer, open, candidates.Values.Select(f => f.Source).ToList(), SummaryPrompt.NewNonce()), ct);
        if (output is null)
        {
            return blocked;
        }

        var chosen = ResearchLookPrompt.Choices(output, candidates)
            .Select(c => new ResearchSuggestion("", c.Result.Source.Title, c.Result.Source.Url, c.Result.Place, c.Reason,
                SuggestionState.Waiting, "", null))
            .ToList();
        var stored = await research.AddSuggestionsAsync(current.Id, chosen, ResearchLimits.MaxSuggestionsPerWeek, ct);
        log.LogInformation("Research {ResearchId}: {Count} new sources suggested.", current.Id, stored);
        return KindJobResult.Done;
    }

    /// <summary>The research while it may search: not gone, not stopped and with the switch on.</summary>
    private async Task<Research?> OnAsync(string id, CancellationToken ct) =>
        await research.GetForWorkerAsync(id, ct) is { Stopped: false, Web: true } current ? current : null;

    /// <summary>Without room this week a weekly look waits until the oldest suggestion of the week is 7 days old.</summary>
    private async Task<bool> HasRoomAsync(Research current, IReadOnlyList<ResearchSuggestion> known, bool weekly, CancellationToken ct)
    {
        var since = time.GetUtcNow() - ResearchLimits.SuggestionWindow;
        var recent = known.Select(s => CaptureValidator.ParseTimestamp(s.FoundAt)!.Value).Where(at => at > since).Order().ToList();
        if (recent.Count < ResearchLimits.MaxSuggestionsPerWeek)
        {
            return true;
        }

        if (weekly)
        {
            await research.ScheduleLookAsync(current.Id, recent[0] + ResearchLimits.SuggestionWindow, ct);
        }

        return false;
    }

    /// <summary>The structured output of one call without tools, or null with the result of the job when the call cannot answer.</summary>
    private async Task<(string? Output, KindJobResult Blocked)> CallAsync(Research current, string request, string schema, string systemPrompt,
        string input, CancellationToken ct)
    {
        var output = await cli.RunAsync(SummaryPrompt.Arguments(claude.Model, request, schema, systemPrompt), input, claude.Timeout, ct);
        var envelope = ClaudeOutput.ParseEnvelope(output);
        switch (envelope.Kind)
        {
            case ClaudeOutputKind.QuotaLimit:
                return (null, KindJobResult.BlockedQuota);
            case ClaudeOutputKind.AuthFailure:
                log.LogWarning("Research {ResearchId}: the look ended: {Error}", current.Id, envelope.Error);
                return (null, KindJobResult.Done);
            case ClaudeOutputKind.Error:
                throw new InvalidOperationException(envelope.Error);
            default:
                return (output.Stdout, KindJobResult.Done);
        }
    }

    /// <summary>Each search at each place. Null when the research was stopped or switched off meanwhile.</summary>
    private async Task<List<Found>?> SearchAsync(string researchId, IReadOnlyList<string> searches, CancellationToken ct)
    {
        var found = new List<Found>();
        foreach (var words in searches)
        {
            foreach (var place in places)
            {
                if (await OnAsync(researchId, ct) is null)
                {
                    return null;
                }

                found.AddRange((await place.SearchAsync(words, ct)).Select(s => new Found(s, place.Place)));
            }
        }

        return await OnAsync(researchId, ct) is null ? null : found;
    }

    /// <summary>The results by their address, each once, without the saved items of the owner and the suggestions of the research.</summary>
    private async Task<Dictionary<string, Found>> NewAsync(Research current, List<Found> found, IReadOnlyList<ResearchSuggestion> known,
        CancellationToken ct)
    {
        var scope = owners.ScopeFor(new CallerIdentity(current.Owner.Provider, current.Owner.UserId, null));
        var seen = known.Select(s => Key(s.Url)).ToHashSet(StringComparer.Ordinal);
        var candidates = new Dictionary<string, Found>(StringComparer.Ordinal);
        foreach (var one in found)
        {
            if (UrlResolver.Normalize(one.Source.Url) is not { } normalized)
            {
                continue;
            }

            var repository = PageAddress.RepositoryOf(normalized) is { IsRoot: true };
            var url = repository ? PageAddress.Canonical(normalized)!.Url : normalized;
            if (seen.Add(Key(url)) && !await SavedAsync(scope, url, ct))
            {
                candidates.Add(url, one with { Source = one.Source with { Url = url } });
            }
        }

        return candidates;
    }

    /// <summary>What two addresses of the same page share.</summary>
    private static string Key(string url) => PageAddress.Canonical(url)?.Key ?? url;

    private async Task<bool> SavedAsync(OwnerScope scope, string url, CancellationToken ct)
    {
        var term = PageAddress.Canonical(url)?.Term ?? url;
        var query = new CaptureQuery([], [], null, CaptureQuery.MaxPageSize) { Terms = [term], Archived = ArchivedFilter.All };
        do
        {
            var page = await items.ListAsync(scope, query, ct);
            if (page.Items.Any(i => Key(i.Url) == Key(url)))
            {
                return true;
            }

            query = query with { ContinuationToken = page.ContinuationToken };
        }
        while (query.ContinuationToken is not null);

        return false;
    }
}
