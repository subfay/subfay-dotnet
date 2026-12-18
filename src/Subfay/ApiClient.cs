using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace Subfay;

/// <summary>
/// The HTTP layer. Every request carries the publishable key: the backend reads the
/// environment (sandbox or production) from it, so customer calls made with only a
/// bearer token would land in production even for a pk_test_ key. Customer calls also
/// carry the customer token, and every call carries the device id the token is bound
/// to.
/// </summary>
internal sealed class ApiClient : IDisposable
{
    internal static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNameCaseInsensitive = true,
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull
    };

    private readonly HttpClient _http;
    private readonly string _baseUrl;
    private readonly string _apiKey;
    private readonly bool _ownsHttp;

    public string? Token { get; set; }
    public string? DeviceId { get; set; }

    public ApiClient(string apiKey, string baseUrl, TimeSpan timeout, HttpMessageHandler? handler)
    {
        _apiKey = apiKey;
        _baseUrl = baseUrl.TrimEnd('/');
        _http = handler == null ? new HttpClient() : new HttpClient(handler, disposeHandler: false);
        _http.Timeout = timeout;
        _http.DefaultRequestHeaders.UserAgent.Add(new ProductInfoHeaderValue("Subfay-dotnet", Subfay.Version));
        _http.DefaultRequestHeaders.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
        _ownsHttp = true;
    }

    public Task<T> GetAsync<T>(string path, bool customer, CancellationToken ct) =>
        SendAsync<T>(HttpMethod.Get, path, null, customer, ct);

    public Task<T> PostAsync<T>(string path, object? body, bool customer, CancellationToken ct) =>
        SendAsync<T>(HttpMethod.Post, path, body, customer, ct);

    public Task<T> PatchAsync<T>(string path, object? body, bool customer, CancellationToken ct) =>
        SendAsync<T>(HttpMethod.Patch, path, body, customer, ct);

    public async Task<T> SendAsync<T>(HttpMethod method, string path, object? body, bool customer, CancellationToken ct)
    {
        if (customer && string.IsNullOrEmpty(Token))
        {
            throw new SubfayException("Not identified. Call IdentifyAsync() first.", SubfayExceptionType.NotIdentified);
        }

        using var request = new HttpRequestMessage(method, _baseUrl + path);
        request.Headers.Add("X-API-Key", _apiKey);
        if (!string.IsNullOrEmpty(DeviceId))
        {
            request.Headers.Add("X-Device-Id", DeviceId);
        }
        if (customer)
        {
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", Token);
        }
        if (body != null)
        {
            request.Content = new StringContent(JsonSerializer.Serialize(body, JsonOptions), Encoding.UTF8, "application/json");
        }

        HttpResponseMessage response;
        try
        {
            response = await _http.SendAsync(request, ct).ConfigureAwait(false);
        }
        catch (TaskCanceledException ex) when (!ct.IsCancellationRequested)
        {
            throw new SubfayException("Request timed out.", SubfayExceptionType.Timeout, null, "TIMEOUT", ex);
        }
        catch (HttpRequestException ex)
        {
            throw new SubfayException($"Network error: {ex.Message}", SubfayExceptionType.NetworkError, null, "NETWORK_ERROR", ex);
        }

        using (response)
        {
            string text;
            try
            {
                text = await response.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is HttpRequestException or IOException)
            {
                throw new SubfayException($"Network error: {ex.Message}", SubfayExceptionType.NetworkError, null, "NETWORK_ERROR", ex);
            }

            Envelope? envelope = null;
            JsonElement root = default;
            if (!string.IsNullOrWhiteSpace(text))
            {
                try
                {
                    root = JsonSerializer.Deserialize<JsonElement>(text, JsonOptions);
                    if (root.ValueKind == JsonValueKind.Object)
                    {
                        envelope = root.Deserialize<Envelope>(JsonOptions);
                    }
                }
                catch (JsonException) when (!response.IsSuccessStatusCode)
                {
                    // An HTML error page from a proxy; fall through to the status code.
                }
                catch (JsonException ex)
                {
                    throw new SubfayException($"Unexpected response from server: {ex.Message}", SubfayExceptionType.ServerError, (int)response.StatusCode, null, ex);
                }
            }

            if (!response.IsSuccessStatusCode)
            {
                throw ToException(response, envelope);
            }

            try
            {
                // { success, data } envelope; otherwise the body is the payload.
                var payload = envelope != null && root.TryGetPropertyCaseInsensitive("data", out var data) ? data : root;
                if (payload.ValueKind is JsonValueKind.Undefined or JsonValueKind.Null)
                {
                    return default!;
                }
                return payload.Deserialize<T>(JsonOptions)!;
            }
            catch (JsonException ex)
            {
                throw new SubfayException($"Unexpected response from server: {ex.Message}", SubfayExceptionType.ServerError, (int)response.StatusCode, null, ex);
            }
        }
    }

    private static SubfayException ToException(HttpResponseMessage response, Envelope? envelope)
    {
        var status = (int)response.StatusCode;
        var message = envelope?.Error ?? envelope?.Message ?? $"Request failed with status {status}.";
        var code = envelope?.ErrorCode;

        var type = response.StatusCode switch
        {
            HttpStatusCode.BadRequest when code == "INSUFFICIENT_BALANCE" || message.Contains("Insufficient balance", StringComparison.OrdinalIgnoreCase)
                => SubfayExceptionType.InsufficientBalance,
            HttpStatusCode.BadRequest => SubfayExceptionType.ValidationError,
            HttpStatusCode.Unauthorized => SubfayExceptionType.AuthenticationError,
            HttpStatusCode.Forbidden => SubfayExceptionType.AuthorizationError,
            HttpStatusCode.NotFound => SubfayExceptionType.NotFound,
            HttpStatusCode.Conflict => SubfayExceptionType.Conflict,
            HttpStatusCode.TooManyRequests => SubfayExceptionType.RateLimited,
            _ => SubfayExceptionType.ServerError
        };

        int? retryAfter = null;
        if (response.Headers.RetryAfter?.Delta is { } delta) retryAfter = (int)delta.TotalSeconds;

        return new SubfayException(message, type, status, code) { RetryAfterSeconds = retryAfter };
    }

    public void Dispose()
    {
        if (_ownsHttp) _http.Dispose();
    }

    private sealed class Envelope
    {
        public bool? Success { get; set; }
        public string? Error { get; set; }
        public string? Message { get; set; }
        public string? ErrorCode { get; set; }
    }
}

internal static class JsonElementExtensions
{
    public static bool TryGetPropertyCaseInsensitive(this JsonElement element, string name, out JsonElement value)
    {
        if (element.ValueKind == JsonValueKind.Object)
        {
            foreach (var property in element.EnumerateObject())
            {
                if (string.Equals(property.Name, name, StringComparison.OrdinalIgnoreCase))
                {
                    value = property.Value;
                    return true;
                }
            }
        }
        value = default;
        return false;
    }
}
