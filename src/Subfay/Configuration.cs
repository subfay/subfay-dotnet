using System.Text.Json;

namespace Subfay;

public record Configuration(string ApiKey, Environment Environment, ConfigOptions Options);

/// <summary>Options for <see cref="Subfay.ConfigureAsync"/>. Every one has a sensible default.</summary>
public class ConfigOptions
{
    /// <summary>Request timeout in milliseconds. Default 30000.</summary>
    public int Timeout { get; set; } = 30000;

    /// <summary>Overrides the API host, for staging or a local server.</summary>
    public string? BaseURL { get; set; }

    /// <summary>
    /// How long, in milliseconds, cached entitlements are trusted before
    /// <see cref="Subfay.RefreshIfStaleAsync"/> refetches them. Default 5 minutes.
    /// </summary>
    public int StaleAfter { get; set; } = 5 * 60 * 1000;

    /// <summary>Kept for 1.0 compatibility; sets <see cref="StaleAfter"/>.</summary>
    [Obsolete("Use StaleAfter. Entitlements are now always served from cache and refreshed when stale.")]
    public int CacheExpiration
    {
        get => StaleAfter;
        set => StaleAfter = value;
    }

    /// <summary>Kept for 1.0 compatibility. Has no effect; call <see cref="Subfay.RefreshIfStaleAsync"/> from your app's resume handler.</summary>
    [Obsolete("Call Subfay.RefreshIfStaleAsync() from App.OnResume().")]
    public bool AutomaticSync { get; set; } = true;

    public LogLevel LogLevel { get; set; } = LogLevel.Info;

    /// <summary>
    /// Where the session (customer token, identity, last entitlements, device id)
    /// is kept. Defaults to a JSON file under local application data. In MAUI,
    /// <c>Subfay.Maui</c> supplies one backed by SecureStorage.
    /// </summary>
    public ISubfayStorage? Storage { get; set; }

    /// <summary>
    /// Runs UI-facing updates (the <see cref="Subfay.Entitlements"/> collection and
    /// <see cref="Subfay.EntitlementsChanged"/>) on the UI thread. Defaults to the
    /// SynchronizationContext that called ConfigureAsync, so calling it from the
    /// main thread is enough in MAUI.
    /// </summary>
    public Action<Action>? MainThreadDispatcher { get; set; }

    /// <summary>Custom HTTP handler, for tests or your own retry/logging layer.</summary>
    public HttpMessageHandler? HttpMessageHandler { get; set; }
}

public enum Environment
{
    Production,
    Sandbox
}

public static class EnvironmentExtensions
{
    /// <summary>
    /// There is one API host. The backend picks sandbox or production from the API
    /// key (pk_test_ vs pk_live_).
    /// </summary>
    public static string GetBaseURL(this Environment environment) =>
        environment switch
        {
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

/// <summary>Key/value persistence for the SDK's session.</summary>
public interface ISubfayStorage
{
    Task<string?> GetAsync(string key);
    Task SetAsync(string key, string value);
    Task RemoveAsync(string key);
}

/// <summary>
/// Keeps state in memory only. The user is re-identified on every cold start.
/// Useful for tests.
/// </summary>
public sealed class MemoryStorage : ISubfayStorage
{
    private readonly Dictionary<string, string> _store = new();
    private readonly object _gate = new();

    public Task<string?> GetAsync(string key)
    {
        lock (_gate) return Task.FromResult(_store.TryGetValue(key, out var v) ? v : null);
    }

    public Task SetAsync(string key, string value)
    {
        lock (_gate) _store[key] = value;
        return Task.CompletedTask;
    }

    public Task RemoveAsync(string key)
    {
        lock (_gate) _store.Remove(key);
        return Task.CompletedTask;
    }
}

/// <summary>
/// The default store: one JSON file under the user's local application data
/// (the app's private files folder on Android and iOS). Writes are best-effort;
/// failing to persist never breaks the app.
/// </summary>
public sealed class FileStorage : ISubfayStorage
{
    private readonly object _gate = new();
    private readonly string _filePath;
    private Dictionary<string, string>? _cache;

    public FileStorage(string? filePath = null)
    {
        _filePath = filePath ?? Path.Combine(
            System.Environment.GetFolderPath(System.Environment.SpecialFolder.LocalApplicationData),
            "Subfay", "prefs.json");
    }

    public Task<string?> GetAsync(string key)
    {
        lock (_gate) return Task.FromResult(Load().TryGetValue(key, out var v) ? v : null);
    }

    public Task SetAsync(string key, string value)
    {
        lock (_gate)
        {
            Load()[key] = value;
            Persist();
        }
        return Task.CompletedTask;
    }

    public Task RemoveAsync(string key)
    {
        lock (_gate)
        {
            if (Load().Remove(key)) Persist();
        }
        return Task.CompletedTask;
    }

    private Dictionary<string, string> Load()
    {
        if (_cache != null) return _cache;
        try
        {
            _cache = File.Exists(_filePath)
                ? JsonSerializer.Deserialize<Dictionary<string, string>>(File.ReadAllText(_filePath)) ?? new()
                : new();
        }
        catch
        {
            _cache = new();
        }
        return _cache;
    }

    private void Persist()
    {
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(_filePath)!);
            File.WriteAllText(_filePath, JsonSerializer.Serialize(_cache));
        }
        catch
        {
            // Best-effort.
        }
    }
}
