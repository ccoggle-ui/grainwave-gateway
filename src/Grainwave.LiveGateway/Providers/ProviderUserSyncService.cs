// SPDX-License-Identifier: AGPL-3.0-or-later
using System.Collections.Frozen;
using Grainwave.LiveGateway.Backends;
using Grainwave.LiveGateway.Endpoints;
using Grainwave.LiveGateway.Provisioning;
using Grainwave.LiveGateway.Storage;

namespace Grainwave.LiveGateway.Providers;

/// <summary>
/// Moves Dispatcharr accounts to the channel profile of their user's effective provider list.
/// The gateway enforces a list itself as soon as it is stored, so nobody is held up meanwhile.
/// </summary>
public interface IProviderUserSync
{
    /// <summary>Asks for a run on <paramref name="backendId"/>. Requests made during a run are combined into one more.</summary>
    void RequestSync(string backendId);

    /// <summary>
    /// Asks for a run and waits until none of the users is pending any more. Returns false when
    /// <paramref name="timeout"/> passes first; the work then goes on in the background. Do not
    /// call this while holding a <see cref="UserAdminLockProvider"/> lock of any of these users:
    /// the run needs it.
    /// </summary>
    Task<bool> SyncUsersAsync(
        IReadOnlyCollection<string> siloUserIds,
        TimeSpan timeout,
        CancellationToken cancellationToken = default);
}

/// <summary>
/// Works through the users with <see cref="StoredUserSummary.SyncPending"/> set, one run per
/// backend at a time. What is left to do is always read from the database, so a stop at any point
/// is made up for by the next run. When nobody is pending a run is a single local query.
/// </summary>
public sealed class ProviderUserSyncService : BackgroundService, IProviderUserSync
{
    private const int MaxConsecutiveFailures = 3;

    private static readonly TimeSpan TimerInterval = TimeSpan.FromMinutes(1);

    /// <summary>The least time before a user is tried again, by the number of failures so far.</summary>
    private static readonly TimeSpan[] BackoffDelays =
    [
        TimeSpan.FromMinutes(1),
        TimeSpan.FromMinutes(2),
        TimeSpan.FromMinutes(5),
        TimeSpan.FromMinutes(10),
    ];

    private readonly IGatewayStore _store;
    private readonly IUserProviderSyncStore _syncStore;
    private readonly IProviderCopyStore _copyStore;
    private readonly IDispatcharrProvisioner _provisioner;
    private readonly IProviderCopySync _copySync;
    private readonly UserAdminLockProvider _userLocks;
    private readonly TimeProvider _clock;
    private readonly ILogger<ProviderUserSyncService> _logger;
    private readonly FrozenDictionary<string, BackendState> _backends;

    private TaskCompletionSource _progress = NewSignal();
    private ITimer? _timer;
    private int _subscribed;

    public ProviderUserSyncService(
        IBackendRegistry backendRegistry,
        IGatewayStore store,
        IUserProviderSyncStore syncStore,
        IProviderCopyStore copyStore,
        IDispatcharrProvisioner provisioner,
        IProviderCopySync copySync,
        UserAdminLockProvider userLocks,
        TimeProvider clock,
        ILogger<ProviderUserSyncService> logger)
    {
        ArgumentNullException.ThrowIfNull(backendRegistry);
        _store = store ?? throw new ArgumentNullException(nameof(store));
        _syncStore = syncStore ?? throw new ArgumentNullException(nameof(syncStore));
        _copyStore = copyStore ?? throw new ArgumentNullException(nameof(copyStore));
        _provisioner = provisioner ?? throw new ArgumentNullException(nameof(provisioner));
        _copySync = copySync ?? throw new ArgumentNullException(nameof(copySync));
        _userLocks = userLocks ?? throw new ArgumentNullException(nameof(userLocks));
        _clock = clock ?? throw new ArgumentNullException(nameof(clock));
        _logger = logger ?? throw new ArgumentNullException(nameof(logger));

        // Backends without providers stay in: a user whose list was removed may still be pending.
        _backends = backendRegistry.GetAll().ToFrozenDictionary(
            static backend => backend.Id,
            static backend => new BackendState(backend),
            StringComparer.Ordinal);
    }

