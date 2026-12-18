using Xunit;

namespace Subfay.Tests;

public class PaywallTests
{
    private static CurrentOffering Offering(string? config, string? current = null) => new()
    {
        CurrentPlan = current == null ? null : new CurrentPlanInfo { Identifier = current, Grade = 2 },
        Plans = new()
        {
            new OfferingPlan { Identifier = "basic", DisplayName = "Basic", Grade = 1, PromoBadge = "SALE" },
            new OfferingPlan { Identifier = "pro", DisplayName = "Pro", Grade = 2, PromoDescription = "Most popular" },
            new OfferingPlan { Identifier = "max", DisplayName = "Max", Grade = 3 },
        },
        Paywall = config == null ? null : new PaywallInfo { Template = "comparison", Config = config }
    };

    [Fact]
    public void Config_parses_with_defaults_and_ignores_junk()
    {
        Assert.Null(PaywallConfig.TryParse("not json"));
        var c = PaywallConfig.TryParse("{\"template\":\"features\",\"content\":{\"title\":\"Hi\",\"features\":[{\"icon\":\"star\",\"text\":\"No ads\"}]}}")!;
        Assert.Equal("features", c.Template);
        Assert.Equal("Hi", c.Content.Title);
        Assert.Equal("No ads", c.Content.Features.Single().Text);
        Assert.True(c.Content.ShowRestore);
        Assert.Equal("#6366F1", c.Theme.PrimaryColor);
    }

    [Fact]
    public void Without_a_paywall_design_the_app_shows_its_own_screen()
    {
        Assert.False(new PaywallState(null).HasPaywall);
        Assert.False(new PaywallState(Offering(null)).HasPaywall);
    }

    [Fact]
    public void Highlighted_plan_is_selected_first()
    {
        var s = new PaywallState(Offering("{\"content\":{\"highlightPlanIdentifier\":\"max\"}}"));
        Assert.Equal("max", s.SelectedPlanIdentifier);
        Assert.Equal("Continue", s.CtaLabel);
    }

    [Fact]
    public void Current_plan_cannot_be_selected_and_others_show_upgrade_or_downgrade()
    {
        var s = new PaywallState(Offering("{\"content\":{\"ctaLabel\":\"Start\"}}", current: "pro"));
        var plans = s.Plans.ToDictionary(p => p.Identifier);

        Assert.Equal(PlanStatus.Current, s.StatusFor(plans["pro"]));
        Assert.Equal(PlanStatus.Upgrade, s.StatusFor(plans["max"]));
        Assert.Equal(PlanStatus.Downgrade, s.StatusFor(plans["basic"]));
        Assert.False(s.Select(plans["pro"]));
        Assert.Equal("basic", s.SelectedPlanIdentifier);
        Assert.Equal("Downgrade", s.CtaLabel);

        var changed = 0;
        s.SelectionChanged += (_, _) => changed++;
        Assert.True(s.Select(plans["max"]));
        Assert.Equal("Upgrade", s.CtaLabel);
        Assert.Equal(1, changed);
        Assert.Equal("Upgrade \u2191", PaywallState.StatusLabel(PlanStatus.Upgrade));
    }

    [Fact]
    public void Dashboard_overrides_win_over_promo_text()
    {
        var s = new PaywallState(Offering("{\"planOverrides\":{\"basic\":{\"badge\":\"BEST\"},\"pro\":{\"subtitle\":\"Team plan\"}}}"));
        var plans = s.Plans.ToDictionary(p => p.Identifier);
        Assert.Equal("BEST", s.BadgeFor(plans["basic"]));
        Assert.Equal("Team plan", s.SubtitleFor(plans["pro"]));
        Assert.Null(s.BadgeFor(plans["max"]));
    }
}
