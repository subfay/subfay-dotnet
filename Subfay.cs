using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Linq;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Text.Json;
using System.Threading.Tasks;

namespace Subfay;

/// <summary>
/// Subfay .NET MAUI SDK
/// Provides seamless entitlement management for cross-platform .NET apps
/// </summary>
public class Subfay
{
    private const string SdkVersion = "1.0.1";

    // The API answers in camelCase ("success", "data"); System.Text.Json is
    // case-sensitive by default, so without this nothing was ever read.
    private static readonly JsonSerializerOptions ApiJsonOptions = new()
    {
        PropertyNameCaseInsensitive = true
    };

    private static readonly Lazy<Subfay> _instance = new(() => new Subfay());
    public static Subfay Instance => _instance.Value;

    private Configuration? _configuration;
    private HttpClient? _httpClient;
    private Customer? _currentCustomer;
    private readonly ObservableCollection<string> _entitlements = new();

    /// <summary>
    /// Observable collection of entitlements (MVVM-friendly)
    /// </summary>
    public ReadOnlyObservableCollection<string> Entitlements { get; }

    /// <summary>
    /// Event fired when entitlements change
    /// </summary>
    public event EventHandler<EntitlementsChangedEventArgs>? EntitlementsChanged;

    private Subfay()
    {
        Entitlements = new ReadOnlyObservableCollection<string>(_entitlements);
    }

    /// <summary>
    /// Configure the SDK
    /// </summary>
    public async Task ConfigureAsync(
        string apiKey,
        Environment environment = Environment.Production,
        ConfigOptions? options = null)
    {
        options ??= new ConfigOptions();

        _configuration = new Configuration(apiKey, environment, options);

        _httpClient = new HttpClient
        {
            Timeout = TimeSpan.FromMilliseconds(options.Timeout)
        };
        _httpClient.DefaultRequestHeaders.Add("X-API-Key", apiKey);
        // "Subfay/MAUI/1.0.0" is not a valid User-Agent product token (the version
        // may not contain '/'), so HttpHeaders.Add threw FormatException and
        // ConfigureAsync failed on every call.
        _httpClient.DefaultRequestHeaders.UserAgent.Add(new ProductInfoHeaderValue("Subfay-dotnet", SdkVersion));

        Log("SDK configured for " + environment, LogLevel.Info);

        await Task.CompletedTask;
    }

    /// <summary>
    /// Identify the current user
    /// </summary>
    public async Task<Customer> IdentifyAsync(string externalUserId)
    {
        EnsureConfigured();

        Log($"Identifying user: {externalUserId}", LogLevel.Debug);

        var customer = new Customer
        {
            Id = Guid.NewGuid().ToString(),
            ExternalId = externalUserId
        };

        _currentCustomer = customer;
        await SaveCustomerAsync(customer);

        // Fetch entitlements after identification
        await SyncEntitlementsAsync();

        return customer;
    }

    /// <summary>
    /// Get current customer
    /// </summary>
    public async Task<Customer?> GetCurrentCustomerAsync()
    {
        return _currentCustomer ?? await LoadCustomerAsync();
    }

    /// <summary>
    /// Logout current user
    /// </summary>
    public async Task LogoutAsync()
    {
        _currentCustomer = null;
        await ClearAllAsync();
        _entitlements.Clear();
        Log("User logged out", LogLevel.Info);
    }

    /// <summary>
    /// Get all entitlements
    /// </summary>
    public async Task<IEnumerable<string>> GetEntitlementsAsync()
    {
        EnsureConfigured();

        var customer = await GetCurrentCustomerAsync();
        if (customer == null)
        {
            throw new SubfayException(
                "No customer identified. Call IdentifyAsync() first.",
                SubfayExceptionType.AuthenticationError
            );
        }

        // Try cache first
        var cached = await LoadEntitlementsAsync();
        if (cached != null && !await IsCacheExpiredAsync())
        {
            Log("Entitlements loaded from cache", LogLevel.Debug);
            return cached;
        }

        // Fetch from server
        return await FetchEntitlementsFromServerAsync(customer);
    }

    /// <summary>
    /// Check if user has entitlement
    /// </summary>
    public async Task<bool> HasEntitlementAsync(string key)
    {
        var entitlements = await GetEntitlementsAsync();
        return entitlements.Contains(key);
    }

    /// <summary>
    /// Manually sync entitlements
    /// </summary>
    public async Task<IEnumerable<string>> SyncEntitlementsAsync()
    {
        EnsureConfigured();

        var customer = await GetCurrentCustomerAsync();
        if (customer == null)
        {
            throw new SubfayException(
                "No customer identified",
                SubfayExceptionType.AuthenticationError
            );
        }

        return await FetchEntitlementsFromServerAsync(customer);
    }

