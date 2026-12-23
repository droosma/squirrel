namespace Squirrel.Pipeline;

/// <summary>
/// The repositories that can be a tool (D133): a search for the name as one word with dashes, then one for its words in name and description.
/// The tool name is untrusted: only letters, digits, spaces and "-" enter a query, so it cannot add a search qualifier.
/// </summary>
public sealed class RepoCandidates(IGitHubClient github)
{
    private const int MaxCandidates = 8;
    private const int MaxDescription = 200;

    public async Task<IReadOnlyList<GitHubRepo>> FindAsync(string toolName, CancellationToken cancellationToken)
    {
        // Lower case, so a word cannot be the search operator AND, OR or NOT. A leading "-" would exclude a word.
        var cleaned = string.Concat(toolName.ToLowerInvariant().Select(c => char.IsLetterOrDigit(c) || c == '-' ? c : ' '));
        var words = cleaned.Split(' ', StringSplitOptions.RemoveEmptyEntries).Select(w => w.Trim('-')).Where(w => w.Length > 0).ToList();
        if (words.Count == 0)
        {
            return [];
        }

        var byName = await github.SearchReposAsync($"{string.Join('-', words)} in:name", MaxCandidates, cancellationToken);
        var byWords = await github.SearchReposAsync($"{string.Join(' ', words)} in:name,description", MaxCandidates, cancellationToken);

        // Half of the places are kept for the second search, else a full first answer would hide a repository with another name.
        var first = byName.DistinctBy(r => r.FullName, StringComparer.OrdinalIgnoreCase).ToList();
        var second = byWords.DistinctBy(r => r.FullName, StringComparer.OrdinalIgnoreCase)
            .Where(r => !first.Any(f => f.FullName.Equals(r.FullName, StringComparison.OrdinalIgnoreCase))).ToList();
        var fromFirst = Math.Min(first.Count, Math.Max(MaxCandidates / 2, MaxCandidates - second.Count));
        return first.Take(fromFirst).Concat(second).Take(MaxCandidates)
            .Select(r => r with { Description = Cut(r.Description) }).ToList();
    }

    private static string? Cut(string? description) =>
        description is null || description.Length <= MaxDescription
            ? description
            : description[..(char.IsHighSurrogate(description[MaxDescription - 1]) ? MaxDescription - 1 : MaxDescription)];
}
