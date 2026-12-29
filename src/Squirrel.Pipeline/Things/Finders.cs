namespace Squirrel.Pipeline;

public sealed record NamedAddress(string Url, string Line);

public sealed record ThingToFind(string Kind, string Name, string? Maker, string? Said, IReadOnlyList<NamedAddress> Addresses);

public sealed record Candidate(string Url, string Title, string Evidence, IReadOnlyDictionary<string, object>? Details = null, string? Text = null,
    string? Maker = null, string? EntityName = null);

public sealed record FinderAnswer(string? Status, IReadOnlyList<Candidate> Candidates, string? Url = null, string? Title = null,
    IReadOnlyDictionary<string, object>? Details = null, string? Text = null, string? Entity = null, string? Maker = null, bool Failed = false,
    string? EntityName = null);

public sealed record FinderResult(IReadOnlyList<FinderAnswer> Answers, string? Error);

public interface IThingFinder
{
    string Name { get; }

    string? SearchAddress(ThingToFind thing);

    Task<FinderResult> CandidatesAsync(IReadOnlyList<ThingToFind> things, CancellationToken ct);
}
