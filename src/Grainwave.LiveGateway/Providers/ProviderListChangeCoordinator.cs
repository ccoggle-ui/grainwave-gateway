// SPDX-License-Identifier: AGPL-3.0-or-later
using Grainwave.LiveGateway.Backends;
using Grainwave.LiveGateway.Dvr;
using Grainwave.LiveGateway.Endpoints;
using Grainwave.LiveGateway.Provisioning;
using Grainwave.LiveGateway.Storage;
using Grainwave.LiveGateway.Streams;

namespace Grainwave.LiveGateway.Providers;

public enum ProviderListChangeStatus
{
    Ok,
    NotFound,

    /// <summary>A provider id is not configured on the backend it is needed on.</summary>
    Invalid,

    PreconditionFailed,

    /// <summary>Recordings stand in the way; see <see cref="ProviderListChangeResult{T}.Conflicts"/>.</summary>
    Conflict,

    /// <summary>The recordings could not be checked.</summary>
    Unavailable,
}

public sealed record ProviderListConflict(
    string SiloUserId,
    string Username,
    ConflictingRecordingSummary Recording);

/// <param name="Value">The user or group after the change. Set only with <see cref="ProviderListChangeStatus.Ok"/>.</param>
/// <param name="SyncPending">Dispatcharr is still being updated for at least one user.</param>
public sealed record ProviderListChangeResult<T>(
    ProviderListChangeStatus Status,
    T? Value,
    IReadOnlyList<ProviderListConflict> Conflicts,
    bool SyncPending = false)
    where T : class
{
    public static ProviderListChangeResult<T> Failed(
        ProviderListChangeStatus status,
        IReadOnlyList<ProviderListConflict>? conflicts = null) =>
        new(status, Value: null, conflicts ?? []);
}

