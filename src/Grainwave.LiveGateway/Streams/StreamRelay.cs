// SPDX-License-Identifier: AGPL-3.0-or-later
using System.Buffers;
using System.Globalization;
using System.Net;
using Grainwave.LiveGateway.Backends;
using Grainwave.LiveGateway.Provisioning;
using Microsoft.Extensions.Logging;

namespace Grainwave.LiveGateway.Streams;

public enum StreamRelayStatus
{
    /// <summary>The upstream stream reached its own end and the client received every byte.</summary>
    Completed,

    /// <summary>The client went away; the upstream request was disposed with it.</summary>
    ClientAborted,

    /// <summary>An admin disable or backend switch cancelled the relay with its owner.</summary>
    Revoked,

    /// <summary>Upstream answered 429 or 503 and that status was forwarded without a body.</summary>
    UpstreamRejected,

    /// <summary>Upstream could not be reached, or the relay had no credentials or backend to use.</summary>
    UpstreamUnavailable,
}

/// <summary>
/// Relays one signed stream: opens the Dispatcharr Xtream-Codes live URL, forwards a
/// rejection verbatim, and copies a 200 body to the client as it arrives.
/// <para>
/// The upstream URL carries the user's XC password in its path, so it is never logged,
/// never redirected (the handler behind <see cref="HttpClientName"/> has
/// <c>AllowAutoRedirect = false</c>), and never placed in a response header or body.
/// </para>
/// </summary>
public sealed class StreamRelay(
    IHttpClientFactory httpClientFactory,
    IBackendRegistry backendRegistry,
    ILogger<StreamRelay> logger)
{
    /// <summary>Named client whose primary handler refuses redirects so credentials cannot leak.</summary>
    public const string HttpClientName = "grainwave-stream";

    /// <summary>Copy chunk size; one MPEG-TS packet burst per write keeps zap latency low.</summary>
    public const int CopyBufferBytes = 64 * 1024;

    public async Task<StreamRelayStatus> RelayAsync(
        HttpContext context,
        StreamToken token,
        StreamAccount account,
        StreamRegistration registration,
        int upstreamChannelId)
    {
        ArgumentNullException.ThrowIfNull(context);
        ArgumentNullException.ThrowIfNull(token);
        ArgumentNullException.ThrowIfNull(account);
        ArgumentNullException.ThrowIfNull(registration);
        ArgumentOutOfRangeException.ThrowIfLessThanOrEqual(upstreamChannelId, 0);

        var backend = backendRegistry.Find(token.BackendId);
        if (backend is null)
        {
            logger.LogWarning(
                "Stream for user {SiloUserId} names backend {BackendId}, which is no longer configured",
                account.SiloUserId,
                token.BackendId);
            await WriteUnavailableAsync(context);
            return StreamRelayStatus.UpstreamUnavailable;
        }

        if (string.IsNullOrEmpty(account.DispatcharrUsername) || string.IsNullOrEmpty(account.XcPassword))
        {
            logger.LogWarning(
                "Stream for user {SiloUserId} on backend {BackendId} has no stored XC credentials",
                account.SiloUserId,
                backend.Id);
            await WriteUnavailableAsync(context);
            return StreamRelayStatus.UpstreamUnavailable;
        }

        // Client disconnect and admin revocation both end the relay; linking them means one
        // token governs the upstream request, the copy loop and the header flush.
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(
            context.RequestAborted,
            registration.CancellationToken);
        var cancellationToken = linked.Token;

        using var request = new HttpRequestMessage(
            HttpMethod.Get,
            BuildUpstreamUri(backend, account, upstreamChannelId, token.Variant));
        var client = httpClientFactory.CreateClient(HttpClientName);

        HttpResponseMessage upstream;
        try
        {
            upstream = await client.SendAsync(
                request,
                HttpCompletionOption.ResponseHeadersRead,
                cancellationToken);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            logger.LogInformation(
                "Stream for user {SiloUserId} on channel {ChannelId} ended before upstream answered",
                account.SiloUserId,
                token.ChannelId);
            return await ClassifyCancellationAsync(registration);
        }
        catch (HttpRequestException ex)
        {
            logger.LogWarning(
                "Upstream stream request for user {SiloUserId} on channel {ChannelId} failed: {ErrorType}",
                account.SiloUserId,
                token.ChannelId,
                ex.GetType().Name);
            await WriteUnavailableAsync(context);
            return StreamRelayStatus.UpstreamUnavailable;
        }

        using (upstream)
        {
            if (!upstream.IsSuccessStatusCode)
            {
                return await ForwardRejectionAsync(context, upstream, account, token);
            }

            context.Response.StatusCode = StatusCodes.Status200OK;
            context.Response.ContentType = "video/mp2t";
            context.Response.Headers.CacheControl = "no-store";
            context.Response.Headers["X-Accel-Buffering"] = "no";

            try
            {
                // Flush before the first byte so players start buffering immediately.
                await context.Response.StartAsync(cancellationToken);

                await using var body = await upstream.Content.ReadAsStreamAsync(cancellationToken);
                await CopyAsync(body, context.Response.Body, cancellationToken);
                return StreamRelayStatus.Completed;
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                return await ClassifyCancellationAsync(registration);
            }
            catch (Exception ex) when (ex is IOException or HttpRequestException)
            {
                // The upstream or the client socket dropped mid-stream. Nothing is left to
                // send; the response simply ends and the client retunes.
                logger.LogInformation(
                    "Stream for user {SiloUserId} on channel {ChannelId} ended mid-transfer: {ErrorType}",
                    account.SiloUserId,
                    token.ChannelId,
                    ex.GetType().Name);
                return StreamRelayStatus.ClientAborted;
            }
        }
    }

    private static async Task CopyAsync(Stream upstream, Stream response, CancellationToken cancellationToken)
    {
        var buffer = ArrayPool<byte>.Shared.Rent(CopyBufferBytes);
        try
        {
            while (true)
            {
                var read = await upstream.ReadAsync(buffer.AsMemory(0, CopyBufferBytes), cancellationToken);
                if (read == 0)
                {
                    return;
                }

                await response.WriteAsync(buffer.AsMemory(0, read), cancellationToken);
                await response.FlushAsync(cancellationToken);
            }
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(buffer);
        }
    }

    private async Task<StreamRelayStatus> ForwardRejectionAsync(
        HttpContext context,
        HttpResponseMessage upstream,
        StreamAccount account,
        StreamToken token)
    {
        var status = (int)upstream.StatusCode;
        if (upstream.StatusCode is not (HttpStatusCode.TooManyRequests or HttpStatusCode.ServiceUnavailable))
        {
            logger.LogWarning(
                "Upstream stream for user {SiloUserId} on channel {ChannelId} answered {StatusCode}",
                account.SiloUserId,
                token.ChannelId,
                status);
            await WriteUnavailableAsync(context);
            return StreamRelayStatus.UpstreamUnavailable;
        }

        // A backend that is at capacity tells the client when to retry; forward that hint and
        // the status, and copy no body so nothing upstream-authored reaches the client.
        context.Response.StatusCode = status;
        context.Response.Headers.CacheControl = "no-store";
        if (upstream.Headers.TryGetValues("Retry-After", out var retryAfter))
        {
            context.Response.Headers.RetryAfter = string.Join(", ", retryAfter);
        }

        logger.LogInformation(
            "Upstream stream for user {SiloUserId} on channel {ChannelId} answered {StatusCode}; forwarded verbatim",
            account.SiloUserId,
            token.ChannelId,
            status);

        await context.Response.CompleteAsync();
        return StreamRelayStatus.UpstreamRejected;
    }

    private static Task WriteUnavailableAsync(HttpContext context)
    {
        if (context.Response.HasStarted)
        {
            return Task.CompletedTask;
        }

        return WriteJsonAsync(
            context,
            StatusCodes.Status503ServiceUnavailable,
            new StreamRelayError(StreamRelayError.BackendUnavailable));
    }

    private static Task<StreamRelayStatus> ClassifyCancellationAsync(StreamRegistration registration) =>
        Task.FromResult(
            registration.IsCancellationRequested
                ? StreamRelayStatus.Revoked
                : StreamRelayStatus.ClientAborted);

    internal static Task WriteJsonAsync(HttpContext context, int status, StreamRelayError body)
    {
        context.Response.StatusCode = status;
        context.Response.Headers.CacheControl = "no-store";
        return context.Response.WriteAsJsonAsync(body, options: null, contentType: "application/json");
    }

    internal static Uri BuildUpstreamUri(
        DispatcharrBackendConfig backend,
        StreamAccount account,
        int upstreamChannelId,
        string variant = StreamVariants.Source)
    {
        ArgumentOutOfRangeException.ThrowIfLessThanOrEqual(upstreamChannelId, 0);

        var baseUri = new Uri(backend.BaseUrl.TrimEnd('/') + "/", UriKind.Absolute);
        var path = string.Create(
            CultureInfo.InvariantCulture,
            $"live/{Uri.EscapeDataString(account.DispatcharrUsername!)}/{Uri.EscapeDataString(account.XcPassword!)}/{upstreamChannelId}.ts");

        // Dispatcharr applies an Output Profile (a transcode before delivery) when the
        // request names one; the id comes from this gateway's own config, never the client.
        if (StreamVariants.IsTranscoded(variant)
            && backend.OutputProfiles is { } profiles
            && profiles.TryGetValue(variant, out var profileId))
        {
            path += string.Create(CultureInfo.InvariantCulture, $"?output_profile={profileId}");
        }

        return new Uri(baseUri, path);
    }
}

/// <summary>
/// The rejection body for a stream that never started. Only a stable reason code is
/// returned; no backend detail, credential or token material reaches the client.
/// </summary>
public sealed record StreamRelayError(string Reason)
{
    public const string UserLimitReached = "user_limit_reached";
    public const string GroupLimitReached = "group_limit_reached";
    public const string GlobalLimitReached = "global_limit_reached";
    public const string TranscodeLimitReached = "transcode_limit_reached";
    public const string AudioTranscodeLimitReached = "audio_transcode_limit_reached";
    public const string BackendUnavailable = "backend_unavailable";
}
