using System.Reflection;
using System.Runtime.ExceptionServices;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Squirrel.Core;
using Squirrel.Pipeline;

namespace Squirrel.Tests;

/// <summary>
/// Random orders of the events of formal/Jobs.tla on the real queue, job processor, pipeline runner, sweep and backfill: one saved link and two
/// workers. A worker stops in the step that calls Claude, so the other events happen while it works. formal/README.md lists the events
/// of the model that are no event here.
/// </summary>
public class JobOrderTests
{
    private const string Item = "a";

    [Theory]
    [InlineData(OrderStores.InMemory)]
    [InlineData(OrderStores.Postgres)]
    public async Task The_queue_and_the_workers_keep_the_rules_of_the_model(string adapter)
    {
        var stores = new OrderStores(adapter);
        // The weight of an event: how often it stands in the list.
        List<OrderEvent<World>> events =
        [
            .. Times(6, "the user saves the link and the job is queued", w => w.SaveAsync(true)),
            .. Times(2, "the user saves the link, but the job is not queued", w => w.SaveAsync(false)),
            .. Times(1, "the user deletes the link", w => w.DeleteAsync()),
            .. Times(2, "the user asks for a reprocess", w => w.ReprocessAsync()),
            .. Times(2, "the sweep runs", w => w.SweepAsync()),
            .. Times(3, "the backfill runs", w => w.BackfillAsync()),
            .. Times(3, "the queue cannot take the next follow-up job", w => w.RefuseFollowUpAsync()),
            .. Times(5, "time passes and each lease ends", w => w.PassTimeAsync()),
        ];
        foreach (var name in new[] { "a", "b" })
        {
            events.AddRange(Times(8, $"worker {name} takes a job", w => w.Workers[name].ClaimAsync()));
            events.AddRange(Times(8, $"the call of worker {name} gets an answer", w => w.Workers[name].ResumeAsync("answer")));
            foreach (var (command, words) in new[]
            {
                ("for-good", "fails for good"), ("no-login", "cannot log in to Claude"), ("limit", "hits the usage limit"), ("fail", "fails for now"),
            })
            {
                events.AddRange(Times(1, $"the call of worker {name} {words}", w => w.Workers[name].ResumeAsync(command)));
            }

            events.AddRange(Times(1, $"worker {name} dies", w => w.Workers[name].DieAsync()));
            events.AddRange(Times(1, $"an update restarts worker {name}", w => w.Workers[name].StopAsync()));
        }

        await EventOrders.CheckAsync(async () => await World.CreateAsync(stores, adapter), events, 30, w => w.RulesAsync(), w => w.AtEndAsync());
    }

    private static IEnumerable<OrderEvent<World>> Times(int weight, string name, Func<World, Task<bool>> run) =>
        Enumerable.Repeat(new OrderEvent<World>(name, run), weight);

    private sealed class World : IAsyncDisposable
    {
        private readonly ManualTime time = new(new DateTimeOffset(2026, 12, 1, 12, 0, 0, TimeSpan.Zero));
        private readonly WorkerOptions options = new() { MaxAttempts = 3, Lease = TimeSpan.FromDays(30) };
        private readonly Dictionary<string, string> holders = [];
        private readonly List<Worker> dead = [];
        private ServiceProvider services = null!;
        private string adapter = "";
        private RuleBrokenException? broken;
        private bool saved;
        private bool deleted;
        private bool refusesFollowUp;
        private BackfillBudget budget = null!;
        private BackfillJob backfill = null!;

        public Dictionary<string, Worker> Workers { get; } = [];

        private ICaptureStore Captures => services.GetRequiredService<ICaptureStore>();

        private IProcessingQueue Queue => services.GetRequiredService<IProcessingQueue>();

        public static async Task<World> CreateAsync(OrderStores stores, string adapter)
        {
            var world = new World { adapter = adapter };
            world.services = await stores.EmptyAsync(s => s.AddSingleton<TimeProvider>(world.time));
            world.CreateBackfill();
            world.Workers["a"] = new Worker(world, "a");
            world.Workers["b"] = new Worker(world, "b");
            return world;
        }

