// SPDX-License-Identifier: AGPL-3.0-or-later
using System.Buffers;
using System.Collections.Concurrent;
using System.Data.Common;
using System.Globalization;
using System.Net;
using Grainwave.LiveGateway.Auth;
using Grainwave.LiveGateway.Backends;
using Grainwave.LiveGateway.Configuration;
using Grainwave.LiveGateway.Providers;
using Grainwave.LiveGateway.Provisioning;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Grainwave.LiveGateway.Streams;

/// <summary>
/// Relays a channel as HLS for devices that cannot play a progressive MPEG-TS stream,
/// chiefly a Google Cast receiver, and for paused Live TV sessions. Dispatcharr cuts the
/// HLS itself (keyframe-aligned transport-stream segments, no re-encode); this gateway
/// opens that session on the user's behalf with the Xtream-Codes credentials, which never
/// reach the client, and passes playlist and segments through under the gateway's own
/// signed session token.
/// <para>
/// A session holds one stream slot (and one transcode slot for a variant) from its first
/// playlist request until it has been idle for <see cref="IdleSeconds"/>, because HLS is
/// pull-based and has no connection whose close would release the slot. While paused, the
/// gateway keeps the upstream buffer alive by fetching its playlist every
/// <see cref="PauseKeepaliveIntervalSeconds"/> seconds and suspends the idle rule.
/// </para>
/// </summary>
public sealed class HlsRelay : IDisposable
{
    public const string HttpClientName = StreamRelay.HttpClientName;

    /// <summary>How long an unpaused session may go without a playlist or segment request before its slot is freed.</summary>
    public const int IdleSeconds = 45;

    /// <summary>How long a <c>.ts</c> → HLS slot hand-over stays valid after issuance.</summary>
    public const int HandoverLifetimeSeconds = 60;

    /// <summary>How long the replaced <c>.ts</c> stream may keep running after HLS takes over its slot.</summary>
    public const int ReplacedGraceSeconds = 15;

    /// <summary>Interval between upstream keepalive playlist fetches while a session is paused.</summary>
    public const int PauseKeepaliveIntervalSeconds = 4;

    /// <summary>Per-round timeout for an upstream keepalive playlist fetch.</summary>
    public const int PauseKeepaliveTimeoutSeconds = 5;

    /// <summary>Extra time beyond <c>GRAINWAVE_LIVE_PAUSE_SECONDS</c> before a continuous pause is ended.</summary>
    public const int PauseMaxGraceSeconds = 300;

    /// <summary>Maximum time allowed for Dispatcharr to answer an upstream HLS open.</summary>
    public const int UpstreamOpenTimeoutSeconds = 20;

    private static readonly TimeSpan SweepInterval = TimeSpan.FromSeconds(10);

    private const int MaxRegistrationAttempts = 3;

    private readonly IHttpClientFactory _httpClientFactory;
    private readonly IBackendRegistry _backends;
    private readonly ActiveStreamRegistry _activeStreams;
    private readonly TimeProvider _clock;
    private readonly ILogger<HlsRelay> _logger;
    private readonly IStreamAccountDirectory? _accounts;
    private readonly IProviderChannelResolver? _providerResolver;
    private readonly int _livePauseSeconds;
    private readonly ConcurrentDictionary<string, HlsSession> _sessions = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, EndedSession> _ended = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, PendingHandover> _pendingHandovers = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, StreamRegistration> _opening = new(StringComparer.Ordinal);
    private readonly Dictionary<string, CreateGateEntry> _createGates = new(StringComparer.Ordinal);
    private readonly ITimer _sweeper;

    public HlsRelay(
        IHttpClientFactory httpClientFactory,
        IBackendRegistry backends,
        ActiveStreamRegistry activeStreams,
        TimeProvider clock,
        ILogger<HlsRelay> logger,
        IStreamAccountDirectory? accounts = null,
        IOptions<GatewayOptions>? options = null,
        IProviderChannelResolver? providerResolver = null)
    {
        _httpClientFactory = httpClientFactory;
        _backends = backends;
        _activeStreams = activeStreams;
        _clock = clock;
        _logger = logger;
        _accounts = accounts;
        _providerResolver = providerResolver;
        _livePauseSeconds = options?.Value.LivePauseSeconds ?? GatewayOptions.DefaultLivePauseSeconds;
        _sweeper = _clock.CreateTimer(_ => Sweep(), state: null, SweepInterval, SweepInterval);
    }

    internal int SessionCount => _sessions.Count;

    internal int CreateGateCount
    {
        get
        {
            lock (_createGates)
            {
                return _createGates.Count;
            }
        }
    }

    /// <summary>
    /// Remembers a single-use <c>.ts</c> → HLS hand-over against <paramref name="hlsSessionToken"/>
    /// for <see cref="HandoverLifetimeSeconds"/> seconds. Only the digest of the replaced token is kept.
    /// Nothing is remembered when live pause is disabled.
    /// </summary>
    public void RegisterHandover(string hlsSessionToken, string replacedTsToken)
    {
        if (_livePauseSeconds <= 0)
        {
            return;
        }

        var replacedKey = ActiveStreamRegistry.ComputeTokenKey(replacedTsToken);
        _pendingHandovers[hlsSessionToken] = new PendingHandover(replacedKey, _clock.GetUtcNow());
    }