    // Private methods
    private void EnsureConfigured()
    {
        if (_configuration == null)
        {
            throw new SubfayException(
                "SDK not configured. Call ConfigureAsync() first.",
                SubfayExceptionType.InvalidConfiguration
            );
        }
    }

    private async Task<IEnumerable<string>> FetchEntitlementsFromServerAsync(Customer customer)
    {
        if (_httpClient == null || _configuration == null)
        {
            throw new SubfayException(
                "SDK not properly configured",
                SubfayExceptionType.InvalidConfiguration
            );
        }

        var baseURL = _configuration.Options.BaseURL ?? _configuration.Environment.GetBaseURL();
        // The backend serves this at /iap/entitlements/{appUserId} (IapController);
        // /entitlements/{id} does not exist and always returned 404.
        var url = $"{baseURL.TrimEnd('/')}/iap/entitlements/{Uri.EscapeDataString(customer.ExternalId)}";

        Log("Fetching entitlements from server", LogLevel.Debug);

        try
        {
            var response = await _httpClient.GetAsync(url);

            if (!response.IsSuccessStatusCode)
            {
                var errorBody = await response.Content.ReadAsStringAsync();
                throw new SubfayException(
                    $"Server error: {errorBody}",
                    SubfayExceptionType.ServerError,
                    (int)response.StatusCode
                );
            }

            var jsonString = await response.Content.ReadAsStringAsync();
            var result = JsonSerializer.Deserialize<EntitlementsResponse>(jsonString, ApiJsonOptions);

            // data is a list of { key, activeFrom, activeUntil, isActive }, not
            // { customerId, entitlements: [...] } as this used to expect.
            var entitlements = (result?.Data ?? new List<EntitlementItem>())
                .Where(e => e.IsActive && !string.IsNullOrEmpty(e.Key))
                .Select(e => e.Key)
                .Distinct()
                .ToList();

            // Update cache
            await SaveEntitlementsAsync(entitlements);

            // Update observable collection
            _entitlements.Clear();
            foreach (var entitlement in entitlements)
            {
                _entitlements.Add(entitlement);
            }

            // Raise event
            EntitlementsChanged?.Invoke(this, new EntitlementsChangedEventArgs(entitlements));

            Log($"Entitlements updated: {string.Join(", ", entitlements)}", LogLevel.Info);

            return entitlements;
        }
        catch (HttpRequestException ex)
        {
            throw new SubfayException($"Network error: {ex.Message}", SubfayExceptionType.NetworkError);
        }
        catch (TaskCanceledException ex)
        {
            // HttpClient reports its own timeout as a cancellation.
            throw new SubfayException($"Request timed out: {ex.Message}", SubfayExceptionType.NetworkError);
        }
        catch (JsonException ex)
        {
            throw new SubfayException($"Unexpected response from server: {ex.Message}", SubfayExceptionType.ServerError);
        }
    }

    // Cache management using Preferences
    private async Task SaveCustomerAsync(Customer customer)
    {
        var json = JsonSerializer.Serialize(customer);
        Preferences.Set("subfay_customer", json);
        await Task.CompletedTask;
    }

    private async Task<Customer?> LoadCustomerAsync()
    {
        var json = Preferences.Get("subfay_customer", null);
        if (string.IsNullOrEmpty(json)) return null;
        return await Task.FromResult(JsonSerializer.Deserialize<Customer>(json));
    }

    private async Task SaveEntitlementsAsync(IEnumerable<string> entitlements)
    {
        var json = JsonSerializer.Serialize(entitlements);
        Preferences.Set("subfay_entitlements", json);
        Preferences.Set("subfay_last_sync", DateTime.UtcNow.Ticks);
        await Task.CompletedTask;
    }

    private async Task<IEnumerable<string>?> LoadEntitlementsAsync()
    {
        var json = Preferences.Get("subfay_entitlements", null);
        if (string.IsNullOrEmpty(json)) return null;
        return await Task.FromResult(JsonSerializer.Deserialize<List<string>>(json));
    }

    private async Task<bool> IsCacheExpiredAsync()
    {
        var lastSyncTicks = Preferences.Get("subfay_last_sync", 0L);
        if (lastSyncTicks == 0) return true;

        var lastSync = new DateTime(lastSyncTicks);
        var elapsed = DateTime.UtcNow - lastSync;
        return await Task.FromResult(elapsed.TotalMilliseconds > _configuration!.Options.CacheExpiration);
    }

    private async Task ClearAllAsync()
    {
        Preferences.Remove("subfay_customer");
        Preferences.Remove("subfay_entitlements");
        Preferences.Remove("subfay_last_sync");
        await Task.CompletedTask;
    }

