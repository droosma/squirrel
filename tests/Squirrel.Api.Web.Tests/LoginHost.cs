using System.Globalization;
using System.Net;
using System.Net.WebSockets;
using System.Security.Claims;
using System.Text;
using System.Text.Json;
using AspNet.Security.OAuth.GitHub;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Authentication.Cookies;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.Routing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.AspNetCore.WebUtilities;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using Microsoft.Extensions.Time.Testing;
using Squirrel.Api.Web;
using Squirrel.Core;

namespace Squirrel.Tests;

/// <summary>
/// The web host of the tests of logins: the real GitHub handler with a fake GitHub behind it, and the user aad:tid:oid, whose own
/// session is a cookie of the previous release. A Release build has no fake login.
/// </summary>
public abstract class LoginHost : IDisposable
{
    protected static readonly ItemOwner Me = new("aad", "tid:oid");
    protected static readonly IReadOnlySet<string> Both = new HashSet<string> { "github", "aad" };

    protected readonly FakeTimeProvider time = new(DateTimeOffset.UtcNow);
    private protected readonly UserAccessTests.SwitchStore store;
    protected readonly List<IDisposable> disposables = [];

    protected LoginHost() => store = new(time);

    public void Dispose()
    {
        foreach (var disposable in Enumerable.Reverse(disposables))
        {
            disposable.Dispose();
        }
    }

    protected WebApplicationFactory<Program> Host(string owner = "aad:tid:oid", Action<IServiceCollection>? configure = null)
    {
        var factory = new WebHostFactory("Development", false,
            ("Auth:AllowedUsers", "aad:tid:oid"), ("Auth:Owner", owner),
            ("Auth:GitHub:ClientId", "id"), ("Auth:GitHub:ClientSecret", "secret"),
            ("Auth:Microsoft:ClientId", "id"), ("Auth:Microsoft:ClientSecret", "secret"));
        var host = factory.WithWebHostBuilder(builder => builder.ConfigureTestServices(services =>
        {
            services.AddSingleton<TimeProvider>(time);
            services.AddSingleton<IUserStore>(store);
            services.AddSingleton<IUserLogins>(store);
            // The in-memory setup store needs the in-memory user store itself; these tests do not use setup.
            services.AddSingleton<ISetupStore>(new Squirrel.Adapters.InMemorySetupStore(time, new(), new()));
            services.PostConfigure<GitHubAuthenticationOptions>("github", options =>
                options.Backchannel = new HttpClient(new FakeGitHub()));
            configure?.Invoke(services);
        }));
        disposables.Add(factory);
        disposables.Add(host);
        return host;
    }

    protected HttpClient Client(WebApplicationFactory<Program> host)
    {
        var client = host.CreateClient(new WebApplicationFactoryClientOptions { BaseAddress = new Uri("https://localhost"), AllowAutoRedirect = false });
        disposables.Add(client);
        return client;
    }

    /// <summary>The session of the user's own login.</summary>
    protected HttpClient Own(WebApplicationFactory<Program> host)
    {
        var client = Client(host);
        client.DefaultRequestHeaders.Add("Cookie", CookieOfPreviousRelease(host));
        return client;
    }

    /// <summary>Another session of the own login of the user, with the time of its sign-in.</summary>
    protected HttpClient SignedInNow(WebApplicationFactory<Program> host) => SignedInNow(host, Me, Me);

    protected HttpClient SignedInNow(WebApplicationFactory<Program> host, ItemOwner user, ItemOwner login)
    {
        var principal = SquirrelAuth.Principal(user.Provider, user.UserId, "new");
        ((ClaimsIdentity)principal.Identity!).AddClaims(
        [
            new Claim("squirrel/login-provider", login.Provider),
            new Claim("squirrel/login-uid", login.UserId),
            new Claim("squirrel/signed-in", time.GetUtcNow().UtcTicks.ToString(CultureInfo.InvariantCulture)),
            new Claim("squirrel/fresh", time.GetUtcNow().UtcTicks.ToString(CultureInfo.InvariantCulture)),
        ]);
        var options = CookieOptions(host);
        var properties = new AuthenticationProperties { IssuedUtc = time.GetUtcNow(), ExpiresUtc = time.GetUtcNow() + SquirrelAuth.CookieLifetime };
        var ticket = new AuthenticationTicket(principal, properties, CookieAuthenticationDefaults.AuthenticationScheme);
        var client = Client(host);
        client.DefaultRequestHeaders.Add("Cookie", $"{options.Cookie.Name}={options.TicketDataFormat.Protect(ticket)}");
        return client;
    }

