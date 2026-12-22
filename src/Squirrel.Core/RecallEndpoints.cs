using System.Globalization;
using System.Numerics;
using Microsoft.Extensions.Logging;

namespace Squirrel.Core;

/// <summary>The body of GET /api/recall (capture contract v9): the query as sent and the four ranked groups.</summary>
public sealed record RecallResponse(
    string Query,
    IReadOnlyList<RecallItemHit> Items,
    IReadOnlyList<RecallClaimHit> Claims,
    IReadOnlyList<RecallEntityHit> Entities,
    IReadOnlyList<RecallTopicHit> Topics);

/// <summary>A recall search with a query or limit outside the contract's rules. The message is for the client.</summary>
public sealed class InvalidRecallQueryException(string message) : Exception(message);

/// <summary>The rules of a recall search (capture contract v9 "GET /api/recall"), before the <see cref="IRecallStore"/> port.</summary>
public sealed class RecallService(IRecallStore store)
{
    public const int DefaultLimit = 20, MaxLimit = 50, MaxQueryLength = 200;

    /// <summary>A limit above <see cref="MaxLimit"/> is capped. Throws <see cref="InvalidRecallQueryException"/> for an invalid query or limit.</summary>
    public Task<RecallResult> SearchAsync(OwnerScope scope, string q, int limit, CancellationToken ct)
    {
        if (q.Length is 0 or > MaxQueryLength)
        {
            throw new InvalidRecallQueryException($"q is required and holds 1 to {MaxQueryLength} characters.");
        }

        if (limit < 1)
        {
            throw new InvalidRecallQueryException($"limit must be a whole number from 1 to {MaxLimit}.");
        }

        // PostgreSQL text cannot hold NUL: without this a q with %00 is a 500.
        return store.SearchAsync(scope, new RecallQuery(CaptureValidator.StripNul(q)!, Math.Min(limit, MaxLimit)), ct);
    }
}

/// <summary>GET /api/recall (capture contract v9), scoped to the caller. Self-hosted host only (D47).</summary>
public sealed class RecallEndpoints(RecallService service, AllowList allowList, OwnerPolicy owners, ILogger<RecallEndpoints> log)
{
    /// <summary><paramref name="queryValues"/> returns all query string values of a parameter by name (none when absent).</summary>
    public async Task<EndpointResult> SearchAsync(CallerIdentity? caller, Func<string, IReadOnlyList<string>> queryValues, CancellationToken ct)
    {
        if (allowList.Deny(caller, log) is { } denied)
        {
            return denied;
        }

        var q = queryValues("q") is [var first, ..] ? first : "";
        try
        {
            var result = await service.SearchAsync(owners.ScopeFor(caller!), q, Limit(queryValues("limit")), ct);
            return new EndpointResult(200, new RecallResponse(q, result.Items, result.Claims, result.Entities, result.Topics));
        }
        catch (InvalidRecallQueryException e)
        {
            return new EndpointResult(400, new ErrorResponse("invalid-query", e.Message));
        }
    }

    /// <summary>Digits only; BigInteger so that a huge number is capped, not refused. Anything else is 0, which the service refuses.</summary>
    private static int Limit(IReadOnlyList<string> values) =>
        values is not [var text, ..] ? RecallService.DefaultLimit
        : BigInteger.TryParse(text, NumberStyles.None, CultureInfo.InvariantCulture, out var number) ? (int)BigInteger.Min(number, RecallService.MaxLimit)
        : 0;
}
