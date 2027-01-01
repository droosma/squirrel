using System.Data.Common;
using System.Diagnostics;
using System.Globalization;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.Logging.Abstractions;
using Squirrel.Adapters.OneDrive;
using Squirrel.Adapters.Postgres;
using Squirrel.Adapters.Tests;
using Squirrel.Core;
using Squirrel.Pipeline;
using Squirrel.Tests;
using Xunit.Abstractions;

namespace Squirrel.Worker.Tests;

/// <summary>
/// How a run of the vault grows with the number of links, with PostgreSQL and the fake drive. The tool does not run in CI:
/// SQUIRREL_VAULT_SCALE=42,1000,10000 dotnet test tests/Squirrel.Worker.Tests --filter VaultScale --logger "console;verbosity=detailed"
/// SQUIRREL_VAULT_SCALE_LOG names a file that gets the lines while the tool runs. The process holds the test host and the fake drive too:
/// "process peak" minus "process before" is what the run adds.
/// </summary>
[Trait("Backend", "Postgres")]
public class VaultScaleTests(ITestOutputHelper output)
{
    private static readonly ItemOwner Me = new("github", "1");
    private static readonly CancellationToken Ct = CancellationToken.None;

    [Fact]
    public async Task A_run_asks_the_same_number_of_questions_with_50_and_500_links()
    {
        var texts = new LiveTexts();
        var small = await MeasureAsync(50);
        var large = await MeasureAsync(500, texts.Add);

        Assert.Equal((small.Same.Questions, small.New.Questions), (large.Same.Questions, large.New.Questions));
        foreach (var size in new[] { small, large })
        {
            Assert.Equal(0, size.Same.DriveCalls);
            Assert.Equal(size.Changed, size.New.Writes);
        }

        Assert.True(texts.Made > large.Notes, $"{texts.Made} texts were made for {large.Notes} notes.");
        Assert.InRange(texts.MostAlive, 1, VaultSyncJob.MaxWrites);
    }

    [Fact]
    public async Task The_tool_measures_the_sizes_of_SQUIRREL_VAULT_SCALE()
    {
        var sizes = Environment.GetEnvironmentVariable("SQUIRREL_VAULT_SCALE")?.Split(',') ?? [];
        foreach (var size in sizes)
        {
            var links = int.Parse(size, CultureInfo.InvariantCulture);
            var measured = await MeasureAsync(links);
            var log = Environment.GetEnvironmentVariable("SQUIRREL_VAULT_SCALE_LOG");
            void Print(string line)
            {
                output.WriteLine(line);
                if (log is not null)
                {
                    File.AppendAllText(log, line + "\n");
                }
            }

            Print("| links | run | time | questions | drive calls | writes | process before | process peak | heap peak |");
            Print($"{links} links, {measured.Notes} notes, {measured.Runs} runs to fill in {measured.Fill.TotalSeconds:0} s");
            foreach (var (name, run) in new[] { ("first run", measured.First), ("no change", measured.Same), ("one new link", measured.New) })
            {
                Print(string.Create(CultureInfo.InvariantCulture,
                    $"| {links} | {name} | {run.Time.TotalSeconds:0.00} s | {run.Questions} | {run.DriveCalls} | {run.Writes} | {run.StartMb} MB | {run.PeakMb} MB | {run.HeapMb} MB |"));
            }
        }
    }

    private sealed record Run(TimeSpan Time, int Questions, int DriveCalls, int Writes, long StartMb, long PeakMb, long HeapMb);

    private sealed record Size(Run First, Run Same, Run New, int Changed, int Notes, int Runs, TimeSpan Fill);