/// <summary>
/// The one way to change which provider list a user has: through their own list, their group's
/// list, or their group. Nothing is changed unless the result is
/// <see cref="ProviderListChangeStatus.Ok"/>.
/// <para>
/// The store bumps the epoch in the transaction that changes the list, and streams read the
/// account again after registering. A stream therefore either registered in time to be cancelled
/// here or already sees the new list. Recordings are created under the user's lock, so none can
/// slip in between the check and the change. What Dispatcharr has to be told is recorded as the
/// difference between two columns, so a crash after the commit loses nothing.
/// </para>
/// </summary>
public sealed class ProviderListChangeCoordinator(
    IGatewayStore store,
    IBackendRegistry backendRegistry,
    UserAdminLockProvider locks,
    IProviderCopySync copySync,
    IProviderUserSync userSync,
    ProviderRecordingReconcileService recordingReconciler,
    ActiveStreamRegistry activeStreams,
    IServiceProvider services)
{
    // Silo gives a plugin page 10 seconds for the whole request, recording check included.
    private static readonly TimeSpan SyncTimeout = TimeSpan.FromSeconds(4);

    public async Task<ProviderListChangeResult<StoredUserSummary>> SetUserListAsync(
        SetUserProviderListCommand command,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(command);

        SetUserProviderListResult? changed;

        // A group's list cannot change meanwhile: that takes the locks of all its members.
        await using (await locks.AcquireAsync(command.SiloUserId, cancellationToken))
        {
            var user = await store.FindUserAsync(command.SiloUserId, cancellationToken);
            if (user is null)
            {
                return ProviderListChangeResult<StoredUserSummary>.Failed(ProviderListChangeStatus.NotFound);
            }

            if (command.IfMatch?.MatchesExisting(user.UpdatedAt) == false)
            {
                return ProviderListChangeResult<StoredUserSummary>.Failed(ProviderListChangeStatus.PreconditionFailed);
            }

            if (command.ProviderList is { } list
                && !(backendRegistry.Find(user.BackendId) is { } backend
                    ? HasProviders(backend, list)
                    : IsKnownSomewhere(list)))
            {
                return ProviderListChangeResult<StoredUserSummary>.Failed(ProviderListChangeStatus.Invalid);
            }

            var newList = ProviderList.ResolveEffective(command.ProviderList, user.GroupProviderList);
            var (status, conflicts) = await CheckAsync([(user, newList)], cancellationToken);
            if (status != ProviderListChangeStatus.Ok)
            {
                return ProviderListChangeResult<StoredUserSummary>.Failed(status, conflicts);
            }

            try
            {
                // Not cancellable: whether it was stored must be known to stop the streams.
                changed = await store.SetUserProviderListAsync(command, CancellationToken.None);
            }
            catch (StorePreconditionFailedException)
            {
                return ProviderListChangeResult<StoredUserSummary>.Failed(ProviderListChangeStatus.PreconditionFailed);
            }

            if (changed is null)
            {
                return ProviderListChangeResult<StoredUserSummary>.Failed(ProviderListChangeStatus.NotFound);
            }

            ApplyChange(changed.AffectedUserIds, [changed.User]);
        }

        return await FinishUserAsync(changed.User, changed.AffectedUserIds, cancellationToken);
    }

    public async Task<ProviderListChangeResult<StreamGroupSummary>> SetGroupListAsync(
        SetGroupProviderListCommand command,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(command);
        ArgumentException.ThrowIfNullOrWhiteSpace(command.GroupId);

        var groupId = command.GroupId.Trim();
        SetGroupProviderListResult? changed;

        var (scope, members) = await LockGroupAndMembersAsync(groupId, cancellationToken);
        await using (scope)
        {
            var group = await store.FindGroupAsync(groupId, cancellationToken);
            if (group is null)
            {
                return ProviderListChangeResult<StreamGroupSummary>.Failed(ProviderListChangeStatus.NotFound);
            }

            if (command.IfMatch?.MatchesExisting(group.UpdatedAt) == false)
            {
                return ProviderListChangeResult<StreamGroupSummary>.Failed(ProviderListChangeStatus.PreconditionFailed);
            }

            var changes = members
                .Select(user => (User: user, NewList: ProviderList.ResolveEffective(user.ProviderList, command.ProviderList)))
                .ToArray();
            if (command.ProviderList is { } list)
            {
                var settings = await store.GetSettingsAsync(cancellationToken);
                if (string.Equals(settings.DefaultGroupId, groupId, StringComparison.Ordinal)
                    && settings.DefaultBackendId is { } defaultBackendId
                    && backendRegistry.Find(defaultBackendId) is { } defaultBackend
                    && !HasProviders(defaultBackend, list))
                {
                    return ProviderListChangeResult<StreamGroupSummary>.Failed(ProviderListChangeStatus.Invalid);
                }

                if (!changes.Any(static change => IsAffected(change.User, change.NewList))
                    && !IsKnownSomewhere(list))
                {
                    return ProviderListChangeResult<StreamGroupSummary>.Failed(ProviderListChangeStatus.Invalid);
                }
            }

            var (status, conflicts) = await CheckAsync(changes, cancellationToken);
            if (status != ProviderListChangeStatus.Ok)
            {
                return ProviderListChangeResult<StreamGroupSummary>.Failed(status, conflicts);
            }

            try
            {
                changed = await store.SetGroupProviderListAsync(command, CancellationToken.None);
            }
            catch (StorePreconditionFailedException)
            {
                return ProviderListChangeResult<StreamGroupSummary>.Failed(ProviderListChangeStatus.PreconditionFailed);
            }

            if (changed is null)
            {
                return ProviderListChangeResult<StreamGroupSummary>.Failed(ProviderListChangeStatus.NotFound);
            }

            ApplyChange(changed.AffectedUserIds, members);
        }

        var synced = await userSync.SyncUsersAsync(changed.AffectedUserIds, SyncTimeout, cancellationToken);
        return new ProviderListChangeResult<StreamGroupSummary>(
            ProviderListChangeStatus.Ok,
            changed.Group,
            Conflicts: [],
            SyncPending: !synced);
    }

    /// <summary>
    /// Moves a user to another group, or to none. When that leaves the effective list as it was,
    /// nobody is stopped and Dispatcharr is not called.
    /// </summary>
    /// <exception cref="StoreGroupNotFoundException">The target group does not exist.</exception>
    public async Task<ProviderListChangeResult<StoredUserSummary>> SetUserGroupAsync(
        SetUserGroupCommand command,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(command);
        ArgumentException.ThrowIfNullOrWhiteSpace(command.SiloUserId);

        var targetGroupId = string.IsNullOrWhiteSpace(command.GroupId) ? null : command.GroupId.Trim();
        StoredUserSummary? updated;
        IReadOnlyList<string> affectedUserIds;

        // The target group is locked because this user is not yet among the members that a change
        // of its list would lock.
        await using (await locks.AcquireAsync(
            targetGroupId is null ? [] : [targetGroupId],
            [command.SiloUserId],
            cancellationToken))
        {
            var user = await store.FindUserAsync(command.SiloUserId, cancellationToken);
            if (user is null)
            {
                return ProviderListChangeResult<StoredUserSummary>.Failed(ProviderListChangeStatus.NotFound);
            }

            if (command.IfMatch?.MatchesExisting(user.UpdatedAt) == false)
            {
                return ProviderListChangeResult<StoredUserSummary>.Failed(ProviderListChangeStatus.PreconditionFailed);
            }

            var targetGroup = targetGroupId is null
                ? null
                : await store.FindGroupAsync(targetGroupId, cancellationToken) ?? throw new StoreGroupNotFoundException();
            var newList = ProviderList.ResolveEffective(user.ProviderList, targetGroup?.ProviderList);
            var (status, conflicts) = await CheckAsync([(user, newList)], cancellationToken);
            if (status != ProviderListChangeStatus.Ok)
            {
                return ProviderListChangeResult<StoredUserSummary>.Failed(status, conflicts);
            }

            try
            {
                updated = await store.SetUserGroupAsync(command, CancellationToken.None);
            }
            catch (StorePreconditionFailedException)
            {
                return ProviderListChangeResult<StoredUserSummary>.Failed(ProviderListChangeStatus.PreconditionFailed);
            }

            if (updated is null)
            {
                return ProviderListChangeResult<StoredUserSummary>.Failed(ProviderListChangeStatus.NotFound);
            }

            affectedUserIds = Equals(user.EffectiveProviderList, updated.EffectiveProviderList)
                ? []
                : [updated.SiloUserId];
            ApplyChange(affectedUserIds, [updated]);
        }

        return await FinishUserAsync(updated, affectedUserIds, cancellationToken);
    }

    /// <summary>
    /// Deletes an empty group. The database refuses to delete one with members, so no user's list
    /// can change here; the lock keeps the group from going while its list is being changed.
    /// </summary>
    /// <returns>False when the group does not exist.</returns>
    /// <exception cref="StoreGroupInUseException">The group has members or is the default group.</exception>
    public async Task<bool> DeleteGroupAsync(
        string groupId,
        string actor,
        string? reportedActor = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(groupId);

        await using var groupLock = await locks.AcquireAsync([groupId.Trim()], [], cancellationToken);
        return await store.DeleteGroupAsync(groupId, actor, reportedActor, cancellationToken);
    }

    /// <summary>
    /// Whether the users can be moved to the given effective lists: every list must be known on
    /// the user's backend, and no recording may stand in the way. Users who are disabled or keep
    /// their list are passed over. The caller holds the locks of all of them.
    /// </summary>
    public Task<(ProviderListChangeStatus Status, IReadOnlyList<ProviderListConflict> Conflicts)> CheckAsync(
        IReadOnlyCollection<(StoredUserSummary User, ProviderList? NewList)> changes,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(changes);

        // Recordings on a copy go on working for a user who may watch everything, so only new
        // lists need a look.
        var limited = new List<(string SiloUserId, string Username, string BackendId, ProviderList NewList)>();
        foreach (var (user, newList) in changes)
        {
            if (newList is null || !IsAffected(user, newList))
            {
                continue;
            }

            limited.Add((user.SiloUserId, user.Username, user.BackendId, newList));
        }

        return CheckLimitedUsersAsync(limited, cancellationToken);
    }

    /// <summary>
    /// Checks an enable, group change, or backend switch for one user before any mutation.
    /// The caller holds the user's lock (and target group's lock when setting a group).
    /// </summary>
    public Task<(ProviderListChangeStatus Status, IReadOnlyList<ProviderListConflict> Conflicts)> CheckUserEnableAsync(
        StoredUserSummary? existing,
        string siloUserId,
        string username,
        string targetBackendId,
        ProviderList? newList,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(siloUserId);
        ArgumentException.ThrowIfNullOrWhiteSpace(targetBackendId);

        if (newList is null)
        {
            return Task.FromResult<(ProviderListChangeStatus, IReadOnlyList<ProviderListConflict>)>(
                (ProviderListChangeStatus.Ok, []));
        }

        var isEnabling = existing is null or { Enabled: false };
        var isBackendSwitch = existing is not null
            && !string.IsNullOrWhiteSpace(existing.BackendId)
            && !string.Equals(existing.BackendId, targetBackendId, StringComparison.Ordinal);
        var listChanged = existing is not null
            && !Equals(existing.EffectiveProviderList, newList);

        if (!isEnabling && !isBackendSwitch && !listChanged)
        {
            return Task.FromResult<(ProviderListChangeStatus, IReadOnlyList<ProviderListConflict>)>(
                (ProviderListChangeStatus.Ok, []));
        }

        return CheckLimitedUsersAsync([(siloUserId, username, targetBackendId, newList)], cancellationToken);
    }

    /// <summary>
    /// Stops an affected user's streams and schedules provider sync work after a user update
    /// commits. Call while still holding the user's lock.
    /// </summary>
    public void ApplyUserUpdate(
        StoredUserSummary updated,
        bool cancelStreams,
        string? previousBackendId = null,
        bool listInvolved = false)
    {
        ArgumentNullException.ThrowIfNull(updated);

        if (cancelStreams)
        {
            activeStreams.CancelUser(updated.SiloUserId);
        }

        if (!listInvolved)
        {
            return;
        }

        if (updated.Enabled)
        {
            copySync.RequestSync(updated.BackendId);
            userSync.RequestSync(updated.BackendId);
            recordingReconciler.RequestReconcile(updated.BackendId);
        }

        if (!string.IsNullOrWhiteSpace(previousBackendId)
            && !string.Equals(previousBackendId, updated.BackendId, StringComparison.Ordinal))
        {
            copySync.RequestSync(previousBackendId);
        }
    }

    /// <summary>
    /// Waits briefly for Dispatcharr profile sync when a user update left the user pending.
    /// Must be called after releasing the user's lock.
    /// </summary>
    public async Task<StoredUserSummary> WaitForUserSyncAsync(
        StoredUserSummary user,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(user);

        if (user.SyncPending
            && await userSync.SyncUsersAsync([user.SiloUserId], SyncTimeout, cancellationToken))
        {
            return user with { SyncedProviderList = user.EffectiveProviderList };
        }

        return user;
    }

    public static bool HasProviders(DispatcharrBackendConfig backend, ProviderList list) =>
        !list.AllowsNothing
        && backend.Providers is { } providers
        && list.Ids.All(id => providers.Any(provider => string.Equals(provider.Id, id, StringComparison.Ordinal)));

    private async Task<(ProviderListChangeStatus Status, IReadOnlyList<ProviderListConflict> Conflicts)> CheckLimitedUsersAsync(
        IReadOnlyList<(string SiloUserId, string Username, string BackendId, ProviderList NewList)> limited,
        CancellationToken cancellationToken)
    {
        if (limited.Count == 0)
        {
            return (ProviderListChangeStatus.Ok, []);
        }

        foreach (var (_, _, backendId, newList) in limited)
        {
            if (backendRegistry.Find(backendId) is not { } backend || !HasProviders(backend, newList))
            {
                return (ProviderListChangeStatus.Invalid, []);
            }
        }

        // Resolved on first use: building DvrService loads the stream signing key.
        var recordingCheck = services.GetRequiredService<IProviderListRecordingCheck>();
        var conflicts = new List<ProviderListConflict>();
        foreach (var (siloUserId, username, backendId, newList) in limited)
        {
            var result = await recordingCheck.FindConflictingRecordingsForProviderListAsync(
                siloUserId,
                backendId,
                newList,
                cancellationToken);
            if (result.IsUnavailable)
            {
                return (ProviderListChangeStatus.Unavailable, []);
            }

            conflicts.AddRange(result.Recordings.Select(
                recording => new ProviderListConflict(siloUserId, username, recording)));
        }

        return (conflicts.Count == 0 ? ProviderListChangeStatus.Ok : ProviderListChangeStatus.Conflict, conflicts);
    }

    private async Task<(IAsyncDisposable Scope, IReadOnlyList<StoredUserSummary> Members)> LockGroupAndMembersAsync(
        string groupId,
        CancellationToken cancellationToken)
    {
        var members = await ListMembersAsync(groupId, cancellationToken);
        while (true)
        {
            var lockedIds = members.Select(static user => user.SiloUserId).ToHashSet(StringComparer.Ordinal);
            var scope = await locks.AcquireAsync([groupId], lockedIds, cancellationToken);
            try
            {
                // Someone may have joined while waiting for the locks. Users who left do no harm.
                members = await ListMembersAsync(groupId, cancellationToken);
                if (members.All(user => lockedIds.Contains(user.SiloUserId)))
                {
                    return (scope, members);
                }
            }
            catch
            {
                await scope.DisposeAsync();
                throw;
            }

            await scope.DisposeAsync();
        }
    }

    private async Task<IReadOnlyList<StoredUserSummary>> ListMembersAsync(
        string groupId,
        CancellationToken cancellationToken) =>
        (await store.ListUsersAsync(cancellationToken))
            .Where(user => string.Equals(user.GroupId, groupId, StringComparison.Ordinal))
            .ToList();

    /// <summary>
    /// Stops the affected users and has their copies, profiles and scheduled recordings follow.
    /// All of that waits for the locks held here, which are released right after.
    /// </summary>
    private void ApplyChange(IReadOnlyList<string> affectedUserIds, IReadOnlyList<StoredUserSummary> users)
    {
        foreach (var siloUserId in affectedUserIds)
        {
            activeStreams.CancelUser(siloUserId);
        }

        var backendIds = users
            .Where(user => user.Enabled && affectedUserIds.Contains(user.SiloUserId, StringComparer.Ordinal))
            .Select(static user => user.BackendId)
            .Distinct(StringComparer.Ordinal);
        foreach (var backendId in backendIds)
        {
            copySync.RequestSync(backendId);
            userSync.RequestSync(backendId);
            recordingReconciler.RequestReconcile(backendId);
        }
    }

    private async Task<ProviderListChangeResult<StoredUserSummary>> FinishUserAsync(
        StoredUserSummary user,
        IReadOnlyList<string> affectedUserIds,
        CancellationToken cancellationToken)
    {
        if (affectedUserIds.Count > 0
            && await userSync.SyncUsersAsync(affectedUserIds, SyncTimeout, cancellationToken))
        {
            user = user with { SyncedProviderList = user.EffectiveProviderList };
        }

        return new ProviderListChangeResult<StoredUserSummary>(
            ProviderListChangeStatus.Ok,
            user,
            Conflicts: [],
            user.SyncPending);
    }

    private static bool IsAffected(StoredUserSummary user, ProviderList? newList) =>
        user.Enabled && !Equals(user.EffectiveProviderList, newList);

    /// <summary>One backend must know all of the ids; a list spread over two could never be used.</summary>
    private bool IsKnownSomewhere(ProviderList list) =>
        backendRegistry.GetAll().Any(backend => HasProviders(backend, list));
}
