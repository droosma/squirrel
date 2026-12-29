using System.Text.Json;
using Squirrel.Core;

namespace Squirrel.Api.Web;

/// <summary>A user as the users routes give it (docs/capture-contract.md, "The user shape").</summary>
public sealed record UserView(string Provider, string UserId, string? Login, string? Name, string Role, string Status, string CreatedAt, bool IsMe)
{
    public static UserView From(AppUser user, CallerIdentity caller) => new(
        user.Provider, user.UserId, user.Login, user.Name, Text(user.Role), Text(user.Status),
        CaptureValidator.FormatTimestamp(user.CreatedAt), user.Provider == caller.Provider && user.UserId == caller.UserId);

    public static string Text<T>(T value) where T : struct, Enum => value.ToString().ToLowerInvariant();
}

/// <summary>
/// GET, POST, PATCH and DELETE /api/users (docs/capture-contract.md, v14). The host maps them behind the admin guard
/// (<see cref="RequestGuards.WithApiGuards"/>), so each caller here is an admin.
/// </summary>
public sealed class UserEndpoints(IUserStore store, IUserDataStore data, ICaptureStore captures, OwnerPolicy owners, IGitHubUsers gitHub,
    UserAccess access, LoginEndpoints logins, UserRequests requests, IUserLogins userLogins, ProvidersOn providersOn, TimeProvider time, ILogger<UserEndpoints> logger)
{
    public async Task<EndpointResult> ListAsync(CallerIdentity caller, CancellationToken cancellationToken)
    {
        var users = await store.ListAsync(cancellationToken);
        return new EndpointResult(200, new { users = users.Select(u => UserView.From(u, caller)) });
    }

    public async Task<EndpointResult> PostAsync(CallerIdentity caller, string body, CancellationToken cancellationToken)
    {
        if (Read(body, "login") is not [({ } login, _)])
        {
            return InvalidBody("The body must be a JSON object with the string login.");
        }

        GitHubUser? found;
        try
        {
            found = await gitHub.FindAsync(login, cancellationToken);
        }
        catch (GitHubUnavailableException e)
        {
            logger.LogWarning(e, "The GitHub user lookup failed.");
            return new EndpointResult(503, new ErrorResponse("github-unavailable", "GitHub cannot be reached. Try again later."));
        }

        if (found is null)
        {
            return new EndpointResult(404, new ErrorResponse("unknown-login", "GitHub has no user with this login."));
        }

        var account = new ItemOwner(SquirrelAuth.GitHubProvider, found.Id);
        var known = await userLogins.FindAsync(account.Provider, account.UserId, await providersOn(), cancellationToken);
        // Removed as the first login of a user, or held for the instance owner (capture contract v29, "Sign-in").
        if (known is { Removed: true } && (known.User == account || owners.Setting == account))
        {
            return new EndpointResult(409, new ErrorResponse("login-removed", "This GitHub account was removed as a login, so it cannot be added."));
        }

        var user = known is { Removed: false } ? known.User : account;
        var now = time.GetUtcNow();
        var added = await store.AddAsync(
            new AppUser(user.Provider, user.UserId, found.Login, found.Name, UserRole.User, UserStatus.Active, now), cancellationToken);
        // The removed login of another user becomes the first login of this one, also when an earlier call stored only the user.
        if (user == account && owners.Setting != account
            && await userLogins.StoredAsync(account.Provider, account.UserId, CancellationToken.None) is { Removed: true } stored && stored.User != account)
        {
            var change = await userLogins.AddAsync(new UserLogin(account.Provider, account.UserId, account, found.Login, now, false), CancellationToken.None);
            if (change != LoginChange.Done)
            {
                throw new InvalidOperationException($"The removed login did not go to the user {account.Provider}:{account.UserId}: {change}.");
            }
        }

        logger.LogInformation("User {CallerProvider}:{CallerId} added {Provider}:{UserId} (new: {New}).",
            caller.Provider, caller.UserId, user.Provider, user.UserId, added);
        return await ChangedAsync(caller, user.Provider, user.UserId, added ? 201 : 200);
    }

    public async Task<EndpointResult> PatchAsync(CallerIdentity caller, string provider, string userId, string body, CancellationToken cancellationToken)
    {
        // Exactly one of the two, with a value that a client may set (never requested).
        var (role, status) = Read(body, "role", "status") switch
        {
            [("admin", true), (_, false)] => ((UserRole?)UserRole.Admin, (UserStatus?)null),
            [("user", true), (_, false)] => (UserRole.User, null),
            [(_, false), ("active", true)] => (null, UserStatus.Active),
            [(_, false), ("blocked", true)] => (null, UserStatus.Blocked),
            [(_, false), ("declined", true)] => (null, UserStatus.Declined),
            _ => (null, null),
        };
        if (role is null && status is null)
        {
            return InvalidBody("The body must hold exactly one of role (admin or user) and status (active, blocked or declined).");
        }

        var change = role is { } newRole
            ? await store.SetRoleAsync(provider, userId, newRole, cancellationToken)
            : await store.SetStatusAsync(provider, userId, status!.Value, cancellationToken);
        switch (change)
        {
            case UserChange.NotFound:
                return NotFound();
            case UserChange.LastAdmin:
                return LastAdmin();
        }

        logger.LogInformation("User {CallerProvider}:{CallerId} set {Field} of {Provider}:{UserId} to {Value}.",
            caller.Provider, caller.UserId, role is null ? "status" : "role", provider, userId,
            role is { } r ? UserView.Text(r) : UserView.Text(status!.Value));
        return await ChangedAsync(caller, provider, userId, 200);
    }

    /// <summary>Blocks the user, deletes their data, then the user row (D116). A failure leaves the user blocked, and the call can be repeated.</summary>
    /// <param name="ownRequest">The entry of this request in <see cref="UserRequests"/>, released before the wait: an admin can delete itself.</param>
    public async Task<EndpointResult> DeleteAsync(CallerIdentity caller, string provider, string userId, IDisposable? ownRequest, CancellationToken cancellationToken)
    {
        if (!(await store.ListAsync(cancellationToken)).Any(u => u.Provider == provider && u.UserId == userId))
        {
            return NotFound();
        }

        var owner = new ItemOwner(provider, userId);
        if (owners.InstanceOwner == owner && await HasUnownedItemsAsync(cancellationToken))
        {
            return OwnsLegacyItems();
        }

        switch (await store.SetStatusAsync(provider, userId, UserStatus.Blocked, cancellationToken))
        {
            case UserChange.NotFound:
                return NotFound();
            case UserChange.LastAdmin:
                return LastAdmin();
        }

        // Not the request's token from here on: a client that goes away must not leave the delete half done.
        await access.ReloadAsync(CancellationToken.None);
        // A request of the user that runs now would write after the delete. A client that goes away here leaves the user blocked.
        ownRequest?.Dispose();
        using var closed = await requests.CloseAsync(owner, cancellationToken);
        // A merge that ran since the first check can have made this user the instance owner.
        await owners.FollowAsync(userLogins, cancellationToken);
        if (owners.InstanceOwner == owner && await HasUnownedItemsAsync(cancellationToken))
        {
            return OwnsLegacyItems();
        }

        await data.DeleteAllAsync(owner, CancellationToken.None);
        if (await store.DeleteAsync(provider, userId, CancellationToken.None) == UserChange.LastAdmin)
        {
            return LastAdmin(); // another admin gave the user the role and access back during the delete
        }

        logins.Forget(owner);
        await access.ReloadAsync(CancellationToken.None);
        logger.LogInformation("User {CallerProvider}:{CallerId} deleted {Provider}:{UserId} and their data.",
            caller.Provider, caller.UserId, provider, userId);
        return new EndpointResult(204, null);
    }

    /// <summary>True while the store holds an item from before ownership (D98).</summary>
    private async Task<bool> HasUnownedItemsAsync(CancellationToken cancellationToken)
    {
        // An owner with empty ids matches no item, so this scope gives only the items with no owner.
        var unowned = new OwnerScope(new ItemOwner("", ""), IncludeUnowned: true);
        var query = new CaptureQuery([], [], null, 1) { Archived = ArchivedFilter.All };
        return (await captures.ListAsync(unowned, query, cancellationToken)).Items.Count > 0;
    }

    /// <summary>Applies the change to the access rule at once, then answers with the stored user.</summary>
    private async Task<EndpointResult> ChangedAsync(CallerIdentity caller, string provider, string userId, int statusCode)
    {
        // Not the request's token: the change is stored, so it must count also when the client has gone.
        await access.ReloadAsync(CancellationToken.None);
        var users = await store.ListAsync(CancellationToken.None);
        return users.FirstOrDefault(u => u.Provider == provider && u.UserId == userId) is { } user
            ? new EndpointResult(statusCode, UserView.From(user, caller))
            : NotFound();
    }

    /// <summary>
    /// For each property: its string value (null when missing or not a string) and whether the body holds it.
    /// Null when the body is not a JSON object.
    /// </summary>
    private static (string? Value, bool Present)[]? Read(string body, params string[] names)
    {
        try
        {
            using var document = JsonDocument.Parse(body);
            var root = document.RootElement;
            return root.ValueKind != JsonValueKind.Object
                ? null
                : [.. names.Select(n => root.TryGetProperty(n, out var v)
                    ? (v.ValueKind == JsonValueKind.String ? v.GetString() : null, true)
                    : ((string?)null, false))];
        }
        catch (Exception e) when (e is JsonException or InvalidOperationException)
        {
            return null; // InvalidOperationException: a string that is not valid UTF-16, such as a lone surrogate.
        }
    }

    private static EndpointResult InvalidBody(string message) => new(400, new ErrorResponse("invalid-body", message));

    private static EndpointResult OwnsLegacyItems() => new(409, new ErrorResponse("owns-legacy-items",
        "The instance owner cannot be deleted while items without an owner exist."));

    private static EndpointResult LastAdmin() => new(409, new ErrorResponse("last-admin", "The last admin cannot be changed."));

    private static EndpointResult NotFound() => new(404, new ErrorResponse("not-found", "No user with this provider and id."));
}
