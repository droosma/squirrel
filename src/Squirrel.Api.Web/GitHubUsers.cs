using System.Net;
using System.Net.Http.Headers;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace Squirrel.Api.Web;

/// <summary>A public GitHub user. <see cref="Id"/> is the numeric id, the immutable user id of the GitHub login.</summary>
public sealed record GitHubUser(string Id, string Login, string? Name);

/// <summary>Public lookup of a GitHub user by login.</summary>
public interface IGitHubUsers
{
    /// <summary>
    /// The user with this login, or null when GitHub has none (an organisation is not a user).
    /// Throws <see cref="GitHubUnavailableException"/> when GitHub gives no usable answer.
    /// </summary>
    Task<GitHubUser?> FindAsync(string login, CancellationToken ct);
}

public sealed class GitHubUnavailableException(string message, Exception? inner = null) : Exception(message, inner);

/// <summary><c>GET https://api.github.com/users/{login}</c>, without a token.</summary>
public sealed partial class GitHubUsers(HttpClient http) : IGitHubUsers
{
    public static void Configure(HttpClient http)
    {
        http.BaseAddress = new Uri("https://api.github.com/");
        http.Timeout = TimeSpan.FromSeconds(10);
        // GitHub refuses a request without a User-Agent.
        http.DefaultRequestHeaders.UserAgent.Add(new ProductInfoHeaderValue("Squirrel", null));
        http.DefaultRequestHeaders.Accept.Add(new MediaTypeWithQualityHeaderValue("application/vnd.github+json"));
    }

    // \A and \z, not ^ and $: $ also matches before a line break at the end.
    [GeneratedRegex(@"\A[A-Za-z0-9-]{1,39}\z")]
    private static partial Regex LoginPattern();

    public async Task<GitHubUser?> FindAsync(string login, CancellationToken ct)
    {
        if (!LoginPattern().IsMatch(login))
        {
            return null;
        }

        try
        {
            using var response = await http.GetAsync($"users/{login}", ct);
            if (response.StatusCode == HttpStatusCode.NotFound)
            {
                return null;
            }

            if (response.StatusCode != HttpStatusCode.OK)
            {
                throw new GitHubUnavailableException($"GitHub answered {(int)response.StatusCode}.");
            }

            using var document = JsonDocument.Parse(await response.Content.ReadAsStringAsync(ct));
            var user = document.RootElement;
            if (user.GetProperty("type").GetString() != "User")
            {
                return null;
            }

            return new GitHubUser(
                user.GetProperty("id").GetInt64().ToString(System.Globalization.CultureInfo.InvariantCulture),
                user.GetProperty("login").GetString() ?? throw new GitHubUnavailableException("The GitHub answer has no login."),
                user.TryGetProperty("name", out var name) ? name.GetString() : null);
        }
        catch (Exception e) when (!ct.IsCancellationRequested
            && e is HttpRequestException or OperationCanceledException or JsonException or KeyNotFoundException or InvalidOperationException or FormatException)
        {
            throw new GitHubUnavailableException("GitHub cannot be reached or gave no usable answer.", e);
        }
    }
}
