using System.Text.Json;
using Squirrel.Core;

namespace Squirrel.Tests;

/// <summary>
/// The owner slice (capture contract v8, DESIGN.md D97 to D100): every capture endpoint answers in the caller's
/// scope. A is the instance owner, B a second allow-listed user. Each one sees only their own items: another
/// user's id is 404 on every route, the same body as an unknown id, and a clashing POST is 409 id-taken while a
/// same-owner retry stays 200.
/// </summary>
public class CaptureEndpointsOwnerTests
{
    private const string IdA = "3f2b8c1e-7d4a-4e5b-9c6d-0a1b2c3d4e5f";
    private const string IdB = "7c1d2e3f-4a5b-4c6d-8e9f-0a1b2c3d4e5f";
    private const string LegacyId = "00000000-0000-0000-0000-000000000001";

    private static readonly CallerIdentity A = new("github", "11111111", "instance owner");
    private static readonly CallerIdentity B = new("github", "22222222", "second user");

    private readonly InMemoryCaptureStore store = new();
    private readonly FakeProcessingQueue queue = new();
    private readonly CaptureEndpoints endpoints;

    public CaptureEndpointsOwnerTests()
    {
        var service = new CaptureService(store, queue, new FixedTimeProvider(new DateTimeOffset(2026, 11, 27, 21, 0, 0, TimeSpan.Zero)), new ListLogger<CaptureService>(), store);
        endpoints = new CaptureEndpoints(service, AllowList.Parse("github:11111111,github:22222222"), OwnerPolicy.FromConfiguration("github:11111111", null), new ListLogger<CaptureEndpoints>());
    }

    private static string Body(string id, string note = "n") =>
        JsonSerializer.Serialize(new { schemaVersion = 1, id, url = "", title = "t", text = "Look https://github.com/o/r now", note, capturedAt = "2026-11-27T20:15:30.000Z", client = "pwa/1" });

    private Task<EndpointResult> Post(CallerIdentity caller, string id, string note = "n") =>
        endpoints.PostAsync(caller, Body(id, note), CancellationToken.None);

    private Task<EndpointResult> List(CallerIdentity caller) =>
        endpoints.ListAsync(caller, _ => [], CancellationToken.None);

    private static JsonElement Json(EndpointResult result) =>
        JsonDocument.Parse(JsonSerializer.Serialize(result.Body, SquirrelJson.Options)).RootElement;

    private static string[] Ids(EndpointResult result) =>
        Json(result).GetProperty("items").EnumerateArray().Select(i => i.GetProperty("id").GetString()!).ToArray();

    [Fact]
    public async Task Each_caller_lists_only_their_own_items()
    {
        Assert.Equal(201, (await Post(A, IdA)).StatusCode);
        Assert.Equal(201, (await Post(B, IdB)).StatusCode);

        Assert.Equal([IdA], Ids(await List(A)));
        Assert.Equal([IdB], Ids(await List(B)));
    }

    [Fact]
    public async Task Get_returns_no_owner_fields_and_keeps_the_stored_owner()
    {
        await Post(A, IdA);

        var body = Json(await endpoints.GetAsync(A, IdA, CancellationToken.None));

        Assert.Equal(IdA, body.GetProperty("id").GetString());
        Assert.False(body.TryGetProperty("ownerProvider", out _));
        Assert.False(body.TryGetProperty("ownerUserId", out _));
        Assert.Equal(new ItemOwner("github", "11111111"), (await store.GetAsync(IdA, CancellationToken.None))!.Owner);
    }

    [Fact]
    public async Task B_lists_zero_items_when_only_A_has_captured()
    {
        Assert.Equal(201, (await Post(A, IdA)).StatusCode);

        Assert.Empty(Ids(await List(B)));
        Assert.Equal([IdA], Ids(await List(A)));
    }

    [Fact]
    public async Task B_gets_404_on_get_patch_delete_and_reprocess_of_A_item_and_changes_nothing()
    {
        await Post(A, IdA);
        queue.Messages.Clear();

        var results = new[]
        {
            await endpoints.GetAsync(B, IdA, CancellationToken.None),
            await endpoints.PatchAsync(B, IdA, """{"note":"hacked"}""", CancellationToken.None),
            await endpoints.DeleteAsync(B, IdA, CancellationToken.None),
            await endpoints.ReprocessAsync(B, IdA, "", CancellationToken.None),
        };

        Assert.All(results, result =>
        {
            Assert.Equal(404, result.StatusCode);
            Assert.Equal("not-found", Json(result).GetProperty("error").GetString());
            Assert.Contains(IdA, Json(result).GetProperty("message").GetString());
        });
        Assert.Equal("n", store.Items[IdA].Note);
        Assert.Empty(queue.Messages);
    }

    [Fact]
    public async Task An_out_of_scope_id_answers_the_same_as_an_unknown_id()
    {
        await Post(A, IdA);

        var denied = await endpoints.GetAsync(B, IdA, CancellationToken.None);
        var unknown = await endpoints.GetAsync(B, LegacyId, CancellationToken.None);

        // The caller cannot tell the two apart: same status, same error code, the message names the id it asked for.
        Assert.Equal(unknown.StatusCode, denied.StatusCode);
        Assert.Equal("not-found", Json(unknown).GetProperty("error").GetString());
        Assert.Equal("not-found", Json(denied).GetProperty("error").GetString());
        Assert.Equal($"No item with id '{IdA}'.", Json(denied).GetProperty("message").GetString());
        Assert.Equal($"No item with id '{LegacyId}'.", Json(unknown).GetProperty("message").GetString());
    }

