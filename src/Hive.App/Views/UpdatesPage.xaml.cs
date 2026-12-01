using Hive.App.Services;
using Hive.App.ViewModels;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Navigation;

namespace Hive.App.Views;

public sealed partial class UpdatesPage : Page
{
    public UpdatesViewModel ViewModel => App.UpdatesViewModel;

    public UpdatesPage()
    {
        InitializeComponent();
        DataContext = ViewModel;
    }

    protected override async void OnNavigatedTo(NavigationEventArgs e)
    {
        base.OnNavigatedTo(e);
        await ViewModel.LoadCommand.ExecuteAsync(null);
    }

    private async void RevokeComponentReleaseButton_Click(object sender, RoutedEventArgs e)
    {
        if (XamlRoot is null || ViewModel.SelectedComponentRelease is not { } release)
        {
            return;
        }

        var reasonBox = new TextBox
        {
            Header = "Revocation Reason",
            PlaceholderText = "Enter mandatory security or quality reason..."
        };
        var errorText = new TextBlock
        {
            Text = "A revocation reason is required.",
            Visibility = Visibility.Collapsed,
            Foreground = (Microsoft.UI.Xaml.Media.Brush)Application.Current.Resources["SystemFillColorCriticalBrush"]
        };

        var panel = new StackPanel { Spacing = 8, MinWidth = 360 };
        panel.Children.Add(new TextBlock
        {
            Text = $"Revoke signed component release {release.HeaderText}? Agents will stop installing this version.",
            TextWrapping = TextWrapping.Wrap
        });
        panel.Children.Add(reasonBox);
        panel.Children.Add(errorText);

        var dialog = new ContentDialog
        {
            Title = "Revoke Signed Component Release",
            Content = panel,
            PrimaryButtonText = "Revoke Release",
            CloseButtonText = "Cancel",
            DefaultButton = ContentDialogButton.Primary,
            XamlRoot = XamlRoot
        };

        string? reason = null;
        dialog.PrimaryButtonClick += (_, args) =>
        {
            if (string.IsNullOrWhiteSpace(reasonBox.Text))
            {
                errorText.Visibility = Visibility.Visible;
                args.Cancel = true;
                return;
            }

            reason = reasonBox.Text.Trim();
        };

        if (await dialog.ShowAsync() == ContentDialogResult.Primary && reason is not null)
        {
            await ViewModel.RevokeSelectedComponentReleaseWithReasonAsync(reason);
        }
    }
}
