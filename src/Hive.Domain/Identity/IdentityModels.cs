namespace Hive.Domain.Identity;

public enum HiveRole
{
    Examiner,
    Supervisor,
    SoftwareAdmin,
    SoftwareApprover,
    RemoteAccess,
    BreakGlassCustodian,
    Administrator,
    Auditor
}

public sealed record ActorIdentity(
    string UserSid,
    string DisplayName,
    IReadOnlySet<HiveRole> Roles,
    IReadOnlySet<string> AllowedSiteIds,
    bool AllSitesAccess,
    bool IsDevice = false,
    Guid? DeviceId = null,
    string? WindowsSid = null)
{
    public bool HasRole(HiveRole role) => Roles.Contains(role);

    /// <summary>
    /// Whether a device assignment names this user: by Hive subject id ("hive-user:{id}" or the bare id) or by the
    /// Windows SID of an agent-vouched account (automatic assignment records Windows SIDs).
    /// </summary>
    public bool IsAssignee(string? assignedUserSid)
    {
        if (string.IsNullOrWhiteSpace(assignedUserSid))
        {
            return false;
        }

        var assigned = assignedUserSid.Trim();
        return string.Equals(UserSid, assigned, StringComparison.OrdinalIgnoreCase) ||
               string.Equals(UserSid, $"hive-user:{assigned}", StringComparison.OrdinalIgnoreCase) ||
               (!string.IsNullOrWhiteSpace(WindowsSid) && string.Equals(WindowsSid, assigned, StringComparison.OrdinalIgnoreCase));
    }

    /// <summary>Every identifier a device may be assigned to this user by.</summary>
    public IReadOnlyList<string> AssigneeKeys()
    {
        var keys = new List<string>();
        if (!string.IsNullOrWhiteSpace(UserSid))
        {
            keys.Add(UserSid.Trim());

            // Assignments and notifications sometimes name a Hive user by the bare id instead of "hive-user:{id}".
            const string prefix = "hive-user:";
            if (UserSid.Trim().StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
            {
                keys.Add(UserSid.Trim()[prefix.Length..]);
            }
        }

        if (!string.IsNullOrWhiteSpace(WindowsSid))
        {
            keys.Add(WindowsSid.Trim());
        }

        return keys;
    }

    public bool HasAnyRole(params HiveRole[] roles) => roles.Any(Roles.Contains);

    public bool CanAccessSite(string siteId) =>
        !string.IsNullOrWhiteSpace(siteId) && (AllSitesAccess || AllowedSiteIds.Contains(siteId));
}

public static class ScopeAuthorizationService
{
    public static bool CanCreateEnrollmentToken(ActorIdentity actor, string siteId) =>
        !actor.IsDevice &&
        actor.HasRole(HiveRole.Administrator) &&
        actor.CanAccessSite(siteId);

    public static bool CanViewAllWorkstations(ActorIdentity actor) =>
        !actor.IsDevice &&
        actor.HasAnyRole(HiveRole.Supervisor, HiveRole.Administrator, HiveRole.Auditor);

    public static bool CanViewWorkstation(ActorIdentity actor, string siteId, string? assignedUserSid)
    {
        if (actor.IsDevice)
        {
            return false;
        }

        if (actor.HasAnyRole(HiveRole.Supervisor, HiveRole.Administrator, HiveRole.Auditor) &&
            actor.CanAccessSite(siteId))
        {
            return true;
        }

        return actor.HasRole(HiveRole.Examiner) &&
               !string.IsNullOrWhiteSpace(assignedUserSid) &&
               actor.IsAssignee(assignedUserSid);
    }

    public static bool CanManageAssignment(ActorIdentity actor, string siteId) =>
        !actor.IsDevice &&
        actor.HasAnyRole(HiveRole.Supervisor, HiveRole.Administrator) &&
        actor.CanAccessSite(siteId);

    public static bool CanRevokeDevice(ActorIdentity actor, string siteId) =>
        !actor.IsDevice &&
        actor.HasRole(HiveRole.Administrator) &&
        actor.CanAccessSite(siteId);

    public static bool CanViewAudit(ActorIdentity actor) =>
        !actor.IsDevice &&
        actor.HasAnyRole(HiveRole.Auditor, HiveRole.Administrator);

    public static bool CanManageUsers(ActorIdentity actor) =>
        !actor.IsDevice &&
        actor.HasRole(HiveRole.Administrator);

    public static bool CanViewSoftwareCatalogue(ActorIdentity actor) =>
        !actor.IsDevice &&
        actor.Roles.Count > 0;

    /// <summary>
    /// Anyone signed in to the lab may put forward a new version of a tool (upload its installer and submit it). It only
    /// reaches lab PCs once an administrator or software approver approves it.
    /// </summary>
    public static bool CanSubmitSoftwareUpdate(ActorIdentity actor) =>
        !actor.IsDevice &&
        actor.HasAnyRole(
            HiveRole.Examiner,
            HiveRole.Supervisor,
            HiveRole.SoftwareAdmin,
            HiveRole.SoftwareApprover,
            HiveRole.Administrator);

    public static bool CanManageSoftwareCatalogue(ActorIdentity actor) =>
        !actor.IsDevice &&
        actor.HasAnyRole(HiveRole.SoftwareAdmin, HiveRole.Administrator);

    /// <summary>
    /// Administrators may approve any release, including their own (one-step publish). Software Approvers may only
    /// approve releases someone else drafted, so updates put forward by tool owners still need a second person.
    /// </summary>
    public static bool CanApproveSoftwareRelease(ActorIdentity actor, string createdBySid) =>
        !actor.IsDevice &&
        !string.IsNullOrWhiteSpace(createdBySid) &&
        (actor.HasRole(HiveRole.Administrator) ||
         (actor.HasRole(HiveRole.SoftwareApprover) &&
          !string.Equals(actor.UserSid, createdBySid, StringComparison.OrdinalIgnoreCase)));

    public static bool CanManageSoftwareExemptions(ActorIdentity actor) =>
        !actor.IsDevice &&
        actor.HasAnyRole(HiveRole.SoftwareApprover, HiveRole.Administrator);

    public static bool CanViewFleetCompliance(ActorIdentity actor) =>
        !actor.IsDevice &&
        actor.HasAnyRole(
            HiveRole.Supervisor,
            HiveRole.SoftwareAdmin,
            HiveRole.SoftwareApprover,
            HiveRole.Administrator,
            HiveRole.Auditor);

    public static bool CanPublishNotifications(ActorIdentity actor) =>
        !actor.IsDevice &&
        actor.HasAnyRole(HiveRole.Supervisor, HiveRole.SoftwareAdmin, HiveRole.Administrator);

    public static bool CanCancelNotification(ActorIdentity actor, string createdBySid) =>
        !actor.IsDevice &&
        (actor.HasRole(HiveRole.Administrator) ||
         (actor.HasRole(HiveRole.Supervisor) &&
          !string.IsNullOrWhiteSpace(createdBySid) &&
          string.Equals(actor.UserSid, createdBySid, StringComparison.OrdinalIgnoreCase)));

    public static bool CanCompleteNotification(ActorIdentity actor, string notificationType)
    {
        if (actor.IsDevice || actor.Roles.Count == 0)
        {
            return false;
        }

        if (string.Equals(notificationType, "SoftwareUpdate", StringComparison.OrdinalIgnoreCase))
        {
            return actor.HasAnyRole(HiveRole.SoftwareAdmin, HiveRole.Administrator);
        }

        return true;
    }

    public static bool CanRequestRdp(ActorIdentity actor, string siteId) =>
        !actor.IsDevice &&
        actor.HasAnyRole(HiveRole.RemoteAccess, HiveRole.BreakGlassCustodian, HiveRole.Administrator) &&
        actor.CanAccessSite(siteId);

    public static bool CanEscrowWorkstationCredential(ActorIdentity actor, string siteId, string? assignedUserSid)
    {
        if (actor.IsDevice)
        {
            return false;
        }

        if (actor.HasAnyRole(HiveRole.BreakGlassCustodian, HiveRole.Administrator) &&
            actor.CanAccessSite(siteId))
        {
            return true;
        }

        return !string.IsNullOrWhiteSpace(assignedUserSid) &&
               actor.Roles.Count > 0 &&
               actor.IsAssignee(assignedUserSid);
    }

    /// <summary>
    /// Strict custody boundary: requires explicit BreakGlassCustodian role in the target site.
    /// Administrator, Supervisor, RemoteAccess, and Auditor have zero implicit reveal access.
    /// </summary>
    public static bool CanAccessBreakGlassCredential(ActorIdentity actor, string siteId) =>
        !actor.IsDevice &&
        actor.HasRole(HiveRole.BreakGlassCustodian) &&
        actor.CanAccessSite(siteId);

    public static bool CanSignSoftwareRelease(ActorIdentity actor) =>
        !actor.IsDevice &&
        actor.HasAnyRole(HiveRole.SoftwareAdmin, HiveRole.SoftwareApprover, HiveRole.Administrator);

    public static bool CanViewDeployments(ActorIdentity actor, string siteId) =>
        !actor.IsDevice &&
        actor.HasAnyRole(HiveRole.SoftwareAdmin, HiveRole.SoftwareApprover, HiveRole.Supervisor, HiveRole.Administrator, HiveRole.Auditor) &&
        actor.CanAccessSite(siteId);

    public static bool CanManageDeployments(ActorIdentity actor, string siteId) =>
        !actor.IsDevice &&
        actor.HasAnyRole(HiveRole.SoftwareAdmin, HiveRole.Administrator) &&
        actor.CanAccessSite(siteId);

    public static bool CanOperateEmergencyStop(ActorIdentity actor) =>
        !actor.IsDevice &&
        actor.HasRole(HiveRole.Administrator);

    public static bool CanViewOperationalHealth(ActorIdentity actor) =>
        !actor.IsDevice &&
        actor.HasAnyRole(HiveRole.Administrator, HiveRole.Auditor, HiveRole.Supervisor);

    public static bool CanManageFleetPolicies(ActorIdentity actor, string siteId) =>
        !actor.IsDevice &&
        actor.HasAnyRole(HiveRole.Administrator, HiveRole.SoftwareAdmin) &&
        (string.Equals(siteId, "*", StringComparison.Ordinal) || actor.CanAccessSite(siteId));

    public static bool CanPublishComponentRelease(ActorIdentity actor) =>
        !actor.IsDevice &&
        actor.HasAnyRole(HiveRole.Administrator, HiveRole.SoftwareAdmin);

    /// <summary>
    /// Enforces dual-control separation: component release publishers cannot approve their own release.
    /// </summary>
    public static bool CanApproveComponentRelease(ActorIdentity actor, string createdBySid) =>
        !actor.IsDevice &&
        actor.HasAnyRole(HiveRole.Administrator, HiveRole.SoftwareApprover) &&
        !string.IsNullOrWhiteSpace(createdBySid) &&
        !string.Equals(actor.UserSid, createdBySid, StringComparison.OrdinalIgnoreCase);

    public static bool CanManageUpdateRings(ActorIdentity actor, string siteId) =>
        !actor.IsDevice &&
        actor.HasAnyRole(HiveRole.Administrator, HiveRole.SoftwareAdmin) &&
        actor.CanAccessSite(siteId);

    public static bool CanRequestWake(ActorIdentity actor, string siteId) =>
        !actor.IsDevice &&
        actor.HasAnyRole(HiveRole.Administrator, HiveRole.Supervisor, HiveRole.RemoteAccess) &&
        actor.CanAccessSite(siteId);

    public static bool CanApproveWakeCapability(ActorIdentity actor, string siteId) =>
        !actor.IsDevice &&
        actor.HasRole(HiveRole.Administrator) &&
        actor.CanAccessSite(siteId);

    public static bool CanManageAssets(ActorIdentity actor, string siteId) =>
        !actor.IsDevice &&
        actor.HasAnyRole(HiveRole.Administrator, HiveRole.Supervisor) &&
        actor.CanAccessSite(siteId);

    public static bool CanViewAssets(ActorIdentity actor, string siteId, string? allocatedUserSid)
    {
        if (actor.IsDevice || !actor.CanAccessSite(siteId))
        {
            return false;
        }

        if (actor.HasAnyRole(HiveRole.Administrator, HiveRole.Supervisor, HiveRole.Auditor))
        {
            return true;
        }

        return actor.HasRole(HiveRole.Examiner) &&
               !string.IsNullOrWhiteSpace(allocatedUserSid) &&
               string.Equals(actor.UserSid, allocatedUserSid, StringComparison.OrdinalIgnoreCase);
    }

    public static bool CanViewAssetSerialNumbers(ActorIdentity actor, string siteId) =>
        !actor.IsDevice &&
        actor.HasAnyRole(HiveRole.Administrator, HiveRole.Supervisor, HiveRole.Auditor) &&
        actor.CanAccessSite(siteId);

    public static bool CanViewTicket(ActorIdentity actor, string siteId, string reporterUserSid)
    {
        if (actor.IsDevice || !actor.CanAccessSite(siteId))
        {
            return false;
        }

        return actor.HasAnyRole(HiveRole.Administrator, HiveRole.Supervisor, HiveRole.Auditor) ||
               (!string.IsNullOrWhiteSpace(reporterUserSid) &&
                string.Equals(actor.UserSid, reporterUserSid, StringComparison.OrdinalIgnoreCase));
    }

    public static bool CanManageSupportQueue(ActorIdentity actor, string siteId) =>
        !actor.IsDevice &&
        actor.HasAnyRole(HiveRole.Administrator, HiveRole.Supervisor) &&
        actor.CanAccessSite(siteId);

    public static bool CanApproveSupportRequest(ActorIdentity actor, string siteId, string reporterUserSid) =>
        !actor.IsDevice &&
        actor.HasAnyRole(HiveRole.Administrator, HiveRole.Supervisor) &&
        actor.CanAccessSite(siteId) &&
        !string.IsNullOrWhiteSpace(reporterUserSid) &&
        !string.Equals(actor.UserSid, reporterUserSid, StringComparison.OrdinalIgnoreCase);

    /// <summary>The map shows every PC's state, so it is for administrators only: users never see other PCs.</summary>
    public static bool CanViewLaboratoryMap(ActorIdentity actor, string siteId) =>
        !actor.IsDevice &&
        actor.CanAccessSite(siteId) &&
        actor.HasAnyRole(HiveRole.Administrator, HiveRole.Supervisor, HiveRole.Auditor);

    public static bool CanEditLaboratoryMap(ActorIdentity actor, string siteId) =>
        !actor.IsDevice &&
        actor.CanAccessSite(siteId) &&
        actor.HasAnyRole(HiveRole.Administrator, HiveRole.Supervisor);

    public static bool CanManagePeerCache(ActorIdentity actor, string siteId) =>
        !actor.IsDevice &&
        actor.HasRole(HiveRole.Administrator) &&
        actor.CanAccessSite(siteId);

    public static bool CanViewPeerCache(ActorIdentity actor, string siteId) =>
        !actor.IsDevice &&
        actor.CanAccessSite(siteId) &&
        actor.HasAnyRole(HiveRole.Administrator, HiveRole.SoftwareAdmin, HiveRole.Supervisor, HiveRole.Auditor);

    public static bool CanManageHighAvailability(ActorIdentity actor) =>
        !actor.IsDevice &&
        actor.HasRole(HiveRole.Administrator) &&
        actor.AllSitesAccess;

    public static bool CanViewHighAvailability(ActorIdentity actor) =>
        !actor.IsDevice &&
        actor.HasAnyRole(HiveRole.Administrator, HiveRole.Auditor, HiveRole.Supervisor);

    public static bool CanViewSoftwareCentre(ActorIdentity actor, string siteId) =>
        !actor.IsDevice &&
        actor.Roles.Count > 0 &&
        actor.CanAccessSite(siteId);

    public static bool CanRequestSelfServiceInstall(ActorIdentity actor, string siteId, string? assignedUserSid)
    {
        if (actor.IsDevice || !actor.CanAccessSite(siteId))
        {
            return false;
        }

        if (actor.HasAnyRole(HiveRole.Supervisor, HiveRole.SoftwareAdmin, HiveRole.Administrator))
        {
            return true;
        }

        return actor.HasRole(HiveRole.Examiner) &&
               !string.IsNullOrWhiteSpace(assignedUserSid) &&
               actor.IsAssignee(assignedUserSid);
    }

    public static bool CanManageSoftwareCentreCatalog(ActorIdentity actor, string siteId) =>
        !actor.IsDevice &&
        actor.HasAnyRole(HiveRole.SoftwareAdmin, HiveRole.Administrator) &&
        (string.Equals(siteId, "*", StringComparison.Ordinal) || actor.CanAccessSite(siteId));

    public static bool CanApproveSoftwareCentreRequest(ActorIdentity actor, string siteId, string requestedBySid) =>
        !actor.IsDevice &&
        actor.HasAnyRole(HiveRole.SoftwareApprover, HiveRole.Administrator, HiveRole.Supervisor) &&
        actor.CanAccessSite(siteId) &&
        !string.IsNullOrWhiteSpace(requestedBySid) &&
        !string.Equals(actor.UserSid, requestedBySid, StringComparison.OrdinalIgnoreCase);

    public static bool CanAuthorizeSoftwareRollback(ActorIdentity actor, string siteId) =>
        !actor.IsDevice &&
        actor.HasAnyRole(HiveRole.SoftwareAdmin, HiveRole.SoftwareApprover, HiveRole.Administrator) &&
        actor.CanAccessSite(siteId);

    public static bool CanViewQualityRegister(ActorIdentity actor) =>
        !actor.IsDevice &&
        actor.HasAnyRole(HiveRole.SoftwareApprover, HiveRole.SoftwareAdmin, HiveRole.Supervisor, HiveRole.Administrator, HiveRole.Auditor);

    public static bool CanSubmitValidationRecord(ActorIdentity actor) =>
        !actor.IsDevice &&
        actor.HasAnyRole(HiveRole.SoftwareAdmin, HiveRole.SoftwareApprover, HiveRole.Administrator);

    /// <summary>
    /// Enforces independent quality approval: submitter/uploader cannot approve their own validation record.
    /// </summary>
    public static bool CanApproveValidationRecord(ActorIdentity actor, string submittedBySid) =>
        !actor.IsDevice &&
        actor.HasAnyRole(HiveRole.SoftwareApprover, HiveRole.Administrator) &&
        !string.IsNullOrWhiteSpace(submittedBySid) &&
        !string.Equals(actor.UserSid, submittedBySid, StringComparison.OrdinalIgnoreCase);

    public static bool CanManageValidationExceptions(ActorIdentity actor, string siteId, string requestedBySid) =>
        !actor.IsDevice &&
        actor.HasAnyRole(HiveRole.SoftwareApprover, HiveRole.Administrator) &&
        actor.CanAccessSite(siteId) &&
        !string.IsNullOrWhiteSpace(requestedBySid) &&
        !string.Equals(actor.UserSid, requestedBySid, StringComparison.OrdinalIgnoreCase);

    public static bool CanExportQualityReport(ActorIdentity actor) =>
        !actor.IsDevice &&
        actor.HasAnyRole(HiveRole.SoftwareApprover, HiveRole.Administrator, HiveRole.Auditor);

    public static bool CanViewForensicOperations(ActorIdentity actor, string siteId, string? assignedUserSid)
    {
        if (actor.IsDevice || !actor.CanAccessSite(siteId))
        {
            return false;
        }

        if (actor.HasAnyRole(HiveRole.Supervisor, HiveRole.Administrator, HiveRole.Auditor))
        {
            return true;
        }

        return actor.HasRole(HiveRole.Examiner) &&
               !string.IsNullOrWhiteSpace(assignedUserSid) &&
               actor.IsAssignee(assignedUserSid);
    }

    public static bool CanManageAdapterRegistry(ActorIdentity actor) =>
        !actor.IsDevice &&
        actor.HasAnyRole(HiveRole.Administrator, HiveRole.SoftwareApprover);

    public static bool CanReleaseForensicLock(ActorIdentity actor, string siteId) =>
        !actor.IsDevice &&
        actor.HasAnyRole(HiveRole.Supervisor, HiveRole.Administrator) &&
        actor.CanAccessSite(siteId);

    public static bool CanViewBenchmarks(ActorIdentity actor, string siteId) =>
        !actor.IsDevice &&
        actor.HasAnyRole(HiveRole.Supervisor, HiveRole.Administrator, HiveRole.Auditor, HiveRole.SoftwareAdmin) &&
        actor.CanAccessSite(siteId);

    public static bool CanManageBenchmarkProfiles(ActorIdentity actor) =>
        !actor.IsDevice &&
        actor.HasAnyRole(HiveRole.Administrator, HiveRole.SoftwareApprover);

    public static bool CanRunBenchmarks(ActorIdentity actor, string siteId) =>
        !actor.IsDevice &&
        actor.HasAnyRole(HiveRole.Supervisor, HiveRole.Administrator) &&
        actor.CanAccessSite(siteId);

    public static bool CanSendHeartbeat(ActorIdentity actor, Guid deviceId) =>
        actor.IsDevice &&
        actor.DeviceId == deviceId;
}
