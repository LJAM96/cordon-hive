using Hive.App.ViewModels;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Navigation;

namespace Hive.App.Views;

public sealed partial class SoftwareCentrePage : Page
{
    public SoftwareCentreViewModel ViewModel => App.SoftwareCentreViewModel;

    public SoftwareCentrePage()
    {
        InitializeComponent();
    }

    protected override async void OnNavigatedTo(NavigationEventArgs e)
    {
        base.OnNavigatedTo(e);
        await ViewModel.RefreshCommand.ExecuteAsync(null);
    }
}
