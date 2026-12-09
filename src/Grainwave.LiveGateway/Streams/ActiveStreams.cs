// SPDX-License-Identifier: AGPL-3.0-or-later
using Grainwave.LiveGateway.Configuration;
using Microsoft.Extensions.Options;

namespace Grainwave.LiveGateway.Streams;

public enum StreamRegistrationKind
{
    Stream,
    DvrSegment,
}

public enum StreamRegistrationStatus
{
    Registered,
    UserLimitReached,
    GlobalLimitReached,
    Rejected,
}

public sealed record StreamRegistrationResult(
    StreamRegistrationStatus Status,
    StreamRegistration? Registration)
{
    public static StreamRegistrationResult Rejected(StreamRegistrationStatus status) =>
        new(status, null);
}

/// <summary>
/// One live relay. Disposing it releases its concurrency slot and its cancellation
/// source, so a relay that ends for any reason never leaks a slot.
/// </summary>
public sealed class StreamRegistration : IAsyncDisposable
{
    private readonly ActiveStreamRegistry _registry;
    private readonly CancellationTokenSource _cancellation;
    private int _disposed;

    internal StreamRegistration(
        ActiveStreamRegistry registry,
        string siloUserId,
        Guid connectionId,
        CancellationTokenSource cancellation,
        int? dispatcharrRecordingId = null,
        StreamRegistrationKind kind = StreamRegistrationKind.Stream)
    {
        _registry = registry;
        _cancellation = cancellation;
        SiloUserId = siloUserId;
        ConnectionId = connectionId;
        DispatcharrRecordingId = dispatcharrRecordingId;
        Kind = kind;
    }

    public string SiloUserId { get; }

    public Guid ConnectionId { get; }

    public int? DispatcharrRecordingId { get; }

    public StreamRegistrationKind Kind { get; }

    /// <summary>Cancelled when the admin disables the user, deletes a recording, or the gateway shuts down.</summary>
    public CancellationToken CancellationToken => _cancellation.Token;

    public bool IsCancellationRequested => _cancellation.IsCancellationRequested;

    public ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
        {
            return ValueTask.CompletedTask;
        }

        _registry.Unregister(SiloUserId, ConnectionId, Kind);
        _cancellation.Dispose();
        return ValueTask.CompletedTask;
    }

    internal void Cancel()
    {
        try
        {
            _cancellation.Cancel();
        }
        catch (ObjectDisposedException)
        {
            // The relay already finished and released its slot; nothing to cancel.
        }
    }
}

/// <summary>
/// Counts live relays per user and globally. Registration, the per-user
/// <c>stream_limit</c> check and the global <c>GRAINWAVE_MAX_STREAMS</c> check happen
/// under one lock, so concurrent tunes can never overshoot either limit.
/// </summary>
public sealed class ActiveStreamRegistry : IDisposable
{
    private readonly object _gate = new();
    private readonly Dictionary<string, Dictionary<Guid, StreamRegistration>> _byUser =
        new(StringComparer.Ordinal);
    private readonly Dictionary<string, Dictionary<Guid, StreamRegistration>> _segmentsByUser =
        new(StringComparer.Ordinal);
    private readonly int _maxStreams;
    private int _activeCount;
    private int _activeSegmentCount;
    private bool _disposed;

    public ActiveStreamRegistry(IOptions<GatewayOptions> options)
        : this(options.Value.MaxStreams)
    {
    }

