using System.Text.Json;
using Squirrel.Core;

namespace Squirrel.Pipeline;

public static class PostSources
{
    public const string Caption = "caption";
    public const string Comments = "comments";
    public const string Speech = "speech";
    public const string Screen = "screen";

    public static readonly IReadOnlyList<string> InOrder = [Caption, Comments, Speech, Screen];
}

public sealed record PostBlock(string Source, string Text);

public sealed record PostSource(CaptureItem Item, Func<CancellationToken, Task<PostMedia?>> Media);

public sealed record PostMedia(string? VideoPath, IReadOnlyList<string> PhotoPaths);

public interface IPostReader
{
    string Source { get; }

    bool CanRead(CaptureItem item);

    Task<IReadOnlyList<PostBlock>> ReadAsync(PostSource source, CancellationToken ct);
}

/// <summary>
/// The parts of the stored <c>text</c> of a post: an Instagram text is the caption, then the transcript, then the comments of the author;
/// a YouTube text is the description and then the transcript.
/// </summary>
internal static class StoredText
{
    private const string Transcript = "\n\nTranscript:\n";
    private const string AuthorComments = "\n\nAuthor comments:\n";

    public const string OnScreen = "\n\nOn the screen:\n";

    public static async Task<(string Caption, string Speech)> InstagramAsync(IContentStore content, string itemId, CancellationToken ct)
    {
        var text = await content.ReadAsync(itemId, Artifacts.Text, ct) ?? "";
        if (text.IndexOf(AuthorComments, StringComparison.Ordinal) is var comments and >= 0)
        {
            text = text[..comments];
        }

        if (text.IndexOf(OnScreen, StringComparison.Ordinal) is var screen and >= 0)
        {
            text = text[..(screen + 2)];
        }

        var at = text.IndexOf(Transcript, StringComparison.Ordinal);
        var caption = at < 0 ? text : text[..at];
        if (caption.StartsWith("Instagram ", StringComparison.Ordinal) && caption.IndexOf("\n\n", StringComparison.Ordinal) is var first and >= 0)
        {
            caption = caption[(first + 2)..].TrimEnd('\n');
        }

        return (caption, at < 0 ? "" : text[(at + Transcript.Length)..]);
    }

    public static async Task<(string Caption, string Speech)> YouTubeAsync(IContentStore content, string itemId, CancellationToken ct)
    {
        var text = await content.ReadAsync(itemId, Artifacts.Text, ct) ?? "";
        string? title = null;
        string? description = null;
        if (await content.ReadAsync(itemId, Artifacts.VideoJson, ct) is { } json)
        {
            using var video = JsonDocument.Parse(json);
            title = AutomaticTags.Text(video.RootElement, "title");
            description = AutomaticTags.Text(video.RootElement, "description");
        }

        var head = $"Description:\n{description}";
        if (!string.IsNullOrWhiteSpace(description))
        {
            text = text == head ? "" : text.StartsWith(head + "\n\n", StringComparison.Ordinal) ? text[(head.Length + 2)..] : text;
        }

        return (string.Join("\n\n", new[] { title, description }.Where(p => !string.IsNullOrWhiteSpace(p))), text);
    }
}

public sealed class CaptionReader(IContentStore content) : IPostReader
{
    public string Source => PostSources.Caption;

    public bool CanRead(CaptureItem item) => item.SourceType is SourceTypes.Instagram or SourceTypes.YouTube;

    public async Task<IReadOnlyList<PostBlock>> ReadAsync(PostSource source, CancellationToken ct)
    {
        var (caption, _) = source.Item.SourceType == SourceTypes.YouTube
            ? await StoredText.YouTubeAsync(content, source.Item.Id, ct)
            : await StoredText.InstagramAsync(content, source.Item.Id, ct);
        return [new PostBlock(Source, caption)];
    }
}

public sealed class SpeechReader(IContentStore content) : IPostReader
{
    public string Source => PostSources.Speech;

    public bool CanRead(CaptureItem item) => item.SourceType is SourceTypes.Instagram or SourceTypes.YouTube;

    public async Task<IReadOnlyList<PostBlock>> ReadAsync(PostSource source, CancellationToken ct)
    {
        var (_, speech) = source.Item.SourceType == SourceTypes.YouTube
            ? await StoredText.YouTubeAsync(content, source.Item.Id, ct)
            : await StoredText.InstagramAsync(content, source.Item.Id, ct);
        return [new PostBlock(Source, speech)];
    }
}

public sealed class CommentsReader(IContentStore content) : IPostReader
{
    public string Source => PostSources.Comments;

    public bool CanRead(CaptureItem item) => item.SourceType == SourceTypes.Instagram;

    public async Task<IReadOnlyList<PostBlock>> ReadAsync(PostSource source, CancellationToken ct)
    {
        var json = await content.ReadAsync(source.Item.Id, Artifacts.Comments, ct);
        var comments = json is null ? [] : JsonSerializer.Deserialize<List<CommentRead>>(json, SquirrelJson.Options) ?? [];
        return [new PostBlock(Source, string.Join("\n", comments.Select(c => c.Text.Trim()).Where(t => t.Length > 0)))];
    }
}
