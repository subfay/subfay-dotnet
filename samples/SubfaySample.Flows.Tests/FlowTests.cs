using Xunit;
using System.Net;
using Subfay;
using Subfay.Tests;
using SubfayClient = Subfay.Subfay;
using SubfayEnvironment = Subfay.Environment;

namespace SubfaySample.Tests;

/// <summary>Runs every screen's flow against a fake Subfay server and a fake store.</summary>
public class FlowTests
{
    private const string Pk = "pk_test_abc123";

    private static (SampleFlows Flows, FakeServer Server, FakeStore Store) Create(Action<FakeServer>? routes = null)
    {
        var server = Harness.Server();
        routes?.Invoke(server);
        var store = new FakeStore();
        var flows = new SampleFlows(new SubfayClient(), store, new FlowLog(), o =>
        {
            o.HttpMessageHandler = server;
            o.Storage = new MemoryStorage();
            o.MainThreadDispatcher = a => a();
            return o;
        });
        return (flows, server, store);
    }

    private static async Task<(SampleFlows Flows, FakeServer Server, FakeStore Store)> Ready(Action<FakeServer>? routes = null)
    {
        var t = Create(routes);
        Assert.True(await t.Flows.ConfigureAsync(Pk, SubfayEnvironment.Sandbox, "https://api.test"));
        Assert.NotNull(await t.Flows.IdentifyAsync("user-42"));
        return t;
    }

    private static void OfferingRoute(FakeServer server) => server.On("GET", "/offerings/current", new
    {
        plans = new[]
        {
            new { identifier = "pro", displayName = "Pro", grade = 2, products = new[] { new { storeProductId = "pro_monthly", type = "subscription" } } },
            new { identifier = "coins", displayName = "Coins", grade = 1, products = new[] { new { storeProductId = "missing", type = "consumable" } } }
        }
    });

    private static void ValidateRoute(FakeServer server, bool valid = true) => server.On("POST", "/iap/validate", _ => FakeServer.Ok(new
    {
        isValid = valid,
        activeEntitlements = valid ? new[] { new { key = "premium", isActive = true } } : Array.Empty<object>(),
        errorMessage = valid ? null : "Receipt rejected"
    }));

    [Fact]
    public async Task Configure_rejects_a_secret_key_and_logs_it()
    {
        var (flows, _, _) = Create();
        Assert.False(await flows.ConfigureAsync("sk_test_nope", SubfayEnvironment.Sandbox, "https://api.test"));
        Assert.Contains(flows.Log.Lines, l => l.Kind == LogKind.Error);
    }

    [Fact]
    public async Task Identify_entitlements_and_logout()
    {
        var (flows, server, _) = await Ready();

        Assert.True(await flows.HasEntitlementAsync("premium"));
        Assert.False(await flows.HasEntitlementAsync("gold"));
        Assert.Single((await flows.EntitlementDetailsAsync())!);
        Assert.Equal(new[] { "premium" }, await flows.SyncEntitlementsAsync());

        await flows.LogoutAsync();
        Assert.Null(await flows.CurrentCustomerAsync());
        Assert.Single(server.To("POST", "/customers/identify"));
    }

    [Fact]
    public async Task Offering_loads_prices_and_notes_missing_ones()
    {
        var (flows, _, _) = await Ready(OfferingRoute);

        var (offering, prices) = await flows.LoadOfferingAsync();

        Assert.Equal(2, offering!.Plans.Count);
        Assert.Equal("₺99,99", prices["pro_monthly"]);
        Assert.DoesNotContain("missing", prices.Keys);
        Assert.Contains(flows.Log.Lines, l => l.Text.Contains("no price for missing"));
    }

    [Fact]
    public async Task Offering_none_is_current()
    {
        var (flows, _, _) = await Ready();
        var (offering, _) = await flows.LoadOfferingAsync();
        Assert.Null(offering);
    }

