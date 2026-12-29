using System.Security.Cryptography;
using Squirrel.Core;

namespace Squirrel.Api.Web;

/// <summary>The session of a browser: the user, the login that signed in, the time of the sign-in and the time from which it is fresh.</summary>
public sealed record LoginSession(ItemOwner User, ItemOwner Login, DateTimeOffset? SignedInAt, DateTimeOffset? FreshAt)
{
    public static LoginSession Of(CallerIdentity caller)
    {
        var user = new ItemOwner(caller.Provider, caller.UserId);
        return caller is SessionCaller session ? new(user, session.Login, session.SignedInAt, session.FreshAt) : new(user, user, null, null);
    }
}

public sealed record LoginView(string Provider, string? Name, string AddedAt, bool Current, bool Removable);

public sealed record LoginsView(IReadOnlyList<LoginView> Logins, IReadOnlyList<string> Available);

public sealed record LoginUrlView(string Url);

public sealed record MergeOfferView(string Provider, string? Name, int Items, int Learnings, int SameAddress, string ExpiresAt);

public sealed record MergedView(int Items);

/// <summary>
/// The logins of the caller (capture contract v29, "Logins of a user"): the routes under <c>/api/logins</c>, and the return of a sign-in
/// that adds an account. Tickets and offers to merge are kept in memory, one of each for a user, so a restart ends them.
/// </summary>
public sealed class LoginEndpoints(IUserLogins logins, IUserStore store, IUserDataStore data, OwnerPolicy owners, UserAccess access,
    ProvidersOn providersOn, UserRequests requests, TimeProvider time, ILogger<LoginEndpoints> logger)
{
    /// <summary>The query parameter of the login route and the name of the ticket in the login state.</summary>
    public const string Parameter = "add";

    public static readonly TimeSpan Lifetime = TimeSpan.FromMinutes(10);

    /// <summary>The query parameter of the login route that asks the provider for a real sign-in.</summary>
    public const string Again = "again";

    /// <summary>How old a sign-in can be to change the logins of a user.</summary>
    public static readonly TimeSpan FreshFor = TimeSpan.FromMinutes(10);

    private const string Expired = "expired";
    private const string Failed = "failed";
    private const string HasProvider = "has-provider";

    private readonly Lock gate = new();
    private readonly Dictionary<ItemOwner, Ticket> tickets = [];
    private readonly Dictionary<ItemOwner, Offer> offers = [];

    // ponytail: one merge at a time for the whole host. An instance has a handful of users.
    private readonly SemaphoreSlim merging = new(1, 1);

    public static string Landing(string result) => $"/settings.html?login={result}#logins";

    public async Task<EndpointResult> ListAsync(CallerIdentity caller, CancellationToken ct)
    {
        var session = LoginSession.Of(caller);
        var on = await providersOn();
        var own = (await logins.ListAsync(session.User, on, ct)).Where(l => !l.Removed).ToList();
        var views = new List<LoginView>();
        foreach (var login in own)
        {
            var stored = await logins.StoredAsync(login.Provider, login.LoginId, ct);
            var removable = (stored is null || stored.User == session.User)
                && own.Any(other => other.Provider != login.Provider && on.Contains(other.Provider));
            views.Add(new LoginView(login.Provider, login.Name, CaptureValidator.FormatTimestamp(login.AddedAt),
                new ItemOwner(login.Provider, login.LoginId) == session.Login, removable));
        }

        return new EndpointResult(200, new LoginsView(views, [.. on.Where(p => own.All(l => l.Provider != p)).Order(StringComparer.Ordinal)]));
    }

    public async Task<EndpointResult> StartAsync(CallerIdentity caller, string provider, CancellationToken ct)
    {
        var session = LoginSession.Of(caller);
        if (!IsFresh(session))
        {
            return SignInAgain();
        }

        var on = await providersOn();
        if (!on.Contains(provider))
        {
            return Error(404, "not-found", "This provider is not on.");
        }

        if (await HasLoginOfAsync(session.User, provider, on, ct))
        {
            return Error(409, HasProvider, "You have a login of this provider.");
        }

        var ticket = RandomNumberGenerator.GetHexString(32, lowercase: true);
        lock (gate)
        {
            tickets[session.User] = new Ticket(ticket, provider, session, time.GetUtcNow() + Lifetime);
            offers.Remove(session.User);
        }

        return new EndpointResult(200, new LoginUrlView($"/.auth/login/{provider}?{Parameter}={ticket}"));
    }

    public async Task<EndpointResult> RemoveAsync(CallerIdentity caller, string provider, CancellationToken ct)
    {
        var session = LoginSession.Of(caller);
        if (!IsFresh(session))
        {
            return SignInAgain();
        }

        var user = session.User;
        var change = await logins.RemoveAsync(user, provider, await providersOn(), ct);
        switch (change)
        {
            case LoginChange.NotFound:
                return Error(404, "not-found", "You have no login of this provider.");
            case LoginChange.LastLogin:
                return Error(409, "last-login", "This is your last login that works.");
            case LoginChange.OfOtherUser:
                return Error(409, "not-allowed", "This login cannot be removed.");
        }

        // Not the request's token: the change is stored, so it must count also when the client has gone.
        await access.ReloadAsync(CancellationToken.None);
        logger.LogInformation("{Provider}:{UserId} removed the login of {Removed}.", user.Provider, user.UserId, provider);
        return new EndpointResult(204, null);
    }

    public async Task<EndpointResult> GetOfferAsync(CallerIdentity caller, CancellationToken ct)
    {
        var session = LoginSession.Of(caller);
        var (offer, refusal) = await ReadOfferAsync(session, ct);
        if (offer is null)
        {
            return refusal!;
        }

        var counts = await data.CountAsync(offer.Other, session.User, ct);
        return new EndpointResult(200, new MergeOfferView(offer.Account.Provider, offer.Name, counts.Items, counts.Learnings, counts.SameAddress,
            CaptureValidator.FormatTimestamp(offer.ExpiresAt)));
    }

    /// <param name="ownRequest">
    /// The entry of this request in <see cref="UserRequests"/>. It is released before the wait for another merge, which can be one that
    /// waits for the requests of this caller.
    /// </param>
    public async Task<EndpointResult> MergeAsync(CallerIdentity caller, IDisposable? ownRequest, CancellationToken ct)
    {
        var session = LoginSession.Of(caller);
        if (!IsFresh(session))
        {
            return SignInAgain();
        }

        if ((await ReadOfferAsync(session, ct)).Refusal is { } early)
        {
            return early;
        }

        ownRequest?.Dispose();
        await merging.WaitAsync(ct);
        try
        {
            if (access.Check(caller) != Access.Allowed)
            {
                return new EndpointResult(403, null);
            }

            var (offer, refusal) = await ReadOfferAsync(session, ct);
            if (offer is null)
            {
                return refusal!;
            }

            using var closed = await requests.CloseAsync(offer.Other, ct);
            // The wait can be long: the offer can be replaced, and the other user blocked or changed.
            var (current, changed) = await ReadOfferAsync(session, ct);
            if (current?.Other != offer.Other)
            {
                return changed ?? Error(404, "no-offer", "There is no offer to merge.");
            }

            var counts = await data.CountAsync(offer.Other, session.User, ct);
            bool done;
            try
            {
                done = await data.MergeAsync(offer.Other, session.User, CancellationToken.None);
            }
            catch (Exception e)
            {
                logger.LogError(e, "The merge of {Provider}:{UserId} failed.", offer.Other.Provider, offer.Other.UserId);
                return new EndpointResult(500, null);
            }

            // A user was blocked or deleted after the checks above.
            if (!done)
            {
                await access.ReloadAsync(CancellationToken.None);
                return access.Check(caller) != Access.Allowed
                    ? new EndpointResult(403, null)
                    : (await ReadOfferAsync(session, ct)).Refusal ?? Error(409, "not-allowed", "That user cannot be merged.");
            }

            Forget(offer.Other);
            lock (gate)
            {
                offers.Remove(session.User);
            }

            // Before the requests of the other user are let in again: they must see that the user is gone.
            await access.ReloadAsync(CancellationToken.None);
            logger.LogInformation("{Provider}:{UserId} merged {OtherProvider}:{OtherId} into their user.",
                session.User.Provider, session.User.UserId, offer.Other.Provider, offer.Other.UserId);
            return new EndpointResult(200, new MergedView(counts.Items));
        }
        finally
        {
            merging.Release();
        }
    }

    public EndpointResult ForgetOffer(CallerIdentity caller)
    {
        lock (gate)
        {
            offers.Remove(LoginSession.Of(caller).User);
        }

        return new EndpointResult(204, null);
    }

    /// <summary>Forgets the ticket and the offer of a user that is gone.</summary>
    public void Forget(ItemOwner user)
    {
        lock (gate)
        {
            tickets.Remove(user);
            offers.Remove(user);
        }
    }

    /// <summary>The check of a ticket before the browser goes to the provider. It does not use up the ticket.</summary>
    public bool IsValid(string ticket, string provider, CallerIdentity? caller) => SessionOf(ticket, provider, caller, use: false) is not null;

    /// <summary>
    /// The return of a sign-in that adds the account to the user of the session of the browser. It never signs the browser in.
    /// Gives the result of the table in "Adding a login".
    /// </summary>
    public async Task<string> CompleteAsync(string ticket, string provider, string? loginId, string? name, CallerIdentity? caller)
    {
        if (SessionOf(ticket, provider, caller, use: true) is not { } session)
        {
            return Expired;
        }

        if (string.IsNullOrEmpty(loginId))
        {
            return Failed;
        }

        try
        {
            // Not the request's token: a browser that goes away must not leave the change half done.
            return await AddAsync(session, new ItemOwner(provider, loginId), name, CancellationToken.None);
        }
        catch (Exception e)
        {
            logger.LogError(e, "Adding the login {Provider}:{LoginId} failed.", provider, loginId);
            return Failed;
        }
    }

    private LoginSession? SessionOf(string ticket, string provider, CallerIdentity? caller, bool use)
    {
        if (caller is null || access.Check(caller) != Access.Allowed)
        {
            return null;
        }

        var session = LoginSession.Of(caller);
        lock (gate)
        {
            if (!tickets.TryGetValue(session.User, out var stored) || stored.Value != ticket || stored.Provider != provider
                || stored.Session != session || time.GetUtcNow() >= stored.ExpiresAt || !IsFresh(session))
            {
                return null;
            }

            if (use)
            {
                tickets.Remove(session.User);
            }

            return session;
        }
    }

    private async Task<string> AddAsync(LoginSession session, ItemOwner account, string? name, CancellationToken ct)
    {
        var on = await providersOn();
        // A second round: another user can add the same new account between the lookup and the write.
        for (var round = 0; round < 2; round++)
        {
            var found = await logins.FindAsync(account.Provider, account.UserId, on, ct);
            if (found is not null && found.User == session.User && !found.Removed)
            {
                return "unchanged";
            }

            if (await IsHeldByOtherAsync(account, session.User, ct))
            {
                return NotAllowed(session);
            }

            AppUser? request = null;
            if (found is not null && found.User != session.User)
            {
                if (await HasLoginOfAsync(session.User, account.Provider, on, ct))
                {
                    return HasProvider;
                }

                if (found.Removed)
                {
                    // The removed first login of another user stays with it.
                    if (found.User == account)
                    {
                        return NotAllowed(session);
                    }
                }
                else
                {
                    var other = (await store.ListAsync(ct)).FirstOrDefault(u => new ItemOwner(u.Provider, u.UserId) == found.User);
                    if (other?.Status is UserStatus.Blocked or UserStatus.Declined)
                    {
                        return NotAllowed(session);
                    }

                    if (other?.Status != UserStatus.Requested || await data.CountAsync(found.User, session.User, ct) is not { Items: 0, Learnings: 0 })
                    {
                        Put(session, new Offer(session, account, found.User, name, time.GetUtcNow() + Lifetime));
                        return "offer";
                    }

                    // An admin can accept the request after the read above: then the user stays, and the next round offers a merge.
                    if (!await store.DeleteRequestedAsync(other.Provider, other.UserId, ct))
                    {
                        continue;
                    }

                    request = other;
                }
            }

            var change = LoginChange.NotFound;
            try
            {
                change = await logins.AddAsync(new UserLogin(account.Provider, account.UserId, session.User, name, time.GetUtcNow(), false), ct);
            }
            finally
            {
                if (change != LoginChange.Done && request is not null)
                {
                    await store.AddAsync(request, ct);
                    await access.ReloadAsync(ct);
                }
            }

            switch (change)
            {
                case LoginChange.Done:
                    await access.ReloadAsync(ct);
                    logger.LogInformation("{Provider}:{UserId} added the login {LoginProvider}:{LoginId}.",
                        session.User.Provider, session.User.UserId, account.Provider, account.UserId);
                    return "added";
                case LoginChange.HasProvider:
                    return HasProvider;
                case LoginChange.NotFound:
                    return Failed;
            }
        }

        return Failed;
    }

    private async Task<bool> HasLoginOfAsync(ItemOwner user, string provider, IReadOnlySet<string> on, CancellationToken ct) =>
        (await logins.ListAsync(user, on, ct)).Any(l => l.Provider == provider && !l.Removed);

    /// <summary>A held login: removed, named by the setting of the instance owner, and of a user with another key that is not the caller.</summary>
    private async Task<bool> IsHeldByOtherAsync(ItemOwner account, ItemOwner user, CancellationToken ct) =>
        owners.Setting == account
        && await logins.StoredAsync(account.Provider, account.UserId, ct) is { Removed: true } stored
        && stored.User != account && stored.User != user;

    private string NotAllowed(LoginSession session)
    {
        Put(session, new Offer(session, default, default, null, time.GetUtcNow() + Lifetime));
        return "not-allowed";
    }

    private void Put(LoginSession session, Offer offer)
    {
        lock (gate)
        {
            offers[session.User] = offer;
        }
    }

    /// <summary>The offer of this session that can be merged now, else the answer that says why there is none.</summary>
    private async Task<(Offer? Offer, EndpointResult? Refusal)> ReadOfferAsync(LoginSession session, CancellationToken ct)
    {
        var none = Error(404, "no-offer", "There is no offer to merge.");
        var refused = Error(409, "not-allowed", "That user cannot be merged.");
        Offer? offer;
        lock (gate)
        {
            offers.TryGetValue(session.User, out offer);
        }

        // A sign-in after the offer keeps it: the user can have to sign in again before the merge.
        if (offer is null || (offer.Session != session && !(session.SignedInAt > offer.ExpiresAt - Lifetime)) || time.GetUtcNow() >= offer.ExpiresAt)
        {
            return (null, none);
        }

        // An offer without an account is the result not-allowed.
        if (offer.Account == default)
        {
            return (null, refused);
        }

        var found = await logins.FindAsync(offer.Account.Provider, offer.Account.UserId, await providersOn(), ct);
        if (found is null || found.Removed || found.User != offer.Other)
        {
            return (null, none);
        }

        return (await store.ListAsync(ct)).FirstOrDefault(u => new ItemOwner(u.Provider, u.UserId) == offer.Other)?.Status switch
        {
            null => (null, none),
            UserStatus.Blocked or UserStatus.Declined => (null, refused),
            _ => (offer, null),
        };
    }

    private bool IsFresh(LoginSession session) => session.FreshAt is { } at && time.GetUtcNow() - at <= FreshFor;

    private static EndpointResult SignInAgain() => Error(403, "sign-in-again", "To change how you sign in, first sign in again.");

    private static EndpointResult Error(int status, string code, string message) => new(status, new ErrorResponse(code, message));

    private sealed record Ticket(string Value, string Provider, LoginSession Session, DateTimeOffset ExpiresAt);

    private sealed record Offer(LoginSession Session, ItemOwner Account, ItemOwner Other, string? Name, DateTimeOffset ExpiresAt);
}

