using System.Collections.Concurrent;
using Squirrel.Adapters;
using Squirrel.Core;

namespace Squirrel.Api.Web;

public sealed record OneDriveNotesView(int Written, int Waiting);

public sealed record OneDriveProgressView(int Done, int Total, string? Current);

public sealed record OneDriveTroubleView(string Code, string Message);

public sealed record OneDriveSignInView(string UserCode, string Address, string ExpiresAt);

public sealed record OneDriveView(
    string State, string? Account, string? Folder, OneDriveNotesView? Notes, string? LastSyncedAt, OneDriveTroubleView? Trouble,
    OneDriveSignInView? SignIn, string? FolderUrl = null, OneDriveProgressView? Progress = null);

public static class OneDriveRoutes
{
    public static void MapSquirrelOneDrive(this WebApplication app)
    {
        var any = app.MapGroup("/api/settings/onedrive")
            .AddEndpointFilter((invocation, next) =>
            {
                invocation.HttpContext.Response.Headers.CacheControl = "no-store";
                return next(invocation);
            })
            .WithApiGuards();
        any.MapGet("", (HttpContext context, OneDriveEndpoints endpoints) =>
            ResultAsync(endpoints.GetAsync(Owner(context), context.RequestAborted)));

        var configured = any.MapGroup("").AddEndpointFilter(async (invocation, next) =>
            invocation.HttpContext.RequestServices.GetRequiredService<OneDriveEndpoints>().Available
                ? await next(invocation)
                : Results.Json(new ErrorResponse("not-found", "OneDrive is not set up on this server."), SquirrelJson.Options, statusCode: 404));
        configured.MapPost("/connect", (HttpContext context, OneDriveEndpoints endpoints) =>
            ResultAsync(endpoints.ConnectAsync(Owner(context), context.RequestAborted)));
        configured.MapGet("/connect", (HttpContext context, OneDriveEndpoints endpoints) =>
            ResultAsync(endpoints.PollAsync(Owner(context), context.RequestAborted)));
        configured.MapDelete("", (HttpContext context, OneDriveEndpoints endpoints) =>
            ResultAsync(endpoints.DisconnectAsync(Owner(context), context.RequestAborted)));
        configured.MapPost("/sync", (HttpContext context, OneDriveEndpoints endpoints) =>
            ResultAsync(endpoints.SyncAsync(Owner(context), context.RequestAborted)));
    }

    private static ItemOwner Owner(HttpContext context)
    {
        var caller = SquirrelAuth.Caller(context.User)!;
        return new ItemOwner(caller.Provider, caller.UserId);
    }

    private static async Task<IResult> ResultAsync(Task<EndpointResult> handled)
    {
        var result = await handled;
        return result.Body is null ? Results.StatusCode(result.StatusCode) : Results.Json(result.Body, SquirrelJson.Options, statusCode: result.StatusCode);
    }
}

