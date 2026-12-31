using System.Net;
using System.Reflection;
using System.Text;
using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Squirrel.Core;
using Squirrel.Pipeline;
using Xunit.Abstractions;

namespace Squirrel.Tests;

/// <summary><c>tools</c>, <c>foundVia</c> and <c>related</c> (capture contract v17) through the web host.</summary>
public class ConnectionsTests(ConnectionsTests.Host host, ITestOutputHelper log) : IClassFixture<ConnectionsTests.Host>
{
    public sealed class Host : IDisposable
    {
        public WebHostFactory Factory { get; } = new("Development", true, ("Auth:AllowedUsers", "github:42,github:43,github:44"));

        public void Dispose() => Factory.Dispose();
    }

    private const string Me = "github:42";
    private static readonly KnowledgeOwner Mine = new("github", "42");

    private readonly HttpClient client = host.Factory.Client();

    private T Service<T>() where T : notnull => host.Factory.Services.GetRequiredService<T>();

    private async Task<JsonElement> Send(HttpMethod method, string path, string? json = null, string user = Me)
    {
        var request = new HttpRequestMessage(method, path) { Content = json is null ? null : new StringContent(json, Encoding.UTF8, "application/json") };
        request.Headers.Add(WebHostFactory.TestUserHeader, user);
        var response = await client.SendAsync(request);
        Assert.True(response.IsSuccessStatusCode, $"{method} {path}: {response.StatusCode}");
        var body = await response.Content.ReadAsStringAsync();
        return body.Length == 0 ? default : JsonDocument.Parse(body).RootElement.Clone();
    }

    private async Task<string> Create(string url, string title, string from = "pwa/1", string user = Me)
    {
        var id = Guid.NewGuid().ToString();
        await Send(HttpMethod.Post, "/api/captures",
            JsonSerializer.Serialize(new { schemaVersion = 2, id, url, title, capturedAt = "2026-12-20T10:00:00Z", client = from }), user);
        return id;
    }

    private Task<string> Reel(string title = "A reel", string user = Me) => Create($"https://www.instagram.com/reel/{Guid.NewGuid():N}/", title, user: user);

    private Task<string> FoundItem(string title = "A repository") => Create($"https://github.com/octo/{Guid.NewGuid():N}", title, CaptureClients.Found);

    private async Task Mention(string from, string to) =>
        Assert.True(await Service<IKnowledgeStore>().AddLinkAsync(Mine, new KnowledgeLink(KnowledgeModel.Mentions, from, to, "model", from), default));

    private Task Repos(string id, string tools, string status = StepStatus.Done) =>
        Service<IStepStore>().AddAsync(id, new CaptureStep(PipelineSteps.Repos, "ToolRepos", "1", status, null, null,
            JsonDocument.Parse($$"""{"tools":{{tools}}}""").RootElement.Clone(), null), default);

    private Task Step(string id, string step, object result) =>
        Service<IStepStore>().AddAsync(id, new CaptureStep(step, step, "1", StepStatus.Done, null, null,
            JsonSerializer.SerializeToElement(result, SquirrelJson.Options), null, Guid.NewGuid().ToString()), default);

    private async Task<List<string>> MakeItems(string id, KnowledgeOwner? owner = null)
    {
        var step = new FoundItems(Service<ICaptureStore>(), Service<IStepStore>(), Service<IContentStore>(), Service<IProcessingQueue>(),
            Service<IKnowledgeStore>(), owner ?? Mine, new FoundOptions(), TimeProvider.System, NullLogger<FoundItems>.Instance,
            ThingKind.LoadAll([GitHubFinder.FinderName, BookFinder.FinderName, ArticleFind.FinderName]));
        var outcome = await step.RunAsync(new PipelineContext((await Service<ICaptureStore>().GetAsync(id, default))!), default);
        await Step(id, PipelineSteps.Found, outcome.Result!);
        return outcome.Result!["found"]!.AsArray().Select(e => (string)e!["itemId"]!).ToList();
    }

    private static PostThing Book(int i, string said) => new("book", $"Book {i}", $"Author {i}", said, "10/10", ["screen"])
    {
        Status = ToolStatus.Confirmed,
        Url = $"https://www.goodreads.com/book/isbn/{Guid.NewGuid():N}",
        Title = $"Book {i}",
        Details = new Dictionary<string, object> { ["year"] = 2021 },
        Text = $"Book {i} by Author {i}",
    };

