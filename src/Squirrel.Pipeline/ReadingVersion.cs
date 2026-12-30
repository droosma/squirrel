using System.Text;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;
using AngleSharp.Dom;
using AngleSharp.Html.Parser;
using SmartReader;
using Squirrel.Core;

namespace Squirrel.Pipeline;

/// <summary>One block of a reading version.</summary>
public sealed record ReadingBlock(string Kind, string Text, [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] int? Level = null);

/// <summary>The artifact <c>reading</c> (docs/pipeline-contract.md "Reading version").</summary>
public sealed record Reading(int Version, string? Title, string? Language, int Words, IReadOnlyList<ReadingBlock> Blocks)
{
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public bool Rough { get; init; }
}

/// <summary>A reading version and how often each rule applied.</summary>
public sealed record ReadingResult(Reading Version, IReadOnlyDictionary<string, int> Rules)
{
    public JsonObject Summary() => new()
    {
        ["words"] = Version.Words,
        ["blocks"] = Version.Blocks.Count,
        ["rough"] = Version.Rough,
        ["rules"] = new JsonObject(Rules.Select(r => KeyValuePair.Create(r.Key, (JsonNode?)JsonValue.Create(r.Value)))),
    };
}

/// <summary>Makes the reading version of an article from the HTML that Readability leaves.</summary>
public static partial class ReadingVersion
{
    public const int Format = 1;

    public const string Controls = "controls";
    public const string CodeLabels = "codeLabels";
    public const string Promotions = "promotions";
    public const string HeaderAndRepeats = "headerAndRepeats";
    public const string SetApart = "setApart";
    public const string FootnoteMarks = "footnoteMarks";

    private const string Label = "data-squirrel-label";
    private const int ShortWords = 4;
    private const int PromotionWords = 40;

    private const string ControlSelector =
        "button,form,nav,aside,svg,script,style,noscript,template,input,select,textarea,[hidden],[aria-hidden=true]," +
        "[role=button],[role=form],[role=search],[role=navigation],[role=complementary],[role=img]";

    private static readonly HashSet<string> Inline = new(StringComparer.Ordinal)
    {
        "a", "abbr", "acronym", "b", "bdi", "bdo", "cite", "code", "data", "del", "dfn", "em", "font", "i", "img", "ins", "kbd", "label", "mark",
        "q", "s", "samp", "small", "span", "strong", "sub", "sup", "time", "u", "var", "wbr",
    };

    [GeneratedRegex(@"\[\d{1,3}\]")]
    private static partial Regex Footnote();

    [GeneratedRegex(@"\b(copy|copied|kopieer|kopiëren|gekopieerd)\b", RegexOptions.IgnoreCase)]
    private static partial Regex CopyWord();

    [GeneratedRegex(@"\b(subscribe (to|now|for)|sign up (for|to|now)|our newsletter|share (this|on)|sign in (to|with)|log ?in (to|with)|follow (us|me)|accept (all )?cookies|we use cookies|read next|read more|related (articles|posts|stories)|you (may|might) also like|more from|abonneer|meld je aan|onze nieuwsbrief|deel (dit|op)|inloggen om|log in om|volg (ons|mij)|cookies accepteren|wij gebruiken cookies|lees (ook|meer|verder)|gerelateerde (artikelen|berichten))\b", RegexOptions.IgnoreCase)]
    private static partial Regex PromotionPhrase();

    [GeneratedRegex(@"^(subscribe|share|sign in|sign up|log in|follow|abonneren|delen|inloggen|volgen)[!.]?$", RegexOptions.IgnoreCase)]
    private static partial Regex PromotionLine();

    [GeneratedRegex(@"^(by|door|written by|geschreven door)\s|\b\d+\s*(-\s*)?(min|mins|minute|minutes|minuten)\b|\b\d{1,2}\s+(jan|feb|mar|maa|mrt|apr|may|mei|jun|jul|aug|sep|oct|okt|nov|dec)\p{L}*\.?,?\s+\d{4}\b|\b(jan|feb|mar|apr|may|jun|jul|aug|sep|oct|nov|dec)\p{L}*\.?\s+\d{1,2},?\s+\d{4}\b|\b\d{4}-\d{2}-\d{2}\b|\b\d{1,2}[-/.]\d{1,2}[-/.]\d{4}\b", RegexOptions.IgnoreCase)]
    private static partial Regex Byline();

    [GeneratedRegex(@"\s+")]
    private static partial Regex Spaces();

