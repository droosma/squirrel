using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Xml;
using System.Xml.Linq;
using AngleSharp.Dom;
using AngleSharp.Html.Parser;
using Squirrel.Core;

namespace Squirrel.Pipeline;

/// <summary>A podcast transcript link of a feed item (<c>podcast:transcript</c>).</summary>
public sealed record PodcastTranscriptLink(string Url, string Type);

/// <summary>The episode that <see cref="PodcastFeed"/> found. Serialised as episode.json (docs/pipeline-contract.md).</summary>
public sealed record PodcastEpisode(
    string? FeedUrl, string? Guid, string Title, string EnclosureUrl, string? EnclosureType, long? EnclosureLength, int? Duration,
    IReadOnlyList<PodcastTranscriptLink> Transcripts, IReadOnlyList<string> ResolvedBy, string? Notes = null);

/// <summary>
/// Fetch step for a podcast item (D85): follows the share link to the episode (at most <c>Media:MaxHops</c> page reads, each through the public-address fence).
/// Order: redirects, then the page (feed link, audio enclosure, og:audio, JSON-LD PodcastEpisode, a link to the show's own page), then the feed item.
/// Writes episode.json and title. Nothing found: needs-extractor (podcast-unresolved). No transcript and too long or too large: needs-extractor (podcast-too-long, podcast-too-large).
/// A target that is not a public address: failed (blocked-address). A timeout, 5xx or network error throws, so the worker retries later.
/// </summary>
public sealed class PodcastFeed(PodcastHttp http, MediaOptions media, FetchOptions fetch, TimeProvider time) : IHandler
{
    public const int MaxHops = 5;

    private static readonly XNamespace Itunes = "http://www.itunes.com/dtds/podcast-1.0.dtd";
    private static readonly XNamespace Podcast = "https://podcastindex.org/namespace/1.0";

    public string Step => PipelineSteps.Fetch;

    public string Name => "PodcastFeed";

    public string Version => "1";

    public string Configuration => $"userAgent={GenericHttpFetch.UserAgent}\nbrowserHosts=pocketcasts.com\nmaxHops={MaxHops}\nmaxDurationMinutes={media.MaxDurationMinutes}\nmaxAudioMegabytes={media.MaxAudioMegabytes}";

    public IReadOnlyList<string> Outputs => [Artifacts.EpisodeJson, Artifacts.Title];

    public bool CanHandle(CaptureItem item) => item.SourceType == SourceTypes.Podcast && Uri.TryCreate(item.Url, UriKind.Absolute, out var uri) && uri.Scheme is "http" or "https";

    /// <summary>What the pages read so far say about the episode. Used to find the item in a feed.</summary>
    private sealed class Hints
    {
        public List<Uri> Pages { get; } = [];

        public string? Title { get; set; }

        public string? Enclosure { get; set; }

        public string? EnclosureType { get; set; }

        public List<string> Trail { get; } = [];
    }

