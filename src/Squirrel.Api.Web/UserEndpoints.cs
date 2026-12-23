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
/// GET, POST and PATCH /api/users (docs/capture-contract.md, v14). The host maps them behind the admin guard
/// (<see cref="RequestGuards.WithApiGuards"/>), so each caller here is an admin.
/// </summary>
public sealed class UserEndpoints(IUserStore store, IGitHubUsers gitHub, UserAccess access, TimeProvider time, ILogger<UserEndpoints> logger)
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

        var added = await store.AddAsync(
            new AppUser(SquirrelAuth.GitHubProvider, found.Id, found.Login, found.Name, UserRole.User, UserStatus.Active, time.GetUtcNow()), cancellationToken);
        logger.LogInformation("User {CallerProvider}:{CallerId} added {Provider}:{UserId} (new: {New}).",
            caller.Provider, caller.UserId, SquirrelAuth.GitHubProvider, found.Id, added);
        return await ChangedAsync(caller, SquirrelAuth.GitHubProvider, found.Id, added ? 201 : 200);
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
                return new EndpointResult(409, new ErrorResponse("last-admin", "The last admin cannot be changed."));
        }

        logger.LogInformation("User {CallerProvider}:{CallerId} set {Field} of {Provider}:{UserId} to {Value}.",
            caller.Provider, caller.UserId, role is null ? "status" : "role", provider, userId,
            role is { } r ? UserView.Text(r) : UserView.Text(status!.Value));
        return await ChangedAsync(caller, provider, userId, 200);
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

    private static EndpointResult NotFound() => new(404, new ErrorResponse("not-found", "No user with this provider and id."));
}
