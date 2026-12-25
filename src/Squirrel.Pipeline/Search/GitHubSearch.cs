using Microsoft.Extensions.Logging;
using Squirrel.Core;

namespace Squirrel.Pipeline;

/// <summary>
/// Repositories of GitHub. Not <see cref="GitHubClient"/>: that one sends the token and retries, and a source search does neither.
/// </summary>
public sealed class GitHubSearch(HttpClient http, TimeProvider time, ILogger<GitHubSearch> logger)
    : SourceSearch(http, time, logger, TimeSpan.FromSeconds(6))
{
    public override string Place => "github";

    protected override Uri Request(string words) =>
        new($"https://api.github.com/search/repositories?q={Uri.EscapeDataString(words)}&per_page={MaxResults}");

    protected override IEnumerable<FoundSource> Read(byte[] answer) =>
        JsonAnswer.Objects(answer, "items").Select(repo => new FoundSource(
            JsonAnswer.Text(repo, "full_name"), JsonAnswer.Text(repo, "html_url"), JsonAnswer.Text(repo, "description")));
}
