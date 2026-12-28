using System.Reflection;
using System.Text;
using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Squirrel.Core;
using Xunit.Abstractions;

namespace Squirrel.Tests;

/// <summary><c>learnings</c>, <c>knownLearnings</c>, <c>learningCount</c> and <c>creator</c> (capture contract v23) through the web host.</summary>
public sealed class ItemLearningsTests(ITestOutputHelper log) : IDisposable
{
    private const string Me = "github:42";
    private static readonly KnowledgeOwner Mine = new("github", "42");
    private readonly WebHostFactory factory = new("Development", true, ("Auth:AllowedUsers", "github:42,github:43"));
    private HttpClient? http;

    public void Dispose() => factory.Dispose();

    private T Service<T>() where T : notnull => factory.Services.GetRequiredService<T>();

    private async Task<JsonElement> Send(HttpMethod method, string path, string? json = null, string user = Me)
    {
        http ??= factory.Client();
        var request = new HttpRequestMessage(method, path) { Content = json is null ? null : new StringContent(json, Encoding.UTF8, "application/json") };
        request.Headers.Add(WebHostFactory.TestUserHeader, user);
        var response = await http.SendAsync(request);
        Assert.True(response.IsSuccessStatusCode, $"{method} {path}: {response.StatusCode}");
        return JsonDocument.Parse(await response.Content.ReadAsStringAsync()).RootElement.Clone();
    }

    private async Task<string> Create(string url, string title, string user = Me)
    {
        var id = Guid.NewGuid().ToString();
        await Send(HttpMethod.Post, "/api/captures",
            JsonSerializer.Serialize(new { schemaVersion = 2, id, url, title, capturedAt = "2026-12-20T10:00:00Z", client = "pwa/1" }), user);
        return id;
    }

    private Task<string> Article(string title = "An article", string user = Me) => Create($"https://example.com/{Guid.NewGuid():N}", title, user);

    private Task<string> Reel(string title = "A reel", string user = Me) => Create($"https://www.instagram.com/reel/{Guid.NewGuid():N}/", title, user);

    private async Task<string> Learn(string itemId, string text, string? join = null, KnowledgeOwner? owner = null)
    {
        await Task.Delay(2);
        var result = await Service<ILearningStore>().ReplaceForItemAsync(owner ?? Mine, itemId, [new LearningEntry(text, "why " + text, null, null, 0, join)], default);
        await Ran(itemId);
        return Assert.Single(result.Ids);
    }

    private Task Ran(string id, string status = StepStatus.Done, string result = """{"learnings":0}""") =>
        Service<IStepStore>().AddAsync(id, new CaptureStep(PipelineSteps.Learnings, "ItemLearnings", "1", status, null, null,
            JsonDocument.Parse(result).RootElement.Clone(), null), default);

    private async Task MadeBy(string itemId, string name, KnowledgeOwner? owner = null)
    {
        var knowledge = Service<IKnowledgeStore>();
        var entity = await knowledge.UpsertEntityAsync(owner ?? Mine, "person", name, [], default);
        Assert.True(await knowledge.AddLinkAsync(owner ?? Mine, new KnowledgeLink(KnowledgeModel.CreatedBy, itemId, entity.Id, "model", itemId), default));
    }

    [Fact]
    public async Task The_entries_of_the_known_kinds_are_on_the_item_and_not_on_the_list()
    {
        var article = await Article();
        Assert.Equal("[]", Raw(await Get(article), "extracts"));
        var store = Service<IExtractStore>();
        Assert.True(await store.ReplaceAsync(article, "facts", [new ExtractEntry("It caught 89%.", "In a test.", null)], 3, default));
        Assert.True(await store.ReplaceAsync(article, "of-a-later-release", [new ExtractEntry("Kept, not shown.", null, null)], 1, default));

        var saved = await Get(article);

        Assert.Equal("""[{"kind":"facts","label":"Facts and numbers","entries":[{"text":"It caught 89%.","detail":"In a test.","quote":null}]}]""", Raw(saved, "extracts"));
        Assert.False((await Listed(article)).TryGetProperty("extracts", out var listed) && listed.ValueKind != JsonValueKind.Null);
    }

