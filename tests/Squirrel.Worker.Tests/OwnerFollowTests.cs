using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Time.Testing;
using Squirrel.Adapters;
using Squirrel.Core;
using Squirrel.Pipeline;
using Squirrel.Worker;

namespace Squirrel.Tests;

/// <summary>The instance owner of the worker follows the login of the setting (capture contract v29, "The instance owner").</summary>
public class OwnerFollowTests
{
    private static readonly CancellationToken Ct = CancellationToken.None;
    private static readonly ItemOwner Old = new("github", "2");
    private static readonly ItemOwner Kept = new("github", "1");

    private readonly FakeTimeProvider time = new(DateTimeOffset.UtcNow);

    private IHost Build()
    {
        var builder = Host.CreateApplicationBuilder();
        builder.Configuration.AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["Store:Provider"] = "InMemory",
            ["Queue:Provider"] = "InMemory",
            ["Auth:Owner"] = "github:2",
            ["Knowledge:Owner"] = "github:2",
        });
        builder.Services.AddSquirrelStorage(builder.Configuration);
        builder.Services.AddSquirrelWorker(builder.Configuration, builder.Environment);
        builder.Services.Replace(ServiceDescriptor.Singleton<TimeProvider>(time));
        builder.Services.Replace(ServiceDescriptor.Singleton<IClaudeCli>(new FakeClaudeCli(() => new ClaudeCliResult(0,
            """{"type":"result","is_error":false,"result":"","structured_output":{"topics":[{"name":"rust","fromNote":false}],"entities":[],"claims":[],"questions":[]}}""", ""))));
        return builder.Build();
    }

    [Fact]
    public async Task After_a_merge_the_worker_uses_the_user_that_is_left_without_a_restart()
    {
        using var host = Build();
        var users = host.Services.GetRequiredService<IUserStore>();
        foreach (var user in new[] { Kept, Old })
        {
            await users.AddAsync(new AppUser(user.Provider, user.UserId, null, null, UserRole.User, UserStatus.Active, time.GetUtcNow()), Ct);
        }

        var follow = host.Services.GetServices<IHostedService>().OfType<OwnerFollow>().Single();
        var distil = host.Services.GetServices<IHandler>().OfType<KnowledgeDistil>().Single();
        var owners = host.Services.GetRequiredService<OwnerPolicy>();
        await follow.StartAsync(Ct);
        Assert.Equal(Old, owners.InstanceOwner);

        await host.Services.GetRequiredService<IUserDataStore>().MergeAsync(Old, Kept, Ct);
        using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        while (owners.InstanceOwner != Kept)
        {
            time.Advance(OwnerPolicy.FollowInterval);
            await Task.Delay(10, limit.Token);
        }

        var item = Items.New("a") with { Summary = "A summary." };
        await host.Services.GetRequiredService<ICaptureStore>().CreateIfAbsentAsync(item, Ct);
        await distil.RunAsync(new PipelineContext(item) { Text = "Page." }, Ct);
        await follow.StopAsync(Ct);

        var knowledge = host.Services.GetRequiredService<IKnowledgeStore>();
        Assert.Single(await knowledge.ListTopicsAsync(new KnowledgeOwner(Kept.Provider, Kept.UserId), null, Ct));
        Assert.Empty(await knowledge.ListTopicsAsync(new KnowledgeOwner(Old.Provider, Old.UserId), null, Ct));
    }

    [Fact]
    public async Task A_step_reads_the_owner_again_under_the_hold_before_the_next_interval()
    {
        using var host = Build();
        var users = host.Services.GetRequiredService<IUserStore>();
        foreach (var user in new[] { Kept, Old })
        {
            await users.AddAsync(new AppUser(user.Provider, user.UserId, null, null, UserRole.User, UserStatus.Active, time.GetUtcNow()), Ct);
        }

        var distil = host.Services.GetServices<IHandler>().OfType<KnowledgeDistil>().Single();
        var item = Items.New("a") with { Summary = "A summary." };
        await host.Services.GetRequiredService<ICaptureStore>().CreateIfAbsentAsync(item, Ct);
        await host.Services.GetRequiredService<IUserDataStore>().MergeAsync(Old, Kept, Ct);

        await distil.RunAsync(new PipelineContext(item) { Text = "Page." }, Ct);

        var knowledge = host.Services.GetRequiredService<IKnowledgeStore>();
        Assert.Single(await knowledge.ListTopicsAsync(new KnowledgeOwner(Kept.Provider, Kept.UserId), null, Ct));
        Assert.Empty(await knowledge.ListTopicsAsync(new KnowledgeOwner(Old.Provider, Old.UserId), null, Ct));
    }

    [Fact]
    public async Task The_read_under_a_hold_is_only_for_an_item_without_an_owner_and_it_ends()
    {
        var logins = new OneLogin { Hangs = true };
        var fallback = new FallbackOwner(OwnerPolicy.FromConfiguration("github:2", null), logins, time);

        // A merge holds the lock of the users while it waits for this item: a read would not end.
        Assert.Equal(new KnowledgeOwner("github", "9"), await fallback.HeldAsync(new ItemOwner("github", "9"), Ct));

        var held = fallback.HeldAsync(null, Ct);
        time.Advance(OwnerPolicy.FollowInterval);

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => held.WaitAsync(TimeSpan.FromSeconds(10)));
    }

    [Fact]
    public void The_worker_reads_the_owner_before_anything_uses_it()
    {
        using var host = Build();

        var hosted = host.Services.GetServices<IHostedService>().Select(s => s.GetType()).ToList();

        var follow = hosted.IndexOf(typeof(OwnerFollow));
        Assert.InRange(follow, 0, hosted.IndexOf(typeof(LearningsBackfillStarter)) - 1);
        Assert.InRange(follow, 0, hosted.IndexOf(typeof(OwnerBackfillStarter)) - 1);
        Assert.InRange(follow, 0, hosted.IndexOf(typeof(PipelineWorker)) - 1);
    }

    [Fact]
    public async Task A_failed_read_keeps_the_owner_and_says_so_once()
    {
        var owners = OwnerPolicy.FromConfiguration("github:2", null);
        var logins = new OneLogin();
        var log = new Recorded();
        using var follow = new OwnerFollow(owners, logins, time, log);
        logins.User = Kept;
        await follow.StartAsync(Ct);
        Assert.Equal(Kept, owners.InstanceOwner);

        logins.User = null;
        using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        while (logins.Failed < 2)
        {
            time.Advance(OwnerPolicy.FollowInterval);
            await Task.Delay(10, limit.Token);
        }

        await follow.StopAsync(Ct);
        Assert.Equal(Kept, owners.InstanceOwner);
        Assert.Single(log.Messages);
    }

    /// <summary>A store whose one login points to <see cref="User"/>; without it every read fails.</summary>
    private sealed class OneLogin : IUserLogins
    {
        public ItemOwner? User { get; set; }

        public int Failed { get; private set; }

        public bool Hangs { get; init; }

        public Task<UserLogin?> StoredAsync(string provider, string loginId, CancellationToken ct)
        {
            if (Hangs)
            {
                return NeverAsync(ct);
            }

            if (User is { } user)
            {
                return Task.FromResult<UserLogin?>(new UserLogin(provider, loginId, user, null, DateTimeOffset.UnixEpoch, false));
            }

            Failed++;
            throw new InvalidOperationException("login store down");
        }

        private static async Task<UserLogin?> NeverAsync(CancellationToken ct)
        {
            await Task.Delay(Timeout.Infinite, ct);
            return null;
        }

        public Task<UserLogin?> FindAsync(string provider, string loginId, IReadOnlySet<string> on, CancellationToken ct) => throw new NotSupportedException();
        public Task<IReadOnlyList<UserLogin>> AllAsync(IReadOnlySet<string> on, CancellationToken ct) => throw new NotSupportedException();
        public Task SetNameAsync(string provider, string loginId, string name, CancellationToken ct) => throw new NotSupportedException();
        public Task<IReadOnlyList<UserLogin>> ListAsync(ItemOwner user, IReadOnlySet<string> on, CancellationToken ct) => throw new NotSupportedException();
        public Task<LoginChange> AddAsync(UserLogin login, CancellationToken ct) => throw new NotSupportedException();
        public Task<LoginChange> RemoveAsync(ItemOwner user, string provider, IReadOnlySet<string> on, CancellationToken ct) => throw new NotSupportedException();
    }

    private sealed class Recorded : ILogger<OwnerFollow>
    {
        public List<string> Messages { get; } = [];

        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter) =>
            Messages.Add(formatter(state, exception));
    }
}
