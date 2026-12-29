// SPDX-License-Identifier: AGPL-3.0-or-later
using Grainwave.LiveGateway.Providers;

namespace Grainwave.LiveGateway.Dvr;

/// <summary>
/// Reconciles limited users' scheduled recordings after each channel stream index refresh, when
/// provider copies change, and on request. Runs at most one pass per backend at a time, coalescing
/// overlapping notifications and containing exceptions. A pass that left a recording unsettled
/// shortly before its start is followed by another one after <see cref="RetryDelay"/>.
/// </summary>
public sealed class ProviderRecordingReconcileService : BackgroundService
{
    internal static readonly TimeSpan RetryDelay = TimeSpan.FromSeconds(25);

    private readonly IChannelStreamIndex _streamIndex;
    private readonly IProviderCopySync _copySync;
    private readonly IServiceProvider _services;
    private readonly TimeProvider _clock;
    private readonly ILogger<ProviderRecordingReconcileService> _logger;

    private readonly object _signalGate = new();
    private readonly Queue<string> _pendingBackends = new();
    private readonly HashSet<string> _pendingSet = new(StringComparer.Ordinal);
    private readonly Dictionary<string, ITimer> _retryTimers = new(StringComparer.Ordinal);
    private TaskCompletionSource? _waiter;
    private TaskCompletionSource? _idleWaiter;
    private bool _reconciling;
    private bool _stopped;
    private int _subscribed = 1;

    public ProviderRecordingReconcileService(
        IChannelStreamIndex streamIndex,
        IProviderCopySync copySync,
        IServiceProvider services,
        TimeProvider clock,
        ILogger<ProviderRecordingReconcileService> logger)
    {
        _streamIndex = streamIndex ?? throw new ArgumentNullException(nameof(streamIndex));
        _copySync = copySync ?? throw new ArgumentNullException(nameof(copySync));
        _services = services ?? throw new ArgumentNullException(nameof(services));
        _clock = clock ?? throw new ArgumentNullException(nameof(clock));
        _logger = logger ?? throw new ArgumentNullException(nameof(logger));

        // Not in StartAsync: the index starts first and refreshes once while it does.
        _streamIndex.RefreshCompleted += OnRefreshCompleted;
        _copySync.CopiesChanged += OnCopiesChanged;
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
            if (_stopped || (!_reconciling && _pendingBackends.Count == 0))
            {
                return Task.CompletedTask;
            }

            waiter = _idleWaiter ??= new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        }

        return waiter.Task.WaitAsync(cancellationToken);
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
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
                        _reconciling = true;
                        if (_retryTimers.Remove(backendId, out var retryTimer))
                        {
                            retryTimer.Dispose();
                        }
                    }
                    else
                    {
                        backendId = null;
                        _reconciling = false;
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
                    // Resolved on first use: building DvrService loads the stream signing key.
                    var dvrService = _services.GetRequiredService<DvrService>();
                    var result = await dvrService.ReconcileLimitedRecordingsAsync(backendId, stoppingToken);
                    if (result.RetrySoon)
                    {
                        ScheduleRetry(backendId);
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
                        "Unexpected error during provider recording reconciliation for backend {BackendId}",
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

    private void OnRefreshCompleted(object? sender, ChannelStreamIndexRefreshCompletedEventArgs args)
    {
        // Also after a failed one: a recording that starts soon is resolved without the index.
        if (!string.IsNullOrWhiteSpace(args.BackendId))
        {
            RequestReconcile(args.BackendId);
        }
    }

    private void OnCopiesChanged(object? sender, ProviderCopiesChangedEventArgs args) =>
        RequestReconcile(args.BackendId);

    private void ScheduleRetry(string backendId)
    {
        lock (_signalGate)
        {
            // Removed when the next pass starts, whatever asked for that one.
            if (!_stopped)
            {
                _retryTimers[backendId] = _clock.CreateTimer(
                    _ => RequestReconcile(backendId),
                    state: null,
                    RetryDelay,
                    Timeout.InfiniteTimeSpan);
            }
        }
    }

    public void RequestReconcile(string backendId)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(backendId);

        TaskCompletionSource? toWake = null;
        lock (_signalGate)
        {
            if (_stopped || !_pendingSet.Add(backendId))
            {
                return;
            }

            _pendingBackends.Enqueue(backendId);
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
            _copySync.CopiesChanged -= OnCopiesChanged;
        }
    }

    private void SignalStop()
    {
        TaskCompletionSource? waiter;
        TaskCompletionSource? idle;
        lock (_signalGate)
        {
            _stopped = true;
            _reconciling = false;
            _pendingBackends.Clear();
            _pendingSet.Clear();
            foreach (var timer in _retryTimers.Values)
            {
                timer.Dispose();
            }

            _retryTimers.Clear();
            waiter = _waiter;
            _waiter = null;
            idle = _idleWaiter;
            _idleWaiter = null;
        }

        waiter?.TrySetResult();
        idle?.TrySetResult();
    }
}
