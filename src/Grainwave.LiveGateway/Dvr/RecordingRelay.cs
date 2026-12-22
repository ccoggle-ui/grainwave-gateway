// SPDX-License-Identifier: AGPL-3.0-or-later
using System.Buffers;
using System.Collections.Concurrent;
using System.Globalization;
using System.Net;
using System.Text;
using System.Text.RegularExpressions;
using Grainwave.LiveGateway.Auth;
using Grainwave.LiveGateway.Backends;
using Grainwave.LiveGateway.Provisioning;
using Grainwave.LiveGateway.Streams;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Grainwave.LiveGateway.Dvr;

/// <summary>
/// Relays DVR recordings (completed files with Range passthrough and in-progress HLS
/// playlists + segments) from Dispatcharr using the backend admin API key.
/// <para>
/// The underlying <see cref="HttpClient"/> has <c>AllowAutoRedirect = false</c>. Dispatcharr
/// 302s between <c>/file/</c> and <c>/hls/index.m3u8</c>; the relay validates any redirect
/// target stays on the same backend origin and recording path, follows it server-side under
/// an active <see cref="StreamRegistration"/>, and never forwards a backend <c>Location</c>
/// header, API key, or caller <c>Authorization</c>.
/// </para>
/// <para>
/// In-progress DVR HLS sessions hold one stream slot per session token until idle for
/// <see cref="HlsIdleSeconds"/> (mirroring <see cref="HlsRelay"/>), expired, cancelled, or
/// ended by the client. The AAC form of a recording is a separate session under its own key,
/// because it draws from the audio transcode cap and the source form does not.
/// </para>
/// </summary>
public sealed partial class RecordingRelay : IDisposable
{
    public const string HttpClientName = "grainwave-dvr";
    public const int CopyBufferBytes = 64 * 1024;

    /// <summary>How long a DVR HLS session may go without a playlist or segment request before its slot is freed.</summary>
    public const int HlsIdleSeconds = HlsRelay.IdleSeconds;

    /// <summary>
    /// ffmpeg processes one AAC HLS session may run at once. The session holds a single audio
    /// transcode slot, so further segments wait instead of multiplying its cost.
    /// </summary>
    internal const int MaxSegmentTranscodesPerSession = 2;

    private static readonly TimeSpan SweepInterval = TimeSpan.FromSeconds(10);

    private readonly IHttpClientFactory _httpClientFactory;
    private readonly IBackendRegistry _backendRegistry;
    private readonly IOptions<DvrOptions> _options;
    private readonly ILogger<RecordingRelay> _logger;
    private readonly TimeProvider _clock;
    private readonly ConcurrentDictionary<string, DvrHlsSession> _hlsSessions = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, DateTimeOffset> _endedHlsSessions = new(StringComparer.Ordinal);
    private readonly SemaphoreSlim _hlsCreateGate = new(1, 1);
    private readonly Timer _sweeper;

    public RecordingRelay(
        IHttpClientFactory httpClientFactory,
        IBackendRegistry backendRegistry,
        IOptions<DvrOptions> options,
        ILogger<RecordingRelay> logger,
        TimeProvider? clock = null)
    {
        _httpClientFactory = httpClientFactory;
        _backendRegistry = backendRegistry;
        _options = options;
        _logger = logger;
        _clock = clock ?? TimeProvider.System;
        _sweeper = new Timer(_ => Sweep(), state: null, SweepInterval, SweepInterval);
    }

    internal int HlsSessionCount => _hlsSessions.Count;

    [GeneratedRegex("^bytes=(?:(?<start>\\d+)-(?<end>\\d*)|-(?<suffix>\\d+))$", RegexOptions.CultureInvariant)]
    private static partial Regex SingleByteRangeRegex();

    [GeneratedRegex("^bytes\\s+(?<start>\\d+)-(?<end>\\d+)/(?<total>\\d+)$", RegexOptions.CultureInvariant)]
    private static partial Regex ContentRangeRegex();

    [GeneratedRegex("^bytes\\s+\\*/(?<total>\\d+)$", RegexOptions.CultureInvariant)]
    private static partial Regex UnsatisfiableContentRangeRegex();

    /// <summary>
    /// Relays a recording file. Returns <c>true</c> if Dispatcharr redirected <c>/file/</c> to
    /// <c>/hls/index.m3u8</c> and <paramref name="registration"/> was adopted into the DVR HLS
    /// session table (so the caller must not dispose it on return); otherwise <c>false</c>.
    /// </summary>
    public async Task<bool> RelayFileAsync(
        HttpContext context,
        RecordingToken token,
        string rawToken,
        StreamRegistration registration,
        CancellationToken cancellationToken)
    {
        var backend = _backendRegistry.Find(token.BackendId);
        if (backend is null)
        {
            await WriteStatusAsync(context, StatusCodes.Status503ServiceUnavailable);
            return false;
        }

        string? sanitizedRange = null;
        if (context.Request.Headers.TryGetValue("Range", out var rangeValues) && rangeValues.Count > 0)
        {
            if (rangeValues.Count != 1 || !TryValidateSingleByteRange(rangeValues[0], out sanitizedRange))
            {
                await WriteRangeNotSatisfiableAsync(context, totalLength: null);
                return false;
            }
        }

        var backendBaseUri = DispatcharrClient.BuildBaseUri(backend);
        var fileUri = DispatcharrClient.BuildUri(
            backendBaseUri,
            string.Create(CultureInfo.InvariantCulture, $"api/channels/recordings/{token.DispatcharrRecordingId}/file/"));

        var servedHlsPlaylist = await FetchAndRelayFileAsync(
            context,
            backend,
            backendBaseUri,
            fileUri,
            token,
            rawToken,
            sanitizedRange,
            allowRedirectToHls: true,
            cancellationToken);

        if (!servedHlsPlaylist)
        {
            return false;
        }

        return await TryAdoptHlsSessionAsync(rawToken, registration, token.ExpiresAtUnixSeconds, cancellationToken);
    }

