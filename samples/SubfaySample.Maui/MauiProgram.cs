using Subfay.Maui;

namespace SubfaySample;

public static class MauiProgram
{
    public static MauiApp CreateMauiApp()
    {
        var builder = MauiApp.CreateBuilder();
        builder.UseMauiApp<App>();

        var log = new FlowLog(MainThread.BeginInvokeOnMainThread);
        var store = new StoreFlows(log);
        // SubfayMaui.CreateOptions: session in SecureStorage, entitlement events on the UI thread.
        var flows = new SampleFlows(global::Subfay.Subfay.Instance, store, log, o => SubfayMaui.CreateOptions(o));
        builder.Services.AddSingleton(store);
        builder.Services.AddSingleton(flows);

        return builder.Build();
    }
}
