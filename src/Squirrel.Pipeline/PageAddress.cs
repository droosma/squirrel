using System.Text.RegularExpressions;

namespace Squirrel.Pipeline;

/// <summary>
/// The one parser of GitHub repository and YouTube video addresses (docs/pipeline-contract.md "Repository addresses"). Every step uses it,
/// so two steps cannot disagree about which text is a repository.
/// </summary>
internal static partial class PageAddress
{
    public const string GitHubKey = "github:";

    /// <summary>The canonical address of a repository or a video.</summary>
    public sealed record Address(string Url, string Key, string Term);

    /// <summary>The repository a URL names. <paramref name="IsRoot"/> is false for a page inside it, such as an issue or a tree.</summary>
    public sealed record Repository(string Owner, string Name, bool IsRoot);

    /// <summary>First path segments of github.com that are pages of GitHub, not owners.</summary>
    private static readonly HashSet<string> GitHubPages = new(StringComparer.OrdinalIgnoreCase)
    {
        "about", "apps", "collections", "contact", "customer-stories", "enterprise", "events", "explore", "features", "login", "marketplace",
        "notifications", "orgs", "pricing", "readme", "search", "security", "settings", "site", "solutions", "sponsors", "topics", "trending", "users",
    };

    /// <summary>The repository that the URL, with or without a scheme, is in, or null.</summary>
    public static Repository? RepositoryOf(string? url)
    {
        if (url is null || IsCut(url) || Parse(url) is not { } uri || uri.Host is not ("github.com" or "www.github.com"))
        {
            return null;
        }

        var path = uri.AbsolutePath.Split('/', StringSplitOptions.RemoveEmptyEntries);
        if (path is not [var owner, var name, ..] || GitHubPages.Contains(owner) || !OwnerName().IsMatch(owner))
        {
            return null;
        }

        var repo = name.EndsWith(".git", StringComparison.OrdinalIgnoreCase) ? name[..^4] : name;
        return RepoName().IsMatch(repo) && repo is not ("." or "..") ? new Repository(owner, repo, path.Length == 2) : null;
    }

    /// <summary>The canonical address of a GitHub repository or a YouTube video, or null for every other URL.</summary>
    public static Address? Canonical(string? url)
    {
        if (RepositoryOf(url) is { IsRoot: true, Owner: var owner, Name: var repo })
        {
            return new Address($"https://github.com/{owner}/{repo}", $"{GitHubKey}{owner}/{repo}".ToLowerInvariant(), $"github.com/{owner}/{repo}");
        }

        if (url is null || Parse(url) is not { } uri)
        {
            return null;
        }

        var path = uri.AbsolutePath.Split('/', StringSplitOptions.RemoveEmptyEntries);
        var video = uri.Host switch
        {
            "youtu.be" => path.Length == 1,
            "youtube.com" or "www.youtube.com" or "m.youtube.com" or "music.youtube.com" => path is ["watch"] or ["shorts" or "embed" or "live" or "v", _],
            _ => false,
        };
        return video && YouTubeMetadata.VideoId(uri.AbsoluteUri) is { } id
            ? new Address($"https://www.youtube.com/watch?v={id}", $"youtube:{id}", id)
            : null;
    }

    /// <summary>
    /// The GitHub and YouTube URLs of a text, without the punctuation of the sentence around them. A URL that ends in dots was cut short and
    /// names another page or none, so it is skipped.
    /// </summary>
    public static IEnumerable<string> Urls(string? text) =>
        text is null ? [] : PageUrl().Matches(text).Select(m => Trim(m.Value)).OfType<string>();

    /// <summary>The repositories that the URLs of a text name.</summary>
    public static IEnumerable<Repository> Repositories(string text) => Urls(text).Select(RepositoryOf).OfType<Repository>();

    /// <summary>The text with a space in place of each repository URL.</summary>
    public static string WithoutRepositoryUrls(string text) => PageUrl().Replace(text, m => RepositoryOf(Trim(m.Value)) is null ? m.Value : " ");

    /// <summary>The URL without the punctuation after it, or null when it was cut short.</summary>
    private static string? Trim(string match)
    {
        var url = match.TrimEnd(':', '!', '?', '*');
        return IsCut(url) ? null : url.TrimEnd('.');
    }

    private static bool IsCut(string url) => url.EndsWith('…') || url.EndsWith("...", StringComparison.Ordinal);

    private static Uri? Parse(string url) =>
        Uri.TryCreate(url.Contains("://", StringComparison.Ordinal) ? url : "https://" + url, UriKind.Absolute, out var uri)
        && uri.Scheme is "http" or "https"
            ? uri
            : null;

    // A URL ends at a space, a bracket, a quote, a list comma, a dash or an emoji.
    [GeneratedRegex(@"(?<![A-Za-z0-9.@/_-])(?:https?://)?(?:(?:www|m|music)\.)?(?:github\.com|youtube\.com|youtu\.be)/[^\s""'<>()\[\]{}|`,;“”‘’«»–—\p{So}\p{Cs}]+", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex PageUrl();

    [GeneratedRegex("^[A-Za-z0-9][A-Za-z0-9-]{0,38}$")]
    private static partial Regex OwnerName();

    [GeneratedRegex("^[A-Za-z0-9._-]{1,100}$")]
    private static partial Regex RepoName();
}
