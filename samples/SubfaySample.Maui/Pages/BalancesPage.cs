namespace SubfaySample;

public class BalancesPage : FlowPage
{
    public BalancesPage(SampleFlows flows) : base(flows, "Balances",
        "Consumable products (coins, credits) add to a balance on Subfay's server. Spend with Consume; the " +
        "idempotency key names the action, so a retry after a network error does not spend twice.")
    {
        var productId = Field("Product id, e.g. coins", "coins");
        var amount = Field("Amount", "1", Keyboard.Numeric);
        var idempotencyKey = Field("Idempotency key", Guid.NewGuid().ToString("N")[..12]);

        Body.Add(Action("Get balances", Flows.BalancesAsync));
        Body.Add(Heading("Consume"));
        Body.Add(productId);
        Body.Add(amount);
        Body.Add(idempotencyKey);
        Body.Add(Action("Consume", async () =>
        {
            if (!long.TryParse(amount.Text, out var value) || value <= 0)
            {
                Flows.Log.Write(LogKind.Error, "Amount must be a whole number above 0.");
                return;
            }
            await Flows.ConsumeAsync(productId.Text ?? string.Empty, value, idempotencyKey.Text ?? string.Empty);
            idempotencyKey.Text = Guid.NewGuid().ToString("N")[..12];
        }));
    }
}
