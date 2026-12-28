using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace Squirrel.Core;

/// <summary>Tag normalization (docs/capture-contract.md, "Tags"). The server is the authority: it stores only the output of these functions.</summary>
public static partial class TagRules
{
    public const int MaxTags = 10;
    public const int MaxTagLength = 40;
    public const int MaxElements = 50;

    /// <summary>Normalizes one tag. Returns "" when the tag is dropped.</summary>
    public static string Normalize(string tag)
    {
        // 1. Lowercase (simple case mapping). 2. NFC.
        var text = tag.ToLowerInvariant().Normalize(NormalizationForm.FormC);

        // 3. Every code point that is not allowed becomes a space.
        text = string.Concat(text.EnumerateRunes().Select(rune => IsAllowed(rune) ? rune.ToString() : " "));

        // 4. Trim spaces, remove leading #, trim spaces. 5. Runs of spaces and - become one -, then trim -.
        text = text.Trim(' ').TrimStart('#').Trim(' ');
        text = SpacesAndHyphens().Replace(text, "-").Trim('-');

        // 6. At most 40 code points, then trim - at the end.
        var runes = text.EnumerateRunes().ToList();
        if (runes.Count > MaxTagLength)
        {
            text = string.Concat(runes.Take(MaxTagLength).Select(r => r.ToString())).TrimEnd('-');
        }

        return text;
    }

    /// <summary>
    /// The key of two names that are one: hyphens and a final plural <c>s</c> do not count.
    /// shortcut: plural is only a final "s" (no "ies"), upgrade when real near-duplicates show up.
    /// </summary>
    public static string VariantKey(string name)
    {
        var key = name.Replace("-", "");
        return key.Length > 3 && key.EndsWith('s') ? key[..^1] : key;
    }

    /// <summary>Normalizes a tag list: drops empty results and duplicates (first one wins), then keeps the first 10.</summary>
    public static IReadOnlyList<string> NormalizeList(IEnumerable<string> tags) =>
        tags.Select(Normalize).Where(t => t.Length > 0).Distinct(StringComparer.Ordinal).Take(MaxTags).ToList();

    /// <summary>
    /// Reads a JSON tags array and normalizes it. Null when the value is malformed (invalid-tags):
    /// not an array, an element that is not a string, or more than 50 elements.
    /// </summary>
    public static IReadOnlyList<string>? FromJson(JsonElement value)
    {
        if (value.ValueKind != JsonValueKind.Array || value.GetArrayLength() > MaxElements)
        {
            return null;
        }

        var raw = new List<string>();
        foreach (var element in value.EnumerateArray())
        {
            if (element.ValueKind != JsonValueKind.String)
            {
                return null;
            }

            if (!TryGetString(element, out var text))
            {
                return null;
            }

            raw.Add(text!);
        }

        return NormalizeList(raw);
    }

    /// <summary>The string of a JSON string or null element. False for a lone surrogate escape, which <c>GetString</c> rejects (CQ-12-12).</summary>
    public static bool TryGetString(JsonElement element, out string? text)
    {
        try
        {
            text = element.GetString();
            return true;
        }
        catch (InvalidOperationException)
        {
            text = null;
            return false;
        }
    }

    public static ErrorResponse InvalidTags() =>
        new("invalid-tags", $"tags must be an array of at most {MaxElements} strings.");

    private static bool IsAllowed(Rune rune) =>
        rune.Value is '-' or '.' or '+' or '#'
        || Rune.GetUnicodeCategory(rune) is UnicodeCategory.UppercaseLetter or UnicodeCategory.LowercaseLetter or UnicodeCategory.TitlecaseLetter
            or UnicodeCategory.ModifierLetter or UnicodeCategory.OtherLetter or UnicodeCategory.NonSpacingMark or UnicodeCategory.SpacingCombiningMark
            or UnicodeCategory.DecimalDigitNumber;

    [GeneratedRegex("[ -]+", RegexOptions.CultureInvariant)]
    private static partial Regex SpacesAndHyphens();
}
