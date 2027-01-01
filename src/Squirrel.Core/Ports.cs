namespace Squirrel.Core;

/// <summary>Outbound port: the store of capture items.</summary>
public interface ICaptureStore
{
    /// <summary>Creates the item if no item with its id exists. Otherwise returns the status of the existing item.</summary>
    Task<CreateResult> CreateIfAbsentAsync(CaptureItem item, CancellationToken cancellationToken);

    /// <summary>
    /// Returns one page of items in <paramref name="scope"/> that match the filters, newest capturedAt first, as list items (no text, no steps).
    /// Throws <see cref="InvalidContinuationTokenException"/> when the store cannot read the continuation token.
    /// </summary>
    Task<CapturePage> ListAsync(OwnerScope scope, CaptureQuery query, CancellationToken cancellationToken);

    /// <summary>
    /// Like <see cref="ListAsync(OwnerScope, CaptureQuery, CancellationToken)"/>, but unscoped: every item that matches the filters, whatever its owner.
    /// Worker path: the sweep and the knowledge counts read across items, so they must not skip an item because it has an owner.
    /// The live socket does not read here: it reads with the scope of its caller (contract v8).
    /// </summary>
    Task<CapturePage> ListAsync(CaptureQuery query, CancellationToken cancellationToken);

    /// <summary>
    /// Counts the items in <paramref name="scope"/> for GET /api/captures/counts: Total uses every filter; Status ignores query.Statuses; SourceType ignores query.SourceTypes.
    /// Paging is ignored. A value with count 0 is absent.
    /// </summary>
    Task<CaptureCounts> CountAsync(OwnerScope scope, CaptureQuery query, CancellationToken cancellationToken);

    /// <summary>
    /// Reads the item when it is in <paramref name="scope"/>, passes it to <paramref name="change"/> and stores the user fields of the result (note, tags, archivedAt, updatedAt)
    /// in one atomic step. Other fields stay as stored. Returns the stored item after the change, or null when no item has this id or the item is out of scope.
    /// </summary>
    Task<CaptureItem?> UpdateAsync(OwnerScope scope, string id, Func<CaptureItem, CaptureItem> change, CancellationToken cancellationToken);

    /// <summary>The item, or null when no item has this id. Worker path: unscoped, the worker acts on an item whatever its owner.</summary>
    Task<CaptureItem?> GetAsync(string id, CancellationToken cancellationToken);

    /// <summary>The item, or null when no item has this id or the item is not in <paramref name="scope"/>.</summary>
    Task<CaptureItem?> GetAsync(OwnerScope scope, string id, CancellationToken cancellationToken);

    /// <summary>The ids of <paramref name="ids"/> that have an item in <paramref name="scope"/>.</summary>
    async Task<IReadOnlySet<string>> ExistingIdsAsync(OwnerScope scope, IReadOnlyCollection<string> ids, CancellationToken cancellationToken)
    {
        var existing = new HashSet<string>(StringComparer.Ordinal);
        foreach (var id in ids)
        {
            if (await GetAsync(scope, id, cancellationToken) is not null)
            {
                existing.Add(id);
            }
        }

        return existing;
    }

    /// <summary>
    /// Like <see cref="UpdateAsync"/>, but stores the pipeline fields of the result (status, summary, steps). Other fields stay as stored.
    /// Returns null when no item has this id: a deleted item is never created again. Worker path: unscoped.
    /// </summary>
    Task<CaptureItem?> UpdatePipelineAsync(string id, Func<CaptureItem, CaptureItem> change, CancellationToken cancellationToken);

    /// <summary>
    /// Deletes the item in <paramref name="scope"/> and everything stored for it (also its content, see <see cref="IContentStore"/>).
    /// False when no item has this id or the item is out of scope.
    /// </summary>
    Task<bool> DeleteAsync(OwnerScope scope, string id, CancellationToken cancellationToken);

    /// <summary>
    /// Every tag in use with its counts (GET /api/tags), archived items included, of the items in <paramref name="scope"/> only.
    /// Stores build it with <see cref="TagStatistics.Summarize"/>.
    /// </summary>
    Task<IReadOnlyList<TagSummary>> ListTagsAsync(OwnerScope scope, CancellationToken cancellationToken);

