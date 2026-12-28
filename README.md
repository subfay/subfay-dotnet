# Subfay .NET SDK

Subscriptions and in-app purchases for .NET MAUI (and any .NET 8+ app) with
[Subfay](https://subfay.com): customers, entitlements, purchase validation,
restore, offerings, the dashboard paywall and consumable balances. Same features
as the React Native SDK.

| Package | What it is |
| --- | --- |
| `Subfay` | The SDK. Plain .NET 8, no UI, no store code. |
| `Subfay.Maui` | For MAUI (.NET 10+, iOS 15+, Android 6+): App Store and Google Play purchases, `SubfayPaywallView`, SecureStorage session, UI-thread events. |

```bash
dotnet add package Subfay.Maui   # pulls in Subfay
```

`Subfay.Maui` runs the whole purchase: it opens the App Store (StoreKit 2) or
Google Play (Play Billing 9) sheet, sends the result to Subfay, which checks it
with Apple or Google on the server, and only then finishes or acknowledges the
transaction. The app never decides who has access; the server does. Your code
is the key, `IdentifyAsync` and one `PurchaseAsync` call.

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

```csharp
var offering = await SubfayClient.Instance.GetCurrentOfferingAsync();
var plan = offering!.Plans[0]; // or the plan the user picked

var outcome = await SubfayStore.Instance.PurchaseAsync(plan);

switch (outcome.Status)
{
    case PurchaseStatus.Purchased:    /* Subfay granted it; entitlements are refreshed */ break;
    case PurchaseStatus.Cancelled:    /* user closed the sheet */ break;
    case PurchaseStatus.Pending:      /* Ask to Buy or a delayed payment; arrives via PurchaseUpdated */ break;
    case PurchaseStatus.NotConfirmed: /* paid, but Subfay could not confirm yet; retried automatically */ break;
    case PurchaseStatus.Failed:       /* store error; nothing charged */ break;
}
```

What `PurchaseAsync` does for you:

- Picks the plan's product that this store knows (a plan can list an App Store and a Google Play id).
- Puts the Subfay customer id into the purchase (`appAccountToken` / `obfuscatedAccountId`), so Apple's and Google's own notifications (renewals, refunds) reach the same customer.
- Sends the transaction to Subfay before anything else. Finishes (iOS), acknowledges or consumes (Android) only after Subfay accepted it.
- If the app is offline or closes mid-purchase, the transaction stays open and is settled on the next launch or `IdentifyAsync`. Renewals and Ask to Buy approvals are settled the same way and reported through `SubfayStore.Instance.PurchaseUpdated`.
- A second tap while the sheet is open does not start a second purchase.

`IdentifyAsync` must come first; buying without it throws `SubfayException` with
`NotIdentified`, so a purchase never lands on an unknown customer. Prices for
your own UI: `SubfayStore.Instance.GetProductAsync(plan)` returns the localized
`DisplayPrice`.

Consumable products (plan product type `Consumable`) are consumed on Google Play
after Subfay accepts them, so they can be bought again.

### Upgrades and downgrades

On Google Play, buying a second subscription does not end the first one: both run
and both are charged. `PurchaseAsync` therefore replaces the user's only other
subscription by default, so moving from basic to pro (or back) is one plan change.
Play ends the old subscription and Subfay's server moves the entitlement to the new
tier. The App Store does this within a subscription group by itself, so nothing
changes there.

```csharp
// Default: replace the only other subscription, unused time credited as time.
await SubfayStore.Instance.PurchaseAsync(proPlan);

// Charge the price difference now instead.
await SubfayStore.Instance.PurchaseAsync(proPlan, PlanChange.Automatic(ReplacementMode.ChargeProratedPrice));

// Name the subscription being changed (needed when the user holds several).
await SubfayStore.Instance.PurchaseAsync("basic_monthly", PlanChange.Replace("pro_monthly", ReplacementMode.Deferred));

// Apps that sell independent subscriptions side by side.
await SubfayStore.Instance.PurchaseAsync("sports", PlanChange.None);
```

### Restore

```csharp
var restore = await SubfayStore.Instance.RestorePurchasesAsync();
// restore.ValidCount, restore.Entitlements, restore.Items (per-purchase verdicts)
```

It asks the store what this Apple ID or Google account owns (on iOS this can
show the App Store sign-in) and has Subfay validate all of it.

### Bringing your own store code

If you already buy with another library, skip `SubfayStore` and send the result
yourself, before you finish or acknowledge:

```csharp
await sdk.ValidateApplePurchaseAsync(transaction.Id);
await sdk.ValidateGooglePurchaseAsync(AppInfo.PackageName, purchase.ProductId, purchase.PurchaseToken);
await sdk.RestorePurchasesAsync(receipts);
```

Put `sdk.AccountToken` into those purchases yourself. A receipt the store
rejects comes back as `IsValid == false`; exceptions are for transport or setup
problems (`SubfayException.Type` says which).

### Moving from RevenueCat or StoreKit 1

StoreKit 2 (iOS 15+) also sees purchases that were made with the original
StoreKit API, with the same transaction ids. So users who bought through
RevenueCat or StoreKit 1 keep their subscriptions: on first launch with Subfay,
call `SubfayStore.Instance.RestorePurchasesAsync()` and their purchases are
validated and linked to their customer.

In App Store Connect, set **App Store Server Notifications** to **Version 2** and
point both the production and sandbox URLs at your Subfay endpoint, so renewals
and refunds keep arriving after the switch.

## Paywall

`SubfayPaywallView` draws the paywall you designed in the Subfay dashboard
(single, comparison or features template) from the current offering, with the
prices the store shows on this device and upgrade/downgrade labels for the
user's current plan. Its buy button and restore link go through `SubfayStore`.

```csharp
var paywall = new SubfayPaywallView
{
    FallbackContent = new MyOwnPaywall(), // when no offering or design is set
};
paywall.PurchaseCompleted += async (_, outcome) =>
{
    if (outcome.IsSuccess) await Navigation.PopModalAsync();
};
paywall.HandlerFailed += (_, e) => Log(e); // e.g. IdentifyAsync was not called
paywall.Closed += async (_, _) => await Navigation.PopModalAsync();
await Navigation.PushModalAsync(new ContentPage { Content = paywall });
```

Set `PurchaseHandler` / `RestoreHandler` only if you run the store yourself. For
your own UI, `GetPaywallAsync()` returns the same selection and label logic as a
`PaywallState`, and `GetCurrentOfferingAsync()` returns the raw offering (null
when none is marked current).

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

`Subfay` alone works in any .NET 8 app (no store code; validate receipts yourself). Pass `ConfigOptions.Storage` (the
default writes a file under LocalApplicationData) and, for UI apps,
`ConfigOptions.MainThreadDispatcher`.

## Samples

[`samples/`](samples/README.md) has a .NET MAUI app that runs each flow (configure, identify,
entitlements, paywall, purchase, restore, balances) on its own screen, with a log of every call.

## Building from source

`dotnet build` builds the plain `net10.0` parts and runs anywhere. The store code
needs the .NET workloads: `-p:SubfayPlatforms=true` adds `net10.0-android`, and
on a Mac with Xcode also `net10.0-ios`, which first builds the StoreKit 2 bridge
(`native/ios/build.sh`, Swift).

## License

MIT
