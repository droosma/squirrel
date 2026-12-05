using System.Text.RegularExpressions;

namespace Squirrel.Core;

/// <summary>The URL resolution rule of the capture contract. Resolved URLs are in normalized form (Uri.AbsoluteUri).</summary>
public static partial class UrlResolver
{
    /// <summary>Returns the normalized resolved URL, or null when no rule step finds one.</summary>
    public static string? Resolve(string? url, string? text, string? title) =>
        Normalize(url?.Trim()) ?? FindFirst(text) ?? FindFirst(title);

    /// <summary>
    /// Returns the first http or https URL in free text, normalized. A URL starts at http:// or https:// (any case) and ends at the first whitespace.
    /// Then trailing .,;:!?'" and an unbalanced trailing ) or ] are stripped until nothing changes.
    /// A candidate that does not parse as an absolute URL is skipped.
    /// </summary>
    public static string? FindFirst(string? value)
    {
        if (value is null)
        {
            return null;
        }

        foreach (Match match in UrlPattern().Matches(value))
        {
            if (Normalize(TrimTrailing(match.Value)) is { } found)
            {
                return found;
            }
        }

        return null;
    }

    /// <summary>Returns Uri.AbsoluteUri when the value is an absolute http or https URL. Otherwise null. Uri rejects http URLs without a host.</summary>
    public static string? Normalize(string? value) =>
        value is not null
        && Uri.TryCreate(value, UriKind.Absolute, out var uri)
        && (uri.Scheme == Uri.UriSchemeHttp || uri.Scheme == Uri.UriSchemeHttps)
            ? uri.AbsoluteUri
            : null;

    // A candidate always starts with "http://", so trimming never empties it.
    private static string TrimTrailing(string value)
    {
        while (true)
        {
            var last = value[^1];
            var trim = last switch
            {
                '.' or ',' or ';' or ':' or '!' or '?' or '\'' or '"' => true,
                ')' => Count(value, '(') < Count(value, ')'),
                ']' => Count(value, '[') < Count(value, ']'),
                _ => false,
            };
            if (!trim)
            {
                return value;
            }

            value = value[..^1];
        }
    }

    private static int Count(string value, char c) => value.Count(x => x == c);

    [GeneratedRegex(@"https?://\S+", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex UrlPattern();
}
