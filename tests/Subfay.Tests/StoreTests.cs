using System.Net;
using Subfay.Maui;
using Xunit;

namespace Subfay.Tests;

/// <summary>A scripted store: what the purchase sheet returns, what the store says is owned, what got finished.</summary>
internal sealed class FakeStore : IStoreBridge
{
    public bool IsSupported => true;
    public List<StoreProduct> Products { get; } = new();
    public Func<StoreProduct, Guid, BridgePurchaseResult> OnPurchase { get; set; } = (p, _) => Paid(p.Id, "tx-1");
    public List<StoreTransaction> Owned { get; } = new();
    public List<(string Id, bool Consumable)> Finished { get; } = new();
    public List<Guid> AccountTokens { get; } = new();
    public int PurchaseCalls;
    public TaskCompletionSource? HoldPurchase;
    public Func<StoreTransaction, Task>? Listener;

    public static BridgePurchaseResult Paid(string productId, string txId, bool pending = false) => new()
    {
        Status = pending ? BridgePurchaseStatus.Pending : BridgePurchaseStatus.Purchased,
        Transaction = Tx(productId, txId, pending)
    };

    public static StoreTransaction Tx(string productId, string txId, bool pending = false, bool needsFinish = true) => new()
    {
        Id = txId,
        ProductId = productId,
        Receipt = PurchaseReceipt.Apple(txId, productId),
        NeedsFinish = needsFinish,
        IsPending = pending
    };

    public Task<IReadOnlyList<StoreProduct>> GetProductsAsync(IReadOnlyCollection<string> productIds, CancellationToken ct) =>
        Task.FromResult<IReadOnlyList<StoreProduct>>(Products.Where(p => productIds.Contains(p.Id)).ToList());

    public async Task<BridgePurchaseResult> PurchaseAsync(StoreProduct product, Guid accountToken, CancellationToken ct)
    {
        Interlocked.Increment(ref PurchaseCalls);
        AccountTokens.Add(accountToken);
        if (HoldPurchase != null) await HoldPurchase.Task;
        return OnPurchase(product, accountToken);
    }

    public Task FinishAsync(StoreTransaction transaction, bool consumable, CancellationToken ct)
    {
        Finished.Add((transaction.Id, consumable));
        return Task.CompletedTask;
    }

    public Task<IReadOnlyList<StoreTransaction>> GetTransactionsAsync(bool syncWithStore, CancellationToken ct) =>
        Task.FromResult<IReadOnlyList<StoreTransaction>>(Owned.Where(t => !Finished.Any(f => f.Id == t.Id) || !t.NeedsFinish).ToList());

    public void StartListening(Func<StoreTransaction, Task> onTransaction) => Listener = onTransaction;
}

public class StoreTests
{
    private static FakeServer Server(Func<string, bool>? valid = null)
    {
        var server = Harness.Server();
        server.On("POST", "/iap/validate", req =>
        {
            var id = req.Json.GetProperty("transactionId").GetString()!;
            var ok = valid?.Invoke(id) ?? true;
            return FakeServer.Ok(new
            {
                isValid = ok,
                activeEntitlements = ok ? new[] { new { key = "premium", isActive = true } } : Array.Empty<object>(),
                errorMessage = ok ? null : "Receipt rejected"
            });
        });
        return server;
    }

    private static OfferingPlan Plan(string type = "Subscription", params string[] productIds) => new()
    {
        Identifier = "monthly",
        Products = (productIds.Length == 0 ? new[] { "pro.monthly" } : productIds)
            .Select(id => new OfferingPlanProduct { StoreProductId = id, Type = type }).ToList()
    };

    private static FakeStore Store(params string[] ids)
    {
        var store = new FakeStore();
        foreach (var id in ids.Length == 0 ? new[] { "pro.monthly" } : ids)
            store.Products.Add(new StoreProduct { Id = id, DisplayPrice = "₺149,99", Kind = StoreProductKind.Subscription });
        return store;
    }

    [Fact]
    public async Task Purchase_needs_identify_first()
    {
        var sdk = await Harness.Configured(Server());
        var store = new SubfayStore(Store(), sdk);

        var ex = await Assert.ThrowsAsync<SubfayException>(() => store.PurchaseAsync(Plan()));

        Assert.Equal(SubfayExceptionType.NotIdentified, ex.Type);
    }

