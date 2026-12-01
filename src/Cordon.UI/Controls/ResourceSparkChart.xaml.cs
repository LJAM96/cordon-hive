using System.Globalization;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Shapes;
using Windows.Foundation;

namespace Cordon.UI.Controls;

public sealed partial class ResourceSparkChart : UserControl
{
    public static readonly DependencyProperty TitleProperty =
        DependencyProperty.Register(nameof(Title), typeof(string), typeof(ResourceSparkChart), new PropertyMetadata(string.Empty, OnChanged));

    public static readonly DependencyProperty UnitProperty =
        DependencyProperty.Register(nameof(Unit), typeof(string), typeof(ResourceSparkChart), new PropertyMetadata("%", OnChanged));

    public static readonly DependencyProperty RangeLabelProperty =
        DependencyProperty.Register(nameof(RangeLabel), typeof(string), typeof(ResourceSparkChart), new PropertyMetadata("Last 60 samples", OnChanged));

    public static readonly DependencyProperty ValuesProperty =
        DependencyProperty.Register(nameof(Values), typeof(IReadOnlyList<double?>), typeof(ResourceSparkChart), new PropertyMetadata(null, OnChanged));

    public static readonly DependencyProperty ToneProperty =
        DependencyProperty.Register(nameof(Tone), typeof(UiTone), typeof(ResourceSparkChart), new PropertyMetadata(UiTone.Accent, OnChanged));

    public static readonly DependencyProperty MinValueProperty =
        DependencyProperty.Register(nameof(MinValue), typeof(double), typeof(ResourceSparkChart), new PropertyMetadata(0.0, OnChanged));

    public static readonly DependencyProperty MaxValueProperty =
        DependencyProperty.Register(nameof(MaxValue), typeof(double), typeof(ResourceSparkChart), new PropertyMetadata(100.0, OnChanged));

    public ResourceSparkChart()
    {
        InitializeComponent();
        ActualThemeChanged += (_, _) => Redraw();
        Redraw();
    }

    public string Title
    {
        get => (string)GetValue(TitleProperty);
        set => SetValue(TitleProperty, value);
    }

    public string Unit
    {
        get => (string)GetValue(UnitProperty);
        set => SetValue(UnitProperty, value);
    }

    public string RangeLabel
    {
        get => (string)GetValue(RangeLabelProperty);
        set => SetValue(RangeLabelProperty, value);
    }

    public IReadOnlyList<double?>? Values
    {
        get => (IReadOnlyList<double?>?)GetValue(ValuesProperty);
        set => SetValue(ValuesProperty, value);
    }

    public UiTone Tone
    {
        get => (UiTone)GetValue(ToneProperty);
        set => SetValue(ToneProperty, value);
    }

    public double MinValue
    {
        get => (double)GetValue(MinValueProperty);
        set => SetValue(MinValueProperty, value);
    }

    public double MaxValue
    {
        get => (double)GetValue(MaxValueProperty);
        set => SetValue(MaxValueProperty, value);
    }

    private static void OnChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
    {
        if (d is ResourceSparkChart chart)
        {
            chart.Redraw();
        }
    }

