using Hive.App.Services;
using Hive.App.ViewModels;
using Hive.Contracts;
using Hive.Domain.Devices;
using Hive.Domain.RemoteAccess;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Navigation;
using Windows.ApplicationModel.DataTransfer;

namespace Hive.App.Views;

public sealed partial class WorkstationDetailPage : Page
{
    private const string MaskedPasswordPlaceholder = "••••••••••••••••";

    public WorkstationDetailViewModel ViewModel => App.WorkstationDetailViewModel;

    private CancellationTokenSource? _navigationCts;

    public WorkstationDetailPage()
    {
        InitializeComponent();
        DataContext = ViewModel;
    }

    private void DetailTabs_SizeChanged(object sender, SizeChangedEventArgs e)
    {
        var tabs = (TabView)sender;
        var mode = e.NewSize.Width < 860
            ? TabViewWidthMode.Compact
            : TabViewWidthMode.SizeToContent;
        if (tabs.TabWidthMode != mode)
        {
            tabs.TabWidthMode = mode;
        }
    }

    private void DetailTabs_SelectionChanged(object sender, SelectionChangedEventArgs _)
    {
        if (sender is not TabView { IsLoaded: true, SelectedItem: TabViewItem { Content: UIElement content } } ||
            ViewModel.ReduceMotion)
        {
            return;
        }

        var visual = Microsoft.UI.Xaml.Hosting.ElementCompositionPreview.GetElementVisual(content);
        var fade = visual.Compositor.CreateScalarKeyFrameAnimation();
        fade.InsertKeyFrame(0, 0.65f);
        fade.InsertKeyFrame(1, 1f);
        fade.Duration = TimeSpan.FromMilliseconds(160);
        visual.StartAnimation(nameof(visual.Opacity), fade);
    }

    protected override async void OnNavigatedTo(NavigationEventArgs e)
    {
        base.OnNavigatedTo(e);
        _navigationCts?.Cancel();
        _navigationCts?.Dispose();
        _navigationCts = new CancellationTokenSource();

        if (!App.MainViewModel.CanNavigateTo(MainViewModel.PageKeys.WorkstationDetail))
        {
            App.MainViewModel.ReportPermissionDenied(MainViewModel.PageKeys.WorkstationDetail);
            App.MainWindowInstance?.NavigateTo(MainViewModel.PageKeys.Overview);
            return;
        }

        try
        {
            if (e.Parameter is Guid deviceId && deviceId != Guid.Empty)
            {
                await ViewModel.LoadAsync(deviceId, _navigationCts.Token);
            }
            else if (App.WorkstationsViewModel.SelectedWorkstation is { } selected)
            {
                await ViewModel.LoadAsync(selected.DeviceId, _navigationCts.Token);
            }
        }
        catch (OperationCanceledException)
        {
            // Navigation left the page cleanly.
        }
    }

    protected override void OnNavigatedFrom(NavigationEventArgs e)
    {
        base.OnNavigatedFrom(e);
        _navigationCts?.Cancel();
        _navigationCts?.Dispose();
        _navigationCts = null;
    }

    private void BackButton_Click(object sender, RoutedEventArgs e)
    {
        App.MainWindowInstance?.NavigateTo(MainViewModel.PageKeys.Workstations);
    }

    private async void ContextualRemoteButton_Click(object sender, RoutedEventArgs e)
    {
        if (ViewModel.Connectivity == ConnectivityState.Online)
        {
            await LaunchLanRdpCoreAsync();
            return;
        }

        if (ViewModel.Connectivity == ConnectivityState.Offline)
        {
            var reason = await WorkstationDialogHelper.PromptReasonDialogAsync(
                XamlRoot,
                title: $"Wake on LAN — {ViewModel.Hostname}",
                description: $"Offline does not mean powered off. Confirm the reason for waking {ViewModel.Hostname}.",
                primaryButtonText: "Send Wake on LAN",
                reasonPlaceholder: "e.g. Patch window or diagnostic readiness");
            if (reason is not null)
            {
                ViewModel.WakeReason = reason;
                await ViewModel.RequestWakeCommand.ExecuteAsync(null);
            }
            return;
        }

        await ViewModel.RefreshCommand.ExecuteAsync(null);
    }

