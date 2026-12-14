using System.Collections.ObjectModel;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Cordon.UI.Controls;
using Hive.App.Services;
using Hive.Contracts;
using Hive.Domain.Identity;
using Microsoft.UI.Xaml;

namespace Hive.App.ViewModels;

public sealed class UserListItemViewModel
{
    public UserListItemViewModel(
        UserAccountDto dto,
        IReadOnlyList<string> assignedHostnames,
        IReadOnlyList<string> activeSessionHosts,
        bool showRawIdentifiers)
    {
        Dto = dto;
        UserId = dto.UserId;
        DisplayName = dto.DisplayName;
        // Windows accounts show their sign-in name (e.g. 48348) rather than the internal "ad:S-1-5-21-…" key.
        Username = dto.AccountName ?? dto.Username;
        RolesSummary = dto.Roles.Count > 0 ? string.Join(", ", dto.Roles) : "None";
        SiteScopeSummary = dto.AllSitesAccess
            ? "All sites"
            : dto.AllowedSiteIds.Count > 0
                ? string.Join(", ", dto.AllowedSiteIds)
                : "No sites";
        StatusLabel = dto.IsActive
            ? (dto.MustChangePassword ? "Active · Pw Reset Required" : "Active")
            : "Disabled";
        StatusTone = !dto.IsActive
            ? UiTone.Critical
            : dto.MustChangePassword
                ? UiTone.Warning
                : UiTone.Healthy;
        AssignedWorkstationsSummary = assignedHostnames.Count > 0
            ? $"Assigned: {string.Join(", ", assignedHostnames)}"
            : "Assigned: None";
        ActiveSessionsSummary = activeSessionHosts.Count > 0
            ? $"Active logins: {string.Join(", ", activeSessionHosts)}"
            : "Active logins: None observed";
        IdentifierSummary = showRawIdentifiers
            ? $"ID: hive-user:{dto.UserId:D} ({dto.UserId:D})"
            : "SID hidden by default (toggle Show Identifiers when permitted)";
    }

    public UserAccountDto Dto { get; }
    public Guid UserId { get; }
    public string DisplayName { get; }
    public string Username { get; }
    public string RolesSummary { get; }
    public string SiteScopeSummary { get; }
    public string StatusLabel { get; }
    public UiTone StatusTone { get; }
    public string AssignedWorkstationsSummary { get; }
    public string ActiveSessionsSummary { get; }
    public string IdentifierSummary { get; }
}

public sealed partial class UsersViewModel : ObservableObject, IAuthStateResettable
{
    private readonly HiveApiClient _apiClient;
    private readonly MainViewModel _mainViewModel;
    private readonly AppSettings _settings;

    private List<UserAccountDto> _allUsers = [];
    private List<DeviceSummaryDto> _allDevices = [];

    [ObservableProperty]
    public partial bool IsLoading { get; set; }

    [ObservableProperty]
    public partial string SearchText { get; set; } = string.Empty;

    [ObservableProperty]
    public partial bool ShowRawIdentifiers { get; set; }

    [ObservableProperty]
    public partial string StatusMessage { get; set; } = string.Empty;

    [ObservableProperty]
    public partial bool CanManageUsers { get; set; }

    [ObservableProperty]
    public partial bool CanViewIdentifiers { get; set; }

    [ObservableProperty]
    public partial UserListItemViewModel? SelectedUser { get; set; }

    public bool ReduceMotion => AppThemeService.IsReducedMotionEffective(_settings);
    // Skeleton only until the first load completes; later refreshes keep the current content on screen
    // instead of inserting the skeleton above it (which shifted the layout and read as flashing).
    private bool _hasCompletedInitialLoad;
    private bool IsInitialLoad => IsLoading && !_hasCompletedInitialLoad;
    public Visibility LoadingVisibility => IsInitialLoad ? Visibility.Visible : Visibility.Collapsed;

    partial void OnIsLoadingChanged(bool value)
    {
        if (!value)
        {
            _hasCompletedInitialLoad = true;
        }
    }
    public Visibility ManageUsersVisibility => CanManageUsers ? Visibility.Visible : Visibility.Collapsed;
    public Visibility IdentifierToggleVisibility => CanViewIdentifiers ? Visibility.Visible : Visibility.Collapsed;
    public Visibility EmptyVisibility => !IsInitialLoad && FilteredUsers.Count == 0 ? Visibility.Visible : Visibility.Collapsed;

    public ObservableCollection<UserListItemViewModel> FilteredUsers { get; } = [];

    public UsersViewModel(HiveApiClient apiClient, MainViewModel mainViewModel, AppSettings settings)
    {
        _apiClient = apiClient;
        _mainViewModel = mainViewModel;
        _settings = settings;
    }

    public void ClearSensitiveState()
    {
        _allUsers = [];
        _allDevices = [];
        ClearDirectory();
        FilteredUsers.Clear();
        SelectedUser = null;
        CanManageUsers = false;
        CanViewIdentifiers = false;
        ShowRawIdentifiers = false;
        StatusMessage = string.Empty;
        OnPropertyChanged(nameof(ManageUsersVisibility));
        OnPropertyChanged(nameof(IdentifierToggleVisibility));
        OnPropertyChanged(nameof(EmptyVisibility));
    }

