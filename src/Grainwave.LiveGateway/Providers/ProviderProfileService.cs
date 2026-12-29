// SPDX-License-Identifier: AGPL-3.0-or-later
using System.Collections.Concurrent;
using System.Net;
using Grainwave.LiveGateway.Backends;
using Grainwave.LiveGateway.Provisioning;
using Grainwave.LiveGateway.Storage;

namespace Grainwave.LiveGateway.Providers;

/// <summary>
/// Creates, reuses, synchronizes, and empties Dispatcharr channel profiles for effective
/// provider lists. Never deletes any profile and never mutates any profile whose name does
/// not start with <see cref="ProfileNamePrefix"/>.
/// </summary>
public sealed class ProviderProfileService(
    IDispatcharrClient client,
    IChannelStreamIndex streamIndex,
    IProviderCopyStore copyStore,
    ILogger<ProviderProfileService> logger) : IProviderProfileService
{
    public const string ProfileNamePrefix = "Grainwave providers: ";
    internal const int MaxBatchSize = 500;
    internal const int MaxInvalidChannelRetries = 5;

    private readonly IDispatcharrClient _client =
        client ?? throw new ArgumentNullException(nameof(client));
    private readonly IChannelStreamIndex _streamIndex =
        streamIndex ?? throw new ArgumentNullException(nameof(streamIndex));
    private readonly IProviderCopyStore _copyStore =
        copyStore ?? throw new ArgumentNullException(nameof(copyStore));
    private readonly ILogger<ProviderProfileService> _logger =
        logger ?? throw new ArgumentNullException(nameof(logger));

    private readonly ConcurrentDictionary<ProfileLockKey, LockEntry> _locks = new();

    public static string FormatProfileName(ProviderList list)
    {
        ArgumentNullException.ThrowIfNull(list);
        if (list.AllowsNothing || list.Count == 0)
        {
            throw new ArgumentException("Cannot format a profile name for a deny-all or empty provider list.", nameof(list));
        }

        return ProfileNamePrefix + string.Join(" > ", list.Ids);
    }

    public static bool IsManagedProfileName(string? name) =>
        !string.IsNullOrEmpty(name)
        && name.StartsWith(ProfileNamePrefix, StringComparison.Ordinal);

    public async Task<int> EnsureProfileAsync(
        DispatcharrBackendConfig backend,
        ProviderList list,
        CancellationToken cancellationToken = default)
    {
        var result = await SyncMembershipAsync(backend, list, cancellationToken);
        return result.ProfileId;
    }

    public async Task<ProviderProfileSyncResult> SyncMembershipAsync(
        DispatcharrBackendConfig backend,
        ProviderList list,
        CancellationToken cancellationToken = default)
    {
        var profileName = GetProfileNameOrThrow(backend, list);
        await using var profileLock = await AcquireLockAsync(
            new ProfileLockKey(backend.Id, profileName),
            cancellationToken);

        var snapshot = await GetUsableSnapshotOrThrowAsync(backend, cancellationToken);
        var activeCopies = await _copyStore.ListActiveProviderCopiesAsync(backend.Id, cancellationToken);
        var copyIndex = ProviderCopyIndex.Create(activeCopies);
        var desiredIds = ProviderChannelResolver.GetAllowedUpstreamChannelIds(
            backend.Providers,
            list,
            snapshot,
            copyIndex);

        var (profile, created) = await FindOrCreateProfileAsync(backend, profileName, cancellationToken);
        ThrowIfNotManaged(backend, profile);

        var currentIds = new HashSet<int>(profile.ChannelIds);
        var toDisable = new List<int>();
        foreach (var id in currentIds)
        {
            if (id > 0 && !desiredIds.Contains(id))
            {
                toDisable.Add(id);
            }
        }

        var toEnable = new List<int>();
        foreach (var id in desiredIds)
        {
            if (id > 0 && !currentIds.Contains(id))
            {
                toEnable.Add(id);
            }
        }

        toDisable.Sort();
        toEnable.Sort();

        var removed = toDisable.Count > 0
            ? await ApplyMembershipBatchesAsync(backend, profile.Id, toDisable, enable: false, cancellationToken)
            : 0;
        var added = toEnable.Count > 0
            ? await ApplyMembershipBatchesAsync(backend, profile.Id, toEnable, enable: true, cancellationToken)
            : 0;

        if (created || added > 0 || removed > 0)
        {
            _logger.LogInformation(
                "Synchronized Dispatcharr profile {ProfileId} ('{ProfileName}') on backend {BackendId}: created={Created}, added={Added}, removed={Removed}, desired={DesiredCount}",
                profile.Id,
                profileName,
                backend.Id,
                created,
                added,
                removed,
                desiredIds.Count);
        }

        return new ProviderProfileSyncResult(profile.Id, created, added, removed);
    }

    public async Task<ProviderProfileEnableResult> EnableCopiesAsync(
        DispatcharrBackendConfig backend,
        ProviderList list,
        IReadOnlyCollection<int> copyChannelIds,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(copyChannelIds);

        var profileName = GetProfileNameOrThrow(backend, list);
        await using var profileLock = await AcquireLockAsync(
            new ProfileLockKey(backend.Id, profileName),
            cancellationToken);

        var (profile, created) = await FindOrCreateProfileAsync(backend, profileName, cancellationToken);
        ThrowIfNotManaged(backend, profile);

        var enabled = new HashSet<int>(copyChannelIds);
        enabled.IntersectWith(profile.ChannelIds);
        var toEnable = copyChannelIds.Where(id => !enabled.Contains(id)).Distinct().Order().ToList();
        for (var offset = 0; offset < toEnable.Count; offset += MaxBatchSize)
        {
            // The batch call drops the ids Dispatcharr rejects, so what is left was applied.
            var batch = toEnable.GetRange(offset, Math.Min(MaxBatchSize, toEnable.Count - offset));
            await ApplySingleBatchWithRetryAsync(backend, profile.Id, batch, enable: true, cancellationToken);
            enabled.UnionWith(batch);
        }

        return new ProviderProfileEnableResult(profile.Id, created, enabled);
    }

    public Task<int> EmptyProfileAsync(
        DispatcharrBackendConfig backend,
        int profileId,
        CancellationToken cancellationToken = default) =>
        EmptyProfileCoreAsync(backend, profileId, isUnused: null, cancellationToken);

    public Task<int> EmptyProfileIfUnusedAsync(
        DispatcharrBackendConfig backend,
        int profileId,
        Func<CancellationToken, Task<bool>> isUnused,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(isUnused);
        return EmptyProfileCoreAsync(backend, profileId, isUnused, cancellationToken);
    }

    private async Task<int> EmptyProfileCoreAsync(
        DispatcharrBackendConfig backend,
        int profileId,
        Func<CancellationToken, Task<bool>>? isUnused,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(backend);
        if (profileId <= 0)
        {
            throw new ArgumentOutOfRangeException(nameof(profileId));
        }

        var target = await FindProfileByIdAsync(backend, profileId, cancellationToken);
        if (target is null)
        {
            return 0;
        }

        if (!IsManagedProfileName(target.Name))
        {
            throw new InvalidOperationException(
                $"Refusing to empty Dispatcharr profile {profileId} on backend '{backend.Id}' because its name does not start with '{ProfileNamePrefix}'.");
        }

        if (target.ChannelIds.Count == 0)
        {
            return 0;
        }

        var profileName = target.Name;
        await using var profileLock = await AcquireLockAsync(
            new ProfileLockKey(backend.Id, profileName),
            cancellationToken);

        if (isUnused is not null && !await isUnused(cancellationToken))
        {
            return 0;
        }

        // Read again under the lock: whoever held it may have changed the members.
        target = await FindProfileByIdAsync(backend, profileId, cancellationToken);
        if (target is null || !string.Equals(target.Name, profileName, StringComparison.Ordinal))
        {
            return 0;
        }

        var uniqueIds = new HashSet<int>(target.ChannelIds.Count);
        var toDisable = new List<int>(target.ChannelIds.Count);
        for (var i = 0; i < target.ChannelIds.Count; i++)
        {
            var id = target.ChannelIds[i];
            if (id > 0 && uniqueIds.Add(id))
            {
                toDisable.Add(id);
            }
        }

        if (toDisable.Count == 0)
        {
            return 0;
        }

        toDisable.Sort();
        var removed = await ApplyMembershipBatchesAsync(backend, target.Id, toDisable, enable: false, cancellationToken);

        _logger.LogInformation(
            "Emptied Dispatcharr profile {ProfileId} on backend {BackendId}: removed={Removed}",
            target.Id,
            backend.Id,
            removed);

        return removed;
    }

    private static string GetProfileNameOrThrow(DispatcharrBackendConfig backend, ProviderList list)
    {
        ArgumentNullException.ThrowIfNull(backend);
        ArgumentNullException.ThrowIfNull(list);

        if (backend.Providers is not { Count: > 0 })
        {
            throw new ProviderProfileUnavailableException(
                $"Backend '{backend.Id}' does not configure providers.");
        }

        if (list.AllowsNothing || list.Count == 0)
        {
            throw new ProviderProfileUnavailableException(
                $"Provider list for backend '{backend.Id}' is invalid or deny-all.");
        }

        return FormatProfileName(list);
    }

    private static void ThrowIfNotManaged(DispatcharrBackendConfig backend, DispatcharrChannelProfile profile)
    {
        if (!IsManagedProfileName(profile.Name))
        {
            throw new InvalidOperationException(
                $"Refusing to modify Dispatcharr profile {profile.Id} on backend '{backend.Id}' without prefix '{ProfileNamePrefix}'.");
        }
    }

    private async Task<DispatcharrChannelProfile?> FindProfileByIdAsync(
        DispatcharrBackendConfig backend,
        int profileId,
        CancellationToken cancellationToken)
    {
        var profiles = await _client.ListChannelProfilesAsync(backend, cancellationToken);
        return profiles.FirstOrDefault(profile => profile.Id == profileId);
    }

    private async Task<ChannelStreamIndexSnapshot> GetUsableSnapshotOrThrowAsync(
        DispatcharrBackendConfig backend,
        CancellationToken cancellationToken)
    {
        var snapshot = await _streamIndex.GetSnapshotAsync(backend.Id, cancellationToken);
        if (IsUsableSnapshot(snapshot))
        {
            return snapshot!;
        }

        var refresh = await _streamIndex.RefreshBackendAsync(backend.Id, cancellationToken);
        snapshot = refresh.Snapshot;
        if (IsUsableSnapshot(snapshot))
        {
            return snapshot!;
        }

        throw new ProviderProfileUnavailableException(
            $"Channel stream index snapshot is unavailable or empty for backend '{backend.Id}'.");
    }

    private static bool IsUsableSnapshot(ChannelStreamIndexSnapshot? snapshot) =>
        snapshot is not null && snapshot.Channels.Count > 0;

    private async Task<(DispatcharrChannelProfile Profile, bool Created)> FindOrCreateProfileAsync(
        DispatcharrBackendConfig backend,
        string profileName,
        CancellationToken cancellationToken)
    {
        var profiles = await _client.ListChannelProfilesAsync(backend, cancellationToken);
        var existing = SelectMatchingProfile(backend.Id, profileName, profiles);
        if (existing is not null)
        {
            return (existing, false);
        }

        try
        {
            var created = await _client.CreateEmptyChannelProfileAsync(backend, profileName, cancellationToken);
            return (created, true);
        }
        catch (DispatcharrClientException ex) when (ex.StatusCode is HttpStatusCode.BadRequest or HttpStatusCode.Conflict)
        {
            var retryProfiles = await _client.ListChannelProfilesAsync(backend, cancellationToken);
            var matched = SelectMatchingProfile(backend.Id, profileName, retryProfiles);
            if (matched is not null)
            {
                return (matched, false);
            }

            throw;
        }
    }

    private DispatcharrChannelProfile? SelectMatchingProfile(
        string backendId,
        string profileName,
        IReadOnlyList<DispatcharrChannelProfile> profiles)
    {
        DispatcharrChannelProfile? chosen = null;
        var matchCount = 0;

        for (var i = 0; i < profiles.Count; i++)
        {
            var candidate = profiles[i];
            if (!string.Equals(candidate.Name, profileName, StringComparison.Ordinal))
            {
                continue;
            }

            matchCount++;
            if (chosen is null || candidate.Id < chosen.Id)
            {
                chosen = candidate;
            }
        }

        if (matchCount > 1 && chosen is not null)
        {
            _logger.LogWarning(
                "Found {MatchCount} Dispatcharr profiles named '{ProfileName}' on backend {BackendId}; using lowest id {ProfileId}",
                matchCount,
                profileName,
                backendId,
                chosen.Id);
        }

        return chosen;
    }

    private async Task<int> ApplyMembershipBatchesAsync(
        DispatcharrBackendConfig backend,
        int profileId,
        List<int> channelIds,
        bool enable,
        CancellationToken cancellationToken)
    {
        var appliedCount = 0;
        for (var offset = 0; offset < channelIds.Count; offset += MaxBatchSize)
        {
            var count = Math.Min(MaxBatchSize, channelIds.Count - offset);
            var batch = channelIds.GetRange(offset, count);
            appliedCount += await ApplySingleBatchWithRetryAsync(
                backend,
                profileId,
                batch,
                enable,
                cancellationToken);
        }

        return appliedCount;
    }

    private async Task<int> ApplySingleBatchWithRetryAsync(
        DispatcharrBackendConfig backend,
        int profileId,
        List<int> batch,
        bool enable,
        CancellationToken cancellationToken)
    {
        var attempt = 0;
        while (batch.Count > 0)
        {
            var result = enable
                ? await _client.UpdateChannelProfileMembershipAsync(
                    backend,
                    profileId,
                    enableIds: batch,
                    disableIds: [],
                    cancellationToken)
                : await _client.UpdateChannelProfileMembershipAsync(
                    backend,
                    profileId,
                    enableIds: [],
                    disableIds: batch,
                    cancellationToken);

            if (result.Applied)
            {
                return batch.Count;
            }

            if (result.InvalidChannels.Count == 0)
            {
                throw new ProviderProfileUnavailableException(
                    $"Dispatcharr backend '{backend.Id}' rejected membership update for profile {profileId} without reporting invalid channels.");
            }

            var invalidSet = new HashSet<int>(result.InvalidChannels);
            var removed = batch.RemoveAll(invalidSet.Contains);
            if (removed == 0)
            {
                throw new ProviderProfileUnavailableException(
                    $"Dispatcharr backend '{backend.Id}' reported invalid channels not present in the membership batch for profile {profileId}.");
            }

            _logger.LogWarning(
                "Removed {InvalidCount} invalid channel(s) from membership batch for profile {ProfileId} on backend {BackendId} (enable={Enable}, attempt={Attempt})",
                removed,
                profileId,
                backend.Id,
                enable,
                attempt + 1);

            if (batch.Count == 0)
            {
                return 0;
            }

            if (attempt >= MaxInvalidChannelRetries)
            {
                throw new ProviderProfileUnavailableException(
                    $"Dispatcharr backend '{backend.Id}' rejected membership updates for profile {profileId} after {MaxInvalidChannelRetries} retries.");
            }

            attempt++;
        }

        return 0;
    }

    private async ValueTask<IAsyncDisposable> AcquireLockAsync(
        ProfileLockKey key,
        CancellationToken cancellationToken)
    {
        LockEntry entry;
        lock (_locks)
        {
            if (!_locks.TryGetValue(key, out entry!))
            {
                entry = new LockEntry();
                _locks[key] = entry;
            }

            entry.RefCount++;
        }

        try
        {
            await entry.Semaphore.WaitAsync(cancellationToken);
            return new LockReleaser(this, key, entry);
        }
        catch
        {
            ReleaseLockRef(key, entry, releaseSemaphore: false);
            throw;
        }
    }

    private void ReleaseLockRef(ProfileLockKey key, LockEntry entry, bool releaseSemaphore)
    {
        if (releaseSemaphore)
        {
            entry.Semaphore.Release();
        }

        lock (_locks)
        {
            entry.RefCount--;
            if (entry.RefCount == 0
                && _locks.TryGetValue(key, out var current)
                && ReferenceEquals(current, entry))
            {
                _locks.TryRemove(key, out _);
                entry.Semaphore.Dispose();
            }
        }
    }

    private readonly record struct ProfileLockKey(string BackendId, string ProfileName)
    {
        public bool Equals(ProfileLockKey other) =>
            string.Equals(BackendId, other.BackendId, StringComparison.Ordinal)
            && string.Equals(ProfileName, other.ProfileName, StringComparison.Ordinal);

        public override int GetHashCode()
        {
            var hash = new HashCode();
            hash.Add(BackendId, StringComparer.Ordinal);
            hash.Add(ProfileName, StringComparer.Ordinal);
            return hash.ToHashCode();
        }
    }

    private sealed class LockEntry
    {
        public SemaphoreSlim Semaphore { get; } = new(1, 1);
        public int RefCount { get; set; }
    }

    private sealed class LockReleaser(
        ProviderProfileService owner,
        ProfileLockKey key,
        LockEntry entry) : IAsyncDisposable
    {
        private int _disposed;

        public ValueTask DisposeAsync()
        {
            if (Interlocked.Exchange(ref _disposed, 1) == 0)
            {
                owner.ReleaseLockRef(key, entry, releaseSemaphore: true);
            }

            return ValueTask.CompletedTask;
        }
    }
}
