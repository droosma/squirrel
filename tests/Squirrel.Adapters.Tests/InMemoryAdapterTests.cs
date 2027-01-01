using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Squirrel.Adapters;
using Squirrel.Core;

namespace Squirrel.Tests;

public class InMemoryCaptureStoreTests : CaptureStoreContract
{
    protected override Task<ICaptureStore> EmptyStoreAsync() => Task.FromResult<ICaptureStore>(new InMemoryCaptureStore());

    // The in-memory store holds no data from an earlier release, so the v1 shape is the v1 item with the v2 defaults.
    protected override Task StoreV1ItemAsync(ICaptureStore store, string id, string capturedAt) =>
        store.CreateIfAbsentAsync(
            new CaptureItem(id, 1, "https://example.com/" + id, null, null, null, "web", "captured", capturedAt, "2026-11-28T00:00:00.000Z", "pwa/1", null, [],
                [], null, "2026-11-28T00:00:00.000Z"),
            CancellationToken.None);
}

public class InMemoryContentStoreTests : ContentStoreContract
{
    protected override Task<(ICaptureStore Items, IContentStore Contents)> EmptyStoresAsync()
    {
        var store = new InMemoryCaptureStore();
        return Task.FromResult<(ICaptureStore, IContentStore)>((store, store));
    }
}

public class InMemoryStepStoreTests : StepStoreContract
{
    protected override Task<(ICaptureStore Items, IStepStore Steps)> EmptyStoresAsync()
    {
        var store = new InMemoryCaptureStore();
        return Task.FromResult<(ICaptureStore, IStepStore)>((store, store));
    }
}

public class InMemoryKnowledgeStoreTests : KnowledgeStoreContract
{
    protected override Task<(ICaptureStore Items, IKnowledgeStore Knowledge)> EmptyStoresAsync()
    {
        var items = new InMemoryCaptureStore();
        return Task.FromResult<(ICaptureStore, IKnowledgeStore)>((items, new InMemoryKnowledgeStore(items)));
    }
}

public class InMemoryOverviewStoreTests : OverviewStoreContract
{
    protected override Task<OverviewStores> EmptyStoresAsync()
    {
        var items = new InMemoryCaptureStore();
        var knowledge = new InMemoryKnowledgeStore(items);
        return Task.FromResult(new OverviewStores(items, knowledge, new InMemoryOverviewStore(items, knowledge)));
    }
}

public class InMemoryRecallStoreTests : RecallStoreContract
{
    protected override Task<RecallStores> EmptyStoresAsync()
    {
        var items = new InMemoryCaptureStore();
        var knowledge = new InMemoryKnowledgeStore(items);
        return Task.FromResult(new RecallStores(items, items, knowledge, new InMemoryRecallStore(items, knowledge)));
    }
}

public class InMemoryLearningStoreTests : LearningStoreContract
{
    protected override Task<LearningStores> EmptyStoresAsync(TimeProvider time)
    {
        var items = new InMemoryCaptureStore();
        var knowledge = new InMemoryKnowledgeStore(items);
        return Task.FromResult(new LearningStores(items, knowledge, new InMemoryLearningStore(items, knowledge, time)));
    }
}

public class InMemoryReadingQueueStoreTests : ReadingQueueStoreContract
{
    protected override Task<QueueStores> EmptyStoresAsync(TimeProvider time)
    {
        var items = new InMemoryCaptureStore();
        var knowledge = new InMemoryKnowledgeStore(items);
        return Task.FromResult(new QueueStores(items, knowledge, new InMemoryReadingQueueStore(items, knowledge, time)));
    }
}

public class InMemoryAskStoreTests : AskStoreContract
{
    protected override Task<IAskStore> EmptyStoreAsync(TimeProvider time) => Task.FromResult<IAskStore>(new InMemoryAskStore(time));
}

public class InMemoryResearchStoreTests : ResearchStoreContract
{
    protected override Task<(IKnowledgeStore Knowledge, IResearchStore Research)> EmptyStoresAsync(TimeProvider time) =>
        Task.FromResult<(IKnowledgeStore, IResearchStore)>((new InMemoryKnowledgeStore(new InMemoryCaptureStore()), new InMemoryResearchStore(time)));
}

public class InMemoryHeartbeatStoreTests : HeartbeatStoreContract
{
    protected override Task<IHeartbeatStore> EmptyStoreAsync() => Task.FromResult<IHeartbeatStore>(new InMemoryHeartbeatStore());
}

public class InMemoryJobQueriesTests : JobQueriesContract
{
    protected override Task<(IProcessingQueue Queue, IJobQueries Jobs)> EmptyAsync()
    {
        var queue = new InMemoryProcessingQueue(new FakeClock());
        return Task.FromResult<(IProcessingQueue, IJobQueries)>((queue, queue));
    }
}

public class InMemoryProcessingQueueTests : ProcessingQueueContract
{
    private readonly FakeClock clock = new();
    private InMemoryProcessingQueue queue;

    public InMemoryProcessingQueueTests() => queue = new InMemoryProcessingQueue(clock);

    protected override Task<IProcessingQueue> EmptyQueueAsync() => Task.FromResult<IProcessingQueue>(queue = new InMemoryProcessingQueue(clock));

    protected override Task PassTimeAsync(TimeSpan span)
    {
        clock.Now += span;
        return Task.CompletedTask;
    }

