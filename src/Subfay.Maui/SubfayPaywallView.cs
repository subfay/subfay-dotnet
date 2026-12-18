using Microsoft.Maui.Controls;
using Microsoft.Maui.Controls.Shapes;
using Microsoft.Maui.Graphics;

namespace Subfay.Maui;

/// <summary>
/// Draws the paywall designed in the Subfay dashboard (single, comparison or
/// features template) from the current offering. The view does not take payment:
/// <see cref="PurchaseHandler"/> gets the chosen plan, your code runs the store
/// purchase and calls <c>ValidatePurchaseAsync</c>. Same behaviour as the React
/// Native <c>&lt;Paywall&gt;</c>.
/// </summary>
/// <example>
/// <code>
/// var paywall = new SubfayPaywallView
/// {
///     PurchaseHandler = plan => MyStore.BuyAsync(plan.StoreProductId!),
///     RestoreHandler = () => MyStore.RestoreAsync(),
/// };
/// paywall.Closed += (_, _) => Navigation.PopModalAsync();
/// </code>
/// </example>
public class SubfayPaywallView : ContentView
{
    public static readonly BindableProperty OfferingProperty = BindableProperty.Create(
        nameof(Offering), typeof(CurrentOffering), typeof(SubfayPaywallView), null,
        propertyChanged: (b, _, n) => ((SubfayPaywallView)b).ShowState(new PaywallState((CurrentOffering?)n)));

    public static readonly BindableProperty FallbackContentProperty = BindableProperty.Create(
        nameof(FallbackContent), typeof(View), typeof(SubfayPaywallView), null,
        propertyChanged: (b, _, _) => ((SubfayPaywallView)b).Render());

    public static readonly BindableProperty LoadingContentProperty = BindableProperty.Create(
        nameof(LoadingContent), typeof(View), typeof(SubfayPaywallView), null);

    private PaywallState? _state;
    private bool _busy;
    private bool _loaded;

    public SubfayPaywallView()
    {
        Loaded += async (_, _) =>
        {
            if (_loaded) return;
            _loaded = true;
            if (Offering == null) await ReloadAsync();
        };
    }

    /// <summary>Show this offering instead of fetching the current one.</summary>
    public CurrentOffering? Offering
    {
        get => (CurrentOffering?)GetValue(OfferingProperty);
        set => SetValue(OfferingProperty, value);
    }

    /// <summary>Shown when there is no offering or no paywall design, so you can keep your own screen.</summary>
    public View? FallbackContent
    {
        get => (View?)GetValue(FallbackContentProperty);
        set => SetValue(FallbackContentProperty, value);
    }

    /// <summary>Shown while the offering loads. Defaults to a spinner.</summary>
    public View? LoadingContent
    {
        get => (View?)GetValue(LoadingContentProperty);
        set => SetValue(LoadingContentProperty, value);
    }

    /// <summary>The SDK instance to read from. Defaults to <see cref="Subfay.Instance"/>.</summary>
    public global::Subfay.Subfay Client { get; set; } = global::Subfay.Subfay.Instance;

    /// <summary>Runs the store purchase for the chosen plan. The CTA shows a spinner until it finishes.</summary>
    public Func<OfferingPlan, Task>? PurchaseHandler { get; set; }

    /// <summary>Runs a restore. The restore link is hidden when this is null.</summary>
    public Func<Task>? RestoreHandler { get; set; }

    /// <summary>The user pressed the close button.</summary>
    public event EventHandler? Closed;

    /// <summary>A purchase or restore handler threw.</summary>
    public event EventHandler<Exception>? HandlerFailed;

    /// <summary>The selection logic behind the view, for custom UI or tests.</summary>
    public PaywallState? State => _state;

    /// <summary>Fetches the current offering again and redraws.</summary>
    public async Task ReloadAsync()
    {
        Content = LoadingContent ?? new ActivityIndicator { IsRunning = true, HorizontalOptions = LayoutOptions.Center, VerticalOptions = LayoutOptions.Center };
        try
        {
            ShowState(await Client.GetPaywallAsync());
        }
        catch (SubfayException)
        {
            ShowState(new PaywallState(null));
        }
    }

    private void ShowState(PaywallState state)
    {
        if (_state != null) _state.SelectionChanged -= OnSelectionChanged;
        _state = state;
        _state.SelectionChanged += OnSelectionChanged;
        Render();
    }

    private void OnSelectionChanged(object? sender, EventArgs e) => Render();

    private void Render()
    {
        var state = _state;
        if (state == null) return;
        if (!state.HasPaywall)
        {
            Content = FallbackContent ?? new Label { Text = "No plans available.", HorizontalOptions = LayoutOptions.Center, VerticalOptions = LayoutOptions.Center };
            return;
        }
        Content = Build(state, state.Config!);
    }

