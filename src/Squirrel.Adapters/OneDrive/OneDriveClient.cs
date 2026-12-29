using System.Buffers.Text;
using System.Collections.Concurrent;
using System.Diagnostics;
using System.Globalization;
using System.Net;
using System.Net.Http.Headers;
using System.Text.Json;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Logging;
using Squirrel.Core;

namespace Squirrel.Adapters.OneDrive;

/// <summary>
/// <see cref="IOneDrive"/> over the sign-in of Microsoft for personal accounts and Microsoft Graph. One instance for each
/// process: it keeps the access tokens in memory and the pace of the requests of each user.
/// </summary>
public sealed class OneDriveClient(
    HttpClient http, IVaultStore store, string clientId, TimeProvider time, ILogger<OneDriveClient> logger) : IOneDrive
{
    public const string Scopes = "openid profile offline_access Files.ReadWrite.AppFolder";
    private const string Permission = "Files.ReadWrite.AppFolder";
    private const string Login = "https://login.microsoftonline.com/consumers/oauth2/v2.0/";
    private const string GraphHost = "graph.microsoft.com";
    private const string Drive = $"https://{GraphHost}/v1.0/me/drive/";
    private static readonly TimeSpan Pause = TimeSpan.FromMilliseconds(300);
    private static readonly TimeSpan FirstBackOff = TimeSpan.FromSeconds(10);
    private static readonly TimeSpan MaxBackOff = TimeSpan.FromMinutes(5);
    private static readonly TimeSpan Margin = TimeSpan.FromMinutes(1);
    internal static readonly HttpRequestOptionsKey<bool> Download = new("squirrel.download");

    private readonly ConcurrentDictionary<ItemOwner, User> users = new();

    /// <summary>What Microsoft refused: the meaning of 403 differs.</summary>
    private enum Target { Item, List, NewFile }

    public async Task<DeviceCode> StartSignInAsync(ItemOwner owner, CancellationToken ct)
    {
        using var answer = await PostForm(owner, "devicecode", [("scope", Scopes)], ct);
        if (!answer.Ok) throw Failed(answer, "device code", Target.NewFile);
        if (answer.Text("device_code") is not { } code || answer.Text("user_code") is not { } userCode
            || !Uri.TryCreate(answer.Text("verification_uri"), UriKind.Absolute, out var address) || address.Scheme != Uri.UriSchemeHttps
            || answer.Number("expires_in") is not { } expires)
        {
            throw Unreadable("device code");
        }

        return new DeviceCode(code, userCode, address, time.GetUtcNow().AddSeconds(expires), TimeSpan.FromSeconds(answer.Number("interval") ?? 5));
    }

    public async Task<SignInResult> PollSignInAsync(ItemOwner owner, string deviceCode, CancellationToken ct)
    {
        using var answer = await PostForm(owner, "token",
            [("grant_type", "urn:ietf:params:oauth:grant-type:device_code"), ("device_code", deviceCode)], ct);
        if (!answer.Ok)
        {
            return answer.Text("error") switch
            {
                "authorization_pending" => new SignInResult(SignInState.Waiting),
                "slow_down" => new SignInResult(SignInState.SlowDown),
                "authorization_declined" or "access_denied" => new SignInResult(SignInState.Refused),
                "expired_token" or "bad_verification_code" => new SignInResult(SignInState.TooLate),
                _ => throw Failed(answer, "sign-in", Target.NewFile),
            };
        }

        if (answer.Text("scope") is { } scope && !scope.Contains(Permission, StringComparison.OrdinalIgnoreCase)
            || answer.Text("refresh_token") is not { } refresh)
        {
            logger.LogWarning("Microsoft did not give the permission that Squirrel asked for.");
            return new SignInResult(SignInState.Refused);
        }

        var (accountId, accountName) = Account(answer.Text("id_token"));
        return new SignInResult(SignInState.Done, accountId, accountName, refresh);
    }

    /// <summary>The claims of the ID token. It comes from the token endpoint over TLS, so its signature is not checked.</summary>
    private (string Id, string Name) Account(string? idToken)
    {
        try
        {
            if (idToken?.Split('.') is [_, var payload, _])
            {
                using var claims = JsonDocument.Parse(Base64Url.DecodeFromChars(payload));
                string? Claim(string name) =>
                    claims.RootElement.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String ? value.GetString() : null;

                if (Claim("tid") is { Length: > 0 } tenant && Claim("oid") is { Length: > 0 } subject)
                {
                    return ($"{tenant}:{subject}", Claim("preferred_username") ?? Claim("name") ?? "");
                }
            }
        }
        catch (Exception e) when (e is FormatException or JsonException or InvalidOperationException)
        {
        }

        throw Unreadable("sign-in");
    }

    public async Task<OneDriveAppFolder> GetAppFolderAsync(OneDriveConnection connection, CancellationToken ct)
    {
        using var answer = await Graph(connection, HttpMethod.Get, "special/approot", ct);
        if (!answer.Ok) throw Failed(answer, "folder of Squirrel", Target.List);
        if (answer.Text("id") is not { } id || answer.Text("name") is not { } name) throw Unreadable("folder of Squirrel");

        var url = Uri.TryCreate(answer.Text("webUrl"), UriKind.Absolute, out var web) && web.Scheme == Uri.UriSchemeHttps
            ? web.AbsoluteUri
            : null;

        const string top = "root:";
        var parent = answer.Text("parentReference", "path") ?? "";
        var at = parent.IndexOf(top, StringComparison.Ordinal);
        if (at < 0) return new OneDriveAppFolder(id, null, url);

        var above = Uri.UnescapeDataString(parent[(at + top.Length)..]).Trim('/');
        return new OneDriveAppFolder(id, above.Length == 0 ? name : $"{above}/{name}", url);
    }

    public async Task<OneDriveItem> EnsureFolderAsync(OneDriveConnection connection, string parentId, string name, CancellationToken ct)
    {
        if (await FindAsync(connection, parentId, name, ct) is { } present) return Folder(present);

        var body = JsonSerializer.SerializeToUtf8Bytes(new Dictionary<string, object>
        {
            ["name"] = name,
            ["folder"] = new { },
            ["@microsoft.graph.conflictBehavior"] = "fail",
        });
        using var made = await Graph(connection, HttpMethod.Post, $"{Item(parentId)}/children", ct, body, "application/json");
        if (made.Ok) return Read(made, "new folder");
        if (made.Status != HttpStatusCode.Conflict) throw Failed(made, "new folder", Target.NewFile);
        return await FindAsync(connection, parentId, name, ct) is { } there ? Folder(there) : throw Failed(made, "new folder", Target.NewFile);

        OneDriveItem Folder(OneDriveItem item)
        {
            if (item.IsFolder) return item;
            logger.LogWarning("A file has the name of a folder of Squirrel in OneDrive.");
            throw new OneDriveException(OneDriveFailure.Refused);
        }
    }

    public async Task<IReadOnlyList<OneDriveItem>> ListAsync(OneDriveConnection connection, string folderId, CancellationToken ct)
    {
        var items = new List<OneDriveItem>();
        var address = new Uri($"{Drive}{Item(folderId)}/children?$top=200");
        while (true)
        {
            using var page = await Graph(connection, HttpMethod.Get, address, ct);
            if (!page.Ok) throw Failed(page, "folder list", Target.List);
            if (page.Property("value") is not { ValueKind: JsonValueKind.Array } values) throw Unreadable("folder list");
            items.AddRange(values.EnumerateArray().Select(v => Read(v, "folder list")));
            if (page.Text("@odata.nextLink") is not { } next) return items;

            // The token goes with this request, so the address must be Microsoft Graph.
            if (!Uri.TryCreate(next, UriKind.Absolute, out address!) || address.Scheme != Uri.UriSchemeHttps || address.Host != GraphHost)
            {
                throw Unreadable("folder list");
            }
        }
    }

    public async Task<OneDriveItem> GetAsync(OneDriveConnection connection, string id, CancellationToken ct)
    {
        using var answer = await Graph(connection, HttpMethod.Get, Item(id), ct);
        return answer.Ok ? Read(answer, "file") : throw Failed(answer, "file", Target.Item);
    }

    public async Task<OneDriveItem?> FindAsync(OneDriveConnection connection, string folderId, string name, CancellationToken ct)
    {
        using var answer = await Graph(connection, HttpMethod.Get, $"{Item(folderId)}:/{Uri.EscapeDataString(name)}", ct);
        if (answer.Status is HttpStatusCode.NotFound or HttpStatusCode.Forbidden) return null;
        return answer.Ok ? Read(answer, "file by name") : throw Failed(answer, "file by name", Target.Item);
    }

    /// <summary>Microsoft answers with the address of the content. That address needs no token and gets none.</summary>
    public async Task<byte[]> ReadAsync(OneDriveConnection connection, string id, CancellationToken ct)
    {
        using var answer = await Graph(connection, HttpMethod.Get, $"{Item(id)}/content", ct);
        if (answer.Ok) return answer.Body;
        if (answer.Status != HttpStatusCode.Found) throw Failed(answer, "content", Target.Item);
        if (answer.Location is not { IsAbsoluteUri: true } address || address.Scheme != Uri.UriSchemeHttps) throw Unreadable("content");

        var request = new HttpRequestMessage(HttpMethod.Get, address);
        request.Options.Set(Download, true);
        using var content = await Send(connection.Owner, request, ct);
        if (content.Ok) return content.Body;
        if (content.Status == HttpStatusCode.NotFound) throw new OneDriveException(OneDriveFailure.Missing);

        // A refusal of this address says nothing about the sign-in.
        var failure = content.Status is HttpStatusCode.TooManyRequests or HttpStatusCode.ServiceUnavailable
            ? OneDriveFailure.Busy
            : OneDriveFailure.OutOfReach;
        logger.LogWarning("Microsoft answered {Status} to the download: {Failure}.", (int)content.Status, failure);
        throw new OneDriveException(failure, content.RetryAfter);
    }

    public async Task<OneDriveItem> CreateAsync(
        OneDriveConnection connection, string folderId, string name, byte[] content, CancellationToken ct)
    {
        var path = $"{Item(folderId)}:/{Uri.EscapeDataString(name)}:/content?@microsoft.graph.conflictBehavior=fail";
        using var answer = await Graph(connection, HttpMethod.Put, path, ct, content, "text/plain");
        if (answer.Ok) return Read(answer, "new file");
        if (answer.Status == HttpStatusCode.Conflict && answer.ErrorCode == "nameAlreadyExists")
        {
            throw new OneDriveException(OneDriveFailure.Changed);
        }

        throw Failed(answer, "new file", Target.NewFile);
    }

    public async Task<OneDriveItem> ReplaceAsync(
        OneDriveConnection connection, string id, string eTag, byte[] content, CancellationToken ct)
    {
        using var answer = await Graph(connection, HttpMethod.Put, $"{Item(id)}/content", ct, content, "text/plain", eTag);
        return answer.Ok ? Read(answer, "write") : throw Failed(answer, "write", Target.Item);
    }

    public async Task<OneDriveItem> RenameAsync(
        OneDriveConnection connection, string id, string eTag, string name, CancellationToken ct)
    {
        var body = JsonSerializer.SerializeToUtf8Bytes(new Dictionary<string, object> { ["name"] = name });
        using var answer = await Graph(connection, HttpMethod.Patch, Item(id), ct, body, "application/json", eTag);
        if (answer.Ok) return Read(answer, "rename");
        if (answer.Status == HttpStatusCode.Conflict && answer.ErrorCode == "nameAlreadyExists")
        {
            throw new OneDriveException(OneDriveFailure.Changed);
        }

        throw Failed(answer, "rename", Target.Item);
    }

    public async Task DeleteAsync(OneDriveConnection connection, string id, string eTag, CancellationToken ct)
    {
        using var answer = await Graph(connection, HttpMethod.Delete, Item(id), ct, eTag: eTag);
        if (!answer.Ok) throw Failed(answer, "delete", Target.Item);
    }

    private static string Item(string id) => $"items/{Uri.EscapeDataString(id)}";

    private OneDriveItem Read(Answer answer, string step) =>
        answer.Json is { } json ? Read(json.RootElement, step) : throw Unreadable(step);

    private OneDriveItem Read(JsonElement item, string step) =>
        Answer.Text(item, "id") is { } id && Answer.Text(item, "name") is { } name && Answer.Text(item, "eTag") is { } eTag
            ? new OneDriveItem(id, name, eTag,
                item.TryGetProperty("parentReference", out var parent) ? Answer.Text(parent, "id") : null,
                item.TryGetProperty("folder", out var folder) && folder.ValueKind == JsonValueKind.Object,
                DateTimeOffset.TryParse(Answer.Text(item, "lastModifiedDateTime"), CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind,
                    out var modified) ? modified : null)
            : throw Unreadable(step);

    private Task<Answer> Graph(
        OneDriveConnection connection, HttpMethod method, string path, CancellationToken ct,
        byte[]? content = null, string? contentType = null, string? eTag = null) =>
        Graph(connection, method, new Uri(Drive + path), ct, content, contentType, eTag);

    private async Task<Answer> Graph(
        OneDriveConnection connection, HttpMethod method, Uri address, CancellationToken ct,
        byte[]? content = null, string? contentType = null, string? eTag = null)
    {
        var (token, cached) = await Token(connection, null, ct);
        var answer = await Send(connection.Owner, Request(token), ct);
        if (answer.Status == HttpStatusCode.Unauthorized && cached)
        {
            answer.Dispose();
            (token, _) = await Token(connection, token, ct);
            answer = await Send(connection.Owner, Request(token), ct);
        }

        if (answer.Status != HttpStatusCode.Unauthorized) return answer;

        answer.Dispose();
        throw SignedOut();

        HttpRequestMessage Request(string bearer)
        {
            var request = new HttpRequestMessage(method, address);
            if (content is not null)
            {
                request.Content = new ByteArrayContent(content);
                request.Content.Headers.ContentType = new MediaTypeHeaderValue(contentType!);
            }

            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", bearer);
            if (eTag is not null) request.Headers.TryAddWithoutValidation("If-Match", eTag);
            return request;
        }
    }

    /// <summary>
    /// The access token of the sign-in of <paramref name="read"/>: the kept one, unless it is <paramref name="refused"/>.
    /// One renewal at a time for each user, so two calls do not use one refresh token.
    /// </summary>
    private async Task<(string Token, bool Cached)> Token(OneDriveConnection read, string? refused, CancellationToken ct)
    {
        var user = users.GetOrAdd(read.Owner, _ => new User());
        await user.Renewal.WaitAsync(ct);
        try
        {
            if (user.Access is { } kept && kept.AccountId == read.AccountId && kept.SignedIn == read.SavedAt
                && kept.Until > time.GetUtcNow() && kept.Token != refused)
            {
                return (kept.Token, true);
            }

            user.Access = null;
            var current = await store.GetConnectionAsync(read.Owner, ct);
            if (current is null || current.AccountId != read.AccountId || current.SavedAt != read.SavedAt || current.Token is null)
            {
                throw SignedOut();
            }

            using var answer = await PostForm(read.Owner, "token",
                [("grant_type", "refresh_token"), ("refresh_token", current.Token), ("scope", Scopes)], ct);
            if (!answer.Ok)
            {
                throw answer.Text("error") is "invalid_grant" or "interaction_required" or "consent_required"
                    ? SignedOut()
                    : Failed(answer, "renewal", Target.NewFile);
            }

            if (answer.Text("access_token") is not { } access) throw Unreadable("renewal");

            // Stored also when the caller has gone, because Microsoft gave it already.
            if (answer.Text("refresh_token") is { } next && next != current.Token
                && !await store.RenewTokenAsync(current, next, CancellationToken.None))
            {
                throw SignedOut();
            }

            user.Access = (read.AccountId, read.SavedAt, access, time.GetUtcNow().AddSeconds(answer.Number("expires_in") ?? 0) - Margin);
            return (access, false);
        }
        finally
        {
            user.Renewal.Release();
        }
    }

    private OneDriveException SignedOut()
    {
        logger.LogWarning("The OneDrive sign-in has ended.");
        return new OneDriveException(OneDriveFailure.SignedOut);
    }

    private Task<Answer> PostForm(ItemOwner owner, string endpoint, (string Key, string Value)[] fields, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(clientId))
        {
            throw new InvalidOperationException("The setting OneDrive:ClientId is empty. It names the app of Squirrel at Microsoft.");
        }

        var form = fields.Prepend(("client_id", clientId)).Select(f => KeyValuePair.Create(f.Item1, f.Item2));
        return Send(owner, new HttpRequestMessage(HttpMethod.Post, Login + endpoint) { Content = new FormUrlEncodedContent(form) }, ct);
    }

    /// <summary>
    /// One request at a time for each user, <see cref="Pause"/> apart. After a 429 or a 503 no request of the user goes out
    /// until the time of <c>Retry-After</c>, or else of a back-off that doubles up to <see cref="MaxBackOff"/>.
    /// </summary>
    private async Task<Answer> Send(ItemOwner owner, HttpRequestMessage request, CancellationToken ct)
    {
        using (request)
        {
            var user = users.GetOrAdd(owner, _ => new User());
            await user.Gate.WaitAsync(ct);
            try
            {
                var blocked = user.NotBefore - time.GetUtcNow();
                if (blocked > TimeSpan.Zero) throw new OneDriveException(OneDriveFailure.Busy, blocked);

                var wait = user.Last + Pause - time.GetUtcNow();
                if (wait > TimeSpan.Zero) await Task.Delay(wait.Value, time, ct);

                var answer = await Exchange(request, ct);
                if (answer.Status is not (HttpStatusCode.TooManyRequests or HttpStatusCode.ServiceUnavailable))
                {
                    user.BackOff = TimeSpan.Zero;
                    return answer;
                }

                var after = answer.RetryAfter;
                if (after is null)
                {
                    user.BackOff = user.BackOff == TimeSpan.Zero ? FirstBackOff : user.BackOff * 2;
                    if (user.BackOff > MaxBackOff) user.BackOff = MaxBackOff;
                    after = user.BackOff;
                }

                user.NotBefore = time.GetUtcNow() + after.Value;
                return answer with { RetryAfter = after };
            }
            finally
            {
                user.Last = time.GetUtcNow();
                user.Gate.Release();
            }
        }
    }

    private async Task<Answer> Exchange(HttpRequestMessage request, CancellationToken ct)
    {
        try
        {
            using var response = await http.SendAsync(request, ct);
            var body = await response.Content.ReadAsByteArrayAsync(ct);
            JsonDocument? json = null;
            if (response.Content.Headers.ContentType?.MediaType == "application/json" && !request.Options.TryGetValue(Download, out _))
            {
                try
                {
                    json = JsonDocument.Parse(body);
                }
                catch (JsonException)
                {
                }
            }

            var after = response.Headers.RetryAfter;
            var wait = after?.Delta ?? after?.Date - time.GetUtcNow();
            return new Answer(response.StatusCode, json, wait > TimeSpan.Zero ? wait : null, body, response.Headers.Location);
        }
        catch (Exception e) when (e is HttpRequestException or IOException || e is OperationCanceledException && !ct.IsCancellationRequested)
        {
            // Only the type: the message can hold an address.
            logger.LogWarning("Microsoft is out of reach: {Error}.", e.GetType().Name);
            throw new OneDriveException(OneDriveFailure.OutOfReach);
        }
    }

    private OneDriveException Failed(Answer answer, string step, Target target)
    {
        var failure = (int)answer.Status switch
        {
            507 => OneDriveFailure.Full,
            _ when answer.ErrorCode == "quotaLimitReached" => OneDriveFailure.Full,
            404 => OneDriveFailure.Missing,
            403 when target == Target.Item => OneDriveFailure.Missing,
            412 => OneDriveFailure.Changed,
            409 or 423 or 429 or 503 => OneDriveFailure.Busy,
            >= 400 and < 500 when target != Target.Item => OneDriveFailure.Refused,
            _ => OneDriveFailure.OutOfReach,
        };
        logger.LogWarning("Microsoft answered {Status} {Code} to the {Step}: {Failure}.", (int)answer.Status, answer.ErrorCode, step, failure);
        return new OneDriveException(failure, failure == OneDriveFailure.Busy ? answer.RetryAfter : null);
    }

    private OneDriveException Unreadable(string step)
    {
        logger.LogWarning("Microsoft gave an answer to the {Step} that Squirrel cannot read.", step);
        return new OneDriveException(OneDriveFailure.OutOfReach);
    }

    private sealed class User
    {
        public SemaphoreSlim Gate { get; } = new(1, 1);
        public SemaphoreSlim Renewal { get; } = new(1, 1);
        public DateTimeOffset? Last { get; set; }
        public DateTimeOffset NotBefore { get; set; }
        public TimeSpan BackOff { get; set; }
        public (string AccountId, DateTimeOffset SignedIn, string Token, DateTimeOffset Until)? Access { get; set; }
    }

    private sealed record Answer(HttpStatusCode Status, JsonDocument? Json, TimeSpan? RetryAfter, byte[] Body, Uri? Location) : IDisposable
    {
        public bool Ok => (int)Status is >= 200 and < 300;

        public JsonElement? Property(string name) =>
            Json is { RootElement.ValueKind: JsonValueKind.Object } json && json.RootElement.TryGetProperty(name, out var p) ? p : null;

        public static string? Text(JsonElement element, string name) =>
            element.ValueKind == JsonValueKind.Object && element.TryGetProperty(name, out var p) && p.ValueKind == JsonValueKind.String
            && p.GetString() is { Length: > 0 } text
                ? text
                : null;

        public string? Text(string name) => Json is { } json ? Text(json.RootElement, name) : null;

        public string? Text(string name, string inner) => Property(name) is { } p ? Text(p, inner) : null;

        public int? Number(string name) => Property(name) is { ValueKind: JsonValueKind.Number } p && p.TryGetInt32(out var n) ? n : null;

        /// <summary>Only a code of letters and digits goes into the log, so that no name and no path does.</summary>
        public string ErrorCode =>
            Text("error", "code") is { Length: <= 64 } code && code.All(char.IsAsciiLetterOrDigit) ? code : "-";

        public void Dispose() => Json?.Dispose();
    }
}