    public static ReadingResult Make(FetchedPage page, Article article, string? title, string? language, string text)
    {
        var html = article.Content ?? "";
        var document = new HtmlParser().ParseDocument(page.Html);
        if (Mark(document) > 0)
        {
            // A second parse, so the marks never change `text`.
            html = new Reader(page.FinalUrl.AbsoluteUri, document) { ContinueIfNotReadable = true }.GetArticle().Content ?? "";
        }

        return Build(html, title, article.Author, language, text);
    }

    /// <summary>Marks the labels of code blocks and copy buttons in the whole page, before Readability drops the buttons. The number of marks.</summary>
    public static int Mark(IDocument document)
    {
        var marks = 0;
        foreach (var control in document.QuerySelectorAll("button,[role=button],[class*=copy],[class*=Copy]").Where(IsCopyControl).ToList())
        {
            var box = control.ParentElement;
            for (var up = 0; up < 2 && box is not null && string.IsNullOrWhiteSpace(Outside(box)); up++)
            {
                box = box.ParentElement;
            }

            if (box is null || box.ChildElementCount > 8 || Words(Outside(box)) > 3 * ShortWords)
            {
                continue;
            }

            foreach (var text in box.Descendants<IText>().ToList())
            {
                if (text.ParentElement is { } parent && !InsideCodeOrControl(parent, box) && IsLabel(text.Data))
                {
                    marks += SetMark(document, text);
                }
            }

            if (control.LocalName != "button" && IsLabel(control.TextContent))
            {
                marks += control.Descendants<IText>().ToList().Sum(text => SetMark(document, text));
            }
        }

        foreach (var pre in document.QuerySelectorAll("pre"))
        {
            INode node = pre;
            for (var up = 0; up < 3 && node.ParentElement is { } parent && PreviousContent(node) is null; up++)
            {
                node = parent;
            }

            if (PreviousContent(node) is IElement head && !IsHeadingOrList(head) && head.QuerySelector("pre,h1,h2,h3,h4,h5,h6,li") is null && IsLabel(head.TextContent))
            {
                marks += head.Descendants<IText>().ToList().Sum(text => SetMark(document, text));
            }
        }

        return marks;
    }

    /// <summary>The blocks of the content of Readability, after the rules.</summary>
    public static ReadingResult Build(string content, string? title, string? author, string? language, string text)
    {
        var rules = new[] { Controls, CodeLabels, Promotions, HeaderAndRepeats, SetApart, FootnoteMarks }.ToDictionary(r => r, _ => 0, StringComparer.Ordinal);
        var body = new HtmlParser().ParseDocument(content).Body!;

        foreach (var element in body.QuerySelectorAll(ControlSelector).Concat(body.QuerySelectorAll("[style]").Where(IsStyledAway)).Distinct().ToList())
        {
            if (element.ParentElement is not null)
            {
                element.Remove();
                rules[Controls]++;
            }
        }

        foreach (var element in body.QuerySelectorAll($"[{Label}]").ToList())
        {
            element.Remove();
            rules[CodeLabels]++;
        }

        foreach (var mark in body.QuerySelectorAll("sup").Where(IsFootnote).ToList())
        {
            mark.Remove();
            rules[FootnoteMarks]++;
        }

        var counts = new Dictionary<INode, (int All, int Linked)>();
        Count(body, false, counts);
        var walker = new Walker(counts, rules);
        walker.Children(body, "paragraph");
        walker.Flush("paragraph");

        var blocks = WithoutRepeats(WithoutHeader(walker.Blocks, title, author, rules), rules);
        rules[SetApart] = blocks.Count(b => b.Kind is "code" or "table" or "caption");

        var rough = blocks.Sum(b => Words(b.Text)) * 2 < Words(text);
        if (rough)
        {
            blocks = text.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
                .Select(line => new ReadingBlock("paragraph", line)).ToList();
        }

        var words = blocks.Where(b => b.Kind is "heading" or "paragraph" or "item" or "quote").Sum(b => Words(b.Text));
        return new ReadingResult(new Reading(Format, title, language, words, blocks) { Rough = rough }, rules);
    }

    private static List<ReadingBlock> WithoutHeader(List<ReadingBlock> blocks, string? title, string? author, Dictionary<string, int> rules)
    {
        var result = new List<ReadingBlock>(blocks);
        var name = Normal(title);
        var by = Normal(author);
        for (int index = 0, seen = 0; index < result.Count && seen < 5; seen++)
        {
            var block = result[index];
            var line = Normal(block.Text);
            var isTitle = block.Kind is "heading" or "paragraph" && line.Length > 0 && name.Length > 0
                && (line == name || name.StartsWith(line + " | ", StringComparison.Ordinal) || name.StartsWith(line + " - ", StringComparison.Ordinal)
                    || name.StartsWith(line + " — ", StringComparison.Ordinal) || name.StartsWith(line + " – ", StringComparison.Ordinal));
            var isByline = block.Kind is "paragraph" or "item" && Words(block.Text) <= 14 && !EndsSentence(block.Text)
                && (Byline().IsMatch(block.Text) || by.Length > 0 && (line == by || line == "by " + by || line == "door " + by));
            if (isTitle || isByline)
            {
                result.RemoveAt(index);
                rules[HeaderAndRepeats]++;
            }
            else if (block.Kind == "paragraph" && Words(block.Text) > 20)
            {
                break;
            }
            else
            {
                index++;
            }
        }

        return result;
    }

