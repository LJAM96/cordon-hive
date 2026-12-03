using Hive.App.Services;
using Hive.App.ViewModels;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Navigation;

namespace Hive.App.Views;

public sealed partial class AssetsPage : Page
{
    public AssetsViewModel ViewModel => App.AssetsViewModel;

    public AssetsPage()
    {
        InitializeComponent();
        DataContext = ViewModel;
    }

    protected override async void OnNavigatedTo(NavigationEventArgs e)
    {
        base.OnNavigatedTo(e);
        await ViewModel.LoadCommand.ExecuteAsync(null);
    }

    private async void TransferCustodyButton_Click(object sender, RoutedEventArgs e)
    {
        if (XamlRoot is null || ViewModel.SelectedAsset is not { } asset)
        {
            return;
        }

        var userCombo = WorkstationDialogHelper.CreateUserPickerComboBox(
            ViewModel.CachedUsers,
            asset.Dto.AllocatedUserSid,
            includeUnassignedOption: true,
            header: "Assigned User");

        var deviceCombo = new ComboBox
        {
            Header = "Linked Workstation (Optional)",
            HorizontalAlignment = HorizontalAlignment.Stretch
        };
        deviceCombo.Items.Add(new ComboBoxItem { Content = "(None / Keep Unlinked)", Tag = (Guid?)null });
        var selectedDevIndex = 0;
        var idx = 1;
        foreach (var dev in ViewModel.CachedDevices.OrderBy(d => d.Hostname, StringComparer.OrdinalIgnoreCase))
        {
            deviceCombo.Items.Add(new ComboBoxItem { Content = $"{dev.DisplayName} ({dev.SiteId})", Tag = (Guid?)dev.DeviceId });
            if (asset.Dto.LinkedDeviceId == dev.DeviceId)
            {
                selectedDevIndex = idx;
            }

            idx++;
        }
        deviceCombo.SelectedIndex = selectedDevIndex;

        var locationBox = new TextBox
        {
            Header = "New Location Label",
            Text = asset.Dto.LocationLabel ?? string.Empty,
            PlaceholderText = "e.g. Lab 2 / Bench A"
        };
        var reasonBox = new TextBox
        {
            Header = "Custody Transfer Reason (Mandatory)",
            PlaceholderText = "e.g. Issued for case triage"
        };
        var errorText = CreateErrorBlock();

        var panel = new StackPanel { Spacing = 8, MinWidth = 380 };
        panel.Children.Add(new TextBlock { Text = $"{asset.AssetNumber} · Current custodian: {asset.AllocatedUserSid}", TextWrapping = TextWrapping.Wrap });
        panel.Children.Add(userCombo);
        panel.Children.Add(deviceCombo);
        panel.Children.Add(locationBox);
        panel.Children.Add(reasonBox);
        panel.Children.Add(errorText);

        var dialog = new ContentDialog
        {
            Title = $"Transfer Custody — {asset.AssetNumber}",
            Content = panel,
            PrimaryButtonText = "Transfer",
            CloseButtonText = "Cancel",
            DefaultButton = ContentDialogButton.Primary,
            XamlRoot = XamlRoot
        };

        dialog.PrimaryButtonClick += async (s, args) =>
        {
            var deferral = args.GetDeferral();
            s.IsPrimaryButtonEnabled = false;
            try
            {
                errorText.Visibility = Visibility.Collapsed;
                if (string.IsNullOrWhiteSpace(reasonBox.Text))
                {
                    errorText.Text = "Transfer reason is required.";
                    errorText.Visibility = Visibility.Visible;
                    args.Cancel = true;
                    return;
                }

                var userSid = (userCombo.SelectedItem as WorkstationDialogHelper.UserPickerOption)?.ValueIdentifier;
                var deviceId = (deviceCombo.SelectedItem as ComboBoxItem)?.Tag as Guid?;
                var err = await ViewModel.TransferSelectedAssetAsync(userSid, deviceId, locationBox.Text, reasonBox.Text.Trim());
                if (err is not null)
                {
                    errorText.Text = err;
                    errorText.Visibility = Visibility.Visible;
                    args.Cancel = true;
                }
            }
            finally
            {
                s.IsPrimaryButtonEnabled = true;
                deferral.Complete();
            }
        };

        await dialog.ShowAsync();
    }