        public async Task<bool> SaveAsync(bool queued)
        {
            if (saved)
            {
                return false;
            }

            saved = true;
            var now = CaptureValidator.FormatTimestamp(time.Now);
            await Captures.CreateIfAbsentAsync(Items.New(Item, receivedAt: now), CancellationToken.None);
            if (queued)
            {
                await Queue.EnqueueAsync(new ProcessingMessage(Item, ProcessingReason.Captured), CancellationToken.None);
            }

            return true;
        }

        private bool Exists => saved && !deleted;

        public async Task<bool> DeleteAsync()
        {
            if (!Exists)
            {
                return false;
            }

            deleted = true;
            Assert.True(await Captures.DeleteAsync(new OwnerScope(new ItemOwner("", ""), true), Item, CancellationToken.None));
            return true;
        }

        public async Task<bool> ReprocessAsync()
        {
            if (!Exists)
            {
                return false;
            }

            await Queue.EnqueueAsync(new ProcessingMessage(Item, ProcessingReason.Reprocess), CancellationToken.None);
            return true;
        }

        public async Task<bool> SweepAsync()
        {
            await new Sweeper(Captures, services.GetRequiredService<IResearchStore>(), new WatchedQueue(this, "sweep"), time, options,
                NullLogger<Sweeper>.Instance, services.GetRequiredService<IJobQueries>()).SweepAsync(CancellationToken.None);
            return true;
        }

        private void CreateBackfill()
        {
            var options = new KnowledgeOptions();
            budget = new BackfillBudget(options, time);
            var handlers = new[] { PipelineSteps.Fetch, PipelineSteps.Extract, PipelineSteps.Summarise, PipelineSteps.Learnings }
                .Select(step => Backfills.Handler(step, "1"))
                .ToList();
            var registry = new HandlerRegistry(handlers);
            var steps = services.GetRequiredService<IStepStore>();
            var runner = new PipelineRunner(registry, Captures, services.GetRequiredService<IContentStore>(), steps, time,
                NullLogger<PipelineRunner>.Instance);
            backfill = new BackfillJob(Captures, steps, services.GetRequiredService<IKnowledgeStore>(), new WatchedQueue(this, "backfill"),
                registry, runner, PromptFile.LoadAll(), new KnowledgeOwner("", ""), options, budget, new BackfillProgress())
            {
                Older = new Dictionary<string, OlderItems> { [PipelineSteps.Learnings] = OlderItems.All },
            };
        }

        public async Task<bool> BackfillAsync()
        {
            await backfill.RunAsync(CancellationToken.None);
            return true;
        }

        public Task<bool> RefuseFollowUpAsync()
        {
            if (refusesFollowUp || !Exists)
            {
                return Task.FromResult(false);
            }

            refusesFollowUp = true;
            return Task.FromResult(true);
        }

        public async Task<bool> PassTimeAsync()
        {
            time.Now += TimeSpan.FromDays(31);
            if (adapter == OrderStores.Postgres)
            {
                await using var db = await services.GetRequiredService<IDbContextFactory<Squirrel.Adapters.Postgres.SquirrelDbContext>>().CreateDbContextAsync();
                await db.Database.ExecuteSqlAsync($"UPDATE queue_jobs SET visible_at = visible_at - interval '31 days'");
            }

            return true;
        }

        public async Task RulesAsync()
        {
            if (broken is not null)
            {
                throw broken;
            }

            if (deleted)
            {
                RuleBrokenException.Unless(await Captures.GetAsync(Item, CancellationToken.None) is null, "DeletedGetsNothing");
            }
        }

        public async Task AtEndAsync()
        {
            var worked = true;
            for (var round = 0; round < 10 && worked; round++)
            {
                worked = false;
                foreach (var worker in Workers.Values)
                {
                    worked |= await worker.ResumeAsync("answer");
                }

                await PassTimeAsync();
                await SweepAsync();
                await BackfillAsync();
                for (var job = 0; job < 20 && await Workers["a"].ClaimAsync(); job++)
                {
                    await Workers["a"].ResumeAsync("answer");
                    worked = true;
                }

                await RulesAsync();
            }

            if (Exists)
            {
                var status = (await Captures.GetAsync(Item, CancellationToken.None))!.Status;
                RuleBrokenException.Unless(status is CaptureStatus.Summarised or CaptureStatus.NeedsExtractor or CaptureStatus.Failed
                    or CaptureStatus.BlockedAuth, "EveryLinkEnds", $"The link stays in {status}.");
                var steps = await services.GetRequiredService<IStepStore>().ListAsync(Item, CancellationToken.None);
                RuleBrokenException.Unless(status != CaptureStatus.Summarised
                    || steps.Any(s => s.Step == PipelineSteps.Learnings && s.Status == StepStatus.Done),
                    "EveryLinkEnds", "The link has no result of the knowledge step.");
            }
        }