    /// <summary>
    /// Assigns <paramref name="owner"/> to items that have no owner (the owner-backfill job, docs/pipeline-contract.md), at most <paramref name="max"/> of them.
    /// Every update is conditioned on the row still having no owner, so two backfills cannot overwrite each other's work. Returns the number of items assigned.
    /// </summary>
    Task<int> AssignMissingOwnerAsync(ItemOwner owner, int max, CancellationToken cancellationToken);
}

/// <summary>
/// Outbound port: large text of an item (for example the extracted page text), kept out of the item document.
/// A name identifies one text of an item. Deleting the item deletes its texts.
/// </summary>
public interface IContentStore
{
    /// <summary>Stores or replaces the text. False when no item has this id, and then nothing is stored.</summary>
    Task<bool> SaveAsync(string itemId, string name, string text, CancellationToken cancellationToken);

    /// <summary>The text, or null when there is none.</summary>
    Task<string?> ReadAsync(string itemId, string name, CancellationToken cancellationToken);

    /// <summary>The ids among <paramref name="itemIds"/> that have a text of this name that is not empty.</summary>
    async Task<IReadOnlySet<string>> ItemIdsWithAsync(IReadOnlyCollection<string> itemIds, string name, CancellationToken cancellationToken)
    {
        var found = new HashSet<string>(StringComparer.Ordinal);
        foreach (var itemId in itemIds)
        {
            if (!string.IsNullOrEmpty(await ReadAsync(itemId, name, cancellationToken)))
            {
                found.Add(itemId);
            }
        }

        return found;
    }
}

/// <summary>
/// Outbound port: the step history of an item (D51, docs/pipeline-contract.md). Results are added, never overwritten.
/// Deleting the item deletes its history. The Azure target has none (D47).
/// </summary>
public interface IStepStore
{
    /// <summary>Adds a result to the item's history. False when no item has this id, and then nothing is stored.</summary>
    Task<bool> AddAsync(string itemId, CaptureStep step, CancellationToken cancellationToken);

    /// <summary>
    /// Like <see cref="AddAsync"/>, but only when the item has exactly <paramref name="count"/> results of the step of <paramref name="step"/>, in one atomic step.
    /// So of two writers that read the same history, one stores and one gets false.
    /// </summary>
    Task<bool> AddIfCountAsync(string itemId, CaptureStep step, int count, CancellationToken cancellationToken);

    /// <summary>The ids of the items that have a result of the step.</summary>
    Task<IReadOnlyList<string>> ListItemIdsAsync(string step, CancellationToken cancellationToken);

    /// <summary>The item's results, oldest first. Empty when there are none or the item is gone.</summary>
    Task<IReadOnlyList<CaptureStep>> ListAsync(string itemId, CancellationToken cancellationToken);

    /// <summary>The latest result of the named step per item, in one call. An item that has no result for the step has no entry.</summary>
    Task<IReadOnlyDictionary<string, CaptureStep>> LatestStepsAsync(IReadOnlyCollection<string> itemIds, string step, CancellationToken cancellationToken);

    /// <summary>The latest result whose status is not <c>done</c>, per item, in one call. An item with no such result has no entry.</summary>
    Task<IReadOnlyDictionary<string, CaptureStep>> LatestProblemStepsAsync(IReadOnlyCollection<string> itemIds, CancellationToken cancellationToken);
}

/// <summary>The worker heartbeat (D37, BUG-8): the worker writes it every 30 seconds; /health calls a beat older than MaxAge stale.</summary>
public static class WorkerHeartbeat
{
    public const string Pipeline = "pipeline";

    public static readonly TimeSpan Interval = TimeSpan.FromSeconds(30);

    public static readonly TimeSpan MaxAge = TimeSpan.FromMinutes(2);
}

/// <summary>Whether the worker runs media (D129). <see cref="Downloading"/> and <see cref="Failed"/>: media is on, but the speech model is missing.</summary>
public enum MediaState
{
    Off,
    Downloading,
    Ready,
    Failed,
}

