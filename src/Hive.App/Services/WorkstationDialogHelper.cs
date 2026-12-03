using Hive.Contracts;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;

namespace Hive.App.Services;

/// <summary>
/// Shared ContentDialog helpers for operational reason prompts, LAN RDP confirmation,
/// and consistent validation error rendering across workstation views.
/// </summary>
internal static class WorkstationDialogHelper
{
    public static async Task<string?> PromptReasonDialogAsync(
        XamlRoot? xamlRoot,
        string title,
        string description,
        string primaryButtonText,
        string reasonPlaceholder = "e.g. Case DFU-2026-041 urgent extraction check",
        string automationName = "Operational Reason Input")
    {
        if (xamlRoot is null)
        {
            return null;
        }

        var reasonBox = new TextBox
        {
            Header = "Operational Reason (required)",
            PlaceholderText = reasonPlaceholder,
            AcceptsReturn = false
        };
        AutomationProperties.SetName(reasonBox, automationName);

        var errorText = CreateErrorTextBlock();

        var panel = new StackPanel { Spacing = 10, MinWidth = 380 };
        panel.Children.Add(new TextBlock
        {
            Text = description,
            TextWrapping = TextWrapping.Wrap
        });
        panel.Children.Add(reasonBox);
        panel.Children.Add(errorText);

        var dialog = new ContentDialog
        {
            Title = title,
            Content = panel,
            PrimaryButtonText = primaryButtonText,
            CloseButtonText = "Cancel",
            DefaultButton = ContentDialogButton.Primary,
            XamlRoot = xamlRoot
        };

        string? capturedReason = null;
        dialog.PrimaryButtonClick += (_, args) =>
        {
            var trimmed = reasonBox.Text?.Trim() ?? string.Empty;
            if (string.IsNullOrWhiteSpace(trimmed))
            {
                errorText.Text = "A non-empty operational reason is required for audit attribution.";
                errorText.Visibility = Visibility.Visible;
                args.Cancel = true;
                return;
            }

            capturedReason = trimmed;
        };

        var result = await dialog.ShowAsync();
        return result == ContentDialogResult.Primary ? capturedReason : null;
    }

    public static async Task<bool> ConfirmRdpLaunchDialogAsync(
        XamlRoot? xamlRoot,
        RdpAuthorizationResponse auth,
        bool isAssisted)
    {
        if (xamlRoot is null)
        {
            return false;
        }

        var panel = new StackPanel { Spacing = 10, MinWidth = 400 };
        panel.Children.Add(new TextBlock
        {
            Text = isAssisted
                ? $"Target: {auth.ApprovedHostname}:{auth.RdpPort} (Assisted RDP as escrowed user)"
                : $"Target: {auth.ApprovedHostname}:{auth.RdpPort}",
            Style = Application.Current.Resources["BodyStrongTextBlockStyle"] as Style,
            TextWrapping = TextWrapping.Wrap
        });

        panel.Children.Add(new TextBlock
        {
            Text = "Route: Approved Direct LAN · Protection status: Clear (verified by server policy).",
            TextWrapping = TextWrapping.Wrap
        });

        if (auth.ActiveSessions.Count > 0)
        {
            panel.Children.Add(new InfoBar
            {
                IsOpen = true,
                IsClosable = false,
                Severity = InfoBarSeverity.Warning,
                Title = $"Active Interactive Session Detected ({auth.ActiveSessions.Count})",
                Message = isAssisted
                    ? "Signing in as the active workstation user attaches directly to their desktop and locks the physical screen."
                    : "Connecting via RDP may disconnect or lock the currently active interactive user session."
            });
        }

        foreach (var warning in auth.Warnings)
        {
            panel.Children.Add(new TextBlock
            {
                Text = $"• {warning}",
                TextWrapping = TextWrapping.Wrap
            });
        }

        var dialog = new ContentDialog
        {
            Title = isAssisted ? "Confirm Assisted RDP Launch" : "Confirm LAN RDP Launch",
            Content = panel,
            PrimaryButtonText = "Launch mstsc.exe",
            CloseButtonText = "Cancel",
            DefaultButton = ContentDialogButton.Primary,
            XamlRoot = xamlRoot
        };

        var result = await dialog.ShowAsync();
        return result == ContentDialogResult.Primary;
    }

    public static TextBlock CreateErrorTextBlock()
    {
        var errorText = new TextBlock
        {
            TextWrapping = TextWrapping.Wrap,
            Visibility = Visibility.Collapsed
        };

        if (Application.Current.Resources.TryGetValue("SystemFillColorCriticalBrush", out var brushObj) &&
            brushObj is Brush brush)
        {
            errorText.Foreground = brush;
        }

        return errorText;
    }

    public sealed record UserPickerOption(string DisplayLabel, string? ValueIdentifier);

    public static ComboBox CreateUserPickerComboBox(
        IReadOnlyList<UserAccountDto> users,
        string? currentIdentifier,
        bool includeUnassignedOption = true,
        string header = "Assigned User")
    {
        var options = new List<UserPickerOption>();
        if (includeUnassignedOption)
        {
            options.Add(new UserPickerOption("Unassigned", null));
        }

        foreach (var u in users.Where(u => u.IsActive).OrderBy(u => u.DisplayName, StringComparer.OrdinalIgnoreCase))
        {
            // Windows accounts are assigned by SID (as automatic assignment does); local accounts by Hive id.
            var windowsSid = u.Username.StartsWith("ad:", StringComparison.OrdinalIgnoreCase) ? u.Username[3..] : null;
            options.Add(new UserPickerOption(
                $"{u.DisplayName} ({u.AccountName ?? u.Username})",
                windowsSid ?? u.UserId.ToString("D")));
        }

        var selectedIndex = 0;
        if (!string.IsNullOrWhiteSpace(currentIdentifier))
        {
            var matched = options.FindIndex(o =>
                o.ValueIdentifier is not null &&
                (string.Equals(o.ValueIdentifier, currentIdentifier, StringComparison.OrdinalIgnoreCase) ||
                 string.Equals($"hive-user:{o.ValueIdentifier}", currentIdentifier, StringComparison.OrdinalIgnoreCase)));

            if (matched < 0)
            {
                // Preserve existing external/AD SID assignment cleanly without losing it.
                options.Add(new UserPickerOption($"Current: {currentIdentifier}", currentIdentifier));
                selectedIndex = options.Count - 1;
            }
            else
            {
                selectedIndex = matched;
            }
        }

        var combo = new ComboBox
        {
            Header = header,
            HorizontalAlignment = HorizontalAlignment.Stretch,
            ItemsSource = options,
            DisplayMemberPath = nameof(UserPickerOption.DisplayLabel),
            SelectedIndex = options.Count > 0 ? selectedIndex : -1
        };
        AutomationProperties.SetName(combo, header);
        return combo;
    }

    public static async Task<bool> ConfirmActionDialogAsync(
        XamlRoot? xamlRoot,
        string title,
        string message,
        string confirmLabel = "Confirm")
    {
        if (xamlRoot is null)
        {
            return false;
        }

        var dialog = new ContentDialog
        {
            Title = title,
            Content = new TextBlock { Text = message, TextWrapping = TextWrapping.Wrap, MaxWidth = 420 },
            PrimaryButtonText = confirmLabel,
            CloseButtonText = "Cancel",
            DefaultButton = ContentDialogButton.Primary,
            XamlRoot = xamlRoot
        };
        return await dialog.ShowAsync() == ContentDialogResult.Primary;
    }
}