    protected async Task<HttpClient> SignInAtGitHub(WebApplicationFactory<Program> host) => (await SignInWithCookie(host)).Client;

    protected static Task Reload(WebApplicationFactory<Program> host) => host.Services.GetRequiredService<UserAccess>().ReloadAsync(default);

    protected async Task AddLogin(WebApplicationFactory<Program> host, string provider, string loginId)
    {
        Assert.Equal(LoginChange.Done, await store.AddAsync(new UserLogin(provider, loginId, Me, null, time.GetUtcNow(), false), default));
        await Reload(host);
    }

    protected async Task RemoveLogin(WebApplicationFactory<Program> host, string provider)
    {
        time.Advance(TimeSpan.FromMinutes(1));
        Assert.Equal(LoginChange.Done, await store.RemoveAsync(Me, provider, Both, default));
    }

    protected static async Task<JsonElement> Principal(HttpClient client) =>
        JsonDocument.Parse(await client.GetStringAsync("/.auth/me")).RootElement.GetProperty("clientPrincipal");

    protected static Task<HttpResponseMessage> Post(HttpClient client, string path, string json) =>
        client.PostAsync(path, new StringContent(json, Encoding.UTF8, "application/json"));

    protected static CookieAuthenticationOptions CookieOptions(WebApplicationFactory<Program> host) =>
        host.Services.GetRequiredService<IOptionsMonitor<CookieAuthenticationOptions>>().Get(CookieAuthenticationDefaults.AuthenticationScheme);

    /// <summary>The login cookie of the previous release: provider, user id and name only.</summary>
    protected string CookieOfPreviousRelease(WebApplicationFactory<Program> host)
    {
        var options = CookieOptions(host);
        var properties = new AuthenticationProperties { IssuedUtc = time.GetUtcNow(), ExpiresUtc = time.GetUtcNow() + SquirrelAuth.CookieLifetime };
        var ticket = new AuthenticationTicket(SquirrelAuth.Principal(Me.Provider, Me.UserId, "old"), properties, CookieAuthenticationDefaults.AuthenticationScheme);
        return $"{options.Cookie.Name}={options.TicketDataFormat.Protect(ticket)}";
    }

    /// <summary>Signs in at GitHub (77 unless another id is given) and returns the client and its login cookie.</summary>
    protected async Task<(HttpClient Client, string Cookie)> SignInWithCookie(WebApplicationFactory<Program> host, string id = "77")
    {
        var client = Client(host);
        var challenge = await client.GetAsync("/.auth/login/github");
        var state = QueryHelpers.ParseQuery(challenge.Headers.Location!.Query)["state"].ToString();
        var response = await client.GetAsync($"/signin-github?code={id}&state={Uri.EscapeDataString(state)}");
        Assert.Equal(HttpStatusCode.Redirect, response.StatusCode);
        var options = CookieOptions(host);
        var cookie = response.Headers.GetValues("Set-Cookie").Single(c => c.StartsWith(options.Cookie.Name + "=", StringComparison.Ordinal));
        return (client, cookie.Split(';')[0]);
    }

    protected static System.Security.Claims.ClaimsPrincipal Read(WebApplicationFactory<Program> host, string cookie)
    {
        var options = CookieOptions(host);
        return options.TicketDataFormat.Unprotect(cookie[(options.Cookie.Name!.Length + 1)..])!.Principal;
    }
}
