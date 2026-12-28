namespace SubfaySample;

public class IdentifyPage : FlowPage
{
    public IdentifyPage(SampleFlows flows) : base(flows, "Identify",
        "Pass your own user id after sign-in. Subfay links it to a customer; the same id on another device " +
        "is the same customer. Purchases need a user to be identified first.")
    {
        var userId = Field("Your user id, e.g. user-42");
        Body.Add(userId);
        Body.Add(Action("Identify", () => Flows.IdentifyAsync(userId.Text ?? string.Empty)));
        Body.Add(Action("Current customer", Flows.CurrentCustomerAsync));
        Body.Add(Action("Customer profile", Flows.ProfileAsync));
        Body.Add(Action("Log out", Flows.LogoutAsync));
    }
}