public static class OneDriveClientExtensions
{
    public const string HttpHandlerKey = "OneDrive";

    /// <summary>
    /// <see cref="IOneDrive"/> with the client id <c>OneDrive:ClientId</c>. Needs <see cref="IVaultStore"/> and logging. The host
    /// gives the handler, so that its egress rules count (D66).
    /// </summary>
    public static IServiceCollection AddOneDrive(this IServiceCollection services, IConfiguration config, Func<HttpMessageHandler> handler)
    {
        services.TryAddSingleton(TimeProvider.System);
        services.AddKeyedSingleton<HttpMessageHandler>(HttpHandlerKey, (_, _) => Guard(handler()));
        services.AddSingleton<IOneDrive>(sp => new OneDriveClient(
            new HttpClient(sp.GetRequiredKeyedService<HttpMessageHandler>(HttpHandlerKey), disposeHandler: false),
            sp.GetRequiredService<IVaultStore>(), config["OneDrive:ClientId"] ?? "",
            sp.GetRequiredService<TimeProvider>(), sp.GetRequiredService<ILogger<OneDriveClient>>()));
        return services;
    }

    /// <summary>No redirect is followed, so a token stays at Microsoft, and no address of a file goes into a span.</summary>
    public static HttpMessageHandler Guard(HttpMessageHandler handler)
    {
        if (handler is SocketsHttpHandler sockets)
        {
            sockets.AllowAutoRedirect = false;
            sockets.UseCookies = false;
            sockets.ActivityHeadersPropagator = new NoAddressInSpans(DistributedContextPropagator.Current);
        }

        return handler;
    }

