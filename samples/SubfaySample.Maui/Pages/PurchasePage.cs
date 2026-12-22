using Subfay;

namespace SubfaySample;

public class PurchasePage : FlowPage
{
    public PurchasePage(SampleFlows flows) : base(flows, "Purchase",
        "Buy: the store sheet opens, Subfay checks the purchase with Apple/Google on its server, and the transaction " +
        "is finished only if it is valid. The Subfay customer id goes to the store as appAccountToken / obfuscatedAccountId.")
    {
        var products = new VerticalStackLayout { Spacing = 6 };
        Body.Add(Heading("Buy a plan"));
        Body.Add(Action("Load plans", async () =>
        {
            products.Clear();
            var (offering, prices) = await Flows.LoadOfferingAsync();
            foreach (var plan in offering?.Plans ?? Enumerable.Empty<OfferingPlan>())
            {
                var price = prices.TryGetValue(plan.StoreProductId, out var p) ? p : "not in this store";
                products.Add(Action($"Buy {plan.Identifier}: {plan.StoreProductId} ({price})", async () =>
                {
                    var outcome = await Store.BuyAsync(plan);
                    if (outcome?.IsSuccess == true)
                        Flows.Log.Write(LogKind.Ok, "Subfay accepted the purchase. Entitlements: " +
                            (outcome.Entitlements.Count == 0 ? "none" : string.Join(", ", outcome.Entitlements)));
                }));
            }
        }));
        Body.Add(products);
        Body.Add(new Label
        {
            Text = "Use a Sandbox tester (iOS) or a license tester on an internal testing track (Android). " +
                   "No real money is charged for those accounts.",
            FontSize = 12,
            TextColor = Colors.Gray,
        });

        // Checking a transaction you already have tests the server side today.
        Body.Add(Heading("Check a transaction you already have"));
        var platform = new Picker { Title = "Store", ItemsSource = new List<string> { "App Store", "Google Play" }, SelectedIndex = 0 };
        var transactionId = Field("App Store transaction id");
        var packageName = Field("Android package name", "com.example.subfay");
        var productId = Field("Google product id");
        var token = Field("Google purchase token");
        void Toggle()
        {
            var apple = platform.SelectedIndex == 0;
            transactionId.IsVisible = apple;
            packageName.IsVisible = productId.IsVisible = token.IsVisible = !apple;
        }
        platform.SelectedIndexChanged += (_, _) => Toggle();
        Toggle();

        Body.Add(platform);
        Body.Add(transactionId);
        Body.Add(packageName);
        Body.Add(productId);
        Body.Add(token);
        Body.Add(Action("Validate", async () =>
        {
            PurchaseReceipt receipt;
            try
            {
                receipt = platform.SelectedIndex == 0
                    ? PurchaseReceipt.Apple(transactionId.Text ?? string.Empty)
                    : PurchaseReceipt.Google(packageName.Text ?? string.Empty, productId.Text ?? string.Empty, token.Text ?? string.Empty);
            }
            catch (ArgumentException ex)
            {
                Flows.Log.Write(LogKind.Error, ex.Message);
                return;
            }
            await Flows.ValidateReceiptAsync(receipt);
        }));
    }
}
