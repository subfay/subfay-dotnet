using System.Net;
using Xunit;

namespace Subfay.Tests;

public class ConfigureTests
{
    [Theory]
    [InlineData("sk_test_secret", Environment.Sandbox)]
    [InlineData("rk_live_x", Environment.Production)]
    [InlineData("", Environment.Production)]
    [InlineData("pk_live_abc", Environment.Sandbox)]
    [InlineData("pk_test_abc", Environment.Production)]
    public async Task Rejects_wrong_keys(string key, Environment env)
    {
        var ex = await Assert.ThrowsAsync<SubfayException>(() => Harness.Configured(new FakeServer(), env: env, key: key));
        Assert.Equal(SubfayExceptionType.InvalidConfiguration, ex.Type);
    }

    [Fact]
    public async Task Calls_before_configure_say_so()
    {
        var sdk = new Subfay();
        var ex = await Assert.ThrowsAsync<SubfayException>(() => sdk.IdentifyAsync("u1"));
        Assert.Equal(SubfayExceptionType.NotConfigured, ex.Type);
    }

    [Fact]
    public async Task Customer_calls_before_identify_say_so()
    {
        var sdk = await Harness.Configured(Harness.Server());
        var ex = await Assert.ThrowsAsync<SubfayException>(() => sdk.GetBalancesAsync());
        Assert.Equal(SubfayExceptionType.NotIdentified, ex.Type);
        Assert.Empty(await sdk.GetEntitlementsAsync());
    }
}

public class IdentifyTests
{
    [Fact]
    public async Task Identify_sends_key_device_and_external_id_then_syncs()
    {
        var server = Harness.Server();
        var sdk = await Harness.Configured(server);

        var customer = await sdk.IdentifyAsync("user-42");

        Assert.Equal(Harness.CustomerId, customer.Id);
        Assert.Equal("user-42", customer.ExternalId);
        Assert.True(customer.IsNewCustomer);
        Assert.Equal(Guid.Parse(Harness.CustomerId), sdk.AccountToken);

        var identify = Assert.Single(server.To("POST", "/customers/identify"));
        Assert.Equal(Harness.Key, identify.Header("X-API-Key"));
        var device = identify.Header("X-Device-Id");
        Assert.False(string.IsNullOrEmpty(device));
        Assert.Equal("user-42", identify.Json.GetProperty("externalId").GetString());
        Assert.Equal(device, identify.Json.GetProperty("deviceId").GetString());
        Assert.StartsWith("Subfay-dotnet/", identify.Header("User-Agent"));

        var sync = Assert.Single(server.To("GET", "/customers/me/entitlements"));
        Assert.Equal("Bearer tok-1", sync.Header("Authorization"));
        // The key goes on customer calls too, so a pk_test_ key keeps them in the sandbox.
        Assert.Equal(Harness.Key, sync.Header("X-API-Key"));

        Assert.Equal(new[] { "premium" }, sdk.Entitlements);
        Assert.True(await sdk.HasEntitlementAsync("premium"));
        Assert.False(await sdk.HasEntitlementAsync("pro"));
    }

    [Fact]
    public async Task Device_id_is_stable_across_launches()
    {
        var storage = new MemoryStorage();
        var server = Harness.Server();
        var first = await Harness.Configured(server, storage);
        await first.IdentifyAsync("u1");
        var second = await Harness.Configured(server, storage);
        await second.IdentifyAsync("u1");

        var devices = server.To("POST", "/customers/identify").Select(r => r.Header("X-Device-Id")).Distinct().ToList();
        Assert.Single(devices);
    }

    [Fact]
    public async Task Switching_user_clears_previous_entitlements()
    {
        var server = Harness.Server();
        var sdk = await Harness.Configured(server);
        await sdk.IdentifyAsync("a");
        server.On("GET", "/customers/me/entitlements", _ => FakeServer.Error(HttpStatusCode.ServiceUnavailable, "down"));

        await sdk.IdentifyAsync("b");

        Assert.Empty(sdk.Entitlements);
        Assert.True(sdk.IsStale);
    }

