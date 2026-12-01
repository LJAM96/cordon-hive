using Hive.App.Services;
using Hive.App.ViewModels;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Navigation;

namespace Hive.App.Views;

public sealed partial class SoftwareCentrePage : Page
{
    public SoftwareCentreViewModel ViewModel => App.SoftwareCentreViewModel;

    public SoftwareCentrePage()
    {
        InitializeComponent();
        DataContext = ViewModel;
    }

    protected override async void OnNavigatedTo(NavigationEventArgs e)
    {
        base.OnNavigatedTo(e);
        await ViewModel.RefreshCommand.ExecuteAsync(null);
    }

    private async void ApproveRequestButton_Click(object sender, RoutedEventArgs e)
    {
        if (XamlRoot is null || ViewModel.SelectedRequest is not { } req)
        {
            return;
        }

        var reason = await PromptReasonAsync(
            $"Approve Request ({req.Summary})",
            "Approving this Software Centre request allows installation on the target workstation.",
            "Approval Rationale",
            "Approve");
        if (reason is not null)
        {
            await ViewModel.ApproveSelectedRequestWithReasonAsync(reason);
        }
    }

    private async void RejectRequestButton_Click(object sender, RoutedEventArgs e)
    {
        if (XamlRoot is null || ViewModel.SelectedRequest is not { } req)
        {
            return;
        }

        var reason = await PromptReasonAsync(
            $"Reject Request ({req.Summary})",
            "Provide the reason this Software Centre request is being rejected.",
            "Rejection Reason",
            "Reject");
        if (reason is not null)
        {
            await ViewModel.RejectSelectedRequestWithReasonAsync(reason);
        }
    }

    private async Task<string?> PromptReasonAsync(
        string title,
        string description,
        string header,
        string primaryButtonText)
    {
        if (XamlRoot is null)
        {
            return null;
        }

        var reasonBox = new TextBox
        {
            Header = header,
            PlaceholderText = "Enter rationale..."
        };

        var errorBlock = new TextBlock
        {
            Text = "A rationale is required.",
            Visibility = Visibility.Collapsed,
            Foreground = (Microsoft.UI.Xaml.Media.Brush)Application.Current.Resources["SystemFillColorCriticalBrush"]
        };

        var panel = new StackPanel { Spacing = 8, MinWidth = 360 };
        panel.Children.Add(new TextBlock { Text = description, TextWrapping = TextWrapping.Wrap });
        panel.Children.Add(reasonBox);
        panel.Children.Add(errorBlock);

        var dialog = new ContentDialog
        {
            Title = title,
            Content = panel,
            PrimaryButtonText = primaryButtonText,
            CloseButtonText = "Cancel",
            DefaultButton = ContentDialogButton.Primary,
            XamlRoot = XamlRoot
        };

        string? result = null;
        dialog.PrimaryButtonClick += (_, args) =>
        {
            if (string.IsNullOrWhiteSpace(reasonBox.Text))
            {
                errorBlock.Visibility = Visibility.Visible;
                args.Cancel = true;
                return;
            }

            result = reasonBox.Text.Trim();
        };

        var outcome = await dialog.ShowAsync();
        return outcome == ContentDialogResult.Primary ? result : null;
    }
}
