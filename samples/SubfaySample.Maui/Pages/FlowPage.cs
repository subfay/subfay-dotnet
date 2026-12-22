namespace SubfaySample;

/// <summary>
/// One flow per screen: a short explanation, the inputs and buttons, and the log
/// of every SDK call underneath. The code that matters is in <see cref="SampleFlows"/>.
/// </summary>
public abstract class FlowPage : ContentPage
{
    protected FlowPage(SampleFlows flows, string title, string explanation)
    {
        Flows = flows;
        Title = title;
        Body = new VerticalStackLayout { Spacing = 10, Padding = new Thickness(16) };
        Body.Add(new Label { Text = explanation, FontSize = 14, TextColor = Colors.Gray });

        var clear = new Button { Text = "Clear log", FontSize = 12, Padding = new Thickness(10, 4), HorizontalOptions = LayoutOptions.End };
        clear.Clicked += (_, _) => Flows.Log.Clear();

        var log = new CollectionView
        {
            ItemsSource = Flows.Log.Lines,
            ItemTemplate = new DataTemplate(LogRow),
            EmptyView = new Label { Text = "Calls and their results show here.", TextColor = Colors.Gray, Margin = new Thickness(16) },
        };

        var grid = new Grid { RowDefinitions = { new RowDefinition(GridLength.Auto), new RowDefinition(GridLength.Auto), new RowDefinition(GridLength.Star) } };
        grid.Add(new ScrollView { Content = Body, MaximumHeightRequest = 460 }, 0, 0);
        grid.Add(new HorizontalStackLayout { Padding = new Thickness(16, 0), Children = { new Label { Text = "Log", FontAttributes = FontAttributes.Bold, VerticalOptions = LayoutOptions.Center }, clear } }, 0, 1);
        grid.Add(log, 0, 2);
        Content = grid;
    }

    protected SampleFlows Flows { get; }
    /// <summary>The SDK's StoreKit 2 / Play Billing store (see StoreFlows).</summary>
    protected StoreFlows Store => (StoreFlows)Flows.Store;
    protected VerticalStackLayout Body { get; }

    protected static Label Heading(string text) => new() { Text = text, FontAttributes = FontAttributes.Bold, FontSize = 16, Margin = new Thickness(0, 8, 0, 0) };

    protected static Entry Field(string placeholder, string? text = null, Keyboard? keyboard = null) => new()
    {
        Placeholder = placeholder,
        Text = text,
        Keyboard = keyboard ?? Keyboard.Plain,
        IsSpellCheckEnabled = false,
        IsTextPredictionEnabled = false,
    };

    /// <summary>A button that runs one flow and is disabled while it runs.</summary>
    protected static Button Action(string text, Func<Task> run)
    {
        var button = new Button { Text = text };
        button.Clicked += async (_, _) =>
        {
            button.IsEnabled = false;
            try { await run(); }
            finally { button.IsEnabled = true; }
        };
        return button;
    }

    private static object LogRow()
    {
        var label = new Label { FontFamily = "monospace", FontSize = 12, Padding = new Thickness(16, 4) };
        label.SetBinding(Label.TextProperty, nameof(LogLine.Text));
        label.BindingContextChanged += (_, _) =>
        {
            label.TextColor = (label.BindingContext as LogLine)?.Kind switch
            {
                LogKind.Ok => Colors.SeaGreen,
                LogKind.Error => Colors.IndianRed,
                LogKind.Info => Colors.SteelBlue,
                _ => Colors.Gray,
            };
        };
        return label;
    }
}