    [Fact]
    public async Task The_overview_folds_the_books_of_a_reel_into_the_reel_and_says_what_is_useful()
    {
        const string user = "github:43";
        var owner = new KnowledgeOwner("github", "43");
        var reel = await Create($"https://www.instagram.com/reel/{Guid.NewGuid():N}/", "Six books", user: user);
        await Step(reel, PipelineSteps.Things, new { things = Enumerable.Range(1, 6).Select(i => Book(i, "Said " + i)).ToArray() });
        var ids = await MakeItems(reel, owner);
        await Service<IReadingQueueStore>().SetEstimateAsync(reel, new ReadingEstimate(150, "watch"), default);
        await Service<ICaptureStore>().UpdatePipelineAsync(reel, i => i with { Status = CaptureStatus.Summarised, Summary = "s", DisplayTitle = "Books to read" }, default);
        await Service<ILearningStore>().ReplaceForItemAsync(owner, reel, [new LearningEntry("Read daily", "why", "how", "quote", 0)], default);

        var overview = await Send(HttpMethod.Get, "/api/captures?view=overview", user: user);
        var finds = await Send(HttpMethod.Get, "/api/captures?via=" + reel, user: user);
        var list = await Send(HttpMethod.Get, "/api/captures", user: user);
        log.WriteLine(overview.GetRawText());
        log.WriteLine(finds.GetRawText());

        var post = Assert.Single(overview.GetProperty("items").EnumerateArray());
        var captured = post.GetProperty("capturedAt").GetString();
        var url = post.GetProperty("url").GetString();
        Assert.Equal($$"""{"id":"{{reel}}","url":"{{url}}","sourceType":"instagram","capturedAt":"{{captured}}","title":"Books to read","state":null,"minutes":3,"newLearnings":1,"queued":true,"made":{"count":6,"kind":"book","names":["Book 1","Book 2","Book 3","Book 4","Book 5"]},"via":null,"summary":"s"}""",
            post.GetRawText());
        Assert.Equal(ids.Order(StringComparer.Ordinal), finds.GetProperty("items").EnumerateArray().Select(f => f.GetProperty("id").GetString()!).Order(StringComparer.Ordinal));
        var find = finds.GetProperty("items")[0];
        Assert.Equal(("working", "null", "false", "null", $$"""{"id":"{{reel}}","title":"Books to read"}"""),
            (find.GetProperty("state").GetString(), Raw(find, "minutes"), Raw(find, "queued"), Raw(find, "made"), Raw(find, "via")));
        Assert.Equal(7, list.GetProperty("items").GetArrayLength());
        Assert.True(list.GetProperty("items")[0].TryGetProperty("summary", out _));
        Assert.False(list.GetProperty("items")[0].TryGetProperty("made", out _));

        var request = new HttpRequestMessage(HttpMethod.Get, "/api/captures?view=cards");
        request.Headers.Add(WebHostFactory.TestUserHeader, user);
        var refused = await client.SendAsync(request);
        Assert.Equal(HttpStatusCode.BadRequest, refused.StatusCode);
        Assert.Contains("invalid-filter", await refused.Content.ReadAsStringAsync());
    }

