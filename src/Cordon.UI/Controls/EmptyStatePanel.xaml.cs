using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;

namespace Cordon.UI.Controls;

public sealed partial class EmptyStatePanel : UserControl
{
    public static readonly DependencyProperty GlyphProperty =
        DependencyProperty.Register(nameof(Glyph), typeof(string), typeof(EmptyStatePanel), new PropertyMetadata("\uE946", OnChanged));

    public static readonly DependencyProperty TitleProperty =
        DependencyProperty.Register(nameof(Title), typeof(string), typeof(EmptyStatePanel), new PropertyMetadata("No items available", OnChanged));

    public static readonly DependencyProperty DescriptionProperty =
        DependencyProperty.Register(nameof(Description), typeof(string), typeof(EmptyStatePanel), new PropertyMetadata(string.Empty, OnChanged));

    public static readonly DependencyProperty ActionLabelProperty =
        DependencyProperty.Register(nameof(ActionLabel), typeof(string), typeof(EmptyStatePanel), new PropertyMetadata(string.Empty, OnChanged));

    public event EventHandler? ActionClicked;

    public EmptyStatePanel()
    {
        InitializeComponent();
        UpdateVisuals();
    }

    public string Glyph
    {
        get => (string)GetValue(GlyphProperty);
        set => SetValue(GlyphProperty, value);
    }

    public string Title
    {
        get => (string)GetValue(TitleProperty);
        set => SetValue(TitleProperty, value);
    }

    public string Description
    {
        get => (string)GetValue(DescriptionProperty);
        set => SetValue(DescriptionProperty, value);
    }

    public string ActionLabel
    {
        get => (string)GetValue(ActionLabelProperty);
        set => SetValue(ActionLabelProperty, value);
    }

    private static void OnChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
    {
        if (d is EmptyStatePanel panel)
        {
            panel.UpdateVisuals();
        }
    }

    private void ActionButton_Click(object sender, RoutedEventArgs e)
    {
        ActionClicked?.Invoke(this, EventArgs.Empty);
    }

    private void UpdateVisuals()
    {
        EmptyGlyph.Glyph = string.IsNullOrEmpty(Glyph) ? "\uE946" : Glyph;
        TitleTextBlock.Text = Title;
        DescriptionTextBlock.Text = Description;
        DescriptionTextBlock.Visibility = string.IsNullOrWhiteSpace(Description) ? Visibility.Collapsed : Visibility.Visible;

        var hasAction = !string.IsNullOrWhiteSpace(ActionLabel);
        ActionButton.Content = ActionLabel;
        ActionButton.Visibility = hasAction ? Visibility.Visible : Visibility.Collapsed;
        if (hasAction)
        {
            AutomationProperties.SetName(ActionButton, ActionLabel);
        }

        AutomationProperties.SetName(this, string.IsNullOrWhiteSpace(Description) ? Title : $"{Title}. {Description}");
    }
}