    [Fact]
    public async Task B_posting_A_id_is_409_id_taken_and_changes_nothing()
    {
        await Post(A, IdA);
        queue.Messages.Clear();

        var clash = await Post(B, IdA, note: "from B");

        Assert.Equal(409, clash.StatusCode);
        Assert.Equal("id-taken", Json(clash).GetProperty("error").GetString());
        var message = Json(clash).GetProperty("message").GetString();
        Assert.False(string.IsNullOrEmpty(message));
        Assert.DoesNotContain("11111111", message); // D100: the message names no other user's data

        // The 409 is final for that id: a resend answers 409 again, and A's item is untouched.
        Assert.Equal(409, (await Post(B, IdA)).StatusCode);
        Assert.Equal("n", store.Items[IdA].Note);
        Assert.Equal(new ItemOwner("github", "11111111"), store.Items[IdA].Owner);
        Assert.Empty(queue.Messages);
    }

    [Fact]
    public async Task A_posting_its_own_id_again_is_200_with_the_current_status()
    {
        await Post(A, IdA);
        store.Items[IdA] = store.Items[IdA] with { Status = "summarised" };
        queue.Messages.Clear();

        var retry = await Post(A, IdA, note: "changed");

        Assert.Equal(200, retry.StatusCode);
        Assert.Equal(new CaptureResponse(IdA, "summarised"), retry.Body);
        Assert.Equal("n", store.Items[IdA].Note); // the retry changes nothing (contract v2)
        Assert.Empty(queue.Messages);
    }

    [Fact]
    public async Task The_instance_owner_sees_the_unowned_items_and_the_second_user_does_not()
    {
        // Items stored before v8 have no owner; they count as the instance owner's (D98 read-time rule).
        store.Items[LegacyId] = new CaptureItem(LegacyId, 2, "https://example.com/legacy", null, null, null, "web", "captured",
            "2026-11-01T00:00:00.000Z", "2026-11-01T00:00:00.000Z", "pwa/1", null, [], [], null, "2026-11-01T00:00:00.000Z");

        Assert.Equal([LegacyId], Ids(await List(A)));
        Assert.Empty(Ids(await List(B)));
        Assert.Equal(200, (await endpoints.GetAsync(A, LegacyId, CancellationToken.None)).StatusCode);
        Assert.Equal(404, (await endpoints.GetAsync(B, LegacyId, CancellationToken.None)).StatusCode);
        Assert.Equal(1, Json(await endpoints.CountsAsync(A, _ => [], CancellationToken.None)).GetProperty("total").GetInt32());
        Assert.Equal(0, Json(await endpoints.CountsAsync(B, _ => [], CancellationToken.None)).GetProperty("total").GetInt32());
    }

    [Fact]
    public async Task A_post_of_an_id_stored_before_v8_is_409_for_every_caller_until_the_backfill_fills_it()
    {
        // An unowned item counts as the instance owner's at read time (D98), but the capture service does not resolve the
        // instance owner: a clash with an unowned item answers 409 for every caller, the instance owner included. The
        // item is stored, so a dropped retry loses nothing (contract v8, "POST /api/captures: 409 id-taken").
        store.Items[LegacyId] = new CaptureItem(LegacyId, 2, "https://example.com/legacy", null, null, null, "web", "captured",
            "2026-11-01T00:00:00.000Z", "2026-11-01T00:00:00.000Z", "pwa/1", null, [], [], null, "2026-11-01T00:00:00.000Z");

        foreach (var caller in new[] { A, B })
        {
            var clash = await Post(caller, LegacyId);
            Assert.Equal(409, clash.StatusCode);
            Assert.Equal("id-taken", Json(clash).GetProperty("error").GetString());
        }

        Assert.Null(store.Items[LegacyId].Owner);
        Assert.Equal("2026-11-01T00:00:00.000Z", store.Items[LegacyId].CapturedAt);
    }

    [Fact]
    public async Task Counts_and_tags_are_scoped_to_the_caller()
    {
        await endpoints.PostAsync(A, $$"""{"schemaVersion":2,"id":"{{IdA}}","text":"https://example.com/x","capturedAt":"2026-11-27T20:15:30.000Z","client":"pwa/1","tags":["rust"]}""", CancellationToken.None);

        var aCounts = Json(await endpoints.CountsAsync(A, _ => [], CancellationToken.None));
        var bCounts = Json(await endpoints.CountsAsync(B, _ => [], CancellationToken.None));
        var aTags = Json(await endpoints.ListTagsAsync(A, CancellationToken.None));
        var bTags = Json(await endpoints.ListTagsAsync(B, CancellationToken.None));

        Assert.Equal(1, aCounts.GetProperty("total").GetInt32());
        Assert.Equal(0, bCounts.GetProperty("total").GetInt32());
        Assert.Equal("rust", Assert.Single(aTags.GetProperty("tags").EnumerateArray()).GetProperty("tag").GetString());
        Assert.Equal(0, bTags.GetProperty("tags").GetArrayLength());
    }
}
