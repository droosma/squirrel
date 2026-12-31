using System.Collections.Frozen;
using System.Globalization;
using System.Text.RegularExpressions;
using Squirrel.Core;

namespace Squirrel.Pipeline;

public enum MakesItem
{
    Confirmed,
    Named,
}

public sealed partial record ThingKind(string Name, string Label, string? Tag, int Version, int Max, string? Finder, MakesItem MakesItem, string Recognise)
{
    /// <summary>False: the name of a thing of this kind is never a tag.</summary>
    public bool NameTag { get; init; } = true;

    /// <summary>True: the model writes the name anew in each run, so the name alone does not say which earlier thing it is.</summary>
    public bool FreeName { get; init; }

    public const string Tool = "tool";

    public const string Book = "book";

    public const int MaxPerKind = 20;

    public static readonly IReadOnlyList<string> FinderNames = [GitHubFinder.FinderName, BookFinder.FinderName, ArticleFind.FinderName];

    private const string Prefix = "Things.";

    public static IReadOnlyList<ThingKind> LoadAll(IReadOnlyCollection<string> finders) => Read(EmbeddedFiles(), finders);

    internal static IReadOnlyList<ThingKind> Read(IReadOnlyCollection<(string File, string Content)> files, IReadOnlyCollection<string> finders)
    {
        var kinds = new List<ThingKind>();
        foreach (var (file, content) in files.OrderBy(f => f.File, StringComparer.Ordinal))
        {
            var kind = Parse(file, content, finders);
            if (kinds.Any(k => k.Name == kind.Name))
            {
                throw Fault(file, $"another file has the name `{kind.Name}`");
            }

            if (kind.Name + ".md" != file)
            {
                throw Fault(file, "`name` is not the file name");
            }

            kinds.Add(kind);
        }

        return kinds;
    }

    public static ThingLabels Labels() =>
        new(LoadAll(FinderNames).ToDictionary(k => k.Name, k => k.Label, StringComparer.Ordinal));

    private static ThingKind Parse(string file, string content, IReadOnlyCollection<string> finders)
    {
        var lines = content.ReplaceLineEndings("\n").Split('\n');
        var end = Array.IndexOf(lines, "---", 1);
        if (lines[0] != "---" || end < 0)
        {
            throw Fault(file, "the header between two `---` lines is missing");
        }

        var header = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var line in lines[1..end])
        {
            if (line.Split(':', 2) is [var key, var value])
            {
                header[key.Trim()] = value.Trim();
            }
        }

        string Value(string key) => header.GetValueOrDefault(key) is { Length: > 0 } value ? value : throw Fault(file, $"`{key}` is missing");

        int Number(string key, int most) => int.TryParse(Value(key), NumberStyles.None, CultureInfo.InvariantCulture, out var n) && n >= 1 && n <= most
            ? n
            : throw Fault(file, $"`{key}` is not a whole number from 1" + (most == int.MaxValue ? "" : $" to {most}"));

        var name = Value("name");
        if (!KindName().IsMatch(name))
        {
            throw Fault(file, "`name` has other characters than lower-case letters and `-`");
        }

        var label = Value("label");
        var tag = Value("tag");
        var version = Number("version", int.MaxValue);
        var max = Number("max", MaxPerKind);
        var finder = Value("finder") is var found && found == "none" ? null : found;
        if (finder is not null && !finders.Contains(finder))
        {
            throw Fault(file, $"there is no finder `{finder}`");
        }

        var makesItem = Value("makesItem") switch
        {
            "confirmed" => MakesItem.Confirmed,
            "named" => finder is not null ? MakesItem.Named : throw Fault(file, "`makesItem: named` needs a finder"),
            _ => throw Fault(file, "`makesItem` is not `confirmed` or `named`"),
        };
        var text = string.Join('\n', lines[(end + 1)..]).Trim();
        if (text.Length == 0)
        {
            throw Fault(file, "the text that says how to recognise the thing is missing");
        }

        bool Flag(string key, bool absent) => header.GetValueOrDefault(key) switch
        {
            null => absent,
            "true" => true,
            "false" => false,
            _ => throw Fault(file, $"`{key}` is not `true` or `false`"),
        };

        return new ThingKind(name, label, tag == "none" ? null : tag, version, max, finder, makesItem, text) { NameTag = Flag("nameTag", true), FreeName = Flag("freeName", false) };
    }

    private static InvalidOperationException Fault(string file, string what) => new($"Kind file Things/{file}: {what}.");

    private static List<(string, string)> EmbeddedFiles()
    {
        var assembly = typeof(ThingKind).Assembly;
        return assembly.GetManifestResourceNames().Where(r => r.StartsWith(Prefix, StringComparison.Ordinal)).Select(r =>
        {
            using var reader = new StreamReader(assembly.GetManifestResourceStream(r)!);
            return (r[Prefix.Length..], reader.ReadToEnd());
        }).ToList();
    }

    [GeneratedRegex(@"^[a-z]+(-[a-z]+)*$")]
    private static partial Regex KindName();
}
