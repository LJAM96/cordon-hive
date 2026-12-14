using System.Collections.ObjectModel;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Cordon.UI.Controls;
using Hive.App.Services;
using Hive.Contracts;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;

namespace Hive.App.ViewModels;

/// <summary>One approved tool and where it stands on this PC.</summary>
public sealed class SoftwareCatalogueItemViewModel
{
    public SoftwareCatalogueItemViewModel(SoftwareCatalogueItemDto dto, bool hasDevice)
    {
        Dto = dto;
        ProductId = dto.ProductId;
        Name = dto.Name;
        Publisher = dto.Publisher;
        Description = string.IsNullOrWhiteSpace(dto.Description) ? null : dto.Description.Trim();
        ApprovedVersion = dto.ApprovedVersion;
        InstalledVersionText = dto.InstalledVersion ?? (dto.State == "Unknown" ? "Not reported yet" : "Not installed");
        ReleasedText = dto.ReleasedAtUtc is { } released ? released.ToLocalTime().ToString("d MMM yyyy") : "Unknown";
        ReleaseNotes = string.IsNullOrWhiteSpace(dto.ReleaseNotes) ? "No release notes for this version." : dto.ReleaseNotes;
        IsBusy = dto.ActiveAction is not null;
        PolicyText = dto.UpdatePolicy == "ForceUpdate"
            ? "Updates install automatically once the tool is closed."
            : "You choose when to update.";

        var installed = dto.State is "UpToDate" or "UpdateAvailable" or "Newer" or "PendingRestart";
        var canAct = hasDevice && !IsBusy;
        ShowInstall = canAct && dto.State == "NotInstalled" && dto.Installable;
        ShowUpdate = canAct && dto.State == "UpdateAvailable" && dto.Installable;
        ShowReinstall = canAct && installed && dto.Installable;
        ShowUninstall = canAct && installed;

        (StatusText, StatusTone, StatusGlyph) = IsBusy
            ? (ActiveText(dto), UiTone.Accent, "")
            : dto.State switch
            {
                "UpToDate" => ("Up to date", UiTone.Healthy, ""),
                "UpdateAvailable" => ($"Update to {dto.ApprovedVersion}", UiTone.Warning, ""),
                "Newer" => ("Newer than approved", UiTone.Warning, ""),
                "PendingRestart" => ("Restart to finish", UiTone.Warning, ""),
                "NotInstalled" => ("Not installed", UiTone.Neutral, ""),
                _ => ("Waiting for this PC", UiTone.Neutral, "")
            };

        DetailStatus = IsBusy
            ? dto.ActiveMessage ?? ActiveText(dto)
            : dto.State switch
            {
                "UpToDate" => $"{dto.Name} {dto.InstalledVersion} is the approved version.",
                "UpdateAvailable" => $"{dto.InstalledVersion} is installed; {dto.ApprovedVersion} is approved.",
                "Newer" => $"{dto.InstalledVersion} is newer than the approved {dto.ApprovedVersion}.",
                "PendingRestart" => "Installed; Windows finishes it when this PC restarts.",
                "NotInstalled" => dto.Installable
                    ? $"Not installed. {dto.ApprovedVersion} can be installed from here."
                    : "Not installed. No installer has been added to Hive for this version yet.",
                _ => "This PC hasn't reported its installed software to Hive yet."
            };
        LastResultText = dto.LastActionResult is null
            ? null
            : $"{dto.LastActionResult} ({dto.LastActionAtUtc?.ToLocalTime():g})";
    }

    private static string ActiveText(SoftwareCatalogueItemDto dto)
    {
        var doing = dto.ActiveAction switch
        {
            "Uninstall" => "Uninstalling",
            "Reinstall" => "Reinstalling",
            "Rollback" => "Rolling back",
            "Update" => "Updating",
            _ => "Installing"
        };
        return dto.ActiveStatus switch
        {
            "Pending" or "Staged" => $"{doing}: queued",
            "Downloading" => $"{doing}: downloading",
            "Deferred" => $"{doing}: waiting for {dto.Name} to close",
            "Verifying" or "Unknown" => $"{doing}: checking",
            "PendingReboot" => $"{doing}: restart to finish",
            _ => $"{doing}…"
        };
    }

