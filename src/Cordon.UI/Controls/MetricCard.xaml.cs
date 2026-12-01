using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;

namespace Cordon.UI.Controls;

public sealed partial class MetricCard : UserControl
{
    public static readonly DependencyProperty LabelProperty =
        DependencyProperty.Register(nameof(Label), typeof(string), typeof(MetricCard), new PropertyMetadata(string.Empty, OnChanged));

    public static readonly DependencyProperty ValueProperty =
        DependencyProperty.Register(nameof(Value), typeof(string), typeof(MetricCard), new PropertyMetadata("—", OnChanged));

    public static readonly DependencyProperty DetailProperty =
        DependencyProperty.Register(nameof(Detail), typeof(string), typeof(MetricCard), new PropertyMetadata(string.Empty, OnChanged));

    public static readonly DependencyProperty ToneProperty =
        DependencyProperty.Register(nameof(Tone), typeof(UiTone), typeof(MetricCard), new PropertyMetadata(UiTone.Neutral, OnChanged));

    public static readonly DependencyProperty IsClickableProperty =
        DependencyProperty.Register(nameof(IsClickable), typeof(bool), typeof(MetricCard), new PropertyMetadata(false, OnChanged));

    public static readonly DependencyProperty NavigationTagProperty =
        DependencyProperty.Register(nameof(NavigationTag), typeof(string), typeof(MetricCard), new PropertyMetadata(string.Empty));

    public event EventHandler<string>? Clicked;

    public MetricCard()
    {
        InitializeComponent();
        ActualThemeChanged += (_, _) => UpdateVisuals();
        UpdateVisuals();
    }

    public string Label
    {
        get => (string)GetValue(LabelProperty);
        set => SetValue(LabelProperty, value);
    }

    public string Value
    {
        get => (string)GetValue(ValueProperty);
        set => SetValue(ValueProperty, value);
    }

    public string Detail
    {
        get => (string)GetValue(DetailProperty);
        set => SetValue(DetailProperty, value);
    }

    public UiTone Tone
    {
        get => (UiTone)GetValue(ToneProperty);
        set => SetValue(ToneProperty, value);
    }

    public bool IsClickable
    {
        get => (bool)GetValue(IsClickableProperty);
        set => SetValue(IsClickableProperty, value);
    }

    public string NavigationTag
    {
        get => (string)GetValue(NavigationTagProperty);
        set => SetValue(NavigationTagProperty, value);
    }

    private static void OnChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
    {
        if (d is MetricCard card)
        {
            card.UpdateVisuals();
        }
    }

    private void ActionButton_Click(object sender, RoutedEventArgs e)
    {
        Clicked?.Invoke(this, NavigationTag);
    }

    private void UpdateVisuals()
    {
        var displayVal = string.IsNullOrWhiteSpace(Value) ? "—" : Value;
        var hasDetail = !string.IsNullOrWhiteSpace(Detail);

        BtnLabelText.Text = Label;
        BtnValueText.Text = displayVal;
        BtnDetailText.Text = Detail;
        BtnDetailText.Visibility = hasDetail ? Visibility.Visible : Visibility.Collapsed;

        StaticLabelText.Text = Label;
        StaticValueText.Text = displayVal;
        StaticDetailText.Text = Detail;
        StaticDetailText.Visibility = hasDetail ? Visibility.Visible : Visibility.Collapsed;

        var brush = ResolveToneBrush(Tone);
        if (brush is not null)
        {
            BtnValueText.Foreground = brush;
            StaticValueText.Foreground = brush;
        }

        ActionButton.Visibility = IsClickable ? Visibility.Visible : Visibility.Collapsed;
        StaticBorder.Visibility = IsClickable ? Visibility.Collapsed : Visibility.Visible;

        var a11y = hasDetail ? $"{Label}: {displayVal}. {Detail}" : $"{Label}: {displayVal}";
        AutomationProperties.SetName(ActionButton, a11y);
        AutomationProperties.SetName(this, a11y);
    }

    private Brush? ResolveToneBrush(UiTone tone)
    {
        var key = tone switch
        {
            UiTone.Accent => "HiveAccentBrush",
            UiTone.Healthy => "HiveHealthyBrush",
            UiTone.Warning => "HiveWarningBrush",
            UiTone.Critical => "HiveCriticalBrush",
            _ => "HiveTextPrimaryBrush"
        };

        return Application.Current?.Resources.TryGetValue(key, out var obj) == true && obj is Brush brush
            ? brush
            : null;
    }
}
