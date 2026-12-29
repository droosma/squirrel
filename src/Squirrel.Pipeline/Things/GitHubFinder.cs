using System.Globalization;
using System.Text.Json;
using System.Text.RegularExpressions;
using Squirrel.Core;

namespace Squirrel.Pipeline;

/// <summary>
/// Finds the repository of a tool. A repository address that the text names for the tool wins without a search. For the other tools
/// it gives the best <see cref="MaxCandidates"/> of up to four searches, with the start date, the topics and a part of the README.
/// Names and makers are untrusted: only letters, digits, spaces and "-" enter a query, so they cannot add a search qualifier.
/// </summary>
public sealed partial class GitHubFinder(IGitHubClient github) : IThingFinder
{
    public const string FinderName = "github";

    public const int MaxCandidates = 6;

    public const int MaxReadme = 550;

    private const int MaxDescription = 200;
    private const int MaxReadmeRead = 40_000;
    private const int ReadmeBegin = 300;
    private const int BeforeName = 80;
    private const string Gap = " ... ";

    public string Name => FinderName;

    public string? SearchAddress(ThingToFind thing)
    {
        var words = string.Join(' ', Words($"{thing.Name} {thing.Maker}"));
        return words.Length == 0 ? null : $"https://github.com/search?type=repositories&q={Uri.EscapeDataString(words)}";
    }

    private sealed class Run
    {
        public string? Error;
        public bool SearchDown;
        public bool RepositoriesDown;
        public Dictionary<string, string?> Readmes { get; } = new(StringComparer.OrdinalIgnoreCase);
    }

    public async Task<FinderResult> CandidatesAsync(IReadOnlyList<ThingToFind> things, CancellationToken ct)
    {
        var run = new Run();
        var answers = new FinderAnswer?[things.Count];
        var named = NamedRepos(things);
        for (var i = 0; i < things.Count; i++)
        {
            if (named[i] is not var (owner, repo))
            {
                continue;
            }

            if (run.RepositoriesDown)
            {
                answers[i] = Unreached();
                continue;
            }

            try
            {
                if (await github.GetRepoAsync(owner, repo, ct) is { } found)
                {
                    answers[i] = new FinderAnswer(ToolStatus.Confirmed, [], found.HtmlUrl, found.FullName, Details(found), Entity: "project", Maker: OwnerOf(found));
                }
            }
            catch (Exception ex) when (Refused(ex, ct))
            {
                (run.Error, run.RepositoriesDown) = (ex.Message, true);
                answers[i] = Unreached();
            }
        }

        for (var i = 0; i < things.Count; i++)
        {
            if (answers[i] is not null)
            {
                continue;
            }

            if (run.SearchDown)
            {
                answers[i] = Unreached();
                continue;
            }

            try
            {
                var repos = await SearchAsync(things[i], ct);
                var candidates = new List<Candidate>(repos.Count);
                foreach (var found in repos)
                {
                    var evidence = Evidence(found, await ReadmeAsync(found, run, ct), things[i].Name);
                    candidates.Add(new Candidate(found.HtmlUrl, found.FullName, evidence, Details(found), Maker: OwnerOf(found)));
                }

                answers[i] = candidates.Count > 0
                    ? new FinderAnswer(null, candidates, Entity: "project")
                    : new FinderAnswer(ToolStatus.None, []);
            }
            catch (Exception ex) when (Refused(ex, ct))
            {
                (run.Error, run.SearchDown) = (ex.Message, true);
                answers[i] = Unreached();
            }
        }

        return new FinderResult(answers!, run.Error);
    }

    private static FinderAnswer Unreached() => new(ToolStatus.None, [], Failed: true);

    private static bool Refused(Exception ex, CancellationToken ct) =>
        ex is GitHubUnavailableException or HttpRequestException or JsonException or FormatException or TaskCanceledException && !ct.IsCancellationRequested;