    [Fact]
    public async Task The_ten_books_of_a_reel_are_ten_items_that_link_back_with_the_words_of_the_reel()
    {
        var reel = await Reel("Ten books");
        var books = Enumerable.Range(1, 10).Select(i => Book(i, "Said " + i)).ToArray();
        await Step(reel, PipelineSteps.Things, new { things = books.Append(new PostThing("nosuchkind", "Arrival", null, null, null, [])) });

        var ids = await MakeItems(reel);
        foreach (var id in ids)
        {
            await Step(id, PipelineSteps.Summarise, new { suggestedTags = Array.Empty<string>() });
            await MakeItems(id);
        }

        for (var i = 0; i < ids.Count; i++)
        {
            Assert.Equal($$"""["book","book-{{i + 1}}"]""", Raw(await Get(ids[i]), "tags"));
        }

        var post = await Get(reel);
        var book = await Get(ids[0]);
        log.WriteLine(post.GetRawText());
        log.WriteLine(book.GetRawText());

        Assert.Equal(ids, post.GetProperty("things").EnumerateArray().Select(t => t.GetProperty("itemId").GetString()!));
        Assert.Equal($$"""{"kind":"book","label":"Books","name":"Book 1","maker":"Author 1","said":"Said 1","rating":"10/10","seen":["screen"],"status":"confirmed","url":"{{books[0].Url}}","title":"Book 1","details":{"year":2021},"itemId":"{{ids[0]}}","pending":false,"waits":null}""",
            post.GetProperty("things")[0].GetRawText());
        Assert.Equal(Raw(post, "things"), Raw(await Listed(reel), "things"));
        Assert.Equal("""{"kind":"book","label":"Books","name":"Book 1","maker":"Author 1","details":{"year":2021}}""", Raw(book, "thing"));
        Assert.Equal((reel, "Said 1", "10/10"), (book.GetProperty("related")[0].GetProperty("id").GetString(),
            book.GetProperty("related")[0].GetProperty("said").GetString(), book.GetProperty("related")[0].GetProperty("rating").GetString()));
        Assert.Equal(Enumerable.Range(1, 10).Select(i => "Said " + i),
            post.GetProperty("related").EnumerateArray().Select(r => r.GetProperty("said").GetString()!).OrderBy(s => int.Parse(s[5..])));

        await Send(HttpMethod.Delete, "/api/captures/" + ids[0]);

        Assert.Equal("null", Raw((await Get(reel)).GetProperty("things")[0], "itemId"));
    }

    [Fact]
    public async Task An_item_with_only_tools_of_an_earlier_release_shows_them_and_as_things()
    {
        var id = await Reel();
        await Repos(id, """[{"name":"CLI","status":"confirmed","url":"https://github.com/octo/cli","title":"octo/cli"}]""");

        var item = await Get(id);

        Assert.Equal("""[{"name":"CLI","status":"confirmed","url":"https://github.com/octo/cli","title":"octo/cli"}]""", Raw(item, "tools"));
        Assert.Equal("""[{"kind":"tool","label":"Tools","name":"CLI","maker":null,"said":null,"rating":null,"seen":[],"status":"confirmed","url":"https://github.com/octo/cli","title":"octo/cli","details":{},"itemId":null,"pending":false,"waits":null}]""",
            Raw(item, "things"));
        Assert.Equal("null", Raw(item, "thing"));
    }

    [Fact]
    public async Task A_found_entry_of_an_earlier_release_joins_its_tool_to_the_item()
    {
        var reel = await Reel();
        var found = await FoundItem();
        await Mention(reel, found);
        await Repos(reel, """[{"name":"CLI","status":"confirmed","url":"https://github.com/octo/cli","title":"octo/cli"}]""");
        await Step(reel, PipelineSteps.Found, new { found = new[] { new { url = "https://github.com/octo/cli", itemId = found, tool = "CLI", created = true } } });

        Assert.Equal(found, (await Get(reel)).GetProperty("things")[0].GetProperty("itemId").GetString());
        Assert.Equal(found, (await Listed(reel)).GetProperty("things")[0].GetProperty("itemId").GetString());
        Assert.Equal("""{"kind":"tool","label":"Tools","name":"CLI","maker":null,"details":{}}""", Raw(await Get(found), "thing"));
    }

    private static PostThing Guess(string kind, string name, string url, string? maker = null) => new(kind, name, maker, null, null, ["screen"])
    {
        Status = ToolStatus.Guess,
        Url = url,
        Title = "octo/guess",
        Search = kind == "book" ? "https://www.goodreads.com/search?q=" + Uri.EscapeDataString(name) : null,
    };

    private async Task<HttpStatusCode> Answer(string id, object body, string user = Me)
    {
        var request = new HttpRequestMessage(HttpMethod.Post, $"/api/captures/{id}/things/answer")
        {
            Content = new StringContent(JsonSerializer.Serialize(body, SquirrelJson.Options), Encoding.UTF8, "application/json"),
        };
        request.Headers.Add(WebHostFactory.TestUserHeader, user);
        return (await client.SendAsync(request)).StatusCode;
    }

