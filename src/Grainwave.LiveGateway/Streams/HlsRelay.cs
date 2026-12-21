// SPDX-License-Identifier: AGPL-3.0-or-later
using System.Collections.Concurrent;
using System.Globalization;
using System.Net;
using Grainwave.LiveGateway.Auth;
using Grainwave.LiveGateway.Backends;
using Grainwave.LiveGateway.Provisioning;
using Microsoft.Extensions.Logging;

namespace Grainwave.LiveGateway.Streams;

/// <summary>
/// Relays a channel as HLS for devices that cannot play a progressive MPEG-TS stream,
/// chiefly a Google Cast receiver. Dispatcharr cuts the HLS itself (keyframe-aligned
/// transport-stream segments, no re-encode); this gateway opens that session on the
/// user's behalf with the Xtream-Codes credentials, which never reach the client, and
/// passes playlist and segments through under the gateway's own signed session token.
/// <para>
/// A session holds one stream slot (and one transcode slot for a variant) from its first
/// playlist request until it has been idle for <see cref="IdleSeconds"/>, because HLS is
/// pull-based and has no connection whose close would release the slot.
/// </para>
/// </summary>
public sealed class HlsRelay : IDisposable
{
    public const string HttpClientName = StreamRelay.HttpClientName;

    /// <summary>How long a session may go without a playlist or segment request before its slot is freed.</summary>
    public const int IdleSeconds = 45;

    private static readonly TimeSpan SweepInterval = TimeSpan.FromSeconds(10);

    private const int MaxRegistrationAttempts = 3;

    private readonly IHttpClientFactory _httpClientFactory;
    private readonly IBackendRegistry _backends;
    private readonly ActiveStreamRegistry _activeStreams;
    private readonly TimeProvider _clock;
    private readonly ILogger<HlsRelay> _logger;
    private readonly IStreamAccountDirectory? _accounts;
    private readonly ConcurrentDictionary<string, HlsSession> _sessions = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, DateTimeOffset> _ended = new(StringComparer.Ordinal);
    private readonly SemaphoreSlim _createGate = new(1, 1);
    private readonly Timer _sweeper;

    public HlsRelay(
        IHttpClientFactory httpClientFactory,
        IBackendRegistry backends,
        ActiveStreamRegistry activeStreams,
        TimeProvider clock,
        ILogger<HlsRelay> logger,
        IStreamAccountDirectory? accounts = null)
    {
        _httpClientFactory = httpClientFactory;
        _backends = backends;
        _activeStreams = activeStreams;
        _clock = clock;
        _logger = logger;
        _accounts = accounts;
        _sweeper = new Timer(_ => Sweep(), state: null, SweepInterval, SweepInterval);
    }

    internal int SessionCount => _sessions.Count;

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

