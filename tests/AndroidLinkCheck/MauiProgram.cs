using Subfay.Maui;

namespace AndroidLinkCheck;

public static class MauiProgram
{
    public static MauiApp CreateMauiApp()
    {
        var builder = MauiApp.CreateBuilder();
        builder.UseMauiApp<App>();
        return builder.Build();
    }
}

public class App : Application
{
    protected override Window CreateWindow(IActivationState? activationState) =>
        // Touch the store so the Play Billing code is kept in the app.
        new(new ContentPage { Content = new Label { Text = SubfayStore.Instance.IsSupported ? "store" : "no store" } });
}
