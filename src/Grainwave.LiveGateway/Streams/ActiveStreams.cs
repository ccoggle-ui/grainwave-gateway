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
    GroupLimitReached,
    GlobalLimitReached,
    TranscodeLimitReached,
    AudioTranscodeLimitReached,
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
        StreamRegistrationKind kind = StreamRegistrationKind.Stream,
        StreamTranscodeKind transcodeKind = StreamTranscodeKind.None,
        string? groupId = null)
    {
        _registry = registry;
        _cancellation = cancellation;
        SiloUserId = siloUserId;
        ConnectionId = connectionId;
        DispatcharrRecordingId = dispatcharrRecordingId;
        Kind = kind;
        TranscodeKind = transcodeKind;
        GroupId = groupId;
    }

    public string SiloUserId { get; }

    /// <summary>The stream group id this registration was counted under at admit time, if any.</summary>
    public string? GroupId { get; }

    /// <summary>The transcode concurrency pool this relay draws from.</summary>
    public StreamTranscodeKind TranscodeKind { get; }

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

        _registry.Unregister(SiloUserId, ConnectionId, Kind, TranscodeKind);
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
/// Counts live relays per user, per stream group, and globally. Registration, the per-user
/// <c>stream_limit</c> check, the optional per-group stream cap, the global
/// <c>GRAINWAVE_MAX_STREAMS</c> check, and the transcode cap check happen under one lock,
/// so concurrent tunes can never overshoot any limit.
/// <para>
/// All limits are tracked in memory per gateway process (not distributed across processes).
/// </para>
/// </summary>
public sealed class ActiveStreamRegistry : IDisposable
{
    private readonly object _gate = new();
    private readonly Dictionary<string, Dictionary<Guid, StreamRegistration>> _byUser =
        new(StringComparer.Ordinal);
    private readonly Dictionary<string, int> _byGroup =
        new(StringComparer.Ordinal);
    private readonly Dictionary<string, Dictionary<Guid, StreamRegistration>> _segmentsByUser =
        new(StringComparer.Ordinal);
    private readonly Dictionary<string, int> _segmentsByGroup =
        new(StringComparer.Ordinal);
    private readonly int _maxStreams;
    private readonly int _maxTranscodes;
    private readonly int _maxAudioTranscodes;
    private int _activeCount;
    private int _activeTranscodes;
    private int _activeAudioTranscodes;
    private int _activeSegmentCount;
    private bool _disposed;

    public ActiveStreamRegistry(IOptions<GatewayOptions> options)
        : this(options.Value.MaxStreams, options.Value.MaxTranscodes, options.Value.MaxAudioTranscodes)
    {
    }

