// SPDX-License-Identifier: AGPL-3.0-or-later
using System.Security.Cryptography;
using System.Text;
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

public readonly record struct LiveStreamChannelCandidate(
    string SiloUserId,
    Guid ConnectionId,
    string BackendId,
    int SourceChannelId,
    int UpstreamChannelId);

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
        string? groupId = null,
        string? tokenKey = null)
    {
        _registry = registry;
        _cancellation = cancellation;
        CancellationToken = cancellation.Token;
        SiloUserId = siloUserId;
        ConnectionId = connectionId;
        DispatcharrRecordingId = dispatcharrRecordingId;
        Kind = kind;
        TranscodeKind = transcodeKind;
        GroupId = groupId;
        TokenKey = tokenKey;
        OwnsSlot = true;
    }

    public string SiloUserId { get; }

    /// <summary>The stream group id this registration was counted under at admit time, if any.</summary>
    public string? GroupId { get; }

    /// <summary>The transcode concurrency pool this relay draws from.</summary>
    public StreamTranscodeKind TranscodeKind { get; }

    public Guid ConnectionId { get; }

    public int? DispatcharrRecordingId { get; }

    public StreamRegistrationKind Kind { get; }

    /// <summary>Backend id recorded once the live stream's upstream channel is resolved; null for DVR or until resolved.</summary>
    public string? BackendId => _registry.GetResolvedChannel(this).BackendId;

    /// <summary>Source channel id recorded once the live stream's upstream channel is resolved; null for DVR or until resolved.</summary>
    public int? SourceChannelId => _registry.GetResolvedChannel(this).SourceChannelId;

    /// <summary>Upstream Dispatcharr channel id recorded once resolved; null for DVR or until resolved.</summary>
    public int? UpstreamChannelId => _registry.GetResolvedChannel(this).UpstreamChannelId;

    /// <summary>SHA-256 digest of the signed <c>.ts</c> token for hand-over lookup; never logged.</summary>
    internal string? TokenKey { get; }

    // Mutated only under ActiveStreamRegistry._gate.
    internal bool OwnsSlot;
    internal bool Unregistered;
    internal DateTimeOffset? PausedAt;
    internal string? ResolvedBackendId;
    internal int? ResolvedSourceChannelId;
    internal int? ResolvedUpstreamChannelId;

    /// <summary>
    /// The <c>.ts</c> stream whose slot this HLS registration took over, while that stream may
    /// still be running uncounted. Whoever clears it under the lock decides what happens to it.
    /// </summary>
    internal StreamRegistration? ReplacedStream;

    /// <summary>Cancelled when the admin disables the user, deletes a recording, or the gateway shuts down.</summary>
    public CancellationToken CancellationToken { get; }

    public bool IsCancellationRequested => _cancellation.IsCancellationRequested;

    public ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
        {
            return ValueTask.CompletedTask;
        }

        _registry.Unregister(this);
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
/// <c>GRAINWAVE_MAX_STREAMS</c> check, the transcode cap check, live-pause slot hand-over,
/// and paused-session eviction all happen under one lock, so concurrent tunes can never
/// overshoot any limit.
/// <para>
/// All limits are tracked in memory per gateway process (not distributed across processes).
/// </para>
/// </summary>
public sealed class ActiveStreamRegistry : IDisposable
{
    private readonly object _gate = new();
    private readonly Dictionary<string, Dictionary<Guid, StreamRegistration>> _byUser =
        new(StringComparer.Ordinal);
    private readonly Dictionary<string, Dictionary<Guid, StreamRegistration>> _unslottedByUser =
        new(StringComparer.Ordinal);
    private readonly Dictionary<string, List<StreamRegistration>> _byTokenKey =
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