    private void Redraw()
    {
        TitleTextBlock.Text = Title;
        MaxAxisLabel.Text = $"{MaxValue:0}{Unit}";
        MidAxisLabel.Text = $"{((MaxValue + MinValue) / 2.0):0}{Unit}";
        MinAxisLabel.Text = $"{MinValue:0}{Unit}";

        ChartCanvas.Children.Clear();
        const double width = 260.0;
        const double height = 96.0;
        const double padding = 4.0;

        var gridBrush = ResolveBrush("HiveBorderBrush");
        var seriesBrush = ResolveToneBrush(Tone);

        foreach (var y in new[] { padding, height / 2.0, height - padding })
        {
            ChartCanvas.Children.Add(new Line
            {
                X1 = 0,
                X2 = width,
                Y1 = y,
                Y2 = y,
                Stroke = gridBrush,
                StrokeThickness = 1
            });
        }

        var values = Values;
        if (values is null || values.Count == 0)
        {
            LatestValueTextBlock.Text = "—";
            var emptySummary = $"{Title}: unavailable (no telemetry samples).";
            SummaryTextBlock.Text = emptySummary;
            AutomationProperties.SetName(this, emptySummary);
            return;
        }

        var span = MaxValue - MinValue;
        if (span <= 0)
        {
            span = 100.0;
        }

        var innerHeight = Math.Max(1.0, height - padding * 2.0);
        var segments = new List<PointCollection>();
        PointCollection? current = null;
        var validValues = new List<double>();
        var missingCount = 0;
        double? latest = null;

        for (var i = 0; i < values.Count; i++)
        {
            var raw = values[i];
            if (raw is not double val || double.IsNaN(val) || double.IsInfinity(val))
            {
                missingCount++;
                if (current is not null && current.Count > 0)
                {
                    segments.Add(current);
                    current = null;
                }

                continue;
            }

            validValues.Add(val);
            latest = val;

            var clamped = Math.Clamp(val, MinValue, MaxValue);
            var ratio = (clamped - MinValue) / span;
            var x = values.Count == 1 ? width / 2.0 : Math.Round(i * width / (values.Count - 1), 1);
            var y = Math.Round(padding + (1.0 - ratio) * innerHeight, 1);

            current ??= new PointCollection();
            current.Add(new Point(x, y));
        }

        if (current is not null && current.Count > 0)
        {
            segments.Add(current);
        }

        foreach (var segment in segments)
        {
            if (segment.Count == 1)
            {
                var pt = segment[0];
                var dot = new Ellipse
                {
                    Width = 5,
                    Height = 5,
                    Fill = seriesBrush
                };
                Canvas.SetLeft(dot, pt.X - 2.5);
                Canvas.SetTop(dot, pt.Y - 2.5);
                ChartCanvas.Children.Add(dot);
            }
            else
            {
                ChartCanvas.Children.Add(new Polyline
                {
                    Points = segment,
                    Stroke = seriesBrush,
                    StrokeThickness = 2
                });
            }
        }

        if (latest is null || validValues.Count == 0)
        {
            LatestValueTextBlock.Text = "—";
            var allMissing = $"{Title}: unavailable (all {values.Count} samples missing; {RangeLabel}).";
            SummaryTextBlock.Text = allMissing;
            AutomationProperties.SetName(this, allMissing);
            return;
        }

        LatestValueTextBlock.Text = string.Create(CultureInfo.InvariantCulture, $"{latest.Value:0.#}{Unit}");
        if (seriesBrush is not null)
        {
            LatestValueTextBlock.Foreground = seriesBrush;
        }

        var gapNote = missingCount > 0 ? $" · {missingCount} gap(s)" : string.Empty;
        var summary = string.Create(
            CultureInfo.InvariantCulture,
            $"{RangeLabel} · min {validValues.Min():0.#}{Unit} · max {validValues.Max():0.#}{Unit} ({validValues.Count}/{values.Count} samples{gapNote})");
        SummaryTextBlock.Text = summary;
        AutomationProperties.SetName(this, $"{Title}: latest {LatestValueTextBlock.Text}. {summary}");
    }

    private Brush? ResolveToneBrush(UiTone tone) => tone switch
    {
        UiTone.Healthy => ResolveBrush("HiveHealthyBrush"),
        UiTone.Warning => ResolveBrush("HiveWarningBrush"),
        UiTone.Critical => ResolveBrush("HiveCriticalBrush"),
        UiTone.Neutral => ResolveBrush("HiveTextPrimaryBrush"),
        _ => ResolveBrush("HiveAccentBrush")
    };

    private static Brush? ResolveBrush(string key) =>
        Application.Current?.Resources.TryGetValue(key, out var obj) == true && obj is Brush brush
            ? brush
            : null;
}