    [Fact]
    public async Task Purchase_is_validated_by_Subfay_before_it_is_finished()
    {
        var server = Server();
        var sdk = await Harness.Configured(server);
        await sdk.IdentifyAsync("user-42");
        var bridge = Store();
        var store = new SubfayStore(bridge, sdk);

        var outcome = await store.PurchaseAsync(Plan());

        Assert.Equal(PurchaseStatus.Purchased, outcome.Status);
        Assert.True(outcome.IsSuccess);
        Assert.Contains("premium", outcome.Entitlements);
        var validate = Assert.Single(server.To("POST", "/iap/validate"));
        Assert.Equal("tx-1", validate.Json.GetProperty("transactionId").GetString());
        Assert.Equal(("tx-1", false), Assert.Single(bridge.Finished));
        // The store purchase carries Subfay's customer id, so Apple/Google notifications find the user.
        Assert.Equal(Guid.Parse(Harness.CustomerId), Assert.Single(bridge.AccountTokens));
    }

    [Fact]
    public async Task Rejected_purchase_is_not_finished_and_not_granted()
    {
        var sdk = await Harness.Configured(Server(valid: _ => false));
        await sdk.IdentifyAsync("user-42");
        var bridge = Store();
        var store = new SubfayStore(bridge, sdk);

        var outcome = await store.PurchaseAsync(Plan());

        Assert.Equal(PurchaseStatus.NotConfirmed, outcome.Status);
        Assert.False(outcome.IsSuccess);
        Assert.Equal("Receipt rejected", outcome.ErrorMessage);
        Assert.Empty(bridge.Finished);
    }

    [Fact]
    public async Task Offline_purchase_stays_open_and_is_settled_on_next_identify()
    {
        var server = Server();
        var sdk = await Harness.Configured(server);
        await sdk.IdentifyAsync("user-42");
        var bridge = Store();
        var store = new SubfayStore(bridge, sdk);
        store.Start();
        var updates = new List<PurchaseOutcome>();
        store.PurchaseUpdated += (_, o) => updates.Add(o);

        server.Offline = true;
        var outcome = await store.PurchaseAsync(Plan());
        Assert.Equal(PurchaseStatus.NotConfirmed, outcome.Status);
        Assert.Empty(bridge.Finished);

        // Next launch: the store still lists the open transaction.
        bridge.Owned.Add(FakeStore.Tx("pro.monthly", "tx-1"));
        server.Offline = false;
        await sdk.IdentifyAsync("user-42");
        await WaitFor(() => bridge.Finished.Count == 1);

        Assert.Equal("tx-1", bridge.Finished[0].Id);
        Assert.Equal(PurchaseStatus.Purchased, Assert.Single(updates).Status);
    }

    [Fact]
    public async Task Cancelled_and_pending_are_reported_without_contacting_Subfay()
    {
        var server = Server();
        var sdk = await Harness.Configured(server);
        await sdk.IdentifyAsync("user-42");
        var bridge = Store();
        var store = new SubfayStore(bridge, sdk);

        bridge.OnPurchase = (_, _) => new BridgePurchaseResult { Status = BridgePurchaseStatus.Cancelled };
        Assert.Equal(PurchaseStatus.Cancelled, (await store.PurchaseAsync(Plan())).Status);

        bridge.OnPurchase = (_, _) => new BridgePurchaseResult { Status = BridgePurchaseStatus.Pending };
        Assert.Equal(PurchaseStatus.Pending, (await store.PurchaseAsync(Plan())).Status);

        bridge.OnPurchase = (_, _) => new BridgePurchaseResult { Status = BridgePurchaseStatus.Failed, Error = "billing unavailable" };
        var failed = await store.PurchaseAsync(Plan());
        Assert.Equal(PurchaseStatus.Failed, failed.Status);
        Assert.Equal("billing unavailable", failed.ErrorMessage);

        Assert.Empty(server.To("POST", "/iap/validate"));
        Assert.Empty(bridge.Finished);
    }

    [Fact]
    public async Task Consumable_plan_is_consumed()
    {
        var sdk = await Harness.Configured(Server());
        await sdk.IdentifyAsync("user-42");
        var bridge = Store("coins.100");
        var store = new SubfayStore(bridge, sdk);
        bridge.OnPurchase = (p, _) => FakeStore.Paid(p.Id, "tx-c");

        await store.PurchaseAsync(Plan("Consumable", "coins.100"));

        Assert.Equal(("tx-c", true), Assert.Single(bridge.Finished));
    }

    [Fact]
    public async Task Plan_uses_the_product_this_store_knows()
    {
        var sdk = await Harness.Configured(Server());
        await sdk.IdentifyAsync("user-42");
        var bridge = Store("com.app.pro_monthly"); // the Google Play id; the App Store id is unknown here
        var store = new SubfayStore(bridge, sdk);
        string? bought = null;
        bridge.OnPurchase = (p, _) => { bought = p.Id; return FakeStore.Paid(p.Id, "tx-g"); };

        var outcome = await store.PurchaseAsync(Plan("Subscription", "pro.monthly.ios", "com.app.pro_monthly"));

        Assert.True(outcome.IsSuccess);
        Assert.Equal("com.app.pro_monthly", bought);
    }

