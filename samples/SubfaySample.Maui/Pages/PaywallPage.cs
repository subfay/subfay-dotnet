using Subfay.Maui;

namespace SubfaySample;

public class PaywallPage : FlowPage
{
    public PaywallPage(SampleFlows flows) : base(flows, "Paywall",
        "Loads the current offering and draws the paywall designed in the dashboard. With no handlers set, the " +
        "paywall buys and restores through SubfayStore itself, and Subfay checks every purchase on its server.")
    {
        var paywall = new SubfayPaywallView
        {
            Client = Flows.Sdk,
            HeightRequest = 520,
            FallbackContent = new Label { Text = "No current offering. Mark one as current in the dashboard.", TextColor = Colors.Gray },
        };
        paywall.PurchaseCompleted += (_, outcome) => Flows.Log.Write(outcome.IsSuccess ? LogKind.Ok : LogKind.Info, "Paywall purchase", outcome);
        paywall.RestoreCompleted += (_, result) => Flows.Log.Write(LogKind.Ok, "Paywall restore", result);
        paywall.HandlerFailed += (_, ex) => Flows.Log.Write(LogKind.Error, "Paywall handler failed", ex);
        paywall.Closed += (_, _) => Flows.Log.Write(LogKind.Info, "Paywall closed");

        var prices = new Label { FontSize = 13 };
        Body.Add(Action("Load offering", async () =>
        {
            var (offering, storePrices) = await Flows.LoadOfferingAsync();
            paywall.Offering = offering;
            prices.Text = offering == null ? string.Empty : "Store prices: " + (storePrices.Count == 0
                ? "none (the store returned none of these products; check the product ids)"
                : string.Join(", ", storePrices.Select(p => $"{p.Key} {p.Value}")));
        }));
        Body.Add(prices);
        Body.Add(paywall);
    }
}
