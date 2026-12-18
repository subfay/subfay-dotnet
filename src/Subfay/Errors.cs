namespace Subfay;

/// <summary>
/// Every error the SDK raises. <see cref="Type"/> says what went wrong; for API
/// failures <see cref="StatusCode"/> and <see cref="Code"/> carry the server's
/// answer.
/// </summary>
public class SubfayException : Exception
{
    public SubfayExceptionType Type { get; }
    public int? StatusCode { get; }

    /// <summary>The API's machine-readable error code, when it sent one (e.g. INSUFFICIENT_BALANCE).</summary>
    public string? Code { get; }

    /// <summary>Seconds to wait before retrying, from a 429's Retry-After header.</summary>
    public int? RetryAfterSeconds { get; init; }

    public SubfayException(string message, SubfayExceptionType type, int? statusCode = null)
        : this(message, type, statusCode, null, null)
    {
    }

    public SubfayException(string message, SubfayExceptionType type, int? statusCode, string? code, Exception? inner = null)
        : base(message, inner)
    {
        Type = type;
        StatusCode = statusCode;
        Code = code;
    }
}

/// <summary>
/// The kind of failure. Values 0–4 are unchanged from 1.0 so code that switched
/// on them keeps working; later values are new in 1.1.
/// </summary>
public enum SubfayExceptionType
{
    /// <summary>No connection, DNS failure or a dropped response.</summary>
    NetworkError = 0,
    /// <summary>The API key or customer token was rejected (401).</summary>
    AuthenticationError = 1,
    /// <summary>The key is missing, malformed, a secret key, or for the other environment.</summary>
    InvalidConfiguration = 2,
    /// <summary>A 5xx or an answer the SDK could not read.</summary>
    ServerError = 3,
    CacheError = 4,
    /// <summary>The request was refused (403), e.g. a device the customer is not allowed on.</summary>
    AuthorizationError = 5,
    /// <summary>The thing asked for does not exist (404).</summary>
    NotFound = 6,
    /// <summary>The API rejected the request's content (400).</summary>
    ValidationError = 7,
    /// <summary>The request clashed with an earlier one, e.g. a reused idempotency key (409).</summary>
    Conflict = 8,
    /// <summary>Too many requests (429). See <see cref="SubfayException.RetryAfterSeconds"/>.</summary>
    RateLimited = 9,
    /// <summary>A consume asked for more than the balance holds.</summary>
    InsufficientBalance = 10,
    /// <summary>The request did not finish within the configured timeout.</summary>
    Timeout = 11,
    /// <summary>A method was called before <c>ConfigureAsync</c>.</summary>
    NotConfigured = 12,
    /// <summary>A method that needs a customer was called before <c>IdentifyAsync</c>.</summary>
    NotIdentified = 13
}