    private async Task<int> RunAnswerJobs()
    {
        var job = new ThingAnswerJob(Service<ICaptureStore>(), Service<IStepStore>(), Service<IContentStore>(),
            new FoundItems(Service<ICaptureStore>(), Service<IStepStore>(), Service<IContentStore>(), Service<IProcessingQueue>(), Service<IKnowledgeStore>(),
                Mine, new FoundOptions(), TimeProvider.System, NullLogger<FoundItems>.Instance, ThingKind.LoadAll([GitHubFinder.FinderName, BookFinder.FinderName, ArticleFind.FinderName])),
            TimeProvider.System);
        var runs = 0;
        while (await Service<IProcessingQueue>().ClaimAsync(TimeSpan.FromMinutes(1), QueueLanes.Knowledge, default) is { } claimed)
        {
            await Service<IProcessingQueue>().CompleteAsync(claimed, default);
            if (claimed.Message.Kind == job.Kind)
            {
                Assert.Equal(KindJobResult.Done, await job.RunAsync(claimed.Message, false, default));
                runs++;
            }
        }

        return runs;
    }

    [Fact]
    public async Task A_yes_on_a_guess_confirms_it_and_makes_the_item_also_after_a_new_run()
    {
        var reel = await Reel("One guess");
        var url = $"https://github.com/octo/{Guid.NewGuid():N}";
        await Step(reel, PipelineSteps.Things, new { things = new[] { Guess("tool", "Stacker", url) } });
        await MakeItems(reel);
        await RunAnswerJobs();
        Assert.Equal("null", Raw((await Get(reel)).GetProperty("things")[0], "itemId"));

        Assert.Equal(HttpStatusCode.OK, await Answer(reel, new { kind = "tool", name = "Stacker", url, answer = "yes" }));
        Assert.Equal(1, await RunAnswerJobs());

        var thing = (await Get(reel)).GetProperty("things")[0];
        Assert.Equal(("confirmed", url), (thing.GetProperty("status").GetString(), thing.GetProperty("url").GetString()));
        var itemId = thing.GetProperty("itemId").GetString()!;
        Assert.Equal(url, (await Get(itemId)).GetProperty("url").GetString());
        Assert.Equal(reel, (await Get(itemId)).GetProperty("related")[0].GetProperty("id").GetString());

        var author = new Dictionary<string, object> { ["author"] = "Ada" };
        await Step(reel, PipelineSteps.Things, new { things = new[] { Guess("tool", "Stacker", url + "-other") with { Details = author } } });
        await MakeItems(reel);
        thing = (await Get(reel)).GetProperty("things")[0];
        Assert.Equal((url, itemId), (thing.GetProperty("url").GetString(), thing.GetProperty("itemId").GetString()));
        Assert.Equal("{}", Raw(thing, "details"));

        var surer = Guess("tool", "Stacker", url + "-surer") with { Status = ToolStatus.Confirmed, Details = author };
        await Step(reel, PipelineSteps.Things, new { things = new[] { surer } });
        thing = (await Get(reel)).GetProperty("things")[0];
        Assert.Equal((url + "-surer", "Ada"), (thing.GetProperty("url").GetString(), thing.GetProperty("details").GetProperty("author").GetString()));

        await Step(reel, PipelineSteps.Things, new { things = new[] { Guess("tool", "Stacker", url) } });
        Assert.Equal(HttpStatusCode.OK, await Answer(reel, new { kind = "tool", name = "Stacker", url, answer = "yes" }));
        Assert.Equal(1, await RunAnswerJobs());
    }

    [Fact]
    public async Task A_no_on_a_guess_keeps_it_away_after_a_new_run_and_keeps_the_other_answers()
    {
        var reel = await Reel("Two guesses");
        var url = $"https://github.com/octo/{Guid.NewGuid():N}";
        var other = $"https://www.goodreads.com/book/isbn/{Guid.NewGuid():N}";
        var things = new { things = new[] { Guess("tool", "Stacker", url), Guess("book", "Dune", other) } };
        await Step(reel, PipelineSteps.Things, things);
        var kept = $"https://github.com/octo/{Guid.NewGuid():N}";
        ItemLink[] links = [new(url.ToUpperInvariant() + "/", LinkStatus.Guess, "octo/guess"), new(kept, LinkStatus.Guess, "octo/kept")];
        await Service<ICaptureStore>().UpdatePipelineAsync(reel, item => item with { Links = links }, default);

        Assert.Equal(HttpStatusCode.OK, await Answer(reel, new { kind = "tool", name = "Stacker", url, answer = "no" }));
        Assert.Equal(HttpStatusCode.OK, await Answer(reel, new { kind = "book", name = "Dune", url = other, answer = "no" }));
        Assert.Equal(0, await RunAnswerJobs());
        await Step(reel, PipelineSteps.Things, things);

        Assert.Empty(await MakeItems(reel));
        var after = (await Get(reel)).GetProperty("things");
        Assert.Equal(("none", "null", "null"), (after[0].GetProperty("status").GetString(), Raw(after[0], "url"), Raw(after[0], "title")));
        Assert.Equal(("none", "https://www.goodreads.com/search?q=Dune"), (after[1].GetProperty("status").GetString(), after[1].GetProperty("url").GetString()));
        Assert.Equal(Raw(await Listed(reel), "things"), after.GetRawText());
        foreach (var shown in new[] { await Get(reel), await Listed(reel) })
        {
            Assert.Equal(kept, Assert.Single(shown.GetProperty("links").EnumerateArray().ToList()).GetProperty("url").GetString());
        }

        await Step(reel, PipelineSteps.Things, new { things = new[] { Guess("tool", "Stacker", url + "-other") } });
        Assert.Equal("guess", (await Get(reel)).GetProperty("things")[0].GetProperty("status").GetString());
    }

