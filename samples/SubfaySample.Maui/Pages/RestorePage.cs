namespace SubfaySample;

public class RestorePage : FlowPage
{
    public RestorePage(SampleFlows flows) : base(flows, "Restore",
        "Reads what the store has for this device's account and sends it to Subfay, which checks each one and " +
        "gives back the entitlements. Put a Restore button on your paywall: stores require it.")
    {
        Body.Add(Action("Restore purchases", async () =>
        {
            var result = await Store.RestoreAsync();
            if (result != null) await Flows.SyncEntitlementsAsync();
        }));
    }
}
