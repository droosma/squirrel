using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;

namespace Squirrel.Core;

internal static partial class VaultText
{
    public static string Block(string? text)
    {
        var lines = new List<string>();
        foreach (var line in Normalize(text).Split('\n').Select(l => l.TrimEnd()))
        {
            if (line.Length > 0 || (lines.Count > 0 && lines[^1].Length > 0))
            {
                lines.Add(line);
            }
        }

        return string.Join('\n', lines.Select(Escape)).TrimEnd('\n');
    }

    public static string Plain(string? text) => Normalize(text).Replace('\n', ' ').Trim();

    public static string Line(string? text) => Escape(Plain(text));

    public static string Escape(string line)
    {
        if (line.Trim(' ').Length > 0 && line.All(c => "-=*_ ".Contains(c)))
        {
            return "\\" + line;
        }

        var result = new StringBuilder();
        var urlPercents = new List<int>();
        var done = 0;
        foreach (Match url in Url().Matches(line))
        {
            AppendText(result, line, done, url.Index);
            foreach (var c in url.Value)
            {
                if (c == '%')
                {
                    urlPercents.Add(result.Length);
                }

                if ("[]`$\\".Contains(c))
                {
                    result.Append(CultureInfo.InvariantCulture, $"%{(int)c:X2}");
                }
                else
                {
                    result.Append(c);
                }
            }

            done = url.Index + url.Length;
        }

        AppendText(result, line, done, line.Length);
        var escaped = result.ToString();
        foreach (var at in Enumerable.Reverse(urlPercents))
        {
            if ((at > 0 && escaped[at - 1] == '%') || (at + 1 < escaped.Length && escaped[at + 1] == '%'))
            {
                result.Insert(at + 1, "25");
            }
        }

        return result.ToString();
    }

    public static string Quoted(string value)
    {
        var result = new StringBuilder("\"");
        foreach (var rune in VaultNames.Runes(value))
        {
            if (rune.Value is '\\' or '"')
            {
                result.Append('\\').Append((char)rune.Value);
            }
            else if (Rune.IsControl(rune) || rune.Value is 0x2028 or 0x2029 or 0xFEFF or 0xFFFE or 0xFFFF)
            {
                result.Append(CultureInfo.InvariantCulture, $"\\u{rune.Value:X4}");
            }
            else
            {
                result.Append(rune.ToString());
            }
        }

        return result.Append('"').ToString();
    }

    public static string List(IEnumerable<string> values) => "[" + string.Join(", ", values) + "]";

    public static IReadOnlyList<string> Tags(IEnumerable<string> tags) =>
        [.. tags.Select(Tag).Where(t => t.Length > 0).Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal)
            .Select(t => char.IsAsciiDigit(t[0]) || t.ToLowerInvariant() is "true" or "false" or "null" ? Quoted(t) : t)];

    private static string Tag(string tag)
    {
        var result = new StringBuilder();
        var gap = false;
        foreach (var rune in string.Concat(VaultNames.Runes(tag)).Normalize(NormalizationForm.FormC).EnumerateRunes())
        {
            var category = Rune.GetUnicodeCategory(rune);
            var mark = category is UnicodeCategory.NonSpacingMark or UnicodeCategory.SpacingCombiningMark or UnicodeCategory.EnclosingMark;
            if (Rune.IsLetter(rune) || Rune.IsNumber(rune) || rune.Value is '_' or '/' || (mark && result.Length > 0 && !gap))
            {
                if (gap && result.Length > 0)
                {
                    result.Append('-');
                }

                result.Append(rune.ToString());
                gap = false;
            }
            else
            {
                gap = true;
            }
        }

        var text = result.ToString();
        return text.Length > 0 && text.EnumerateRunes().All(Rune.IsNumber) ? "_" + text : text;
    }

    private static string Normalize(string? text)
    {
        var lines = (text ?? "").Replace("\r\n", "\n").Replace('\r', '\n').Replace('\t', ' ');
        var result = new StringBuilder(lines.Length);
        foreach (var rune in VaultNames.Runes(lines))
        {
            if (rune.Value == '\n' || !Rune.IsControl(rune))
            {
                result.Append(rune.ToString());
            }
        }

        return result.ToString();
    }

    private static void AppendText(StringBuilder result, string line, int from, int to)
    {
        for (var i = from; i < to; i++)
        {
            var c = line[i];
            if ("\\`[]#<$~".Contains(c) || (c == '%' && ((i > 0 && line[i - 1] == '%') || (i + 1 < line.Length && line[i + 1] == '%'))))
            {
                result.Append('\\');
            }

            result.Append(c);
        }
    }

    [GeneratedRegex(@"https?://[^\s<>]*", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex Url();
}