    public void RequestSync(string backendId)
    {
        if (!string.IsNullOrWhiteSpace(backendId) && _backends.TryGetValue(backendId, out var state))
        {
            RequestRun(state);
        }
    }

    public async Task<bool> SyncUsersAsync(
        IReadOnlyCollection<string> siloUserIds,
        TimeSpan timeout,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(siloUserIds);

        using var deadline = new CancellationTokenSource(timeout, _clock);
        using var waitToken = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, deadline.Token);
        IReadOnlyCollection<string> waitingFor = siloUserIds;
        var requested = false;
        while (true)
        {
            // Taken before reading, so progress made in between is not missed.
            var progress = Volatile.Read(ref _progress).Task;
            var pending = new List<StoredUserSummary>();
            foreach (var siloUserId in waitingFor)
            {
                if (await _store.FindUserAsync(siloUserId, cancellationToken) is { SyncPending: true } user)
                {
                    pending.Add(user);
                }
            }

            if (pending.Count == 0)
            {
                return true;
            }

            waitingFor = pending.ConvertAll(static user => user.SiloUserId);
            if (!requested)
            {
                requested = true;
                RetryNow(pending);
            }

            try
            {
                await progress.WaitAsync(waitToken.Token);
            }
            catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
            {
                return false;
            }
        }
    }

    public override Task StartAsync(CancellationToken cancellationToken)
    {
        if (Interlocked.Exchange(ref _subscribed, 1) == 0)
        {
            _copySync.ListProfileChanged += OnListProfileChanged;
            _timer = _clock.CreateTimer(
                _ =>
                {
                    foreach (var state in _backends.Values)
                    {
                        RequestRun(state);
                    }
                },
                state: null,
                TimerInterval,
                TimerInterval);
        }

        return base.StartAsync(cancellationToken);
    }

    public override async Task StopAsync(CancellationToken cancellationToken)
    {
        if (Interlocked.Exchange(ref _subscribed, 0) != 0)
        {
            _copySync.ListProfileChanged -= OnListProfileChanged;
            _timer?.Dispose();
        }

        await base.StopAsync(cancellationToken);
    }

    /// <summary>Completes when no run is going on or due on <paramref name="backendId"/>.</summary>
    internal Task WaitUntilIdleAsync(string backendId, CancellationToken cancellationToken = default)
    {
        var state = _backends[backendId];
        lock (state.Gate)
        {
            if (!state.Running && !state.RunRequested)
            {
                return Task.CompletedTask;
            }

            state.IdleWaiter ??= NewSignal();
            return state.IdleWaiter.Task.WaitAsync(cancellationToken);
        }
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        try
        {
            await Task.WhenAll(_backends.Values.Select(state => RunBackendLoopAsync(state, stoppingToken)));
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
        {
            // Normal shutdown.
        }
    }

    private async Task RunBackendLoopAsync(BackendState state, CancellationToken stoppingToken)
    {
        while (true)
        {
            stoppingToken.ThrowIfCancellationRequested();

            TaskCompletionSource? waiter = null;
            TaskCompletionSource? idleToNotify = null;
            lock (state.Gate)
            {
                state.Running = state.RunRequested;
                state.RunRequested = false;
                if (!state.Running)
                {
                    waiter = NewSignal();
                    state.Waiter = waiter;
                    idleToNotify = state.IdleWaiter;
                    state.IdleWaiter = null;
                }
            }

            idleToNotify?.TrySetResult();
            if (waiter is not null)
            {
                await waiter.Task.WaitAsync(stoppingToken);
                continue;
            }

            try
            {
                await SyncBackendAsync(state, stoppingToken);
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception ex)
            {
                _logger.LogError(
                    ex,
                    "Unexpected error while moving users to their provider lists on backend {BackendId}",
                    state.Backend.Id);
            }

            SignalProgress();
        }
    }

    private async Task SyncBackendAsync(BackendState state, CancellationToken cancellationToken)
    {
        await MarkChangedProfilesAsync(state, cancellationToken);

        var pending = await _syncStore.ListUsersPendingProviderSyncAsync(state.Backend.Id, cancellationToken);
        ForgetFinishedUsers(state, pending);
        var failuresInARow = 0;
        foreach (var user in pending)
        {
            if (IsHeldBack(state, user.SiloUserId))
            {
                continue;
            }

            try
            {
                if (await SyncUserAsync(state.Backend, user.SiloUserId, cancellationToken))
                {
                    // The list may have been changed during the push without a request for a run.
                    RequestRun(state);
                }

                failuresInARow = 0;
                SignalProgress();
            }
            catch (Exception ex) when (!(ex is OperationCanceledException && cancellationToken.IsCancellationRequested))
            {
                RecordFailure(state, user.SiloUserId, ex);

                // Dispatcharr is probably down. The users not reached are tried at the next tick.
                if (++failuresInARow >= MaxConsecutiveFailures)
                {
                    return;
                }
            }
        }
    }

    /// <summary>
    /// Makes the users of every list whose profile was replaced pending again. The first run does
    /// so for all lists: a replacement that was not recorded before the gateway stopped would
    /// otherwise leave users without a profile, which Dispatcharr takes as access to everything.
    /// Users who turn out to be on the right profile cost a read each.
    /// </summary>
    private async Task MarkChangedProfilesAsync(BackendState state, CancellationToken cancellationToken)
    {
        if (!state.AllListsChecked)
        {
            var lists = await _copyStore.ListEffectiveProviderListsAsync(state.Backend.Id, cancellationToken);
            lock (state.Gate)
            {
                state.ChangedLists.UnionWith(lists);
            }

            state.AllListsChecked = true;
        }

        ProviderList[] changed;
        lock (state.Gate)
        {
            changed = [.. state.ChangedLists];
            state.ChangedLists.Clear();
        }

        try
        {
            foreach (var list in changed)
            {
                await _syncStore.MarkProviderListSyncUnknownAsync(state.Backend.Id, list, cancellationToken);
            }
        }
        catch
        {
            lock (state.Gate)
            {
                state.ChangedLists.UnionWith(changed);
            }

            throw;
        }
    }

    /// <summary>Returns false when there turned out to be nothing to do for this user.</summary>
    private async Task<bool> SyncUserAsync(
        DispatcharrBackendConfig backend,
        string siloUserId,
        CancellationToken cancellationToken)
    {
        await using var userLock = await _userLocks.AcquireAsync(siloUserId, cancellationToken);

        var user = await _store.FindUserAsync(siloUserId, cancellationToken);
        if (user is not { SyncPending: true }
            || !string.Equals(user.BackendId, backend.Id, StringComparison.Ordinal)
            || await _store.HasPendingAuthRevocationAsync(siloUserId, cancellationToken)
            || (await _store.ListPendingBackendRevocationsAsync(siloUserId, cancellationToken)).Count > 0)
        {
            return false;
        }

        var list = user.EffectiveProviderList;
        if (user.SyncedProviderList is not { AllowsNothing: true })
        {
            await _syncStore.MarkUserProviderSyncUnknownAsync(siloUserId, cancellationToken);
        }

        await _provisioner.EnsureUserAsync(
            new DispatcharrEnsureUserRequest(
                user.SiloUserId,
                user.Username,
                user.StreamLimit,
                user.DispatcharrUserId,
                user.DispatcharrUsername,
                HasExistingCredentials: true,
                EffectiveProviderList: list,
                KeepCredentials: true),
            backend,
            cancellationToken);

        return await _syncStore.SetSyncedProviderListAsync(siloUserId, backend.Id, list, cancellationToken);
    }

    private bool IsHeldBack(BackendState state, string siloUserId)
    {
        lock (state.Gate)
        {
            return state.Failures.TryGetValue(siloUserId, out var failure) && failure.RetryAt > _clock.GetUtcNow();
        }
    }

    private void RecordFailure(BackendState state, string siloUserId, Exception ex)
    {
        DateTimeOffset retryAt;
        lock (state.Gate)
        {
            var count = state.Failures.TryGetValue(siloUserId, out var failure) ? failure.Count : 0;
            retryAt = _clock.GetUtcNow() + BackoffDelays[Math.Min(count, BackoffDelays.Length - 1)];
            state.Failures[siloUserId] = new Failure(count + 1, retryAt);
        }

        if (ex is ProvisionerUnavailableException or ProvisionerNotConfiguredException)
        {
            // Messages of client errors can contain server addresses.
            _logger.LogWarning(
                "Could not move user {SiloUserId} on backend {BackendId} to their provider list: {Reason}; trying again after {RetryAt:O}",
                siloUserId,
                state.Backend.Id,
                ex.InnerException?.GetType().Name ?? ex.Message,
                retryAt);
        }
        else
        {
            _logger.LogError(
                ex,
                "Unexpected error while moving user {SiloUserId} on backend {BackendId} to their provider list; trying again after {RetryAt:O}",
                siloUserId,
                state.Backend.Id,
                retryAt);
        }
    }

    private static void ForgetFinishedUsers(BackendState state, IReadOnlyList<StoredUserSummary> pending)
    {
        lock (state.Gate)
        {
            if (state.Failures.Count > 0)
            {
                var pendingIds = pending.Select(static user => user.SiloUserId).ToHashSet(StringComparer.Ordinal);
                foreach (var siloUserId in state.Failures.Keys.Where(id => !pendingIds.Contains(id)).ToArray())
                {
                    state.Failures.Remove(siloUserId);
                }
            }
        }
    }

    private void RetryNow(List<StoredUserSummary> users)
    {
        foreach (var group in users.GroupBy(static user => user.BackendId, StringComparer.Ordinal))
        {
            if (_backends.TryGetValue(group.Key, out var state))
            {
                lock (state.Gate)
                {
                    foreach (var user in group)
                    {
                        state.Failures.Remove(user.SiloUserId);
                    }
                }

                RequestRun(state);
            }
        }
    }

    private void OnListProfileChanged(object? sender, ProviderListProfileChangedEventArgs args)
    {
        if (_backends.TryGetValue(args.BackendId, out var state))
        {
            lock (state.Gate)
            {
                state.ChangedLists.Add(args.List);
            }

            RequestRun(state);
        }
    }

    private static void RequestRun(BackendState state)
    {
        TaskCompletionSource? toWake;
        lock (state.Gate)
        {
            state.RunRequested = true;
            toWake = state.Waiter;
            state.Waiter = null;
        }

        toWake?.TrySetResult();
    }

    private void SignalProgress() => Interlocked.Exchange(ref _progress, NewSignal()).TrySetResult();

    private static TaskCompletionSource NewSignal() => new(TaskCreationOptions.RunContinuationsAsynchronously);

    private readonly record struct Failure(int Count, DateTimeOffset RetryAt);

    private sealed class BackendState(DispatcharrBackendConfig backend)
    {
        public DispatcharrBackendConfig Backend { get; } = backend;

        // Used by the run only.
        public bool AllListsChecked;

        // Guarded by Gate. A run is requested from the start so that startup counts as a trigger.
        public readonly object Gate = new();
        public bool RunRequested = true;
        public bool Running;
        public TaskCompletionSource? Waiter;
        public TaskCompletionSource? IdleWaiter;
        public readonly HashSet<ProviderList> ChangedLists = [];
        public readonly Dictionary<string, Failure> Failures = new(StringComparer.Ordinal);
    }
}
