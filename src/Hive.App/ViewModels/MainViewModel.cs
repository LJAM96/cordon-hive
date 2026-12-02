using System.Collections.ObjectModel;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Cordon.UI.Controls;
using Hive.App.Services;
using Hive.Contracts;
using Hive.Domain.Identity;
using Microsoft.UI.Xaml.Controls;

namespace Hive.App.ViewModels;

public enum ConnectivityBannerState
{
    Loading,
    Connected,
    Offline,
    AuthError,
    PermissionDenied
}

public sealed record NavItemDescriptor(
    string PageKey,
    string Label,
    Symbol Icon,
    bool IsFooter = false,
    bool IsGroupHeader = false);

public sealed record GlobalSearchSuggestion(
    string Kind,
    string Label,
    string Detail,
    string TargetPageKey,
    Guid? DeviceId = null)
{
    public override string ToString() => $"{Label} — {Detail}";
}

public sealed partial class MainViewModel : ObservableObject
{
    public static class PageKeys
    {
        public const string Overview = "Overview";
        public const string Workstations = "Workstations";
        public const string WorkstationDetail = "WorkstationDetail";
        public const string Users = "Users";
        public const string Resources = "Resources";
        public const string Assets = "Assets";
        public const string Laboratory = "Laboratory";
        public const string Software = "Software";
        public const string SoftwareCentre = "SoftwareCentre";
        public const string Quality = "Quality";
        public const string Operations = "Operations";
        public const string Deployments = "Deployments";
        public const string Updates = "Updates";
        public const string Notifications = "Notifications";
        public const string Support = "Support";
        public const string Audit = "Audit";
        public const string Settings = "Settings";
    }

    public const string AllAuthorizedSitesLabel = "All authorized sites";

    private static readonly IReadOnlySet<string> SupervisorOnlyPageKeys = new HashSet<string>(StringComparer.Ordinal)
    {
        PageKeys.Workstations,
        PageKeys.WorkstationDetail,
        PageKeys.Users,
        PageKeys.Audit
    };

    private static readonly IReadOnlySet<string> ExaminerPageKeys = new HashSet<string>(StringComparer.Ordinal)
    {
        PageKeys.Overview,
        PageKeys.Resources,
        PageKeys.Assets,
        PageKeys.Software,
        PageKeys.SoftwareCentre,
        PageKeys.Operations,
        PageKeys.Updates,
        PageKeys.Notifications,
        PageKeys.Support,
        PageKeys.Settings
    };

    private readonly HiveApiClient _apiClient;
    private readonly AppSettings _settings;
    private readonly HiveSignalRService _signalR;
    private readonly LocalAgentIpcClient? _localAgent;
    private readonly List<IAuthStateResettable> _resettables = new();
    private readonly HashSet<string> _allowedPageKeys = new(StringComparer.Ordinal)
    {
        PageKeys.Overview,
        PageKeys.Settings
    };

    private List<DeviceSummaryDto> _searchWorkstations = new();
    private List<UserAccountDto> _searchUsers = new();
    private string? _lastAuthenticatedSid;