        await _createGate.WaitAsync(context.RequestAborted);
        try
        {
            if (_sessions.TryGetValue(sessionToken, out existing))
            {
                if (!existing.Registration.IsCancellationRequested)
                {
                    return existing;
                }

                if (_sessions.TryRemove(KeyValuePair.Create(sessionToken, existing)))
                {
                    await existing.Registration.DisposeAsync();
                }
            }

            // Hold ownership of the active registration until it is handed off to _sessions so
            // any cancellation or store exception during re-check or upstream open frees the slot.
            StreamRegistration? pendingRegistration = null;
            try
            {
                StreamRegistration? registration = null;
                var currentAccount = account;
                var lastChangeWasGroup = false;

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

                var upstreamToken = await OpenUpstreamAsync(backend, currentAccount, token, registration, context);
                if (upstreamToken is null)
                {
                    await pendingRegistration!.DisposeAsync();
                    pendingRegistration = null;
                    await StreamRelay.WriteJsonAsync(
                        context,
                        StatusCodes.Status503ServiceUnavailable,
                        new StreamRelayError(StreamRelayError.BackendUnavailable));
                    return null;
                }

                var session = new HlsSession(upstreamToken, registration, _clock.GetUtcNow(), token.ExpiresAtUnixSeconds);
                _sessions[sessionToken] = session;
                pendingRegistration = null;
                return session;
            }
            finally
            {
                if (pendingRegistration is not null)
                {
                    await pendingRegistration.DisposeAsync();
                }
            }
        }
        finally
        {
            _createGate.Release();
        }
    }

    /// <summary>Asks Dispatcharr for an HLS session and returns the opaque token from its redirect, or null.</summary>
    private async Task<string?> OpenUpstreamAsync(
        DispatcharrBackendConfig backend,
        StreamAccount account,
        StreamToken token,
        StreamRegistration registration,
        HttpContext context)
    {
        var baseUri = new Uri(backend.BaseUrl.TrimEnd('/') + "/", UriKind.Absolute);
        var path = string.Create(
            CultureInfo.InvariantCulture,
            $"live/{Uri.EscapeDataString(account.DispatcharrUsername!)}/{Uri.EscapeDataString(account.XcPassword!)}/{token.ChannelId}.m3u8");
        if (StreamVariants.IsTranscoded(token.Variant)
            && backend.OutputProfiles is { } profiles
            && profiles.TryGetValue(token.Variant, out var profileId))
        {
            path += string.Create(CultureInfo.InvariantCulture, $"?output_profile={profileId}");
        }

        using var linked = CancellationTokenSource.CreateLinkedTokenSource(
            context.RequestAborted,
            registration.CancellationToken);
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

    /// <summary>Frees the session's stream slot now. A session that is already gone is not an error.</summary>
    public void EndSession(string sessionToken)
    {
        // Remember the token so a receiver still polling the old playlist cannot reopen the session
        // and take a slot back. Entries are dropped by the sweep once they are older than the token lifetime.
        _ended[sessionToken] = _clock.GetUtcNow();
        if (_sessions.TryRemove(sessionToken, out var removed))
        {
            _ = removed.Registration.DisposeAsync();
        }
    }

    internal void Sweep()
    {
        var now = _clock.GetUtcNow();
        foreach (var (key, endedAt) in _ended)
        {
            if (now - endedAt > TimeSpan.FromSeconds(StreamTokenCodec.HlsLifetimeSeconds))
            {
                _ended.TryRemove(key, out _);
            }
        }

        foreach (var (key, session) in _sessions)
        {
            if (session.Registration.IsCancellationRequested
                || now - session.LastTouch > TimeSpan.FromSeconds(IdleSeconds)
                || now.ToUnixTimeSeconds() >= session.ExpiresAtUnixSeconds)
            {
                if (_sessions.TryRemove(key, out var removed))
                {
                    _ = removed.Registration.DisposeAsync();
                }
            }
        }
    }

    public void Dispose()
    {
        _sweeper.Dispose();
        foreach (var session in _sessions.Values)
        {
            _ = session.Registration.DisposeAsync();
        }

        _sessions.Clear();
        _createGate.Dispose();
    }

    private static bool HasSameEnforcementLimits(StreamAccount initial, StreamAccount confirmed) =>
        string.Equals(initial.GroupId, confirmed.GroupId, StringComparison.Ordinal)
        && initial.GroupLimit == confirmed.GroupLimit
        && initial.StreamLimit == confirmed.StreamLimit;

    private sealed class HlsSession(
        string upstreamToken,
        StreamRegistration registration,
        DateTimeOffset createdAt,
        long expiresAtUnixSeconds)
    {
        private long _lastTouchTicks = createdAt.UtcTicks;

        public string UpstreamToken { get; } = upstreamToken;

        public StreamRegistration Registration { get; } = registration;

        public long ExpiresAtUnixSeconds { get; } = expiresAtUnixSeconds;

        public DateTimeOffset LastTouch => new(Interlocked.Read(ref _lastTouchTicks), TimeSpan.Zero);

        public void Touch(DateTimeOffset now) => Interlocked.Exchange(ref _lastTouchTicks, now.UtcTicks);
    }
}