    [Theory]
    [InlineData("maybe", "Stacker", HttpStatusCode.BadRequest)]
    [InlineData("yes", "", HttpStatusCode.BadRequest)]
    [InlineData("yes", "Another", HttpStatusCode.Conflict)]
    public async Task An_answer_that_names_no_guess_changes_nothing(string answer, string name, HttpStatusCode expected)
    {
        var reel = await Reel();
        var url = "https://github.com/octo/guess";
        await Step(reel, PipelineSteps.Things, new { things = new[] { Guess("tool", "Stacker", url) } });

        Assert.Equal(expected, await Answer(reel, new { kind = "tool", name, url, answer }));
        Assert.Equal(HttpStatusCode.NotFound, await Answer(reel, new { kind = "tool", name = "Stacker", url, answer = "yes" }, "github:43"));

        Assert.Equal(0, await RunAnswerJobs());
        Assert.Equal("guess", (await Get(reel)).GetProperty("things")[0].GetProperty("status").GetString());
    }

    private Task<JsonElement> Get(string id) => Send(HttpMethod.Get, "/api/captures/" + id);

    private async Task<JsonElement> Listed(string id)
    {
        var url = Uri.EscapeDataString((await Get(id)).GetProperty("url").GetString()!);
        return (await Send(HttpMethod.Get, "/api/captures?q=" + url)).GetProperty("items").EnumerateArray().Single(i => i.GetProperty("id").GetString() == id);
    }

    private static string Raw(JsonElement element, string name) => element.GetProperty(name).GetRawText();

    [Fact]
    public async Task An_item_with_a_repos_result_has_tools_in_the_list_the_item_and_the_patch_response()
    {
        var id = await Reel();
        await Repos(id, """[{"name":"CLI","status":"confirmed","url":"https://github.com/octo/cli","title":"octo/cli"},{"name":"Other","status":"none","url":null,"title":null}]""");

        const string expected = """[{"name":"CLI","status":"confirmed","url":"https://github.com/octo/cli","title":"octo/cli"},{"name":"Other","status":"none","url":null,"title":null}]""";
        Assert.Equal(expected, Raw(await Get(id), "tools"));
        Assert.Equal(expected, Raw(await Listed(id), "tools"));
        Assert.Equal(expected, Raw(await Send(HttpMethod.Patch, "/api/captures/" + id, """{"note":"n"}"""), "tools"));
    }

    [Fact]
    public async Task Stored_tools_are_checked_again()
    {
        var id = await Reel();
        var bad = new[] { "javascript:alert(1)", "http://github.com/o/r", "https://github.com.evil.example/o/r" }
            .Select(url => new { name = "bad", status = "guess", url })
            .Append(new { name = "unknown", status = "sure", url = "https://github.com/o/r" });
        var good = Enumerable.Range(1, 9).Select(i => new { name = "t" + i, status = "guess", url = "https://github.com/o/r" + i });
        await Repos(id, JsonSerializer.Serialize(bad.Concat(good)));

        var names = (await Get(id)).GetProperty("tools").EnumerateArray().Select(t => t.GetProperty("name").GetString()!);

        Assert.Equal(Enumerable.Range(1, 8).Select(i => "t" + i), names);
    }

