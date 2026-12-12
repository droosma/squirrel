using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using AngleSharp.Html.Parser;
using Squirrel.Core;

namespace Squirrel.Pipeline;

/// <summary>Follow settings (configuration section Follow).</summary>
public sealed class FollowOptions
{
    /// <summary>The most links one item follows.</summary>
    public int MaxLinks { get; set; } = 3;

    /// <summary>An excerpt is cut to this many characters.</summary>
    public int MaxChars { get; set; } = 4000;
}

/// <summary>One followed link. <see cref="Error"/> is null on success.</summary>
public sealed record FollowedLink(string Url, string? FinalUrl, string? Title, string? Excerpt, string? Error);

/// <summary>
/// Follow v1 (D90): fetches the http(s) links of the item text with the <see cref="GenericHttpFetch"/> path (so through SafeConnect), one hop only.
/// It makes no Claude call. A blocked address or a failed fetch is recorded for that link. The step never fails the item.
/// </summary>
public sealed partial class LinkFollow(GenericHttpFetch fetch, FollowOptions options) : IHandler
{
    private const int MaxDepth = 256;

    public string Step => PipelineSteps.Follow;

    public string Name => "LinkFollow";

    public string Version => "1";

    public string Configuration => $"maxLinks={options.MaxLinks}\nmaxChars={options.MaxChars}";

    public IReadOnlyList<string> Inputs => [Artifacts.Text];

    public IReadOnlyList<string> Outputs => [Artifacts.Followed];

    public bool CanHandle(CaptureItem item) => true;

    public async Task<StepOutcome> RunAsync(PipelineContext context, CancellationToken cancellationToken)
    {
        var text = context.Text ?? throw new InvalidOperationException("The follow step needs extracted text.");
        var itemUrl = Uri.TryCreate(context.Item.Url, UriKind.Absolute, out var own) ? own : new Uri("about:blank");
        var followed = new List<FollowedLink>();
        foreach (var url in FindLinks(text, itemUrl, options.MaxLinks))
        {
            followed.Add(await FollowAsync(url, cancellationToken));
        }

        context.Set(Artifacts.Followed, JsonSerializer.Serialize(followed, SquirrelJson.Options));
        return StepOutcome.Done(new JsonObject { ["followed"] = followed.Count(f => f.Error is null), ["failed"] = followed.Count(f => f.Error is not null) });
    }

    /// <summary>The first <paramref name="max"/> distinct http(s) URLs of the text, without the item's own URL and without instagram.com hosts.</summary>
    internal static IReadOnlyList<Uri> FindLinks(string text, Uri itemUrl, int max) =>
        UrlPattern().Matches(text)
            .Select(m => m.Value.TrimEnd('.', ',', ';', ':', '!', '?', ')', ']', '}', '\'', '"'))
            .Select(v => Uri.TryCreate(v, UriKind.Absolute, out var u) ? u : null)
            .OfType<Uri>()
            .Where(u => u.Scheme is "http" or "https" && !IsInstagram(u) && u != itemUrl)
            .DistinctBy(u => u.AbsoluteUri)
            .Take(max)
            .ToList();

    private async Task<FollowedLink> FollowAsync(Uri url, CancellationToken cancellationToken)
    {
        try
        {
            var (outcome, page) = await fetch.FetchPageAsync(url, cancellationToken);
            if (page is null)
            {
                return new FollowedLink(url.AbsoluteUri, null, null, null, outcome.Error);
            }

            if (ReadabilityExtract.Depth(page.Html) > MaxDepth)
            {
                return new FollowedLink(url.AbsoluteUri, page.FinalUrl.AbsoluteUri, null, null, "extract-too-deep");
            }

            var document = new HtmlParser().ParseDocument(page.Html);
            foreach (var skip in document.QuerySelectorAll("script,style,noscript,template").ToList())
            {
                skip.Remove();
            }

            var excerpt = ReadabilityExtract.CleanText(document.Body?.TextContent);
            if (excerpt.Length > options.MaxChars)
            {
                excerpt = excerpt[..options.MaxChars];
            }

            return new FollowedLink(url.AbsoluteUri, page.FinalUrl.AbsoluteUri, string.IsNullOrWhiteSpace(document.Title) ? null : document.Title.Trim(), excerpt, null);
        }
        catch (Exception ex) when (!cancellationToken.IsCancellationRequested)
        {
            return new FollowedLink(url.AbsoluteUri, null, null, null, ex.Message);
        }
    }

    private static bool IsInstagram(Uri url) => url.Host == "instagram.com" || url.Host.EndsWith(".instagram.com", StringComparison.OrdinalIgnoreCase);

    [GeneratedRegex(@"https?://[^\s<>""]+", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex UrlPattern();
}