    /// <summary>Serves <c>index.m3u8</c> for the session behind <paramref name="sessionToken"/>, opening it on first use.</summary>
    public async Task<StreamRelayStatus> RelayPlaylistAsync(
        HttpContext context,
        string sessionToken,
        StreamToken token,
        StreamAccount account)
    {
        if (_ended.ContainsKey(sessionToken))
        {
            context.Response.StatusCode = StatusCodes.Status404NotFound;
            return StreamRelayStatus.UpstreamUnavailable;
        }

        var session = await GetOrCreateSessionAsync(context, sessionToken, token, account);
        if (session is null)
        {
            return StreamRelayStatus.UpstreamRejected;
        }

        return await ForwardAsync(
            context,
            session,
            $"proxy/hls/{session.UpstreamToken}/index.m3u8",
            "application/vnd.apple.mpegurl",
            token);
    }

    /// <summary>Serves one segment. A session that does not exist (never opened, swept, or lost to a restart) is a 404.</summary>
    public async Task<StreamRelayStatus> RelaySegmentAsync(
        HttpContext context,
        string sessionToken,
        StreamToken token,
        int sequence)
    {
        if (!_sessions.TryGetValue(sessionToken, out var session) || session.Registration.IsCancellationRequested)
        {
            context.Response.StatusCode = StatusCodes.Status404NotFound;
            return StreamRelayStatus.UpstreamUnavailable;
        }

        return await ForwardAsync(
            context,
            session,
            string.Create(CultureInfo.InvariantCulture, $"proxy/hls/{session.UpstreamToken}/{sequence}.ts"),
            "video/mp2t",
            token);
    }

    /// <summary>
    /// Marks a running HLS session paused and starts its upstream keepalive loop. Idempotent;
    /// returns <c>false</c> when live pause is disabled or no running session exists.
    /// </summary>
    public bool PauseSession(string sessionToken)
    {
        if (_livePauseSeconds <= 0
            || !_sessions.TryGetValue(sessionToken, out var session)
            || session.Registration.IsCancellationRequested)
        {
            return false;
        }

        CancellationTokenSource? pauseCts = null;
        DateTimeOffset pausedSince = default;

        lock (session.PauseGate)
        {
            if (session.Ended || session.Registration.IsCancellationRequested)
            {
                return false;
            }

            if (session.PausedSince is not null)
            {
                return true;
            }

            pausedSince = _clock.GetUtcNow();
            session.PausedSince = pausedSince;
            pauseCts = CancellationTokenSource.CreateLinkedTokenSource(session.Registration.CancellationToken);
            session.PauseCts = pauseCts;
            _activeStreams.MarkPaused(session.Registration, pausedSince);
        }

        _ = RunPauseKeepaliveAsync(sessionToken, session, pauseCts, pausedSince);
        return true;
    }

    /// <summary>
    /// Stops a session's pause keepalive loop and restarts the 45 s idle clock from now.
    /// Idempotent; returns <c>false</c> when live pause is disabled or no running session exists.
    /// </summary>
    public bool ResumeSession(string sessionToken)
    {
        if (_livePauseSeconds <= 0
            || !_sessions.TryGetValue(sessionToken, out var session)
            || session.Registration.IsCancellationRequested)
        {
            return false;
        }

        CancellationTokenSource? toCancel = null;
        var now = _clock.GetUtcNow();

        lock (session.PauseGate)
        {
            if (session.Ended || session.Registration.IsCancellationRequested)
            {
                return false;
            }

            session.Touch(now);
            if (session.PausedSince is not null)
            {
                session.PausedSince = null;
                toCancel = session.PauseCts;
                session.PauseCts = null;
                _activeStreams.ClearPaused(session.Registration);
            }
        }

        CancelSafely(toCancel);
        return true;
    }

    /// <summary>
    /// Frees the session's stream slot before returning. Works while paused or still opening, and
    /// a session that is already gone is not an error. A replaced <c>.ts</c> stream still in its
    /// grace period is cancelled, or gets its slot back when <paramref name="returnSlot"/> is set.
    /// </summary>
    public async Task EndSessionAsync(string sessionToken, bool returnSlot = false)
    {
        // Remember the token so a receiver still polling the old playlist cannot reopen the session
        // and take a slot back. Entries are dropped by the sweep once they are older than the token lifetime.
        _ended[sessionToken] = new EndedSession(_clock.GetUtcNow(), returnSlot);

        // A session still opening upstream already holds its slot. The opener publishes to _sessions
        // before it leaves _opening, so looking here first cannot miss it.
        if (_opening.TryGetValue(sessionToken, out var opening))
        {
            if (returnSlot)
            {
                _activeStreams.ReturnSlot(opening);
            }

            _activeStreams.Unregister(opening);
            opening.Cancel();
        }

        if (_sessions.TryGetValue(sessionToken, out var session))
        {
            await EndSessionAsync(sessionToken, session, returnSlot);
        }
    }