    [Fact]
    public async Task Unknown_product_fails_without_opening_the_store()
    {
        var sdk = await Harness.Configured(Server());
        await sdk.IdentifyAsync("user-42");
        var bridge = Store();
        var store = new SubfayStore(bridge, sdk);

        var outcome = await store.PurchaseAsync(Plan("Subscription", "not.in.store"));

        Assert.Equal(PurchaseStatus.Failed, outcome.Status);
        Assert.Equal(0, bridge.PurchaseCalls);
    }

    [Fact]
    public async Task Double_tap_opens_the_store_once()
    {
        var sdk = await Harness.Configured(Server());
        await sdk.IdentifyAsync("user-42");
        var bridge = Store();
        bridge.HoldPurchase = new TaskCompletionSource();
        var store = new SubfayStore(bridge, sdk);
        var product = (await store.GetProductsAsync(new[] { "pro.monthly" })).Single();

        var first = store.PurchaseAsync(product);
        var second = store.PurchaseAsync(product);
        await WaitFor(() => bridge.PurchaseCalls == 1);
        bridge.HoldPurchase.SetResult();

        Assert.Same(first, second);
        Assert.True((await first).IsSuccess);
        Assert.Equal(1, bridge.PurchaseCalls);
    }

    [Fact]
    public async Task Store_updates_before_identify_wait_for_the_customer()
    {
        var server = Server();
        var sdk = await Harness.Configured(server);
        var bridge = Store();
        var store = new SubfayStore(bridge, sdk);
        store.Start();
        var updates = new List<PurchaseOutcome>();
        store.PurchaseUpdated += (_, o) => updates.Add(o);

        // A renewal or Ask to Buy approval arrives before the app identified the user.
        await bridge.Listener!(FakeStore.Tx("pro.monthly", "tx-renew"));
        Assert.Empty(server.To("POST", "/iap/validate"));

        await sdk.IdentifyAsync("user-42");
        await WaitFor(() => updates.Count == 1);

        Assert.Equal("tx-renew", Assert.Single(server.To("POST", "/iap/validate")).Json.GetProperty("transactionId").GetString());
        Assert.Equal("tx-renew", Assert.Single(bridge.Finished).Id);
    }

    [Fact]
    public async Task Pending_and_revoked_updates_are_ignored()
    {
        var server = Server();
        var sdk = await Harness.Configured(server);
        await sdk.IdentifyAsync("user-42");
        var bridge = Store();
        var store = new SubfayStore(bridge, sdk);
        store.Start();

        await bridge.Listener!(FakeStore.Tx("pro.monthly", "tx-p", pending: true));
        await bridge.Listener!(new StoreTransaction { Id = "tx-r", ProductId = "pro.monthly", Receipt = PurchaseReceipt.Apple("tx-r"), NeedsFinish = true, IsRevoked = true });

        Assert.Empty(server.To("POST", "/iap/validate"));
        Assert.Empty(bridge.Finished);
    }

    [Fact]
    public async Task Restore_sends_what_the_store_owns_and_finishes_only_valid_ones()
    {
        var server = Server(valid: id => id != "tx-bad");
        var sdk = await Harness.Configured(server);
        await sdk.IdentifyAsync("user-42");
        var bridge = Store();
        bridge.Owned.Add(FakeStore.Tx("pro.monthly", "tx-old", needsFinish: false));
        bridge.Owned.Add(FakeStore.Tx("pro.monthly", "tx-open"));
        bridge.Owned.Add(FakeStore.Tx("pro.monthly", "tx-bad"));
        bridge.Owned.Add(FakeStore.Tx("pro.monthly", "tx-wait", pending: true));
        var store = new SubfayStore(bridge, sdk);

        var result = await store.RestorePurchasesAsync();

        Assert.Equal(new[] { "tx-old", "tx-open", "tx-bad" }, server.To("POST", "/iap/validate").Select(r => r.Json.GetProperty("transactionId").GetString()));
        Assert.Equal(2, result.ValidCount);
        Assert.Equal("tx-open", Assert.Single(bridge.Finished).Id);
    }

    private static async Task WaitFor(Func<bool> condition)
    {
        for (var i = 0; i < 100 && !condition(); i++) await Task.Delay(20);
        Assert.True(condition());
    }
}
