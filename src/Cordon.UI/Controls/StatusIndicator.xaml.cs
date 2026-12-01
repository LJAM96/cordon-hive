using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;

namespace Cordon.UI.Controls;

public sealed partial class StatusIndicator : UserControl
{
    public static readonly DependencyProperty LabelProperty =
        DependencyProperty.Register(nameof(Label), typeof(string), typeof(StatusIndicator), new PropertyMetadata(string.Empty, OnChanged));

    public static readonly DependencyProperty DetailProperty =
        DependencyProperty.Register(nameof(Detail), typeof(string), typeof(StatusIndicator), new PropertyMetadata(string.Empty, OnChanged));

    public static readonly DependencyProperty GlyphProperty =
        DependencyProperty.Register(nameof(Glyph), typeof(string), typeof(StatusIndicator), new PropertyMetadata("\uE946", OnChanged));

    public static readonly DependencyProperty ToneProperty =
        DependencyProperty.Register(nameof(Tone), typeof(UiTone), typeof(StatusIndicator), new PropertyMetadata(UiTone.Neutral, OnChanged));

    public StatusIndicator()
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

    public string Detail
    {
        get => (string)GetValue(DetailProperty);
        set => SetValue(DetailProperty, value);
    }

    public string Glyph
    {
        get => (string)GetValue(GlyphProperty);
        set => SetValue(GlyphProperty, value);
    }

    public UiTone Tone
    {
        get => (UiTone)GetValue(ToneProperty);
        set => SetValue(ToneProperty, value);
    }

    private static void OnChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
    {
        if (d is StatusIndicator indicator)
        {
            indicator.UpdateVisuals();
        }
    }

    private void UpdateVisuals()
    {
        StatusGlyph.Glyph = string.IsNullOrEmpty(Glyph) ? "\uE946" : Glyph;
        LabelTextBlock.Text = Label;
        var hasDetail = !string.IsNullOrWhiteSpace(Detail);
        DetailTextBlock.Text = Detail;
        DetailTextBlock.Visibility = hasDetail ? Visibility.Visible : Visibility.Collapsed;

        var (fgKey, bgKey) = Tone switch
        {
            UiTone.Healthy => ("HiveHealthyBrush", "HiveHealthySurfaceBrush"),
            UiTone.Warning => ("HiveWarningBrush", "HiveWarningSurfaceBrush"),
            UiTone.Critical => ("HiveCriticalBrush", "HiveCriticalSurfaceBrush"),
            UiTone.Accent => ("HiveAccentBrush", "HiveAccentSurfaceBrush"),
            _ => ("HiveTextPrimaryBrush", "HiveSurfaceSubtleBrush")
        };

        if (Application.Current?.Resources.TryGetValue(fgKey, out var fgObj) == true && fgObj is Brush fgBrush)
        {
            StatusGlyph.Foreground = fgBrush;
            LabelTextBlock.Foreground = fgBrush;
        }

        if (Application.Current?.Resources.TryGetValue(bgKey, out var bgObj) == true && bgObj is Brush bgBrush)
        {
            PillBorder.Background = bgBrush;
        }

        var a11y = hasDetail ? $"{Label} ({Detail})" : Label;
        AutomationProperties.SetName(this, a11y);
    }
}
