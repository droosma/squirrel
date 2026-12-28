using System.Globalization;
using System.Text.Json;
using Squirrel.Core;

namespace Squirrel.Pipeline;

/// <summary>A checked learning of one page, as the extract call gives it.</summary>
public sealed record ExtractedLearning(string Text, string Why, string? How, string? Quote);

/// <summary>A learning as the compare call reads it: a new one of the item, or a known one of the owner.</summary>
public sealed record ComparedLearning(string Id, string Text, string Why, string? How);

/// <summary><c>Confirm</c> waits for the second compare call; it is never a final decision.</summary>
public enum LearningAction
{
    New,
    Join,
    Confirm,
    Ask,
}

/// <summary>What happens to one new learning. <c>KnownId</c> is null for <see cref="LearningAction.New"/>; <c>Reason</c> says what differs, only for <see cref="LearningAction.Ask"/>.</summary>
public sealed record LearningDecision(string NewId, LearningAction Action, string? KnownId, string? Reason = null);

/// <summary>The inputs and checks of the calls of the step <c>learnings</c> (D928; docs/pipeline-contract.md "Step `learnings`").</summary>
public static class LearningPrompt
{
    public const int MaxTextChars = 80_000;
    public const int MaxKnown = 80;
    public const int AskedTextLength = 80;
    public const int MaxTextLength = 120;
    public const int MaxWhyLength = 200;
    public const int MaxHowLength = 300;
    public const int MaxQuoteLength = 200;
    public const int AskedReasonLength = 120;
    public const int MaxReasonLength = 200;
    public const int MaxPageLearnings = 12;
    public const int MaxReelLearnings = 5;

    public static PromptFile Extract => PromptFile.Load("learnings.extract");

    public static PromptFile Compare => PromptFile.Load("learnings.compare");

    public static PromptFile Confirm => PromptFile.Load("learnings.confirm");

    private const string Same = "same";

    /// <summary>The most learnings of an item of this source type; 0 means no learnings and no call.</summary>
    public static int Limit(string sourceType) => sourceType switch
    {
        SourceTypes.Web or SourceTypes.Arxiv or SourceTypes.YouTube or SourceTypes.Podcast => MaxPageLearnings,
        SourceTypes.Instagram => MaxReelLearnings,
        _ => 0,
    };

    public static string ExtractSystemPrompt(string sourceType, int maxFacts) => Extract.SystemText(ExtractLimit(sourceType), FactLimit(sourceType, maxFacts));

    /// <summary>The facts come from the extract call. A reel has none.</summary>
    public static int Facts(string sourceType, int max) => sourceType == SourceTypes.Instagram || Limit(sourceType) == 0 ? 0 : max;

    public static (string, string) FactLimit(string sourceType, int maxFacts) => ("factLimit", Facts(sourceType, maxFacts).ToString(CultureInfo.InvariantCulture));

    public static (string, string) ExtractLimit(string sourceType) => ("limit", Limit(sourceType).ToString(CultureInfo.InvariantCulture));

    /// <summary>The standard input of the extract call: title, source type and at most <see cref="MaxTextChars"/> characters of text, as data.</summary>
    public static string ExtractInput(string? title, string sourceType, string text, string? nonce = null) =>
        ResearchPrompt.Block("PAGE", $"Title: {title}\nSource type: {sourceType}\n{CaptureValidator.Truncate(text, MaxTextChars)}", nonce ?? SummaryPrompt.NewNonce());

    /// <summary>The standard input of a compare call. Only the first <see cref="MaxKnown"/> known learnings go in.</summary>
    public static string CompareInput(IReadOnlyList<ComparedLearning> fresh, IReadOnlyList<ComparedLearning> known, string? nonce = null)
    {
        nonce ??= SummaryPrompt.NewNonce();
        return ResearchPrompt.Block("NEW", JsonSerializer.Serialize(fresh, ResearchPrompt.DataJson), nonce)
            + ResearchPrompt.Block("KNOWN", JsonSerializer.Serialize(known.Take(MaxKnown), ResearchPrompt.DataJson), nonce);
    }