    public SoftwareCatalogueItemDto Dto { get; }
    public Guid ProductId { get; }
    public string Name { get; }
    public string Publisher { get; }
    public string? Description { get; }
    public string ApprovedVersion { get; }
    public string InstalledVersionText { get; }
    public string ReleasedText { get; }
    public string ReleaseNotes { get; }
    public string PolicyText { get; }
    public bool IsBusy { get; }
    public bool ShowInstall { get; }
    public bool ShowUpdate { get; }
    public bool ShowReinstall { get; }
    public bool ShowUninstall { get; }
    public string StatusText { get; }
    public UiTone StatusTone { get; }
    public string StatusGlyph { get; }
    public string DetailStatus { get; }
    public string? LastResultText { get; }
    public Visibility BusyVisibility => IsBusy ? Visibility.Visible : Visibility.Collapsed;
    public Visibility DescriptionVisibility => Description is null ? Visibility.Collapsed : Visibility.Visible;
    public Visibility LastResultVisibility => LastResultText is null ? Visibility.Collapsed : Visibility.Visible;
    public Visibility InstallVisibility => ShowInstall ? Visibility.Visible : Visibility.Collapsed;
    public Visibility UpdateVisibility => ShowUpdate ? Visibility.Visible : Visibility.Collapsed;
    public Visibility ReinstallVisibility => ShowReinstall ? Visibility.Visible : Visibility.Collapsed;
    public Visibility UninstallVisibility => ShowUninstall ? Visibility.Visible : Visibility.Collapsed;
}

/// <summary>Where the selected tool stands on one lab PC (administrators).</summary>
public sealed class SoftwareMachineItemViewModel
{
    public SoftwareMachineItemViewModel(SoftwareProductMachineDto dto)
    {
        Hostname = dto.Hostname;
        VersionText = dto.InstalledVersion ?? (dto.State == "Unknown" ? "Not reported" : "Not installed");
        InstalledAtText = dto.InstalledAtUtc is { } at ? at.ToLocalTime().ToString("d MMM yyyy HH:mm") : "—";
        (StatusText, StatusTone, StatusGlyph) = dto.ActiveAction is { } action
            ? ($"{action}: {dto.ActiveStatus}", UiTone.Accent, "")
            : dto.State switch
            {
                "UpToDate" => ("Compliant", UiTone.Healthy, ""),
                "UpdateAvailable" => ("Out of date", UiTone.Warning, ""),
                "Newer" => ("Newer than approved", UiTone.Warning, ""),
                "PendingRestart" => ("Restart pending", UiTone.Warning, ""),
                "NotInstalled" => ("Not installed", UiTone.Neutral, ""),
                _ => ("Unknown", UiTone.Neutral, "")
            };
    }

    public string Hostname { get; }
    public string VersionText { get; }
    public string InstalledAtText { get; }
    public string StatusText { get; }
    public UiTone StatusTone { get; }
    public string StatusGlyph { get; }
}

/// <summary>
/// Software Centre: the approved tools, each with this PC's installed version and Install / Update / Reinstall /
/// Uninstall. Administrators also get each tool's Manage menu and where it stands on every PC.
/// </summary>
public sealed partial class SoftwareCentreViewModel : ObservableObject, IAuthStateResettable
{
    private readonly HiveApiClient _apiClient;
    private readonly MainViewModel _mainViewModel;
    private bool _polling;

    public SoftwareCentreViewModel(HiveApiClient apiClient, MainViewModel mainViewModel)
    {
        _apiClient = apiClient;
        _mainViewModel = mainViewModel;
    }

