// SPDX-License-Identifier: AGPL-3.0-or-later
using System.Collections.Frozen;
using System.Collections.Immutable;
using System.Text.Json;
using Grainwave.LiveGateway.Backends;
using Grainwave.LiveGateway.Provisioning;
using Grainwave.LiveGateway.Storage;
using Microsoft.Extensions.Options;

namespace Grainwave.LiveGateway.Providers;

/// <summary>
/// Maintains an immutable per-backend snapshot of channel id -> (number, ordered streams)
/// for backends with configured providers. Makes no Dispatcharr calls while no enabled user
/// on the backend has an effective provider list.
/// </summary>
public sealed class ChannelStreamIndex : IChannelStreamIndex, IHostedService, IAsyncDisposable, IDisposable
{
    private readonly FrozenDictionary<string, BackendState> _backends;
    private readonly IDispatcharrClient _client;
    private readonly IProviderCopyStore _copyStore;
    private readonly ChannelStreamIndexOptions _options;
    private readonly TimeProvider _clock;
    private readonly ILogger<ChannelStreamIndex> _logger;

    private CancellationTokenSource? _shutdownCts;
    private Task[] _workerTasks = [];
    private int _started;
    private int _disposed;

    public event EventHandler<ChannelStreamIndexChangedEventArgs>? SnapshotChanged;

    public event EventHandler<ChannelStreamIndexRefreshCompletedEventArgs>? RefreshCompleted;

    public ChannelStreamIndex(
        IBackendRegistry backendRegistry,
        IDispatcharrClient client,
        IProviderCopyStore copyStore,
        IOptions<ChannelStreamIndexOptions> options,
        TimeProvider clock,
        ILogger<ChannelStreamIndex> logger)
    {
        ArgumentNullException.ThrowIfNull(backendRegistry);
        _client = client ?? throw new ArgumentNullException(nameof(client));
        _copyStore = copyStore ?? throw new ArgumentNullException(nameof(copyStore));
        ArgumentNullException.ThrowIfNull(options);
        _clock = clock ?? throw new ArgumentNullException(nameof(clock));
        _logger = logger ?? throw new ArgumentNullException(nameof(logger));

        _options = options.Value;

        _backends = backendRegistry.GetAll()
            .Where(static backend => backend.Providers is { Count: > 0 })
            .ToFrozenDictionary(
                static backend => backend.Id,
                static backend => new BackendState(backend),
                StringComparer.Ordinal);
    }

    public async Task StartAsync(CancellationToken cancellationToken)
    {
        ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);

        if (_backends.Count == 0)
        {
            Volatile.Write(ref _started, 1);
            return;
        }

        _shutdownCts = new CancellationTokenSource();
        var stoppingToken = _shutdownCts.Token;

        var workers = new Task[_backends.Count];
        var initialTasks = new Task[_backends.Count];
        var index = 0;

        foreach (var state in _backends.Values)
        {
            workers[index] = RunBackendLoopAsync(state, stoppingToken);
            initialTasks[index] = state.InitialAttemptCompleted.Task;
            index++;
        }

        _workerTasks = workers;
        Volatile.Write(ref _started, 1);

