using System.Globalization;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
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

    private Line? _hoverLine;
    private Ellipse? _hoverDot;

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

    private void ChartHostGrid_SizeChanged(object sender, SizeChangedEventArgs e)
    {
        Redraw();
    }

    private void ChartHostGrid_PointerMoved(object sender, PointerRoutedEventArgs e)
    {
        var values = Values;
        if (values is null || values.Count == 0)
        {
            return;
        }

        var width = ChartHostGrid.ActualWidth;
        var height = ChartHostGrid.ActualHeight;
        if (width <= 1 || height <= 1)
        {
            return;
        }

        var pos = e.GetCurrentPoint(ChartHostGrid).Position;
        var clampedX = Math.Clamp(pos.X, 0.0, width);
        var idx = values.Count == 1
            ? 0
            : Math.Clamp((int)Math.Round(clampedX / width * (values.Count - 1)), 0, values.Count - 1);

        var px = values.Count == 1 ? width / 2.0 : idx * width / (values.Count - 1);
        const double padding = 4.0;
        var innerHeight = Math.Max(1.0, height - padding * 2.0);
        var span = MaxValue - MinValue;
        if (span <= 0)
        {
            span = 100.0;
        }

        if (_hoverLine is not null)
        {
            _hoverLine.X1 = px;
            _hoverLine.X2 = px;
            _hoverLine.Y1 = padding;
            _hoverLine.Y2 = height - padding;
            _hoverLine.Visibility = Visibility.Visible;
        }

        var sample = values[idx];
        if (sample is double val && !double.IsNaN(val) && !double.IsInfinity(val))
        {
            var ratio = (Math.Clamp(val, MinValue, MaxValue) - MinValue) / span;
            var py = padding + (1.0 - ratio) * innerHeight;
            if (_hoverDot is not null)
            {
                Canvas.SetLeft(_hoverDot, px - 3.5);
                Canvas.SetTop(_hoverDot, py - 3.5);
                _hoverDot.Visibility = Visibility.Visible;
            }

            HoverReadoutTextBlock.Text = string.Create(CultureInfo.InvariantCulture, $"#{idx + 1}/{values.Count}: {val:0.#}{Unit}");
        }
        else
        {
            if (_hoverDot is not null)
            {
                _hoverDot.Visibility = Visibility.Collapsed;
            }

            HoverReadoutTextBlock.Text = $"#{idx + 1}/{values.Count}: Offline / Gap";
        }

        HoverReadoutTextBlock.Visibility = Visibility.Visible;
    }

    private void ChartHostGrid_PointerExited(object sender, PointerRoutedEventArgs e)
    {
        HoverReadoutTextBlock.Visibility = Visibility.Collapsed;
        if (_hoverLine is not null)
        {
            _hoverLine.Visibility = Visibility.Collapsed;
        }

        if (_hoverDot is not null)
        {
            _hoverDot.Visibility = Visibility.Collapsed;
        }
    }

    private void Redraw()
    {
        TitleTextBlock.Text = Title;
        MaxAxisLabel.Text = $"{MaxValue:0}{Unit}";
        MidAxisLabel.Text = $"{((MaxValue + MinValue) / 2.0):0}{Unit}";
        MinAxisLabel.Text = $"{MinValue:0}{Unit}";

        ChartCanvas.Children.Clear();
        _hoverLine = null;
        _hoverDot = null;
        HoverReadoutTextBlock.Visibility = Visibility.Collapsed;

        var width = ChartHostGrid.ActualWidth > 20 ? ChartHostGrid.ActualWidth : 260.0;
        var height = ChartHostGrid.ActualHeight > 20 ? ChartHostGrid.ActualHeight : 96.0;
        const double padding = 4.0;
        var baselineY = height - padding;

        var gridBrush = ResolveBrush("HiveBorderBrush");
        var seriesBrush = ResolveToneBrush(Tone);

        foreach (var y in new[] { padding, height / 2.0, baselineY })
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
                if (seriesBrush is not null)
                {
                    var fillPoints = new PointCollection();
                    fillPoints.Add(new Point(segment[0].X, baselineY));
                    foreach (var p in segment)
                    {
                        fillPoints.Add(p);
                    }
                    fillPoints.Add(new Point(segment[^1].X, baselineY));

                    ChartCanvas.Children.Add(new Polygon
                    {
                        Points = fillPoints,
                        Fill = seriesBrush,
                        Opacity = 0.16
                    });
                }

                ChartCanvas.Children.Add(new Polyline
                {
                    Points = segment,
                    Stroke = seriesBrush,
                    StrokeThickness = 2
                });
            }
        }

        _hoverLine = new Line
        {
            Stroke = gridBrush,
            StrokeThickness = 1,
            StrokeDashArray = new DoubleCollection { 3, 2 },
            Visibility = Visibility.Collapsed
        };
        ChartCanvas.Children.Add(_hoverLine);

        _hoverDot = new Ellipse
        {
            Width = 7,
            Height = 7,
            Fill = seriesBrush,
            Visibility = Visibility.Collapsed
        };
        ChartCanvas.Children.Add(_hoverDot);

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
