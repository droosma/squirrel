using System.Text.Json;
using Squirrel.Core;

namespace Squirrel.Pipeline;

/// <summary>At most this many posts get the <c>screen</c> call in one UTC day. The count is of this worker process.</summary>
public sealed class ScreenBudget(TimeProvider time, int perDay = ScreenBudget.PostsPerDay)
{
    public const int PostsPerDay = 60;

    private readonly Lock gate = new();
    private readonly HashSet<string> posts = new(StringComparer.Ordinal);
    private DateOnly day;

    public bool HasPlace(string itemId)
    {
        lock (gate)
        {
            return Free(itemId);
        }
    }

    public bool TryTake(string itemId)
    {
        lock (gate)
        {
            if (!Free(itemId))
            {
                return false;
            }

            posts.Add(itemId);
            return true;
        }
    }

    private bool Free(string itemId)
    {
        var today = DateOnly.FromDateTime(time.GetUtcNow().UtcDateTime);
        if (today != day)
        {
            day = today;
            posts.Clear();
        }

        return posts.Contains(itemId) || posts.Count < perDay;
    }
}

/// <summary>A login or usage-limit failure of the call of a reader: the step stops with it.</summary>
public sealed class ReaderStoppedException(string status, string error) : Exception(error)
{
    public string Status => status;
}

public sealed record ScreenBlocks(int Version, IReadOnlyList<PostBlock> Blocks)
{
    public static async Task<ScreenBlocks?> ReadAsync(IContentStore content, string itemId, CancellationToken ct) =>
        await content.ReadAsync(itemId, Artifacts.Screen, ct) is { } json ? JsonSerializer.Deserialize<ScreenBlocks>(json, SquirrelJson.Options) : null;

    public static string TextOf(IReadOnlyList<PostBlock> blocks) =>
        string.Join("\n\n", blocks.Select(b => b.Text).Where(t => !string.IsNullOrWhiteSpace(t)));
}

/// <summary>The reader <c>screen</c> (docs/pipeline-contract.md "Screen"): the frames of a video and the photos of a post, read by Claude.</summary>
public sealed class ScreenReader(IClaudeCli cli, PictureFrames frames, ScreenBudget budget, ClaudeOptions options) : IPostReader
{
    private const int MaxHeadline = 200;
    private const int MaxName = 200;
    private const int MaxSaid = 500;
    private const int MaxRating = 40;
    private const int MaxLines = 30;

    public static PromptFile Prompt => PromptFile.Load("things.screen");

    public string Source => PostSources.Screen;

    public bool CanRead(CaptureItem item) => item.SourceType is SourceTypes.Instagram or SourceTypes.YouTube;

    public async Task<IReadOnlyList<PostBlock>> ReadAsync(PostSource source, CancellationToken ct)
    {
        if (!budget.HasPlace(source.Item.Id))
        {
            throw LimitReached();
        }

        if (await source.Media(ct) is not { } media || (media.VideoPath ?? media.PhotoPaths.FirstOrDefault()) is not { } first)
        {
            return [];
        }

        var folder = Path.GetDirectoryName(first)!;
        var pictures = new List<string>();
        var intro = "";
        if (media.VideoPath is { } video)
        {
            var (sheets, seconds) = await frames.SheetsAsync(video, folder, ct);
            pictures.AddRange(sheets);
            intro = sheets.Count > 0 ? $"Contact sheets of a video of {seconds} seconds. " : "";
        }

        var photos = await frames.PhotosAsync(media.PhotoPaths, folder, ct);
        pictures.AddRange(photos);
        intro += photos.Count > 0 ? $"The last {photos.Count} picture(s) are photos of the post. " : "";
        if (pictures.Count == 0)
        {
            return [];
        }

        if (!budget.TryTake(source.Item.Id))
        {
            throw LimitReached();
        }

        var data = new List<byte[]>();
        foreach (var picture in pictures)
        {
            data.Add(await File.ReadAllBytesAsync(picture, ct));
        }

        var prompt = Prompt;
        var output = await cli.RunAsync(
            ClaudePictures.Arguments(prompt.Model ?? options.Model, prompt.Schema, prompt.SystemText()),
            ClaudePictures.Message(intro + prompt.RequestText(), data), options.Timeout, ct);
        var envelope = ClaudeOutput.ParseEnvelope(ClaudePictures.Result(output));
        return envelope.Kind switch
        {
            ClaudeOutputKind.AuthFailure => throw new ReaderStoppedException(StepStatus.BlockedAuth, envelope.Error!),
            ClaudeOutputKind.QuotaLimit => throw new ReaderStoppedException(StepStatus.BlockedQuota, envelope.Error!),
            ClaudeOutputKind.Error => throw new InvalidOperationException(envelope.Error),
            _ => Blocks(envelope.Structured),
        };
    }

    private const string DayLimit = "screen-day-limit";

    public static bool IsDayLimit(Exception exception) => exception.Data.Contains(DayLimit);

    private static InvalidOperationException LimitReached() =>
        new($"the limit of {ScreenBudget.PostsPerDay} posts in a day is reached.") { Data = { [DayLimit] = true } };

    private IReadOnlyList<PostBlock> Blocks(JsonElement root)
    {
        var lines = new List<string>();
        if (Value(root, "headline", MaxHeadline) is { Length: > 0 } headline)
        {
            lines.Add(headline);
        }

        if (root.TryGetProperty("things", out var things) && things.ValueKind == JsonValueKind.Array)
        {
            lines.AddRange(things.EnumerateArray().Where(t => t.ValueKind == JsonValueKind.Object && Value(t, "name", MaxName).Length > 0).Take(MaxLines)
                .Select(t => $"{Value(t, "name", MaxName)} | {Value(t, "maker", MaxName)} | {Value(t, "said", MaxSaid)} | {Value(t, "rating", MaxRating)}"));
        }

        return lines.Count > 0 ? [new PostBlock(Source, string.Join('\n', lines))] : [];
    }

    /// <summary>One value of one line: no line break and no column mark.</summary>
    private static string Value(JsonElement element, string name, int max) =>
        element.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String
            ? CaptureValidator.Truncate(string.Join(' ', value.GetString()!.Replace('|', '/').Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries)), max)!
            : "";
}
