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
    /// <summary>The sentences of the content of Readability that a rule took out.</summary>
    public IReadOnlyList<string> RemovedSentences { get; init; } = [];

    public JsonObject Summary() => new()
    {
        ["words"] = Version.Words,
        ["blocks"] = Version.Blocks.Count,
        ["rough"] = Version.Rough,
        ["removedSentences"] = RemovedSentences.Count,
        ["rules"] = new JsonObject(Rules.Select(r => KeyValuePair.Create(r.Key, (JsonNode?)JsonValue.Create(r.Value)))),
    };
}

/// <summary>Makes the reading version of an article from the HTML that Readability leaves.</summary>
public static partial class ReadingVersion
{
    public const int Format = 2;

    public const string Controls = "controls";
    public const string CodeLabels = "codeLabels";
    public const string Promotions = "promotions";
    public const string HeaderAndRepeats = "headerAndRepeats";
    public const string SetApart = "setApart";
    public const string FootnoteMarks = "footnoteMarks";

    private const string Label = "data-squirrel-label";
    private const string Asked = "data-squirrel-asks";
    private const int ShortWords = 4;
    private const int BoxElements = 8;
    private const int HeaderBlocks = 5;
    private const int LabelLength = 24;
    private const int PromotionWords = 40;
    private const int LineWords = 8;
    private const int LinkParagraphWords = 12;
    private const string SentenceMarks = ".!?…。！？";
    private const string NeverALabel = "h1,h2,h3,h4,h5,h6,li,td,th,dt,dd,pre,code";
    private const string NeverACopyControl = "h1,h2,h3,h4,h5,h6,summary,li,td,th,dt,dd,pre,code,kbd,samp";
    private const string Duration = @"\b\d+\s*(-\s*)?(min|mins|minute|minutes|minuten)\b\.?";
    private const string ReadingWord = @"(read|lezen|leestijd)\b";
    private const string ReadingTime = @"(\b(reading time|leestijd)\b\W*" + Duration + @"(\s+" + ReadingWord + ")?|" + Duration + @"\s+" + ReadingWord + ")";
    private const string Month = "(january|february|march|april|may|june|july|august|september|october|november|december|januari|februari|maart|mei|juni|juli|augustus|oktober|jan|feb|mar|mrt|apr|jun|jul|aug|sept|sep|oct|okt|nov|dec)";
    private const string ListPhrases = @"related (articles|posts|stories)|read (next|more)|you (may|might) also like|lees (ook|meer|verder)|gerelateerde (artikelen|berichten)|gerelateerd";

    private const string ControlSelector =
        "button,form,nav,aside,svg,script,style,noscript,template,input,select,textarea,[hidden],[aria-hidden=true]," +
        "[role=form],[role=search],[role=navigation],[role=complementary],[role=img]";

    private static readonly HashSet<string> BlockElements = new(StringComparer.Ordinal)
    {
        "address", "article", "aside", "blockquote", "body", "br", "caption", "center", "colgroup", "dd", "details", "dialog", "dir", "div", "dl",
        "dt", "fieldset", "figcaption", "figure", "footer", "form", "h1", "h2", "h3", "h4", "h5", "h6", "header", "hgroup", "hr", "legend", "li",
        "main", "menu", "nav", "ol", "optgroup", "option", "p", "pre", "search", "section", "summary", "table", "tbody", "td", "tfoot", "th",
        "thead", "tr", "ul",
    };

    private static readonly HashSet<string> TypedTypes = new(StringComparer.OrdinalIgnoreCase) { "", "text", "email", "tel", "search" };

    private static readonly HashSet<string> NotOfALine = new(StringComparer.Ordinal) { "pre", "script", "style", "svg" };

    private static readonly HashSet<string> NotOutside = new(NotOfALine, StringComparer.Ordinal) { "code", "h1", "h2", "h3", "h4", "h5", "h6" };

