using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.AspNetCore.Authentication.OpenIdConnect;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.AspNetCore.WebUtilities;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.IdentityModel.JsonWebTokens;
using Microsoft.IdentityModel.Tokens;
using Squirrel.Api.Web;

namespace Squirrel.Tests;

/// <summary>The Microsoft sign-in through the real OpenID Connect handler, with a stand-in of Microsoft behind it.</summary>
public sealed class MicrosoftLoginTests : IDisposable
{
    private const string PersonalTenant = MicrosoftAccounts.PersonalTenant;
    private const string WorkTenant = "72f988bf-86f1-41af-91ab-2d7cd011db47";
    private const string ObjectId = "00000000-0000-0000-0000-000000000001";
    private const string ClientId = "11111111-1111-1111-1111-111111111111";

    private readonly StandIn microsoft = new();
    private readonly Logs logs = new();
    private readonly List<IDisposable> disposables = [];

    public void Dispose()
    {
        foreach (var disposable in Enumerable.Reverse(disposables))
        {
            disposable.Dispose();
        }

        microsoft.Dispose();
    }

    private HttpClient Client(string? accounts)
    {
        var factory = new WebHostFactory("Development", false,
        [
            ("Auth:Microsoft:ClientId", ClientId), ("Auth:Microsoft:ClientSecret", "secret"), ("Auth:Microsoft:Accounts", accounts),
        ]);
        var host = factory.WithWebHostBuilder(builder => builder.ConfigureTestServices(services =>
        {
            services.AddSingleton<ILoggerProvider>(logs);
            services.Configure<OpenIdConnectOptions>("aad", options => options.BackchannelHttpHandler = microsoft);
        }));
        var client = host.CreateClient(new WebApplicationFactoryClientOptions { BaseAddress = new Uri("https://localhost"), AllowAutoRedirect = false });
        disposables.AddRange([factory, host, client]);
        return client;
    }

    private static async Task<Uri> Challenge(HttpClient client)
    {
        var response = await client.GetAsync("/.auth/login/aad");
        Assert.Equal(HttpStatusCode.Redirect, response.StatusCode);
        return response.Headers.Location!;
    }

    private static Task<HttpResponseMessage> Callback(HttpClient client, Uri challenge, params (string Key, string Value)[] form)
    {
        var state = QueryHelpers.ParseQuery(challenge.Query)["state"].ToString();
        return client.PostAsync("/signin-oidc", new FormUrlEncodedContent(
            form.Append(("state", state)).ToDictionary(f => f.Item1, f => f.Item2)));
    }

    /// <summary>Signs in as the account of <paramref name="tenant"/> and returns where the host sends the browser.</summary>
    private static async Task<string> SignIn(HttpClient client, Uri challenge, string tenant)
    {
        var nonce = QueryHelpers.ParseQuery(challenge.Query)["nonce"].ToString();
        var response = await Callback(client, challenge, ("code", $"{tenant}|{nonce}"));
        Assert.Equal(HttpStatusCode.Redirect, response.StatusCode);
        return response.Headers.Location!.OriginalString;
    }

    private static async Task<string?> UserId(HttpClient client)
    {
        using var me = JsonDocument.Parse(await client.GetStringAsync("/.auth/me"));
        var principal = me.RootElement.GetProperty("clientPrincipal");
        return principal.ValueKind == JsonValueKind.Null ? null : principal.GetProperty("userId").GetString();
    }

    [Fact]
    public async Task A_personal_account_signs_in_with_an_app_for_personal_accounts_only()
    {
        var client = Client("personal");

        var challenge = await Challenge(client);
        Assert.StartsWith("https://login.microsoftonline.com/consumers/oauth2/v2.0/authorize?", challenge.AbsoluteUri);
        Assert.Equal("/", await SignIn(client, challenge, PersonalTenant));

        Assert.Equal($"{PersonalTenant}:{ObjectId}", await UserId(client));
    }

    [Theory]
    [InlineData(null, PersonalTenant)]
    [InlineData(null, WorkTenant)]
    [InlineData("", WorkTenant)]
    [InlineData("all", WorkTenant)]
    public async Task Without_the_setting_or_with_all_each_account_signs_in_as_before(string? accounts, string tenant)
    {
        var client = Client(accounts);

        var challenge = await Challenge(client);
        Assert.StartsWith("https://login.microsoftonline.com/common/oauth2/v2.0/authorize?", challenge.AbsoluteUri);
        Assert.Equal("/", await SignIn(client, challenge, tenant));

        Assert.Equal($"{tenant}:{ObjectId}", await UserId(client));
    }

    [Fact]
    public async Task With_personal_a_token_of_a_work_tenant_is_refused()
    {
        var client = Client("personal");

        Assert.Equal("/", await SignIn(client, await Challenge(client), WorkTenant));

        Assert.Null(await UserId(client));
    }

    [Fact]
    public void Only_the_issuer_of_personal_accounts_is_accepted_with_personal()
    {
        var personal = $"https://login.microsoftonline.com/{PersonalTenant}/v2.0";

        Assert.Equal(personal, MicrosoftAccounts.ValidatePersonalIssuer(personal, null!, new TokenValidationParameters()));
        Assert.Throws<SecurityTokenInvalidIssuerException>(() => MicrosoftAccounts.ValidatePersonalIssuer(
            $"https://login.microsoftonline.com/{WorkTenant}/v2.0", null!, new TokenValidationParameters()));
    }

