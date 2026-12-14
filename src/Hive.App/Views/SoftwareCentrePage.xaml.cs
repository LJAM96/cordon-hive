using Hive.App.ViewModels;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Navigation;

namespace Hive.App.Views;

public sealed partial class SoftwareCentrePage : Page
{
    public SoftwareCentreViewModel ViewModel => App.SoftwareCentreViewModel;

    /// <summary>Catalogue administration (publish, approve, roll back...), used by the Manage menu and Add Tool.</summary>
    public SoftwareViewModel AdminViewModel => App.SoftwareViewModel;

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

    // ---- This PC: Install / Update / Force Reinstall / Uninstall ----

    private async void InstallButton_Click(object sender, RoutedEventArgs e) => await RunAsync(sender, "Install");

    private async void UpdateButton_Click(object sender, RoutedEventArgs e) => await RunAsync(sender, "Update");

    private async void ReinstallButton_Click(object sender, RoutedEventArgs e) => await RunAsync(sender, "Reinstall");

    private async void UninstallButton_Click(object sender, RoutedEventArgs e) => await RunAsync(sender, "Uninstall");

    private async void DetailInstall_Click(object sender, RoutedEventArgs e) => await RunAsync(ViewModel.SelectedItem, "Install");

    private async void DetailUpdate_Click(object sender, RoutedEventArgs e) => await RunAsync(ViewModel.SelectedItem, "Update");

    private async void DetailReinstall_Click(object sender, RoutedEventArgs e) => await RunAsync(ViewModel.SelectedItem, "Reinstall");

    private async void DetailUninstall_Click(object sender, RoutedEventArgs e) => await RunAsync(ViewModel.SelectedItem, "Uninstall");

    private Task RunAsync(object sender, string action) =>
        RunAsync((sender as FrameworkElement)?.Tag as SoftwareCatalogueItemViewModel, action);

    private async Task RunAsync(SoftwareCatalogueItemViewModel? item, string action)
    {
        if (item is null || XamlRoot is null)
        {
            return;
        }

        // Removing a tool (even to put it straight back) closes off work in it: confirm first.
        var confirm = action switch
        {
            "Uninstall" => ($"Uninstall {item.Name}?",
                $"{item.Name} {item.Dto.InstalledVersion} will be removed from this PC in the background once it is closed. You can install it again from Software Centre.",
                "Uninstall"),
            "Reinstall" => ($"Reinstall {item.Name}?",
                $"{item.Name} will be removed and {item.ApprovedVersion} installed again, which can fix a broken installation. Save your work in {item.Name}; it runs once {item.Name} is closed.",
                "Reinstall"),
            _ => ((string, string, string)?)null
        };
        if (confirm is { } c)
        {
            var dialog = new ContentDialog
            {
                Title = c.Item1,
                Content = new TextBlock { Text = c.Item2, TextWrapping = TextWrapping.Wrap },
                PrimaryButtonText = c.Item3,
                CloseButtonText = "Cancel",
                DefaultButton = ContentDialogButton.Close,
                XamlRoot = XamlRoot
            };
            if (await dialog.ShowAsync() != ContentDialogResult.Primary)
            {
                return;
            }
        }

        await ViewModel.StartActionAsync(item, action);
    }

    // ---- Administrators ----

    private async void AddToolButton_Click(object sender, RoutedEventArgs e)
    {
        if (XamlRoot is null || !await EnsureAdminLoadedAsync())
        {
            return;
        }

        await new SoftwareAdminDialogs(XamlRoot).AddProductAsync();
        await ViewModel.RefreshCommand.ExecuteAsync(null);
    }

    /// <summary>A user puts forward a newer version; it waits for an administrator (who is notified) to approve it.</summary>
    private async void SuggestUpdateButton_Click(object sender, RoutedEventArgs e)
    {
        if (XamlRoot is null || ViewModel.SelectedItem is not { } item)
        {
            return;
        }

        await AdminViewModel.LoadCommand.ExecuteAsync(null);
        if (!AdminViewModel.CanSubmitUpdates)
        {
            await NoticeAsync("Put Forward an Update", "Your account can't put forward tool updates. Ask a lab administrator.");
            return;
        }

        await new SoftwareAdminDialogs(XamlRoot, item.ProductId).PublishUpdateAsync();
        await ViewModel.RefreshCommand.ExecuteAsync(null);
    }

    private async void PublishUpdateMenu_Click(object sender, RoutedEventArgs e) =>
        await ManageAsync(dialogs => dialogs.PublishUpdateAsync());

