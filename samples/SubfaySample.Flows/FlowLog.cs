using System.Collections.ObjectModel;
using System.Text.Json;

namespace SubfaySample;

public enum LogKind { Call, Ok, Error, Info }

/// <summary>One line of the on-screen log: what was called and what came back.</summary>
public sealed record LogLine(DateTime At, LogKind Kind, string Text)
{
    public override string ToString() => $"{At:HH:mm:ss} {Text}";
}

/// <summary>
/// The log every flow writes to. Each SDK call is logged with its name, its
/// result as JSON and any error, so the sample shows exactly what happened.
/// </summary>
public sealed class FlowLog
{
    private static readonly JsonSerializerOptions Json = new() { WriteIndented = true };
    private readonly Action<Action> _dispatch;

    /// <param name="dispatch">Runs a change on the UI thread (MAUI: MainThread.BeginInvokeOnMainThread).</param>
    public FlowLog(Action<Action>? dispatch = null) => _dispatch = dispatch ?? (a => a());

    /// <summary>Newest first.</summary>
    public ObservableCollection<LogLine> Lines { get; } = new();

    public void Write(LogKind kind, string text, object? data = null)
    {
        var body = data == null ? text : $"{text}\n{Format(data)}";
        _dispatch(() => Lines.Insert(0, new LogLine(DateTime.Now, kind, body)));
    }

    public void Clear() => _dispatch(Lines.Clear);

    /// <summary>Runs one call; logs it and returns default on failure instead of throwing.</summary>
    public async Task<T?> RunAsync<T>(string label, Func<Task<T>> call)
    {
        Write(LogKind.Call, $"→ {label}");
        try
        {
            var result = await call();
            Write(LogKind.Ok, $"✓ {label}", result);
            return result;
        }
        catch (Exception ex)
        {
            Write(LogKind.Error, $"✗ {label}", ex);
            return default;
        }
    }

    public Task RunAsync(string label, Func<Task> call) =>
        RunAsync<string>(label, async () => { await call(); return "done"; });

    private static string Format(object data)
    {
        if (data is Exception ex) return $"{ex.GetType().Name}: {ex.Message}";
        if (data is string s) return s;
        try { return JsonSerializer.Serialize(data, data.GetType(), Json); }
        catch { return data.ToString() ?? string.Empty; }
    }
}