    internal ActiveStreamRegistry(int maxStreams)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(maxStreams, 1);
        _maxStreams = maxStreams;
    }

    public int MaxStreams => _maxStreams;

    public int ActiveCount
    {
        get
        {
            lock (_gate)
            {
                return _activeCount;
            }
        }
    }

    public int ActiveCountForUser(string siloUserId)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(siloUserId);

        lock (_gate)
        {
            return _byUser.TryGetValue(siloUserId, out var active) ? active.Count : 0;
        }
    }

    public StreamRegistrationResult TryRegister(string siloUserId, int userStreamLimit) =>
        TryRegister(siloUserId, userStreamLimit, dispatcharrRecordingId: null);

    public StreamRegistrationResult TryRegister(string siloUserId, int userStreamLimit, int? dispatcharrRecordingId)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(siloUserId);
        ArgumentOutOfRangeException.ThrowIfLessThan(userStreamLimit, 1);

        lock (_gate)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);

            // The per-user limit is checked first so a user over their own limit gets the
            // specific reason even when the gateway is also at its global cap.
            if (_byUser.TryGetValue(siloUserId, out var existing)
                && existing.Count >= userStreamLimit)
            {
                return StreamRegistrationResult.Rejected(StreamRegistrationStatus.UserLimitReached);
            }

            if (_activeCount >= _maxStreams)
            {
                return StreamRegistrationResult.Rejected(StreamRegistrationStatus.GlobalLimitReached);
            }

            var connectionId = Guid.NewGuid();
            var registration = new StreamRegistration(
                this,
                siloUserId,
                connectionId,
                new CancellationTokenSource(),
                dispatcharrRecordingId,
                StreamRegistrationKind.Stream);

            if (existing is null)
            {
                existing = new Dictionary<Guid, StreamRegistration>();
                _byUser[siloUserId] = existing;
            }

            existing[connectionId] = registration;
            _activeCount++;

            return new StreamRegistrationResult(StreamRegistrationStatus.Registered, registration);
        }
    }

    /// <summary>
    /// Admits a short-lived DVR HLS segment transfer under a separate per-user and global
    /// concurrent-segment cap without consuming a long-lived live/file stream slot, while
    /// reusing <see cref="StreamRegistration"/> so user/recording revocation cancels it.
    /// </summary>
    public StreamRegistrationResult TryRegisterDvrSegment(
        string siloUserId,
        int dispatcharrRecordingId,
        int perUserSegmentLimit,
        int globalSegmentLimit)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(siloUserId);
        ArgumentOutOfRangeException.ThrowIfLessThan(perUserSegmentLimit, 1);
        ArgumentOutOfRangeException.ThrowIfLessThan(globalSegmentLimit, 1);

        lock (_gate)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);

            if (_segmentsByUser.TryGetValue(siloUserId, out var existing)
                && existing.Count >= perUserSegmentLimit)
            {
                return StreamRegistrationResult.Rejected(StreamRegistrationStatus.UserLimitReached);
            }

            if (_activeSegmentCount >= globalSegmentLimit)
            {
                return StreamRegistrationResult.Rejected(StreamRegistrationStatus.GlobalLimitReached);
            }

            var connectionId = Guid.NewGuid();
            var registration = new StreamRegistration(
                this,
                siloUserId,
                connectionId,
                new CancellationTokenSource(),
                dispatcharrRecordingId,
                StreamRegistrationKind.DvrSegment);

            if (existing is null)
            {
                existing = new Dictionary<Guid, StreamRegistration>();
                _segmentsByUser[siloUserId] = existing;
            }

            existing[connectionId] = registration;
            _activeSegmentCount++;

            return new StreamRegistrationResult(StreamRegistrationStatus.Registered, registration);
        }
    }

    /// <summary>
    /// Cancels every live relay and DVR transfer for one user. Called after an admin disable
    /// or backend switch bumps the user's <c>revocation_epoch</c>; cancellation happens
    /// outside the lock because <see cref="CancellationTokenSource.Cancel()"/> runs callbacks synchronously.
    /// </summary>
    public int CancelUser(string siloUserId)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(siloUserId);

        List<StreamRegistration> cancelled = [];
        lock (_gate)
        {
            if (_byUser.TryGetValue(siloUserId, out var active) && active.Count > 0)
            {
                cancelled.AddRange(active.Values);
            }

            if (_segmentsByUser.TryGetValue(siloUserId, out var segments) && segments.Count > 0)
            {
                cancelled.AddRange(segments.Values);
            }
        }

        foreach (var registration in cancelled)
        {
            Cancel(registration);
        }

        return cancelled.Count;
    }

    /// <summary>
    /// Cancels every active DVR transfer (file or segment) for a specific user recording.
    /// Called when the recording owner deletes the recording.
    /// </summary>
    public int CancelRecording(string siloUserId, int dispatcharrRecordingId)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(siloUserId);

        List<StreamRegistration> cancelled = [];
        lock (_gate)
        {
            if (_byUser.TryGetValue(siloUserId, out var active))
            {
                foreach (var reg in active.Values)
                {
                    if (reg.DispatcharrRecordingId == dispatcharrRecordingId)
                    {
                        cancelled.Add(reg);
                    }
                }
            }

            if (_segmentsByUser.TryGetValue(siloUserId, out var segments))
            {
                foreach (var reg in segments.Values)
                {
                    if (reg.DispatcharrRecordingId == dispatcharrRecordingId)
                    {
                        cancelled.Add(reg);
                    }
                }
            }
        }

        foreach (var registration in cancelled)
        {
            Cancel(registration);
        }

        return cancelled.Count;
    }

    public int CancelAll()
    {
        List<StreamRegistration> cancelled;
        lock (_gate)
        {
            cancelled = [
                .. _byUser.Values.SelectMany(static active => active.Values),
                .. _segmentsByUser.Values.SelectMany(static active => active.Values),
            ];
        }

        foreach (var registration in cancelled)
        {
            Cancel(registration);
        }

        return cancelled.Count;
    }

    internal void Unregister(string siloUserId, Guid connectionId, StreamRegistrationKind kind)
    {
        lock (_gate)
        {
            if (kind == StreamRegistrationKind.DvrSegment)
            {
                if (!_segmentsByUser.TryGetValue(siloUserId, out var activeSegments)
                    || !activeSegments.Remove(connectionId))
                {
                    return;
                }

                _activeSegmentCount--;
                if (activeSegments.Count == 0)
                {
                    _segmentsByUser.Remove(siloUserId);
                }

                return;
            }

            if (!_byUser.TryGetValue(siloUserId, out var active)
                || !active.Remove(connectionId))
            {
                return;
            }

            _activeCount--;
            if (active.Count == 0)
            {
                _byUser.Remove(siloUserId);
            }
        }
    }

    public void Dispose()
    {
        lock (_gate)
        {
            if (_disposed)
            {
                return;
            }

            _disposed = true;
        }

        CancelAll();
    }

    private static void Cancel(StreamRegistration registration) => registration.Cancel();
}
