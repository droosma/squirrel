using Squirrel.Core;

namespace Squirrel.Api.Web;

/// <summary>Setup is open. <paramref name="Epoch"/> names the key; <paramref name="HasAdmin"/>: an active admin exists (setup was opened again).</summary>
public sealed record OpenSetup(string Epoch, bool HasAdmin);

/// <summary>Whether setup is open (capture contract v16, "When setup is open"). Read from the stores on each call.</summary>
public sealed class SetupMode(ISetupStore setup, IUserStore users, ILogger<SetupMode> logger)
{
    /// <summary>
    /// Open when a key was made, and there is no active admin or a new key opened setup again. Else null.
    /// A store that cannot be read means closed.
    /// </summary>
    public async Task<OpenSetup?> OpenAsync(CancellationToken ct)
    {
        try
        {
            var state = await setup.GetAsync(ct);
            if (state.Epoch is not { } epoch)
            {
                return null;
            }

            var hasAdmin = (await users.ListAsync(ct)).Any(u => u.IsAdmin && u.Status == UserStatus.Active);
            return !hasAdmin || state.Reopened ? new OpenSetup(epoch, hasAdmin) : null;
        }
        catch (Exception e) when (!ct.IsCancellationRequested)
        {
            logger.LogWarning(e, "Reading the setup state failed, so setup is closed.");
            return null;
        }
    }
}
