using System.Collections.Concurrent;

namespace Subfay.Maui;

/// <summary>
/// Buys through the App Store (StoreKit 2) or Google Play (Play Billing) and settles
/// every purchase with Subfay. The app only says what to buy; opening the store
/// sheet, sending the receipt, finishing or acknowledging the transaction, retrying
/// what was interrupted and restoring are done here.
/// </summary>
/// <remarks>
/// Access is never decided on the device. A purchase counts only after the Subfay
/// server has checked it with Apple or Google; the store transaction is closed only
/// after that, so a purchase that could not be confirmed is sent again on the next
/// launch instead of being lost.
/// </remarks>
public sealed class SubfayStore
{
    private static readonly Lazy<SubfayStore> _instance = new(() => new SubfayStore(CreatePlatformBridge(), global::Subfay.Subfay.Instance));

    /// <summary>The shared store, bound to <see cref="Subfay.Instance"/>.</summary>
    public static SubfayStore Instance => _instance.Value;

    private readonly IStoreBridge _bridge;
    private readonly global::Subfay.Subfay _subfay;
    private readonly ConcurrentDictionary<string, Task<PurchaseOutcome>> _inFlight = new();
    private readonly ConcurrentQueue<StoreTransaction> _waitingForCustomer = new();
    private readonly ConcurrentDictionary<string, bool> _consumable = new();
    private readonly ConcurrentDictionary<string, bool> _settling = new();
    private int _started;

    internal SubfayStore(IStoreBridge bridge, global::Subfay.Subfay subfay)
    {
        _bridge = bridge;
        _subfay = subfay;
    }

    /// <summary>False on platforms without a store (Windows, Mac Catalyst, plain .NET).</summary>
    public bool IsSupported => _bridge.IsSupported;

    /// <summary>
    /// Raised for purchases that complete outside <see cref="PurchaseAsync(OfferingPlan, CancellationToken)"/>:
    /// Ask to Buy approvals, pending payments that cleared, renewals, and purchases
    /// retried from an earlier launch.
    /// </summary>
    public event EventHandler<PurchaseOutcome>? PurchaseUpdated;

    /// <summary>
    /// Starts listening to the store and finishes anything left open. Called by
    /// <see cref="SubfayMaui.ConfigureAsync"/>; safe to call more than once.
    /// </summary>
    public void Start()
    {
        if (Interlocked.Exchange(ref _started, 1) == 1) return;
        _bridge.StartListening(OnStoreTransactionAsync);
        _subfay.CustomerChanged += async (_, e) =>
        {
            if (e.Customer == null) return;
            await FlushWaitingAsync().ConfigureAwait(false);
            await SettleOpenTransactionsAsync().ConfigureAwait(false);
        };
    }

    /// <summary>Store details (localized price) for product ids. Ids the store doesn't know are left out.</summary>
    public Task<IReadOnlyList<StoreProduct>> GetProductsAsync(IEnumerable<string> productIds, CancellationToken cancellationToken = default)
    {
        var ids = productIds.Where(id => !string.IsNullOrWhiteSpace(id)).Distinct().ToList();
        return ids.Count == 0
            ? Task.FromResult<IReadOnlyList<StoreProduct>>(Array.Empty<StoreProduct>())
            : _bridge.GetProductsAsync(ids, cancellationToken);
    }

    /// <summary>
    /// The store product for a plan on this device. A plan can list an App Store and
    /// a Google Play product; the first one this store knows is used.
    /// </summary>
    public async Task<StoreProduct?> GetProductAsync(OfferingPlan plan, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(plan);
        var ids = plan.Products.Select(p => p.StoreProductId).ToList();
        var found = await GetProductsAsync(ids, cancellationToken).ConfigureAwait(false);
        return ids.Select(id => found.FirstOrDefault(p => p.Id == id)).FirstOrDefault(p => p != null);
    }

