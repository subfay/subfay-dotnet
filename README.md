# Subfay .NET SDK

.NET SDK for [Subfay](https://subfay.com) — subscriptions, in-app purchase
entitlements and customer identity. A plain `net8.0` library, so it works in
MAUI, ASP.NET, console apps and any .NET 8+ project.

## Install

```bash
dotnet add package Subfay
```

## Usage

```csharp
using Subfay;

// Configure once at startup with your publishable key
await Subfay.Instance.ConfigureAsync("pk_live_xxxxx", Environment.Production);

// Identify the signed-in user
await Subfay.Instance.IdentifyAsync("user_123");

// Gate a feature on an entitlement
if (await Subfay.Instance.HasEntitlementAsync("premium"))
{
    // unlock premium
}
```

Purchases are run by your store integration and validated server-side via
`POST /iap/validate` with your secret key; Subfay then reports the resulting
entitlement through this SDK. Cached state is persisted under the user's local
application data.

## Links

- 📖 Docs: https://docs.subfay.com
- 🐛 Issues: https://github.com/subfay/subfay-dotnet/issues

## License

MIT — see [LICENSE](LICENSE).
