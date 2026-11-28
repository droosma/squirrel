using System.Globalization;

namespace Squirrel.Core;

/// <summary>Outbound port: the store of capture items.</summary>
public interface ICaptureStore
{
    /// <summary>Creates the item if no item with its id exists. Otherwise returns the status of the existing item.</summary>
    Task<CreateResult> CreateIfAbsentAsync(CaptureItem item, CancellationToken cancellationToken);

    /// <summary>
    /// Returns one page of items that match the filters, newest capturedAt first.
    /// Throws <see cref="InvalidContinuationTokenException"/> when the store cannot read the continuation token.
    /// </summary>
    Task<CapturePage> ListAsync(CaptureQuery query, CancellationToken cancellationToken);
}

/// <summary>
/// Outbound port: the queue of items to process, with leases (D29).
/// A claim makes a job invisible for the lease. The worker then completes, abandons or poisons it.
/// If the worker does nothing (for example, it crashed), the job is visible again when the lease ends.
/// </summary>
public interface IProcessingQueue
{
    Task EnqueueAsync(ProcessingMessage message, CancellationToken cancellationToken);

    /// <summary>Leases one visible job: it is invisible for <paramref name="lease"/> and its attempt count goes up by one. Null when no job is visible.</summary>
    Task<QueueJob?> ClaimAsync(TimeSpan lease, CancellationToken cancellationToken);

    /// <summary>Deletes the job. False when the lease is lost (a later claim or an abandon has the job), and then nothing changes.</summary>
    Task<bool> CompleteAsync(QueueJob job, CancellationToken cancellationToken);

    /// <summary>Ends the lease: the job is visible again after <paramref name="delay"/>. False when the lease is lost, and then nothing changes.</summary>
    Task<bool> AbandonAsync(QueueJob job, TimeSpan delay, CancellationToken cancellationToken);

    /// <summary>
    /// Moves the job to the poison store, where no claim returns it. The worker calls this when Attempts is above its maximum (D18).
    /// False when the lease is lost, and then nothing changes.
    /// </summary>
    Task<bool> PoisonAsync(QueueJob job, CancellationToken cancellationToken);
}

/// <summary>A claimed job. Attempts counts the claims, this one included. LeaseToken identifies this claim.</summary>
public sealed record QueueJob(string Id, ProcessingMessage Message, int Attempts, string LeaseToken);

/// <summary>The store cannot read the continuation token. GET /api/captures answers 400 invalid-continuation-token.</summary>
public sealed class InvalidContinuationTokenException(Exception? inner = null)
    : Exception("The continuation token is not valid.", inner);

public sealed record CreateResult(bool Created, string Status);

public sealed record CapturePage(IReadOnlyList<CaptureItem> Items, string? ContinuationToken);

public sealed record CaptureQuery(string? Status, string? SourceType, string? ContinuationToken, int PageSize)
{
    public const int DefaultPageSize = 50;
    public const int MaxPageSize = 100;

    /// <summary>Builds a query from raw query string values. Empty values count as absent. A page size above the maximum is capped.</summary>
    public static CaptureQuery? Parse(string? status, string? sourceType, string? continuationToken, string? pageSize, out ErrorResponse? error)
    {
        error = null;
        var size = DefaultPageSize;
        if (!string.IsNullOrEmpty(pageSize))
        {
            if (!int.TryParse(pageSize, NumberStyles.None, CultureInfo.InvariantCulture, out size) || size < 1)
            {
                error = new ErrorResponse("invalid-page-size", $"pageSize must be a whole number from 1 to {MaxPageSize}.");
                return null;
            }

            size = Math.Min(size, MaxPageSize);
        }

        return new CaptureQuery(NullIfEmpty(status), NullIfEmpty(sourceType), NullIfEmpty(continuationToken), size);
    }

    private static string? NullIfEmpty(string? value) => string.IsNullOrEmpty(value) ? null : value;
}