public static class LoginRoutes
{
    public static void MapSquirrelLogins(this WebApplication app)
    {
        var group = app.MapGroup("/api/logins")
            .AddEndpointFilter((invocation, next) =>
            {
                invocation.HttpContext.Response.Headers.CacheControl = "no-store";
                return next(invocation);
            })
            .WithApiGuards();
        group.MapGet("", (HttpContext context, LoginEndpoints endpoints) =>
            ResultAsync(endpoints.ListAsync(Caller(context), context.RequestAborted)));
        group.MapPost("/{provider}", (HttpContext context, string provider, LoginEndpoints endpoints) =>
            ResultAsync(endpoints.StartAsync(Caller(context), provider, context.RequestAborted)));
        group.MapDelete("/{provider}", (HttpContext context, string provider, LoginEndpoints endpoints) =>
            ResultAsync(endpoints.RemoveAsync(Caller(context), provider, context.RequestAborted)));
        group.MapGet("/merge", (HttpContext context, LoginEndpoints endpoints) =>
            ResultAsync(endpoints.GetOfferAsync(Caller(context), context.RequestAborted)));
        group.MapPost("/merge", (HttpContext context, LoginEndpoints endpoints) =>
            ResultAsync(endpoints.MergeAsync(Caller(context), context.Items[typeof(UserRequests)] as IDisposable, context.RequestAborted)));
        group.MapDelete("/merge", (HttpContext context, LoginEndpoints endpoints) =>
            ResultAsync(Task.FromResult(endpoints.ForgetOffer(Caller(context)))));
    }

    private static CallerIdentity Caller(HttpContext context) => SquirrelAuth.Caller(context.User)!;

    private static async Task<IResult> ResultAsync(Task<EndpointResult> handled)
    {
        var result = await handled;
        return result.Body is null ? Results.StatusCode(result.StatusCode) : Results.Json(result.Body, SquirrelJson.Options, statusCode: result.StatusCode);
    }
}