    private async void EditAssignmentButton_Click(object sender, RoutedEventArgs e)
    {
        if (XamlRoot is null)
        {
            return;
        }

        var users = await ViewModel.LoadUsersForAssignmentPickerAsync();
        var aliasBox = new TextBox
        {
            Header = "Alias (optional)",
            PlaceholderText = "Shown instead of the computer name, e.g. Imaging Bench 2",
            Text = ViewModel.CurrentAliasRaw,
            MaxLength = 64
        };
        AutomationProperties.SetName(aliasBox, "Workstation Alias Input");

        var automaticBox = new CheckBox
        {
            Content = "Assign automatically to the user who signs in most often",
            IsChecked = ViewModel.IsAutomaticAssignment
        };
        AutomationProperties.SetName(automaticBox, "Automatic Assignment");

        var assetBox = new TextBox
        {
            Header = "Asset Number",
            PlaceholderText = "e.g. DFU-WS-014",
            Text = ViewModel.CurrentAssetNumberRaw
        };
        AutomationProperties.SetName(assetBox, "Edit Asset Number Input");

        var userCombo = WorkstationDialogHelper.CreateUserPickerComboBox(
            users,
            ViewModel.CurrentAssignedUserSidRaw,
            includeUnassignedOption: true,
            header: "Assigned Examiner");

        var oldSummary = $"Current: Asset = '{(string.IsNullOrWhiteSpace(ViewModel.CurrentAssetNumberRaw) ? "Unassigned" : ViewModel.CurrentAssetNumberRaw)}', Examiner = '{ViewModel.AssignedUserDisplay}'";
        var previewText = new TextBlock
        {
            Style = Application.Current.Resources["CaptionTextBlockStyle"] as Style,
            TextWrapping = TextWrapping.Wrap
        };

        void RefreshPreview()
        {
            var nextAsset = string.IsNullOrWhiteSpace(assetBox.Text) ? "Unassigned" : assetBox.Text.Trim();
            var nextUser = (userCombo.SelectedItem as WorkstationDialogHelper.UserPickerOption)?.DisplayLabel ?? "Unassigned";
            previewText.Text = $"{oldSummary}\nProposed: Asset = '{nextAsset}', Examiner = '{nextUser}'";
        }

        assetBox.TextChanged += (_, _) => RefreshPreview();
        userCombo.SelectionChanged += (_, _) => RefreshPreview();
        RefreshPreview();

        void RefreshMode() => userCombo.IsEnabled = automaticBox.IsChecked != true;
        automaticBox.Checked += (_, _) => RefreshMode();
        automaticBox.Unchecked += (_, _) => RefreshMode();
        RefreshMode();

        var errorText = WorkstationDialogHelper.CreateErrorTextBlock();

        var panel = new StackPanel { Spacing = 10, MinWidth = 380 };
        panel.Children.Add(new TextBlock
        {
            Text = $"Update the alias, asset tag and examiner assignment for {ViewModel.Hostname}. Current interactive sessions remain tracked separately.",
            TextWrapping = TextWrapping.Wrap
        });
        panel.Children.Add(aliasBox);
        panel.Children.Add(assetBox);
        panel.Children.Add(automaticBox);
        panel.Children.Add(userCombo);
        panel.Children.Add(previewText);
        panel.Children.Add(errorText);

        var dialog = new ContentDialog
        {
            Title = $"Edit Name & Assignment — {ViewModel.Hostname}",
            Content = panel,
            PrimaryButtonText = "Save Assignment",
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
                var pickedSid = (userCombo.SelectedItem as WorkstationDialogHelper.UserPickerOption)?.ValueIdentifier;
                var err = await ViewModel.UpdateIdentityAndAssignmentAsync(
                    aliasBox.Text, automaticBox.IsChecked == true, assetBox.Text, pickedSid);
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

    private async void DeleteEscrowButton_Click(object sender, RoutedEventArgs e)
    {
        var reason = await WorkstationDialogHelper.PromptReasonDialogAsync(
            XamlRoot,
            $"Remove Break-Glass Escrow — {ViewModel.Hostname}",
            "Confirm operational reason for removing the escrowed local credential for this workstation.",
            "Remove Escrow",
            reasonPlaceholder: "e.g. Decommissioned local admin account");
        if (reason is not null)
        {
            await ViewModel.DeleteEscrowWithReasonAsync(reason);
        }
    }

    private async void SendWorkstationNotificationButton_Click(object sender, RoutedEventArgs e)
    {
        if (!ViewModel.SendWorkstationNotificationCommand.CanExecute(null))
        {
            return;
        }

        var confirmed = await WorkstationDialogHelper.ConfirmActionDialogAsync(
            XamlRoot,
            "Confirm Scoped Notification",
            $"{ViewModel.NotifyAudiencePreviewText}\n\nMessage:\n{ViewModel.NotifyMessage.Trim()}\n\nOffline recipients will receive this notification durably upon reconnect.",
            "Send Notification");
        if (confirmed)
        {
            await ViewModel.SendWorkstationNotificationCommand.ExecuteAsync(null);
        }
    }

    private async void LaunchLanRdpButton_Click(object sender, RoutedEventArgs e) =>
        await LaunchLanRdpCoreAsync();

    private async Task LaunchLanRdpCoreAsync()
    {
        if (XamlRoot is null)
        {
            return;
        }

        var reason = await WorkstationDialogHelper.PromptReasonDialogAsync(
            XamlRoot,
            title: "Launch LAN RDP",
            description: $"Enter the operational reason for initiating a LAN RDP session to {ViewModel.Hostname}.",
            primaryButtonText: "Check Policy");
        if (reason is null)
        {
            return;
        }

        var authResult = await ViewModel.RequestRdpAsync(reason, useEscrowedCredential: false);
        if (!authResult.IsSuccess || authResult.Value is null)
        {
            ViewModel.SetRemoteAccessFeedback(
                InfoBarSeverity.Error,
                "RDP Request Rejected",
                authResult.ErrorMessage ?? "Server rejected the RDP authorization request.");
            return;
        }

        var auth = authResult.Value;
        if (!auth.Allowed || string.IsNullOrWhiteSpace(auth.ApprovedHostname))
        {
            ViewModel.SetRemoteAccessFeedback(
                InfoBarSeverity.Warning,
                "RDP Blocked by Policy",
                auth.BlockedReason ?? "Remote access is currently blocked for this workstation.");
            return;
        }

        var confirmed = await WorkstationDialogHelper.ConfirmRdpLaunchDialogAsync(XamlRoot, auth, isAssisted: false);
        if (!confirmed)
        {
            return;
        }

        ViewModel.SetRemoteAccessFeedback(
            InfoBarSeverity.Informational,
            "Launching Native RDP",
            $"Starting mstsc.exe for {auth.ApprovedHostname}:{auth.RdpPort} (NLA/TLS enforced, redirection disabled)...");

        var launchResult = await Win32RdpLauncher.LaunchLanRdpAsync(auth.ApprovedHostname, auth.RdpPort);
        if (!launchResult.Launched)
        {
            ViewModel.SetRemoteAccessFeedback(
                InfoBarSeverity.Error,
                "RDP Launch Failed",
                launchResult.ErrorMessage ?? "Unable to launch mstsc.exe.");
            return;
        }

        ViewModel.SetRemoteAccessFeedback(
            InfoBarSeverity.Success,
            "LAN RDP Launched",
            $"Native mstsc.exe launched for {auth.ApprovedHostname}:{auth.RdpPort}.");
    }

    private async void AssistedRdpButton_Click(object sender, RoutedEventArgs e)
    {
        if (XamlRoot is null)
        {
            return;
        }

        var reason = await WorkstationDialogHelper.PromptReasonDialogAsync(
            XamlRoot,
            title: "Assisted RDP as Escrowed User",
            description: $"Enter the mandatory forensic/operational reason for break-glass assisted RDP to {ViewModel.Hostname}. This checkout is audited.",
            primaryButtonText: "Authorize & Continue");
        if (reason is null)
        {
            return;
        }

        var authResult = await ViewModel.RequestRdpAsync(reason, useEscrowedCredential: true);
        if (!authResult.IsSuccess || authResult.Value is null)
        {
            ViewModel.SetRemoteAccessFeedback(
                InfoBarSeverity.Error,
                "Assisted RDP Rejected",
                authResult.ErrorMessage ?? "Server rejected the assisted RDP authorization request.");
            return;
        }

        var auth = authResult.Value;
        if (!auth.Allowed || string.IsNullOrWhiteSpace(auth.ApprovedHostname))
        {
            ViewModel.SetRemoteAccessFeedback(
                InfoBarSeverity.Warning,
                "Assisted RDP Blocked by Policy",
                auth.BlockedReason ?? "Remote access is currently blocked for this workstation.");
            return;
        }

        var confirmed = await WorkstationDialogHelper.ConfirmRdpLaunchDialogAsync(XamlRoot, auth, isAssisted: true);
        if (!confirmed)
        {
            return;
        }

        var revealResult = await ViewModel.RevealEscrowCredentialAsync(reason, EscrowRevealPurposes.AssistedRdp);
        if (!revealResult.IsSuccess || revealResult.Value is null)
        {
            ViewModel.SetRemoteAccessFeedback(
                InfoBarSeverity.Error,
                "Break-Glass Checkout Failed",
                revealResult.ErrorMessage ?? "Unable to retrieve escrowed workstation credential.");
            return;
        }

        var reveal = revealResult.Value;
        ViewModel.SetRemoteAccessFeedback(
            InfoBarSeverity.Informational,
            "Launching Assisted RDP",
            $"Injecting ephemeral TERMSRV/{auth.ApprovedHostname} session credential and starting mstsc.exe...");

        var launchResult = await Win32RdpLauncher.LaunchAssistedRdpAsync(
            auth.ApprovedHostname,
            auth.RdpPort,
            reveal.AccountUsername,
            reveal.Password);

        if (launchResult.Launched)
        {
            ViewModel.SetRemoteAccessFeedback(
                InfoBarSeverity.Success,
                "Assisted RDP Launched",
                $"Launched mstsc.exe for {auth.ApprovedHostname} as {reveal.AccountUsername}; temporary TERMSRV credential deleted.");
            return;
        }

        if (launchResult.CredentialStoreBlocked)
        {
            ViewModel.SetRemoteAccessFeedback(
                InfoBarSeverity.Warning,
                "Credential Store Blocked by OS Policy",
                $"{launchResult.ErrorMessage} Falling back to audited reveal dialog for manual NLA entry.");

            await ShowMaskedRevealDialogAsync(
                reveal,
                fallbackBannerMessage: "Windows Credential Manager / Credential Guard blocked ephemeral TERMSRV injection. Use the audited credential below at the NLA prompt.");
            return;
        }

        ViewModel.SetRemoteAccessFeedback(
            InfoBarSeverity.Error,
            "Assisted RDP Launch Failed",
            launchResult.ErrorMessage ?? "Unable to launch mstsc.exe.");
    }

    private async void RevealPhysicalSignInButton_Click(object sender, RoutedEventArgs e)
    {
        if (XamlRoot is null)
        {
            return;
        }

        var reason = await WorkstationDialogHelper.PromptReasonDialogAsync(
            XamlRoot,
            title: "Reveal Credential for Physical Sign-In",
            description: $"Enter the mandatory operational reason for revealing {ViewModel.Hostname}'s break-glass credential. This action writes an immutable audit event.",
            primaryButtonText: "Reveal Credential");
        if (reason is null)
        {
            return;
        }

        var revealResult = await ViewModel.RevealEscrowCredentialAsync(reason, EscrowRevealPurposes.PhysicalSignIn);
        if (!revealResult.IsSuccess || revealResult.Value is null)
        {
            ViewModel.SetRemoteAccessFeedback(
                InfoBarSeverity.Error,
                "Break-Glass Reveal Failed",
                revealResult.ErrorMessage ?? "Unable to reveal escrowed workstation credential.");
            return;
        }

        ViewModel.SetRemoteAccessFeedback(
            InfoBarSeverity.Success,
            "Break-Glass Reveal Audited",
            $"Checked out credential for {revealResult.Value.AccountUsername} (Correlation ID: {revealResult.Value.AuditCorrelationId}).");

        await ShowMaskedRevealDialogAsync(revealResult.Value);
    }

    private async void RotateEscrowButton_Click(object sender, RoutedEventArgs e)
    {
        if (XamlRoot is null)
        {
            return;
        }

        var usernameBox = new TextBox
        {
            Header = "Workstation Login Username",
            PlaceholderText = "e.g. .\\examiner or DOMAIN\\examiner",
            Text = ViewModel.EscrowedAccountUsername
        };
        AutomationProperties.SetName(usernameBox, "Escrow Account Username");

        var passwordBox = new PasswordBox
        {
            Header = "New Workstation Password",
            PlaceholderText = "Enter workstation login password"
        };
        AutomationProperties.SetName(passwordBox, "Escrow New Password");

        var confirmPasswordBox = new PasswordBox
        {
            Header = "Confirm Workstation Password",
            PlaceholderText = "Re-enter workstation password"
        };
        AutomationProperties.SetName(confirmPasswordBox, "Escrow Confirm Password");

        var notesBox = new TextBox
        {
            Header = "Rotation Note (optional)",
            PlaceholderText = "Reason for manual update / rotation"
        };
        AutomationProperties.SetName(notesBox, "Escrow Rotation Notes");

        var errorText = WorkstationDialogHelper.CreateErrorTextBlock();

        var panel = new StackPanel { Spacing = 10, MinWidth = 380 };
        panel.Children.Add(new TextBlock
        {
            Text = $"Update the encrypted break-glass credential for {ViewModel.Hostname}. Passwords are stored write-only and never returned after saving.",
            TextWrapping = TextWrapping.Wrap
        });
        panel.Children.Add(usernameBox);
        panel.Children.Add(passwordBox);
        panel.Children.Add(confirmPasswordBox);
        panel.Children.Add(notesBox);
        panel.Children.Add(errorText);

        var dialog = new ContentDialog
        {
            Title = "Update / Rotate Break-Glass Escrow",
            Content = panel,
            PrimaryButtonText = "Save Credential",
            CloseButtonText = "Cancel",
            DefaultButton = ContentDialogButton.Primary,
            XamlRoot = XamlRoot
        };

        var saved = false;
        dialog.PrimaryButtonClick += async (s, args) =>
        {
            var deferral = args.GetDeferral();
            s.IsPrimaryButtonEnabled = false;
            try
            {
                errorText.Visibility = Visibility.Collapsed;
                var username = usernameBox.Text?.Trim() ?? string.Empty;
                var password = passwordBox.Password ?? string.Empty;
                var confirm = confirmPasswordBox.Password ?? string.Empty;

                if (string.IsNullOrWhiteSpace(username))
                {
                    errorText.Text = "Workstation login username is required.";
                    errorText.Visibility = Visibility.Visible;
                    args.Cancel = true;
                    return;
                }

                if (string.IsNullOrEmpty(password))
                {
                    errorText.Text = "Workstation password is required.";
                    errorText.Visibility = Visibility.Visible;
                    args.Cancel = true;
                    return;
                }

                if (!string.Equals(password, confirm, StringComparison.Ordinal))
                {
                    errorText.Text = "Passwords do not match.";
                    errorText.Visibility = Visibility.Visible;
                    args.Cancel = true;
                    return;
                }

                var result = await ViewModel.UpsertEscrowCredentialAsync(username, password, notesBox.Text);
                if (!result.IsSuccess)
                {
                    errorText.Text = result.ErrorMessage ?? "Unable to update break-glass escrow.";
                    errorText.Visibility = Visibility.Visible;
                    args.Cancel = true;
                    return;
                }

                saved = true;
            }
            finally
            {
                s.IsPrimaryButtonEnabled = true;
                deferral.Complete();
            }
        };

        await dialog.ShowAsync();
        passwordBox.Password = string.Empty;
        confirmPasswordBox.Password = string.Empty;

        if (saved)
        {
            ViewModel.SetRemoteAccessFeedback(
                InfoBarSeverity.Success,
                "Break-Glass Escrow Updated",
                $"Escrowed credential updated ({ViewModel.EscrowStatusText}).");
        }
    }

    private async Task ShowMaskedRevealDialogAsync(
        RevealEscrowCredentialResponse reveal,
        string? fallbackBannerMessage = null)
    {
        if (XamlRoot is null)
        {
            return;
        }

        var remainingSeconds = reveal.RecommendedClearSeconds > 0
            ? reveal.RecommendedClearSeconds
            : 60;
        var secretValue = reveal.Password;
        var isRevealed = false;
        var isCleared = false;
        var copiedToClipboard = false;

        var panel = new StackPanel { Spacing = 10, MinWidth = 420 };

        if (!string.IsNullOrWhiteSpace(fallbackBannerMessage))
        {
            panel.Children.Add(new InfoBar
            {
                IsOpen = true,
                IsClosable = false,
                Severity = InfoBarSeverity.Warning,
                Title = "Ephemeral Credential Store Unavailable",
                Message = fallbackBannerMessage
            });
        }

        panel.Children.Add(new TextBlock
        {
            Text = $"Workstation: {reveal.Hostname}",
            Style = Application.Current.Resources["BodyStrongTextBlockStyle"] as Style
        });
        panel.Children.Add(new TextBlock
        {
            Text = $"Account Username: {reveal.AccountUsername}",
            IsTextSelectionEnabled = true
        });
        panel.Children.Add(new TextBlock
        {
            Text = $"Purpose: {reveal.Purpose} · Checked out {reveal.CheckedOutAtUtc.ToLocalTime():g}",
            Foreground = Application.Current.Resources["HiveTextSecondaryBrush"] as Brush
        });
        panel.Children.Add(new TextBlock
        {
            Text = $"Audit Correlation ID: {reveal.AuditCorrelationId}",
            Foreground = Application.Current.Resources["HiveTextSecondaryBrush"] as Brush,
            IsTextSelectionEnabled = true
        });

        var passwordDisplayBox = new TextBox
        {
            Header = "Escrowed Password",
            Text = MaskedPasswordPlaceholder,
            IsReadOnly = true,
            FontFamily = new FontFamily("Consolas")
        };
        AutomationProperties.SetName(passwordDisplayBox, "Revealed Escrowed Password");
        panel.Children.Add(passwordDisplayBox);

        var toggleButton = new Button { Content = "Show Password" };
        AutomationProperties.SetName(toggleButton, "Show or Hide Password");

        var copyButton = new Button { Content = "Copy Password" };
        AutomationProperties.SetName(copyButton, "Copy Escrowed Password");

        var actionFeedbackText = new TextBlock
        {
            VerticalAlignment = VerticalAlignment.Center,
            Foreground = Application.Current.Resources["HiveTextSecondaryBrush"] as Brush
        };

        var actionsRow = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8 };
        actionsRow.Children.Add(toggleButton);
        actionsRow.Children.Add(copyButton);
        actionsRow.Children.Add(actionFeedbackText);
        panel.Children.Add(actionsRow);

        var countdownText = new TextBlock
        {
            Text = $"Auto-clearing in {remainingSeconds}s",
            Foreground = Application.Current.Resources["HiveTextSecondaryBrush"] as Brush
        };
        AutomationProperties.SetName(countdownText, "Auto-clear Countdown");
        panel.Children.Add(countdownText);

        var timer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(1) };

        void ClearSecretFromDialog(string statusMessage)
        {
            timer.Stop();
            isCleared = true;
            isRevealed = false;
            secretValue = string.Empty;
            passwordDisplayBox.Text = string.Empty;
            passwordDisplayBox.PlaceholderText = "Cleared from memory";
            toggleButton.IsEnabled = false;
            copyButton.IsEnabled = false;
            countdownText.Text = statusMessage;
            actionFeedbackText.Text = string.Empty;
            if (copiedToClipboard)
            {
                copiedToClipboard = false;
                try
                {
                    Clipboard.Clear();
                }
                catch
                {
                    // Ignore clipboard clear errors across locked sessions.
                }
            }
        }

        toggleButton.Click += (_, _) =>
        {
            if (isCleared)
            {
                return;
            }

            isRevealed = !isRevealed;
            passwordDisplayBox.Text = isRevealed ? secretValue : MaskedPasswordPlaceholder;
            toggleButton.Content = isRevealed ? "Hide Password" : "Show Password";
        };

        copyButton.Click += (_, _) =>
        {
            if (isCleared || string.IsNullOrEmpty(secretValue))
            {
                return;
            }

            var dataPackage = new DataPackage
            {
                RequestedOperation = DataPackageOperation.Copy
            };
            dataPackage.SetText(secretValue);
            Clipboard.SetContentWithOptions(dataPackage, new ClipboardContentOptions
            {
                IsAllowedInHistory = false,
                IsRoamable = false
            });
            copiedToClipboard = true;
            actionFeedbackText.Text = "Copied to clipboard (excluded from history; clears on 60s expiry/close).";
        };

        timer.Tick += (_, _) =>
        {
            remainingSeconds--;
            if (remainingSeconds <= 0)
            {
                ClearSecretFromDialog("Credential cleared from memory (60s timer expired).");
                return;
            }

            countdownText.Text = $"Auto-clearing in {remainingSeconds}s";
        };

        var dialog = new ContentDialog
        {
            Title = "Audited Break-Glass Credential Reveal",
            Content = panel,
            CloseButtonText = "Close & Clear",
            DefaultButton = ContentDialogButton.Close,
            XamlRoot = XamlRoot
        };

        dialog.Closed += (_, _) => ClearSecretFromDialog("Credential cleared.");

        timer.Start();
        await dialog.ShowAsync();
    }
}