        public async ValueTask DisposeAsync()
        {
            foreach (var worker in dead.Concat(Workers.Values))
            {
                await worker.StopAsync();
            }

            await services.DisposeAsync();
        }

        private void Break(string rule, string detail) => broken ??= new RuleBrokenException(rule, detail);

        public sealed class Worker
        {
            private readonly World world;
            private readonly string name;
            private readonly JobProcessor processor;
            private CancellationTokenSource cancel = new();
            private TaskCompletionSource paused = new();
            private TaskCompletionSource<string>? resume;
            private Task<bool>? run;

            public string? Job { get; set; }

            public Worker(World world, string name)
            {
                this.world = world;
                this.name = name;
                var captures = Watch(world.Captures, nameof(ICaptureStore.UpdatePipelineAsync));
                var steps = Watch(world.services.GetRequiredService<IStepStore>(), nameof(IStepStore.AddAsync));
                var content = Watch(world.services.GetRequiredService<IContentStore>(), nameof(IContentStore.SaveAsync));
                IHandler[] handlers =
                [
                    new FakeHandler(PipelineSteps.Fetch, "Fetch", _ => StepOutcome.Done([])),
                    new FakeHandler(PipelineSteps.Extract, "Extract", c =>
                    {
                        c.Text = "text";
                        return StepOutcome.Done([]);
                    }),
                    new Claude(this, PipelineSteps.Summarise),
                    new Claude(this, PipelineSteps.Learnings),
                ];
                var runner = new PipelineRunner(new HandlerRegistry(handlers), captures, content, steps, world.time, NullLogger<PipelineRunner>.Instance);
                processor = new JobProcessor(new WatchedQueue(world, name, this), captures, steps, runner, world.options, world.time,
                    NullLogger<JobProcessor>.Instance, backfill: world.budget);
            }

            private T Watch<T>(T store, string write)
                where T : class => Writes<T>.Around(store, write, () =>
                {
                    if (Job is { } job && world.holders.GetValueOrDefault(job) != name)
                    {
                        world.Break("LeaseHolderStores", $"Worker {name} stored after another worker took its job.");
                    }
                });

            public async Task<bool> ClaimAsync()
            {
                if (run is not null)
                {
                    return false;
                }

                paused = new();
                run = processor.ProcessNextAsync(cancel.Token);
                return await WaitAsync();
            }

            public async Task<bool> ResumeAsync(string command)
            {
                if (resume is not { } waiting)
                {
                    return false;
                }

                resume = null;
                paused = new();
                waiting.SetResult(command);
                await WaitAsync();
                return true;
            }

            public async Task<bool> DieAsync()
            {
                if (run is null)
                {
                    return false;
                }

                world.dead.Add(this);
                world.Workers[name] = new Worker(world, name);
                await Task.CompletedTask;
                return true;
            }

            public async Task<bool> StopAsync()
            {
                if (run is null)
                {
                    return false;
                }

                await cancel.CancelAsync();
                var ended = run;
                (run, resume, cancel) = (null, null, new CancellationTokenSource());
                try
                {
                    await ended;
                }
                catch (OperationCanceledException)
                {
                }

                Job = null;
                return true;
            }

            private async Task<bool> WaitAsync()
            {
                if (await Task.WhenAny(run!, paused.Task) == paused.Task)
                {
                    return true;
                }

                var ended = run!;
                run = null;
                var worked = await ended;
                Job = null;
                return worked;
            }

            private sealed class Claude(Worker worker, string step) : IHandler
            {
                public string Step => step;

                public string Name => step;

