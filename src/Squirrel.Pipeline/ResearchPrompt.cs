using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;
using Squirrel.Core;

namespace Squirrel.Pipeline;

/// <summary>A saved link as a source of a research call. The caller cuts the parts to the limits of the contract ("Evidence").</summary>
public sealed record ResearchSource(string Id, string Title, string? Summary, IReadOnlyList<string> Claims, string? Text)
{
    /// <summary>Set only when <see cref="Text"/> is not the whole text: how much of it is there.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? TextCut { get; init; }

    /// <summary>Set only when the question names this source and no other one.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public bool NamedByQuestion { get; init; }

    /// <summary>What the item teaches, in place of its claims.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public IReadOnlyList<SourceLearning>? Learnings { get; init; }

    /// <summary>The ids of the items that this one mentions. For the check only, not in the input.</summary>
    [JsonIgnore]
    public IReadOnlyList<string> Mentions { get; init; } = [];
}

public sealed record SourceLearning(
    string LearningId,
    string Text,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? Why,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? How);

/// <summary>The input and checks of a research run (D809; docs/pipeline-contract.md "Prompt rules").</summary>
public static partial class ResearchPrompt
{
    public const int MaxAnswerLength = 1500;
    public const int MaxFindingLength = 500;
    public const int MaxFindings = 20;
    public const int MaxFindingsFromAnswer = 12;
    public const int MaxWhyLength = 300;
    public const int MaxOpenQuestionLength = 500;
    public const int MaxOpenQuestions = ResearchLimits.MaxModelQuestions;

    public static PromptFile Run => PromptFile.Load("research.run");

    /// <summary>The one more call, after an answer with citations and no finding.</summary>
    public static PromptFile Findings => PromptFile.Load("research.findings");

    /// <summary>JSON escapes line breaks, so no value of a source or of the page starts a line.</summary>
    internal static readonly JsonSerializerOptions DataJson = new(SquirrelJson.Options) { Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping };

    /// <summary>The standard input: the question, the page so far and the sources, each in a block with the per-run random marker.</summary>
    /// <param name="earlier">Set for the one more call: the result whose answer has to be put in findings.</param>
    public static string Input(string question, string? answer, IReadOnlyList<string> openQuestions, IReadOnlyList<ResearchSource> sources, string nonce,
        ResearchResult? earlier = null)
    {
        return Block("QUESTION", question, nonce)
            + Block("PAGE", JsonSerializer.Serialize(new { Answer = answer, OpenQuestions = openQuestions }, DataJson), nonce)
            + Block("SOURCES", JsonSerializer.Serialize(sources, DataJson), nonce)
            + (earlier is null ? "" : Block("EARLIERANSWER", JsonSerializer.Serialize(new { earlier.Answer, earlier.Citations }, DataJson), nonce));
    }

    internal static string Block(string name, string data, string nonce) => $"<<<{name}-{nonce} START>>>\n{data}\n<<<{name}-{nonce} END>>>\n";

    /// <summary>
    /// The checked result of a successful CLI call (untrusted model output). Throws <see cref="InvalidOperationException"/> when the
    /// output does not fit the schema.
    /// </summary>
    /// <param name="userQuestions">The open questions of the user. The model cannot add one of them a second time.</param>
    public static ResearchResult Parse(string stdout, IReadOnlyList<ResearchSource> sources, IReadOnlyList<string> userQuestions)
    {
        var sourceIds = sources.Select(s => s.Id).ToHashSet(StringComparer.Ordinal);
        var envelope = ClaudeOutput.ParseEnvelope(new ClaudeCliResult(0, stdout, ""));
        if (envelope.Kind != ClaudeOutputKind.Success)
        {
            throw new InvalidOperationException(envelope.Error);
        }

        var root = envelope.Structured;
        var (answer, citations) = CitedText.Check(Text(root, "answer"), Texts(root, "citations"), sourceIds, MaxAnswerLength);

        // Every finding is read before the first 20 are taken, so a wrong one always fails the call.
        var findings = Array(root, "findings").Select(f => Finding(f, sources, sourceIds)).ToList();

        var asked = new HashSet<string>(userQuestions.Select(Question), StringComparer.OrdinalIgnoreCase);
        var open = Texts(root, "openQuestions")
            .Select(Question)
            .Where(q => q.Length > 0 && !asked.Contains(q))
            .Take(MaxOpenQuestions)
            .ToList();

        return new ResearchResult(
            citations.Count == 0 ? null : answer,
            citations,
            findings.Where(f => f.Citations.Count > 0).Take(MaxFindings).ToList(),
            open,
            Texts(root, "answeredQuestions").Select(Plain).ToList());
    }

