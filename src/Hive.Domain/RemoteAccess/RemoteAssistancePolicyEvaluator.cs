using Hive.Domain.Devices;

namespace Hive.Domain.RemoteAccess;

public sealed record RemoteAssistancePolicyResult(
    bool Allowed,
    string Mode,
    string? DenyReason,
    IReadOnlyList<string> Warnings);

/// <summary>
/// Enforces fail-closed collaborative LAN Remote Assistance policy requiring user presence and consent.
/// </summary>
public static class RemoteAssistancePolicyEvaluator
{
    public const string UserConsentedMsraMode = "UserConsentedMsra";

    public static RemoteAssistancePolicyResult Evaluate(
        Device device,
        IReadOnlyList<DeviceSession> sessions,
        bool requireUserConsent,
        DateTimeOffset utcNow)
    {
        ArgumentNullException.ThrowIfNull(device);
        ArgumentNullException.ThrowIfNull(sessions);

        if (!requireUserConsent)
        {
            return new RemoteAssistancePolicyResult(
                false,
                UserConsentedMsraMode,
                "user_consent_required",
                ["Collaborative Remote Assistance requires interactive user consent; unattended launch is disallowed."]);
        }

        if (device.EnrollmentState != EnrollmentState.Active)
        {
            return new RemoteAssistancePolicyResult(
                false,
                UserConsentedMsraMode,
                "device_not_active",
                [$"Workstation is in enrollment state '{device.EnrollmentState}', not Active."]);
        }

        var connectivity = DeviceConnectivityEvaluator.Evaluate(device.LastSeenUtc, utcNow);
        if (connectivity != ConnectivityState.Online)
        {
            return new RemoteAssistancePolicyResult(
                false,
                UserConsentedMsraMode,
                "device_not_online",
                [$"Workstation connectivity is '{connectivity}'; Remote Assistance requires an Online workstation."]);
        }

        if (device.ProtectedModeActive)
        {
            return new RemoteAssistancePolicyResult(
                false,
                UserConsentedMsraMode,
                "protected_work_mode_active",
                ["Protected Forensic Work Mode lock is active; Remote Assistance is blocked fail-closed."]);
        }

        var hasActiveSession = sessions.Any(s =>
            string.Equals(s.SessionState, "Active", StringComparison.OrdinalIgnoreCase) ||
            string.Equals(s.SessionState, "Connected", StringComparison.OrdinalIgnoreCase));

        if (!hasActiveSession)
        {
            return new RemoteAssistancePolicyResult(
                false,
                UserConsentedMsraMode,
                "no_active_user_session",
                ["No active interactive workstation session is available to consent to Remote Assistance."]);
        }

        return new RemoteAssistancePolicyResult(
            true,
            UserConsentedMsraMode,
            null,
            [
                "Collaborative LAN Remote Assistance only: the signed-in examiner must explicitly accept the Windows Remote Assistance prompt.",
                "If unassisted break-glass access is required while the user is absent, use P6 DFU Break-Glass RDP with custodian authorization."
            ]);
    }
}
