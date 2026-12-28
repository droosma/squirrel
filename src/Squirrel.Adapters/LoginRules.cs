using Squirrel.Core;

namespace Squirrel.Adapters;

/// <summary>A row of the table <c>user_logins</c>: the account (<see cref="Provider"/>, <see cref="LoginId"/>) points to a user.</summary>
public sealed record UserLoginRow(string Provider, string LoginId, string UserProvider, string UserId, string? Name,
    DateTimeOffset AddedAt, DateTimeOffset? RemovedAt, DateTimeOffset? SessionsEndedAt)
{
    public ItemOwner Key => new(Provider, LoginId);

    public ItemOwner User => new(UserProvider, UserId);
}

/// <summary>
/// The rules of the logins (capture contract "Sign-in"), for both adapters. An adapter gives the users and the stored rows,
/// runs one operation while no other change runs, and stores the rows of <see cref="Changed"/>.
/// </summary>
internal sealed class LoginRules
{
    private readonly IReadOnlyDictionary<ItemOwner, AppUser> users;
    private readonly IDictionary<ItemOwner, UserLoginRow> rows;

    public LoginRules(IReadOnlyDictionary<ItemOwner, AppUser> users, IDictionary<ItemOwner, UserLoginRow> rows)
    {
        this.users = users;
        this.rows = rows;
        // A release before this table deletes a user and keeps its logins (rule 1): they are deleted when they are read.
        foreach (var orphan in rows.Values.Where(r => !users.ContainsKey(r.User)).ToList())
        {
            rows.Remove(orphan.Key);
            Changed.Add(orphan.Key);
        }
    }

    /// <summary>The keys of the rows that an operation wrote or removed.</summary>
    public HashSet<ItemOwner> Changed { get; } = [];

    public UserLogin? Find(string provider, string loginId, IReadOnlySet<string>? on)
    {
        var key = new ItemOwner(provider, loginId);
        var row = rows.TryGetValue(key, out var stored) ? stored : null;
        if (row is not null && !Ignored(row, on))
        {
            return Login(row);
        }

        return users.TryGetValue(key, out var user) ? Own(user, row) : null;
    }

    public UserLogin? Stored(string provider, string loginId) =>
        rows.TryGetValue(new ItemOwner(provider, loginId), out var row) ? Login(row) : null;

    public IReadOnlyList<UserLogin> All(IReadOnlySet<string> on) =>
        rows.Keys.Union(users.Keys).Select(k => Find(k.Provider, k.UserId, on)).OfType<UserLogin>().ToList();

    public bool SetName(string provider, string loginId, string name)
    {
        if (rows.TryGetValue(new ItemOwner(provider, loginId), out var row) && row.Name != name)
        {
            Write(row with { Name = name });
        }

        return true;
    }

    /// <summary>The sign-in of the setup claim with a removed login: it is a login again, and it takes the place of another one of its provider.</summary>
    public UserLogin? Restore(string provider, string loginId, IReadOnlySet<string> on, DateTimeOffset now)
    {
        if (Find(provider, loginId, on) is not { Removed: true } login)
        {
            return Find(provider, loginId, on);
        }

        foreach (var other in List(login.User, null).Where(l => l.Provider == provider && l.LoginId != loginId && !l.Removed))
        {
            Write(new UserLoginRow(other.Provider, other.LoginId, login.User.Provider, login.User.UserId, other.Name, other.AddedAt, now, now));
        }

        Write(rows[new ItemOwner(provider, loginId)] with { RemovedAt = null });
        return Find(provider, loginId, on);
    }

    public IReadOnlyList<UserLogin> List(ItemOwner user, IReadOnlySet<string>? on)
    {
        var logins = rows.Values.Where(r => r.User == user && !Ignored(r, on)).Select(Login).ToList();
        var row = rows.TryGetValue(user, out var stored) ? stored : null;
        if (users.TryGetValue(user, out var own) && (row is null || (row.User != user && Ignored(row, on))))
        {
            logins.Add(Own(own, row));
        }

        return logins.OrderBy(l => l.AddedAt).ThenBy(l => l.Provider, StringComparer.Ordinal).ToList();
    }