    private async void UpdatePolicyMenu_Click(object sender, RoutedEventArgs e) =>
        await ManageAsync(dialogs => dialogs.UpdatePolicyAsync());

    private async void ApproveMenu_Click(object sender, RoutedEventArgs e) =>
        await ManageReleaseAsync(
            releases => releases.Where(r => r.IsDraft).OrderByDescending(r => r.Dto.CreatedAtUtc).FirstOrDefault(),
            "There is no version of this tool waiting for approval.",
            dialogs => dialogs.ApproveSelectedReleaseAsync());

    private async void WithdrawMenu_Click(object sender, RoutedEventArgs e) =>
        await ManageReleaseAsync(
            releases => releases.FirstOrDefault(r => r.IsCurrent),
            "This tool has no current version to withdraw.",
            dialogs => dialogs.WithdrawSelectedReleaseAsync());

    private async void RollBackMenu_Click(object sender, RoutedEventArgs e)
    {
        if (XamlRoot is null || ViewModel.SelectedItem is not { } item || !await EnsureAdminLoadedAsync())
        {
            return;
        }

        var archived = AdminViewModel.AllReleases
            .Where(r => r.ProductId == item.ProductId && !r.IsDraft && !r.IsCurrent)
            .OrderByDescending(r => r.Dto.CreatedAtUtc)
            .ToList();
        if (archived.Count == 0)
        {
            await NoticeAsync("Roll Back", $"There is no earlier version of {item.Name} in the archive to roll back to.");
            return;
        }

        var picker = new ComboBox
        {
            Header = "Roll back to",
            HorizontalAlignment = HorizontalAlignment.Stretch,
            ItemsSource = archived.Select(r => $"{r.VersionRaw}  ({r.StatusText})").ToList(),
            SelectedIndex = 0
        };
        var choose = new ContentDialog
        {
            Title = $"Roll {item.Name} back",
            Content = picker,
            PrimaryButtonText = "Next",
            CloseButtonText = "Cancel",
            DefaultButton = ContentDialogButton.Primary,
            XamlRoot = XamlRoot
        };
        if (await choose.ShowAsync() != ContentDialogResult.Primary || picker.SelectedIndex < 0)
        {
            return;
        }

        AdminViewModel.SelectedRelease = archived[picker.SelectedIndex];
        await new SoftwareAdminDialogs(XamlRoot, item.ProductId).RollBackToSelectedReleaseAsync();
        await ViewModel.RefreshCommand.ExecuteAsync(null);
    }

    private async Task ManageAsync(Func<SoftwareAdminDialogs, Task> open)
    {
        if (XamlRoot is null || ViewModel.SelectedItem is not { } item || !await EnsureAdminLoadedAsync())
        {
            return;
        }

        await open(new SoftwareAdminDialogs(XamlRoot, item.ProductId));
        await ViewModel.RefreshCommand.ExecuteAsync(null);
    }

    private async Task ManageReleaseAsync(
        Func<IEnumerable<SoftwareReleaseItemViewModel>, SoftwareReleaseItemViewModel?> pick,
        string noneMessage,
        Func<SoftwareAdminDialogs, Task> open)
    {
        if (XamlRoot is null || ViewModel.SelectedItem is not { } item || !await EnsureAdminLoadedAsync())
        {
            return;
        }

        if (pick(AdminViewModel.AllReleases.Where(r => r.ProductId == item.ProductId)) is not { } release)
        {
            await NoticeAsync(item.Name, noneMessage);
            return;
        }

        AdminViewModel.SelectedRelease = release;
        await open(new SoftwareAdminDialogs(XamlRoot, item.ProductId));
        await ViewModel.RefreshCommand.ExecuteAsync(null);
    }

    /// <summary>The admin dialogs work from the full product and release lists: load them on first use.</summary>
    private async Task<bool> EnsureAdminLoadedAsync()
    {
        await AdminViewModel.LoadCommand.ExecuteAsync(null);
        return AdminViewModel.CanManageCatalogue || AdminViewModel.CanApproveReleases;
    }

    private async Task NoticeAsync(string title, string message)
    {
        if (XamlRoot is null)
        {
            return;
        }

        await new ContentDialog
        {
            Title = title,
            Content = new TextBlock { Text = message, TextWrapping = TextWrapping.Wrap },
            CloseButtonText = "OK",
            XamlRoot = XamlRoot
        }.ShowAsync();
    }
}