    [ObservableProperty]
    public partial MeResponse? CurrentUser { get; set; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(CanSignOut))]
    [NotifyPropertyChangedFor(nameof(SignInButtonLabel))]
    public partial bool IsSignedIn { get; set; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(BannerActionLabel))]
    public partial bool RequiresSignIn { get; set; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(CanSignOut))]
    public partial bool HasStoredSession { get; set; }

    [ObservableProperty]
    public partial bool MustChangePasswordBanner { get; set; }

    [ObservableProperty]
    public partial string SignedInUserSummary { get; set; } = "Not signed in";

    [ObservableProperty]
    public partial string AccountDisplayName { get; set; } = "Sign in";

    [ObservableProperty]
    public partial ConnectivityBannerState BannerState { get; set; } = ConnectivityBannerState.Loading;

    [ObservableProperty]
    public partial string BannerTitle { get; set; } = "Connecting to Cordon Hive";

    [ObservableProperty]
    public partial string BannerMessage { get; set; } = "Verifying identity and site permissions on the LAN server...";

    [ObservableProperty]
    public partial bool IsBannerOpen { get; set; } = true;

    [ObservableProperty]
    public partial string SelectedPageKey { get; set; } = PageKeys.Overview;

    [ObservableProperty]
    public partial string LastCheckedLocalText { get; set; } = "Not yet checked";

    [ObservableProperty]
    public partial string UserSummaryText { get; set; } = "Not authenticated";

    [ObservableProperty]
    public partial string RolesSummaryText { get; set; } = "None";

    [ObservableProperty]
    public partial string ScopeSummaryText { get; set; } = "Unavailable";

    [ObservableProperty]
    public partial bool HasSupervisorScope { get; set; }

    [ObservableProperty]
    public partial string SelectedSiteScope { get; set; } = AllAuthorizedSitesLabel;

    [ObservableProperty]
    public partial int UnresolvedNotificationCount { get; set; }

    [ObservableProperty]
    public partial string ConnectionPillLabel { get; set; } = "Connecting";

    [ObservableProperty]
    public partial string ConnectionPillDetail { get; set; } = string.Empty;

    [ObservableProperty]
    public partial string ConnectionPillGlyph { get; set; } = "\uE895";

    [ObservableProperty]
    public partial UiTone ConnectionPillTone { get; set; } = UiTone.Neutral;

    public bool CanSignOut => IsSignedIn || HasStoredSession;

    public string BannerActionLabel => RequiresSignIn ? "Sign In" : "Retry";

    public string SignInButtonLabel => IsSignedIn ? "Switch Account" : "Sign In";

    public ObservableCollection<NavItemDescriptor> NavigationItems { get; } = [];

    public ObservableCollection<string> AvailableSites { get; } = [AllAuthorizedSitesLabel];

    public string ServerBaseUrl => _settings.BaseUrl;

    public string? ActiveSiteFilter =>
        string.IsNullOrWhiteSpace(SelectedSiteScope) ||
        string.Equals(SelectedSiteScope, AllAuthorizedSitesLabel, StringComparison.Ordinal)
            ? null
            : SelectedSiteScope;

    public event EventHandler<string?>? SiteScopeChanged;
    public event EventHandler<IReadOnlyList<string>>? RealtimeStateHintsReceived;

    public MainViewModel(
        HiveApiClient apiClient,
        AppSettings settings,
        HiveSignalRService signalR,
        LocalAgentIpcClient? localAgent = null)
    {
        _apiClient = apiClient;
        _settings = settings;
        _signalR = signalR;
        _localAgent = localAgent;
        _signalR.ConnectionStatusChanged += (_, _) => UpdateConnectionIndicator();
        _signalR.StateHintsCoalesced += (_, hints) => RealtimeStateHintsReceived?.Invoke(this, hints);

        HasStoredSession = _apiClient.HasStoredSession;
        RebuildNavigationItems(roles: new HashSet<HiveRole>());
    }

    public void RegisterResettable(IAuthStateResettable resettable)
    {
        if (!_resettables.Contains(resettable))
        {
            _resettables.Add(resettable);
        }
    }

    public void ClearAllSensitiveViewState()
    {
        _searchWorkstations.Clear();
        _searchUsers.Clear();
        UnresolvedNotificationCount = 0;
        foreach (var item in _resettables)
        {
            item.ClearSensitiveState();
        }
    }

    public void UpdateSearchIndexWorkstations(IEnumerable<DeviceSummaryDto> devices)
    {
        _searchWorkstations = devices.ToList();
        MergeSitesFromDevices(_searchWorkstations);
    }

    public void UpdateSearchIndexUsers(IEnumerable<UserAccountDto> users)
    {
        _searchUsers = HasSupervisorScope ? users.ToList() : new List<UserAccountDto>();
    }

    partial void OnSelectedSiteScopeChanged(string value)
    {
        SiteScopeChanged?.Invoke(this, ActiveSiteFilter);
    }

    public IReadOnlyList<GlobalSearchSuggestion> BuildGlobalSearchSuggestions(string? query)
    {
        var term = query?.Trim() ?? string.Empty;
        var results = new List<GlobalSearchSuggestion>();

        foreach (var nav in NavigationItems.Where(n => !n.IsGroupHeader && _allowedPageKeys.Contains(n.PageKey)))
        {
            if (string.IsNullOrEmpty(term) ||
                nav.Label.Contains(term, StringComparison.OrdinalIgnoreCase) ||
                nav.PageKey.Contains(term, StringComparison.OrdinalIgnoreCase))
            {
                results.Add(new GlobalSearchSuggestion("Page", nav.Label, "Navigate to section", nav.PageKey));
            }
        }

        if (_allowedPageKeys.Contains(PageKeys.WorkstationDetail))
        {
            foreach (var dev in _searchWorkstations)
            {
                if (!string.IsNullOrEmpty(term) &&
                    !dev.Hostname.Contains(term, StringComparison.OrdinalIgnoreCase) &&
                    !(dev.AssetNumber?.Contains(term, StringComparison.OrdinalIgnoreCase) ?? false) &&
                    !(dev.AssignedUserDisplayName?.Contains(term, StringComparison.OrdinalIgnoreCase) ?? false) &&
                    !dev.SiteId.Contains(term, StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }

                var label = string.IsNullOrWhiteSpace(dev.AssetNumber)
                    ? dev.Hostname
                    : $"{dev.AssetNumber} ({dev.Hostname})";
                results.Add(new GlobalSearchSuggestion(
                    "Workstation",
                    label,
                    $"{dev.SiteId} · {dev.ConnectivityState}",
                    PageKeys.WorkstationDetail,
                    dev.DeviceId));

                if (results.Count >= 14)
                {
                    break;
                }
            }
        }

        if (HasSupervisorScope && _allowedPageKeys.Contains(PageKeys.Users) && results.Count < 16)
        {
            foreach (var user in _searchUsers)
            {
                if (!string.IsNullOrEmpty(term) &&
                    !user.DisplayName.Contains(term, StringComparison.OrdinalIgnoreCase) &&
                    !user.Username.Contains(term, StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }

                results.Add(new GlobalSearchSuggestion(
                    "User",
                    user.DisplayName,
                    $"{user.Username} · {string.Join(", ", user.Roles)}",
                    PageKeys.Users));

                if (results.Count >= 18)
                {
                    break;
                }
            }
        }

        return results;
    }

    [RelayCommand]
    public async Task InitializeAsync()
    {
        BannerState = ConnectivityBannerState.Loading;
        BannerTitle = "Connecting to Cordon Hive";
        BannerMessage = _apiClient.HasStoredSession
            ? $"Restoring session with {_settings.BaseUrl}..."
            : $"Contacting {_settings.BaseUrl}...";
        IsBannerOpen = true;
        UpdateConnectionIndicator();

        var agentSignInFailure = await TryAgentVouchedSignInAsync();

        var result = await _apiClient.GetMeAsync();
        LastCheckedLocalText = DateTimeOffset.Now.ToString("g");
        HasStoredSession = _apiClient.HasStoredSession;

        if (result.IsSuccess && result.Value is not null)
        {
            ApplyAuthenticatedUser(result.Value);
            await _signalR.EnsureConnectedAsync();
            UpdateConnectionIndicator();
            return;
        }

        await _signalR.DisconnectAsync();
        ClearAllSensitiveViewState();

        // Fail closed when server is unreachable or identity is rejected.
        ResetUnauthenticatedState("Unauthenticated", "None (fail-closed)", "Restricted");

        switch (result.ErrorKind)
        {
            case ApiErrorKind.Unauthorized:
                RequiresSignIn = true;
                MustChangePasswordBanner = false;
                BannerState = ConnectivityBannerState.AuthError;
                BannerTitle = "Sign-In Required";
                BannerMessage = agentSignInFailure is not null
                    ? $"Automatic Windows sign-in was unavailable: {agentSignInFailure} Sign in with a Cordon Hive account instead."
                    : result.ErrorMessage ?? "Authentication required (401). Sign in with your Cordon Hive account.";
                break;
            case ApiErrorKind.Forbidden:
                RequiresSignIn = false;
                MustChangePasswordBanner = false;
                BannerState = ConnectivityBannerState.PermissionDenied;
                BannerTitle = "Access Denied";
                BannerMessage = result.ErrorMessage ?? "Your account has no active Cordon Hive role assignments (403).";
                break;
            default:
                RequiresSignIn = false;
                BannerState = ConnectivityBannerState.Offline;
                BannerTitle = "Hive Server Offline";
                BannerMessage = $"{result.ErrorMessage} Supervisor routes remain locked until identity is verified.";
                break;
        }

        IsBannerOpen = true;
        UpdateConnectionIndicator();
    }

    /// <summary>
    /// Zero-touch sign-in through the local agent: the agent vouches for this process's Windows user to the
    /// server using its device certificate. Runs on every launch so AD group changes apply at next sign-in.
    /// Returns null on success (or when no agent is installed), otherwise a short reason for the banner.
    /// </summary>
    private async Task<string?> TryAgentVouchedSignInAsync()
    {
        if (_localAgent is null)
        {
            return null;
        }

        var vouch = await _localAgent.RequestUserSessionAsync();
        if (!vouch.IsAvailable || vouch.Value is null)
        {
            // No agent on this PC (e.g. an admin workstation) is normal: fall back silently.
            return vouch.StatusMessage.Contains("not running", StringComparison.OrdinalIgnoreCase)
                ? null
                : vouch.StatusMessage;
        }

        _settings.TryApplyAgentProvidedBaseUrl(vouch.Value.ApiBaseUrl);
        _apiClient.AdoptVouchedSession(vouch.Value.Session);
        return null;
    }

    public async Task<string?> SignInAsync(string username, string password)
    {
        if (string.IsNullOrWhiteSpace(username) || string.IsNullOrEmpty(password))
        {
            return "Username and password are required.";
        }

        var loginResult = await _apiClient.LoginAsync(username.Trim(), password);
        HasStoredSession = _apiClient.HasStoredSession;

        if (!loginResult.IsSuccess || loginResult.Value is null)
        {
            return loginResult.ErrorMessage ?? "Sign-in failed. Verify your username and password.";
        }

        MustChangePasswordBanner = loginResult.Value.MustChangePassword;

        await InitializeAsync();
        if (!IsSignedIn)
        {
            return BannerMessage;
        }

        return null;
    }

    public async Task<string?> ChangePasswordAsync(string currentPassword, string newPassword)
    {
        if (string.IsNullOrEmpty(currentPassword))
        {
            return "Current password is required.";
        }

        var (isValid, policyError) = PasswordPolicy.Validate(newPassword);
        if (!isValid)
        {
            return policyError ?? "New password does not meet policy requirements.";
        }

        var result = await _apiClient.ChangePasswordAsync(currentPassword, newPassword);
        if (!result.IsSuccess)
        {
            return result.ErrorMessage ?? "Unable to update password.";
        }

        MustChangePasswordBanner = false;
        ReportBanner(
            ConnectivityBannerState.Connected,
            "Password Updated",
            "Your account password has been changed.");
        return null;
    }

    [RelayCommand]
    public async Task SignOutAsync()
    {
        await _signalR.DisconnectAsync();
        await _apiClient.LogoutAsync();
        HasStoredSession = _apiClient.HasStoredSession;
        MustChangePasswordBanner = false;
        RequiresSignIn = true;
        _lastAuthenticatedSid = null;
        ClearAllSensitiveViewState();

        ResetUnauthenticatedState("Signed out", "None", "Restricted");

        BannerState = ConnectivityBannerState.AuthError;
        BannerTitle = "Signed Out";
        BannerMessage = "You have signed out. Click Sign In to authenticate.";
        IsBannerOpen = true;
        UpdateConnectionIndicator();
    }

    public bool CanNavigateTo(string pageKey)
    {
        if (string.IsNullOrWhiteSpace(pageKey))
        {
            return false;
        }

        if (SupervisorOnlyPageKeys.Contains(pageKey) && !HasSupervisorScope)
        {
            return false;
        }

        return _allowedPageKeys.Contains(pageKey);
    }

    public void ReportPermissionDenied(string attemptedPageKey)
    {
        BannerState = ConnectivityBannerState.PermissionDenied;
        BannerTitle = "Route Restricted";
        BannerMessage = $"Access to '{attemptedPageKey}' requires the corresponding Cordon Hive capability role.";
        IsBannerOpen = true;
        UpdateConnectionIndicator();
    }

    public void ReportBanner(ConnectivityBannerState state, string title, string message)
    {
        BannerState = state;
        BannerTitle = title;
        BannerMessage = message;
        IsBannerOpen = true;
        UpdateConnectionIndicator();
    }

    private void ResetUnauthenticatedState(string userSummary, string rolesSummary, string scopeSummary)
    {
        CurrentUser = null;
        IsSignedIn = false;
        HasSupervisorScope = false;
        UserSummaryText = userSummary;
        SignedInUserSummary = "Not signed in";
        AccountDisplayName = "Sign in";
        RolesSummaryText = rolesSummary;
        ScopeSummaryText = scopeSummary;
        AvailableSites.Clear();
        AvailableSites.Add(AllAuthorizedSitesLabel);
        SelectedSiteScope = AllAuthorizedSitesLabel;
        RebuildNavigationItems(roles: new HashSet<HiveRole>());
    }

    private void ApplyAuthenticatedUser(MeResponse me)
    {
        if (_lastAuthenticatedSid is not null &&
            !string.Equals(_lastAuthenticatedSid, me.UserSid, StringComparison.Ordinal))
        {
            ClearAllSensitiveViewState();
        }

        _lastAuthenticatedSid = me.UserSid;
        CurrentUser = me;
        IsSignedIn = true;
        RequiresSignIn = false;

        var parsedRoles = ParseRoles(me.Roles);
        HasSupervisorScope = parsedRoles.Any(r =>
            r is HiveRole.Supervisor or HiveRole.Administrator or HiveRole.Auditor);

        UserSummaryText = $"{me.DisplayName} ({me.UserSid})";
        AccountDisplayName = me.DisplayName;
        RolesSummaryText = parsedRoles.Count > 0
            ? string.Join(", ", parsedRoles.Select(r => r.ToString()))
            : "None";
        SignedInUserSummary = $"{me.DisplayName} ({me.UserSid}) — {RolesSummaryText}";
        ScopeSummaryText = me.AllSitesAccess
            ? "All sites"
            : me.AllowedSiteIds.Count > 0
                ? string.Join(", ", me.AllowedSiteIds)
                : "No site assignments";

        AvailableSites.Clear();
        AvailableSites.Add(AllAuthorizedSitesLabel);
        foreach (var site in me.AllowedSiteIds.OrderBy(s => s, StringComparer.OrdinalIgnoreCase))
        {
            if (!string.IsNullOrWhiteSpace(site) && !AvailableSites.Contains(site))
            {
                AvailableSites.Add(site);
            }
        }

        if (!AvailableSites.Contains(SelectedSiteScope))
        {
            SelectedSiteScope = AllAuthorizedSitesLabel;
        }

        RebuildNavigationItems(parsedRoles);

        if (parsedRoles.Count == 0)
        {
            BannerState = ConnectivityBannerState.PermissionDenied;
            BannerTitle = "No Hive Roles Assigned";
            BannerMessage = "Authenticated, but no Hive role is assigned. Supervisor views remain locked.";
            IsBannerOpen = true;
            return;
        }

        BannerState = ConnectivityBannerState.Connected;
        BannerTitle = "Connected (LAN)";
        BannerMessage = $"Signed in as {me.DisplayName} ({RolesSummaryText}).";
        IsBannerOpen = false;
    }

    private void MergeSitesFromDevices(IEnumerable<DeviceSummaryDto> devices)
    {
        foreach (var site in devices.Select(d => d.SiteId).Where(s => !string.IsNullOrWhiteSpace(s)).Distinct(StringComparer.OrdinalIgnoreCase).OrderBy(s => s, StringComparer.OrdinalIgnoreCase))
        {
            if (!AvailableSites.Contains(site))
            {
                AvailableSites.Add(site);
            }
        }
    }

    private void UpdateConnectionIndicator()
    {
        switch (BannerState)
        {
            case ConnectivityBannerState.Connected:
                ConnectionPillTone = UiTone.Healthy;
                ConnectionPillGlyph = "\uE701";
                ConnectionPillLabel = _signalR.IsRealtimeConnected ? "LAN · Live" : "LAN · Connected";
                ConnectionPillDetail = LastCheckedLocalText;
                break;
            case ConnectivityBannerState.Loading:
                ConnectionPillTone = UiTone.Neutral;
                ConnectionPillGlyph = "\uE895";
                ConnectionPillLabel = "Connecting";
                ConnectionPillDetail = string.Empty;
                break;
            case ConnectivityBannerState.Offline:
                ConnectionPillTone = UiTone.Warning;
                ConnectionPillGlyph = "\uF384";
                ConnectionPillLabel = "Server Offline";
                ConnectionPillDetail = LastCheckedLocalText;
                break;
            case ConnectivityBannerState.AuthError:
            case ConnectivityBannerState.PermissionDenied:
                ConnectionPillTone = UiTone.Critical;
                ConnectionPillGlyph = "\uE72E";
                ConnectionPillLabel = BannerState == ConnectivityBannerState.AuthError ? "Sign-In Required" : "Restricted";
                ConnectionPillDetail = string.Empty;
                break;
        }
    }

    private void RebuildNavigationItems(IReadOnlySet<HiveRole> roles)
    {
        NavigationItems.Clear();
        _allowedPageKeys.Clear();

        // Fail closed: unauthenticated or role-less sessions only see Overview & Settings.
        if (roles.Count == 0)
        {
            AddNavItem(PageKeys.Overview, "Overview", Symbol.Home);
            AddNavItem(PageKeys.Settings, "Settings", Symbol.Setting, isFooter: true);
            return;
        }

        var isSupervisorOrHigher = roles.Any(r =>
            r is HiveRole.Supervisor or HiveRole.Administrator or HiveRole.Auditor);
        var canManageDeployments = isSupervisorOrHigher || roles.Contains(HiveRole.SoftwareAdmin);
        var canViewQuality = roles.Any(r =>
            r is HiveRole.SoftwareApprover or HiveRole.SoftwareAdmin or HiveRole.Supervisor or HiveRole.Administrator or HiveRole.Auditor);

        // Group 1: Workspace
        NavigationItems.Add(new NavItemDescriptor(string.Empty, "Workspace", Symbol.Home, IsGroupHeader: true));
        AddNavItem(PageKeys.Overview, "Overview", Symbol.Home);

        if (isSupervisorOrHigher)
        {
            AddNavItem(PageKeys.Workstations, "Workstations", Symbol.AllApps);
            _allowedPageKeys.Add(PageKeys.WorkstationDetail);
        }

        AddNavItem(PageKeys.Resources, "Resources", Symbol.Manage);
        AddNavItem(PageKeys.Operations, "Operations", Symbol.Play);

        if (roles.Any(r => r is HiveRole.Examiner or HiveRole.Supervisor or HiveRole.Administrator or HiveRole.Auditor))
        {
            AddNavItem(PageKeys.Laboratory, "Lab Map", Symbol.Map);
        }

        // Group 2: Management
        NavigationItems.Add(new NavItemDescriptor(string.Empty, "Management", Symbol.Manage, IsGroupHeader: true));
        AddNavItem(PageKeys.Assets, "Assets", Symbol.Tag);

        if (isSupervisorOrHigher)
        {
            AddNavItem(PageKeys.Users, "Users", Symbol.People);
        }

        AddNavItem(PageKeys.Software, "Software", Symbol.Library);
        AddNavItem(PageKeys.SoftwareCentre, "Software Centre", Symbol.Shop);

        if (canManageDeployments)
        {
            AddNavItem(PageKeys.Deployments, "Deployments", Symbol.Upload);
        }

        AddNavItem(PageKeys.Updates, "Updates", Symbol.Sync);
        AddNavItem(PageKeys.Support, "Support", Symbol.Help);
        AddNavItem(PageKeys.Notifications, "Notifications", Symbol.Mail);

        // Group 3: Governance
        NavigationItems.Add(new NavItemDescriptor(string.Empty, "Governance", Symbol.Accept, IsGroupHeader: true));
        if (canViewQuality)
        {
            AddNavItem(PageKeys.Quality, "Quality", Symbol.Accept);
        }

        if (isSupervisorOrHigher)
        {
            AddNavItem(PageKeys.Audit, "Audit", Symbol.Document);
        }

        AddNavItem(PageKeys.Settings, "Settings", Symbol.Setting, isFooter: true);

        // Ensure examiner base pages remain permitted for authenticated users.
        foreach (var key in ExaminerPageKeys)
        {
            _allowedPageKeys.Add(key);
        }
    }

    private void AddNavItem(string key, string label, Symbol icon, bool isFooter = false)
    {
        NavigationItems.Add(new NavItemDescriptor(key, label, icon, isFooter));
        _allowedPageKeys.Add(key);
    }

    private static HashSet<HiveRole> ParseRoles(IReadOnlyList<string> rawRoles)
    {
        var set = new HashSet<HiveRole>();
        foreach (var raw in rawRoles)
        {
            if (Enum.TryParse<HiveRole>(raw, ignoreCase: true, out var role))
            {
                set.Add(role);
            }
        }
        return set;
    }
}