    private async Task<IReadOnlyList<GitHubRepo>> SearchAsync(ThingToFind thing, CancellationToken ct)
    {
        var words = Words(thing.Name);
        if (words.Count == 0)
        {
            return [];
        }

        var spaced = string.Join(' ', words);
        var withMaker = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var all = new List<GitHubRepo>();
        if (Words(thing.Maker) is { Count: > 0 } maker)
        {
            var found = await github.SearchReposAsync($"{spaced} {string.Join(' ', maker)} in:name,description,readme", 3, ct);
            withMaker.UnionWith(found.Select(r => r.FullName));
            all.AddRange(found);
        }

        all.AddRange(await github.SearchReposAsync($"{string.Join('-', words)} in:name", 5, ct));
        all.AddRange(await github.SearchReposAsync($"\"{spaced}\" in:readme,description stars:>200", 3, ct));
        all.AddRange(await github.SearchReposAsync($"{spaced} in:name,description", 3, ct));

        var names = new[] { Squash(thing.Name), Squash(thing.Maker ?? "") }.Where(n => n.Length > 0).ToHashSet(StringComparer.Ordinal);
        int Group(GitHubRepo repo) => withMaker.Contains(repo.FullName) ? 0 : repo.FullName.Split('/').Any(part => names.Contains(Squash(part))) ? 1 : 2;

        return all.DistinctBy(r => r.FullName, StringComparer.OrdinalIgnoreCase)
            .OrderBy(Group).ThenByDescending(r => r.Stars).Take(MaxCandidates)
            .OrderByDescending(r => r.Stars).ToList();
    }

    private async Task<string?> ReadmeAsync(GitHubRepo repo, Run run, CancellationToken ct)
    {
        if (run.Readmes.TryGetValue(repo.FullName, out var known))
        {
            return known;
        }

        if (run.RepositoriesDown || repo.FullName.Split('/') is not [var owner, var name])
        {
            return null;
        }

        try
        {
            return run.Readmes[repo.FullName] = await github.GetReadmeAsync(owner, name, ct);
        }
        catch (Exception ex) when (Refused(ex, ct))
        {
            (run.Error, run.RepositoriesDown) = (ex.Message, true);
            return null;
        }
    }

    private static List<string> Words(string? text)
    {
        // Lower case, so a word cannot be the search operator AND, OR or NOT. A leading "-" would exclude a word.
        var cleaned = string.Concat((text ?? "").ToLowerInvariant().Select(c => char.IsLetterOrDigit(c) || c == '-' ? c : ' '));
        return cleaned.Split(' ', StringSplitOptions.RemoveEmptyEntries).Select(w => w.Trim('-')).Where(w => w.Length > 0).ToList();
    }

    private static string? OwnerOf(GitHubRepo repo) => repo.FullName.Split('/') is [var owner, _] ? owner : null;

    private static Dictionary<string, object> Details(GitHubRepo repo)
    {
        var details = new Dictionary<string, object> { ["stars"] = repo.Stars };
        if (repo.Created is { } created)
        {
            details["created"] = created;
        }

        return details;
    }

    private static string Evidence(GitHubRepo repo, string? readme, string name)
    {
        var lines = new List<string>();
        if (repo.Description is { Length: > 0 } description)
        {
            lines.Add($"description: {Cut(description, MaxDescription)}");
        }

        lines.Add($"stars: {repo.Stars.ToString(CultureInfo.InvariantCulture)}");
        if (repo.Created is { } created)
        {
            lines.Add($"started: {created}");
        }

        if (repo.Topics is { Count: > 0 } topics)
        {
            var squashed = Squash(name);
            lines.Add($"topics: {Cut(string.Join(' ', topics.OrderByDescending(t => squashed.Length > 0 && Squash(t) == squashed).Take(6)), 100)}");
        }

        if (Excerpt(readme, name) is { Length: > 0 } excerpt)
        {
            lines.Add($"README: {excerpt}");
        }

        return Cut(string.Join('\n', lines), ThingsStep.MaxEvidence);
    }

