using System.Net;
using Squirrel.Api.Web;

namespace Squirrel.Tests;

/// <summary>The public GitHub user lookup: what it sends and how it reads each answer.</summary>
public sealed class GitHubUsersTests
{
    private readonly List<HttpRequestMessage> sent = [];

    private GitHubUsers Users(Func<HttpResponseMessage> answer)
    {
        var http = new HttpClient(new Handler(request =>
        {
            sent.Add(request);
            return answer();
        }));
        GitHubUsers.Configure(http);
        return new GitHubUsers(http);
    }

    private static HttpResponseMessage Answer(HttpStatusCode status, string body = "{}") => new(status) { Content = new StringContent(body) };

    [Fact]
    public async Task A_user_is_found_by_login()
    {
        var users = Users(() => Answer(HttpStatusCode.OK, """{"id":583231,"login":"octocat","name":null,"type":"User"}"""));

        Assert.Equal(new GitHubUser("583231", "octocat", null), await users.FindAsync("OctoCat", default));

        var request = Assert.Single(sent);
        Assert.Equal("https://api.github.com/users/OctoCat", request.RequestUri!.AbsoluteUri);
        Assert.NotEmpty(request.Headers.UserAgent);
    }

    [Theory]
    [InlineData("")]
    [InlineData("a/b")]
    [InlineData("..")]
    [InlineData("a?x=1")]
    [InlineData("octocat\n")]
    [InlineData("aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa")] // 40 characters
    public async Task A_login_that_GitHub_cannot_have_is_not_sent(string login)
    {
        Assert.Null(await Users(() => Answer(HttpStatusCode.OK)).FindAsync(login, default));
        Assert.Empty(sent);
    }

    [Theory]
    [InlineData(HttpStatusCode.NotFound, "{}")]
    [InlineData(HttpStatusCode.OK, """{"id":9919,"login":"github","type":"Organization"}""")]
    public async Task No_user_or_an_organisation_gives_null(HttpStatusCode status, string body) =>
        Assert.Null(await Users(() => Answer(status, body)).FindAsync("github", default));

    [Theory]
    [InlineData(HttpStatusCode.Forbidden, "{}")] // the rate limit
    [InlineData(HttpStatusCode.TooManyRequests, "{}")]
    [InlineData(HttpStatusCode.InternalServerError, "{}")]
    [InlineData(HttpStatusCode.OK, "<html>")]
    [InlineData(HttpStatusCode.OK, "[]")]
    [InlineData(HttpStatusCode.OK, "{}")]
    [InlineData(HttpStatusCode.OK, """{"type":"User","id":"x","login":"a"}""")]
    public async Task An_unusable_answer_is_unavailable(HttpStatusCode status, string body) =>
        await Assert.ThrowsAsync<GitHubUnavailableException>(() => Users(() => Answer(status, body)).FindAsync("octocat", default));

    [Theory]
    [InlineData(typeof(HttpRequestException))]
    [InlineData(typeof(TaskCanceledException))] // the HttpClient timeout
    public async Task A_failed_call_is_unavailable(Type failure) =>
        await Assert.ThrowsAsync<GitHubUnavailableException>(
            () => Users(() => throw (Exception)Activator.CreateInstance(failure)!).FindAsync("octocat", default));

    private sealed class Handler(Func<HttpRequestMessage, HttpResponseMessage> answer) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            Task.FromResult(answer(request));
    }
}
