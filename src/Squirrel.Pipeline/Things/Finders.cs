using System.Text.Json.Nodes;
using Squirrel.Core;

namespace Squirrel.Pipeline;

public sealed record NamedAddress(string Url, string Line);

/// <summary>A pair that the recognise call gives for the finder of the kind.</summary>
public sealed record ThingClue(string Key, string Value);

/// <summary>What a finder can know of the post. <see cref="Text"/> is the text of all blocks.</summary>
public sealed record FinderPost(CaptureItem Item, string? Summary, string Text);

public sealed record ThingToFind(string Kind, string Name, string? Maker, string? Said, IReadOnlyList<NamedAddress> Addresses)
{
    public IReadOnlyList<ThingClue> Clues { get; init; } = [];

    public FinderPost? Post { get; init; }
}

public sealed record Candidate(string Url, string Title, string Evidence, IReadOnlyDictionary<string, object>? Details = null, string? Text = null,
    string? Maker = null, string? EntityName = null);

public sealed record FinderAnswer(string? Status, IReadOnlyList<Candidate> Candidates, string? Url = null, string? Title = null,
    IReadOnlyDictionary<string, object>? Details = null, string? Text = null, string? Entity = null, string? Maker = null, bool Failed = false,
    string? EntityName = null)
{
    /// <summary>What explains the answer. It is kept in the step result; no client reads it.</summary>
    public JsonObject? Trace { get; init; }
}

public sealed record FinderResult(IReadOnlyList<FinderAnswer> Answers, string? Error)
{
    public int Calls { get; init; }
}

/// <summary>A login or usage-limit failure of a call of a finder: it stops the step.</summary>
public sealed class FinderStoppedException(string status, string error) : Exception(error)
{
    public string Status => status;
}

public sealed record EntityChoice(string Name, string? Into, IReadOnlyList<string> Merged, IReadOnlyList<string> Aliases);

public interface IEntityRule
{
    IReadOnlyList<string> Names(PostThing thing);

    EntityChoice? Choose(PostThing thing, IReadOnlyList<KnowledgeEntity> entities);
}

public interface IThingFinder
{
    string Name { get; }

    /// <summary>The sum of the versions of the prompt files of the finder.</summary>
    int Version => 0;

    /// <summary>What changes the answers of the finder.</summary>
    string Configuration => "";

    IEntityRule? Entities => null;

    string? SearchAddress(ThingToFind thing);

    Task<FinderResult> CandidatesAsync(IReadOnlyList<ThingToFind> things, CancellationToken ct);
}
