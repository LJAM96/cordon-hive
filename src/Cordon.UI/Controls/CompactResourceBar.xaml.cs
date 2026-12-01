using System.Globalization;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;

namespace Cordon.UI.Controls;

public sealed partial class CompactResourceBar : UserControl
{
    public static readonly DependencyProperty PercentValueProperty =
        DependencyProperty.Register(nameof(PercentValue), typeof(double?), typeof(CompactResourceBar), new PropertyMetadata(null, OnChanged));

    public static readonly DependencyProperty DetailTooltipProperty =
        DependencyProperty.Register(nameof(DetailTooltip), typeof(string), typeof(CompactResourceBar), new PropertyMetadata(string.Empty, OnChanged));

    public static readonly DependencyProperty WarningThresholdProperty =
        DependencyProperty.Register(nameof(WarningThreshold), typeof(double), typeof(CompactResourceBar), new PropertyMetadata(80.0, OnChanged));

    public static readonly DependencyProperty CriticalThresholdProperty =
        DependencyProperty.Register(nameof(CriticalThreshold), typeof(double), typeof(CompactResourceBar), new PropertyMetadata(90.0, OnChanged));

    public static readonly DependencyProperty MetricLabelProperty =
        DependencyProperty.Register(nameof(MetricLabel), typeof(string), typeof(CompactResourceBar), new PropertyMetadata("Utilization", OnChanged));

    public CompactResourceBar()
    {
        InitializeComponent();
        UpdateVisuals();
    }

    public double? PercentValue
    {
        get => (double?)GetValue(PercentValueProperty);
        set => SetValue(PercentValueProperty, value);
    }

    public string DetailTooltip
    {
        get => (string)GetValue(DetailTooltipProperty);
        set => SetValue(DetailTooltipProperty, value);
    }

    public double WarningThreshold
    {
        get => (double)GetValue(WarningThresholdProperty);
        set => SetValue(WarningThresholdProperty, value);
    }

    public double CriticalThreshold
    {
        get => (double)GetValue(CriticalThresholdProperty);
        set => SetValue(CriticalThresholdProperty, value);
    }

    public string MetricLabel
    {
        get => (string)GetValue(MetricLabelProperty);
        set => SetValue(MetricLabelProperty, value);
    }

    private static void OnChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
    {
        if (d is CompactResourceBar bar)
        {
            bar.UpdateVisuals();
        }
    }

    private void UpdateVisuals()
    {
        if (PercentValue is not double val || double.IsNaN(val) || double.IsInfinity(val))
        {
            PercentTextBlock.Text = "—";
            PercentBar.Visibility = Visibility.Collapsed;
            var msg = string.IsNullOrWhiteSpace(DetailTooltip) ? $"{MetricLabel} unknown" : $"{MetricLabel} unknown. {DetailTooltip}";
            AutomationProperties.SetName(this, msg);
            ToolTipService.SetToolTip(this, string.IsNullOrWhiteSpace(DetailTooltip) ? "Unavailable" : DetailTooltip);
            return;
        }

        var clamped = Math.Clamp(val, 0.0, 100.0);
        PercentTextBlock.Text = string.Create(CultureInfo.InvariantCulture, $"{clamped:0.#}%");
        PercentBar.Value = clamped;
        PercentBar.Visibility = Visibility.Visible;

        var brushKey = clamped >= CriticalThreshold
            ? "HiveCriticalBrush"
            : clamped >= WarningThreshold
                ? "HiveWarningBrush"
                : "HiveAccentBrush";

        if (Application.Current?.Resources.TryGetValue(brushKey, out var brushObj) == true && brushObj is Brush brush)
        {
            PercentBar.Foreground = brush;
        }

        ToolTipService.SetToolTip(this, string.IsNullOrWhiteSpace(DetailTooltip) ? PercentTextBlock.Text : DetailTooltip);
        AutomationProperties.SetName(
            this,
            string.IsNullOrWhiteSpace(DetailTooltip)
                ? $"{MetricLabel} {PercentTextBlock.Text}"
                : $"{MetricLabel} {PercentTextBlock.Text}. {DetailTooltip}");
    }
}
