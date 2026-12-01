using Hive.App.ViewModels;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Navigation;

namespace Hive.App.Views;

public sealed partial class OverviewPage : Page
{
    public OverviewViewModel ViewModel => App.OverviewViewModel;

    public OverviewPage()
    {
        InitializeComponent();
        DataContext = ViewModel;
    }

    protected override async void OnNavigatedTo(NavigationEventArgs e)
    {
        base.OnNavigatedTo(e);
        if (!ViewModel.HasLoadedOnce && App.MainViewModel.IsSignedIn)
        {
            await ViewModel.LoadCommand.ExecuteAsync(null);
        }
    }

    private void MetricCard_Clicked(object? sender, string pageKey)
    {
        if (!string.IsNullOrWhiteSpace(pageKey))
        {
            App.MainWindowInstance?.NavigateTo(pageKey);
        }
    }

    private void AttentionList_ItemClick(object sender, ItemClickEventArgs e)
    {
        if (e.ClickedItem is not OverviewAttentionItem item)
        {
            return;
        }

        if (item.TargetDeviceId is Guid id &&
            string.Equals(item.TargetPageKey, MainViewModel.PageKeys.WorkstationDetail, StringComparison.Ordinal))
        {
            App.MainWindowInstance?.NavigateToWorkstationDetail(id);
            return;
        }

        App.MainWindowInstance?.NavigateTo(item.TargetPageKey);
    }
}