    private Task<JsonElement> Get(string id) => Send(HttpMethod.Get, "/api/captures/" + id);

    private async Task<JsonElement> Listed(string id) =>
        (await Send(HttpMethod.Get, "/api/captures?pageSize=100")).GetProperty("items").EnumerateArray().Single(i => i.GetProperty("id").GetString() == id);

    private static string Raw(JsonElement element, string name) => element.GetProperty(name).GetRawText();

    private static (string, string) Counts(JsonElement listed) => (Raw(listed, "learningCount"), Raw(listed, "knownLearnings"));

    [Fact]
    public async Task A_reel_and_its_article_are_new_and_an_older_reel_with_the_same_idea_makes_it_known()
    {
        var article = await Article();
        var reel = await Reel();
        Assert.True(await Service<IKnowledgeStore>().AddLinkAsync(Mine, new KnowledgeLink(KnowledgeModel.Mentions, reel, article, "model", reel), default));
        var idea = await Learn(article, "Turn hard rules into hooks");
        await Learn(reel, "Put a rule in a hook", idea);
        await MadeBy(reel, "Ada");

        var saved = await Get(article);
        var savedReel = await Get(reel);
        log.WriteLine(Sample(saved));
        log.WriteLine(Sample(savedReel));

        Assert.Equal("0", Raw(saved, "knownLearnings"));
        Assert.Equal("0", Raw(savedReel, "knownLearnings"));
        Assert.Equal($$"""[{"id":"{{idea}}","text":"Turn hard rules into hooks","why":"why Turn hard rules into hooks","how":null,"links":2,"isNew":true,"done":false}]""",
            Raw(savedReel, "learnings"));
        Assert.Equal("null", Raw(saved, "creator"));
        Assert.Equal("""{"name":"Ada","items":[]}""", Raw(savedReel, "creator"));
        Assert.Equal(("1", "0"), Counts(await Listed(reel)));

        var later = await Reel("A later reel");
        await Service<ILearningStore>().SetDoneAsync(Mine, idea, true, default);
        await Task.Delay(2);
        await Service<ILearningStore>().ReplaceForItemAsync(Mine, later,
            [new LearningEntry("Same idea", "why", null, null, 0, idea), new LearningEntry("Something else", "why", "how", null, 1)], default);

        var third = await Get(later);

        Assert.Equal("1", Raw(third, "knownLearnings"));
        Assert.Equal([("Something else", true, false), ("Turn hard rules into hooks", false, true)],
            third.GetProperty("learnings").EnumerateArray()
                .Select(l => (l.GetProperty("text").GetString()!, l.GetProperty("isNew").GetBoolean(), l.GetProperty("done").GetBoolean())));
        Assert.Equal(("2", "1"), Counts(await Listed(later)));
        var patched = await Send(HttpMethod.Patch, "/api/captures/" + later, """{"note":"n"}""");
        Assert.Equal(("2", "1"), Counts(patched));
        Assert.False((await Listed(later)).TryGetProperty("learnings", out _));
        Assert.False(patched.TryGetProperty("creator", out _));
    }

    private static string Sample(JsonElement item) =>
        $$"""{"title":{{Raw(item, "title")}},"sourceType":{{Raw(item, "sourceType")}},"learnings":{{Raw(item, "learnings")}},"knownLearnings":{{Raw(item, "knownLearnings")}},"creator":{{Raw(item, "creator")}}}""";

    [Theory]
    [InlineData(null, null)]
    [InlineData(StepStatus.Done, """{"learnings":0}""")]
    [InlineData(StepStatus.Done, """{"learnings":0,"error":"boom"}""")]
    [InlineData(StepStatus.BlockedQuota, """{}""")]
    public async Task An_item_without_learnings_is_empty_only_after_a_read_without_error(string? status, string? result)
    {
        var id = await Article();
        if (status is not null)
        {
            await Ran(id, status, result!);
        }

        var read = status == StepStatus.Done && !result!.Contains("error");

        var item = await Get(id);
        var listed = await Listed(id);

        Assert.Equal(read ? "[]" : "null", Raw(item, "learnings"));
        Assert.Equal(read ? "0" : "null", Raw(item, "knownLearnings"));
        Assert.Equal(read ? ("0", "0") : ("null", "null"), Counts(listed));
    }

