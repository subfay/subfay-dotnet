# Subfay .NET SDK

Subscriptions and in-app purchases for .NET MAUI (and any .NET 8+ app) with
[Subfay](https://subfay.com): customers, entitlements, purchase validation,
restore, offerings, the dashboard paywall and consumable balances. Same features
as the React Native SDK.

| Package | What it is |
| --- | --- |
| `Subfay` | The SDK. Plain .NET 8, no UI. |
| `Subfay.Maui` | MAUI add-ons: `SubfayPaywallView`, SecureStorage session, UI-thread events. |

```bash
dotnet add package Subfay.Maui   # pulls in Subfay
```

The SDK does not run the store transaction itself. Your app buys with StoreKit /
Play Billing (any library), then hands the result to Subfay, which checks it with
Apple or Google on the server and grants what the product maps to.

## Setup

Use the **publishable** key (`pk_test_` for Sandbox, `pk_live_` for Production).
A secret `sk_` key is refused: it would ship inside the app.

```csharp
using Subfay;
using Subfay.Maui;
using SubfayClient = Subfay.Subfay; // see "Naming" below

// MauiProgram / App startup
await SubfayMaui.ConfigureAsync("pk_test_xxx", Subfay.Environment.Sandbox);

// After your own sign-in: pass your user id. Same id = same customer.
await SubfayClient.Instance.IdentifyAsync(user.Id);
```

`ConfigureAsync` restores the last session, so paid content shows on the first
frame, even offline (`IsStale` is true until the next refresh succeeds).

Refresh when the app comes back to the foreground:

```csharp
protected override async void OnResume() =>
    await SubfayClient.Instance.RefreshIfStaleAsync();
```

### Naming

The namespace and the class are both called `Subfay`, so `Subfay.Instance`
resolves to the namespace and does not compile (CS0234). Use the alias above, or
`Subfay.Subfay.Instance`.

## Entitlements

```csharp
var sdk = SubfayClient.Instance;

if (await sdk.HasEntitlementAsync("premium")) { /* unlock */ }

// MVVM: bind to the collection, or listen for changes (raised on the UI thread)
MyList.ItemsSource = sdk.Entitlements;
sdk.EntitlementsChanged += (_, e) => Refresh(e.Entitlements);

// Expiry dates
var details = await sdk.GetEntitlementDetailsAsync();
```

Network failures keep the cached entitlements instead of throwing, so an offline
user keeps what they paid for. A rejected key does throw.

## Purchases

Put `sdk.AccountToken` into the purchase so Apple's and Google's own server
notifications (renewals, refunds, cancellations) reach the same customer:
`appAccountToken` on iOS, `obfuscatedAccountId` on Android.

Validate as soon as the store reports success, before you finish (iOS) or
acknowledge (Android) the transaction:

```csharp
// iOS: the StoreKit transaction id
var result = await sdk.ValidateApplePurchaseAsync(transaction.Id);

// Android: the three values from the Play Billing purchase
var result = await sdk.ValidateGooglePurchaseAsync(
    packageName: AppInfo.PackageName,
    productId: purchase.ProductId,
    purchaseToken: purchase.PurchaseToken);

if (result.IsValid) { /* entitlements are already refreshed */ }
else { Show(result.ErrorMessage); }
```

A receipt the store rejects comes back as `IsValid == false`; exceptions are for
transport or setup problems (`SubfayException.Type` says which).

### Restore

Collect what the store returns for this account (StoreKit's current
entitlements, Play Billing's `queryPurchases`) and send it in one call:

```csharp
var receipts = storePurchases.Select(p => PurchaseReceipt.Apple(p.TransactionId));
var restore = await sdk.RestorePurchasesAsync(receipts);
// restore.ValidCount, restore.Entitlements, restore.Items (per-receipt verdicts)
```

### Moving from RevenueCat or StoreKit 1

StoreKit 2 (iOS 15+) also sees purchases that were made with the original
StoreKit API, with the same transaction ids. So users who bought through
RevenueCat or StoreKit 1 keep their subscriptions: on first launch with Subfay,
run a restore and their purchases are validated and linked to their customer.

In App Store Connect, set **App Store Server Notifications** to **Version 2** and
point both the production and sandbox URLs at your Subfay endpoint, so renewals
and refunds keep arriving after the switch.

## Paywall

`SubfayPaywallView` draws the paywall you designed in the Subfay dashboard
(single, comparison or features template) from the current offering. It shows
upgrade/downgrade labels for the user's current plan. It does not take payment:
your handler buys the chosen plan.

```csharp
var paywall = new SubfayPaywallView
{
    PurchaseHandler = async plan =>
    {
        var receipt = await MyStore.BuyAsync(plan.StoreProductId!, sdk.AccountToken);
        await sdk.ValidatePurchaseAsync(receipt);
    },
    RestoreHandler = () => MyStore.RestoreAsync(),
    FallbackContent = new MyOwnPaywall(), // when no offering or design is set
};
paywall.Closed += async (_, _) => await Navigation.PopModalAsync();
await Navigation.PushModalAsync(new ContentPage { Content = paywall });
```

Plans carry the store product id but no price; read the localized price from the
store if you show it. For your own UI, `GetPaywallAsync()` returns the same
selection and label logic as a `PaywallState`, and `GetCurrentOfferingAsync()`
returns the raw offering (null when none is marked current).

## Consumable balances

```csharp
var coins = await sdk.GetBalanceAsync("coins");

// The key names the action, so a retry after a dropped response does not charge twice.
var left = await sdk.ConsumeAsync("coins", 3, idempotencyKey: "unlock-level-12");
```

Granting credits needs the secret key and belongs on your server.

## Other calls

| Call | What it does |
| --- | --- |
| `GetCurrentCustomerAsync()` | The identified customer, or null |
| `GetCustomerProfileAsync(refresh)` | Email, locale, custom attributes |
| `UpdateCustomerAsync(update)` | Updates the profile |
| `SyncEntitlementsAsync()` | Refetches entitlements now |
| `ObserveEntitlements(listener)` | Change listener; dispose to stop |
| `LogoutAsync()` | Clears the customer and cache |

## Without MAUI

`Subfay` alone works in any .NET 8 app. Pass `ConfigOptions.Storage` (the
default writes a file under LocalApplicationData) and, for UI apps,
`ConfigOptions.MainThreadDispatcher`.

## Samples

[`samples/`](samples/README.md) has a .NET MAUI app that runs each flow (configure, identify,
entitlements, paywall, purchase, restore, balances) on its own screen, with a log of every call.

## License

MIT
