// SPDX-License-Identifier: AGPL-3.0-or-later
using System.Collections.Immutable;
using System.Text.Json;
using Grainwave.LiveGateway.Auth;
using Grainwave.LiveGateway.Backends;
using Grainwave.LiveGateway.Provisioning;
using Grainwave.LiveGateway.Streams;

namespace Grainwave.LiveGateway.Providers;

/// <summary>
/// Sweeps live source-channel stream registrations after every channel stream index refresh
/// attempt and cancels any limited user's source stream whose channel gained a disallowed
/// provider or became a Teamarr (7000-7999) channel. Registrations on copies are never
/// cancelled because copies hold only allowed streams and are never edited in place.
/// </summary>
public sealed class ProviderStreamSweepService : BackgroundService
{
    private readonly IChannelStreamIndex _streamIndex;
    private readonly IBackendRegistry _backendRegistry;
    private readonly IDispatcharrClient _dispatcharrClient;
    private readonly IUserStore _userStore;
    private readonly ActiveStreamRegistry? _activeStreams;
    private readonly ILogger<ProviderStreamSweepService> _logger;

    private readonly object _signalGate = new();
    private readonly Queue<string> _pendingBackends = new();
    private readonly HashSet<string> _pendingSet = new(StringComparer.Ordinal);
    private TaskCompletionSource? _waiter;
    private TaskCompletionSource? _idleWaiter;
    private bool _sweeping;
    private bool _stopped;
    private int _subscribed;

    public ProviderStreamSweepService(
        IChannelStreamIndex streamIndex,
        IBackendRegistry backendRegistry,
        IDispatcharrClient dispatcharrClient,
        IUserStore userStore,
        ILogger<ProviderStreamSweepService> logger,
        ActiveStreamRegistry? activeStreams = null)
    {
        _streamIndex = streamIndex ?? throw new ArgumentNullException(nameof(streamIndex));
        _backendRegistry = backendRegistry ?? throw new ArgumentNullException(nameof(backendRegistry));
        _dispatcharrClient = dispatcharrClient ?? throw new ArgumentNullException(nameof(dispatcharrClient));
        _userStore = userStore ?? throw new ArgumentNullException(nameof(userStore));
        _logger = logger ?? throw new ArgumentNullException(nameof(logger));
        _activeStreams = activeStreams;
    }

    public override Task StartAsync(CancellationToken cancellationToken)
    {
        if (_activeStreams is not null && Interlocked.Exchange(ref _subscribed, 1) == 0)
        {
            _streamIndex.RefreshCompleted += OnRefreshCompleted;
        }

        return base.StartAsync(cancellationToken);
    }

    public override async Task StopAsync(CancellationToken cancellationToken)
    {
        Unsubscribe();
        SignalStop();
        await base.StopAsync(cancellationToken);
    }

    internal Task WaitUntilIdleAsync(CancellationToken cancellationToken = default)
    {
        TaskCompletionSource waiter;
        lock (_signalGate)
        {
            if (_stopped || (!_sweeping && _pendingBackends.Count == 0))
            {
                return Task.CompletedTask;
            }

            waiter = _idleWaiter ??= new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        }

        return waiter.Task.WaitAsync(cancellationToken);
    }

