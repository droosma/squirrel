using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using AngleSharp.Html.Parser;
using Squirrel.Core;

namespace Squirrel.Pipeline;

/// <summary>
/// Extract for Instagram items (D58): the post caption is the text. Reads only the stored fetch page, no new request.
/// No caption, no account (a login wall) or a short caption: needs-extractor.
/// </summary>
public sealed partial class InstagramCaptionExtract(ExtractOptions options) : IHandler
{
    private const int MaxTitleSentence = 80;

    public string Step => PipelineSteps.Extract;

    public string Name => "InstagramCaption";

    public string Version => "2";

    public string Configuration => $"minCaptionLength={options.InstagramMinCaptionLength};{PageMetadata.Version}";

    public IReadOnlyList<string> Inputs => [Artifacts.Html, Artifacts.Page];

    public IReadOnlyList<string> Outputs => [Artifacts.Text, Artifacts.Title];

    public bool CanHandle(CaptureItem item) => item.SourceType == SourceTypes.Instagram;

    public Task<StepOutcome> RunAsync(PipelineContext context, CancellationToken cancellationToken)
    {
        var page = context.Page ?? throw new InvalidOperationException("The extract step needs a fetched page.");
        var (account, caption) = Read(page);
        var kind = InstagramReel.Url(page) is null ? "post" : "reel";
        var result = new JsonObject { ["author"] = account, ["type"] = kind, ["textLength"] = caption.Length };

        if (account is null || caption.Length < options.InstagramMinCaptionLength)
        {
            if (account is not null)
            {
                result["caption"] = caption; // for the reel transcript: a thin caption can still get one (D95)
            }

            return Task.FromResult(StepOutcome.Stop(StepStatus.NeedsExtractor,
                account is null
                    ? "No Instagram caption found (login page or no post data)."
                    : $"Thin caption: {caption.Length} characters, the minimum is {options.InstagramMinCaptionLength}.", result));
        }

        var sentence = FirstSentence().Match(caption).Value.Trim();
        var title = $"{account}: {(CaptureValidator.Truncate(sentence, MaxTitleSentence))}";
        var text = $"Instagram {kind} by {account}\n\n{caption}";
        context.Title = title;
        context.Text = text;
        result["title"] = title;
        result["textLength"] = text.Length;
        result["contentRef"] = Artifacts.Text;
        result["contentLength"] = text.Length;
        return Task.FromResult(StepOutcome.Done(result));
    }

    internal (string? Account, string Caption) Read(FetchedPage page)
    {
        var (account, caption) = Parse(PageMetadata.Read(new HtmlParser().ParseDocument(page.Html), page.FinalUrl));
        return (account, ReadabilityExtract.CleanText(caption));
    }

    /// <summary>The account and caption: og:title, else og:description, else the plain description (JSON-LD) with the JSON-LD author.</summary>
    private static (string? Account, string? Caption) Parse(PageMetadata metadata)
    {
        foreach (var (pattern, source) in new[] { (TitlePrefix(), metadata.Title), (DescriptionPrefix(), metadata.Description) })
        {
            var match = source is null ? Match.Empty : pattern.Match(source);
            if (match.Success)
            {
                return (match.Groups["account"].Value.Trim(), Unquote(match.Groups["caption"].Value));
            }
        }

        return (metadata.Author, Unquote(metadata.Description));
    }

    private static string? Unquote(string? caption)
    {
        var text = (caption ?? "").Trim();
        if (text.Length > 1 && text[^1] == '.' && text[^2] is '"' or '”')
        {
            text = text[..^1];
        }

        var quoted = text.Length > 1 && (text[0] is '"' or '“') && (text[^1] is '"' or '”');
        return quoted ? text[1..^1] : text;
    }

    [GeneratedRegex(@"^(?<account>.+?) on Instagram: (?<caption>.*)$", RegexOptions.Singleline)]
    private static partial Regex TitlePrefix();

    [GeneratedRegex(@"^[^-]*? - (?<account>\S+) on [^:""“]*: (?<caption>.*)$", RegexOptions.Singleline)]
    private static partial Regex DescriptionPrefix();

    [GeneratedRegex(@"^.*?(?:[.!?](?=\s)|\n|$)", RegexOptions.Singleline)]
    private static partial Regex FirstSentence();
}
