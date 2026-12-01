using Hive.App.Services;
using Hive.App.ViewModels;
using Hive.Contracts;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Navigation;

namespace Hive.App.Views;

public sealed partial class UsersPage : Page
{
    public UsersViewModel ViewModel => App.UsersViewModel;

    public UsersPage()
    {
        InitializeComponent();
        DataContext = ViewModel;
    }

    protected override async void OnNavigatedTo(NavigationEventArgs e)
    {
        base.OnNavigatedTo(e);
        if (App.MainViewModel.IsSignedIn)
        {
            await ViewModel.LoadCommand.ExecuteAsync(null);
        }
    }

    private async void CreateUserButton_Click(object sender, RoutedEventArgs e)
    {
        if (XamlRoot is null)
        {
            return;
        }

        var usernameBox = new TextBox { Header = "Username", PlaceholderText = "j.doe" };
        var displayNameBox = new TextBox { Header = "Display Name", PlaceholderText = "Jane Doe" };
        var passwordBox = new PasswordBox { Header = "Initial Password", PlaceholderText = "At least 12 characters" };
        var rolesBox = new TextBox { Header = "Roles (comma-separated)", Text = "Examiner", PlaceholderText = "Examiner, Supervisor, SoftwareAdmin" };
        var sitesBox = new TextBox { Header = "Allowed Sites (comma-separated)", Text = "site-a" };
        var allSitesToggle = new CheckBox { Content = "Grant all-sites access (*)" };
        var errorText = WorkstationDialogHelper.CreateErrorTextBlock();

        var panel = new StackPanel { Spacing = 10, MinWidth = 380 };
        panel.Children.Add(usernameBox);
        panel.Children.Add(displayNameBox);
        panel.Children.Add(passwordBox);
        panel.Children.Add(rolesBox);
        panel.Children.Add(sitesBox);
        panel.Children.Add(allSitesToggle);
        panel.Children.Add(errorText);

        var dialog = new ContentDialog
        {
            Title = "Create Local Hive User",
            Content = panel,
            PrimaryButtonText = "Create User",
            CloseButtonText = "Cancel",
            DefaultButton = ContentDialogButton.Primary,
            XamlRoot = XamlRoot
        };

        dialog.PrimaryButtonClick += async (dlg, args) =>
        {
            var deferral = args.GetDeferral();
            dlg.IsPrimaryButtonEnabled = false;
            try
            {
                errorText.Visibility = Visibility.Collapsed;
                var roles = ParseCsv(rolesBox.Text);
                var sites = ParseCsv(sitesBox.Text);
                var error = await ViewModel.CreateUserAsync(new CreateUserRequest(
                    usernameBox.Text.Trim(),
                    displayNameBox.Text.Trim(),
                    passwordBox.Password,
                    roles,
                    sites,
                    allSitesToggle.IsChecked == true));

                if (error is not null)
                {
                    errorText.Text = error;
                    errorText.Visibility = Visibility.Visible;
                    args.Cancel = true;
                }
            }
            finally
            {
                dlg.IsPrimaryButtonEnabled = true;
                deferral.Complete();
            }
        };

        await dialog.ShowAsync();
        passwordBox.Password = string.Empty;
    }

    private async void EditUserButton_Click(object sender, RoutedEventArgs e)
    {
        var selected = ViewModel.SelectedUser;
        if (selected is null || XamlRoot is null)
        {
            return;
        }

        var dto = selected.Dto;
        var displayNameBox = new TextBox { Header = "Display Name", Text = dto.DisplayName };
        var rolesBox = new TextBox { Header = "Roles (comma-separated)", Text = string.Join(", ", dto.Roles) };
        var sitesBox = new TextBox { Header = "Allowed Sites (comma-separated)", Text = string.Join(", ", dto.AllowedSiteIds) };
        var allSitesToggle = new CheckBox { Content = "Grant all-sites access (*)", IsChecked = dto.AllSitesAccess };
        var activeToggle = new CheckBox { Content = "Account Active", IsChecked = dto.IsActive };
        var errorText = WorkstationDialogHelper.CreateErrorTextBlock();

        var panel = new StackPanel { Spacing = 10, MinWidth = 380 };
        panel.Children.Add(new TextBlock { Text = $"Username: {dto.Username}", TextWrapping = TextWrapping.Wrap });
        panel.Children.Add(displayNameBox);
        panel.Children.Add(rolesBox);
        panel.Children.Add(sitesBox);
        panel.Children.Add(allSitesToggle);
        panel.Children.Add(activeToggle);
        panel.Children.Add(errorText);

        var dialog = new ContentDialog
        {
            Title = $"Edit User — {dto.DisplayName}",
            Content = panel,
            PrimaryButtonText = "Save Changes",
            CloseButtonText = "Cancel",
            DefaultButton = ContentDialogButton.Primary,
            XamlRoot = XamlRoot
        };

        dialog.PrimaryButtonClick += async (dlg, args) =>
        {
            var deferral = args.GetDeferral();
            dlg.IsPrimaryButtonEnabled = false;
            try
            {
                errorText.Visibility = Visibility.Collapsed;
                var error = await ViewModel.UpdateUserAsync(
                    dto.UserId,
                    new UpdateUserRequest(
                        displayNameBox.Text.Trim(),
                        ParseCsv(rolesBox.Text),
                        ParseCsv(sitesBox.Text),
                        allSitesToggle.IsChecked == true,
                        activeToggle.IsChecked == true));

                if (error is not null)
                {
                    errorText.Text = error;
                    errorText.Visibility = Visibility.Visible;
                    args.Cancel = true;
                }
            }
            finally
            {
                dlg.IsPrimaryButtonEnabled = true;
                deferral.Complete();
            }
        };

        await dialog.ShowAsync();
    }

    private static string[] ParseCsv(string raw) =>
        raw.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
           .Where(s => !string.IsNullOrWhiteSpace(s))
           .ToArray();
}
