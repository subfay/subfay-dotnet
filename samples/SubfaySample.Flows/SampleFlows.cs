using Subfay;
using SubfayClient = Subfay.Subfay;
using SubfayEnvironment = Subfay.Environment;

namespace SubfaySample;

/// <summary>
/// Every Subfay flow the sample shows, one method each. The app's pages call
/// these and show <see cref="Log"/>; copy the body of the one you need.
///
/// The app never decides access itself: Subfay's server checks every purchase
/// with Apple or Google and grants the entitlement; the app reads the answer.
/// </summary>
public sealed class SampleFlows
{
    private readonly Func<ConfigOptions, ConfigOptions> _platformOptions;

    /// <param name="sdk">Usually <c>Subfay.Subfay.Instance</c>.</param>
    /// <param name="store">The StoreKit / Play Billing side.</param>
    /// <param name="log">Where each call and its result goes.</param>
    /// <param name="platformOptions">Adds platform wiring (MAUI: SubfayMaui.CreateOptions).</param>
    public SampleFlows(SubfayClient sdk, IStorePurchases store, FlowLog log, Func<ConfigOptions, ConfigOptions>? platformOptions = null)
    {
        Sdk = sdk;
        Store = store;
        Log = log;
        _platformOptions = platformOptions ?? (o => o);
    }

    public SubfayClient Sdk { get; }
    public IStorePurchases Store { get; }
    public FlowLog Log { get; }

    // 1. Configure ----------------------------------------------------------

    /// <summary>Publishable key only: pk_test_ for Sandbox, pk_live_ for Production. sk_ keys are refused.</summary>
    public async Task<bool> ConfigureAsync(string apiKey, SubfayEnvironment environment, string? baseUrl = null, ConfigOptions? options = null)
    {
        options ??= new ConfigOptions();
        if (!string.IsNullOrWhiteSpace(baseUrl)) options.BaseURL = baseUrl.Trim();
        var shownKey = apiKey.Length > 12 ? apiKey[..12] + "…" : apiKey;
        var ok = await Log.RunAsync($"ConfigureAsync(\"{shownKey}\", {environment})", async () =>
        {
            await Sdk.ConfigureAsync(apiKey.Trim(), environment, _platformOptions(options));
            return new { Sdk.IsConfigured, Sdk.IsStale };
        });
        return ok != null;
    }

    // 2. Identify -----------------------------------------------------------

    /// <summary>Your own user id. The same id on another device is the same customer.</summary>
    public Task<Customer?> IdentifyAsync(string appUserId) =>
        Log.RunAsync($"IdentifyAsync(\"{appUserId}\")", () => Sdk.IdentifyAsync(appUserId.Trim()))!;

    public Task<Customer?> CurrentCustomerAsync() => Log.RunAsync("GetCurrentCustomerAsync()", Sdk.GetCurrentCustomerAsync);

    public Task<CustomerProfile?> ProfileAsync() =>
        Log.RunAsync("GetCustomerProfileAsync(refresh: true)", () => Sdk.GetCustomerProfileAsync(refresh: true))!;

    public Task LogoutAsync() => Log.RunAsync("LogoutAsync()", Sdk.LogoutAsync);

    // 3. Entitlements -------------------------------------------------------

    public Task<bool> HasEntitlementAsync(string key) =>
        Log.RunAsync($"HasEntitlementAsync(\"{key}\")", () => Sdk.HasEntitlementAsync(key.Trim()));

    public Task<IReadOnlyList<EntitlementInfo>?> EntitlementDetailsAsync() =>
        Log.RunAsync("GetEntitlementDetailsAsync()", Sdk.GetEntitlementDetailsAsync)!;

    public Task<IEnumerable<string>?> SyncEntitlementsAsync() =>
        Log.RunAsync("SyncEntitlementsAsync()", () => Sdk.SyncEntitlementsAsync())!;

    // 4. Offering & paywall -------------------------------------------------