    [Fact]
    public async Task A_failed_read_keeps_the_learnings_of_an_earlier_read_and_other_source_types_have_none()
    {
        var id = await Article();
        await Learn(id, "kept");
        await Ran(id, result: """{"error":"boom"}""");
        var repo = await Create("https://github.com/octo/cli", "A repository");

        Assert.Equal("1", Raw(await Listed(id), "learningCount"));
        Assert.Single((await Get(id)).GetProperty("learnings").EnumerateArray());
        Assert.Equal("[]", Raw(await Get(repo), "learnings"));
        Assert.Equal(("0", "0"), Counts(await Listed(repo)));
    }

    [Fact]
    public async Task The_creator_names_no_deleted_item_and_no_item_of_another_user()
    {
        var theirs = new KnowledgeOwner("github", "43");
        var first = await Reel("first");
        var deleted = await Reel("deleted");
        var last = await Reel("last");
        var other = await Reel("theirs", "github:43");
        foreach (var id in new[] { first, deleted, last })
        {
            await MadeBy(id, "Ada");
        }

        await MadeBy(other, "Ada", theirs);
        await Learn(other, "their idea", owner: theirs);
        await Learn(first, "my idea");
        Assert.True(await Service<ICaptureStore>().DeleteAsync(new OwnerScope(new ItemOwner("github", "42"), false), deleted, default));

        var item = await Get(last);
        var items = item.GetProperty("creator").GetProperty("items").EnumerateArray().ToList();

        Assert.Equal([first], items.Select(i => i.GetProperty("id").GetString()));
        Assert.Equal(["id", "title", "url", "sourceType", "creator", "capturedAt"], items[0].EnumerateObject().Select(p => p.Name));
        Assert.Equal((1, 0), ((await Get(first)).GetProperty("learnings").EnumerateArray().Count(), (await Get(first)).GetProperty("knownLearnings").GetInt32()));
        var theirItem = await Send(HttpMethod.Get, "/api/captures/" + other, user: "github:43");
        Assert.Equal("""{"name":"Ada","items":[]}""", Raw(theirItem, "creator"));
    }

    [Fact]
    public async Task The_list_makes_the_same_calls_for_one_item_and_for_many()
    {
        var calls = new List<string>();
        var service = new CaptureService(Service<ICaptureStore>(), Service<IProcessingQueue>(), TimeProvider.System, NullLogger<CaptureService>.Instance,
            Spy<IStepStore>(Service<IStepStore>(), calls), knowledge: Spy<IKnowledgeStore>(Service<IKnowledgeStore>(), calls),
            learnings: Spy<ILearningStore>(Service<ILearningStore>(), calls));
        var scope = new OwnerScope(new ItemOwner("github", "42"), false);
        async Task<string[]> ListCalls()
        {
            calls.Clear();
            await service.ListAsync(scope, new CaptureQuery([], [], null, CaptureQuery.MaxPageSize), default);
            return [.. calls];
        }

        await Article();
        await Reel();
        var one = await ListCalls();
        for (var i = 0; i < 5; i++)
        {
            await Learn(await Article(), $"idea {i}");
            await Reel();
        }

        Assert.Equal(one, await ListCalls());
        Assert.Single(one, nameof(ILearningStore.CountForItemsAsync));
    }

    private static T Spy<T>(T inner, List<string> calls) where T : class
    {
        var proxy = DispatchProxy.Create<T, CallSpy>();
        var spy = (CallSpy)(object)proxy;
        (spy.Inner, spy.Calls) = (inner, calls);
        return proxy;
    }

    public class CallSpy : DispatchProxy
    {
        public object Inner { get; set; } = null!;

        public List<string> Calls { get; set; } = null!;

        protected override object? Invoke(MethodInfo? method, object?[]? args)
        {
            Calls.Add(method!.Name);
            return method.Invoke(Inner, args);
        }
    }
}
