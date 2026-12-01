using Hive.App.ViewModels;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Navigation;
using Windows.Storage.Pickers;
using WinRT.Interop;

namespace Hive.App.Views;

public sealed partial class SupportPage : Page
{
    public SupportViewModel ViewModel => App.SupportViewModel;

    public SupportPage()
    {
        InitializeComponent();
        DataContext = ViewModel;
    }

    protected override async void OnNavigatedTo(NavigationEventArgs e)
    {
        base.OnNavigatedTo(e);
        await ViewModel.LoadCommand.ExecuteAsync(null);
    }

    private void LoadDraftButton_Click(object sender, RoutedEventArgs e)
    {
        if (sender is FrameworkElement { Tag: SupportDraftItemViewModel draft })
        {
            ViewModel.LoadDraftIntoForm(draft);
        }
    }

    private void DeleteDraftButton_Click(object sender, RoutedEventArgs e)
    {
        if (sender is FrameworkElement { Tag: SupportDraftItemViewModel draft })
        {
            ViewModel.DeleteDraft(draft);
        }
    }

    private async void UploadAttachmentButton_Click(object sender, RoutedEventArgs e)
    {
        var window = App.MainWindowInstance;
        if (window is null)
        {
            return;
        }

        try
        {
            var picker = new FileOpenPicker
            {
                ViewMode = PickerViewMode.List,
                SuggestedStartLocation = PickerLocationId.DocumentsLibrary
            };
            picker.FileTypeFilter.Add(".png");
            picker.FileTypeFilter.Add(".jpg");
            picker.FileTypeFilter.Add(".jpeg");
            picker.FileTypeFilter.Add(".txt");
            picker.FileTypeFilter.Add(".log");
            picker.FileTypeFilter.Add(".json");

            var hwnd = WindowNative.GetWindowHandle(window);
            InitializeWithWindow.Initialize(picker, hwnd);

            var file = await picker.PickSingleFileAsync();
            if (file is null)
            {
                return;
            }

            var bytes = await File.ReadAllBytesAsync(file.Path);
            await ViewModel.UploadAttachmentAsync(file.Name, bytes);
        }
        catch (Exception ex)
        {
            ViewModel.ReportUiError("Attachment Read Failed", $"Unable to read selected file: {ex.Message}");
        }
    }
}
