using Hive.App.ViewModels;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Navigation;

namespace Hive.App.Views;

public sealed partial class QualityPage : Page
{
    public QualityViewModel ViewModel => App.QualityViewModel;

    public QualityPage()
    {
        InitializeComponent();
    }

    protected override async void OnNavigatedTo(NavigationEventArgs e)
    {
        base.OnNavigatedTo(e);
        await ViewModel.RefreshCommand.ExecuteAsync(null);
    }
}
