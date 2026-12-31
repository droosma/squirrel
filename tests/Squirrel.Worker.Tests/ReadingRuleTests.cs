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
    [InlineData("<div role=\"button\" aria-label=\"Copy\">Copy code</div>")]
    [InlineData("<span role=\"button\" class=\"copy-code\">Kopieer</span>")]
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
    [InlineData("<p>Share this with a friend. <input></p>")]
    [InlineData("<p>Please sign in to continue reading. <input></p>")]
    [InlineData("<p>Follow us on the network. <input></p>")]
    [InlineData("<p>We use cookies to count visits. <input></p>")]
    [InlineData("<div>Subscribe</div>")]
    [InlineData("<p>Share this article</p>")]
    [InlineData("<div>You may also like:</div>")]
    [InlineData("<p>Deel dit artikel</p>")]
    [InlineData("<p>Meld je aan voor de brief. <input></p>")]
    [InlineData("<p>Volg ons voor meer. <input type=\"Email\"></p>")]
    [InlineData("<p>Wij gebruiken cookies. <textarea></textarea></p>")]
    [InlineData("<p>Sign up for updates <input type=\"tel\"></p>")]
    [InlineData("<p>Sign up for updates <input type=\"text\"></p>")]
    [InlineData("<div><p>Sign up for updates</p><div role=\"form\"><p><input type=\"search\"></p></div></div>")]
    [InlineData("<p>Lees ook: <a href=\"/compost\">zo maak je goede compost</a></p>")]
    [InlineData("<p><a href=\"/next\">Read next: the beekeepers</a></p>")]
    [InlineData("<h2>Read next</h2><ul><li><a href=\"/a\">Another story about the garden</a></li><li><a href=\"/b\">A second one</a></li></ul>")]
    [InlineData("<h2>Related articles</h2>\n<ol>\n<li><a href=\"/a\">Another story about the garden</a></li>\n</ol>")]
    [InlineData("<h3>More from the shed</h3><ul><li><a href=\"/a\">Another story about the garden</a> »</li></ul>")]
    [InlineData("<h3>Gerelateerd</h3><ul><li><a href=\"/a\">Another story about the garden</a></li></ul>")]
    [InlineData("<p>Gerelateerd: <a href=\"/compost\">goede compost</a></p>")]
    public void A_block_that_asks_something_or_lists_other_articles_is_out(string block)
    {
        var result = Build($"<p>{Filler}</p>{block}");

        Assert.Equal(["paragraph: " + Filler], Lines(result));
        Assert.Equal(1, result.Rules[ReadingVersion.Promotions]);
    }

    [Theory]
    [InlineData("<p>Please sign in to continue reading.</p>")]
    [InlineData("<p>We use cookies to count visits.</p>")]
    [InlineData("<div><h3>Sign up for updates</h3><p>One letter each month.</p></div>")]
    [InlineData("<div><h3>Our newsletter</h3><p>One letter each month.</p></div>")]
    [InlineData("<p>Ik lees ook graag boeken over tuinen.</p>")]
    [InlineData("<p>Ik lees ook graag boeken over <a href=\"/tuinen\">tuinen</a>.</p>")]
    [InlineData("<p>I read next to nothing about it.</p>")]
    [InlineData("<p>I read next to nothing about <a href=\"/it\">it</a>.</p>")]
    [InlineData("<ul><li>Log in to continue the setup.</li></ul>")]
    [InlineData("<ul><li>Log in to continue the <a href=\"/setup\">setup</a>.</li></ul>")]
    [InlineData("<p>We use cookies to store the session token.</p>")]
    [InlineData("<p>We use cookies to store the <a href=\"/token\">session token</a>.</p>")]
    [InlineData("<p>The cache is off by default. <a href=\"/cache\">Read more</a></p>")]
    [InlineData("<ul><li>Beans grow fast. <a href=\"/beans\">Read more about these beans here</a></li><li>Peas grow slow. <a href=\"/peas\">Read more about these peas here</a></li></ul>")]
    [InlineData("<ul><li>Dibber <a href=\"/d\">Read more</a></li></ul>")]
    [InlineData("<p><a href=\"/a\">The official installation guide</a></p>")]
    [InlineData("<div><button>Like</button><p>Log in to the server.</p><p>The planner keeps every bed of the garden in one small file that you can read on the train and change in the shed without any account at all, and it warns you early when two plants compete twice.</p></div>")]
    [InlineData("<p>Read next</p>")]
    [InlineData("<p>Read more about <a href=\"#closures\">closures</a></p>")]
    [InlineData("<p>Read more about how we grow beans and peas in the long beds behind our <a href=\"/shed\">old shed</a></p>")]
    [InlineData("<h2>Read next</h2>")]
    [InlineData("<h2>Read next</h2><p>The beans come after the peas in my beds.</p>")]
    [InlineData("<h2>Read next</h2><ul><li><a href=\"/a\">Another story about the garden</a></li><li><a href=\"/b\">A second one</a></li></ul><p>The beans come after the peas in my beds.</p>")]
    public void When_it_is_not_sure_a_block_stays(string html)
    {
        var result = Build($"<p>{Filler}</p>{html}");

        var words = new HtmlParser().ParseDocument(html).QuerySelectorAll("p,li,h2,h3").Select(e => e.TextContent).Last(t => !t.Contains("story", StringComparison.Ordinal) && !t.Contains("second one", StringComparison.Ordinal));
        Assert.Contains(result.Version.Blocks, b => b.Text == words);
    }

    [Theory]
    [InlineData("div")]
    [InlineData("article")]
    [InlineData("main")]
    [InlineData("body")]
    public void A_field_in_a_large_box_or_in_the_article_says_nothing_about_a_sentence(string box)
    {
        var filler = box == "div" ? Filler + " " + Filler : "Short.";

        var result = Build($"<{box}><input><p>Log in to the server.</p><p>{filler}</p></{box}>");

        Assert.Contains("paragraph: Log in to the server.", Lines(result));
    }

    [Theory]
    [InlineData("<ul><li><a href=\"/a\">Another story about the garden</a></li><li><a href=\"/b\">A second one</a></li></ul>")]
    [InlineData("<h2>Seed shops</h2><ul><li><a href=\"/a\">The north shop</a></li><li><a href=\"/b\">The south shop</a></li></ul>")]
    [InlineData("<h2>Read next</h2><p>Some words first.</p><ul><li><a href=\"/a\">The north shop</a></li></ul>")]
    [InlineData("<h2>Read next</h2><ul><li><a href=\"/a\">The north shop</a> sells seeds</li></ul>")]
    [InlineData("<h2>Read next</h2><ul><li><a href=\"#a\">The north shop</a></li></ul>")]
    [InlineData("<h2>Read next</h2><ul><li><a href=\"/a\">The north shop</a> <a href=\"/b\">The south shop</a></li></ul>")]
    [InlineData("<h2>Read next</h2><ul><li><a href=\"/a\">The north shop</a><pre>run</pre></li></ul>")]
    [InlineData("<h2>Read next</h2><ul>Loose words<li><a href=\"/a\">The north shop</a></li></ul>")]
    [InlineData("<div><a href=\"/login\">Log in to comment</a></div>")]
    [InlineData("<div><h2>Read next</h2><p><a href=\"/a\">The north shop</a> <a href=\"/b\">The south shop</a></p></div>")]
    public void Links_alone_remove_nothing(string html)
    {
        var result = Build($"<p>{Filler}</p>{html}");

        Assert.Equal(0, result.Rules[ReadingVersion.Promotions]);
        Assert.Empty(result.RemovedSentences);
    }

    [Theory]
    [InlineData("<figure class=\"wp-block-table\"><table><tr><td><a href=\"/a\">North shop</a></td><td><a href=\"/b\">South shop</a></td></tr></table></figure>", "table: North shop | South shop")]
    [InlineData("<div><p><a href=\"/raw\">View raw</a> <a href=\"/gh\">GitHub</a></p><pre>code</pre></div>", "paragraph: View raw GitHub||code: code")]
    [InlineData("<p>Compare <a href=\"/a\">the old file format</a> with <a href=\"/b\">the new file format</a>:</p>", "paragraph: Compare the old file format with the new file format:")]
    public void A_box_with_many_links_stays(string html, string blocks)
    {
        var result = Build($"<p>{Filler}</p>{html}");

        Assert.Equal(["paragraph: " + Filler, .. blocks.Split("||")], Lines(result));
    }

    [Theory]
    [InlineData("<p>Run <code role=\"button\" title=\"Click to copy\">npm install</code> and then start the app.</p>", "paragraph: Run npm install and then start the app.")]
    [InlineData("<p>Write it in <code role=\"button\" title=\"Click to copy\">python</code> or in another language.</p>", "paragraph: Write it in python or in another language.")]
    [InlineData("<h2 role=\"button\" title=\"Copy link to this section\">Move the shed</h2>", "heading: Move the shed")]
    [InlineData("<details><summary role=\"button\">How to copy a file</summary></details>", "paragraph: How to copy a file")]
    [InlineData("<div role=\"button\" aria-label=\"Copy\">Press here</div>", "paragraph: Press here")]
    [InlineData("<p><span role=\"button\" class=\"copy-code\">Press here</span></p>", "paragraph: Press here")]
    [InlineData("<ul><li><span role=\"button\" class=\"copy-code\">Copy</span></li></ul>", "item: Copy")]
    [InlineData("<div role=\"button\" class=\"copy-question\">如何复制我的数据？</div>", "paragraph: 如何复制我的数据？")]
    [InlineData("<div><p>Beans</p><span role=\"button\" class=\"copy-code\"></span></div>", "paragraph: Beans")]
    [InlineData("<div><button aria-expanded=\"false\">Copy</button><pre>run</pre></div>", "code: run")]
    [InlineData("<p>A garden in one file</p><p>1 May 2024 · 5 min read</p>", "paragraph: A garden in one file")]
    [InlineData("<h1>Planning a garden</h1><p>A garden in one file</p><p>1 May 2024 · 5 min read</p>", "paragraph: A garden in one file")]
    [InlineData("<p>A garden in one file</p><p>By Sam Field</p>", "paragraph: A garden in one file")]
    [InlineData("<p>A garden in one file</p><p>1 May 2024</p>", "paragraph: A garden in one file||paragraph: 1 May 2024")]
    [InlineData("<p>A garden in one file</p><p>All about beans</p><p>5 min read</p>", "paragraph: A garden in one file||paragraph: All about beans||paragraph: 5 min read")]
    [InlineData("<h2>Preparation time</h2><p>15 minutes</p>", "heading: Preparation time||paragraph: 15 minutes")]
    public void Words_of_the_article_near_a_copy_control_or_a_byline_stay(string html, string blocks)
    {
        var result = Build($"{html}<p>{Filler}</p>", "Planning a garden", "Sam Field");

        Assert.Equal([.. blocks.Split("||"), "paragraph: " + Filler], Lines(result));
    }

    [Fact]
    public void Without_an_author_a_date_after_a_subtitle_stays()
    {
        Assert.Equal(3, Build($"<p>A garden in one file</p><p>1 May 2024</p><p>{Filler}</p>").Version.Blocks.Count);
    }

    [Theory]
    [InlineData("<h2>Code<button aria-label=\"Copy link\">#</button></h2>")]
    [InlineData("<h2><span>Shell</span><button>Copy</button></h2>")]
    [InlineData("<table><tr><td>Shell</td><td><pre>npm i</pre></td></tr></table>")]
    [InlineData("<table><tr><th>Shell</th><td><code>abc</code><button>Copy</button></td></tr></table>")]
    [InlineData("<dl><dt>Shell</dt><dd><pre>npm i</pre></dd></dl>")]
    [InlineData("<dl><dt>Shell</dt><dd><code>abc</code><button>Copy</button></dd></dl>")]
    [InlineData("<div><code>bash</code><pre>npm i</pre></div>")]
    [InlineData("<div><table><tr><td>Shell</td></tr></table><pre>npm i</pre></div>")]
    [InlineData("<p>以下のコマンドを実行してパッケージをインストールします。</p><pre>npm i</pre>")]
    [InlineData("<p>Install</p><pre>npm i</pre>")]
    [InlineData("<div><span>API key name</span><button>Copy</button><pre>abc</pre></div>")]
    [InlineData("<div>garden.toml</div><pre>beds</pre>")]
    [InlineData("<div>output.json</div><pre>beds</pre>")]
    [InlineData("<div><span>input.txt</span><button>Copy</button><pre>beds</pre></div>")]
    [InlineData("<div>code code code code code code code</div><pre>run</pre>")]
    public void Only_a_known_word_outside_a_heading_a_list_and_a_table_is_a_label(string html)
    {
        var document = new HtmlParser().ParseDocument(html);

        ReadingVersion.Mark(document);

        Assert.All(document.QuerySelectorAll("[data-squirrel-label]"), mark => Assert.Equal("Copy", mark.TextContent));
    }

    [Theory]
    [InlineData("CODEJSON")]
    [InlineData("PROMPT")]
    [InlineData("CODEShell")]
    [InlineData("Copy code.")]
    [InlineData("bash")]
    public void A_known_word_before_a_code_block_is_out(string label)
    {
        var document = new HtmlParser().ParseDocument($"<p>{Filler}</p><div>{label}</div><pre>run</pre>");

        ReadingVersion.Mark(document);

        Assert.Equal(["paragraph: " + Filler, "code: run"], Lines(Build(document.Body!.InnerHtml)));
    }

    [Theory]
    [InlineData("<p><code>npm i<br>npm start</code></p>")]
    [InlineData("<div><code>npm i\r\nnpm start\n</code></div>")]
    [InlineData("<p> <span><code><span>npm i</span><br>npm start</code></span> <!-- end --></p>")]
    [InlineData("<ul><li><code>npm i<br>npm start</code><button>Copy</button></li></ul>")]
    public void A_block_with_only_code_is_a_code_block_and_not_in_the_words_to_read(string html)
    {
        var result = Build($"<p>{Filler}</p>{html}");

        Assert.Equal(["paragraph: " + Filler, "code: npm i\nnpm start"], Lines(result));
        Assert.Equal(Build($"<p>{Filler}</p>").Version.Words, result.Version.Words);
        Assert.Empty(result.RemovedSentences);
    }

    [Theory]
    [InlineData("<p>Run <code>npm i<br>npm start</code></p>", "paragraph: Run npm i npm start")]
    [InlineData("<p><code>npm i</code>.</p>", "paragraph: npm i.")]
    [InlineData("<p><code>npm i</code> <code>npm start</code></p>", "paragraph: npm i npm start")]
    [InlineData("<div><code>npm i</code><p>Then wait.</p></div>", "paragraph: npm i||paragraph: Then wait.")]
    [InlineData("<h2><code>npm start</code></h2>", "heading: npm start")]
    [InlineData("<table><tr><td><code>npm i</code></td><td>first</td></tr></table>", "table: npm i | first")]
    [InlineData("<p><kbd>Ctrl C</kbd></p>", "paragraph: Ctrl C")]
    [InlineData("<figure><figcaption><code>npm start</code></figcaption></figure>", "caption: npm start")]
    public void Code_that_is_not_all_of_its_block_stays_in_its_sentence(string html, string blocks)
    {
        var result = Build($"<p>{Filler}</p>{html}");

        Assert.Equal(["paragraph: " + Filler, .. blocks.Split("||")], Lines(result));
    }

    [Theory]
    [InlineData("bash<pre>run</pre>")]
    [InlineData("<div>\n CODEJSON \n<pre>run</pre></div>")]
    [InlineData("<div>bash<!-- a comment --><pre>run</pre></div>")]
    [InlineData("<div>bash<div><pre>run</pre></div></div>")]
    [InlineData("<div><p>" + Filler + "</p>bash<pre>run</pre></div>")]
    [InlineData("<div><!-- a comment --><span>bash</span><pre>run</pre></div>")]
    public void A_bare_label_before_a_code_block_is_out(string html)
    {
        var document = new HtmlParser().ParseDocument($"<p>{Filler}</p>{html}");

        ReadingVersion.Mark(document);
        var result = Build(document.Body!.InnerHtml);

        Assert.DoesNotContain(result.Version.Blocks, b => b.Text is "bash" or "CODEJSON");
        Assert.Equal("code: run", Lines(result)[^1]);
        Assert.Equal(1, result.Rules[ReadingVersion.CodeLabels]);
    }

    [Theory]
    [InlineData("<div>Install<pre>run</pre></div>")]
    [InlineData("<div>Then start your <b>own</b> shell<pre>run</pre></div>")]
    [InlineData("<div><em>Then start your</em><!-- a comment -->shell<pre>run</pre></div>")]
    [InlineData("<div>Then start your <!-- a comment --><span>shell</span><pre>run</pre></div>")]
    [InlineData("<ul><li>bash<pre>run</pre></li></ul>")]
    public void A_bare_word_that_is_no_label_stays_before_a_code_block(string html)
    {
        var document = new HtmlParser().ParseDocument(html);

        Assert.Equal(0, ReadingVersion.Mark(document));
    }

    [Theory]
    [InlineData("<button>Copy</button>", 0)]
    [InlineData("<div><span>Shell</span><i></i><i></i><i></i><i></i><i></i><i></i><i></i><button>Copy</button></div>", 0)]
    [InlineData("<div><div><div><div><pre>run</pre></div></div></div></div>", 0)]
    [InlineData("<div><span>Shell</span><button>Copy</button><button>Copy</button></div>", 1)]
    [InlineData("<div>Shell</div><!-- a comment --><pre>run</pre>", 1)]
    [InlineData("<div><span>Shell</span> <span>code</span></div><pre>run</pre>", 1)]
    public void A_label_is_marked_once_and_only_near_its_code_block(string html, int labels)
    {
        var document = new HtmlParser().ParseDocument(html);

        ReadingVersion.Mark(document);

        Assert.Equal(labels, document.QuerySelectorAll("[data-squirrel-label]").Count(mark => mark.TextContent == "Shell"));
    }

    [Theory]
    [InlineData("<ul><li>Read more <a href=\"/a\">here</a></li></ul>")]
    [InlineData("<dl><dt>Read more <a href=\"/a\">here</a></dt></dl>")]
    [InlineData("<dl><dd>Read more <a href=\"/a\">here</a></dd></dl>")]
    [InlineData("<table><tr><td>Read more <a href=\"/a\">here</a></td><td><p>x</p></td></tr></table>")]
    [InlineData("<table><tr><th>Read more <a href=\"/a\">here</a></th><td><p>x</p></td></tr></table>")]
    [InlineData("<h3>Read more <a href=\"/a\">here</a></h3>")]
    public void A_heading_a_list_item_or_a_cell_with_a_link_stays(string html)
    {
        var result = Build($"<p>{Filler}</p>{html}");

        Assert.Contains(result.Version.Blocks, b => b.Text == "Read more here");
    }

    [Fact]
    public void A_long_block_with_a_button_in_a_small_box_stays()
    {
        var result = Build($"<p>{Filler} Sign up for news. <span>Now <input></span></p>");

        Assert.Equal(["paragraph: " + Filler + " Sign up for news. Now"], Lines(result));
    }

    [Fact]
    public void Keys_samples_and_the_captions_of_a_large_table_are_kept()
    {
        var result = Build($"<p>{Filler} Press <kbd>Ctrl[1]</kbd> for <samp>ok[2]</samp>.</p><code><pre>run</pre></code><pre></pre><table><caption>Beds</caption><tr><td><p>North</p></td></tr></table>");

        Assert.Equal(["paragraph: " + Filler + " Press Ctrl[1] for ok[2].", "code: run", "caption: Beds", "paragraph: North"], Lines(result));
    }

    [Theory]
    [InlineData("<sup></sup>", "x")]
    [InlineData("<sup>[a]</sup>", "x[a]")]
    [InlineData("<sup>[1234]</sup>", "x[1234]")]
    [InlineData("<sup>2</sup>", "x2")]
    [InlineData("<sup>[2]</sup>", "x")]
    public void Only_a_number_of_a_footnote_is_a_footnote_mark(string sup, string word)
    {
        var result = Build($"<p>{Filler} See x{sup}.</p>");

        Assert.Equal(["paragraph: " + Filler + $" See {word}."], Lines(result));
    }

    [Theory]
    [InlineData("By")]
    [InlineData("Door")]
    public void A_line_with_a_long_name_of_the_author_is_out_at_the_start(string by)
    {
        const string Author = "The garden club of the north side";

        var result = Build($"<p>{by} {Author}</p><p>{Filler}</p>", author: Author);

        Assert.Equal(["paragraph: " + Filler], Lines(result));
    }

    [Theory]
    [InlineData("<blockquote>3 March 2026</blockquote>")]
    [InlineData("<p>On 3 March 2026 the town council of the north side met about the seeds again</p>")]
    public void A_quote_and_a_long_line_with_a_date_are_no_byline(string line)
    {
        Assert.Equal(2, Build($"{line}<p>{Filler}</p>").Version.Blocks.Count);
    }

    [Fact]
    public void Code_in_a_table_cell_keeps_its_brackets()
    {
        var result = Build($"<p>{Filler}</p><table><tr><td><code>args[0]</code></td><td><samp>v[1]<sup>[2]</sup></samp></td><td>first[3]</td></tr></table>");

        Assert.Equal("table: args[0] | v[1][2] | first", Lines(result)[1]);
        Assert.Equal(1, result.Rules[ReadingVersion.FootnoteMarks]);
    }

    [Theory]
    [InlineData("checkbox")]
    [InlineData("radio")]
    public void A_box_of_a_task_list_asks_nothing(string type)
    {
        var result = Build($"<p>{Filler}</p><ul><li><input type=\"{type}\" disabled> Sign up for an API key.</li></ul>");

        Assert.Equal("item: Sign up for an API key.", Lines(result)[1]);
    }

    [Theory]
    [InlineData("<p>The value <math><mi>x</mi><mo>=</mo><mn>5</mn></math> is small.</p>", "paragraph: The value x=5 is small.")]
    [InlineData("<p>An <tt>old</tt> <strike>new</strike> <garden-bed>bed</garden-bed> <ruby>here</ruby>.</p>", "paragraph: An old new bed here.")]
    public void An_element_of_a_sentence_does_not_cut_it(string html, string block)
    {
        Assert.Equal(["paragraph: " + Filler, block], Lines(Build($"<p>{Filler}</p>{html}")));
    }

    [Theory]
    [InlineData("<p>The town votes on the new budget on 12 May 2026</p>")]
    [InlineData("<p>By the river we planted all of our early beans</p>")]
    public void A_line_with_many_words_beside_a_date_stays_at_the_start(string line)
    {
        Assert.Equal(2, Build($"{line}<p>{Filler}</p>").Version.Blocks.Count);
    }

    [Fact]
    public void A_sentence_with_full_width_marks_that_goes_is_counted()
    {
        var result = Build($"<p>{Filler}</p><aside><p>これは 一つ 目の 長い 文です。これは 二つ 目の 長い 文です！</p></aside>");

        Assert.Equal(["これは 一つ 目の 長い 文です。", "これは 二つ 目の 長い 文です！"], result.RemovedSentences);
    }

    [Fact]
    public void A_short_code_block_before_another_is_not_its_label()
    {
        var document = new HtmlParser().ParseDocument($"<p>{Filler}</p><pre><code>npm start</code></pre><pre><code>Listening on 3000</code></pre>");

        Assert.Equal(0, ReadingVersion.Mark(document));
        Assert.Equal(["paragraph: " + Filler, "code: npm start", "code: Listening on 3000"], Lines(Build(document.Body!.InnerHtml)));
    }

    [Theory]
    [InlineData("<div><pre><span>npm start</span><button>Copy</button></pre></div>")]
    [InlineData("<pre><div><span>npm start</span><button>Copy</button></div></pre>")]
    [InlineData("<div><pre class=\"copy\">copy it</pre></div>")]
    [InlineData("<div><code><span>Shell</span><button>Copy</button></code></div>")]
    public void Text_of_a_code_block_is_never_a_label(string html)
    {
        var document = new HtmlParser().ParseDocument(html);

        ReadingVersion.Mark(document);

        Assert.All(document.QuerySelectorAll("[data-squirrel-label]"), mark => Assert.Equal("Copy", mark.TextContent));
    }

    [Fact]
    public void A_code_block_with_br_keeps_its_lines()
    {
        var result = Build($"<p>{Filler}</p><pre><code><span>npm install<br></span><span>npm start<br></span></code></pre>");

        Assert.Equal("code: npm install\nnpm start", Lines(result)[1]);
    }

    [Fact]
    public void A_list_item_is_never_a_byline()
    {
        var result = Build($"<ul><li>3 March 2026: the seeds arrive</li><li>4 March 2026</li></ul><p>{Filler}</p>");

        Assert.Equal(["item: 3 March 2026: the seeds arrive", "item: 4 March 2026", "paragraph: " + Filler], Lines(result));
    }

    [Fact]
    public void The_sentences_that_a_rule_takes_out_are_counted()
    {
        var result = Build($"<p>{Filler}<sup><a href=\"#n\">1</a></sup></p><aside><p>This side remark is gone now.</p></aside><p>Follow us on every network. <input></p>");

        Assert.Equal(["This side remark is gone now.", "Follow us on every network."], result.RemovedSentences);
        Assert.Equal(2, result.Summary()["removedSentences"]!.GetValue<int>());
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
    public void A_block_directly_after_the_same_block_is_read_once()
    {
        const string Twice = "People bring back more seeds than they borrow.";

        var result = Build($"<p>{Filler}</p><p>{Twice}</p><p>{Twice}</p><pre>run it now please twice</pre><pre>run it now please twice</pre><p>Example</p><p>Example</p>");

        Assert.Equal(["paragraph: " + Filler, "paragraph: " + Twice, "code: run it now please twice", "code: run it now please twice", "paragraph: Example", "paragraph: Example"], Lines(result));
        Assert.Equal(1, result.Rules[ReadingVersion.HeaderAndRepeats]);
    }

    [Fact]
    public void A_sentence_that_comes_back_later_stays()
    {
        const string Lead = "Then run the following command:";

        var result = Build($"<p>{Filler}</p><p>{Lead}</p><pre>a</pre><p>{Lead}</p><pre>b</pre><p>{Lead}</p><pre>c</pre>");

        Assert.Equal(3, Lines(result).Count(l => l == "paragraph: " + Lead));
        Assert.Equal(0, result.Rules[ReadingVersion.HeaderAndRepeats]);
    }

    [Fact]
    public void The_same_step_in_two_lists_stays()
    {
        const string Step = "Click Save to store the settings.";

        var result = Build($"<p>{Filler}</p><ol><li>Open the first of the two pages.</li><li>{Step}</li></ol><p>{Filler}</p><ol><li>Open the second of the two pages.</li><li>{Step}</li></ol>");

        Assert.Equal(2, Lines(result).Count(l => l == "item: " + Step));
        Assert.Equal(0, result.Rules[ReadingVersion.HeaderAndRepeats]);
    }

    [Theory]
    [InlineData("td")]
    [InlineData("th")]
    public void Equal_cells_beside_each_other_stay(string cell)
    {
        const string Value = "Water it twice a week.";

        var result = Build($"<p>{Filler}</p><table><tr><{cell}><p>{Value}</p></{cell}><{cell}><p>{Value}</p></{cell}></tr></table>");

        Assert.Equal(["paragraph: " + Filler, "paragraph: " + Value, "paragraph: " + Value], Lines(result));
        Assert.Equal(0, result.Rules[ReadingVersion.HeaderAndRepeats]);
    }

    [Fact]
    public void A_pull_quote_is_out_and_a_quote_of_its_own_stays()
    {
        const string Pulled = "people bring back more seeds than they borrow";
        const string Own = "A garden is never finished, it only changes.";

        var result = Build($"<blockquote>{Pulled}</blockquote><p>{Filler}</p><p>Every year {Pulled}, she says.</p><blockquote>{Own}</blockquote>");

        Assert.Equal(["paragraph: " + Filler, "paragraph: Every year " + Pulled + ", she says.", "quote: " + Own], Lines(result));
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
        var document = new HtmlParser().ParseDocument("<div>Copy <em>code</em><pre>npm i foo</pre></div>");

        ReadingVersion.Mark(document);

        Assert.Equal(["Copy ", "code"], document.QuerySelectorAll("[data-squirrel-label]").Select(mark => mark.TextContent));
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
    [InlineData("<div><h3>Sign up for updates</h3><form><input></form></div>")]
    [InlineData("<div><p>Sign up for updates</p><form><input><button>Go</button></form></div>")]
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
    [InlineData("<p>4 min</p>", 2)]
    [InlineData("<p>Sam · 4 min</p>", 2)]
    [InlineData("<p>4 min read</p>", 1)]
    [InlineData("<p>Sam · 4 min lezen</p>", 1)]
    [InlineData("<p>Leestijd: 4 minuten</p>", 1)]
    public void Only_a_reading_time_is_a_byline(string line, int blocks)
    {
        Assert.Equal(blocks, Build($"{line}<p>{Filler}</p>", author: "Sam").Version.Blocks.Count);
    }

    [Theory]
    [InlineData("<ol><li><p>Sign in</p></li></ol>", "item: Sign in")]
    [InlineData("<dl><dt>Share</dt></dl>", "item: Share")]
    [InlineData("<dl><dd><div>Follow</div></dd></dl>", "item: Follow")]
    [InlineData("<ul><li><p>Read more <a href=\"/next\">here</a></p></li></ul>", "item: Read more here")]
    [InlineData("<table><tr><td><p>Read more <a href=\"/next\">here</a></p></td></tr></table>", "paragraph: Read more here")]
    public void A_short_line_or_a_link_in_a_list_item_a_term_or_a_cell_stays(string html, string line)
    {
        var result = Build($"<p>{Filler}</p>{html}");

        Assert.Equal(["paragraph: " + Filler, line], Lines(result));
    }

    [Fact]
    public void A_table_of_contents_takes_no_heading_away()
    {
        const string Name = "How to plan your garden beds";

        var result = Build($"<ul><li><a href=\"#beds\">{Name}</a></li></ul><p>{Filler}</p><h2 id=\"beds\">{Name}</h2><h2>{Name}</h2>");

        Assert.Equal(["item: " + Name, "paragraph: " + Filler, "heading: " + Name, "heading: " + Name], Lines(result));
    }

    [Theory]
    [InlineData("<table><tr><td>North<br>South</td><td>41</td></tr></table>", "table: North South | 41")]
    [InlineData("<table><tr><td><div>41 mm</div><div>April</div></td><td>x</td></tr></table>", "table: 41 mm April | x")]
    [InlineData("<figure><figcaption>A gauge.<br><!-- by -->Photo: <em>Sam</em>[1]</figcaption></figure>", "caption: A gauge. Photo: Sam")]
    public void A_line_break_or_a_block_in_a_cell_or_a_caption_is_a_space(string html, string line)
    {
        var result = Build($"<p>{Filler}</p>{html}");

        Assert.Equal(["paragraph: " + Filler, line], Lines(result));
    }

    [Fact]
    public void A_line_break_in_a_table_caption_is_a_space()
    {
        var result = Build($"<p>{Filler}</p><table><caption>Rain<br>by month</caption><tr><td>41</td><td>42</td></tr></table>");

        Assert.Equal(["paragraph: " + Filler, "caption: Rain by month", "table: 41 | 42"], Lines(result));
    }

    [Theory]
    [InlineData("<input type=\"checkbox\">")]
    [InlineData("<input type=\"submit\">")]
    [InlineData("<input type=\"date\">")]
    [InlineData("<select><option>One</option></select>")]
    [InlineData("<button>Go</button>")]
    [InlineData("<span role=\"button\">Go</span>")]
    [InlineData("<form><button>Go</button></form>")]
    public void A_control_in_which_no_person_types_asks_nothing(string control)
    {
        var result = Build($"<p>{Filler}</p><div><p>Sign up for updates</p>{control}</div>");

        Assert.Equal("paragraph: Sign up for updates", Lines(result)[1]);
    }

    [Theory]
    [InlineData("<div><button aria-expanded=\"false\">Why?</button><p>So it is.</p></div>", "H3")]
    [InlineData("<h4><button>Why?</button></h4> <!-- answer --> <p>So it is.</p>", "H4")]
    [InlineData("<div><h2><button><span>Why?</span></button> +</h2></div><div><p>So it is.</p></div>", "H2")]
    [InlineData("<details><summary><button>Why?</button></summary>So it is.</details>", "H3")]
    [InlineData("<div><span></span><button aria-expanded=\"true\">Why?</button><div>So it is.</div></div>", "H3")]
    public void A_button_above_a_block_of_text_is_its_heading(string html, string heading)
    {
        var document = new HtmlParser().ParseDocument(html);

        Assert.Equal(1, ReadingVersion.Mark(document));
        Assert.Equal(heading, document.QuerySelector("h2,h3,h4")!.TagName);
        Assert.StartsWith("Why?", document.QuerySelector("h2,h3,h4")!.TextContent);
        Assert.Null(document.QuerySelector(heading == "H3" ? "button" : "h2 button,h4 button"));
    }

    [Theory]
    [InlineData("<div><button>Why?</button><p>So it is.</p></div>")]
    [InlineData("<div><button aria-expanded=\"false\"><img></button><p>So it is.</p></div>")]
    [InlineData("<div><h2><button aria-label=\"Copy code\">Why</button></h2><p>So it is.</p></div>")]
    [InlineData("<h2>Set it up <button>?</button> now</h2><p>So it is.</p>")]
    [InlineData("<div><button aria-expanded=\"false\">Why?</button></div>")]
    [InlineData("<div><button aria-expanded=\"false\">Why?</button> and so on</div>")]
    [InlineData("<div><button aria-expanded=\"false\">Why?</button><span>and so on</span></div>")]
    [InlineData("<div>Ask <button aria-expanded=\"false\">why</button><p>So it is.</p></div>")]
    [InlineData("<div><em>Ask</em><button aria-expanded=\"false\">why</button><p>So it is.</p></div>")]
    [InlineData("<p>Press <button aria-expanded=\"false\">i</button></p><p>So it is.</p>")]
    [InlineData("<div><button aria-expanded=\"false\">Why?</button><div></div></div>")]
    public void A_button_that_opens_no_block_of_text_is_no_heading(string html)
    {
        var document = new HtmlParser().ParseDocument(html);

        Assert.Equal(0, ReadingVersion.Mark(document));
        Assert.Null(document.QuerySelector("h3"));
    }

    [Fact]
    public void A_page_that_is_itself_a_control_is_marked_without_an_error()
    {
        var document = new HtmlParser().ParseDocument("<html role=\"form\"><body><p>Sign up for updates</p></body></html>");
        var button = new HtmlParser().ParseDocument("<html role=\"button\"><body><p>Sign up for updates</p></body></html>");

        Assert.Equal(0, ReadingVersion.Mark(document));
        Assert.Equal(0, ReadingVersion.Mark(button));
    }

    [Theory]
    [InlineData("<p>Read more <a href=\"/a\">here</a></p>", 0)]
    [InlineData("<p>Read more: <a href=\"/a\">the <em>beekeepers</em></a> »</p>", 0)]
    [InlineData("<p>Read more about <a href=\"/a\"><img></a></p>", 1)]
    [InlineData("<p>Read more about <a href=\"/a\">closures</a> first</p>", 1)]
    public void A_line_for_other_articles_ends_with_its_link(string html, int blocks)
    {
        Assert.Equal(1 + blocks, Build($"<p>{Filler}</p>{html}").Version.Blocks.Count);
    }

    [Theory]
    [InlineData("<p>Written by Sam Field, published 3rd March 2026 at 10:00</p>", 2)]
    [InlineData("<p>Written by Sam Field | published 3rd March 2026, 10:00 am · 4 min read</p>", 1)]
    [InlineData("<p>Geschreven door Sam Field · bijgewerkt op 3 mei 2026 · leestijd: 4 min</p>", 1)]
    [InlineData("<p>Updated on Mar. 3rd, 2026</p>", 1)]
    [InlineData("<p>3/3/2026</p>", 1)]
    [InlineData("<p>Published on</p>", 2)]
    [InlineData("<p>12 decks 2026</p>", 2)]
    public void A_byline_has_nothing_but_the_author_the_date_and_the_reading_time(string line, int blocks)
    {
        Assert.Equal(blocks, Build($"{line}<p>{Filler}</p>", author: "Sam Field").Version.Blocks.Count);
    }

    [Theory]
    [InlineData("<pre><div>a</div><div><span>b</span></div></pre>", "code: a\nb")]
    [InlineData("<pre><div>a\n</div><!-- next --><div>b</div></pre>", "code: a\nb")]
    [InlineData("<pre>a<div>b</div>c</pre>", "code: a\nb\nc")]
    public void A_block_element_in_a_code_block_is_a_line_of_its_own(string html, string block)
    {
        Assert.Equal(block, Lines(Build($"<p>{Filler}</p>{html}"))[1]);
    }

    [Fact]
    public void The_work_for_many_code_blocks_grows_with_their_number()
    {
        CodeBlocks(10);
        var few = CodeBlocks(375);
        var many = CodeBlocks(1500);

        Assert.Equal(3000, many.Blocks);
        Assert.True(many.Allocated < 8 * few.Allocated, $"{few.Allocated} bytes for 750 code blocks, {many.Allocated} bytes for 3000");
    }

    // Counts the bytes that this thread allocates, not the time: other work on the computer does not change them.
    private static (int Blocks, long Allocated) CodeBlocks(int pairs)
    {
        var html = "<article>" + string.Concat(Enumerable.Repeat("<div><button>Copy</button><pre>run</pre></div>\n<div><span>Shell</span></div><pre>run</pre>\n", pairs)) + "</article>";
        var document = new HtmlParser().ParseDocument(html);
        var before = GC.GetAllocatedBytesForCurrentThread();

        ReadingVersion.Mark(document);
        var result = Build(document.Body!.InnerHtml);

        var allocated = GC.GetAllocatedBytesForCurrentThread() - before;
        return (result.Version.Blocks.Count(b => b.Kind == "code"), allocated);
    }
}