                public string Version => "1";

                public bool CanHandle(CaptureItem item) => true;

                public async Task<StepOutcome> RunAsync(PipelineContext context, CancellationToken cancellationToken)
                {
                    var answer = worker.resume = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
                    worker.paused.TrySetResult();
                    switch (await answer.Task.WaitAsync(cancellationToken))
                    {
                        case "for-good":
                            return StepOutcome.Stop(StepStatus.NeedsExtractor, "No.");
                        case "no-login":
                            return StepOutcome.Stop(StepStatus.BlockedAuth, "No login.");
                        case "limit":
                            return StepOutcome.Stop(StepStatus.BlockedQuota, "Limit.");
                        case "fail":
                            throw new HttpRequestException("HTTP 503");
                        default:
                            if (step == PipelineSteps.Summarise)
                            {
                                context.Summary = "summary";
                            }

                            return StepOutcome.Done([]);
                    }
                }
            }
        }

        private sealed class WatchedQueue(World world, string name, Worker? worker = null) : IProcessingQueue
        {
            public async Task EnqueueAsync(ProcessingMessage message, CancellationToken cancellationToken)
            {
                var follows = message.FromStep == PipelineSteps.Learnings;
                if ((message.Lane == QueueLanes.Knowledge) != follows)
                {
                    world.Break("OneLane", $"A job from {message.FromStep ?? "the start"} is in lane {message.Lane ?? "default"}.");
                }

                if (follows && await world.Captures.GetAsync(message.ItemId, cancellationToken) is { Summary: null })
                {
                    world.Break("FollowUpHasResult", $"The follow-up job of {name} is queued before the summary.");
                }

                if (follows && worker is not null && world.refusesFollowUp)
                {
                    world.refusesFollowUp = false;
                    throw new HttpRequestException("The queue is out of reach.");
                }

                await world.Queue.EnqueueAsync(message, cancellationToken);
            }

            public async Task<QueueJob?> ClaimAsync(TimeSpan lease, string? lane, CancellationToken cancellationToken)
            {
                var job = await world.Queue.ClaimAsync(lease, lane, cancellationToken);
                if (job is not null)
                {
                    world.holders[job.Id] = name;
                    worker!.Job = job.Id;
                }

                return job;
            }

            public Task<QueueJob?> RenewAsync(QueueJob job, TimeSpan lease, CancellationToken cancellationToken) =>
                world.Queue.RenewAsync(job, lease, cancellationToken);

            public Task<bool> CompleteAsync(QueueJob job, CancellationToken cancellationToken) => world.Queue.CompleteAsync(job, cancellationToken);

            public Task<bool> AbandonAsync(QueueJob job, TimeSpan delay, CancellationToken cancellationToken) =>
                world.Queue.AbandonAsync(job, delay, cancellationToken);

            public Task<bool> ReleaseAsync(QueueJob job, TimeSpan delay, CancellationToken cancellationToken) =>
                world.Queue.ReleaseAsync(job, delay, cancellationToken);

            public Task<bool> PoisonAsync(QueueJob job, CancellationToken cancellationToken) => world.Queue.PoisonAsync(job, cancellationToken);

            public Task<bool> IsEmptyAsync(IReadOnlyList<string?> lanes, CancellationToken cancellationToken) =>
                world.Queue.IsEmptyAsync(lanes, cancellationToken);
        }
    }

    /// <summary>A store that calls <c>before</c> at each call of one of its methods.</summary>
    public class Writes<T> : DispatchProxy
        where T : class
    {
        private T store = null!;
        private string write = "";
        private Action before = null!;

        public static T Around(T store, string write, Action before)
        {
            var proxy = Create<T, Writes<T>>();
            var writes = (Writes<T>)(object)proxy;
            (writes.store, writes.write, writes.before) = (store, write, before);
            return proxy;
        }

        protected override object? Invoke(MethodInfo? method, object?[]? args)
        {
            if (method!.Name == write)
            {
                before();
            }

            try
            {
                return method.Invoke(store, args);
            }
            catch (TargetInvocationException e)
            {
                ExceptionDispatchInfo.Throw(e.InnerException!);
                throw;
            }
        }
    }
}
