namespace Squirrel.Core;

public interface IOverviewStore
{
    Task<OverviewPage> ListAsync(OwnerScope scope, CaptureQuery query, string? via, CancellationToken cancellationToken);
}

public sealed record OverviewRow(CaptureListItem Item, FoundVia? Via, IReadOnlyList<OverviewNode> Made);

public sealed record OverviewPage(IReadOnlyList<OverviewRow> Rows, string? ContinuationToken);

public sealed record OverviewNode(string Id, string Client, string Url, string SourceType, string? Title, bool Archived, string CapturedAt);

public sealed record SavedAddress(string Id, string Url);

public sealed class OverviewGroups
{
    private readonly Dictionary<string, OverviewNode> nodes;
    private readonly ILookup<string, string> posts;
    private readonly ILookup<string, string> finds;
    private readonly Dictionary<string, List<OverviewNode>> made = new(StringComparer.Ordinal);
    private readonly Dictionary<string, FoundVia> viaOfSaved = new(StringComparer.Ordinal);
    private readonly HashSet<string> folded;

    public OverviewGroups(IEnumerable<(string From, string To)> edges, IEnumerable<OverviewNode> ends, IEnumerable<SavedAddress> saved)
    {
        nodes = ends.ToDictionary(n => n.Id, StringComparer.Ordinal);
        var known = edges.Where(e => e.From != e.To && nodes.ContainsKey(e.From) && nodes.ContainsKey(e.To)).ToList();
        posts = known.OrderBy(e => nodes[e.From].CapturedAt, StringComparer.Ordinal).ThenBy(e => e.From, StringComparer.Ordinal)
            .ToLookup(e => e.To, e => e.From, StringComparer.Ordinal);
        finds = known.ToLookup(e => e.From, e => e.To, StringComparer.Ordinal);

        var savedByAddress = saved.ToLookup(s => AddressKey(s.Url), s => s.Id, StringComparer.Ordinal);
        var copies = nodes.Values.Where(n => n.Client == CaptureClients.Found)
            .Select(n => (n.Id, Saved: savedByAddress[AddressKey(n.Url)].ToList()))
            .Where(c => c.Saved.Count > 0)
            .ToDictionary(c => c.Id, c => c.Saved, StringComparer.Ordinal);
        folded = copies.Keys.ToHashSet(StringComparer.Ordinal);
        var homes = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var id in known.Select(e => e.To).Distinct(StringComparer.Ordinal))
        {
            if (nodes[id].Client != CaptureClients.Found)
            {
                continue;
            }

            if (copies.TryGetValue(id, out var savedCopies))
            {
                if (ViaOfNode(id) is { } via)
                {
                    foreach (var copy in savedCopies)
                    {
                        viaOfSaved.TryAdd(copy, via);
                    }
                }
            }
            else if (posts[id].FirstOrDefault(p => !nodes[p].Archived && HoldsFinds(p)) is { } home)
            {
                folded.Add(id);
                homes[id] = home;
            }
        }

        foreach (var home in homes.Values.Distinct(StringComparer.Ordinal))
        {
            made[home] = finds[home].Distinct(StringComparer.Ordinal)
                .Where(id => homes.GetValueOrDefault(id) == home && !nodes[id].Archived)
                .Select(id => nodes[id])
                .ToList();
        }
    }

    public IReadOnlyCollection<string> Folded => folded;

    public IReadOnlyCollection<string> FindsOf(string postId) => finds[postId].Distinct(StringComparer.Ordinal).ToList();

    public OverviewRow Row(CaptureListItem item, bool folding) =>
        new(item, ViaOfNode(item.Id) ?? viaOfSaved.GetValueOrDefault(item.Id), folding && made.TryGetValue(item.Id, out var list) ? list : []);

    public static bool Folds(CaptureQuery query, string? via) =>
        via is null && query is { Terms.Count: 0, Tags.Count: 0, Untagged: false, Statuses.Count: 0, SourceTypes.Count: 0, Archived: ArchivedFilter.NotArchived };

    public static CaptureQuery ForList(CaptureQuery query, string? via) => query with { Listing = via is null ? "overview" : "via:" + via };

    private bool HoldsFinds(string id) =>
        nodes[id].Client != CaptureClients.Found || (!folded.Contains(id) && posts[id].All(p => nodes[p].Archived));

    private FoundVia? ViaOfNode(string id) =>
        (posts[id].FirstOrDefault(p => !nodes[p].Archived) ?? posts[id].FirstOrDefault()) is { } post ? new FoundVia(post, nodes[post].Title) : null;

    private static string AddressKey(string url) => (PageAddress.Canonical(url) ?? PageAddress.Page(url) ?? PageAddress.Of(url)).Key;
}

public sealed record OverviewResponse(IReadOnlyList<OverviewEntry> Items, string? ContinuationToken);

public sealed record OverviewEntry(string Id, string Url, string SourceType, string CapturedAt, string? Title, string? State, int? Minutes,
    int NewLearnings, bool Queued, OverviewMade? Made, FoundVia? Via, string? Summary);

public sealed record OverviewMade(int Count, string Kind, IReadOnlyList<string> Names)
{
    public const int MaxNames = 5;
}

public static class MadeKind
{
    public const string Tool = "tool";
    public const string Book = "book";
    public const string Article = "article";
    public const string Mixed = "mixed";

    public static string Of(string? thingKind, OverviewNode find) =>
        thingKind is Tool or Book or Article ? thingKind
        : thingKind is not null ? Mixed
        : find.SourceType == SourceTypes.GitHub ? Tool
        : find.SourceType == SourceTypes.Web ? Article
        : Mixed;
}

public static class OverviewState
{
    public const string Working = "working";
    public const string Blocked = "blocked";
    public const string Failed = "failed";

    public static string? Of(string status) => status switch
    {
        CaptureStatus.Captured or CaptureStatus.Processing => Working,
        CaptureStatus.BlockedAuth or CaptureStatus.BlockedQuota => Blocked,
        CaptureStatus.Failed or CaptureStatus.NeedsExtractor => Failed,
        _ => null,
    };
}
