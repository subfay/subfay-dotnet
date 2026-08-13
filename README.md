# Subfay .NET / MAUI SDK

.NET MAUI SDK for [Subfay](https://subfay.com) — entitlements, customers and
consumable balances for cross-platform .NET apps.

> Status: early. Published to NuGet as `InAppPlatform.Sdk`. Package/namespace
> rebranding to Subfay is tracked separately.

## Install

```bash
dotnet add package InAppPlatform.Sdk
```

## Usage

```csharp
// Configure once at startup with your publishable key
await Subfay.ConfigureAsync("pk_live_xxx", environment: "production");

// Identify the signed-in user
await Subfay.IdentifyAsync("user_123");

// Gate a feature on an entitlement
if (await Subfay.HasEntitlementAsync("premium"))
{
    // unlock premium
}
```

Purchases are run by your store integration and validated server-side via
`POST /iap/validate` with your secret key; Subfay then reports the resulting
entitlement through this SDK.

## Links

- 📖 Docs: https://docs.subfay.com
- 🐛 Issues: https://github.com/subfay/subfay-dotnet/issues

## License

MIT — see [LICENSE](LICENSE).
