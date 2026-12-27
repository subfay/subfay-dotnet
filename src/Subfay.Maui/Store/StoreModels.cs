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

/// <summary>
/// How Google Play moves the user from the subscription they hold onto the new one.
/// Mirrors Play's <c>SubscriptionUpdateParams.ReplacementMode</c>. The App Store
/// handles plan changes inside a subscription group by itself and ignores this.
/// </summary>
public enum ReplacementMode
{
    /// <summary>Switches now; the unused time of the old plan is credited as time on the new one. No extra charge today.</summary>
    WithTimeProration,

    /// <summary>Switches now and charges the price difference for the rest of the period (upgrades only).</summary>
    ChargeProratedPrice,

    /// <summary>Switches now and charges the full price of the new plan; the unused time is credited.</summary>
    ChargeFullPrice,

    /// <summary>Switches now; the new price applies from the next renewal.</summary>
    WithoutProration,

    /// <summary>Keeps the old plan until it renews, then switches.</summary>
    Deferred
}

public enum PlanChangeKind { Automatic, None, Replace }

/// <summary>
/// What a purchase does with a subscription the user already holds.
/// On Google Play, buying another subscription does not end the one the user has:
/// without a replacement both run and both are charged, so an upgrade or downgrade
/// has to name the subscription it replaces. On the App Store this is ignored, since
/// StoreKit moves the user within the subscription group itself.
/// </summary>
public sealed class PlanChange
{
    private PlanChange(PlanChangeKind kind, string? oldProductId, ReplacementMode mode)
    {
        Kind = kind;
        OldProductId = oldProductId;
        Mode = mode;
    }

    public PlanChangeKind Kind { get; }
    public string? OldProductId { get; }
    public ReplacementMode Mode { get; }

    /// <summary>
    /// The default. When the user holds exactly one other Google Play subscription in
    /// this app, it is replaced with <paramref name="mode"/>; with none, the purchase is
    /// a new subscription; with several, the purchase fails and asks for
    /// <see cref="Replace"/> or <see cref="None"/>. Apps that sell independent
    /// subscriptions side by side pass <see cref="None"/>.
    /// </summary>
    public static PlanChange Automatic(ReplacementMode mode = ReplacementMode.WithTimeProration) =>
        new(PlanChangeKind.Automatic, null, mode);

    /// <summary>Buys alongside whatever the user already holds.</summary>
    public static PlanChange None { get; } = new(PlanChangeKind.None, null, ReplacementMode.WithTimeProration);

    /// <summary>Replaces the subscription to <paramref name="oldProductId"/>.</summary>
    public static PlanChange Replace(string oldProductId, ReplacementMode mode = ReplacementMode.WithTimeProration)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(oldProductId);
        return new(PlanChangeKind.Replace, oldProductId.Trim(), mode);
    }
}

/// <summary>The subscription a purchase replaces, by its store id (Google: the purchase token).</summary>
internal sealed record StoreReplacement(string OldTransactionId, ReplacementMode Mode);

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

    /// <summary>Google Play: an owned subscription (as opposed to a one-time product).</summary>
    public bool IsSubscription { get; init; }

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

    /// <summary>
    /// True when a plan change has to name the subscription it replaces (Google Play).
    /// False when the store does it by itself (App Store subscription groups).
    /// </summary>
    bool ReplacesByToken { get; }

    Task<IReadOnlyList<StoreProduct>> GetProductsAsync(IReadOnlyCollection<string> productIds, CancellationToken ct);

    /// <summary>
    /// Shows the purchase sheet. <paramref name="replacing"/> is the subscription this
    /// purchase upgrades or downgrades from, so the store ends it instead of running both.
    /// </summary>
    Task<BridgePurchaseResult> PurchaseAsync(StoreProduct product, Guid accountToken, StoreReplacement? replacing, CancellationToken ct);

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

    public bool ReplacesByToken => false;

    public Task<IReadOnlyList<StoreProduct>> GetProductsAsync(IReadOnlyCollection<string> productIds, CancellationToken ct) =>
        Task.FromResult<IReadOnlyList<StoreProduct>>(Array.Empty<StoreProduct>());

    public Task<BridgePurchaseResult> PurchaseAsync(StoreProduct product, Guid accountToken, StoreReplacement? replacing, CancellationToken ct) =>
        Task.FromResult(new BridgePurchaseResult { Status = BridgePurchaseStatus.Failed, Error = "In-app purchases are only available on iOS and Android." });

    public Task FinishAsync(StoreTransaction transaction, bool consumable, CancellationToken ct) => Task.CompletedTask;

    public Task<IReadOnlyList<StoreTransaction>> GetTransactionsAsync(bool syncWithStore, CancellationToken ct) =>
        Task.FromResult<IReadOnlyList<StoreTransaction>>(Array.Empty<StoreTransaction>());

    public void StartListening(Func<StoreTransaction, Task> onTransaction) { }
}
