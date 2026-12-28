using System.Security.Cryptography;
using System.Text;
using Microsoft.Extensions.Logging;
using Squirrel.Core;

namespace Squirrel.Pipeline;

public sealed class VaultSyncJob(IVaultStore store, IOneDrive drive, VaultGraphReader reader, IStepStore steps, IProcessingQueue queue,
    IJobQueries jobs, TimeProvider time, ILogger<VaultSyncJob> logger) : IKindJob
{
    public const int MaxWrites = 200;
    public const int MaxRestarts = 3;
    public const int MaxFailuresInARow = 3;
    public static readonly TimeSpan LongestHold = TimeSpan.FromMinutes(15);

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

    private static VaultNode NodeOf(VaultNote note) => new(note.NodeType, note.NodeId);

    private sealed class Disconnected : Exception;

    private sealed record Plan(
        Dictionary<VaultNode, VaultNote> Notes,
        Dictionary<VaultNode, VaultHashes> Hashes,
        List<(VaultNode Old, VaultNode New)> Moved,
        int Held,
        List<string> LinksNewestFirst,
        ILookup<string, string> LearningsByLink);

    private sealed class Run(VaultSyncJob job, OneDriveConnection connection, CancellationToken ct)
    {
        private readonly ItemOwner owner = connection.Owner;
        private readonly Dictionary<string, string> folders = [];
        private Dictionary<VaultNode, WrittenVaultNote> rows = [];
        private OneDriveAppFolder? appFolder;
        private int writes;
        private int left;
        private int failures;
        private bool unreachable;

        public async Task<bool> GoAsync()
        {
            rows = (await job.Store.ListNotesAsync(owner, connection.AccountId, ct)).ToDictionary(n => n.Node);
            var graph = await job.Reader.ReadAsync(owner, ct);
            var plan = await MakeAsync(graph, []);
            var start = plan.Hashes;
            var working = false;
            string? trouble = null;
            DateTimeOffset? retryAfter = null;
            var capped = false;
            try
            {
                await MoveAsync(plan);
                working = Due(plan).Count > 0;
                if (working)
                {
                    var foreign = await ReadFolderAsync();
                    plan = await MakeAsync(graph, foreign);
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
            await job.Store.SaveRunAsync(connection, new VaultRunResult(trouble, retryAfter, appFolder?.Path ?? connection.Folder,
                appFolder?.Id ?? connection.FolderItemId,
                waiting == 0 && trouble is null ? job.Time.GetUtcNow() : connection.LastSyncedAt, waiting), ct);
            if (!working || (trouble is not null && !capped))
            {
                return false;
            }

            return capped || Changed(start, (await MakeAsync(await job.Reader.ReadAsync(owner, ct), [])).Hashes);
        }

        private static bool Changed(Dictionary<VaultNode, VaultHashes> before, Dictionary<VaultNode, VaultHashes> after) =>
            before.Count != after.Count || after.Any(n => !before.TryGetValue(n.Key, out var hashes) || hashes.Content != n.Value.Content);

        private async Task<Plan> MakeAsync(UserGraph user, IReadOnlyCollection<string> foreign)
        {
            var (graph, held) = await HoldAsync(user);
            var kept = rows.Values.ToDictionary(r => VaultNames.Key(r.Node.Type, r.Node.Id), r => r.Name);
            var number = 0;
            foreach (var name in foreign)
            {
                kept[VaultNames.Key("file", $"{number++}")] = name;
            }

            var notes = VaultWriter.Write(graph, kept).ToDictionary(NodeOf);
            var ids = graph.Items.Select(i => (VaultNodes.Link, i.Id))
                .Concat(graph.Learnings.Select(l => (VaultNodes.Learning, l.Learning.Id)))
                .Concat(graph.Topics.Select(t => (VaultNodes.Topic, t.Id)))
                .Concat(graph.Entities.Select(e => (VaultNodes.Entity, e.Entity.Id)))
                .Append((VaultNodes.Home, VaultNodes.Home))
                .ToDictionary(n => VaultNames.Key(n.Item1, n.Item2), n => n.Item2);
            var plain = VaultWriter.Write(graph, ids).ToDictionary(NodeOf);
            var hashes = notes.ToDictionary(n => n.Key, n => new VaultHashes(Hash(n.Value.OwnPart), Hash(plain[n.Key].OwnPart)));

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
            return new Plan(notes, hashes, moved, held, newest, learnings);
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
            if (row is null || row.Sending is not null)
            {
                return true;
            }

            if (plan.Hashes.TryGetValue(node, out var hashes))
            {
                return row.Written?.Part != hashes.Part || RenameWaits(row) || (row.NotThere && row.Format != VaultWriter.FormatVersion);
            }

            return RenameWaits(row)
                || !(row.State == VaultNoteStates.Gone || (row.State == VaultNoteStates.Yours && row.LookedSinceGone));
        }

        private static bool RenameWaits(WrittenVaultNote row) => row is { FileName: not null, NotThere: false };

        private List<VaultNode> Due(Plan plan)
        {
            var links = plan.Notes.Values.Where(n => n.NodeType == VaultNodes.Link).ToDictionary(n => n.NodeId);
            var ordered = new List<VaultNode>();
            foreach (var id in plan.LinksNewestFirst.Where(links.ContainsKey))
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
            var all = new HashSet<string>(StringComparer.Ordinal) { appFolder.Id };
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

                    if (all.Add(item.Id))
                    {
                        open.Enqueue(item.Id);
                    }

                    if (folder == appFolder.Id)
                    {
                        folders[item.Name] = item.Id;
                    }
                }
            }

            await ReadNamesAsync(files, all);
            var mine = rows.Values.Select(r => r.ItemId).OfType<string>().ToHashSet(StringComparer.Ordinal);
            await FindPendingAsync(files.Values.Where(f => !mine.Contains(f.Id)).ToList(), mine);
            List<string> foreign = [.. files.Values.Where(f => !mine.Contains(f.Id) && f.Name.EndsWith(Extension, StringComparison.OrdinalIgnoreCase))
                .Select(f => f.Name[..^Extension.Length])];
            await NameAgainAsync(foreign);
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

        private async Task ReadNamesAsync(Dictionary<string, OneDriveItem> files, HashSet<string> inside)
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
                        file = found.ParentId is { } parent && inside.Contains(parent) ? found : null;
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

                var name = file.Name.EndsWith(Extension, StringComparison.OrdinalIgnoreCase) ? file.Name[..^Extension.Length] : file.Name;
                var seen = name == row.FileName ? row : row with { Name = name, FileName = null };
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

        private async Task FindPendingAsync(List<OneDriveItem> others, HashSet<string> mine)
        {
            foreach (var row in rows.Values.Where(r => r.ItemId is null && r.Sending is not null).ToList())
            {
                var folder = row.Folder.Length == 0 ? appFolder!.Id : folders.GetValueOrDefault(row.Folder);
                var file = others.FirstOrDefault(f => f.ParentId == folder && f.Name.Equals((row.FileName ?? row.Name) + Extension, StringComparison.OrdinalIgnoreCase));
                if (file is null)
                {
                    continue;
                }

                var bytes = await job.Drive.ReadAsync(connection, file.Id, ct);
                var start = VaultNote.LineStart(bytes);
                if (start >= 0 && Hash(bytes.AsSpan(0, start)) == row.Sending!.Part)
                {
                    mine.Add(file.Id);
                    await ChangeAsync([], [Confirmed(row, file, row.Sending)]);
                }
                else
                {
                    await ChangeAsync([row.Node], []);
                }
            }
        }

        private async Task<bool> WriteAsync(Plan plan)
        {
            foreach (var node in Due(plan))
            {
                if (writes >= MaxWrites)
                {
                    return true;
                }

                await CheckAsync();
                try
                {
                    if (plan.Notes.TryGetValue(node, out var note))
                    {
                        await WriteNoteAsync(note, plan.Hashes[node], rows.GetValueOrDefault(node));
                    }
                    else
                    {
                        await WriteGoneAsync(rows[node]);
                    }

                    failures = 0;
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

        private async Task WriteNoteAsync(VaultNote note, VaultHashes hashes, WrittenVaultNote? row)
        {
            row ??= new WrittenVaultNote(NodeOf(note), note.Folder, note.Name, null, null, VaultWriter.FormatVersion, VaultNoteStates.Synced,
                null, null, null, false, false);
            if (row.NotThere)
            {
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

            for (var attempt = 0; attempt <= MaxRestarts; attempt++)
            {
                if (await ReadFileAsync(row.ItemId) is not { } file)
                {
                    await WriteNoteAsync(note, hashes, row with { NotThere = true });
                    return;
                }

                var (item, bytes) = file;
                var synced = row with { State = VaultNoteStates.Synced, Format = VaultWriter.FormatVersion, LookedSinceGone = false, FileName = null };
                try
                {
                    item = await RenameAsync(row, item);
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
                    var stored = await job.Drive.ReplaceAsync(connection, item.Id, item.ETag, merged, ct);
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
                }

                folder = known;
            }

            var pending = row with { Sending = hashes, State = VaultNoteStates.Synced, Format = VaultWriter.FormatVersion, FileName = null };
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
        }

        private async Task WriteGoneAsync(WrittenVaultNote row)
        {
            if (row.ItemId is null || row.NotThere)
            {
                await ChangeAsync([row.Node], []);
                return;
            }

            for (var attempt = 0; attempt <= MaxRestarts; attempt++)
            {
                if (await ReadFileAsync(row.ItemId) is not { } file)
                {
                    await ChangeAsync([row.Node], []);
                    return;
                }

                var (item, bytes) = file;
                var start = VaultNote.LineStart(bytes);
                try
                {
                    if (start < 0)
                    {
                        await RenameAsync(row, item);
                        await ChangeAsync([], [row with
                        {
                            State = VaultNoteStates.Yours, Sending = null, Format = VaultWriter.FormatVersion, LookedSinceGone = true,
                            FileName = null,
                        }]);
                        return;
                    }

                    if (!VaultNote.UserWrote(bytes.AsSpan(start)))
                    {
                        await CheckAsync();
                        await job.Drive.DeleteAsync(connection, item.Id, item.ETag, ct);
                        writes++;
                        await ChangeAsync([row.Node], []);
                        return;
                    }

                    var part = Encoding.UTF8.GetString(bytes.AsSpan(0, start));
                    var marked = VaultNote.MarkGone(part, row.Node.Type);
                    var hashes = new VaultHashes(Hash(marked), row.Sending?.Content ?? row.Written?.Content ?? "");
                    var gone = row with { State = VaultNoteStates.Gone, Format = VaultWriter.FormatVersion, LookedSinceGone = false, FileName = null };
                    item = await RenameAsync(row, item);
                    if (marked == part)
                    {
                        await ChangeAsync([], [Confirmed(gone, item, hashes)]);
                        return;
                    }

                    await ChangeAsync([], [row with { Sending = hashes }]);
                    await CheckAsync();
                    var stored = await job.Drive.ReplaceAsync(connection, item.Id, item.ETag,
                        [.. Encoding.UTF8.GetBytes(marked), .. bytes.AsSpan(start)], ct);
                    writes++;
                    await ChangeAsync([], [Confirmed(gone, stored, hashes)]);
                    return;
                }
                catch (OneDriveException e) when (e.Failure == OneDriveFailure.Changed)
                {
                }
                catch (OneDriveException e) when (e.Failure == OneDriveFailure.Missing)
                {
                    await ChangeAsync([row.Node], []);
                    return;
                }
            }

            left++;
        }

        private async Task<OneDriveItem> RenameAsync(WrittenVaultNote row, OneDriveItem file)
        {
            var name = row.Name + Extension;
            if (row.FileName is null || file.Name == name)
            {
                return file;
            }

            await CheckAsync();
            return await job.Drive.RenameAsync(connection, file.Id, file.ETag, name, ct);
        }

        private async Task<(OneDriveItem Item, byte[] Content)?> ReadFileAsync(string id)
        {
            try
            {
                var item = await job.Drive.GetAsync(connection, id, ct);
                return (item, await job.Drive.ReadAsync(connection, id, ct));
            }
            catch (OneDriveException e) when (e.Failure == OneDriveFailure.Missing)
            {
                return null;
            }
        }

        private WrittenVaultNote Confirmed(WrittenVaultNote row, OneDriveItem file, VaultHashes hashes) =>
            row with { ItemId = file.Id, ETag = file.ETag, Written = hashes, WrittenAt = job.Time.GetUtcNow(), Sending = null };

        private async Task SettleAsync(Plan plan)
        {
            var changed = rows.Values
                .Where(r => !IsDue(plan, r.Node, r)
                    && (r.Format != VaultWriter.FormatVersion || (r.LookedSinceGone && plan.Notes.ContainsKey(r.Node))))
                .Select(r => r with
                {
                    Written = r.Format != VaultWriter.FormatVersion && r.Written is not null ? plan.Hashes.GetValueOrDefault(r.Node) ?? r.Written : r.Written,
                    Format = VaultWriter.FormatVersion,
                    LookedSinceGone = r.LookedSinceGone && !plan.Notes.ContainsKey(r.Node),
                })
                .ToList();
            var lost = rows.Values.Where(r => r.NotThere && r.Sending is null && !plan.Notes.ContainsKey(r.Node)).Select(r => r.Node).ToList();
            changed.RemoveAll(r => lost.Contains(r.Node));
            if (changed.Count > 0 || lost.Count > 0)
            {
                await job.Store.ChangeNotesAsync(owner, connection.AccountId, connection.SavedAt, lost, changed, ct);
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
}
