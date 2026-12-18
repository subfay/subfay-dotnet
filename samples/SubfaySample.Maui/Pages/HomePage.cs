namespace SubfaySample;

/// <summary>The list of flows. Each opens its own screen; all but Configure wait until the SDK is configured.</summary>
public class HomePage : ContentPage
{
    private readonly SampleFlows _flows;
    private readonly List<Button> _locked = new();
    private readonly Label _status = new() { FontSize = 13, TextColor = Colors.Gray };

    public HomePage(SampleFlows flows)
    {
        _flows = flows;
        Title = "Subfay Sample";

        var list = new VerticalStackLayout { Spacing = 8, Padding = new Thickness(16) };
        list.Add(new Label { Text = "Run each Subfay flow on its own. Start with Configure.", FontSize = 14 });
        list.Add(_status);
        Add(list, "1. Configure", "Publishable key and environment", () => new ConfigurePage(flows), locked: false);
        Add(list, "2. Identify", "Your user id ↔ Subfay customer", () => new IdentifyPage(flows));
        Add(list, "3. Entitlements", "What this user can access", () => new EntitlementsPage(flows));
        Add(list, "4. Paywall", "Current offering, drawn from the dashboard", () => new PaywallPage(flows));
        Add(list, "5. Purchase", "Buy a product, server validates", () => new PurchasePage(flows));
        Add(list, "6. Restore", "Send the store's purchases to Subfay", () => new RestorePage(flows));
        Add(list, "7. Balances", "Consumable balances and consume", () => new BalancesPage(flows));
        Content = new ScrollView { Content = list };
    }

    protected override void OnAppearing()
    {
        base.OnAppearing();
        var configured = _flows.Sdk.IsConfigured;
        foreach (var button in _locked) button.IsEnabled = configured;
        _status.Text = configured ? "Configured." : "Not configured yet.";
    }

    private void Add(Layout list, string title, string subtitle, Func<Page> page, bool locked = true)
    {
        var button = new Button { Text = $"{title}\n{subtitle}", HorizontalOptions = LayoutOptions.Fill, LineBreakMode = LineBreakMode.WordWrap };
        button.Clicked += async (_, _) => await Navigation.PushAsync(page());
        if (locked) _locked.Add(button);
        list.Add(button);
    }
}