    private static List<ReadingBlock> WithoutRepeats(List<ReadingBlock> blocks, Dictionary<string, int> rules)
    {
        var seen = new HashSet<string>(StringComparer.Ordinal);
        var result = new List<ReadingBlock>(blocks.Count);
        foreach (var block in blocks)
        {
            if (block.Kind is not ("code" or "table") && Words(block.Text) > ShortWords && !seen.Add(Normal(block.Text)))
            {
                rules[HeaderAndRepeats]++;
                continue;
            }

            result.Add(block);
        }

        return result;
    }

    private sealed class Walker(Dictionary<INode, (int All, int Linked)> counts, Dictionary<string, int> rules)
    {
        private readonly StringBuilder line = new();

        public List<ReadingBlock> Blocks { get; } = [];

        public void Flush(string kind, int? level = null)
        {
            var text = Spaces().Replace(line.ToString(), " ").Trim();
            line.Clear();
            if (text.Any(char.IsLetterOrDigit))
            {
                Blocks.Add(new ReadingBlock(kind, text, level));
            }
        }

        public void Children(INode node, string kind)
        {
            foreach (var child in node.ChildNodes)
            {
                switch (child)
                {
                    case IText text:
                        Add(text.Data);
                        break;
                    case IElement element:
                        Element(element, kind);
                        break;
                }
            }
        }

        private void Add(string data)
        {
            var clean = Footnote().Replace(data, "");
            rules[FootnoteMarks] += Footnote().Count(data);
            line.Append(clean);
        }

        private void Element(IElement element, string kind)
        {
            var tag = element.LocalName;
            if (tag == "br")
            {
                Flush(kind);
                return;
            }

            if (tag is "code" or "kbd" or "samp" && element.QuerySelector("pre") is null)
            {
                line.Append(element.TextContent);
                return;
            }

            if (Inline.Contains(tag) && !element.Descendants<IElement>().Any(d => !Inline.Contains(d.LocalName) && d.LocalName != "br"))
            {
                Children(element, kind);
                return;
            }

            Flush(kind);
            if (tag == "pre")
            {
                var code = string.Join('\n', element.TextContent.Replace("\r", "", StringComparison.Ordinal).Split('\n').Select(l => l.TrimEnd())).Trim('\n');
                Keep("code", code);
            }
            else if (tag is "figcaption" or "caption")
            {
                Keep("caption", Spaces().Replace(element.TextContent, " ").Trim());
            }
            else if (IsPromotion(element))
            {
                rules[Promotions]++;
            }
            else if (tag == "table" && element.QuerySelector("p,pre,ul,ol,h1,h2,h3,h4,h5,h6,table") is null)
            {
                if (element.QuerySelector("caption") is { } caption)
                {
                    Keep("caption", Spaces().Replace(caption.TextContent, " ").Trim());
                }

                Keep("table", string.Join('\n', element.QuerySelectorAll("tr")
                    .Select(row => string.Join(" | ", row.Children.Select(c => Spaces().Replace(Footnote().Replace(c.TextContent, ""), " ").Trim())))
                    .Where(row => row.Any(char.IsLetterOrDigit))));
            }
            else if (tag is ['h', >= '1' and <= '6'])
            {
                Children(element, "heading");
                Flush("heading", tag[1] - '0');
            }
            else
            {
                var inner = tag switch
                {
                    "li" or "dt" or "dd" => "item",
                    "blockquote" => "quote",
                    _ => kind,
                };
                Children(element, inner);
                Flush(inner);
            }
        }

        private void Keep(string kind, string text)
        {
            if (text.Length > 0)
            {
                Blocks.Add(new ReadingBlock(kind, text));
            }
        }

        private bool IsPromotion(IElement element)
        {
            var (all, linked) = counts.GetValueOrDefault(element);
            if (all == 0)
            {
                return false;
            }

            var heading = element.LocalName is ['h', >= '1' and <= '6'];
            if (!heading && element.LocalName != "table" && linked * 2 > all)
            {
                return true;
            }

            if (all > PromotionWords)
            {
                return false;
            }

            // With a space between the parts: TextContent glues a heading to the paragraph after it.
            var text = Spaces().Replace(string.Join(' ', element.Descendants<IText>().Select(t => t.Data)), " ").Trim();
            return PromotionPhrase().IsMatch(text) || PromotionLine().IsMatch(text);
        }
    }

