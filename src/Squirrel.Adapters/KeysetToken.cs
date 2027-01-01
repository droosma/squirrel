using System.Buffers.Text;
using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Squirrel.Core;

namespace Squirrel.Adapters;

/// <summary>
/// Opaque continuation token for keyset paging on (timestamp, id): base64url of
/// "filter fingerprint|timestamp|id" of the last item on the page. The timestamp is capturedAt for captures and
/// queuedAt for the reading queue and createdAt for the asks. Used by the in-memory and Postgres stores.
/// The fingerprint binds the token to the filter set of the query that returned it (docs/capture-contract.md,
/// GET /api/captures): a token that was not returned by an earlier response for the same filters is invalid,
/// and the store answers 400 invalid-continuation-token, never a 500.
/// </summary>
internal static class KeysetToken
{
    /// <summary>A keyset position. <see cref="CapturedAt"/> is always UTC, whatever offset the token carried.</summary>
    public sealed record Position(DateTimeOffset CapturedAt, string Id);

    /// <summary>The token after the item with <paramref name="capturedAt"/> (contract format) and <paramref name="id"/>, for the filters of <paramref name="query"/>.</summary>
    public static string Encode(CaptureQuery query, string capturedAt, string id) => Encode(Fingerprint(query), capturedAt, id);

    /// <summary>The token after the queue entry with <paramref name="queuedAt"/> and <paramref name="id"/>, for the sort and filters of <paramref name="query"/>.</summary>
    public static string Encode(QueueQuery query, string queuedAt, string id) => Encode(Fingerprint(query), queuedAt, id);

    /// <summary>
    /// Throws <see cref="InvalidContinuationTokenException"/> when <paramref name="token"/> is not a value from
    /// <see cref="Encode"/> for the filters of <paramref name="query"/>: malformed, from another filter set, or without
    /// a filter binding. The id must hold no control characters and the timestamp is normalised to UTC, so a crafted
    /// token never reaches a store query: a non-zero offset is accepted as the instant it names, and PostgreSQL
    /// (Npgsql) would otherwise reject a <c>timestamptz</c> parameter that carries an offset (#450, finding 1).
    /// </summary>
    public static Position Decode(CaptureQuery query, string token) => Decode(Fingerprint(query), token);

    /// <summary>Like <see cref="Decode(CaptureQuery, string)"/>, for the sort and filters of a reading queue query.</summary>
    public static Position Decode(QueueQuery query, string token) => Decode(Fingerprint(query), token);

    /// <summary>The token after the ask with <paramref name="createdAt"/> and <paramref name="id"/>. The ask list has no filters.</summary>
    public static string EncodeAsks(string createdAt, string id) => Encode(AskFingerprint, createdAt, id);

    /// <summary>Like <see cref="Decode(CaptureQuery, string)"/>, for the ask list.</summary>
    public static Position DecodeAsks(string token) => Decode(AskFingerprint, token);

    /// <summary>The token after the part that ends with the topic link of this number.</summary>
    public static string EncodeTopicItems(long link) => link.ToString(CultureInfo.InvariantCulture);

    /// <summary>The link number that the next part stays below. Without a token: above every link.</summary>
    public static long DecodeTopicItems(string? token) =>
        token is null ? long.MaxValue
        : long.TryParse(token, NumberStyles.None, CultureInfo.InvariantCulture, out var link) ? link
        : throw new InvalidContinuationTokenException();

    public static string Encode(LearningQuery query, int sources, int links, string createdAt, string id) =>
        Encode(Fingerprint(query), createdAt, string.Create(CultureInfo.InvariantCulture, $"{sources},{links},{id}"));

    public static (int Sources, int Links, string CreatedAt, string Id) Decode(LearningQuery query, string token)
    {
        var position = Decode(Fingerprint(query), token);
        return position.Id.Split(',', 3) is [var first, var second, { Length: > 0 } id]
            && int.TryParse(first, NumberStyles.None, CultureInfo.InvariantCulture, out var sources)
            && int.TryParse(second, NumberStyles.None, CultureInfo.InvariantCulture, out var links)
            ? (sources, links, CaptureValidator.FormatTimestamp(position.CapturedAt), id)
            : throw new InvalidContinuationTokenException();
    }

    private static string Fingerprint(LearningQuery query) =>
        Hash(JsonSerializer.Serialize(new { learningSort = query.Sort, todo = query.Todo, topicId = query.TopicId }));

    private static string Encode(string fingerprint, string at, string id) =>
        Base64Url.EncodeToString(Encoding.UTF8.GetBytes(fingerprint + "|" + at + "|" + id));

    private static Position Decode(string expectedFingerprint, string token)
    {
        string text;
        try
        {
            text = Encoding.UTF8.GetString(Base64Url.DecodeFromChars(token));
        }
        catch (FormatException ex)
        {
            throw new InvalidContinuationTokenException(ex);
        }

        return text.Split('|', 3) is [var fingerprint, var capturedAt, { Length: > 0 } id]
            && fingerprint == expectedFingerprint
            && !id.Any(char.IsControl)
            && CaptureValidator.ParseTimestamp(capturedAt) is { } at
            ? new Position(at.ToUniversalTime(), id)
            : throw new InvalidContinuationTokenException();
    }

    /// <summary>
    /// The first 9 bytes of the SHA-256 of the filter set in a canonical form: every list sorted and deduplicated
    /// (ordinal), each filter under its own name. Two queries with the same filters get the same fingerprint,
    /// whatever the order of the values; <see cref="CaptureQuery.PageSize"/> is not a filter, so it stays out.
    /// </summary>
    private static string Fingerprint(CaptureQuery query)
    {
        static string[] Sorted(IReadOnlyList<string> values) => values.Order(StringComparer.Ordinal).Distinct(StringComparer.Ordinal).ToArray();
        var canonical = JsonSerializer.Serialize(new
        {
            archived = query.Archived.ToString(),
            sourceTypes = Sorted(query.SourceTypes),
            statuses = Sorted(query.Statuses),
            tags = Sorted(query.Tags),
            terms = Sorted(query.Terms),
            untagged = query.Untagged,
        });
        return Hash(query.Listing is null ? canonical : canonical + query.Listing);
    }

    private static readonly string AskFingerprint = Hash(JsonSerializer.Serialize(new { list = "asks" }));

    private static string Fingerprint(QueueQuery query) =>
        Hash(JsonSerializer.Serialize(new { queueSort = query.Sort, topicId = query.TopicId, tag = query.Tag }));

    private static string Hash(string canonical) => Base64Url.EncodeToString(SHA256.HashData(Encoding.UTF8.GetBytes(canonical)))[..12];
}