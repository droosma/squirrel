using System.Text.Json;

namespace Squirrel.Core;

/// <summary>A thing of a post as the client reads it (capture contract "`things` (v32)").</summary>
public sealed record ThingInfo(string Kind, string Label, string Name, string? Maker, string? Said, string? Rating, IReadOnlyList<string> Seen,
    string Status, string? Url, string? Title, IReadOnlyDictionary<string, JsonElement> Details, string? ItemId, bool Pending = false, string? Waits = null);

/// <summary>The thing that an item is of (capture contract "`thing` (v32)").</summary>
public sealed record ItemThing(string Kind, string Label, string Name, string? Maker, IReadOnlyDictionary<string, JsonElement> Details);

/// <summary>The words above the things of each kind that this release knows.</summary>
public sealed record ThingLabels(IReadOnlyDictionary<string, string> ByKind);

/// <summary>The artifact <c>thing</c>: the text of a thing that stands for the page of its item. <c>Made</c> says that Squirrel made the text.</summary>
public sealed record ThingContent(string Kind, string Text, bool Made);

/// <summary>
/// One answer on a guess. <paramref name="Seq"/> goes up with each answer of the post; <paramref name="At"/> is its time.
/// An answer of an earlier release has neither: <see cref="Of"/> gives it 0 and the time of its result.
/// </summary>
public sealed record ThingAnswer(string Kind, string Name, string? Maker, string Url, string? Title, string Answer, long Seq = 0, string? At = null)
{
    public const string Yes = "yes";
    public const string No = "no";

    public static IReadOnlyList<ThingAnswer> Of(CaptureStep? answers)
    {
        if (answers is not { Result: { ValueKind: JsonValueKind.Object } root }
            || !root.TryGetProperty("answers", out var array) || array.ValueKind != JsonValueKind.Array)
        {
            return [];
        }

        string? Text(JsonElement element, string name) =>
            element.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String ? value.GetString() : null;

        return array.EnumerateArray().Where(e => e.ValueKind == JsonValueKind.Object)
            .Select(e => Text(e, "kind") is { } kind && Text(e, "name") is { } name && Text(e, "url") is { } url && Text(e, "answer") is Yes or No
                ? new ThingAnswer(kind, name, Text(e, "maker"), url, Text(e, "title"), Text(e, "answer")!,
                    e.TryGetProperty("seq", out var seq) && seq.ValueKind == JsonValueKind.Number && seq.TryGetInt64(out var number) ? number : 0,
                    Text(e, "at") ?? answers.FinishedAt)
                : null)
            .OfType<ThingAnswer>().ToList();
    }
}

