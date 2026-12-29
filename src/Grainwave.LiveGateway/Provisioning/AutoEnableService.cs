// SPDX-License-Identifier: AGPL-3.0-or-later
using System.Globalization;
using Grainwave.LiveGateway.Auth;
using Grainwave.LiveGateway.Backends;
using Grainwave.LiveGateway.Endpoints;
using Grainwave.LiveGateway.Providers;
using Grainwave.LiveGateway.Storage;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace Grainwave.LiveGateway.Provisioning;

public enum AutoEnableStatus
{
    NotEnabled,
    Enabled,
    BackendUnavailable,
}

public sealed record AutoEnableResult(AutoEnableStatus Status, LiveTvUser? User = null)
{
    private static readonly AutoEnableResult NotEnabledInstance = new(AutoEnableStatus.NotEnabled);
    private static readonly AutoEnableResult BackendUnavailableInstance = new(AutoEnableStatus.BackendUnavailable);

    public static AutoEnableResult NotEnabled() => NotEnabledInstance;

    public static AutoEnableResult BackendUnavailable() => BackendUnavailableInstance;

    public static AutoEnableResult Enabled(LiveTvUser user) =>
        new(AutoEnableStatus.Enabled, user);
}

public interface IAutoEnableService
{
    Task<AutoEnableResult> TryAutoEnableAsync(
        string siloUserId,
        string? username,
        CancellationToken cancellationToken = default);

    void InvalidateSettingsCache();
}

/// <summary>
/// Fail-closed no-op used when storage/provisioning is not registered (for example,
/// minimal auth-only test hosts).
/// </summary>
public sealed class NoOpAutoEnableService : IAutoEnableService
{
    public Task<AutoEnableResult> TryAutoEnableAsync(
        string siloUserId,
        string? username,
        CancellationToken cancellationToken = default) =>
        Task.FromResult(AutoEnableResult.NotEnabled());

    public void InvalidateSettingsCache()
    {
    }
}

/// <summary>
/// Provisions a brand-new Silo user on their first Live TV request when gateway
/// settings enable auto-provisioning and the numeric Silo user id exceeds the configured
/// cutoff. Existing rows (including disabled ones) are never modified or re-enabled.
/// </summary>
public sealed class AutoEnableService : IAutoEnableService, IDisposable
{
    public const string SystemActor = "system";
    public const string AuditAction = "user.auto_enable";
    public const int MaxNegativeCacheEntries = 4096;
    private const int MaxDefaultGroupLockAttempts = 3;

    public static readonly TimeSpan SettingsCacheDuration = TimeSpan.FromSeconds(30);
    public static readonly TimeSpan NegativeCacheDuration = TimeSpan.FromMinutes(5);
    public static readonly TimeSpan ProvisioningTimeout = TimeSpan.FromSeconds(30);

    private readonly IGatewayStore _store;
    private readonly IBackendRegistry _backendRegistry;
    private readonly IDispatcharrProvisioner _provisioner;
    private readonly UserAdminLockProvider _userLocks;
    private readonly TimeProvider _clock;
    private readonly ILogger<AutoEnableService> _logger;
    private readonly CancellationToken _applicationStopping;
    private readonly IProviderCopySync? _copySync;
    private readonly IProviderUserSync? _userSync;
    private readonly MemoryCache _negativeCache = new(new MemoryCacheOptions
    {
        SizeLimit = MaxNegativeCacheEntries,
    });

    private CachedSettings? _cachedSettings;
    private long _settingsVersion;