    /// <summary>
    /// Evaluates every live source-channel stream registration on <paramref name="backendId"/>
    /// (both slotted and unslotted) and cancels those whose source channel is no longer safe
    /// for the user's current effective provider list.
    /// </summary>
    public async Task<int> SweepBackendAsync(
        string backendId,
        CancellationToken cancellationToken = default)
    {
        if (_activeStreams is null || string.IsNullOrWhiteSpace(backendId))
        {
            return 0;
        }

        // Snapshot candidates under the registry lock, then do all I/O without holding it.
        var candidates = _activeStreams.SnapshotSourceStreamCandidates(backendId);
        if (candidates.Count == 0)
        {
            return 0;
        }

        // Read each user's current effective list once per sweep; skip users without a list.
        var userLists = new Dictionary<string, ProviderList?>(StringComparer.Ordinal);
        List<(LiveStreamChannelCandidate Candidate, ProviderList EffectiveList)>? limitedCandidates = null;

        for (var i = 0; i < candidates.Count; i++)
        {
            var candidate = candidates[i];
            if (!userLists.TryGetValue(candidate.SiloUserId, out var effectiveList))
            {
                try
                {
                    var user = await _userStore.FindAsync(candidate.SiloUserId, cancellationToken);
                    effectiveList = user?.EffectiveProviderList;
                }
                catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
                {
                    throw;
                }
                catch (Exception ex)
                {
                    _logger.LogWarning(
                        "Provider stream sweep could not read user {SiloUserId} on backend {BackendId}; leaving stream active: {ErrorType}",
                        candidate.SiloUserId,
                        backendId,
                        ex.GetType().Name);
                    effectiveList = null;
                }

                userLists[candidate.SiloUserId] = effectiveList;
            }

            if (effectiveList is null)
            {
                continue;
            }

            limitedCandidates ??= [];
            limitedCandidates.Add((candidate, effectiveList));
        }

        if (limitedCandidates is null)
        {
            return 0;
        }

        var backend = _backendRegistry.Find(backendId);
        var snapshot = _streamIndex.GetSnapshot(backendId);
        var usableSnapshot = snapshot is { Stale: false } ? snapshot : null;
        var failClosedOnUnavailable = backend is null || snapshot is null;

        Dictionary<int, FreshChannelLookup>? freshReads = null;
        var cancelledCount = 0;

        for (var i = 0; i < limitedCandidates.Count; i++)
        {
            var (candidate, effectiveList) = limitedCandidates[i];
            ChannelStreamsEntry? entry = null;
            var channelDeleted = false;
            var unavailableFailClosed = false;

            if (usableSnapshot is not null
                && usableSnapshot.Channels.TryGetValue(candidate.SourceChannelId, out var snapshotEntry))
            {
                entry = snapshotEntry;
            }
            else
            {
                freshReads ??= new Dictionary<int, FreshChannelLookup>();
                if (!freshReads.TryGetValue(candidate.SourceChannelId, out var lookup))
                {
                    lookup = await ReadFreshChannelAsync(
                        backend,
                        backendId,
                        candidate.SourceChannelId,
                        failClosedOnUnavailable,
                        cancellationToken);
                    freshReads[candidate.SourceChannelId] = lookup;
                }

                if (lookup.Unavailable)
                {
                    if (!failClosedOnUnavailable)
                    {
                        continue;
                    }

                    unavailableFailClosed = true;
                }
                else if (lookup.Entry is null)
                {
                    channelDeleted = true;
                }
                else
                {
                    entry = lookup.Entry;
                }
            }

            var shouldCancel = unavailableFailClosed
                || channelDeleted
                || ProviderChannelResolver.IsTeamarrChannelNumber(entry!.ChannelNumber)
                || ProviderChannelResolver.HasDisallowedStream(effectiveList, backend?.Providers, entry);

            if (!shouldCancel)
            {
                continue;
            }

            if (_activeStreams.TryCancelConnection(
                    candidate.SiloUserId,
                    candidate.ConnectionId,
                    candidate.UpstreamChannelId))
            {
                cancelledCount++;
                _logger.LogInformation(
                    "Cancelled live stream for user {SiloUserId} on backend {BackendId} channel {ChannelId} after provider sweep",
                    candidate.SiloUserId,
                    backendId,
                    candidate.SourceChannelId);
            }
        }

        return cancelledCount;
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        if (_activeStreams is null)
        {
            return;
        }

        try
        {
            while (!stoppingToken.IsCancellationRequested)
            {
                string? backendId;
                TaskCompletionSource? waiter = null;
                TaskCompletionSource? idleToNotify = null;

                lock (_signalGate)
                {
                    if (_stopped)
                    {
                        break;
                    }

                    if (_pendingBackends.Count > 0)
                    {
                        backendId = _pendingBackends.Dequeue();
                        _pendingSet.Remove(backendId);
                        _sweeping = true;
                    }
                    else
                    {
                        backendId = null;
                        _sweeping = false;
                        idleToNotify = _idleWaiter;
                        _idleWaiter = null;
                        waiter = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                        _waiter = waiter;
                    }
                }

                idleToNotify?.TrySetResult();

                if (backendId is null)
                {
                    try
                    {
                        await waiter!.Task.WaitAsync(stoppingToken);
                    }
                    catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
                    {
                        break;
                    }

                    continue;
                }

                try
                {
                    await SweepBackendAsync(backendId, stoppingToken);
                }
                catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
                {
                    break;
                }
                catch (Exception ex)
                {
                    _logger.LogError(
                        ex,
                        "Unexpected error during provider stream sweep for backend {BackendId}",
                        backendId);
                }
            }
        }
        finally
        {
            Unsubscribe();
            SignalStop();
        }
    }