    /// <summary>The begin of the README as plain text, and the place with the name when it is further on. At most <see cref="MaxReadme"/> characters.</summary>
    internal static string Excerpt(string? readme, string name)
    {
        if (readme is null)
        {
            return "";
        }

        var text = Space().Replace(Markup().Replace(Cut(readme, MaxReadmeRead), " "), " ").Trim();
        // A renamed project can keep the old name in an address or a folder, where dashes stand for the spaces.
        var at = text.IndexOf(string.Join('-', Words(name)), StringComparison.OrdinalIgnoreCase) is var dashed and >= 0 && name.Contains(' ')
            ? dashed
            : text.IndexOf(name, StringComparison.OrdinalIgnoreCase);
        if (at <= ReadmeBegin)
        {
            return Cut(text, MaxReadme);
        }

        var around = text[Math.Max(ReadmeBegin, at - BeforeName)..];
        return Cut(text, ReadmeBegin) + Gap + Cut(around, MaxReadme - ReadmeBegin - Gap.Length);
    }

    private static string Cut(string text, int max) =>
        text.Length <= max ? text : text[..(char.IsHighSurrogate(text[max - 1]) ? max - 1 : max)];

    /// <summary>
    /// The repository that the text names for each tool, or null: a URL whose repository name is the tool name (on the tool's line when the text
    /// has more than one), else the only URL of a line that names this tool and no other.
    /// </summary>
    private static (string Owner, string Repo)?[] NamedRepos(IReadOnlyList<ThingToFind> tools)
    {
        var lines = tools.SelectMany(t => t.Addresses).Select(a => a.Line).Distinct().Select(line =>
        {
            var repos = PageAddress.Repositories(line).Select(r => (r.Owner, Repo: r.Name)).DistinctBy(Key).ToList();
            var words = PageAddress.WithoutGitHubUrls(line);
            var mentioned = tools.Select((t, i) => (t.Name, Index: i)).Where(t => Mentions(words, t.Name)).ToList();
            // "Claude Code" also holds "Claude": the longer name is the one the line means.
            var meant = mentioned.Where(t => !mentioned.Any(o => o.Name.Length > t.Name.Length && Mentions(o.Name, t.Name))).Select(t => t.Index).ToList();
            return (Repos: repos, Tools: meant, OtherUrl: PageAddress.HasOtherGitHubUrl(line));
        }).ToList();
        var all = lines.SelectMany(l => l.Repos).DistinctBy(Key).ToList();
        var toolNames = tools.Select(t => Squash(t.Name)).ToHashSet(StringComparer.Ordinal);

        var named = new (string Owner, string Repo)?[tools.Count];
        for (var i = 0; i < tools.Count; i++)
        {
            var name = Squash(tools[i].Name);
            var sameName = all.Where(r => name.Length > 0 && Squash(r.Repo) == name).ToList();
            var ownLines = lines.Where(l => l.Tools is [var only] && only == i).ToList();
            if (sameName.Count > 1)
            {
                var onItsLines = lines.Where(l => l.Tools.Contains(i)).SelectMany(l => l.Repos).Select(Key).ToHashSet(StringComparer.Ordinal);
                sameName = sameName.Where(r => onItsLines.Contains(Key(r))).ToList();
            }

            // A URL with the name of another tool belongs to that tool.
            var beside = ownLines.Where(l => l.Repos.Count == 1 && !l.OtherUrl).Select(l => l.Repos[0]).Where(r => !toolNames.Contains(Squash(r.Repo))).DistinctBy(Key).ToList();
            named[i] = sameName.Count == 1 ? sameName[0] : beside.Count == 1 ? beside[0] : null;
        }

        return named;
    }

    /// <summary>GitHub owner and repository names are case-insensitive.</summary>
    private static string Key((string Owner, string Repo) r) => $"{r.Owner}/{r.Repo}".ToLowerInvariant();

    private static bool Mentions(string text, string name) =>
        Regex.IsMatch(text, $@"(?<![\p{{L}}\p{{N}}]){Regex.Escape(name)}(?![\p{{L}}\p{{N}}])", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

    private static string Squash(string text) => new(text.ToLowerInvariant().Where(char.IsLetterOrDigit).ToArray());

    [GeneratedRegex(@"\[!\[.*?\)\]\([^)]*\)|!\[[^\]]*\]\([^)]*\)|<[^>]+>", RegexOptions.NonBacktracking)]
    private static partial Regex Markup();

    [GeneratedRegex(@"\s+")]
    private static partial Regex Space();
}
