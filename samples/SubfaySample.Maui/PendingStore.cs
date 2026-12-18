using Subfay;

namespace SubfaySample;

/// <summary>
/// The store side until the Subfay .NET SDK ships its own StoreKit 2 / Play Billing
/// purchase. Prices come back empty, and buying or reading store purchases says
/// that it is not available yet. Every other screen works now; the Purchase
/// screen can also check a sandbox transaction id you already have.
///
/// When the SDK's native purchase is released, replace this class with the SDK's
/// store (one line in MauiProgram) and the Paywall, Purchase and Restore screens
/// start using the real store sheet.
/// </summary>
public sealed class PendingStore : IStorePurchases
{
    public const string Message =
        "Buying through the store is not in the Subfay .NET SDK yet (StoreKit 2 / Play Billing support is coming). " +
        "Use \"Check a transaction\" on this screen with a sandbox purchase for now.";

    public Task<IReadOnlyDictionary<string, string>> GetPricesAsync(IEnumerable<string> productIds, CancellationToken cancellationToken = default) =>
        Task.FromResult<IReadOnlyDictionary<string, string>>(new Dictionary<string, string>());

    public Task<StorePurchase> BuyAsync(OfferingPlanProduct product, Guid? accountToken, CancellationToken cancellationToken = default) =>
        throw new NotSupportedException(Message);

    public Task FinishAsync(StorePurchase purchase, bool isConsumable, CancellationToken cancellationToken = default) =>
        Task.CompletedTask;

    public Task<IReadOnlyList<StorePurchase>> GetPurchasesAsync(CancellationToken cancellationToken = default) =>
        throw new NotSupportedException(Message);
}