    partial void OnSearchTextChanged(string value) => ApplyFilter();
    partial void OnShowRawIdentifiersChanged(bool value) => ApplyFilter();

    [RelayCommand]
    public async Task LoadAsync()
    {
        if (!_mainViewModel.IsSignedIn)
        {
            ClearSensitiveState();
            return;
        }

        UpdateCapabilities();
        IsLoading = true;
        OnPropertyChanged(nameof(LoadingVisibility));
        OnPropertyChanged(nameof(EmptyVisibility));

        try
        {
            var usersTask = _apiClient.GetUsersAsync();
            var devicesTask = _apiClient.GetWorkstationsAsync();
            await Task.WhenAll(usersTask, devicesTask);

            if (!usersTask.Result.IsSuccess || usersTask.Result.Value is null)
            {
                _allUsers = [];
                StatusMessage = usersTask.Result.ErrorMessage ?? "Unable to load users.";
            }
            else
            {
                _allUsers = usersTask.Result.Value.ToList();
                _mainViewModel.UpdateSearchIndexUsers(_allUsers);
                StatusMessage = $"{_allUsers.Count} authorized Hive identity record(s)";
            }

            var siteFilter = _mainViewModel.ActiveSiteFilter;
            _allDevices = devicesTask.Result.IsSuccess && devicesTask.Result.Value is not null
                ? devicesTask.Result.Value
                    .Where(d => string.IsNullOrWhiteSpace(siteFilter) || string.Equals(d.SiteId, siteFilter, StringComparison.OrdinalIgnoreCase))
                    .ToList()
                : [];

            ApplyFilter();
        }
        finally
        {
            IsLoading = false;
            OnPropertyChanged(nameof(LoadingVisibility));
            OnPropertyChanged(nameof(EmptyVisibility));
        }
    }

    public async Task<string?> CreateUserAsync(CreateUserRequest request)
    {
        var result = await _apiClient.CreateUserAsync(request);
        if (!result.IsSuccess)
        {
            return result.ErrorMessage ?? "Unable to create user.";
        }

        await LoadAsync();
        return null;
    }

    public async Task<string?> UpdateUserAsync(Guid userId, UpdateUserRequest request)
    {
        var result = await _apiClient.UpdateUserAsync(userId, request);
        if (!result.IsSuccess)
        {
            return result.ErrorMessage ?? "Unable to update user.";
        }

        await LoadAsync();
        return null;
    }

    private void ApplyFilter()
    {
        var selectedId = SelectedUser?.UserId;
        var query = SearchText.Trim();
        var showIds = CanViewIdentifiers && ShowRawIdentifiers;

        FilteredUsers.Clear();
        foreach (var user in _allUsers.OrderBy(u => u.DisplayName, StringComparer.OrdinalIgnoreCase))
        {
            var idString = user.UserId.ToString("D");
            var subject = $"hive-user:{idString}";

            var assigned = _allDevices
                .Where(d => !string.IsNullOrWhiteSpace(d.AssignedUserSid) &&
                            (string.Equals(d.AssignedUserSid, idString, StringComparison.OrdinalIgnoreCase) ||
                             string.Equals(d.AssignedUserSid, subject, StringComparison.OrdinalIgnoreCase) ||
                             string.Equals(d.AssignedUserSid, user.Username, StringComparison.OrdinalIgnoreCase) ||
                             string.Equals(d.AssignedUserDisplayName, user.DisplayName, StringComparison.OrdinalIgnoreCase)))
                .Select(d => string.IsNullOrWhiteSpace(d.AssetNumber) ? d.DisplayName : $"{d.AssetNumber} ({d.DisplayName})")
                .ToList();

            var activeSessions = Array.Empty<string>();

            var item = new UserListItemViewModel(user, assigned, activeSessions, showIds);
            if (!string.IsNullOrWhiteSpace(query) &&
                !item.DisplayName.Contains(query, StringComparison.OrdinalIgnoreCase) &&
                !item.Username.Contains(query, StringComparison.OrdinalIgnoreCase) &&
                !item.RolesSummary.Contains(query, StringComparison.OrdinalIgnoreCase) &&
                !item.AssignedWorkstationsSummary.Contains(query, StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            FilteredUsers.Add(item);
        }

        if (selectedId.HasValue)
        {
            SelectedUser = FilteredUsers.FirstOrDefault(u => u.UserId == selectedId.Value);
        }

        OnPropertyChanged(nameof(EmptyVisibility));
    }

    private void UpdateCapabilities()
    {
        var roles = _mainViewModel.CurrentUser?.Roles ?? Array.Empty<string>();
        var isAdmin = roles.Any(r => string.Equals(r, nameof(HiveRole.Administrator), StringComparison.OrdinalIgnoreCase));
        var isAuditor = roles.Any(r => string.Equals(r, nameof(HiveRole.Auditor), StringComparison.OrdinalIgnoreCase));
        var isSupervisor = roles.Any(r => string.Equals(r, nameof(HiveRole.Supervisor), StringComparison.OrdinalIgnoreCase));
        CanManageUsers = isAdmin;
        CanViewIdentifiers = isAdmin || isAuditor || isSupervisor;
        OnPropertyChanged(nameof(ManageUsersVisibility));
        OnPropertyChanged(nameof(IdentifierToggleVisibility));
    }
}
