using System.Text.Json;
using System.Text.Json.Nodes;
using Squirrel.Core;

namespace Squirrel.Pipeline;

/// <summary>One comment of a reel, reduced to what the step keeps.</summary>
public sealed record CommentRead(string Text, bool IsAuthor, bool IsPinned);

/// <summary>
/// Extract for an Instagram reel (#387): runs the reel extract handler it wraps, then reads the embedded comments with yt-dlp (D75 proxy)
/// and keeps only the author's own replies and the pinned comment. Every other comment is dropped before storage. The kept comments go
/// into the artifact <c>comments</c> and into <c>text</c> after the caption, so <c>follow</c> and <c>research</c> see the links.
/// A comment problem never fails the item: the reason is in <c>commentsError</c>.
/// </summary>
public sealed class InstagramComments(IHandler inner, IYtDlpRunner runner, PublicAddressProxy proxy) : IHandler
{
    private static readonly TimeSpan CommentTimeout = TimeSpan.FromSeconds(90);

    public string Step => PipelineSteps.Extract;

    public string Name => "InstagramComments";

    public string Version => "1";

    public string Configuration => $"inner={inner.Name}/{inner.Version}\n{inner.Configuration}";

    public IReadOnlyList<string> Inputs => inner.Inputs;

    public IReadOnlyList<string> Outputs => [.. inner.Outputs, Artifacts.Comments];

    public bool CanHandle(CaptureItem item) => QueueLanes.IsReel(item.SourceType, item.Url) && inner.CanHandle(item);

    public static IReadOnlyList<CommentRead> KeepAuthorOnly(IEnumerable<CommentRead> all) =>
        all.Where(c => (c.IsAuthor || c.IsPinned) && !string.IsNullOrWhiteSpace(c.Text)).ToList();

    public async Task<StepOutcome> RunAsync(PipelineContext context, CancellationToken cancellationToken)
    {
        var outcome = await inner.RunAsync(context, cancellationToken);
        if (outcome.Status != StepStatus.Done || outcome.Result is null || context.Text is null)
        {
            return outcome;
        }

        var kept = new List<CommentRead>();
        string? error = null;
        try
        {
            var page = context.Page ?? throw new InvalidOperationException("The extract step needs a fetched page.");
            kept.AddRange(KeepAuthorOnly(await ReadAsync(page.FinalUrl, cancellationToken)));
        }
        catch (Exception ex) when (ex is JsonException or HttpRequestException or TimeoutException or InvalidOperationException)
        {
            error = $"comments-failed: {ex.Message}";
        }

        context.Set(Artifacts.Comments, JsonSerializer.Serialize(kept, SquirrelJson.Options));
        outcome.Result["commentsKept"] = kept.Count;
        if (error is not null)
        {
            outcome.Result["commentsError"] = error;
        }

        if (kept.Count > 0)
        {
            context.Text = $"{context.Text}\n\nAuthor comments:\n{string.Join("\n", kept.Select(c => $"- {c.Text.Trim()}"))}";
            outcome.Result["textLength"] = context.Text.Length;
            outcome.Result["contentLength"] = context.Text.Length;
        }

        return outcome;
    }

    private async Task<IReadOnlyList<CommentRead>> ReadAsync(Uri pageUrl, CancellationToken cancellationToken)
    {
        // The path is rebuilt from the shortcode, as in InstagramReelTranscript (D75).
        var parts = pageUrl.AbsolutePath.Split('/', StringSplitOptions.RemoveEmptyEntries);
        var i = Array.FindIndex(parts, p => p is "reel" or "reels");
        if (i < 0 || i + 1 >= parts.Length || !parts[i + 1].All(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '_'))
        {
            throw new InvalidOperationException("no reel shortcode in the URL.");
        }

        var mark = proxy.Mark;
        var result = await runner.RunAsync(
        [
            "--ignore-config", "--no-config-locations", "--use-extractors", "instagram", "-4", "--no-playlist", "--sleep-requests", "1",
            "--socket-timeout", "20", "--no-warnings", "--no-cache-dir", "--proxy", $"http://127.0.0.1:{proxy.Port}",
            "--skip-download", "--dump-single-json", "--", $"https://www.instagram.com/reel/{parts[i + 1]}/",
        ], CommentTimeout, cancellationToken);
        if (proxy.BlockedSince(mark) is [var blocked, ..])
        {
            throw new InvalidOperationException($"blocked-address: {blocked}");
        }

        if (result.ExitCode != 0)
        {
            var line = result.Stderr.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).FirstOrDefault() ?? $"exit code {result.ExitCode}";
            throw new InvalidOperationException(line);
        }

        // Live check (yt-dlp 2026.12.12): comments have author, author_id and text only. No author_is_uploader and no is_pinned.
        // So the author is the comment whose author_id is the reel's uploader_id, or whose author is its channel or uploader name.
        // The two flags are still read, for a yt-dlp version that sets them.
        var root = JsonNode.Parse(result.Stdout);
        var ids = new[] { root?["uploader_id"], root?["channel_id"] }.Select(n => n?.ToString()).Where(v => !string.IsNullOrEmpty(v)).ToHashSet();
        var names = new[] { root?["channel"], root?["uploader"] }.Select(n => n?.ToString()).Where(v => !string.IsNullOrEmpty(v)).ToHashSet(StringComparer.OrdinalIgnoreCase);
        return root?["comments"] is JsonArray comments
            ? comments.OfType<JsonObject>().Select(c => new CommentRead(
                c["text"]?.GetValue<string>() ?? "",
                c["author_is_uploader"]?.GetValue<bool>() is true || ids.Contains(c["author_id"]?.ToString() ?? "") || names.Contains(c["author"]?.ToString() ?? ""),
                c["is_pinned"]?.GetValue<bool>() is true)).ToList()
            : [];
    }
}
