using System.Globalization;
using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.AspNetCore.WebUtilities;
using Microsoft.IdentityModel.JsonWebTokens;
using Microsoft.IdentityModel.Tokens;
using Squirrel.Api.Web;

namespace Squirrel.Tests;

/// <summary>GitHub behind the real handler. The code of a sign-in is the id of the account.</summary>
public sealed class FakeGitHub : HttpMessageHandler
{
    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        var json = request.Method == HttpMethod.Post
            ? $$"""{"access_token":"{{QueryHelpers.ParseQuery(await request.Content!.ReadAsStringAsync(cancellationToken))["code"]}}","token_type":"bearer"}"""
            : $$"""{"id":{{request.Headers.Authorization!.Parameter}},"login":"octocat","name":"The Octocat"}""";
        return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(json, Encoding.UTF8, "application/json") };
    }
}

/// <summary>The discovery document, the keys and the token endpoint. The code of a sign-in is "tenant|nonce", or "tenant|nonce|auth_time".</summary>
public sealed class FakeMicrosoftSignIn(string clientId, string objectId) : HttpMessageHandler
{
    private readonly RSA rsa = RSA.Create(2048);

    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        var url = request.RequestUri!.AbsoluteUri;
        var segment = request.RequestUri.Segments[1].TrimEnd('/');
        var root = $"https://login.microsoftonline.com/{segment}";
        var issuer = $"https://login.microsoftonline.com/{(segment == "consumers" ? MicrosoftAccounts.PersonalTenant : "{tenantid}")}/v2.0";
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
            var claims = new Dictionary<string, object> { ["tid"] = code[0], ["oid"] = objectId, ["sub"] = "s", ["nonce"] = code[1] };
            if (code.Length > 2)
            {
                claims["auth_time"] = long.Parse(code[2], CultureInfo.InvariantCulture);
            }

            var token = new JsonWebTokenHandler().CreateToken(new SecurityTokenDescriptor
            {
                Issuer = $"https://login.microsoftonline.com/{code[0]}/v2.0",
                Audience = clientId,
                Claims = claims,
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