    [Fact]
    public async Task Logout_clears_customer_and_session()
    {
        var storage = new MemoryStorage();
        var sdk = await Harness.Configured(Harness.Server(), storage);
        await sdk.IdentifyAsync("u1");
        await sdk.LogoutAsync();

        Assert.Null(await sdk.GetCurrentCustomerAsync());
        Assert.Empty(sdk.Entitlements);
        Assert.Null(sdk.AccountToken);
        Assert.Null(await storage.GetAsync("subfay_session_v2"));
    }

    [Fact]
    public async Task Device_limit_rejection_surfaces_as_authorization_error()
    {
        var server = Harness.Server();
        server.On("POST", "/customers/identify", _ => FakeServer.Error(HttpStatusCode.Forbidden, "Device limit reached", "MAX_DEVICES_REACHED"));
        var sdk = await Harness.Configured(server);

        var ex = await Assert.ThrowsAsync<SubfayException>(() => sdk.IdentifyAsync("u1"));
        Assert.Equal(SubfayExceptionType.AuthorizationError, ex.Type);
        Assert.Equal(403, ex.StatusCode);
        Assert.Equal("MAX_DEVICES_REACHED", ex.Code);
    }
}

public class SessionTests
{
    [Fact]
    public async Task Session_is_restored_on_next_launch_and_marked_stale()
    {
        var storage = new MemoryStorage();
        var server = Harness.Server(new[] { "premium", "ads_free" });
        var first = await Harness.Configured(server, storage);
        await first.IdentifyAsync("u1");

        server.Offline = true;
        var second = await Harness.Configured(server, storage);

        Assert.True(second.IsStale);
        Assert.Equal("u1", (await second.GetCurrentCustomerAsync())!.ExternalId);
        Assert.Equal(new[] { "premium", "ads_free" }, second.Entitlements);
        // Offline: the cached access survives a refresh attempt.
        Assert.True(await second.HasEntitlementAsync("premium"));
    }

    [Fact]
    public async Task Expired_token_is_renewed_before_a_customer_call()
    {
        var server = Harness.Server();
        server.On("POST", "/customers/identify", req => FakeServer.Ok(new
        {
            customerId = Harness.CustomerId, externalId = "u1", token = "old", expiresAt = DateTime.UtcNow.AddSeconds(-5)
        }));
        var sdk = await Harness.Configured(server);
        await sdk.IdentifyAsync("u1");

        // identify (expired) -> sync re-identifies first
        Assert.Equal(2, server.To("POST", "/customers/identify").Count());
    }

    [Fact]
    public async Task Rejected_token_reidentifies_once_and_retries()
    {
        var server = Harness.Server();
        var calls = 0;
        server.On("GET", "/customers/me/balances", req =>
        {
            calls++;
            return req.Header("Authorization") == "Bearer tok-1"
                ? FakeServer.Error(HttpStatusCode.Unauthorized, "expired")
                : FakeServer.Ok(new[] { new { productId = "coins", balance = 5 } });
        });
        var sdk = await Harness.Configured(server);
        await sdk.IdentifyAsync("u1");

        var balances = await sdk.GetBalancesAsync();

        Assert.Equal(5, Assert.Single(balances).Balance);
        Assert.Equal(2, calls);
        Assert.Equal(2, server.To("POST", "/customers/identify").Count());
    }

    [Fact]
    public async Task Legacy_1_0_keys_are_removed()
    {
        var storage = new MemoryStorage();
        await storage.SetAsync("subfay_customer", "{\"Id\":\"local\"}");
        await Harness.Configured(Harness.Server(), storage);
        Assert.Null(await storage.GetAsync("subfay_customer"));
    }
}

