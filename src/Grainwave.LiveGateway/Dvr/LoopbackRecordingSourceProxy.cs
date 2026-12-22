// SPDX-License-Identifier: AGPL-3.0-or-later
using System.Buffers;
using System.Net;
using System.Security.Cryptography;
using System.Text;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.AspNetCore.Http.Features;
using Microsoft.AspNetCore.Server.Kestrel.Core;
using Microsoft.AspNetCore.Server.Kestrel.Transport.Sockets;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;

namespace Grainwave.LiveGateway.Dvr;

/// <summary>
/// A per-request HTTP source on <c>127.0.0.1</c> that lets ffmpeg read and seek one
/// recording without ever seeing the Dispatcharr URL or API key: ffmpeg gets only
/// <see cref="SourceUri"/>, whose path is a random 128-bit nonce that dies with this
/// instance. Requests reach the backend through <see cref="RecordingSourceOpener"/>, which
/// attaches the key in memory and does not follow redirects.
/// </summary>
public sealed class LoopbackRecordingSourceProxy : IAsyncDisposable
{
    private const int NonceBytes = 16;

    private static readonly TimeSpan StopTimeout = TimeSpan.FromSeconds(1);

    private readonly RecordingSourceOpener _openSource;
    private readonly byte[] _expectedPath;
    private readonly KestrelServer _server;
    private readonly CancellationTokenSource _lifetime = new();
    private volatile bool _sourceFailed;

    private LoopbackRecordingSourceProxy(RecordingSourceOpener openSource, string path)
    {
        _openSource = openSource;
        _expectedPath = Encoding.ASCII.GetBytes(path);

        var options = new KestrelServerOptions { AddServerHeader = false };

        // A paused viewer stalls ffmpeg, which then stops reading here. Without this, Kestrel
        // would drop that connection as too slow and end the playback.
        options.Limits.MinResponseDataRate = null;
        options.Listen(IPAddress.Loopback, port: 0, static listen => listen.Protocols = HttpProtocols.Http1);

        // Unlogged on purpose: request logs would carry the nonce.
        _server = new KestrelServer(
            Options.Create(options),
            new SocketTransportFactory(Options.Create(new SocketTransportOptions()), NullLoggerFactory.Instance),
            NullLoggerFactory.Instance);
    }

    /// <summary>The only URL this proxy answers.</summary>
    public Uri SourceUri { get; private set; } = null!;

    /// <summary>
    /// True once the backend refused or dropped a transfer that ffmpeg still wanted. ffmpeg can
    /// exit cleanly after that, so its exit code alone does not prove a complete recording.
    /// </summary>
    public bool SourceFailed => _sourceFailed;

