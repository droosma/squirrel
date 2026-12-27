namespace Squirrel.Core;

/// <summary>A source that a place found (D824). <see cref="Description"/> is empty when the place has none, <see cref="Published"/> is null when it gives no date.</summary>
public sealed record FoundSource(string Title, string Url, string Description, DateTimeOffset? Published = null);

/// <summary>A search at one public place (docs/pipeline-contract.md "Search port").</summary>
public interface ISourceSearch
{
    string Place { get; }

    /// <summary>A place that fails gives an empty list. Only a cancellation by the caller throws.</summary>
    Task<IReadOnlyList<FoundSource>> SearchAsync(string words, CancellationToken ct);
}
