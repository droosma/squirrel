using System.Security.Cryptography;
using System.Text;
using Microsoft.Extensions.Logging;
using Squirrel.Core;

namespace Squirrel.Pipeline;

public sealed class VaultSyncJob(IVaultStore store, IOneDrive drive, VaultGraphReader reader, IStepStore steps, IProcessingQueue queue,
    IJobQueries jobs, TimeProvider time, ILogger<VaultSyncJob> logger, Action<string>? composed = null) : IKindJob
{
    public const int MaxWrites = 200;
    public const int MaxRestarts = 3;
    public const int MaxFailuresInARow = 3;
    public const int MaxAsks = 3;
    public const int MaxUnknownReads = 50;
    public static readonly TimeSpan LongestHold = TimeSpan.FromMinutes(15);
    public static readonly TimeSpan ProgressPause = TimeSpan.FromSeconds(1);

    private const string Extension = ".md";

    private static readonly HashSet<string> Settled =
        [CaptureStatus.Processed, CaptureStatus.NeedsExtractor, CaptureStatus.Failed, CaptureStatus.BlockedAuth];

    public string Kind => JobKinds.VaultSync;

    public async Task<KindJobResult> RunAsync(ProcessingMessage message, bool finalAttempt, CancellationToken cancellationToken)
    {
        if (ItemOwner.Parse(message.ItemId) is not { } owner)
        {
            return KindJobResult.Done;
        }

        var again = false;
        await using (var held = await store.TryLockRunAsync(owner, cancellationToken))
        {
            if (held is null || await store.GetConnectionAsync(owner, cancellationToken) is not { Token: not null } connection
                || connection.Trouble is VaultTrouble.SignedOut or VaultTrouble.Refused
                || (connection.Trouble == VaultTrouble.Busy && connection.RetryAfter > time.GetUtcNow()))
            {
                return KindJobResult.Done;
            }

            again = await new Run(this, connection, cancellationToken).GoAsync();
        }

        if (again && !await jobs.HasWaitingAsync(JobKinds.VaultSync, message.ItemId, cancellationToken))
        {
            await queue.EnqueueAsync(JobKinds.VaultSyncMessage(owner), cancellationToken);
        }

        return KindJobResult.Done;
    }

    private static string Hash(string part) => Hash(Encoding.UTF8.GetBytes(part));

    private static string Hash(ReadOnlySpan<byte> part) => Convert.ToHexStringLower(SHA256.HashData(part));

    private static string Stem(string fileName) =>
        fileName.EndsWith(Extension, StringComparison.OrdinalIgnoreCase) ? fileName[..^Extension.Length] : fileName;

    private static string Key(OneDriveItem file) => Hash($"{file.Id}\n{file.ETag}")[..16];

    private static bool IsPendingPart(ReadOnlySpan<byte> file, VaultHashes pending)
    {
        var start = VaultNote.LineStart(file);
        return start >= 0 && Hash(file[..start]) == pending.Part;
    }

    private static bool Fits(WrittenVaultNote row, byte[] file)
    {
        if (IsPendingPart(file, row.Sending!))
        {
            return true;
        }

        var (kind, id) = VaultNote.Identity(file);
        return row.Node.Type switch
        {
            VaultNodes.Home => kind == "home" && StartsWith(file, row.Sending!.Part),
            VaultNodes.Entity => kind is "creator" or "name" && id == row.Node.Id,
            _ => kind == row.Node.Type && id == row.Node.Id,
        };
    }

    private static bool StartsWith(byte[] file, string part)
    {
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        for (var start = 0; start < file.Length;)
        {
            var length = file.AsSpan(start).IndexOf((byte)'\n');
            var end = length < 0 ? file.Length : start + length + 1;
            hash.AppendData(file.AsSpan(start, end - start));
            if (Convert.ToHexStringLower(hash.GetCurrentHash()) == part)
            {
                return true;
            }

            start = end;
        }

        return false;
    }

    private static WrittenVaultNote Deleted(WrittenVaultNote row) =>
        row with { NotThere = true, Written = row.Sending ?? row.Written, Sending = null };

    private sealed class Disconnected : Exception;

    private sealed record Plan(
        VaultWriter.VaultWriting Writing,
        Dictionary<VaultNode, VaultName> Notes,
        Dictionary<VaultNode, string> Parts,
        Contents Contents,
        List<(VaultNode Old, VaultNode New)> Moved,
        int Held,
        List<string> LinksNewestFirst,
        ILookup<string, string> LearningsByLink)
    {
        public VaultHashes Hashes(VaultNode node) => new(Parts[node], Contents.Of(node));
    }

    // The content hash is of the note with ids for names. A run without a change never asks for it, so it is made on demand.
    private sealed class Contents(VaultGraph graph, Action<string>? composed)
    {
        private readonly Dictionary<VaultNode, string> made = [];
        private VaultWriter.VaultWriting? writing;

        private VaultWriter.VaultWriting Writing => writing ??= VaultWriter.Open(graph, graph.Items.Select(i => (VaultNodes.Link, i.Id))
            .Concat(graph.Learnings.Select(l => (VaultNodes.Learning, l.Learning.Id)))
            .Concat(graph.Topics.Select(t => (VaultNodes.Topic, t.Id)))
            .Concat(graph.Entities.Select(e => (VaultNodes.Entity, e.Entity.Id)))
            .Append((VaultNodes.Home, VaultNodes.Home))
            .ToDictionary(n => VaultNames.Key(n.Item1, n.Item2), n => n.Item2), composed: composed);

        public string Of(VaultNode node)
        {
            if (!made.TryGetValue(node, out var content))
            {
                made[node] = content = Hash(Writing.Compose(node).OwnPart);
            }

            return content;
        }

        public Dictionary<VaultNode, string> All()
        {
            foreach (var name in Writing.Names)
            {
                Of(name.Node);
            }

            return made;
        }
    }

    private sealed class Run(VaultSyncJob job, OneDriveConnection connection, CancellationToken ct)
    {
        private readonly ItemOwner owner = connection.Owner;
        private readonly Dictionary<string, string> folders = [];
        private Dictionary<VaultNode, WrittenVaultNote> rows = [];
        private readonly HashSet<string> inside = new(StringComparer.Ordinal);
        private readonly HashSet<VaultNode> searching = [];
        private readonly Dictionary<string, string> present = new(StringComparer.Ordinal);
        private OneDriveAppFolder? appFolder;
        private int writes;
        private int left;
        private int failures;
        private bool unreachable;
        private VaultProgress? progress = connection.Progress;
        private DateTimeOffset? progressStored;
        private bool resultStored;

        public async Task<bool> GoAsync()
        {
            try
            {
                return await SyncAsync();
            }
            finally
            {
                if (!resultStored && (progressStored is not null || connection.Progress?.At is not null))
                {
                    await job.Store.SaveProgressAsync(connection, progress! with { Current = null, At = null }, CancellationToken.None);
                }
            }
        }

        private async Task<bool> SyncAsync()
        {
            rows = (await job.Store.ListNotesAsync(owner, connection.AccountId, ct)).ToDictionary(n => n.Node);
            var graph = await job.Reader.ReadAsync(owner, ct);
            var plan = await MakeAsync(graph, [], null);
            var working = false;
            List<string> foreign = [];
            string? trouble = null;
            DateTimeOffset? retryAfter = null;
            var capped = false;
            try
            {
                await MoveAsync(plan);
                working = Due(plan).Count > 0 || Retitled(plan.Notes).Count > 0;
                if (working)
                {
                    foreign = await ReadFolderAsync();
                    plan = await MakeAsync(graph, foreign, plan);
                    await RetitleAsync(plan);
                    capped = await WriteAsync(plan);
                    trouble = unreachable ? VaultTrouble.OutOfReach : null;
                }
            }
            catch (Disconnected)
            {
                return false;
            }
            catch (OneDriveException e)
            {
                trouble = e.Failure switch
                {
                    OneDriveFailure.SignedOut => VaultTrouble.SignedOut,
                    OneDriveFailure.Refused => VaultTrouble.Refused,
                    OneDriveFailure.Full => VaultTrouble.Full,
                    OneDriveFailure.Busy => VaultTrouble.Busy,
                    _ => VaultTrouble.OutOfReach,
                };
                retryAfter = e.Failure == OneDriveFailure.Busy && e.RetryAfter is { } wait ? job.Time.GetUtcNow() + wait : null;
            }

            await SettleAsync(plan);
            var waiting = plan.Held + (trouble is null && !capped ? left : Due(plan).Count);
            var kept = capped || trouble is not null
                ? progress is null ? null : progress with { Current = null, At = capped ? job.Time.GetUtcNow() : null }
                : null;
            await job.Store.SaveRunAsync(connection, new VaultRunResult(trouble, retryAfter, appFolder?.Path ?? connection.Folder,
                appFolder?.Id ?? connection.FolderItemId,
                waiting == 0 && trouble is null ? job.Time.GetUtcNow() : connection.LastSyncedAt, waiting,
                appFolder is null ? connection.FolderUrl : appFolder.Url ?? connection.FolderUrl, kept), ct);
            resultStored = true;
            if (!working || (trouble is not null && !capped))
            {
                return false;
            }

            if (capped)
            {
                return true;
            }

            var written = plan.Contents.All();
            plan = null;
            graph = null;
            var (later, _) = await HoldAsync(await job.Reader.ReadAsync(owner, ct));
            return Changed(written, new Contents(later, job.Composed).All()) || Retitled(Names(later, foreign)).Count > 0;
        }

        private List<WrittenVaultNote> Retitled(Dictionary<VaultNode, VaultName> notes) => [.. rows.Values
            .Where(r => notes.TryGetValue(r.Node, out var note) && note.Name != r.Name && !IsHeld(r, note.Name))
            .Select(r => r with { Name = notes[r.Node].Name, FileName = r.Name })];

        private async Task RetitleAsync(Plan plan)
        {
            var retitled = Retitled(plan.Notes);
            if (retitled.Count > 0)
            {
                await ChangeAsync([], retitled);
            }
        }

        private static bool CanRetitle(WrittenVaultNote row) =>
            row is { ItemId: not null, FileName: null, NotThere: false, NamedByUser: false, State: VaultNoteStates.Synced };

        private static bool Changed(Dictionary<VaultNode, string> before, Dictionary<VaultNode, string> after) =>
            before.Count != after.Count || after.Any(n => !before.TryGetValue(n.Key, out var content) || content != n.Value);

        private Dictionary<VaultNode, VaultName> Names(VaultGraph graph, IReadOnlyCollection<string> foreign) =>
            Open(graph, foreign).Names.ToDictionary(n => n.Node);

        private VaultWriter.VaultWriting Open(VaultGraph graph, IReadOnlyCollection<string> foreign)
        {
            var kept = rows.Values.ToDictionary(r => VaultNames.Key(r.Node.Type, r.Node.Id), r => r.Name);
            var number = 0;
            foreach (var name in foreign)
            {
                kept[VaultNames.Key("file", $"{number++}")] = name;
            }

            var renamable = rows.Values.Where(CanRetitle).Select(r => VaultNames.Key(r.Node.Type, r.Node.Id)).ToHashSet(StringComparer.Ordinal);
            return VaultWriter.Open(graph, kept, renamable, job.Composed);
        }

        private async Task<Plan> MakeAsync(UserGraph user, IReadOnlyCollection<string> foreign, Plan? before)
        {
            var (graph, held) = await HoldAsync(user);
            var writing = Open(graph, foreign);
            var notes = writing.Names.ToDictionary(n => n.Node);
            var same = before is not null && before.Notes.Count == notes.Count && !notes.Values.Except(before.Notes.Values).Any();
            var parts = same ? before!.Parts : notes.Keys.ToDictionary(n => n, n => Hash(writing.Compose(n).OwnPart));
            var contents = new Contents(graph, job.Composed);

            var moved = new List<(VaultNode, VaultNode)>();
            foreach (var (node, note) in notes.Where(n => n.Key.Type == VaultNodes.Entity && !rows.ContainsKey(n.Key)))
            {
                var old = rows.Values.FirstOrDefault(r => r.Node.Type == VaultNodes.Entity && !notes.ContainsKey(r.Node) && r.Name == note.Name);
                if (old is not null)
                {
                    moved.Add((old.Node, node));
                }
            }

            var newest = graph.Items.OrderByDescending(i => CaptureValidator.ParseTimestamp(i.CapturedAt))
                .ThenBy(i => i.Id, StringComparer.Ordinal).Select(i => i.Id).ToList();
            var learnings = graph.Learnings.SelectMany(l => l.Sources, (l, s) => (s.ItemId, l.Learning.Id)).ToLookup(p => p.ItemId, p => p.Id);
            return new Plan(writing, notes, parts, contents, moved, held, newest, learnings);
        }

        private async Task<(VaultGraph Graph, int Held)> HoldAsync(UserGraph user)
        {
            var now = job.Time.GetUtcNow();
            var young = user.Items.Values
                .Where(i => !rows.ContainsKey(new VaultNode(VaultNodes.Link, i.Id)) && !Settled.Contains(i.Status)
                    && CaptureValidator.ParseTimestamp(i.ReceivedAt) + LongestHold > now)
                .Select(i => i.Id)
                .ToList();
            if (young.Count == 0)
            {
                return (user.Graph, 0);
            }

            var done = await job.Steps.LatestStepsAsync(young, PipelineSteps.Learnings, ct);
            var held = young.Where(id => !done.ContainsKey(id)).ToHashSet(StringComparer.Ordinal);
            var graph = user.Graph with
            {
                Items = [.. user.Graph.Items.Where(i => !held.Contains(i.Id))],
                Learnings = [.. user.Graph.Learnings.Where(l => rows.ContainsKey(new VaultNode(VaultNodes.Learning, l.Learning.Id))
                    || l.Sources.Count == 0 || l.Sources.Any(s => !held.Contains(s.ItemId)))],
            };
            return (graph, held.Count);
        }

        private async Task MoveAsync(Plan plan)
        {
            if (plan.Moved.Count == 0)
            {
                return;
            }

            await ChangeAsync([.. plan.Moved.Select(m => m.Old)], [.. plan.Moved.Select(m => rows[m.Old] with { Node = m.New, LookedSinceGone = false })]);
        }

        private static bool IsDue(Plan plan, VaultNode node, WrittenVaultNote? row)
        {
            if (row is null || row.Sending is not null || row.State == VaultNoteStates.Deleting)
            {
                return true;
            }

            if (plan.Parts.TryGetValue(node, out var part))
            {
                return row.Written?.Part != part || RenameWaits(row) || (row.NotThere && row.Format != VaultWriter.FormatVersion);
            }

            return RenameWaits(row)
                || !(row.NotThere || row.State == VaultNoteStates.Gone || (row.State == VaultNoteStates.Yours && row.LookedSinceGone));
        }

        private static bool RenameWaits(WrittenVaultNote row) => row is { FileName: not null, NotThere: false };

        private List<VaultNode> Due(Plan plan)
        {
            var links = plan.Notes.Keys.Where(n => n.Type == VaultNodes.Link).Select(n => n.Id).ToHashSet(StringComparer.Ordinal);
            var ordered = new List<VaultNode>();
            foreach (var id in plan.LinksNewestFirst.Where(links.Contains))
            {
                ordered.Add(new VaultNode(VaultNodes.Link, id));
                ordered.AddRange(plan.LearningsByLink[id].Select(l => new VaultNode(VaultNodes.Learning, l)));
            }

            string[] rest = [VaultNodes.Learning, VaultNodes.Topic, VaultNodes.Entity, VaultNodes.Home];
            ordered.AddRange(rest.SelectMany(type => plan.Notes.Keys.Where(n => n.Type == type).OrderBy(n => n.Id, StringComparer.Ordinal)));
            ordered.AddRange(rows.Keys.Where(n => !plan.Notes.ContainsKey(n)));
            return [.. ordered.Distinct().Where(n => (plan.Notes.ContainsKey(n) || rows.ContainsKey(n)) && IsDue(plan, n, rows.GetValueOrDefault(n)))];
        }

        private async Task<List<string>> ReadFolderAsync()
        {
            appFolder = await job.Drive.GetAppFolderAsync(connection, ct);
            var files = new Dictionary<string, OneDriveItem>(StringComparer.Ordinal);
            inside.Add(appFolder.Id);
            var open = new Queue<string>([appFolder.Id]);
            while (open.TryDequeue(out var folder))
            {
                foreach (var item in await job.Drive.ListAsync(connection, folder, ct))
                {
                    if (!item.IsFolder)
                    {
                        files[item.Id] = item;
                        continue;
                    }

                    if (inside.Add(item.Id))
                    {
                        open.Enqueue(item.Id);
                    }

                    if (folder == appFolder.Id)
                    {
                        folders[item.Name] = item.Id;
                    }
                }
            }

            await ReadNamesAsync(files);
            var mine = rows.Values.Select(r => r.ItemId).OfType<string>().ToHashSet(StringComparer.Ordinal);
            await FindPendingAsync(files.Values.Where(f => !mine.Contains(f.Id) && f.Name.EndsWith(Extension, StringComparison.OrdinalIgnoreCase)).ToList(), mine);
            List<string> foreign = [.. files.Values.Where(f => !mine.Contains(f.Id) && f.Name.EndsWith(Extension, StringComparison.OrdinalIgnoreCase))
                .Select(f => f.Name[..^Extension.Length])];
            foreach (var file in files.Values.Where(f => f.Name.EndsWith(Extension, StringComparison.OrdinalIgnoreCase)))
            {
                present[file.Id] = Stem(file.Name);
            }

            await NameAgainAsync(foreign);
            await DropHeldRenamesAsync();
            return foreign;
        }

        private async Task NameAgainAsync(List<string> foreign)
        {
            var others = foreign.ToHashSet(VaultNames.Comparer);
            var taken = new HashSet<string>(foreign.Concat(rows.Values.Select(r => r.Name)), VaultNames.Comparer);
            var blocked = rows.Values.Where(r => r.FileName is not null && others.Contains(r.Name))
                .Select(r => r with { Name = VaultNames.Take(VaultNames.WithoutNumber(r.Name), taken) })
                .ToList();
            if (blocked.Count > 0)
            {
                await ChangeAsync([], blocked);
            }
        }

        private bool IsHeld(WrittenVaultNote row, string name) =>
            present.Any(f => f.Key != row.ItemId && VaultNames.Comparer.Equals(f.Value, name));

        private async Task DropHeldRenamesAsync()
        {
            var dropped = rows.Values
                .Where(r => r is { FileName: not null, NotThere: false } && IsHeld(r, r.Name) && !IsTaken(r, r.FileName))
                .Select(r => r with { Name = r.FileName!, FileName = null })
                .ToList();
            if (dropped.Count > 0)
            {
                await ChangeAsync([], dropped);
            }
        }

        private async Task ReadNamesAsync(Dictionary<string, OneDriveItem> files)
        {
            var next = new Dictionary<VaultNode, WrittenVaultNote>();
            foreach (var row in rows.Values.Where(r => r.ItemId is not null))
            {
                var file = files.GetValueOrDefault(row.ItemId!);
                if (file is null)
                {
                    try
                    {
                        var found = await job.Drive.GetAsync(connection, row.ItemId!, ct);
                        file = await InsideAsync(found) ? found : null;
                    }
                    catch (OneDriveException e) when (e.Failure == OneDriveFailure.Missing)
                    {
                    }
                }

                if (file is null)
                {
                    next[row.Node] = row with { NotThere = true };
                    continue;
                }

                var name = Stem(file.Name);
                var seen = name == row.FileName ? row : row with { Name = name, FileName = null, NamedByUser = row.NamedByUser || name != row.Name };
                if (row.NotThere)
                {
                    seen = seen with { NotThere = false, Sending = row.Sending ?? row.Written };
                }

                next[row.Node] = seen;
            }

            while (true)
            {
                var clashing = rows.Keys.Select(n => next.GetValueOrDefault(n) ?? rows[n])
                    .GroupBy(r => r.Name, VaultNames.Comparer)
                    .Where(g => g.Count() > 1)
                    .SelectMany(g => g)
                    .Where(r => r.Name != rows[r.Node].Name)
                    .ToList();
                if (clashing.Count == 0)
                {
                    break;
                }

                foreach (var row in clashing)
                {
                    next[row.Node] = row with { Name = rows[row.Node].Name };
                }
            }

            var changed = next.Values.Where(r => r != rows[r.Node]).ToList();
            if (changed.Count > 0)
            {
                await ChangeAsync([], changed);
            }
        }

        private async Task<bool> InsideAsync(OneDriveItem file)
        {
            var above = new HashSet<string>(StringComparer.Ordinal);
            var parent = file.ParentId;
            while (parent is not null && !inside.Contains(parent) && above.Add(parent))
            {
                try
                {
                    parent = (await job.Drive.GetAsync(connection, parent, ct)).ParentId;
                }
                catch (OneDriveException e) when (e.Failure == OneDriveFailure.Missing)
                {
                    return false;
                }
            }

            if (parent is null || !inside.Contains(parent))
            {
                return false;
            }

            inside.UnionWith(above);
            return true;
        }

        private async Task FindPendingAsync(List<OneDriveItem> unknown, HashSet<string> mine)
        {
            var pending = rows.Values.Where(r => r.ItemId is null && r.Sending is not null).Select(r => r.Node).ToList();
            if (pending.Count == 0)
            {
                return;
            }

            var names = pending.Select(n => (rows[n].FileName ?? rows[n].Name) + Extension).ToHashSet(StringComparer.OrdinalIgnoreCase);
            var searched = pending.ToDictionary(n => n, n => (rows[n].Searched?.Split(',') ?? []).ToHashSet(StringComparer.Ordinal));
            var next = unknown.Where(f => searched.Values.Any(read => !read.Contains(Key(f))))
                .OrderByDescending(f => names.Contains(f.Name))
                .ThenByDescending(f => f.Modified)
                .ThenBy(f => f.Id, StringComparer.Ordinal)
                .Take(MaxUnknownReads);
            var read = new List<(OneDriveItem File, byte[] Content)>();
            var inARow = 0;
            foreach (var file in next)
            {
                try
                {
                    read.Add((file, await job.Drive.ReadAsync(connection, file.Id, ct)));
                    inARow = 0;
                }
                catch (OneDriveException e) when (e.Failure == OneDriveFailure.Missing)
                {
                    unknown.Remove(file);
                }
                catch (OneDriveException e) when (e.Failure == OneDriveFailure.OutOfReach)
                {
                    unreachable = true;
                    if (++inARow >= MaxFailuresInARow)
                    {
                        break;
                    }
                }
            }

            foreach (var node in pending)
            {
                var row = rows[node];
                var fitting = read.Where(f => !mine.Contains(f.File.Id) && Fits(row, f.Content))
                    .OrderByDescending(f => IsPendingPart(f.Content, row.Sending!)).ToList();
                if (fitting.Count > 0)
                {
                    mine.Add(fitting[0].File.Id);
                    await ChangeAsync([], [Found(row, fitting[0].File, fitting[0].Content)]);
                    continue;
                }

                searched[node].UnionWith(read.Select(f => Key(f.File)));
                if (unknown.Any(f => !mine.Contains(f.Id) && !searched[node].Contains(Key(f))))
                {
                    searching.Add(node);
                    await ChangeAsync([], [row with { Searched = string.Join(',', searched[node].Order(StringComparer.Ordinal)) }]);
                }
                else if (unknown.Any(f => !mine.Contains(f.Id) && f.Name.Equals((row.FileName ?? row.Name) + Extension, StringComparison.OrdinalIgnoreCase)))
                {
                    await ChangeAsync([node], []);
                }
                else if (row.Searched is not null)
                {
                    await ChangeAsync([], [row with { Searched = null }]);
                }
            }
        }

        private WrittenVaultNote Found(WrittenVaultNote row, OneDriveItem file, byte[] content)
        {
            var stem = Stem(file.Name);
            var seen = stem == row.FileName
                ? row
                : row with { NamedByUser = row.NamedByUser || stem != row.Name };
            var named = stem == row.FileName || IsTaken(row, stem)
                ? seen
                : seen with { Name = stem, FileName = null };
            return IsPendingPart(content, row.Sending!)
                ? Confirmed(named, file, row.Sending!)
                : named with { ItemId = file.Id, ETag = file.ETag, Searched = null };
        }

        private bool IsTaken(WrittenVaultNote row, string name) =>
            rows.Values.Any(r => r.Node != row.Node && VaultNames.Comparer.Equals(r.Name, name));

        private async Task<T?> AskAsync<T>(Func<Task<T?>> ask)
            where T : class
        {
            for (var attempt = 0; attempt < MaxAsks; attempt++)
            {
                try
                {
                    return await ask();
                }
                catch (OneDriveException e) when (e.Failure == OneDriveFailure.OutOfReach)
                {
                }
                catch (OneDriveException e) when (e.Failure == OneDriveFailure.Missing)
                {
                    break;
                }
            }

            return null;
        }

        private async Task<OneDriveItem> ReplaceAsync(OneDriveItem item, byte[] content, VaultHashes hashes)
        {
            try
            {
                return await job.Drive.ReplaceAsync(connection, item.Id, item.ETag, content, ct);
            }
            catch (OneDriveException e) when (e.Failure == OneDriveFailure.OutOfReach)
            {
                var stored = await AskAsync(async () =>
                    await ReadFileAsync(item.Id) is { } file && IsPendingPart(file.Content, hashes) ? file.Item : null);
                if (stored is null)
                {
                    throw;
                }

                return stored;
            }
        }

        private async Task DeleteAsync(OneDriveItem item)
        {
            try
            {
                await job.Drive.DeleteAsync(connection, item.Id, item.ETag, ct);
            }
            catch (OneDriveException e) when (e.Failure == OneDriveFailure.OutOfReach)
            {
                if (await AskAsync(async () => await ReadFileAsync(item.Id) is null ? "gone" : null) is null)
                {
                    throw;
                }
            }
        }

        private async Task<bool> WriteAsync(Plan plan)
        {
            var due = Due(plan);
            var done = progress?.Done ?? 0;
            progress = new VaultProgress(done, done + due.Count, null, null);
            foreach (var node in due)
            {
                if (writes >= MaxWrites)
                {
                    return true;
                }

                if (searching.Contains(node))
                {
                    left++;
                    continue;
                }

                await CheckAsync();
                await ReportAsync(plan.Notes.TryGetValue(node, out var named) ? named.Name : rows[node].Name);
                var leftBefore = left;
                try
                {
                    if (plan.Notes.ContainsKey(node))
                    {
                        var note = plan.Writing.Compose(node);
                        await WriteNoteAsync(note, plan.Hashes(node), rows.GetValueOrDefault(node));
                    }
                    else
                    {
                        await WriteGoneAsync(rows[node]);
                    }

                    failures = 0;
                    if (left == leftBefore)
                    {
                        progress = progress with { Done = progress.Done + 1 };
                    }
                }
                catch (OneDriveException e) when (e.Failure is OneDriveFailure.OutOfReach or OneDriveFailure.Missing)
                {
                    left++;
                    unreachable = true;
                    if (++failures >= MaxFailuresInARow)
                    {
                        throw new OneDriveException(OneDriveFailure.OutOfReach);
                    }
                }
            }

            return false;
        }

        private async Task ReportAsync(string name)
        {
            var now = job.Time.GetUtcNow();
            if (now - progressStored < ProgressPause)
            {
                return;
            }

            await job.Store.SaveProgressAsync(connection, progress! with { Current = name, At = now }, ct);
            progressStored = now;
        }

        private async Task WriteNoteAsync(VaultNote note, VaultHashes hashes, WrittenVaultNote? row)
        {
            row ??= new WrittenVaultNote(new VaultNode(note.NodeType, note.NodeId), note.Folder, note.Name, null, null, VaultWriter.FormatVersion, VaultNoteStates.Synced,
                null, null, null, false, false);
            if (row.State == VaultNoteStates.Deleting)
            {
                row = row.NotThere
                    ? row with { ItemId = null, ETag = null, NotThere = false, Written = null, Sending = null, State = VaultNoteStates.Synced }
                    : row with { State = VaultNoteStates.Synced };
            }

            if (row.NotThere)
            {
                row = Deleted(row);
                if (row.Written is { } written && (row.Format != VaultWriter.FormatVersion || written.Content == hashes.Content))
                {
                    await ChangeAsync([], [row with { Written = hashes, Sending = null, Format = VaultWriter.FormatVersion, LookedSinceGone = false }]);
                    return;
                }

                row = row with { ItemId = null, ETag = null, NotThere = false, State = VaultNoteStates.Synced };
            }

            if (row.ItemId is null)
            {
                await CreateAsync(note, hashes, row);
                return;
            }

            var id = row.ItemId;
            for (var attempt = 0; attempt <= MaxRestarts; attempt++)
            {
                if (await ReadFileAsync(id) is not { } file)
                {
                    await WriteNoteAsync(note, hashes, row with { NotThere = true });
                    return;
                }

                var (item, bytes) = file;
                try
                {
                    (row, item) = await RenameAsync(row, item);
                    var synced = row with { State = VaultNoteStates.Synced, Format = VaultWriter.FormatVersion, LookedSinceGone = false, FileName = null };
                    if (VaultNote.Merge(bytes, note.OwnPart) is not { } merged)
                    {
                        await ChangeAsync([], [row with
                        {
                            State = VaultNoteStates.Yours, Written = hashes, Sending = null, Format = VaultWriter.FormatVersion,
                            LookedSinceGone = false, FileName = null,
                        }]);
                        return;
                    }

                    if (merged.AsSpan().SequenceEqual(bytes))
                    {
                        await ChangeAsync([], [Confirmed(synced, item, hashes)]);
                        return;
                    }

                    await ChangeAsync([], [row with { Sending = hashes }]);
                    await CheckAsync();
                    var stored = await ReplaceAsync(item, merged, hashes);
                    writes++;
                    await ChangeAsync([], [Confirmed(synced, stored, hashes)]);
                    return;
                }
                catch (OneDriveException e) when (e.Failure == OneDriveFailure.Changed)
                {
                }
                catch (OneDriveException e) when (e.Failure == OneDriveFailure.Missing)
                {
                    await WriteNoteAsync(note, hashes, row with { NotThere = true });
                    return;
                }
            }

            left++;
        }

        private async Task CreateAsync(VaultNote note, VaultHashes hashes, WrittenVaultNote row)
        {
            var folder = appFolder!.Id;
            if (row.Folder.Length > 0)
            {
                if (!folders.TryGetValue(row.Folder, out var known))
                {
                    known = (await job.Drive.EnsureFolderAsync(connection, appFolder.Id, row.Folder, ct)).Id;
                    folders[row.Folder] = known;
                    inside.Add(known);
                }

                folder = known;
            }

            var pending = row with
            {
                Sending = hashes, State = VaultNoteStates.Synced, Format = VaultWriter.FormatVersion, FileName = null, Searched = null,
            };
            await ChangeAsync([], [pending]);
            await CheckAsync();
            try
            {
                var content = Encoding.UTF8.GetBytes(VaultNote.New(note.OwnPart));
                var stored = await job.Drive.CreateAsync(connection, folder, row.Name + Extension, content, ct);
                writes++;
                await ChangeAsync([], [Confirmed(pending, stored, hashes)]);
            }
            catch (OneDriveException e) when (e.Failure == OneDriveFailure.Changed)
            {
                left++;
            }
            catch (OneDriveException e) when (e.Failure == OneDriveFailure.OutOfReach)
            {
                var found = await AskAsync(async () =>
                {
                    if (await job.Drive.FindAsync(connection, folder, row.Name + Extension, ct) is not { } file)
                    {
                        return null;
                    }

                    var content = await job.Drive.ReadAsync(connection, file.Id, ct);
                    return Fits(pending, content) ? Found(pending, file, content) : null;
                });
                if (found is null)
                {
                    throw;
                }

                writes++;
                await ChangeAsync([], [found]);
            }
        }

        private async Task WriteGoneAsync(WrittenVaultNote row)
        {
            if (row.ItemId is null)
            {
                await ChangeAsync([row.Node], []);
                return;
            }

            if (row.NotThere)
            {
                await LostAsync(row);
                return;
            }

            var id = row.ItemId;
            for (var attempt = 0; attempt <= MaxRestarts; attempt++)
            {
                if (await ReadFileAsync(id) is not { } file)
                {
                    await LostAsync(row);
                    return;
                }

                var (item, bytes) = file;
                var start = VaultNote.LineStart(bytes);
                var deletes = start >= 0 && !VaultNote.UserWrote(bytes.AsSpan(start));
                if (!deletes && row.State == VaultNoteStates.Deleting)
                {
                    row = row with { State = VaultNoteStates.Synced };
                    await ChangeAsync([], [row]);
                }

                try
                {
                    if (start < 0)
                    {
                        (row, _) = await RenameAsync(row, item);
                        await ChangeAsync([], [row with
                        {
                            State = VaultNoteStates.Yours, Written = row.Sending ?? row.Written, Sending = null, LookedSinceGone = true,
                            FileName = null,
                        }]);
                        return;
                    }

                    if (deletes)
                    {
                        await ChangeAsync([], [row with { State = VaultNoteStates.Deleting }]);
                        await CheckAsync();
                        try
                        {
                            await DeleteAsync(item);
                        }
                        catch (OneDriveException e) when (e.Failure is OneDriveFailure.Changed or OneDriveFailure.Missing)
                        {
                            row = row with { State = VaultNoteStates.Synced };
                            await ChangeAsync([], [row]);
                            throw;
                        }

                        writes++;
                        present.Remove(item.Id);
                        await ChangeAsync([row.Node], []);
                        return;
                    }

                    var part = Encoding.UTF8.GetString(bytes.AsSpan(0, start));
                    var marked = VaultNote.MarkGone(part, row.Node.Type);
                    var hashes = new VaultHashes(Hash(marked), row.Sending?.Content ?? row.Written?.Content ?? "");
                    (row, item) = await RenameAsync(row, item);
                    var gone = row with { State = VaultNoteStates.Gone, LookedSinceGone = false, FileName = null };
                    if (marked == part)
                    {
                        await ChangeAsync([], [Confirmed(gone, item, hashes)]);
                        return;
                    }

                    await ChangeAsync([], [row with { Sending = hashes }]);
                    await CheckAsync();
                    var stored = await ReplaceAsync(item, [.. Encoding.UTF8.GetBytes(marked), .. bytes.AsSpan(start)], hashes);
                    writes++;
                    await ChangeAsync([], [Confirmed(gone, stored, hashes)]);
                    return;
                }
                catch (OneDriveException e) when (e.Failure == OneDriveFailure.Changed)
                {
                }
                catch (OneDriveException e) when (e.Failure == OneDriveFailure.Missing)
                {
                    await LostAsync(row);
                    return;
                }
            }

            left++;
        }

        private Task LostAsync(WrittenVaultNote row) =>
            row.State == VaultNoteStates.Deleting ? ChangeAsync([row.Node], []) : ChangeAsync([], [Deleted(row)]);

        private async Task<(WrittenVaultNote Row, OneDriveItem Item)> RenameAsync(WrittenVaultNote row, OneDriveItem file)
        {
            var name = row.Name + Extension;
            if (row.FileName is null || file.Name == name)
            {
                return (row, file);
            }

            var stem = Stem(file.Name);
            if (stem != row.FileName)
            {
                var named = row with { Name = IsTaken(row, stem) ? row.Name : stem, FileName = null };
                await ChangeAsync([], [named]);
                return (named, file);
            }

            await CheckAsync();
            return (row, await job.Drive.RenameAsync(connection, file.Id, file.ETag, name, ct));
        }

        private async Task<(OneDriveItem Item, byte[] Content)?> ReadFileAsync(string id)
        {
            try
            {
                var item = await job.Drive.GetAsync(connection, id, ct);
                return await InsideAsync(item) ? (item, await job.Drive.ReadAsync(connection, id, ct)) : null;
            }
            catch (OneDriveException e) when (e.Failure == OneDriveFailure.Missing)
            {
                return null;
            }
        }

        private WrittenVaultNote Confirmed(WrittenVaultNote row, OneDriveItem file, VaultHashes hashes) =>
            row with { ItemId = file.Id, ETag = file.ETag, Written = hashes, WrittenAt = job.Time.GetUtcNow(), Sending = null, Searched = null };

        private async Task SettleAsync(Plan plan)
        {
            var changed = rows.Values
                .Where(r => plan.Notes.ContainsKey(r.Node) && !IsDue(plan, r.Node, r)
                    && (r.Format != VaultWriter.FormatVersion || r.LookedSinceGone))
                .Select(r => r with
                {
                    Written = r.Format != VaultWriter.FormatVersion && r.Written is not null ? plan.Hashes(r.Node) : r.Written,
                    Format = VaultWriter.FormatVersion,
                    LookedSinceGone = false,
                })
                .ToList();
            if (changed.Count > 0)
            {
                await job.Store.ChangeNotesAsync(owner, connection.AccountId, connection.SavedAt, [], changed, ct);
            }
        }

        private async Task CheckAsync()
        {
            if (await job.Store.GetConnectionAsync(owner, ct) is not { } present || present.AccountId != connection.AccountId
                || present.SavedAt != connection.SavedAt)
            {
                throw new Disconnected();
            }
        }

        private async Task ChangeAsync(IReadOnlyList<VaultNode> remove, IReadOnlyList<WrittenVaultNote> save)
        {
            if (!await job.Store.ChangeNotesAsync(owner, connection.AccountId, connection.SavedAt, remove, save, ct))
            {
                await CheckAsync();
                job.Logger.LogWarning("The list of notes refused a change: two notes would have one name.");
                throw new InvalidOperationException("The list of notes refused a change.");
            }

            foreach (var node in remove)
            {
                rows.Remove(node);
            }

            foreach (var note in save)
            {
                rows[note.Node] = note;
            }
        }
    }

    private IVaultStore Store => store;

    private IOneDrive Drive => drive;

    private VaultGraphReader Reader => reader;

    private IStepStore Steps => steps;

    private TimeProvider Time => time;

    private ILogger Logger => logger;

    private Action<string>? Composed => composed;
}
