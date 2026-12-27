using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using Microsoft.Extensions.Logging;
using Squirrel.Core;

namespace Squirrel.Pipeline;

/// <summary>
/// The ask job (D108 to D111; docs/pipeline-contract.md "Asks"): recall evidence for the question in the scope of the ask's owner, with the
/// summaries of its items, one Claude Code call without tools, and only citations of that evidence. Without evidence there is no call. The job has no item, history or follow-up.
/// </summary>
public sealed partial class AskAnswerJob(IAskStore asks, IRecallStore recall, ICaptureStore captures, OwnerPolicy owners, IClaudeCli cli, ClaudeOptions claude, ILogger<AskAnswerJob> log) : IKindJob
{
    public const string NoEvidenceAnswer = "Nothing in your collection answers this question.";

    public const int MaxErrorLength = 200;

    private const int EvidenceLimit = 20;

    /// <summary>English and Dutch words that carry no search meaning. "or" is one, so no word of a question reads as the operator.</summary>
    internal static readonly HashSet<string> StopWords = new(
        ("a about am an and any are as at be been but by can could did do does for from had has have how i if in into is it its know me my "
        + "no not of on or our s saved should so some t tell than that the their them then there these they this those to was we were what when where "
        + "which who why will with would you your "
        + "aan al als bij dan dat de deze die dit doen door een en er had hadden heb hebben hebt heeft het hij hoe ik in is je jij kan kun kunnen maar "
        + "me meer met mij mijn na naar niet nog nu of om omdat ons onze ook op over te tot uit van veel voor waar waarom wanneer was wat we welke wel "
        + "werd wie wij wil worden wordt zal ze zich zij zijn zo zou").Split(' ', StringSplitOptions.RemoveEmptyEntries),
        StringComparer.Ordinal);

    public string Kind => JobKinds.Ask;

    public async Task<KindJobResult> RunAsync(ProcessingMessage message, bool finalAttempt, CancellationToken ct)
    {
        try
        {
            // Gone or finished: a duplicate job.
            return await OpenAskAsync(message.ItemId, ct) is { } ask ? await AnswerAsync(ask, ct) : KindJobResult.Done;
        }
        catch (Exception ex) when (finalAttempt && !ct.IsCancellationRequested)
        {
            await FailAsync(message.ItemId, ex.Message, CancellationToken.None);
            throw;
        }
    }

    public async Task<bool> GiveUpAsync(ProcessingMessage message, CancellationToken ct)
    {
        if (await OpenAskAsync(message.ItemId, ct) is not { } ask)
        {
            return false;
        }

        await FailAsync(ask.Id, "The ask stopped after too many attempts.", ct);
        return true;
    }

    /// <summary>
    /// The recall query of a question: its words (letters and digits), lowercase, without duplicates and stop words, joined with " or ",
    /// whole words in question order while the query fits the recall limit. So no character of the question acts as a search operator.
    /// </summary>
    public static string SearchText(string question)
    {
        var query = new StringBuilder();
        foreach (var word in Word().Matches(question).Select(m => m.Value.ToLowerInvariant()).Where(w => !StopWords.Contains(w)).Distinct())
        {
            var separator = query.Length == 0 ? "" : " or ";
            if (query.Length + separator.Length + word.Length > RecallService.MaxQueryLength)
            {
                break;
            }

            query.Append(separator).Append(word);
        }

        return query.ToString();
    }

    private async Task<Ask?> OpenAskAsync(string id, CancellationToken ct) =>
        await asks.GetForWorkerAsync(id, ct) is { Status: not (AskStatus.Answered or AskStatus.Failed) } ask ? ask : null;

    private async Task<KindJobResult> AnswerAsync(Ask ask, CancellationToken ct)
    {
        if (!await asks.SetStatusAsync(ask.Id, AskStatus.Answering, null, ct))
        {
            return KindJobResult.Done; // finished meanwhile: no call
        }

        var query = SearchText(ask.Question);
        var scope = owners.ScopeFor(new CallerIdentity(ask.Owner.Provider, ask.Owner.UserId, null));
        var evidence = query.Length == 0
            ? new RecallResult([], [], [], [])
            : await recall.SearchAsync(scope, new RecallQuery(query, EvidenceLimit), ct);
        if (evidence.Items.Count == 0 && evidence.Claims.Count == 0)
        {
            await CompleteAsync(ask.Id, NoEvidenceAnswer, [], evidence, ct);
            return KindJobResult.Done;
        }

        var summaries = await SummariesAsync(scope, evidence, ct);
        var output = await cli.RunAsync(
            SummaryPrompt.Arguments(claude.Model, AskPrompt.Request, AskPrompt.Schema, AskPrompt.SystemPrompt),
            AskPrompt.Input(ask.Question, evidence, summaries, SummaryPrompt.NewNonce()), claude.Timeout, ct);
        var envelope = ClaudeOutput.ParseEnvelope(output);
        switch (envelope.Kind)
        {
            case ClaudeOutputKind.QuotaLimit:
                await asks.SetStatusAsync(ask.Id, AskStatus.WaitingQuota, null, ct);
                return KindJobResult.BlockedQuota;
            case ClaudeOutputKind.AuthFailure:
                await FailAsync(ask.Id, envelope.Error!, ct);
                return KindJobResult.Done;
            case ClaudeOutputKind.Error:
                throw new InvalidOperationException(envelope.Error);
        }

        var ids = evidence.Items.Select(i => i.Id).Concat(evidence.Claims.Select(c => c.ItemId)).ToHashSet(StringComparer.Ordinal);
        var (answer, citations) = AskPrompt.Parse(output.Stdout, ids);
        await CompleteAsync(ask.Id, answer, citations, evidence, ct);
        return KindJobResult.Done;
    }

    private async Task<Dictionary<string, string>> SummariesAsync(OwnerScope scope, RecallResult evidence, CancellationToken ct)
    {
        var summaries = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var hit in evidence.Items)
        {
            if (await captures.GetAsync(scope, hit.Id, ct) is { Summary: { } summary })
            {
                summaries[hit.Id] = summary;
            }
        }

        return summaries;
    }

    private Task<bool> CompleteAsync(string id, string answer, IReadOnlyList<string> citations, RecallResult evidence, CancellationToken ct) =>
        asks.CompleteAsync(id, answer, citations, JsonSerializer.Serialize(evidence, SquirrelJson.Options), ct);

    private async Task FailAsync(string id, string error, CancellationToken ct)
    {
        log.LogWarning("Ask {AskId} failed: {Error}", id, error);
        await asks.SetStatusAsync(id, AskStatus.Failed, CaptureValidator.Truncate(CaptureValidator.StripNul(error), MaxErrorLength), ct);
    }

    [GeneratedRegex(@"[\p{L}\p{Nd}]+")]
    private static partial Regex Word();
}
