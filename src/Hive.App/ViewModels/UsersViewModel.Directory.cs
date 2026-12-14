using System.Collections.ObjectModel;
using CommunityToolkit.Mvvm.ComponentModel;
using Cordon.UI.Controls;
using Hive.App.Services;
using Hive.Contracts;
using Microsoft.UI.Xaml;

namespace Hive.App.ViewModels;

/// <summary>A CCU domain account and the Hive access it has (AD groups by default, or chosen here).</summary>
public sealed class DirectoryAccessItemViewModel
{
    public const string Administrator = "Administrator";
    public const string User = "User";
    public const string NoAccess = "No access";

    public DirectoryAccessItemViewModel(DirectoryAccount account, UserAccessOverviewDto overview)
    {
        Account = account;
        var chosen = overview.Overrides.FirstOrDefault(o => string.Equals(o.UserSid, account.Sid, StringComparison.OrdinalIgnoreCase));
        var adAdmin = overview.AdministratorSourceSids.Any(account.MemberOfSids.Contains) ||
                      overview.AdministratorSourceSids.Contains(account.Sid, StringComparer.OrdinalIgnoreCase);
        var adUser = overview.UserSourceSids.Any(account.MemberOfSids.Contains) ||
                     overview.UserSourceSids.Contains(account.Sid, StringComparer.OrdinalIgnoreCase);
        AdLevel = adAdmin ? Administrator : adUser ? User : NoAccess;
        IsChosenInHive = chosen is not null;
        Level = chosen?.Level switch
        {
            "Administrator" => Administrator,
            "User" => User,
            _ => AdLevel
        };
        IsMe = string.Equals(account.Sid, overview.CallerSid, StringComparison.OrdinalIgnoreCase);
        SourceText = IsChosenInHive
            ? $"Set in Hive (AD groups: {AdLevel.ToLowerInvariant()})"
            : "From AD groups";
        LevelTone = Level switch
        {
            Administrator => UiTone.Accent,
            User => UiTone.Healthy,
            _ => UiTone.Neutral
        };
        LevelGlyph = Level switch
        {
            Administrator => "",
            User => "",
            _ => ""
        };
        Detail = string.Join(" · ", new[]
        {
            account.AccountName,
            account.Description,
            account.LastLogon is { } at ? $"Last domain sign-in {at:d MMM yyyy}" : "Never signed in to the domain",
            IsMe ? "You" : null
        }.Where(s => !string.IsNullOrWhiteSpace(s)));
    }

    public DirectoryAccount Account { get; }
    public string DisplayName => Account.DisplayName;
    public string Detail { get; }
    public string Level { get; }
    public string AdLevel { get; }
    public bool IsChosenInHive { get; }
    public bool IsMe { get; }
    public string SourceText { get; }
    public UiTone LevelTone { get; }
    public string LevelGlyph { get; }
}

public sealed partial class UsersViewModel
{
    private List<DirectoryAccessItemViewModel> _allDirectory = [];

    public static string[] DirectoryFilters { get; } = ["Everyone", "Administrators", "Users", "No access"];

    public ObservableCollection<DirectoryAccessItemViewModel> DirectoryAccounts { get; } = [];

    [ObservableProperty]
    public partial string DirectorySearchText { get; set; } = string.Empty;

    [ObservableProperty]
    public partial int DirectoryFilterIndex { get; set; }