    public async Task<StepOutcome> RunAsync(PipelineContext context, CancellationToken cancellationToken)
    {
        var hints = new Hints();
        Uri? next = new Uri(context.Item.Url);
        var result = new JsonObject();
        PodcastEpisode? episode = null;
        string? failure = null;
        try
        {
            for (var hop = 1; hop <= MaxHops && episode is null && failure is null && next is not null; hop++)
            {
                if (hop > 1)
                {
                    await Task.Delay(fetch.MinInterval, time, cancellationToken);
                }

                var response = await http.GetAsync(next, cancellationToken);
                result["hops"] = hop;
                result["lastUrl"] = response.FinalUrl.AbsoluteUri;
                if (response.Status >= 500)
                {
                    throw new HttpRequestException($"HTTP {response.Status} from {response.FinalUrl.Host}.");
                }

                if (response.Status is < 200 or > 299)
                {
                    failure = $"podcast-unresolved: HTTP {response.Status} from {response.FinalUrl.Host} at hop {hop}.";
                    break;
                }

                if (response.TooLarge)
                {
                    failure = $"podcast-unresolved: the page at hop {hop} is larger than {fetch.MaxBytes} bytes.";
                    break;
                }

                hints.Pages.Add(response.FinalUrl);
                if (response.FinalUrl != next)
                {
                    hints.Trail.Add($"redirect: {next.Host} to {response.FinalUrl.Host}");
                }

                (episode, next) = Read(response, hints);
                if (episode is null && next is null)
                {
                    failure = hints.Trail.Count > 0 && hints.Trail[^1].StartsWith("feed:", StringComparison.Ordinal)
                        ? $"podcast-unresolved: the episode is not in the feed ({hints.Trail[^1]})."
                        : $"podcast-unresolved: no feed, audio or episode page found at {response.FinalUrl.Host}.";
                }
            }
        }
        catch (BlockedAddressException blocked)
        {
            return StepOutcome.Stop(StepStatus.Failed, blocked.Message, result);
        }

        if (episode is null)
        {
            return StepOutcome.Stop(StepStatus.NeedsExtractor, failure ?? $"podcast-unresolved: no episode found within {MaxHops} hops.", result);
        }

        result["resolvedBy"] = new JsonArray([.. episode.ResolvedBy.Select(r => (JsonNode?)JsonValue.Create(r))]);
        result["enclosureUrl"] = episode.EnclosureUrl;
        result["transcripts"] = episode.Transcripts.Count;
        if (episode.Duration is { } seconds)
        {
            result["durationSeconds"] = seconds;
        }

        // The limits matter only when audio is needed: a published transcript needs no download.
        if (episode.Transcripts.Count == 0)
        {
            if (episode.Duration is { } duration && (int)Math.Ceiling(duration / 60.0) is var minutes && minutes > media.MaxDurationMinutes)
            {
                return StepOutcome.Stop(StepStatus.NeedsExtractor, $"podcast-too-long: {minutes} min, limit {media.MaxDurationMinutes}", result);
            }

            if (episode.EnclosureLength > media.MaxAudioMegabytes * 1024L * 1024L)
            {
                return StepOutcome.Stop(StepStatus.NeedsExtractor, $"podcast-too-large: {episode.EnclosureLength / (1024 * 1024)} MB, limit {media.MaxAudioMegabytes}", result);
            }
        }

        context.Set(Artifacts.EpisodeJson, JsonSerializer.Serialize(episode, SquirrelJson.Options));
        context.Title = episode.Title;
        return StepOutcome.Done(result);
    }

    /// <summary>Reads one answer. Gives the episode, or the next URL to read, or neither (a dead end).</summary>
    private (PodcastEpisode? Episode, Uri? Next) Read(PodcastResponse response, Hints hints)
    {
        var url = response.FinalUrl;
        if (response.MediaType.StartsWith("audio/", StringComparison.Ordinal))
        {
            hints.Trail.Add("direct-audio");
            return (new PodcastEpisode(null, null, hints.Title ?? url.Segments[^1], url.AbsoluteUri, response.MediaType, null, null, [], hints.Trail), null);
        }

        var text = System.Text.Encoding.UTF8.GetString(response.Body!);
        if (response.MediaType.Contains("xml", StringComparison.Ordinal) || text.AsSpan().TrimStart().StartsWith("<?xml") || text.Contains("<rss", StringComparison.Ordinal))
        {
            hints.Trail.Add($"feed: {url.Host}");
            return (FromFeed(text, url, hints), null);
        }

        if (!response.MediaType.Contains("html", StringComparison.Ordinal))
        {
            return (null, null);
        }

        return FromPage(text, url, hints);
    }