/// <summary>The media state of the worker. <paramref name="Reason"/> says why it is <see cref="MediaState.Failed"/>.</summary>
public sealed record MediaStatus(MediaState State, string? Reason = null);

/// <summary>
/// Whether the server configuration of the worker sets each setting that the web host cannot read (capture contract "Settings").
/// Never a value; null: unknown.
/// </summary>
public sealed record ServerSettings(bool? ClaudeToken, bool? MediaEnabled, bool? SpeechEndpoint, bool? SpeechKey);

/// <summary>The wait of the backfill after a usage limit or a login failure (docs/pipeline-contract.md "Backfill").</summary>
public interface IBackfillGate
{
    bool Waits();

    void Blocked(string status, string? error);

    void Forget(string itemId);
}

/// <summary>Why the backfill waits: <see cref="Limit"/> until <paramref name="Until"/>, or <see cref="Login"/> until a Claude call succeeds, at most one day.</summary>
public sealed record BackfillWait(string For, DateTimeOffset? Until = null)
{
    public const string Limit = "limit";
    public const string Login = "login";
}

/// <summary>
/// The latest heartbeat of a worker. <paramref name="Media"/> is null for a beat without a media state,
/// <paramref name="Server"/> for one that says nothing of the server settings. <paramref name="BackfillLeft"/> is the number of older items that
/// wait for a new version of a step; null: not counted. <paramref name="BackfillWait"/> is null when the backfill does not wait.
/// </summary>
public sealed record Heartbeat(DateTimeOffset At, MediaStatus? Media = null, ServerSettings? Server = null, int? BackfillLeft = null, BackfillWait? BackfillWait = null);

/// <summary>The local speech model of media (D84, D129).</summary>
public static class SpeechModel
{
    /// <summary>True when media is on and its transcriber needs the model file at <paramref name="path"/>, which is not there.</summary>
    public static bool IsMissing(bool mediaEnabled, string transcriber, string path) =>
        mediaEnabled && transcriber == "whisper" && path.Length > 0 && !File.Exists(path);
}

/// <summary>Outbound port: worker heartbeats (D37, BUG-8). One beat per worker name; a new beat replaces the old one.</summary>
public interface IHeartbeatStore
{
    Task BeatAsync(string worker, Heartbeat beat, CancellationToken cancellationToken);

    /// <summary>The latest beat of the worker, or null when it never wrote one.</summary>
    Task<Heartbeat?> LastBeatAsync(string worker, CancellationToken cancellationToken);
}

/// <summary>
/// Outbound port: the queue of items to process, with leases (D29) and lanes (docs/pipeline-contract.md, "Queue message").
/// A claim makes a job invisible for the lease. The worker then completes, abandons, releases or poisons it.
/// If the worker does nothing (for example, it crashed), the job is visible again when the lease ends.
/// The lease is lost when a later claim or an abandon, release or poison has the job, or when the job is gone.
/// </summary>
public interface IProcessingQueue
{
    /// <summary>Adds a job to the lane of the message (null = the default lane).</summary>
    Task EnqueueAsync(ProcessingMessage message, CancellationToken cancellationToken);

    /// <summary>
    /// Leases one visible job of <paramref name="lane"/> (null = the default lane): it is invisible for <paramref name="lease"/>
    /// and its attempt count goes up by one. Null when no job of the lane is visible.
    /// </summary>
    Task<QueueJob?> ClaimAsync(TimeSpan lease, string? lane, CancellationToken cancellationToken);

    /// <summary>
    /// Keeps the job invisible for <paramref name="lease"/> from now. Returns the job with the lease token to use from now on,
    /// or null when the lease is lost (then nothing changes).
    /// </summary>
    Task<QueueJob?> RenewAsync(QueueJob job, TimeSpan lease, CancellationToken cancellationToken);

    /// <summary>Deletes the job. False when the lease is lost, and then nothing changes.</summary>
    Task<bool> CompleteAsync(QueueJob job, CancellationToken cancellationToken);

    /// <summary>Ends the lease: the job is visible again after <paramref name="delay"/>. The attempt counts. False when the lease is lost, and then nothing changes.</summary>
    Task<bool> AbandonAsync(QueueJob job, TimeSpan delay, CancellationToken cancellationToken);