    private static readonly HashSet<string> LabelWords = new(StringComparer.Ordinal)
    {
        "code", "copy", "copied", "copycode", "prompt", "output", "input", "result", "terminal", "console", "shell", "bash", "sh", "zsh",
        "powershell", "cmd", "json", "jsonc", "yaml", "yml", "toml", "xml", "html", "css", "scss", "sql", "js", "javascript", "jsx", "ts",
        "typescript", "tsx", "python", "py", "ruby", "go", "golang", "rust", "java", "kotlin", "swift", "c", "cpp", "csharp", "cs", "php",
        "dockerfile", "docker", "diff", "text", "plaintext", "txt", "markdown", "md", "kopieer", "kopieren", "kopiëren", "gekopieerd",
        "uitvoer", "invoer",
    };

    [GeneratedRegex(@"\[\d{1,3}\]")]
    private static partial Regex Footnote();

    [GeneratedRegex(@"\b(copy|copied|kopieer|kopiëren|gekopieerd)\b", RegexOptions.IgnoreCase)]
    private static partial Regex CopyWord();

    [GeneratedRegex(@"\b(our newsletter|(sign|log) ?in to (continue|read|keep)|accept (all )?cookies|we use cookies|read next|related (articles|posts|stories)|abonneer|meld je aan|onze nieuwsbrief|cookies accepteren|wij gebruiken cookies|lees ook|gerelateerde (artikelen|berichten)|subscribe (to|now|for)|sign up (for|to|now)|sign in (to|with)|log ?in (to|with)|read more|more from|inloggen om|log in om|lees (meer|verder)|share (this|on)|follow (us|me)|you (may|might) also like|deel (dit|op)|volg (ons|mij))\b", RegexOptions.IgnoreCase)]
    private static partial Regex PromotionPhrase();

    [GeneratedRegex("^(" + ListPhrases + @"|more from( [\p{L}\p{N}]+){1,3})[!.:]?$", RegexOptions.IgnoreCase)]
    private static partial Regex ListHeading();

    [GeneratedRegex("^(" + ListPhrases + @"|more from)\b", RegexOptions.IgnoreCase)]
    private static partial Regex ListPhraseStart();

    [GeneratedRegex(@"(?<=[.!?…])\s+|(?<=[。！？])\s*")]
    private static partial Regex SentenceEnd();

    [GeneratedRegex(@"^(subscribe|share|sign in|sign up|log in|follow|abonneren|delen|inloggen|volgen|share this( (post|article|story|page))?|follow us|you (may|might) also like|deel dit( (artikel|bericht))?|volg ons)[!.:]?$", RegexOptions.IgnoreCase)]
    private static partial Regex PromotionLine();

    // A date or a reading time: what makes a line a byline, next to the name of the author.
    [GeneratedRegex(ReadingTime + @"|\b\d{1,2}(st|nd|rd|th|e)?\s+" + Month + @"\.?,?\s+\d{4}\b|\b" + Month + @"\.?\s+\d{1,2}(st|nd|rd|th)?,?\s+\d{4}\b|\b\d{4}-\d{2}-\d{2}\b|\b\d{1,2}[-/.]\d{1,2}[-/.]\d{4}\b", RegexOptions.IgnoreCase)]
    private static partial Regex DateOrReadingTime();

    [GeneratedRegex(ReadingTime, RegexOptions.IgnoreCase)]
    private static partial Regex TimeToRead();

    [GeneratedRegex(@"\b\d{1,2}:\d{2}(:\d{2})?(\s*(am|pm|uur|utc|cet|cest)\b)?|\b(written by|geschreven door|by|door|published|updated|gepubliceerd|bijgewerkt|on|op)\b|[·•|—–\-,:]|\s", RegexOptions.IgnoreCase)]
    private static partial Regex BylineFiller();

    [GeneratedRegex(@"\s+")]
    private static partial Regex Spaces();

    public static ReadingResult Make(FetchedPage page, Article article, string? title, string? language, string text)
    {
        var html = article.Content!;
        var document = new HtmlParser().ParseDocument(page.Html);
        if (Mark(document) > 0)
        {
            // A second parse, so the marks never change `text`.
            html = new Reader(page.FinalUrl.AbsoluteUri, document) { ContinueIfNotReadable = true }.GetArticle().Content!;
        }

        return Build(html, title, article.Author, language, text);
    }

