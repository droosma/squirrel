using Squirrel.Core;

namespace Squirrel.Api.Web;

/// <summary>
/// Who may use the self-hosted host: the active users of the user table (D113, capture contract v14, "Who has access"), with a session
/// whose login is not removed (capture contract v29, "Sign-in"). Users, logins and the user of the instance owner setting are kept in memory and read again every <see cref="Interval"/> (<see cref="UserAccessRefresh"/>). Code that changes a user
/// calls <see cref="ReloadAsync"/>, so the change counts at once. The first good read fills an empty table from Auth:AllowedUsers (D115).
/// </summary>
public sealed class UserAccess(IUserStore store, IUserLogins logins, ProvidersOn providersOn, AllowList setting, OwnerPolicy owner, TimeProvider time, ILogger<UserAccess> logger) : IAccessPolicy
{
    /// <summary>The time between two reads, and the longest time that one read may take.</summary>
    public static readonly TimeSpan Interval = OwnerPolicy.FollowInterval;

    private sealed record Snapshot(bool Ok, Dictionary<ItemOwner, AppUser> Users, Dictionary<ItemOwner, UserLogin> Logins);

    private static readonly Snapshot Nobody = new(false, [], []);

    private readonly SemaphoreSlim gate = new(1, 1);

    /// <summary>The last read. Replaced as a whole, never changed.</summary>
    private volatile Snapshot read = Nobody;

    private bool filled;
    private bool failing;

    public Access Check(CallerIdentity? caller)
    {
        if (caller is null)
        {
            return Access.Unauthenticated;
        }

        var now = read;
        return Active(now, caller) is not null ? Access.Allowed : Access.Forbidden;
    }

    public bool IsAdmin(CallerIdentity? caller) => caller is not null && Active(read, caller) is { IsAdmin: true };

    /// <summary>True for a session whose login is removed, also when it was added again after the sign-in.</summary>
    public bool IsRemoved(CallerIdentity caller) => caller is SessionCaller session && IsRemoved(read, session);

    /// <summary>The stored display name of the user, or null.</summary>
    public string? StoredLogin(CallerIdentity caller) =>
        read.Users.GetValueOrDefault(new ItemOwner(caller.Provider, caller.UserId))?.Login is { Length: > 0 } login ? login : null;

    /// <summary>
    /// The user of the session: the one that its login points to now. A session without access, and an account that is no login, is
    /// its own account. Null when the last read failed.
    /// </summary>
    public ItemOwner? UserOf(SessionCaller session) => read is { Ok: true } now ? UserOf(now, session) : null;

    private static AppUser? Active(Snapshot now, CallerIdentity caller)
    {
        var key = new ItemOwner(caller.Provider, caller.UserId);
        // A live socket keeps its caller, so the login is judged at each call, not only when the session is read.
        if (caller is SessionCaller session && (IsRemoved(now, session) || UserOf(now, session) != key))
        {
            return null;
        }

        return now.Users.GetValueOrDefault(key) is { Status: UserStatus.Active } user ? user : null;
    }

    private static bool IsRemoved(Snapshot now, SessionCaller session) =>
        now.Logins.GetValueOrDefault(session.Login) is { } login
        && (login.Removed || (login.SessionsEndedAt is { } ended && (session.SignedInAt ?? DateTimeOffset.MinValue) < ended));

    private static ItemOwner UserOf(Snapshot now, SessionCaller session) =>
        !IsRemoved(now, session) && now.Logins.GetValueOrDefault(session.Login) is { } login ? login.User : session.Login;

    /// <summary>Reads the users and their logins. A failed read: nobody may enter until a read succeeds. Throws only when <paramref name="ct"/> is cancelled.</summary>
    public async Task ReloadAsync(CancellationToken ct)
    {
        // One read at a time: an older read must not replace the result of a newer one, or a blocked user gets back in.
        await gate.WaitAsync(ct);
        try
        {
            using var timeout = new CancellationTokenSource(Interval, time);
            using var linked = CancellationTokenSource.CreateLinkedTokenSource(ct, timeout.Token);
            var users = await ReadAsync(linked.Token);
            var all = await logins.AllAsync(await providersOn(), linked.Token);
            await owner.FollowAsync(logins, linked.Token);
            read = new Snapshot(true, users.ToDictionary(u => new ItemOwner(u.Provider, u.UserId)),
                all.ToDictionary(l => new ItemOwner(l.Provider, l.LoginId)));
            failing = false;
        }
        catch (Exception e) when (!ct.IsCancellationRequested)
        {
            read = Nobody;
            if (!failing)
            {
                logger.LogError(e, "Reading the users failed (the users or their logins), so every request is denied until a read succeeds.");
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
