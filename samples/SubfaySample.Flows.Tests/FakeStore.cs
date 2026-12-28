using Subfay;
using SubfaySample;

namespace SubfaySample.Tests;

/// <summary>A store that "buys" instantly and remembers what was finished.</summary>
internal sealed class FakeStore : IStorePurchases
{
    public List<StorePurchase> Owned { get; } = new();
    public List<StorePurchase> Finished { get; } = new();
    public Guid? LastAccountToken { get; private set; }
    public bool UserCancels { get; set; }

    public Task<IReadOnlyDictionary<string, string>> GetPricesAsync(IEnumerable<string> productIds, CancellationToken cancellationToken = default) =>
        Task.FromResult<IReadOnlyDictionary<string, string>>(productIds.Where(id => id != "missing").ToDictionary(id => id, _ => "₺99,99"));

    public Task<StorePurchase> BuyAsync(OfferingPlanProduct product, Guid? accountToken, CancellationToken cancellationToken = default)
    {
        LastAccountToken = accountToken;
        if (UserCancels) throw new OperationCanceledException("The user closed the purchase sheet.");
        var purchase = new StorePurchase(product.StoreProductId, PurchaseReceipt.Apple($"tx-{product.StoreProductId}"));
        Owned.Add(purchase);
        return Task.FromResult(purchase);
    }

    public Task FinishAsync(StorePurchase purchase, bool isConsumable, CancellationToken cancellationToken = default)
    {
        Finished.Add(purchase);
        return Task.CompletedTask;
    }

    public Task<IReadOnlyList<StorePurchase>> GetPurchasesAsync(CancellationToken cancellationToken = default) => Task.FromResult<IReadOnlyList<StorePurchase>>(Owned.ToList());
}
