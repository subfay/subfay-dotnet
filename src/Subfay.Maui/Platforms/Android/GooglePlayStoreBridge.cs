using Android.BillingClient.Api;
using Microsoft.Maui.ApplicationModel;
using BillingProductType = Android.BillingClient.Api.BillingClient.ProductType;

namespace Subfay.Maui;

/// <summary>Google Play Billing (Play Billing Library 8/9) behind <see cref="IStoreBridge"/>.</summary>
internal sealed class GooglePlayStoreBridge : Java.Lang.Object, IStoreBridge, IPurchasesUpdatedListener
{
    private readonly SemaphoreSlim _connectGate = new(1, 1);
    private readonly object _flowGate = new();
    private BillingClient? _client;
    private TaskCompletionSource<BridgePurchaseResult>? _flow;
    private string? _flowProductId;
    private Func<StoreTransaction, Task>? _listener;

    public bool IsSupported => true;

    // Play runs a second subscription next to the first unless the purchase names the one it replaces.
    public bool ReplacesByToken => true;

    // ---------------------------------------------------------------- connection

    private async Task<BillingClient> ClientAsync()
    {
        await _connectGate.WaitAsync().ConfigureAwait(false);
        try
        {
            _client ??= BillingClient.NewBuilder(Platform.AppContext)
                .SetListener(this)
                .EnablePendingPurchases(PendingPurchasesParams.NewBuilder().EnableOneTimeProducts().Build())
                .EnableAutoServiceReconnection()
                .Build();

            if (!_client.IsReady)
            {
                var result = await _client.StartConnectionAsync(() => { }).ConfigureAwait(false);
                if (result.ResponseCode != BillingResponseCode.Ok)
                    throw new InvalidOperationException($"Google Play Billing is not available: {Describe(result)}");
            }
            return _client;
        }
        finally
        {
            _connectGate.Release();
        }
    }

    // ---------------------------------------------------------------- products

    public async Task<IReadOnlyList<StoreProduct>> GetProductsAsync(IReadOnlyCollection<string> productIds, CancellationToken ct)
    {
        var client = await ClientAsync().ConfigureAwait(false);
        var products = new List<StoreProduct>();
        // The same id can't be both; ask for both kinds and keep what comes back.
        foreach (var type in new[] { BillingProductType.Subs, BillingProductType.Inapp })
        {
            ct.ThrowIfCancellationRequested();
            var missing = productIds.Where(id => products.All(p => p.Id != id)).ToList();
            if (missing.Count == 0) break;

            var query = QueryProductDetailsParams.NewBuilder()
                .SetProductList(missing
                    .Select(id => QueryProductDetailsParams.Product.NewBuilder().SetProductId(id).SetProductType(type).Build())
                    .ToList())
                .Build();
            var result = await client.QueryProductDetailsAsync(query).ConfigureAwait(false);
            if (result.Result.ResponseCode != BillingResponseCode.Ok || result.ProductDetailsList == null) continue;
            foreach (var details in result.ProductDetailsList)
            {
                var product = ToStoreProduct(details);
                if (product != null) products.Add(product);
            }
        }
        return products;
    }

    private static StoreProduct? ToStoreProduct(ProductDetails details)
    {
        if (details.ProductType == BillingProductType.Subs)
        {
            // The first offer Play lists for the base plan is used; offers with a free trial
            // or intro price come before the plain base plan when the user is eligible.
            var offer = details.GetSubscriptionOfferDetails()?.FirstOrDefault();
            if (offer == null) return null;
            var phases = offer.PricingPhases.PricingPhaseList;
            var recurring = phases.LastOrDefault() ?? phases.First();
            return new StoreProduct
            {
                Id = details.ProductId,
                DisplayName = details.Name,
                Description = details.Description,
                DisplayPrice = recurring.FormattedPrice,
                Price = recurring.PriceAmountMicros / 1_000_000m,
                CurrencyCode = recurring.PriceCurrencyCode,
                Kind = StoreProductKind.Subscription,
                SubscriptionPeriod = recurring.BillingPeriod,
                Native = new GoogleProduct(details, offer.OfferToken)
            };
        }

        var oneTime = details.GetOneTimePurchaseOfferDetails();
        if (oneTime == null) return null;
        return new StoreProduct
        {
            Id = details.ProductId,
            DisplayName = details.Name,
            Description = details.Description,
            DisplayPrice = oneTime.FormattedPrice,
            Price = oneTime.PriceAmountMicros / 1_000_000m,
            CurrencyCode = oneTime.PriceCurrencyCode,
            // Play does not say whether a one-time product is consumed; the plan type from Subfay decides.
            Kind = StoreProductKind.NonConsumable,
            Native = new GoogleProduct(details, oneTime.OfferToken)
        };
    }

    // ---------------------------------------------------------------- purchase