    private View Build(PaywallState state, PaywallConfig config)
    {
        var theme = config.Theme;
        var content = config.Content;
        var primary = ParseColor(theme.PrimaryColor, Color.FromArgb("#6366F1"));
        var background = ParseColor(theme.BackgroundColor, Colors.White);
        var text = ParseColor(theme.TextColor, Color.FromArgb("#0F172A"));
        var muted = ParseColor(theme.MutedTextColor, Color.FromArgb("#64748B"));
        var radius = (float)Math.Max(0, theme.CornerRadius);
        var font = theme.Font == "rounded" ? "OpenSansSemibold" : null;

        var stack = new VerticalStackLayout { Spacing = 16, Padding = new Thickness(20, 12, 20, 24) };

        if (content.ShowCloseButton)
        {
            var close = new Button
            {
                Text = "\u2715",
                FontSize = 18,
                TextColor = muted,
                BackgroundColor = Colors.Transparent,
                HorizontalOptions = LayoutOptions.End,
                Padding = 4
            };
            SemanticProperties.SetDescription(close, "Close");
            close.Clicked += (_, _) => Closed?.Invoke(this, EventArgs.Empty);
            stack.Add(close);
        }

        if (!string.IsNullOrWhiteSpace(content.HeroImageUrl))
        {
            stack.Add(new Image { Source = ImageSource.FromUri(new Uri(content.HeroImageUrl)), HeightRequest = 180, Aspect = Aspect.AspectFill });
        }
        else if (!string.IsNullOrWhiteSpace(content.LogoUrl))
        {
            stack.Add(new Image { Source = ImageSource.FromUri(new Uri(content.LogoUrl)), HeightRequest = 64, HorizontalOptions = LayoutOptions.Center });
        }

        if (!string.IsNullOrWhiteSpace(content.Title))
        {
            stack.Add(new Label { Text = content.Title, FontSize = 26, FontAttributes = FontAttributes.Bold, TextColor = text, FontFamily = font, HorizontalTextAlignment = TextAlignment.Center });
        }
        if (!string.IsNullOrWhiteSpace(content.Subtitle))
        {
            stack.Add(new Label { Text = content.Subtitle, FontSize = 16, TextColor = muted, FontFamily = font, HorizontalTextAlignment = TextAlignment.Center });
        }

        var showFeatures = state.Template is PaywallTemplates.Single or PaywallTemplates.Features;
        if (showFeatures && content.Features.Count > 0)
        {
            var features = new VerticalStackLayout { Spacing = 8 };
            foreach (var f in content.Features)
            {
                features.Add(new Label
                {
                    FormattedText = new FormattedString
                    {
                        Spans =
                        {
                            new Span { Text = "\u2713  ", TextColor = primary, FontAttributes = FontAttributes.Bold },
                            new Span { Text = f.Text, TextColor = text }
                        }
                    },
                    FontSize = 15,
                    FontFamily = font
                });
            }
            stack.Add(features);
        }

        if (state.Plans.Count == 0)
        {
            stack.Add(new Label { Text = "No plans available.", TextColor = muted, HorizontalTextAlignment = TextAlignment.Center });
        }
        else if (state.Template == PaywallTemplates.Single && state.HighlightPlan is { } hero)
        {
            stack.Add(PlanCard(state, hero, content, primary, text, muted, radius, font, large: true));
        }
        else
        {
            foreach (var plan in state.Plans)
            {
                stack.Add(PlanCard(state, plan, content, primary, text, muted, radius, font, large: false));
            }
        }

        var cta = new Button
        {
            Text = state.CtaLabel,
            BackgroundColor = primary,
            TextColor = Colors.White,
            FontAttributes = FontAttributes.Bold,
            FontSize = 17,
            CornerRadius = (int)radius,
            HeightRequest = 52,
            IsEnabled = !_busy && state.SelectedPlan != null && PurchaseHandler != null
        };
        cta.Clicked += async (_, _) =>
        {
            var plan = state.SelectedPlan;
            if (plan != null && PurchaseHandler != null) await RunBusyAsync(() => PurchaseHandler(plan));
        };
        stack.Add(_busy
            ? new Grid { Children = { cta, new ActivityIndicator { IsRunning = true, Color = Colors.White, HorizontalOptions = LayoutOptions.Center, VerticalOptions = LayoutOptions.Center } } }
            : cta);

        if (content.ShowRestore && RestoreHandler != null)
        {
            var restore = new Button { Text = "Restore purchases", TextColor = muted, BackgroundColor = Colors.Transparent, FontSize = 14, IsEnabled = !_busy };
            restore.Clicked += async (_, _) => await RunBusyAsync(RestoreHandler);
            stack.Add(restore);
        }

        if (content.ShowFooter)
        {
            var footer = content.Footer;
            if (!string.IsNullOrWhiteSpace(footer.Disclaimer))
            {
                stack.Add(new Label { Text = footer.Disclaimer, FontSize = 12, TextColor = muted, HorizontalTextAlignment = TextAlignment.Center });
            }
            var links = new HorizontalStackLayout { Spacing = 16, HorizontalOptions = LayoutOptions.Center };
            AddLink(links, "Terms", footer.TermsUrl, muted);
            AddLink(links, "Privacy", footer.PrivacyUrl, muted);
            if (links.Count > 0) stack.Add(links);
        }

        return new ScrollView { Content = stack, BackgroundColor = background };
    }