    public LoginChange Add(UserLogin login)
    {
        var key = new ItemOwner(login.Provider, login.LoginId);
        var user = login.User;
        if (!users.TryGetValue(user, out var target))
        {
            return LoginChange.NotFound;
        }

        if (Find(login.Provider, login.LoginId, null) is { } found)
        {
            // A stored row that points elsewhere, passed over because the account has its own user, is still to be taken over.
            if (found.User == user && !found.Removed && (!rows.TryGetValue(key, out var stored) || stored.User == user))
            {
                return LoginChange.Done;
            }

            // A removed login of another user moves, but not its first one.
            if (found.User != user && (!found.Removed || found.User == key))
            {
                return LoginChange.OfOtherUser;
            }
        }

        if (List(user, null).Any(l => l.Provider == login.Provider && l.LoginId != login.LoginId && !l.Removed))
        {
            return LoginChange.HasProvider;
        }

        // What is left of this provider is a login that signs in as its own user. It gives its place to the new one.
        foreach (var other in rows.Values.Where(r => r.User == user && r.Provider == login.Provider && r.RemovedAt is null).ToList())
        {
            Write(other with { RemovedAt = login.AddedAt });
        }

        Write(new UserLoginRow(login.Provider, login.LoginId, user.Provider, user.UserId, login.Name,
            key == user ? target.CreatedAt : login.AddedAt, null, rows.TryGetValue(key, out var row) ? row.SessionsEndedAt : null));
        return LoginChange.Done;
    }

    public LoginChange Remove(ItemOwner user, string provider, IReadOnlySet<string> on, DateTimeOffset now)
    {
        if (!users.ContainsKey(user))
        {
            return LoginChange.NotFound;
        }

        var logins = List(user, on).Where(l => !l.Removed).ToList();
        if (logins.SingleOrDefault(l => l.Provider == provider) is not { } login)
        {
            return LoginChange.NotFound;
        }

        var key = new ItemOwner(login.Provider, login.LoginId);
        if (rows.TryGetValue(key, out var row) && row.User != user)
        {
            return LoginChange.OfOtherUser;
        }

        if (!logins.Any(l => l.Provider != provider && on.Contains(l.Provider)))
        {
            return LoginChange.LastLogin;
        }

        Write(new UserLoginRow(key.Provider, key.UserId, user.Provider, user.UserId, login.Name, login.AddedAt, now, now));
        return LoginChange.Done;
    }

    /// <summary>
    /// Makes every login of <paramref name="from"/> one of <paramref name="into"/>, its key too, wherever that one points. Of a provider
    /// that <paramref name="into"/> has, the login that moves is removed.
    /// </summary>
    public bool Merge(ItemOwner from, ItemOwner into, DateTimeOffset now)
    {
        foreach (var user in new[] { from, into })
        {
            if (!rows.ContainsKey(user) && users.TryGetValue(user, out var own))
            {
                Write(new UserLoginRow(user.Provider, user.UserId, user.Provider, user.UserId, own.Login, own.CreatedAt, null, null));
            }
        }

        var moving = rows.Values.Where(r => r.User == from || r.Key == from)
            .OrderBy(r => r.Key != from).ThenBy(r => r.AddedAt).ThenBy(r => r.Provider, StringComparer.Ordinal).ToList();
        var taken = rows.Values.Where(r => r.User == into && r.Key != from && r.RemovedAt is null).Select(r => r.Provider).ToHashSet(StringComparer.Ordinal);
        foreach (var row in moving)
        {
            var moved = row with { UserProvider = into.Provider, UserId = into.UserId, RemovedAt = row.Key == from ? null : row.RemovedAt };
            if (moved.RemovedAt is null && !taken.Add(moved.Provider))
            {
                moved = moved with { RemovedAt = now, SessionsEndedAt = now };
            }

            Write(moved);
        }

        return true;
    }

    private static UserLogin Login(UserLoginRow row) =>
        new(row.Provider, row.LoginId, row.User, row.Name, row.AddedAt, row.RemovedAt is not null, row.SessionsEndedAt);

    /// <summary>The key of a user as its login, when no stored login says so.</summary>
    private static UserLogin Own(AppUser user, UserLoginRow? row) =>
        new(user.Provider, user.UserId, new ItemOwner(user.Provider, user.UserId), user.Login, user.CreatedAt, false, row?.SessionsEndedAt);

    /// <summary>
    /// Rule 4: a release before this table can make a user for an account that is a login of another user. The account then signs in
    /// as its own user, unless the stored login is the only way into the other user.
    /// </summary>
    private bool Ignored(UserLoginRow row, IReadOnlySet<string>? on) =>
        Shadowed(row) && (row.RemovedAt is not null || HasOtherWayIn(row, on));

    private bool Shadowed(UserLoginRow row) => row.Key != row.User && users.ContainsKey(row.Key);

    private bool HasOtherWayIn(UserLoginRow except, IReadOnlySet<string>? on)
    {
        bool On(string provider) => on?.Contains(provider) ?? true;
        var user = except.User;
        return rows.Values.Any(r => r.User == user && r.Key != except.Key && r.RemovedAt is null && !Shadowed(r) && On(r.Provider))
            || ((!rows.TryGetValue(user, out var key) || key.User != user) && On(user.Provider));
    }

    private void Write(UserLoginRow row)
    {
        rows[row.Key] = row;
        Changed.Add(row.Key);
    }
}
