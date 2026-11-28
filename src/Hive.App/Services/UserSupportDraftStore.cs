using System.Security.Cryptography;
using System.Text;
using Hive.Contracts;

namespace Hive.App.Services;

public sealed record PendingSupportDraft(
    string ClientDraftId,
    CreateSupportTicketRequest Request,
    DateTimeOffset SavedAtUtc,
    int AttemptCount = 0,
    string? LastSyncError = null);

public sealed record SupportDraftQueueFile(
    List<PendingSupportDraft> Drafts);

public sealed record SupportDraftSyncResult(
    int SyncedCount,
    int FailedCount,
    int RemainingCount,
    bool StoppedDueToOffline,
    IReadOnlyList<SupportTicketDto> CreatedTickets,
    string SummaryMessage);

/// <summary>
/// DPAPI (CurrentUser scope) encrypted per-user-SID offline ticket draft queue persisted under
/// %LocalAppData%\CordonHive\SupportDrafts\.
/// </summary>
public sealed class UserSupportDraftStore
{
    private readonly string _directory;

    public UserSupportDraftStore(string? directory = null)
    {
        _directory = string.IsNullOrWhiteSpace(directory)
            ? Path.Combine(DpapiStorageHelper.DefaultAppDataDirectory, "SupportDrafts")
            : directory;
    }

    public string GetStoreFilePath(string userSid)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(userSid);
        var normalized = userSid.Trim().ToUpperInvariant();
        var hashHex = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(normalized))).ToLowerInvariant();
        return Path.Combine(_directory, $"drafts_{hashHex}.dat");
    }

    public IReadOnlyList<PendingSupportDraft> ListDrafts(string userSid)
    {
        var loaded = DpapiStorageHelper.LoadProtectedJson<SupportDraftQueueFile>(GetStoreFilePath(userSid));
        if (loaded?.Drafts is null)
        {
            return [];
        }

        return loaded.Drafts
            .OrderByDescending(d => d.SavedAtUtc)
            .ToList();
    }

    public PendingSupportDraft SaveDraft(string userSid, CreateSupportTicketRequest request)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(userSid);
        ArgumentNullException.ThrowIfNull(request);

        var draftId = string.IsNullOrWhiteSpace(request.ClientDraftId)
            ? Guid.NewGuid().ToString("N")
            : request.ClientDraftId.Trim();

        var normalizedRequest = request with { ClientDraftId = draftId };
        var drafts = LoadMutableDrafts(userSid);
        var existingIndex = drafts.FindIndex(d =>
            string.Equals(d.ClientDraftId, draftId, StringComparison.OrdinalIgnoreCase));

        var saved = new PendingSupportDraft(
            ClientDraftId: draftId,
            Request: normalizedRequest,
            SavedAtUtc: DateTimeOffset.UtcNow,
            AttemptCount: existingIndex >= 0 ? drafts[existingIndex].AttemptCount : 0,
            LastSyncError: null);

        if (existingIndex >= 0)
        {
            drafts[existingIndex] = saved;
        }
        else
        {
            drafts.Add(saved);
        }

        SaveMutableDrafts(userSid, drafts);
        return saved;
    }

    public bool DeleteDraft(string userSid, string clientDraftId)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(userSid);
        if (string.IsNullOrWhiteSpace(clientDraftId))
        {
            return false;
        }

        var drafts = LoadMutableDrafts(userSid);
        var removed = drafts.RemoveAll(d =>
            string.Equals(d.ClientDraftId, clientDraftId.Trim(), StringComparison.OrdinalIgnoreCase));

        if (removed == 0)
        {
            return false;
        }

        SaveMutableDrafts(userSid, drafts);
        return true;
    }

    public void Clear(string userSid) =>
        DpapiStorageHelper.DeleteQuietly(GetStoreFilePath(userSid));

    public async Task<SupportDraftSyncResult> SyncPendingDraftsAsync(
        string userSid,
        HiveApiClient apiClient,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(userSid);
        ArgumentNullException.ThrowIfNull(apiClient);

        var drafts = LoadMutableDrafts(userSid);
        if (drafts.Count == 0)
        {
            return new SupportDraftSyncResult(
                SyncedCount: 0,
                FailedCount: 0,
                RemainingCount: 0,
                StoppedDueToOffline: false,
                CreatedTickets: [],
                SummaryMessage: "No pending offline support drafts to sync.");
        }

        var remaining = new List<PendingSupportDraft>();
        var created = new List<SupportTicketDto>();
        var syncedCount = 0;
        var failedCount = 0;
        var stoppedOffline = false;

        for (var i = 0; i < drafts.Count; i++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var draft = drafts[i];
            var payload = string.IsNullOrWhiteSpace(draft.Request.ClientDraftId)
                ? draft.Request with { ClientDraftId = draft.ClientDraftId }
                : draft.Request;

            var result = await apiClient.CreateSupportTicketAsync(payload, cancellationToken).ConfigureAwait(false);
            if (result.IsSuccess && result.Value is not null)
            {
                syncedCount++;
                created.Add(result.Value);
                continue;
            }

            if (result.ErrorKind == ApiErrorKind.Offline)
            {
                stoppedOffline = true;
                failedCount++;
                remaining.Add(draft with
                {
                    AttemptCount = draft.AttemptCount + 1,
                    LastSyncError = result.ErrorMessage ?? "Server unreachable."
                });

                // Keep remaining queued drafts untouched when offline.
                for (var j = i + 1; j < drafts.Count; j++)
                {
                    remaining.Add(drafts[j]);
                }

                break;
            }

            failedCount++;
            remaining.Add(draft with
            {
                AttemptCount = draft.AttemptCount + 1,
                LastSyncError = result.ErrorMessage ?? "Sync rejected by server."
            });
        }

        SaveMutableDrafts(userSid, remaining);

        var summary = stoppedOffline
            ? $"Synced {syncedCount} draft(s); paused because server is offline ({remaining.Count} remaining)."
            : failedCount == 0
                ? $"Synced {syncedCount} pending support draft(s)."
                : $"Synced {syncedCount} draft(s); {failedCount} draft(s) could not be submitted ({remaining.Count} remaining).";

        return new SupportDraftSyncResult(
            SyncedCount: syncedCount,
            FailedCount: failedCount,
            RemainingCount: remaining.Count,
            StoppedDueToOffline: stoppedOffline,
            CreatedTickets: created,
            SummaryMessage: summary);
    }

    private List<PendingSupportDraft> LoadMutableDrafts(string userSid)
    {
        var loaded = DpapiStorageHelper.LoadProtectedJson<SupportDraftQueueFile>(GetStoreFilePath(userSid));
        return loaded?.Drafts is null ? [] : [.. loaded.Drafts];
    }

    private void SaveMutableDrafts(string userSid, List<PendingSupportDraft> drafts)
    {
        var filePath = GetStoreFilePath(userSid);
        if (drafts.Count == 0)
        {
            DpapiStorageHelper.DeleteQuietly(filePath);
            return;
        }

        DpapiStorageHelper.SaveProtectedJson(filePath, new SupportDraftQueueFile(drafts));
    }
}