    /// <summary>Marks the labels of code blocks and the boxes with a form or a button in the whole page, before Readability drops these. The number of marks.</summary>
    public static int Mark(IDocument document)
    {
        var marks = KeepQuestions(document) + MarkAsking(document);
        foreach (var control in document.QuerySelectorAll("button,[role=button],[class*=copy],[class*=Copy]").Where(IsCopyControl).ToList())
        {
            if (control.LocalName != "button" && control.Closest(NeverALabel) is null && control.QuerySelector("pre") is null && IsLabel(control.TextContent))
            {
                marks += control.Descendants<IText>().ToList().Sum(text => SetMark(document, text, Label));
            }

            var box = control.ParentElement;
            // A large box is never the box of a button, and its text is not read: with many blocks that takes too long.
            for (var up = 0; up < 2 && box is not null && box.ChildElementCount <= BoxElements && string.IsNullOrWhiteSpace(Outside(box)); up++)
            {
                box = box.ParentElement;
            }

            if (box is null || box.ChildElementCount > BoxElements || Words(Outside(box)) > 3 * ShortWords)
            {
                continue;
            }

            // A label is judged by all the text of its block: inline markup splits one sentence into several short text nodes.
            var lines = box.Descendants<IText>().Where(t => t.ParentElement is { } p && p.Closest("pre") is null && !IsInside(p, box, NotOfALine)).GroupBy(t => BlockOf(t, box)).ToList();
            foreach (var line in lines.Where(l => IsLabel(string.Concat(l.Select(t => t.Data)))))
            {
                foreach (var text in line.Where(t => t.ParentElement!.Closest(NeverALabel) is null).ToList())
                {
                    marks += SetMark(document, text, Label);
                }
            }
        }

        foreach (var pre in document.QuerySelectorAll("pre"))
        {
            INode node = pre;
            // The head of the document is before its body, so this never climbs above the body.
            for (var up = 0; up < 3 && PreviousContent(node) is null; up++)
            {
                node = node.ParentElement!;
            }

            var head = PreviousContent(node);
            var holder = head switch
            {
                IElement element when element.QuerySelector("pre,h1,h2,h3,h4,h5,h6,li,td,th,dt,dd") is null => element,
                IText text => text.ParentElement,
                _ => null,
            };
            if (holder is not null && holder.Closest(NeverALabel) is null)
            {
                var line = LineEndingWith(head!);
                // The text of a comment is not a part of the line.
                if (IsLabel(string.Concat(line.Where(n => n is not IComment).Select(n => n.TextContent))))
                {
                    marks += line.SelectMany(TextsOf).Where(t => t.ParentElement!.Closest(NeverALabel) is null).ToList().Sum(text => SetMark(document, text, Label));
                }
            }
        }

        return marks;
    }

    // A button that opens a block of text is the question above an answer. Readability drops a button, so its text becomes a heading.
    private static int KeepQuestions(IDocument document)
    {
        var questions = 0;
        foreach (var button in document.QuerySelectorAll("button").Where(b => HasWords(b.TextContent) && !IsCopyControl(b)).ToList())
        {
            var heading = button.Closest("h2,h3,h4,h5,h6");
            var title = heading ?? button.Closest("summary") ?? (button.HasAttribute("aria-expanded") ? button : null);
            if (title is null || !HasOnlyTheWordsOf(title, button) || !IsAboveText(title, button))
            {
                continue;
            }

            if (heading is null)
            {
                var question = document.CreateElement("h3");
                question.TextContent = button.TextContent;
                button.Parent!.ReplaceChild(question, button);
            }
            else
            {
                button.Replace(button.ChildNodes.ToArray());
            }

            questions++;
        }

        return questions;
    }

    private static bool HasOnlyTheWordsOf(IElement element, IElement part) => element.Descendants<IText>().All(t => !HasWords(t.Data) || part.Contains(t));

