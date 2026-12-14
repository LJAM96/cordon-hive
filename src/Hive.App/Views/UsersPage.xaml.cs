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
            await ViewModel.LoadDirectoryAsync();
        }
    }

    private async void ReloadDirectoryButton_Click(object sender, RoutedEventArgs e) =>
        await ViewModel.LoadDirectoryAsync();

    private async void MakeAdministratorButton_Click(object sender, RoutedEventArgs e)
    {
        if (ViewModel.SelectedDirectoryAccount is not { } account)
        {
            return;
        }

        if (await ConfirmAsync(
                $"Make {account.DisplayName} an administrator?",
                "Administrators can manage every lab PC, release software updates, and change who has access, including this page.",
                "Make Administrator"))
        {
            await ApplyAccessAsync("Administrator");
        }
    }

    private async void MakeUserButton_Click(object sender, RoutedEventArgs e)
    {
        if (ViewModel.SelectedDirectoryAccount is not { } account)
        {
            return;
        }

        var body = account.Level == DirectoryAccessItemViewModel.Administrator
            ? $"{account.DisplayName} loses administrator access straight away, even if they're in an AD admin group."
            : $"{account.DisplayName} can sign in to Hive as a normal user, even if they're not in an AD group that gives access.";
        if (await ConfirmAsync($"Make {account.DisplayName} a normal user?", body, "Make Normal User"))
        {
            await ApplyAccessAsync("User");
        }
    }

    private async void UseAdGroupsButton_Click(object sender, RoutedEventArgs e) =>
        await ApplyAccessAsync("Default");

    private async Task ApplyAccessAsync(string level)
    {
        DirectoryError.IsOpen = false;
        if (await ViewModel.SetSelectedAccessAsync(level) is { } error)
        {
            DirectoryError.Message = error;
            DirectoryError.IsOpen = true;
        }
    }

    private async Task<bool> ConfirmAsync(string title, string body, string primary)
    {
        if (XamlRoot is null)
        {
            return false;
        }

        var dialog = new ContentDialog
        {
            Title = title,
            Content = new TextBlock { Text = body, TextWrapping = TextWrapping.Wrap },
            PrimaryButtonText = primary,
            CloseButtonText = "Cancel",
            DefaultButton = ContentDialogButton.Close,
            XamlRoot = XamlRoot
        };
        return await dialog.ShowAsync() == ContentDialogResult.Primary;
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
        var errorText = WorkstationDialogHelper.CreateErrorTextBlock();

        var panel = new StackPanel { Spacing = 10, MinWidth = 380 };
        panel.Children.Add(usernameBox);
        panel.Children.Add(displayNameBox);
        panel.Children.Add(passwordBox);
        panel.Children.Add(rolesBox);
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
                var error = await ViewModel.CreateUserAsync(new CreateUserRequest(
                    usernameBox.Text.Trim(),
                    displayNameBox.Text.Trim(),
                    passwordBox.Password,
                    roles,
                    new[] { LabSite.Id },
                    AllSitesAccess: true));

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
        var activeToggle = new CheckBox { Content = "Account Active", IsChecked = dto.IsActive };
        var errorText = WorkstationDialogHelper.CreateErrorTextBlock();

        var panel = new StackPanel { Spacing = 10, MinWidth = 380 };
        panel.Children.Add(new TextBlock { Text = $"Username: {dto.Username}", TextWrapping = TextWrapping.Wrap });
        panel.Children.Add(displayNameBox);
        panel.Children.Add(rolesBox);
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
                        new[] { LabSite.Id },
                        true,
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
