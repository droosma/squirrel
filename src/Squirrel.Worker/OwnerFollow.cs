using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Squirrel.Core;

namespace Squirrel.Worker;

/// <summary>
/// Keeps the instance owner of the worker on the user that the login of the setting points to (capture contract v29, "The instance owner"):
/// read before the worker takes jobs, then every <see cref="OwnerPolicy.FollowInterval"/>. A failed read keeps the last known owner.
/// </summary>
public sealed class OwnerFollow(OwnerPolicy owners, IUserLogins logins, TimeProvider time, ILogger<OwnerFollow> logger) : BackgroundService
{
    private bool failing;

    public override async Task StartAsync(CancellationToken cancellationToken)
    {
        await ReadAsync(cancellationToken);
        await base.StartAsync(cancellationToken);
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        using var timer = new PeriodicTimer(OwnerPolicy.FollowInterval, time);
        while (await timer.WaitForNextTickAsync(stoppingToken))
        {
            await ReadAsync(stoppingToken);
        }
    }

    private async Task ReadAsync(CancellationToken ct)
    {
        try
        {
            using var timeout = new CancellationTokenSource(OwnerPolicy.FollowInterval, time);
            using var linked = CancellationTokenSource.CreateLinkedTokenSource(ct, timeout.Token);
            await owners.FollowAsync(logins, linked.Token);
            failing = false;
        }
        catch (Exception e) when (!ct.IsCancellationRequested)
        {
            if (!failing)
            {
                logger.LogError(e, "Reading the login of the instance owner failed, so the last known instance owner stays.");
            }

            failing = true;
        }
    }
}
