using SubfayEnvironment = Subfay.Environment;

namespace SubfaySample;

public class ConfigurePage : FlowPage
{
    public ConfigurePage(SampleFlows flows) : base(flows, "Configure",
        "Call once at startup with your publishable key (pk_test_ for Sandbox, pk_live_ for Production). " +
        "Secret sk_ keys are refused: they belong on your server only.")
    {
        var key = Field("pk_test_…", SampleSettings.ApiKey);
        var environment = new Picker { Title = "Environment", ItemsSource = Enum.GetNames<SubfayEnvironment>().ToList() };
        environment.SelectedItem = SampleSettings.Environment.ToString();
        var baseUrl = Field("Base URL (empty = Subfay API)", SampleSettings.BaseUrl, Keyboard.Url);

        Body.Add(key);
        Body.Add(environment);
        Body.Add(baseUrl);
        Body.Add(Action("Configure", async () =>
        {
            var env = Enum.Parse<SubfayEnvironment>((string)(environment.SelectedItem ?? nameof(SubfayEnvironment.Sandbox)));
            // Start the store first so purchases left open by an earlier launch are settled
            // once the session is back (this is what SubfayMaui.ConfigureAsync does).
            Store.Start();
            await Flows.ConfigureAsync(key.Text ?? string.Empty, env, baseUrl.Text);
            Flows.Log.Write(LogKind.Info, Store.Store.IsSupported
                ? "Store: ready (StoreKit 2 on iOS, Google Play Billing on Android)."
                : "Store: not available on this platform.");
        }));
    }
}