    [Fact]
    public async Task An_item_with_nothing_has_null_in_the_three_fields()
    {
        var id = await Reel();
        await Repos(id, "[]");

        var item = await Get(id);

        Assert.Equal("null", Raw(item, "tools"));
        Assert.Equal("null", Raw(item, "foundVia"));
        Assert.Equal("null", Raw(item, "related"));
    }

    [Fact]
    public async Task A_found_item_names_the_oldest_source_until_it_is_deleted()
    {
        var first = await Reel("First reel");
        var second = await Reel("Second reel");
        var found = await FoundItem();
        await Mention(first, found);
        await Mention(second, found);
        await Service<ICaptureStore>().UpdatePipelineAsync(first, i => i with { DisplayTitle = "Shown title" }, default);

        var expected = $$"""{"id":"{{first}}","title":"Shown title"}""";
        Assert.Equal(expected, Raw(await Get(found), "foundVia"));
        Assert.Equal(expected, Raw(await Listed(found), "foundVia"));

        await Send(HttpMethod.Delete, "/api/captures/" + first);
        Assert.Equal($$"""{"id":"{{second}}","title":"Second reel"}""", Raw(await Listed(found), "foundVia"));

        await Send(HttpMethod.Delete, "/api/captures/" + second);
        Assert.Equal("null", Raw(await Get(found), "foundVia"));
        Assert.Equal("null", Raw(await Listed(found), "foundVia"));
        Assert.Equal("null", Raw(await Get(found), "related"));
    }

    [Fact]
    public async Task A_saved_item_that_a_reel_mentions_has_no_found_via_and_has_the_reel_in_related()
    {
        var reel = await Reel("The reel");
        var saved = await Create("https://github.com/octo/saved", "Saved by me");
        await Mention(reel, saved);

        var item = await Get(saved);

        Assert.Equal("null", Raw(item, "foundVia"));
        var related = Assert.Single(item.GetProperty("related").EnumerateArray());
        Assert.Equal(reel, related.GetProperty("id").GetString());
        Assert.Equal("The reel", related.GetProperty("title").GetString());
        Assert.StartsWith("https://www.instagram.com/reel/", related.GetProperty("url").GetString());
        Assert.Equal("instagram", related.GetProperty("sourceType").GetString());
        Assert.Equal("mentioned-by", related.GetProperty("relation").GetString());
        Assert.Equal("mentions", (await Get(reel)).GetProperty("related")[0].GetProperty("relation").GetString());
    }

    [Fact]
    public async Task Related_has_the_creator_the_date_and_the_facts_of_a_confirmed_article()
    {
        var reel = await Reel();
        var slug = Guid.NewGuid().ToString("N");
        var article = await Create($"https://www.claude.dev/{slug}/", "An article");
        var guessed = await Create($"https://claude.dev/guess-{slug}", "A guess");
        await Mention(reel, article);
        await Mention(reel, guessed);
        var maker = await Service<IKnowledgeStore>().UpsertEntityAsync(Mine, "person", "Ada " + slug, [], default);
        Assert.True(await Service<IKnowledgeStore>().AddLinkAsync(Mine, new KnowledgeLink(KnowledgeModel.CreatedBy, article, maker.Id, "model", article), default));
        var result = JsonSerializer.SerializeToElement(new
        {
            articles = new object[]
            {
                new { status = "confirmed", url = $"https://claude.dev/{slug}?utm_source=x", facts = 3 },
                new { status = "guess", url = $"https://claude.dev/guess-{slug}", facts = 2 },
                new { status = "confirmed", url = (string?)null, facts = "many" },
            },
        });
        await Service<IStepStore>().AddAsync(reel, new CaptureStep(PipelineSteps.Articles, "ArticleFind", "1", StepStatus.Done, null, null, result, null), default);

        var related = (await Get(reel)).GetProperty("related");

        Assert.Equal("Ada " + slug, related[0].GetProperty("creator").GetString());
        Assert.Equal("2026-12-20T10:00:00.000Z", related[0].GetProperty("capturedAt").GetString());
        Assert.Equal(3, related[0].GetProperty("confirmedFacts").GetInt32());
        Assert.Equal("null", Raw(related[1], "creator"));
        Assert.Equal("null", Raw(related[1], "confirmedFacts"));
        Assert.Equal("null", Raw((await Get(article)).GetProperty("related")[0], "confirmedFacts"));

        var things = JsonSerializer.SerializeToElement(new { things = Array.Empty<object>(), kinds = new[] { "article" } });
        await Service<IStepStore>().AddAsync(reel, new CaptureStep(PipelineSteps.Things, "Things", "1", StepStatus.Done, null, null, things, null), default);

        Assert.Equal("null", Raw((await Get(reel)).GetProperty("related")[0], "confirmedFacts"));
    }