    /// <summary>
    /// The checked learnings of a successful extract call (untrusted model output). Throws <see cref="InvalidOperationException"/> when the
    /// output does not fit the schema.
    /// </summary>
    /// <param name="pageText">A quote that is not in this text becomes null.</param>
    public static IReadOnlyList<ExtractedLearning> Learnings(string stdout, string sourceType, string pageText)
    {
        var page = Squash(pageText);
        return ResearchPrompt.Property(Structured(stdout), "learnings", JsonValueKind.Array).EnumerateArray()
            .Select(l => (
                Text: Line(ResearchPrompt.Text(l, "text"), MaxTextLength),
                Why: Line(ResearchPrompt.Text(l, "why"), MaxWhyLength),
                How: Cut(ResearchPrompt.Text(l, "how"), MaxHowLength),
                Quote: ResearchPrompt.Text(l, "quote")))
            .ToList()
            .Where(l => l.Text.Length > 0)
            .Take(Limit(sourceType))
            .Select(l => new ExtractedLearning(
                l.Text,
                l.Why,
                l.How.Length == 0 ? null : l.How,
                QuoteOnPage(l.Quote, MaxQuoteLength, page)))
            .ToList();
    }

    /// <summary>The checked facts of the same output as <see cref="Learnings"/>.</summary>
    public static IReadOnlyList<ExtractEntry> Facts(string stdout, string sourceType, int max, string pageText) =>
        Entries(ResearchPrompt.Property(Structured(stdout), "facts", JsonValueKind.Array), Facts(sourceType, max), pageText);

    /// <summary>The checked entries of one extract kind (untrusted model output).</summary>
    /// <param name="pageText">A quote that is not in this text becomes null.</param>
    public static IReadOnlyList<ExtractEntry> Entries(JsonElement array, int max, string pageText)
    {
        var page = Squash(pageText);
        return array.EnumerateArray()
            .Select(e => (
                Text: Line(ResearchPrompt.Text(e, "text"), ExtractEntry.MaxTextLength),
                Detail: Cut(ResearchPrompt.Text(e, "detail"), ExtractEntry.MaxDetailLength),
                Quote: ResearchPrompt.Text(e, "quote")))
            .ToList()
            .Where(e => e.Text.Length > 0)
            .Take(max)
            .Select(e => new ExtractEntry(e.Text, e.Detail.Length == 0 ? null : e.Detail, QuoteOnPage(e.Quote, ExtractEntry.MaxQuoteLength, page)))
            .ToList();
    }

    /// <summary>The cut quote, or null when it is blank or not on the page.</summary>
    private static string? QuoteOnPage(string quote, int max, string squashedPage)
    {
        var cut = Cut(quote, max);
        return cut.Length > 0 && squashedPage.Contains(Squash(Kept(quote, max)), StringComparison.OrdinalIgnoreCase) ? cut : null;
    }

    /// <summary>The entries of a successful call of an extract kind.</summary>
    public static IReadOnlyList<ExtractEntry> KindEntries(string stdout, int max, string pageText) =>
        Entries(ResearchPrompt.Property(Structured(stdout), "entries", JsonValueKind.Array), max, pageText);

    /// <summary>
    /// The decision for each new learning after the first compare call, in the order of <paramref name="fresh"/>: <c>same</c> without doubt
    /// joins, <c>same</c> with doubt waits for <see cref="Confirmed"/>, anything else is new. A known learning goes to one entry only.
    /// </summary>
    public static IReadOnlyList<LearningDecision> Decisions(string stdout, IReadOnlyList<ComparedLearning> fresh, IReadOnlyList<ComparedLearning> known)
    {
        var offered = known.Take(MaxKnown).Select(k => k.Id).ToHashSet(StringComparer.Ordinal);
        var same = Pairs(stdout).Where(p => p.Verdict == Same && p.Known is not null && offered.Contains(p.Known)).ToList();
        var taken = new HashSet<string>(StringComparer.Ordinal);
        return fresh.Select(entry =>
        {
            var pair = same.Where(p => p.New == entry.Id).OrderBy(p => p.Doubt).FirstOrDefault();
            return pair is null || !taken.Add(pair.Known!)
                ? new LearningDecision(entry.Id, LearningAction.New, null)
                : new LearningDecision(entry.Id, pair.Doubt ? LearningAction.Confirm : LearningAction.Join, pair.Known);
        }).ToList();
    }

