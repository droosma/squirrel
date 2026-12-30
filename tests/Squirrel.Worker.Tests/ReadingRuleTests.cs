using AngleSharp.Html.Parser;
using Squirrel.Pipeline;

namespace Squirrel.Tests;

/// <summary>Each rule of the reading version on its own (docs/pipeline-contract.md "Reading version").</summary>
public class ReadingRuleTests
{
    private const string Filler = "The planner keeps every bed of the garden in one small file that you can read on the train and change in the shed without any account at all, and it warns you early when two plants compete.";

    private static ReadingResult Build(string html, string? title = null, string? author = null, string text = "") =>
        ReadingVersion.Build(html, title, author, "en", text);

    private static string[] Lines(ReadingResult result) => result.Version.Blocks.Select(b => $"{b.Kind}: {b.Text}").ToArray();

    [Theory]
    [InlineData("<button>Press here</button>")]
    [InlineData("<form><p>Your address</p></form>")]
    [InlineData("<nav><p>Home and more</p></nav>")]
    [InlineData("<aside><p>A side remark</p></aside>")]
    [InlineData("<svg><text>drawn words</text></svg>")]
    [InlineData("<script>var words = 1;</script>")]
    [InlineData("<p hidden>Not shown</p>")]
    [InlineData("<p aria-hidden=\"true\">Not shown</p>")]
    [InlineData("<p style=\"display: none\">Not shown</p>")]
    [InlineData("<p style=\"visibility:hidden\">Not shown</p>")]
    [InlineData("<div role=\"button\">Press here</div>")]
    [InlineData("<div role=\"form\">Your address</div>")]
    [InlineData("<div role=\"navigation\">Home and more</div>")]
    [InlineData("<div role=\"complementary\">A side remark</div>")]
    public void Controls_and_hidden_elements_are_out(string element)
    {
        var result = Build($"<p>{Filler}</p>{element}");

        Assert.Equal(["paragraph: " + Filler], Lines(result));
        Assert.Equal(1, result.Rules[ReadingVersion.Controls]);
    }

    [Theory]
    [InlineData("<div><span>CODEShell</span><button>Copy</button></div><pre>run</pre>")]
    [InlineData("<div>CODEShell<button aria-label=\"Copy code\">x</button><pre>run</pre></div>")]
    [InlineData("<div><div>CODEShell</div><pre>run</pre></div>")]
    [InlineData("<div><span>CODEShell</span><span class=\"copy-link\">Copy</span></div><pre>run</pre>")]
    public void A_label_of_a_code_block_or_a_copy_button_is_out(string html)
    {
        var document = new HtmlParser().ParseDocument($"<p>{Filler}</p>{html}");

        var marks = ReadingVersion.Mark(document);
        var result = Build(document.Body!.InnerHtml);

        Assert.Equal(["paragraph: " + Filler, "code: run"], Lines(result));
        Assert.True(marks > 0);
        Assert.True(result.Rules[ReadingVersion.CodeLabels] > 0);
    }

    [Theory]
    [InlineData("<h2>Set it up</h2><pre>run</pre>")]
    [InlineData("<p>Then run:</p><pre>run</pre>")]
    [InlineData("<p>Then you run this one command</p><pre>run</pre>")]
    public void A_heading_or_a_sentence_before_code_is_not_a_label(string html)
    {
        var document = new HtmlParser().ParseDocument(html);

        Assert.Equal(0, ReadingVersion.Mark(document));
    }

    [Theory]
    [InlineData("<ul><li><a href=\"/a\">Another story about the garden</a></li><li><a href=\"/b\">A second one</a></li></ul>")]
    [InlineData("<div><h3>Our newsletter</h3><p>One letter each month.</p></div>")]
    [InlineData("<p>Share this with a friend. <button>Go</button></p>")]
    [InlineData("<p>Please sign in to continue reading.</p>")]
    [InlineData("<p>Follow us on the network. <button>Go</button></p>")]
    [InlineData("<p>We use cookies to count visits.</p>")]
    [InlineData("<div>Read next</div>")]
    [InlineData("<div>Subscribe</div>")]
    [InlineData("<p>Share this article</p>")]
    [InlineData("<div>You may also like:</div>")]
    [InlineData("<p>Deel dit artikel</p>")]
    [InlineData("<p>Meld je aan voor de brief.</p>")]
    [InlineData("<p>Volg ons voor meer. <button>Go</button></p>")]
    [InlineData("<p>Wij gebruiken cookies.</p>")]
    public void A_block_that_asks_something_or_lists_other_articles_is_out(string block)
    {
        var result = Build($"<p>{Filler}</p>{block}");

        Assert.Equal(["paragraph: " + Filler], Lines(result));
        Assert.Equal(1, result.Rules[ReadingVersion.Promotions]);
    }

