using System.Collections.Frozen;
using System.Globalization;
using System.Text.Json;
using System.Text.RegularExpressions;
using Squirrel.Core;

namespace Squirrel.Pipeline;

/// <summary>Which older items get a version of a step (<c>older</c> in the header): none, the newest <paramref name="Newest"/> of each owner, or all (null).</summary>
public readonly record struct OlderItems(int? Newest)
{
    public static readonly OlderItems None = new(0);
    public static readonly OlderItems All = new((int?)null);
}

/// <summary>
/// One call to the model: <c>Prompts/&lt;step&gt;.&lt;call&gt;.md</c> with its version, system prompt, request and schema (docs/pipeline-contract.md "Prompt files").
/// </summary>
public sealed partial class PromptFile
{
    /// <summary>Each call, with the values of its <c>{name}</c> marks that are known at start and the names that a call fills.</summary>
    private static readonly (string Name, (string, int)[] Values, string[] PerCall)[] Calls =
    [
        ("summarise.page", [], ["tags"]),
        ("distil.extract", [], ["topics"]),
        ("distil.resolve", [], []),
        ("articles.choose", [], []),
        ("articles.check", [], []),
        ("learnings.extract",
        [
            ("askedText", LearningPrompt.AskedTextLength), ("maxWhy", LearningPrompt.MaxWhyLength), ("maxHow", LearningPrompt.MaxHowLength),
            ("maxQuote", LearningPrompt.MaxQuoteLength), ("maxFact", ExtractEntry.MaxTextLength), ("maxDetail", ExtractEntry.MaxDetailLength),
        ], ["limit", "factLimit"]),
        ("learnings.compare", [], []),
        ("learnings.confirm", [("askedReason", LearningPrompt.AskedReasonLength)], []),
        ("research.run", [], []),
        ("research.findings", [], []),
        ("research.chat", [], []),
        ("research.search", [], []),
        ("research.choice", [], []),
        ("ask.answer", [], []),
    ];

    /// <summary>A file of an extract kind (docs/pipeline-contract.md "Extracts") is <c>extracts.&lt;kind&gt;.md</c> and needs no entry in <see cref="Calls"/>.</summary>
    private const string KindPrefix = "extracts.";

    private static readonly Dictionary<string, string> KindValues = new()
    {
        ["maxText"] = ExtractEntry.MaxTextLength.ToString(CultureInfo.InvariantCulture),
        ["maxDetail"] = ExtractEntry.MaxDetailLength.ToString(CultureInfo.InvariantCulture),
        ["maxQuote"] = ExtractEntry.MaxQuoteLength.ToString(CultureInfo.InvariantCulture),
    };

    private static readonly Lazy<IReadOnlyDictionary<string, PromptFile>> Embedded = new(() => Read(EmbeddedFiles()));

    private static readonly AsyncLocal<PromptFile?> Replaced = new();

    private readonly string system;
    private readonly string request;

    private PromptFile(string name, int version, OlderItems older, string? model, string system, string request, string schema, string? kind)
    {
        Kind = kind;
        Name = name;
        Version = version;
        Older = older;
        Model = model;
        this.system = system;
        this.request = request;
        Schema = schema;
    }

    public string Name { get; }

    /// <summary>The extract kind of a file <c>extracts.&lt;kind&gt;.md</c>; null for every other file.</summary>
    public string? Kind { get; }

    public int Version { get; }

    public OlderItems Older { get; }

    /// <summary>Null for <c>default</c>: the configured model.</summary>
    public string? Model { get; }

    public string Schema { get; }

    /// <summary>All files of the program. Throws <see cref="InvalidOperationException"/> with the file name when one is not right.</summary>
    public static IReadOnlyDictionary<string, PromptFile> LoadAll() => Embedded.Value;

    public static PromptFile Load(string name) =>
        Replaced.Value is { } other && other.Name == name ? other
        : LoadAll().TryGetValue(name, out var file) ? file : throw Fault(name, "there is no such prompt file");

