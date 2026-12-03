using System.Runtime.InteropServices;
using System.Security.Principal;
using Hive.Contracts;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;

namespace Hive.App.Services;

/// <summary>
/// First-run prompt asking the signed-in Windows user to hand over their break-glass credentials for this PC.
/// The username is taken from the Windows session running the app; the user only types their password,
/// which is checked against Windows before it is sent to the server's escrow vault.
/// </summary>
public static class BreakGlassOnboarding
{
    private const int LogonNetwork = 3;
    private const int LogonProviderDefault = 0;
    private const int ErrorLogonFailure = 1326;
    private const int ErrorAccountLockedOut = 1909;
    private const int ErrorPasswordExpired = 1330;
    private const int ErrorPasswordMustChange = 1907;
    private const int ErrorAccountDisabled = 1331;

    private static bool _askedThisSession;

    /// <summary>The Windows account running the app, as DOMAIN\user.</summary>
    public static string CurrentAccountName
    {
        get
        {
            using var identity = WindowsIdentity.GetCurrent();
            return identity.Name;
        }
    }

    /// <summary>
    /// Shows the prompt once per app session when this PC is assigned to the signed-in user and no break-glass
    /// credential for that user has been escrowed yet. Does nothing otherwise (e.g. a visitor on someone
    /// else's PC, or a PC not yet assigned; it will be offered on a later launch once assigned).
    /// </summary>
    public static async Task PromptIfNeededAsync(HiveApiClient apiClient, XamlRoot xamlRoot)
    {
        if (_askedThisSession)
        {
            return;
        }

        var mine = await apiClient.GetMyWorkstationsAsync();
        var thisPc = mine.Value?.FirstOrDefault(d => HiveApiClient.IsLocalHostname(d.Hostname));
        if (thisPc is null)
        {
            return;
        }

        var status = await apiClient.GetEscrowCredentialStatusAsync(thisPc.DeviceId);
        if (!status.IsSuccess || status.Value is null)
        {
            return;
        }

        var account = CurrentAccountName;
        if (status.Value.HasEscrowedCredential &&
            string.Equals(status.Value.AccountUsername, account, StringComparison.OrdinalIgnoreCase))
        {
            return;
        }

        _askedThisSession = true;
        await ShowDialogAsync(apiClient, xamlRoot, thisPc, account, replacing: status.Value.HasEscrowedCredential);
    }

    private static async Task ShowDialogAsync(
        HiveApiClient apiClient,
        XamlRoot xamlRoot,
        DeviceSummaryDto thisPc,
        string account,
        bool replacing)
    {
        var intro = new TextBlock
        {
            TextWrapping = TextWrapping.Wrap,
            Text = (replacing
                    ? $"The break-glass credentials held for {thisPc.DisplayName} belong to another account. "
                    : $"Cordon Hive keeps a sealed copy of your Windows sign-in for {thisPc.DisplayName}. ") +
                   "If you are away and the PC is needed urgently, a break-glass custodian can use it to sign in. " +
                   "It is encrypted on the server, never shown to administrators, and every use is recorded in the audit log."
        };
        var usernameBox = new TextBox
        {
            Header = "Windows account",
            Text = account,
            IsReadOnly = true
        };
        var passwordBox = new PasswordBox { Header = "Your Windows password", PlaceholderText = "The password you sign in to this PC with" };
        var confirmBox = new PasswordBox { Header = "Confirm password" };
        var note = new TextBlock
        {
            TextWrapping = TextWrapping.Wrap,
            Style = (Style)Application.Current.Resources["CaptionTextBlockStyle"],
            Foreground = (Brush)Application.Current.Resources["HiveTextSecondaryBrush"],
            Text = "If you change your Windows password later, update it in Settings under Workstation Break-Glass Credential Escrow."
        };
        var errorText = WorkstationDialogHelper.CreateErrorTextBlock();

        var panel = new StackPanel { Spacing = 12, MaxWidth = 460 };
        panel.Children.Add(intro);
        panel.Children.Add(usernameBox);
        panel.Children.Add(passwordBox);
        panel.Children.Add(confirmBox);
        panel.Children.Add(note);
        panel.Children.Add(errorText);

        var dialog = new ContentDialog
        {
            Title = "Set up break-glass access",
            Content = panel,
            PrimaryButtonText = "Save",
            CloseButtonText = "Remind me later",
            DefaultButton = ContentDialogButton.Primary,
            XamlRoot = xamlRoot
        };

        dialog.PrimaryButtonClick += async (dlg, args) =>
        {
            var deferral = args.GetDeferral();
            dlg.IsPrimaryButtonEnabled = false;
            try
            {
                errorText.Visibility = Visibility.Collapsed;
                var password = passwordBox.Password ?? string.Empty;
                string? error = null;
                if (password.Length == 0)
                {
                    error = "Enter your Windows password.";
                }
                else if (!string.Equals(password, confirmBox.Password, StringComparison.Ordinal))
                {
                    error = "The passwords do not match.";
                }
                else
                {
                    error = await Task.Run(() => VerifyPassword(account, password));
                }

                if (error is null)
                {
                    var saved = await apiClient.UpsertEscrowCredentialAsync(
                        thisPc.DeviceId,
                        new UpsertEscrowCredentialRequest(account, password, "Submitted by the user during onboarding."));
                    if (!saved.IsSuccess)
                    {
                        error = saved.ErrorMessage ?? "The server could not save the credentials. Try again later.";
                    }
                }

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

        try
        {
            await dialog.ShowAsync();
        }
        finally
        {
            passwordBox.Password = string.Empty;
            confirmBox.Password = string.Empty;
        }
    }

    /// <summary>
    /// Checks the password with Windows (a network logon, so nothing is cached and no session is created).
    /// Returns null when it is correct, or when the domain can't be reached to check it.
    /// </summary>
    private static string? VerifyPassword(string account, string password)
    {
        var slash = account.IndexOf('\\');
        var domain = slash > 0 ? account[..slash] : ".";
        var user = slash > 0 ? account[(slash + 1)..] : account;

        if (LogonUserW(user, domain, password, LogonNetwork, LogonProviderDefault, out var token))
        {
            CloseHandle(token);
            return null;
        }

        var code = Marshal.GetLastWin32Error();
        return code switch
        {
            ErrorLogonFailure => "That password is not correct for " + account + ".",
            ErrorAccountLockedOut => "Your account is locked out. Contact IT, then try again.",
            ErrorPasswordExpired or ErrorPasswordMustChange => "Your password has expired. Change it first, then enter the new one.",
            ErrorAccountDisabled => "Your account is disabled.",
            // Domain controller unreachable or similar: the password can't be checked, so accept it as entered.
            _ => null
        };
    }

    [DllImport("advapi32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool LogonUserW(
        string lpszUsername,
        string lpszDomain,
        string lpszPassword,
        int dwLogonType,
        int dwLogonProvider,
        out IntPtr phToken);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool CloseHandle(IntPtr handle);
}