    public ObservableCollection<SoftwareCatalogueItemViewModel> Items { get; } = [];
    public ObservableCollection<SoftwareMachineItemViewModel> Machines { get; } = [];

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsNotBusy))]
    [NotifyPropertyChangedFor(nameof(LoadingVisibility))]
    public partial bool IsBusy { get; set; }

    public bool IsNotBusy => !IsBusy;

    private bool _hasLoaded;
    public Visibility LoadingVisibility => IsBusy && !_hasLoaded ? Visibility.Visible : Visibility.Collapsed;

    public bool ReduceMotion => AppThemeService.IsReducedMotionEffective(App.Settings);

    /// <summary>This PC in Hive, or null when it isn't enrolled (or not one the user may manage).</summary>
    [ObservableProperty]
    public partial Guid? DeviceId { get; set; }

    [ObservableProperty]
    public partial string Subtitle { get; set; } = "Approved tools for this PC.";

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(AdminVisibility))]
    [NotifyPropertyChangedFor(nameof(SuggestVisibility))]
    public partial bool CanManage { get; set; }

    /// <summary>Users who don't manage the catalogue can still put forward a new version for an administrator to approve.</summary>
    public Visibility SuggestVisibility => CanManage ? Visibility.Collapsed : Visibility.Visible;

    public Visibility AdminVisibility => CanManage ? Visibility.Visible : Visibility.Collapsed;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(EmptyVisibility))]
    public partial bool HasItems { get; set; }

    public Visibility EmptyVisibility => HasItems || !_hasLoaded ? Visibility.Collapsed : Visibility.Visible;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(DetailVisibility))]
    [NotifyPropertyChangedFor(nameof(NoSelectionVisibility))]
    public partial SoftwareCatalogueItemViewModel? SelectedItem { get; set; }

    public Visibility DetailVisibility => SelectedItem is null ? Visibility.Collapsed : Visibility.Visible;
    public Visibility NoSelectionVisibility => SelectedItem is null ? Visibility.Visible : Visibility.Collapsed;

    [ObservableProperty]
    public partial string MachinesStatus { get; set; } = string.Empty;

    [ObservableProperty]
    public partial bool IsFeedbackOpen { get; set; }

    [ObservableProperty]
    public partial InfoBarSeverity FeedbackSeverity { get; set; } = InfoBarSeverity.Informational;

    [ObservableProperty]
    public partial string FeedbackTitle { get; set; } = string.Empty;

    [ObservableProperty]
    public partial string FeedbackMessage { get; set; } = string.Empty;

    partial void OnSelectedItemChanged(SoftwareCatalogueItemViewModel? value)
    {
        if (CanManage && value is not null)
        {
            _ = LoadMachinesAsync(value.ProductId);
        }
        else
        {
            Machines.Clear();
            MachinesStatus = string.Empty;
        }
    }

    [RelayCommand]
    public async Task RefreshAsync()
    {
        if (IsBusy)
        {
            return;
        }

        IsBusy = true;
        try
        {
            DeviceId ??= await FindThisPcAsync();
            await LoadCatalogueAsync();
        }
        finally
        {
            _hasLoaded = true;
            IsBusy = false;
            OnPropertyChanged(nameof(EmptyVisibility));
        }
    }

    private async Task<Guid?> FindThisPcAsync()
    {
        var result = _mainViewModel.HasSupervisorScope
            ? await _apiClient.GetWorkstationsAsync()
            : await _apiClient.GetMyWorkstationsAsync();
        return result.Value?.FirstOrDefault(d => HiveApiClient.IsLocalHostname(d.Hostname))?.DeviceId;
    }

    private async Task LoadCatalogueAsync()
    {
        var result = await _apiClient.GetSoftwareCatalogueAsync(DeviceId);
        if (!result.IsSuccess || result.Value is null)
        {
            ShowFeedback(InfoBarSeverity.Warning, "Software Centre unavailable", result.ErrorMessage ?? "The tool list could not be loaded.");
            return;
        }

        var catalogue = result.Value;
        CanManage = catalogue.CanManage;
        Subtitle = catalogue.Hostname is { } host
            ? $"Approved tools, and what's installed on this PC ({host})."
            : $"Approved tools. This PC ({Environment.MachineName}) isn't one of your Hive workstations, so nothing can be installed from here.";

        var selectedId = SelectedItem?.ProductId;
        var hasDevice = catalogue.DeviceId is not null;
        Items.Clear();
        foreach (var dto in catalogue.Items)
        {
            Items.Add(new SoftwareCatalogueItemViewModel(dto, hasDevice));
        }

        HasItems = Items.Count > 0;
        SelectedItem = Items.FirstOrDefault(i => i.ProductId == selectedId);
        if (Items.Any(i => i.IsBusy) && !_polling)
        {
            _ = PollWhileBusyAsync();
        }
    }

    public async Task LoadMachinesAsync(Guid productId)
    {
        MachinesStatus = "Loading…";
        var result = await _apiClient.GetSoftwareProductMachinesAsync(productId);
        if (SelectedItem?.ProductId != productId)
        {
            return;
        }

        Machines.Clear();
        if (!result.IsSuccess || result.Value is null)
        {
            MachinesStatus = result.ErrorMessage ?? "Couldn't load the PCs.";
            return;
        }

        foreach (var machine in result.Value)
        {
            Machines.Add(new SoftwareMachineItemViewModel(machine));
        }

        var compliant = result.Value.Count(m => m.State == "UpToDate");
        MachinesStatus = result.Value.Count == 0
            ? "No lab PCs are enrolled."
            : $"{compliant} of {result.Value.Count} PCs on the approved version.";
    }

    /// <summary>Install, Update, Reinstall or Uninstall the tool on this PC.</summary>
    public async Task StartActionAsync(SoftwareCatalogueItemViewModel item, string action)
    {
        if (DeviceId is not Guid deviceId)
        {
            return;
        }

        var result = await _apiClient.StartSoftwareCatalogueActionAsync(
            new SoftwareCatalogueActionRequest(deviceId, item.ProductId, action));
        if (!result.IsSuccess || result.Value is null)
        {
            ShowFeedback(InfoBarSeverity.Error, $"{action} didn't start", result.ErrorMessage ?? "The server refused the request.");
            return;
        }

        ShowFeedback(InfoBarSeverity.Success, $"{action} started", result.Value.Message);
        await LoadCatalogueAsync();
    }

    /// <summary>Starts updating a tool on this PC (the Update button on a tool-update notification).</summary>
    public async Task<(bool Ok, string Message)> UpdateOnThisPcAsync(Guid productId)
    {
        DeviceId ??= await FindThisPcAsync();
        if (DeviceId is not Guid deviceId)
        {
            return (false, "This PC isn't assigned to you in Hive, so tools can't be updated from here.");
        }

        var result = await _apiClient.StartSoftwareCatalogueActionAsync(
            new SoftwareCatalogueActionRequest(deviceId, productId, "Update"));
        return result.IsSuccess && result.Value is not null
            ? (true, result.Value.Message)
            : (false, result.ErrorMessage ?? "The server refused the request.");
    }

    private async Task PollWhileBusyAsync()
    {
        _polling = true;
        try
        {
            for (var i = 0; i < 720 && Items.Any(x => x.IsBusy); i++)
            {
                await Task.Delay(TimeSpan.FromSeconds(10));
                if (!_mainViewModel.IsSignedIn)
                {
                    break;
                }

                var busyBefore = Items.Where(x => x.IsBusy).Select(x => x.ProductId).ToHashSet();
                await LoadCatalogueAsync();
                foreach (var done in Items.Where(x => busyBefore.Contains(x.ProductId) && !x.IsBusy))
                {
                    var failed = done.Dto.LastActionResult?.Contains("failed", StringComparison.OrdinalIgnoreCase) == true;
                    ShowFeedback(
                        failed ? InfoBarSeverity.Error : InfoBarSeverity.Success,
                        failed ? $"{done.Name}: didn't complete" : $"{done.Name}: done",
                        done.Dto.LastActionResult ?? done.DetailStatus);
                }

                if (SelectedItem is { } selected && CanManage)
                {
                    await LoadMachinesAsync(selected.ProductId);
                }
            }
        }
        finally
        {
            _polling = false;
        }
    }

    public void ShowFeedback(InfoBarSeverity severity, string title, string message)
    {
        FeedbackSeverity = severity;
        FeedbackTitle = title;
        FeedbackMessage = message;
        IsFeedbackOpen = true;
    }

    public void ClearSensitiveState()
    {
        Items.Clear();
        Machines.Clear();
        SelectedItem = null;
        DeviceId = null;
        CanManage = false;
        HasItems = false;
        _hasLoaded = false;
        IsFeedbackOpen = false;
        Subtitle = "Sign in to see the approved tools.";
    }
}
