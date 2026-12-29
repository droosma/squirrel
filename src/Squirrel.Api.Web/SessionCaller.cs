using Squirrel.Core;

namespace Squirrel.Api.Web;

/// <summary>
/// The caller of a session with a cookie: the user, and the account at a provider that signed in (capture contract v29, "Sign-in").
/// Only the web host knows about logins; the endpoints of Core see the user. No sign-in time means a session from before v29. <c>FreshAt</c> is the time from which a change of the logins counts the sign-in; without it the session is not fresh.
/// </summary>
public sealed record SessionCaller(string Provider, string UserId, string? DisplayName, ItemOwner Login, DateTimeOffset? SignedInAt, DateTimeOffset? FreshAt = null)
    : CallerIdentity(Provider, UserId, DisplayName);

/// <summary>The ids of the providers that are on: those that <c>GET /.auth/providers</c> lists.</summary>
public delegate Task<IReadOnlySet<string>> ProvidersOn();