    /// <summary>The standard input of the second compare call: only the pairs with doubt. Null when there are none, so there is no call.</summary>
    public static string? ConfirmInput(IReadOnlyList<LearningDecision> decisions, IReadOnlyList<ComparedLearning> fresh, IReadOnlyList<ComparedLearning> known, string? nonce = null)
    {
        var doubtful = decisions.Where(d => d.Action == LearningAction.Confirm).ToList();
        return doubtful.Count == 0
            ? null
            : CompareInput(
                fresh.Where(f => doubtful.Any(d => d.NewId == f.Id)).ToList(),
                known.Where(k => doubtful.Any(d => d.KnownId == k.Id)).ToList(),
                nonce);
    }

    /// <summary>The final decisions after the second compare call: a pair that is <c>same</c> again joins, any other pair with doubt asks, with its reason.</summary>
    public static IReadOnlyList<LearningDecision> Confirmed(string stdout, IReadOnlyList<LearningDecision> decisions)
    {
        var pairs = Pairs(stdout);
        return decisions.Select(d =>
        {
            if (d.Action != LearningAction.Confirm)
            {
                return d;
            }

            var pair = pairs.FirstOrDefault(p => p.New == d.NewId && p.Known == d.KnownId);
            if (pair?.Verdict == Same)
            {
                return d with { Action = LearningAction.Join };
            }

            var reason = Line(pair?.Reason ?? "", MaxReasonLength);
            return d with { Action = LearningAction.Ask, Reason = reason.Length == 0 ? null : reason };
        }).ToList();
    }

    private sealed record Pair(string New, string? Known, string Verdict, bool Doubt, string? Reason);

    private static List<Pair> Pairs(string stdout) =>
        ResearchPrompt.Property(Structured(stdout), "pairs", JsonValueKind.Array).EnumerateArray().Select(p =>
        {
            var newId = ResearchPrompt.Text(p, "new");
            var known = p.TryGetProperty("known", out var k) && k.ValueKind == JsonValueKind.Null ? null : ResearchPrompt.Text(p, "known");
            var doubt = p.TryGetProperty("doubt", out var d) && d.ValueKind is JsonValueKind.True or JsonValueKind.False
                ? d.GetBoolean()
                : throw ResearchPrompt.Misfit();
            var reason = p.TryGetProperty("reason", out var r) && r.ValueKind == JsonValueKind.String ? r.GetString() : null;
            return new Pair(newId, known, ResearchPrompt.Text(p, "verdict"), doubt, reason);
        }).ToList();

    private const string Ellipsis = "…";

    private static string Cut(string value, int max)
    {
        var kept = Kept(value, max);
        return kept.Length < SummaryPrompt.WithoutControlCharacters(value).Trim().Length ? kept + Ellipsis : kept;
    }

    private static string Kept(string value, int max)
    {
        var clean = SummaryPrompt.WithoutControlCharacters(value).Trim();
        if (clean.Length <= max)
        {
            return clean;
        }

        var room = max - Ellipsis.Length;
        var space = room;
        while (space > 0 && !char.IsWhiteSpace(clean[space]))
        {
            space--;
        }

        return CaptureValidator.Truncate(clean, space > 0 ? space : room)!.TrimEnd().TrimEnd('.', ',', ';', ':', '-', '–', '—').TrimEnd();
    }

    private static string Line(string value, int max) => Cut(value.ReplaceLineEndings(" ").Replace('\t', ' '), max);

    private static string Squash(string text) => new(text.Where(c => !char.IsWhiteSpace(c)).ToArray());

    private static JsonElement Structured(string stdout)
    {
        var envelope = ClaudeOutput.ParseEnvelope(new ClaudeCliResult(0, stdout, ""));
        return envelope.Kind == ClaudeOutputKind.Success ? envelope.Structured : throw new InvalidOperationException(envelope.Error);
    }
}
