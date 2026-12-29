// SPDX-License-Identifier: AGPL-3.0-or-later
using System.Text.Json.Serialization;
using Grainwave.LiveGateway.Auth;
using Grainwave.LiveGateway.Backends;

namespace Grainwave.LiveGateway.Storage;

public sealed record StoredUserSummary(
    string SiloUserId,
    string Username,
    bool Enabled,
    string BackendId,
    int? DispatcharrUserId,
    string? DispatcharrUsername,
    bool HasCredentials,
    int StreamLimit,
    int RevocationEpoch,
    string CreatedAt,
    string UpdatedAt,
    string? GroupId = null,
    string? GroupName = null,
    int? GroupLimit = null,
    ProviderList? ProviderList = null,
    ProviderList? GroupProviderList = null,
    ProviderList? SyncedProviderList = null)
{
    public ProviderList? EffectiveProviderList => ProviderList ?? GroupProviderList;

    /// <summary>
    /// Whether Dispatcharr still has to be moved to the user's effective list.
    /// <see cref="SyncedProviderList"/> is <see cref="Backends.ProviderList.DenyAll"/> when what
    /// Dispatcharr has is unknown, which differs from every list that can be pushed. An unreadable
    /// effective list is never pending: Dispatcharr has no profile for it, and the gateway itself
    /// refuses every channel until an admin repairs the list.
    /// </summary>
    public bool SyncPending =>
        Enabled
        && HasCredentials
        && EffectiveProviderList is not { AllowsNothing: true }
        && !Equals(SyncedProviderList, EffectiveProviderList);
}

public sealed record StoredUserSecrets(
    string SiloUserId,
    int? DispatcharrUserId,
    string? DispatcharrUsername,
    string? ApiKey,
    string? XcPassword);

/// <param name="SyncedProviderList">
/// The list given to <c>EnsureUserAsync</c> for the account being stored, null for the backend's
/// default profile. Ignored when <paramref name="MetadataOnly"/> is set.
/// </param>
public sealed record UpsertEnabledUserCommand(
    string SiloUserId,
    string? Username,
    string BackendId,
    int StreamLimit,
    int DispatcharrUserId,
    string DispatcharrUsername,
    string? ApiKey,
    string? XcPassword,
    string Actor,
    IfMatchCondition? IfMatch = null,
    bool MetadataOnly = false,
    bool UpdateGroupId = false,
    string? GroupId = null,
    string? ReportedActor = null,
    string? AuditAction = null,
    bool InsertOnly = false,
    ProviderList? SyncedProviderList = null);

public sealed record DisableUserCommand(
    string SiloUserId,
    string? Username,
    string? BackendId,
    int? StreamLimit,
    string Actor,
    bool SkipPendingRevocation = false,
    IfMatchCondition? IfMatch = null,
    bool UpdateGroupId = false,
    string? GroupId = null,
    string? ReportedActor = null);

public sealed record SetUserGroupCommand(
    string SiloUserId,
    string? GroupId,
    string Actor,
    IfMatchCondition? IfMatch = null,
    string? ReportedActor = null);

public sealed record StreamGroupSummary(
    string Id,
    string Name,
    int StreamLimit,
    int MemberCount,
    int EnabledMemberCount,
    string CreatedAt,
    string UpdatedAt,
    [property: JsonIgnore] ProviderList? ProviderList = null);

public sealed record SetUserProviderListCommand(
    string SiloUserId,
    ProviderList? ProviderList,
    string Actor,
    IfMatchCondition? IfMatch = null,
    string? ReportedActor = null);

public sealed record SetUserProviderListResult(
    StoredUserSummary User,
    IReadOnlyList<string> AffectedUserIds);

public sealed record SetGroupProviderListCommand(
    string GroupId,
    ProviderList? ProviderList,
    string Actor,
    IfMatchCondition? IfMatch = null,
    string? ReportedActor = null);

public sealed record SetGroupProviderListResult(
    StreamGroupSummary Group,
    IReadOnlyList<string> AffectedUserIds);

public sealed record CreateStreamGroupCommand(
    string Name,
    int StreamLimit,
    string Actor,
    string? ReportedActor = null);

public sealed record UpdateStreamGroupCommand(
    string Id,
    string Name,
    int StreamLimit,
    string Actor,
    string? ReportedActor = null);

