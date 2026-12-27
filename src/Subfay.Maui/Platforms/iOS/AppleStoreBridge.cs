using System.Collections.Concurrent;
using System.Globalization;
using System.Runtime.InteropServices;
using System.Text.Json;

namespace Subfay.Maui;

/// <summary>
/// StoreKit 2 behind <see cref="IStoreBridge"/>. StoreKit 2 is Swift-only, so the
/// calls go through the small SubfayStoreKit framework shipped in this package
/// (see native/ios), which answers in JSON.
/// </summary>
internal sealed class AppleStoreBridge : IStoreBridge
{
    private const string Lib = "__Internal";

    // Strings go in as UTF-8; callbacks are C function pointers taking (context, UTF-8 JSON).
    [DllImport(Lib)] private static extern void sfy_products([MarshalAs(UnmanagedType.LPUTF8Str)] string idsJson, nint context, nint callback);
    [DllImport(Lib)] private static extern void sfy_purchase([MarshalAs(UnmanagedType.LPUTF8Str)] string productId, [MarshalAs(UnmanagedType.LPUTF8Str)] string accountToken, nint context, nint callback);
    [DllImport(Lib)] private static extern void sfy_finish([MarshalAs(UnmanagedType.LPUTF8Str)] string transactionId, nint context, nint callback);
    [DllImport(Lib)] private static extern void sfy_transactions(int sync, nint context, nint callback);
    [DllImport(Lib)] private static extern void sfy_start_listening(nint callback);

    private static readonly ConcurrentDictionary<nint, TaskCompletionSource<JsonElement>> Pending = new();
    private static long _nextContext;
    private static Func<StoreTransaction, Task>? _listener;

    public bool IsSupported => OperatingSystem.IsIOSVersionAtLeast(15);

    // ---------------------------------------------------------------- calls

    public async Task<IReadOnlyList<StoreProduct>> GetProductsAsync(IReadOnlyCollection<string> productIds, CancellationToken ct)
    {
        if (!IsSupported) return Array.Empty<StoreProduct>();
        var json = JsonSerializer.Serialize(productIds);
        var result = await CallAsync((ctx, cb) => sfy_products(json, ctx, cb), ct).ConfigureAwait(false);
        ThrowIfError(result);
        return result.GetProperty("products").EnumerateArray().Select(ToStoreProduct).ToList();
    }

    // StoreKit moves the user within a subscription group by itself.
    public bool ReplacesByToken => false;

    public async Task<BridgePurchaseResult> PurchaseAsync(StoreProduct product, Guid accountToken, StoreReplacement? replacing, CancellationToken ct)
    {
        if (!IsSupported)
            return new BridgePurchaseResult { Status = BridgePurchaseStatus.Failed, Error = "In-app purchases need iOS 15 or later." };

        var token = accountToken.ToString("D");
        var result = await CallAsync((ctx, cb) => sfy_purchase(product.Id, token, ctx, cb), ct).ConfigureAwait(false);

        var status = result.TryGetProperty("status", out var s) ? s.GetString() : "failed";
        return status switch
        {
            "purchased" => new BridgePurchaseResult { Status = BridgePurchaseStatus.Purchased, Transaction = ToTransaction(result.GetProperty("transaction")) },
            "pending" => new BridgePurchaseResult { Status = BridgePurchaseStatus.Pending },
            "cancelled" => new BridgePurchaseResult { Status = BridgePurchaseStatus.Cancelled },
            _ => new BridgePurchaseResult { Status = BridgePurchaseStatus.Failed, Error = Text(result, "error") ?? "The App Store could not complete the purchase." }
        };
    }

    public async Task FinishAsync(StoreTransaction transaction, bool consumable, CancellationToken ct)
    {
        // StoreKit finishes consumables and everything else the same way.
        var result = await CallAsync((ctx, cb) => sfy_finish(transaction.Id, ctx, cb), ct).ConfigureAwait(false);
        if (!result.TryGetProperty("finished", out var f) || !f.GetBoolean())
            throw new InvalidOperationException($"StoreKit could not finish transaction {transaction.Id}.");
    }