    [Fact]
    public async Task Purchase_passes_account_token_validates_then_finishes()
    {
        var (flows, server, store) = await Ready(s => { OfferingRoute(s); ValidateRoute(s); });
        var (offering, _) = await flows.LoadOfferingAsync();

        await flows.PurchasePlanAsync(offering!.Plans[0]);

        Assert.Equal(Guid.Parse(Harness.CustomerId), store.LastAccountToken);
        var validate = Assert.Single(server.To("POST", "/iap/validate"));
        Assert.Equal("tx-pro_monthly", validate.Json.GetProperty("transactionId").GetString());
        Assert.Single(store.Finished);
    }

    [Fact]
    public async Task Purchase_is_not_finished_when_the_server_says_invalid()
    {
        var (flows, _, store) = await Ready(s => { OfferingRoute(s); ValidateRoute(s, valid: false); });
        var (offering, _) = await flows.LoadOfferingAsync();

        Assert.False(await flows.PurchaseAsync(offering!.Plans[0].Products[0]));
        Assert.Empty(store.Finished);
    }

    [Fact]
    public async Task Purchase_needs_identify_and_handles_cancel()
    {
        var (flows, server, store) = Create(s => { OfferingRoute(s); ValidateRoute(s); });
        await flows.ConfigureAsync(Pk, SubfayEnvironment.Sandbox, "https://api.test");
        var product = new OfferingPlanProduct { StoreProductId = "pro_monthly" };

        Assert.False(await flows.PurchaseAsync(product));
        Assert.Empty(server.To("POST", "/iap/validate"));

        await flows.IdentifyAsync("user-42");
        store.UserCancels = true;
        Assert.False(await flows.PurchaseAsync(product));
        Assert.Empty(server.To("POST", "/iap/validate"));
    }

    [Fact]
    public async Task Restore_sends_every_store_purchase_and_finishes_valid_ones()
    {
        var (flows, server, store) = await Ready(s => s.On("POST", "/iap/validate", req =>
            req.Json.GetProperty("transactionId").GetString() == "bad"
                ? FakeServer.Error(HttpStatusCode.BadRequest, "Unknown transaction")
                : FakeServer.Ok(new { isValid = true })));
        store.Owned.Add(new StorePurchase("pro_monthly", PurchaseReceipt.Apple("t1")));
        store.Owned.Add(new StorePurchase("old", PurchaseReceipt.Apple("bad")));

        var result = await flows.RestoreAsync();

        Assert.Equal(1, result!.ValidCount);
        Assert.Equal(2, server.To("POST", "/iap/validate").Count());
        Assert.Equal("t1", Assert.Single(store.Finished).Receipt.TransactionId);
    }

    [Fact]
    public async Task Balances_and_consume()
    {
        var (flows, server, _) = await Ready(s =>
        {
            s.On("GET", "/customers/me/balances", new[] { new { productId = "coins", balance = 10 } });
            s.On("POST", "/customers/me/balances/coins/consume", new { productId = "coins", previousBalance = 10, newBalance = 7, amount = 3 });
        });

        Assert.Equal(10, Assert.Single((await flows.BalancesAsync())!).Balance);
        Assert.Equal(7, await flows.ConsumeAsync("coins", 3, "level-5-hint"));
        Assert.Equal("level-5-hint", server.To("POST", "/customers/me/balances/coins/consume").Single().Json.GetProperty("idempotencyKey").GetString());
    }

    [Fact]
    public async Task Validate_a_transaction_id_without_the_store()
    {
        var (flows, server, store) = await Ready(s => ValidateRoute(s));

        var result = await flows.ValidateReceiptAsync(PurchaseReceipt.Google("com.example.app", "pro_monthly", "token-1"));

        Assert.True(result!.IsValid);
        Assert.Equal("com.example.app|pro_monthly|token-1", server.To("POST", "/iap/validate").Single().Json.GetProperty("transactionId").GetString());
        Assert.Empty(store.Finished);
    }
}
