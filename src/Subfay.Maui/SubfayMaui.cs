using Microsoft.Maui.ApplicationModel;
using Microsoft.Maui.Storage;

namespace Subfay.Maui;

/// <summary>MAUI wiring for the Subfay SDK.</summary>
public static class SubfayMaui
{
    /// <summary>
    /// Options for a MAUI app: the session goes to <see cref="SecureStorage"/> (Keychain /
    /// Android Keystore) and entitlement changes are raised on the UI thread.
    /// </summary>
    public static ConfigOptions CreateOptions(ConfigOptions? options = null)
    {
        options ??= new ConfigOptions();
        options.Storage ??= new MauiSecureStorage();
        options.MainThreadDispatcher ??= MainThread.BeginInvokeOnMainThread;
        return options;
    }

    /// <summary>
    /// Configures <see cref="Subfay.Instance"/> for a MAUI app and starts
    /// <see cref="SubfayStore"/>, so purchases left open by an earlier launch, renewals
    /// and Ask to Buy approvals are settled with Subfay without any app code.
    /// </summary>
    public static async Task ConfigureAsync(string apiKey, Environment environment = Environment.Production, ConfigOptions? options = null)
    {
        // Listen first, so the session restored by ConfigureAsync already counts.
        SubfayStore.Instance.Start();
        await global::Subfay.Subfay.Instance.ConfigureAsync(apiKey, environment, CreateOptions(options)).ConfigureAwait(false);
    }
}

/// <summary>
/// Keeps the Subfay session in the platform's secure store. The session holds a
/// customer token, so it does not belong in plain preferences.
/// </summary>
public sealed class MauiSecureStorage : ISubfayStorage
{
    public Task<string?> GetAsync(string key) => SecureStorage.Default.GetAsync(key);

    public Task SetAsync(string key, string value) => SecureStorage.Default.SetAsync(key, value);

    public Task RemoveAsync(string key)
    {
        SecureStorage.Default.Remove(key);
        return Task.CompletedTask;
    }
}