    /// <summary>
    /// Streams a completed recording as fragmented MP4 with AAC-LC audio. Every refusal is
    /// returned instead of written, so the caller can free the stream slot first: a client
    /// told to switch to HLS would otherwise race its own old slot.
    /// </summary>
    public async Task<IResult> RelayAacFileAsync(
        HttpContext context,
        RecordingToken token,
        double startSeconds,
        IRecordingAudioTranscoder audioTranscoder,
        CancellationToken cancellationToken)
    {
        var backend = _backendRegistry.Find(token.BackendId);
        if (backend is null)
        {
            return StatusResult(context, StatusCodes.Status503ServiceUnavailable);
        }

        var backendBaseUri = DispatcharrClient.BuildBaseUri(backend);
        var fileUri = DispatcharrClient.BuildUri(
            backendBaseUri,
            string.Create(CultureInfo.InvariantCulture, $"api/channels/recordings/{token.DispatcharrRecordingId}/file/"));

        // Probe before starting a transcode, so an unusable source is answered with its real
        // cause instead of a generic ffmpeg failure.
        using (var probe = await SendBackendRequestAsync(backend, fileUri, "bytes=0-0", cancellationToken))
        {
            if (probe is null)
            {
                return StatusResult(context, StatusCodes.Status503ServiceUnavailable);
            }

            if (IsRedirect(probe.StatusCode))
            {
                if (TryResolveSafeRedirect(backendBaseUri, fileUri, probe, out var redirectUri)
                    && IsExpectedHlsPlaylistPath(backendBaseUri, token.DispatcharrRecordingId, redirectUri))
                {
                    return GatewayProblem.Result(StatusCodes.Status409Conflict, GatewayProblemCodes.RecordingInProgress);
                }

                _logger.LogWarning(
                    "Refused unsafe DVR file redirect for backend {BackendId} recording {RecordingId}",
                    backend.Id,
                    token.DispatcharrRecordingId);
                return StatusResult(context, StatusCodes.Status502BadGateway);
            }

            if (probe.StatusCode == HttpStatusCode.NotFound)
            {
                return StatusResult(context, StatusCodes.Status404NotFound);
            }

            if (!probe.IsSuccessStatusCode)
            {
                return StatusResult(context, StatusCodes.Status502BadGateway);
            }
        }

        var status = await audioTranscoder.TranscodeFileToFmp4Async(
            context,
            (range, ct) => SendBackendRequestAsync(backend, fileUri, range, ct),
            startSeconds,
            cancellationToken);
        return context.Response.HasStarted
            ? Results.Empty
            : StatusResult(context, UnstartedTranscodeStatusCode(status));
    }

    public async Task RelayPlaylistAsync(
        HttpContext context,
        RecordingToken token,
        string rawToken,
        Func<CancellationToken, Task<(StreamRegistration? Registration, IResult? Error)>> acquireRegistration,
        CancellationToken cancellationToken,
        bool transcodeAudio = false)
    {
        var sessionKey = HlsSessionKey(rawToken, transcodeAudio);
        var backend = _backendRegistry.Find(token.BackendId);
        if (backend is null)
        {
            await WriteStatusAsync(context, StatusCodes.Status503ServiceUnavailable);
            return;
        }

        var session = await GetOrEnterHlsSessionAsync(
            context,
            token,
            sessionKey,
            acquireRegistration,
            cancellationToken);
        if (session is null)
        {
            return;
        }

        var backendBaseUri = DispatcharrClient.BuildBaseUri(backend);
        var hlsUri = DispatcharrClient.BuildUri(
            backendBaseUri,
            string.Create(CultureInfo.InvariantCulture, $"api/channels/recordings/{token.DispatcharrRecordingId}/hls/index.m3u8"));

        var sessionExited = false;
        ValueTask ExitSessionOnceAsync()
        {
            if (sessionExited)
            {
                return ValueTask.CompletedTask;
            }

            sessionExited = true;
            return session.ExitAsync(_hlsSessions, sessionKey);
        }

        try
        {
            session.Touch(_clock.GetUtcNow());
            using var linked = CancellationTokenSource.CreateLinkedTokenSource(
                cancellationToken,
                session.Registration.CancellationToken);

            var outcome = await FetchAndRelayPlaylistAsync(
                context,
                backend,
                backendBaseUri,
                hlsUri,
                token,
                rawToken,
                allowRedirectToFile: true,
                hlsSession: session,
                releaseHlsSession: ExitSessionOnceAsync,
                acquireFileRegistration: acquireRegistration,
                transcodeAudio,
                requestCancellationToken: cancellationToken,
                linked.Token);

            if (outcome == PlaylistRelayOutcome.PlaylistServed)
            {
                session.MarkServed();
                session.Touch(_clock.GetUtcNow());
            }
        }
        finally
        {
            await ExitSessionOnceAsync();
        }
    }

    /// <summary>Updates the last-activity timestamp of an active DVR HLS session when a segment is fetched.</summary>
    public void TouchHlsSession(string rawToken)
    {
        if (_hlsSessions.TryGetValue(rawToken, out var session))
        {
            session.Touch(_clock.GetUtcNow());
        }
    }

    /// <summary>
    /// Frees the slot of a DVR HLS session now and stops its transfers. A session that is
    /// already gone is not an error.
    /// </summary>
    public async Task EndHlsSessionAsync(string rawToken, bool transcodeAudio)
    {
        var sessionKey = HlsSessionKey(rawToken, transcodeAudio);

        // Remember the token, as HlsRelay does, so a request still in flight from the closed
        // player cannot reopen the session and take the slot back. Marking comes before
        // removal: a session created in between sees the mark after it is published.
        _endedHlsSessions[sessionKey] = _clock.GetUtcNow();
        if (_hlsSessions.TryRemove(sessionKey, out var session))
        {
            session.Registration.Cancel();
            await session.DetachAsync();
        }
    }

    internal void Sweep()
    {
        var now = _clock.GetUtcNow();
        foreach (var (key, endedAt) in _endedHlsSessions)
        {
            if (now - endedAt > TimeSpan.FromSeconds(RecordingTokenCodec.LifetimeSeconds))
            {
                _endedHlsSessions.TryRemove(key, out _);
            }
        }

        foreach (var (key, session) in _hlsSessions)
        {
            if (session.IsIdleOrExpired(now, HlsIdleSeconds)
                && _hlsSessions.TryRemove(KeyValuePair.Create(key, session)))
            {
                _ = session.DetachAsync();
            }
        }
    }

