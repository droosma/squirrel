namespace Squirrel.Core;

/// <summary>Derives the sourceType of a capture from its URL host.</summary>
public static class SourceTypes
{
    public const string GitHub = "github";
    public const string Arxiv = "arxiv";
    public const string YouTube = "youtube";
    public const string Reddit = "reddit";
    public const string Instagram = "instagram";
    public const string Podcast = "podcast";
    public const string Web = "web";

    private static readonly (string Domain, string Type)[] Domains =
    [
        ("github.com", GitHub),
        ("arxiv.org", Arxiv),
        ("youtube.com", YouTube),
        ("youtu.be", YouTube),
        ("reddit.com", Reddit),
        ("redd.it", Reddit),
        ("instagram.com", Instagram),
        ("pca.st", Podcast),
        ("pocketcasts.com", Podcast),
        ("podcasts.apple.com", Podcast),
    ];

    public static readonly IReadOnlyDictionary<string, string> LeftOutOfLearnings = new Dictionary<string, string>
    {
        [GitHub] = "A repository is a tool, not an idea to learn.",
        [Reddit] = "The fetch of a Reddit page gives an empty shell, not the post.",
    };

    public static bool HasLearnings(string sourceType) => sourceType is Web or Arxiv or YouTube or Podcast or Instagram;

    /// <summary>Matches the domain itself and its subdomains (www.youtube.com, m.youtube.com).</summary>
    public static string FromUrl(string url)
    {
        if (!Uri.TryCreate(url, UriKind.Absolute, out var uri))
        {
            return Web;
        }

        var host = uri.IdnHost.TrimEnd('.').ToLowerInvariant();
        foreach (var (domain, type) in Domains)
        {
            if (host == domain || host.EndsWith("." + domain, StringComparison.Ordinal))
            {
                return type;
            }
        }

        return Web;
    }
}
