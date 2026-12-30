using System.Diagnostics;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using AngleSharp.Html.Dom;
using AngleSharp.Html.Parser;
using SmartReader;
using Squirrel.Core;

namespace Squirrel.Pipeline;

/// <summary>Extract settings (configuration section Extract).</summary>
public sealed class ExtractOptions
{
    /// <summary>Extracted text shorter than this is thin content: needs-extractor, no summary (D22).</summary>
    public int MinTextLength { get; set; } = 500;

    /// <summary>An Instagram caption shorter than this is no content: needs-extractor (D58). A caption is short by nature, so this is far below D22.</summary>
    public int InstagramMinCaptionLength { get; set; } = 40;

    /// <summary>Hard time limit for the Readability parse (SEC-12-01). On timeout the step ends needs-extractor (extract-timeout).</summary>
    public TimeSpan Timeout { get; set; } = TimeSpan.FromSeconds(30);

    /// <summary>A page nested deeper than this is not parsed: needs-extractor (extract-too-deep). Parse time grows about quadratically with depth.</summary>
    public int MaxDepth { get; set; } = 256;
}

/// <summary>Page metadata from the HTML head: OpenGraph first, then the plain tags.</summary>
public sealed record PageMetadata(
    string? Title, string? Description, string? Image, string? CanonicalUrl, string? SiteName,
    string? Type, string? Author, string? PublishedTime, string? Video, string? Language, IReadOnlyList<string> Keywords)
{
    public const string Version = "metadata=3";

    private const int MaxLength = 1000;
    private const int MaxKeywords = 20;

    public static PageMetadata Read(IHtmlDocument document, Uri baseUrl)
    {
        string? Meta(string attribute, string name) =>
            Clip(document.QuerySelectorAll($"meta[{attribute}]")
                .FirstOrDefault(m => string.Equals(m.GetAttribute(attribute), name, StringComparison.OrdinalIgnoreCase))?.GetAttribute("content"));

        string? Url(string? value) => value is not null && Uri.TryCreate(baseUrl, value, out var url) && url.Scheme is "http" or "https" ? url.AbsoluteUri : null;

        var ld = ReadJsonLd(document);

        string? Text(JsonNode? node) => Clip(node switch
        {
            JsonValue v => v.TryGetValue<string>(out var text) ? text : null,
            JsonArray { Count: > 0 } a => Text(a[0]),
            JsonObject o => Text(o["name"]),
            _ => null,
        });

        var keywords = document.QuerySelectorAll("meta[property]")
            .Where(m => string.Equals(m.GetAttribute("property"), "article:tag", StringComparison.OrdinalIgnoreCase))
            .Select(m => m.GetAttribute("content"))
            .Concat((Meta("name", "keywords") ?? "").Split(','))
            .Concat(ld?["keywords"] switch
            {
                JsonArray a => a.Select(Text),
                var other => (Text(other) ?? "").Split(','),
            })
            .Select(Clip).OfType<string>()
            .Distinct(StringComparer.OrdinalIgnoreCase).Take(MaxKeywords).ToList();

        return new PageMetadata(
            Meta("property", "og:title") ?? Meta("name", "twitter:title") ?? Clip(document.Title),
            Meta("property", "og:description") ?? Meta("name", "description") ?? Meta("name", "twitter:description") ?? Text(ld?["caption"]) ?? Text(ld?["description"]),
            Url(Meta("property", "og:image") ?? Meta("name", "twitter:image")),
            Url(document.QuerySelector("link[rel=canonical]")?.GetAttribute("href") ?? Meta("property", "og:url")),
            Meta("property", "og:site_name"),
            Meta("property", "og:type") ?? Text(ld?["@type"]),
            Meta("property", "article:author") ?? Text(ld?["author"]),
            Meta("property", "article:published_time") ?? Text(ld?["datePublished"]),
            Url(Meta("property", "og:video") ?? Meta("property", "og:video:url")),
            Clip(document.DocumentElement?.GetAttribute("lang")),
            keywords);
    }

    /// <summary>The first schema.org node with a type, from the page's JSON-LD scripts (also inside @graph). Bad JSON is skipped.</summary>
    private static JsonObject? ReadJsonLd(IHtmlDocument document)
    {
        foreach (var script in document.QuerySelectorAll("script[type]")
                     .Where(s => string.Equals(s.GetAttribute("type"), "application/ld+json", StringComparison.OrdinalIgnoreCase)))
        {
            JsonNode? root;
            try
            {
                root = JsonNode.Parse(script.TextContent);
                // Parse fills objects lazily: a duplicate key throws on first access. Read every node here.
                Force(root);
            }
            catch (Exception e) when (e is JsonException or ArgumentException)
            {
                continue;
            }

            var nodes = root switch
            {
                JsonArray a => a.OfType<JsonObject>(),
                JsonObject o when o["@graph"] is JsonArray g => g.OfType<JsonObject>(),
                JsonObject o => [o],
                _ => [],
            };
            var node = nodes.FirstOrDefault(n => n["@type"] is not null);
            if (node is not null)
            {
                return node;
            }
        }

        return null;
    }

    private static void Force(JsonNode? node)
    {
        foreach (var child in node switch { JsonObject o => o.Select(p => p.Value), JsonArray a => a, _ => [] })
        {
            Force(child);
        }
    }

    private static string? Clip(string? value)
    {
        var text = value?.Trim();
        return string.IsNullOrEmpty(text) ? null : CaptureValidator.Truncate(text, MaxLength);
    }
}