    private void Log(string message, LogLevel level)
    {
        if (_configuration == null) return;
        if (level < _configuration.Options.LogLevel) return;

        var prefix = level switch
        {
            LogLevel.Verbose => "💬",
            LogLevel.Debug => "🔍",
            LogLevel.Info => "ℹ️",
            LogLevel.Warning => "⚠️",
            LogLevel.Error => "❌",
            _ => ""
        };

        System.Diagnostics.Debug.WriteLine($"{prefix} [Subfay] {message}");
    }
}

// Models
public class Customer
{
    public string Id { get; set; } = string.Empty;
    public string ExternalId { get; set; } = string.Empty;
    public string? Email { get; set; }
    public string? DisplayName { get; set; }
}

public record Configuration(string ApiKey, Environment Environment, ConfigOptions Options);

public class ConfigOptions
{
    public int CacheExpiration { get; set; } = 3600000; // 1 hour
    public bool AutomaticSync { get; set; } = true;
    public LogLevel LogLevel { get; set; } = LogLevel.Info;
    public int Timeout { get; set; } = 30000;
    public string? BaseURL { get; set; }
}

public enum Environment
{
    Production,
    Sandbox
}

public static class EnvironmentExtensions
{
    public static string GetBaseURL(this Environment environment) =>
        environment switch
        {
            // There is one API host. The backend picks sandbox or production from
            // the API key (sk_test_/pk_test_ vs live keys); sandbox-api.subfay.com
            // is not served and every sandbox call failed to resolve.
            Environment.Production => "https://api.subfay.com",
            Environment.Sandbox => "https://api.subfay.com",
            _ => throw new ArgumentOutOfRangeException(nameof(environment))
        };
}

public enum LogLevel
{
    Verbose,
    Debug,
    Info,
    Warning,
    Error,
    None
}

// Exception
public class SubfayException : Exception
{
    public SubfayExceptionType Type { get; }
    public int? StatusCode { get; }

    public SubfayException(string message, SubfayExceptionType type, int? statusCode = null)
        : base(message)
    {
        Type = type;
        StatusCode = statusCode;
    }
}

public enum SubfayExceptionType
{
    NetworkError,
    AuthenticationError,
    InvalidConfiguration,
    ServerError,
    CacheError
}

// Event args
public class EntitlementsChangedEventArgs : EventArgs
{
    public IEnumerable<string> Entitlements { get; }

    public EntitlementsChangedEventArgs(IEnumerable<string> entitlements)
    {
        Entitlements = entitlements;
    }
}

// API Response models
internal class EntitlementsResponse
{
    public bool Success { get; set; }
    public List<EntitlementItem>? Data { get; set; }
    public string? Error { get; set; }
}

internal class EntitlementItem
{
    public string Key { get; set; } = string.Empty;
    public DateTime ActiveFrom { get; set; }
    public DateTime? ActiveUntil { get; set; }
    public bool IsActive { get; set; }
}

/// <summary>
/// Minimal cross-platform key/value store for the SDK's local cache, persisted
/// as JSON under the user's local application data. Replaces MAUI Preferences so
/// the SDK stays a plain .NET library usable outside MAUI.
/// </summary>
internal static class Preferences
{
    private static readonly object Gate = new();
    private static readonly string FilePath = Path.Combine(
        System.Environment.GetFolderPath(System.Environment.SpecialFolder.LocalApplicationData),
        "Subfay", "prefs.json");
    private static Dictionary<string, string>? _cache;

    private static Dictionary<string, string> Load()
    {
        if (_cache != null) return _cache;
        try
        {
            _cache = File.Exists(FilePath)
                ? JsonSerializer.Deserialize<Dictionary<string, string>>(File.ReadAllText(FilePath)) ?? new()
                : new();
        }
        catch
        {
            _cache = new();
        }
        return _cache;
    }

    private static void Persist()
    {
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(FilePath)!);
            File.WriteAllText(FilePath, JsonSerializer.Serialize(_cache));
        }
        catch
        {
            // Cache persistence is best-effort; failing to write must not break the app.
        }
    }

    public static void Set(string key, string value)
    {
        lock (Gate) { Load()[key] = value; Persist(); }
    }

    public static void Set(string key, long value)
    {
        lock (Gate) { Load()[key] = value.ToString(); Persist(); }
    }

    public static string? Get(string key, string? defaultValue)
    {
        lock (Gate) { return Load().TryGetValue(key, out var v) ? v : defaultValue; }
    }

    public static long Get(string key, long defaultValue)
    {
        lock (Gate) { return Load().TryGetValue(key, out var v) && long.TryParse(v, out var l) ? l : defaultValue; }
    }

    public static void Remove(string key)
    {
        lock (Gate) { if (Load().Remove(key)) Persist(); }
    }
}
