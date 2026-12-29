using System.Globalization;

namespace Squirrel.Core;

public static class TextCut
{
    private const int ShortestWordCut = 60;

    public static string AtWord(string text, int maxChars, int maxBytes = int.MaxValue)
    {
        var length = Fit(text, maxChars, maxBytes);
        if (length == text.Length)
        {
            return text;
        }

        var space = length;
        while (space >= ShortestWordCut && !char.IsWhiteSpace(text[space]))
        {
            space--;
        }

        return TrimEnd(text[..(space >= ShortestWordCut ? space : length)]);
    }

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