    public async Task<IReadOnlyList<StoreTransaction>> GetTransactionsAsync(bool syncWithStore, CancellationToken ct)
    {
        if (!IsSupported) return Array.Empty<StoreTransaction>();
        var result = await CallAsync((ctx, cb) => sfy_transactions(syncWithStore ? 1 : 0, ctx, cb), ct).ConfigureAwait(false);
        ThrowIfError(result);
        return result.GetProperty("transactions").EnumerateArray()
            .Select(ToTransaction)
            .Where(t => !t.IsRevoked)
            .ToList();
    }

    public void StartListening(Func<StoreTransaction, Task> onTransaction)
    {
        if (!IsSupported) return;
        _listener = onTransaction;
        sfy_start_listening(Callbacks.Update);
    }

    // ---------------------------------------------------------------- plumbing

    private delegate void StartCall(nint context, nint callback);

    private static async Task<JsonElement> CallAsync(StartCall start, CancellationToken ct)
    {
        var context = (nint)Interlocked.Increment(ref _nextContext);
        var tcs = new TaskCompletionSource<JsonElement>(TaskCreationOptions.RunContinuationsAsynchronously);
        Pending[context] = tcs;
        try
        {
            start(context, Callbacks.Result);
        }
        catch
        {
            Pending.TryRemove(context, out _);
            throw;
        }
        using (ct.Register(() => { if (Pending.TryRemove(context, out var t)) t.TrySetCanceled(ct); }))
        {
            return await tcs.Task.ConfigureAwait(false);
        }
    }

    [UnmanagedCallersOnly]
    private static void OnResult(nint context, nint json)
    {
        var element = Parse(json);
        if (Pending.TryRemove(context, out var tcs)) tcs.TrySetResult(element);
    }

    [UnmanagedCallersOnly]
    private static void OnUpdate(nint context, nint json)
    {
        var listener = _listener;
        if (listener == null) return;
        try
        {
            var tx = ToTransaction(Parse(json));
            if (tx.IsRevoked) return; // Subfay learns about refunds from Apple's notifications
            _ = Task.Run(() => listener(tx));
        }
        catch (Exception)
        {
            // Never let an exception cross back into Swift.
        }
    }

    private static JsonElement Parse(nint json)
    {
        var text = json == 0 ? "{}" : Marshal.PtrToStringUTF8(json) ?? "{}";
        using var doc = JsonDocument.Parse(text);
        return doc.RootElement.Clone();
    }

    /// <summary>The only unsafe code: taking the addresses of the two callbacks.</summary>
    private static unsafe class Callbacks
    {
        public static readonly nint Result = (nint)(delegate* unmanaged<nint, nint, void>)&OnResult;
        public static readonly nint Update = (nint)(delegate* unmanaged<nint, nint, void>)&OnUpdate;
    }

    private static void ThrowIfError(JsonElement result)
    {
        var error = Text(result, "error");
        if (error != null) throw new InvalidOperationException($"App Store: {error}");
    }

    private static string? Text(JsonElement e, string name) =>
        e.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() : null;

    private static StoreProduct ToStoreProduct(JsonElement p) => new()
    {
        Id = Text(p, "id") ?? string.Empty,
        DisplayName = Text(p, "name") ?? string.Empty,
        Description = Text(p, "description") ?? string.Empty,
        DisplayPrice = Text(p, "displayPrice") ?? string.Empty,
        Price = decimal.TryParse(Text(p, "price"), NumberStyles.Number, CultureInfo.InvariantCulture, out var price) ? price : 0m,
        CurrencyCode = Text(p, "currency") ?? string.Empty,
        Kind = Text(p, "type") switch
        {
            "subscription" => StoreProductKind.Subscription,
            "consumable" => StoreProductKind.Consumable,
            "nonConsumable" => StoreProductKind.NonConsumable,
            _ => StoreProductKind.Unknown
        },
        SubscriptionPeriod = Text(p, "period")
    };

    private static StoreTransaction ToTransaction(JsonElement t)
    {
        var id = Text(t, "id") ?? string.Empty;
        var productId = Text(t, "productId") ?? string.Empty;
        var revoked = t.TryGetProperty("revoked", out var r) && r.GetBoolean();
        return new StoreTransaction
        {
            Id = id,
            ProductId = productId,
            Receipt = PurchaseReceipt.Apple(id, productId),
            NeedsFinish = t.TryGetProperty("unfinished", out var u) && u.GetBoolean(),
            IsPending = false,
            IsRevoked = revoked
        };
    }
}
