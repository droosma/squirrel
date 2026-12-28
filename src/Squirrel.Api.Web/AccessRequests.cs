using Squirrel.Core;

namespace Squirrel.Api.Web;

/// <summary>
/// A logged-in caller without access asks for it (capture contract v14, "Access requests"). The routes show and change
/// only the caller's own row, so they sit outside the /api group, whose guards need access.
/// </summary>
public sealed class AccessRequests(IUserStore store, UserAccess access, TimeProvider time)
{
    /// <summary>The largest number of open requests.</summary>
    public const int MaxOpen = 100;

    // ponytail: the cap holds for one web host process, which every install has. More hosts need a capped add in IUserStore.
    private readonly SemaphoreSlim gate = new(1, 1);

    public async Task<IResult> GetAsync(CallerIdentity caller, CancellationToken ct)
    {
        if (access.IsRemoved(caller))
        {
            return Results.Json(new { status = "removed" }, SquirrelJson.Options);
        }

        var row = Row(await store.ListAsync(ct), caller);
        if (await HasAccessAsync(caller, row, ct))
        {
            return HasAccess();
        }

        var status = row?.Status switch
        {
            null => "none",
            UserStatus.Requested => "requested",
            _ => "declined",
        };
        return Results.Json(new { status }, SquirrelJson.Options);
    }

    public async Task<IResult> PostAsync(CallerIdentity caller, CancellationToken ct)
    {
        if (access.IsRemoved(caller))
        {
            return Error(StatusCodes.Status409Conflict, "login-removed", "This account was removed as a login.");
        }

        await gate.WaitAsync(ct);
        try
        {
            var users = await store.ListAsync(ct);
            var row = Row(users, caller);
            if (await HasAccessAsync(caller, row, ct))
            {
                return HasAccess();
            }

            if (row is not null)
            {
                return Results.NoContent();
            }

            // Without an admin nobody can accept, and a row would stop the first fill (D115).
            if (!users.Any(u => u.IsAdmin))
            {
                return Error(StatusCodes.Status409Conflict, "no-admin", "This server has no admin, so nobody can accept the request.");
            }

            if (users.Count(u => u.Status == UserStatus.Requested) >= MaxOpen)
            {
                return Error(StatusCodes.Status429TooManyRequests, "too-many-requests", "Too many requests are open. Try again later.");
            }

            await store.AddAsync(
                new AppUser(caller.Provider, caller.UserId, caller.DisplayName, null, UserRole.User, UserStatus.Requested, time.GetUtcNow()), ct);
            return Results.NoContent();
        }
        finally
        {
            gate.Release();
        }
    }

    private static AppUser? Row(IReadOnlyList<AppUser> users, CallerIdentity caller) =>
        users.FirstOrDefault(u => u.Provider == caller.Provider && u.UserId == caller.UserId);

    /// <summary>A row that became active since the last read is read at once, so the client's next request gets in.</summary>
    private async Task<bool> HasAccessAsync(CallerIdentity caller, AppUser? row, CancellationToken ct)
    {
        if (row?.Status == UserStatus.Active && access.Check(caller) != Access.Allowed)
        {
            await access.ReloadAsync(ct);
        }

        return access.Check(caller) == Access.Allowed;
    }

    private static IResult HasAccess() => Error(StatusCodes.Status409Conflict, "has-access", "You already have access.");

    private static IResult Error(int status, string code, string message) =>
        Results.Json(new ErrorResponse(code, message), SquirrelJson.Options, statusCode: status);
}

public static class AccessRequestEndpoints
{
    /// <summary>GET and POST /api/access-request: 401 without a login, then the write checks of every /api route.</summary>
    public static void MapSquirrelAccessRequests(this WebApplication app)
    {
        app.MapGet("/api/access-request", async (HttpContext context, AccessRequests requests) =>
            SquirrelAuth.Caller(context.User) is { } caller
                ? await requests.GetAsync(caller, context.RequestAborted)
                : Results.Unauthorized());
        app.MapPost("/api/access-request", async (HttpContext context, AccessRequests requests) =>
            SquirrelAuth.Caller(context.User) is { } caller
                ? RequestGuards.CheckWrite(context) ?? await requests.PostAsync(caller, context.RequestAborted)
                : Results.Unauthorized());
    }
}