    internal static string ComputeTokenKey(string rawToken)
    {
        Span<byte> digest = stackalloc byte[SHA256.HashSizeInBytes];
        SHA256.HashData(Encoding.UTF8.GetBytes(rawToken), digest);
        return Convert.ToHexString(digest);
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
    /// When the caller would be refused for <c>user_limit_reached</c> or
    /// <c>group_limit_reached</c> and has a paused session of their own, their longest-paused
    /// session is evicted under the same lock and its slot is used.
    /// </summary>
    public StreamRegistrationResult TryRegister(
        string siloUserId,
        int userStreamLimit,
        int? dispatcharrRecordingId,
        StreamTranscodeKind transcodeKind,
        string? groupId,
        int? groupStreamLimit,
        string? tokenKey = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(siloUserId);
        ArgumentOutOfRangeException.ThrowIfLessThan(userStreamLimit, 1);
        var (countedGroupId, countedGroupLimit) = NormalizeGroupLimit(
            groupId,
            groupStreamLimit,
            nameof(groupId),
            nameof(groupStreamLimit));

        StreamRegistration? evicted = null;
        StreamRegistration? evictedReplaced = null;
        StreamRegistrationResult result;

        lock (_gate)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);

            _byUser.TryGetValue(siloUserId, out var existing);
            var userActive = existing?.Count ?? 0;
            var groupActive = 0;
            if (countedGroupId is not null)
            {
                _byGroup.TryGetValue(countedGroupId, out groupActive);
            }

            // The per-user limit is checked first, then the group total, then the global
            // gateway cap, then the transcode cap so the most specific failing limit decides the 429 reason.
            var userBlocked = userActive >= userStreamLimit;
            var groupBlocked = countedGroupId is not null && groupActive >= countedGroupLimit;

            if (userBlocked || groupBlocked)
            {
                var victim = FindEvictablePausedLocked(
                    existing,
                    userActive,
                    userStreamLimit,
                    countedGroupId,
                    groupActive,
                    countedGroupLimit,
                    transcodeKind);
                if (victim is not null)
                {
                    evictedReplaced = RemoveEvictedLocked(existing!, victim);
                    evicted = victim;
                    groupActive = countedGroupId is not null && _byGroup.TryGetValue(countedGroupId, out var updatedGroup)
                        ? updatedGroup
                        : 0;
                }
                else
                {
                    return StreamRegistrationResult.Rejected(
                        userBlocked
                            ? StreamRegistrationStatus.UserLimitReached
                            : StreamRegistrationStatus.GroupLimitReached);
                }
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
                countedGroupId,
                tokenKey);

            if (existing is null)
            {
                existing = new Dictionary<Guid, StreamRegistration>();
                _byUser[siloUserId] = existing;
            }

            existing[connectionId] = registration;
            if (tokenKey is not null)
            {
                AddTokenKeyLocked(tokenKey, registration);
            }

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

            result = new StreamRegistrationResult(StreamRegistrationStatus.Registered, registration);
        }

        if (evictedReplaced is not null)
        {
            Cancel(evictedReplaced);
        }

        if (evicted is not null)
        {
            Cancel(evicted);
        }

