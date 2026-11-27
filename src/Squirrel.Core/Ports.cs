using System.Globalization;

namespace Squirrel.Core;

/// <summary>Outbound port: the store of capture items.</summary>
public interface ICaptureStore
{
    /// <summary>Creates the item if no item with its id exists. Otherwise returns the status of the existing item.</summary>
    Task<CreateResult> CreateIfAbsentAsync(CaptureItem item, CancellationToken cancellationToken);

    /// <summary>Returns one page of items that match the filters, newest capturedAt first.</summary>
    Task<CapturePage> ListAsync(CaptureQuery query, CancellationToken cancellationToken);
}

/// <summary>Outbound port: the queue of items to process.</summary>
public interface IProcessingQueue
{
    Task EnqueueAsync(ProcessingMessage message, CancellationToken cancellationToken);
}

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
