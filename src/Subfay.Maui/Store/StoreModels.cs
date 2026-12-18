namespace Subfay.Maui;

/// <summary>What kind of product the store says it is.</summary>
public enum StoreProductKind
{
    Unknown,
    Subscription,
    NonConsumable,
    Consumable
}

/// <summary>A product as the App Store or Google Play shows it on this device, with its localized price.</summary>
public sealed class StoreProduct
{
    public string Id { get; init; } = string.Empty;
    public string DisplayName { get; init; } = string.Empty;
    public string Description { get; init; } = string.Empty;

    /// <summary>The price as the store formats it for the user, e.g. "₺149,99".</summary>
    public string DisplayPrice { get; init; } = string.Empty;

    public decimal Price { get; init; }
    public string CurrencyCode { get; init; } = string.Empty;
    public StoreProductKind Kind { get; init; }

    /// <summary>ISO 8601 period for subscriptions (P1M, P1Y), else null.</summary>
    public string? SubscriptionPeriod { get; init; }

    /// <summary>Platform object kept for the purchase call.</summary>
    internal object? Native { get; init; }
}

public enum PurchaseStatus
{
    /// <summary>The store charged the user and Subfay accepted the purchase.</summary>
    Purchased,

    /// <summary>
    /// The store charged the user but Subfay could not confirm it yet (offline, server
    /// error, or the receipt was rejected). The purchase stays open in the store and is
    /// sent again on the next launch, so the user does not lose it.
    /// </summary>
    NotConfirmed,

    /// <summary>Waiting on someone else, e.g. Ask to Buy or a cash payment on Google Play. Completes later by itself.</summary>
    Pending,

    /// <summary>The user closed the purchase sheet.</summary>
    Cancelled,

    /// <summary>The store refused or failed; nothing was charged.</summary>
    Failed
}

/// <summary>The result of <see cref="SubfayStore.PurchaseAsync(OfferingPlan, CancellationToken)"/>.</summary>
public sealed class PurchaseOutcome
{
    public PurchaseStatus Status { get; init; }

    /// <summary>True when the purchase went through and Subfay granted it.</summary>
    public bool IsSuccess => Status == PurchaseStatus.Purchased;

    public string? ProductId { get; init; }

    /// <summary>Subfay's verdict, when the purchase reached Subfay.</summary>
    public ValidatePurchaseResult? Validation { get; init; }

    /// <summary>The user's active entitlements after the purchase.</summary>
    public IReadOnlyList<string> Entitlements { get; init; } = Array.Empty<string>();

    /// <summary>A short reason when the purchase did not succeed. For logs, not for users.</summary>
    public string? ErrorMessage { get; init; }

    public override string ToString() => $"{Status} {ProductId} {ErrorMessage}".Trim();
}

/// <summary>A transaction as a platform bridge reports it.</summary>
internal sealed class StoreTransaction
{
    /// <summary>Apple transaction id or Google purchase token.</summary>
    public string Id { get; init; } = string.Empty;
    public string ProductId { get; init; } = string.Empty;
    public PurchaseReceipt Receipt { get; init; } = null!;

    /// <summary>Apple: not finished yet. Google: not acknowledged or consumed yet.</summary>
    public bool NeedsFinish { get; init; }

    public bool IsPending { get; init; }

    /// <summary>Refunded or revoked; never sent as a purchase.</summary>
    public bool IsRevoked { get; init; }

    public object? Native { get; init; }
}

internal enum BridgePurchaseStatus { Purchased, Pending, Cancelled, Failed }

internal sealed class BridgePurchaseResult
{
    public BridgePurchaseStatus Status { get; init; }
    public StoreTransaction? Transaction { get; init; }
    public string? Error { get; init; }
}

/// <summary>The thin platform layer: talks to StoreKit 2 or Play Billing and nothing else.</summary>
internal interface IStoreBridge
{
    bool IsSupported { get; }

    Task<IReadOnlyList<StoreProduct>> GetProductsAsync(IReadOnlyCollection<string> productIds, CancellationToken ct);

    Task<BridgePurchaseResult> PurchaseAsync(StoreProduct product, Guid accountToken, CancellationToken ct);

    /// <summary>Apple: finish. Google: consume (consumables) or acknowledge.</summary>
    Task FinishAsync(StoreTransaction transaction, bool consumable, CancellationToken ct);

    /// <summary>
    /// What the store says this account owns, plus purchases not finished yet.
    /// <paramref name="syncWithStore"/> asks the store to refresh first (it may show a sign-in).
    /// </summary>
    Task<IReadOnlyList<StoreTransaction>> GetTransactionsAsync(bool syncWithStore, CancellationToken ct);

    /// <summary>Starts delivering transactions that happen outside a purchase call (renewals, Ask to Buy approvals, pending payments).</summary>
    void StartListening(Func<StoreTransaction, Task> onTransaction);
}

internal sealed class UnsupportedStoreBridge : IStoreBridge
{
    public bool IsSupported => false;

    public Task<IReadOnlyList<StoreProduct>> GetProductsAsync(IReadOnlyCollection<string> productIds, CancellationToken ct) =>
        Task.FromResult<IReadOnlyList<StoreProduct>>(Array.Empty<StoreProduct>());

    public Task<BridgePurchaseResult> PurchaseAsync(StoreProduct product, Guid accountToken, CancellationToken ct) =>
        Task.FromResult(new BridgePurchaseResult { Status = BridgePurchaseStatus.Failed, Error = "In-app purchases are only available on iOS and Android." });

    public Task FinishAsync(StoreTransaction transaction, bool consumable, CancellationToken ct) => Task.CompletedTask;

    public Task<IReadOnlyList<StoreTransaction>> GetTransactionsAsync(bool syncWithStore, CancellationToken ct) =>
        Task.FromResult<IReadOnlyList<StoreTransaction>>(Array.Empty<StoreTransaction>());

    public void StartListening(Func<StoreTransaction, Task> onTransaction) { }
}