    private static bool IsAboveText(IElement title, IElement button)
    {
        if (PreviousContent(title) is { } previous && (previous is IText || previous is IElement e && IsInline(e)) && HasWords(previous.TextContent))
        {
            return false;
        }

        INode node = title;
        while (NextContent(node) is null && node.Parent is IElement parent && HasOnlyTheWordsOf(parent, button))
        {
            node = parent;
        }

        var next = NextContent(node);
        return (next is IElement block && !IsInline(block) || next is IText && title.LocalName == "summary") && HasWords(next.TextContent);
    }

    // Only the box directly around a field asks, and only a short one: in a large box a field says nothing about a sentence.
    private static int MarkAsking(IDocument document)
    {
        var boxes = document.QuerySelectorAll("input,textarea")
            .Where(IsTypedIn)
            .Select(field => (field.Closest("form,[role=form]") ?? field).ParentElement)
            .OfType<IElement>()
            .Where(box => box.LocalName is not ("body" or "main" or "article"))
            .Distinct()
            .ToList();

        return boxes.Where(box => Words(Prose(box)) <= PromotionWords)
            .SelectMany(box => box.Descendants<IText>().ToList())
            .Sum(text => SetMark(document, text, Asked));
    }

    private static bool IsTypedIn(IElement field) =>
        field.LocalName == "textarea" || TypedTypes.Contains(field.GetAttribute("type") ?? "");

    private static IElement BlockOf(IText text, IElement box)
    {
        var element = text.ParentElement!;
        while (element != box && IsInline(element) && element.ParentElement is { } parent)
        {
            element = parent;
        }

        return element;
    }

    // A text or an inline element before a code block can be the end of a sentence: the text and inline elements before it are the same line.
    private static List<INode> LineEndingWith(INode head)
    {
        var line = new List<INode> { head };
        if (head is not IElement element || IsInline(element))
        {
            for (var node = head.PreviousSibling; node is IText or IComment || node is IElement e && IsInline(e); node = node.PreviousSibling)
            {
                line.Insert(0, node);
            }
        }

        return line;
    }

    private static IEnumerable<IText> TextsOf(INode node) => node is IText text ? [text] : node.Descendants<IText>();

    /// <summary>The blocks of the content of Readability, after the rules.</summary>
    public static ReadingResult Build(string content, string? title, string? author, string? language, string text)
    {
        var rules = new[] { Controls, CodeLabels, Promotions, HeaderAndRepeats, SetApart, FootnoteMarks }.ToDictionary(r => r, _ => 0, StringComparer.Ordinal);
        var body = Body(content);

        // Taken before the controls go: a form or a button in a box is a sign that the box asks something.
        MarkAsking(body.Owner!);
        var asking = new HashSet<IElement>();
        foreach (var mark in body.QuerySelectorAll($"[{Asked}]"))
        {
            for (var e = mark.ParentElement; e is not null && e != body && asking.Add(e); e = e.ParentElement)
            {
            }
        }

        var controls = body.QuerySelectorAll(ControlSelector)
            .Concat(body.QuerySelectorAll("[style]").Where(IsStyledAway))
            .Concat(body.QuerySelectorAll("[role=button]").Where(IsCopyControl));
        foreach (var element in controls.Distinct().ToList())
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

        rules[FootnoteMarks] += RemoveFootnotes(body);

        rules[Promotions] += RemoveLinkLists(body);
        var walker = new Walker(asking, rules);
        walker.Children(body, "paragraph");
        walker.Flush("paragraph");

        var blocks = WithoutRepeats(WithoutHeader(walker.Blocks, title, author, rules), walker.Cells, rules);
        rules[SetApart] = blocks.Count(b => b.Kind is "code" or "table" or "caption");

        var rough = blocks.Sum(b => Words(b.Text)) * 2 < Words(text);
        if (rough)
        {
            blocks = text.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
                .Select(line => new ReadingBlock("paragraph", line)).ToList();
        }

        var words = blocks.Where(b => b.Kind is "heading" or "paragraph" or "item" or "quote").Sum(b => Words(b.Text));
        return new ReadingResult(new Reading(Format, title, language, words, blocks) { Rough = rough }, rules)
        {
            RemovedSentences = Missing(content, blocks),
        };
    }