    [Fact]
    public void A_long_paragraph_with_such_words_and_links_within_the_page_stay()
    {
        var html = $"<p>{Filler} You can share this file with a friend who also has a garden.</p><h2><a href=\"/other\">Seeds</a></h2><ul><li><a href=\"#seeds\">Seeds for the spring</a></li></ul>";

        var result = Build(html);

        Assert.Equal(3, result.Version.Blocks.Count);
        Assert.Equal(0, result.Rules[ReadingVersion.Promotions]);
    }

    [Theory]
    [InlineData("<h2>Planning a garden</h2>")]
    [InlineData("<p>By Sam Field</p>")]
    [InlineData("<p>3 March 2026</p>")]
    [InlineData("<p>March 3, 2026</p>")]
    [InlineData("<p>2026-03-03</p>")]
    [InlineData("<p>4 min read</p>")]
    [InlineData("<p>Sam Field</p>")]
    public void The_title_and_the_byline_at_the_start_are_out(string line)
    {
        var result = Build($"{line}<p>{Filler}</p>", "Planning a garden | Example Blog", "Sam Field");

        Assert.Equal(["paragraph: " + Filler], Lines(result));
        Assert.Equal(1, result.Rules[ReadingVersion.HeaderAndRepeats]);
    }

    [Fact]
    public void A_block_that_is_there_twice_is_read_once_and_code_can_repeat()
    {
        const string Quote = "People bring back more seeds than they borrow.";

        var result = Build($"<p>{Filler}</p><blockquote>{Quote}</blockquote><pre>run it now please twice</pre><blockquote>{Quote}</blockquote><pre>run it now please twice</pre><p>Example</p><p>Example</p>");

        Assert.Equal(["paragraph: " + Filler, "quote: " + Quote, "code: run it now please twice", "code: run it now please twice", "paragraph: Example", "paragraph: Example"], Lines(result));
        Assert.Equal(1, result.Rules[ReadingVersion.HeaderAndRepeats]);
    }

    [Fact]
    public void Code_tables_and_captions_are_their_own_kind_and_inline_code_stays_in_its_sentence()
    {
        var result = Build($"<p>{Filler} Run <code>garden check</code> often.</p><pre>a\n  b</pre><table><tr><td>North</td><td>41</td></tr></table><figure><figcaption>A gauge.</figcaption></figure>");

        Assert.Equal(["paragraph: " + Filler + " Run garden check often.", "code: a\n  b", "table: North | 41", "caption: A gauge."], Lines(result));
        Assert.Equal(3, result.Rules[ReadingVersion.SetApart]);
        Assert.Equal(42, result.Version.Words);
    }

    [Fact]
    public void Footnote_marks_go_out_of_a_sentence_and_not_out_of_code()
    {
        var result = Build($"<p>{Filler}<sup><a href=\"#n\">1</a></sup> It is so.[12] See <code>v[0]</code> and x<sup>2</sup>.</p>");

        Assert.Equal(["paragraph: " + Filler + " It is so. See v[0] and x2."], Lines(result));
        Assert.Equal(2, result.Rules[ReadingVersion.FootnoteMarks]);
    }

    [Fact]
    public void When_the_rules_take_more_than_half_of_the_words_the_lines_of_the_text_are_the_paragraphs()
    {
        var text = $"First line of the text.\n\n{Filler}";

        var result = Build("<p>First line of the text.</p>", "A title", text: text);

        Assert.True(result.Version.Rough);
        Assert.Equal(["paragraph: First line of the text.", "paragraph: " + Filler], Lines(result));
        Assert.Equal(43, result.Version.Words);
    }

    [Theory]
    [InlineData("<section><p>Install it with <a href=\"/npm\">npm</a>:</p><div><button>Copy</button><pre>npm i x</pre></div></section>")]
    [InlineData("<div>Install it with <a href=\"/npm\">npm</a>:<button>Copy</button><pre>npm i x</pre></div>")]
    [InlineData("<div>Then install the tool with <a href=\"/npm\">npm</a><pre>npm i x</pre></div>")]
    [InlineData("<ul><li>Install <code>foo</code> <button>Copy</button></li></ul>")]
    [InlineData("<ul><li><span>Install it</span> <button>Copy</button></li></ul>")]
    public void A_sentence_with_inline_markup_and_a_list_item_are_no_labels(string html)
    {
        var document = new HtmlParser().ParseDocument(html);

        ReadingVersion.Mark(document);

        Assert.All(document.QuerySelectorAll("[data-squirrel-label]"), mark => Assert.Equal("Copy", mark.TextContent));
    }

    [Theory]
    [InlineData("<ol><li><p>Install the package</p><pre>npm i x</pre></li></ol>")]
    [InlineData("<ul><li>Install <code>foo</code><pre>npm i foo</pre></li></ul>")]
    public void A_step_of_a_list_before_code_is_not_a_label(string html)
    {
        var document = new HtmlParser().ParseDocument(html);

        Assert.Equal(0, ReadingVersion.Mark(document));
    }

