using Subfay;

namespace SubfaySample;

/// <summary>A purchase as the store reported it, with what Subfay needs to check it.</summary>
/// <param name="ProductId">The store product id.</param>
/// <param name="Receipt">The proof Subfay checks with Apple or Google.</param>
/// <param name="Native">The platform object (StoreKit transaction, Play purchase), for finishing it.</param>
public sealed record StorePurchase(string ProductId, PurchaseReceipt Receipt, object? Native = null);

/// <summary>
/// The store side of a purchase: StoreKit 2 on iOS, Play Billing on Android.
/// Subfay only validates; this part talks to the store.
/// </summary>
public interface IStorePurchases
{
    /// <summary>Localized prices, keyed by store product id. A missing id means the store did not return it.</summary>
    Task<IReadOnlyDictionary<string, string>> GetPricesAsync(IEnumerable<string> productIds, CancellationToken cancellationToken = default);

    /// <summary>
    /// Opens the store's purchase sheet. <paramref name="accountToken"/> is the Subfay
    /// customer id: pass it as Apple's appAccountToken / Google's obfuscatedAccountId.
    /// </summary>
    Task<StorePurchase> BuyAsync(OfferingPlanProduct product, Guid? accountToken, CancellationToken cancellationToken = default);

    /// <summary>Finishes (iOS) or acknowledges/consumes (Android). Only after Subfay said valid.</summary>
    Task FinishAsync(StorePurchase purchase, bool isConsumable, CancellationToken cancellationToken = default);

    /// <summary>What the store returns for this device's account, for restore.</summary>
    Task<IReadOnlyList<StorePurchase>> GetPurchasesAsync(CancellationToken cancellationToken = default);
}
