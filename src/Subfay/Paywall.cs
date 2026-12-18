using System.Text.Json;

namespace Subfay;

/// <summary>
/// A paywall designed in the Subfay dashboard (Offerings → Design paywall). The
/// same JSON the React Native &lt;Paywall&gt; renders.
/// </summary>
public class PaywallConfig
{
    public int Version { get; set; } = 1;

    /// <summary>"single", "comparison" or "features". See <see cref="PaywallTemplates"/>.</summary>
    public string Template { get; set; } = PaywallTemplates.Comparison;
    public PaywallTheme Theme { get; set; } = new();
    public PaywallContent Content { get; set; } = new();
    public Dictionary<string, PaywallPlanOverride> PlanOverrides { get; set; } = new();

    private static readonly JsonSerializerOptions Options = new() { PropertyNameCaseInsensitive = true };

    /// <summary>Parses the dashboard JSON; null when empty or unreadable.</summary>
    public static PaywallConfig? TryParse(string? json)
    {
        if (string.IsNullOrWhiteSpace(json)) return null;
        try
        {
            var config = JsonSerializer.Deserialize<PaywallConfig>(json, Options);
            if (config == null) return null;
            config.Theme ??= new PaywallTheme();
            config.Content ??= new PaywallContent();
            config.Content.Features ??= new List<PaywallFeature>();
            config.Content.Footer ??= new PaywallFooter();
            config.PlanOverrides ??= new Dictionary<string, PaywallPlanOverride>();
            return config;
        }
        catch (JsonException)
        {
            return null;
        }
    }
}

public static class PaywallTemplates
{
    /// <summary>One highlighted plan, then features.</summary>
    public const string Single = "single";
    /// <summary>All plans as selectable cards.</summary>
    public const string Comparison = "comparison";
    /// <summary>Feature list, then all plans.</summary>
    public const string Features = "features";
}

public class PaywallTheme
{
    public string PrimaryColor { get; set; } = "#6366F1";
    public string BackgroundColor { get; set; } = "#FFFFFF";
    public string TextColor { get; set; } = "#0F172A";
    public string MutedTextColor { get; set; } = "#64748B";
    public double CornerRadius { get; set; } = 12;

    /// <summary>"system" or "rounded".</summary>
    public string Font { get; set; } = "system";
}

public class PaywallFeature
{
    public string Icon { get; set; } = string.Empty;
    public string Text { get; set; } = string.Empty;
}

public class PaywallFooter
{
    public string? TermsUrl { get; set; }
    public string? PrivacyUrl { get; set; }
    public string? Disclaimer { get; set; }
}

public class PaywallContent
{
    public string Title { get; set; } = string.Empty;
    public string Subtitle { get; set; } = string.Empty;
    public string? HeroImageUrl { get; set; }
    public string? LogoUrl { get; set; }
    public List<PaywallFeature> Features { get; set; } = new();
    public string CtaLabel { get; set; } = "Continue";
    public string? HighlightPlanIdentifier { get; set; }
    public bool ShowRestore { get; set; } = true;
    public bool ShowCloseButton { get; set; } = true;
    public bool ShowFooter { get; set; } = true;

    /// <summary>Mark the user's current plan and label the others Upgrade/Downgrade.</summary>
    public bool ShowPlanStatus { get; set; } = true;
    public PaywallFooter Footer { get; set; } = new();
}

public class PaywallPlanOverride
{
    public string? Badge { get; set; }
    public string? Subtitle { get; set; }
}

public enum PlanStatus
{
    None,
    Current,
    Upgrade,
    Downgrade
}

/// <summary>
/// The paywall's behaviour without any UI: which plan starts selected, which can be
/// selected, the Current/Upgrade/Downgrade labels, badges and the button text. The
/// MAUI <c>SubfayPaywallView</c> renders from this; use it directly to build your
/// own paywall UI that behaves the same way as the React Native one.
/// </summary>
public sealed class PaywallState
{
    public CurrentOffering? Offering { get; }

    /// <summary>The design, or null when the offering has no paywall (render your own UI).</summary>
    public PaywallConfig? Config { get; }

    public IReadOnlyList<OfferingPlan> Plans { get; }
    public string? CurrentPlanIdentifier { get; }
    public string? SelectedPlanIdentifier { get; private set; }

    /// <summary>Raised when the selection changes.</summary>
    public event EventHandler? SelectionChanged;

