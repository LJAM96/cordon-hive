using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;

namespace Cordon.UI.Controls;

public sealed partial class SettingsCardControl : UserControl
{
    public static readonly DependencyProperty GlyphProperty =
        DependencyProperty.Register(nameof(Glyph), typeof(string), typeof(SettingsCardControl), new PropertyMetadata("\uE713", OnChanged));

    public static readonly DependencyProperty HeaderProperty =
        DependencyProperty.Register(nameof(Header), typeof(string), typeof(SettingsCardControl), new PropertyMetadata(string.Empty, OnChanged));

    public static readonly DependencyProperty DescriptionProperty =
        DependencyProperty.Register(nameof(Description), typeof(string), typeof(SettingsCardControl), new PropertyMetadata(string.Empty, OnChanged));

    public static readonly DependencyProperty ActionContentProperty =
        DependencyProperty.Register(nameof(ActionContent), typeof(object), typeof(SettingsCardControl), new PropertyMetadata(null));

    public static readonly DependencyProperty BodyContentProperty =
        DependencyProperty.Register(nameof(BodyContent), typeof(object), typeof(SettingsCardControl), new PropertyMetadata(null, OnChanged));

    public static readonly DependencyProperty StatusMessageProperty =
        DependencyProperty.Register(nameof(StatusMessage), typeof(string), typeof(SettingsCardControl), new PropertyMetadata(string.Empty, OnChanged));

    public static readonly DependencyProperty IsErrorStatusProperty =
        DependencyProperty.Register(nameof(IsErrorStatus), typeof(bool), typeof(SettingsCardControl), new PropertyMetadata(false, OnChanged));

    public SettingsCardControl()
    {
        InitializeComponent();
        UpdateVisuals();
    }

    public string Glyph
    {
        get => (string)GetValue(GlyphProperty);
        set => SetValue(GlyphProperty, value);
    }

    public string Header
    {
        get => (string)GetValue(HeaderProperty);
        set => SetValue(HeaderProperty, value);
    }

    public string Description
    {
        get => (string)GetValue(DescriptionProperty);
        set => SetValue(DescriptionProperty, value);
    }

    public object? ActionContent
    {
        get => GetValue(ActionContentProperty);
        set => SetValue(ActionContentProperty, value);
    }

    public object? BodyContent
    {
        get => GetValue(BodyContentProperty);
        set => SetValue(BodyContentProperty, value);
    }

    public string StatusMessage
    {
        get => (string)GetValue(StatusMessageProperty);
        set => SetValue(StatusMessageProperty, value);
    }

    public bool IsErrorStatus
    {
        get => (bool)GetValue(IsErrorStatusProperty);
        set => SetValue(IsErrorStatusProperty, value);
    }

    private static void OnChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
    {
        if (d is SettingsCardControl control)
        {
            control.UpdateVisuals();
        }
    }

    private void UpdateVisuals()
    {
        IconGlyph.Glyph = string.IsNullOrEmpty(Glyph) ? "\uE713" : Glyph;
        HeaderTextBlock.Text = Header;
        DescriptionTextBlock.Text = Description;
        DescriptionTextBlock.Visibility = string.IsNullOrWhiteSpace(Description) ? Visibility.Collapsed : Visibility.Visible;
        BodyPresenter.Visibility = BodyContent is null ? Visibility.Collapsed : Visibility.Visible;

        var hasStatus = !string.IsNullOrWhiteSpace(StatusMessage);
        StatusMessageTextBlock.Text = StatusMessage;
        StatusMessageTextBlock.Visibility = hasStatus ? Visibility.Visible : Visibility.Collapsed;

        var brushKey = IsErrorStatus ? "HiveCriticalBrush" : "HiveTextSecondaryBrush";
        if (Application.Current?.Resources.TryGetValue(brushKey, out var brushObj) == true && brushObj is Brush brush)
        {
            StatusMessageTextBlock.Foreground = brush;
        }

        AutomationProperties.SetName(this, string.IsNullOrWhiteSpace(Description) ? Header : $"{Header}. {Description}");
    }
}
