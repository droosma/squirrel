using System.Net;
using System.Text.RegularExpressions;
using Microsoft.Extensions.Logging;
using Squirrel.Core;

namespace Squirrel.Pipeline;

/// <summary>Stories of Hacker News. The address is that of the article; a story with no article is dropped.</summary>
public sealed partial class HackerNewsSearch(HttpClient http, TimeProvider time, ILogger<HackerNewsSearch> logger)
    : SourceSearch(http, time, logger, TimeSpan.FromSeconds(1))
{
    public override string Place => "hackernews";

    protected override Uri Request(string words) =>
        new($"https://hn.algolia.com/api/v1/search?query={Uri.EscapeDataString(words)}&tags=story&hitsPerPage={MaxResults}");

    protected override IEnumerable<FoundSource> Read(byte[] answer) =>
        JsonAnswer.Objects(answer, "hits").Select(hit => new FoundSource(
            JsonAnswer.Text(hit, "title"),
            JsonAnswer.Text(hit, "url"),
            WebUtility.HtmlDecode(Tag().Replace(JsonAnswer.Text(hit, "story_text"), " "))));

    [GeneratedRegex("<[^>]*>")]
    private static partial Regex Tag();
}