    private async Task<HlsSession?> GetOrCreateSessionAsync(
        HttpContext context,
        string sessionToken,
        StreamToken token,
        StreamAccount account)
    {
        if (_sessions.TryGetValue(sessionToken, out var existing) && !existing.Registration.IsCancellationRequested)
        {
            return existing;
        }

        var backend = _backends.Find(token.BackendId);
        if (backend is null
            || string.IsNullOrEmpty(account.DispatcharrUsername)
            || string.IsNullOrEmpty(account.XcPassword))
        {
            await StreamRelay.WriteJsonAsync(
                context,
                StatusCodes.Status503ServiceUnavailable,
                new StreamRelayError(StreamRelayError.BackendUnavailable));
            return null;
        }

        using (await AcquireCreateGateAsync(sessionToken, context.RequestAborted))
        {
            if (_ended.ContainsKey(sessionToken))
            {
                context.Response.StatusCode = StatusCodes.Status404NotFound;
                return null;
            }

            if (_sessions.TryGetValue(sessionToken, out existing))
            {
                if (!existing.Registration.IsCancellationRequested)
                {
                    return existing;
                }

                // Its cancellation callback is ending it right now, and a cancelled session stays ended.
                await EndSessionAsync(sessionToken, existing);
                context.Response.StatusCode = StatusCodes.Status404NotFound;
                return null;
            }

            PendingHandover? handover = null;
            if (_pendingHandovers.TryRemove(sessionToken, out var candidateHandover)
                && _clock.GetUtcNow() - candidateHandover.CreatedAt <= TimeSpan.FromSeconds(HandoverLifetimeSeconds))
            {
                handover = candidateHandover;
            }

            // Hold ownership of the active registration until it is handed off to _sessions so
            // any cancellation or store exception during re-check or upstream open frees or returns the slot.
            StreamRegistration? pendingRegistration = null;
            try
            {
                StreamRegistration? registration = null;
                var tookOverSlot = false;
                var currentAccount = account;
                var lastChangeWasGroup = false;

                if (handover is not null
                    && _activeStreams.TryTakeOverSlot(
                        handover.ReplacedTokenKey,
                        currentAccount.SiloUserId,
                        out var takenOver))
                {
                    pendingRegistration = takenOver!;
                    tookOverSlot = true;
                    _opening[sessionToken] = pendingRegistration;

                    // A DELETE that looked before this registration was published could not free its slot.
                    if (_ended.ContainsKey(sessionToken))
                    {
                        context.Response.StatusCode = StatusCodes.Status404NotFound;
                        return null;
                    }

                    if (_accounts is not null)
                    {
                        var confirmedAccount = await _accounts.FindAsync(token.SiloUserId, context.RequestAborted);
                        if (confirmedAccount is null
                            || !confirmedAccount.Enabled
                            || !string.Equals(confirmedAccount.BackendId, token.BackendId, StringComparison.Ordinal)
                            || confirmedAccount.RevocationEpoch != token.RevocationEpoch
                            || pendingRegistration.IsCancellationRequested)
                        {
                            await pendingRegistration.DisposeAsync();
                            pendingRegistration = null;
                            await GatewayProblem.WriteAsync(
                                context,
                                StatusCodes.Status401Unauthorized,
                                SiloAuthFailureCodes.InvalidCredential,
                                context.RequestAborted);
                            return null;
                        }

                        currentAccount = confirmedAccount;
                    }

                    registration = pendingRegistration;
                }
                else
                {
                    for (var attempt = 0; attempt < MaxRegistrationAttempts; attempt++)
                    {
                        var registered = _activeStreams.TryRegister(
                            currentAccount.SiloUserId,
                            currentAccount.StreamLimit,
                            dispatcharrRecordingId: null,
                            transcodeKind: StreamVariants.TranscodeKindFor(token.Variant),
                            groupId: currentAccount.GroupId,
                            groupStreamLimit: currentAccount.GroupLimit);
                        if (registered.Status != StreamRegistrationStatus.Registered || registered.Registration is null)
                        {
                            var reason = registered.Status switch
                            {
                                StreamRegistrationStatus.UserLimitReached => StreamRelayError.UserLimitReached,
                                StreamRegistrationStatus.GroupLimitReached => StreamRelayError.GroupLimitReached,
                                StreamRegistrationStatus.TranscodeLimitReached => StreamRelayError.TranscodeLimitReached,
                                StreamRegistrationStatus.AudioTranscodeLimitReached => StreamRelayError.AudioTranscodeLimitReached,
                                _ => StreamRelayError.GlobalLimitReached,
                            };
                            await StreamRelay.WriteJsonAsync(
                                context,
                                StatusCodes.Status429TooManyRequests,
                                new StreamRelayError(reason));
                            return null;
                        }

                        pendingRegistration = registered.Registration;
                        _opening[sessionToken] = pendingRegistration;

                        if (_ended.ContainsKey(sessionToken))
                        {
                            context.Response.StatusCode = StatusCodes.Status404NotFound;
                            return null;
                        }

                        if (_accounts is null)
                        {
                            registration = pendingRegistration;
                            break;
                        }

                        // Post-registration re-check closes the race between account read and TryRegister
                        // for both revocations and concurrent group membership / limit changes.
                        var confirmedAccount = await _accounts.FindAsync(token.SiloUserId, context.RequestAborted);
                        if (confirmedAccount is null
                            || !confirmedAccount.Enabled
                            || !string.Equals(confirmedAccount.BackendId, token.BackendId, StringComparison.Ordinal)
                            || confirmedAccount.RevocationEpoch != token.RevocationEpoch
                            || pendingRegistration.IsCancellationRequested)
                        {
                            await pendingRegistration.DisposeAsync();
                            pendingRegistration = null;
                            await GatewayProblem.WriteAsync(
                                context,
                                StatusCodes.Status401Unauthorized,
                                SiloAuthFailureCodes.InvalidCredential,
                                context.RequestAborted);
                            return null;
                        }

                        if (HasSameEnforcementLimits(currentAccount, confirmedAccount))
                        {
                            currentAccount = confirmedAccount;
                            registration = pendingRegistration;
                            break;
                        }

                        lastChangeWasGroup = !string.Equals(currentAccount.GroupId, confirmedAccount.GroupId, StringComparison.Ordinal)
                            || currentAccount.GroupLimit != confirmedAccount.GroupLimit;
                        await pendingRegistration.DisposeAsync();
                        pendingRegistration = null;
                        currentAccount = confirmedAccount;
                    }
                }

                if (registration is null)
                {
                    await StreamRelay.WriteJsonAsync(
                        context,
                        StatusCodes.Status429TooManyRequests,
                        new StreamRelayError(lastChangeWasGroup
                            ? StreamRelayError.GroupLimitReached
                            : StreamRelayError.UserLimitReached));
                    return null;
                }

                if (_ended.ContainsKey(sessionToken))
                {
                    ReturnSlotUnlessDeleted(sessionToken, registration);
                    await registration.DisposeAsync();
                    pendingRegistration = null;
                    context.Response.StatusCode = StatusCodes.Status404NotFound;
                    return null;
                }

                int upstreamChannelId;
                if (currentAccount.EffectiveProviderList is { } effectiveList)
                {
                    var resolution = await ResolveUpstreamChannelAsync(
                        backend.Id,
                        effectiveList,
                        token.ChannelId,
                        registration,
                        context.RequestAborted);
                    if (_ended.ContainsKey(sessionToken))
                    {
                        ReturnSlotUnlessDeleted(sessionToken, registration);
                        await registration.DisposeAsync();
                        pendingRegistration = null;
                        context.Response.StatusCode = StatusCodes.Status404NotFound;
                        return null;
                    }

                    if (!resolution.IsAllowed
                        || resolution.UpstreamChannelId is not int resolvedId
                        || registration.IsCancellationRequested)
                    {
                        if (resolution.IsTemporarilyUnavailable && !registration.IsCancellationRequested)
                        {
                            ReturnSlotUnlessDeleted(sessionToken, registration);
                        }

                        await registration.DisposeAsync();
                        pendingRegistration = null;
                        await StreamRelay.WriteJsonAsync(
                            context,
                            StatusCodes.Status503ServiceUnavailable,
                            new StreamRelayError(StreamRelayError.BackendUnavailable));
                        return null;
                    }

                    upstreamChannelId = resolvedId;
                }
                else
                {
                    upstreamChannelId = token.ChannelId;
                }

                _activeStreams.SetResolvedChannel(registration, backend.Id, token.ChannelId, upstreamChannelId);

                var upstreamToken = _ended.ContainsKey(sessionToken) || registration.IsCancellationRequested
                    ? null
                    : await OpenUpstreamAsync(backend, currentAccount, token, upstreamChannelId, registration, context);
                if (_ended.ContainsKey(sessionToken))
                {
                    ReturnSlotUnlessDeleted(sessionToken, registration);
                    await registration.DisposeAsync();
                    pendingRegistration = null;
                    context.Response.StatusCode = StatusCodes.Status404NotFound;
                    return null;
                }

                if (upstreamToken is null)
                {
                    ReturnSlotUnlessDeleted(sessionToken, registration);
                    await registration.DisposeAsync();
                    pendingRegistration = null;
                    await StreamRelay.WriteJsonAsync(
                        context,
                        StatusCodes.Status503ServiceUnavailable,
                        new StreamRelayError(StreamRelayError.BackendUnavailable));
                    return null;
                }

                var session = new HlsSession(upstreamToken, registration, token, _clock.GetUtcNow());
                _sessions[sessionToken] = session;
                pendingRegistration = null;
                session.AttachCancellationCallback(registration.CancellationToken.Register(
                    static state =>
                    {
                        var (relay, key, target) = ((HlsRelay, string, HlsSession))state!;
                        _ = relay.EndSessionAsync(key, target);
                    },
                    (this, sessionToken, session)));

                if (session.Registration.IsCancellationRequested)
                {
                    await EndSessionAsync(sessionToken, session);
                    context.Response.StatusCode = StatusCodes.Status404NotFound;
                    return null;
                }

                if (tookOverSlot)
                {
                    StartReplacedGrace(session);
                }

                return session;
            }
            finally
            {
                _opening.TryRemove(sessionToken, out _);
                if (pendingRegistration is not null)
                {
                    ReturnSlotUnlessDeleted(sessionToken, pendingRegistration);
                    await pendingRegistration.DisposeAsync();
                }
            }
        }
    }

