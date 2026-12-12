using System.Text.Json;
using Squirrel.Core;
using Squirrel.Pipeline;

namespace Squirrel.Tests;

public class LinkFollowTests
{
    private const string Own = "https://www.instagram.com/reel/abc/";
    private static readonly FetchOptions Fast = new() { MinInterval = TimeSpan.Zero };

    private static string Page(string title, string body) => $"<html><head><title>{title}</title></head><body><p>{body}</p><a href=\"https://deep.example/x\">x</a><script>var s=1;</script></body></html>";

    private static (LinkFollow Handler, StubHttp Http) Follow(Func<HttpRequestMessage, HttpResponseMessage> respond, int maxLinks = 3)
    {
        var http = new StubHttp(respond);
        var fetch = new GenericHttpFetch(new HttpClient(http), Fast, TimeProvider.System);
        return (new LinkFollow(fetch, new FollowOptions { MaxLinks = maxLinks }), http);
    }

    private static async Task<(StepOutcome Outcome, List<FollowedLink> Followed)> RunAsync(LinkFollow handler, string text)
    {
        var context = new PipelineContext(Items.New("a", url: "https://example.com/own")) { Text = text };
        var outcome = await handler.RunAsync(context, CancellationToken.None);
        return (outcome, JsonSerializer.Deserialize<List<FollowedLink>>(context.Get(Artifacts.Followed)!, SquirrelJson.Options)!);
    }

    [Fact]
    public void FindLinks_drops_the_own_url_instagram_and_duplicates()
    {
        var links = LinkFollow.FindLinks(
            "See https://github.com/a/b, https://books.example/x. https://instagram.com/foo https://www.instagram.com/p/1 https://example.com/own https://github.com/a/b",
            new Uri("https://example.com/own"), 10);

        Assert.Equal(["https://github.com/a/b", "https://books.example/x"], links.Select(l => l.AbsoluteUri));
    }

    [Fact]
    public void FindLinks_stops_at_max()
    {
        var links = LinkFollow.FindLinks("https://a.example/1 https://a.example/2 https://a.example/3 https://a.example/4 https://a.example/5", new Uri(Own), 3);

        Assert.Equal(3, links.Count);
    }

    [Fact]
    public async Task Follows_two_links_and_cuts_the_excerpt_without_scripts()
    {
        var (handler, http) = Follow(_ => StubHttp.Html(Page("Repo", "Hello readers")));

        var (outcome, followed) = await RunAsync(handler, "https://github.com/a/b https://books.example/x https://instagram.com/q https://example.com/own");

        Assert.Equal(StepStatus.Done, outcome.Status);
        Assert.Equal(2, http.Requests.Count);
        Assert.All(followed, f => Assert.Null(f.Error));
        Assert.Equal("Repo", followed[0].Title);
        Assert.Contains("Hello readers", followed[0].Excerpt);
        Assert.DoesNotContain("var s", followed[0].Excerpt);
    }

    [Fact]
    public async Task Fetches_no_link_of_a_followed_page_and_each_duplicate_once()
    {
        var (handler, http) = Follow(_ => StubHttp.Html(Page("T", "body")));

        await RunAsync(handler, "https://a.example/1 https://a.example/1 https://a.example/2 https://a.example/3 https://a.example/4 https://a.example/5");

        Assert.Equal(3, http.Requests.Count);
        Assert.DoesNotContain(http.Requests, r => r.RequestUri!.Host == "deep.example");
    }

    [Fact]
    public async Task A_private_address_is_recorded_as_blocked_and_the_step_is_done()
    {
        var (handler, http) = Follow(_ => StubHttp.Html("x"));

        var (outcome, followed) = await RunAsync(handler, "http://10.0.0.1/secret");

        Assert.Equal(StepStatus.Done, outcome.Status);
        Assert.StartsWith("blocked-address:", Assert.Single(followed).Error);
        Assert.Empty(http.Requests);
    }

    [Fact]
    public async Task A_fetch_error_is_recorded_per_link()
    {
        var (handler, _) = Follow(r => r.RequestUri!.Host == "bad.example" ? throw new HttpRequestException("boom") : StubHttp.Html(Page("T", "ok")));

        var (outcome, followed) = await RunAsync(handler, "https://bad.example/1 https://good.example/2");

        Assert.Equal(StepStatus.Done, outcome.Status);
        Assert.Equal("boom", followed[0].Error);
        Assert.Null(followed[1].Error);
    }

    [Fact]
    public void LinkFollow_has_no_claude_dependency() =>
        Assert.DoesNotContain(typeof(LinkFollow).GetConstructors().Single().GetParameters(), p => typeof(IClaudeCli).IsAssignableFrom(p.ParameterType));
}
