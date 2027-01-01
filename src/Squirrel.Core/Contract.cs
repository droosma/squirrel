using System.Text.Json;
using System.Text.Json.Serialization;

namespace Squirrel.Core;

/// <summary>
/// Body of POST /api/captures (docs/capture-contract.md), schemaVersion 1 or 2. Fields are nullable so validation can name the missing field.
/// Tags stays raw JSON, so a malformed value gives invalid-tags (not invalid-body). Only schemaVersion 2 reads it.
/// Queue (contract v10): absent or null means true, in both versions.
/// </summary>
public sealed record CaptureRequest(
    int? SchemaVersion,
    string? Id,
    string? Url,
    string? Title,
    string? Text,
    string? Note,
    string? CapturedAt,
    string? Client,
    JsonElement? Tags = null,
    bool? Queue = null);

/// <summary>Body of the 201 and 200 responses of POST /api/captures.</summary>
public sealed record CaptureResponse(string Id, string Status);

/// <summary>Body of a 400 response.</summary>
public sealed record ErrorResponse(string Error, string Message);

/// <summary>Body of the 429 <c>week-full</c> of "Look" (capture contract v19).</summary>
public sealed record WeekFullResponse(string Error, string Message, string LookAgainAt);

/// <summary>Body of the 200 response of GET /api/captures (contract v3: list items, BUG-9).</summary>
public sealed record CaptureListResponse(IReadOnlyList<CaptureListItem> Items, string? ContinuationToken);

/// <summary>
/// An item in GET /api/captures and the PATCH response (contract v3): the <see cref="CaptureItem"/> fields without text and steps,
/// so list reads stay small. GET /api/captures/{id} returns the full item.
/// </summary>
public sealed record CaptureListItem(
    string Id,
    int SchemaVersion,
    string Url,
    string? Title,
    string? Note,
    string SourceType,
    string Status,
    string CapturedAt,
    string ReceivedAt,
    string Client,
    string? Summary,
    IReadOnlyList<string> Tags,
    string? ArchivedAt,
    string UpdatedAt,
    IReadOnlyList<ItemLink>? Links = null,
    IReadOnlyList<SuggestedTag>? SuggestedTags = null,
    string? DisplayTitle = null,
    RunProgress? Progress = null,
    ProblemInfo? Problem = null)
{
    /// <summary>Contract v17: read when the item is returned, never stored.</summary>
    public IReadOnlyList<ToolInfo>? Tools { get; init; }

    /// <summary>Contract v32: read when the item is returned, never stored.</summary>
    public IReadOnlyList<ThingInfo>? Things { get; init; }

    /// <summary>Contract v17: the oldest item that mentions a found item.</summary>
    public FoundVia? FoundVia { get; init; }

    /// <summary>Contract v23: read when the item is returned, never stored.</summary>
    public int? LearningCount { get; init; }

    /// <summary>Contract v23: read when the item is returned, never stored.</summary>
    public int? KnownLearnings { get; init; }

    public static CaptureListItem From(CaptureItem item) =>
        new(item.Id, item.SchemaVersion, item.Url, item.Title, item.Note, item.SourceType, item.Status, item.CapturedAt, item.ReceivedAt, item.Client,
            item.Summary, item.Tags, item.ArchivedAt, item.UpdatedAt, item.Links, DisplayTitle: item.DisplayTitle, Progress: item.Progress);
}

/// <summary>Why a problem item stopped (D65): the step of its latest non-done result and that result's error, cut to <see cref="MaxMessage"/> characters.</summary>
public sealed record ProblemInfo(string Step, string Message)
{
    public const int MaxMessage = 200;

    public static bool IsProblemStatus(string status) =>
        status is CaptureStatus.Failed or CaptureStatus.NeedsExtractor || status.StartsWith("blocked-", StringComparison.Ordinal);

    public static ProblemInfo From(CaptureStep step)
    {
        var message = step.Error ?? step.Status;
        return new(step.Step, message.Length > MaxMessage ? message[..MaxMessage] : message);
    }
}

public sealed record ThingAnswerRequest(string? Kind, string? Name, string? Maker, string? Url, string? Answer);

/// <summary>A tool that an item presents (capture contract "`tools` (v17)"). Status is a <see cref="ToolStatus"/>.</summary>
public sealed record ToolInfo(string Name, string Status, string? Url, string? Title)
{
    public const int MaxTools = 8;