    /// <summary>
    /// Buys a plan from the current offering (for example the one the user picked on
    /// the paywall). Requires <c>IdentifyAsync</c> first, so the purchase belongs to
    /// a known customer.
    /// </summary>
    /// <remarks>
    /// On Google Play the user's only other subscription is replaced (an upgrade or
    /// downgrade), so Play does not charge for both. Use the overload that takes a
    /// <see cref="PlanChange"/> to choose otherwise.
    /// </remarks>
    public Task<PurchaseOutcome> PurchaseAsync(OfferingPlan plan, CancellationToken cancellationToken = default) =>
        PurchaseAsync(plan, PlanChange.Automatic(), cancellationToken);

    /// <summary>Buys a plan; <paramref name="planChange"/> says what happens to a subscription the user already holds.</summary>
    public async Task<PurchaseOutcome> PurchaseAsync(OfferingPlan plan, PlanChange planChange, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(plan);
        var product = await GetProductAsync(plan, cancellationToken).ConfigureAwait(false);
        if (product == null)
        {
            return Failed(plan.StoreProductId, IsSupported
                ? $"The store on this device has none of the products in plan '{plan.Identifier}'. Check the product ids and that they are available in this store."
                : "In-app purchases are only available on iOS and Android.");
        }
        foreach (var p in plan.Products)
        {
            if (p.StoreProductId == product.Id) _consumable[p.StoreProductId] = IsConsumableType(p.Type);
        }
        return await PurchaseAsync(product, planChange, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>Buys a store product by id.</summary>
    public Task<PurchaseOutcome> PurchaseAsync(string productId, CancellationToken cancellationToken = default) =>
        PurchaseAsync(productId, PlanChange.Automatic(), cancellationToken);

    /// <summary>Buys a store product by id; <paramref name="planChange"/> says what happens to a subscription the user already holds.</summary>
    public async Task<PurchaseOutcome> PurchaseAsync(string productId, PlanChange planChange, CancellationToken cancellationToken = default)
    {
        var product = (await GetProductsAsync(new[] { productId }, cancellationToken).ConfigureAwait(false)).FirstOrDefault();
        return product == null
            ? Failed(productId, $"The store does not know product '{productId}'.")
            : await PurchaseAsync(product, planChange, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>Buys a product returned by <see cref="GetProductsAsync"/>.</summary>
    public Task<PurchaseOutcome> PurchaseAsync(StoreProduct product, CancellationToken cancellationToken = default) =>
        PurchaseAsync(product, PlanChange.Automatic(), cancellationToken);

    /// <summary>Buys a product; <paramref name="planChange"/> says what happens to a subscription the user already holds.</summary>
    public Task<PurchaseOutcome> PurchaseAsync(StoreProduct product, PlanChange planChange, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(product);
        ArgumentNullException.ThrowIfNull(planChange);
        // A second tap while the sheet is open returns the same purchase instead of opening another.
        lock (_inFlight)
        {
            if (_inFlight.TryGetValue(product.Id, out var running) && !running.IsCompleted) return running;
            var task = RunPurchaseAsync(product, planChange, cancellationToken);
            if (task.IsCompleted) return task;
            _inFlight[product.Id] = task;
            task.ContinueWith(_ =>
            {
                lock (_inFlight)
                {
                    if (_inFlight.TryGetValue(product.Id, out var current) && ReferenceEquals(current, task))
                        _inFlight.TryRemove(product.Id, out var _);
                }
            }, TaskScheduler.Default);
            return task;
        }
    }

    /// <summary>
    /// Restores purchases: asks the store what this account owns, has Subfay validate
    /// all of it and returns the per-purchase verdicts. May show the store sign-in.
    /// </summary>
    public async Task<RestoreResult> RestorePurchasesAsync(CancellationToken cancellationToken = default)
    {
        var transactions = await _bridge.GetTransactionsAsync(syncWithStore: true, cancellationToken).ConfigureAwait(false);
        var settled = transactions.Where(t => !t.IsPending && !t.IsRevoked).ToList();
        var result = await _subfay.RestorePurchasesAsync(settled.Select(t => t.Receipt), null, cancellationToken).ConfigureAwait(false);

        foreach (var (receipt, verdict, _) in result.Items)
        {
            if (verdict?.IsValid != true) continue;
            var tx = settled.FirstOrDefault(t => ReferenceEquals(t.Receipt, receipt));
            if (tx is { NeedsFinish: true }) await SafeFinishAsync(tx, cancellationToken).ConfigureAwait(false);
        }
        return result;
    }

    // ---------------------------------------------------------------------

    private async Task<PurchaseOutcome> RunPurchaseAsync(StoreProduct product, PlanChange planChange, CancellationToken ct)
    {
        await Task.Yield();
        var token = _subfay.AccountToken ?? throw new SubfayException(
                "Call IdentifyAsync() before buying, so the purchase belongs to a customer.",
                SubfayExceptionType.NotIdentified);
        if (product.Kind == StoreProductKind.Consumable) _consumable[product.Id] = true;

        StoreReplacement? replacing = null;
        if (_bridge.ReplacesByToken && product.Kind == StoreProductKind.Subscription && planChange.Kind != PlanChangeKind.None)
        {
            var others = (await _bridge.GetTransactionsAsync(syncWithStore: false, ct).ConfigureAwait(false))
                .Where(t => t.IsSubscription && !t.IsPending && !t.IsRevoked && t.ProductId != product.Id)
                .GroupBy(t => t.Id).Select(g => g.First())
                .ToList();

            if (planChange.Kind == PlanChangeKind.Replace)
            {
                var old = others.FirstOrDefault(t => t.ProductId == planChange.OldProductId);
                if (old == null)
                    return Failed(product.Id, $"There is no active Google Play subscription to '{planChange.OldProductId}' to replace.");
                replacing = new StoreReplacement(old.Id, planChange.Mode);
            }
            else if (others.Count == 1)
            {
                replacing = new StoreReplacement(others[0].Id, planChange.Mode);
            }
            else if (others.Count > 1)
            {
                return Failed(product.Id,
                    $"The user holds several subscriptions ({string.Join(", ", others.Select(t => t.ProductId))}). " +
                    $"Pass PlanChange.Replace(oldProductId) to say which one '{product.Id}' replaces, or PlanChange.None to buy it alongside them.");
            }
        }

        var result = await _bridge.PurchaseAsync(product, token, replacing, ct).ConfigureAwait(false);
        return result.Status switch
        {
            BridgePurchaseStatus.Cancelled => new PurchaseOutcome { Status = PurchaseStatus.Cancelled, ProductId = product.Id },
            BridgePurchaseStatus.Pending => new PurchaseOutcome { Status = PurchaseStatus.Pending, ProductId = product.Id },
            BridgePurchaseStatus.Failed => Failed(product.Id, result.Error ?? "The store could not complete the purchase."),
            _ => await SettleAsync(result.Transaction!, ct).ConfigureAwait(false)
        };
    }

    /// <summary>Sends a paid transaction to Subfay and closes it in the store only when Subfay accepted it.</summary>
    private async Task<PurchaseOutcome> SettleAsync(StoreTransaction tx, CancellationToken ct)
    {
        if (tx.IsPending)
        {
            return new PurchaseOutcome { Status = PurchaseStatus.Pending, ProductId = tx.ProductId };
        }

        ValidatePurchaseResult verdict;
        try
        {
            verdict = await _subfay.ValidatePurchaseAsync(tx.Receipt, null, ct).ConfigureAwait(false);
        }
        catch (SubfayException ex)
        {
            // Not closed in the store: it is retried on the next launch or identify.
            return new PurchaseOutcome
            {
                Status = PurchaseStatus.NotConfirmed,
                ProductId = tx.ProductId,
                ErrorMessage = ex.Message,
                Entitlements = (await _subfay.GetEntitlementsAsync().ConfigureAwait(false)).ToList()
            };
        }

        if (!verdict.IsValid)
        {
            return new PurchaseOutcome
            {
                Status = PurchaseStatus.NotConfirmed,
                ProductId = tx.ProductId,
                Validation = verdict,
                ErrorMessage = verdict.ErrorMessage ?? "Subfay did not accept the purchase.",
                Entitlements = (await _subfay.GetEntitlementsAsync().ConfigureAwait(false)).ToList()
            };
        }

        if (tx.NeedsFinish) await SafeFinishAsync(tx, ct).ConfigureAwait(false);

        return new PurchaseOutcome
        {
            Status = PurchaseStatus.Purchased,
            ProductId = tx.ProductId,
            Validation = verdict,
            Entitlements = (await _subfay.GetEntitlementsAsync().ConfigureAwait(false)).ToList()
        };
    }

    private async Task SafeFinishAsync(StoreTransaction tx, CancellationToken ct)
    {
        try
        {
            await _bridge.FinishAsync(tx, _consumable.TryGetValue(tx.ProductId, out var c) && c, ct).ConfigureAwait(false);
        }
        catch (Exception)
        {
            // Left open: the store hands it back next launch and it is settled again.
            // Subfay treats a repeated validation of the same transaction as the same purchase.
        }
    }

    private async Task OnStoreTransactionAsync(StoreTransaction tx)
    {
        if (tx.IsPending || tx.IsRevoked || !tx.NeedsFinish) return;
        Customer? customer;
        try
        {
            customer = await _subfay.GetCurrentCustomerAsync().ConfigureAwait(false);
        }
        catch (Exception)
        {
            customer = null; // not configured yet
        }
        if (customer == null)
        {
            // Settled once the user is known (identify or restored session).
            _waitingForCustomer.Enqueue(tx);
            return;
        }
        await SettleAndReportAsync(tx).ConfigureAwait(false);
    }

    private async Task FlushWaitingAsync()
    {
        while (_waitingForCustomer.TryDequeue(out var tx))
        {
            await SettleAndReportAsync(tx).ConfigureAwait(false);
        }
    }

    private async Task SettleOpenTransactionsAsync()
    {
        IReadOnlyList<StoreTransaction> open;
        try
        {
            open = await _bridge.GetTransactionsAsync(syncWithStore: false, CancellationToken.None).ConfigureAwait(false);
        }
        catch (Exception)
        {
            return;
        }
        foreach (var tx in open.Where(t => t.NeedsFinish && !t.IsPending && !t.IsRevoked))
        {
            await SettleAndReportAsync(tx).ConfigureAwait(false);
        }
    }

    private async Task SettleAndReportAsync(StoreTransaction tx)
    {
        // The same transaction can arrive from the listener and from the open-transaction sweep.
        if (!_settling.TryAdd(tx.Id, true)) return;
        try
        {
            var outcome = await SettleAsync(tx, CancellationToken.None).ConfigureAwait(false);
            PurchaseUpdated?.Invoke(this, outcome);
        }
        catch (Exception)
        {
            // Background work must never crash the app; the transaction stays open.
        }
        finally
        {
            _settling.TryRemove(tx.Id, out _);
        }
    }

    private static bool IsConsumableType(string? type) =>
        string.Equals(type, "Consumable", StringComparison.OrdinalIgnoreCase);

    private static PurchaseOutcome Failed(string? productId, string message) =>
        new() { Status = PurchaseStatus.Failed, ProductId = productId, ErrorMessage = message };

    private static IStoreBridge CreatePlatformBridge()
    {
#if ANDROID
        return new GooglePlayStoreBridge();
#elif IOS
        return new AppleStoreBridge();
#else
        return new UnsupportedStoreBridge();
#endif
    }
}