/// <summary>A thing of a stored <c>things</c> result, or of an old <c>repos</c> result.</summary>
public sealed record StoredThing(string Kind, string Name, string? Maker, string? Said, string? Rating, IReadOnlyList<string> Seen,
    string Status, string? Url, string? Title, IReadOnlyDictionary<string, JsonElement> Details, string? Search, string? Text)
{
    public const int MaxThings = 20;

    /// <summary>The name of the entity of the thing, when its finder gives one.</summary>
    public string? EntityName { get; init; }

    public string? EntityMaker { get; init; }

    private const int MaxDetails = 12;

    internal const string ToolKind = "tool";

    public static string Key(string text) =>
        new string(text.ToLowerInvariant().Where(c => char.IsLetterOrDigit(c) || c is '+' or '#').ToArray()) is { Length: > 0 } key ? key : text;

    public const string ArticleKind = "article";

    /// <summary>True when the run of this <c>things</c> result knew the kind <c>article</c>: the <c>articles</c> result of an earlier release is then no source.</summary>
    public static bool ReplacesArticles(CaptureStep? things) =>
        things is { Status: StepStatus.Done, Result: { ValueKind: JsonValueKind.Object } root }
        && root.TryGetProperty("kinds", out var kinds) && kinds.ValueKind == JsonValueKind.Array
        && kinds.EnumerateArray().Any(k => k.ValueKind == JsonValueKind.String && k.GetString() == ArticleKind);

    public bool Is(string kind, string name, string? maker) =>
        Kind == kind && Key(Name) == Key(name) && (Maker is null || maker is null || Key(Maker) == Key(maker));

    // The name of an article is written anew in each run: its answer is also found by its address.
    private IReadOnlyList<ThingAnswer> Mine(IReadOnlyList<ThingAnswer> answers) =>
        answers.Where(a => Is(a.Kind, a.Name, a.Maker) || (Kind == ArticleKind && a.Kind == Kind && a.Url == Url)).ToList();

    /// <summary>
    /// What a yes still waits for (pipeline contract "Answers on a guess"): null when the thing has no yes, or its item is made, or no run will make it.
    /// <paramref name="found"/> is the latest <c>found</c> result of the post. The thing is one of <see cref="Of"/>, with its answers applied.
    /// </summary>
    public ThingWait? Waiting(IReadOnlyList<ThingAnswer> answers, CaptureStep? found, DateTimeOffset now)
    {
        if (Status != ToolStatus.Confirmed || Mine(answers).LastOrDefault(a => a.Answer == ThingAnswer.Yes) is not { } yes)
        {
            return null;
        }

        var root = found?.Result is { ValueKind: JsonValueKind.Object } result ? result : (JsonElement?)null;
        var entries = root is { } r && r.TryGetProperty("found", out var array) && array.ValueKind == JsonValueKind.Array
            ? array.EnumerateArray().Where(e => e.ValueKind == JsonValueKind.Object && String(e, "kind") is { } kind && String(e, "name") is { } name
                && Is(kind, name, String(e, "maker"))).ToList()
            : [];
        var skipped = entries.Select(e => String(e, "skipped")).ToList();
        if (entries.Any(e => String(e, "itemId") is not null))
        {
            return null;
        }

        if (skipped.Contains(FoundSkips.DailyLimit))
        {
            // The limit is over at midnight: then the thing waits for the job again.
            var today = CaptureValidator.ParseTimestamp(found!.FinishedAt ?? string.Empty).GetValueOrDefault().UtcDateTime.Date == now.UtcDateTime.Date;
            return new ThingWait(yes, today);
        }

        var seen = found?.Status == StepStatus.Done && root is { } done && done.TryGetProperty(FoundSkips.AnswersSeen, out var last)
            && last.ValueKind == JsonValueKind.Number ? last.GetInt64() : -1;
        return seen >= yes.Seq ? null : new ThingWait(yes, false);
    }

    private StoredThing With(IReadOnlyList<ThingAnswer> answers)
    {
        var mine = Mine(answers);
        if (Status != ToolStatus.Confirmed && mine.LastOrDefault(a => a.Answer == ThingAnswer.Yes) is { } yes)
        {
            var confirmed = this with { Status = ToolStatus.Confirmed, Url = yes.Url, Title = yes.Title };
            return Url == yes.Url ? confirmed : confirmed with { Text = null, Details = new Dictionary<string, JsonElement>() };
        }

        return mine.Any(a => a.Answer == ThingAnswer.No && a.Url == Url)
            ? this with { Status = ToolStatus.None, Url = Search, Title = null, Text = null, Details = new Dictionary<string, JsonElement>() }
            : this;
    }

    /// <summary>
    /// The things of the latest <c>things</c> result, else the tools of the latest <c>repos</c> result. Stored data is checked again:
    /// a name, a known status, and an https URL unless the status is <c>none</c>.
    /// </summary>
    public static IReadOnlyList<StoredThing> Of(CaptureStep? things, CaptureStep? repos, CaptureStep? answers = null)
    {
        var answered = ThingAnswer.Of(answers);
        return Stored(things, repos).Select(t => t.With(answered)).ToList();
    }

    private static IReadOnlyList<StoredThing> Stored(CaptureStep? things, CaptureStep? repos)
    {
        if (things is { Status: StepStatus.Done, Result: { ValueKind: JsonValueKind.Object } root }
            && root.TryGetProperty("things", out var array) && array.ValueKind == JsonValueKind.Array)
        {
            return array.EnumerateArray().Where(e => e.ValueKind == JsonValueKind.Object).Select(Read).OfType<StoredThing>().Take(MaxThings).ToList();
        }

        var tools = repos?.Status == StepStatus.Done ? ToolInfo.FromResult(repos.Result) : null;
        return tools?.Select(t => new StoredThing(ToolKind, t.Name, null, null, null, [], t.Status, t.Url, t.Title,
            new Dictionary<string, JsonElement>(), null, null)).ToList() ?? [];
    }

    private static StoredThing? Read(JsonElement element)
    {
        var kind = String(element, "kind");
        var name = String(element, "name");
        var status = String(element, "status");
        var url = Https(String(element, "url"));
        if (kind is null || string.IsNullOrWhiteSpace(name) || status is not (ToolStatus.Confirmed or ToolStatus.Guess or ToolStatus.None)
            || status != ToolStatus.None && url is null)
        {
            return null;
        }

        var seen = element.TryGetProperty("seen", out var array) && array.ValueKind == JsonValueKind.Array
            ? array.EnumerateArray().Where(e => e.ValueKind == JsonValueKind.String).Select(e => e.GetString()!).ToList()
            : [];
        var details = element.TryGetProperty("details", out var found) && found.ValueKind == JsonValueKind.Object
            ? found.EnumerateObject().Where(p => p.Value.ValueKind is JsonValueKind.String or JsonValueKind.Number)
                .Take(MaxDetails).ToDictionary(p => p.Name, p => p.Value.Clone())
            : [];
        return new StoredThing(kind, name, String(element, "maker"), String(element, "said"), String(element, "rating"), seen, status, url,
            String(element, "title"), details, Https(String(element, "search")), String(element, "text"))
        {
            EntityName = String(element, "entityName"),
            EntityMaker = String(element, "entityMaker"),
        };
    }

    private static string? Https(string? url) =>
        url is not null && Uri.TryCreate(url, UriKind.Absolute, out var uri) && uri.Scheme == Uri.UriSchemeHttps ? uri.AbsoluteUri : null;

    private static string? String(JsonElement element, string name) =>
        element.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String ? value.GetString() : null;
}

