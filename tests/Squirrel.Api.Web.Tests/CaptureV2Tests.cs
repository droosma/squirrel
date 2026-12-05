using System.Net;
using System.Text;
using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using Squirrel.Core;

namespace Squirrel.Tests;

/// <summary>The v2 endpoints through the web host: routing, status codes, and bodies (docs/capture-contract.md v2 and v3).</summary>
public class CaptureV2Tests : IClassFixture<CaptureV2Tests.Host>
{
    public sealed class Host : IDisposable
    {
        public WebHostFactory Factory { get; } = new(testAuth: true);

        public void Dispose() => Factory.Dispose();
    }

    private const string Allowed = "github:42";
    private const string Other = "github:43";

    private readonly HttpClient client;

    private readonly IServiceProvider services;

    public CaptureV2Tests(Host host)
    {
        client = host.Factory.Client();
        services = host.Factory.Services;
    }

    private Task<HttpResponseMessage> Send(HttpMethod method, string path, string? user, string? json = null)
    {
        var request = new HttpRequestMessage(method, path) { Content = json is null ? null : new StringContent(json, Encoding.UTF8, "application/json") };
        if (user is not null)
        {
            request.Headers.Add(WebHostFactory.TestUserHeader, user);
        }

        return client.SendAsync(request);
    }

    private static async Task<JsonElement> Json(HttpResponseMessage response) => JsonDocument.Parse(await response.Content.ReadAsStringAsync()).RootElement;

    private static string V2(string id, string tags, string url = "https://www.example.org/page") =>
        $$"""{"schemaVersion":2,"id":"{{id}}","url":"{{url}}","capturedAt":"2026-11-29T10:00:00Z","client":"extension/1","tags":{{tags}}}""";

    private async Task<string> Create(string tags = "[]", string url = "https://www.example.org/page")
    {
        var id = Guid.NewGuid().ToString();
        Assert.Equal(HttpStatusCode.Created, (await Send(HttpMethod.Post, "/api/captures", Allowed, V2(id, tags, url))).StatusCode);
        return id;
    }

    private async Task<List<string>> Ids(string query) =>
        (await Json(await Send(HttpMethod.Get, "/api/captures?pageSize=100&" + query, Allowed))).GetProperty("items").EnumerateArray()
            .Select(i => i.GetProperty("id").GetString()!).ToList();

    [Fact]
    public async Task List_and_get_carry_problem_for_a_failed_item_and_null_for_a_summarised_one()
    {
        var failed = await Create();
        var summarised = await Create();
        var store = services.GetRequiredService<ICaptureStore>();
        var steps = services.GetRequiredService<IStepStore>();
        await store.UpdatePipelineAsync(failed, i => i with { Status = CaptureStatus.BlockedAuth }, CancellationToken.None);
        await store.UpdatePipelineAsync(summarised, i => i with { Status = CaptureStatus.Summarised }, CancellationToken.None);
        await steps.AddAsync(failed, new CaptureStep("fetch", "GenericHttpFetch", "1", "blocked-auth", null, null, null, "the page answered 403 " + new string('x', 300)), CancellationToken.None);

        var list = await Json(await Send(HttpMethod.Get, "/api/captures?pageSize=100", Allowed));
        Console.WriteLine("LIST JSON: " + list.GetRawText());
        var items = list.GetProperty("items").EnumerateArray().ToDictionary(i => i.GetProperty("id").GetString()!);
        var problem = items[failed].GetProperty("problem");
        Assert.Equal("fetch", problem.GetProperty("step").GetString());
        Assert.StartsWith("the page answered 403", problem.GetProperty("message").GetString());
        Assert.Equal(200, problem.GetProperty("message").GetString()!.Length);
        Assert.Equal(JsonValueKind.Null, items[summarised].GetProperty("problem").ValueKind);

        var one = await Json(await Send(HttpMethod.Get, "/api/captures/" + failed, Allowed));
        Assert.Equal("fetch", one.GetProperty("problem").GetProperty("step").GetString());
    }