    /// <summary>
    /// Reads <c>tools</c> of a repos result. Untrusted: stored data is checked again (a name, a known status, an https URL on github.com
    /// unless the status is <c>none</c>, at most <see cref="MaxTools"/>). Null when there is nothing to show.
    /// </summary>
    public static IReadOnlyList<ToolInfo>? FromResult(JsonElement? result)
    {
        if (result is not { ValueKind: JsonValueKind.Object } root || !root.TryGetProperty("tools", out var array) || array.ValueKind != JsonValueKind.Array)
        {
            return null;
        }

        var tools = new List<ToolInfo>();
        foreach (var element in array.EnumerateArray().Where(e => e.ValueKind == JsonValueKind.Object))
        {
            var name = Text(element, "name");
            var status = Text(element, "status");
            if (string.IsNullOrWhiteSpace(name))
            {
                continue;
            }

            if (status == ToolStatus.None)
            {
                tools.Add(new ToolInfo(name, status, null, null));
            }
            else if (status is ToolStatus.Confirmed or ToolStatus.Guess
                && Uri.TryCreate(Text(element, "url"), UriKind.Absolute, out var url) && url.Scheme == Uri.UriSchemeHttps && url.Host == "github.com")
            {
                tools.Add(new ToolInfo(name, status, url.AbsoluteUri, Text(element, "title")));
            }
        }

        return tools.Count == 0 ? null : tools.Take(MaxTools).ToList();
    }

    private static string? Text(JsonElement element, string name) =>
        element.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String ? value.GetString() : null;
}

/// <summary>The item that a found item was found via (capture contract "`foundVia` (v17)").</summary>
public sealed record FoundVia(string Id, string? Title);

/// <summary>An item that an item mentions or that mentions it (capture contract "`related` (v17)", v25). Relation is a <see cref="ItemRelation"/>.</summary>
public sealed record RelatedItem(string Id, string? Title, string Url, string SourceType, string Relation, string? Creator, string CapturedAt, int? ConfirmedFacts,
    string? Said = null, string? Rating = null);

public static class ItemRelation
{
    public const string Mentions = "mentions";
    public const string MentionedBy = "mentioned-by";
    public const int MaxRelated = 20;
}

/// <summary>The <c>client</c> values that the server itself writes.</summary>
public static class CaptureClients
{
    /// <summary>A found item (D134): the worker made it.</summary>
    public const string Found = "squirrel/found";

    /// <summary>A kept source (D824): the user kept a suggestion of a research.</summary>
    public const string Research = "research/1";
}

/// <summary>The step a run works on now (D61). Index is 1-based.</summary>
public sealed record RunProgress(string Step, int Index, int Total);

/// <summary>A tag the summary step suggests (D39). Kind is <see cref="SuggestedTagKinds.Existing"/> or <see cref="SuggestedTagKinds.New"/>.</summary>
public sealed record SuggestedTag(string Tag, string Kind)
{
    /// <summary>
    /// Reads <c>suggestedTags</c> of a summarise result. Untrusted: stored data is checked again (normalized, valid kind, at most 8).
    /// A plain string is an old result (before 2026-12-02) and counts as existing. Null when there is nothing to show.
    /// </summary>
    public static IReadOnlyList<SuggestedTag>? FromResult(JsonElement? result)
    {
        if (result is not { ValueKind: JsonValueKind.Object } root || !root.TryGetProperty("suggestedTags", out var array) || array.ValueKind != JsonValueKind.Array)
        {
            return null;
        }

        var tags = new List<SuggestedTag>();
        foreach (var element in array.EnumerateArray())
        {
            var (raw, kind) = element.ValueKind switch
            {
                JsonValueKind.String => (element.GetString(), SuggestedTagKinds.Existing),
                JsonValueKind.Object => (
                    element.TryGetProperty("tag", out var t) && t.ValueKind == JsonValueKind.String ? t.GetString() : null,
                    element.TryGetProperty("kind", out var k) && k.ValueKind == JsonValueKind.String && k.GetString() == SuggestedTagKinds.New
                        ? SuggestedTagKinds.New : SuggestedTagKinds.Existing),
                _ => (null, SuggestedTagKinds.Existing),
            };
            var tag = raw is null ? "" : TagRules.Normalize(raw);
            if (tag.Length > 0 && tags.All(x => x.Tag != tag))
            {
                tags.Add(new SuggestedTag(tag, kind));
            }
        }

        return tags.Count == 0 ? null : tags.Take(SuggestedTagKinds.MaxTotal).ToList();
    }
}

