using System.Net;
using System.Net.Http.Headers;
using System.Text.Json;

namespace Squirrel.Api.Web;

public enum CheckOutcome
{
    Valid,

    /// <summary>The client id and secret do not work, and the provider does not say which of the two is wrong.</summary>
    Wrong,

    WrongClientId,

    WrongSecret,

    /// <summary>The app does not accept the accounts of <c>Auth:Microsoft:Accounts</c>.</summary>
    WrongAccounts,

    /// <summary>The provider gave no usable answer.</summary>
    Unreachable,
}

/// <summary>Asks a login provider whether a client id and client secret belong together.</summary>
public interface ILoginAppCheck
{
    /// <summary><paramref name="provider"/> is <see cref="SquirrelAuth.GitHubProvider"/> or <see cref="SquirrelAuth.MicrosoftProvider"/>. <paramref name="personalOnly"/> counts for Microsoft only.</summary>
    Task<CheckOutcome> CheckAsync(string provider, string clientId, string clientSecret, bool personalOnly, CancellationToken ct);
}

/// <summary>
/// Exchanges a dummy code at the token endpoint of the provider: a refusal of the code means that the provider accepted the
/// client, a refusal of the client means that the id or the secret is wrong. It writes no log, so no secret can reach one.
/// </summary>
public sealed class LoginAppCheck(HttpClient http) : ILoginAppCheck
{
    private const string GitHubTokens = "https://github.com/login/oauth/access_token";

    // The shape of a code of a personal account. With free text, Microsoft answers "malformed" before it looks at the client.
    private const string MicrosoftDummyCode = "M.C507_BAY.2.00000000-0000-0000-0000-000000000000";

    /// <summary>AADSTS9002313: the request is malformed. Microsoft gives it without a look at the client.</summary>
    private const int MalformedRequest = 9002313;

    /// <summary>AADSTS7000215 (a wrong secret, also the Secret ID) and AADSTS7000222 (an expired one).</summary>
    private static readonly int[] SecretCodes = [7000215, 7000222];

    /// <summary>AADSTS700016: the directory has no app with this client id.</summary>
    private const int UnknownApp = 700016;

    public static void Configure(HttpClient http)
    {
        http.Timeout = TimeSpan.FromSeconds(10);
        http.DefaultRequestHeaders.UserAgent.Add(new ProductInfoHeaderValue("Squirrel", null));
        http.DefaultRequestHeaders.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
    }

    /// <summary>No redirects: the secret goes to the token endpoint only.</summary>
    public static HttpMessageHandler Handler() => new SocketsHttpHandler { AllowAutoRedirect = false };

    public async Task<CheckOutcome> CheckAsync(string provider, string clientId, string clientSecret, bool personalOnly, CancellationToken ct)
    {
        var gitHub = provider == SquirrelAuth.GitHubProvider;
        var form = new Dictionary<string, string> { ["client_id"] = clientId, ["client_secret"] = clientSecret };
        if (gitHub)
        {
            form["code"] = "squirrel-check";
        }
        else
        {
            form["code"] = MicrosoftDummyCode;
            form["grant_type"] = "authorization_code";
            form["redirect_uri"] = "https://localhost/signin-oidc";
        }

        try
        {
            using var content = new FormUrlEncodedContent(form);
            using var response = await http.PostAsync(gitHub ? GitHubTokens : MicrosoftAccounts.TokenEndpoint(personalOnly), content, ct);
            // GitHub answers 404 for a client id that it does not know.
            if (gitHub && response.StatusCode == HttpStatusCode.NotFound)
            {
                return CheckOutcome.WrongClientId;
            }

            using var document = JsonDocument.Parse(await response.Content.ReadAsStringAsync(ct));
            var answer = document.RootElement;
            var error = answer.GetProperty("error").GetString();
            if (!gitHub && RefusesTheAccounts(answer, personalOnly))
            {
                return CheckOutcome.WrongAccounts;
            }

            return gitHub
                ? error switch
                {
                    "bad_verification_code" => CheckOutcome.Valid,
                    "incorrect_client_credentials" => CheckOutcome.WrongSecret,
                    _ => CheckOutcome.Unreachable,
                }
                : error switch
                {
                    "invalid_grant" when !IsMalformed(answer) => CheckOutcome.Valid,
                    "invalid_client" or "unauthorized_client" when HasCode(answer, SecretCodes) => CheckOutcome.WrongSecret,
                    "invalid_client" or "unauthorized_client" when HasCode(answer, UnknownApp) => CheckOutcome.WrongClientId,
                    "invalid_client" or "unauthorized_client" => CheckOutcome.Wrong,
                    _ => CheckOutcome.Unreachable,
                };
        }
        catch (Exception e) when (!ct.IsCancellationRequested
            && e is HttpRequestException or OperationCanceledException or JsonException or KeyNotFoundException or InvalidOperationException)
        {
            return CheckOutcome.Unreachable;
        }
    }

    private static bool RefusesTheAccounts(JsonElement answer, bool personalOnly)
    {
        var text = answer.TryGetProperty("error_description", out var description) ? description.GetString() : null;
        return MicrosoftAccounts.Refusal(text is null ? null : new InvalidOperationException(text), personalOnly).Choose is not null;
    }

    private static bool IsMalformed(JsonElement answer) => HasCode(answer, MalformedRequest);

    private static bool HasCode(JsonElement answer, params int[] wanted) =>
        answer.TryGetProperty("error_codes", out var codes) && codes.EnumerateArray().Any(c => c.TryGetInt32(out var code) && wanted.Contains(code));
}