    [Fact]
    public async Task Related_has_at_most_20_items_oldest_first()
    {
        var reel = await Reel();
        var mentioned = new List<string>();
        for (var i = 0; i < 21; i++)
        {
            mentioned.Add(await FoundItem());
            await Mention(reel, mentioned[i]);
        }

        var related = (await Get(reel)).GetProperty("related").EnumerateArray().Select(r => r.GetProperty("id").GetString()!);

        Assert.Equal(mentioned.Take(20), related);
    }

    [Fact]
    public async Task A_found_item_json_of_get_one()
    {
        var reel = await Reel("Five tools for your terminal");
        var found = await FoundItem("octo/cli");
        await Mention(reel, found);
        await Repos(reel, """[{"name":"CLI","status":"confirmed","url":"https://github.com/octo/cli","title":"octo/cli"}]""");

        log.WriteLine((await Get(found)).GetRawText());
        log.WriteLine((await Get(reel)).GetRawText());
    }

    /// <summary>An edge to another user's item cannot be stored; a store that returns one still shows nothing of it.</summary>
    [Fact]
    public async Task Another_users_items_never_appear()
    {
        var theirs = await Reel("onlyhere", "github:44");
        var found = await FoundItem("onlyhere");
        Assert.False(await Service<IKnowledgeStore>().AddLinkAsync(Mine, new KnowledgeLink(KnowledgeModel.Mentions, theirs, found, "model", theirs), default));
        var (service, _) = ServiceWithEdges(new ItemEdge(theirs, found, DateTimeOffset.UnixEpoch));
        var scope = new OwnerScope(new ItemOwner("github", "42"), IncludeUnowned: false);

        var item = (await service.GetAsync(scope, found, default))!;
        var listed = (await service.ListAsync(scope, new CaptureQuery([], [], null, 100) { Terms = ["onlyhere"] }, default)).Items;

        Assert.Null(item.FoundVia);
        Assert.Null(item.Related);
        var own = Assert.Single(listed);
        Assert.Equal(found, own.Id);
        Assert.Null(own.FoundVia);
    }

    [Fact]
    public async Task A_list_of_50_items_makes_one_edge_call()
    {
        var reel = await Reel();
        for (var i = 0; i < 50; i++)
        {
            await Mention(reel, await FoundItem("fifty"));
        }

        var (service, calls) = ServiceWithEdges();
        var list = await service.ListAsync(new OwnerScope(new ItemOwner("github", "42"), false), new CaptureQuery([], [], null, 50) { Terms = ["fifty"] }, default);

        Assert.Equal(50, list.Items.Count);
        Assert.All(list.Items, i => Assert.Equal(reel, i.FoundVia?.Id));
        Assert.Equal(1, calls());
    }

    /// <summary>A service on the host's stores with a knowledge store that counts edge calls and, when given, answers these edges.</summary>
    private (CaptureService Service, Func<int> Calls) ServiceWithEdges(params ItemEdge[] edges)
    {
        var knowledge = DispatchProxy.Create<IKnowledgeStore, EdgeSpy>();
        var spy = (EdgeSpy)(object)knowledge;
        (spy.Inner, spy.Edges) = (Service<IKnowledgeStore>(), edges);
        var service = new CaptureService(Service<ICaptureStore>(), Service<IProcessingQueue>(), TimeProvider.System, NullLogger<CaptureService>.Instance,
            Service<IStepStore>(), knowledge: knowledge);
        return (service, () => spy.Calls);
    }

    public class EdgeSpy : DispatchProxy
    {
        public IKnowledgeStore Inner { get; set; } = null!;

        public ItemEdge[] Edges { get; set; } = [];

        public int Calls { get; private set; }

        protected override object? Invoke(MethodInfo? method, object?[]? args)
        {
            if (method!.Name != nameof(IKnowledgeStore.ListItemEdgesAsync))
            {
                return method.Invoke(Inner, args);
            }

            Calls++;
            return Edges.Length > 0 ? Task.FromResult<IReadOnlyList<ItemEdge>>(Edges) : method.Invoke(Inner, args);
        }
    }
}
