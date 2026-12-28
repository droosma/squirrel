namespace Squirrel.Core;

internal sealed record NoteProperty(string Name, string Value);

internal interface INoteSection
{
    IEnumerable<NoteProperty> Properties => [];

    string? Text => null;
}

internal sealed class PropertySection(params NoteProperty[] properties) : INoteSection
{
    public IEnumerable<NoteProperty> Properties => properties;
}

internal sealed class ProseSection(string? heading, string prose, string? otherwise = null) : INoteSection
{
    public string? Text => prose.Length > 0 ? (heading is null ? prose : $"## {heading}\n{prose}") : otherwise;
}

internal sealed class QuoteSection(string prose) : INoteSection
{
    public string? Text => prose.Length == 0 ? null : string.Join('\n', prose.Split('\n').Select(l => l.Length == 0 ? ">" : "> " + l));
}

internal sealed class ListSection(string heading, IReadOnlyList<string> entries, params NoteProperty[] properties) : INoteSection
{
    public IEnumerable<NoteProperty> Properties => properties;

    public string? Text => entries.Count == 0 ? null : $"## {heading}\n" + string.Join('\n', entries.Select(e => "- " + e));
}

internal sealed class LabelSection(string label, IReadOnlyList<string> links, params NoteProperty[] properties) : INoteSection
{
    public IEnumerable<NoteProperty> Properties => properties;

    public string? Text => links.Count == 0 ? null : $"**{label}:** " + string.Join(", ", links);
}

internal sealed class ExtractSection(ExtractKind kind, IReadOnlyList<StoredExtract> entries) : INoteSection
{
    private readonly IReadOnlyList<StoredExtract> _entries = [.. entries
        .Where(e => e.Kind == kind.Name && VaultText.Plain(e.Text).Length > 0)
        .OrderBy(e => e.Position).ThenBy(e => e.Text, StringComparer.Ordinal)];

    public IEnumerable<NoteProperty> Properties => _entries.Count == 0
        ? []
        : [new NoteProperty(kind.NoteProperty, VaultText.List(_entries.Select(e => VaultText.Quoted(VaultText.Plain(e.Text)))))];

    public string? Text => new ListSection(kind.Label, [.. _entries.Select(Entry)]).Text;

    private static string Entry(StoredExtract entry)
    {
        var detail = VaultText.Line(entry.Detail);
        var quote = VaultText.Line(entry.Quote);
        return VaultText.Line(entry.Text) + (detail.Length == 0 ? "" : ": " + detail) + (quote.Length == 0 ? "" : "\n  > " + quote);
    }
}
