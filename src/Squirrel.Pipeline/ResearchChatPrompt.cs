using System.Text.Json;
using Squirrel.Core;

namespace Squirrel.Pipeline;

/// <summary>The checked result of a chat turn.</summary>
public sealed record ResearchChatResult(string Answer, IReadOnlyList<string> Citations, bool Answered, string Kind);

/// <summary>The input and checks of a research chat turn (D809; docs/pipeline-contract.md "Prompt rules").</summary>
public static class ResearchChatPrompt
{
    public const int MaxTurns = 6;

    public static PromptFile File => PromptFile.Load("research.chat");

    /// <summary>The standard input: the question, the page, the earlier turns and the sources, each in a block with the per-run random marker.</summary>
    public static string Input(string question, string? answer, IReadOnlyList<string> citations, IReadOnlyList<ResearchFinding> findings,
        IReadOnlyList<ResearchMessage> turns, IReadOnlyList<ResearchSource> sources, string nonce)
    {
        var page = new { Answer = answer, Citations = citations, Findings = findings.Select(f => new { f.Text, f.Citations, f.Kind, f.Why }) };
        return ResearchPrompt.Block("QUESTION", question, nonce)
            + ResearchPrompt.Block("PAGE", JsonSerializer.Serialize(page, ResearchPrompt.DataJson), nonce)
            + ResearchPrompt.Block("TURNS", JsonSerializer.Serialize(turns.Select(t => new { t.Question, t.Answer }), ResearchPrompt.DataJson), nonce)
            + ResearchPrompt.Block("SOURCES", JsonSerializer.Serialize(sources, ResearchPrompt.DataJson), nonce);
    }

    /// <summary>
    /// The checked result of a successful CLI call (untrusted model output). An answer with no citation left is never answered.
    /// Throws <see cref="InvalidOperationException"/> when the output does not fit the schema or the answer is blank.
    /// </summary>
    public static ResearchChatResult Parse(string stdout, IReadOnlyList<ResearchSource> sources)
    {
        var sourceIds = sources.Select(s => s.Id).ToHashSet(StringComparer.Ordinal);
        var envelope = ClaudeOutput.ParseEnvelope(new ClaudeCliResult(0, stdout, ""));
        if (envelope.Kind != ClaudeOutputKind.Success)
        {
            throw new InvalidOperationException(envelope.Error);
        }

        var root = envelope.Structured;
        var (answer, citations) = CitedText.Check(ResearchPrompt.Text(root, "answer"), ResearchPrompt.Texts(root, "citations"), sourceIds,
            ResearchPrompt.MaxAnswerLength);
        if (answer.Length == 0)
        {
            throw new InvalidOperationException("Claude Code returned an empty answer.");
        }

        var answered = root.TryGetProperty("answered", out var value) && value.ValueKind is JsonValueKind.True or JsonValueKind.False
            ? value.GetBoolean()
            : throw ResearchPrompt.Misfit();
        return new ResearchChatResult(answer, citations, answered && citations.Count > 0,
            ResearchPrompt.Kind(ResearchPrompt.Text(root, "kind"), citations, sources));
    }
}