    public void Dispose()
    {
        _sweeper.Dispose();
        foreach (var (key, session) in _hlsSessions)
        {
            if (_hlsSessions.TryRemove(KeyValuePair.Create(key, session)))
            {
                _ = session.DetachAsync();
            }
        }

        _hlsCreateGate.Dispose();
    }

    public async Task RelaySegmentAsync(
        HttpContext context,
        RecordingToken token,
        string rawToken,
        string segment,
        Func<CancellationToken, Task<(StreamRegistration? Registration, IResult? Error)>> acquireSessionRegistration,
        Func<CancellationToken, Task<(StreamRegistration? Registration, IResult? Error)>> acquireSegmentRegistration,
        CancellationToken cancellationToken,
        IRecordingAudioTranscoder? audioTranscoder = null)
    {
        var sessionKey = HlsSessionKey(rawToken, transcodeAudio: audioTranscoder is not null);
        if (!HlsPlaylistRewriter.IsSafeSegmentOrAssetName(segment))
        {
            await WriteStatusAsync(context, StatusCodes.Status400BadRequest);
            return;
        }

        var backend = _backendRegistry.Find(token.BackendId);
        if (backend is null)
        {
            await WriteStatusAsync(context, StatusCodes.Status503ServiceUnavailable);
            return;
        }

        var session = await GetOrEnterHlsSessionAsync(
            context,
            token,
            sessionKey,
            acquireSessionRegistration,
            cancellationToken);
        if (session is null)
        {
            return;
        }

        try
        {
            session.Touch(_clock.GetUtcNow());

            var (segmentRegistration, segmentError) = await acquireSegmentRegistration(cancellationToken);
            if (segmentRegistration is null)
            {
                if (segmentError is not null && !ReferenceEquals(segmentError, Results.Empty))
                {
                    await segmentError.ExecuteAsync(context);
                }

                return;
            }

            await using (segmentRegistration)
            {
                using var linked = CancellationTokenSource.CreateLinkedTokenSource(
                    cancellationToken,
                    session.Registration.CancellationToken,
                    segmentRegistration.CancellationToken);

                var segmentTranscoder = segment.EndsWith(".ts", StringComparison.OrdinalIgnoreCase)
                    ? audioTranscoder
                    : null;
                var holdsTranscodePermit = false;
                try
                {
                    // Wait before fetching, so a queued segment holds no idle backend connection.
                    if (segmentTranscoder is not null)
                    {
                        await session.SegmentTranscodeGate.WaitAsync(linked.Token);
                        holdsTranscodePermit = true;
                    }

                    var backendBaseUri = DispatcharrClient.BuildBaseUri(backend);
                    var segmentUri = DispatcharrClient.BuildUri(
                        backendBaseUri,
                        string.Create(CultureInfo.InvariantCulture, $"api/channels/recordings/{token.DispatcharrRecordingId}/hls/{segment}"));

                    using var upstream = await SendBackendRequestAsync(
                        backend,
                        segmentUri,
                        rangeHeader: null,
                        linked.Token);

                    if (upstream is null)
                    {
                        await WriteStatusAsync(context, StatusCodes.Status503ServiceUnavailable);
                        return;
                    }

                    if (upstream.StatusCode == HttpStatusCode.NotFound)
                    {
                        await WriteStatusAsync(context, StatusCodes.Status404NotFound);
                        return;
                    }

                    if (upstream.StatusCode != HttpStatusCode.OK)
                    {
                        await WriteStatusAsync(context, StatusCodes.Status502BadGateway);
                        return;
                    }

                    if (segmentTranscoder is not null)
                    {
                        await using var source = await upstream.Content.ReadAsStreamAsync(linked.Token);
                        var status = await segmentTranscoder.TranscodeSegmentAsync(context, source, linked.Token);
                        if (status == RecordingTranscodeStatus.Completed)
                        {
                            session.MarkServed();
                        }
                        else
                        {
                            await WriteStatusAsync(context, UnstartedTranscodeStatusCode(status));
                        }

                        session.Touch(_clock.GetUtcNow());
                        return;
                    }

                    context.Response.StatusCode = StatusCodes.Status200OK;
                    context.Response.ContentType = SegmentContentType(segment);
                    context.Response.Headers.CacheControl = "no-store";
                    context.Response.Headers["X-Accel-Buffering"] = "no";
                    if (upstream.Content.Headers.ContentLength is { } contentLength && contentLength >= 0)
                    {
                        context.Response.ContentLength = contentLength;
                    }

                    session.MarkServed();
                    await StreamBodyUnbufferedAsync(context, upstream, linked.Token);
                    session.Touch(_clock.GetUtcNow());
                }
                catch (OperationCanceledException) when (linked.Token.IsCancellationRequested)
                {
                    // Revoked or ended before any output; a client that left needs no answer.
                    if (!cancellationToken.IsCancellationRequested)
                    {
                        await WriteStatusAsync(context, StatusCodes.Status503ServiceUnavailable);
                    }
                }
                finally
                {
                    if (holdsTranscodePermit)
                    {
                        session.SegmentTranscodeGate.Release();
                    }
                }
            }
        }
        finally
        {
            await session.ExitAsync(_hlsSessions, sessionKey);
        }
    }

