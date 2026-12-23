using System.Net;
using Microsoft.Extensions.DependencyInjection;
using Squirrel.Api.Web;
using Squirrel.Core;

namespace Squirrel.Tests;

/// <summary>/api/access-request (contract v14). The admin is github:42; github:99 is a stranger.</summary>
public sealed class AccessRequestTests : IDisposable
{
    private const string Admin = "github:42";
    private const string Stranger = "github:99";

    private readonly WebHostFactory factory = new("Development", true);
    private readonly HttpClient client;

    public AccessRequestTests() => client = factory.Client();

    public void Dispose() => factory.Dispose();

    private IUserStore Users => factory.Services.GetRequiredService<IUserStore>();

    private async Task<(HttpStatusCode Status, string Body)> Send(HttpMethod method, string? user, string path = "/api/access-request", string? origin = null)
    {
        var request = new HttpRequestMessage(method, path);
        if (user is not null)
        {
            request.Headers.Add(WebHostFactory.TestUserHeader, user);
        }

        if (origin is not null)
        {
            request.Headers.Add("Origin", origin);
        }

        var response = await client.SendAsync(request);
        return (response.StatusCode, await response.Content.ReadAsStringAsync());
    }

    private async Task<AppUser?> Row(string id) => (await Users.ListAsync(default)).SingleOrDefault(u => u.UserId == id);

    private Task Add(string id, UserStatus status) =>
        Users.AddAsync(new AppUser("github", id, null, null, UserRole.User, status, DateTimeOffset.UtcNow), default);

    [Fact]
    public async Task A_stranger_asks_once_and_waits_without_access()
    {
        Assert.Equal((HttpStatusCode.OK, """{"status":"none"}"""), await Send(HttpMethod.Get, Stranger));

        Assert.Equal(HttpStatusCode.NoContent, (await Send(HttpMethod.Post, Stranger)).Status);
        var row = await Row("99");
        Assert.Equal(HttpStatusCode.NoContent, (await Send(HttpMethod.Post, Stranger)).Status);

        Assert.Equal(("test user", UserRole.User, UserStatus.Requested), (row!.Login, row.Role, row.Status));
        Assert.Equal(row, await Row("99"));
        Assert.Equal((HttpStatusCode.OK, """{"status":"requested"}"""), await Send(HttpMethod.Get, Stranger));
        Assert.Equal(HttpStatusCode.Forbidden, (await Send(HttpMethod.Get, Stranger, "/api/captures")).Status);
    }

    [Theory]
    [InlineData(UserStatus.Declined)]
    [InlineData(UserStatus.Blocked)]
    public async Task A_declined_or_blocked_user_stays_so(UserStatus status)
    {
        await Add("99", status);

        Assert.Equal(HttpStatusCode.NoContent, (await Send(HttpMethod.Post, Stranger)).Status);

        Assert.Equal(status, (await Row("99"))!.Status);
        Assert.Equal((HttpStatusCode.OK, """{"status":"declined"}"""), await Send(HttpMethod.Get, Stranger));
    }

    [Fact]
    public async Task An_accepted_user_is_told_and_gets_in_at_once()
    {
        await Send(HttpMethod.Post, Stranger);
        await Users.SetStatusAsync("github", "99", UserStatus.Active, default);

        var (status, body) = await Send(HttpMethod.Get, Stranger);

        Assert.Equal(HttpStatusCode.Conflict, status);
        Assert.Contains("has-access", body);
        Assert.Equal(HttpStatusCode.OK, (await Send(HttpMethod.Get, Stranger, "/api/captures")).Status);
    }

    [Theory]
    [InlineData("GET")]
    [InlineData("POST")]
    public async Task An_active_user_has_access_and_nobody_else_is_anonymous(string method)
    {
        var active = await Send(new HttpMethod(method), Admin);

        Assert.Equal(HttpStatusCode.Conflict, active.Status);
        Assert.Contains("has-access", active.Body);
        Assert.Equal(HttpStatusCode.Unauthorized, (await Send(new HttpMethod(method), null)).Status);
    }

    [Fact]
    public async Task A_request_from_another_site_stores_nothing()
    {
        var (status, body) = await Send(HttpMethod.Post, Stranger, origin: "https://evil.example");

        Assert.Equal(HttpStatusCode.Forbidden, status);
        Assert.Contains("forbidden-origin", body);
        Assert.Null(await Row("99"));
    }

    [Fact]
    public async Task At_most_100_requests_are_open_also_at_the_same_moment()
    {
        for (var i = 0; i < AccessRequests.MaxOpen - 1; i++)
        {
            await Add($"r{i}", UserStatus.Requested);
        }

        var statuses = await Task.WhenAll(Enumerable.Range(0, 5).Select(async i => (await Send(HttpMethod.Post, $"github:new{i}")).Status));

        Assert.Single(statuses, s => s == HttpStatusCode.NoContent);
        Assert.Equal(4, statuses.Count(s => s == HttpStatusCode.TooManyRequests));
        Assert.Contains("too-many-requests", (await Send(HttpMethod.Post, Stranger)).Body);
        Assert.Equal(HttpStatusCode.NoContent, (await Send(HttpMethod.Post, "github:r0")).Status); // an open request is no new one
    }

    [Fact]
    public async Task Without_an_admin_nothing_is_stored()
    {
        using var empty = new WebHostFactory("Development", true, ("Auth:AllowedUsers", ""));
        var request = new HttpRequestMessage(HttpMethod.Post, "/api/access-request") { Headers = { { WebHostFactory.TestUserHeader, Stranger } } };

        var response = await empty.Client().SendAsync(request);

        Assert.Equal(HttpStatusCode.Conflict, response.StatusCode);
        Assert.Contains("no-admin", await response.Content.ReadAsStringAsync());
        Assert.Empty(await empty.Services.GetRequiredService<IUserStore>().ListAsync(default));
    }
}