    [ObservableProperty]
    public partial string DirectoryStatus { get; set; } = string.Empty;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(CanMakeAdministrator))]
    [NotifyPropertyChangedFor(nameof(CanMakeUser))]
    [NotifyPropertyChangedFor(nameof(CanUseAdGroups))]
    public partial DirectoryAccessItemViewModel? SelectedDirectoryAccount { get; set; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(CanMakeAdministrator))]
    [NotifyPropertyChangedFor(nameof(CanMakeUser))]
    [NotifyPropertyChangedFor(nameof(CanUseAdGroups))]
    [NotifyPropertyChangedFor(nameof(IsDirectoryIdle))]
    public partial bool IsDirectoryBusy { get; set; }

    public bool IsDirectoryIdle => !IsDirectoryBusy;

    public bool CanMakeAdministrator => CanChange && SelectedDirectoryAccount!.Level != DirectoryAccessItemViewModel.Administrator;

    public bool CanMakeUser => CanChange && SelectedDirectoryAccount!.Level != DirectoryAccessItemViewModel.User;

    public bool CanUseAdGroups => CanChange && SelectedDirectoryAccount!.IsChosenInHive;

    private bool CanChange => !IsDirectoryBusy && CanManageUsers && SelectedDirectoryAccount is { IsMe: false };

    partial void OnDirectorySearchTextChanged(string value) => ApplyDirectoryFilter();

    partial void OnDirectoryFilterIndexChanged(int value) => ApplyDirectoryFilter();

    /// <summary>Lists the CCU domain with each person's Hive access (administrators only).</summary>
    public async Task LoadDirectoryAsync()
    {
        if (!CanManageUsers || IsDirectoryBusy)
        {
            return;
        }

        IsDirectoryBusy = true;
        try
        {
            DirectoryStatus = "Reading the CCU directory…";
            var overview = await _apiClient.GetUserAccessAsync();
            if (!overview.IsSuccess || overview.Value is null)
            {
                DirectoryStatus = overview.ErrorMessage ?? "Couldn't load who has access.";
                return;
            }

            IReadOnlyList<DirectoryAccount> accounts;
            try
            {
                accounts = await CcuDirectory.ListAsync(
                    overview.Value.AdministratorSourceSids.Concat(overview.Value.UserSourceSids).ToArray());
            }
            catch (Exception ex)
            {
                DirectoryStatus = $"Couldn't read the CCU directory from this PC: {ex.Message}";
                return;
            }

            _allDirectory = accounts
                .Select(a => new DirectoryAccessItemViewModel(a, overview.Value))
                .OrderBy(a => a.Level switch { DirectoryAccessItemViewModel.Administrator => 0, DirectoryAccessItemViewModel.User => 1, _ => 2 })
                .ThenBy(a => a.DisplayName, StringComparer.CurrentCultureIgnoreCase)
                .ToList();
            var admins = _allDirectory.Count(a => a.Level == DirectoryAccessItemViewModel.Administrator);
            var users = _allDirectory.Count(a => a.Level == DirectoryAccessItemViewModel.User);
            DirectoryStatus = $"{_allDirectory.Count} CCU accounts · {admins} administrator(s) · {users} user(s)";
            ApplyDirectoryFilter();
        }
        finally
        {
            IsDirectoryBusy = false;
        }
    }

    /// <summary>"Administrator", "User" or "Default" (back to AD groups). Returns an error, or null.</summary>
    public async Task<string?> SetSelectedAccessAsync(string level)
    {
        if (SelectedDirectoryAccount is not { } selected || !CanChange)
        {
            return null;
        }

        IsDirectoryBusy = true;
        try
        {
            var result = await _apiClient.SetUserAccessAsync(
                selected.Account.Sid,
                new SetUserAccessRequest(level, selected.Account.AccountName, selected.Account.DisplayName));
            if (!result.IsSuccess)
            {
                return result.ErrorMessage ?? "Couldn't change their access.";
            }
        }
        finally
        {
            IsDirectoryBusy = false;
        }

        var sid = selected.Account.Sid;
        await LoadDirectoryAsync();
        await LoadAsync();
        SelectedDirectoryAccount = DirectoryAccounts.FirstOrDefault(a => a.Account.Sid == sid);
        return null;
    }

    private void ApplyDirectoryFilter()
    {
        var selectedSid = SelectedDirectoryAccount?.Account.Sid;
        var query = DirectorySearchText.Trim();
        var level = DirectoryFilterIndex switch
        {
            1 => DirectoryAccessItemViewModel.Administrator,
            2 => DirectoryAccessItemViewModel.User,
            3 => DirectoryAccessItemViewModel.NoAccess,
            _ => null
        };
        DirectoryAccounts.Clear();
        foreach (var item in _allDirectory.Where(a =>
                     (level is null || a.Level == level) &&
                     (query.Length == 0 ||
                      a.DisplayName.Contains(query, StringComparison.CurrentCultureIgnoreCase) ||
                      a.Account.AccountName.Contains(query, StringComparison.OrdinalIgnoreCase))))
        {
            DirectoryAccounts.Add(item);
        }

        SelectedDirectoryAccount = DirectoryAccounts.FirstOrDefault(a => a.Account.Sid == selectedSid);
        OnPropertyChanged(nameof(DirectoryEmptyVisibility));
    }

    public Visibility DirectoryEmptyVisibility =>
        _allDirectory.Count > 0 && DirectoryAccounts.Count == 0 ? Visibility.Visible : Visibility.Collapsed;

    private void ClearDirectory()
    {
        _allDirectory = [];
        DirectoryAccounts.Clear();
        SelectedDirectoryAccount = null;
        DirectoryStatus = string.Empty;
    }
}