    public async Task<BridgePurchaseResult> PurchaseAsync(StoreProduct product, Guid accountToken, StoreReplacement? replacing, CancellationToken ct)
    {
        if (product.Native is not GoogleProduct native)
            return new BridgePurchaseResult { Status = BridgePurchaseStatus.Failed, Error = "Product was not loaded from Google Play." };

        var client = await ClientAsync().ConfigureAwait(false);
        var activity = Platform.CurrentActivity;
        if (activity == null)
            return new BridgePurchaseResult { Status = BridgePurchaseStatus.Failed, Error = "No activity is in the foreground to show Google Play." };

        var detailsParams = BillingFlowParams.ProductDetailsParams.NewBuilder()
            .SetProductDetails(native.Details);
        if (!string.IsNullOrEmpty(native.OfferToken)) detailsParams.SetOfferToken(native.OfferToken);

        var flowBuilder = BillingFlowParams.NewBuilder()
            .SetProductDetailsParamsList(new List<BillingFlowParams.ProductDetailsParams> { detailsParams.Build() })
            .SetObfuscatedAccountId(accountToken.ToString("D"));
        if (replacing != null && native.Details.ProductType == BillingProductType.Subs)
        {
            // Without this Play starts a second subscription next to the old one and
            // charges both. With it Play ends the old one and links the new purchase to
            // it (linkedPurchaseToken), which is how Subfay's server keeps the same
            // customer and moves the entitlement.
            flowBuilder.SetSubscriptionUpdateParams(BillingFlowParams.SubscriptionUpdateParams.NewBuilder()
                .SetOldPurchaseToken(replacing.OldTransactionId)
                .SetSubscriptionReplacementMode(PlayReplacementMode(replacing.Mode))
                .Build());
        }
        var flowParams = flowBuilder.Build();

        var tcs = new TaskCompletionSource<BridgePurchaseResult>(TaskCreationOptions.RunContinuationsAsynchronously);
        lock (_flowGate)
        {
            _flow = tcs;
            _flowProductId = product.Id;
        }

        BillingResult launch = null!;
        await MainThread.InvokeOnMainThreadAsync(() => { launch = client.LaunchBillingFlow(activity, flowParams); }).ConfigureAwait(false);
        if (launch.ResponseCode == BillingResponseCode.ItemAlreadyOwned)
        {
            // Bought earlier but never settled (for example the app closed before Subfay
            // answered): settle that purchase instead of buying again.
            ClearFlow(tcs);
            var owned = (await GetTransactionsAsync(false, ct).ConfigureAwait(false))
                .FirstOrDefault(t => t.ProductId == product.Id);
            return owned == null
                ? FromCode(launch)
                : new BridgePurchaseResult { Status = owned.IsPending ? BridgePurchaseStatus.Pending : BridgePurchaseStatus.Purchased, Transaction = owned };
        }
        if (launch.ResponseCode != BillingResponseCode.Ok)
        {
            ClearFlow(tcs);
            return FromCode(launch);
        }

        using (ct.Register(() => tcs.TrySetCanceled(ct)))
        {
            return await tcs.Task.ConfigureAwait(false);
        }
    }

    /// <summary>Play calls this for the purchase sheet and for anything that completes later.</summary>
    public void OnPurchasesUpdated(BillingResult result, IList<Purchase>? purchases)
    {
        TaskCompletionSource<BridgePurchaseResult>? flow;
        string? flowProduct;
        lock (_flowGate)
        {
            flow = _flow;
            flowProduct = _flowProductId;
        }

        var transactions = (purchases ?? Array.Empty<Purchase>()).Select(p => ToTransaction(p)).ToList();

        if (result.ResponseCode == BillingResponseCode.ItemAlreadyOwned && flow != null && flowProduct != null && ClearFlow(flow))
        {
            _ = Task.Run(async () =>
            {
                try
                {
                    var owned = (await GetTransactionsAsync(false, CancellationToken.None).ConfigureAwait(false))
                        .FirstOrDefault(t => t.ProductId == flowProduct);
                    flow.TrySetResult(owned == null
                        ? FromCode(result)
                        : new BridgePurchaseResult { Status = owned.IsPending ? BridgePurchaseStatus.Pending : BridgePurchaseStatus.Purchased, Transaction = owned });
                }
                catch (Exception ex)
                {
                    flow.TrySetResult(new BridgePurchaseResult { Status = BridgePurchaseStatus.Failed, Error = ex.Message });
                }
            });
            return;
        }
        if (result.ResponseCode != BillingResponseCode.Ok)
        {
            if (flow != null && ClearFlow(flow)) flow.TrySetResult(FromCode(result));
            return;
        }

        foreach (var tx in transactions)
        {
            if (flow != null && tx.ProductId == flowProduct && ClearFlow(flow))
            {
                flow.TrySetResult(new BridgePurchaseResult
                {
                    Status = tx.IsPending ? BridgePurchaseStatus.Pending : BridgePurchaseStatus.Purchased,
                    Transaction = tx
                });
                continue;
            }
            var listener = _listener;
            if (listener != null) _ = listener(tx);
        }
    }