    [Fact]
    public async Task Counts_is_not_taken_as_an_id_and_answers_the_shape_and_the_errors()
    {
        await Create();

        var response = await Send(HttpMethod.Get, "/api/captures/counts?status=failed", Allowed);
        var body = await Json(response);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal(0, body.GetProperty("total").GetInt32());
        Assert.True(body.GetProperty("status").GetProperty("captured").GetInt32() >= 1);
        Assert.Equal(JsonValueKind.Object, body.GetProperty("sourceType").ValueKind);
        var invalid = await Send(HttpMethod.Get, "/api/captures/counts?" + string.Join("&", Enumerable.Repeat("status=x", 11)), Allowed);
        Assert.Equal(HttpStatusCode.BadRequest, invalid.StatusCode);
        Assert.Equal("invalid-filter", (await Json(invalid)).GetProperty("error").GetString());
        Assert.Equal(HttpStatusCode.Unauthorized, (await Send(HttpMethod.Get, "/api/captures/counts", null)).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await Send(HttpMethod.Get, "/api/captures/counts", Other)).StatusCode);
    }

    [Fact]
    public async Task Status_and_source_type_accept_several_values()
    {
        var id = await Create();

        Assert.Contains(id, await Ids("status=failed&status=captured"));
        Assert.Contains(id, await Ids("status=captured&sourceType=pdf&sourceType=web"));
        Assert.DoesNotContain(id, await Ids("status=failed&status=blocked-auth"));
        var response = await Send(HttpMethod.Get, "/api/captures?" + string.Join("&", Enumerable.Repeat("sourceType=web", 11)), Allowed);
        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        Assert.Contains("sourceType", (await Json(response)).GetProperty("message").GetString());
    }

    [Theory]
    [InlineData(null, HttpStatusCode.Unauthorized)]
    [InlineData(Other, HttpStatusCode.Forbidden)]
    public async Task New_endpoints_answer_401_or_403_with_no_body_and_no_redirect(string? user, HttpStatusCode status)
    {
        var id = await Create();

        foreach (var response in new[]
        {
            await Send(HttpMethod.Patch, "/api/captures/" + id, user, "not json"),
            await Send(HttpMethod.Patch, "/api/captures/unknown", user, "{}"),
            await Send(HttpMethod.Delete, "/api/captures/" + id, user),
            await Send(HttpMethod.Delete, "/api/captures/unknown", user),
            await Send(HttpMethod.Get, "/api/tags", user),
            await Send(HttpMethod.Get, "/api/captures?archived=nonsense", user),
            await Send(HttpMethod.Post, "/api/captures/" + id + "/reprocess", user, "not json"),
            await Send(HttpMethod.Post, "/api/captures/unknown/reprocess", user),
        })
        {
            Assert.Equal(status, response.StatusCode);
            Assert.Null(response.Headers.Location);
            Assert.Equal("", await response.Content.ReadAsStringAsync());
        }

        Assert.Contains(id, await Ids("q=example.org"));
    }

    [Fact]
    public async Task Reprocess_is_202_with_the_status_and_400_or_404_on_errors()
    {
        var id = await Create();

        var accepted = await Send(HttpMethod.Post, "/api/captures/" + id + "/reprocess", Allowed, """{"fromStep":"summarise"}""");
        var empty = await Send(HttpMethod.Post, "/api/captures/" + id + "/reprocess", Allowed);
        var extract = await Send(HttpMethod.Post, "/api/captures/" + id + "/reprocess", Allowed, """{"fromStep":"extract"}""");
        var badStep = await Send(HttpMethod.Post, "/api/captures/" + id + "/reprocess", Allowed, """{"fromStep":"pipeline"}""");
        var unknown = await Send(HttpMethod.Post, "/api/captures/unknown/reprocess", Allowed);

        Assert.Equal(HttpStatusCode.Accepted, accepted.StatusCode);
        Assert.Equal("captured", (await Json(accepted)).GetProperty("status").GetString());
        Assert.Equal(HttpStatusCode.Accepted, empty.StatusCode);
        Assert.Equal(HttpStatusCode.Accepted, extract.StatusCode);
        Assert.Equal("invalid-from-step", (await Json(badStep)).GetProperty("error").GetString());
        Assert.Equal(HttpStatusCode.NotFound, unknown.StatusCode);
    }

    [Fact]
    public async Task Get_one_is_200_with_the_full_item_and_404_for_an_unknown_id()
    {
        var id = await Create();

        var found = await Send(HttpMethod.Get, "/api/captures/" + id, Allowed);
        var unknown = await Send(HttpMethod.Get, "/api/captures/unknown", Allowed);
        var other = await Send(HttpMethod.Get, "/api/captures/" + id, Other);

        Assert.Equal(HttpStatusCode.OK, found.StatusCode);
        var item = await Json(found);
        Assert.Equal(id, item.GetProperty("id").GetString());
        Assert.Equal(JsonValueKind.Null, item.GetProperty("text").ValueKind);
        Assert.Equal(0, item.GetProperty("steps").GetArrayLength());
        Assert.Equal(HttpStatusCode.NotFound, unknown.StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, other.StatusCode);
    }

    [Fact]
    public async Task V1_body_is_still_accepted_and_stored_with_no_tags()
    {
        var id = Guid.NewGuid().ToString();

        var response = await Send(HttpMethod.Post, "/api/captures", Allowed,
            $$"""{"schemaVersion":1,"id":"{{id}}","text":"see https://v1.example/x","capturedAt":"2026-11-29T10:00:00Z","client":"pwa/1","tags":["ignored"]}""");

        Assert.Equal(HttpStatusCode.Created, response.StatusCode);
        var item = (await Json(await Send(HttpMethod.Get, "/api/captures?q=v1.example", Allowed))).GetProperty("items")[0];
        Assert.Equal(id, item.GetProperty("id").GetString());
        Assert.Equal(0, item.GetProperty("tags").GetArrayLength());
        Assert.Equal(2, item.GetProperty("schemaVersion").GetInt32());
        Assert.Equal(item.GetProperty("receivedAt").GetString(), item.GetProperty("updatedAt").GetString());
    }

    [Fact]
    public async Task V2_body_with_messy_tags_is_stored_normalized_and_malformed_tags_are_400()
    {
        var id = await Create("""["  #Web Dev ", "WEB_dev", "🔥", "C++"]""");
        var malformed = await Send(HttpMethod.Post, "/api/captures", Allowed, V2(Guid.NewGuid().ToString(), "[1]"));

        var item = (await Json(await Send(HttpMethod.Get, "/api/captures?tag=web-dev", Allowed))).GetProperty("items").EnumerateArray()
            .Single(i => i.GetProperty("id").GetString() == id);
        Assert.Equal(["web-dev", "c++"], item.GetProperty("tags").EnumerateArray().Select(t => t.GetString()));
        Assert.Equal(HttpStatusCode.BadRequest, malformed.StatusCode);
        Assert.Equal("invalid-tags", (await Json(malformed)).GetProperty("error").GetString());
    }

    [Fact]
    public async Task Patch_changes_note_tags_and_archived_state()
    {
        var id = await Create("""["patch-a"]""");

        var response = await Send(HttpMethod.Patch, "/api/captures/" + id, Allowed, """{"note":"later","tags":["Patch B","patch-a"],"archived":true}""");

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal("application/json; charset=utf-8", response.Content.Headers.ContentType!.ToString());
        var item = await Json(response);
        Assert.Equal("later", item.GetProperty("note").GetString());
        Assert.Equal(["patch-b", "patch-a"], item.GetProperty("tags").EnumerateArray().Select(t => t.GetString()));
        Assert.Equal(JsonValueKind.String, item.GetProperty("archivedAt").ValueKind);
        Assert.DoesNotContain(id, await Ids("tag=patch-b"));
        Assert.Contains(id, await Ids("tag=patch-b&archived=true"));

        var unarchived = await Json(await Send(HttpMethod.Patch, "/api/captures/" + id, Allowed, """{"archived":false,"note":null}"""));
        Assert.Equal(JsonValueKind.Null, unarchived.GetProperty("archivedAt").ValueKind);
        Assert.Equal(JsonValueKind.Null, unarchived.GetProperty("note").ValueKind);
        Assert.Contains(id, await Ids("tag=patch-b"));
    }

    [Fact]
    public async Task Patch_errors_are_400_or_404_with_a_code()
    {
        var id = await Create();

        var badBody = await Send(HttpMethod.Patch, "/api/captures/unknown", Allowed, """{"archived":"yes"}""");
        var badTags = await Send(HttpMethod.Patch, "/api/captures/" + id, Allowed, """{"tags":null}""");
        var longNote = await Send(HttpMethod.Patch, "/api/captures/" + id, Allowed, $$"""{"note":"{{new string('n', 2001)}}"}""");
        var unknown = await Send(HttpMethod.Patch, "/api/captures/unknown", Allowed, "{}");

        Assert.Equal((HttpStatusCode.BadRequest, "invalid-body"), (badBody.StatusCode, (await Json(badBody)).GetProperty("error").GetString()));
        Assert.Equal((HttpStatusCode.BadRequest, "invalid-tags"), (badTags.StatusCode, (await Json(badTags)).GetProperty("error").GetString()));
        Assert.Equal((HttpStatusCode.BadRequest, "note-too-long"), (longNote.StatusCode, (await Json(longNote)).GetProperty("error").GetString()));
        Assert.Equal((HttpStatusCode.NotFound, "not-found"), (unknown.StatusCode, (await Json(unknown)).GetProperty("error").GetString()));
    }

    [Fact]
    public async Task Delete_is_204_then_404_and_the_id_can_be_posted_again()
    {
        var id = await Create();

        var deleted = await Send(HttpMethod.Delete, "/api/captures/" + id, Allowed);
        var again = await Send(HttpMethod.Delete, "/api/captures/" + id, Allowed);
        var recreated = await Send(HttpMethod.Post, "/api/captures", Allowed, V2(id, "[]"));

        Assert.Equal(HttpStatusCode.NoContent, deleted.StatusCode);
        Assert.Equal("", await deleted.Content.ReadAsStringAsync());
        Assert.Equal(HttpStatusCode.NotFound, again.StatusCode);
        Assert.Equal("not-found", (await Json(again)).GetProperty("error").GetString());
        Assert.Equal(HttpStatusCode.Created, recreated.StatusCode);
    }

    [Fact]
    public async Task List_q_matches_a_term_that_is_only_in_the_summary()
    {
        var id = await Create();
        await services.GetRequiredService<ICaptureStore>().UpdatePipelineAsync(id, i => i with { Status = CaptureStatus.Summarised, Summary = "A note on zymurgy and brewing" }, CancellationToken.None);

        var list = await Json(await Send(HttpMethod.Get, "/api/captures?q=ZYMURGY", Allowed));
        Console.WriteLine("SUMMARY MATCH LIST JSON: " + list.GetRawText());
        Assert.Equal(id, Assert.Single(list.GetProperty("items").EnumerateArray()).GetProperty("id").GetString());
        Assert.Equal(1, (await Json(await Send(HttpMethod.Get, "/api/captures/counts?q=zymurgy", Allowed))).GetProperty("total").GetInt32());
    }

    [Fact]
    public async Task List_filters_by_q_tag_untagged_and_archived()
    {
        var both = await Create("""["filter-x","filter-y"]""", "https://www.example.org/needle_1");
        var one = await Create("""["filter-x"]""", "https://example.org/needle%25");
        var none = await Create("[]", "https://example.org/untagged-needle");

        // Equal capturedAt: the order of these two is by id, so compare as sets.
        Assert.Equal(new[] { one, both }.Order(), (await Ids("tag=filter-x")).Order());
        Assert.Equal([both], await Ids("tag=filter-x&tag=FILTER-Y"));
        Assert.Contains(none, await Ids("untagged=true"));
        Assert.DoesNotContain(both, await Ids("untagged=true"));
        Assert.Equal([both], await Ids("q=" + Uri.EscapeDataString("NEEDLE_")));
        Assert.Equal([one], await Ids("q=" + Uri.EscapeDataString("needle%")));
        Assert.Equal(new[] { one, both }.Order(), (await Ids("q=needle&tag=filter-x&archived=all")).Order());

        foreach (var (query, parameter) in new[] { ("untagged=true&tag=a", "untagged"), ("tag=%F0%9F%94%A5", "tag"), ("archived=maybe", "archived"), ("q=" + new string('q', 201), "q") })
        {
            var response = await Send(HttpMethod.Get, "/api/captures?" + query, Allowed);
            Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
            var error = await Json(response);
            Assert.Equal("invalid-filter", error.GetProperty("error").GetString());
            Assert.Contains(parameter, error.GetProperty("message").GetString());
        }
    }

    [Fact]
    public async Task Tags_lists_counts_per_tag_and_host_and_ignores_query_parameters()
    {
        await Create("""["tags-test"]""", "https://www.Counted.example:8443/a");
        var archived = await Create("""["tags-test"]""", "https://counted.example/b");
        await Send(HttpMethod.Patch, "/api/captures/" + archived, Allowed, """{"archived":true}""");

        var response = await Send(HttpMethod.Get, "/api/tags?host=other.example", Allowed);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var tag = (await Json(response)).GetProperty("tags").EnumerateArray().Single(t => t.GetProperty("tag").GetString() == "tags-test");
        Assert.Equal(2, tag.GetProperty("count").GetInt32());
        Assert.Matches(@"^\d{4}-\d{2}-\d{2}T\d{2}:\d{2}:\d{2}\.\d{3}Z$", tag.GetProperty("lastUsedAt").GetString());
        Assert.Equal("""[{"host":"counted.example","count":2}]""", tag.GetProperty("hosts").GetRawText());
    }
}
