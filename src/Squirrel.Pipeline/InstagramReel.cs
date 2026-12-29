using AngleSharp.Html.Parser;
using Squirrel.Core;

namespace Squirrel.Pipeline;

/// <summary>
/// Whether a fetched Instagram page is a reel (D130). Instagram also shares a reel with a <c>/p/</c> link and does not redirect it,
/// so the <c>og:url</c> of the page counts as well as the final URL.
/// </summary>
internal static class InstagramReel
{
    /// <summary>The URL that shows the page is a reel: the final URL, else <c>og:url</c>. Null for any other page.</summary>
    public static Uri? Url(FetchedPage page)
    {
        if (HasReelSegment(page.FinalUrl))
        {
            return page.FinalUrl;
        }

        var meta = new HtmlParser().ParseDocument(page.Html).QuerySelector("meta[property='og:url']")?.GetAttribute("content");
        return Uri.TryCreate(meta, UriKind.Absolute, out var url) && HasReelSegment(url) ? url : null;
    }

    /// <summary>The shortcode of a reel URL, or null when it is not 5 to 20 characters of <c>A-Za-z0-9_-</c>. Only this value goes to yt-dlp (D75).</summary>
    public static string? Shortcode(Uri url) => CodeAfter(url, "reel", "reels");

    /// <summary>As <see cref="Shortcode"/>, also for the <c>/p/</c> link of a post.</summary>
    public static string? PostCode(Uri url) => CodeAfter(url, "reel", "reels", "p");

    private static string? CodeAfter(Uri url, params string[] segments)
    {
        var parts = url.AbsolutePath.Split('/', StringSplitOptions.RemoveEmptyEntries);
        var i = Array.FindIndex(parts, segments.Contains);
        return i >= 0 && i + 1 < parts.Length && parts[i + 1].Length is >= 5 and <= 20 && parts[i + 1].All(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '_') ? parts[i + 1] : null;
    }

    private static bool HasReelSegment(Uri url) => url.AbsolutePath.Split('/').Any(p => p is "reel" or "reels");
}