    private static (int All, int Linked) Count(INode node, bool linked, Dictionary<INode, (int, int)> counts)
    {
        if (node is IText text)
        {
            var words = Words(text.Data);
            return (words, linked ? words : 0);
        }

        // A link to a place in the same page is part of the article: a table of contents, a footnote or the anchor of a heading.
        linked = linked || node is IElement { LocalName: "a" } a && a.GetAttribute("href") is { } href && !href.Contains('#', StringComparison.Ordinal);
        int all = 0, inLinks = 0;
        foreach (var child in node.ChildNodes)
        {
            var (words, linkedWords) = Count(child, linked, counts);
            all += words;
            inLinks += linkedWords;
        }

        counts[node] = (all, inLinks);
        return (all, inLinks);
    }

    private static int Words(string text)
    {
        var words = 0;
        var counted = false;
        foreach (var c in text)
        {
            if (char.IsWhiteSpace(c))
            {
                counted = false;
            }
            else if (!counted && char.IsLetterOrDigit(c))
            {
                counted = true;
                words++;
            }
        }

        return words;
    }

    private static string Normal(string? text) => Spaces().Replace(text ?? "", " ").Trim().ToLowerInvariant();

    private static bool EndsSentence(string text) => text.TrimEnd() is [.., '.' or '!' or '?' or ':' or '…'];

    private static bool IsLabel(string text) => Words(text) is > 0 and <= ShortWords && !EndsSentence(text);

    private static bool IsCopyControl(IElement element)
    {
        var classes = element.ClassName?.Replace("copyright", "", StringComparison.OrdinalIgnoreCase) ?? "";
        var named = $"{element.GetAttribute("aria-label")} {element.GetAttribute("title")} {(element.TextContent.Length <= 40 ? element.TextContent : "")}";
        var isButton = element.LocalName == "button" || element.GetAttribute("role") == "button";
        return CopyWord().IsMatch(named) && (isButton || classes.Contains("copy", StringComparison.OrdinalIgnoreCase))
            || isButton && classes.Contains("copy", StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>The text of a box without its code and its controls.</summary>
    private static string Outside(IElement box) =>
        string.Join(' ', box.Descendants<IText>().Where(t => t.ParentElement is { } p && !InsideCodeOrControl(p, box)).Select(t => t.Data));

    private static bool InsideCodeOrControl(IElement element, IElement box)
    {
        for (var e = element; e is not null && e != box; e = e.ParentElement)
        {
            if (e.LocalName is "pre" or "code" or "script" or "style" or "svg" or "h1" or "h2" or "h3" or "h4" or "h5" or "h6" || IsCopyControl(e))
            {
                return true;
            }
        }

        return box.LocalName is "pre" or "code";
    }

    private static INode? PreviousContent(INode node)
    {
        var previous = node.PreviousSibling;
        while (previous is not null && (previous is IComment || previous is IText text && string.IsNullOrWhiteSpace(text.Data)))
        {
            previous = previous.PreviousSibling;
        }

        return previous;
    }

    private static bool IsHeadingOrList(IElement element) => element.LocalName is "h1" or "h2" or "h3" or "h4" or "h5" or "h6" or "li" or "ul" or "ol" or "table";

    // The mark is on a span around the text: Readability can rename the element of a label and drop its attributes.
    private static int SetMark(IDocument document, IText text)
    {
        if (string.IsNullOrWhiteSpace(text.Data) || text.Parent is not IElement parent || parent.HasAttribute(Label))
        {
            return 0;
        }

        var span = document.CreateElement("span");
        span.SetAttribute(Label, "");
        parent.ReplaceChild(span, text);
        span.AppendChild(text);
        return 1;
    }

    private static bool IsStyledAway(IElement element)
    {
        var style = element.GetAttribute("style")!.Replace(" ", "", StringComparison.Ordinal);
        return style.Contains("display:none", StringComparison.OrdinalIgnoreCase) || style.Contains("visibility:hidden", StringComparison.OrdinalIgnoreCase);
    }

    private static bool IsFootnote(IElement sup)
    {
        var text = sup.TextContent.Trim();
        var number = text.Trim('[', ']');
        return number.Length is > 0 and <= 3 && number.All(char.IsAsciiDigit)
            && (text.StartsWith('[') || sup.QuerySelector("a[href*='#']") is not null);
    }
}
