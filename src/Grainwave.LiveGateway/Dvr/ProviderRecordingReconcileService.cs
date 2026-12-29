// SPDX-License-Identifier: AGPL-3.0-or-later
using Grainwave.LiveGateway.Providers;

namespace Grainwave.LiveGateway.Dvr;

/// <summary>
/// Reconciles limited users' scheduled recordings after each successful channel stream index
/// refresh and on request. Runs at most one pass per backend at a time, coalescing overlapping refresh
/// notifications and containing exceptions.
/// </summary>
public sealed class ProviderRecordingReconcileService : BackgroundService
{
    private readonly IChannelStreamIndex _streamIndex;
    private readonly IServiceProvider _services;
    private readonly ILogger<ProviderRecordingReconcileService> _logger;

    private readonly object _signalGate = new();
    private readonly Queue<string> _pendingBackends = new();
    private readonly HashSet<string> _pendingSet = new(StringComparer.Ordinal);
    private TaskCompletionSource? _waiter;
    private TaskCompletionSource? _idleWaiter;
    private bool _reconciling;
    private bool _stopped;
    private int _subscribed;

    public ProviderRecordingReconcileService(
        IChannelStreamIndex streamIndex,
        IServiceProvider services,
        ILogger<ProviderRecordingReconcileService> logger)
    {
        _streamIndex = streamIndex ?? throw new ArgumentNullException(nameof(streamIndex));
        _services = services ?? throw new ArgumentNullException(nameof(services));
        _logger = logger ?? throw new ArgumentNullException(nameof(logger));
    }

    public override Task StartAsync(CancellationToken cancellationToken)
    {
        if (Interlocked.Exchange(ref _subscribed, 1) == 0)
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
                    await dvrService.ReconcileLimitedRecordingsAsync(backendId, stoppingToken);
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
        if (args.Succeeded && !string.IsNullOrWhiteSpace(args.BackendId))
        {
            RequestReconcile(args.BackendId);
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
            waiter = _waiter;
            _waiter = null;
            idle = _idleWaiter;
            _idleWaiter = null;
        }

        waiter?.TrySetResult();
        idle?.TrySetResult();
    }
}
