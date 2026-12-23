using Squirrel.Core;

namespace Squirrel.Api.Web;

/// <summary>
/// Who may use the self-hosted host: the active users of the user table (D113, capture contract v14, "Who has access").
/// They are kept in memory and read again every <see cref="Interval"/> (<see cref="UserAccessRefresh"/>). Code that changes a user
/// calls <see cref="ReloadAsync"/>, so the change counts at once. The first good read fills an empty table from Auth:AllowedUsers (D115).
/// </summary>
public sealed class UserAccess(IUserStore store, AllowList setting, OwnerPolicy owner, TimeProvider time, ILogger<UserAccess> logger) : IAccessPolicy
{
    /// <summary>The time between two reads, and the longest time that one read may take.</summary>
    public static readonly TimeSpan Interval = TimeSpan.FromSeconds(5);

    private static readonly Dictionary<(string Provider, string UserId), bool> Nobody = [];

    private readonly SemaphoreSlim gate = new(1, 1);

    /// <summary>The active users; the value says whether the user is an admin. Replaced as a whole, never changed.</summary>
    private volatile Dictionary<(string Provider, string UserId), bool> active = Nobody;

    private bool filled;
    private bool failing;

    public Access Check(CallerIdentity? caller) =>
        caller is null ? Access.Unauthenticated
        : active.ContainsKey((caller.Provider, caller.UserId)) ? Access.Allowed
        : Access.Forbidden;

    public bool IsAdmin(CallerIdentity? caller) => caller is not null && active.GetValueOrDefault((caller.Provider, caller.UserId));

    /// <summary>Reads the users. A failed read: nobody may enter until a read succeeds. Throws only when <paramref name="ct"/> is cancelled.</summary>
    public async Task ReloadAsync(CancellationToken ct)
    {
        // One read at a time: an older read must not replace the result of a newer one, or a blocked user gets back in.
        await gate.WaitAsync(ct);
        try
        {
            using var timeout = new CancellationTokenSource(Interval, time);
            using var linked = CancellationTokenSource.CreateLinkedTokenSource(ct, timeout.Token);
            var users = await ReadAsync(linked.Token);
            active = users.Where(u => u.Status == UserStatus.Active).ToDictionary(u => (u.Provider, u.UserId), u => u.IsAdmin);
            failing = false;
        }
        catch (Exception e) when (!ct.IsCancellationRequested)
        {
            active = Nobody;
            if (!failing)
            {
                logger.LogError(e, "Reading the users failed, so every request is denied until a read succeeds.");
            }

            failing = true;
        }
        finally
        {
            gate.Release();
        }
    }

    private async Task<IReadOnlyList<AppUser>> ReadAsync(CancellationToken ct)
    {
        var users = await store.ListAsync(ct);
        if (filled)
        {
            return users;
        }

        if (users.Count > 0)
        {
            if (!setting.IsEmpty)
            {
                logger.LogInformation("The user table holds users, so Auth:AllowedUsers has no effect.");
            }
        }
        else if (setting.IsEmpty)
        {
            logger.LogWarning("Auth:AllowedUsers is empty and there is no user, so every request is denied.");
        }
        else
        {
            var stored = await store.SeedAsync(FirstUsers(), ct);
            logger.LogInformation("Copied {Count} users from Auth:AllowedUsers to the user table.", stored);
            users = await store.ListAsync(ct);
        }

        filled = true;
        return users;
    }

    /// <summary>Every allow-listed user, active. The admin is the instance owner when listed, else the first entry (D115).</summary>
    private List<AppUser> FirstUsers()
    {
        var admin = owner.InstanceOwner is { } instanceOwner && setting.Entries.Contains(instanceOwner) ? instanceOwner : setting.Entries[0];
        var now = time.GetUtcNow();
        return [.. setting.Entries.Select(e => new AppUser(e.Provider, e.UserId, null, null, e == admin ? UserRole.Admin : UserRole.User, UserStatus.Active, now))];
    }
}

/// <summary>Reads the users before the host takes requests, then every <see cref="UserAccess.Interval"/>.</summary>
public sealed class UserAccessRefresh(UserAccess access, TimeProvider time) : BackgroundService
{
    public override async Task StartAsync(CancellationToken cancellationToken)
    {
        await access.ReloadAsync(cancellationToken);
        await base.StartAsync(cancellationToken);
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        using var timer = new PeriodicTimer(UserAccess.Interval, time);
        while (await timer.WaitForNextTickAsync(stoppingToken))
        {
            await access.ReloadAsync(stoppingToken);
        }
    }
}