    private static (PodcastEpisode? Episode, Uri? Next) FromPage(string html, Uri url, Hints hints)
    {
        var document = new HtmlParser().ParseDocument(html);
        string? Meta(string name) => document.QuerySelector($"meta[property='{name}'], meta[name='{name}']")?.GetAttribute("content") is { Length: > 0 } c ? c.Trim() : null;
        Uri? Resolve(string? value) => value is { Length: > 0 } && Uri.TryCreate(url, value, out var u) && u.Scheme is "http" or "https" ? u : null;

        var episode = JsonLdEpisode(document);
        hints.Title ??= Meta("og:title") ?? episode?["name"]?.GetValue<string>() ?? document.Title?.Trim();
        var enclosure = Resolve(Meta("og:audio") ?? Meta("og:audio:url") ?? episode?["associatedMedia"]?["contentUrl"]?.GetValue<string>()
            ?? document.QuerySelector("audio[src], audio source[src]")?.GetAttribute("src")
            ?? document.QuerySelectorAll("a[href]").Select(a => a.GetAttribute("href")).FirstOrDefault(IsAudioPath));
        var feed = Resolve(document.QuerySelectorAll("link[rel~='alternate']").FirstOrDefault(l => IsFeedType(l.GetAttribute("type")))?.GetAttribute("href"));
        if (enclosure is not null)
        {
            hints.Enclosure = enclosure.AbsoluteUri;
            hints.EnclosureType = Meta("og:audio:type");
        }

        if (feed is not null && !hints.Pages.Contains(feed))
        {
            hints.Trail.Add($"page: feed link on {url.Host}");
            return (null, feed);
        }

        if (enclosure is not null)
        {
            hints.Trail.Add($"page: audio enclosure on {url.Host}");
            return (new PodcastEpisode(null, null, hints.Title ?? enclosure.Segments[^1], enclosure.AbsoluteUri, hints.EnclosureType, null, DurationOf(episode?["duration"]?.GetValue<string>()), [], hints.Trail, Meta("og:description")), null);
        }

        // The show's own episode page: another host than this page and the known pages.
        var own = Resolve(episode?["url"]?.GetValue<string>() ?? document.QuerySelector("link[rel='canonical']")?.GetAttribute("href") ?? Meta("og:url"));
        if (own is not null && !hints.Pages.Any(p => p.Host == own.Host))
        {
            hints.Trail.Add($"page: show episode page {own.Host}");
            return (null, own);
        }

        return (null, null);
    }

    private static JsonObject? JsonLdEpisode(IDocument document)
    {
        foreach (var script in document.QuerySelectorAll("script[type='application/ld+json']"))
        {
            try
            {
                var node = JsonNode.Parse(script.TextContent);
                var candidates = node is JsonArray array ? array.AsEnumerable() : [node];
                if (candidates.OfType<JsonObject>().FirstOrDefault(o => o["@type"]?.ToString() == "PodcastEpisode") is { } found)
                {
                    return found;
                }
            }
            catch (JsonException)
            {
                // Page markup is not trusted: a broken block is skipped.
            }
        }

        return null;
    }

