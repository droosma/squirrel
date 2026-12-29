using System.Globalization;
using System.Net;
using Microsoft.AspNetCore.Authentication.OpenIdConnect;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.WebUtilities;
using Microsoft.Extensions.DependencyInjection;

namespace Squirrel.Tests;

/// <summary>Which sign-ins with Microsoft let a user change the logins (capture contract "A fresh sign-in").</summary>
public sealed class MicrosoftFreshSignInTests : LoginHost
{
    private const string SignInAgain = """{"error":"sign-in-again","message":"To change how you sign in, first sign in again."}""";

    private readonly FakeMicrosoftSignIn microsoft = new("id", "oid");

    public MicrosoftFreshSignInTests() => disposables.Add(microsoft);

    private WebApplicationFactory<Program> MicrosoftHost() =>
        Host(configure: services => services.Configure<OpenIdConnectOptions>("aad", options => options.BackchannelHttpHandler = microsoft));

    private async Task<HttpClient> SignInAtMicrosoft(WebApplicationFactory<Program> host, bool again, TimeSpan? authAge)
    {
        var client = Client(host);
        var challenge = await client.GetAsync($"/.auth/login/aad{(again ? "?again=1" : "")}");
        var asked = QueryHelpers.ParseQuery(challenge.Headers.Location!.Query);
        var code = $"tid|{asked["nonce"]}";
        if (authAge is { } age)
        {
            code += "|" + (time.GetUtcNow() - age).ToUnixTimeSeconds().ToString(CultureInfo.InvariantCulture);
        }

        var response = await client.PostAsync("/signin-oidc",
            new FormUrlEncodedContent(new Dictionary<string, string> { ["code"] = code, ["state"] = asked["state"].ToString() }));
        Assert.Equal(HttpStatusCode.Redirect, response.StatusCode);
        Assert.Equal("/", response.Headers.Location!.OriginalString);
        return client;
    }

    private static async Task<(HttpStatusCode, string)> AddGitHub(HttpClient client)
    {
        var response = await client.PostAsync("/api/logins/github", null);
        return (response.StatusCode, await response.Content.ReadAsStringAsync());
    }

    private static void AssertFresh((HttpStatusCode Status, string Body) answer)
    {
        Assert.Equal(HttpStatusCode.OK, answer.Status);
        Assert.StartsWith("""{"url":"/.auth/login/github?add=""", answer.Body);
    }

    [Theory]
    [InlineData(null)]
    [InlineData(0)]
    public async Task A_normal_sign_in_does_not_give_a_fresh_session(int? authMinutes)
    {
        var host = MicrosoftHost();
        await Reload(host);

        var client = await SignInAtMicrosoft(host, again: false, authMinutes is { } m ? TimeSpan.FromMinutes(m) : null);

        Assert.Equal((HttpStatusCode.Forbidden, SignInAgain), await AddGitHub(client));
        Assert.Equal(HttpStatusCode.OK, (await client.GetAsync("/api/logins")).StatusCode);
    }

    [Theory]
    [InlineData(null)]
    [InlineData(0)]
    public async Task Signing_in_again_gives_a_fresh_session(int? authMinutes)
    {
        var host = MicrosoftHost();
        await Reload(host);

        var client = await SignInAtMicrosoft(host, again: true, authMinutes is { } m ? TimeSpan.FromMinutes(m) : null);

        AssertFresh(await AddGitHub(client));
    }

    [Fact]
    public async Task An_old_sign_in_at_Microsoft_is_refused_right_after_the_return()
    {
        var host = MicrosoftHost();
        await Reload(host);

        var client = await SignInAtMicrosoft(host, again: true, TimeSpan.FromMinutes(11));

        Assert.Equal((HttpStatusCode.Forbidden, SignInAgain), await AddGitHub(client));
    }

    [Fact]
    public async Task The_ten_minutes_count_from_the_sign_in_at_Microsoft()
    {
        var host = MicrosoftHost();
        await Reload(host);
        var client = await SignInAtMicrosoft(host, again: true, TimeSpan.FromMinutes(9));
        AssertFresh(await AddGitHub(client));

        time.Advance(TimeSpan.FromMinutes(2));

        Assert.Equal((HttpStatusCode.Forbidden, SignInAgain), await AddGitHub(client));
    }

#if DEBUG
    [Theory]
    [InlineData("", HttpStatusCode.Forbidden)]
    [InlineData("&again=1", HttpStatusCode.OK)]
    public async Task The_fake_login_of_development_follows_the_same_rule(string again, HttpStatusCode status)
    {
        using var factory = new WebHostFactory("Development", false, ("Auth:AllowedUsers", "aad:a"), ("Auth:FakeLogin:Enabled", "true"));
        using var client = factory.CreateClient(new WebApplicationFactoryClientOptions { BaseAddress = new Uri("https://localhost"), AllowAutoRedirect = false });
        await client.GetAsync($"/.auth/login/aad?userId=a{again}");

        Assert.Equal(status, (await client.PostAsync("/api/logins/github", null)).StatusCode);
    }

#endif
}
