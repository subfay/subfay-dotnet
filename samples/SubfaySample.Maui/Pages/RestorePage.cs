namespace SubfaySample;

public class RestorePage : FlowPage
{
    public RestorePage(SampleFlows flows) : base(flows, "Restore",
        "Reads what the store has for this device's account and sends it to Subfay. Put a Restore button on your " +
        "paywall: stores require it. It is also how users moving from another platform keep what they bought.")
    {
        Body.Add(Action("Restore purchases", Flows.RestoreAsync));
    }
}
