using System.Diagnostics.CodeAnalysis;
using System.Globalization;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace Squirrel.Core;

/// <summary>Validates a POST body and builds the CaptureItem to store.</summary>
public static partial class CaptureValidator
{
    /// <summary>The stored item shape. Every new item gets it, also from a v1 body.</summary>
    public const int ItemSchemaVersion = 2;
    public const int MaxNoteLength = 2000;
    public const int MaxTitleLength = 1000;
    public const int MaxDisplayTitleLength = 80;
    public const int MaxTextLength = 20000;

    /// <summary>The fixed-width UTC format of capturedAt and receivedAt. Fixed width keeps string order equal to time order in Cosmos.</summary>
    public const string TimestampFormat = "yyyy-MM-dd'T'HH:mm:ss.fff'Z'";

    /// <summary>
    /// Builds the item to store. <paramref name="owner"/> is the owner to store on the item (contract v8, D97);
    /// the capture routes pass the caller's owner, and null leaves the item without an owner.
    /// </summary>
    public static bool TryBuildItem(
        CaptureRequest? request,
        DateTimeOffset receivedAt,
        [NotNullWhen(true)] out CaptureItem? item,
        [NotNullWhen(false)] out ErrorResponse? error,
        ItemOwner? owner = null)
    {
        item = null;
        request = WithoutNul(request);
        error = Check(request);
        if (error is not null)
        {
            return false;
        }

        // The server ignores tags in a v1 body. In a v2 body, absent or null means no tags.
        var tags = request!.SchemaVersion == 2 && request.Tags is { ValueKind: not JsonValueKind.Null } rawTags
            ? TagRules.FromJson(rawTags)
            : [];
        if (tags is null)
        {
            error = TagRules.InvalidTags();
            return false;
        }

        var url = UrlResolver.Resolve(request.Url, request.Text, request.Title);
        if (url is null)
        {
            error = new ErrorResponse("no-url", "No http or https URL found in url, text or title.");
            return false;
        }

        item = new CaptureItem(
            Id: request.Id!,
            SchemaVersion: ItemSchemaVersion,
            Url: url,
            Title: Truncate(request.Title, MaxTitleLength),
            Text: Truncate(request.Text, MaxTextLength),
            Note: request.Note,
            SourceType: SourceTypes.FromUrl(url),
            Status: CaptureStatus.Captured,
            CapturedAt: FormatTimestamp(ParseTimestamp(request.CapturedAt!)!.Value),
            ReceivedAt: FormatTimestamp(receivedAt),
            Client: request.Client!,
            Summary: null,
            Steps: [],
            Tags: tags,
            ArchivedAt: null,
            UpdatedAt: FormatTimestamp(receivedAt))
        {
            Owner = owner,
        };
        return true;
    }

    /// <summary>Removes NUL (U+0000) from a client string: PostgreSQL cannot store it in text (SEC-8).</summary>
    public static string? StripNul(string? value) => value?.Contains('\0') == true ? value.Replace("\0", "", StringComparison.Ordinal) : value;

    private static CaptureRequest? WithoutNul(CaptureRequest? request) =>
        request is null
            ? null
            : request with { Url = StripNul(request.Url), Title = StripNul(request.Title), Text = StripNul(request.Text), Note = StripNul(request.Note), Client = StripNul(request.Client) };

    /// <summary>Cuts the value to at most max characters. It does not split a surrogate pair.</summary>
    public static string? Truncate(string? value, int max)
    {
        if (value is null || value.Length <= max)
        {
            return value;
        }

        var length = char.IsHighSurrogate(value[max - 1]) ? max - 1 : max;
        return value[..length];
    }

    public static string FormatTimestamp(DateTimeOffset value) =>
        value.UtcDateTime.ToString(TimestampFormat, CultureInfo.InvariantCulture);

    /// <summary>Parses an ISO 8601 date-time with a time zone designator (Z or +hh:mm). Returns null for any other form.</summary>
    public static DateTimeOffset? ParseTimestamp(string value) =>
        IsoTimestamp().IsMatch(value)
        && DateTimeOffset.TryParse(value, CultureInfo.InvariantCulture, DateTimeStyles.None, out var parsed)
            ? parsed
            : null;

    private static ErrorResponse? Check(CaptureRequest? request)
    {
        if (request is null)
        {
            return new ErrorResponse("invalid-body", "The body must be a JSON object.");
        }

        if (request.SchemaVersion is not (1 or 2))
        {
            return new ErrorResponse("unsupported-schema-version", "schemaVersion must be 1 or 2.");
        }

        if (request.Id is null || !Guid.TryParseExact(request.Id, "D", out _))
        {
            return new ErrorResponse("invalid-id", "id must be a UUID (8-4-4-4-12 hex digits).");
        }

        if (request.CapturedAt is null || ParseTimestamp(request.CapturedAt) is null)
        {
            return new ErrorResponse("invalid-captured-at", "capturedAt must be an ISO 8601 date-time with a time zone, for example 2026-11-27T20:15:00.000Z.");
        }

        if (string.IsNullOrWhiteSpace(request.Client))
        {
            return new ErrorResponse("invalid-client", "client is required, for example pwa/1.");
        }

        if (request.Note is { Length: > MaxNoteLength })
        {
            return NoteTooLong();
        }

        return null;
    }

    public static ErrorResponse NoteTooLong() => new("note-too-long", $"note must be at most {MaxNoteLength} characters.");

    [GeneratedRegex(@"^\d{4}-\d{2}-\d{2}T\d{2}:\d{2}:\d{2}(\.\d{1,7})?(Z|[+-]\d{2}:\d{2})$", RegexOptions.CultureInvariant)]
    private static partial Regex IsoTimestamp();
}
