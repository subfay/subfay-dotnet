using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Linq;
using System.Net.Http;
using System.Text.Json;
using System.Threading.Tasks;

namespace InAppPlatform.Sdk;

/// <summary>
/// InApp Platform .NET MAUI SDK
/// Provides seamless entitlement management for cross-platform .NET apps
/// </summary>
public class InAppSDK
{
    private static readonly Lazy<InAppSDK> _instance = new(() => new InAppSDK());
    public static InAppSDK Instance => _instance.Value;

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

    private InAppSDK()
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
        _httpClient.DefaultRequestHeaders.Add("User-Agent", "InAppSDK/MAUI/1.0.0");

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
            throw new InAppException(
                "No customer identified. Call IdentifyAsync() first.",
                InAppExceptionType.AuthenticationError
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
            throw new InAppException(
                "No customer identified",
                InAppExceptionType.AuthenticationError
            );
        }

        return await FetchEntitlementsFromServerAsync(customer);
    }

    // Private methods
    private void EnsureConfigured()
    {
        if (_configuration == null)
        {
            throw new InAppException(
                "SDK not configured. Call ConfigureAsync() first.",
                InAppExceptionType.InvalidConfiguration
            );
        }
    }

    private async Task<IEnumerable<string>> FetchEntitlementsFromServerAsync(Customer customer)
    {
        if (_httpClient == null || _configuration == null)
        {
            throw new InAppException(
                "SDK not properly configured",
                InAppExceptionType.InvalidConfiguration
            );
        }

        var baseURL = _configuration.Options.BaseURL ?? _configuration.Environment.GetBaseURL();
        var url = $"{baseURL}/v1/entitlements/{Uri.EscapeDataString(customer.ExternalId)}";

        Log("Fetching entitlements from server", LogLevel.Debug);

        try
        {
            var response = await _httpClient.GetAsync(url);

            if (!response.IsSuccessStatusCode)
            {
                var errorBody = await response.Content.ReadAsStringAsync();
                throw new InAppException(
                    $"Server error: {errorBody}",
                    InAppExceptionType.ServerError,
                    (int)response.StatusCode
                );
            }

            var jsonString = await response.Content.ReadAsStringAsync();
            var result = JsonSerializer.Deserialize<EntitlementsResponse>(jsonString);

            var entitlements = result?.Data?.Entitlements ?? new List<string>();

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
            throw new InAppException($"Network error: {ex.Message}", InAppExceptionType.NetworkError);
        }
    }

    // Cache management using Preferences
    private async Task SaveCustomerAsync(Customer customer)
    {
        var json = JsonSerializer.Serialize(customer);
        Preferences.Set("inapp_customer", json);
        await Task.CompletedTask;
    }

    private async Task<Customer?> LoadCustomerAsync()
    {
        var json = Preferences.Get("inapp_customer", null);
        if (string.IsNullOrEmpty(json)) return null;
        return await Task.FromResult(JsonSerializer.Deserialize<Customer>(json));
    }

    private async Task SaveEntitlementsAsync(IEnumerable<string> entitlements)
    {
        var json = JsonSerializer.Serialize(entitlements);
        Preferences.Set("inapp_entitlements", json);
        Preferences.Set("inapp_last_sync", DateTime.UtcNow.Ticks);
        await Task.CompletedTask;
    }

    private async Task<IEnumerable<string>?> LoadEntitlementsAsync()
    {
        var json = Preferences.Get("inapp_entitlements", null);
        if (string.IsNullOrEmpty(json)) return null;
        return await Task.FromResult(JsonSerializer.Deserialize<List<string>>(json));
    }

    private async Task<bool> IsCacheExpiredAsync()
    {
        var lastSyncTicks = Preferences.Get("inapp_last_sync", 0L);
        if (lastSyncTicks == 0) return true;

        var lastSync = new DateTime(lastSyncTicks);
        var elapsed = DateTime.UtcNow - lastSync;
        return await Task.FromResult(elapsed.TotalMilliseconds > _configuration!.Options.CacheExpiration);
    }

    private async Task ClearAllAsync()
    {
        Preferences.Remove("inapp_customer");
        Preferences.Remove("inapp_entitlements");
        Preferences.Remove("inapp_last_sync");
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

        System.Diagnostics.Debug.WriteLine($"{prefix} [InAppSDK] {message}");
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
            Environment.Production => "https://api.inappplatform.com",
            Environment.Sandbox => "https://sandbox-api.inappplatform.com",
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
public class InAppException : Exception
{
    public InAppExceptionType Type { get; }
    public int? StatusCode { get; }

    public InAppException(string message, InAppExceptionType type, int? statusCode = null)
        : base(message)
    {
        Type = type;
        StatusCode = statusCode;
    }
}

public enum InAppExceptionType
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
    public EntitlementsData? Data { get; set; }
}

internal class EntitlementsData
{
    public string? CustomerId { get; set; }
    public List<string> Entitlements { get; set; } = new();
}