    public PaywallState(CurrentOffering? offering)
    {
        Offering = offering;
        Config = offering?.Paywall?.GetConfig();
        Plans = (offering?.Plans ?? new List<OfferingPlan>()).ToList();
        CurrentPlanIdentifier = offering?.CurrentPlan?.Identifier;
        SelectedPlanIdentifier = InitialSelection();
    }

    /// <summary>True when there is a design to render.</summary>
    public bool HasPaywall => Config != null;

    public string Template => Config?.Template ?? PaywallTemplates.Comparison;

    public OfferingPlan? SelectedPlan =>
        Plans.FirstOrDefault(p => p.Identifier == SelectedPlanIdentifier)
        ?? Plans.FirstOrDefault(p => p.Identifier != CurrentPlanIdentifier)
        ?? Plans.FirstOrDefault();

    /// <summary>The plan the "single" template shows: the highlighted one, else the first.</summary>
    public OfferingPlan? HighlightPlan =>
        Plans.FirstOrDefault(p => p.Identifier == Config?.Content.HighlightPlanIdentifier) ?? Plans.FirstOrDefault();

    private bool StatusEnabled =>
        Config?.Content.ShowPlanStatus != false &&
        !string.IsNullOrEmpty(CurrentPlanIdentifier) &&
        Offering?.CurrentPlan != null;

    public PlanStatus StatusFor(OfferingPlan plan)
    {
        if (!StatusEnabled) return PlanStatus.None;
        if (plan.Identifier == CurrentPlanIdentifier) return PlanStatus.Current;
        var currentGrade = Offering!.CurrentPlan!.Grade;
        if (plan.Grade > currentGrade) return PlanStatus.Upgrade;
        if (plan.Grade < currentGrade) return PlanStatus.Downgrade;
        return PlanStatus.None;
    }

    /// <summary>The user's current plan cannot be bought again.</summary>
    public bool CanSelect(OfferingPlan plan) => StatusFor(plan) != PlanStatus.Current;

    public bool IsSelected(OfferingPlan plan) =>
        SelectedPlanIdentifier == plan.Identifier && StatusFor(plan) != PlanStatus.Current;

    /// <summary>Selects a plan. Returns false (and changes nothing) for the current plan.</summary>
    public bool Select(OfferingPlan plan)
    {
        if (!CanSelect(plan) || !Plans.Contains(plan)) return false;
        if (SelectedPlanIdentifier == plan.Identifier) return true;
        SelectedPlanIdentifier = plan.Identifier;
        SelectionChanged?.Invoke(this, EventArgs.Empty);
        return true;
    }

    /// <summary>The dashboard's per-plan badge, else the plan's promo badge.</summary>
    public string? BadgeFor(OfferingPlan plan) =>
        NonEmpty(Override(plan)?.Badge) ?? NonEmpty(plan.PromoBadge);

    /// <summary>The dashboard's per-plan subtitle, else the plan's promo description.</summary>
    public string? SubtitleFor(OfferingPlan plan) =>
        NonEmpty(Override(plan)?.Subtitle) ?? NonEmpty(plan.PromoDescription);

    /// <summary>"Upgrade", "Downgrade", or the designed call to action (default "Continue").</summary>
    public string CtaLabel
    {
        get
        {
            var plan = SelectedPlan;
            var status = plan == null ? PlanStatus.None : StatusFor(plan);
            return status switch
            {
                PlanStatus.Upgrade => "Upgrade",
                PlanStatus.Downgrade => "Downgrade",
                _ => NonEmpty(Config?.Content.CtaLabel) ?? "Continue"
            };
        }
    }

    public static string StatusLabel(PlanStatus status) => status switch
    {
        PlanStatus.Current => "Current plan",
        PlanStatus.Upgrade => "Upgrade \u2191",
        PlanStatus.Downgrade => "Downgrade \u2193",
        _ => string.Empty
    };

    private PaywallPlanOverride? Override(OfferingPlan plan) =>
        Config?.PlanOverrides != null && Config.PlanOverrides.TryGetValue(plan.Identifier, out var o) ? o : null;

    private string? InitialSelection()
    {
        var selectable = Plans.Where(p => p.Identifier != CurrentPlanIdentifier).ToList();
        var highlight = Config?.Content.HighlightPlanIdentifier;
        if (!string.IsNullOrEmpty(highlight) && selectable.Any(p => p.Identifier == highlight))
            return highlight;
        return selectable.FirstOrDefault()?.Identifier ?? Plans.FirstOrDefault()?.Identifier;
    }

    private static string? NonEmpty(string? value) => string.IsNullOrWhiteSpace(value) ? null : value;
}
