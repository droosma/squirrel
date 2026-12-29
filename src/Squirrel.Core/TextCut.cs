using System.Globalization;

namespace Squirrel.Core;

public static class TextCut
{
    public static string AtWord(string text, int maxChars, int maxBytes = int.MaxValue)
    {
        var length = Fit(text, maxChars, maxBytes);
        if (length == text.Length)
        {
            return text;
        }

        var space = length;
        while (space >= 0 && !char.IsWhiteSpace(text[space]))
        {
            space--;
        }

        if (space >= 0)
        {
            var rest = text[(space + 1)..].TrimStart();
            var fits = Fits(TrimEnd(NextWord(rest)), maxChars, maxBytes);
            var before = space == length || fits ? TrimEnd(text[..space]) : string.Empty;
            if (before.Length > 0)
            {
                return before;
            }

            if (fits)
            {
                return AtWord(rest, maxChars, maxBytes);
            }
        }

        return TrimEnd(text[..length]);
    }

    private static string NextWord(string text)
    {
        var end = 0;
        while (end < text.Length && !char.IsWhiteSpace(text[end]))
        {
            end++;
        }

        return text[..end];
    }

    private static bool Fits(string word, int maxChars, int maxBytes) => Fit(word, maxChars, maxBytes) == word.Length;

    public static string TrimEnd(string text)
    {
        var length = text.Length;
        while (length > 0 && IsLoose(text[length - 1]))
        {
            length--;
        }

        return text[..length];
    }

    private static bool IsLoose(char c) =>
        char.IsWhiteSpace(c) || c is '.' or ',' or '-' || char.GetUnicodeCategory(c) == UnicodeCategory.OpenPunctuation;

    private static int Fit(string text, int maxChars, int maxBytes)
    {
        var chars = 0;
        var bytes = 0;
        foreach (var rune in text.EnumerateRunes())
        {
            if (chars + rune.Utf16SequenceLength > maxChars || bytes + rune.Utf8SequenceLength > maxBytes)
            {
                break;
            }

            chars += rune.Utf16SequenceLength;
            bytes += rune.Utf8SequenceLength;
        }

        return chars;
    }
}