    private static IElement Body(string content)
    {
        var body = new HtmlParser().ParseDocument(content).Body!;

        // A line of code can end with br, which has no text of its own.
        foreach (var br in body.QuerySelectorAll("pre br,code br,kbd br,samp br").ToList())
        {
            br.Parent!.ReplaceChild(body.Owner!.CreateTextNode("\n"), br);
        }

        return body;
    }

    private static int RemoveFootnotes(IElement body)
    {
        var marks = body.QuerySelectorAll("sup").Where(sup => IsFootnote(sup) && !IsInCode(sup)).ToList();
        marks.ForEach(mark => mark.Remove());
        return marks.Count;
    }

    private static int RemoveLinkLists(IElement body)
    {
        var lists = 0;
        foreach (var list in body.QuerySelectorAll("ul,ol").ToList())
        {
            if (HeadingDirectlyAbove(list) is { } heading && ListHeading().IsMatch(Prose(heading)) && IsListOfLinks(list))
            {
                list.Remove();
                heading.Remove();
                lists++;
            }
        }

        return lists;
    }

    private static IElement? HeadingDirectlyAbove(IElement element) => PreviousContent(element) is IElement previous && IsHeading(previous) ? previous : null;

    private static bool IsListOfLinks(IElement list) =>
        list.ChildNodes.All(n => n is IElement { LocalName: "li" } || !HasWords(n.TextContent) || n is IComment)
        && list.Children.Length > 0
        && list.Children.All(IsOneLink);

    private static bool IsOneLink(IElement item) =>
        item.QuerySelectorAll("a[href]").Where(LeavesPage).ToList() is [var link]
        && HasWords(link.TextContent)
        && item.QuerySelector("pre,table") is null
        && item.Descendants<IText>().All(t => !HasWords(t.Data) || link.Contains(t));

    private static bool HasWords(string text) => text.Any(char.IsLetterOrDigit);

    private static bool IsLinkParagraph(IElement element)
    {
        var text = Prose(element);
        return Words(text) <= LinkParagraphWords && ListPhraseStart().IsMatch(text)
            && element.QuerySelectorAll("a[href]").LastOrDefault(a => LeavesPage(a) && HasWords(a.TextContent)) is { } link
            && !element.Descendants<IText>().SkipWhile(t => !link.Contains(t)).Any(t => !link.Contains(t) && HasWords(t.Data))
            && !(IsSentence(text) && HasWordsBesideLinks(element));
    }

    private static bool HasWordsBesideLinks(IElement element)
    {
        var beside = string.Join(' ', element.Descendants<IText>().Where(t => t.ParentElement!.Closest("a[href]") is null).Select(t => t.Data));
        return HasWords(ListPhraseStart().Replace(Spaces().Replace(beside, " ").Trim(), ""));
    }

    private static bool IsSentence(string text) => SentenceMarks.Contains(text.LastOrDefault());

    private static bool LeavesPage(IElement link) => !link.GetAttribute("href")!.Contains('#', StringComparison.Ordinal);

    private static List<string> Missing(string content, List<ReadingBlock> blocks)
    {
        var body = Body(content);
        foreach (var element in body.QuerySelectorAll("script,style,noscript,template").ToList())
        {
            element.Remove();
        }

        RemoveFootnotes(body);
        var all = new Walker([], new Dictionary<string, int> { [FootnoteMarks] = 0 }, keepAll: true);
        all.Children(body, "paragraph");
        all.Flush("paragraph");

        var kept = Normal(string.Join(' ', blocks.Select(b => b.Text)));
        return all.Blocks.SelectMany(b => SentenceEnd().Split(b.Text))
            .Where(s => IsSentence(s) && Words(s) > ShortWords && !kept.Contains(Normal(s), StringComparison.Ordinal))
            .Distinct(StringComparer.Ordinal)
            .ToList();
    }

