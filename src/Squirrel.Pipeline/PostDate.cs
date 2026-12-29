using System.Globalization;
using System.Text.RegularExpressions;
using Squirrel.Core;

namespace Squirrel.Pipeline;

/// <summary>The date of a post: that in the description of an Instagram page, else the time of the capture.</summary>
internal static partial class PostDate
{
    public static async Task<DateTimeOffset?> OfAsync(IContentStore content, CaptureItem item, CancellationToken ct)
    {
        if (item.SourceType == SourceTypes.Instagram && await content.ReadAsync(item.Id, Artifacts.Html, ct) is { } html
            && InDescription().Match(html) is { Success: true } match
            && DateTimeOffset.TryParse(match.Groups["date"].Value, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var posted))
        {
            return posted;
        }

        return DateTimeOffset.TryParse(item.CapturedAt, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var captured) ? captured : null;
    }

    [GeneratedRegex(@"<meta\b[^>]*?description[^>]*?\son (?<date>(?:January|February|March|April|May|June|July|August|September|October|November|December) \d{1,2}, \d{4}):", RegexOptions.CultureInvariant)]
    private static partial Regex InDescription();
}