    /// <summary>The current offering and the store prices of its products. Null offering: none is current.</summary>
    public async Task<(CurrentOffering? Offering, IReadOnlyDictionary<string, string> Prices)> LoadOfferingAsync()
    {
        var offering = await Log.RunAsync("GetCurrentOfferingAsync()", () => Sdk.GetCurrentOfferingAsync());
        if (offering == null)
        {
            Log.Write(LogKind.Info, "No current offering: mark one as current in the dashboard, or show your own UI.");
            return (null, new Dictionary<string, string>());
        }

        var ids = offering.Plans.SelectMany(p => p.Products).Select(p => p.StoreProductId).Distinct().ToList();
        var prices = await Log.RunAsync("store: GetPricesAsync", () => Store.GetPricesAsync(ids))
                     ?? new Dictionary<string, string>();
        foreach (var id in ids.Where(id => !prices.ContainsKey(id)))
            Log.Write(LogKind.Info, $"The store returned no price for {id}: check the product id and that it is approved for testing.");
        return (offering, prices);
    }

    // 5. Purchase -------------------------------------------------------------

    /// <summary>
    /// The whole purchase: the store sheet, then Subfay checks it with Apple/Google
    /// on the server, then (only if valid) the transaction is finished.
    /// </summary>
    public async Task<bool> PurchaseAsync(OfferingPlanProduct product)
    {
        var customer = await Sdk.GetCurrentCustomerAsync();
        if (customer == null)
        {
            Log.Write(LogKind.Error, "Identify a user first (screen 2).");
            return false;
        }

        var purchase = await Log.RunAsync($"store: BuyAsync({product.StoreProductId})",
            () => Store.BuyAsync(product, Sdk.AccountToken));
        if (purchase == null) return false;

        var result = await Log.RunAsync("ValidatePurchaseAsync(receipt)", () => Sdk.ValidatePurchaseAsync(purchase.Receipt));
        if (result is not { IsValid: true })
        {
            Log.Write(LogKind.Info, "Not finished: the store delivers the transaction again on the next launch.");
            return false;
        }

        var consumable = string.Equals(product.Type, "consumable", StringComparison.OrdinalIgnoreCase);
        await Log.RunAsync("store: FinishAsync", () => Store.FinishAsync(purchase, consumable));
        Log.Write(LogKind.Info, "Entitlements now", (await Sdk.GetEntitlementsAsync()).ToList());
        return true;
    }

    /// <summary>The paywall's purchase handler: buys the plan's first product.</summary>
    public async Task PurchasePlanAsync(OfferingPlan plan)
    {
        var product = plan.Products.FirstOrDefault();
        if (product == null)
        {
            Log.Write(LogKind.Error, $"Plan {plan.Identifier} has no store product.");
            return;
        }
        await PurchaseAsync(product);
    }

    /// <summary>
    /// Checks one transaction you already have (a sandbox purchase made elsewhere)
    /// without the store sheet. Useful until the store side is wired up.
    /// </summary>
    public Task<ValidatePurchaseResult?> ValidateReceiptAsync(PurchaseReceipt receipt) =>
        Log.RunAsync($"ValidatePurchaseAsync({receipt.Platform})", () => Sdk.ValidatePurchaseAsync(receipt))!;

    // 6. Restore --------------------------------------------------------------

    /// <summary>
    /// Sends everything the store has for this account to Subfay. Also how users
    /// coming from RevenueCat or StoreKit 1 keep what they bought.
    /// </summary>
    public async Task<RestoreResult?> RestoreAsync()
    {
        var purchases = await Log.RunAsync("store: GetPurchasesAsync()", () => Store.GetPurchasesAsync());
        if (purchases == null) return null;

        var result = await Log.RunAsync($"RestorePurchasesAsync({purchases.Count} receipt(s))",
            () => Sdk.RestorePurchasesAsync(purchases.Select(p => p.Receipt)));
        if (result != null)
        {
            Log.Write(LogKind.Info, $"{result.ValidCount} of {result.Items.Count} valid", result.Entitlements);
            foreach (var purchase in purchases.Where(p => result.Items.Any(i => i.Receipt == p.Receipt && i.Result?.IsValid == true)))
                await Store.FinishAsync(purchase, isConsumable: false);
        }
        return result;
    }

    // 7. Balances -------------------------------------------------------------

    public Task<IReadOnlyList<ConsumableBalance>?> BalancesAsync() =>
        Log.RunAsync("GetBalancesAsync()", () => Sdk.GetBalancesAsync())!;

    /// <summary>The idempotency key names the action, so a retry does not charge twice.</summary>
    public Task<long> ConsumeAsync(string productId, long amount, string idempotencyKey) =>
        Log.RunAsync($"ConsumeAsync(\"{productId}\", {amount}, \"{idempotencyKey}\")",
            () => Sdk.ConsumeAsync(productId.Trim(), amount, idempotencyKey.Trim()));
}
