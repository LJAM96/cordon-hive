using Hive.App.Services;
using Hive.App.ViewModels;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Navigation;

namespace Hive.App.Views;

public sealed partial class DeploymentsPage : Page
{
    public DeploymentsViewModel ViewModel => App.DeploymentsViewModel;

    public DeploymentsPage()
    {
        InitializeComponent();
        DataContext = ViewModel;
    }

    protected override async void OnNavigatedTo(NavigationEventArgs e)
    {
        base.OnNavigatedTo(e);
        await ViewModel.LoadCommand.ExecuteAsync(null);
    }

    private async void CancelNotStartedButton_Click(object sender, RoutedEventArgs e)
    {
        if (XamlRoot is null || ViewModel.SelectedJob is not { } job)
        {
            return;
        }

        var confirmed = await WorkstationDialogHelper.ConfirmActionDialogAsync(
            XamlRoot,
            $"Cancel Not-Started Targets ({job.TitleText})",
            $"Cancel all Pending, Staged, and Deferred targets for {job.TitleText} at site {job.SiteId}? Targets already running or completed are not affected.",
            "Cancel Not-Started Targets");

        if (confirmed)
        {
            await ViewModel.CancelNotStartedAsync(job.JobId);
        }
    }
}
