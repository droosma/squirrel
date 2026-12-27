using System.Globalization;
using System.Text.RegularExpressions;
using Squirrel.Core;

namespace Squirrel.Pipeline;

/// <summary>The citation check of asks and research (docs/pipeline-contract.md "Asks", "Citation check").</summary>
public static partial class CitedText
{
    /// <summary>
    /// Checks a model text with markers [n], where n is the position (from 1) of an id in <paramref name="cited"/>. Markers that point to
    /// no allowed id go; the others are numbered from 1 in the order of their first marker, and the citations are that list. The text is
    /// cut to <paramref name="maxLength"/> characters, never inside a marker. A text with no valid marker gets a marker for each allowed
    /// id of <paramref name="cited"/> at its end, and is cut before these markers.
    /// </summary>
    public static (string Text, IReadOnlyList<string> Citations) Check(string text, IReadOnlyList<string> cited, ISet<string> allowed, int maxLength)
    {
        string? IdOf(Match marker) =>
            int.TryParse(marker.Groups[1].ValueSpan, NumberStyles.None, CultureInfo.InvariantCulture, out var n) && n >= 1 && n <= cited.Count
                && allowed.Contains(cited[n - 1])
                ? cited[n - 1]
                : null;

        text = SummaryPrompt.WithoutControlCharacters(text);
        // Repeated: removing a marker can join the text around it into a new one, as in "[[9]1]".
        while (Marker().Matches(text).Any(m => IdOf(m) is null))
        {
            text = Marker().Replace(text, m => IdOf(m) is null ? "" : m.Value);
        }

        var citations = new List<string>();
        text = Marker().Replace(text, m =>
        {
            var id = IdOf(m)!;
            if (!citations.Contains(id))
            {
                citations.Add(id);
            }

            return $"[{citations.IndexOf(id) + 1}]";
        }).Trim();

        if (citations.Count == 0 && text.Length > 0)
        {
            (text, citations) = WithAllMarkers(text, cited.Where(allowed.Contains).Distinct().ToList(), maxLength);
        }

        if (text.Length > maxLength)
        {
            var split = Marker().Matches(text).FirstOrDefault(m => m.Index < maxLength && m.Index + m.Length > maxLength);
            text = CaptureValidator.Truncate(text, split?.Index ?? maxLength)!.TrimEnd();
        }

        // The numbers follow the first markers, so the ids that lost every marker to the cut are the last ones.
        var kept = Marker().Matches(text).Select(m => int.Parse(m.Groups[1].ValueSpan, CultureInfo.InvariantCulture)).DefaultIfEmpty(0).Max();
        return (text, citations.Take(kept).ToList());
    }

    /// <summary>Puts a marker for each id before the full stop, question mark or other sign that ends the text.</summary>
    private static (string Text, List<string> Citations) WithAllMarkers(string text, List<string> ids, int maxLength)
    {
        var markers = "";
        var citations = new List<string>();
        foreach (var id in ids)
        {
            var more = $"{markers}[{citations.Count + 1}]";
            if (more.Length + 1 >= maxLength)
            {
                break;
            }

            markers = more;
            citations.Add(id);
        }

        if (citations.Count == 0)
        {
            return (text, citations);
        }

        var end = SentenceSign().Match(text).Value;
        var body = text[..^end.Length];
        if (text.Length + markers.Length + 1 > maxLength)
        {
            (body, end) = (CaptureValidator.Truncate(body, maxLength - markers.Length - 1)!, "");
        }

        return ($"{body.TrimEnd()} {markers}{end}".TrimStart(), citations);
    }

    [GeneratedRegex(@"[.!?…]+\z")]
    private static partial Regex SentenceSign();

    [GeneratedRegex(@"\[([0-9]+)\]")]
    private static partial Regex Marker();
}
