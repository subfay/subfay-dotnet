using Subfay;

namespace SubfaySample;

public class PurchasePage : FlowPage
{
    public PurchasePage(SampleFlows flows) : base(flows, "Purchase",
        "Buy: the store sheet opens, Subfay checks the purchase with Apple/Google on its server, and the transaction " +
        "is finished only if it is valid. The Subfay customer id goes to the store as appAccountToken / obfuscatedAccountId.")
    {
        var products = new VerticalStackLayout { Spacing = 6 };
        Body.Add(Heading("Buy a product"));
        Body.Add(Action("Load products", async () =>
        {
            products.Clear();
            var (offering, prices) = await Flows.LoadOfferingAsync();
            foreach (var product in offering?.Plans.SelectMany(p => p.Products) ?? Enumerable.Empty<OfferingPlanProduct>())
            {
                var price = prices.TryGetValue(product.StoreProductId, out var p) ? p : "no store price";
                products.Add(Action($"Buy {product.StoreProductId} ({price})", () => Flows.PurchaseAsync(product)));
            }
        }));
        Body.Add(products);
        Body.Add(new Label { Text = PendingStore.Message, FontSize = 12, TextColor = Colors.Gray });

        // Checking a transaction you already have tests the server side today.
        Body.Add(Heading("Check a transaction"));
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
