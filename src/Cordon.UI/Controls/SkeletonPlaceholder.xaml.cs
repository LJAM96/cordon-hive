using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Windows.UI.ViewManagement;

namespace Cordon.UI.Controls;

public sealed partial class SkeletonPlaceholder : UserControl
{
    public static readonly DependencyProperty LabelProperty =
        DependencyProperty.Register(nameof(Label), typeof(string), typeof(SkeletonPlaceholder), new PropertyMetadata("Loading data...", OnChanged));

    public static readonly DependencyProperty ReduceMotionProperty =
        DependencyProperty.Register(nameof(ReduceMotion), typeof(bool), typeof(SkeletonPlaceholder), new PropertyMetadata(false, OnChanged));

    public SkeletonPlaceholder()
    {
        InitializeComponent();
        UpdateVisuals();
    }

    public string Label
    {
        get => (string)GetValue(LabelProperty);
        set => SetValue(LabelProperty, value);
    }

    public bool ReduceMotion
    {
        get => (bool)GetValue(ReduceMotionProperty);
        set => SetValue(ReduceMotionProperty, value);
    }

    private static void OnChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
    {
        if (d is SkeletonPlaceholder placeholder)
        {
            placeholder.UpdateVisuals();
        }
    }

    private void UpdateVisuals()
    {
        var osAnimationsEnabled = true;
        try
        {
            osAnimationsEnabled = new UISettings().AnimationsEnabled;
        }
        catch
        {
            osAnimationsEnabled = true;
        }

        var animate = osAnimationsEnabled && !ReduceMotion;
        SpinnerRing.IsActive = animate;
        SpinnerRing.Visibility = animate ? Visibility.Visible : Visibility.Collapsed;
        AutomationProperties.SetName(this, Label);
    }
}
