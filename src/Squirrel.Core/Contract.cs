using System.Text.Json;
using System.Text.Json.Serialization;

namespace Squirrel.Core;

/// <summary>Body of POST /api/captures (docs/capture-contract.md). Fields are nullable so validation can name the missing field.</summary>
public sealed record CaptureRequest(
    int? SchemaVersion,
    string? Id,
    string? Url,
    string? Title,
    string? Text,
    string? Note,
    string? CapturedAt,
    string? Client);

/// <summary>Body of the 201 and 200 responses of POST /api/captures.</summary>
public sealed record CaptureResponse(string Id, string Status);

/// <summary>Body of a 400 response.</summary>
public sealed record ErrorResponse(string Error, string Message);

/// <summary>Body of the 200 response of GET /api/captures.</summary>
public sealed record CaptureListResponse(IReadOnlyList<CaptureItem> Items, string? ContinuationToken);

/// <summary>One stored capture. Also the Cosmos document (partition key /id).</summary>
public sealed record CaptureItem(
    string Id,
    int SchemaVersion,
    string Url,
    string? Title,
    string? Text,
    string? Note,
    string SourceType,
    string Status,
    string CapturedAt,
    string ReceivedAt,
    string Client,
    string? Summary,
    IReadOnlyList<CaptureStep> Steps);

/// <summary>One processing step result. The Capture port writes no steps.</summary>
public sealed record CaptureStep(
    string Step,
    string Handler,
    string Version,
    string Status,
    string? StartedAt,
    string? FinishedAt,
    JsonElement? Result,
    string? Error);

/// <summary>Message on the processing queue.</summary>
public sealed record ProcessingMessage(string ItemId, string Reason);

public static class CaptureStatus
{
    public const string Captured = "captured";
    public const string Processing = "processing";
    public const string Summarised = "summarised";
    public const string NeedsExtractor = "needs-extractor";
    public const string Failed = "failed";
    public const string BlockedAuth = "blocked-auth";
}

public static class ProcessingReason
{
    public const string Captured = "captured";
    public const string Reprocess = "reprocess";
    public const string Sweep = "sweep";
}

public static class SquirrelJson
{
    /// <summary>camelCase, case-sensitive, numbers only as JSON numbers. Used for HTTP bodies, Cosmos documents and queue messages.</summary>
    public static readonly JsonSerializerOptions Options = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        DefaultIgnoreCondition = JsonIgnoreCondition.Never,
    };
}