    public AutoEnableService(
        IGatewayStore store,
        IBackendRegistry backendRegistry,
        IDispatcharrProvisioner provisioner,
        UserAdminLockProvider userLocks,
        TimeProvider clock,
        ILogger<AutoEnableService> logger,
        IHostApplicationLifetime? applicationLifetime = null,
        IProviderCopySync? copySync = null,
        IProviderUserSync? userSync = null)
    {
        _store = store ?? throw new ArgumentNullException(nameof(store));
        _backendRegistry = backendRegistry ?? throw new ArgumentNullException(nameof(backendRegistry));
        _provisioner = provisioner ?? throw new ArgumentNullException(nameof(provisioner));
        _userLocks = userLocks ?? throw new ArgumentNullException(nameof(userLocks));
        _clock = clock ?? throw new ArgumentNullException(nameof(clock));
        _logger = logger ?? throw new ArgumentNullException(nameof(logger));
        _applicationStopping = applicationLifetime?.ApplicationStopping ?? CancellationToken.None;
        _copySync = copySync;
        _userSync = userSync;
    }

    public void InvalidateSettingsCache()
    {
        Interlocked.Increment(ref _settingsVersion);
        Volatile.Write(ref _cachedSettings, null);
    }

    public async Task<AutoEnableResult> TryAutoEnableAsync(
        string siloUserId,
        string? username,
        CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(siloUserId))
        {
            return AutoEnableResult.NotEnabled();
        }

        var settings = await GetSettingsCachedAsync(cancellationToken);
        if (!settings.AutoEnable)
        {
            return AutoEnableResult.NotEnabled();
        }

        var negativeKey = NegativeCacheKey(settings.AutoEnableAfterSiloUserId, siloUserId);
        if (IsNegativelyCached(negativeKey))
        {
            return AutoEnableResult.NotEnabled();
        }

        if (!TryParseEligibleUserId(siloUserId, settings.AutoEnableAfterSiloUserId, out var numericId))
        {
            StoreNegative(negativeKey);
            return AutoEnableResult.NotEnabled();
        }

        if (TryResolveDefaultBackend(settings, siloUserId) is null)
        {
            return AutoEnableResult.NotEnabled();
        }

