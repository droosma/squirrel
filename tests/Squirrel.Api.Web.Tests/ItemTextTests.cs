using System.Net;
using System.Text;
using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using Squirrel.Core;

namespace Squirrel.Tests;

/// <summary>GET /api/captures/{id}/text and the field hasText through the web host (capture contract v42).</summary>
public sealed class ItemTextTests : IDisposable
{
    private const string Owner = "github:42";
    private const string Other = "github:43";
    private const string Article =
        """{"version":1,"title":"T","language":"en","words":3,"blocks":[{"kind":"heading","text":"A <script>alert(1)</script>","level":2},{"kind":"paragraph","text":"Two words."}]}""";

    private readonly WebHostFactory factory = new("Development", true, ("Auth:AllowedUsers", "github:42,github:43"));
    private readonly HttpClient client;

    public ItemTextTests() => client = factory.Client();

    public void Dispose() => factory.Dispose();

    private async Task<HttpResponseMessage> Send(HttpMethod method, string path, string? user = Owner, string? body = null, string? ifNoneMatch = null)
    {
        var request = new HttpRequestMessage(method, path);
        if (user is not null)
        {
            request.Headers.Add(WebHostFactory.TestUserHeader, user);
        }

        if (ifNoneMatch is not null)
        {
            request.Headers.TryAddWithoutValidation("If-None-Match", ifNoneMatch);
        }

        if (body is not null)
        {
            request.Content = new StringContent(body, Encoding.UTF8, "application/json");
        }

        return await client.SendAsync(request);
    }

    private async Task<string> Capture(string url = "https://example.com/a", string? reading = Article)
    {
        var id = Guid.NewGuid().ToString();
        var body = $$"""{"schemaVersion":2,"id":"{{id}}","url":"{{url}}","capturedAt":"2026-12-01T00:00:00Z","client":"pwa/1"}""";
        Assert.Equal(HttpStatusCode.Created, (await Send(HttpMethod.Post, "/api/captures", body: body)).StatusCode);
        if (reading is not null)
        {
            await Store(id, reading);
        }

        await factory.Services.GetRequiredService<ICaptureStore>().UpdatePipelineAsync(id, item => item with { Status = CaptureStatus.Summarised }, default);
        return id;
    }

    private async Task Store(string id, string reading) =>
        Assert.True(await factory.Services.GetRequiredService<IContentStore>().SaveAsync(id, Artifacts.Reading, reading, default));

    private async Task<JsonElement> Json(string path) => JsonDocument.Parse(await (await Send(HttpMethod.Get, path)).Content.ReadAsStringAsync()).RootElement;

    private async Task<(bool Item, bool Queue)> HasText(string id)
    {
        var entry = (await Json("/api/queue")).GetProperty("items").EnumerateArray().Single(i => i.GetProperty("id").GetString() == id);
        return ((await Json($"/api/captures/{id}")).GetProperty("hasText").GetBoolean(), entry.GetProperty("hasText").GetBoolean());
    }

    private async Task<(HttpStatusCode Status, string? Error)> Refused(string path, string? user = Owner)
    {
        var response = await Send(HttpMethod.Get, path, user);
        var body = await response.Content.ReadAsStringAsync();
        return (response.StatusCode, body.Length == 0 ? null : JsonDocument.Parse(body).RootElement.GetProperty("error").GetString());
    }

    [Fact]
    public async Task The_owner_gets_the_stored_reading_version_as_plain_json_with_its_cache_headers()
    {
        var id = await Capture();
        await factory.Services.GetRequiredService<IContentStore>().SaveAsync(id, Artifacts.Text, "The raw page text.", default);

        var response = await Send(HttpMethod.Get, $"/api/captures/{id}/text");

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal("application/json", response.Content.Headers.ContentType!.MediaType);
        Assert.Equal("private", response.Headers.CacheControl!.ToString());
        Assert.NotNull(response.Headers.ETag);
        Assert.Equal("nosniff", Assert.Single(response.Headers.GetValues("X-Content-Type-Options")));
        Assert.Equal(Article, await response.Content.ReadAsStringAsync());
        Assert.Equal((true, true), await HasText(id));
    }

    [Theory]
    [InlineData("{0}")]
    [InlineData("W/{0}")]
    [InlineData("\"other\", {0}")]
    [InlineData("*")]
    public async Task A_request_with_the_entity_tag_of_the_text_gets_304(string ifNoneMatch)
    {
        var id = await Capture();
        var etag = (await Send(HttpMethod.Get, $"/api/captures/{id}/text")).Headers.ETag!.ToString();

        var response = await Send(HttpMethod.Get, $"/api/captures/{id}/text", ifNoneMatch: string.Format(ifNoneMatch, etag));

        Assert.Equal(HttpStatusCode.NotModified, response.StatusCode);
        Assert.Equal((etag, "private"), (response.Headers.ETag!.ToString(), response.Headers.CacheControl!.ToString()));
        Assert.Empty(await response.Content.ReadAsByteArrayAsync());
    }

    [Fact]
    public async Task A_changed_text_has_another_entity_tag()
    {
        var id = await Capture();
        var etag = (await Send(HttpMethod.Get, $"/api/captures/{id}/text")).Headers.ETag!.ToString();
        await Store(id, Article.Replace("Two words.", "New words."));

        var response = await Send(HttpMethod.Get, $"/api/captures/{id}/text", ifNoneMatch: etag);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.NotEqual(etag, response.Headers.ETag!.ToString());
        Assert.Contains("New words.", await response.Content.ReadAsStringAsync());
    }

    [Theory]
    [InlineData("https://github.com/a/b")]
    [InlineData("https://arxiv.org/abs/1")]
    [InlineData("https://www.youtube.com/watch?v=abc")]
    [InlineData("https://www.reddit.com/r/a/comments/1")]
    [InlineData("https://www.instagram.com/reel/abc/")]
    [InlineData("https://pca.st/abc")]
    public async Task An_item_that_is_no_web_page_has_no_text(string url)
    {
        var id = await Capture(url);

        Assert.Equal((HttpStatusCode.NotFound, "no-text"), await Refused($"/api/captures/{id}/text"));
        Assert.Equal((false, false), await HasText(id));
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    public async Task A_web_item_without_a_reading_version_has_no_text(string? reading)
    {
        var id = await Capture(reading: reading);

        Assert.Equal((HttpStatusCode.NotFound, "no-text"), await Refused($"/api/captures/{id}/text"));
        Assert.Equal((false, false), await HasText(id));
    }

    [Fact]
    public async Task Nobody_but_the_owner_gets_the_text()
    {
        var id = await Capture();
        var path = $"/api/captures/{id}/text";

        Assert.Equal((HttpStatusCode.NotFound, "not-found"), await Refused(path, Other));
        Assert.Equal((HttpStatusCode.NotFound, "not-found"), await Refused($"/api/captures/{Guid.NewGuid()}/text"));
        Assert.Equal((HttpStatusCode.Unauthorized, null), await Refused(path, user: null));
        Assert.Equal((HttpStatusCode.Forbidden, null), await Refused(path, "github:99"));
    }

    [Fact]
    public async Task A_text_of_two_megabytes_comes_back_complete()
    {
        var reading = $$"""{"version":1,"title":null,"language":null,"words":1,"blocks":[{"kind":"paragraph","text":"{{new string('x', 2 * 1024 * 1024)}}"}]}""";
        var id = await Capture(reading: reading);

        Assert.Equal(reading, await (await Send(HttpMethod.Get, $"/api/captures/{id}/text")).Content.ReadAsStringAsync());
    }
}
