using System.Net;
using System.Text.RegularExpressions;

namespace Squirrel.Pipeline;

/// <summary>
/// WebVTT to plain text. Cue timing, tags (<c>&lt;c&gt;</c>, <c>&lt;00:00:01.000&gt;</c>) and headers go. YouTube auto-captions use rolling cues:
/// each cue repeats the last line of the cue before. A line equal to the previous line or to a line of the previous cue is dropped.
/// shortcut: only the previous cue is compared, so a real repeat in the next cue is lost too; upgrade if a manual caption loses words.
/// </summary>
public static partial class VttParser
{
    public static string ToText(string vtt)
    {
        var lines = new List<string>();
        var previousCue = new HashSet<string>();
        foreach (var block in BlankLines().Split(vtt.Replace("\r\n", "\n").Replace('\r', '\n')))
        {
            var rows = block.Split('\n');
            var timing = Array.FindIndex(rows, r => r.Contains("-->", StringComparison.Ordinal));
            if (timing < 0)
            {
                continue;
            }

            var cue = new List<string>();
            foreach (var row in rows[(timing + 1)..])
            {
                var line = Spaces().Replace(WebUtility.HtmlDecode(Tags().Replace(row, "")), " ").Trim();
                if (line.Length > 0 && cue.LastOrDefault() != line)
                {
                    cue.Add(line);
                }
            }

            lines.AddRange(cue.Where(l => !previousCue.Contains(l)));
            if (cue.Count > 0)
            {
                previousCue = [.. cue];
            }
        }

        return string.Join(' ', lines);
    }

    [GeneratedRegex(@"\n{2,}")]
    private static partial Regex BlankLines();

    [GeneratedRegex("<[^>]*>")]
    private static partial Regex Tags();

    [GeneratedRegex(@"\s+")]
    private static partial Regex Spaces();
}