        // Lock [defaultGroupId], [siloUserId] (groups before users) so a concurrent provider-list
        // change on the default group cannot race provisioning and commit a stale synced list.
        // Re-read settings inside the lock and retry briefly if the default group changed.
        IAsyncDisposable? lockScope = null;
        try
        {
            DispatcharrBackendConfig backend;
            StreamGroupSummary? defaultGroup;
            var lockedGroupId = settings.DefaultGroupId;

            for (var attempt = 0; ; attempt++)
            {
                lockScope = lockedGroupId is not null
                    ? await _userLocks.AcquireAsync([lockedGroupId], [siloUserId], cancellationToken)
                    : await _userLocks.AcquireAsync(siloUserId, cancellationToken);

                // Not from the cache: it can still hold the previous default group.
                settings = await _store.GetSettingsAsync(cancellationToken);
                if (!settings.AutoEnable)
                {
                    return AutoEnableResult.NotEnabled();
                }

                if (numericId <= settings.AutoEnableAfterSiloUserId)
                {
                    StoreNegative(NegativeCacheKey(settings.AutoEnableAfterSiloUserId, siloUserId));
                    return AutoEnableResult.NotEnabled();
                }

                var resolvedBackend = TryResolveDefaultBackend(settings, siloUserId);
                if (resolvedBackend is null)
                {
                    return AutoEnableResult.NotEnabled();
                }

                if (!string.Equals(lockedGroupId, settings.DefaultGroupId, StringComparison.Ordinal))
                {
                    if (attempt + 1 >= MaxDefaultGroupLockAttempts)
                    {
                        _logger.LogWarning(
                            "Auto-enable for Silo user {SiloUserId} could not stabilize default group lock after {Attempts} attempts",
                            siloUserId,
                            MaxDefaultGroupLockAttempts);
                        return AutoEnableResult.BackendUnavailable();
                    }

                    await lockScope.DisposeAsync();
                    lockScope = null;
                    lockedGroupId = settings.DefaultGroupId;
                    continue;
                }

                var existing = await _store.FindAsync(siloUserId, cancellationToken);
                if (existing is not null)
                {
                    return existing.Enabled
                        ? AutoEnableResult.Enabled(existing)
                        : AutoEnableResult.NotEnabled();
                }

                defaultGroup = null;
                if (settings.DefaultGroupId is not null)
                {
                    defaultGroup = await _store.FindGroupAsync(settings.DefaultGroupId, cancellationToken);
                    if (defaultGroup is null)
                    {
                        InvalidateSettingsCache();
                        settings = await _store.GetSettingsAsync(cancellationToken);
                        if (!settings.AutoEnable)
                        {
                            return AutoEnableResult.NotEnabled();
                        }

                        if (numericId <= settings.AutoEnableAfterSiloUserId)
                        {
                            StoreNegative(NegativeCacheKey(settings.AutoEnableAfterSiloUserId, siloUserId));
                            return AutoEnableResult.NotEnabled();
                        }

                        resolvedBackend = TryResolveDefaultBackend(settings, siloUserId);
                        if (resolvedBackend is null)
                        {
                            return AutoEnableResult.NotEnabled();
                        }

                        if (!string.Equals(lockedGroupId, settings.DefaultGroupId, StringComparison.Ordinal))
                        {
                            if (attempt + 1 >= MaxDefaultGroupLockAttempts)
                            {
                                return AutoEnableResult.BackendUnavailable();
                            }

                            await lockScope.DisposeAsync();
                            lockScope = null;
                            lockedGroupId = settings.DefaultGroupId;
                            continue;
                        }

                        if (settings.DefaultGroupId is not null)
                        {
                            defaultGroup = await _store.FindGroupAsync(settings.DefaultGroupId, cancellationToken);
                            if (defaultGroup is null)
                            {
                                return AutoEnableResult.BackendUnavailable();
                            }
                        }
                    }
                }

                backend = resolvedBackend;
                break;
            }

            var effectiveProviderList = ProviderList.ResolveEffective(
                userList: null,
                defaultGroup?.ProviderList);
            if (effectiveProviderList is not null && !ProviderListChangeCoordinator.HasProviders(backend, effectiveProviderList))
            {
                _logger.LogWarning(
                    "Auto-enable failed for Silo user {SiloUserId}: default group {GroupId} sets a provider list that backend {BackendId} does not know",
                    siloUserId,
                    settings.DefaultGroupId ?? "(none)",
                    backend.Id);
                return AutoEnableResult.BackendUnavailable();
            }

            // Once inside the lock and committed to provisioning, decouple remote work from
            // RequestAborted with a bounded timeout linked to host shutdown so client aborts
            // cannot interrupt CreateUser/GenerateApiKey or roll back a successful provision.
            cancellationToken.ThrowIfCancellationRequested();
            using var provisioningCts = CancellationTokenSource.CreateLinkedTokenSource(_applicationStopping);
            provisioningCts.CancelAfter(ProvisioningTimeout);
            var provisioningToken = provisioningCts.Token;

            // Drain any leftover pending revocations on other backends before provisioning
            // on the current backend so FindAsync won't permanently fail closed afterwards.
            Exception? preRevokeFailure;
            try
            {
                preRevokeFailure = await RevokePendingBackendsAsync(
                    siloUserId,
                    excludeBackendId: backend.Id,
                    _store,
                    _backendRegistry,
                    _provisioner,
                    _logger,
                    provisioningToken);
            }
            catch (OperationCanceledException) when (provisioningCts.IsCancellationRequested)
            {
                _logger.LogWarning(
                    "Auto-enable for Silo user {SiloUserId} canceled or timed out while draining pending revocations on other backends",
                    siloUserId);
                return AutoEnableResult.BackendUnavailable();
            }

            if (preRevokeFailure is not null)
            {
                _logger.LogWarning(
                    "Auto-enable failed for Silo user {SiloUserId}: draining pending revocation on another backend failed ({ErrorType})",
                    siloUserId,
                    preRevokeFailure.GetType().Name);
                return AutoEnableResult.BackendUnavailable();
            }

            var canRecordPreCallIntent = DispatcharrProvisioner.TryBuildGrainwaveUsername(
                siloUserId,
                out var deterministicUsername);
            var hadPriorPendingForTarget = false;
            if (canRecordPreCallIntent)
            {
                var priorPending = await _store.ListPendingBackendRevocationsAsync(siloUserId, CancellationToken.None);
                hadPriorPendingForTarget = priorPending.Any(p =>
                    string.Equals(p.BackendId, backend.Id, StringComparison.Ordinal));

                // Persist durable pre-call intent before any remote provisioning side effect
                // so client cancellation or process crash can still discover and revoke credentials.
                await _store.RecordPendingBackendRevocationAsync(
                    siloUserId,
                    backend.Id,
                    dispatcharrUserId: null,
                    deterministicUsername,
                    CancellationToken.None);
            }

            DispatcharrProvisionedAccount provisioned;
            try
            {
                provisioned = await _provisioner.EnsureUserAsync(
                    new DispatcharrEnsureUserRequest(
                        siloUserId,
                        string.IsNullOrWhiteSpace(username) ? string.Empty : username.Trim(),
                        settings.DefaultStreamLimit,
                        ExistingDispatcharrUserId: null,
                        ExistingDispatcharrUsername: null,
                        HasExistingCredentials: false,
                        EffectiveProviderList: effectiveProviderList),
                    backend,
                    provisioningToken);
            }
            catch (ProvisionerNotConfiguredException)
            {
                if (canRecordPreCallIntent && !hadPriorPendingForTarget)
                {
                    await _store.ClearPendingBackendRevocationAsync(
                        siloUserId,
                        backend.Id,
                        CancellationToken.None);
                }

                _logger.LogWarning(
                    "Auto-enable failed for Silo user {SiloUserId}: Dispatcharr provisioner is not configured",
                    siloUserId);
                return AutoEnableResult.BackendUnavailable();
            }
            catch (ProvisionerUnavailableException ex)
            {
                if (!ex.RemoteWriteAttempted)
                {
                    if (canRecordPreCallIntent && !hadPriorPendingForTarget)
                    {
                        await _store.ClearPendingBackendRevocationAsync(
                            siloUserId,
                            backend.Id,
                            CancellationToken.None);
                    }
                }
                else if (ex.PartialDispatcharrUserId is int partialDispatcharrUserId)
                {
                    await _store.RecordPendingBackendRevocationAsync(
                        siloUserId,
                        backend.Id,
                        partialDispatcharrUserId,
                        ex.PartialDispatcharrUsername ?? deterministicUsername,
                        CancellationToken.None);
                }

                _logger.LogWarning(
                    "Auto-enable failed for Silo user {SiloUserId} on backend {BackendId}: {ErrorType}",
                    siloUserId,
                    backend.Id,
                    ex.GetType().Name);
                return AutoEnableResult.BackendUnavailable();
            }
            catch (OperationCanceledException) when (provisioningCts.IsCancellationRequested)
            {
                // Keep the durable pre-call pending revocation record because remote writes
                // may have started before timeout or host shutdown.
                _logger.LogWarning(
                    "Auto-enable timed out or was canceled by host shutdown for Silo user {SiloUserId} on backend {BackendId}; keeping pending revocation record",
                    siloUserId,
                    backend.Id);
                return AutoEnableResult.BackendUnavailable();
            }

            UpsertEnabledUserCommand BuildUpsertCommand(string? groupId) =>
                new(
                    siloUserId,
                    username,
                    backend.Id,
                    settings.DefaultStreamLimit,
                    provisioned.DispatcharrUserId,
                    provisioned.DispatcharrUsername,
                    provisioned.ApiKey,
                    provisioned.XcPassword,
                    Actor: SystemActor,
                    UpdateGroupId: groupId is not null,
                    GroupId: groupId,
                    AuditAction: AuditAction,
                    InsertOnly: true,
                    SyncedProviderList: effectiveProviderList);

            StoredUserSummary created;
            try
            {
                // Record target credentials write-ahead so a crash or commit failure cannot orphan them.
                await _store.RecordPendingBackendRevocationAsync(
                    siloUserId,
                    backend.Id,
                    provisioned.DispatcharrUserId,
                    provisioned.DispatcharrUsername,
                    CancellationToken.None);

                try
                {
                    created = await _store.UpsertEnabledUserAsync(
                        BuildUpsertCommand(settings.DefaultGroupId),
                        CancellationToken.None);
                }
                catch (StoreGroupNotFoundException)
                {
                    InvalidateSettingsCache();
                    var refreshedSettings = await _store.GetSettingsAsync(CancellationToken.None);
                    if (!refreshedSettings.AutoEnable)
                    {
                        _logger.LogWarning(
                            "Auto-enable for Silo user {SiloUserId} aborted after default group {GroupId} disappeared because auto_enable was disabled; rolling back Dispatcharr user {DispatcharrUserId}",
                            siloUserId,
                            settings.DefaultGroupId ?? "(none)",
                            provisioned.DispatcharrUserId);
                        await TryRollbackProvisionedUserAsync(
                            _store,
                            _provisioner,
                            _logger,
                            siloUserId,
                            provisioned,
                            backend);
                        return AutoEnableResult.NotEnabled();
                    }

                    var refreshedGroup = refreshedSettings.DefaultGroupId is not null
                        ? await _store.FindGroupAsync(refreshedSettings.DefaultGroupId, CancellationToken.None)
                        : null;
                    if (refreshedSettings.DefaultGroupId is not null && refreshedGroup is null)
                    {
                        _logger.LogWarning(
                            "Auto-enable commit retry for Silo user {SiloUserId} failed because refreshed default group {GroupId} does not exist; rolling back Dispatcharr user {DispatcharrUserId}",
                            siloUserId,
                            refreshedSettings.DefaultGroupId,
                            provisioned.DispatcharrUserId);
                        await TryRollbackProvisionedUserAsync(
                            _store,
                            _provisioner,
                            _logger,
                            siloUserId,
                            provisioned,
                            backend);
                        return AutoEnableResult.BackendUnavailable();
                    }

                    var refreshedProviderList = ProviderList.ResolveEffective(
                        userList: null,
                        refreshedGroup?.ProviderList);
                    if (!Equals(refreshedProviderList, effectiveProviderList))
                    {
                        _logger.LogWarning(
                            "Default group changed provider list while auto-enabling Silo user {SiloUserId}; rolling back Dispatcharr user {DispatcharrUserId}",
                            siloUserId,
                            provisioned.DispatcharrUserId);
                        await TryRollbackProvisionedUserAsync(
                            _store,
                            _provisioner,
                            _logger,
                            siloUserId,
                            provisioned,
                            backend);
                        return AutoEnableResult.BackendUnavailable();
                    }

                    _logger.LogWarning(
                        "Default group {OldGroupId} disappeared while auto-enabling Silo user {SiloUserId}; retrying commit once with refreshed group {NewGroupId}",
                        settings.DefaultGroupId ?? "(none)",
                        siloUserId,
                        refreshedSettings.DefaultGroupId ?? "(none)");

                    try
                    {
                        created = await _store.UpsertEnabledUserAsync(
                            BuildUpsertCommand(refreshedSettings.DefaultGroupId),
                            CancellationToken.None);
                    }
                    catch (StoreGroupNotFoundException)
                    {
                        _logger.LogWarning(
                            "Auto-enable commit retry for Silo user {SiloUserId} failed because refreshed default group {GroupId} does not exist; rolling back Dispatcharr user {DispatcharrUserId}",
                            siloUserId,
                            refreshedSettings.DefaultGroupId ?? "(none)",
                            provisioned.DispatcharrUserId);
                        await TryRollbackProvisionedUserAsync(
                            _store,
                            _provisioner,
                            _logger,
                            siloUserId,
                            provisioned,
                            backend);
                        return AutoEnableResult.BackendUnavailable();
                    }
                }
            }
            catch (StoreUserAlreadyExistsException)
            {
                await TryRollbackProvisionedUserAsync(
                    _store,
                    _provisioner,
                    _logger,
                    siloUserId,
                    provisioned,
                    backend);

                var current = await _store.FindAsync(siloUserId, CancellationToken.None);
                return current is { Enabled: true }
                    ? AutoEnableResult.Enabled(current)
                    : AutoEnableResult.NotEnabled();
            }
            catch
            {
                await TryRollbackProvisionedUserAsync(
                    _store,
                    _provisioner,
                    _logger,
                    siloUserId,
                    provisioned,
                    backend);
                throw;
            }

            if (created.EffectiveProviderList is not null)
            {
                _copySync?.RequestSync(created.BackendId);
                _userSync?.RequestSync(created.BackendId);
            }

            _logger.LogInformation(
                "Auto-enabled Silo user {SiloUserId} on backend {BackendId} with streamLimit={StreamLimit} groupId={GroupId}",
                created.SiloUserId,
                created.BackendId,
                created.StreamLimit,
                created.GroupId ?? "(none)");

            // Read through the auth query (which checks pending_auth_revocations and
            // pending_backend_revocations) so the first request cannot disagree with later ones.
            var enabledUser = await _store.FindAsync(siloUserId, CancellationToken.None);
            return enabledUser is { Enabled: true }
                ? AutoEnableResult.Enabled(enabledUser)
                : AutoEnableResult.NotEnabled();
        }
        finally
        {
            if (lockScope is not null)
            {
                await lockScope.DisposeAsync();
            }
        }
    }

    internal static async Task<Exception?> RevokePendingBackendsAsync(
        string siloUserId,
        string? excludeBackendId,
        IGatewayStore store,
        IBackendRegistry backendRegistry,
        IDispatcharrProvisioner provisioner,
        ILogger logger,
        CancellationToken cancellationToken)
    {
        var pendingRevocations = await store.ListPendingBackendRevocationsAsync(siloUserId, cancellationToken);
        Exception? firstFailure = null;

        foreach (var pending in pendingRevocations)
        {
            if (excludeBackendId is not null
                && string.Equals(pending.BackendId, excludeBackendId, StringComparison.Ordinal))
            {
                continue;
            }

            var backend = backendRegistry.Find(pending.BackendId);
            if (backend is null)
            {
                logger.LogWarning(
                    "Pending revocation backend {BackendId} for user {SiloUserId} is no longer configured; retaining record without remote revocation",
                    pending.BackendId,
                    siloUserId);
                continue;
            }

            try
            {
                await provisioner.DisableUserAsync(
                    new DispatcharrDisableUserRequest(
                        siloUserId,
                        pending.DispatcharrUserId,
                        pending.DispatcharrUsername),
                    backend,
                    cancellationToken);

                await store.ClearPendingBackendRevocationAsync(
                    siloUserId,
                    pending.BackendId,
                    CancellationToken.None);
            }
            catch (Exception ex) when (ex is ProvisionerNotConfiguredException or ProvisionerUnavailableException)
            {
                firstFailure ??= ex;
            }
        }

        return firstFailure;
    }

    internal static async Task TryRollbackProvisionedUserAsync(
        IGatewayStore store,
        IDispatcharrProvisioner provisioner,
        ILogger logger,
        string siloUserId,
        DispatcharrProvisionedAccount provisioned,
        DispatcharrBackendConfig backend)
    {
        try
        {
            await provisioner.DisableUserAsync(
                new DispatcharrDisableUserRequest(
                    siloUserId,
                    provisioned.DispatcharrUserId,
                    provisioned.DispatcharrUsername),
                backend,
                CancellationToken.None);
        }
        catch (Exception ex) when (ex is ProvisionerUnavailableException or ProvisionerNotConfiguredException or OperationCanceledException)
        {
            logger.LogWarning(
                "Failed to roll back newly provisioned Dispatcharr user {DispatcharrUserId} on backend {BackendId} for user {SiloUserId}: {ErrorType}; keeping pending revocation record",
                provisioned.DispatcharrUserId,
                backend.Id,
                siloUserId,
                ex.GetType().Name);
            return;
        }

        try
        {
            await store.ClearPendingBackendRevocationAsync(
                siloUserId,
                backend.Id,
                CancellationToken.None);
        }
        catch (Exception ex)
        {
            logger.LogWarning(
                ex,
                "Rolled back Dispatcharr user {DispatcharrUserId} on backend {BackendId} for user {SiloUserId}, but failed to clear pending revocation record",
                provisioned.DispatcharrUserId,
                backend.Id,
                siloUserId);
        }
    }

    public void Dispose() => _negativeCache.Dispose();

    private async Task<GatewaySettings> GetSettingsCachedAsync(CancellationToken cancellationToken)
    {
        var cached = Volatile.Read(ref _cachedSettings);
        var now = _clock.GetUtcNow();
        if (cached is not null && now < cached.ExpiresAt)
        {
            return cached.Settings;
        }

        var versionBeforeRead = Interlocked.Read(ref _settingsVersion);
        var settings = await _store.GetSettingsAsync(cancellationToken);
        if (Interlocked.Read(ref _settingsVersion) == versionBeforeRead)
        {
            Volatile.Write(
                ref _cachedSettings,
                new CachedSettings(settings, _clock.GetUtcNow().Add(SettingsCacheDuration)));
        }

        return settings;
    }

    private DispatcharrBackendConfig? TryResolveDefaultBackend(
        GatewaySettings settings,
        string siloUserId)
    {
        if (string.IsNullOrWhiteSpace(settings.DefaultBackendId))
        {
            _logger.LogWarning(
                "Auto-enable skipped for Silo user {SiloUserId}: default_backend_id is not configured",
                siloUserId);
            return null;
        }

        var backend = _backendRegistry.Find(settings.DefaultBackendId);
        if (backend is null)
        {
            _logger.LogWarning(
                "Auto-enable skipped for Silo user {SiloUserId}: default_backend_id '{BackendId}' does not match any configured backend",
                siloUserId,
                settings.DefaultBackendId);
            return null;
        }

        return backend;
    }

    private static bool TryParseEligibleUserId(
        string siloUserId,
        long cutoff,
        out long numericId) =>
        long.TryParse(siloUserId, NumberStyles.None, CultureInfo.InvariantCulture, out numericId)
        && numericId > cutoff;

    private bool IsNegativelyCached(string key)
    {
        if (!_negativeCache.TryGetValue(key, out DateTimeOffset expiresAt))
        {
            return false;
        }

        if (_clock.GetUtcNow() >= expiresAt)
        {
            _negativeCache.Remove(key);
            return false;
        }

        return true;
    }

    private void StoreNegative(string key) =>
        _negativeCache.Set(
            key,
            _clock.GetUtcNow().Add(NegativeCacheDuration),
            new MemoryCacheEntryOptions
            {
                Size = 1,
                AbsoluteExpirationRelativeToNow = NegativeCacheDuration + TimeSpan.FromMinutes(1),
            });

    private static string NegativeCacheKey(long cutoff, string siloUserId) =>
        $"neg:{cutoff.ToString(CultureInfo.InvariantCulture)}:{siloUserId}";

    private sealed record CachedSettings(GatewaySettings Settings, DateTimeOffset ExpiresAt);
}