    private async void VerifyAssetButton_Click(object sender, RoutedEventArgs e)
    {
        if (XamlRoot is null || ViewModel.SelectedAsset is not { } asset)
        {
            return;
        }

        var conditionCombo = new ComboBox
        {
            Header = "Verified Condition",
            HorizontalAlignment = HorizontalAlignment.Stretch
        };
        foreach (var cond in ViewModel.VerificationConditionOptions)
        {
            conditionCombo.Items.Add(cond);
        }
        conditionCombo.SelectedItem = ViewModel.VerificationConditionOptions.Contains(asset.Condition)
            ? asset.Condition
            : ViewModel.VerificationConditionOptions[0];

        var nextDaysBox = new NumberBox
        {
            Header = "Next Verification Due (Days)",
            Minimum = 30,
            Maximum = 1095,
            Value = 180,
            SpinButtonPlacementMode = NumberBoxSpinButtonPlacementMode.Inline
        };
        var reportRefBox = new TextBox
        {
            Header = "Verification Reference (Optional)",
            PlaceholderText = "e.g. LAB-INV-2026-Q4"
        };
        var reasonBox = new TextBox
        {
            Header = "Verification Notes (Mandatory)",
            PlaceholderText = "Physical serial and QR match verified"
        };
        var errorText = CreateErrorBlock();

        var panel = new StackPanel { Spacing = 8, MinWidth = 380 };
        panel.Children.Add(conditionCombo);
        panel.Children.Add(nextDaysBox);
        panel.Children.Add(reportRefBox);
        panel.Children.Add(reasonBox);
        panel.Children.Add(errorText);

        var dialog = new ContentDialog
        {
            Title = $"Verify Physical Asset — {asset.AssetNumber}",
            Content = panel,
            PrimaryButtonText = "Verify Asset",
            CloseButtonText = "Cancel",
            DefaultButton = ContentDialogButton.Primary,
            XamlRoot = XamlRoot
        };

        dialog.PrimaryButtonClick += async (s, args) =>
        {
            var deferral = args.GetDeferral();
            s.IsPrimaryButtonEnabled = false;
            try
            {
                errorText.Visibility = Visibility.Collapsed;
                if (string.IsNullOrWhiteSpace(reasonBox.Text))
                {
                    errorText.Text = "Verification notes are required.";
                    errorText.Visibility = Visibility.Visible;
                    args.Cancel = true;
                    return;
                }

                var condition = conditionCombo.SelectedItem as string ?? "Good";
                var days = double.IsNaN(nextDaysBox.Value) ? 180 : (int)Math.Round(nextDaysBox.Value);
                var err = await ViewModel.VerifySelectedAssetAsync(condition, reasonBox.Text.Trim(), days, reportRefBox.Text);
                if (err is not null)
                {
                    errorText.Text = err;
                    errorText.Visibility = Visibility.Visible;
                    args.Cancel = true;
                }
            }
            finally
            {
                s.IsPrimaryButtonEnabled = true;
                deferral.Complete();
            }
        };

        await dialog.ShowAsync();
    }

    private async void RevokeQrButton_Click(object sender, RoutedEventArgs e)
    {
        if (XamlRoot is null || ViewModel.SelectedAsset is not { } asset)
        {
            return;
        }

        var reasonBox = new TextBox
        {
            Header = "QR Revocation Reason (Mandatory)",
            PlaceholderText = "e.g. Damaged label replaced"
        };
        var errorText = CreateErrorBlock();
        var panel = new StackPanel { Spacing = 8, MinWidth = 360 };
        panel.Children.Add(new TextBlock
        {
            Text = $"Revoke QR code label for {asset.AssetNumber}? Existing printed QR tags will no longer resolve.",
            TextWrapping = TextWrapping.Wrap
        });
        panel.Children.Add(reasonBox);
        panel.Children.Add(errorText);

        var dialog = new ContentDialog
        {
            Title = "Revoke Asset QR Label",
            Content = panel,
            PrimaryButtonText = "Revoke QR",
            CloseButtonText = "Cancel",
            DefaultButton = ContentDialogButton.Primary,
            XamlRoot = XamlRoot
        };

        dialog.PrimaryButtonClick += async (s, args) =>
        {
            var deferral = args.GetDeferral();
            s.IsPrimaryButtonEnabled = false;
            try
            {
                errorText.Visibility = Visibility.Collapsed;
                if (string.IsNullOrWhiteSpace(reasonBox.Text))
                {
                    errorText.Text = "Revocation reason is required.";
                    errorText.Visibility = Visibility.Visible;
                    args.Cancel = true;
                    return;
                }

                var err = await ViewModel.RevokeSelectedAssetQrAsync(reasonBox.Text.Trim());
                if (err is not null)
                {
                    errorText.Text = err;
                    errorText.Visibility = Visibility.Visible;
                    args.Cancel = true;
                }
            }
            finally
            {
                s.IsPrimaryButtonEnabled = true;
                deferral.Complete();
            }
        };

        await dialog.ShowAsync();
    }

    private async void ReconcileDeviceButton_Click(object sender, RoutedEventArgs e)
    {
        if (XamlRoot is null)
        {
            return;
        }

        if (ViewModel.CachedDevices.Count == 0)
        {
            await ViewModel.ReconcileDeviceAsync(Guid.Empty);
            return;
        }

        var deviceCombo = new ComboBox
        {
            Header = "Workstation to Reconcile",
            HorizontalAlignment = HorizontalAlignment.Stretch
        };
        var selectedIdx = 0;
        var idx = 0;
        var linkedId = ViewModel.SelectedAsset?.Dto.LinkedDeviceId;
        foreach (var dev in ViewModel.CachedDevices.OrderBy(d => d.Hostname, StringComparer.OrdinalIgnoreCase))
        {
            deviceCombo.Items.Add(new ComboBoxItem { Content = $"{dev.DisplayName} ({dev.SiteId})", Tag = dev.DeviceId });
            if (linkedId == dev.DeviceId)
            {
                selectedIdx = idx;
            }

            idx++;
        }
        deviceCombo.SelectedIndex = selectedIdx;

        var dialog = new ContentDialog
        {
            Title = "Reconcile Hardware Inventory with Assets",
            Content = deviceCombo,
            PrimaryButtonText = "Run Reconciliation",
            CloseButtonText = "Cancel",
            DefaultButton = ContentDialogButton.Primary,
            XamlRoot = XamlRoot
        };

        if (await dialog.ShowAsync() == ContentDialogResult.Primary &&
            (deviceCombo.SelectedItem as ComboBoxItem)?.Tag is Guid targetDeviceId)
        {
            await ViewModel.ReconcileDeviceAsync(targetDeviceId);
        }
    }

    private static TextBlock CreateErrorBlock() =>
        new()
        {
            Visibility = Visibility.Collapsed,
            TextWrapping = TextWrapping.Wrap,
            Foreground = (Brush)Application.Current.Resources["SystemFillColorCriticalBrush"]
        };
}