    private static async Task<Size> MeasureAsync(int links, Action<string>? composed = null)
    {
        // This clock does not wait: the times are without the pause of OneDriveClient between two requests.
        var time = new VaultSyncJobTests.Clock();
        var database = await TestServers.NewPostgresDatabaseAsync();
        var counter = new Counter();
        var contexts = TestServers.Contexts(database, counter);
        await using (var db = await contexts.CreateDbContextAsync(Ct))
        {
            await db.Database.MigrateAsync(Ct);
        }

        var sample = new Sample(links);
        await sample.SeedAsync(contexts);

        var cloud = new FakeMicrosoft(time);
        var cipher = new SettingsCipher(new byte[32]);
        var vault = new PostgresVaultStore(contexts, _ => Task.FromResult<SettingsCipher?>(cipher));
        var captures = new PostgresCaptureStore(contexts);
        var steps = new PostgresStepStore(contexts);
        var queue = new PostgresProcessingQueue(contexts);
        var reader = new VaultGraphReader(captures, new PostgresKnowledgeStore(contexts), new PostgresLearningStore(contexts, time),
            new PostgresExtractStore(contexts), steps, ExtractKinds.Default, new OwnerPolicy(null));
        var job = new VaultSyncJob(vault,
            new OneDriveClient(new HttpClient(cloud), vault, "client", time, NullLogger<OneDriveClient>.Instance),
            reader, steps, queue, queue, time, NullLogger<VaultSyncJob>.Instance, composed);
        Assert.True(await vault.SignInAsync(Me, "tenant:1", "name", cloud.NewRefreshToken(), time.GetUtcNow(), Ct));

        async Task<Run> RunAsync()
        {
            cloud.Calls.Clear();
            cloud.Secrets.Clear();
            GC.Collect(GC.MaxGeneration, GCCollectionMode.Aggressive, true, true);
            using var process = Process.GetCurrentProcess();
            var start = process.WorkingSet64;
            long peak = start, heap = 0;
            void Sample()
            {
                process.Refresh();
                peak = Math.Max(peak, process.WorkingSet64);
                heap = Math.Max(heap, GC.GetTotalMemory(false));
            }

            using var done = new CancellationTokenSource();
            var sampling = Task.Run(async () =>
            {
                while (!done.IsCancellationRequested)
                {
                    Sample();
                    await Task.Delay(20);
                }
            });
            var asked = counter.Questions;
            var watch = Stopwatch.StartNew();
            Assert.Equal(KindJobResult.Done, await job.RunAsync(JobKinds.VaultSyncMessage(Me), false, Ct));
            watch.Stop();
            var questions = counter.Questions - asked;
            await done.CancelAsync();
            await sampling;
            Sample();
            return new Run(watch.Elapsed, questions, cloud.Calls.Count,
                cloud.Calls.Count(c => c.Method == HttpMethod.Put || c.Method == HttpMethod.Delete), start >> 20, peak >> 20, heap >> 20);
        }

        var fill = Stopwatch.StartNew();
        var first = await RunAsync();
        var runs = 1;
        while ((await vault.GetConnectionAsync(Me, Ct))!.Waiting > 0)
        {
            await RunAsync();
            Assert.True(++runs < 1000, "The runs do not end.");
        }

        fill.Stop();
        Assert.Null((await vault.GetConnectionAsync(Me, Ct))!.Trouble);
        var same = await RunAsync();

        var before = cloud.Entries.ToDictionary(e => e.Id, e => e.ETag);
        await sample.AddOneAsync(contexts);
        var added = await RunAsync();
        var changed = cloud.Entries.Count(e => !e.IsFolder && before.GetValueOrDefault(e.Id) != e.ETag);
        return new Size(first, same, added, changed, cloud.Entries.Count(e => !e.IsFolder), runs, fill.Elapsed);
    }

    /// <summary>Links with 2 learnings and 11 connections each: 3 topics, 6 names, 1 creator and 1 other link.</summary>
    private sealed class Sample(int links)
    {
        private const int Topics = 20;
        private static readonly DateTimeOffset Start = new(2026, 1, 1, 0, 0, 0, TimeSpan.Zero);
        private readonly int names = Math.Max(30, links / 5);
        private readonly int creators = Math.Max(5, links / 20);

        public async Task SeedAsync(IDbContextFactory<SquirrelDbContext> contexts)
        {
            await using (var db = await contexts.CreateDbContextAsync(Ct))
            {
                db.Topics.AddRange(Enumerable.Range(0, Topics).Select(i => new TopicRow
                {
                    Id = $"topic-{i}", Provider = Me.Provider, UserId = Me.UserId, Name = $"Topic {i}", NameKey = $"topic {i}", Kind = "topic",
                    State = "active", CreatedAt = Start, UpdatedAt = Start,
                }));
                db.Entities.AddRange(Enumerable.Range(0, names).Select(i => Entity($"name-{i}", "tool", $"Name {i}")));
                db.Entities.AddRange(Enumerable.Range(0, creators).Select(i => Entity($"creator-{i}", "person", $"Creator {i}")));
                await db.SaveChangesAsync(Ct);
            }

            foreach (var batch in Enumerable.Range(0, links).Chunk(500))
            {
                await AddAsync(contexts, batch);
            }

            await using var analyze = await contexts.CreateDbContextAsync(Ct);
            await analyze.Database.ExecuteSqlRawAsync("ANALYZE", Ct);
        }

