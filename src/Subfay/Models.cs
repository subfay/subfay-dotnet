using System.Text.Json;
using System.Text.Json.Serialization;

namespace Subfay;

/// <summary>
/// The identified user. <see cref="Id"/> is Subfay's customer id, <see cref="ExternalId"/>
/// is your own user id. This is the identity returned by <c>IdentifyAsync</c>; the full
/// profile (email, locale, custom attributes) comes from <c>GetCustomerProfileAsync</c>.
/// </summary>
public class Customer
{
    /// <summary>Subfay's customer id (a GUID).</summary>
    public string Id { get; set; } = string.Empty;

    /// <summary>Your own user id, as passed to <c>IdentifyAsync</c>.</summary>
    public string ExternalId { get; set; } = string.Empty;

    /// <summary>True the first time this external id was seen.</summary>
    public bool IsNewCustomer { get; set; }

    /// <summary>Not filled by <c>IdentifyAsync</c>; see <c>GetCustomerProfileAsync</c>.</summary>
    public string? Email { get; set; }

    /// <summary>Not filled by <c>IdentifyAsync</c>; see <c>GetCustomerProfileAsync</c>.</summary>
    public string? DisplayName { get; set; }
}

/// <summary>The customer's profile, from GET /customers/me.</summary>
public class CustomerProfile
{
    public string Id { get; set; } = string.Empty;
    public string ExternalId { get; set; } = string.Empty;
    public string? Email { get; set; }
    public string? Phone { get; set; }
    public string? DisplayName { get; set; }
    public string? Country { get; set; }
    public string? Locale { get; set; }
    public DateTime? FirstSeenAt { get; set; }
    public DateTime? LastSeenAt { get; set; }

    /// <summary>Lifetime spend in the currency's minor units (e.g. cents).</summary>
    public long TotalSpent { get; set; }
    public string TotalSpentCurrency { get; set; } = "USD";
    public Dictionary<string, JsonElement>? CustomAttributes { get; set; }
    public bool IsActive { get; set; }
}

/// <summary>Fields to change on the customer's profile. Leave a field null to keep it.</summary>
public class CustomerUpdate
{
    public string? Email { get; set; }
    public string? Phone { get; set; }
    public string? Country { get; set; }
    public string? Locale { get; set; }
    public string? DisplayName { get; set; }

    /// <summary>Merged into the stored attributes; a null value removes that attribute.</summary>
    public Dictionary<string, object?>? CustomAttributes { get; set; }
}

/// <summary>One active entitlement with its expiry.</summary>
public class EntitlementInfo
{
    public string Key { get; set; } = string.Empty;
    public bool IsActive { get; set; }

    /// <summary>When access ends; null for lifetime access.</summary>
    public DateTime? ExpiresAt { get; set; }

    public DateTime? ActiveFrom { get; set; }

    /// <summary>The purchase that granted it, when the API says.</summary>
    public string? Source { get; set; }
}

public enum PurchasePlatform
{
    Ios,
    Android
}

/// <summary>
/// A completed store purchase, in the shape the Subfay backend validates. Build it
/// with <see cref="Apple"/> or <see cref="Google"/> so the format is always right.
/// </summary>
public sealed class PurchaseReceipt
{
    public PurchasePlatform Platform { get; }

    /// <summary>
    /// iOS: the StoreKit transaction id. Android: "packageName|productId|purchaseToken",
    /// which is what the backend parses.
    /// </summary>
    public string? TransactionId { get; }

    /// <summary>Deprecated by the backend; base64 App Store receipt for old StoreKit 1 flows.</summary>
    public string? ReceiptData { get; }

    /// <summary>The store product id, when known. Not sent; useful for your own bookkeeping.</summary>
    public string? ProductId { get; }

    private PurchaseReceipt(PurchasePlatform platform, string? transactionId, string? receiptData, string? productId)
    {
        Platform = platform;
        TransactionId = transactionId;
        ReceiptData = receiptData;
        ProductId = productId;
    }

    /// <summary>An App Store purchase. Pass the transaction id StoreKit reported.</summary>
    public static PurchaseReceipt Apple(string transactionId, string? productId = null)
    {
        if (string.IsNullOrWhiteSpace(transactionId))
            throw new ArgumentException("A transaction id is required.", nameof(transactionId));
        return new PurchaseReceipt(PurchasePlatform.Ios, transactionId.Trim(), null, productId);
    }

    /// <summary>
    /// An old-style App Store receipt (base64). Prefer <see cref="Apple"/> with the
    /// transaction id; the backend marks receipts as deprecated.
    /// </summary>
    public static PurchaseReceipt AppleReceipt(string base64Receipt)
    {
        if (string.IsNullOrWhiteSpace(base64Receipt))
            throw new ArgumentException("A receipt is required.", nameof(base64Receipt));
        return new PurchaseReceipt(PurchasePlatform.Ios, null, base64Receipt, null);
    }

