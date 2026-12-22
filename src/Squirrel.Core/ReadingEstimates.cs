using System.Text.Json;

namespace Squirrel.Core;

/// <summary>The time estimate of an item from its artifacts, without a model call (docs/pipeline-contract.md "Estimate rules").</summary>
public static class ReadingEstimates
{
    private const int CharactersPerWord = 6;
    private const int WordsPerMinute = 230;
    private const int MinimumSeconds = 60;

    /// <summary>
    /// The media duration (<c>watch</c> for YouTube, <c>listen</c> for a podcast), else the reading time of the text (<c>read</c>).
    /// At least 60 seconds. Null when there is nothing to measure.
    /// </summary>
    public static ReadingEstimate? From(string sourceType, string? videoJson, string? episodeJson, int? textLength)
    {
        if (sourceType == SourceTypes.YouTube && Duration(videoJson) is { } video)
        {
            return Estimate(video, "watch");
        }

        if (sourceType == SourceTypes.Podcast && Duration(episodeJson) is { } episode)
        {
            return Estimate(episode, "listen");
        }

        return textLength > 0 ? Estimate(textLength.Value * 60d / (CharactersPerWord * WordsPerMinute), "read") : null;
    }

    private static ReadingEstimate Estimate(double seconds, string kind) => new(Math.Max(MinimumSeconds, (int)seconds), kind);

    /// <summary>The <c>duration</c> of the artifact when it is a number above 0, else null.</summary>
    private static double? Duration(string? json)
    {
        if (json is null)
        {
            return null;
        }

        using var document = JsonDocument.Parse(json);
        return document.RootElement.TryGetProperty("duration", out var duration) && duration.ValueKind == JsonValueKind.Number && duration.GetDouble() > 0
            ? duration.GetDouble()
            : null;
    }
}