        return result;
    }

    /// <summary>
    /// Transfers the concurrency slot of a running <c>.ts</c> stream (found by its token key)
    /// to a new HLS registration in one step under the lock. User, group, global and transcode
    /// counts do not change, no limit is checked, and the old registration no longer owns a slot.
    /// The old stream stays linked to the new registration until <see cref="EndReplacedGrace"/>,
    /// <see cref="ReturnSlot"/>, or the end of the new registration.
    /// </summary>
    internal bool TryTakeOverSlot(
        string replacedTokenKey,
        string siloUserId,
        out StreamRegistration? newRegistration)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(replacedTokenKey);
        ArgumentException.ThrowIfNullOrWhiteSpace(siloUserId);

        lock (_gate)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);

            if (!_byTokenKey.TryGetValue(replacedTokenKey, out var candidates))
            {
                newRegistration = null;
                return false;
            }

            StreamRegistration? target = null;
            var targetIndex = -1;
            for (var i = 0; i < candidates.Count; i++)
            {
                var candidate = candidates[i];
                if (candidate.OwnsSlot
                    && !candidate.Unregistered
                    && !candidate.IsCancellationRequested
                    && string.Equals(candidate.SiloUserId, siloUserId, StringComparison.Ordinal))
                {
                    target = candidate;
                    targetIndex = i;
                    break;
                }
            }

            if (target is null
                || !_byUser.TryGetValue(siloUserId, out var userActive)
                || !userActive.Remove(target.ConnectionId))
            {
                newRegistration = null;
                return false;
            }

            candidates.RemoveAt(targetIndex);
            if (candidates.Count == 0)
            {
                _byTokenKey.Remove(replacedTokenKey);
            }

            target.OwnsSlot = false;
            target.PausedAt = null;
            if (!_unslottedByUser.TryGetValue(siloUserId, out var unslotted))
            {
                unslotted = new Dictionary<Guid, StreamRegistration>();
                _unslottedByUser[siloUserId] = unslotted;
            }

            unslotted[target.ConnectionId] = target;

            var connectionId = Guid.NewGuid();
            var replacement = new StreamRegistration(
                this,
                siloUserId,
                connectionId,
                new CancellationTokenSource(),
                dispatcharrRecordingId: null,
                StreamRegistrationKind.Stream,
                target.TranscodeKind,
                target.GroupId,
                tokenKey: null)
            {
                ReplacedStream = target,
            };
            userActive[connectionId] = replacement;

            newRegistration = replacement;
            return true;
        }
    }

    /// <summary>
    /// Hands a taken-over slot back to the replaced <c>.ts</c> stream, which can then be replaced
    /// again. Does nothing when that stream has ended, was cancelled, or used up its grace period,
    /// or when <paramref name="takenOver"/> already released the slot; the caller still disposes
    /// <paramref name="takenOver"/>, which releases a slot that was not handed back.
    /// </summary>
    internal void ReturnSlot(StreamRegistration takenOver)
    {
        lock (_gate)
        {
            if (takenOver.Unregistered
                || takenOver.ReplacedStream is not { Unregistered: false, IsCancellationRequested: false } replaced
                || !_byUser.TryGetValue(takenOver.SiloUserId, out var userActive)
                || !userActive.Remove(takenOver.ConnectionId))
            {
                return;
            }

            takenOver.OwnsSlot = false;
            takenOver.Unregistered = true;
            takenOver.PausedAt = null;
            takenOver.ReplacedStream = null;

            if (_unslottedByUser.TryGetValue(replaced.SiloUserId, out var unslotted)
                && unslotted.Remove(replaced.ConnectionId)
                && unslotted.Count == 0)
            {
                _unslottedByUser.Remove(replaced.SiloUserId);
            }

            replaced.OwnsSlot = true;
            userActive[replaced.ConnectionId] = replaced;
            if (replaced.TokenKey is not null)
            {
                AddTokenKeyLocked(replaced.TokenKey, replaced);
            }
        }
    }

    /// <summary>
    /// Cancels the <c>.ts</c> stream that <paramref name="takenOver"/> replaced once its grace
    /// period is over. Does nothing when the slot was handed back or the registration ended first.
    /// </summary>
    internal void EndReplacedGrace(StreamRegistration takenOver)
    {
        StreamRegistration? replaced;
        lock (_gate)
        {
            replaced = takenOver.ReplacedStream;
            takenOver.ReplacedStream = null;
        }

        if (replaced is not null)
        {
            Cancel(replaced);
        }
    }

    internal void MarkPaused(StreamRegistration registration, DateTimeOffset pausedAt)
    {
        lock (_gate)
        {
            if (!registration.Unregistered && registration.OwnsSlot && registration.PausedAt is null)
            {
                registration.PausedAt = pausedAt;
            }
        }
    }

    internal void ClearPaused(StreamRegistration registration)
    {
        lock (_gate)
        {
            registration.PausedAt = null;
        }
    }

    /// <summary>
    /// Records the backend, source channel and resolved upstream channel on a live stream
    /// registration under the registry lock. DVR registrations stay null.
    /// </summary>
    internal void SetResolvedChannel(
        StreamRegistration registration,
        string backendId,
        int sourceChannelId,
        int upstreamChannelId)
    {
        ArgumentNullException.ThrowIfNull(registration);
        ArgumentException.ThrowIfNullOrWhiteSpace(backendId);
        ArgumentOutOfRangeException.ThrowIfLessThanOrEqual(sourceChannelId, 0);
        ArgumentOutOfRangeException.ThrowIfLessThanOrEqual(upstreamChannelId, 0);

        lock (_gate)
        {
            if (registration.Unregistered
                || registration.Kind != StreamRegistrationKind.Stream
                || registration.DispatcharrRecordingId is not null)
            {
                return;
            }

            registration.ResolvedBackendId = backendId;
            registration.ResolvedSourceChannelId = sourceChannelId;
            registration.ResolvedUpstreamChannelId = upstreamChannelId;
        }
    }

    internal (string? BackendId, int? SourceChannelId, int? UpstreamChannelId) GetResolvedChannel(
        StreamRegistration registration)
    {
        lock (_gate)
        {
            return (
                registration.ResolvedBackendId,
                registration.ResolvedSourceChannelId,
                registration.ResolvedUpstreamChannelId);
        }
    }

    /// <summary>
    /// Copies live stream registrations (both slotted and unslotted) on <paramref name="backendId"/>
    /// whose resolved upstream channel id equals their source channel id. Copy streams, DVR
    /// registrations, and unresolved registrations are excluded.
    /// </summary>
    internal IReadOnlyList<LiveStreamChannelCandidate> SnapshotSourceStreamCandidates(string backendId)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(backendId);

        List<LiveStreamChannelCandidate>? candidates = null;
        lock (_gate)
        {
            CollectSourceCandidatesLocked(_byUser, backendId, ref candidates);
            CollectSourceCandidatesLocked(_unslottedByUser, backendId, ref candidates);
        }

        return candidates is null ? [] : candidates;
    }

    /// <summary>
    /// Reports whether any registered live stream (slotted or unslotted) on
    /// <paramref name="backendId"/> plays from <paramref name="upstreamChannelId"/>. A cancelled
    /// stream counts until it has unregistered.
    /// </summary>
    internal bool HasStreamOnUpstreamChannel(string backendId, int upstreamChannelId)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(backendId);

        lock (_gate)
        {
            return HasUpstreamLocked(_byUser, backendId, upstreamChannelId)
                || HasUpstreamLocked(_unslottedByUser, backendId, upstreamChannelId);
        }
    }

    private static bool HasUpstreamLocked(
        Dictionary<string, Dictionary<Guid, StreamRegistration>> table,
        string backendId,
        int upstreamChannelId)
    {
        foreach (var userRegs in table.Values)
        {
            foreach (var reg in userRegs.Values)
            {
                if (IsOnUpstreamLocked(reg, backendId, upstreamChannelId))
                {
                    return true;
                }
            }
        }

        return false;
    }

    /// <summary>
    /// Cancels a single live stream registration (slotted or unslotted) only if it is still
    /// live for <paramref name="siloUserId"/> with <paramref name="expectedUpstreamChannelId"/>.
    /// Cancellation runs outside the registry lock so callbacks (such as HLS session disposal)
    /// can safely re-enter the registry.
    /// </summary>
    internal bool TryCancelConnection(
        string siloUserId,
        Guid connectionId,
        int expectedUpstreamChannelId)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(siloUserId);

        StreamRegistration? target = null;
        lock (_gate)
        {
            if (_byUser.TryGetValue(siloUserId, out var active)
                && active.TryGetValue(connectionId, out var activeReg)
                && !activeReg.Unregistered
                && !activeReg.IsCancellationRequested
                && activeReg.ResolvedUpstreamChannelId == expectedUpstreamChannelId)
            {
                target = activeReg;
            }
            else if (_unslottedByUser.TryGetValue(siloUserId, out var unslotted)
                && unslotted.TryGetValue(connectionId, out var unslottedReg)
                && !unslottedReg.Unregistered
                && !unslottedReg.IsCancellationRequested
                && unslottedReg.ResolvedUpstreamChannelId == expectedUpstreamChannelId)
            {
                target = unslottedReg;
            }
        }

        if (target is null)
        {
            return false;
        }

        Cancel(target);
        return true;
    }

    /// <summary>
    /// Cancels every live stream (slotted or unslotted, <c>.ts</c> or HLS) on
    /// <paramref name="backendId"/> that plays from <paramref name="upstreamChannelId"/>.
    /// </summary>
    /// <returns>How many streams were cancelled by this call.</returns>
    internal int CancelUpstreamChannel(string backendId, int upstreamChannelId)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(backendId);

        List<StreamRegistration> cancelled;
        lock (_gate)
        {
            cancelled =
            [
                .. _byUser.Values.Concat(_unslottedByUser.Values)
                    .SelectMany(static registrations => registrations.Values)
                    .Where(registration => !registration.IsCancellationRequested
                        && IsOnUpstreamLocked(registration, backendId, upstreamChannelId)),
            ];
        }

        foreach (var registration in cancelled)
        {
            Cancel(registration);
        }

        return cancelled.Count;
    }

    private static bool IsOnUpstreamLocked(
        StreamRegistration registration,
        string backendId,
        int upstreamChannelId) =>
        !registration.Unregistered
        && registration.ResolvedUpstreamChannelId == upstreamChannelId
        && string.Equals(registration.ResolvedBackendId, backendId, StringComparison.Ordinal);

    private static void CollectSourceCandidatesLocked(
        Dictionary<string, Dictionary<Guid, StreamRegistration>> table,
        string backendId,
        ref List<LiveStreamChannelCandidate>? candidates)
    {
        foreach (var userRegs in table.Values)
        {
            foreach (var reg in userRegs.Values)
            {
                if (reg.Unregistered
                    || reg.IsCancellationRequested
                    || reg.DispatcharrRecordingId is not null
                    || reg.Kind != StreamRegistrationKind.Stream
                    || reg.ResolvedSourceChannelId is not int sourceId
                    || reg.ResolvedUpstreamChannelId is not int upstreamId
                    || upstreamId != sourceId
                    || !string.Equals(reg.ResolvedBackendId, backendId, StringComparison.Ordinal))
                {
                    continue;
                }

                candidates ??= [];
                candidates.Add(new LiveStreamChannelCandidate(
                    reg.SiloUserId,
                    reg.ConnectionId,
                    reg.ResolvedBackendId!,
                    sourceId,
                    upstreamId));
            }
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

            if (_unslottedByUser.TryGetValue(siloUserId, out var unslotted) && unslotted.Count > 0)
            {
                cancelled.AddRange(unslotted.Values);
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
                .. _unslottedByUser.Values.SelectMany(static active => active.Values),
                .. _segmentsByUser.Values.SelectMany(static active => active.Values),
            ];
        }

        foreach (var registration in cancelled)
        {
            Cancel(registration);
        }

        return cancelled.Count;
    }

    /// <summary>
    /// Releases the registration's slot once. A stream it replaced that may still be running no
    /// longer has a slot covering it, so it is cancelled, outside the lock.
    /// </summary>
    internal void Unregister(StreamRegistration registration)
    {
        StreamRegistration? replaced;
        lock (_gate)
        {
            if (registration.Unregistered)
            {
                return;
            }

            registration.Unregistered = true;
            registration.PausedAt = null;
            replaced = registration.ReplacedStream;
            registration.ReplacedStream = null;

            if (registration.Kind == StreamRegistrationKind.DvrSegment)
            {
                if (!_segmentsByUser.TryGetValue(registration.SiloUserId, out var activeSegments)
                    || !activeSegments.Remove(registration.ConnectionId, out var segmentRegistration))
                {
                    return;
                }

                _activeSegmentCount--;
                DecrementGroupCount(_segmentsByGroup, segmentRegistration.GroupId);
                if (activeSegments.Count == 0)
                {
                    _segmentsByUser.Remove(registration.SiloUserId);
                }

                return;
            }

            if (!registration.OwnsSlot)
            {
                if (_unslottedByUser.TryGetValue(registration.SiloUserId, out var unslotted)
                    && unslotted.Remove(registration.ConnectionId)
                    && unslotted.Count == 0)
                {
                    _unslottedByUser.Remove(registration.SiloUserId);
                }

                return;
            }

            if (!_byUser.TryGetValue(registration.SiloUserId, out var active)
                || !active.Remove(registration.ConnectionId))
            {
                return;
            }

            if (registration.TokenKey is not null)
            {
                RemoveTokenKeyLocked(registration.TokenKey, registration);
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
                _byUser.Remove(registration.SiloUserId);
            }
        }

        if (replaced is not null)
        {
            Cancel(replaced);
        }
    }

    private StreamRegistration? FindEvictablePausedLocked(
        Dictionary<Guid, StreamRegistration>? userActive,
        int userCount,
        int userStreamLimit,
        string? countedGroupId,
        int groupActive,
        int countedGroupLimit,
        StreamTranscodeKind requestedTranscodeKind)
    {
        if (userActive is null || userActive.Count == 0)
        {
            return null;
        }

        StreamRegistration? oldest = null;
        foreach (var reg in userActive.Values)
        {
            if (reg.PausedAt is not { } pausedAt || !reg.OwnsSlot || reg.Unregistered)
            {
                continue;
            }

            if (userCount - 1 >= userStreamLimit)
            {
                continue;
            }

            if (countedGroupId is not null)
            {
                var groupAfter = string.Equals(reg.GroupId, countedGroupId, StringComparison.Ordinal)
                    ? groupActive - 1
                    : groupActive;
                if (groupAfter >= countedGroupLimit)
                {
                    continue;
                }
            }

            if (_activeCount - 1 >= _maxStreams)
            {
                continue;
            }

            if (requestedTranscodeKind == StreamTranscodeKind.Video)
            {
                var videoAfter = _activeTranscodes - (reg.TranscodeKind == StreamTranscodeKind.Video ? 1 : 0);
                if (videoAfter >= _maxTranscodes)
                {
                    continue;
                }
            }
            else if (requestedTranscodeKind == StreamTranscodeKind.Audio)
            {
                var audioAfter = _activeAudioTranscodes - (reg.TranscodeKind == StreamTranscodeKind.Audio ? 1 : 0);
                if (audioAfter >= _maxAudioTranscodes)
                {
                    continue;
                }
            }

            if (oldest is null || pausedAt < oldest.PausedAt!.Value)
            {
                oldest = reg;
            }
        }

        return oldest;
    }

    /// <summary>Releases the victim's slot and returns the stream it replaced, if any, for the caller to cancel.</summary>
    private StreamRegistration? RemoveEvictedLocked(
        Dictionary<Guid, StreamRegistration> userActive,
        StreamRegistration victim)
    {
        var replaced = victim.ReplacedStream;
        victim.ReplacedStream = null;
        userActive.Remove(victim.ConnectionId);
        victim.OwnsSlot = false;
        victim.Unregistered = true;
        victim.PausedAt = null;

        if (victim.TokenKey is not null)
        {
            RemoveTokenKeyLocked(victim.TokenKey, victim);
        }

        _activeCount--;
        if (victim.TranscodeKind == StreamTranscodeKind.Video)
        {
            _activeTranscodes--;
        }
        else if (victim.TranscodeKind == StreamTranscodeKind.Audio)
        {
            _activeAudioTranscodes--;
        }

        DecrementGroupCount(_byGroup, victim.GroupId);
        return replaced;
    }

    private void AddTokenKeyLocked(string tokenKey, StreamRegistration registration)
    {
        if (!_byTokenKey.TryGetValue(tokenKey, out var list))
        {
            list = [];
            _byTokenKey[tokenKey] = list;
        }

        list.Add(registration);
    }

    private void RemoveTokenKeyLocked(string tokenKey, StreamRegistration registration)
    {
        if (!_byTokenKey.TryGetValue(tokenKey, out var list))
        {
            return;
        }

        list.Remove(registration);
        if (list.Count == 0)
        {
            _byTokenKey.Remove(tokenKey);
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