    private async Task<bool> FetchAndRelayFileAsync(
        HttpContext context,
        DispatcharrBackendConfig backend,
        Uri backendBaseUri,
        Uri requestUri,
        RecordingToken token,
        string rawToken,
        string? sanitizedRange,
        bool allowRedirectToHls,
        CancellationToken cancellationToken)
    {
        using var upstream = await SendBackendRequestAsync(backend, requestUri, sanitizedRange, cancellationToken);
        if (upstream is null)
        {
            await WriteStatusAsync(context, StatusCodes.Status503ServiceUnavailable);
            return false;
        }

        if (IsRedirect(upstream.StatusCode))
        {
            if (!allowRedirectToHls
                || !TryResolveSafeRedirect(backendBaseUri, requestUri, upstream, out var redirectUri)
                || !IsExpectedHlsPlaylistPath(backendBaseUri, token.DispatcharrRecordingId, redirectUri))
            {
                _logger.LogWarning(
                    "Refused unsafe DVR file redirect for backend {BackendId} recording {RecordingId}",
                    backend.Id,
                    token.DispatcharrRecordingId);
                await WriteStatusAsync(context, StatusCodes.Status502BadGateway);
                return false;
            }

            var outcome = await FetchAndRelayPlaylistAsync(
                context,
                backend,
                backendBaseUri,
                redirectUri,
                token,
                rawToken,
                allowRedirectToFile: false,
                hlsSession: null,
                releaseHlsSession: null,
                acquireFileRegistration: null,
                transcodeAudio: false,
                requestCancellationToken: cancellationToken,
                cancellationToken);
            return outcome == PlaylistRelayOutcome.PlaylistServed;
        }

        if (upstream.StatusCode == HttpStatusCode.NotFound)
        {
            await WriteStatusAsync(context, StatusCodes.Status404NotFound);
            return false;
        }

        if (upstream.StatusCode == HttpStatusCode.RequestedRangeNotSatisfiable)
        {
            var total = TryParseUnsatisfiableTotal(upstream);
            await WriteRangeNotSatisfiableAsync(context, total);
            return false;
        }

        if (upstream.StatusCode == HttpStatusCode.PartialContent)
        {
            if (!TryValidateContentRange(upstream, out var contentRangeHeader, out var expectedLength, out var totalLength))
            {
                await WriteRangeNotSatisfiableAsync(context, totalLength);
                return false;
            }

            context.Response.StatusCode = StatusCodes.Status206PartialContent;
            context.Response.ContentType = SanitizeMediaType(upstream.Content.Headers.ContentType?.MediaType);
            context.Response.Headers.ContentRange = contentRangeHeader;
            context.Response.Headers.AcceptRanges = "bytes";
            context.Response.ContentLength = expectedLength;
            context.Response.Headers.CacheControl = "no-store";
            context.Response.Headers["X-Accel-Buffering"] = "no";

            await StreamBodyUnbufferedAsync(context, upstream, cancellationToken);
            return false;
        }

        if (upstream.StatusCode != HttpStatusCode.OK)
        {
            await WriteStatusAsync(context, StatusCodes.Status502BadGateway);
            return false;
        }

        context.Response.StatusCode = StatusCodes.Status200OK;
        context.Response.ContentType = SanitizeMediaType(upstream.Content.Headers.ContentType?.MediaType);
        context.Response.Headers.AcceptRanges = "bytes";
        context.Response.Headers.CacheControl = "no-store";
        context.Response.Headers["X-Accel-Buffering"] = "no";
        if (upstream.Content.Headers.ContentLength is { } fullLength && fullLength >= 0)
        {
            context.Response.ContentLength = fullLength;
        }

        await StreamBodyUnbufferedAsync(context, upstream, cancellationToken);
        return false;
    }