public class EntitlementTests
{
    [Fact]
    public async Task Change_events_fire_only_when_the_set_changes()
    {
        var server = Harness.Server();
        var sdk = await Harness.Configured(server);
        var events = 0;
        var observed = new List<IReadOnlyList<string>>();
        sdk.EntitlementsChanged += (_, _) => events++;
        using var sub = sdk.ObserveEntitlements(observed.Add);

        await sdk.IdentifyAsync("u1");
        await sdk.SyncEntitlementsAsync();
        await sdk.SyncEntitlementsAsync();

        Assert.Equal(1, events);
        Assert.Single(observed);
    }

    [Fact]
    public async Task Network_failure_keeps_cache_and_sets_stale()
    {
        var server = Harness.Server();
        var sdk = await Harness.Configured(server);
        await sdk.IdentifyAsync("u1");

        server.Offline = true;
        var keys = await sdk.SyncEntitlementsAsync();

        Assert.Equal(new[] { "premium" }, keys);
        Assert.True(sdk.IsStale);
    }

    [Fact]
    public async Task Rejected_key_throws_instead_of_hiding()
    {
        var server = Harness.Server();
        var sdk = await Harness.Configured(server);
        await sdk.IdentifyAsync("u1");
        server.On("GET", "/customers/me/entitlements", _ => FakeServer.Error(HttpStatusCode.Unauthorized, "bad key"));
        server.On("POST", "/customers/identify", _ => FakeServer.Error(HttpStatusCode.Unauthorized, "bad key"));

        var ex = await Assert.ThrowsAsync<SubfayException>(() => sdk.SyncEntitlementsAsync());
        Assert.Equal(SubfayExceptionType.AuthenticationError, ex.Type);
    }

    [Fact]
    public void Overlapping_grants_keep_the_furthest_expiry()
    {
        var now = DateTime.UtcNow;
        var result = Subfay.KeepFurthestExpiry(new[]
        {
            new EntitlementInfo { Key = "premium", ExpiresAt = now.AddDays(1) },
            new EntitlementInfo { Key = "premium", ExpiresAt = now.AddDays(30) },
            new EntitlementInfo { Key = "lifetime", ExpiresAt = null },
            new EntitlementInfo { Key = "lifetime", ExpiresAt = now.AddDays(5) },
        });

        Assert.Equal(2, result.Count);
        Assert.Equal(now.AddDays(30), result.Single(e => e.Key == "premium").ExpiresAt);
        Assert.Null(result.Single(e => e.Key == "lifetime").ExpiresAt);
    }

    [Fact]
    public async Task Inactive_entitlements_are_ignored()
    {
        var server = Harness.Server();
        server.On("GET", "/customers/me/entitlements", new object[]
        {
            new { key = "premium", isActive = true, expiresAt = (DateTime?)null },
            new { key = "old", isActive = false, expiresAt = (DateTime?)DateTime.UtcNow.AddDays(-1) },
        });
        var sdk = await Harness.Configured(server);
        await sdk.IdentifyAsync("u1");

        Assert.Equal(new[] { "premium" }, await sdk.GetEntitlementsAsync());
        Assert.Null((await sdk.GetEntitlementDetailsAsync()).Single().ExpiresAt);
    }
}

public class PurchaseTests
{
    private static FakeServer WithValidate(bool valid = true)
    {
        var server = Harness.Server();
        server.On("POST", "/iap/validate", _ => FakeServer.Ok(new
        {
            isValid = valid,
            activeEntitlements = valid ? new[] { new { key = "premium", isActive = true, activeUntil = DateTime.UtcNow.AddMonths(1) } } : Array.Empty<object>(),
            errorMessage = valid ? null : "Receipt rejected"
        }));
        return server;
    }