        public Task AddOneAsync(IDbContextFactory<SquirrelDbContext> contexts) => AddAsync(contexts, [links]);

        private static EntityRow Entity(string id, string type, string name) => new()
        {
            Id = id, Provider = Me.Provider, UserId = Me.UserId, Type = type, Name = name, NameKey = name.ToLowerInvariant(), CreatedAt = Start,
        };

        private async Task AddAsync(IDbContextFactory<SquirrelDbContext> contexts, int[] numbers)
        {
            await using var db = await contexts.CreateDbContextAsync(Ct);
            foreach (var i in numbers)
            {
                var id = $"item-{i:000000}";
                var at = CaptureValidator.FormatTimestamp(Start.AddMinutes(i));
                var words = string.Concat(Enumerable.Repeat("A sentence of a sample summary. ", 10));
                db.Captures.Add(new CaptureItem(id, 2, $"https://example.com/{i}", $"Sample link {i}", null, i % 4 == 0 ? "My note." : null,
                    i % 10 == 0 ? SourceTypes.Instagram : "web", CaptureStatus.Processed, at, at, "web", words, [], ["sample", "scale"], null, at)
                { Owner = Me });
                foreach (var n in new[] { 0, 1 })
                {
                    db.Learnings.Add(new LearningRow
                    {
                        Id = $"learning-{i:000000}-{n}", OwnerProvider = Me.Provider, OwnerUserId = Me.UserId, Text = $"Learning {n} of link {i}",
                        Why = "Because it helps.", TextItemId = id, CreatedAt = Start.AddMinutes(i),
                    });
                    db.LearningSources.Add(new LearningSourceRow
                    {
                        LearningId = $"learning-{i:000000}-{n}", ItemId = id, Text = $"Learning {n} of link {i}", Why = "Because it helps.",
                        Quote = "A quote.", Position = n, AddedAt = Start.AddMinutes(i),
                    });
                    db.ItemExtracts.Add(new ItemExtractRow { ItemId = id, Kind = "advice", Position = n, Text = "A piece of advice.", Version = 1 });
                }

                var connections = Enumerable.Range(0, 3).Select(n => ("item-topic", "item", "topic", $"topic-{(i + n) % Topics}"))
                    .Concat(Enumerable.Range(0, 6).Select(n => ("item-entity", "item", "entity", $"name-{(i * 6L + n) % names}")))
                    .Append((KnowledgeModel.CreatedBy, "item", "entity", $"creator-{i % creators}"))
                    .Append((KnowledgeModel.Mentions, "item", "item", $"item-{(i == 0 ? 1 : i - 1):000000}"));
                db.Links.AddRange(connections.Select(c => new LinkRow
                {
                    Provider = Me.Provider, UserId = Me.UserId, Kind = c.Item1, FromType = c.Item2, FromId = id, ToType = c.Item3, ToId = c.Item4,
                    Origin = "model", SourceItemId = id, CreatedAt = Start.AddMinutes(i),
                }));
            }

            await db.SaveChangesAsync(Ct);
        }
    }

    private sealed class LiveTexts
    {
        private const int Step = 250;
        private readonly List<WeakReference> texts = [];

        public int Made { get; private set; }

        public int MostAlive { get; private set; }

        public void Add(string text)
        {
            texts.Add(new WeakReference(text));
            if (++Made % Step == 0)
            {
                GC.Collect();
                texts.RemoveAll(t => !t.IsAlive);
                MostAlive = Math.Max(MostAlive, texts.Count);
            }
        }
    }

    private sealed class Counter : DbCommandInterceptor
    {
        private int questions;

        public int Questions => Volatile.Read(ref questions);
        public override ValueTask<InterceptionResult<DbDataReader>> ReaderExecutingAsync(DbCommand command, CommandEventData eventData,
            InterceptionResult<DbDataReader> result, CancellationToken cancellationToken = default) => Count(result);

        public override ValueTask<InterceptionResult<int>> NonQueryExecutingAsync(DbCommand command, CommandEventData eventData,
            InterceptionResult<int> result, CancellationToken cancellationToken = default) => Count(result);

        public override ValueTask<InterceptionResult<object>> ScalarExecutingAsync(DbCommand command, CommandEventData eventData,
            InterceptionResult<object> result, CancellationToken cancellationToken = default) => Count(result);

        private ValueTask<T> Count<T>(T result)
        {
            Interlocked.Increment(ref questions);
            return ValueTask.FromResult(result);
        }
    }
}