public static class SuggestedTagKinds
{
    public const string Existing = "existing";
    public const string New = "new";
    public const int MaxExisting = 5;
    public const int MaxNew = 3;
    public const int MaxTotal = MaxExisting + MaxNew;
}

/// <summary>
/// One stored capture. Also the Cosmos document (partition key /id).
/// Tags, ArchivedAt and UpdatedAt are v2. A store reads an item stored before v2 through <see cref="WithV2Defaults"/>.
/// </summary>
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
    IReadOnlyList<CaptureStep> Steps,
    IReadOnlyList<string> Tags,
    string? ArchivedAt,
    string UpdatedAt,
    IReadOnlyList<ItemLink>? Links = null,
    string? DisplayTitle = null,
    RunProgress? Progress = null)
{
    /// <summary>Contract v5 (D65): read when the item is returned, never stored. An init property, not a constructor parameter, so stores bind the record without it.</summary>
    public ProblemInfo? Problem { get; init; }

    /// <summary>Contract v17: read when the item is returned, never stored.</summary>
    public IReadOnlyList<ToolInfo>? Tools { get; init; }

    /// <summary>Contract v32: read when the item is returned, never stored.</summary>
    public IReadOnlyList<ThingInfo>? Things { get; init; }

    /// <summary>Contract v32: read when the item is returned, never stored.</summary>
    public ItemThing? Thing { get; init; }

    /// <summary>Contract v17: read when the item is returned, never stored.</summary>
    public FoundVia? FoundVia { get; init; }

    /// <summary>Contract v17: read when the item is returned, never stored.</summary>
    public IReadOnlyList<RelatedItem>? Related { get; init; }

    /// <summary>Contract v23: read when the item is returned, never stored.</summary>
    public IReadOnlyList<ItemLearningView>? Learnings { get; init; }

    /// <summary>Contract v23: read when the item is returned, never stored.</summary>
    public int? KnownLearnings { get; init; }

    /// <summary>Contract v23: read when the item is returned, never stored.</summary>
    public ItemCreator? Creator { get; init; }

    /// <summary>Contract v27: read when the item is returned, never stored.</summary>
    public IReadOnlyList<ItemExtractGroup>? Extracts { get; init; }

    /// <summary>Contract v43: read when the item is returned, never stored.</summary>
    public IReadOnlyList<ItemTopic>? Topics { get; init; }

    /// <summary>Contract v42: read when the item is returned, never stored.</summary>
    public bool HasText { get; init; }

    /// <summary>
    /// The owner of the item (contract v8, D97): the (provider, userId) of the user who captured it, set by the server
    /// from the caller. Stored as the two JSON fields <see cref="OwnerProvider"/> and <see cref="OwnerUserId"/> and never
    /// returned to clients. Null for items stored before v8, until the owner-backfill job fills them (D98). An init
    /// property, not a constructor parameter, so stores bind the record without it.
    /// </summary>
    [JsonIgnore]
    public ItemOwner? Owner
    {
        get => OwnerProvider is { } provider && OwnerUserId is { } userId ? new ItemOwner(provider, userId) : null;
        init => (OwnerProvider, OwnerUserId) = (value?.Provider, value?.UserId);
    }

    /// <summary>The provider part of <see cref="Owner"/>, stored as its own JSON field. Written only when the owner is not null.</summary>
    [JsonPropertyName("ownerProvider")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? OwnerProvider { get; init; }

    /// <summary>The user id part of <see cref="Owner"/>, stored as its own JSON field. Written only when the owner is not null.</summary>
    [JsonPropertyName("ownerUserId")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? OwnerUserId { get; init; }

    /// <summary>For the PostgreSQL EF model, which does not map <see cref="Steps"/> (#23 step 4a): the step store fills it. Never used in code.</summary>
    private CaptureItem(string id, int schemaVersion, string url, string? title, string? text, string? note, string sourceType, string status,
        string capturedAt, string receivedAt, string client, string? summary, IReadOnlyList<string> tags, string? archivedAt, string updatedAt,
        IReadOnlyList<ItemLink>? links, string? displayTitle, RunProgress? progress)
        : this(id, schemaVersion, url, title, text, note, sourceType, status, capturedAt, receivedAt, client, summary, [], tags, archivedAt, updatedAt, links, displayTitle, progress)
    {
    }

    /// <summary>An item stored before v2 has no tags and no updatedAt: tags become [] and updatedAt becomes receivedAt.</summary>
    public CaptureItem WithV2Defaults() =>
        Tags is null || UpdatedAt is null ? this with { Tags = Tags ?? [], UpdatedAt = UpdatedAt ?? ReceivedAt } : this;

    /// <summary>This item with the user fields (note, tags, archivedAt, updatedAt) of <paramref name="source"/>. Stores write only these on update.</summary>
    public CaptureItem WithUserFields(CaptureItem source) =>
        this with { Note = source.Note, Tags = source.Tags, ArchivedAt = source.ArchivedAt, UpdatedAt = source.UpdatedAt };

    /// <summary>This item with the pipeline fields (status, summary, links, displayTitle, progress) of <paramref name="source"/>. Stores write only these on a pipeline update.</summary>
    public CaptureItem WithPipelineFields(CaptureItem source) =>
        this with { Status = source.Status, Summary = source.Summary, Links = source.Links, DisplayTitle = source.DisplayTitle, Progress = source.Progress };

    /// <summary>
    /// This item with <paramref name="step"/> in its steps: it replaces the entry with the same step, handler and version (D18),
    /// else it is added at the end. Entries of other handler versions stay (D6).
    /// </summary>
    public CaptureItem WithStep(CaptureStep step)
    {
        var steps = Steps.ToList();
        var index = steps.FindIndex(s => s.Step == step.Step && s.Handler == step.Handler && s.Version == step.Version);
        if (index < 0)
        {
            steps.Add(step);
        }
        else
        {
            steps[index] = step;
        }

        return this with { Steps = steps };
    }
}

/// <summary>
/// One processing step result. The Capture port writes no steps. RunId groups the results of one pipeline run;
/// ConfigHash identifies the handler configuration (docs/pipeline-contract.md). Both are null for results written before D51.
/// </summary>
public sealed record CaptureStep(
    string Step,
    string Handler,
    string Version,
    string Status,
    string? StartedAt,
    string? FinishedAt,
    JsonElement? Result,
    string? Error,
    string? RunId = null,
    string? ConfigHash = null)
{
    /// <summary>The latest result per step name, ordered by the position of that latest result in <paramref name="history"/> (oldest first).</summary>
    public static IReadOnlyList<CaptureStep> LatestPerStep(IEnumerable<CaptureStep> history) =>
        history.Select((step, index) => (step, index)).GroupBy(s => s.step.Step, StringComparer.Ordinal)
            .Select(g => g.Last()).OrderBy(s => s.index).Select(s => s.step).ToList();
}

/// <summary>A link the worker found for an item (D59). Status is <see cref="LinkStatus"/>; Title is the repository name.</summary>
public sealed record ItemLink(string Url, string Status, string Title);

/// <summary>The status of an <see cref="ItemLink"/>. The worker produces <c>confirmed</c>, and <c>guess</c> for a match on the name in one page keyword (#924).</summary>
public static class LinkStatus
{
    public const string Confirmed = "confirmed";

    public const string Guess = "guess";
}

/// <summary>The status of the repository of a tool (capture contract "`tools` (v17)", D133).</summary>
public static class ToolStatus
{
    public const string Confirmed = "confirmed";
    public const string Guess = "guess";
    public const string None = "none";
}

/// <summary>Body of the 200 response of GET /api/tags.</summary>
public sealed record TagListResponse(IReadOnlyList<TagSummary> Tags);

/// <summary>One tag in use: how many items have it, their latest updatedAt, and the count per host of the item URL.</summary>
public sealed record TagSummary(string Tag, int Count, string LastUsedAt, IReadOnlyList<HostCount> Hosts);

public sealed record HostCount(string Host, int Count);

/// <summary>
/// Message on the processing queue (docs/pipeline-contract.md). FromStep is set only on a reprocess that starts at a later step.
/// Kind null means a pipeline run. Lane null means the default lane. Null fields are not written.
/// </summary>
public sealed record ProcessingMessage(
    string ItemId,
    string Reason,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? FromStep = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? Kind = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? Lane = null);

/// <summary>Queue lanes. The port uses null for the default lane; configuration names it "default".</summary>
public static class QueueLanes
{
    /// <summary>The lane of an item: youtube, podcast and possible instagram reel items go to <c>media</c>, every other item to the default lane (null). D77.</summary>
    public static string? For(string sourceType, string url = "") => sourceType is SourceTypes.YouTube or SourceTypes.Podcast || MayBeReel(sourceType, url) ? Media : null;

    /// <summary>
    /// An instagram item whose URL path has a <c>/reel/</c>, <c>/reels/</c> or <c>/p/</c> segment. It goes to <c>media</c> because it may be transcribed (D95).
    /// A <c>/p/</c> link is a reel or a photo post: only the fetched page tells which (D130).
    /// </summary>
    public static bool MayBeReel(string sourceType, string url) =>
        sourceType == SourceTypes.Instagram && Uri.TryCreate(url, UriKind.Absolute, out var uri) && uri.AbsolutePath.Split('/').Any(p => p is "reel" or "reels" or "p");

    public const string Media = "media";

    /// <summary>The lane of the jobs of kind <c>ask</c> (D109): first in the default order, because a person waits.</summary>
    public const string Ask = "ask";

    /// <summary>The lane of the follow-up job that runs the <see cref="PipelineSteps.Distil"/> step (D83).</summary>
    public const string Knowledge = "knowledge";
    public const string Default = "default";

    /// <summary>A lane name: 1 to 20 characters a-z and 0-9, not "poison" and not "default" (docs/pipeline-contract.md).</summary>
    public static bool IsValid(string lane) =>
        lane.Length is >= 1 and <= 20 && lane.All(c => c is (>= 'a' and <= 'z') or (>= '0' and <= '9')) && lane is not ("poison" or Default);

    /// <summary>Lane names from configuration (comma-separated, priority order) as port lanes: "default" becomes null.</summary>
    public static IReadOnlyList<string?> Parse(string names)
    {
        var lanes = new List<string?>();
        foreach (var name in names.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            if (name != Default && !IsValid(name))
            {
                throw new ArgumentException($"'{name}' is not a valid lane name.", nameof(names));
            }

            lanes.Add(name == Default ? null : name);
        }

        return lanes.Count > 0 ? lanes.Distinct().ToList() : [null];
    }
}

public static class CaptureStatus
{
    public const string Captured = "captured";
    public const string Processing = "processing";
    public const string Summarised = "summarised";
    public const string NeedsExtractor = "needs-extractor";
    public const string Failed = "failed";
    public const string BlockedAuth = "blocked-auth";
    public const string Processed = "processed";
    public const string BlockedQuota = "blocked-quota";
}

/// <summary>The status of one step result (CaptureStep.Status).</summary>
public static class StepStatus
{
    public const string Done = "done";
    public const string NeedsExtractor = CaptureStatus.NeedsExtractor;
    public const string BlockedAuth = CaptureStatus.BlockedAuth;
    public const string BlockedQuota = CaptureStatus.BlockedQuota;
    public const string Failed = CaptureStatus.Failed;
}

/// <summary>The pipeline steps in run order (docs/pipeline-contract.md, "Pipeline steps"). Pipeline is the name of a worker-level result.</summary>
public static class PipelineSteps
{
    public const string Fetch = "fetch";
    public const string Extract = "extract";
    public const string Summarise = "summarise";
    public const string Links = "links";
    public const string Follow = "follow";
    public const string Distil = "distil";
    public const string Things = "things";
    public const string Repos = "repos";
    public const string Confirm = "confirm";
    public const string Articles = "articles";
    public const string Found = "found";
    public const string Learnings = "learnings";
    public const string Extracts = "extracts";
    public const string Pipeline = "pipeline";

    public const string Answers = "answers";

    public static readonly IReadOnlyList<string> InOrder = [Fetch, Extract, Summarise, Links, Follow, Distil, Things, Confirm, Found, Learnings, Extracts];

    /// <summary>The steps that run only in a job of lane <see cref="QueueLanes.Knowledge"/> (D83).</summary>
    public static bool IsKnowledge(string? step) => step is Follow or Distil or Things or Repos or Confirm or Articles or Found or Learnings or Extracts;
}

/// <summary>Artifact names in the content store (docs/pipeline-contract.md, "Artifacts").</summary>
public static class Artifacts
{
    public const string Html = "page.html";
    public const string Page = "page.json";
    public const string Text = "text";
    public const string Title = "title";
    public const string Reading = "reading";
    public const string VideoJson = "video.json";
    public const string EpisodeJson = "episode.json";
    public const string SummaryTitle = "summary-title";
    public const string Followed = "followed";
    public const string Comments = "comments";
    public const string Screen = "screen";
    public const string Thing = "thing";
}

public static class ProcessingReason
{
    public const string Captured = "captured";
    public const string Reprocess = "reprocess";
    public const string Backfill = "backfill";
    public const string Sweep = "sweep";
    public const string Ask = "ask";
    public const string ResearchRun = "research-run";
    public const string ResearchChat = "research-chat";
    public const string ResearchLook = "research-look";
    public const string ResearchLookQuestion = "research-look-question";
    public const string VaultSync = "vault-sync";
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