public sealed class OneDriveEndpoints(
    IVaultStore store, IOneDrive drive, IProcessingQueue queue, IJobQueries jobs, IConfiguration config, TimeProvider time,
    ILogger<OneDriveEndpoints> logger)
{
    private const string Refused = "sign-in-refused";
    private const string Expired = "sign-in-expired";
    private static readonly TimeSpan OldestProgress = TimeSpan.FromMinutes(1);
    private static readonly TimeSpan SlowDownStep = TimeSpan.FromSeconds(5);

    private readonly ConcurrentDictionary<ItemOwner, SignIn> signIns = new();
    private readonly ConcurrentDictionary<ItemOwner, SemaphoreSlim> gates = new();

    public bool Available => !string.IsNullOrWhiteSpace(config["OneDrive:ClientId"]);

    public async Task<EndpointResult> GetAsync(ItemOwner owner, CancellationToken ct) => new(200, await ViewAsync(owner, ct));

    public async Task<EndpointResult> ConnectAsync(ItemOwner owner, CancellationToken ct)
    {
        using var held = await LockAsync(owner, ct);
        if (signIns.TryGetValue(owner, out var present) && IsOpen(present))
        {
            return await GetAsync(owner, ct);
        }

        if (await StoredSettings.ReadCipherAsync(config, ct) is null)
        {
            return NoSettingsKey();
        }

        try
        {
            var code = await drive.StartSignInAsync(owner, ct);
            signIns[owner] = new SignIn(code, code.Pause, time.GetUtcNow() + code.Pause, null);
        }
        catch (OneDriveException)
        {
            return Error(502, "onedrive-unreachable", "Microsoft cannot be reached. Try again later.");
        }

        return await GetAsync(owner, ct);
    }

    public async Task<EndpointResult> PollAsync(ItemOwner owner, CancellationToken ct)
    {
        using var held = await LockAsync(owner, ct);
        if (!signIns.TryGetValue(owner, out var signIn) || !IsOpen(signIn) || time.GetUtcNow() < signIn.NextPoll)
        {
            return await GetAsync(owner, ct);
        }

        try
        {
            var result = await drive.PollSignInAsync(owner, signIn.Code!.Code, CancellationToken.None);
            switch (result.State)
            {
                case SignInState.Done:
                    signIns.TryRemove(owner, out _);
                    if (!await store.SignInAsync(owner, result.AccountId!, result.AccountName ?? "", result.RefreshToken!,
                            time.GetUtcNow(), CancellationToken.None))
                    {
                        return NoSettingsKey();
                    }

                    await QueueRunAsync(owner, CancellationToken.None);
                    break;
                case SignInState.Refused:
                    signIns[owner] = SignIn.Failed(Refused);
                    break;
                case SignInState.TooLate:
                    signIns[owner] = SignIn.Failed(Expired);
                    break;
                default:
                    var pause = result.State == SignInState.SlowDown ? signIn.Pause + SlowDownStep : signIn.Pause;
                    signIns[owner] = signIn with { Pause = pause, NextPoll = time.GetUtcNow() + pause };
                    break;
            }
        }
        catch (OneDriveException e) when (e.Failure == OneDriveFailure.Refused)
        {
            signIns[owner] = SignIn.Failed(Refused);
        }
        catch (OneDriveException e)
        {
            var pause = e.RetryAfter > signIn.Pause ? e.RetryAfter.Value : signIn.Pause;
            signIns[owner] = signIn with { NextPoll = time.GetUtcNow() + pause };
        }

        return await GetAsync(owner, ct);
    }

    public async Task<EndpointResult> DisconnectAsync(ItemOwner owner, CancellationToken ct)
    {
        using var held = await LockAsync(owner, ct);
        signIns.TryRemove(owner, out _);
        await store.DisconnectAsync(owner, ct);
        return new EndpointResult(204, null);
    }

    public async Task<EndpointResult> SyncAsync(ItemOwner owner, CancellationToken ct)
    {
        if (await store.GetConnectionAsync(owner, ct) is not { } connection)
        {
            return Error(409, "not-connected", "OneDrive is not connected.");
        }

        if (connection.Trouble is VaultTrouble.SignedOut or VaultTrouble.Refused)
        {
            return Error(409, "sign-in-needed", "Connect OneDrive again first.");
        }

        await QueueRunAsync(owner, ct);
        return new EndpointResult(202, await ViewAsync(owner, ct));
    }

    private async Task<OneDriveView> ViewAsync(ItemOwner owner, CancellationToken ct)
    {
        if (!Available)
        {
            return new OneDriveView("not-available", null, null, null, null, null, null);
        }

        var connection = await store.GetConnectionAsync(owner, ct);
        signIns.TryGetValue(owner, out var signIn);
        if (signIn is not null && IsOpen(signIn))
        {
            var code = signIn.Code!;
            return new OneDriveView("signing-in", null, null, null, null, null,
                new OneDriveSignInView(code.UserCode, code.Address.AbsoluteUri, CaptureValidator.FormatTimestamp(code.ExpiresAt)));
        }

        var failure = signIn is null ? null : signIn.Failure ?? Expired;
        var trouble = Trouble(failure ?? connection?.Trouble);
        if (connection is null)
        {
            return new OneDriveView("not-connected", null, null, null, null, trouble, null);
        }

        var notes = await store.ListNotesAsync(owner, connection.AccountId, ct);
        return new OneDriveView("connected", connection.AccountName, connection.Folder,
            new OneDriveNotesView(notes.Count(n => n.ItemId is not null && !n.NotThere), connection.Waiting),
            connection.LastSyncedAt is { } at ? CaptureValidator.FormatTimestamp(at) : null, trouble, null, connection.FolderUrl,
            connection.Progress is { At: { } stored } run && time.GetUtcNow() - stored <= OldestProgress
                ? new OneDriveProgressView(run.Done, run.Total, run.Current)
                : null);
    }

    private static OneDriveTroubleView? Trouble(string? code) => code is null ? null : new OneDriveTroubleView(code, code switch
    {
        VaultTrouble.SignedOut => "Microsoft ended the sign-in. Connect OneDrive again.",
        VaultTrouble.Refused => "Microsoft refuses the request. Connect OneDrive again.",
        VaultTrouble.Full => "Your OneDrive is full. Make room; Squirrel tries again.",
        VaultTrouble.Busy => "Microsoft asks to wait. Squirrel tries again.",
        VaultTrouble.OutOfReach => "Microsoft cannot be reached. Squirrel tries again.",
        Refused => "The sign-in was refused at Microsoft. Connect again.",
        _ => "The code ran out. Connect again.",
    });

    private async Task QueueRunAsync(ItemOwner owner, CancellationToken ct)
    {
        if (!await jobs.HasWaitingAsync(JobKinds.VaultSync, JobKinds.VaultSyncItemId(owner), ct))
        {
            await queue.EnqueueAsync(JobKinds.VaultSyncMessage(owner), ct);
        }
    }

    private bool IsOpen(SignIn signIn) => signIn.Code is { } code && code.ExpiresAt > time.GetUtcNow();

    private async Task<IDisposable> LockAsync(ItemOwner owner, CancellationToken ct)
    {
        var gate = gates.GetOrAdd(owner, _ => new SemaphoreSlim(1, 1));
        await gate.WaitAsync(ct);
        return new Release(gate);
    }

    private EndpointResult NoSettingsKey()
    {
        logger.LogError("The OneDrive sign-in cannot be stored: the settings key is missing or not usable.");
        return Error(503, "no-settings-key", "The server cannot store the sign-in. Ask the admin to check the settings key.");
    }

    private static EndpointResult Error(int status, string code, string message) => new(status, new ErrorResponse(code, message));

    private sealed record SignIn(DeviceCode? Code, TimeSpan Pause, DateTimeOffset NextPoll, string? Failure)
    {
        public static SignIn Failed(string failure) => new(null, default, default, failure);
    }

    private sealed class Release(SemaphoreSlim gate) : IDisposable
    {
        public void Dispose() => gate.Release();
    }
}