    /// <summary>A failed open gives the slot back to the replaced stream, unless a plain DELETE ended it meanwhile.</summary>
    private void ReturnSlotUnlessDeleted(string sessionToken, StreamRegistration registration)
    {
        if (!_ended.TryGetValue(sessionToken, out var ended) || ended.ReturnSlot)
        {
            _activeStreams.ReturnSlot(registration);
        }
    }

    private void StartReplacedGrace(HlsSession session)
    {
        lock (session.PauseGate)
        {
            // A session that already ended has cancelled the replaced stream or given its slot back.
            if (session.Ended)
            {
                return;
            }

            session.GraceTimer = _clock.CreateTimer(
                static state =>
                {
                    var (activeStreams, registration) = ((ActiveStreamRegistry, StreamRegistration))state!;
                    activeStreams.EndReplacedGrace(registration);
                },
                (_activeStreams, session.Registration),
                TimeSpan.FromSeconds(ReplacedGraceSeconds),
                Timeout.InfiniteTimeSpan);
        }
    }

    private async Task RunPauseKeepaliveAsync(
        string sessionToken,
        HlsSession session,
        CancellationTokenSource pauseCts,
        DateTimeOffset pausedSince)
    {
        var ct = pauseCts.Token;
        var maxPauseDuration = TimeSpan.FromSeconds(_livePauseSeconds + PauseMaxGraceSeconds);
        try
        {
            while (!ct.IsCancellationRequested)
            {
                await Task.Delay(TimeSpan.FromSeconds(PauseKeepaliveIntervalSeconds), _clock, ct);
                if (ct.IsCancellationRequested)
                {
                    return;
                }

                var now = _clock.GetUtcNow();
                if (session.Registration.IsCancellationRequested
                    || now.ToUnixTimeSeconds() >= session.ExpiresAtUnixSeconds
                    || now - pausedSince >= maxPauseDuration)
                {
                    await EndSessionAsync(sessionToken, session);
                    return;
                }

                if (_accounts is not null)
                {
                    var authorized = true;
                    try
                    {
                        var account = await _accounts.FindAsync(session.Token.SiloUserId, ct);
                        authorized = account is { Enabled: true }
                            && string.Equals(account.BackendId, session.Token.BackendId, StringComparison.Ordinal)
                            && account.RevocationEpoch == session.Token.RevocationEpoch;
                    }
                    catch (Exception ex) when (ex is DbException or IOException or TimeoutException)
                    {
                        // Transient store error: check again next round, but still fetch the playlist now
                        // so the upstream history survives. CancelUser ends a revoked session regardless.
                        _logger.LogWarning(
                            "HLS pause keepalive for user {SiloUserId} on channel {ChannelId} could not read the account: {ErrorType}",
                            session.Token.SiloUserId,
                            session.Token.ChannelId,
                            ex.GetType().Name);
                    }

                    if (!authorized)
                    {
                        await EndSessionAsync(sessionToken, session);
                        return;
                    }
                }

                var backend = _backends.Find(session.Token.BackendId);
                if (backend is null)
                {
                    continue;
                }

                var historyGone = await ProbeUpstreamPlaylistAsync(backend, session, ct);
                if (historyGone)
                {
                    await EndSessionAsync(sessionToken, session);
                    return;
                }
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            // Resumed, explicitly ended, evicted, or user revoked.
        }
        catch (Exception ex)
        {
            if (ct.IsCancellationRequested)
            {
                return;
            }

            // Nothing would keep the session alive or end it after this loop, so end it here.
            _logger.LogWarning(
                "HLS pause keepalive for user {SiloUserId} on channel {ChannelId} failed unexpectedly: {ErrorType}",
                session.Token.SiloUserId,
                session.Token.ChannelId,
                ex.GetType().Name);
            await EndSessionAsync(sessionToken, session);
        }
        finally
        {
            pauseCts.Dispose();
        }
    }

    private async Task<bool> ProbeUpstreamPlaylistAsync(
        DispatcharrBackendConfig backend,
        HlsSession session,
        CancellationToken pauseToken)
    {
        using var timeoutCts = new CancellationTokenSource(
            TimeSpan.FromSeconds(PauseKeepaliveTimeoutSeconds),
            _clock);
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(pauseToken, timeoutCts.Token);
        try
        {
            var client = _httpClientFactory.CreateClient(HttpClientName);
            using var request = new HttpRequestMessage(
                HttpMethod.Get,
                new Uri(
                    new Uri(backend.BaseUrl.TrimEnd('/') + "/", UriKind.Absolute),
                    $"proxy/hls/{session.UpstreamToken}/index.m3u8"));
            using var response = await client.SendAsync(
                request,
                HttpCompletionOption.ResponseHeadersRead,
                linked.Token);

            if (response.StatusCode is HttpStatusCode.NotFound or HttpStatusCode.Gone)
            {
                return true;
            }

            if (response.IsSuccessStatusCode)
            {
                await using var body = await response.Content.ReadAsStreamAsync(linked.Token);
                var buffer = ArrayPool<byte>.Shared.Rent(8192);
                try
                {
                    while (await body.ReadAsync(buffer.AsMemory(), linked.Token) > 0)
                    {
                    }
                }
                finally
                {
                    ArrayPool<byte>.Shared.Return(buffer);
                }
            }

            return false;
        }
        catch (OperationCanceledException) when (!pauseToken.IsCancellationRequested)
        {
            // Per-round timeout: retry on next round.
            return false;
        }
        catch (Exception ex) when (ex is HttpRequestException or IOException)
        {
            // Network error: retry on next round.
            return false;
        }
    }

    /// <summary>Ends one session for good: its token is remembered as ended and its slot is released.</summary>
    private ValueTask EndSessionAsync(string sessionToken, HlsSession session, bool returnSlot = false)
    {
        _ended[sessionToken] = new EndedSession(_clock.GetUtcNow(), returnSlot);
        _sessions.TryRemove(KeyValuePair.Create(sessionToken, session));
        return DisposeSessionAsync(session, returnSlot);
    }

    private async Task<ProviderChannelResolution> ResolveUpstreamChannelAsync(
        string backendId,
        ProviderList effectiveList,
        int sourceChannelId,
        StreamRegistration registration,
        CancellationToken requestAborted)
    {
        if (_providerResolver is null)
        {
            return ProviderChannelResolution.Denied;
        }

        using var linked = CancellationTokenSource.CreateLinkedTokenSource(
            requestAborted,
            registration.CancellationToken);
        try
        {
            return await _providerResolver.ResolveFreshAsync(
                backendId,
                effectiveList,
                sourceChannelId,
                linked.Token);
        }
        catch (OperationCanceledException) when (!requestAborted.IsCancellationRequested)
        {
            return ProviderChannelResolution.Denied;
        }
    }

    /// <summary>Asks Dispatcharr for an HLS session and returns the opaque token from its redirect, or null.</summary>
    private async Task<string?> OpenUpstreamAsync(
        DispatcharrBackendConfig backend,
        StreamAccount account,
        StreamToken token,
        int upstreamChannelId,
        StreamRegistration registration,
        HttpContext context)
    {
        ArgumentOutOfRangeException.ThrowIfLessThanOrEqual(upstreamChannelId, 0);

        var baseUri = new Uri(backend.BaseUrl.TrimEnd('/') + "/", UriKind.Absolute);
        var path = string.Create(
            CultureInfo.InvariantCulture,
            $"live/{Uri.EscapeDataString(account.DispatcharrUsername!)}/{Uri.EscapeDataString(account.XcPassword!)}/{upstreamChannelId}.m3u8");
        if (StreamVariants.IsTranscoded(token.Variant)
            && backend.OutputProfiles is { } profiles
            && profiles.TryGetValue(token.Variant, out var profileId))
        {
            path += string.Create(CultureInfo.InvariantCulture, $"?output_profile={profileId}");
        }

        using var timeoutCts = new CancellationTokenSource(
            TimeSpan.FromSeconds(UpstreamOpenTimeoutSeconds),
            _clock);
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(
            context.RequestAborted,
            registration.CancellationToken,
            timeoutCts.Token);
        try
        {
            var client = _httpClientFactory.CreateClient(HttpClientName);
            using var request = new HttpRequestMessage(HttpMethod.Get, new Uri(baseUri, path));
            using var response = await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, linked.Token);
            if (response.StatusCode is not (HttpStatusCode.Found or HttpStatusCode.Redirect or HttpStatusCode.TemporaryRedirect or HttpStatusCode.SeeOther))
            {
                _logger.LogWarning(
                    "Upstream HLS open for user {SiloUserId} on channel {ChannelId} answered {StatusCode}",
                    account.SiloUserId,
                    token.ChannelId,
                    (int)response.StatusCode);
                return null;
            }

            return ParseUpstreamToken(response.Headers.Location?.OriginalString);
        }
        catch (Exception ex) when (ex is HttpRequestException or OperationCanceledException)
        {
            _logger.LogWarning(
                "Upstream HLS open for user {SiloUserId} on channel {ChannelId} failed: {ErrorType}",
                account.SiloUserId,
                token.ChannelId,
                ex.GetType().Name);
            return null;
        }
    }