    /// <summary>A Graph address holds the name of a note, and a download address gives access to it. The handler calls this after it set the tags of the span.</summary>
    private sealed class NoAddressInSpans(DistributedContextPropagator inner) : DistributedContextPropagator
    {
        private const string Drive = "/me/drive";

        public override IReadOnlyCollection<string> Fields => inner.Fields;

        public override void Inject(Activity? activity, object? carrier, PropagatorSetterCallback? setter)
        {
            if (activity?.GetTagItem("url.full") is string full && full.IndexOf(Drive + "/", StringComparison.Ordinal) is >= 0 and var at)
                activity.SetTag("url.full", full[..(at + Drive.Length)]);
            if (carrier is HttpRequestMessage { RequestUri: { } address } request && request.Options.TryGetValue(OneDriveClient.Download, out _))
                activity?.SetTag("url.full", address.GetLeftPart(UriPartial.Authority));
            inner.Inject(activity, carrier, setter);
        }

        public override void ExtractTraceIdAndState(object? carrier, PropagatorGetterCallback? getter, out string? traceId, out string? traceState) =>
            inner.ExtractTraceIdAndState(carrier, getter, out traceId, out traceState);

        public override IEnumerable<KeyValuePair<string, string?>>? ExtractBaggage(object? carrier, PropagatorGetterCallback? getter) =>
            inner.ExtractBaggage(carrier, getter);
    }
}
