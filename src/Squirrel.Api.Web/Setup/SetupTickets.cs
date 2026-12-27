using System.Buffers.Text;
using System.Net;
using System.Security.Cryptography;
using Squirrel.Core;

namespace Squirrel.Api.Web;

/// <summary>The last check of the public address, as <c>GET /setup/state</c> shows it.</summary>
public sealed record PublicCheck(string Result, string? Detail);

/// <summary>
/// The single-use secrets of setup that pass through nginx (capture contract v16, DESIGN.md D125): the nonce of the check of the
/// public address, with its result. In memory: a restart ends the check.
/// </summary>
public sealed class SetupTickets(TimeProvider time)
{
    public static readonly TimeSpan NonceTime = TimeSpan.FromMinutes(2);

    private const string ProtoLine = "proxy_set_header X-Forwarded-Proto $scheme;";

    private readonly Lock gate = new();
    private Check? current;

    /// <summary>A new check for <paramref name="publicHost"/>, which replaces an older one. Returns its nonce.</summary>
    public string StartPublicCheck(string publicHost, bool admin = false)
    {
        var nonce = Base64Url.EncodeToString(RandomNumberGenerator.GetBytes(16));
        lock (gate)
        {
            current = new Check(nonce, publicHost, time.GetUtcNow() + NonceTime, admin, null);
        }

        return nonce;
    }

    /// <summary>True for the nonce of the check that waits for its request.</summary>
    public bool IsUnused(string nonce)
    {
        lock (gate)
        {
            return Waiting(nonce) is not null;
        }
    }

    public bool IsOfAdmin(string nonce)
    {
        lock (gate)
        {
            return Waiting(nonce) is { Admin: true };
        }
    }

    /// <summary>
    /// Records what the request with the nonce shows, once. Call it before the forwarded headers are applied: it judges the peer of
    /// the connection and the headers as nginx sent them. False for every other nonce.
    /// </summary>
    public bool TryRecordPublicCheck(string nonce, IPAddress? peer, HttpRequest request, IReadOnlyList<IPAddress> proxies)
    {
        lock (gate)
        {
            if (Waiting(nonce) is not { } check)
            {
                return false;
            }

            current = check with { Result = Judge(check.PublicHost, peer, request, proxies) };
            return true;
        }
    }

    /// <summary>Null before the first check.</summary>
    public PublicCheck? LastPublicCheck()
    {
        lock (gate)
        {
            return current is null ? null
                : current.Result ?? new PublicCheck(time.GetUtcNow() < current.ExpiresAt ? "pending" : "expired", null);
        }
    }

    private Check? Waiting(string nonce) =>
        current is { Result: null } check && check.Nonce == nonce && time.GetUtcNow() < check.ExpiresAt ? check : null;

    /// <summary>The first thing that is wrong, in the order of the contract.</summary>
    private static PublicCheck Judge(string publicHost, IPAddress? peer, HttpRequest request, IReadOnlyList<IPAddress> proxies)
    {
        var address = peer is { IsIPv4MappedToIPv6: true } ? peer.MapToIPv4() : peer;
        if (address is null || !proxies.Contains(address))
        {
            var seen = address?.ToString();
            return new PublicCheck("wrong-proxy", seen is not null && SettingsCatalogue.IsPrivateIPv4(seen) ? seen : null);
        }

        if (!string.Equals(Last(request, "X-Forwarded-Proto"), "https", StringComparison.OrdinalIgnoreCase))
        {
            return new PublicCheck("no-https", ProtoLine);
        }

        // The host that the app sees after the forwarded headers: X-Forwarded-Host, else Host.
        var host = Last(request, "X-Forwarded-Host") is { } forwarded ? new HostString(forwarded) : request.Host;
        return string.Equals(host.Host, publicHost, StringComparison.OrdinalIgnoreCase)
            ? new PublicCheck("ok", null)
            : new PublicCheck("wrong-host", host.Host);
    }

    /// <summary>The value that the nearest proxy added, which is the one that the forwarded headers use.</summary>
    private static string? Last(HttpRequest request, string header) =>
        request.Headers[header].ToString().Split(',', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries).LastOrDefault();

    private sealed record Check(string Nonce, string PublicHost, DateTimeOffset ExpiresAt, bool Admin, PublicCheck? Result);
}
