using System.Net;
using System.Text;
using System.Text.Json;

namespace Subfay.Tests;

/// <summary>A fake Subfay backend: routes by "METHOD /path", records every request.</summary>
internal sealed class FakeServer : HttpMessageHandler
{
    public sealed record Request(string Method, string PathAndQuery, Dictionary<string, string> Headers, string? Body)
    {
        public JsonElement Json => JsonDocument.Parse(Body ?? "{}").RootElement;
        public string? Header(string name) => Headers.TryGetValue(name.ToLowerInvariant(), out var v) ? v : null;
    }

    private readonly Dictionary<string, Func<Request, HttpResponseMessage>> _routes = new();
    public List<Request> Requests { get; } = new();
    public bool Offline { get; set; }

    public FakeServer On(string method, string path, Func<Request, HttpResponseMessage> handler)
    {
        _routes[$"{method} {path}"] = handler;
        return this;
    }

    public FakeServer On(string method, string path, object data) => On(method, path, _ => Ok(data));

    public IEnumerable<Request> To(string method, string path) =>
        Requests.Where(r => r.Method == method && r.PathAndQuery.Split('?')[0] == path);

    public static HttpResponseMessage Ok(object data) => Json(HttpStatusCode.OK, new { success = true, data });

    public static HttpResponseMessage Error(HttpStatusCode status, string message, string? code = null) =>
        Json(status, new { success = false, error = message, errorCode = code });

    public static HttpResponseMessage Json(HttpStatusCode status, object body) => new(status)
    {
        Content = new StringContent(JsonSerializer.Serialize(body), Encoding.UTF8, "application/json")
    };

    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        if (Offline) throw new HttpRequestException("offline");
        var headers = request.Headers.ToDictionary(h => h.Key.ToLowerInvariant(), h => string.Join(",", h.Value));
        var body = request.Content == null ? null : await request.Content.ReadAsStringAsync(cancellationToken);
        var pathAndQuery = request.RequestUri!.PathAndQuery;
        var req = new Request(request.Method.Method, pathAndQuery, headers, body);
        Requests.Add(req);
        var path = pathAndQuery.Split('?')[0];
        return _routes.TryGetValue($"{request.Method.Method} {path}", out var handler)
            ? handler(req)
            : Error(HttpStatusCode.NotFound, $"No route {request.Method.Method} {path}");
    }
}

internal static class Harness
{
    public const string CustomerId = "3f2c4b8e-1d2a-4c5b-9e7f-0a1b2c3d4e5f";
    public const string Key = "pk_test_abc123";

    public static FakeServer Server(string[]? entitlements = null)
    {
        var server = new FakeServer();
        var tokenCounter = 0;
        server.On("POST", "/customers/identify", req => FakeServer.Ok(new
        {
            customerId = CustomerId,
            externalId = req.Json.GetProperty("externalId").GetString(),
            token = $"tok-{++tokenCounter}",
            expiresAt = DateTime.UtcNow.AddHours(24),
            isNewCustomer = tokenCounter == 1
        }));
        server.On("GET", "/customers/me/entitlements",
            (entitlements ?? new[] { "premium" }).Select(k => new { key = k, isActive = true, expiresAt = DateTime.UtcNow.AddDays(30), source = "purchase" }).ToArray());
        return server;
    }

    public static async Task<Subfay> Configured(FakeServer server, ISubfayStorage? storage = null, Environment env = Environment.Sandbox, string key = Key)
    {
        var sdk = new Subfay();
        await sdk.ConfigureAsync(key, env, new ConfigOptions
        {
            BaseURL = "https://api.test",
            HttpMessageHandler = server,
            Storage = storage ?? new MemoryStorage(),
            MainThreadDispatcher = a => a()
        });
        return sdk;
    }
}