/// <summary>A yes that has no item yet. <paramref name="DailyLimit"/>: the limit of this day stopped the item.</summary>
public sealed record ThingWait(ThingAnswer Answer, bool DailyLimit);

/// <summary>Words of a <c>found</c> result that more than the step reads.</summary>
public static class FoundSkips
{
    public const string DailyLimit = "daily-limit";

    /// <summary>The highest <see cref="ThingAnswer.Seq"/> that the run read.</summary>
    public const string AnswersSeen = "answersSeen";
}

/// <summary>One entry of a <c>found</c> result that names an item of a thing. An earlier release names a tool in <c>tool</c>, with no kind.</summary>
public sealed record FoundThing(string ItemId, string Kind, string Name, string? Maker)
{
    public static IReadOnlyList<FoundThing> Of(CaptureStep? found)
    {
        if (found is not { Result: { ValueKind: JsonValueKind.Object } root }
            || !root.TryGetProperty("found", out var array) || array.ValueKind != JsonValueKind.Array)
        {
            return [];
        }

        string? Text(JsonElement element, string name) =>
            element.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String ? value.GetString() : null;

        return array.EnumerateArray().Where(e => e.ValueKind == JsonValueKind.Object)
            .Select(e => Text(e, "itemId") is not { } id ? null
                : Text(e, "kind") is { } kind && Text(e, "name") is { } name ? new FoundThing(id, kind, name, Text(e, "maker"))
                : Text(e, "tool") is { } tool ? new FoundThing(id, StoredThing.ToolKind, tool, null)
                : null)
            .OfType<FoundThing>().ToList();
    }
}