    /// <summary>A file <c>extracts.&lt;kind&gt;.md</c>. It is not replaced process-wide: the step takes it from its set of files.</summary>
    public static PromptFile ParseKind(string name, string content) => Parse(name, content, KindValues, ["limit"]);

    public static IDisposable Replace(string name, string content)
    {
        var call = Array.Find(Calls, c => c.Name == name);
        if (call.Name is null)
        {
            throw Fault(name, "there is no such prompt file");
        }

        Replaced.Value = Parse(name, content, call.Values.ToDictionary(v => v.Item1, v => v.Item2.ToString(CultureInfo.InvariantCulture)), call.PerCall);
        return new Restore();
    }

    private sealed class Restore : IDisposable
    {
        public void Dispose() => Replaced.Value = null;
    }

    /// <summary>The version of a step: 1, plus one for each time the version of one of its files went up.</summary>
    public static string HandlerVersion(params PromptFile[] files) => (1 + files.Sum(f => f.Version - 1)).ToString(CultureInfo.InvariantCulture);

    /// <summary>The configuration text of the files that name their own model; empty when all use the configured one.</summary>
    public static string ModelOverrides(params PromptFile[] files) => string.Concat(files.Where(f => f.Model is not null).Select(f => $"\nmodel.{f.Name}={f.Model}"));

    public string SystemText(params (string Name, string Value)[] call) => Fill(system, call);

    public string RequestText(params (string Name, string Value)[] call) => Fill(request, call);

    /// <summary>The CLI arguments of this call.</summary>
    public IReadOnlyList<string> Arguments(string defaultModel, params (string Name, string Value)[] call) =>
        SummaryPrompt.Arguments(Model ?? defaultModel, RequestText(call), Schema, SystemText(call));

    internal static IReadOnlyDictionary<string, PromptFile> Read(IReadOnlyDictionary<string, string> contents)
    {
        var kindFiles = contents.Keys.Where(n => n.StartsWith(KindPrefix, StringComparison.Ordinal)).Order(StringComparer.Ordinal).ToList();
        if (contents.Keys.Except(kindFiles).Except(Calls.Select(c => c.Name)).FirstOrDefault() is { } unknown)
        {
            throw Fault(unknown, "no call uses this file");
        }

        var files = Calls.Select(c => contents.TryGetValue(c.Name, out var content)
                ? Parse(c.Name, content, c.Values.ToDictionary(v => v.Item1, v => v.Item2.ToString(CultureInfo.InvariantCulture)), c.PerCall)
                : throw Fault(c.Name, "the file is missing"))
            .Concat(kindFiles.Select(n => ParseKind(n, contents[n])))
            .ToList();

        // A stored result has one version for the whole step, so the files of a step cannot name different older items.
        foreach (var step in files.GroupBy(f => f.Name[..f.Name.IndexOf('.')]))
        {
            if (step.FirstOrDefault(f => f.Older != step.First().Older) is { } other)
            {
                throw Fault(other.Name, $"`older` differs from {step.First().Name}.md");
            }
        }

        return files.ToFrozenDictionary(f => f.Name);
    }