    [Fact]
    public void A_short_line_before_code_is_marked_as_a_whole()
    {
        var document = new HtmlParser().ParseDocument("<div>Install <code>foo</code><pre>npm i foo</pre></div>");

        ReadingVersion.Mark(document);

        Assert.Equal(["Install ", "foo"], document.QuerySelectorAll("[data-squirrel-label]").Select(mark => mark.TextContent));
    }

    [Fact]
    public void A_copy_control_that_is_not_a_button_is_out_also_after_the_code()
    {
        var document = new HtmlParser().ParseDocument($"<article><p>{Filler}</p><div class=\"highlight\"><pre>run</pre><div class=\"copy-btn\">Copy</div></div></article>");

        ReadingVersion.Mark(document);
        var result = Build(document.Body!.InnerHtml);

        Assert.Equal(["paragraph: " + Filler, "code: run"], Lines(result));
    }

    [Theory]
    [InlineData("<h2><div>Set it up</div></h2>", "Set it up")]
    [InlineData("<h2><div>Set</div><div>it <em>up</em></div></h2>", "Set it up")]
    public void A_block_element_in_a_heading_is_a_part_of_that_heading(string heading, string text)
    {
        var result = Build($"{heading}<p>{Filler}</p>");

        Assert.Equal(new ReadingBlock("heading", text, 2), result.Version.Blocks[0]);
        Assert.Equal(2, result.Version.Blocks.Count);
    }

    [Theory]
    [InlineData("<ol><li>Log in to the server.</li><li>Run the installer.</li></ol>", 2)]
    [InlineData("<h2>Log in to your server</h2>", 1)]
    [InlineData("<h2><a href=\"#login\">Log in to your server</a></h2>", 1)]
    [InlineData("<p>I learned more from this project than from any book.</p>", 1)]
    [InlineData("<p>Log in to <a href=\"/portal\">the portal</a> and open the settings.</p>", 1)]
    [InlineData("<p>See <a href=\"/guide\">the official installation guide</a>.</p>", 1)]
    [InlineData("<div><p>See <a href=\"/guide\">the official installation guide</a>.</p></div>", 1)]
    [InlineData("<div class=\"highlight\"><pre># Log in to Azure\naz login</pre></div>", 1)]
    [InlineData("<div><pre># we use cookies\ncurl</pre></div>", 1)]
    [InlineData("<ul><li>Share this file with them</li><li>Open the file</li></ul>", 2)]
    [InlineData("<p>All three services share this database, so you need a lock.</p>", 1)]
    [InlineData("<h2>How to share this file</h2>", 1)]
    [InlineData("<p>The two clients follow me through the same steps.</p>", 1)]
    [InlineData("<p>You might also like the older format for small files.</p>", 1)]
    [InlineData("<p>Deel dit getal door twee.</p>", 1)]
    [InlineData("<div class=\"highlight\"><pre><code><a href=\"https://example.com/x\">https://example.com/x</a></code></pre></div>", 1)]
    public void Article_text_with_words_of_a_promotion_stays(string html, int blocks)
    {
        var result = Build($"<p>{Filler}</p>{html}");

        Assert.Equal(1 + blocks, result.Version.Blocks.Count);
    }

    [Theory]
    [InlineData("<p><a href=\"/next\">Read more</a></p>")]
    [InlineData("<p>Sign up for updates <button>Go</button></p>")]
    [InlineData("<div><h3>Sign up for updates</h3><form><input></form></div>")]
    [InlineData("<div><a href=\"/login\">Log in to comment</a></div>")]
    public void Words_that_are_also_in_an_article_count_with_a_link_a_form_or_a_button(string html)
    {
        var result = Build($"<p>{Filler}</p>{html}");

        Assert.Equal(["paragraph: " + Filler], Lines(result));
    }

    [Fact]
    public void A_line_break_in_a_heading_is_a_space()
    {
        var result = Build($"<h2>First part<br>second <em>and<br>third</em></h2><p>{Filler}</p>");

        Assert.Equal(new ReadingBlock("heading", "First part second and third", 2), result.Version.Blocks[0]);
        Assert.Equal(2, result.Version.Blocks.Count);
    }

    [Theory]
    [InlineData("<ul><li>Simmer for 20 minutes</li></ul>", 2)]
    [InlineData("<p>Wait 5 minutes first</p>", 2)]
    [InlineData("<p>4 min</p>", 1)]
    [InlineData("<p>Sam · 4 min</p>", 1)]
    [InlineData("<p>Leestijd: 4 minuten</p>", 1)]
    public void Only_a_reading_time_is_a_byline(string line, int blocks)
    {
        Assert.Equal(blocks, Build($"{line}<p>{Filler}</p>").Version.Blocks.Count);
    }
}