    /// <summary>Extracts the token from <c>/proxy/hls/{token}/index.m3u8</c>; null for any other shape.</summary>
    internal static string? ParseUpstreamToken(string? location)
    {
        if (string.IsNullOrWhiteSpace(location))
        {
            return null;
        }

        const string Marker = "/proxy/hls/";
        var start = location.IndexOf(Marker, StringComparison.Ordinal);
        if (start < 0)
        {
            return null;
        }

        var rest = location[(start + Marker.Length)..];
        var end = rest.IndexOf('/', StringComparison.Ordinal);
        if (end <= 0 || !rest.AsSpan(end).StartsWith("/index.m3u8", StringComparison.Ordinal))
        {
            return null;
        }

        var value = rest[..end];
        return value.All(static ch => char.IsAsciiLetterOrDigit(ch) || ch is '-' or '_') ? value : null;
    }

    private async Task<StreamRelayStatus> ForwardAsync(
        HttpContext context,
        HlsSession session,
        string upstreamPath,
        string contentType,
        StreamToken token)
    {
        session.Touch(_clock.GetUtcNow());
        var backend = _backends.Find(token.BackendId);
        if (backend is null)
        {
            context.Response.StatusCode = StatusCodes.Status503ServiceUnavailable;
            return StreamRelayStatus.UpstreamUnavailable;
        }

        using var linked = CancellationTokenSource.CreateLinkedTokenSource(
            context.RequestAborted,
            session.Registration.CancellationToken);
        var cancellationToken = linked.Token;
        try
        {
            var client = _httpClientFactory.CreateClient(HttpClientName);
            using var request = new HttpRequestMessage(
                HttpMethod.Get,
                new Uri(new Uri(backend.BaseUrl.TrimEnd('/') + "/", UriKind.Absolute), upstreamPath));
            using var upstream = await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, cancellationToken);
            if (!upstream.IsSuccessStatusCode)
            {
                context.Response.StatusCode = upstream.StatusCode == HttpStatusCode.NotFound
                    ? StatusCodes.Status404NotFound
                    : StatusCodes.Status503ServiceUnavailable;
                return StreamRelayStatus.UpstreamUnavailable;
            }

            context.Response.StatusCode = StatusCodes.Status200OK;
            context.Response.ContentType = contentType;
            context.Response.Headers.CacheControl = "no-store";
            context.Response.Headers.AccessControlAllowOrigin = "*";
            await context.Response.StartAsync(cancellationToken);

            await using var body = await upstream.Content.ReadAsStreamAsync(cancellationToken);
            var buffer = new byte[StreamRelay.CopyBufferBytes];
            int read;
            while ((read = await body.ReadAsync(buffer.AsMemory(), cancellationToken)) > 0)
            {
                await context.Response.Body.WriteAsync(buffer.AsMemory(0, read), cancellationToken);
                await context.Response.Body.FlushAsync(cancellationToken);
            }

            session.Touch(_clock.GetUtcNow());
            return StreamRelayStatus.Completed;
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            return session.Registration.IsCancellationRequested
                ? StreamRelayStatus.Revoked
                : StreamRelayStatus.ClientAborted;
        }
        catch (Exception ex) when (ex is IOException or HttpRequestException)
        {
            if (!context.Response.HasStarted)
            {
                context.Response.StatusCode = StatusCodes.Status503ServiceUnavailable;
            }

            _logger.LogInformation(
                "HLS pass-through for user {SiloUserId} on channel {ChannelId} ended: {ErrorType}",
                token.SiloUserId,
                token.ChannelId,
                ex.GetType().Name);
            return StreamRelayStatus.ClientAborted;
        }
    }

    internal void Sweep()
    {
        var now = _clock.GetUtcNow();
        foreach (var (key, ended) in _ended)
        {
            if (now - ended.At > TimeSpan.FromSeconds(StreamTokenCodec.HlsLifetimeSeconds))
            {
                _ended.TryRemove(key, out _);
            }
        }

        foreach (var (key, handover) in _pendingHandovers)
        {
            if (now - handover.CreatedAt > TimeSpan.FromSeconds(HandoverLifetimeSeconds))
            {
                _pendingHandovers.TryRemove(key, out _);
            }
        }

        var maxPauseDuration = TimeSpan.FromSeconds(_livePauseSeconds + PauseMaxGraceSeconds);
        foreach (var (key, session) in _sessions)
        {
            DateTimeOffset? pausedSince;
            lock (session.PauseGate)
            {
                pausedSince = session.PausedSince;
            }

            var cancelled = session.Registration.IsCancellationRequested;
            var expired = now.ToUnixTimeSeconds() >= session.ExpiresAtUnixSeconds;
            var pauseExceeded = pausedSince is { } ps && now - ps >= maxPauseDuration;
            var idleExceeded = pausedSince is null && now - session.LastTouch > TimeSpan.FromSeconds(IdleSeconds);

            if (cancelled || expired || pauseExceeded || idleExceeded)
            {
                if (cancelled || pauseExceeded)
                {
                    _ended[key] = new EndedSession(now, ReturnSlot: false);
                }

                if (_sessions.TryRemove(KeyValuePair.Create(key, session)))
                {
                    _ = DisposeSessionAsync(session);
                }
            }
        }
    }

    public void Dispose()
    {
        _sweeper.Dispose();
        foreach (var (key, session) in _sessions)
        {
            if (_sessions.TryRemove(KeyValuePair.Create(key, session)))
            {
                _ = DisposeSessionAsync(session);
            }
        }
    }

    private async ValueTask<CreateGateLease> AcquireCreateGateAsync(
        string sessionToken,
        CancellationToken cancellationToken)
    {
        CreateGateEntry entry;
        lock (_createGates)
        {
            if (!_createGates.TryGetValue(sessionToken, out entry!))
            {
                entry = new CreateGateEntry();
                _createGates[sessionToken] = entry;
            }

            entry.RefCount++;
        }

        try
        {
            await entry.Semaphore.WaitAsync(cancellationToken);
            return new CreateGateLease(this, sessionToken, entry);
        }
        catch
        {
            ReleaseCreateGate(sessionToken, entry, releaseSemaphore: false);
            throw;
        }
    }

    private void ReleaseCreateGate(string sessionToken, CreateGateEntry entry, bool releaseSemaphore)
    {
        if (releaseSemaphore)
        {
            entry.Semaphore.Release();
        }

        lock (_createGates)
        {
            entry.RefCount--;
            if (entry.RefCount == 0
                && _createGates.TryGetValue(sessionToken, out var current)
                && ReferenceEquals(current, entry))
            {
                _createGates.Remove(sessionToken);
                entry.Semaphore.Dispose();
            }
        }
    }

    /// <summary>
    /// Releases everything a session holds. Safe to call more than once and from the registration's
    /// own cancellation callback: the registry releases the slot once, and nothing here waits for a callback.
    /// </summary>
    private ValueTask DisposeSessionAsync(HlsSession session, bool returnSlot = false)
    {
        CancellationTokenSource? pauseCts;
        ITimer? graceTimer;
        CancellationTokenRegistration callbackRegistration;

        lock (session.PauseGate)
        {
            session.Ended = true;
            session.PausedSince = null;
            pauseCts = session.PauseCts;
            session.PauseCts = null;
            graceTimer = session.GraceTimer;
            session.GraceTimer = null;
            callbackRegistration = session.DetachCancellationCallback();
            _activeStreams.ClearPaused(session.Registration);
        }

        CancelSafely(pauseCts);
        graceTimer?.Dispose();
        callbackRegistration.Unregister();
        if (returnSlot)
        {
            _activeStreams.ReturnSlot(session.Registration);
        }

        return session.Registration.DisposeAsync();
    }

    private static void CancelSafely(CancellationTokenSource? cts)
    {
        if (cts is null)
        {
            return;
        }

        try
        {
            cts.Cancel();
        }
        catch (ObjectDisposedException)
        {
            // Keepalive loop already exited and disposed its CTS.
        }
    }

    private static bool HasSameEnforcementLimits(StreamAccount initial, StreamAccount confirmed) =>
        string.Equals(initial.GroupId, confirmed.GroupId, StringComparison.Ordinal)
        && initial.GroupLimit == confirmed.GroupLimit
        && initial.StreamLimit == confirmed.StreamLimit;

    private readonly record struct EndedSession(DateTimeOffset At, bool ReturnSlot);

    private sealed record PendingHandover(string ReplacedTokenKey, DateTimeOffset CreatedAt);

    private sealed class CreateGateEntry
    {
        public SemaphoreSlim Semaphore { get; } = new(1, 1);
        public int RefCount { get; set; }
    }

    private sealed class CreateGateLease(HlsRelay owner, string sessionToken, CreateGateEntry entry) : IDisposable
    {
        private int _disposed;

        public void Dispose()
        {
            if (Interlocked.Exchange(ref _disposed, 1) == 0)
            {
                owner.ReleaseCreateGate(sessionToken, entry, releaseSemaphore: true);
            }
        }
    }

    private sealed class HlsSession(
        string upstreamToken,
        StreamRegistration registration,
        StreamToken token,
        DateTimeOffset createdAt)
    {
        private long _lastTouchTicks = createdAt.UtcTicks;
        private CancellationTokenRegistration _cancellationCallback;

        public object PauseGate { get; } = new();

        public string UpstreamToken { get; } = upstreamToken;

        public StreamRegistration Registration { get; } = registration;

        public StreamToken Token { get; } = token;

        public long ExpiresAtUnixSeconds => Token.ExpiresAtUnixSeconds;

        public bool Ended;
        public DateTimeOffset? PausedSince;
        public CancellationTokenSource? PauseCts;
        public ITimer? GraceTimer;

        public DateTimeOffset LastTouch => new(Interlocked.Read(ref _lastTouchTicks), TimeSpan.Zero);

        public void Touch(DateTimeOffset now) => Interlocked.Exchange(ref _lastTouchTicks, now.UtcTicks);

        public void AttachCancellationCallback(CancellationTokenRegistration registration)
        {
            var disposeNow = false;
            lock (PauseGate)
            {
                if (Ended)
                {
                    disposeNow = true;
                }
                else
                {
                    _cancellationCallback = registration;
                }
            }

            if (disposeNow)
            {
                registration.Dispose();
            }
        }

        public CancellationTokenRegistration DetachCancellationCallback()
        {
            var current = _cancellationCallback;
            _cancellationCallback = default;
            return current;
        }
    }
}
