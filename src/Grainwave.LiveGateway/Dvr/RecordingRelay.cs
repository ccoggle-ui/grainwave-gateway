// SPDX-License-Identifier: AGPL-3.0-or-later
using System.Buffers;
using System.Globalization;
using System.Net;
using System.Text;
using System.Text.RegularExpressions;
using Grainwave.LiveGateway.Backends;
using Grainwave.LiveGateway.Provisioning;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Grainwave.LiveGateway.Dvr;

/// <summary>
/// Relays DVR recordings (completed files with Range passthrough and in-progress HLS
/// playlists + segments) from Dispatcharr using the backend admin API key.
/// <para>
/// The underlying <see cref="HttpClient"/> has <c>AllowAutoRedirect = false</c>. Dispatcharr
/// 302s between <c>/file/</c> and <c>/hls/index.m3u8</c>; the relay validates any redirect
/// target stays on the same backend origin and recording path, follows it server-side, and
/// never forwards a backend <c>Location</c> header, API key, or caller <c>Authorization</c>.
/// </para>
/// </summary>
public sealed partial class RecordingRelay(
    IHttpClientFactory httpClientFactory,
    IBackendRegistry backendRegistry,
    IOptions<DvrOptions> options,
    ILogger<RecordingRelay> logger)
{
    public const string HttpClientName = "grainwave-dvr";
    public const int CopyBufferBytes = 64 * 1024;

    [GeneratedRegex("^bytes=(?:(?<start>\\d+)-(?<end>\\d*)|-(?<suffix>\\d+))$", RegexOptions.CultureInvariant)]
    private static partial Regex SingleByteRangeRegex();

    [GeneratedRegex("^bytes\\s+(?<start>\\d+)-(?<end>\\d+)/(?<total>\\d+)$", RegexOptions.CultureInvariant)]
    private static partial Regex ContentRangeRegex();

    [GeneratedRegex("^bytes\\s+\\*/(?<total>\\d+)$", RegexOptions.CultureInvariant)]
    private static partial Regex UnsatisfiableContentRangeRegex();

    public async Task RelayFileAsync(
        HttpContext context,
        RecordingToken token,
        string rawToken,
        CancellationToken cancellationToken)
    {
        var backend = backendRegistry.Find(token.BackendId);
        if (backend is null)
        {
            await WriteStatusAsync(context, StatusCodes.Status503ServiceUnavailable);
            return;
        }

        string? sanitizedRange = null;
        if (context.Request.Headers.TryGetValue("Range", out var rangeValues) && rangeValues.Count > 0)
        {
            if (rangeValues.Count != 1 || !TryValidateSingleByteRange(rangeValues[0], out sanitizedRange))
            {
                await WriteRangeNotSatisfiableAsync(context, totalLength: null);
                return;
            }
        }

        var backendBaseUri = DispatcharrClient.BuildBaseUri(backend);
        var fileUri = DispatcharrClient.BuildUri(
            backendBaseUri,
            string.Create(CultureInfo.InvariantCulture, $"api/channels/recordings/{token.DispatcharrRecordingId}/file/"));

        await FetchAndRelayFileAsync(
            context,
            backend,
            backendBaseUri,
            fileUri,
            token,
            rawToken,
            sanitizedRange,
            allowRedirectToHls: true,
            cancellationToken);
    }

    public async Task RelayPlaylistAsync(
        HttpContext context,
        RecordingToken token,
        string rawToken,
        CancellationToken cancellationToken)
    {
        var backend = backendRegistry.Find(token.BackendId);
        if (backend is null)
        {
            await WriteStatusAsync(context, StatusCodes.Status503ServiceUnavailable);
            return;
        }

        var backendBaseUri = DispatcharrClient.BuildBaseUri(backend);
        var hlsUri = DispatcharrClient.BuildUri(
            backendBaseUri,
            string.Create(CultureInfo.InvariantCulture, $"api/channels/recordings/{token.DispatcharrRecordingId}/hls/index.m3u8"));

        await FetchAndRelayPlaylistAsync(
            context,
            backend,
            backendBaseUri,
            hlsUri,
            token,
            rawToken,
            allowRedirectToFile: true,
            cancellationToken);
    }

    public async Task RelaySegmentAsync(
        HttpContext context,
        RecordingToken token,
        string segment,
        CancellationToken cancellationToken)
    {
        if (!HlsPlaylistRewriter.IsSafeSegmentOrAssetName(segment))
        {
            await WriteStatusAsync(context, StatusCodes.Status400BadRequest);
            return;
        }

        var backend = backendRegistry.Find(token.BackendId);
        if (backend is null)
        {
            await WriteStatusAsync(context, StatusCodes.Status503ServiceUnavailable);
            return;
        }

        var backendBaseUri = DispatcharrClient.BuildBaseUri(backend);
        var segmentUri = DispatcharrClient.BuildUri(
            backendBaseUri,
            string.Create(CultureInfo.InvariantCulture, $"api/channels/recordings/{token.DispatcharrRecordingId}/hls/{segment}"));

        using var upstream = await SendBackendRequestAsync(
            backend,
            segmentUri,
            rangeHeader: null,
            cancellationToken);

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

        context.Response.StatusCode = StatusCodes.Status200OK;
        context.Response.ContentType = SegmentContentType(segment);
        context.Response.Headers.CacheControl = "no-store";
        context.Response.Headers["X-Accel-Buffering"] = "no";
        if (upstream.Content.Headers.ContentLength is { } contentLength && contentLength >= 0)
        {
            context.Response.ContentLength = contentLength;
        }

        await StreamBodyUnbufferedAsync(context, upstream, cancellationToken);
    }

    private async Task FetchAndRelayFileAsync(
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
            return;
        }

        if (IsRedirect(upstream.StatusCode))
        {
            if (!allowRedirectToHls
                || !TryResolveSafeRedirect(backendBaseUri, requestUri, upstream, out var redirectUri)
                || !IsExpectedHlsPlaylistPath(backendBaseUri, token.DispatcharrRecordingId, redirectUri))
            {
                logger.LogWarning(
                    "Refused unsafe DVR file redirect for backend {BackendId} recording {RecordingId}",
                    backend.Id,
                    token.DispatcharrRecordingId);
                await WriteStatusAsync(context, StatusCodes.Status502BadGateway);
                return;
            }

            await FetchAndRelayPlaylistAsync(
                context,
                backend,
                backendBaseUri,
                redirectUri,
                token,
                rawToken,
                allowRedirectToFile: false,
                cancellationToken);
            return;
        }

        if (upstream.StatusCode == HttpStatusCode.NotFound)
        {
            await WriteStatusAsync(context, StatusCodes.Status404NotFound);
            return;
        }

        if (upstream.StatusCode == HttpStatusCode.RequestedRangeNotSatisfiable)
        {
            var total = TryParseUnsatisfiableTotal(upstream);
            await WriteRangeNotSatisfiableAsync(context, total);
            return;
        }

        if (upstream.StatusCode == HttpStatusCode.PartialContent)
        {
            if (!TryValidateContentRange(upstream, out var contentRangeHeader, out var expectedLength, out var totalLength))
            {
                await WriteRangeNotSatisfiableAsync(context, totalLength);
                return;
            }

            context.Response.StatusCode = StatusCodes.Status206PartialContent;
            context.Response.ContentType = SanitizeMediaType(upstream.Content.Headers.ContentType?.MediaType);
            context.Response.Headers.ContentRange = contentRangeHeader;
            context.Response.Headers.AcceptRanges = "bytes";
            context.Response.ContentLength = expectedLength;
            context.Response.Headers.CacheControl = "no-store";
            context.Response.Headers["X-Accel-Buffering"] = "no";

            await StreamBodyUnbufferedAsync(context, upstream, cancellationToken);
            return;
        }

        if (upstream.StatusCode != HttpStatusCode.OK)
        {
            await WriteStatusAsync(context, StatusCodes.Status502BadGateway);
            return;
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
    }

    private async Task FetchAndRelayPlaylistAsync(
        HttpContext context,
        DispatcharrBackendConfig backend,
        Uri backendBaseUri,
        Uri requestUri,
        RecordingToken token,
        string rawToken,
        bool allowRedirectToFile,
        CancellationToken cancellationToken)
    {
        using var upstream = await SendBackendRequestAsync(backend, requestUri, rangeHeader: null, cancellationToken);
        if (upstream is null)
        {
            await WriteStatusAsync(context, StatusCodes.Status503ServiceUnavailable);
            return;
        }

        if (IsRedirect(upstream.StatusCode))
        {
            if (!allowRedirectToFile
                || !TryResolveSafeRedirect(backendBaseUri, requestUri, upstream, out var redirectUri)
                || !IsExpectedFilePath(backendBaseUri, token.DispatcharrRecordingId, redirectUri))
            {
                logger.LogWarning(
                    "Refused unsafe DVR HLS redirect for backend {BackendId} recording {RecordingId}",
                    backend.Id,
                    token.DispatcharrRecordingId);
                await WriteStatusAsync(context, StatusCodes.Status502BadGateway);
                return;
            }

            string? sanitizedRange = null;
            if (context.Request.Headers.TryGetValue("Range", out var rangeValues) && rangeValues.Count > 0)
            {
                if (rangeValues.Count != 1 || !TryValidateSingleByteRange(rangeValues[0], out sanitizedRange))
                {
                    await WriteRangeNotSatisfiableAsync(context, totalLength: null);
                    return;
                }
            }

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

        var playlistText = await ReadBoundedTextAsync(upstream, options.Value.MaxPlaylistBytes, cancellationToken);
        if (playlistText is null)
        {
            await WriteStatusAsync(context, StatusCodes.Status502BadGateway);
            return;
        }

        var pathBase = context.Request.PathBase.Value?.TrimEnd('/') ?? string.Empty;
        var segmentPrefix = $"{pathBase}/rec/{rawToken}/seg";

        if (!HlsPlaylistRewriter.TryRewrite(
                playlistText,
                backendBaseUri,
                token.DispatcharrRecordingId,
                segmentPrefix,
                out var rewritten))
        {
            logger.LogWarning(
                "Refused HLS playlist with unsafe or off-origin URI for backend {BackendId} recording {RecordingId}",
                backend.Id,
                token.DispatcharrRecordingId);
            await WriteStatusAsync(context, StatusCodes.Status502BadGateway);
            return;
        }

        var bytes = Encoding.UTF8.GetBytes(rewritten);
        context.Response.StatusCode = StatusCodes.Status200OK;
        context.Response.ContentType = "application/vnd.apple.mpegurl";
        context.Response.ContentLength = bytes.Length;
        context.Response.Headers.CacheControl = "no-store";
        context.Response.Headers["X-Accel-Buffering"] = "no";
        await context.Response.Body.WriteAsync(bytes, cancellationToken);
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
            logger.LogWarning(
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

        var client = httpClientFactory.CreateClient(HttpClientName);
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
            logger.LogWarning(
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

    private static string SanitizeMediaType(string? mediaType)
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
}
