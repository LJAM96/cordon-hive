using Hive.App.Services;
using Hive.App.ViewModels;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Navigation;

namespace Hive.App.Views;

public sealed partial class OperationsPage : Page
{
    public OperationsViewModel ViewModel => App.OperationsViewModel;

    public OperationsPage()
    {
        InitializeComponent();
        DataContext = ViewModel;
    }

    protected override async void OnNavigatedTo(NavigationEventArgs e)
    {
        base.OnNavigatedTo(e);
        await ViewModel.RefreshCommand.ExecuteAsync(null);
    }

    private async void ReleaseLockButton_Click(object sender, RoutedEventArgs e)
    {
        if (ViewModel.SelectedActiveOperation is null ||
            string.IsNullOrWhiteSpace(ViewModel.ReleaseReasonText))
        {
            await ViewModel.ReleaseSelectedLockCommand.ExecuteAsync(null);
            return;
        }

        var confirmed = await WorkstationDialogHelper.ConfirmActionDialogAsync(
            XamlRoot,
            "Confirm Protection Lock Release",
            $"Operation: {ViewModel.SelectedActiveOperation.Headline}\n\n" +
            $"Reason: {ViewModel.ReleaseReasonText.Trim()}\n\n" +
            "Releasing an orphaned lock allows pending maintenance/deployments to resume if the workstation is confirmed idle.",
            "Release Protection Lock");
        if (confirmed)
        {
            await ViewModel.ReleaseSelectedLockCommand.ExecuteAsync(null);
        }
    }
}
