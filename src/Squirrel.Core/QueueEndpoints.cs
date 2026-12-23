using System.Globalization;
using System.Numerics;
using Microsoft.Extensions.Logging;

namespace Squirrel.Core;

/// <summary>
/// The reading queue routes (capture contract v10), scoped to the caller. Self-hosted host only (D47).
/// </summary>
public sealed class QueueEndpoints(IReadingQueueStore queue, ICaptureStore captures, AllowList allowList, OwnerPolicy owners, ILogger<QueueEndpoints> log,
    IContentStore content)
{
    public const int DefaultPageSize = 50, MaxPageSize = 100;

    /// <summary>GET /api/queue. <paramref name="q"/> returns all query string values of a parameter by name (none when absent).</summary>
    public async Task<EndpointResult> ListAsync(CallerIdentity? caller, Func<string, IReadOnlyList<string>> q, CancellationToken ct)
    {
        if (allowList.Deny(caller, log) is { } denied)
        {
            return denied;
        }

        // An empty value counts as absent, except tag (as CaptureQuery). PostgreSQL text cannot hold NUL.
        string? First(string name) => q(name) is [var value, ..] && value.Length > 0 ? CaptureValidator.StripNul(value) : null;

        var sort = First("sort") ?? QueueQuery.Newest;
        if (sort is not (QueueQuery.Newest or QueueQuery.Oldest))
        {
            return Invalid("invalid-filter", "sort must be newest or oldest.");
        }

        var tags = q("tag");
        var tag = tags is [var raw, ..] ? TagRules.Normalize(raw) : null;
        if (tags.Count > 1 || tag is "")
        {
            return Invalid("invalid-filter", "tag can be given once and must contain a letter or digit.");
        }

        var size = DefaultPageSize;
        if (First("pageSize") is { } pageSize)
        {
            // Digits only; BigInteger so that a huge number is capped, not refused.
            if (!BigInteger.TryParse(pageSize, NumberStyles.None, CultureInfo.InvariantCulture, out var number) || number < 1)
            {
                return Invalid("invalid-page-size", $"pageSize must be a whole number from 1 to {MaxPageSize}.");
            }

            size = (int)BigInteger.Min(number, MaxPageSize);
        }

        var query = new QueueQuery(sort, First("topic"), tag, First("continuationToken"), size);
        try
        {
            return new EndpointResult(200, await queue.ListAsync(owners.ScopeFor(caller!).Owner, query, ct));
        }
        catch (InvalidContinuationTokenException)
        {
            return Invalid("invalid-continuation-token", "continuationToken must be a value from an earlier response with the same sort, topic and tag.");
        }
    }

    /// <summary>POST /api/captures/{id}/queue: 204, or 404 when the item is not the caller's.</summary>
    public async Task<EndpointResult> AddAsync(CallerIdentity? caller, string itemId, CancellationToken ct)
    {
        if (allowList.Deny(caller, log) is { } denied)
        {
            return denied;
        }

        // The store does not check the owner. It answers false when the item was deleted after the check.
        var scope = owners.ScopeFor(caller!);
        if (await captures.GetAsync(scope, itemId, ct) is null || !await queue.AddAsync(scope.Owner, itemId, ct))
        {
            return NotFound($"No item with id '{itemId}'.");
        }

        await ReadingEstimator.WriteIfSettledAsync(captures, scope, itemId, content, queue, log);
        return new EndpointResult(204, null);
    }

    /// <summary>POST /api/captures/{id}/done: 204, or 404 when the caller has no unread entry for this id.</summary>
    public async Task<EndpointResult> DoneAsync(CallerIdentity? caller, string itemId, CancellationToken ct)
    {
        if (allowList.Deny(caller, log) is { } denied)
        {
            return denied;
        }

        return await queue.MarkDoneAsync(owners.ScopeFor(caller!).Owner, itemId, ct)
            ? new EndpointResult(204, null)
            : NotFound($"No unread queue entry for id '{itemId}'.");
    }

    private static EndpointResult Invalid(string code, string message) => new(400, new ErrorResponse(code, message));

    private static EndpointResult NotFound(string message) => new(404, new ErrorResponse("not-found", message));
}
