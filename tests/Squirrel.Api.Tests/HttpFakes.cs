using System.Collections.Specialized;
using System.Net;
using System.Security.Claims;
using System.Text;
using System.Web;
using Microsoft.Azure.Functions.Worker;
using Microsoft.Azure.Functions.Worker.Http;

namespace Squirrel.Tests;

public sealed class FakeFunctionContext : FunctionContext
{
    public override string InvocationId => "test";
    public override string FunctionId => "test";
    public override TraceContext TraceContext => null!;
    public override BindingContext BindingContext => null!;
    public override RetryContext RetryContext => null!;
    public override IServiceProvider InstanceServices { get; set; } = null!;
    public override FunctionDefinition FunctionDefinition => null!;
    public override IDictionary<object, object> Items { get; set; } = new Dictionary<object, object>();
    public override IInvocationFeatures Features => null!;
}

public sealed class FakeHttpRequestData : HttpRequestData
{
    public FakeHttpRequestData(string method, string url, string? body = null, string? principal = null, params (string Name, string Value)[] headers)
        : base(new FakeFunctionContext())
    {
        Method = method;
        Url = new Uri(url);
        Body = new MemoryStream(Encoding.UTF8.GetBytes(body ?? ""));
        if (!string.IsNullOrEmpty(body))
        {
            Headers.Add("Content-Length", Encoding.UTF8.GetByteCount(body).ToString());
            Headers.Add("Content-Type", "application/json");
        }

        foreach (var (name, value) in headers)
        {
            Headers.Remove(name);
            Headers.Add(name, value);
        }

        if (principal is not null)
        {
            Headers.Add("x-ms-client-principal", principal);
        }
    }

    public override Stream Body { get; }
    public override HttpHeadersCollection Headers { get; } = [];
    public override IReadOnlyCollection<IHttpCookie> Cookies { get; } = [];
    public override Uri Url { get; }
    public override IEnumerable<ClaimsIdentity> Identities { get; } = [];
    public override string Method { get; }
    public override NameValueCollection Query => HttpUtility.ParseQueryString(Url.Query);

    public override HttpResponseData CreateResponse() => new FakeHttpResponseData(FunctionContext);
}

public sealed class FakeHttpResponseData(FunctionContext context) : HttpResponseData(context)
{
    public override HttpStatusCode StatusCode { get; set; }
    public override HttpHeadersCollection Headers { get; set; } = [];
    public override Stream Body { get; set; } = new MemoryStream();
    public override HttpCookies Cookies => throw new NotSupportedException();

    public string ReadBody() => Encoding.UTF8.GetString(((MemoryStream)Body).ToArray());
}