    private async Task<PlaylistRelayOutcome> FetchAndRelayPlaylistAsync(
        HttpContext context,
        DispatcharrBackendConfig backend,
        Uri backendBaseUri,
        Uri requestUri,
        RecordingToken token,
        string rawToken,
        bool allowRedirectToFile,
        DvrHlsSession? hlsSession,
        Func<ValueTask>? releaseHlsSession,
        Func<CancellationToken, Task<(StreamRegistration? Registration, IResult? Error)>>? acquireFileRegistration,
        bool transcodeAudio,
        CancellationToken requestCancellationToken,
        CancellationToken cancellationToken)
    {
        using var upstream = await SendBackendRequestAsync(backend, requestUri, rangeHeader: null, cancellationToken);
        if (upstream is null)
        {
            await WriteStatusAsync(context, StatusCodes.Status503ServiceUnavailable);
            return PlaylistRelayOutcome.Failed;
        }

        if (IsRedirect(upstream.StatusCode))
        {
            if (!allowRedirectToFile
                || !TryResolveSafeRedirect(backendBaseUri, requestUri, upstream, out var redirectUri)
                || !IsExpectedFilePath(backendBaseUri, token.DispatcharrRecordingId, redirectUri))
            {
                _logger.LogWarning(
                    "Refused unsafe DVR HLS redirect for backend {BackendId} recording {RecordingId}",
                    backend.Id,
                    token.DispatcharrRecordingId);
                await WriteStatusAsync(context, StatusCodes.Status502BadGateway);
                return PlaylistRelayOutcome.Failed;
            }

            if (transcodeAudio)
            {
                // The raw file is what this client cannot play, so tell it to switch to the
                // fMP4 route instead. Its slot goes first: the switch needs one straight away,
                // so segment transcodes still holding the session are stopped too.
                if (hlsSession is not null)
                {
                    _hlsSessions.TryRemove(KeyValuePair.Create(HlsSessionKey(rawToken, transcodeAudio), hlsSession));
                    hlsSession.Registration.Cancel();
                    await hlsSession.DetachAsync();
                }

                if (releaseHlsSession is not null)
                {
                    await releaseHlsSession();
                }

                await GatewayProblem.WriteAsync(
                    context,
                    StatusCodes.Status409Conflict,
                    GatewayProblemCodes.RecordingCompleted,
                    requestCancellationToken);
                return PlaylistRelayOutcome.RedirectedToFile;
            }

            string? sanitizedRange = null;
            if (context.Request.Headers.TryGetValue("Range", out var rangeValues) && rangeValues.Count > 0)
            {
                if (rangeValues.Count != 1 || !TryValidateSingleByteRange(rangeValues[0], out sanitizedRange))
                {
                    await WriteRangeNotSatisfiableAsync(context, totalLength: null);
                    return PlaylistRelayOutcome.Failed;
                }
            }

            // Follow the validated /hls -> /file/ redirect server-side under a counted slot:
            // the first request to observe the transition claims and detaches the HLS session's
            // slot so the idle sweeper cannot release it mid-download and completion frees it
            // immediately. Any concurrent request on the same token acquires its own slot.
            if (hlsSession is not null && hlsSession.TryClaimForFileTransfer())
            {
                _hlsSessions.TryRemove(KeyValuePair.Create(rawToken, hlsSession));
                await FetchAndRelayFileAsync(
                    context,
                    backend,
                    backendBaseUri,
                    redirectUri,
                    token,
                    rawToken,
                    sanitizedRange,
                    allowRedirectToHls: false,
                    cancellationToken);
                return PlaylistRelayOutcome.RedirectedToFile;
            }

            if (acquireFileRegistration is null)
            {
                await WriteStatusAsync(context, StatusCodes.Status502BadGateway);
                return PlaylistRelayOutcome.Failed;
            }

            // Release our reference on the detached HLS session before acquiring our own file
            // slot so we never double-charge or keep the winning transfer's slot pinned.
            if (releaseHlsSession is not null)
            {
                await releaseHlsSession();
            }

            var (fileRegistration, errorResult) = await acquireFileRegistration(requestCancellationToken);
            if (fileRegistration is null)
            {
                if (errorResult is not null && !ReferenceEquals(errorResult, Results.Empty))
                {
                    await errorResult.ExecuteAsync(context);
                }

                return PlaylistRelayOutcome.RedirectedToFile;
            }

            await using (fileRegistration)
            {
                using var fileLinked = CancellationTokenSource.CreateLinkedTokenSource(
                    requestCancellationToken,
                    fileRegistration.CancellationToken);
                await FetchAndRelayFileAsync(
                    context,
                    backend,
                    backendBaseUri,
                    redirectUri,
                    token,
                    rawToken,
                    sanitizedRange,
                    allowRedirectToHls: false,
                    fileLinked.Token);
            }

            return PlaylistRelayOutcome.RedirectedToFile;
        }

        if (upstream.StatusCode == HttpStatusCode.NotFound)
        {
            await WriteStatusAsync(context, StatusCodes.Status404NotFound);
            return PlaylistRelayOutcome.Failed;
        }

        if (upstream.StatusCode != HttpStatusCode.OK)
        {
            await WriteStatusAsync(context, StatusCodes.Status502BadGateway);
            return PlaylistRelayOutcome.Failed;
        }

        var playlistText = await ReadBoundedTextAsync(upstream, _options.Value.MaxPlaylistBytes, cancellationToken);
        if (playlistText is null)
        {
            await WriteStatusAsync(context, StatusCodes.Status502BadGateway);
            return PlaylistRelayOutcome.Failed;
        }

        var pathBase = context.Request.PathBase.Value?.TrimEnd('/') ?? string.Empty;
        var segmentPrefix = $"{pathBase}/rec/{rawToken}{(transcodeAudio ? "/aac" : string.Empty)}/seg";

        if (!HlsPlaylistRewriter.TryRewrite(
                playlistText,
                backendBaseUri,
                token.DispatcharrRecordingId,
                segmentPrefix,
                out var rewritten))
        {
            _logger.LogWarning(
                "Refused HLS playlist with unsafe or off-origin URI for backend {BackendId} recording {RecordingId}",
                backend.Id,
                token.DispatcharrRecordingId);
            await WriteStatusAsync(context, StatusCodes.Status502BadGateway);
            return PlaylistRelayOutcome.Failed;
        }

        var bytes = Encoding.UTF8.GetBytes(rewritten);
        context.Response.StatusCode = StatusCodes.Status200OK;
        context.Response.ContentType = "application/vnd.apple.mpegurl";
        context.Response.ContentLength = bytes.Length;
        context.Response.Headers.CacheControl = "no-store";
        context.Response.Headers["X-Accel-Buffering"] = "no";
        await context.Response.Body.WriteAsync(bytes, cancellationToken);
        return PlaylistRelayOutcome.PlaylistServed;
    }

    private async Task<DvrHlsSession?> GetOrEnterHlsSessionAsync(
        HttpContext context,
        RecordingToken token,
        string sessionKey,
        Func<CancellationToken, Task<(StreamRegistration? Registration, IResult? Error)>> acquireRegistration,
        CancellationToken cancellationToken)
    {
        if (_endedHlsSessions.ContainsKey(sessionKey))
        {
            await WriteStatusAsync(context, StatusCodes.Status404NotFound);
            return null;
        }

        if (_hlsSessions.TryGetValue(sessionKey, out var existing) && existing.TryEnter())
        {
            return existing;
        }

        await _hlsCreateGate.WaitAsync(cancellationToken);
        try
        {
            // The session may have been ended while this request waited for the gate.
            if (_endedHlsSessions.ContainsKey(sessionKey))
            {
                await WriteStatusAsync(context, StatusCodes.Status404NotFound);
                return null;
            }

            if (_hlsSessions.TryGetValue(sessionKey, out existing) && existing.TryEnter())
            {
                return existing;
            }

            var (registration, errorResult) = await acquireRegistration(cancellationToken);
            if (registration is null)
            {
                if (errorResult is not null && !ReferenceEquals(errorResult, Results.Empty))
                {
                    await errorResult.ExecuteAsync(context);
                }

                return null;
            }

            DvrHlsSession? createdSession = null;
            var handedOff = false;
            try
            {
                if (registration.IsCancellationRequested)
                {
                    await WriteStatusAsync(context, StatusCodes.Status503ServiceUnavailable);
                    return null;
                }

                if (_hlsSessions.TryRemove(sessionKey, out var stale))
                {
                    await stale.DetachAsync();
                }

                // Creator starts entered (activeUsers = 1) and publishes before attaching the
                // cancellation callback so a concurrent CancelUser/CancelRecording cannot dispose
                // the registration's CTS early or leave a dead entry in _hlsSessions.
                createdSession = new DvrHlsSession(
                    registration,
                    _clock.GetUtcNow(),
                    token.ExpiresAtUnixSeconds,
                    initialActiveUsers: 1,
                    served: false);
                _hlsSessions[sessionKey] = createdSession;
                AttachCancellationCallback(sessionKey, createdSession);
                if (_endedHlsSessions.ContainsKey(sessionKey))
                {
                    await WriteStatusAsync(context, StatusCodes.Status404NotFound);
                    return null;
                }

                handedOff = true;
                return createdSession;
            }
            finally
            {
                if (!handedOff)
                {
                    if (createdSession is not null)
                    {
                        _hlsSessions.TryRemove(KeyValuePair.Create(sessionKey, createdSession));

                        // Another request may have entered while it was published. Stop that
                        // one too, or it would hold the slot after the client ended the session.
                        createdSession.Registration.Cancel();
                        await createdSession.DetachAsync();
                        await createdSession.ExitAsync(_hlsSessions, sessionKey);
                    }
                    else
                    {
                        await registration.DisposeAsync();
                    }
                }
            }
        }
        finally
        {
            _hlsCreateGate.Release();
        }
    }

