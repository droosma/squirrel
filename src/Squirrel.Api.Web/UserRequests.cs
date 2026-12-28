using Squirrel.Core;

namespace Squirrel.Api.Web;

/// <summary>
/// The requests that run for each user, so a merge can refuse the ones of the user that goes and wait for those that run
/// (capture contract v29, "POST /api/logins/merge"). One <see cref="CloseAsync"/> at a time.
/// </summary>
public sealed class UserRequests
{
    private readonly Lock gate = new();
    private readonly Dictionary<ItemOwner, int> running = [];
    private ItemOwner? closed;
    private TaskCompletionSource? drained;

    /// <summary>Counts a request of the user until the result is disposed. Null while the user is closed.</summary>
    public IDisposable? Enter(ItemOwner user)
    {
        lock (gate)
        {
            if (closed == user)
            {
                return null;
            }

            running[user] = running.GetValueOrDefault(user) + 1;
        }

        return new Release(() => Leave(user));
    }

    /// <summary>Refuses new requests of the user until the result is disposed, and returns when none runs.</summary>
    public async Task<IDisposable> CloseAsync(ItemOwner user, CancellationToken ct)
    {
        var open = new Release(Open);
        Task wait;
        lock (gate)
        {
            closed = user;
            drained = running.ContainsKey(user) ? new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously) : null;
            wait = drained?.Task ?? Task.CompletedTask;
        }

        try
        {
            await wait.WaitAsync(ct);
        }
        catch
        {
            open.Dispose();
            throw;
        }

        return open;
    }

    private void Open()
    {
        lock (gate)
        {
            (closed, drained) = (null, null);
        }
    }

    private void Leave(ItemOwner user)
    {
        lock (gate)
        {
            if (--running[user] > 0)
            {
                return;
            }

            running.Remove(user);
            if (closed == user)
            {
                drained?.TrySetResult();
            }
        }
    }

    private sealed class Release(Action release) : IDisposable
    {
        private Action? pending = release;

        public void Dispose() => Interlocked.Exchange(ref pending, null)?.Invoke();
    }
}

public static class UserRequestsMiddleware
{
    /// <summary>
    /// Counts each request of a user to the API and to /mcp. The live socket only reads and lasts as long as the page, so it is not
    /// counted: it closes by itself when its user loses access. Put it after the middleware that sets the caller.
    /// </summary>
    public static void UseSquirrelUserRequests(this WebApplication app) =>
        app.UseWhen(
            context => (context.Request.Path.StartsWithSegments("/api") && !context.Request.Path.StartsWithSegments("/api/live"))
                || context.Request.Path.StartsWithSegments(McpSetup.Path),
            branch => branch.Use(async (context, next) =>
            {
                if (SquirrelAuth.Caller(context.User) is not { } caller)
                {
                    await next(context);
                    return;
                }

                using var entry = context.RequestServices.GetRequiredService<UserRequests>().Enter(new ItemOwner(caller.Provider, caller.UserId));
                if (entry is null)
                {
                    context.Response.StatusCode = StatusCodes.Status403Forbidden;
                    return;
                }

                context.Items[typeof(UserRequests)] = entry;
                await next(context);
            }));
}