    internal static PromptFile Parse(string name, string content, IReadOnlyDictionary<string, string> values, IReadOnlyList<string> perCall)
    {
        var lines = content.ReplaceLineEndings("\n").Split('\n');
        var end = Array.IndexOf(lines, "---", 1);
        if (lines[0] != "---" || end < 0)
        {
            throw Fault(name, "the header between two `---` lines is missing");
        }

        var header = lines[1..end].Select(l => l.Split('#')[0].Split(':', 2)).Where(p => p.Length == 2)
            .ToDictionary(p => p[0].Trim(), p => p[1].Trim());
        string Key(string key) => header.GetValueOrDefault(key) is { Length: > 0 } value ? value : throw Fault(name, $"`{key}` is missing");

        if (!int.TryParse(Key("version"), NumberStyles.None, CultureInfo.InvariantCulture, out var version) || version < 1)
        {
            throw Fault(name, "`version` is not a whole number from 1");
        }

        var older = Key("older").Split(' ', StringSplitOptions.RemoveEmptyEntries) switch
        {
            ["none"] => OlderItems.None,
            ["all"] => OlderItems.All,
            ["newest", var count] when int.TryParse(count, NumberStyles.None, CultureInfo.InvariantCulture, out var n) && n > 0 => new OlderItems(n),
            _ => throw Fault(name, "`older` is not `none`, `newest <n>` or `all`"),
        };
        var model = Key("model");

        var kind = header.GetValueOrDefault("kind");
        var expected = name.StartsWith(KindPrefix, StringComparison.Ordinal) ? name[KindPrefix.Length..] : null;
        if (kind != expected)
        {
            throw Fault(name, expected is null ? $"only a file {KindPrefix}<kind>.md has a `kind`" : $"`kind` is not `{expected}`");
        }

        // No backfill queues the extracts step.
        if (kind is not null && older != OlderItems.None)
        {
            throw Fault(name, "`older` of a kind is not `none`");
        }

        var body = lines[(end + 1)..];
        var starts = new[] { "# System", "# Request", "# Schema" }.Select(title =>
            Array.IndexOf(body, title) is var at and >= 0 ? at : throw Fault(name, $"the part `{title}` is missing")).ToArray();
        if (starts[0] != 0 || starts[1] < starts[0] || starts[2] < starts[1])
        {
            throw Fault(name, "the parts are not in the order `# System`, `# Request`, `# Schema`");
        }

        string Part(int from, int to) => string.Join('\n', body[(from + 1)..to]).TrimEnd('\n') is var text && !string.IsNullOrWhiteSpace(text)
            ? text
            : throw Fault(name, $"the part `{body[from]}` is empty");

        var system = Part(starts[0], starts[1]);
        var request = Part(starts[1], starts[2]);
        var schema = Part(starts[2], body.Length);
        try
        {
            using var parsed = JsonDocument.Parse(schema);
            if (parsed.RootElement.ValueKind != JsonValueKind.Object)
            {
                throw Fault(name, "the schema is not a JSON object");
            }
        }
        catch (JsonException ex)
        {
            throw Fault(name, $"the schema is not JSON: {ex.Message}");
        }

        string Known(string text) => Mark().Replace(text, m =>
            values.TryGetValue(m.Groups[1].Value, out var value) ? value
            : perCall.Contains(m.Groups[1].Value) ? m.Value
            : throw Fault(name, $"{m.Value} has no value"));

        return new PromptFile(name, version, older, model == "default" ? null : model, Known(system), Known(request), schema, kind);
    }

    private string Fill(string text, (string Name, string Value)[] call) => Mark().Replace(text, m =>
        Array.FindIndex(call, v => v.Name == m.Groups[1].Value) is var at and >= 0 ? call[at].Value : throw Fault(Name, $"{m.Value} has no value"));

    private static Dictionary<string, string> EmbeddedFiles()
    {
        const string Prefix = "Prompts.";
        var assembly = typeof(PromptFile).Assembly;
        return assembly.GetManifestResourceNames().Where(r => r.StartsWith(Prefix, StringComparison.Ordinal)).ToDictionary(
            r => r[Prefix.Length..^".md".Length],
            r =>
            {
                using var reader = new StreamReader(assembly.GetManifestResourceStream(r)!);
                return reader.ReadToEnd();
            });
    }

    private static InvalidOperationException Fault(string name, string what) => new($"Prompt file {name}.md: {what}.");

    [GeneratedRegex(@"\{([A-Za-z][A-Za-z0-9]*)\}")]
    private static partial Regex Mark();
}