    private async Task<bool> TryAdoptHlsSessionAsync(
        string rawToken,
        StreamRegistration registration,
        long expiresAtUnixSeconds,
        CancellationToken cancellationToken)
    {
        if (registration.IsCancellationRequested)
        {
            return false;
        }

        await _hlsCreateGate.WaitAsync(cancellationToken);
        try
        {
            if (registration.IsCancellationRequested || _endedHlsSessions.ContainsKey(rawToken))
            {
                return false;
            }

            if (_hlsSessions.TryGetValue(rawToken, out var existing) && !existing.IsDetachedOrCancelled)
            {
                existing.Touch(_clock.GetUtcNow());
                return false;
            }

            if (_hlsSessions.TryRemove(rawToken, out var stale))
            {
                await stale.DetachAsync();
            }

            // Start entered (activeUsers = 1) and publish before attaching the cancellation
            // callback so a concurrent CancelUser/CancelRecording always observes the published
            // entry and cannot dispose the registration early or leave a dead entry behind.
            var session = new DvrHlsSession(
                registration,
                _clock.GetUtcNow(),
                expiresAtUnixSeconds,
                initialActiveUsers: 1,
                served: true);
            _hlsSessions[rawToken] = session;
            try
            {
                AttachCancellationCallback(rawToken, session);
            }
            catch
            {
                _hlsSessions.TryRemove(KeyValuePair.Create(rawToken, session));
                await session.DetachAsync();
                await session.ExitAsync(_hlsSessions, rawToken);
                return true;
            }

            if (_endedHlsSessions.ContainsKey(rawToken))
            {
                session.Registration.Cancel();
                await session.DetachAsync();
            }

            await session.ExitAsync(_hlsSessions, rawToken);
            return true;
        }
        finally
        {
            _hlsCreateGate.Release();
        }
    }

    private static string HlsSessionKey(string rawToken, bool transcodeAudio) =>
        transcodeAudio ? $"aac:{rawToken}" : rawToken;

    private void AttachCancellationCallback(string sessionKey, DvrHlsSession session)
    {
        var cancelRegistration = session.Registration.CancellationToken.Register(() =>
        {
            _hlsSessions.TryRemove(KeyValuePair.Create(sessionKey, session));
            _ = session.DetachAsync();
        });
        session.AttachCancellationRegistration(cancelRegistration);
    }