    private PodcastEpisode? FromFeed(string xml, Uri feedUrl, Hints hints)
    {
        XDocument document;
        try
        {
            using var reader = XmlReader.Create(new StringReader(xml), new XmlReaderSettings { DtdProcessing = DtdProcessing.Prohibit, XmlResolver = null });
            document = XDocument.Load(reader);
        }
        catch (XmlException)
        {
            return null;
        }

        var items = document.Descendants("item").ToList();
        var pageKeys = hints.Pages.Select(p => Key(p.AbsoluteUri)).ToHashSet();
        var item = items.FirstOrDefault(i => hints.Enclosure is { } e && i.Element("enclosure")?.Attribute("url")?.Value is { } u && NoQuery(u) == NoQuery(e))
            ?? items.FirstOrDefault(i => i.Element("guid")?.Value.Trim() is { Length: > 0 } g && hints.Pages.Any(p => p.AbsoluteUri.Contains(g, StringComparison.OrdinalIgnoreCase)))
            ?? items.FirstOrDefault(i => i.Element("link")?.Value.Trim() is { Length: > 0 } l && pageKeys.Contains(Key(l)))
            ?? items.FirstOrDefault(i => hints.Title is { Length: > 0 } t && string.Equals(i.Element("title")?.Value.Trim(), t, StringComparison.OrdinalIgnoreCase));
        if (item?.Element("enclosure") is not { } enclosure || enclosure.Attribute("url")?.Value is not { Length: > 0 } enclosureUrl)
        {
            return null;
        }

        hints.Trail.Add($"feed: matched item by {(hints.Enclosure is not null && NoQuery(enclosureUrl) == NoQuery(hints.Enclosure) ? "enclosure" : "guid, link or title")}");
        var transcripts = item.Elements(Podcast + "transcript")
            .Select(t => (Url: t.Attribute("url")?.Value, Type: t.Attribute("type")?.Value ?? ""))
            .Where(t => t.Url is { Length: > 0 } && Uri.TryCreate(feedUrl, t.Url, out var u) && u.Scheme is "http" or "https")
            .Select(t => new PodcastTranscriptLink(new Uri(feedUrl, t.Url!).AbsoluteUri, t.Type)).ToList();
        return new PodcastEpisode(
            feedUrl.AbsoluteUri, item.Element("guid")?.Value.Trim(), item.Element("title")?.Value.Trim() is { Length: > 0 } title ? title : hints.Title ?? "Podcast episode",
            new Uri(feedUrl, enclosureUrl).AbsoluteUri, enclosure.Attribute("type")?.Value,
            long.TryParse(enclosure.Attribute("length")?.Value, out var length) && length > 0 ? length : null,
            DurationOf(item.Element(Itunes + "duration")?.Value), transcripts, hints.Trail, NotesOf(item));
    }

    /// <summary>The show notes of a feed item as plain text, at most 20 000 characters.</summary>
    private static string? NotesOf(XElement item)
    {
        var html = item.Element("{http://purl.org/rss/1.0/modules/content/}encoded")?.Value ?? item.Element("description")?.Value ?? item.Element(Itunes + "summary")?.Value;
        var text = html is null ? "" : new HtmlParser().ParseDocument(html).Body?.TextContent.Trim() ?? "";
        return text.Length == 0 ? null : text[..Math.Min(text.Length, 20_000)];
    }

    /// <summary>itunes:duration: seconds, MM:SS or HH:MM:SS.</summary>
    internal static int? DurationOf(string? value)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            return null;
        }

        if (value.StartsWith("PT", StringComparison.Ordinal))
        {
            try
            {
                return (int)XmlConvert.ToTimeSpan(value).TotalSeconds;
            }
            catch (FormatException)
            {
                return null;
            }
        }

        var parts = value.Trim().Split(':');
        var seconds = 0.0;
        foreach (var part in parts)
        {
            if (!double.TryParse(part, NumberStyles.Float, CultureInfo.InvariantCulture, out var n))
            {
                return null;
            }

            seconds = seconds * 60 + n;
        }

        return parts.Length <= 3 ? (int)seconds : null;
    }

    private static bool IsFeedType(string? type) => type is "application/rss+xml" or "application/atom+xml";

    private static bool IsAudioPath(string? href) =>
        href is { Length: > 0 } && Uri.TryCreate(href, UriKind.RelativeOrAbsolute, out var u) && (u.IsAbsoluteUri ? u.AbsolutePath : href.Split('?')[0]) is var path
        && (path.EndsWith(".mp3", StringComparison.OrdinalIgnoreCase) || path.EndsWith(".m4a", StringComparison.OrdinalIgnoreCase));

    private static string NoQuery(string url) => url.Split('?')[0];

    /// <summary>A comparable form of a page URL: no scheme, query, fragment or trailing slash.</summary>
    private static string Key(string url) => Uri.TryCreate(url.Trim(), UriKind.Absolute, out var u) ? (u.IdnHost + u.AbsolutePath).TrimEnd('/').ToLowerInvariant() : url;
}