    private static List<ReadingBlock> WithoutHeader(List<ReadingBlock> blocks, string? title, string? author, Dictionary<string, int> rules)
    {
        var name = Normal(title);
        var by = Normal(author);
        var header = blocks.Take(HeaderBlocks).TakeWhile(block => IsTitle(block, name) || IsByline(block, by)).Count();
        // One other block can be a subtitle. After it a date alone says too little.
        var signed = blocks.Take(HeaderBlocks).Skip(header + 1).TakeWhile(block => IsSignedByline(block, by)).Count();
        rules[HeaderAndRepeats] += header + signed;
        return blocks.Skip(header).Take(1).Concat(blocks.Skip(header + 1 + signed)).ToList();
    }

    private static bool IsTitle(ReadingBlock block, string name)
    {
        var line = Normal(block.Text);
        return block.Kind is "heading" or "paragraph" && line.Length > 0 && name.Length > 0
            && (line == name || name.StartsWith(line + " | ", StringComparison.Ordinal) || name.StartsWith(line + " - ", StringComparison.Ordinal)
                || name.StartsWith(line + " — ", StringComparison.Ordinal) || name.StartsWith(line + " – ", StringComparison.Ordinal));
    }

    private static bool IsByline(ReadingBlock block, string author) => block.Kind == "paragraph" && IsByline(Normal(block.Text), author);

    private static bool IsSignedByline(ReadingBlock block, string author) =>
        IsByline(block, author) && (TimeToRead().IsMatch(block.Text) || author.Length > 0 && Normal(block.Text).Contains(author, StringComparison.Ordinal));

    // Nothing else may be left: a sentence that starts with "By" or has a date is not a byline.
    private static bool IsByline(string line, string author)
    {
        var rest = author.Length > 0 ? line.Replace(author, " ", StringComparison.Ordinal) : line;
        var undated = DateOrReadingTime().Replace(rest, " ");
        return undated != line && BylineFiller().Replace(undated, "").Length == 0;
    }

    private static List<ReadingBlock> WithoutRepeats(List<ReadingBlock> blocks, HashSet<ReadingBlock> cells, Dictionary<string, int> rules)
    {
        var paragraphs = blocks.Where(b => b.Kind == "paragraph").Select(b => Normal(b.Text)).ToList();
        var result = new List<ReadingBlock>(blocks.Count);
        foreach (var block in blocks)
        {
            var text = Normal(block.Text);
            var twice = block.Kind is not ("heading" or "code" or "table") && !cells.Contains(block)
                && result is [.., var last] && last.Kind == block.Kind && Normal(last.Text) == text;
            var pulled = block.Kind == "quote" && paragraphs.Any(p => p.Contains(text, StringComparison.Ordinal));
            if (Words(text) > ShortWords && (twice || pulled))
            {
                rules[HeaderAndRepeats]++;
                continue;
            }

            result.Add(block);
        }

        return result;
    }

    private sealed class Walker(HashSet<IElement> asking, Dictionary<string, int> rules, bool keepAll = false)
    {
        private readonly StringBuilder line = new();

        public List<ReadingBlock> Blocks { get; } = [];

        // By reference: two cells with the same text give two blocks that are equal as values.
        public HashSet<ReadingBlock> Cells { get; } = new(ReferenceEqualityComparer.Instance);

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
            line.Append(WithoutMarks(data));
        }

        private string WithoutMarks(string data)
        {
            rules[FootnoteMarks] += Footnote().Count(data);
            return Footnote().Replace(data, "");
        }