    /// <summary>
    /// Like <see cref="AbandonAsync"/>, but the attempt does not count: the next claim has the same Attempts as <paramref name="job"/>.
    /// For a stop that is not the job's fault (shutdown, a usage limit). False when the lease is lost, and then nothing changes.
    /// </summary>
    Task<bool> ReleaseAsync(QueueJob job, TimeSpan delay, CancellationToken cancellationToken);

    /// <summary>
    /// Moves the job to the poison store, where no claim returns it. The worker calls this when Attempts is above its maximum (D18).
    /// False when the lease is lost, and then nothing changes.
    /// </summary>
    Task<bool> PoisonAsync(QueueJob job, CancellationToken cancellationToken);

    /// <summary>True when no job is in any of <paramref name="lanes"/> (null = default lane): none visible, leased or delayed. Jobs in other lanes and poisoned jobs do not count.</summary>
    Task<bool> IsEmptyAsync(IReadOnlyList<string?> lanes, CancellationToken cancellationToken);
}

public interface IJobQueries
{
    Task<bool> HasWaitingAsync(string kind, string itemId, CancellationToken cancellationToken);

    Task<bool> IsEmptyExceptAsync(IReadOnlyList<string?> lanes, IReadOnlyCollection<string> exceptKinds, CancellationToken cancellationToken);

    /// <summary>The number of jobs in <paramref name="lanes"/> that are due or that a worker holds. Delayed and poisoned jobs do not count.</summary>
    Task<int> CountDueOrLeasedAsync(IReadOnlyList<string?> lanes, CancellationToken cancellationToken);
}

/// <summary>A claimed job. Attempts counts the claims, this one included. LeaseToken identifies this claim.</summary>
public sealed record QueueJob(string Id, ProcessingMessage Message, int Attempts, string LeaseToken);

/// <summary>The store cannot read the continuation token. GET /api/captures answers 400 invalid-continuation-token.</summary>
public sealed class InvalidContinuationTokenException(Exception? inner = null)
    : Exception("The continuation token is not valid.", inner);

/// <summary>The result of CreateIfAbsentAsync. When the item already existed, ExistingOwner names its owner; null for an item stored before v8, which has no owner (D98).</summary>
public sealed record CreateResult(bool Created, string Status, ItemOwner? ExistingOwner = null);

public sealed record CapturePage(IReadOnlyList<CaptureListItem> Items, string? ContinuationToken);

/// <summary>The body of GET /api/captures/counts (contract v4).</summary>
public sealed record CaptureCounts(int Total, IReadOnlyDictionary<string, int> Status, IReadOnlyDictionary<string, int> SourceType)
{
    /// <summary>Counts in process. The in-memory store uses this.</summary>
    public static CaptureCounts From(IEnumerable<CaptureItem> items, CaptureQuery query)
    {
        var all = items.ToList();
        return new CaptureCounts(
            all.Count(query.Matches),
            all.Where((query with { Statuses = [] }).Matches).GroupBy(i => i.Status).ToDictionary(g => g.Key, g => g.Count()),
            all.Where((query with { SourceTypes = [] }).Matches).GroupBy(i => i.SourceType).ToDictionary(g => g.Key, g => g.Count()));
    }
}

/// <summary>Which items GET /api/captures returns by archived state (parameter archived = false, true or all).</summary>
public enum ArchivedFilter
{
    NotArchived,
    Archived,
    All,
}

/// <summary>
/// The filters of GET /api/captures. All filters combine with AND.
/// Terms: every term is a case-insensitive, literal substring of note, title, displayTitle, url, summary or any tag. Tags: the item has every tag (normalized).
/// </summary>
public sealed record CaptureQuery(IReadOnlyList<string> Statuses, IReadOnlyList<string> SourceTypes, string? ContinuationToken, int PageSize)
{
    public const int DefaultPageSize = 50;
    public const int MaxPageSize = 100;

    /// <summary>For a read inside the server that needs every item: one question to the store, not one for each page. One below the
    /// highest number, because a store reads one item more than the page.</summary>
    public const int EveryItem = int.MaxValue - 1;
    public const int MaxSearchLength = 200;
    public const int MaxFilterValues = 10;

