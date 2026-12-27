using System.Text.RegularExpressions;

namespace Squirrel.Core;

/// <summary>
/// The one parser of GitHub repository and YouTube video addresses (docs/pipeline-contract.md "Repository addresses"). Every step uses it,
/// so two steps cannot disagree about which text is a repository.
/// </summary>
public static partial class PageAddress
{
    public const string GitHubKey = "github:";

    public const string PageKey = "page:";

    /// <summary>The canonical address of a repository or a video. <c>Key</c> is what two addresses of the same page share; <c>Term</c> finds stored URLs of it.</summary>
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
        return video && VideoId(uri.AbsoluteUri) is { } id
            ? new Address($"https://www.youtube.com/watch?v={id}", $"youtube:{id}", id)
            : null;
    }

    /// <summary>
    /// The canonical address of a web page (D910): <c>https</c>, no fragment and no <c>utm_*</c> parameter. Null for a URL that is not
    /// <c>http</c> or <c>https</c>, has another port, a user or an IP address as host, or a host without a dot.
    /// </summary>
    public static Address? Page(string? url)
    {
        if (url is null || !Uri.TryCreate(url, UriKind.Absolute, out var uri) || uri.Scheme is not ("http" or "https")
            || !uri.IsDefaultPort || uri.UserInfo.Length > 0 || uri.HostNameType != UriHostNameType.Dns || !uri.Host.TrimEnd('.').Contains('.'))
        {
            return null;
        }

        var kept = uri.Query.TrimStart('?').Split('&', StringSplitOptions.RemoveEmptyEntries)
            .Where(p => !p.StartsWith("utm_", StringComparison.OrdinalIgnoreCase));
        var query = string.Join('&', kept);
        query = query.Length == 0 ? "" : "?" + query;
        var host = uri.IdnHost.TrimEnd('.').ToLowerInvariant();
        var bare = host.StartsWith("www.", StringComparison.Ordinal) ? host[4..] : host;
        var path = uri.AbsolutePath.TrimEnd('/');
        return new Address($"https://{host}{uri.AbsolutePath}{query}", $"{PageKey}{bare}{path}{query}", $"{bare}{path}");
    }

    /// <summary>The address of any URL: the canonical one of a repository or a video, else the URL itself.</summary>
    public static Address Of(string url) => Canonical(url) ?? new Address(url, url, url);

    /// <summary>The video id of a youtube.com or youtu.be URL (watch, shorts, embed, live, v, youtu.be), or null when there is none or it is not 11 allowed characters.</summary>
    public static string? VideoId(string url)
    {
        if (!Uri.TryCreate(url, UriKind.Absolute, out var uri))
        {
            return null;
        }

        var segments = uri.AbsolutePath.Split('/', StringSplitOptions.RemoveEmptyEntries);
        string? id;
        if (uri.Host.Equals("youtu.be", StringComparison.OrdinalIgnoreCase))
        {
            id = segments.FirstOrDefault();
        }
        else if (segments is [("shorts" or "embed" or "live" or "v"), var next, ..])
        {
            id = next;
        }
        else
        {
            id = System.Web.HttpUtility.ParseQueryString(uri.Query)["v"];
        }

        return id is not null && VideoIdPattern().IsMatch(id) ? id : null;
    }

    /// <summary>
    /// The GitHub and YouTube URLs of a text, without the punctuation of the sentence around them. A URL that ends in dots was cut short and
    /// names another page or none, so it is skipped.
    /// </summary>
    public static IEnumerable<string> Urls(string? text) =>
        text is null ? [] : PageUrl().Matches(text).Select(m => Trim(m.Value)).OfType<string>();

    /// <summary>The repositories that the URLs of a text name.</summary>
    public static IEnumerable<Repository> Repositories(string text) => Urls(text).Select(RepositoryOf).OfType<Repository>();

    /// <summary>Whether the text has a URL of github.com that names no repository, such as a cut URL or a page of GitHub.</summary>
    public static bool HasOtherGitHubUrl(string text) => PageUrl().Matches(text).Any(m => IsGitHub(m.Value) && RepositoryOf(Trim(m.Value)) is null);

    /// <summary>The text with a space in place of each URL of github.com.</summary>
    public static string WithoutGitHubUrls(string text) => PageUrl().Replace(text, m => IsGitHub(m.Value) ? " " : m.Value);

    private static bool IsGitHub(string url) => Parse(url)?.Host is "github.com" or "www.github.com";

    /// <summary>The URL without the punctuation after it, or null when it was cut short.</summary>
    private static string? Trim(string match)
    {
        var url = match.TrimEnd('.', ':', '!', '?', '*', '…');
        var tail = match[url.Length..];
        return tail.Contains('…') || tail.Contains("...", StringComparison.Ordinal) ? null : url;
    }

    private static bool IsCut(string url) => url.EndsWith('…') || url.EndsWith("...", StringComparison.Ordinal);

    private static Uri? Parse(string url) =>
        Uri.TryCreate(url.Contains("://", StringComparison.Ordinal) ? url : "https://" + url, UriKind.Absolute, out var uri)
        && uri.Scheme is "http" or "https"
            ? uri
            : null;

    // A URL is printable ASCII, so other text ends it; '…' stays to show a cut URL. A bracket, a quote and a list comma end it too.
    [GeneratedRegex(@"(?<![A-Za-z0-9.@/_-])(?:https?://)?(?:(?:www|m|music)\.)?(?:github\.com|youtube\.com|youtu\.be)/[\x21-\x7E…-[""'<>()\[\]{}|`,;]]+", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex PageUrl();

    [GeneratedRegex("^[A-Za-z0-9][A-Za-z0-9-]{0,38}$")]
    private static partial Regex OwnerName();

    [GeneratedRegex("^[A-Za-z0-9._-]{1,100}$")]
    private static partial Regex RepoName();

    [GeneratedRegex("^[A-Za-z0-9_-]{11}$")]
    private static partial Regex VideoIdPattern();
}