    /// <summary>
    /// A Google Play purchase. The backend needs all three parts to ask Google about
    /// it; the purchase token alone is rejected.
    /// </summary>
    public static PurchaseReceipt Google(string packageName, string productId, string purchaseToken)
    {
        Require(packageName, nameof(packageName));
        Require(productId, nameof(productId));
        Require(purchaseToken, nameof(purchaseToken));
        return new PurchaseReceipt(
            PurchasePlatform.Android,
            $"{packageName.Trim()}|{productId.Trim()}|{purchaseToken.Trim()}",
            null,
            productId.Trim());

        static void Require(string value, string name)
        {
            if (string.IsNullOrWhiteSpace(value))
                throw new ArgumentException($"{name} is required.", name);
            if (value.Contains('|'))
                throw new ArgumentException($"{name} may not contain '|'.", name);
        }
    }

    internal string PlatformName => Platform == PurchasePlatform.Ios ? "ios" : "android";

    public override string ToString() => $"{PlatformName}:{TransactionId ?? "(receipt)"}";
}

/// <summary>The backend's verdict on a purchase.</summary>
public class ValidatePurchaseResult
{
    /// <summary>False when the store said the purchase is not valid; see <see cref="ErrorMessage"/>.</summary>
    public bool IsValid { get; set; }
    public List<EntitlementInfo> ActiveEntitlements { get; set; } = new();
    public Dictionary<string, DateTime?> ExpirationDates { get; set; } = new();
    public string? ErrorMessage { get; set; }
}

/// <summary>The outcome of <c>RestorePurchasesAsync</c>.</summary>
public class RestoreResult
{
    /// <summary>One verdict per receipt, in the order given. Duplicates are sent once.</summary>
    public List<(PurchaseReceipt Receipt, ValidatePurchaseResult? Result, SubfayException? Error)> Items { get; } = new();

    /// <summary>Active entitlement keys after the restore.</summary>
    public IReadOnlyList<string> Entitlements { get; set; } = Array.Empty<string>();

    public int ValidCount => Items.Count(i => i.Result?.IsValid == true);
}

public class ConsumableBalance
{
    public string ProductId { get; set; } = string.Empty;
    public long Balance { get; set; }
    public DateTime UpdatedAt { get; set; }
}

/// <summary>The app's current offering: its plans, the user's plan and the paywall design.</summary>
public class CurrentOffering
{
    /// <summary>The plan the identified user is on, for upgrade/downgrade display. Null when none.</summary>
    public CurrentPlanInfo? CurrentPlan { get; set; }
    public List<OfferingPlan> Plans { get; set; } = new();

    /// <summary>The dashboard-designed paywall, or null when the offering has none.</summary>
    public PaywallInfo? Paywall { get; set; }
}

public class OfferingPlan
{
    public string Identifier { get; set; } = string.Empty;
    public string DisplayName { get; set; } = string.Empty;

    /// <summary>E.g. Monthly, Annual, Lifetime.</summary>
    public string PlanType { get; set; } = string.Empty;

    /// <summary>Higher is better; drives Upgrade/Downgrade labels.</summary>
    public int Grade { get; set; }
    public int Position { get; set; }
    public string? PromoBadge { get; set; }
    public string? PromoDescription { get; set; }

    /// <summary>A crossed-out "was" price set in the dashboard. Not the store price.</summary>
    public string? OriginalDisplayPrice { get; set; }
    public DateTime? PromoEndDate { get; set; }
    public List<OfferingPlanProduct> Products { get; set; } = new();

    /// <summary>The first product's store id — what you pass to StoreKit or Play Billing.</summary>
    [JsonIgnore]
    public string? StoreProductId => Products.FirstOrDefault()?.StoreProductId;
}

public class OfferingPlanProduct
{
    public string StoreProductId { get; set; } = string.Empty;
    public string Name { get; set; } = string.Empty;
    public string? Description { get; set; }

    /// <summary>subscription, consumable, nonconsumable…</summary>
    public string Type { get; set; } = string.Empty;
}

public class CurrentPlanInfo
{
    public string Identifier { get; set; } = string.Empty;
    public string DisplayName { get; set; } = string.Empty;
    public string PlanType { get; set; } = string.Empty;
    public int Grade { get; set; }
    public OfferingPlanProduct? Product { get; set; }
}

/// <summary>The paywall attached to the offering.</summary>
public class PaywallInfo
{
    public string? Template { get; set; }

    /// <summary>Raw JSON (theme, content, planOverrides). Use <see cref="GetConfig"/>.</summary>
    public string? Config { get; set; }

    /// <summary>The parsed design, or null when there is none or it cannot be read.</summary>
    public PaywallConfig? GetConfig() => PaywallConfig.TryParse(Config);
}

public class EntitlementsChangedEventArgs : EventArgs
{
    public IEnumerable<string> Entitlements { get; }

    public EntitlementsChangedEventArgs(IEnumerable<string> entitlements)
    {
        Entitlements = entitlements;
    }
}

/// <summary>The customer after identify, session restore or logout (null).</summary>
public class CustomerChangedEventArgs : EventArgs
{
    public CustomerChangedEventArgs(Customer? customer) => Customer = customer;

    public Customer? Customer { get; }
}
