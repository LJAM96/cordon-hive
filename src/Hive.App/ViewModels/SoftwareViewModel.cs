using System.Collections.ObjectModel;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Hive.App.Services;
using Hive.Contracts;
using Hive.Domain.Identity;
using Hive.Domain.Software;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;

namespace Hive.App.ViewModels;

public static class CompliancePresentation
{
    public static ComplianceStatus ParseStatus(string? rawStatus)
    {
        if (!string.IsNullOrWhiteSpace(rawStatus) &&
            Enum.TryParse<ComplianceStatus>(rawStatus.Trim(), ignoreCase: true, out var parsed))
        {
            return parsed;
        }

        return ComplianceStatus.Unknown;
    }

    public static string GetStatusText(ComplianceStatus status) => status switch
    {
        ComplianceStatus.Compliant => "Compliant",
        ComplianceStatus.UpdateRequired => "Update Required",
        ComplianceStatus.AheadUnapproved => "Ahead (Unapproved)",
        ComplianceStatus.NotInstalled => "Not Installed",
        ComplianceStatus.Exempt => "Exempt",
        ComplianceStatus.PendingReboot => "Pending Reboot",
        _ => "Unknown"
    };

    public static string GetStatusGlyph(ComplianceStatus status) => status switch
    {
        ComplianceStatus.Compliant => "\uE73E",        // CheckMark
        ComplianceStatus.UpdateRequired => "\uE7BA",   // Warning
        ComplianceStatus.AheadUnapproved => "\uE783",  // Error
        ComplianceStatus.NotInstalled => "\uE711",     // Cancel
        ComplianceStatus.Exempt => "\uE72E",           // Lock / Exemption
        ComplianceStatus.PendingReboot => "\uE777",    // UpdateRestore
        _ => "\uE9CE"                                  // Unknown
    };

    public static string FormatLocalTimestamp(DateTimeOffset? utc, string fallback = "Never") =>
        utc is { } value ? value.ToLocalTime().ToString("g") : fallback;
}

public sealed class DeviceComplianceItemViewModel
{
    public DeviceComplianceItemViewModel(DeviceComplianceSummaryDto dto)
    {
        Dto = dto;
        DeviceId = dto.DeviceId;
        Hostname = dto.Hostname;
        SiteId = dto.SiteId;
        LastInventoryLocalText = $"Inventory {CompliancePresentation.FormatLocalTimestamp(dto.LastInventoryAtUtc, "Never reported")}";

        var overallStatus = ResolveSummaryStatus(dto);
        SummaryStatusText = CompliancePresentation.GetStatusText(overallStatus);
        SummaryStatusGlyph = CompliancePresentation.GetStatusGlyph(overallStatus);
        SummaryCountsText =
            $"{dto.CompliantCount} compliant · {dto.UpdateRequiredCount} update · {dto.AheadUnapprovedCount} ahead · {dto.NotInstalledCount} missing · {dto.ExemptCount} exempt · {dto.UnknownCount} unknown";
        AccessibilityName = $"{Hostname} ({SiteId}): {SummaryStatusText}. {SummaryCountsText}";
    }

    public DeviceComplianceSummaryDto Dto { get; }
    public Guid DeviceId { get; }
    public string Hostname { get; }
    public string SiteId { get; }
    public string SummaryStatusText { get; }
    public string SummaryStatusGlyph { get; }
    public string SummaryCountsText { get; }
    public string LastInventoryLocalText { get; }
    public string AccessibilityName { get; }

    private static ComplianceStatus ResolveSummaryStatus(DeviceComplianceSummaryDto dto)
    {
        if (dto.UnknownCount > 0) return ComplianceStatus.Unknown;
        if (dto.AheadUnapprovedCount > 0) return ComplianceStatus.AheadUnapproved;
        if (dto.UpdateRequiredCount > 0) return ComplianceStatus.UpdateRequired;
        if (dto.NotInstalledCount > 0) return ComplianceStatus.NotInstalled;
        if (dto.ExemptCount > 0) return ComplianceStatus.Exempt;
        if (dto.CompliantCount > 0) return ComplianceStatus.Compliant;
        return ComplianceStatus.Unknown;
    }
}

public sealed class ProductComplianceItemViewModel
{
    public ProductComplianceItemViewModel(DeviceProductComplianceDto dto)
    {
        ProductId = dto.ProductId;
        ProductName = dto.ProductName;
        Hostname = dto.Hostname;
        SiteId = dto.SiteId;

        var status = CompliancePresentation.ParseStatus(dto.ComplianceStatus);
        Status = status;
        StatusText = CompliancePresentation.GetStatusText(status);
        StatusGlyph = CompliancePresentation.GetStatusGlyph(status);

        ObservedVersionDisplay = string.IsNullOrWhiteSpace(dto.ObservedVersionRaw) ? "Not detected" : dto.ObservedVersionRaw;
        ApprovedVersionDisplay = string.IsNullOrWhiteSpace(dto.ApprovedVersionRaw) ? "None approved" : dto.ApprovedVersionRaw;
        VersionsSummaryText = $"Observed: {ObservedVersionDisplay}  |  Approved: {ApprovedVersionDisplay}";
        ValidationRefDisplay = string.IsNullOrWhiteSpace(dto.ValidationReference)
            ? string.Empty
            : $"Validation Ref: {dto.ValidationReference}";
        ValidationRefVisibility = string.IsNullOrWhiteSpace(dto.ValidationReference)
            ? Visibility.Collapsed
            : Visibility.Visible;
        Reason = string.IsNullOrWhiteSpace(dto.Reason) ? "No evaluation details." : dto.Reason;

        ExemptionExpiryLocalText = dto.ExemptionExpiresAtUtc is { } exp
            ? $"Exemption expires {exp.ToLocalTime():g}"
            : string.Empty;
        ExemptionExpiryVisibility = dto.ExemptionExpiresAtUtc.HasValue ? Visibility.Visible : Visibility.Collapsed;

        LastInventoryLocalText = $"Checked {CompliancePresentation.FormatLocalTimestamp(dto.LastInventoryAtUtc, "Never")}";
        StatusAccessibilityName = $"{ProductName}: {StatusText}, {VersionsSummaryText}";
    }

    public Guid ProductId { get; }
    public string ProductName { get; }
    public string Hostname { get; }
    public string SiteId { get; }
    public ComplianceStatus Status { get; }
    public string StatusText { get; }
    public string StatusGlyph { get; }
    public string ObservedVersionDisplay { get; }
    public string ApprovedVersionDisplay { get; }
    public string VersionsSummaryText { get; }
    public string ValidationRefDisplay { get; }
    public Visibility ValidationRefVisibility { get; }
    public string Reason { get; }
    public string ExemptionExpiryLocalText { get; }
    public Visibility ExemptionExpiryVisibility { get; }
    public string LastInventoryLocalText { get; }
    public string StatusAccessibilityName { get; }
}