    private bool ClearFlow(TaskCompletionSource<BridgePurchaseResult> tcs)
    {
        lock (_flowGate)
        {
            if (!ReferenceEquals(_flow, tcs)) return false;
            _flow = null;
            _flowProductId = null;
            return true;
        }
    }

    // ---------------------------------------------------------------- finish / query

    public async Task FinishAsync(StoreTransaction transaction, bool consumable, CancellationToken ct)
    {
        if (transaction.Native is not Purchase purchase) return;
        var client = await ClientAsync().ConfigureAwait(false);

        if (consumable)
        {
            var consumed = await client.ConsumeAsync(ConsumeParams.NewBuilder().SetPurchaseToken(purchase.PurchaseToken).Build()).ConfigureAwait(false);
            if (consumed.BillingResult.ResponseCode != BillingResponseCode.Ok)
                throw new InvalidOperationException($"Consume failed: {Describe(consumed.BillingResult)}");
            return;
        }

        if (purchase.IsAcknowledged) return;
        var ack = await client.AcknowledgePurchaseAsync(AcknowledgePurchaseParams.NewBuilder().SetPurchaseToken(purchase.PurchaseToken).Build()).ConfigureAwait(false);
        if (ack.ResponseCode != BillingResponseCode.Ok)
            throw new InvalidOperationException($"Acknowledge failed: {Describe(ack)}");
    }

    public async Task<IReadOnlyList<StoreTransaction>> GetTransactionsAsync(bool syncWithStore, CancellationToken ct)
    {
        // Play keeps its own cache up to date; there is no separate sync call.
        var client = await ClientAsync().ConfigureAwait(false);
        var all = new List<StoreTransaction>();
        foreach (var type in new[] { BillingProductType.Subs, BillingProductType.Inapp })
        {
            ct.ThrowIfCancellationRequested();
            var result = await client.QueryPurchasesAsync(QueryPurchasesParams.NewBuilder().SetProductType(type).Build()).ConfigureAwait(false);
            if (result.Result.ResponseCode != BillingResponseCode.Ok)
                throw new InvalidOperationException($"Could not read purchases from Google Play: {Describe(result.Result)}");
            var isSubscription = type == BillingProductType.Subs;
            all.AddRange(result.Purchases.Select(p => ToTransaction(p, isSubscription)));
        }
        return all;
    }

    public void StartListening(Func<StoreTransaction, Task> onTransaction)
    {
        _listener = onTransaction;
        // Connect early so Play delivers anything waiting since the last launch.
        _ = Task.Run(async () =>
        {
            try { await ClientAsync().ConfigureAwait(false); } catch (Exception) { }
        });
    }

    // ---------------------------------------------------------------- helpers

    /// <summary>Play's SubscriptionUpdateParams.ReplacementMode values.</summary>
    private static int PlayReplacementMode(ReplacementMode mode) => mode switch
    {
        ReplacementMode.ChargeProratedPrice => 2, // CHARGE_PRORATED_PRICE
        ReplacementMode.WithoutProration => 3,    // WITHOUT_PRORATION
        ReplacementMode.ChargeFullPrice => 5,     // CHARGE_FULL_PRICE
        ReplacementMode.Deferred => 6,            // DEFERRED
        _ => 1                                    // WITH_TIME_PRORATION
    };

    private static StoreTransaction ToTransaction(Purchase purchase, bool isSubscription = false)
    {
        var productId = purchase.Products.FirstOrDefault() ?? string.Empty;
        var isPending = purchase.PurchaseState != PurchaseState.Purchased;
        return new StoreTransaction
        {
            Id = purchase.PurchaseToken,
            ProductId = productId,
            Receipt = PurchaseReceipt.Google(purchase.PackageName, productId, purchase.PurchaseToken),
            // Consumed purchases are not returned by Play at all, so anything here that is
            // not acknowledged still needs Subfay's verdict and then a finish.
            NeedsFinish = !purchase.IsAcknowledged,
            IsPending = isPending,
            IsSubscription = isSubscription,
            Native = purchase
        };
    }

    private static BridgePurchaseResult FromCode(BillingResult result) => result.ResponseCode switch
    {
        BillingResponseCode.UserCancelled => new BridgePurchaseResult { Status = BridgePurchaseStatus.Cancelled },
        _ => new BridgePurchaseResult { Status = BridgePurchaseStatus.Failed, Error = Describe(result) }
    };

    private static string Describe(BillingResult result) =>
        string.IsNullOrWhiteSpace(result.DebugMessage) ? result.ResponseCode.ToString() : $"{result.ResponseCode}: {result.DebugMessage}";

    private sealed record GoogleProduct(ProductDetails Details, string? OfferToken);
}