    internal ActiveStreamRegistry(
        int maxStreams,
        int maxTranscodes = GatewayOptions.DefaultMaxTranscodes,
        int maxAudioTranscodes = GatewayOptions.DefaultMaxAudioTranscodes)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(maxStreams, 1);
        ArgumentOutOfRangeException.ThrowIfLessThan(maxTranscodes, 0);
        ArgumentOutOfRangeException.ThrowIfLessThan(maxAudioTranscodes, 0);
        _maxStreams = maxStreams;
        _maxTranscodes = maxTranscodes;
        _maxAudioTranscodes = maxAudioTranscodes;
    }

    public int MaxTranscodes => _maxTranscodes;

    public int MaxAudioTranscodes => _maxAudioTranscodes;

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

    public int ActiveCountForGroup(string groupId)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(groupId);

        lock (_gate)
        {
            return _byGroup.TryGetValue(groupId, out var count) ? count : 0;
        }
    }

    internal int ActiveSegmentCountForGroup(string groupId)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(groupId);

        lock (_gate)
        {
            return _segmentsByGroup.TryGetValue(groupId, out var count) ? count : 0;
        }
    }

    internal int TrackedGroupCount
    {
        get
        {
            lock (_gate)
            {
                return _byGroup.Count;
            }
        }
    }

    internal int TrackedSegmentGroupCount
    {
        get
        {
            lock (_gate)
            {
                return _segmentsByGroup.Count;
            }
        }
    }

    public StreamRegistrationResult TryRegister(string siloUserId, int userStreamLimit) =>
        TryRegister(siloUserId, userStreamLimit, dispatcharrRecordingId: null);

    public StreamRegistrationResult TryRegister(string siloUserId, int userStreamLimit, int? dispatcharrRecordingId) =>
        TryRegister(siloUserId, userStreamLimit, dispatcharrRecordingId, transcodeKind: StreamTranscodeKind.None);

    public StreamRegistrationResult TryRegister(
        string siloUserId,
        int userStreamLimit,
        int? dispatcharrRecordingId,
        StreamTranscodeKind transcodeKind) =>
        TryRegister(
            siloUserId,
            userStreamLimit,
            dispatcharrRecordingId,
            transcodeKind,
            groupId: null,
            groupStreamLimit: null);

    /// <summary>
    /// Registers a live or DVR playback relay. Enforcement order is strictly:
    /// per-user limit → per-group limit (when in a group) → global <c>GRAINWAVE_MAX_STREAMS</c>
    /// → video transcode cap (for video variants) or audio transcode cap (for <c>aac</c>).
    /// </summary>
    public StreamRegistrationResult TryRegister(
        string siloUserId,
        int userStreamLimit,
        int? dispatcharrRecordingId,
        StreamTranscodeKind transcodeKind,
        string? groupId,
        int? groupStreamLimit)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(siloUserId);
        ArgumentOutOfRangeException.ThrowIfLessThan(userStreamLimit, 1);
        var (countedGroupId, countedGroupLimit) = NormalizeGroupLimit(
            groupId,
            groupStreamLimit,
            nameof(groupId),
            nameof(groupStreamLimit));

        lock (_gate)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);

            // The per-user limit is checked first, then the group total, then the global
            // gateway cap, then the transcode cap so the most specific failing limit decides the 429 reason.
            if (_byUser.TryGetValue(siloUserId, out var existing)
                && existing.Count >= userStreamLimit)
            {
                return StreamRegistrationResult.Rejected(StreamRegistrationStatus.UserLimitReached);
            }

            var groupActive = 0;
            if (countedGroupId is not null
                && _byGroup.TryGetValue(countedGroupId, out groupActive)
                && groupActive >= countedGroupLimit)
            {
                return StreamRegistrationResult.Rejected(StreamRegistrationStatus.GroupLimitReached);
            }

            if (_activeCount >= _maxStreams)
            {
                return StreamRegistrationResult.Rejected(StreamRegistrationStatus.GlobalLimitReached);
            }

            if (transcodeKind == StreamTranscodeKind.Video && _activeTranscodes >= _maxTranscodes)
            {
                return StreamRegistrationResult.Rejected(StreamRegistrationStatus.TranscodeLimitReached);
            }

            if (transcodeKind == StreamTranscodeKind.Audio && _activeAudioTranscodes >= _maxAudioTranscodes)
            {
                return StreamRegistrationResult.Rejected(StreamRegistrationStatus.AudioTranscodeLimitReached);
            }

            var connectionId = Guid.NewGuid();
            var registration = new StreamRegistration(
                this,
                siloUserId,
                connectionId,
                new CancellationTokenSource(),
                dispatcharrRecordingId,
                StreamRegistrationKind.Stream,
                transcodeKind,
                countedGroupId);

            if (existing is null)
            {
                existing = new Dictionary<Guid, StreamRegistration>();
                _byUser[siloUserId] = existing;
            }

            existing[connectionId] = registration;
            _activeCount++;
            if (transcodeKind == StreamTranscodeKind.Video)
            {
                _activeTranscodes++;
            }
            else if (transcodeKind == StreamTranscodeKind.Audio)
            {
                _activeAudioTranscodes++;
            }

            if (countedGroupId is not null)
            {
                _byGroup[countedGroupId] = groupActive + 1;
            }

            return new StreamRegistrationResult(StreamRegistrationStatus.Registered, registration);
        }
    }

    /// <summary>
    /// Admits a short-lived DVR HLS segment transfer under a separate per-user, optional
    /// per-group, and global concurrent-segment cap without consuming a long-lived live/file
    /// stream slot, while reusing <see cref="StreamRegistration"/> so user/recording revocation cancels it.
    /// </summary>
    public StreamRegistrationResult TryRegisterDvrSegment(
        string siloUserId,
        int dispatcharrRecordingId,
        int perUserSegmentLimit,
        int globalSegmentLimit,
        string? groupId = null,
        int? groupSegmentLimit = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(siloUserId);
        ArgumentOutOfRangeException.ThrowIfLessThan(perUserSegmentLimit, 1);
        ArgumentOutOfRangeException.ThrowIfLessThan(globalSegmentLimit, 1);
        var (countedGroupId, countedGroupLimit) = NormalizeGroupLimit(
            groupId,
            groupSegmentLimit,
            nameof(groupId),
            nameof(groupSegmentLimit));

        lock (_gate)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);

            if (_segmentsByUser.TryGetValue(siloUserId, out var existing)
                && existing.Count >= perUserSegmentLimit)
            {
                return StreamRegistrationResult.Rejected(StreamRegistrationStatus.UserLimitReached);
            }

            var groupActive = 0;
            if (countedGroupId is not null
                && _segmentsByGroup.TryGetValue(countedGroupId, out groupActive)
                && groupActive >= countedGroupLimit)
            {
                return StreamRegistrationResult.Rejected(StreamRegistrationStatus.GroupLimitReached);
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
                StreamRegistrationKind.DvrSegment,
                transcodeKind: StreamTranscodeKind.None,
                groupId: countedGroupId);

            if (existing is null)
            {
                existing = new Dictionary<Guid, StreamRegistration>();
                _segmentsByUser[siloUserId] = existing;
            }

            existing[connectionId] = registration;
            _activeSegmentCount++;
            if (countedGroupId is not null)
            {
                _segmentsByGroup[countedGroupId] = groupActive + 1;
            }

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

    internal void Unregister(
        string siloUserId,
        Guid connectionId,
        StreamRegistrationKind kind,
        StreamTranscodeKind transcodeKind = StreamTranscodeKind.None)
    {
        lock (_gate)
        {
            if (kind == StreamRegistrationKind.DvrSegment)
            {
                if (!_segmentsByUser.TryGetValue(siloUserId, out var activeSegments)
                    || !activeSegments.Remove(connectionId, out var segmentRegistration))
                {
                    return;
                }

                _activeSegmentCount--;
                DecrementGroupCount(_segmentsByGroup, segmentRegistration.GroupId);
                if (activeSegments.Count == 0)
                {
                    _segmentsByUser.Remove(siloUserId);
                }

                return;
            }

            if (!_byUser.TryGetValue(siloUserId, out var active)
                || !active.Remove(connectionId, out var registration))
            {
                return;
            }

            _activeCount--;
            if (registration.TranscodeKind == StreamTranscodeKind.Video)
            {
                _activeTranscodes--;
            }
            else if (registration.TranscodeKind == StreamTranscodeKind.Audio)
            {
                _activeAudioTranscodes--;
            }

            DecrementGroupCount(_byGroup, registration.GroupId);

            if (active.Count == 0)
            {
                _byUser.Remove(siloUserId);
            }
        }
    }

    private static (string? GroupId, int GroupLimit) NormalizeGroupLimit(
        string? groupId,
        int? groupLimit,
        string groupIdParamName,
        string groupLimitParamName)
    {
        if (groupId is null)
        {
            if (groupLimit is not null)
            {
                throw new ArgumentException("A group id is required when a group limit is provided.", groupIdParamName);
            }

            return (null, 0);
        }

        ArgumentException.ThrowIfNullOrWhiteSpace(groupId, groupIdParamName);
        if (groupLimit is null)
        {
            throw new ArgumentException("A group limit is required when a group id is provided.", groupLimitParamName);
        }

        ArgumentOutOfRangeException.ThrowIfLessThan(groupLimit.Value, 1, groupLimitParamName);
        return (groupId, groupLimit.Value);
    }

    private static void DecrementGroupCount(Dictionary<string, int> counts, string? groupId)
    {
        if (groupId is null || !counts.TryGetValue(groupId, out var current))
        {
            return;
        }

        if (current <= 1)
        {
            counts.Remove(groupId);
        }
        else
        {
            counts[groupId] = current - 1;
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