    [Fact]
    public async Task Apple_purchase_sends_transaction_id_and_user_then_syncs()
    {
        var server = WithValidate();
        var sdk = await Harness.Configured(server);
        await sdk.IdentifyAsync("user-42");

        var result = await sdk.ValidateApplePurchaseAsync("2000000123456789");

        Assert.True(result.IsValid);
        Assert.Equal("premium", Assert.Single(result.ActiveEntitlements).Key);
        Assert.NotNull(result.ActiveEntitlements[0].ExpiresAt);
        var req = Assert.Single(server.To("POST", "/iap/validate"));
        Assert.Equal("ios", req.Json.GetProperty("platform").GetString());
        Assert.Equal("2000000123456789", req.Json.GetProperty("transactionId").GetString());
        Assert.Equal("user-42", req.Json.GetProperty("appUserId").GetString());
        Assert.Equal(Harness.Key, req.Header("X-API-Key"));
        Assert.Equal(2, server.To("GET", "/customers/me/entitlements").Count());
    }

    [Fact]
    public async Task Google_purchase_is_sent_as_package_product_token()
    {
        var server = WithValidate();
        var sdk = await Harness.Configured(server);
        await sdk.IdentifyAsync("u1");

        await sdk.ValidateGooglePurchaseAsync("com.example.app", "premium_monthly", "tok.en-123");

        var req = Assert.Single(server.To("POST", "/iap/validate"));
        Assert.Equal("android", req.Json.GetProperty("platform").GetString());
        Assert.Equal("com.example.app|premium_monthly|tok.en-123", req.Json.GetProperty("transactionId").GetString());
    }

    [Theory]
    [InlineData("", "p", "t")]
    [InlineData("a|b", "p", "t")]
    [InlineData("a", "p", " ")]
    public void Google_receipt_rejects_bad_parts(string pkg, string product, string token)
    {
        Assert.ThrowsAny<Exception>(() => PurchaseReceipt.Google(pkg, product, token));
    }

    [Fact]
    public async Task Rejected_receipt_is_a_result_not_an_exception()
    {
        var server = WithValidate(valid: false);
        var sdk = await Harness.Configured(server);
        await sdk.IdentifyAsync("u1");

        var result = await sdk.ValidateApplePurchaseAsync("123");

        Assert.False(result.IsValid);
        Assert.Equal("Receipt rejected", result.ErrorMessage);
        Assert.Single(server.To("GET", "/customers/me/entitlements")); // no extra sync
    }

    [Fact]
    public async Task Validate_without_a_user_says_so()
    {
        var sdk = await Harness.Configured(WithValidate());
        var ex = await Assert.ThrowsAsync<SubfayException>(() => sdk.ValidateApplePurchaseAsync("123"));
        Assert.Equal(SubfayExceptionType.NotIdentified, ex.Type);
    }

    [Fact]
    public async Task Restore_dedupes_keeps_going_and_syncs_once()
    {
        var server = Harness.Server();
        server.On("POST", "/iap/validate", req =>
            req.Json.GetProperty("transactionId").GetString() == "bad"
                ? FakeServer.Error(HttpStatusCode.BadRequest, "Unknown transaction")
                : FakeServer.Ok(new { isValid = true }));
        var sdk = await Harness.Configured(server);
        await sdk.IdentifyAsync("u1");

        var result = await sdk.RestorePurchasesAsync(new[]
        {
            PurchaseReceipt.Apple("t1"), PurchaseReceipt.Apple("t1"), PurchaseReceipt.Apple("bad"), PurchaseReceipt.Apple("t2")
        });

        Assert.Equal(3, result.Items.Count);
        Assert.Equal(2, result.ValidCount);
        Assert.Equal(SubfayExceptionType.ValidationError, result.Items.Single(i => i.Error != null).Error!.Type);
        Assert.Equal(new[] { "premium" }, result.Entitlements);
        Assert.Equal(2, server.To("GET", "/customers/me/entitlements").Count()); // identify + one after restore
    }
}

public class OfferingAndBalanceTests
{
    [Fact]
    public async Task Offering_is_null_when_none_is_current()
    {
        var sdk = await Harness.Configured(Harness.Server());
        Assert.Null(await sdk.GetCurrentOfferingAsync());
    }