        var allInitial = Task.WhenAll(initialTasks);
        if (_options.StartupWaitTimeout > TimeSpan.Zero)
        {
            var delayTask = Task.Delay(_options.StartupWaitTimeout, cancellationToken);
            var completed = await Task.WhenAny(allInitial, delayTask);
            if (completed == delayTask)
            {
                cancellationToken.ThrowIfCancellationRequested();
            }
        }
    }

    public async Task StopAsync(CancellationToken cancellationToken)
    {
        var cts = Interlocked.Exchange(ref _shutdownCts, null);
        if (cts is null)
        {
            return;
        }

        await cts.CancelAsync();

        if (_workerTasks.Length > 0)
        {
            var allStopped = Task.WhenAll(_workerTasks);
            try
            {
                await allStopped.WaitAsync(cancellationToken);
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                // Host shutdown timeout expired; proceed with disposal.
            }
        }

        cts.Dispose();
    }

    public ChannelStreamIndexSnapshot? GetSnapshot(string backendId)
    {
        if (string.IsNullOrWhiteSpace(backendId) || !_backends.TryGetValue(backendId, out var state))
        {
            return null;
        }

        return GetValidSnapshot(state);
    }

    public async Task<ChannelStreamIndexSnapshot?> GetSnapshotAsync(
        string backendId,
        CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(backendId) || !_backends.TryGetValue(backendId, out var state))
        {
            return null;
        }

        var snapshot = GetValidSnapshot(state);
        if (snapshot is not null)
        {
            return snapshot;
        }

        if (Volatile.Read(ref _started) != 0 && !state.InitialAttemptCompleted.Task.IsCompleted)
        {
            await state.InitialAttemptCompleted.Task.WaitAsync(cancellationToken);
            snapshot = GetValidSnapshot(state);
        }

        return snapshot;
    }

    public Task<ChannelStreamIndexRefreshResult> RefreshBackendAsync(
        string backendId,
        CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(backendId) || !_backends.TryGetValue(backendId, out var state))
        {
            return Task.FromResult(new ChannelStreamIndexRefreshResult(
                Succeeded: false,
                Snapshot: null,
                ErrorMessage: $"Backend '{backendId}' does not configure providers."));
        }

        return RefreshStateAsync(state, cancellationToken);
    }

    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
        {
            return;
        }

        await StopAsync(CancellationToken.None);
        foreach (var state in _backends.Values)
        {
            state.RefreshLock.Dispose();
        }
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
        {
            return;
        }

        var cts = Interlocked.Exchange(ref _shutdownCts, null);
        if (cts is not null)
        {
            cts.Cancel();
            cts.Dispose();
        }

        foreach (var state in _backends.Values)
        {
            state.RefreshLock.Dispose();
        }
    }

    private async Task RunBackendLoopAsync(BackendState state, CancellationToken stoppingToken)
    {
        try
        {
            try
            {
                if (await _copyStore.HasEnabledUserWithProviderListAsync(state.Backend.Id, stoppingToken))
                {
                    await RefreshStateAsync(state, stoppingToken);
                }
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                return;
            }
            catch (Exception ex)
            {
                _logger.LogError(
                    ex,
                    "Unexpected error during initial channel stream index refresh for backend {BackendId}",
                    state.Backend.Id);
            }
            finally
            {
                state.InitialAttemptCompleted.TrySetResult(true);
            }

            if (_options.RefreshInterval <= TimeSpan.Zero)
            {
                return;
            }

            using var timer = new PeriodicTimer(_options.RefreshInterval, _clock);
            while (await timer.WaitForNextTickAsync(stoppingToken))
            {
                try
                {
                    if (await _copyStore.HasEnabledUserWithProviderListAsync(state.Backend.Id, stoppingToken))
                    {
                        await RefreshStateAsync(state, stoppingToken);
                    }
                }
                catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
                {
                    break;
                }
                catch (Exception ex)
                {
                    _logger.LogError(
                        ex,
                        "Unexpected error during periodic channel stream index refresh for backend {BackendId}",
                        state.Backend.Id);
                }
            }
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
        {
            // Normal shutdown.
        }
    }

    private async Task<ChannelStreamIndexRefreshResult> RefreshStateAsync(
        BackendState state,
        CancellationToken cancellationToken)
    {
        ChannelStreamIndexSnapshot? changedSnapshot = null;
        ChannelStreamIndexRefreshCompletedEventArgs refreshCompleted;
        ChannelStreamIndexRefreshResult result;

        await state.RefreshLock.WaitAsync(cancellationToken);
        try
        {
            var rawChannels = await _client.GetChannelsWithStreamsAsync(
                state.Backend,
                state.Backend.ChannelProfileId,
                cancellationToken);

            var refreshedAt = _clock.GetUtcNow();
            var entries = BuildChannelsMap(state.Backend.Id, rawChannels);
            var fingerprint = ChannelStreamIndexSnapshot.ComputeFingerprint(state.Backend.Id, entries);

            var previous = Volatile.Read(ref state.Snapshot);
            var previousUsable = previous is not null && !IsExpired(previous, refreshedAt);
            var contentChanged = !previousUsable
                || !string.Equals(previous!.Fingerprint, fingerprint, StringComparison.Ordinal);

            var version = contentChanged
                ? (previous?.Version ?? 0) + 1
                : previous!.Version;

            var snapshot = new ChannelStreamIndexSnapshot(
                state.Backend.Id,
                version,
                refreshedAt,
                stale: false,
                entries,
                fingerprint);

            Volatile.Write(ref state.Snapshot, snapshot);

            if (contentChanged)
            {
                changedSnapshot = snapshot;
            }

            _logger.LogDebug(
                "Refreshed channel stream index for backend {BackendId}: {ChannelCount} channels (version {Version})",
                state.Backend.Id,
                snapshot.Channels.Count,
                snapshot.Version);

            refreshCompleted = new ChannelStreamIndexRefreshCompletedEventArgs(
                state.Backend.Id,
                Succeeded: true,
                snapshot.Version,
                refreshedAt);
            result = new ChannelStreamIndexRefreshResult(Succeeded: true, snapshot, ErrorMessage: null);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex) when (ex is DispatcharrClientException or HttpRequestException or IOException or JsonException)
        {
            var attemptedAt = _clock.GetUtcNow();
            var previous = Volatile.Read(ref state.Snapshot);
            if (previous is not null && !previous.Stale)
            {
                previous = previous.WithStale(true);
                Volatile.Write(ref state.Snapshot, previous);
            }

            _logger.LogWarning(
                "Channel stream index refresh failed for backend {BackendId}: {ErrorType}",
                state.Backend.Id,
                ex.GetType().Name);

            var validPrevious = GetValidSnapshot(state);
            refreshCompleted = new ChannelStreamIndexRefreshCompletedEventArgs(
                state.Backend.Id,
                Succeeded: false,
                validPrevious?.Version,
                attemptedAt);
            result = new ChannelStreamIndexRefreshResult(Succeeded: false, validPrevious, ex.Message);
        }
        finally
        {
            state.RefreshLock.Release();
        }

        if (changedSnapshot is not null)
        {
            NotifySnapshotChanged(changedSnapshot);
        }

        NotifyRefreshCompleted(refreshCompleted);

        return result;
    }

    private ChannelStreamIndexSnapshot? GetValidSnapshot(BackendState state)
    {
        var snapshot = Volatile.Read(ref state.Snapshot);
        if (snapshot is null)
        {
            return null;
        }

        return IsExpired(snapshot, _clock.GetUtcNow()) ? null : snapshot;
    }

    private bool IsExpired(ChannelStreamIndexSnapshot snapshot, DateTimeOffset nowUtc) =>
        (nowUtc - snapshot.RefreshedAtUtc) > _options.MaxSnapshotAge;

    private static FrozenDictionary<int, ChannelStreamsEntry> BuildChannelsMap(
        string backendId,
        IReadOnlyList<DispatcharrChannelStreams> rawChannels)
    {
        var map = new Dictionary<int, ChannelStreamsEntry>(rawChannels.Count);
        foreach (var raw in rawChannels)
        {
            var streamsBuilder = ImmutableArray.CreateBuilder<ChannelStreamRef>(raw.Streams.Count);
            foreach (var stream in raw.Streams)
            {
                streamsBuilder.Add(new ChannelStreamRef(stream.Id, stream.M3uAccountId));
            }

            var entry = new ChannelStreamsEntry(
                raw.Id,
                raw.EffectiveChannelNumber,
                streamsBuilder.MoveToImmutable());

            if (!map.TryAdd(raw.Id, entry))
            {
                throw new DispatcharrClientException(
                    $"Dispatcharr backend '{backendId}' returned duplicate channel id {raw.Id} in stream index.");
            }
        }

        return map.ToFrozenDictionary();
    }

    private void NotifySnapshotChanged(ChannelStreamIndexSnapshot snapshot)
    {
        var handler = SnapshotChanged;
        if (handler is null)
        {
            return;
        }

        var args = new ChannelStreamIndexChangedEventArgs(
            snapshot.BackendId,
            snapshot.Version,
            snapshot.RefreshedAtUtc);

        foreach (var subscriber in handler.GetInvocationList())
        {
            try
            {
                ((EventHandler<ChannelStreamIndexChangedEventArgs>)subscriber)(this, args);
            }
            catch (Exception ex)
            {
                _logger.LogWarning(
                    ex,
                    "ChannelStreamIndex.SnapshotChanged subscriber threw for backend {BackendId}",
                    snapshot.BackendId);
            }
        }
    }

    private void NotifyRefreshCompleted(ChannelStreamIndexRefreshCompletedEventArgs args)
    {
        var handler = RefreshCompleted;
        if (handler is null)
        {
            return;
        }

        foreach (var subscriber in handler.GetInvocationList())
        {
            try
            {
                ((EventHandler<ChannelStreamIndexRefreshCompletedEventArgs>)subscriber)(this, args);
            }
            catch (Exception ex)
            {
                _logger.LogWarning(
                    ex,
                    "ChannelStreamIndex.RefreshCompleted subscriber threw for backend {BackendId}",
                    args.BackendId);
            }
        }
    }

    private sealed class BackendState(DispatcharrBackendConfig backend)
    {
        public DispatcharrBackendConfig Backend { get; } = backend;

        public SemaphoreSlim RefreshLock { get; } = new(1, 1);

        public TaskCompletionSource<bool> InitialAttemptCompleted { get; } =
            new(TaskCreationOptions.RunContinuationsAsynchronously);

        public ChannelStreamIndexSnapshot? Snapshot;
    }
}