    public static async Task<LoopbackRecordingSourceProxy> StartAsync(
        RecordingSourceOpener openSource,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(openSource);

        var path = "/" + Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(NonceBytes));
        var proxy = new LoopbackRecordingSourceProxy(openSource, path);
        try
        {
            await proxy._server.StartAsync(new ProxyApplication(proxy), cancellationToken);
            var address = proxy._server.Features.Get<IServerAddressesFeature>()!.Addresses.Single();
            proxy.SourceUri = new Uri(new Uri(address), path);
            return proxy;
        }
        catch
        {
            await proxy.DisposeAsync();
            throw;
        }
    }

    public async ValueTask DisposeAsync()
    {
        await _lifetime.CancelAsync();
        using (var stopTimeout = new CancellationTokenSource(StopTimeout))
        {
            await _server.StopAsync(stopTimeout.Token);
        }

        _server.Dispose();
        _lifetime.Dispose();
    }

    private async Task HandleAsync(HttpContext context)
    {
        var request = context.Request;
        if (!CryptographicOperations.FixedTimeEquals(
                Encoding.UTF8.GetBytes(request.Path.Value ?? string.Empty),
                _expectedPath)
            || request.QueryString.HasValue)
        {
            context.Response.StatusCode = StatusCodes.Status404NotFound;
            return;
        }

        var isHead = HttpMethods.IsHead(request.Method);
        if (!isHead && !HttpMethods.IsGet(request.Method))
        {
            context.Response.StatusCode = StatusCodes.Status405MethodNotAllowed;
            return;
        }

        string? range = null;
        var rangeValues = request.Headers.Range;
        if (rangeValues.Count > 0
            && (rangeValues.Count != 1 || !RecordingRelay.TryValidateSingleByteRange(rangeValues[0], out range)))
        {
            context.Response.StatusCode = StatusCodes.Status416RangeNotSatisfiable;
            return;
        }

        using var linked = CancellationTokenSource.CreateLinkedTokenSource(context.RequestAborted, _lifetime.Token);
        try
        {
            // A HEAD is also sent upstream as a GET whose body is never read.
            using var upstream = await _openSource(range, linked.Token);
            if (upstream is null)
            {
                MarkSourceFailed(linked.Token);
                context.Response.StatusCode = StatusCodes.Status503ServiceUnavailable;
                return;
            }

            // Anything else, redirects included, must not reach ffmpeg: it would follow a
            // Location header out of this proxy.
            if (upstream.StatusCode is not (HttpStatusCode.OK
                or HttpStatusCode.PartialContent
                or HttpStatusCode.NotFound
                or HttpStatusCode.RequestedRangeNotSatisfiable))
            {
                MarkSourceFailed(linked.Token);
                context.Response.StatusCode = StatusCodes.Status502BadGateway;
                return;
            }

            context.Response.StatusCode = (int)upstream.StatusCode;
            var upstreamHeaders = upstream.Content.Headers;
            if (upstreamHeaders.ContentRange is { } contentRange)
            {
                context.Response.Headers.ContentRange = contentRange.ToString();
            }

            if (!upstream.IsSuccessStatusCode)
            {
                return;
            }

            context.Response.ContentType = RecordingRelay.SanitizeMediaType(upstreamHeaders.ContentType?.MediaType);
            context.Response.ContentLength = upstreamHeaders.ContentLength;
            if (upstream.Headers.AcceptRanges.Contains("bytes") || upstream.StatusCode == HttpStatusCode.PartialContent)
            {
                context.Response.Headers.AcceptRanges = "bytes";
            }

            if (!isHead)
            {
                await CopyBodyAsync(upstream, context.Response, linked.Token);
            }
        }
        catch (Exception ex) when (ex is OperationCanceledException or IOException or HttpRequestException)
        {
            // These two can only come from the backend, such as a timeout before its headers.
            // An IOException may be ffmpeg hanging up, so CopyBodyAsync judges backend reads.
            if (ex is OperationCanceledException or HttpRequestException)
            {
                MarkSourceFailed(linked.Token);
            }

            // Abort rather than end the body, so ffmpeg never takes a dropped transfer for the end of the file.
            context.Abort();
        }
    }

    /// <summary>ffmpeg hanging up to seek elsewhere cancels the request and is not a failure.</summary>
    private void MarkSourceFailed(CancellationToken cancellationToken)
    {
        if (!cancellationToken.IsCancellationRequested)
        {
            _sourceFailed = true;
        }
    }

    private async Task CopyBodyAsync(
        HttpResponseMessage upstream,
        HttpResponse response,
        CancellationToken cancellationToken)
    {
        await using var body = await upstream.Content.ReadAsStreamAsync(cancellationToken);
        var buffer = ArrayPool<byte>.Shared.Rent(RecordingRelay.CopyBufferBytes);
        try
        {
            while (true)
            {
                int read;
                try
                {
                    read = await body.ReadAsync(buffer, cancellationToken);
                }
                catch (Exception ex) when (ex is IOException or HttpRequestException)
                {
                    MarkSourceFailed(cancellationToken);
                    throw;
                }

                if (read == 0)
                {
                    return;
                }

                await response.Body.WriteAsync(buffer.AsMemory(0, read), cancellationToken);
                await response.Body.FlushAsync(cancellationToken);
            }
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(buffer);
        }
    }

    private sealed class ProxyApplication(LoopbackRecordingSourceProxy proxy) : IHttpApplication<HttpContext>
    {
        public HttpContext CreateContext(IFeatureCollection contextFeatures) => new DefaultHttpContext(contextFeatures);

        public Task ProcessRequestAsync(HttpContext context) => proxy.HandleAsync(context);

        public void DisposeContext(HttpContext context, Exception? exception)
        {
        }
    }
}
