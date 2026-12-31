using System.Text.Json;
using Microsoft.Extensions.Time.Testing;
using Squirrel.Core;
using Squirrel.Pipeline;

namespace Squirrel.Tests;

/// <summary>The reading version of whole pages (tests/fixtures/reading), through the extract step.</summary>
public class ReadingPageTests
{
    private const string Garden = "The garden planner keeps every bed in one small file, so a whole season fits on a single screen. You can read it on the train and change it in the shed without any account.";
    private const string Beds = "Each bed has a name, a size and a list of plants, and the planner warns you when two neighbours compete for light. That warning saved my tomatoes twice last summer.";
    private const string Rebuilt = "I rebuilt the old spreadsheet because it lost rows whenever two people edited it at once. The new format is plain text, which means that a mistake is easy to find and easy to undo.";

    public static string Page(string name) => File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "fixtures", "reading", name + ".html"));

    private static async Task<(Reading Reading, JsonElement Result, string Text)> ExtractAsync(string name)
    {
        var context = new PipelineContext(Items.New("a")) { Page = new FetchedPage(new Uri("https://example.com/post"), "text/html", Page(name)) };
        var outcome = await new ReadabilityExtract(new ExtractOptions()).RunAsync(context, CancellationToken.None);
        Assert.Equal(StepStatus.Done, outcome.Status);
        return (JsonSerializer.Deserialize<Reading>(context.Get(Artifacts.Reading)!, SquirrelJson.Options)!,
            JsonSerializer.SerializeToElement(outcome.Result).GetProperty("reading"), context.Text!);
    }

    private static string[] Lines(Reading reading) => reading.Blocks.Select(b => $"{b.Kind}{b.Level}: {b.Text}").ToArray();

    private static string Counts(JsonElement result) => string.Join(' ', result.GetProperty("rules").EnumerateObject().Select(r => $"{r.Name}={r.Value}"));

    [Fact]
    public async Task A_blog_with_copy_buttons_keeps_every_sentence_and_no_label_or_code_in_the_words_to_read()
    {
        var (reading, result, text) = await ExtractAsync("blog-copy-buttons");

        Assert.Equal(
            [
                "paragraph: " + Garden,
                "heading2: Install the planner",
                "paragraph: " + Beds,
                "code: tool install garden-planner\ngarden init --beds 4",
                "paragraph: " + Rebuilt + " Run garden check after each change.",
                "code: Plan four beds for a small city garden.",
                "paragraph: The file below is the whole configuration of my own garden, so you can start from it and remove what you do not grow.",
                "code: { \"beds\": 4, \"frost\": \"April\" }",
                "code: 4 beds planned, 0 warnings",
                "paragraph: Then run it again:",
                "code: garden check",
                "paragraph: " + Garden.Replace("garden planner", "finished tool", StringComparison.Ordinal),
            ],
            Lines(reading));
        Assert.Equal("controls=0 codeLabels=4 promotions=0 headerAndRepeats=0 setApart=5 footnoteMarks=0", Counts(result));
        Assert.Equal((173, 173, 12, false), (reading.Words, result.GetProperty("words").GetInt32(), result.GetProperty("blocks").GetInt32(), result.GetProperty("rough").GetBoolean()));
        Assert.Equal((2, "en", "Planning a garden with a text file", false), (reading.Version, reading.Language, reading.Title, reading.Rough));
        Assert.Contains("CODEJSON", text);
        Assert.Contains("PROMPT", text);
    }

    [Theory]
    [InlineData("newsletter", "controls=0 codeLabels=0 promotions=1 headerAndRepeats=0 setApart=0 footnoteMarks=0",
        "paragraph: " + Garden, "paragraph: One letter each month, with seeds and stories.", "paragraph: " + Beds, "paragraph: Share this post with a friend who gardens.", "paragraph: " + Rebuilt,
        "paragraph: Follow us on every network that you use.", "paragraph: Sign in to read the comments of members.", "paragraph: We use cookies to count our visitors.",
        "paragraph: The paper notebook keeps every bed in one small file, so a whole season fits on a single screen. You can read it on the train and change it in the shed without any account.")]
    [InlineData("news-related", "controls=0 codeLabels=0 promotions=1 headerAndRepeats=2 setApart=0 footnoteMarks=0",
        "paragraph: " + Garden, "quote: People bring back more seeds than they borrow, and that surprised all of us.", "paragraph: " + Beds, "paragraph: " + Rebuilt)]
    [InlineData("footnotes-tables", "controls=0 codeLabels=0 promotions=0 headerAndRepeats=0 setApart=3 footnoteMarks=3",
        "paragraph: " + Garden, "paragraph: " + Beds + " The gauges agree within two millimetres. The list stays in values[0] of the script.",
        "caption: Rain per gauge in April", "table: Gauge | Millimetres\nNorth | 41\nSouth | 39\nEast | 40", "caption: A gauge made from a lemonade bottle.",
        "paragraph: " + Rebuilt, "heading2: Notes", "item: The planner is a small script of my own.", "item: Readings were taken at eight in the morning.")]
    [InlineData("dutch", "controls=0 codeLabels=0 promotions=0 headerAndRepeats=1 setApart=1 footnoteMarks=0",
        "paragraph: De tuinplanner bewaart elk bed in een klein bestand, zodat een heel seizoen op een enkel scherm past. Je leest het in de trein en past het aan in de schuur zonder account.",
        "heading3: Onze nieuwsbrief", "paragraph: Meld je aan voor een brief per maand.",
        "paragraph: Elk bed heeft een naam, een maat en een lijst met planten, en de planner waarschuwt als twee buren om licht vechten. Die waarschuwing redde vorige zomer mijn tomaten.",
        "paragraph: Deel dit artikel met een vriend die ook tuiniert.",
        "paragraph: Ik heb het oude rekenblad vervangen omdat er regels verdwenen als twee mensen het tegelijk bewerkten. Het nieuwe formaat is platte tekst, dus een fout is snel gevonden.",
        "paragraph: Voorbeeld", "code: tuin start --bedden 4")]
    [InlineData("br-only", "controls=0 codeLabels=0 promotions=0 headerAndRepeats=0 setApart=0 footnoteMarks=0",
        "paragraph: " + Garden, "paragraph: " + Beds, "paragraph: " + Rebuilt, "paragraph: Warm greetings from the shed.")]
    [InlineData("list", "controls=0 codeLabels=0 promotions=0 headerAndRepeats=0 setApart=0 footnoteMarks=0",
        "paragraph: This is the whole list, in the order in which I reach for the tools on a normal Saturday.",
        "item: Dibber: a pointed stick that makes a hole of the same depth for every bulb. Details",
        "item: Hori knife: cuts roots, measures depth and opens bags of soil. Details",
        "item: Soil sieve: keeps stones out of the seed trays in early spring. Details",
        "item: Watering can: a fine rose does not wash small seeds away. Details",
        "item: Twine: ties beans to canes without cutting into the stem. Details",
        "item: Kneeling mat: saves the knees during a long afternoon of weeding. Details",
        "item: Labels: without them every seedling looks like every other seedling. Details",
        "paragraph: Nothing else in my shed earns its place as well as these seven do.")]
    public async Task A_page_gives_its_blocks_and_the_counts_of_the_rules(string name, string counts, params string[] blocks)
    {
        var (reading, result, _) = await ExtractAsync(name);

        Assert.Equal(blocks, Lines(reading));
        Assert.Equal(counts, Counts(result));
    }

    [Fact]
    public async Task A_box_with_a_form_that_Readability_drops_still_asks()
    {
        var page = Page("list").Replace("<p>Nothing else", "<div><h3>Sign up for updates</h3><p>One letter each month.</p><form><input><button>Go</button></form></div><p>Nothing else", StringComparison.Ordinal);
        var context = new PipelineContext(Items.New("a")) { Page = new FetchedPage(new Uri("https://example.com/post"), "text/html", page) };

        await new ReadabilityExtract(new ExtractOptions()).RunAsync(context, CancellationToken.None);

        var reading = context.Get(Artifacts.Reading)!;
        Assert.Contains("Nothing else in my shed", reading);
        Assert.DoesNotContain("Sign up for updates", reading);
    }

    [Fact]
    public async Task No_rule_takes_a_sentence_out_of_a_test_page()
    {
        var removed = new List<string>();
        foreach (var file in Directory.GetFiles(Path.Combine(AppContext.BaseDirectory, "fixtures", "reading"), "*.html").Order(StringComparer.Ordinal))
        {
            var name = Path.GetFileNameWithoutExtension(file);
            var context = new PipelineContext(Items.New("a")) { Page = new FetchedPage(new Uri("https://example.com/post"), "text/html", Page(name)) };
            ReadingResult? made = null;
            var extract = new ReadabilityExtract(new ExtractOptions()) { Read = (page, article, title, language, text) => made = ReadingVersion.Make(page, article, title, language, text) };

            var outcome = await extract.RunAsync(context, CancellationToken.None);

            Assert.Equal(made!.RemovedSentences.Count, JsonSerializer.SerializeToElement(outcome.Result).GetProperty("reading").GetProperty("removedSentences").GetInt32());
            removed.AddRange(made.RemovedSentences.Select(sentence => $"{name}: {sentence}"));
        }

        Assert.Empty(removed);
    }

    [Theory]
    [InlineData("<ul><li>Sign in to the Azure portal and open your resource group. <button aria-label=\"Expand image\"><img src=\"/a.png\"></button></li></ul>", "item: Sign in to the Azure portal and open your resource group.")]
    [InlineData("<p>You sign in with a passkey<button aria-label=\"More info\">i</button> and never type a password again.</p>", "paragraph: You sign in with a passkey and never type a password again.")]
    [InlineData("<div><button aria-expanded=\"false\">How do I move my data?</button><p>Log in to the old account, and export it.</p></div>", "heading3: How do I move my data?", "paragraph: Log in to the old account, and export it.")]
    [InlineData("<div><h2><button>How do I move my data?</button></h2><div><p>Log in to the old account, and export it.</p></div></div>", "heading2: How do I move my data?", "paragraph: Log in to the old account, and export it.")]
    [InlineData("<details><summary><button>How do I move my data?</button></summary><p>Log in to the old account, and export it.</p></details>", "heading3: How do I move my data?", "paragraph: Log in to the old account, and export it.")]
    [InlineData("<div><p>Volg ons voor meer. <button>Go</button></p></div>", "paragraph: Volg ons voor meer.")]
    [InlineData("<div><p>Sign up for updates <span role=\"button\">Go</span></p></div>", "paragraph: Sign up for updates Go")]
    [InlineData("<p>By then, she said, “it was over.”</p>", "paragraph: By then, she said, “it was over.”")]
    [InlineData("<p>By the shores of Gitche Gumee,<br>By the shining Big-Sea-Water,</p>", "paragraph: By the shores of Gitche Gumee,", "paragraph: By the shining Big-Sea-Water,")]
    [InlineData("<p><b>2 May 2024</b> – The first server goes down</p>", "paragraph: 2 May 2024 – The first server goes down")]
    [InlineData("<ul><li>1 May 2024 – Beta release</li></ul>", "item: 1 May 2024 – Beta release")]
    [InlineData("<p>Before<code><br>a = 1<br>b = 2<br></code>after it.</p>", "paragraph: Before a = 1 b = 2 after it.")]
    [InlineData("<p>Read more about <a href=\"/c\">closures</a> before you go on.</p>", "paragraph: Read more about closures before you go on.")]
    [InlineData("<pre><div>npm install</div><div>npm start</div></pre>", "code: npm install\nnpm start")]
    [InlineData("<table><tr><td><p>North side</p></td></tr><tr><td>South side</td></tr></table>", "paragraph: North side", "paragraph: South side")]
    [InlineData("<section><p>Install it with <a href=\"/npm\">npm</a>:</p><div><button>Copy</button><pre>npm i x</pre></div></section>", "paragraph: Install it with npm:", "code: npm i x")]
    [InlineData("<ul><li>Install <code>foo</code> <button>Copy</button></li></ul>", "item: Install foo")]
    [InlineData("<ol><li>Log in to the server.</li><li>Run the installer.</li></ol>", "item: Log in to the server.", "item: Run the installer.")]
    [InlineData("<h2>Log in to your server</h2>", "heading2: Log in to your server")]
    [InlineData("<p>I learned more from this project than from any book.</p>", "paragraph: I learned more from this project than from any book.")]
    [InlineData("<div class=\"highlight\"><pre># Log in to Azure\naz login</pre></div>", "code: # Log in to Azure\naz login")]
    [InlineData("<h2>First part<br>second part</h2>", "heading2: First part second part")]
    [InlineData("<ol><li><p>Install the package</p><pre>npm i x</pre></li></ol>", "item: Install the package", "code: npm i x")]
    [InlineData("<ul><li>Install <code>foo</code><pre>npm i foo</pre></li></ul>", "item: Install foo", "code: npm i foo")]
    [InlineData("<p>All three services share this database, so you need a lock.</p>", "paragraph: All three services share this database, so you need a lock.")]
    [InlineData("<h2>How to share this file</h2>", "heading2: How to share this file")]
    [InlineData("<ul><li>Share this file with them</li><li>Open the file</li></ul>", "item: Share this file with them", "item: Open the file")]
    [InlineData("<pre><code>npm start</code></pre><pre><code>Listening on 3000</code></pre>", "code: npm start", "code: Listening on 3000")]
    [InlineData("<p>Ik lees ook graag boeken over tuinen.</p>", "paragraph: Ik lees ook graag boeken over tuinen.")]
    [InlineData("<p>I read next to nothing about it.</p>", "paragraph: I read next to nothing about it.")]
    [InlineData("<ul><li>Log in to continue the setup.</li></ul>", "item: Log in to continue the setup.")]
    [InlineData("<p>We use cookies to store the session token.</p>", "paragraph: We use cookies to store the session token.")]
    [InlineData("<h2>Install the planner<button aria-label=\"Copy link\">#</button></h2>", "heading2: Install the planner")]
    [InlineData("<table><tr><td>Install</td><td><pre>npm i</pre></td></tr></table>", "paragraph: Install", "code: npm i")]
    [InlineData("<dl><dt>Install</dt><dd><pre>npm i</pre></dd></dl>", "item: Install", "code: npm i")]
    [InlineData("<table><tr><td>API key name</td><td><code>abc</code><button>Copy</button></td></tr></table>", "table: API key name | abc")]
    [InlineData("<p>以下のコマンドを実行してパッケージをインストールします。</p><pre>npm i</pre>", "paragraph: 以下のコマンドを実行してパッケージをインストールします。", "code: npm i")]
    [InlineData("<table><tr><td><code>args[0]</code></td><td>first</td></tr></table>", "table: args[0] | first")]
    [InlineData("<ol><li><p>Sign in</p></li><li><p>Open the settings.</p></li></ol>", "item: Sign in", "item: Open the settings.")]
    [InlineData("<dl><dt>Share</dt><dd>Sends the file to a friend.</dd></dl>", "item: Share", "item: Sends the file to a friend.")]
    [InlineData("<ul><li><a href=\"#beds\">How to plan your garden beds</a></li></ul><h2 id=\"beds\">How to plan your garden beds</h2>", "item: How to plan your garden beds", "heading2: How to plan your garden beds")]
    [InlineData("<table><tr><td>North<br>South</td><td>41</td></tr></table>", "table: North South | 41")]
    [InlineData("<figure><img src=\"/g.png\"><figcaption>A gauge.<br>Photo: Sam</figcaption></figure>", "caption: A gauge. Photo: Sam")]
    [InlineData("<p>Then run the following command:</p><pre>a</pre><p>Then run the following command:</p><pre>b</pre>", "paragraph: Then run the following command:", "code: a", "paragraph: Then run the following command:", "code: b")]
    [InlineData("<div><div>output.json</div><pre>beds</pre></div>", "paragraph: output.json", "code: beds")]
    [InlineData("<p>Open the <a role=\"button\" href=\"/settings\">settings page</a> and turn the sync off.</p>", "paragraph: Open the settings page and turn the sync off.")]
    [InlineData("<div class=\"panel panel-default\"><div class=\"panel-heading\"><h4 class=\"panel-title\"><a role=\"button\" data-toggle=\"collapse\" href=\"#c1\">Can I bring my dog?</a></h4></div><div id=\"c1\" class=\"panel-collapse collapse\"><div class=\"panel-body\">Yes, a dog on a lead is welcome in the whole garden.</div></div></div>", "heading4: Can I bring my dog?", "paragraph: Yes, a dog on a lead is welcome in the whole garden.")]
    [InlineData("<details><summary role=\"button\">How do I reset the planner</summary><p>Delete the file and start the planner again.</p></details>", "paragraph: How do I reset the planner", "paragraph: Delete the file and start the planner again.")]
    [InlineData("<div><h3 role=\"button\" aria-expanded=\"false\">Where is my file</h3><p>It is in the folder of the planner.</p></div>", "heading3: Where is my file", "paragraph: It is in the folder of the planner.")]
    [InlineData("<div><button aria-expanded=\"false\">How do I copy my data?</button><p>Take the file with you to the new machine.</p></div>", "heading3: How do I copy my data?", "paragraph: Take the file with you to the new machine.")]
    [InlineData("<div><div role=\"button\" class=\"copy-question\">How do I copy my data?</div><p>Take the file with you to the new machine.</p></div>", "paragraph: How do I copy my data?", "paragraph: Take the file with you to the new machine.")]
    [InlineData("<div><div role=\"button\" class=\"copy-question\">如何复制我的数据？</div><p>Take the file with you to the new machine.</p></div>", "paragraph: 如何复制我的数据？", "paragraph: Take the file with you to the new machine.")]
    [InlineData("<p>Open the file of the planner<button aria-label=\"Copy link\"></button> and read it.</p>", "paragraph: Open the file of the planner and read it.")]
    [InlineData("<div><h3 role=\"button\" aria-expanded=\"false\">Copy my data to a new machine</h3><p>Take the file with you.</p></div>", "heading3: Copy my data to a new machine", "paragraph: Take the file with you.")]
    [InlineData("<p>You might also like to turn off <a href=\"/telemetry\">telemetry</a>.</p>", "paragraph: You might also like to turn off telemetry.")]
    [InlineData("<p>3 March 2026</p><p>The first beans are up.</p>", "paragraph: 3 March 2026", "paragraph: The first beans are up.")]
    public async Task A_piece_that_a_review_found_stays(string piece, params string[] blocks)
    {
        var html = $"<html lang=\"en\"><head><title>Notes</title></head><body><article><p>Notes from the shed.</p>{piece}<p>{Beds}</p><p>{Rebuilt}</p><p>{Garden}</p></article></body></html>";
        var context = new PipelineContext(Items.New("a")) { Page = new FetchedPage(new Uri("https://example.com/post"), "text/html", html) };

        await new ReadabilityExtract(new ExtractOptions()).RunAsync(context, CancellationToken.None);

        var reading = JsonSerializer.Deserialize<Reading>(context.Get(Artifacts.Reading)!, SquirrelJson.Options)!;
        Assert.False(reading.Rough);
        Assert.Equal(["paragraph: Notes from the shed.", .. blocks, "paragraph: " + Beds, "paragraph: " + Rebuilt, "paragraph: " + Garden], Lines(reading));
    }

    [Fact]
    public async Task A_large_page_of_many_boxes_is_done_within_the_limits()
    {
        var box = $"<div><div><span>Shell</span><button>Copy</button></div><pre><code>run</code></pre></div><div><p>{string.Join(' ', Enumerable.Repeat(Garden, 24))} <a href=\"/x\">more</a></p></div>";
        var html = $"<html><body><article>{string.Concat(Enumerable.Repeat(box, 2 * 1024 * 1024 / box.Length))}</article></body></html>";
        var context = new PipelineContext(Items.New("a")) { Page = new FetchedPage(new Uri("https://example.com/big"), "text/html", html) };

        var outcome = await new ReadabilityExtract(new ExtractOptions { Timeout = TimeSpan.FromMinutes(5) }).RunAsync(context, CancellationToken.None);

        Assert.Equal(StepStatus.Done, outcome.Status);
        Assert.NotEmpty(context.Get(Artifacts.Reading) ?? "");
    }

    [Fact]
    public async Task A_reading_version_over_the_limit_of_the_clock_is_left_out()
    {
        var time = new FakeTimeProvider();
        using var release = new ManualResetEventSlim();
        var context = new PipelineContext(Items.New("a")) { Page = new FetchedPage(new Uri("https://example.com/post"), "text/html", Page("list")) };
        var extract = new ReadabilityExtract(new ExtractOptions { Timeout = TimeSpan.FromMinutes(5) })
        {
            Time = time,
            Read = (_, _, _, _, _) =>
            {
                release.Wait(TimeSpan.FromMinutes(1));
                return new ReadingResult(new Reading(1, null, null, 0, []), new Dictionary<string, int>());
            },
        };

        var run = extract.RunAsync(context, CancellationToken.None);
        // The step sets the text when its wait for the parse is over: before that, the clock would end that wait.
        while (context.Text is null && !run.IsCompleted)
        {
            await Task.Delay(10);
        }

        while (!run.IsCompleted)
        {
            time.Advance(TimeSpan.FromMinutes(5));
            await Task.Delay(10);
        }

        var outcome = await run;
        release.Set();

        Assert.Equal("", context.Get(Artifacts.Reading));
        Assert.Equal("extract-timeout: no result in 300 s", outcome.Result!["reading"]!["error"]!.GetValue<string>());
    }

    [Fact]
    public async Task A_page_that_is_nested_too_deep_has_no_reading_version()
    {
        var html = "<html><body>" + string.Concat(Enumerable.Repeat("<div><button>Copy</button>", 2000)) + Garden;
        var context = new PipelineContext(Items.New("a")) { Page = new FetchedPage(new Uri("https://example.com/deep"), "text/html", html) };

        var outcome = await new ReadabilityExtract(new ExtractOptions()).RunAsync(context, CancellationToken.None);

        Assert.StartsWith("extract-too-deep", outcome.Error);
        Assert.Null(context.Get(Artifacts.Reading));
    }

    [Fact]
    public void The_extract_step_gives_the_reading_version_as_an_output() =>
        Assert.Equal([Artifacts.Text, Artifacts.Title, Artifacts.Reading], new ReadabilityExtract(new ExtractOptions()).Outputs);

    [Fact]
    public async Task Only_a_web_item_has_a_reading_version()
    {
        var context = new PipelineContext(Items.New("a", url: "https://arxiv.org/abs/1")) { Page = new FetchedPage(new Uri("https://arxiv.org/abs/1"), "text/html", Page("list")) };

        var outcome = await new ReadabilityExtract(new ExtractOptions()).RunAsync(context, CancellationToken.None);

        Assert.Equal(StepStatus.Done, outcome.Status);
        Assert.Null(context.Get(Artifacts.Reading));
        Assert.False(outcome.Result!.ContainsKey("reading"));
    }

    [Fact]
    public async Task A_failing_reading_version_leaves_the_text_and_says_why()
    {
        var context = new PipelineContext(Items.New("a")) { Page = new FetchedPage(new Uri("https://example.com/post"), "text/html", Page("list")) };

        var outcome = await new ReadabilityExtract(new ExtractOptions()) { Read = (_, _, _, _, _) => throw new InvalidOperationException("broken") }
            .RunAsync(context, CancellationToken.None);

        Assert.Equal(StepStatus.Done, outcome.Status);
        Assert.NotNull(context.Text);
        Assert.Equal("", context.Get(Artifacts.Reading));
        Assert.Equal("broken", outcome.Result!["reading"]!["error"]!.GetValue<string>());
    }

    [Fact]
    public async Task A_reading_version_over_the_time_limit_leaves_the_text_and_says_why()
    {
        using var release = new ManualResetEventSlim();
        var context = new PipelineContext(Items.New("a")) { Page = new FetchedPage(new Uri("https://example.com/post"), "text/html", Page("list")) };
        var extract = new ReadabilityExtract(new ExtractOptions { Timeout = TimeSpan.FromSeconds(5) })
        {
            Read = (_, _, _, _, _) =>
            {
                release.Wait(TimeSpan.FromSeconds(60));
                return new ReadingResult(new Reading(1, null, null, 0, []), new Dictionary<string, int>());
            },
        };

        var outcome = await extract.RunAsync(context, CancellationToken.None);
        release.Set();

        Assert.Equal(StepStatus.Done, outcome.Status);
        Assert.NotNull(context.Text);
        Assert.Equal("", context.Get(Artifacts.Reading));
        Assert.StartsWith("extract-timeout", outcome.Result!["reading"]!["error"]!.GetValue<string>());
    }
}