public sealed record GatewaySettings(
    bool AutoEnable,
    int DefaultStreamLimit,
    string? DefaultBackendId,
    string? DefaultGroupId,
    long AutoEnableAfterSiloUserId,
    string UpdatedAt);

public sealed record UpdateGatewaySettingsCommand(
    bool AutoEnable,
    int DefaultStreamLimit,
    string? DefaultBackendId,
    string? DefaultGroupId,
    long AutoEnableAfterSiloUserId,
    string Actor,
    string? ReportedActor = null);

public sealed record DisableUserResult(
    StoredUserSummary User,
    int? PreviousDispatcharrUserId,
    string? PreviousDispatcharrUsername,
    string? PreviousBackendId,
    bool WasEnabled);

public sealed record AuditEntry(
    long Id,
    string Ts,
    string Actor,
    string Action,
    string Target,
    string? ReportedActor = null);

public sealed record PendingBackendRevocation(
    string SiloUserId,
    string BackendId,
    int? DispatcharrUserId,
    string? DispatcharrUsername,
    string CreatedAt,
    string UpdatedAt);

/// <summary>
/// Allows <c>/livetv/api/v1/me</c> to fill in an admin-created user's blank username on
/// first authenticated use without modifying the minimal <see cref="IUserStore"/> contract.
/// </summary>
public interface IUserUsernameBackfill
{
    Task<bool> BackfillUsernameAsync(
        string siloUserId,
        string username,
        CancellationToken cancellationToken = default);
}

public sealed record UserFollow(
    string TeamKey,
    string League);

public sealed record UserReminder(
    string Kind,
    string RefId,
    string ChannelId,
    DateTimeOffset StartUtc,
    string Title);

public sealed record UserSyncCollection<T>(
    IReadOnlyList<T> Items,
    string ETag);

public enum UserSyncMutationStatus
{
    Succeeded,
    PreconditionFailed,
    LimitExceeded,
    NotFound,
}

public sealed record UserSyncMutationResult<T>(
    UserSyncMutationStatus Status,
    UserSyncCollection<T>? Collection);

/// <summary>
/// Strong-comparison <c>If-Match</c> precondition evaluated atomically inside a store
/// transaction before any per-user sync mutation commits.
/// </summary>
public sealed class IfMatchCondition
{
    public static readonly IfMatchCondition None = new(isRequired: false, isAny: false, tags: []);
    public static readonly IfMatchCondition Any = new(isRequired: true, isAny: true, tags: []);

    private readonly bool _isRequired;
    private readonly bool _isAny;
    private readonly IReadOnlyList<string> _tags;

    private IfMatchCondition(bool isRequired, bool isAny, IReadOnlyList<string> tags)
    {
        _isRequired = isRequired;
        _isAny = isAny;
        _tags = tags;
    }

