// SPDX-License-Identifier: AGPL-3.0-or-later
using System.Net;
using System.Net.Http.Headers;
using Grainwave.LiveGateway.Dvr;

namespace Grainwave.LiveGateway.Tests;

/// <summary>
/// The local source ffmpeg reads recordings from: loopback only, one unguessable path, Range
/// passthrough so ffmpeg can seek, and no way out to the backend through a redirect or header.
/// </summary>
public sealed class LoopbackRecordingSourceProxyTests
{
    private const string SecretKey = "synthetic-upstream-key";

    private static readonly byte[] File = "0123456789"u8.ToArray();

    // ffmpeg is a plain client; a system proxy must not get between the test and the loopback.
    private readonly HttpClient _client = new(new SocketsHttpHandler { AllowAutoRedirect = false, UseProxy = false });

    [Fact]
    public async Task Get_PassesRangeThrough_AndExposesOnlyMediaHeaders()
    {
        string? upstreamRange = null;
        await using var proxy = await StartAsync((range, _) =>
        {
            upstreamRange = range;
            var response = new HttpResponseMessage(HttpStatusCode.PartialContent)
            {
                Content = new ByteArrayContent(File[2..6]),
                RequestMessage = new HttpRequestMessage { Headers = { { "X-API-Key", SecretKey } } },
            };
            response.Content.Headers.ContentType = new MediaTypeHeaderValue("video/x-matroska");
            response.Content.Headers.ContentRange = new ContentRangeHeaderValue(2, 5, File.Length);
            response.Headers.Add("X-API-Key", SecretKey);
            response.Headers.Add("Set-Cookie", "session=1");
            return Task.FromResult<HttpResponseMessage?>(response);
        });

        using var res = await SendAsync(HttpMethod.Get, proxy.SourceUri, "bytes=2-5");

        Assert.True(proxy.SourceUri.IsLoopback);
        Assert.Equal("bytes=2-5", upstreamRange);
        Assert.Equal(HttpStatusCode.PartialContent, res.StatusCode);
        Assert.Equal("2345", await res.Content.ReadAsStringAsync());
        Assert.Equal("bytes 2-5/10", res.Content.Headers.ContentRange?.ToString());
        Assert.Equal(4, res.Content.Headers.ContentLength);
        Assert.Contains("bytes", res.Headers.AcceptRanges);
        Assert.Equal("video/x-matroska", res.Content.Headers.ContentType?.MediaType);
        Assert.DoesNotContain(SecretKey, res.Headers.ToString(), StringComparison.Ordinal);
        Assert.False(res.Headers.Contains("Set-Cookie"));
    }

    [Fact]
    public async Task Head_ReturnsHeadersWithoutABody()
    {
        await using var proxy = await StartAsync(FullFile);

        using var res = await SendAsync(HttpMethod.Head, proxy.SourceUri);

        Assert.Equal(HttpStatusCode.OK, res.StatusCode);
        Assert.Equal(File.Length, res.Content.Headers.ContentLength);
        Assert.Empty(await res.Content.ReadAsByteArrayAsync());
    }

    [Fact]
    public async Task AnythingButTheNoncePath_IsRefusedWithoutTouchingTheBackend()
    {
        var upstreamCalls = 0;
        await using var proxy = await StartAsync((range, ct) =>
        {
            Interlocked.Increment(ref upstreamCalls);
            return FullFile(range, ct);
        });
        var nonce = proxy.SourceUri.AbsolutePath;
        Assert.Equal(1 + 32, nonce.Length);

        foreach (var path in new[] { "/", "/wrong", nonce[..^1], nonce + "0", nonce + "/", nonce + "?x=1" })
        {
            using var res = await SendAsync(HttpMethod.Get, new Uri(proxy.SourceUri, path));
            Assert.Equal(HttpStatusCode.NotFound, res.StatusCode);
        }

        using (var post = await SendAsync(HttpMethod.Post, proxy.SourceUri))
        {
            Assert.Equal(HttpStatusCode.MethodNotAllowed, post.StatusCode);
        }

        using (var multiRange = await SendAsync(HttpMethod.Get, proxy.SourceUri, "bytes=0-1,4-5"))
        {
            Assert.Equal(HttpStatusCode.RequestedRangeNotSatisfiable, multiRange.StatusCode);
        }

        Assert.Equal(0, upstreamCalls);
    }

