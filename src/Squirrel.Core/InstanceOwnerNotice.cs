using Microsoft.Extensions.Logging;

namespace Squirrel.Core;

/// <summary>
/// The startup warning both hosts log when no instance owner is set (D98, D99; docs/capture-contract.md
/// "Items stored before v8"): items stored without an owner are visible to nobody, so the operator must notice.
/// One message for the web host and the Functions host (D101); the check is the same rule as the read-time rule.
/// </summary>
public static class InstanceOwnerNotice
{
    /// <summary>The warning message, logged when <see cref="OwnerPolicy.InstanceOwner"/> is null.</summary>
    public const string Message = "No instance owner is set (Auth:Owner, falling back to Knowledge:Owner). Items with no owner are visible to nobody; set Auth:Owner to provider:userId.";

    /// <summary>Logs <see cref="Message"/> at warning level when the policy has no instance owner.</summary>
    public static void WarnIfNoInstanceOwner(OwnerPolicy owners, ILogger logger)
    {
        if (owners.InstanceOwner is null)
        {
            logger.LogWarning(Message);
        }
    }
}
