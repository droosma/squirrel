using System.Buffers.Text;
using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;

namespace Squirrel.Adapters.Tests;

/// <summary>
/// A stand-in for Microsoft: the sign-in with a device code and the app folder of one personal account. The shapes are those
/// that Tatl got from Microsoft. It refuses each address of another host.
/// </summary>
public sealed class FakeMicrosoft(TimeProvider? time = null) : HttpMessageHandler
{
    public const string DownloadHost = "content.microsoftpersonalcontent.com";
    public const string Root = "root!1";

    public sealed record Call(HttpMethod Method, Uri Address, string Body, string? Bearer, string? IfMatch, DateTimeOffset At);

    public sealed record Entry(string Id, string Name, string ETag, byte[] Content, string ParentId, bool IsFolder, DateTimeOffset Modified = default);

    private readonly TimeProvider time = time ?? TimeProvider.System;
    private readonly Dictionary<string, DateTimeOffset> accessTokens = [];
    private readonly HashSet<string> refreshTokens = [];
    private readonly Dictionary<string, string> downloads = [];
    private readonly HashSet<string> movedOut = [];
    private int numbers;

    public List<Call> Calls { get; } = [];

    /// <summary>Every file and folder below the folder of Squirrel.</summary>
    public List<Entry> Entries { get; } = [];

    /// <summary>Every token, code and download address that this Microsoft gave out, without the part that says what it is.</summary>
    public List<string> Secrets { get; } = [];

    /// <summary>The error of the next answers to the device code. Null: the person has said yes.</summary>
    public string? SignInError { get; set; }

    public string Scope { get; set; } = "openid profile Files.ReadWrite.AppFolder";

    public Dictionary<string, object> Claims { get; set; } =
        new() { ["tid"] = "tenant-1", ["oid"] = "object-1", ["preferred_username"] = "piet@example.com", ["name"] = "Piet Jansen" };

    public string? WebUrl { get; set; } = "https://onedrive.live.com/squirrel";

    public bool Full { get; set; }

    public bool Refuses { get; set; }

    public bool Down { get; set; }

    public int PageSize { get; set; } = 200;

    /// <summary>Answers a request in place of this Microsoft. Null: the normal answer.</summary>
    public Func<Call, HttpResponseMessage?>? Instead { get; set; }

    /// <summary>This Microsoft does what the request asks, and then the answer is lost.</summary>
    public Func<Call, bool>? Lost { get; set; }

    public string NewRefreshToken()
    {
        var token = Secret("refresh");
        refreshTokens.Add(token);
        return token;
    }

    public bool Knows(string refreshToken) => refreshTokens.Contains(refreshToken);

    public void EndSignIns()
    {
        refreshTokens.Clear();
        accessTokens.Clear();
    }

    public void EndAccessTokens() => accessTokens.Clear();

    public Entry Add(string name, string text, string parentId = Root) => Add(name, Encoding.UTF8.GetBytes(text), parentId, false);

    /// <summary>Another app changes the content of a file.</summary>
    public void Edit(string id, string text) => Change(id, Encoding.UTF8.GetBytes(text));

    public void Remove(string id) => Entries.RemoveAll(e => e.Id == id);

    /// <summary>Another app moves a file out of the folder of Squirrel. Its id then answers 403.</summary>
    public void MoveOut(string id)
    {
        Remove(id);
        movedOut.Add(id);
    }

    public static HttpResponseMessage Json(HttpStatusCode status, object body) =>
        new(status) { Content = new StringContent(JsonSerializer.Serialize(body), Encoding.UTF8, "application/json") };

    public static HttpResponseMessage Error(HttpStatusCode status, string code) => Json(status, new { error = new { code, message = code } });

