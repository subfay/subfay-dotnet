namespace SubfaySample;

public class EntitlementsPage : FlowPage
{
    public EntitlementsPage(SampleFlows flows) : base(flows, "Entitlements",
        "Subfay's server decides what the user can access after checking each purchase with Apple or Google. " +
        "The app only reads the answer; it never grants access itself.")
    {
        var key = Field("Entitlement key, e.g. premium", "premium");
        var live = new Label { FontSize = 13 };
        void Show() => live.Text = "Active now: " + (Flows.Sdk.Entitlements.Count == 0 ? "none" : string.Join(", ", Flows.Sdk.Entitlements));
        Flows.Sdk.EntitlementsChanged += (_, _) => MainThread.BeginInvokeOnMainThread(Show);
        Show();

        Body.Add(live);
        Body.Add(key);
        Body.Add(Action("Has entitlement?", () => Flows.HasEntitlementAsync(key.Text ?? string.Empty)));
        Body.Add(Action("Entitlement details", Flows.EntitlementDetailsAsync));
        Body.Add(Action("Sync from server", Flows.SyncEntitlementsAsync));
    }
}