    [Fact]
    public void A_wrong_value_stops_the_start_with_a_clear_text()
    {
        var error = Assert.Throws<InvalidOperationException>(() => Client("work"));

        Assert.Contains("Auth:Microsoft:Accounts is \"work\". Use all", error.Message);
    }

    [Theory]
    [InlineData(null, "AADSTS9002346: Application is configured for use by Microsoft Account users only.", "personal", "AADSTS9002346")]
    [InlineData("all", "AADSTS9002331: Application is configured for use by Microsoft Account users only.", "personal", "AADSTS9002331")]
    [InlineData("personal", "AADSTS9002332: Application is configured for use by Azure Active Directory users only.", "all", "AADSTS9002332")]
    [InlineData("personal", "The client does not exist or is not enabled for consumers.", "all", "unauthorized_client")]
    public async Task A_refusal_for_the_accounts_says_which_value_to_choose(string? accounts, string description, string choose, string code)
    {
        var client = Client(accounts);

        var response = await Callback(client, await Challenge(client), ("error", "unauthorized_client"), ("error_description", description + " Trace ID: trace-7"));

        Assert.Equal($"/?signin=microsoft-{choose}", response.Headers.Location!.OriginalString);
        Assert.Contains(logs.Lines, l => l.Contains($"with {code}.", StringComparison.Ordinal));
        Assert.DoesNotContain(logs.Lines, l => l.Contains("Microsoft refused", StringComparison.Ordinal) && l.Contains("trace-7", StringComparison.Ordinal));
    }

    [Theory]
    [InlineData("all", "AADSTS9002332: for Azure Active Directory users only.")]
    [InlineData("personal", "AADSTS65004: User declined to consent.")]
    public async Task Another_refusal_goes_to_the_start_page(string accounts, string description)
    {
        var client = Client(accounts);

        var response = await Callback(client, await Challenge(client), ("error", "access_denied"), ("error_description", description));

        Assert.Equal("/", response.Headers.Location!.OriginalString);
    }

    /// <summary>The discovery document, the keys and the token endpoint. The code of a sign-in is "tenant|nonce".</summary>
    private sealed class StandIn : HttpMessageHandler
    {
        private readonly RSA rsa = RSA.Create(2048);

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var url = request.RequestUri!.AbsoluteUri;
            var segment = request.RequestUri.Segments[1].TrimEnd('/');
            var root = $"https://login.microsoftonline.com/{segment}";
            var issuer = $"https://login.microsoftonline.com/{(segment == "consumers" ? PersonalTenant : "{tenantid}")}/v2.0";
            object answer;
            if (url.EndsWith("/.well-known/openid-configuration", StringComparison.Ordinal))
            {
                answer = new
                {
                    issuer,
                    authorization_endpoint = $"{root}/oauth2/v2.0/authorize",
                    token_endpoint = $"{root}/oauth2/v2.0/token",
                    jwks_uri = $"{root}/discovery/v2.0/keys",
                };
            }
            else if (url.EndsWith("/keys", StringComparison.Ordinal))
            {
                var key = rsa.ExportParameters(false);
                answer = new
                {
                    keys = new[] { new { kty = "RSA", use = "sig", kid = "k1", n = Base64UrlEncoder.Encode(key.Modulus), e = Base64UrlEncoder.Encode(key.Exponent), issuer } },
                };
            }
            else
            {
                var code = QueryHelpers.ParseQuery(await request.Content!.ReadAsStringAsync(cancellationToken))["code"].ToString().Split('|');
                var token = new JsonWebTokenHandler().CreateToken(new SecurityTokenDescriptor
                {
                    Issuer = $"https://login.microsoftonline.com/{code[0]}/v2.0",
                    Audience = ClientId,
                    Claims = new Dictionary<string, object> { ["tid"] = code[0], ["oid"] = ObjectId, ["sub"] = "s", ["nonce"] = code[1] },
                    IssuedAt = DateTime.UtcNow,
                    Expires = DateTime.UtcNow.AddMinutes(5),
                    SigningCredentials = new SigningCredentials(new RsaSecurityKey(rsa) { KeyId = "k1" }, SecurityAlgorithms.RsaSha256),
                });
                answer = new { token_type = "Bearer", access_token = "access", id_token = token };
            }

            return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(JsonSerializer.Serialize(answer), Encoding.UTF8, "application/json") };
        }

        protected override void Dispose(bool disposing)
        {
            if (disposing)
            {
                rsa.Dispose();
            }

            base.Dispose(disposing);
        }
    }

    private sealed class Logs : ILoggerProvider, ILogger
    {
        private readonly System.Collections.Concurrent.ConcurrentQueue<string> lines = new();

        public IEnumerable<string> Lines => lines;

        public ILogger CreateLogger(string categoryName) => this;

        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter) =>
            lines.Enqueue(formatter(state, exception) + exception);

        public void Dispose()
        {
        }
    }
}