    [Fact]
    public async Task Offering_works_before_identify_and_passes_customer_after()
    {
        var server = Harness.Server();
        server.On("GET", "/offerings/current", new
        {
            plans = new[] { new { identifier = "pro", displayName = "Pro", grade = 2, products = new[] { new { storeProductId = "pro_monthly" } } } },
            paywall = new { template = "single", config = "{\"version\":1,\"template\":\"single\",\"content\":{\"title\":\"Go Pro\"}}" }
        });
        var sdk = await Harness.Configured(server);

        var before = await sdk.GetCurrentOfferingAsync();
        await sdk.IdentifyAsync("u1");
        await sdk.GetCurrentOfferingAsync();

        Assert.Equal("pro_monthly", before!.Plans.Single().StoreProductId);
        Assert.Equal("Go Pro", before.Paywall!.GetConfig()!.Content.Title);
        var reqs = server.To("GET", "/offerings/current").ToList();
        Assert.Equal("/offerings/current", reqs[0].PathAndQuery);
        Assert.Equal($"/offerings/current?customerId={Harness.CustomerId}", reqs[1].PathAndQuery);
    }

    [Fact]
    public async Task Consume_sends_idempotency_key_and_returns_new_balance()
    {
        var server = Harness.Server();
        server.On("POST", "/customers/me/balances/coins/consume", new { productId = "coins", previousBalance = 10, newBalance = 7, amount = 3 });
        var sdk = await Harness.Configured(server);
        await sdk.IdentifyAsync("u1");

        var balance = await sdk.ConsumeAsync("coins", 3, "unlock-level-12", "level");

        Assert.Equal(7, balance);
        var body = Assert.Single(server.To("POST", "/customers/me/balances/coins/consume")).Json;
        Assert.Equal(3, body.GetProperty("amount").GetInt64());
        Assert.Equal("unlock-level-12", body.GetProperty("idempotencyKey").GetString());
    }

    [Fact]
    public async Task Insufficient_balance_and_key_reuse_have_their_own_types()
    {
        var server = Harness.Server();
        server.On("POST", "/customers/me/balances/coins/consume", req =>
            req.Json.GetProperty("idempotencyKey").GetString() == "reused"
                ? FakeServer.Error(HttpStatusCode.Conflict, "Idempotency key reused", "IDEMPOTENCY_KEY_CONFLICT")
                : FakeServer.Error(HttpStatusCode.BadRequest, "Insufficient balance", "INSUFFICIENT_BALANCE"));
        var sdk = await Harness.Configured(server);
        await sdk.IdentifyAsync("u1");

        var low = await Assert.ThrowsAsync<SubfayException>(() => sdk.ConsumeAsync("coins", 99, "k1"));
        var reused = await Assert.ThrowsAsync<SubfayException>(() => sdk.ConsumeAsync("coins", 1, "reused"));

        Assert.Equal(SubfayExceptionType.InsufficientBalance, low.Type);
        Assert.Equal(SubfayExceptionType.Conflict, reused.Type);
    }

    [Fact]
    public async Task Single_balance_defaults_to_zero()
    {
        var server = Harness.Server();
        server.On("GET", "/customers/me/balances/gems", new { productId = "gems", balance = 0 });
        var sdk = await Harness.Configured(server);
        await sdk.IdentifyAsync("u1");
        Assert.Equal(0, await sdk.GetBalanceAsync("gems"));
    }

    [Fact]
    public async Task Rate_limit_carries_retry_after()
    {
        var server = Harness.Server();
        server.On("GET", "/customers/me/balances", _ =>
        {
            var r = FakeServer.Error(HttpStatusCode.TooManyRequests, "slow down");
            r.Headers.RetryAfter = new System.Net.Http.Headers.RetryConditionHeaderValue(TimeSpan.FromSeconds(12));
            return r;
        });
        var sdk = await Harness.Configured(server);
        await sdk.IdentifyAsync("u1");

        var ex = await Assert.ThrowsAsync<SubfayException>(() => sdk.GetBalancesAsync());
        Assert.Equal(SubfayExceptionType.RateLimited, ex.Type);
        Assert.Equal(12, ex.RetryAfterSeconds);
    }
}