    private View PlanCard(PaywallState state, OfferingPlan plan, PaywallContent content, Color primary, Color text, Color muted, float radius, string? font, bool large)
    {
        var selected = state.IsSelected(plan);
        var status = state.StatusFor(plan);
        var canSelect = state.CanSelect(plan);

        var body = new VerticalStackLayout { Spacing = 4 };

        var header = new HorizontalStackLayout { Spacing = 8 };
        header.Add(new Label { Text = selected ? "\u25C9" : "\u25CB", TextColor = selected ? primary : muted, FontSize = 18, VerticalTextAlignment = TextAlignment.Center });
        header.Add(new Label { Text = plan.DisplayName, FontSize = large ? 20 : 17, FontAttributes = FontAttributes.Bold, TextColor = text, FontFamily = font, VerticalTextAlignment = TextAlignment.Center });
        var badge = state.BadgeFor(plan);
        if (badge != null) header.Add(Chip(badge, primary, Colors.White));
        if (content.ShowPlanStatus && status != PlanStatus.None) header.Add(Chip(PaywallState.StatusLabel(status), Colors.Transparent, muted, muted));
        body.Add(header);

        var price = new FormattedString();
        if (!string.IsNullOrWhiteSpace(plan.PlanType)) price.Spans.Add(new Span { Text = plan.PlanType, TextColor = muted });
        if (!string.IsNullOrWhiteSpace(plan.OriginalDisplayPrice))
        {
            price.Spans.Add(new Span { Text = (price.Spans.Count > 0 ? "  " : string.Empty) + plan.OriginalDisplayPrice, TextColor = muted, TextDecorations = TextDecorations.Strikethrough });
        }
        if (price.Spans.Count > 0) body.Add(new Label { FormattedText = price, FontSize = 14 });

        var subtitle = state.SubtitleFor(plan);
        if (subtitle != null) body.Add(new Label { Text = subtitle, FontSize = 13, TextColor = muted });

        var card = new Border
        {
            Content = body,
            Padding = large ? 20 : 14,
            Stroke = selected ? primary : muted.WithAlpha(0.35f),
            StrokeThickness = selected ? 2 : 1,
            StrokeShape = new RoundRectangle { CornerRadius = radius },
            Opacity = canSelect ? 1 : 0.6
        };
        if (canSelect)
        {
            var tap = new TapGestureRecognizer();
            tap.Tapped += (_, _) => state.Select(plan);
            card.GestureRecognizers.Add(tap);
        }
        SemanticProperties.SetDescription(card, plan.DisplayName + (status == PlanStatus.Current ? ", current plan" : selected ? ", selected" : string.Empty));
        return card;
    }

    private static View Chip(string label, Color fill, Color textColor, Color? stroke = null) => new Border
    {
        Content = new Label { Text = label, FontSize = 11, TextColor = textColor, FontAttributes = FontAttributes.Bold },
        BackgroundColor = fill,
        Stroke = stroke ?? fill,
        StrokeThickness = stroke == null ? 0 : 1,
        StrokeShape = new RoundRectangle { CornerRadius = 8 },
        Padding = new Thickness(8, 2),
        VerticalOptions = LayoutOptions.Center
    };

    private static void AddLink(Layout layout, string label, string? url, Color color)
    {
        if (string.IsNullOrWhiteSpace(url) || !Uri.TryCreate(url, UriKind.Absolute, out var uri)) return;
        var link = new Label { Text = label, FontSize = 12, TextColor = color, TextDecorations = TextDecorations.Underline };
        var tap = new TapGestureRecognizer();
        tap.Tapped += async (_, _) => await Microsoft.Maui.ApplicationModel.Launcher.Default.OpenAsync(uri);
        link.GestureRecognizers.Add(tap);
        layout.Add(link);
    }

    private async Task RunBusyAsync(Func<Task> action)
    {
        if (_busy) return;
        _busy = true;
        Render();
        try
        {
            await action();
        }
        catch (Exception e)
        {
            HandlerFailed?.Invoke(this, e);
        }
        finally
        {
            _busy = false;
            Render();
        }
    }

    private static Color ParseColor(string? value, Color fallback)
    {
        if (string.IsNullOrWhiteSpace(value)) return fallback;
        try { return Color.FromArgb(value); }
        catch (Exception) { return fallback; }
    }
}
