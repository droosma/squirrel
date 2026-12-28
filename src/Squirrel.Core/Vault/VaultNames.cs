using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;

namespace Squirrel.Core;

public static partial class VaultNames
{
    public const string Home = "Squirrel";
    private const string Untitled = "Untitled";
    private const int MaxChars = 110;
    private const int MaxBytes = 200;
    private const int MaxExtensionLength = 8;

    public static StringComparer Comparer => StringComparer.OrdinalIgnoreCase;

    public static string Key(string nodeType, string nodeId) => $"{nodeType}/{nodeId}";

    public static string OneLine(string text)
    {
        var result = new StringBuilder();
        var space = false;
        foreach (var rune in Runes(text))
        {
            if (Rune.IsWhiteSpace(rune))
            {
                if (!space)
                {
                    result.Append(' ');
                }

                space = true;
            }
            else if (!Rune.IsControl(rune) && !IsNoncharacter(rune))
            {
                result.Append(rune.ToString());
                space = false;
            }
        }

        return result.ToString().Normalize(NormalizationForm.FormC);
    }

    public static string Clean(string text)
    {
        var name = Vti().Replace(OneLine(text), "-vti-");
        name = ReplaceForbidden(name).TrimStart(' ', '.', '~').TrimEnd(' ', '.');
        name = ReplaceExtensionDot(Cut(name).TrimEnd(' ', '.', '-'));
        if (name.Length == 0)
        {
            return Untitled;
        }

        var dot = name.IndexOf('.');
        var head = dot < 0 ? name : name[..dot];
        return Reserved().IsMatch(head) ? head + "-" + name[head.Length..] : name;
    }

    public static bool IsLinkable(string name) => ReplaceExtensionDot(ReplaceForbidden(name)) == name;

    public static string WithoutNumber(string name) => Number().Replace(name, "");

    public static string Take(string name, ISet<string> taken)
    {
        var candidate = name;
        for (var number = 2; !taken.Add(candidate); number++)
        {
            candidate = string.Create(CultureInfo.InvariantCulture, $"{name} ({number})");
        }

        return candidate;
    }

    internal static IEnumerable<Rune> Runes(string text)
    {
        for (var i = 0; i < text.Length;)
        {
            if (Rune.TryGetRuneAt(text, i, out var rune))
            {
                yield return rune;
                i += rune.Utf16SequenceLength;
            }
            else
            {
                i++;
            }
        }
    }

    private static string ReplaceForbidden(string name)
    {
        var result = new StringBuilder(name.Length);
        for (var i = 0; i < name.Length; i++)
        {
            var c = name[i];
            var forbidden = "\"*:<>?/\\|#^[]`".Contains(c)
                || (c == '%' && ((i > 0 && name[i - 1] == '%') || (i + 1 < name.Length && name[i + 1] == '%')));
            result.Append(forbidden ? '-' : c);
        }

        return result.ToString();
    }

    private static string Cut(string name)
    {
        var chars = 0;
        var bytes = 0;
        foreach (var rune in name.EnumerateRunes())
        {
            if (chars + rune.Utf16SequenceLength > MaxChars || bytes + rune.Utf8SequenceLength > MaxBytes)
            {
                break;
            }

            chars += rune.Utf16SequenceLength;
            bytes += rune.Utf8SequenceLength;
        }

        return name[..chars];
    }

    private static string ReplaceExtensionDot(string name)
    {
        var dot = name.LastIndexOf('.');
        if (dot < 0)
        {
            return name;
        }

        var extension = name[(dot + 1)..].EnumerateRunes().ToList();
        return extension.Count is > 0 and <= MaxExtensionLength && extension.All(Rune.IsLetterOrDigit) && extension.Any(Rune.IsLetter)
            ? $"{name[..dot]}-{name[(dot + 1)..]}"
            : name;
    }

    private static bool IsNoncharacter(Rune rune) => (rune.Value & 0xFFFE) == 0xFFFE || rune.Value is >= 0xFDD0 and <= 0xFDEF;

    [GeneratedRegex("_vti_", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex Vti();

    [GeneratedRegex("^(CON|PRN|AUX|NUL|COM[0-9]|LPT[0-9])$", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex Reserved();

    [GeneratedRegex(@" \((?:[2-9]|[1-9][0-9]+)\)$")]
    private static partial Regex Number();
}
