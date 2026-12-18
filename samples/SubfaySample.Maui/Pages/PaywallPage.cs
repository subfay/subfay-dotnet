using Subfay.Maui;

namespace SubfaySample;

public class PaywallPage : FlowPage
{
    public PaywallPage(SampleFlows flows) : base(flows, "Paywall",
        "Loads the current offering and draws the paywall designed in the dashboard. The paywall does not take payment: " +
        "it hands the chosen plan to your purchase code (screen 5).")
    {
        var paywall = new SubfayPaywallView
        {
            Client = Flows.Sdk,
            HeightRequest = 520,
            PurchaseHandler = Flows.PurchasePlanAsync,
            RestoreHandler = async () => await Flows.RestoreAsync(),
            FallbackContent = new Label { Text = "No current offering. Mark one as current in the dashboard.", TextColor = Colors.Gray },
        };
        paywall.HandlerFailed += (_, ex) => Flows.Log.Write(LogKind.Error, "Paywall handler failed", ex);
        paywall.Closed += (_, _) => Flows.Log.Write(LogKind.Info, "Paywall closed");

        var prices = new Label { FontSize = 13 };
        Body.Add(Action("Load offering", async () =>
        {
            var (offering, storePrices) = await Flows.LoadOfferingAsync();
            paywall.Offering = offering;
            prices.Text = offering == null ? string.Empty : "Store prices: " + (storePrices.Count == 0
                ? "none yet (the store side is not in the .NET SDK yet)"
                : string.Join(", ", storePrices.Select(p => $"{p.Key} {p.Value}")));
        }));
        Body.Add(prices);
        Body.Add(paywall);
    }
}