/// <summary>
/// Extract v1: the main text with SmartReader (a .NET port of Mozilla Readability) plus page metadata.
/// Text below the minimum length is thin content: needs-extractor (D22). The text goes to the content store, not the item.
/// </summary>
public sealed class ReadabilityExtract(ExtractOptions options) : IHandler
{
    public string Step => PipelineSteps.Extract;

    public string Name => "Readability";

    public string Version => "1";

    public string Configuration => $"minTextLength={options.MinTextLength};maxDepth={options.MaxDepth};{PageMetadata.Version};reading={ReadingVersion.Format}";

    public IReadOnlyList<string> Inputs => [Artifacts.Html, Artifacts.Page];

    public IReadOnlyList<string> Outputs => [Artifacts.Text, Artifacts.Title, Artifacts.Reading];

    /// <summary>Makes the reading version. Tests replace it.</summary>
    public Func<FetchedPage, Article, string?, string?, string, ReadingResult> Read { get; init; } = ReadingVersion.Make;

    public bool CanHandle(CaptureItem item) => true;

    private static readonly HashSet<string> NoDepth = new(StringComparer.OrdinalIgnoreCase)
    {
        "area", "base", "br", "col", "embed", "hr", "img", "input", "link", "meta", "source", "track", "wbr",
        "p", "li", "dt", "dd", "tr", "td", "th", "option", // end tag is often left out; the browser closes them
    };

    /// <summary>Abandoned parse threads still running (a timed-out parse cannot be cancelled). Bounded by MaxDepth and Fetch:MaxBytes.</summary>
    public static int AbandonedParses => Volatile.Read(ref abandoned);

    private static int abandoned;

    /// <summary>Deepest element nesting from a fast scan of the tags. Not exact (comments and script text are not skipped), enough as a cap.</summary>
    public static int Depth(string html)
    {
        int depth = 0, max = 0;
        for (var i = html.IndexOf('<'); i >= 0 && i + 1 < html.Length; i = html.IndexOf('<', i + 1))
        {
            if (html[i + 1] == '/')
            {
                depth = Math.Max(0, depth - 1);
            }
            else if (char.IsAsciiLetter(html[i + 1]))
            {
                var end = i + 1;
                while (end < html.Length && char.IsAsciiLetterOrDigit(html[end]))
                {
                    end++;
                }

                if (!NoDepth.Contains(html[(i + 1)..end]))
                {
                    max = Math.Max(max, ++depth);
                }
            }
        }

        return max;
    }