    public IReadOnlyList<string> Terms { get; init; } = [];

    public IReadOnlyList<string> Tags { get; init; } = [];

    public bool Untagged { get; init; }

    public ArchivedFilter Archived { get; init; } = ArchivedFilter.NotArchived;

    public string? Listing { get; init; }

    /// <summary>
    /// Builds a query from the query string. <paramref name="values"/> returns all values of a parameter (none when absent); a single-value parameter uses the first.
    /// Empty values count as absent, except tag. A page size above the maximum is capped.
    /// </summary>
    public static CaptureQuery? Parse(Func<string, IReadOnlyList<string>> values, out ErrorResponse? error)
    {
        error = null;
        string? First(string name) => values(name) is [var value, ..] && value.Length > 0 ? value : null;

        List<string> Multi(string name) => values(name).Where(v => v.Length > 0).ToList();

        if (Core.PageSize.Parse(values, DefaultPageSize, MaxPageSize, out error) is not { } size)
        {
            return null;
        }

        var statuses = Multi("status");
        var sourceTypes = Multi("sourceType");
        foreach (var (name, list) in new[] { ("status", statuses), ("sourceType", sourceTypes) })
        {
            if (list.Count > MaxFilterValues)
            {
                error = InvalidFilter($"{name} can be given at most {MaxFilterValues} times.");
                return null;
            }
        }

        var q = First("q") ?? "";
        if (q.Length > MaxSearchLength)
        {
            error = InvalidFilter($"q must be at most {MaxSearchLength} characters.");
            return null;
        }

        var rawTags = values("tag");
        if (rawTags.Count > TagRules.MaxTags)
        {
            error = InvalidFilter($"tag can be given at most {TagRules.MaxTags} times.");
            return null;
        }

        var tags = rawTags.Select(TagRules.Normalize).ToList();
        if (tags.Contains(""))
        {
            error = InvalidFilter("tag must contain a letter or digit.");
            return null;
        }

        bool? untagged = First("untagged") switch
        {
            null or "false" => false,
            "true" => true,
            _ => null,
        };
        if (untagged is null)
        {
            error = InvalidFilter("untagged must be true or false.");
            return null;
        }

        ArchivedFilter? archived = First("archived") switch
        {
            null or "false" => ArchivedFilter.NotArchived,
            "true" => ArchivedFilter.Archived,
            "all" => ArchivedFilter.All,
            _ => null,
        };
        if (archived is null)
        {
            error = InvalidFilter("archived must be false, true or all.");
            return null;
        }

        if (untagged.Value && tags.Count > 0)
        {
            error = InvalidFilter("untagged=true cannot be combined with tag.");
            return null;
        }

        return new CaptureQuery(statuses, sourceTypes, First("continuationToken"), size)
        {
            Terms = q.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries),
            Tags = tags,
            Untagged = untagged.Value,
            Archived = archived.Value,
        };
    }

    /// <summary>The contract's search and filter rules for one item. The in-memory store uses this; the other stores translate it to their query language.</summary>
    public bool Matches(CaptureItem item) =>
        (Statuses.Count == 0 || Statuses.Contains(item.Status))
        && (SourceTypes.Count == 0 || SourceTypes.Contains(item.SourceType))
        && Terms.All(term => Contains(item.Note, term) || Contains(item.Title, term) || Contains(item.DisplayTitle, term) || Contains(item.Url, term) || Contains(item.Summary, term) || item.Tags.Any(tag => Contains(tag, term)))
        && Tags.All(tag => item.Tags.Contains(tag, StringComparer.Ordinal))
        && (!Untagged || item.Tags.Count == 0)
        && Archived switch
        {
            ArchivedFilter.NotArchived => item.ArchivedAt is null,
            ArchivedFilter.Archived => item.ArchivedAt is not null,
            _ => true,
        };

    private static bool Contains(string? field, string term) => field?.Contains(term, StringComparison.OrdinalIgnoreCase) == true;

    private static ErrorResponse InvalidFilter(string message) => new("invalid-filter", message);
}
