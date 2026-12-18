using Subfay.Maui;

namespace SubfaySample;

public static class MauiProgram
{
    public static MauiApp CreateMauiApp()
    {
        var builder = MauiApp.CreateBuilder();
        builder.UseMauiApp<App>();

        var log = new FlowLog(MainThread.BeginInvokeOnMainThread);
        // SubfayMaui.CreateOptions: session in SecureStorage, entitlement events on the UI thread.
        var flows = new SampleFlows(global::Subfay.Subfay.Instance, new PendingStore(), log, o => SubfayMaui.CreateOptions(o));
        builder.Services.AddSingleton(flows);

        return builder.Build();
    }
}
