using System.Text.Encodings.Web;
using System.Text.Json;
using Squirrel.Core;

namespace Squirrel.Pipeline;

/// <summary>The input and citation check of an ask (D110; docs/pipeline-contract.md "Asks").</summary>
public static class AskPrompt
{
    public const int MaxAnswerLength = 1500;

    /// <summary>The most characters of all item summaries in one prompt together.</summary>
    public const int MaxSummaryChars = 20_000;

    public static PromptFile File => PromptFile.Load("ask.answer");

    /// <summary>Text stays readable (no \u escapes): it goes to the CLI, not into HTML. JSON escapes line breaks, so no evidence value starts a line.</summary>
    private static readonly JsonSerializerOptions EvidenceJson = new(SquirrelJson.Options) { Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping };

    /// <summary>The standard input: the question and the evidence, each in a block with the per-run random marker that neither can guess.</summary>
    /// <param name="summaries">The stored summary per item id. They are cut to <see cref="MaxSummaryChars"/> together, in the order of the items.</param>
    public static string Input(string question, RecallResult evidence, IReadOnlyDictionary<string, string> summaries, string nonce)
    {
        var left = MaxSummaryChars;
        var items = new List<object>();
        foreach (var item in evidence.Items)
        {
            var summary = left > 0 ? CaptureValidator.Truncate(summaries.GetValueOrDefault(item.Id), left) : null;
            left -= summary?.Length ?? 0;
            items.Add(new { item.Id, item.Title, item.Excerpt, Summary = summary });
        }

        var data = JsonSerializer.Serialize(new
        {
            Items = items,
            Claims = evidence.Claims.Select(c => new { c.ItemId, c.Text }),
            Entities = evidence.Entities.Select(e => e.Name),
            Topics = evidence.Topics.Select(t => t.Name),
        }, EvidenceJson);
        return $"<<<QUESTION-{nonce} START>>>\n{question}\n<<<QUESTION-{nonce} END>>>\n<<<EVIDENCE-{nonce} START>>>\n{data}\n<<<EVIDENCE-{nonce} END>>>\n";
    }

    /// <summary>
    /// The checked answer of a successful CLI call (untrusted model output), with the citation check of <see cref="CitedText"/>.
    /// Throws <see cref="InvalidOperationException"/> when the output does not fit the schema or the answer is blank.
    /// </summary>
    public static (string Answer, IReadOnlyList<string> Citations) Parse(string stdout, ISet<string> evidenceItemIds)
    {
        var envelope = ClaudeOutput.ParseEnvelope(new ClaudeCliResult(0, stdout, ""));
        if (envelope.Kind != ClaudeOutputKind.Success)
        {
            throw new InvalidOperationException(envelope.Error);
        }

        if (!envelope.Structured.TryGetProperty("answer", out var answerValue) || answerValue.ValueKind != JsonValueKind.String
            || !envelope.Structured.TryGetProperty("citations", out var citationValues) || citationValues.ValueKind != JsonValueKind.Array
            || citationValues.EnumerateArray().Any(c => c.ValueKind != JsonValueKind.String))
        {
            throw new InvalidOperationException("Claude Code returned no answer with citations.");
        }

        var cited = citationValues.EnumerateArray().Select(c => c.GetString()!).ToList();
        var (answer, citations) = CitedText.Check(answerValue.GetString()!, cited, evidenceItemIds, MaxAnswerLength);
        if (answer.Length == 0)
        {
            throw new InvalidOperationException("Claude Code returned an empty answer.");
        }

        return (answer, citations);
    }
}