    public static IfMatchCondition Exact(string eTag)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(eTag);
        return new(isRequired: true, isAny: false, tags: [eTag]);
    }

    public static IfMatchCondition FromStrongTags(IReadOnlyList<string> tags)
    {
        ArgumentNullException.ThrowIfNull(tags);
        return new(isRequired: true, isAny: false, tags: tags);
    }

    public bool IsRequired => _isRequired;

    public bool IsAny => _isAny;

    public bool Matches(string currentETag)
    {
        if (!_isRequired || _isAny)
        {
            return true;
        }

        for (var i = 0; i < _tags.Count; i++)
        {
            if (string.Equals(_tags[i], currentETag, StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
        }

        return false;
    }

    public bool MatchesExisting(string? currentETag)
    {
        if (!_isRequired)
        {
            return true;
        }

        if (currentETag is null)
        {
            return false;
        }

        return Matches(currentETag);
    }
}

/// <summary>
/// Read-only access to a Silo user's followed teams and leagues, consumed by the sports
/// schedule endpoint (task 29) and backed by the SQLite <c>follows</c> table.
/// </summary>
public interface IUserFollows
{
    Task<IReadOnlyList<UserFollow>> GetFollowsAsync(
        string siloUserId,
        CancellationToken cancellationToken = default);
}

/// <summary>
/// Per-user favorites, channel-order, follows, and reminders sync store with 500-item
/// caps and atomic <c>ETag</c>/<c>If-Match</c> concurrency control.
/// </summary>
public interface IUserSyncStore : IUserFollows
{
    Task<UserSyncCollection<string>> GetFavoritesAsync(
        string siloUserId,
        CancellationToken cancellationToken = default);

    Task<UserSyncMutationResult<string>> PutFavoritesAsync(
        string siloUserId,
        IReadOnlyList<string> channelIds,
        IfMatchCondition ifMatch,
        CancellationToken cancellationToken = default);

    Task<UserSyncMutationResult<string>> PutFavoritesAsync(
        string siloUserId,
        IReadOnlyList<string> channelIds,
        IfMatchCondition ifMatch,
        IReadOnlySet<int>? allowedChannelIds,
        CancellationToken cancellationToken = default);

    Task<UserSyncCollection<string>> GetChannelOrderAsync(
        string siloUserId,
        CancellationToken cancellationToken = default);

    Task<UserSyncMutationResult<string>> PutChannelOrderAsync(
        string siloUserId,
        IReadOnlyList<string> channelIds,
        IfMatchCondition ifMatch,
        CancellationToken cancellationToken = default);

    Task<UserSyncMutationResult<string>> PutChannelOrderAsync(
        string siloUserId,
        IReadOnlyList<string> channelIds,
        IfMatchCondition ifMatch,
        IReadOnlySet<int>? allowedChannelIds,
        CancellationToken cancellationToken = default);

    Task<UserSyncCollection<UserFollow>> GetFollowsCollectionAsync(
        string siloUserId,
        CancellationToken cancellationToken = default);

    Task<UserSyncMutationResult<UserFollow>> UpsertFollowAsync(
        string siloUserId,
        UserFollow follow,
        IfMatchCondition ifMatch,
        CancellationToken cancellationToken = default);

    Task<UserSyncMutationResult<UserFollow>> DeleteFollowAsync(
        string siloUserId,
        string teamKey,
        string league,
        IfMatchCondition ifMatch,
        CancellationToken cancellationToken = default);

    Task<UserSyncCollection<UserReminder>> GetRemindersAsync(
        string siloUserId,
        CancellationToken cancellationToken = default);

    Task<UserSyncMutationResult<UserReminder>> UpsertReminderAsync(
        string siloUserId,
        UserReminder reminder,
        IfMatchCondition ifMatch,
        CancellationToken cancellationToken = default);

    Task<UserSyncMutationResult<UserReminder>> DeleteReminderAsync(
        string siloUserId,
        string kind,
        string refId,
        IfMatchCondition ifMatch,
        CancellationToken cancellationToken = default);
}

public sealed class StorePreconditionFailedException()
    : InvalidOperationException("The stored row changed since the supplied If-Match precondition.");

public sealed class StoreUserAlreadyExistsException()
    : InvalidOperationException("A user row already exists for that Silo user id.");

public sealed class StoreGroupNotFoundException()
    : InvalidOperationException("The referenced stream group does not exist.");

public sealed class StoreGroupNameTakenException()
    : InvalidOperationException("A stream group with that name already exists.");

public sealed class StoreGroupInUseException()
    : InvalidOperationException("The stream group is still referenced by users or gateway settings.");

public sealed class StoreForeignKeyViolationException(string message, Exception innerException)
    : InvalidOperationException(message, innerException);

public interface IGatewayStore : IUserStore, IUserUsernameBackfill
{
    Task InitializeAsync(CancellationToken cancellationToken = default);

    Task<IReadOnlyList<StoredUserSummary>> ListUsersAsync(CancellationToken cancellationToken = default);

    Task<StoredUserSummary?> FindUserAsync(string siloUserId, CancellationToken cancellationToken = default);

    Task<StoredUserSecrets?> GetUserSecretsAsync(string siloUserId, CancellationToken cancellationToken = default);

    Task<StoredUserSummary> UpsertEnabledUserAsync(
        UpsertEnabledUserCommand command,
        CancellationToken cancellationToken = default);

    Task<DisableUserResult> DisableUserAsync(
        DisableUserCommand command,
        CancellationToken cancellationToken = default);

    Task<int?> GetRevocationEpochAsync(string siloUserId, CancellationToken cancellationToken = default);

    Task<IReadOnlyList<PendingBackendRevocation>> ListPendingBackendRevocationsAsync(
        string siloUserId,
        CancellationToken cancellationToken = default);

    Task RecordPendingBackendRevocationAsync(
        string siloUserId,
        string backendId,
        int? dispatcharrUserId,
        string? dispatcharrUsername,
        CancellationToken cancellationToken = default);

    Task ClearPendingBackendRevocationAsync(
        string siloUserId,
        string backendId,
        CancellationToken cancellationToken = default);

    Task<bool> HasPendingAuthRevocationAsync(
        string siloUserId,
        CancellationToken cancellationToken = default);

    Task RecordPendingAuthRevocationAsync(
        string siloUserId,
        string reason,
        CancellationToken cancellationToken = default);

    Task ClearPendingAuthRevocationAsync(
        string siloUserId,
        CancellationToken cancellationToken = default);

    Task RecordAuditAsync(
        string actor,
        string action,
        string target,
        CancellationToken cancellationToken = default);

    Task RecordAuditAsync(
        string actor,
        string action,
        string target,
        string? reportedActor,
        CancellationToken cancellationToken = default);

    Task<IReadOnlyList<AuditEntry>> ListAuditAsync(
        int limit = 100,
        CancellationToken cancellationToken = default);

    Task<StoredUserSummary?> SetUserGroupAsync(
        SetUserGroupCommand command,
        CancellationToken cancellationToken = default);

    Task<SetUserProviderListResult?> SetUserProviderListAsync(
        SetUserProviderListCommand command,
        CancellationToken cancellationToken = default);

    Task<SetGroupProviderListResult?> SetGroupProviderListAsync(
        SetGroupProviderListCommand command,
        CancellationToken cancellationToken = default);

    Task<IReadOnlyList<StreamGroupSummary>> ListGroupsAsync(
        CancellationToken cancellationToken = default);

    Task<StreamGroupSummary?> FindGroupAsync(
        string groupId,
        CancellationToken cancellationToken = default);

    Task<StreamGroupSummary> CreateGroupAsync(
        CreateStreamGroupCommand command,
        CancellationToken cancellationToken = default);

    Task<StreamGroupSummary?> UpdateGroupAsync(
        UpdateStreamGroupCommand command,
        CancellationToken cancellationToken = default);

    Task<bool> DeleteGroupAsync(
        string groupId,
        string actor,
        string? reportedActor = null,
        CancellationToken cancellationToken = default);

    Task<GatewaySettings> GetSettingsAsync(
        CancellationToken cancellationToken = default);

    Task<GatewaySettings> UpdateSettingsAsync(
        UpdateGatewaySettingsCommand command,
        CancellationToken cancellationToken = default);
}

public sealed record RecordingOwnerRecord(
    string RecordingKey,
    string BackendId,
    int DispatcharrRecordingId,
    string SiloUserId,
    DateTimeOffset? ProgrammeStart = null,
    DateTimeOffset? ProgrammeEnd = null,
    int? PadStartMinutes = null,
    int? PadEndMinutes = null,
    int? SourceChannelId = null);

public sealed record LimitedUserRecordingOwner(
    RecordingOwnerRecord Owner,
    string Username,
    ProviderList EffectiveProviderList);

/// <summary>
/// Per-user DVR recording ownership persisted in the SQLite <c>recordings_owner</c> table.
/// Every lookup is scoped to the caller's <c>silo_user_id</c> and <c>backend_id</c>.
/// </summary>
public interface IRecordingOwnerStore
{
    Task<IReadOnlyList<RecordingOwnerRecord>> ListUserRecordingsAsync(
        string siloUserId,
        string backendId,
        CancellationToken cancellationToken = default);

    Task<IReadOnlyList<LimitedUserRecordingOwner>> ListLimitedUserRecordingsForBackendAsync(
        string backendId,
        CancellationToken cancellationToken = default) =>
        Task.FromResult<IReadOnlyList<LimitedUserRecordingOwner>>([]);

    Task<RecordingOwnerRecord?> FindUserRecordingAsync(
        string recordingKey,
        string siloUserId,
        string backendId,
        CancellationToken cancellationToken = default);

    Task<RecordingOwnerRecord?> FindUserRecordingByDispatcharrIdAsync(
        int dispatcharrRecordingId,
        string siloUserId,
        string backendId,
        CancellationToken cancellationToken = default);

    Task AddRecordingOwnerAsync(
        string recordingKey,
        string backendId,
        string siloUserId,
        CancellationToken cancellationToken = default);

    Task AddRecordingOwnerAsync(
        string recordingKey,
        string backendId,
        string siloUserId,
        DateTimeOffset? programmeStart,
        DateTimeOffset? programmeEnd,
        int? padStartMinutes,
        int? padEndMinutes,
        CancellationToken cancellationToken = default) =>
        AddRecordingOwnerAsync(recordingKey, backendId, siloUserId, cancellationToken);

    Task AddRecordingOwnerAsync(
        string recordingKey,
        string backendId,
        string siloUserId,
        DateTimeOffset? programmeStart,
        DateTimeOffset? programmeEnd,
        int? padStartMinutes,
        int? padEndMinutes,
        int? sourceChannelId,
        CancellationToken cancellationToken = default) =>
        AddRecordingOwnerAsync(
            recordingKey,
            backendId,
            siloUserId,
            programmeStart,
            programmeEnd,
            padStartMinutes,
            padEndMinutes,
            cancellationToken);

    Task<bool> SetRecordingSourceChannelIdIfNullAsync(
        string recordingKey,
        string siloUserId,
        string backendId,
        int sourceChannelId,
        CancellationToken cancellationToken = default) =>
        Task.FromResult(false);

    Task<bool> DeleteRecordingOwnerAsync(
        string recordingKey,
        string siloUserId,
        string backendId,
        CancellationToken cancellationToken = default);
}

public sealed record StoredSportsTeam(
    string League,
    string EspnId,
    string DisplayName,
    string ShortDisplayName,
    string Abbreviation,
    string Location,
    string Nickname,
    string? Color,
    string? AltColor,
    string? Logo,
    DateTimeOffset FetchedAt);

public sealed record StoredSportsTeamCatalog(
    long Revision,
    IReadOnlyList<StoredSportsTeam> Teams);

public sealed record ReplaceLeagueTeamsResult(
    long Revision,
    bool Changed);

/// <summary>
/// Persists the ESPN sports team catalogue per league with a monotonic revision that only
/// advances when stored team content actually changes.
/// </summary>
public interface ISportsTeamStore
{
    Task<StoredSportsTeamCatalog> GetSportsTeamCatalogAsync(
        CancellationToken cancellationToken = default);

    Task<ReplaceLeagueTeamsResult> ReplaceLeagueTeamsAsync(
        string league,
        IReadOnlyList<StoredSportsTeam> teams,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Rewrites stored follows whose team key names a catalogue team to that team's ESPN id, once
    /// for each league the catalogue holds. Keys that match no team are kept.
    /// </summary>
    /// <returns>The number of follow rows rewritten or removed as duplicates.</returns>
    Task<int> MigrateFollowKeysAsync(CancellationToken cancellationToken = default);
}

public sealed record StoredSportsChannelOverrideDocument(
    string BackendId,
    long Revision,
    string DocumentJson,
    string UpdatedAt,
    string? UpdatedBy);

public sealed record ReplaceSportsChannelOverridesCommand(
    string BackendId,
    string DocumentJson,
    IfMatchCondition IfMatch,
    string Actor,
    string AuditSummary,
    string? ReportedActor = null);

public sealed record ReplaceSportsChannelOverridesResult(
    bool PreconditionFailed,
    long Revision,
    string DocumentJson);

/// <summary>
/// Persists per-backend sports channel override documents with monotonic revisions,
/// atomic <c>If-Match</c> checking, and audit logging.
/// </summary>
public interface ISportsChannelOverridePersistence
{
    Task<IReadOnlyList<StoredSportsChannelOverrideDocument>> ListSportsChannelOverrideDocumentsAsync(
        CancellationToken cancellationToken = default);

    Task<StoredSportsChannelOverrideDocument?> GetSportsChannelOverrideDocumentAsync(
        string backendId,
        CancellationToken cancellationToken = default);

    Task<ReplaceSportsChannelOverridesResult> ReplaceSportsChannelOverridesAsync(
        ReplaceSportsChannelOverridesCommand command,
        CancellationToken cancellationToken = default);
}

public sealed record ProviderCopyRecord(
    string BackendId,
    int SourceChannelId,
    string StreamKey,
    int CopyChannelId,
    string State,
    string UpdatedAt);

public enum InsertRetiredProviderCopyResult
{
    Inserted,
    KeyAlreadyRecorded,
    CopyIdAlreadyRecorded,
    KeyAndCopyIdAlreadyRecorded,
}

/// <summary>
/// Reads and updates <c>provider_copies</c> rows and queries enabled users' effective
/// provider lists per backend.
/// </summary>
public interface IProviderCopyStore
{
    Task<IReadOnlyList<ProviderCopyRecord>> ListActiveProviderCopiesAsync(
        string backendId,
        CancellationToken cancellationToken = default);

    Task<bool> HasEnabledUserWithProviderListAsync(
        string backendId,
        CancellationToken cancellationToken = default);

    Task<IReadOnlyList<ProviderCopyRecord>> ListProviderCopiesAsync(
        string backendId,
        CancellationToken cancellationToken = default) =>
        throw new NotSupportedException("Provider copy listing is not implemented by this store.");

    Task<ProviderCopyRecord> UpsertActiveProviderCopyAsync(
        string backendId,
        int sourceChannelId,
        string streamKey,
        int copyChannelId,
        CancellationToken cancellationToken = default) =>
        throw new NotSupportedException("Provider copy writes are not implemented by this store.");

    Task<InsertRetiredProviderCopyResult> InsertRetiredProviderCopyAsync(
        string backendId,
        int sourceChannelId,
        string streamKey,
        int copyChannelId,
        CancellationToken cancellationToken = default) =>
        throw new NotSupportedException("Provider copy writes are not implemented by this store.");

    Task<bool> RetireProviderCopyAsync(
        string backendId,
        int copyChannelId,
        CancellationToken cancellationToken = default) =>
        throw new NotSupportedException("Provider copy writes are not implemented by this store.");

    Task<bool> DeleteProviderCopyAsync(
        string backendId,
        int copyChannelId,
        CancellationToken cancellationToken = default) =>
        throw new NotSupportedException("Provider copy writes are not implemented by this store.");

    /// <summary>
    /// Changes the <c>stream_key</c> of a retired row in one step, keeping its state and
    /// <c>updated_at</c>. Returns false when the row is missing or active, or the key is taken.
    /// </summary>
    Task<bool> RekeyRetiredProviderCopyAsync(
        string backendId,
        int copyChannelId,
        string newStreamKey,
        CancellationToken cancellationToken = default) =>
        throw new NotSupportedException("Provider copy writes are not implemented by this store.");

    Task<IReadOnlyList<ProviderList>> ListEffectiveProviderListsAsync(
        string backendId,
        CancellationToken cancellationToken = default) =>
        throw new NotSupportedException("Effective provider list queries are not implemented by this store.");
}

/// <summary>
/// Tracks which effective provider list each user's Dispatcharr account was last moved to
/// (<c>users.synced_provider_list</c>). None of these change <c>updated_at</c>, so an admin's
/// <c>If-Match</c> stays valid while Dispatcharr catches up.
/// </summary>
public interface IUserProviderSyncStore
{
    /// <summary>
    /// Users of the backend with <see cref="StoredUserSummary.SyncPending"/> set. Users with a
    /// pending backend or auth revocation are left out: whoever finishes that provisions them again.
    /// </summary>
    Task<IReadOnlyList<StoredUserSummary>> ListUsersPendingProviderSyncAsync(
        string backendId,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Records the list that was pushed, not the current one, so that a change made in between
    /// stays pending. Returns false when the user is no longer on <paramref name="backendId"/>.
    /// </summary>
    Task<bool> SetSyncedProviderListAsync(
        string siloUserId,
        string backendId,
        ProviderList? pushedList,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Call before pushing a list that differs from the recorded one. The push may take effect
    /// although its answer is lost; with the old value kept, changing the list back would then
    /// look as if there were nothing to do.
    /// </summary>
    Task MarkUserProviderSyncUnknownAsync(
        string siloUserId,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Marks every enabled user of the backend whose effective list is
    /// <paramref name="effectiveList"/>. Returns how many there are.
    /// </summary>
    Task<int> MarkProviderListSyncUnknownAsync(
        string backendId,
        ProviderList effectiveList,
        CancellationToken cancellationToken = default);
}
