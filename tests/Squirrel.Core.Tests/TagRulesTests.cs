using System.Text.Json;
using Squirrel.Core;

namespace Squirrel.Tests;

public class TagRulesTests
{
    [Theory]
    // The contract's examples.
    [InlineData("  #Machine Learning ", "machine-learning")]
    [InlineData("AI/ML", "ai-ml")]
    [InlineData("rock_n_roll", "rock-n-roll")]
    [InlineData("C++", "c++")]
    [InlineData(".NET", ".net")]
    [InlineData("c#", "c#")]
    [InlineData("Café", "café")]
    [InlineData("日本語", "日本語")]
    [InlineData("###", "")]
    [InlineData("🔥", "")]
    [InlineData("   ", "")]
    [InlineData("", "")]
    // Separators: whitespace and punctuation become one -, also mixed with -.
    [InlineData("a,b;c:d'e\"f(g)h!i?j", "a-b-c-d-e-f-g-h-i-j")]
    [InlineData("a\tb\nc d e", "a-b-c-d-e")]
    [InlineData("a - _ / b", "a-b")]
    [InlineData("a--b", "a-b")]
    [InlineData("--a--", "a")]
    [InlineData("- a -", "a")]
    [InlineData("_a_", "a")]
    [InlineData("a🔥b", "a-b")]
    [InlineData("🔥 rust 🔥", "rust")]
    // # is removed only at the start, after the first trim, then trimmed again.
    [InlineData("## rust", "rust")]
    [InlineData("#c#", "c#")]
    [InlineData("rust#", "rust#")]
    [InlineData("# #foo", "#foo")]
    [InlineData("_#foo", "foo")]
    [InlineData("-#foo", "#foo")]
    // . + # stay, also at the end.
    [InlineData("node.js", "node.js")]
    [InlineData("a+b", "a+b")]
    [InlineData("v1.2.3", "v1.2.3")]
    [InlineData("...", "...")]
    // Digits: decimal digits stay, other numbers (Nl, No) do not.
    [InlineData("2026", "2026")]
    [InlineData("٣", "٣")]
    [InlineData("½x²", "x")]
    [InlineData("Ⅻ", "")]
    // Lowercase is .NET simple case mapping.
    [InlineData("ÄÖÜ", "äöü")]
    [InlineData("ΣΊΣΥΦΟΣ", "σίσυφοσ")]
    [InlineData("Straße", "straße")]
    // Other scripts and modifier letters.
    [InlineData("Привет Мир", "привет-мир")]
    [InlineData("한국어", "한국어")]
    [InlineData("ーカタカナ", "ーカタカナ")]
    public void Normalizes_one_tag(string input, string expected)
    {
        Assert.Equal(expected, TagRules.Normalize(input));
    }

    [Fact]
    public void Converts_to_nfc()
    {
        var decomposed = "Café"; // e + combining acute accent
        Assert.Equal("café", TagRules.Normalize(decomposed));
        Assert.Equal(TagRules.Normalize("Café"), TagRules.Normalize(decomposed));
    }

    [Fact]
    public void Keeps_combining_marks_that_have_no_composed_form()
    {
        Assert.Equal("q̇", TagRules.Normalize("Q̇")); // Mn
        Assert.Equal("क्षि", TagRules.Normalize("क्षि")); // Mn and Mc in Devanagari
    }

    [Fact]
    public void Cuts_at_40_code_points()
    {
        Assert.Equal(new string('a', 40), TagRules.Normalize(new string('a', 40)));
        Assert.Equal(new string('a', 40), TagRules.Normalize(new string('a', 41)));
    }

    [Fact]
    public void Counts_code_points_not_utf16_units()
    {
        var supplementary = "𝒶"; // U+1D4B6, a letter (Ll) outside the BMP: two UTF-16 units
        var forty = string.Concat(Enumerable.Repeat(supplementary, 40));

        Assert.Equal(forty, TagRules.Normalize(forty + supplementary));
        Assert.Equal(80, TagRules.Normalize(forty + "abc").Length);
    }

    [Fact]
    public void Removes_a_hyphen_at_the_end_after_the_cut()
    {
        var input = new string('a', 39) + " bcd";

        Assert.Equal(new string('a', 39), TagRules.Normalize(input));
    }

    [Fact]
    public void Cuts_after_separators_are_collapsed()
    {
        var input = "a" + new string(' ', 50) + new string('b', 38);

        Assert.Equal("a-" + new string('b', 38), TagRules.Normalize(input));
    }

    [Fact]
    public void List_drops_empty_results_and_duplicates_and_keeps_the_first_of_each()
    {
        Assert.Equal(["rust", "c#", "go"], TagRules.NormalizeList(["Rust", "###", "#Rust", "c#", "RUST", "go", " ", "c#"]));
    }

    [Fact]
    public void List_dedupes_after_nfc()
    {
        Assert.Equal(["café"], TagRules.NormalizeList(["Café", "Café"]));
    }

    [Fact]
    public void List_keeps_the_first_10_after_dedupe()
    {
        var input = new[] { "a", "a", "###" }.Concat(Enumerable.Range(1, 12).Select(i => "t" + i));

        Assert.Equal(["a", "t1", "t2", "t3", "t4", "t5", "t6", "t7", "t8", "t9"], TagRules.NormalizeList(input));
    }

    [Fact]
    public void Empty_list_stays_empty()
    {
        Assert.Empty(TagRules.NormalizeList([]));
    }

    [Theory]
    [InlineData("[]", new string[0])]
    [InlineData("""["A", "a", "B"]""", new[] { "a", "b" })]
    [InlineData("""["🔥", "  "]""", new string[0])]
    public void From_json_normalizes_an_array_of_strings(string json, string[] expected)
    {
        Assert.Equal(expected, TagRules.FromJson(JsonDocument.Parse(json).RootElement));
    }

    [Theory]
    [InlineData("null")]
    [InlineData("\"a\"")]
    [InlineData("{}")]
    [InlineData("1")]
    [InlineData("""["a", 1]""")]
    [InlineData("""["a", null]""")]
    [InlineData("""["a", true]""")]
    [InlineData("""[{}]""")]
    public void From_json_rejects_a_malformed_value(string json)
    {
        Assert.Null(TagRules.FromJson(JsonDocument.Parse(json).RootElement));
    }

    [Fact]
    public void From_json_accepts_50_elements_and_rejects_51()
    {
        static JsonElement Array(int count) => JsonDocument.Parse(JsonSerializer.Serialize(Enumerable.Range(0, count).Select(i => "###"))).RootElement;

        Assert.Empty(TagRules.FromJson(Array(50))!);
        Assert.Null(TagRules.FromJson(Array(51)));
    }
}
