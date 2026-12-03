namespace Squirrel.Core;

/// <summary>GET /api/tags: counts per tag and per host (docs/capture-contract.md, "GET /api/tags").</summary>
public static class TagStatistics
{
    /// <summary>
    /// Builds the tag list from the tags, URL and updatedAt of items (archived items count too): count descending, then tag ascending (ordinal).
    /// Hosts per tag: count descending, then host ascending (ordinal). lastUsedAt: the latest updatedAt.
    /// </summary>
    public static IReadOnlyList<TagSummary> Summarize(IEnumerable<(IReadOnlyList<string> Tags, string Url, string UpdatedAt)> items) =>
        items
            .SelectMany(item => item.Tags.Select(tag => (Tag: tag, Host: Host(item.Url), item.UpdatedAt)))
            .GroupBy(use => use.Tag, StringComparer.Ordinal)
            .Select(uses => new TagSummary(
                uses.Key,
                uses.Count(),
                uses.Select(use => use.UpdatedAt).Max(StringComparer.Ordinal)!,
                uses.GroupBy(use => use.Host, StringComparer.Ordinal)
                    .Select(hosts => new HostCount(hosts.Key, hosts.Count()))
                    .OrderByDescending(host => host.Count)
                    .ThenBy(host => host.Host, StringComparer.Ordinal)
                    .ToList()))
            .OrderByDescending(summary => summary.Count)
            .ThenBy(summary => summary.Tag, StringComparer.Ordinal)
            .ToList();

    /// <summary>The host of a URL: ASCII (punycode), lowercase, no port, one leading "www." removed. "" when the URL does not parse.</summary>
    public static string Host(string url)
    {
        if (!Uri.TryCreate(url, UriKind.Absolute, out var uri))
        {
            return "";
        }

        var host = uri.IdnHost.ToLowerInvariant();
        return host.StartsWith("www.", StringComparison.Ordinal) ? host[4..] : host;
    }
}