    /// <summary>The last resort for an answer without findings: its sentences with a citation are the findings.</summary>
    public static IReadOnlyList<ResearchResultFinding> FindingsFromAnswer(string answer, IReadOnlyList<string> citations,
        IReadOnlyList<ResearchSource> sources)
    {
        var allowed = citations.ToHashSet(StringComparer.Ordinal);
        var findings = new List<ResearchResultFinding>();
        // The citation check gives a text without a marker all citations, so a sentence without one is not checked.
        foreach (var sentence in SentenceEnd().Split(answer).Where(s => Marker().IsMatch(s)))
        {
            var (text, cited) = CitedText.Check(sentence, citations, allowed, MaxFindingLength);
            if (cited.Count == 0 && Marker().Match(sentence) is { Success: true } marker)
            {
                // The cut removed each marker of a long sentence, so its first one goes to the end.
                var start = CaptureValidator.Truncate(sentence.Trim(), MaxFindingLength - marker.Length)!.TrimEnd();
                (text, cited) = CitedText.Check(start + marker.Value, citations, allowed, MaxFindingLength);
            }

            if (cited.Count > 0)
            {
                findings.Add(new ResearchResultFinding(text, cited, Kind(FindingKind.OneSource, cited, sources), null));
            }
        }

        return findings.Take(MaxFindingsFromAnswer).ToList();
    }

    /// <summary>A line break, or the space after a sentence and its markers. No split before a small letter, as after "e.g.".</summary>
    [GeneratedRegex(@"\n+|(?<=[.!?…]['""”’)]*(?:\s*\[[0-9]+\])*)\s+(?!\s|\[[0-9]+\]|\p{Ll})")]
    private static partial Regex SentenceEnd();

    [GeneratedRegex(@"\[[0-9]+\]")]
    private static partial Regex Marker();

    private static ResearchResultFinding Finding(JsonElement finding, IReadOnlyList<ResearchSource> sources, ISet<string> sourceIds)
    {
        var (text, citations) = CitedText.Check(Text(finding, "text"), Texts(finding, "citations"), sourceIds, MaxFindingLength);
        var kind = Kind(Text(finding, "kind"), citations, sources);
        // No id is cited by a why, so the check removes every marker.
        var why = finding.TryGetProperty("why", out _) ? CitedText.Check(Text(finding, "why"), [], sourceIds, MaxWhyLength).Text : "";
        return new ResearchResultFinding(text, citations, kind, why.Length == 0 ? null : why);
    }

    /// <summary>
    /// The kind rule of "Checks of a run": <c>agree</c> needs two real sources and <c>disagree</c> two cited items. A cited item that
    /// mentions another cited item is not a second real source. Two or more real sources never are <c>one-source</c>.
    /// </summary>
    internal static string Kind(string kind, IReadOnlyList<string> citations, IReadOnlyList<ResearchSource> sources)
    {
        if (kind is not (FindingKind.Agree or FindingKind.OneSource or FindingKind.Disagree))
        {
            throw Misfit();
        }

        if (kind == FindingKind.Disagree && citations.Count >= 2)
        {
            return kind;
        }

        var cited = citations.ToHashSet(StringComparer.Ordinal);
        var real = sources.Count(s => cited.Contains(s.Id) && !s.Mentions.Any(other => other != s.Id && cited.Contains(other)));
        return real < 2 ? FindingKind.OneSource : FindingKind.Agree;
    }

    private static string Question(string value) => CaptureValidator.Truncate(Plain(value), MaxOpenQuestionLength)!.TrimEnd();

    private static string Plain(string value) => SummaryPrompt.WithoutControlCharacters(value).Trim();

    internal static JsonElement Property(JsonElement value, string name, JsonValueKind kind) =>
        value.ValueKind == JsonValueKind.Object && value.TryGetProperty(name, out var property) && property.ValueKind == kind
            ? property
            : throw Misfit();

    internal static string Text(JsonElement value, string name) => Property(value, name, JsonValueKind.String).GetString()!;

    private static IEnumerable<JsonElement> Array(JsonElement value, string name) => Property(value, name, JsonValueKind.Array).EnumerateArray();

    internal static IReadOnlyList<string> Texts(JsonElement value, string name) =>
        Array(value, name).Select(v => v.ValueKind == JsonValueKind.String ? v.GetString()! : throw Misfit()).ToList();

    internal static InvalidOperationException Misfit() => new("Claude Code returned no research result that fits the schema.");
}