    protected override Task<IReadOnlyList<ProcessingMessage>> PoisonMessagesAsync() => Task.FromResult(queue.PoisonMessages);

    [Fact]
    public async Task Messages_lists_open_jobs_in_order()
    {
        await queue.EnqueueAsync(new ProcessingMessage("a", ProcessingReason.Captured), CancellationToken.None);
        await queue.EnqueueAsync(new ProcessingMessage("b", ProcessingReason.Sweep), CancellationToken.None);
        await queue.EnqueueAsync(new ProcessingMessage("c", ProcessingReason.Reprocess), CancellationToken.None);
        await queue.CompleteAsync((await queue.ClaimAsync(TimeSpan.FromMinutes(1), null, CancellationToken.None))!, CancellationToken.None);
        await queue.PoisonAsync((await queue.ClaimAsync(TimeSpan.FromMinutes(1), null, CancellationToken.None))!, CancellationToken.None);

        Assert.Equal([new ProcessingMessage("c", "reprocess")], queue.Messages);
    }
}

/// <summary>A clock that moves only when a test moves it, so lease and delay expiry do not depend on real time.</summary>
internal sealed class FakeClock : TimeProvider
{
    public DateTimeOffset Now { get; set; } = new(2026, 12, 2, 12, 0, 0, TimeSpan.Zero);

    public override DateTimeOffset GetUtcNow() => Now;
}

public class InMemoryAccessTokenStoreTests : AccessTokenStoreContract
{
    protected override Task<IAccessTokenStore> EmptyStoreAsync() => Task.FromResult<IAccessTokenStore>(new InMemoryAccessTokenStore());
}

public class InMemoryUserStoreTests : UserStoreContract
{
    protected override Task<IUserStore> EmptyStoreAsync() => Task.FromResult<IUserStore>(new InMemoryUserStore());
}

public class InMemoryUserLoginsTests : UserLoginsContract
{
    protected override Task<(IUserStore Users, IUserLogins Logins)> EmptyStoresAsync(TimeProvider time)
    {
        var store = new InMemoryUserStore(time);
        return Task.FromResult<(IUserStore, IUserLogins)>((store, store));
    }
}

public sealed class InMemoryUserDataStoreTests : UserDataStoreContract, IDisposable
{
    private readonly TempFolder keyFolder = new("key");
    private string keyFile => keyFolder.At("settings.key");

    public void Dispose() => keyFolder.Dispose();

    protected override void ChangeSettingsKey(byte[] key) => File.WriteAllBytes(keyFile, key);

    protected override Task<UserDataStores> EmptyStoresAsync()
    {
        File.WriteAllBytes(keyFile, new byte[32]);
        var config = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?> { ["Store:Provider"] = "InMemory", ["Queue:Provider"] = "InMemory", ["Settings:KeyFile"] = keyFile }).Build();
        var services = new ServiceCollection();
        services.AddSquirrelStorage(config);
        var provider = services.BuildServiceProvider();
        return Task.FromResult(new UserDataStores(provider.GetRequiredService<IUserDataStore>(), provider.GetRequiredService<ICaptureStore>(),
            provider.GetRequiredService<IContentStore>(), provider.GetRequiredService<IStepStore>(), provider.GetRequiredService<IKnowledgeStore>(),
            provider.GetRequiredService<IReadingQueueStore>(), provider.GetRequiredService<IAskStore>(), provider.GetRequiredService<IResearchStore>(),
            provider.GetRequiredService<IAccessTokenStore>(), provider.GetRequiredService<IVaultStore>(), provider.GetRequiredService<IProcessingQueue>())
        {
            Learnings = provider.GetRequiredService<ILearningStore>(), Extracts = provider.GetRequiredService<IExtractStore>(),
            Users = provider.GetRequiredService<IUserStore>(), Logins = provider.GetRequiredService<IUserLogins>(),
        });
    }
}

public class InMemorySettingsStoreTests : SettingsStoreContract
{
    protected override Task<ISettingsStore> EmptyStoreAsync() => Task.FromResult<ISettingsStore>(new InMemorySettingsStore());
}

public class InMemorySetupStoreTests : SetupStoreContract
{
    protected override IUserLogins LoginsOf(IUserStore users, TimeProvider time) => (IUserLogins)users;

    protected override Task<(ISetupStore Setup, IUserStore Users, ISettingsStore Settings)> EmptyStoresAsync(TimeProvider time)
    {
        var users = new InMemoryUserStore();
        var settings = new InMemorySettingsStore();
        return Task.FromResult<(ISetupStore, IUserStore, ISettingsStore)>((new InMemorySetupStore(time, users, settings), users, settings));
    }
}

public class InMemoryExtractStoreTests : ExtractStoreContract
{
    protected override Task<ExtractStores> EmptyStoresAsync()
    {
        var items = new InMemoryCaptureStore();
        return Task.FromResult(new ExtractStores(items, new InMemoryExtractStore(items)));
    }
}

public class InMemoryVaultStoreTests : VaultStoreContract
{
    protected override Task<IVaultStore> EmptyStoreAsync(Func<CancellationToken, Task<SettingsCipher?>> cipher) =>
        Task.FromResult<IVaultStore>(new InMemoryVaultStore(cipher));
}
