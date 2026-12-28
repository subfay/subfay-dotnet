# Subfay .NET samples

A .NET MAUI app that runs every Subfay flow on its own screen, the way Stripe's
samples do: open a screen, press its button, and read the call and its result in
the log underneath. Use it to try the SDK before you integrate, or to test a flow
against your own Subfay setup.

| Screen | What it shows |
| --- | --- |
| 1. Configure | Publishable key + environment, starts `SubfayStore` |
| 2. Identify | Your user id ↔ Subfay customer, profile, log out |
| 3. Entitlements | What the user can access, live updates, sync |
| 4. Paywall | Current offering drawn from the dashboard (`SubfayPaywallView`), store prices, buy and restore |
| 5. Purchase | `SubfayStore.PurchaseAsync(plan)`: store sheet → Subfay checks it on its server → finished only if valid. Also "Check a transaction you already have" |
| 6. Restore | `SubfayStore.RestorePurchasesAsync()`: the store's purchases → Subfay |
| 7. Balances | Consumable balances and consume with an idempotency key |

Buying uses the SDK's own store (`Subfay.Maui.SubfayStore`): StoreKit 2 on iOS and Google
Play Billing on Android. The demo app is published as `com.subfay.demo.maui` for store
testing; see `.github/workflows/demo-store-builds.yml` for the signed Play and TestFlight builds.

## Projects

- `SubfaySample.Flows` — every flow as one method in `SampleFlows.cs`. Copy from here.
- `SubfaySample.Flows.Tests` — runs every flow against a fake Subfay server and a fake store (`dotnet test`).
- `SubfaySample.Maui` — the app: one page per flow in `Pages/`, the store calls in `StoreFlows.cs`.

## 1. Set up your app in the Subfay dashboard

1. Create the app with the same bundle id (iOS) and package name (Android) as your app.
2. Add your products with the exact store product ids, and attach them to entitlements (for example `premium`).
3. Create an offering, add plans, design its paywall and mark it as current.
4. Copy the **publishable** key: `pk_test_…` for Sandbox, `pk_live_…` for Production.
   Never put an `sk_` key in an app; the SDK refuses it.

## 2. Store notifications

- **App Store:** in App Store Connect → your app → App Information → App Store Server
  Notifications, paste the URL from the Subfay dashboard for both Production and Sandbox,
  and choose **Version 2**. Subfay does not read Version 1 notifications.
- **Google Play:** set up Real-time developer notifications (Pub/Sub) with the topic shown
  in the Subfay dashboard.

Without these Subfay still checks each purchase when the app sends it, but renewals,
refunds and cancellations reach it only through these notifications.

## 3. Run the sample

Needs the .NET 10 SDK with the MAUI workload (`dotnet workload install maui`), plus Xcode
for iOS or the Android SDK for Android. `-p:SubfayPlatforms=true` makes the SDK build its
StoreKit 2 / Play Billing code, which the demo uses.

1. Put your key in `SubfaySample.Maui/SampleSettings.cs` (or type it on the Configure screen).
2. To run it against your own Subfay app, set `ApplicationId` in `SubfaySample.Maui.csproj` to your bundle id / package name (it is `com.subfay.demo.maui`, Subfay's demo app).
3. Run:

```bash
dotnet build samples/SubfaySample.Maui -t:Run -f net10.0-android -p:SubfayPlatforms=true
dotnet build samples/SubfaySample.Maui -t:Run -f net10.0-ios -p:SubfayPlatforms=true   # on a Mac with Xcode
```

The sample builds against the SDK source in this repo. In your own app add the NuGet
packages `Subfay` and `Subfay.Maui` instead.

## 4. Test purchases

- **iOS:** use a Sandbox tester from App Store Connect → Users and Access → Sandbox, on a
  real device. A StoreKit configuration file in Xcode is not seen by Apple's servers, so
  Subfay cannot validate those purchases.
- **Android:** add License testers in the Play Console and install the app from an internal
  testing track at least once.

## How the pieces fit

- The app never decides access. Subfay's server checks each purchase with Apple or Google
  and grants the entitlements; the app reads them (`HasEntitlementAsync`, `Entitlements`).
- Identify before buying. The Subfay customer id is passed to the store as
  `appAccountToken` (Apple) / `obfuscatedAccountId` (Google), so store notifications land
  on the same customer.
- Finish a transaction only after Subfay says it is valid. An unfinished transaction is
  delivered again on the next launch, so nothing is lost if the network fails.
