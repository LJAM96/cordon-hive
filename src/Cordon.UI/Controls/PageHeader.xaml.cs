using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;

namespace Cordon.UI.Controls;

public sealed partial class PageHeader : UserControl
{
    public static readonly DependencyProperty TitleProperty =
        DependencyProperty.Register(nameof(Title), typeof(string), typeof(PageHeader), new PropertyMetadata(string.Empty, OnHeaderChanged));

    public static readonly DependencyProperty SubtitleProperty =
        DependencyProperty.Register(nameof(Subtitle), typeof(string), typeof(PageHeader), new PropertyMetadata(string.Empty, OnHeaderChanged));

    public static readonly DependencyProperty ActionsContentProperty =
        DependencyProperty.Register(nameof(ActionsContent), typeof(object), typeof(PageHeader), new PropertyMetadata(null));

    public PageHeader()
    {
        InitializeComponent();
        UpdateVisuals();
    }

    public string Title
    {
        get => (string)GetValue(TitleProperty);
        set => SetValue(TitleProperty, value);
    }

    public string Subtitle
    {
        get => (string)GetValue(SubtitleProperty);
        set => SetValue(SubtitleProperty, value);
    }

    public object? ActionsContent
    {
        get => GetValue(ActionsContentProperty);
        set => SetValue(ActionsContentProperty, value);
    }

    private static void OnHeaderChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
    {
        if (d is PageHeader header)
        {
            header.UpdateVisuals();
        }
    }

    private void Header_SizeChanged(object sender, SizeChangedEventArgs args)
    {
        var stacked = args.NewSize.Width < 840;
        Grid.SetColumnSpan(Heading, stacked ? 2 : 1);
        Grid.SetRow(ActionsPresenter, stacked ? 1 : 0);
        Grid.SetColumn(ActionsPresenter, stacked ? 0 : 1);
        Grid.SetColumnSpan(ActionsPresenter, stacked ? 2 : 1);
        ActionsPresenter.Margin = new Thickness(0, stacked && ActionsContent != null ? 8 : 0, 0, 0);
        ActionsPresenter.HorizontalAlignment = HorizontalAlignment.Left;
    }

    private void UpdateVisuals()
    {
        var hasSub = !string.IsNullOrWhiteSpace(Subtitle);
        SubtitleTextBlock.Visibility = hasSub ? Visibility.Visible : Visibility.Collapsed;
        AutomationProperties.SetName(this, hasSub ? $"{Title}. {Subtitle}" : Title);
    }
}