    [Theory]
    [InlineData(HttpStatusCode.Found, HttpStatusCode.BadGateway, true)]
    [InlineData(HttpStatusCode.TemporaryRedirect, HttpStatusCode.BadGateway, true)]
    [InlineData(HttpStatusCode.Forbidden, HttpStatusCode.BadGateway, true)]
    [InlineData(HttpStatusCode.BadGateway, HttpStatusCode.BadGateway, true)]
    [InlineData(HttpStatusCode.ServiceUnavailable, HttpStatusCode.BadGateway, true)]
    [InlineData(HttpStatusCode.NotFound, HttpStatusCode.NotFound, false)]
    [InlineData(HttpStatusCode.RequestedRangeNotSatisfiable, HttpStatusCode.RequestedRangeNotSatisfiable, false)]
    public async Task UpstreamRefusal_NeverForwardsALocation_AndReportsBackendFailures(
        HttpStatusCode upstream,
        HttpStatusCode expected,
        bool sourceFailed)
    {
        await using var proxy = await StartAsync((_, _) => Task.FromResult<HttpResponseMessage?>(
            new HttpResponseMessage(upstream) { Headers = { Location = new Uri("http://evil.example/steal") } }));

        using var res = await SendAsync(HttpMethod.Get, proxy.SourceUri);

        Assert.Equal(expected, res.StatusCode);
        Assert.Null(res.Headers.Location);
        Assert.Equal(sourceFailed, proxy.SourceFailed);
    }

    [Fact]
    public async Task UnreachableUpstream_IsReported_AndALaterSuccessDoesNotClearIt()
    {
        var calls = 0;
        await using var proxy = await StartAsync((range, ct) => Interlocked.Increment(ref calls) == 1
            ? Task.FromResult<HttpResponseMessage?>(null)
            : FullFile(range, ct));

        using (var unreachable = await SendAsync(HttpMethod.Get, proxy.SourceUri))
        {
            Assert.Equal(HttpStatusCode.ServiceUnavailable, unreachable.StatusCode);
        }

        using (var recovered = await SendAsync(HttpMethod.Get, proxy.SourceUri))
        {
            Assert.Equal(HttpStatusCode.OK, recovered.StatusCode);
        }

        Assert.True(proxy.SourceFailed);
    }

    [Fact]
    public async Task UpstreamTimingOutBeforeItsHeaders_IsReported()
    {
        // HttpClient reports its own timeout as a cancellation nobody asked for.
        await using var proxy = await StartAsync((_, _) => throw new TaskCanceledException());

        await Assert.ThrowsAnyAsync<HttpRequestException>(() => SendAsync(HttpMethod.Get, proxy.SourceUri));
        Assert.True(proxy.SourceFailed);
    }

    [Fact]
    public async Task UpstreamDroppingMidBody_BreaksTheTransfer_AndIsReported()
    {
        // No Content-Length, so only an aborted connection tells the reader it was cut short.
        await using var proxy = await StartAsync((_, _) => Task.FromResult<HttpResponseMessage?>(
            new HttpResponseMessage(HttpStatusCode.OK) { Content = new StreamContent(new DroppingStream()) }));

        await Assert.ThrowsAnyAsync<HttpRequestException>(() => _client.GetStringAsync(proxy.SourceUri));
        Assert.True(proxy.SourceFailed);
    }

    [Fact]
    public async Task Dispose_CancelsATransferInFlight_AndStopsListening()
    {
        var cancelled = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var reached = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var proxy = await StartAsync(async (_, ct) =>
        {
            using var registration = ct.Register(() => cancelled.TrySetResult());
            reached.TrySetResult();
            await Task.Delay(Timeout.Infinite, ct);
            return null;
        });
        var pending = _client.GetAsync(proxy.SourceUri);
        await reached.Task.WaitAsync(TimeSpan.FromSeconds(5));

        await proxy.DisposeAsync();

        await cancelled.Task.WaitAsync(TimeSpan.FromSeconds(5));
        await Assert.ThrowsAnyAsync<HttpRequestException>(() => pending);
        await Assert.ThrowsAnyAsync<HttpRequestException>(() => _client.GetAsync(proxy.SourceUri));
        Assert.False(proxy.SourceFailed);
    }

    private static Task<LoopbackRecordingSourceProxy> StartAsync(RecordingSourceOpener openSource) =>
        LoopbackRecordingSourceProxy.StartAsync(openSource, CancellationToken.None);

    private static Task<HttpResponseMessage?> FullFile(string? range, CancellationToken cancellationToken) =>
        Task.FromResult<HttpResponseMessage?>(new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new ByteArrayContent(File),
        });

    private async Task<HttpResponseMessage> SendAsync(HttpMethod method, Uri uri, string? range = null)
    {
        using var request = new HttpRequestMessage(method, uri);
        if (range is not null)
        {
            request.Headers.TryAddWithoutValidation("Range", range);
        }

        return await _client.SendAsync(request);
    }

    private sealed class DroppingStream : MemoryStream
    {
        private bool _sent;

        // Not seekable, so HttpContent cannot work out a length.
        public override bool CanSeek => false;

        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            if (_sent)
            {
                throw new IOException("backend dropped the connection");
            }

            _sent = true;
            File.CopyTo(buffer);
            return ValueTask.FromResult(File.Length);
        }
    }
}
