using System.Net;
using System.Security.Claims;
using System.Text.Encodings.Web;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Squirrel.Api.Web;

namespace Squirrel.Tests;

/// <summary>
/// The web host with in-memory adapters, fake login off and allow-list "github:42".
/// With <c>testAuth</c>, the header X-Test-User ("provider:userId") logs the request in, in place of the cookie.
/// The own addresses are the loopback ones, unless <see cref="RealOwnAddresses"/>: reading the real ones fails when a network
/// interface goes away at that moment, as when a test container stops.
/// </summary>
public sealed class WebHostFactory(string environment = "Development", bool testAuth = false, params (string Key, string? Value)[] settings)
    : WebApplicationFactory<Program>
{
    public const string TestUserHeader = "X-Test-User";

    public bool RealOwnAddresses { get; init; }

    private static readonly (string, string?)[] Defaults =
    [
        ("Auth:AllowedUsers", "github:42"),
        ("Auth:FakeLogin:Enabled", "false"),
        ("Store:Provider", "InMemory"),
        ("Queue:Provider", "InMemory"),
        ("Web:Root", "../../web"),
    ];

    /// <summary>An HTTPS client that keeps cookies (the login cookie is Secure) and does not follow redirects.</summary>
    public HttpClient Client() =>
        CreateClient(new WebApplicationFactoryClientOptions { BaseAddress = new Uri("https://localhost"), AllowAutoRedirect = false });

    protected override void ConfigureWebHost(IWebHostBuilder builder)
    {
        builder.UseEnvironment(environment);
        foreach (var (key, value) in Defaults.Concat(settings))
        {
            builder.UseSetting(key, value);
        }

        if (!RealOwnAddresses)
        {
            builder.ConfigureTestServices(services => services.AddSingleton<InterfaceAddresses>(() => [IPAddress.Loopback, IPAddress.IPv6Loopback]));
        }

        if (testAuth)
        {
            builder.ConfigureTestServices(services =>
            {
                services.AddAuthentication().AddScheme<AuthenticationSchemeOptions, TestUserHandler>("Test", null);
                services.Configure<AuthenticationOptions>(options => options.DefaultAuthenticateScheme = "Test");
            });
        }
    }

    private sealed class TestUserHandler(IOptionsMonitor<AuthenticationSchemeOptions> options, ILoggerFactory logger, UrlEncoder encoder)
        : AuthenticationHandler<AuthenticationSchemeOptions>(options, logger, encoder)
    {
        protected override Task<AuthenticateResult> HandleAuthenticateAsync()
        {
            if (Request.Headers[TestUserHeader].FirstOrDefault()?.Split(':', 2) is not [var provider, var userId])
            {
                return Task.FromResult(AuthenticateResult.NoResult());
            }

            var principal = SquirrelAuth.Principal(provider, userId, "test user");
            return Task.FromResult(AuthenticateResult.Success(new AuthenticationTicket(principal, "Test")));
        }
    }
}