    private async Task<HttpResponseMessage?> SendBackendRequestAsync(
        DispatcharrBackendConfig backend,
        Uri requestUri,
        string? rangeHeader,
        CancellationToken cancellationToken)
    {
        string apiKey;
        try
        {
            apiKey = await DispatcharrClient.ReadAdminApiKeyAsync(backend, cancellationToken);
        }
        catch (DispatcharrClientException ex)
        {
            _logger.LogWarning(
                "Unable to read admin API key for backend {BackendId}: {ErrorType}",
                backend.Id,
                ex.GetType().Name);
            return null;
        }

        // Construct a fresh request so caller Authorization/X-Silo-Token/Cookie headers are never forwarded.
        using var request = new HttpRequestMessage(HttpMethod.Get, requestUri);
        request.Headers.Add("X-API-Key", apiKey);
        if (!string.IsNullOrEmpty(rangeHeader))
        {
            request.Headers.TryAddWithoutValidation("Range", rangeHeader);
        }

        var client = _httpClientFactory.CreateClient(HttpClientName);
        try
        {
            return await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, cancellationToken);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            return null;
        }
        catch (HttpRequestException ex)
        {
            _logger.LogWarning(
                "Upstream DVR request failed for backend {BackendId}: {ErrorType}",
                backend.Id,
                ex.GetType().Name);
            return null;
        }
    }

    private static async Task StreamBodyUnbufferedAsync(
        HttpContext context,
        HttpResponseMessage upstream,
        CancellationToken cancellationToken)
    {
        try
        {
            await context.Response.StartAsync(cancellationToken);
            await using var stream = await upstream.Content.ReadAsStreamAsync(cancellationToken);

            var buffer = ArrayPool<byte>.Shared.Rent(CopyBufferBytes);
            try
            {
                while (true)
                {
                    var read = await stream.ReadAsync(buffer.AsMemory(0, CopyBufferBytes), cancellationToken);
                    if (read == 0)
                    {
                        return;
                    }

                    await context.Response.Body.WriteAsync(buffer.AsMemory(0, read), cancellationToken);
                    await context.Response.Body.FlushAsync(cancellationToken);
                }
            }
            finally
            {
                ArrayPool<byte>.Shared.Return(buffer);
            }
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            // Client disconnected; upstream HttpResponseMessage is disposed by the caller.
        }
        catch (Exception ex) when (ex is IOException or HttpRequestException)
        {
            // Connection dropped mid-transfer.
        }
    }

    private static async Task<string?> ReadBoundedTextAsync(
        HttpResponseMessage upstream,
        int maxBytes,
        CancellationToken cancellationToken)
    {
        if (upstream.Content.Headers.ContentLength is { } declared && declared > maxBytes)
        {
            return null;
        }

        await using var stream = await upstream.Content.ReadAsStreamAsync(cancellationToken);
        using var ms = new MemoryStream();
        var buffer = ArrayPool<byte>.Shared.Rent(8192);
        try
        {
            while (true)
            {
                var read = await stream.ReadAsync(buffer.AsMemory(0, buffer.Length), cancellationToken);
                if (read == 0)
                {
                    break;
                }

                if (ms.Length + read > maxBytes)
                {
                    return null;
                }

                ms.Write(buffer, 0, read);
            }
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(buffer);
        }

        return Encoding.UTF8.GetString(ms.GetBuffer(), 0, checked((int)ms.Length));
    }

    internal static bool TryValidateSingleByteRange(string? rawHeader, out string? sanitized)
    {
        sanitized = null;
        if (string.IsNullOrWhiteSpace(rawHeader))
        {
            return false;
        }

        var trimmed = rawHeader.Trim();
        var match = SingleByteRangeRegex().Match(trimmed);
        if (!match.Success)
        {
            return false;
        }

        if (match.Groups["suffix"].Success)
        {
            if (!long.TryParse(match.Groups["suffix"].Value, NumberStyles.None, CultureInfo.InvariantCulture, out var suffix)
                || suffix <= 0)
            {
                return false;
            }

            sanitized = string.Create(CultureInfo.InvariantCulture, $"bytes=-{suffix}");
            return true;
        }

        if (!long.TryParse(match.Groups["start"].Value, NumberStyles.None, CultureInfo.InvariantCulture, out var start)
            || start < 0)
        {
            return false;
        }

        var endGroup = match.Groups["end"].Value;
        if (string.IsNullOrEmpty(endGroup))
        {
            sanitized = string.Create(CultureInfo.InvariantCulture, $"bytes={start}-");
            return true;
        }

        if (!long.TryParse(endGroup, NumberStyles.None, CultureInfo.InvariantCulture, out var end)
            || end < start)
        {
            return false;
        }

        sanitized = string.Create(CultureInfo.InvariantCulture, $"bytes={start}-{end}");
        return true;
    }

    private static bool TryValidateContentRange(
        HttpResponseMessage upstream,
        out string normalizedHeader,
        out long expectedLength,
        out long? totalLength)
    {
        normalizedHeader = string.Empty;
        expectedLength = 0;
        totalLength = null;

        if (!upstream.Content.Headers.TryGetValues("Content-Range", out var values))
        {
            return false;
        }

        var raw = values.FirstOrDefault()?.Trim();
        if (string.IsNullOrEmpty(raw))
        {
            return false;
        }

        var match = ContentRangeRegex().Match(raw);
        if (!match.Success
            || !long.TryParse(match.Groups["start"].Value, NumberStyles.None, CultureInfo.InvariantCulture, out var start)
            || !long.TryParse(match.Groups["end"].Value, NumberStyles.None, CultureInfo.InvariantCulture, out var end)
            || !long.TryParse(match.Groups["total"].Value, NumberStyles.None, CultureInfo.InvariantCulture, out var total))
        {
            return false;
        }

        totalLength = total;
        if (total <= 0 || start < 0 || end < start || end >= total)
        {
            return false;
        }

        var length = end - start + 1;
        if (upstream.Content.Headers.ContentLength is { } contentLength && contentLength != length)
        {
            return false;
        }

        expectedLength = length;
        normalizedHeader = string.Create(CultureInfo.InvariantCulture, $"bytes {start}-{end}/{total}");
        return true;
    }

    private static long? TryParseUnsatisfiableTotal(HttpResponseMessage upstream)
    {
        if (!upstream.Content.Headers.TryGetValues("Content-Range", out var values))
        {
            return null;
        }

        var raw = values.FirstOrDefault()?.Trim();
        if (string.IsNullOrEmpty(raw))
        {
            return null;
        }

        var match = UnsatisfiableContentRangeRegex().Match(raw);
        if (match.Success
            && long.TryParse(match.Groups["total"].Value, NumberStyles.None, CultureInfo.InvariantCulture, out var total))
        {
            return total;
        }

        return null;
    }

    private static bool IsRedirect(HttpStatusCode statusCode) =>
        statusCode is HttpStatusCode.MovedPermanently
            or HttpStatusCode.Found
            or HttpStatusCode.SeeOther
            or HttpStatusCode.TemporaryRedirect
            or HttpStatusCode.PermanentRedirect;

    private static bool TryResolveSafeRedirect(
        Uri backendBaseUri,
        Uri currentUri,
        HttpResponseMessage upstream,
        out Uri targetUri)
    {
        targetUri = null!;
        var location = upstream.Headers.Location;
        if (location is null)
        {
            return false;
        }

        var resolved = location.IsAbsoluteUri ? location : new Uri(currentUri, location);
        if (!DispatcharrClient.IsSameOriginAndPrefix(backendBaseUri, resolved))
        {
            return false;
        }

        targetUri = resolved;
        return true;
    }

    private static bool IsExpectedHlsPlaylistPath(Uri backendBaseUri, int recordingId, Uri target)
    {
        var expected = string.Create(
            CultureInfo.InvariantCulture,
            $"{backendBaseUri.AbsolutePath.TrimEnd('/')}/api/channels/recordings/{recordingId}/hls/index.m3u8");
        return string.Equals(target.AbsolutePath, expected, StringComparison.Ordinal);
    }

    private static bool IsExpectedFilePath(Uri backendBaseUri, int recordingId, Uri target)
    {
        var expected = string.Create(
            CultureInfo.InvariantCulture,
            $"{backendBaseUri.AbsolutePath.TrimEnd('/')}/api/channels/recordings/{recordingId}/file/");
        var expectedNoSlash = expected.TrimEnd('/');
        return string.Equals(target.AbsolutePath, expected, StringComparison.Ordinal)
            || string.Equals(target.AbsolutePath, expectedNoSlash, StringComparison.Ordinal);
    }

    private static string SegmentContentType(string segment)
    {
        if (segment.EndsWith(".mp4", StringComparison.OrdinalIgnoreCase)
            || segment.EndsWith(".m4s", StringComparison.OrdinalIgnoreCase))
        {
            return "video/mp4";
        }

        if (segment.EndsWith(".key", StringComparison.OrdinalIgnoreCase)
            || segment.EndsWith(".bin", StringComparison.OrdinalIgnoreCase))
        {
            return "application/octet-stream";
        }

        return "video/mp2t";
    }

    internal static string SanitizeMediaType(string? mediaType)
    {
        if (string.IsNullOrWhiteSpace(mediaType))
        {
            return "application/octet-stream";
        }

        var trimmed = mediaType.Trim().ToLowerInvariant();
        return trimmed is "video/mp4" or "video/x-matroska" or "video/mp2t" or "video/webm" or "application/octet-stream"
            ? trimmed
            : "application/octet-stream";
    }

    private static Task WriteRangeNotSatisfiableAsync(HttpContext context, long? totalLength)
    {
        if (context.Response.HasStarted)
        {
            return Task.CompletedTask;
        }

        context.Response.StatusCode = StatusCodes.Status416RangeNotSatisfiable;
        context.Response.Headers.CacheControl = "no-store";
        if (totalLength.HasValue && totalLength.Value >= 0)
        {
            context.Response.Headers.ContentRange = string.Create(CultureInfo.InvariantCulture, $"bytes */{totalLength.Value}");
        }

        return context.Response.CompleteAsync();
    }

    /// <summary>The answer for a transcode that ended before it wrote anything.</summary>
    private static int UnstartedTranscodeStatusCode(RecordingTranscodeStatus status) =>
        status == RecordingTranscodeStatus.Failed
            ? StatusCodes.Status502BadGateway
            : StatusCodes.Status503ServiceUnavailable;

    private static IResult StatusResult(HttpContext context, int statusCode)
    {
        context.Response.Headers.CacheControl = "no-store";
        return Results.StatusCode(statusCode);
    }

    private static Task WriteStatusAsync(HttpContext context, int statusCode)
    {
        if (context.Response.HasStarted)
        {
            return Task.CompletedTask;
        }

        context.Response.StatusCode = statusCode;
        context.Response.Headers.CacheControl = "no-store";
        return context.Response.CompleteAsync();
    }

    private enum PlaylistRelayOutcome
    {
        PlaylistServed,
        RedirectedToFile,
        Failed,
    }

    private sealed class DvrHlsSession(
        StreamRegistration registration,
        DateTimeOffset createdAt,
        long expiresAtUnixSeconds,
        int initialActiveUsers = 0,
        bool served = false)
    {
        private readonly object _gate = new();
        private long _lastTouchTicks = createdAt.UtcTicks;
        private int _activeUsers = initialActiveUsers;
        private bool _served = served;
        private bool _detached;
        private bool _claimedForFile;
        private bool _disposed;
        private CancellationTokenRegistration _cancelRegistration;

        public StreamRegistration Registration { get; } = registration;

        /// <summary>
        /// Use only between entering and exiting the session. It is disposed with the last
        /// exit, so nobody can still be waiting on it then.
        /// </summary>
        public SemaphoreSlim SegmentTranscodeGate { get; } =
            new(MaxSegmentTranscodesPerSession, MaxSegmentTranscodesPerSession);

        public long ExpiresAtUnixSeconds { get; } = expiresAtUnixSeconds;

        public bool IsDetachedOrCancelled
        {
            get
            {
                lock (_gate)
                {
                    return _detached || _disposed || Registration.IsCancellationRequested;
                }
            }
        }

        public void AttachCancellationRegistration(CancellationTokenRegistration registration)
        {
            bool unregisterNow;
            lock (_gate)
            {
                if (_disposed)
                {
                    unregisterNow = true;
                }
                else
                {
                    _cancelRegistration = registration;
                    unregisterNow = false;
                }
            }

            if (unregisterNow)
            {
                registration.Unregister();
            }
        }

        public void Touch(DateTimeOffset now) => Interlocked.Exchange(ref _lastTouchTicks, now.UtcTicks);

        public void MarkServed()
        {
            lock (_gate)
            {
                _served = true;
            }
        }

        public bool TryEnter()
        {
            lock (_gate)
            {
                if (_detached || _disposed || Registration.IsCancellationRequested)
                {
                    return false;
                }

                _activeUsers++;
                return true;
            }
        }

        public bool TryClaimForFileTransfer()
        {
            lock (_gate)
            {
                if (_claimedForFile || _disposed)
                {
                    return false;
                }

                _claimedForFile = true;
                _detached = true;
                return true;
            }
        }

        public ValueTask ExitAsync(ConcurrentDictionary<string, DvrHlsSession> sessions, string rawToken)
        {
            var shouldDispose = false;
            var shouldRemove = false;
            CancellationTokenRegistration cancelReg = default;
            lock (_gate)
            {
                if (_activeUsers <= 0)
                {
                    return ValueTask.CompletedTask;
                }

                _activeUsers--;
                if (_activeUsers == 0 && (_detached || !_served))
                {
                    _detached = true;
                    shouldRemove = true;
                    if (!_disposed)
                    {
                        _disposed = true;
                        shouldDispose = true;
                        cancelReg = _cancelRegistration;
                        _cancelRegistration = default;
                    }
                }
            }

            if (shouldRemove)
            {
                sessions.TryRemove(KeyValuePair.Create(rawToken, this));
            }

            if (!shouldDispose)
            {
                return ValueTask.CompletedTask;
            }

            cancelReg.Unregister();
            SegmentTranscodeGate.Dispose();
            return Registration.DisposeAsync();
        }

        public ValueTask DetachAsync()
        {
            var shouldDispose = false;
            CancellationTokenRegistration cancelReg = default;
            lock (_gate)
            {
                _detached = true;
                if (_activeUsers == 0 && !_disposed)
                {
                    _disposed = true;
                    shouldDispose = true;
                    cancelReg = _cancelRegistration;
                    _cancelRegistration = default;
                }
            }

            if (!shouldDispose)
            {
                return ValueTask.CompletedTask;
            }

            cancelReg.Unregister();
            SegmentTranscodeGate.Dispose();
            return Registration.DisposeAsync();
        }

        public bool IsIdleOrExpired(DateTimeOffset now, int idleSeconds)
        {
            lock (_gate)
            {
                if (Registration.IsCancellationRequested)
                {
                    return true;
                }

                if (_activeUsers > 0)
                {
                    return false;
                }

                var lastTouch = new DateTimeOffset(Interlocked.Read(ref _lastTouchTicks), TimeSpan.Zero);
                return now - lastTouch > TimeSpan.FromSeconds(idleSeconds)
                    || now.ToUnixTimeSeconds() >= ExpiresAtUnixSeconds;
            }
        }
    }
}