public sealed class DiscoveredSoftwareItemViewModel
{
    public DiscoveredSoftwareItemViewModel(InstalledSoftwareItemDto dto)
    {
        DisplayName = string.IsNullOrWhiteSpace(dto.DisplayName) ? "(Unnamed software)" : dto.DisplayName;
        PublisherDisplay = string.IsNullOrWhiteSpace(dto.Publisher) ? "Unknown publisher" : dto.Publisher;
        VersionDisplay = string.IsNullOrWhiteSpace(dto.ObservedVersionRaw) ? "Version unknown" : dto.ObservedVersionRaw;
        ProvenanceText = $"{dto.DetectionSource} · {dto.InstallScope} · Confidence: {dto.ConfidenceState}";
        ObservedLocalText = CompliancePresentation.FormatLocalTimestamp(dto.ObservedAtUtc, "Unknown");
    }

    public string DisplayName { get; }
    public string PublisherDisplay { get; }
    public string VersionDisplay { get; }
    public string ProvenanceText { get; }
    public string ObservedLocalText { get; }
}

public sealed class SoftwareProductItemViewModel
{
    public SoftwareProductItemViewModel(SoftwareProductDto dto)
    {
        Dto = dto;
        ProductId = dto.ProductId;
        Name = dto.Name;
        Publisher = dto.Publisher;
        VersionScheme = dto.VersionScheme;
        MatchPattern = dto.MatchPattern;
        DetectionRevision = dto.DetectionRevision;
        ProtectedProcessesDisplay = dto.ProtectedProcessNames.Count > 0
            ? $"Protected: {string.Join(", ", dto.ProtectedProcessNames)}"
            : "Protected: None";
        Subtitle = $"{Publisher} · Scheme: {VersionScheme} · Pattern: \"{MatchPattern}\" · Rev {DetectionRevision}";
    }

    public SoftwareProductDto Dto { get; }
    public Guid ProductId { get; }
    public string Name { get; }
    public string Publisher { get; }
    public string VersionScheme { get; }
    public string MatchPattern { get; }
    public long DetectionRevision { get; }
    public string ProtectedProcessesDisplay { get; }
    public string Subtitle { get; }
}

public sealed class SoftwareReleaseItemViewModel
{
    public SoftwareReleaseItemViewModel(SoftwareReleaseDto dto, string productName, string? currentUserSid, bool isCurrent = false)
    {
        IsCurrent = isCurrent;
        Dto = dto;
        ReleaseId = dto.ReleaseId;
        ProductId = dto.ProductId;
        ProductName = productName;
        VersionRaw = dto.VersionRaw;
        ApprovalState = dto.ApprovalState;
        IsDraft = string.Equals(dto.ApprovalState, nameof(ReleaseApprovalState.Draft), StringComparison.OrdinalIgnoreCase);
        IsWithdrawn = string.Equals(dto.ApprovalState, nameof(ReleaseApprovalState.Withdrawn), StringComparison.OrdinalIgnoreCase);
        IsSelfAuthored = !string.IsNullOrWhiteSpace(currentUserSid) &&
                         string.Equals(dto.CreatedBySid, currentUserSid, StringComparison.OrdinalIgnoreCase);

        // The approved version PCs are on is "Current"; earlier versions are kept in the tool's archive for rollback.
        StatusText = ApprovalState switch
        {
            nameof(ReleaseApprovalState.Approved) when isCurrent => "Current",
            nameof(ReleaseApprovalState.Approved) => "Archived",
            nameof(ReleaseApprovalState.Withdrawn) => "Withdrawn · archived",
            _ => ApprovalState
        };
        StatusGlyph = ApprovalState switch
        {
            nameof(ReleaseApprovalState.Approved) when !isCurrent => "\uE7B8",
            nameof(ReleaseApprovalState.Approved) => "\uE73E",
            nameof(ReleaseApprovalState.Draft) => "\uE70F",
            nameof(ReleaseApprovalState.Withdrawn) => "\uE711",
            _ => "\uE9CE"
        };

        var authorNote = IsSelfAuthored ? $"{dto.CreatedBySid} (you — 403 if self-approved)" : dto.CreatedBySid;
        var approverNote = string.IsNullOrWhiteSpace(dto.ApprovedBySid)
            ? "Pending approval"
            : $"Approved by {dto.ApprovedBySid} ({CompliancePresentation.FormatLocalTimestamp(dto.ApprovedAtUtc, "Unknown")})";

        MetadataText = $"Validation: {dto.ValidationReference} · Scheme: {dto.VersionScheme} · Created by {authorNote}";
        ApprovalDetailText = $"{approverNote} · Created {CompliancePresentation.FormatLocalTimestamp(dto.CreatedAtUtc, "Unknown")}";
        StatusAccessibilityName = $"{ProductName} {VersionRaw}: {StatusText}";
    }

    public SoftwareReleaseDto Dto { get; }
    public Guid ReleaseId { get; }
    public Guid ProductId { get; }
    public string ProductName { get; }
    public string VersionRaw { get; }
    public string ApprovalState { get; }
    public bool IsDraft { get; }
    public bool IsWithdrawn { get; }
    public bool IsCurrent { get; }
    public bool IsSelfAuthored { get; }
    public string StatusText { get; }
    public string StatusGlyph { get; }
    public string MetadataText { get; }
    public string ApprovalDetailText { get; }
    public string StatusAccessibilityName { get; }
}

public sealed class SoftwareExemptionItemViewModel
{
    public SoftwareExemptionItemViewModel(SoftwareExemptionDto dto, string productName, string scopeLabel)
    {
        Dto = dto;
        ExemptionId = dto.ExemptionId;
        ProductName = productName;
        ScopeLabel = scopeLabel;
        AllowedVersionDisplay = string.IsNullOrWhiteSpace(dto.AllowedVersionRaw)
            ? "Any version"
            : $"Version {dto.AllowedVersionRaw}";
        Reason = dto.Reason;
        IsActive = dto.IsActive;

        if (dto.RevokedAtUtc is not null)
        {
            StatusText = "Revoked";
            StatusGlyph = "\uE711";
        }
        else if (dto.IsActive)
        {
            StatusText = "Active";
            StatusGlyph = "\uE72E";
        }
        else
        {
            StatusText = "Expired";
            StatusGlyph = "\uE823";
        }

        WindowText =
            $"{CompliancePresentation.FormatLocalTimestamp(dto.StartsAtUtc, "—")} → {CompliancePresentation.FormatLocalTimestamp(dto.ExpiresAtUtc, "—")}";
        ApprovedByText = $"Approved by {dto.ApprovedBySid}";
        StatusAccessibilityName = $"{ProductName} ({ScopeLabel}): {StatusText}";
    }

    public SoftwareExemptionDto Dto { get; }
    public Guid ExemptionId { get; }
    public string ProductName { get; }
    public string ScopeLabel { get; }
    public string AllowedVersionDisplay { get; }
    public string Reason { get; }
    public bool IsActive { get; }
    public string StatusText { get; }
    public string StatusGlyph { get; }
    public string WindowText { get; }
    public string ApprovedByText { get; }
    public string StatusAccessibilityName { get; }
}

public sealed partial class SoftwareViewModel : ObservableObject, IAuthStateResettable
{
    private readonly HiveApiClient _apiClient;
    private readonly MainViewModel _mainViewModel;
    private readonly List<DeviceComplianceItemViewModel> _allDevices = [];
    private readonly List<SoftwareReleaseItemViewModel> _allReleases = [];