    private async Task<FreshChannelLookup> ReadFreshChannelAsync(
        DispatcharrBackendConfig? backend,
        string backendId,
        int sourceChannelId,
        bool failClosedOnUnavailable,
        CancellationToken cancellationToken)
    {
        if (backend is null)
        {
            _logger.LogWarning(
                "Provider stream sweep could not read channel {ChannelId} because backend {BackendId} is not configured; cancelling limited source streams",
                sourceChannelId,
                backendId);
            return FreshChannelLookup.NotAvailable;
        }

        try
        {
            var freshChannel = await _dispatcharrClient.GetChannelWithStreamsAsync(
                backend,
                sourceChannelId,
                cancellationToken);
            if (freshChannel is null)
            {
                return FreshChannelLookup.NotFound;
            }

            var streamsBuilder = ImmutableArray.CreateBuilder<ChannelStreamRef>(freshChannel.Streams.Count);
            foreach (var stream in freshChannel.Streams)
            {
                streamsBuilder.Add(new ChannelStreamRef(stream.Id, stream.M3uAccountId));
            }

            return FreshChannelLookup.Found(new ChannelStreamsEntry(
                freshChannel.Id,
                freshChannel.EffectiveChannelNumber,
                streamsBuilder.MoveToImmutable()));
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex) when (ex is DispatcharrClientException or HttpRequestException or IOException or JsonException or NotSupportedException)
        {
            _logger.LogWarning(
                failClosedOnUnavailable
                    ? "Provider stream sweep fresh read failed for backend {BackendId} channel {ChannelId} with expired snapshot; cancelling limited source streams: {ErrorType}"
                    : "Provider stream sweep fresh read failed for backend {BackendId} channel {ChannelId}; leaving stream active: {ErrorType}",
                backendId,
                sourceChannelId,
                ex.GetType().Name);
            return FreshChannelLookup.NotAvailable;
        }
    }

    private void OnRefreshCompleted(object? sender, ChannelStreamIndexRefreshCompletedEventArgs args)
    {
        if (string.IsNullOrWhiteSpace(args.BackendId))
        {
            return;
        }

        TaskCompletionSource? toWake = null;
        lock (_signalGate)
        {
            if (_stopped || !_pendingSet.Add(args.BackendId))
            {
                return;
            }

            _pendingBackends.Enqueue(args.BackendId);
            toWake = _waiter;
            _waiter = null;
        }

        toWake?.TrySetResult();
    }

    private void Unsubscribe()
    {
        if (Interlocked.Exchange(ref _subscribed, 0) != 0)
        {
            _streamIndex.RefreshCompleted -= OnRefreshCompleted;
        }
    }

    private void SignalStop()
    {
        TaskCompletionSource? waiter;
        TaskCompletionSource? idle;
        lock (_signalGate)
        {
            _stopped = true;
            _sweeping = false;
            _pendingBackends.Clear();
            _pendingSet.Clear();
            waiter = _waiter;
            _waiter = null;
            idle = _idleWaiter;
            _idleWaiter = null;
        }

        waiter?.TrySetResult();
        idle?.TrySetResult();
    }

    private readonly record struct FreshChannelLookup(
        bool Unavailable,
        ChannelStreamsEntry? Entry)
    {
        public static FreshChannelLookup NotAvailable => new(Unavailable: true, Entry: null);

        public static FreshChannelLookup NotFound => new(Unavailable: false, Entry: null);

        public static FreshChannelLookup Found(ChannelStreamsEntry entry) => new(Unavailable: false, Entry: entry);
    }
}