        private void Element(IElement element, string kind)
        {
            var tag = element.LocalName;
            if (tag == "br" && kind == "heading")
            {
                line.Append(' ');
                return;
            }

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

            if (IsInline(element) && IsLeaf(element))
            {
                Children(element, kind);
                return;
            }

            // A block element in a heading is a part of that heading, so the block keeps its level.
            if (kind == "heading")
            {
                line.Append(' ');
                Children(element, kind);
                line.Append(' ');
                return;
            }

            Flush(kind);
            if (tag == "pre")
            {
                Keep("code", CodeLines(element));
            }
            else if (tag is "figcaption" or "caption")
            {
                Keep("caption", Spaced(element));
            }
            else if (!keepAll && IsPromotion(element))
            {
                rules[Promotions]++;
            }
            else if (tag == "table" && element.QuerySelector("p,pre,ul,ol,h1,h2,h3,h4,h5,h6,table") is null && !IsLayout(element))
            {
                if (element.QuerySelector("caption") is { } caption)
                {
                    Keep("caption", Spaced(caption));
                }

                Keep("table", string.Join('\n', element.QuerySelectorAll("tr")
                    .Select(row => string.Join(" | ", row.Children.Select(Spaced)))
                    .Where(row => row.Any(char.IsLetterOrDigit))));
            }
            else if (tag is ['h', >= '1' and <= '6'])
            {
                Children(element, "heading");
                Flush("heading", tag[1] - '0');
            }
            else if (OnlyCode(element) is { } written)
            {
                Keep("code", CodeLines(written));
            }
            else
            {
                var inner = tag switch
                {
                    "li" or "dt" or "dd" => "item",
                    "blockquote" => "quote",
                    _ => kind,
                };
                var first = Blocks.Count;
                Children(element, inner);
                Flush(inner);
                if (tag is "td" or "th")
                {
                    Cells.UnionWith(Blocks.Skip(first));
                }
            }
        }

        // A table with one cell in each row holds the page, not data.
        private static bool IsLayout(IElement table) => table.QuerySelectorAll("tr").All(row => row.ChildElementCount <= 1);

        // A code element that holds all the text of its block is a code block that was written without pre.
        private static IElement? OnlyCode(IElement block) =>
            IsLeaf(block) && block.QuerySelector("code") is { } code && block.Descendants<IText>().All(t => string.IsNullOrWhiteSpace(t.Data) || code.Contains(t))
                ? code
                : null;

        private static string CodeLines(IElement code)
        {
            var text = new StringBuilder();
            AppendCode(code, text);
            return string.Join('\n', text.ToString().Replace("\r", "", StringComparison.Ordinal).Split('\n').Select(l => l.TrimEnd())).Trim('\n');
        }

        private static void AppendCode(IElement element, StringBuilder text)
        {
            foreach (var child in element.ChildNodes)
            {
                switch (child)
                {
                    case IText part:
                        text.Append(part.Data);
                        break;
                    case IElement inner when IsInline(inner):
                        AppendCode(inner, text);
                        break;
                    case IElement block:
                        NewLine(text);
                        AppendCode(block, text);
                        NewLine(text);
                        break;
                }
            }
        }

        private static void NewLine(StringBuilder text)
        {
            if (text.Length > 0 && text[^1] != '\n')
            {
                text.Append('\n');
            }
        }

        private void Keep(string kind, string text)
        {
            if (text.Length > 0)
            {
                Blocks.Add(new ReadingBlock(kind, text));
            }
        }

        // TextContent glues the words on the two sides of a br or of a block element.
        private string Spaced(IElement element)
        {
            var text = new StringBuilder();
            Append(element, text);
            return Spaces().Replace(text.ToString(), " ").Trim();
        }

        private void Append(IElement element, StringBuilder text)
        {
            foreach (var child in element.ChildNodes)
            {
                switch (child)
                {
                    case IText part:
                        text.Append(IsInCode(element) ? part.Data : WithoutMarks(part.Data));
                        break;
                    case IElement inner:
                        var gap = IsInline(inner) ? "" : " ";
                        text.Append(gap);
                        Append(inner, text);
                        text.Append(gap);
                        break;
                }
            }
        }

