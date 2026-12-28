using Subfay;
using Subfay.Maui;

namespace SubfaySample;

/// <summary>
/// The store side of the sample, using the SDK's own <see cref="SubfayStore"/>:
/// StoreKit 2 on iOS, Google Play Billing on Android. Each purchase is checked by
/// Subfay's server first; the store transaction is finished or acknowledged only
/// after Subfay accepted it, so the app never grants access on its own.
/// </summary>
public sealed class StoreFlows : IStorePurchases
{
    private readonly FlowLog _log;

    public StoreFlows(FlowLog log)
    {
        _log = log;
        // Renewals, Ask to Buy approvals and purchases left open by an earlier launch.
        SubfayStore.Instance.PurchaseUpdated += (_, outcome) =>
            _log.Write(outcome.IsSuccess ? LogKind.Ok : LogKind.Info, "Store update (PurchaseUpdated)", outcome);
    }

    public SubfayStore Store => SubfayStore.Instance;

    /// <summary>Call before ConfigureAsync, as SubfayMaui.ConfigureAsync does.</summary>
    public void Start() => Store.Start();

    public Task<IReadOnlyList<StoreProduct>?> ProductsAsync(IEnumerable<string> productIds) =>
        _log.RunAsync("SubfayStore.GetProductsAsync(…)", () => Store.GetProductsAsync(productIds));

    public Task<PurchaseOutcome?> BuyAsync(OfferingPlan plan) =>
        _log.RunAsync($"SubfayStore.PurchaseAsync(plan \"{plan.Identifier}\")", () => Store.PurchaseAsync(plan));

    public Task<RestoreResult?> RestoreAsync() =>
        _log.RunAsync("SubfayStore.RestorePurchasesAsync()", () => Store.RestorePurchasesAsync());

    // IStorePurchases: SampleFlows reads store prices through this to show them next to the offering.
    public async Task<IReadOnlyDictionary<string, string>> GetPricesAsync(IEnumerable<string> productIds, CancellationToken cancellationToken = default)
    {
        var products = await Store.GetProductsAsync(productIds, cancellationToken);
        return products.ToDictionary(p => p.Id, p => p.DisplayPrice);
    }

    // Buying and restoring go through SubfayStore above, which also validates and finishes.
    public Task<StorePurchase> BuyAsync(OfferingPlanProduct product, Guid? accountToken, CancellationToken cancellationToken = default) =>
        throw new NotSupportedException("Use StoreFlows.BuyAsync(plan): SubfayStore buys, validates and finishes in one call.");

    public Task FinishAsync(StorePurchase purchase, bool isConsumable, CancellationToken cancellationToken = default) => Task.CompletedTask;

    public Task<IReadOnlyList<StorePurchase>> GetPurchasesAsync(CancellationToken cancellationToken = default) =>
        throw new NotSupportedException("Use StoreFlows.RestoreAsync(): SubfayStore reads the store and restores with Subfay.");
}