    public static HttpResponseMessage Throttle(HttpStatusCode status, int? seconds)
    {
        var answer = Error(status, "activityLimitReached");
        if (seconds is { } wait) answer.Headers.RetryAfter = new RetryConditionHeaderValue(TimeSpan.FromSeconds(wait));
        return answer;
    }

    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        var body = request.Content is null ? "" : await request.Content.ReadAsStringAsync(cancellationToken);
        var call = new Call(request.Method, request.RequestUri!, body, request.Headers.Authorization?.Parameter,
            request.Headers.TryGetValues("If-Match", out var tags) ? tags.Single() : null, time.GetUtcNow());
        lock (Calls)
        {
            Calls.Add(call);
            if (Down) throw new HttpRequestException($"No connection to {call.Address}.");
            if (Instead?.Invoke(call) is { } instead) return instead;
            var answer = Answer(call);
            return Lost?.Invoke(call) == true ? throw new HttpRequestException($"The answer of {call.Address} is lost.") : answer;
        }
    }

    private HttpResponseMessage Answer(Call call) => call.Address.Host switch
    {
        "login.microsoftonline.com" when call.Method == HttpMethod.Post => Login(call),
        "graph.microsoft.com" => Graph(call),
        DownloadHost when call.Method == HttpMethod.Get => Download(call),
        var host => throw new InvalidOperationException($"A request to {host}."),
    };

    private HttpResponseMessage Download(Call call)
    {
        if (call.Bearer is not null) throw new InvalidOperationException("A token to the download host.");
        return downloads.TryGetValue(call.Address.AbsoluteUri, out var id) && Entries.FirstOrDefault(e => e.Id == id) is { } file
            ? new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(file.Content) }
            : new HttpResponseMessage(HttpStatusCode.NotFound);
    }

    private HttpResponseMessage Login(Call call)
    {
        var form = call.Body.Split('&').Select(p => p.Split('=', 2))
            .ToDictionary(p => Uri.UnescapeDataString(p[0]), p => Uri.UnescapeDataString(p[1].Replace('+', ' ')));
        if (call.Address.AbsolutePath == "/consumers/oauth2/v2.0/devicecode")
        {
            return Json(HttpStatusCode.OK, new
            {
                device_code = Secret("device"), user_code = Secret("user"), verification_uri = "https://www.microsoft.com/link",
                expires_in = 900, interval = 5,
            });
        }

        if (form["grant_type"] == "refresh_token")
        {
            return refreshTokens.Contains(form["refresh_token"]) ? Tokens() : Refuse("invalid_grant");
        }

        return SignInError is { } error ? Refuse(error) : Tokens();

        static HttpResponseMessage Refuse(string error) => Json(HttpStatusCode.BadRequest, new { error, error_description = error });
    }

    private HttpResponseMessage Tokens()
    {
        var access = Secret("access");
        accessTokens[access] = time.GetUtcNow().AddSeconds(3599);
        var claims = Base64Url.EncodeToString(JsonSerializer.SerializeToUtf8Bytes(Claims));
        Secrets.Add(claims);
        return Json(HttpStatusCode.OK, new
        {
            token_type = "Bearer", scope = Scope, expires_in = 3599, access_token = access,
            refresh_token = NewRefreshToken(), id_token = $"e30.{claims}.signature",
        });
    }

    private HttpResponseMessage Graph(Call call)
    {
        if (call.Bearer is null || !accessTokens.TryGetValue(call.Bearer, out var until) || until <= time.GetUtcNow())
        {
            return Error(HttpStatusCode.Unauthorized, "InvalidAuthenticationToken");
        }

        var path = call.Address.AbsolutePath;
        const string approot = "/v1.0/me/drive/special/approot";
        const string items = "/v1.0/me/drive/items/";
        if (call.Method == HttpMethod.Get && path == approot)
        {
            return Refuses
                ? Error(HttpStatusCode.Forbidden, "accessDenied")
                : Json(HttpStatusCode.OK, new
                {
                    id = Root, name = "Squirrel", eTag = "\"root\"", folder = new { }, webUrl = WebUrl, parentReference = new { id = "apps!1", path = "/drive/root:/Apps" },
                });
        }

        if (!path.StartsWith(items, StringComparison.Ordinal)) return Error(HttpStatusCode.BadRequest, "invalidRequest");
        var rest = path[items.Length..];

        var colon = rest.IndexOf(":/", StringComparison.Ordinal);
        if (colon >= 0)
        {
            var parent = Uri.UnescapeDataString(rest[..colon]);
            var tail = rest[(colon + 2)..];
            var write = tail.EndsWith(":/content", StringComparison.Ordinal);
            var name = Uri.UnescapeDataString(write ? tail[..^":/content".Length] : tail);
            if (!IsFolder(parent)) return Gone(parent);
            var there = Entries.FirstOrDefault(e => e.ParentId == parent && e.Name.Equals(name, StringComparison.OrdinalIgnoreCase));
            if (!write) return there is null ? Error(HttpStatusCode.NotFound, "itemNotFound") : Item(HttpStatusCode.OK, there);
            if (call.Method != HttpMethod.Put || !call.Address.Query.Contains("conflictBehavior=fail")) return Error(HttpStatusCode.BadRequest, "invalidRequest");
            if (Refuses) return Error(HttpStatusCode.Forbidden, "accessDenied");
            if (there is not null) return Error(HttpStatusCode.Conflict, "nameAlreadyExists");
            return Full ? Error(HttpStatusCode.InsufficientStorage, "quotaLimitReached") : Item(HttpStatusCode.Created, Add(name, call.Body, parent));
        }

        var slash = rest.IndexOf('/');
        var id = Uri.UnescapeDataString(slash < 0 ? rest : rest[..slash]);
        var action = slash < 0 ? "" : rest[(slash + 1)..];
        if (action == "children")
        {
            if (!IsFolder(id)) return Gone(id);
            if (Refuses) return Error(HttpStatusCode.Forbidden, "accessDenied");
            if (call.Method == HttpMethod.Get) return Children(call, id);
            var name = JsonDocument.Parse(call.Body).RootElement.GetProperty("name").GetString()!;
            return Entries.Any(e => e.ParentId == id && e.Name.Equals(name, StringComparison.OrdinalIgnoreCase))
                ? Error(HttpStatusCode.Conflict, "nameAlreadyExists")
                : Item(HttpStatusCode.Created, Add(name, [], id, true));
        }

        if (Entries.FirstOrDefault(e => e.Id == id) is not { } entry) return Gone(id);
        if (call.IfMatch is not null && call.IfMatch != entry.ETag) return Error(HttpStatusCode.PreconditionFailed, "resourceModified");

        if (call.Method == HttpMethod.Get && action == "") return Item(HttpStatusCode.OK, entry);
        if (call.Method == HttpMethod.Get && action == "content")
        {
            var address = new Uri($"https://{DownloadHost}/personal/{Secret("path")}?tempauth={Secret("download")}");
            downloads[address.AbsoluteUri] = id;
            var redirect = new HttpResponseMessage(HttpStatusCode.Found);
            redirect.Headers.Location = address;
            return redirect;
        }

        if (call.Method == HttpMethod.Put && action == "content")
        {
            if (Full) return Error(HttpStatusCode.InsufficientStorage, "quotaLimitReached");
            Change(id, Encoding.UTF8.GetBytes(call.Body));
            return Item(HttpStatusCode.OK, Entries.Single(e => e.Id == id));
        }

        if (call.Method == HttpMethod.Patch && action == "")
        {
            var name = JsonDocument.Parse(call.Body).RootElement.GetProperty("name").GetString()!;
            if (Entries.Any(e => e.Id != id && e.ParentId == entry.ParentId && e.Name.Equals(name, StringComparison.OrdinalIgnoreCase)))
            {
                return Error(HttpStatusCode.Conflict, "nameAlreadyExists");
            }

            var index = Entries.IndexOf(entry);
            Entries[index] = entry with { Name = name, ETag = $"\"etag-{++numbers}\"", Modified = time.GetUtcNow() };
            return Item(HttpStatusCode.OK, Entries[index]);
        }

        if (call.Method == HttpMethod.Delete && action == "")
        {
            Remove(id);
            return new HttpResponseMessage(HttpStatusCode.NoContent);
        }

        return Error(HttpStatusCode.BadRequest, "invalidRequest");
    }

    private bool IsFolder(string id) => id == Root || Entries.Any(e => e.Id == id && e.IsFolder);

    private HttpResponseMessage Gone(string id) =>
        movedOut.Contains(id) ? Error(HttpStatusCode.Forbidden, "accessDenied") : Error(HttpStatusCode.NotFound, "itemNotFound");

    private HttpResponseMessage Children(Call call, string id)
    {
        var all = Entries.Where(e => e.ParentId == id).ToList();
        var skip = call.Address.Query.Split("$skiptoken=") is [_, var token] ? int.Parse(token) : 0;
        var page = new Dictionary<string, object> { ["value"] = all.Skip(skip).Take(PageSize).Select(Shape).ToList() };
        if (skip + PageSize < all.Count)
        {
            page["@odata.nextLink"] = $"{call.Address.GetLeftPart(UriPartial.Path)}?$skiptoken={skip + PageSize}";
        }

        return Json(HttpStatusCode.OK, page);
    }

    private static object Shape(Entry e) => e.IsFolder
        ? new { id = e.Id, name = e.Name, eTag = e.ETag, parentReference = new { id = e.ParentId }, folder = new { } }
        : new { id = e.Id, name = e.Name, eTag = e.ETag, parentReference = new { id = e.ParentId }, lastModifiedDateTime = e.Modified };

    private static HttpResponseMessage Item(HttpStatusCode status, Entry e) => Json(status, Shape(e));

    private Entry Add(string name, byte[] content, string parentId, bool folder)
    {
        var entry = new Entry($"item!{++numbers}", name, $"\"etag-{numbers}\"", content, parentId, folder, time.GetUtcNow());
        Entries.Add(entry);
        return entry;
    }

    private void Change(string id, byte[] content)
    {
        var index = Entries.FindIndex(e => e.Id == id);
        Entries[index] = Entries[index] with { Content = content, ETag = $"\"etag-{++numbers}\"", Modified = time.GetUtcNow() };
    }

    private string Secret(string kind)
    {
        var random = Guid.NewGuid().ToString("N");
        Secrets.Add(random);
        return $"M.C5_{kind}!{random}";
    }
}