        // When it is not sure, a block stays: words alone never remove it, and a container never goes.
        private bool IsPromotion(IElement element)
        {
            if (!IsLeaf(element))
            {
                return false;
            }

            var free = !IsProtected(element);
            if (free && IsLinkParagraph(element))
            {
                return true;
            }

            var text = Prose(element);
            var words = Words(text);
            return asking.Contains(element) && words <= PromotionWords && PromotionPhrase().IsMatch(text)
                || free && words <= LineWords && PromotionLine().IsMatch(text);
        }
    }

    private static bool IsHeading(IElement element) => element.LocalName is ['h', >= '1' and <= '6'];

    // In a list item, a term, a heading or a cell, only a list of links or a box that asks can take a block.
    private static bool IsProtected(IElement element) => element.Closest("li,dt,dd,td,th,h1,h2,h3,h4,h5,h6") is not null;

    private static bool IsInline(IElement element) => !BlockElements.Contains(element.LocalName);

    private static bool IsLeaf(IElement element) => element.Descendants<IElement>().All(d => IsInline(d) || d.LocalName == "br");

    private static bool IsInCode(IElement element) => element.Closest("pre,code,kbd,samp") is not null;

    // The words of a block without its code. With a space between the parts: TextContent glues the parts of a line together.
    private static string Prose(IElement element) => Spaces().Replace(string.Join(' ', element.Descendants<IText>()
        .Where(t => !IsInCode(t.ParentElement!))
        .Select(t => t.Data)), " ").Trim().Replace(" .", ".", StringComparison.Ordinal);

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

    private static bool IsLabel(string text)
    {
        var joined = string.Concat(text.Trim().TrimEnd('.').Where(c => !char.IsWhiteSpace(c))).ToLowerInvariant();
        if (joined.Length is 0 or > LabelLength)
        {
            return false;
        }

        var ends = new bool[joined.Length + 1];
        ends[0] = true;
        for (var end = 1; end <= joined.Length; end++)
        {
            for (var start = 0; start < end && !ends[end]; start++)
            {
                ends[end] = ends[start] && LabelWords.Contains(joined[start..end]);
            }
        }

        return ends[joined.Length];
    }

    private static bool IsCopyControl(IElement element)
    {
        var text = element.TextContent;
        if ((element.HasAttribute("aria-expanded") || text.TrimEnd() is [.., '?' or '？']) && HasWords(text) && !IsLabel(text))
        {
            return false;
        }

        var classes = element.ClassName?.Replace("copyright", "", StringComparison.OrdinalIgnoreCase) ?? "";
        var named = $"{element.GetAttribute("aria-label")} {element.GetAttribute("title")} {(text.Length <= 40 ? text : "")}";
        var isButton = element.LocalName == "button" || element.GetAttribute("role") == "button";
        var copies = CopyWord().IsMatch(named) && (isButton || classes.Contains("copy", StringComparison.OrdinalIgnoreCase))
            || isButton && classes.Contains("copy", StringComparison.OrdinalIgnoreCase);

        // Only a real button goes with its words: another element can hold words of the article.
        return copies && (element.LocalName == "button"
            || element.Closest(NeverACopyControl) is null && (!HasWords(text) || IsLabel(string.Concat(text.Where(char.IsLetterOrDigit)))));
    }

    /// <summary>The text of a box without its code and its controls.</summary>
    private static string Outside(IElement box) =>
        string.Join(' ', box.Descendants<IText>().Where(t => !IsInside(t.ParentElement!, box, NotOutside)).Select(t => t.Data));

    // True for text of a part with one of these names or of a copy control, and for all text of a box that is code.
    private static bool IsInside(IElement element, IElement box, HashSet<string> names)
    {
        for (var e = element; e != box; e = e.ParentElement!)
        {
            if (names.Contains(e.LocalName) || IsCopyControl(e))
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

    private static INode? NextContent(INode node)
    {
        var next = node.NextSibling;
        while (next is not null && (next is IComment || next is IText text && string.IsNullOrWhiteSpace(text.Data)))
        {
            next = next.NextSibling;
        }

        return next;
    }

    // The mark is on a span around the text: Readability can rename the element of a label and drop its attributes.
    private static int SetMark(IDocument document, IText text, string name)
    {
        var parent = text.ParentElement!;
        if (string.IsNullOrWhiteSpace(text.Data) || parent.HasAttribute(name))
        {
            return 0;
        }

        var span = document.CreateElement("span");
        span.SetAttribute(name, "");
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