    public async Task<StepOutcome> RunAsync(PipelineContext context, CancellationToken cancellationToken)
    {
        var page = context.Page ?? throw new InvalidOperationException("The extract step needs a fetched page.");
        var depth = Depth(page.Html);
        if (depth > options.MaxDepth)
        {
            return StepOutcome.Stop(StepStatus.NeedsExtractor, $"extract-too-deep: nesting {depth}, limit {options.MaxDepth}", new JsonObject());
        }

        // SmartReader and AngleSharp take no cancellation token: parse on a thread we can abandon on timeout.
        var clock = Stopwatch.StartNew();
        var parse = new TaskCompletionSource<(PageMetadata, Article)>(TaskCreationOptions.RunContinuationsAsynchronously);
        var reading = new TaskCompletionSource<ReadingResult?>(TaskCreationOptions.RunContinuationsAsynchronously);
        var web = context.Item.SourceType == SourceTypes.Web;
        var thread = new Thread(() =>
        {
            try
            {
                var document = new HtmlParser().ParseDocument(page.Html);
                var metadata = PageMetadata.Read(document, page.FinalUrl);
                var article = new Reader(page.FinalUrl.AbsoluteUri, document) { ContinueIfNotReadable = true }.GetArticle();
                var text = CleanText(article.TextContent);
                parse.TrySetResult((metadata, article));
                try
                {
                    reading.TrySetResult(web && text.Length >= options.MinTextLength
                        ? Read(page, article, metadata.Title ?? NullIfEmpty(article.Title), metadata.Language, text)
                        : null);
                }
                catch (Exception e)
                {
                    reading.TrySetException(e);
                }
            }
            catch (Exception e)
            {
                parse.TrySetException(e);
                reading.TrySetResult(null);
            }
        }) { IsBackground = true };
        thread.Start();
        try
        {
            await parse.Task.WaitAsync(options.Timeout, cancellationToken);
        }
        catch (TimeoutException)
        {
            Abandon(reading.Task);
            return StepOutcome.Stop(StepStatus.NeedsExtractor, $"extract-timeout: no result in {options.Timeout.TotalSeconds:0.#} s", new JsonObject());
        }

        var (metadata, article) = await parse.Task;
        var text = CleanText(article.TextContent);
        var title = metadata.Title ?? NullIfEmpty(article.Title);

        var result = new JsonObject
        {
            ["title"] = title,
            ["description"] = metadata.Description,
            ["image"] = metadata.Image,
            ["canonicalUrl"] = metadata.CanonicalUrl,
            ["siteName"] = metadata.SiteName,
            ["type"] = metadata.Type,
            ["author"] = metadata.Author,
            ["publishedTime"] = metadata.PublishedTime,
            ["video"] = metadata.Video,
            ["language"] = metadata.Language,
            ["keywords"] = new JsonArray(metadata.Keywords.Select(k => (JsonNode?)JsonValue.Create(k)).ToArray()),
            ["textLength"] = text.Length,
        };
        context.Title = title ?? context.Item.Title;

        if (text.Length < options.MinTextLength)
        {
            return StepOutcome.Stop(
                StepStatus.NeedsExtractor, $"Thin content: {text.Length} characters of text, the minimum is {options.MinTextLength}.", result);
        }

        context.Text = text;
        if (web)
        {
            result["reading"] = await ReadingAsync(context, reading.Task, options.Timeout - clock.Elapsed, cancellationToken);
        }

        result["contentRef"] = Artifacts.Text;
        result["contentLength"] = text.Length;
        return StepOutcome.Done(result);
    }

    private async Task<JsonObject> ReadingAsync(PipelineContext context, Task<ReadingResult?> reading, TimeSpan left, CancellationToken cancellationToken)
    {
        try
        {
            var made = await reading.WaitAsync(left > TimeSpan.Zero ? left : TimeSpan.Zero, cancellationToken)
                ?? throw new InvalidOperationException("No reading version.");
            context.Set(Artifacts.Reading, JsonSerializer.Serialize(made.Version, SquirrelJson.Options));
            return made.Summary();
        }
        catch (TimeoutException)
        {
            Abandon(reading);
            context.Set(Artifacts.Reading, "");
            return new JsonObject { ["error"] = $"extract-timeout: no result in {options.Timeout.TotalSeconds:0.#} s" };
        }
        catch (Exception e) when (!cancellationToken.IsCancellationRequested)
        {
            context.Set(Artifacts.Reading, "");
            return new JsonObject { ["error"] = e.Message };
        }
    }

    private static void Abandon(Task parse)
    {
        Interlocked.Increment(ref abandoned);
        _ = parse.ContinueWith(t =>
        {
            _ = t.Exception;
            Interlocked.Decrement(ref abandoned);
        }, TaskScheduler.Default);
    }

    /// <summary>Removes control characters (also NUL, which Postgres text refuses), trims each line and keeps at most one empty line in a row.</summary>
    public static string CleanText(string? text)
    {
        var builder = new StringBuilder();
        var emptyLines = 0;
        foreach (var raw in (text ?? "").Split('\n'))
        {
            var line = new string(raw.Where(c => !char.IsControl(c) || c == '\t').ToArray()).Trim();
            if (line.Length == 0)
            {
                emptyLines++;
                continue;
            }

            if (builder.Length > 0)
            {
                builder.Append(emptyLines > 0 ? "\n\n" : "\n");
            }

            builder.Append(line);
            emptyLines = 0;
        }

        return builder.ToString();
    }

    private static string? NullIfEmpty(string? value) => string.IsNullOrWhiteSpace(value) ? null : value.Trim();
}