    /// <summary>Every release of every tool (unfiltered), for Software Centre's Manage menu.</summary>
    public IReadOnlyList<SoftwareReleaseItemViewModel> AllReleases => _allReleases;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsNotBusy))]
    [NotifyPropertyChangedFor(nameof(LoadingVisibility))]
    [NotifyPropertyChangedFor(nameof(CanApproveReleaseButton))]
    [NotifyPropertyChangedFor(nameof(CanWithdrawReleaseButton))]
    [NotifyPropertyChangedFor(nameof(CanRollBackButton))]
    [NotifyPropertyChangedFor(nameof(CanRevokeExemptionButton))]
    public partial bool IsBusy { get; set; }

    [ObservableProperty]
    public partial string SearchText { get; set; } = string.Empty;

    [ObservableProperty]
    public partial string SelectedComplianceFilter { get; set; } = "All";

    [ObservableProperty]
    public partial string RoleScopeSummaryText { get; set; } = "Checking permissions...";

    [ObservableProperty]
    public partial string LastRefreshedLocalText { get; set; } = "Never";

    [ObservableProperty]
    public partial string SelectedDeviceHeaderText { get; set; } = "No workstation selected";

    [ObservableProperty]
    public partial bool IsFeedbackOpen { get; set; }

    [ObservableProperty]
    public partial InfoBarSeverity FeedbackSeverity { get; set; } = InfoBarSeverity.Informational;

    [ObservableProperty]
    public partial string FeedbackTitle { get; set; } = string.Empty;

    [ObservableProperty]
    public partial string FeedbackMessage { get; set; } = string.Empty;

    [ObservableProperty]
    public partial bool CanViewFleetCompliance { get; set; }

    [ObservableProperty]
    public partial bool CanManageCatalogue { get; set; }

    [ObservableProperty]
    public partial bool CanApproveReleases { get; set; }

    [ObservableProperty]
    public partial bool CanManageExemptions { get; set; }

    /// <summary>Anyone in the lab may put forward a new version of a tool; it waits for an administrator to approve it.</summary>
    public bool CanSubmitUpdates { get; private set; }

    /// <summary>Administrators publish updates in one step; everyone else's wait for an approver.</summary>
    public bool CanPublishWithoutApproval { get; private set; }

    [ObservableProperty]
    public partial Visibility FleetSectionVisibility { get; set; } = Visibility.Collapsed;

    [ObservableProperty]
    public partial Visibility ManageCatalogueVisibility { get; set; } = Visibility.Collapsed;

    [ObservableProperty]
    public partial Visibility ApproveReleasesVisibility { get; set; } = Visibility.Collapsed;

    [ObservableProperty]
    public partial Visibility ManageExemptionsVisibility { get; set; } = Visibility.Collapsed;

    [ObservableProperty]
    public partial Visibility EmptyDevicesVisibility { get; set; } = Visibility.Visible;

    [ObservableProperty]
    public partial Visibility EmptyComplianceVisibility { get; set; } = Visibility.Visible;

    [ObservableProperty]
    public partial Visibility EmptyDiscoveredVisibility { get; set; } = Visibility.Visible;

    [ObservableProperty]
    public partial Visibility EmptyReleasesVisibility { get; set; } = Visibility.Visible;

    [ObservableProperty]
    public partial Visibility EmptyExemptionsVisibility { get; set; } = Visibility.Visible;

    [ObservableProperty]
    public partial DeviceComplianceItemViewModel? SelectedDevice { get; set; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(CanApproveReleaseButton))]
    [NotifyPropertyChangedFor(nameof(CanWithdrawReleaseButton))]
    [NotifyPropertyChangedFor(nameof(CanRollBackButton))]
    public partial SoftwareReleaseItemViewModel? SelectedRelease { get; set; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(CanRevokeExemptionButton))]
    public partial SoftwareExemptionItemViewModel? SelectedExemption { get; set; }

    public bool IsNotBusy => !IsBusy;

    // Skeleton only until the first load completes; later refreshes keep the current content on screen
    // instead of inserting the skeleton above it (which shifted the layout and read as flashing).
    private bool _hasCompletedInitialLoad;
    private bool IsInitialLoad => IsBusy && !_hasCompletedInitialLoad;
    public Visibility LoadingVisibility => IsInitialLoad ? Visibility.Visible : Visibility.Collapsed;

    public bool ReduceMotion => AppThemeService.IsReducedMotionEffective(App.Settings);

    public bool CanApproveReleaseButton => CanApproveSelectedRelease();

    public bool CanWithdrawReleaseButton => CanWithdrawSelectedRelease();

    /// <summary>An earlier, released version of a tool is selected and the user may roll the tool back to it.</summary>
    public bool CanRollBackButton =>
        !IsBusy &&
        CanApproveReleases &&
        SelectedRelease is { IsDraft: false, IsCurrent: false } selected &&
        _allReleases.Any(r => r.ProductId == selected.ProductId && r.IsCurrent);

    public bool CanRevokeExemptionButton => CanRevokeSelectedExemption();

    public IReadOnlyList<string> ComplianceFilterOptions { get; } = new[]
    {
        "All",
        "Non-Compliant",
        "Compliant",
        "UpdateRequired",
        "AheadUnapproved",
        "NotInstalled",
        "Exempt",
        "PendingReboot",
        "Unknown"
    };

    public void ClearSensitiveState() => ApplyUnauthenticatedState();

    public ObservableCollection<DeviceComplianceItemViewModel> Devices { get; } = [];
    public ObservableCollection<ProductComplianceItemViewModel> ProductComplianceRows { get; } = [];
    public ObservableCollection<DiscoveredSoftwareItemViewModel> DiscoveredSoftware { get; } = [];
    public ObservableCollection<SoftwareProductItemViewModel> Products { get; } = [];
    public ObservableCollection<SoftwareReleaseItemViewModel> Releases { get; } = [];
    public ObservableCollection<SoftwareExemptionItemViewModel> Exemptions { get; } = [];

    public SoftwareViewModel(HiveApiClient apiClient, MainViewModel mainViewModel)
    {
        _apiClient = apiClient;
        _mainViewModel = mainViewModel;
    }

    partial void OnIsBusyChanged(bool value)
    {
        if (!value)
        {
            _hasCompletedInitialLoad = true;
        }

        ApproveSelectedReleaseCommand.NotifyCanExecuteChanged();
        RevokeSelectedExemptionCommand.NotifyCanExecuteChanged();
    }

    partial void OnSearchTextChanged(string value)
    {
        ApplyFilters();
    }

    partial void OnSelectedComplianceFilterChanged(string value)
    {
        ApplyFilters();
    }

    partial void OnSelectedDeviceChanged(DeviceComplianceItemViewModel? value)
    {
        ApplySelectedDeviceCompliance(value);
    }

    partial void OnSelectedReleaseChanged(SoftwareReleaseItemViewModel? value)
    {
        ApproveSelectedReleaseCommand.NotifyCanExecuteChanged();
    }

    partial void OnSelectedExemptionChanged(SoftwareExemptionItemViewModel? value)
    {
        RevokeSelectedExemptionCommand.NotifyCanExecuteChanged();
    }

    [RelayCommand]
    public Task RefreshAsync() => LoadAsync();

    [RelayCommand]
    public async Task LoadAsync()
    {
        IsBusy = true;
        try
        {
            var me = await ResolveCurrentUserAsync();
            if (me is null)
            {
                ApplyUnauthenticatedState();
                return;
            }

            var actor = ToActorIdentity(me);
            UpdateCapabilities(actor);

            if (CanViewFleetCompliance)
            {
                await LoadFleetComplianceViewAsync(actor);
            }
            else
            {
                await LoadExaminerComplianceViewAsync();
            }

            LastRefreshedLocalText = $"Updated {DateTimeOffset.Now:g}";
        }
        finally
        {
            IsBusy = false;
        }
    }

    public async Task<string?> AddProductAsync(
        string name,
        string publisher,
        string versionScheme,
        string matchPattern,
        string? protectedProcessNamesCsv,
        string updatePolicy = nameof(SoftwareUpdatePolicy.NotifyOnly))
    {
        if (!CanManageCatalogue)
        {
            const string denied = "Only SoftwareAdmin or Administrator roles can add software products.";
            SetFeedback(InfoBarSeverity.Error, "Permission Denied", denied);
            return denied;
        }

        if (string.IsNullOrWhiteSpace(name) ||
            string.IsNullOrWhiteSpace(publisher) ||
            string.IsNullOrWhiteSpace(matchPattern))
        {
            return "Name, Publisher, and Match Pattern are required.";
        }

        var processes = string.IsNullOrWhiteSpace(protectedProcessNamesCsv)
            ? Array.Empty<string>()
            : protectedProcessNamesCsv
                .Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .ToArray();

        var request = new CreateSoftwareProductRequest(
            name.Trim(),
            publisher.Trim(),
            versionScheme,
            matchPattern.Trim(),
            processes);

        var result = await _apiClient.CreateSoftwareProductAsync(request);
        if (!result.IsSuccess || result.Value is null)
        {
            var msg = result.ErrorMessage ?? "Unable to create software product.";
            SetFeedback(InfoBarSeverity.Error, "Add Product Failed", msg);
            return msg;
        }

        var policyNote = string.Empty;
        if (updatePolicy == nameof(SoftwareUpdatePolicy.ForceUpdate))
        {
            var policyResult = await _apiClient.SetSoftwareUpdatePolicyAsync(
                result.Value.ProductId, new SetSoftwareUpdatePolicyRequest(updatePolicy));
            policyNote = policyResult.IsSuccess
                ? " Updates will install automatically."
                : $" The update policy could not be saved ({policyResult.ErrorMessage}); set it again with Update Policy.";
        }

        await LoadAsync();
        SetFeedback(InfoBarSeverity.Success, "Product Added", $"Added '{result.Value.Name}' ({result.Value.VersionScheme}).{policyNote}");
        return null;
    }

    /// <summary>
    /// Uploads the installer and its side files (reporting progress), then publishes the update. Returns an error
    /// message for the dialog, or null when done (the result is shown in the page's feedback bar).
    /// </summary>
    public async Task<string?> PublishUpdateAsync(
        Guid productId,
        InstallerSelection selection,
        string version,
        string family,
        string silentArgs,
        IReadOnlyList<string> programsToClose,
        string updatePolicy,
        IProgress<string> progress,
        IProgress<double> fraction,
        CancellationToken cancellationToken,
        PortableInstallRequest? portable = null,
        string? portableExclusions = null)
    {
        if (!CanSubmitUpdates)
        {
            return "You can't put forward tool updates.";
        }

        using var busy = AppActivity.Busy();
        string? packedArchive = null;
        try
        {
            if (selection.PortableFolder is { } folder)
            {
                // A portable tool travels as one signed .zip of the folder.
                progress.Report("Packing the folder…");
                fraction.Report(0);
                var name = string.Concat(Path.GetFileName(folder.TrimEnd('\\')).Where(c => char.IsAsciiLetterOrDigit(c) || c is ' ' or '-' or '_' or '.'));
                var workDir = Directory.CreateTempSubdirectory("hive-publish-").FullName;
                packedArchive = Path.Combine(workDir, $"{(name.Length > 0 ? name : "tool")} {version.Trim()}.zip");
                var exclusions = InstallerInspector.ParseExclusions(portableExclusions ?? InstallerInspector.DefaultPortableExclusions);
                await Task.Run(
                    () => InstallerInspector.CreatePortableArchive(folder, packedArchive, exclusions, cancellationToken),
                    cancellationToken);
                selection = selection with { MainFile = packedArchive, TotalBytes = new FileInfo(packedArchive).Length };
            }

            return await UploadAndPublishAsync(productId, selection, version, family, silentArgs, programsToClose, updatePolicy, progress, fraction, portable, cancellationToken);
        }
        finally
        {
            if (packedArchive is not null)
            {
                try
                {
                    Directory.Delete(Path.GetDirectoryName(packedArchive)!, recursive: true);
                }
                catch (IOException)
                {
                }
            }
        }
    }

    private async Task<string?> UploadAndPublishAsync(
        Guid productId,
        InstallerSelection selection,
        string version,
        string family,
        string silentArgs,
        IReadOnlyList<string> programsToClose,
        string updatePolicy,
        IProgress<string> progress,
        IProgress<double> fraction,
        PortableInstallRequest? portable,
        CancellationToken cancellationToken)
    {
        var files = new[] { selection.MainFile }.Concat(selection.SideFiles).ToArray();
        var ids = new List<Guid>(files.Length);
        long doneBefore = 0;
        for (var i = 0; i < files.Length; i++)
        {
            var file = files[i];
            var size = new FileInfo(file).Length;
            var label = $"Copying {Path.GetFileName(file)} ({i + 1} of {files.Length})";
            progress.Report(label);
            var before = doneBefore;
            var fileProgress = new Progress<long>(sent =>
            {
                fraction.Report(selection.TotalBytes == 0 ? 0 : (before + sent) / (double)selection.TotalBytes);
            });
            var uploaded = await _apiClient.StreamPackageFileAsync(file, fileProgress, cancellationToken);
            if (!uploaded.IsSuccess || uploaded.Value is null)
            {
                return uploaded.ErrorMessage ?? $"Copying {Path.GetFileName(file)} to the server failed.";
            }

            ids.Add(uploaded.Value.PackageId);
            doneBefore += size;
        }

        progress.Report(CanPublishWithoutApproval ? "Signing and releasing…" : "Submitting for approval…");
        var result = await _apiClient.PublishSoftwareUpdateAsync(
            productId,
            new PublishSoftwareUpdateRequest(
                version.Trim(),
                ids[0],
                ids.Skip(1).ToArray(),
                family,
                string.IsNullOrWhiteSpace(silentArgs) ? null : silentArgs.Trim(),
                programsToClose,
                updatePolicy,
                null,
                portable),
            cancellationToken);
        if (!result.IsSuccess || result.Value is null)
        {
            return result.ErrorMessage ?? "The server didn't accept the update.";
        }

        await LoadAsync();
        SetFeedback(
            result.Value.Released ? InfoBarSeverity.Success : InfoBarSeverity.Informational,
            result.Value.Released ? "Update Published" : "Submitted for Approval",
            result.Value.Message);
        return null;
    }

    /// <summary>The tool's update policy ("NotifyOnly" or "ForceUpdate"); NotifyOnly if it can't be read.</summary>
    public async Task<string> GetUpdatePolicyAsync(Guid productId)
    {
        var result = await _apiClient.GetSoftwareUpdatePoliciesAsync();
        return result.Value?.FirstOrDefault(p => p.ProductId == productId)?.Policy
               ?? nameof(SoftwareUpdatePolicy.NotifyOnly);
    }

    public async Task<string?> SetUpdatePolicyAsync(Guid productId, string policy)
    {
        if (!CanManageCatalogue)
        {
            const string denied = "Only SoftwareAdmin or Administrator roles can change update policies.";
            SetFeedback(InfoBarSeverity.Error, "Permission Denied", denied);
            return denied;
        }

        var result = await _apiClient.SetSoftwareUpdatePolicyAsync(productId, new SetSoftwareUpdatePolicyRequest(policy));
        if (!result.IsSuccess || result.Value is null)
        {
            return result.ErrorMessage ?? "Unable to save the update policy.";
        }

        var name = Products.FirstOrDefault(p => p.ProductId == productId)?.Name ?? "The tool";
        var saved = result.Value;
        var detail = saved.Policy.Policy == nameof(SoftwareUpdatePolicy.ForceUpdate)
            ? $"{name} will update automatically on lab PCs running an older version."
            : $"Users of lab PCs running an older version of {name} will be told to update from Software Centre.";
        if (saved.QueuedDeviceCount > 0)
        {
            detail += $" {saved.QueuedDeviceCount} PC(s) queued for the approved version now.";
        }
        else if (saved.NotifiedDeviceCount > 0)
        {
            detail += $" {saved.NotifiedDeviceCount} PC(s) notified now.";
        }

        SetFeedback(InfoBarSeverity.Success, "Update Policy Saved", detail);
        return null;
    }

    public async Task<string?> DraftReleaseAsync(
        Guid productId,
        string versionRaw,
        string validationReference,
        string? packageSha256,
        string? manifestDigest)
    {
        if (!CanManageCatalogue)
        {
            const string denied = "Only SoftwareAdmin or Administrator roles can draft software releases.";
            SetFeedback(InfoBarSeverity.Error, "Permission Denied", denied);
            return denied;
        }

        if (productId == Guid.Empty ||
            string.IsNullOrWhiteSpace(versionRaw) ||
            string.IsNullOrWhiteSpace(validationReference))
        {
            return "Product, Version, and Validation Reference are required.";
        }

        var request = new CreateSoftwareReleaseRequest(
            productId,
            versionRaw.Trim(),
            validationReference.Trim(),
            string.IsNullOrWhiteSpace(packageSha256) ? null : packageSha256.Trim(),
            string.IsNullOrWhiteSpace(manifestDigest) ? null : manifestDigest.Trim());

        var result = await _apiClient.CreateSoftwareReleaseAsync(request);
        if (!result.IsSuccess || result.Value is null)
        {
            var msg = result.ErrorMessage ?? "Unable to draft software release.";
            SetFeedback(InfoBarSeverity.Error, "Draft Release Failed", msg);
            return msg;
        }

        await LoadAsync();
        SetFeedback(InfoBarSeverity.Success, "Release Drafted", $"Drafted release {result.Value.VersionRaw} (pending independent approval).");
        return null;
    }

    [RelayCommand(CanExecute = nameof(CanApproveSelectedRelease))]
    private Task ApproveSelectedReleaseAsync() =>
        ApproveSelectedReleaseWithReasonAsync("Approved via Cordon Hive UI");

    public async Task ApproveSelectedReleaseWithReasonAsync(string reason)
    {
        if (SelectedRelease is null)
        {
            return;
        }

        if (!CanApproveReleases)
        {
            SetFeedback(InfoBarSeverity.Error, "Permission Denied", "Only SoftwareApprover or Administrator roles can approve releases.");
            return;
        }

        if (string.IsNullOrWhiteSpace(reason))
        {
            SetFeedback(InfoBarSeverity.Warning, "Reason Required", "An approval rationale is required.");
            return;
        }

        IsBusy = true;
        try
        {
            var result = await _apiClient.ApproveSoftwareReleaseAsync(
                SelectedRelease.ReleaseId,
                new ApproveSoftwareReleaseRequest(reason.Trim()));

            if (!result.IsSuccess || result.Value is null)
            {
                var title = result.ErrorKind == ApiErrorKind.Forbidden
                    ? "Approval Denied (403 Forbidden)"
                    : "Release Approval Failed";
                var msg = result.ErrorMessage ?? "Release approval was rejected by the server.";
                SetFeedback(InfoBarSeverity.Error, title, msg);
                return;
            }

            // Approving also signs the installer and applies the tool's update policy, so it reaches lab PCs now.
            var released = result.Value.PackageSha256 is null
                ? null
                : await _apiClient.ReleaseSoftwareUpdateAsync(result.Value.ReleaseId);
            await LoadAsync();
            if (released is { IsSuccess: true, Value: not null })
            {
                SetFeedback(InfoBarSeverity.Success, "Update Released", released.Value.Message);
            }
            else if (released is not null)
            {
                SetFeedback(
                    InfoBarSeverity.Warning,
                    "Approved, Not Released",
                    $"Approved {result.Value.VersionRaw}, but it couldn't be signed for lab PCs: {released.ErrorMessage}");
            }
            else
            {
                SetFeedback(
                    InfoBarSeverity.Success,
                    "Release Approved",
                    $"Approved {result.Value.VersionRaw} ({result.Value.ValidationReference}).");
            }
        }
        finally
        {
            IsBusy = false;
        }
    }

    public async Task WithdrawSelectedReleaseWithReasonAsync(string reason)
    {
        if (SelectedRelease is null)
        {
            return;
        }

        if (!CanManageCatalogue)
        {
            SetFeedback(InfoBarSeverity.Error, "Permission Denied", "Only SoftwareAdmin or Administrator roles can withdraw releases.");
            return;
        }

        if (string.IsNullOrWhiteSpace(reason))
        {
            SetFeedback(InfoBarSeverity.Warning, "Reason Required", "A withdrawal reason is required.");
            return;
        }

        IsBusy = true;
        try
        {
            var result = await _apiClient.WithdrawSoftwareReleaseAsync(SelectedRelease.ReleaseId, reason.Trim());
            if (!result.IsSuccess || result.Value is null)
            {
                SetFeedback(
                    InfoBarSeverity.Error,
                    "Withdraw Release Failed",
                    result.ErrorMessage ?? "Unable to withdraw software release.");
                return;
            }

            await LoadAsync();
            SetFeedback(
                InfoBarSeverity.Success,
                "Release Withdrawn",
                $"Withdrew {result.Value.VersionRaw} ({result.Value.ValidationReference}).");
        }
        finally
        {
            IsBusy = false;
        }
    }

    public async Task RollBackToSelectedReleaseAsync(string reason)
    {
        if (SelectedRelease is not { } target || !CanRollBackButton)
        {
            return;
        }

        if (string.IsNullOrWhiteSpace(reason))
        {
            SetFeedback(InfoBarSeverity.Warning, "Reason Required", "Say what is wrong with the current version.");
            return;
        }

        IsBusy = true;
        try
        {
            var result = await _apiClient.RollBackSoftwareAsync(target.ProductId, target.ReleaseId, reason.Trim());
            if (!result.IsSuccess || result.Value is null)
            {
                SetFeedback(InfoBarSeverity.Error, "Roll Back Failed", result.ErrorMessage ?? "Unable to roll the tool back.");
                return;
            }

            await LoadAsync();
            SetFeedback(InfoBarSeverity.Success, "Rolled Back", result.Value.Message);
        }
        finally
        {
            IsBusy = false;
        }
    }

    private bool CanApproveSelectedRelease() =>
        !IsBusy &&
        CanApproveReleases &&
        SelectedRelease is { IsDraft: true };

    private bool CanWithdrawSelectedRelease() =>
        !IsBusy &&
        CanManageCatalogue &&
        SelectedRelease is { IsWithdrawn: false };

    public async Task<string?> AddExemptionAsync(
        Guid? deviceId,
        Guid productId,
        string? allowedVersionRaw,
        string reason,
        int durationDays)
    {
        if (!CanManageExemptions)
        {
            const string denied = "Only SoftwareApprover or Administrator roles can create exemptions.";
            SetFeedback(InfoBarSeverity.Error, "Permission Denied", denied);
            return denied;
        }

        if (productId == Guid.Empty || string.IsNullOrWhiteSpace(reason))
        {
            return "Product and Reason are required.";
        }

        var safeDays = Math.Clamp(durationDays, 1, 365);
        var startsAtUtc = DateTimeOffset.UtcNow;
        var expiresAtUtc = startsAtUtc.AddDays(safeDays);

        var request = new CreateSoftwareExemptionRequest(
            deviceId,
            productId,
            string.IsNullOrWhiteSpace(allowedVersionRaw) ? null : allowedVersionRaw.Trim(),
            reason.Trim(),
            startsAtUtc,
            expiresAtUtc);

        var result = await _apiClient.CreateSoftwareExemptionAsync(request);
        if (!result.IsSuccess || result.Value is null)
        {
            var msg = result.ErrorMessage ?? "Unable to create software exemption.";
            SetFeedback(InfoBarSeverity.Error, "Add Exemption Failed", msg);
            return msg;
        }

        await LoadAsync();
        SetFeedback(
            InfoBarSeverity.Success,
            "Exemption Created",
            $"Exemption active until {result.Value.ExpiresAtUtc.ToLocalTime():g}.");
        return null;
    }

    [RelayCommand(CanExecute = nameof(CanRevokeSelectedExemption))]
    private Task RevokeSelectedExemptionAsync() =>
        RevokeSelectedExemptionWithReasonAsync("Revoked via Cordon Hive UI");

    public async Task RevokeSelectedExemptionWithReasonAsync(string reason)
    {
        if (SelectedExemption is null || !CanManageExemptions)
        {
            return;
        }

        if (string.IsNullOrWhiteSpace(reason))
        {
            SetFeedback(InfoBarSeverity.Warning, "Reason Required", "A revocation reason is required.");
            return;
        }

        IsBusy = true;
        try
        {
            var result = await _apiClient.RevokeSoftwareExemptionAsync(
                SelectedExemption.ExemptionId,
                new RevokeSoftwareExemptionRequest(reason.Trim()));

            if (!result.IsSuccess)
            {
                SetFeedback(
                    InfoBarSeverity.Error,
                    "Revoke Exemption Failed",
                    result.ErrorMessage ?? "Unable to revoke exemption.");
                return;
            }

            await LoadAsync();
            SetFeedback(InfoBarSeverity.Success, "Exemption Revoked", "The software exemption has been revoked.");
        }
        finally
        {
            IsBusy = false;
        }
    }

    private bool CanRevokeSelectedExemption() =>
        !IsBusy &&
        CanManageExemptions &&
        SelectedExemption is { IsActive: true };

    private async Task<MeResponse?> ResolveCurrentUserAsync()
    {
        if (_mainViewModel.CurrentUser is { } cached)
        {
            return cached;
        }

        var meResult = await _apiClient.GetMeAsync();
        if (meResult.IsSuccess && meResult.Value is not null)
        {
            return meResult.Value;
        }

        var severity = meResult.ErrorKind is ApiErrorKind.Unauthorized or ApiErrorKind.Forbidden
            ? InfoBarSeverity.Error
            : InfoBarSeverity.Warning;
        SetFeedback(
            severity,
            "Authentication Required",
            meResult.ErrorMessage ?? "Sign in to load software compliance data.");
        return null;
    }

    private void UpdateCapabilities(ActorIdentity actor)
    {
        CanViewFleetCompliance = ScopeAuthorizationService.CanViewFleetCompliance(actor);
        CanManageCatalogue = ScopeAuthorizationService.CanManageSoftwareCatalogue(actor);
        CanApproveReleases = !actor.IsDevice && actor.HasAnyRole(HiveRole.SoftwareApprover, HiveRole.Administrator);
        CanManageExemptions = ScopeAuthorizationService.CanManageSoftwareExemptions(actor);
        CanPublishWithoutApproval = !actor.IsDevice && actor.HasRole(HiveRole.Administrator);
        CanSubmitUpdates = ScopeAuthorizationService.CanSubmitSoftwareUpdate(actor);

        FleetSectionVisibility = CanViewFleetCompliance ? Visibility.Visible : Visibility.Collapsed;
        ManageCatalogueVisibility = CanManageCatalogue ? Visibility.Visible : Visibility.Collapsed;
        ApproveReleasesVisibility = CanApproveReleases ? Visibility.Visible : Visibility.Collapsed;
        ManageExemptionsVisibility = CanManageExemptions ? Visibility.Visible : Visibility.Collapsed;

        var rolesDisplay = actor.Roles.Count > 0
            ? string.Join(", ", actor.Roles.Select(r => r.ToString()))
            : "None";

        RoleScopeSummaryText = CanViewFleetCompliance
            ? $"Fleet Compliance View · Roles: {rolesDisplay}"
            : $"Examiner Assigned Workstation View · Roles: {rolesDisplay}";

        ApproveSelectedReleaseCommand.NotifyCanExecuteChanged();
        RevokeSelectedExemptionCommand.NotifyCanExecuteChanged();
    }

    private async Task LoadFleetComplianceViewAsync(ActorIdentity actor)
    {
        var complianceTask = _apiClient.GetFleetComplianceAsync();
        var productsTask = _apiClient.GetSoftwareProductsAsync();
        var releasesTask = _apiClient.GetSoftwareReleasesAsync();
        var exemptionsTask = _apiClient.GetSoftwareExemptionsAsync();

        await Task.WhenAll(complianceTask, productsTask, releasesTask, exemptionsTask);

        var errors = new List<string>();

        Products.Clear();
        var productNames = new Dictionary<Guid, string>();
        if (productsTask.Result.IsSuccess && productsTask.Result.Value is not null)
        {
            foreach (var product in productsTask.Result.Value.OrderBy(p => p.Name, StringComparer.OrdinalIgnoreCase))
            {
                productNames[product.ProductId] = product.Name;
                Products.Add(new SoftwareProductItemViewModel(product));
            }
        }
        else if (!productsTask.Result.IsSuccess && productsTask.Result.ErrorMessage is { } prodErr)
        {
            errors.Add($"Products: {prodErr}");
        }

        var selectedDeviceId = SelectedDevice?.DeviceId;
        _allDevices.Clear();
        var deviceNames = new Dictionary<Guid, string>();

        if (complianceTask.Result.IsSuccess && complianceTask.Result.Value is not null)
        {
            foreach (var device in complianceTask.Result.Value.OrderBy(d => d.Hostname, StringComparer.OrdinalIgnoreCase))
            {
                deviceNames[device.DeviceId] = $"{device.Hostname} ({device.SiteId})";
                _allDevices.Add(new DeviceComplianceItemViewModel(device));
            }
        }
        else if (!complianceTask.Result.IsSuccess && complianceTask.Result.ErrorMessage is { } compErr)
        {
            errors.Add($"Compliance: {compErr}");
        }

        var selectedReleaseId = SelectedRelease?.ReleaseId;
        _allReleases.Clear();
        if (releasesTask.Result.IsSuccess && releasesTask.Result.Value is not null)
        {
            // Same rule as the server: the most recently approved release of each tool is the current one.
            var currentIds = releasesTask.Result.Value
                .Where(r => string.Equals(r.ApprovalState, nameof(ReleaseApprovalState.Approved), StringComparison.OrdinalIgnoreCase))
                .GroupBy(r => r.ProductId)
                .Select(g => g.OrderByDescending(r => r.ApprovedAtUtc ?? r.CreatedAtUtc).ThenByDescending(r => r.CreatedAtUtc).First().ReleaseId)
                .ToHashSet();
            foreach (var release in releasesTask.Result.Value
                         .OrderByDescending(r => r.CreatedAtUtc))
            {
                var productName = productNames.TryGetValue(release.ProductId, out var name)
                    ? name
                    : release.ProductId.ToString("D");
                _allReleases.Add(new SoftwareReleaseItemViewModel(
                    release, productName, actor.UserSid, currentIds.Contains(release.ReleaseId)));
            }
        }
        else if (!releasesTask.Result.IsSuccess && releasesTask.Result.ErrorMessage is { } relErr)
        {
            errors.Add($"Releases: {relErr}");
        }

        ApplyFilters(selectedDeviceId, selectedReleaseId);
        OnPropertyChanged(nameof(CanRollBackButton));

        var selectedExemptionId = SelectedExemption?.ExemptionId;
        Exemptions.Clear();
        SoftwareExemptionItemViewModel? restoredExemption = null;
        if (exemptionsTask.Result.IsSuccess && exemptionsTask.Result.Value is not null)
        {
            foreach (var exemption in exemptionsTask.Result.Value
                         .OrderByDescending(e => e.IsActive)
                         .ThenBy(e => e.ExpiresAtUtc))
            {
                var productName = productNames.TryGetValue(exemption.ProductId, out var name)
                    ? name
                    : exemption.ProductId.ToString("D");
                var scopeLabel = exemption.DeviceId is { } did
                    ? deviceNames.TryGetValue(did, out var host) ? host : did.ToString("D")
                    : "All Workstations (Global)";
                var vm = new SoftwareExemptionItemViewModel(exemption, productName, scopeLabel);
                Exemptions.Add(vm);
                if (selectedExemptionId == exemption.ExemptionId)
                {
                    restoredExemption = vm;
                }
            }
        }
        else if (!exemptionsTask.Result.IsSuccess && exemptionsTask.Result.ErrorMessage is { } exErr)
        {
            errors.Add($"Exemptions: {exErr}");
        }

        EmptyExemptionsVisibility = Exemptions.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
        SelectedExemption = restoredExemption;

        if (errors.Count > 0)
        {
            SetFeedback(InfoBarSeverity.Warning, "Partial Load Warning", string.Join(" | ", errors));
        }
        else if (IsFeedbackOpen && FeedbackSeverity == InfoBarSeverity.Warning)
        {
            IsFeedbackOpen = false;
        }
    }

    private async Task LoadExaminerComplianceViewAsync()
    {
        Products.Clear();
        // The tool list (names only), so a user can put forward a new version of one.
        var products = await _apiClient.GetSoftwareProductsAsync();
        if (products.IsSuccess && products.Value is not null)
        {
            foreach (var product in products.Value.OrderBy(p => p.Name, StringComparer.OrdinalIgnoreCase))
            {
                Products.Add(new SoftwareProductItemViewModel(product));
            }
        }

        _allReleases.Clear();
        Releases.Clear();
        Exemptions.Clear();
        EmptyReleasesVisibility = Visibility.Visible;
        EmptyExemptionsVisibility = Visibility.Visible;

        var myWorkstationsResult = await _apiClient.GetMyWorkstationsAsync();
        if (!myWorkstationsResult.IsSuccess || myWorkstationsResult.Value is null)
        {
            _allDevices.Clear();
            Devices.Clear();
            EmptyDevicesVisibility = Visibility.Visible;
            ApplySelectedDeviceCompliance(null);
            SetFeedback(
                InfoBarSeverity.Warning,
                "Workstations Unavailable",
                myWorkstationsResult.ErrorMessage ?? "Unable to load your assigned workstations.");
            return;
        }

        var complianceTasks = myWorkstationsResult.Value
            .Select(w => _apiClient.GetWorkstationComplianceAsync(w.DeviceId))
            .ToArray();

        await Task.WhenAll(complianceTasks);

        var selectedDeviceId = SelectedDevice?.DeviceId;
        _allDevices.Clear();
        var errors = new List<string>();

        foreach (var task in complianceTasks)
        {
            if (task.Result.IsSuccess && task.Result.Value is not null)
            {
                _allDevices.Add(new DeviceComplianceItemViewModel(task.Result.Value));
            }
            else if (!task.Result.IsSuccess && task.Result.ErrorMessage is { } err)
            {
                errors.Add(err);
            }
        }

        ApplyFilters(selectedDeviceId, null);

        if (errors.Count > 0)
        {
            SetFeedback(InfoBarSeverity.Warning, "Compliance Load Warning", string.Join(" | ", errors));
        }
        else if (Devices.Count == 0)
        {
            SetFeedback(
                InfoBarSeverity.Informational,
                "No Assigned Workstations",
                "No workstations are currently assigned to your account.");
        }
    }

    private void ApplyFilters(Guid? preferredDeviceId = null, Guid? preferredReleaseId = null)
    {
        var query = SearchText.Trim();
        var deviceTargetId = preferredDeviceId ?? SelectedDevice?.DeviceId;
        var releaseTargetId = preferredReleaseId ?? SelectedRelease?.ReleaseId;

        Devices.Clear();
        DeviceComplianceItemViewModel? restoredDevice = null;
        foreach (var device in _allDevices)
        {
            var matchesCompliance = SelectedComplianceFilter == "All" ||
                                    device.Dto.Products.Any(p => MatchesComplianceFilter(CompliancePresentation.ParseStatus(p.ComplianceStatus)));
            if (!matchesCompliance)
            {
                continue;
            }

            if (!string.IsNullOrWhiteSpace(query))
            {
                var matchesDevice = device.Hostname.Contains(query, StringComparison.OrdinalIgnoreCase) ||
                                    device.SiteId.Contains(query, StringComparison.OrdinalIgnoreCase) ||
                                    device.Dto.Products.Any(p =>
                                        p.ProductName.Contains(query, StringComparison.OrdinalIgnoreCase) ||
                                        (p.ValidationReference?.Contains(query, StringComparison.OrdinalIgnoreCase) ?? false)) ||
                                    device.Dto.UnmanagedDiscovered.Any(u =>
                                        (u.DisplayName?.Contains(query, StringComparison.OrdinalIgnoreCase) ?? false) ||
                                        (u.Publisher?.Contains(query, StringComparison.OrdinalIgnoreCase) ?? false));
                if (!matchesDevice)
                {
                    continue;
                }
            }

            Devices.Add(device);
            if (deviceTargetId == device.DeviceId)
            {
                restoredDevice = device;
            }
        }

        EmptyDevicesVisibility = Devices.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
        SelectedDevice = restoredDevice ?? Devices.FirstOrDefault();
        ApplySelectedDeviceCompliance(SelectedDevice);

        Releases.Clear();
        SoftwareReleaseItemViewModel? restoredRelease = null;
        foreach (var release in _allReleases)
        {
            if (!string.IsNullOrWhiteSpace(query) &&
                !release.ProductName.Contains(query, StringComparison.OrdinalIgnoreCase) &&
                !release.VersionRaw.Contains(query, StringComparison.OrdinalIgnoreCase) &&
                !release.MetadataText.Contains(query, StringComparison.OrdinalIgnoreCase) &&
                !release.ApprovalState.Contains(query, StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            Releases.Add(release);
            if (releaseTargetId == release.ReleaseId)
            {
                restoredRelease = release;
            }
        }

        EmptyReleasesVisibility = Releases.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
        SelectedRelease = restoredRelease;
    }

    private bool MatchesComplianceFilter(ComplianceStatus status) => SelectedComplianceFilter switch
    {
        "All" => true,
        "Non-Compliant" => status is not ComplianceStatus.Compliant and not ComplianceStatus.Exempt,
        "Compliant" => status == ComplianceStatus.Compliant,
        "UpdateRequired" => status == ComplianceStatus.UpdateRequired,
        "AheadUnapproved" => status == ComplianceStatus.AheadUnapproved,
        "NotInstalled" => status == ComplianceStatus.NotInstalled,
        "Exempt" => status == ComplianceStatus.Exempt,
        "PendingReboot" => status == ComplianceStatus.PendingReboot,
        "Unknown" => status == ComplianceStatus.Unknown,
        _ => true
    };

    private void ApplySelectedDeviceCompliance(DeviceComplianceItemViewModel? device)
    {
        ProductComplianceRows.Clear();
        DiscoveredSoftware.Clear();

        if (device is null)
        {
            SelectedDeviceHeaderText = "Select a workstation to inspect compliance and discovered software";
            EmptyComplianceVisibility = Visibility.Visible;
            EmptyDiscoveredVisibility = Visibility.Visible;
            return;
        }

        var query = SearchText.Trim();
        SelectedDeviceHeaderText = $"{device.Hostname} ({device.SiteId}) — {device.LastInventoryLocalText}";

        foreach (var item in device.Dto.Products.OrderBy(p => p.ProductName, StringComparer.OrdinalIgnoreCase))
        {
            var vm = new ProductComplianceItemViewModel(item);
            if (!MatchesComplianceFilter(vm.Status))
            {
                continue;
            }

            if (!string.IsNullOrWhiteSpace(query) &&
                !vm.ProductName.Contains(query, StringComparison.OrdinalIgnoreCase) &&
                !vm.ValidationRefDisplay.Contains(query, StringComparison.OrdinalIgnoreCase) &&
                !vm.Reason.Contains(query, StringComparison.OrdinalIgnoreCase) &&
                !vm.Hostname.Contains(query, StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            ProductComplianceRows.Add(vm);
        }

        foreach (var item in device.Dto.UnmanagedDiscovered.OrderBy(i => i.DisplayName, StringComparer.OrdinalIgnoreCase))
        {
            var vm = new DiscoveredSoftwareItemViewModel(item);
            if (!string.IsNullOrWhiteSpace(query) &&
                !vm.DisplayName.Contains(query, StringComparison.OrdinalIgnoreCase) &&
                !vm.PublisherDisplay.Contains(query, StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            DiscoveredSoftware.Add(vm);
        }

        EmptyComplianceVisibility = ProductComplianceRows.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
        EmptyDiscoveredVisibility = DiscoveredSoftware.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
    }

    private void ApplyUnauthenticatedState()
    {
        CanViewFleetCompliance = false;
        CanManageCatalogue = false;
        CanApproveReleases = false;
        CanManageExemptions = false;
        FleetSectionVisibility = Visibility.Collapsed;
        ManageCatalogueVisibility = Visibility.Collapsed;
        ApproveReleasesVisibility = Visibility.Collapsed;
        ManageExemptionsVisibility = Visibility.Collapsed;
        RoleScopeSummaryText = "Not signed in";

        _allDevices.Clear();
        _allReleases.Clear();
        Devices.Clear();
        ProductComplianceRows.Clear();
        DiscoveredSoftware.Clear();
        Products.Clear();
        Releases.Clear();
        Exemptions.Clear();

        EmptyDevicesVisibility = Visibility.Visible;
        EmptyComplianceVisibility = Visibility.Visible;
        EmptyDiscoveredVisibility = Visibility.Visible;
        EmptyReleasesVisibility = Visibility.Visible;
        EmptyExemptionsVisibility = Visibility.Visible;
        SelectedDeviceHeaderText = "Sign in required";
    }

    private void SetFeedback(InfoBarSeverity severity, string title, string message)
    {
        FeedbackSeverity = severity;
        FeedbackTitle = title;
        FeedbackMessage = message;
        IsFeedbackOpen = true;
    }

    private static ActorIdentity ToActorIdentity(MeResponse me)
    {
        var roles = new HashSet<HiveRole>();
        foreach (var raw in me.Roles)
        {
            if (Enum.TryParse<HiveRole>(raw, ignoreCase: true, out var parsed))
            {
                roles.Add(parsed);
            }
        }

        var sites = new HashSet<string>(me.AllowedSiteIds, StringComparer.OrdinalIgnoreCase);
        return new ActorIdentity(
            me.UserSid,
            me.DisplayName,
            roles,
            sites,
            me.AllSitesAccess,
            IsDevice: false,
            DeviceId: null);
    }
}
