// SPDX-License-Identifier: AGPL-3.0-or-later

namespace Grainwave.LiveGateway.Sports;

/// <summary>
/// Single-consumer coalescing wakeup signal: one or many <see cref="Request"/> calls while a
/// consumer is busy collapse into a single follow-up wakeup after the current work completes, and
/// requests are never dropped.
/// </summary>
internal sealed class CoalescingSignal
{
    private readonly object _gate = new();
    private TaskCompletionSource? _waiter;
    private TaskCompletionSource? _idleWaiter;
    private bool _pending;
    private bool _stopped;

    /// <summary>
    /// Marks work pending and wakes a waiting consumer if one is parked.
    /// </summary>
    /// <returns>
    /// <see langword="true"/> when this call transitioned the signal from idle to pending;
    /// <see langword="false"/> when a request was already pending or the signal is stopped.
    /// </returns>
    public bool Request()
    {
        TaskCompletionSource? toWake = null;
        lock (_gate)
        {
            if (_stopped || _pending)
            {
                return false;
            }

            _pending = true;
            toWake = _waiter;
            _waiter = null;
        }

        toWake?.TrySetResult();
        return true;
    }

    /// <summary>
    /// Waits until a request is pending, then clears the pending flag before returning so any
    /// request arriving during the subsequent work triggers exactly one follow-up run.
    /// </summary>
    public ValueTask WaitAsync(CancellationToken cancellationToken)
    {
        TaskCompletionSource waiter;
        TaskCompletionSource? idleToNotify = null;
        lock (_gate)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (_pending)
            {
                _pending = false;
                return ValueTask.CompletedTask;
            }

            if (_stopped)
            {
                return ValueTask.FromCanceled(new CancellationToken(canceled: true));
            }

            waiter = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            _waiter = waiter;
            idleToNotify = _idleWaiter;
            _idleWaiter = null;
        }

        idleToNotify?.TrySetResult();
        return WaitWithCancellationAsync(waiter, cancellationToken);
    }

    /// <summary>
    /// Completes once the consumer is parked waiting with no pending work, or the signal stops.
    /// </summary>
    public Task WaitUntilIdleAsync(CancellationToken cancellationToken = default)
    {
        TaskCompletionSource tcs;
        lock (_gate)
        {
            if ((_waiter is not null && !_pending) || _stopped)
            {
                return Task.CompletedTask;
            }

            tcs = _idleWaiter ??= new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        }

        return tcs.Task.WaitAsync(cancellationToken);
    }

    /// <summary>
    /// Stops accepting requests and cancels any parked waiter.
    /// </summary>
    public void Stop()
    {
        TaskCompletionSource? toCancel;
        TaskCompletionSource? idleToNotify;
        lock (_gate)
        {
            _stopped = true;
            _pending = false;
            toCancel = _waiter;
            _waiter = null;
            idleToNotify = _idleWaiter;
            _idleWaiter = null;
        }

        toCancel?.TrySetCanceled();
        idleToNotify?.TrySetResult();
    }

    private async ValueTask WaitWithCancellationAsync(
        TaskCompletionSource waiter,
        CancellationToken cancellationToken)
    {
        using var registration = cancellationToken.Register(static state =>
        {
            var (self, tcs, token) = ((CoalescingSignal, TaskCompletionSource, CancellationToken))state!;
            lock (self._gate)
            {
                if (ReferenceEquals(self._waiter, tcs))
                {
                    self._waiter = null;
                }
            }

            tcs.TrySetCanceled(token);
        }, (this, waiter, cancellationToken));

        await waiter.Task.ConfigureAwait(false);

        lock (_gate)
        {
            _pending = false;
        }
    }
}
