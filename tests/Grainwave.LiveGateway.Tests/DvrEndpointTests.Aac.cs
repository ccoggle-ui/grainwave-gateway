// SPDX-License-Identifier: AGPL-3.0-or-later
using System.Collections.Concurrent;
using System.Net;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using Grainwave.LiveGateway.Auth;
using Grainwave.LiveGateway.Dvr;
using Grainwave.LiveGateway.Streams;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;

namespace Grainwave.LiveGateway.Tests;

/// <summary>
/// The <c>dvr_aac</c> contract: variant selection on play, fMP4 for completed recordings,
/// per-segment transcoding for in-progress ones, the audio transcode cap, the 409 answers
/// that move a client between the two, and immediate slot release on DELETE. The transcoder
/// is faked here; <see cref="FfmpegRecordingAudioTranscoderTests"/> covers the real one.
/// </summary>
public sealed partial class DvrEndpointTests
{
    private const string TwoSegmentPlaylist =
        $"""
        #EXTM3U
        #EXT-X-VERSION:3
        #EXT-X-MAP:URI="init.mp4"
        #EXTINF:4.0,
        {BackendBaseUrl}/api/channels/recordings/1/hls/seg_00001.ts
        #EXTINF:4.0,
        {BackendBaseUrl}/api/channels/recordings/1/hls/seg_00002.ts
        """;

    [Theory]
    [InlineData("", false, "", "file", "source")]
    [InlineData("?variant=", false, "", "file", "source")]
    [InlineData("?variant=source", false, "", "file", "source")]
    [InlineData("?variant=aac", false, "/aac", "fmp4", "aac")]
    [InlineData("", true, "/index.m3u8", "hls", "source")]
    [InlineData("?variant=aac", true, "/aac/index.m3u8", "hls", "aac")]
    public async Task Play_VariantSelectsUrlAndKind(
        string query,
        bool inProgress,
        string expectedSuffix,
        string expectedKind,
        string expectedVariant)
    {
        await using var host = await AacHost.CreateAsync(this);
        if (inProgress)
        {
            host.SetInProgress();
        }
        else
        {
            host.SetCompleted("MKV");
        }

        using var res = await host.PlayAsync(query);

        Assert.Equal(HttpStatusCode.OK, res.StatusCode);
        var play = (await res.Content.ReadFromJsonAsync<RecordingPlayResponse>())!;
        Assert.EndsWith($"/livetv/rec/{play.Token}{expectedSuffix}", play.Url, StringComparison.Ordinal);
        Assert.Equal(expectedKind, play.Kind);
        Assert.Equal(expectedVariant, play.Variant);
    }

    [Theory]
    [InlineData("p720_60")]
    [InlineData("AAC")]
    [InlineData("nope")]
    public async Task Play_UnsupportedVariant_Returns400(string variant)
    {
        await using var host = await AacHost.CreateAsync(this);
        host.SetCompleted("MKV");

        using var res = await host.PlayAsync($"?variant={variant}");

        await AssertProblemAsync(res, HttpStatusCode.BadRequest, GatewayProblemCodes.InvalidRequest);
    }

    [Fact]
    public async Task Info_AdvertisesDvrAac()
    {
        await using var host = await AacHost.CreateAsync(this);

        using var doc = JsonDocument.Parse(await host.Anon.GetStringAsync("/livetv/api/v1/info"));

        Assert.Contains("dvr_aac", doc.RootElement.GetProperty("features").EnumerateArray().Select(e => e.GetString()));
    }

    [Theory]
    [InlineData("", 0d)]
    [InlineData("?start=90.5", 90.5d)]
    [InlineData("?start=86400", 86400d)]
    public async Task AacFile_StreamsFmp4FromStart_WithCors_AndFreesTheSlot(string query, double expectedStart)
    {
        await using var host = await AacHost.CreateAsync(this);
        host.SetCompleted("MKV-BYTES");
        var token = await host.PlayTokenAsync();

        using (var res = await host.Anon.GetAsync($"/livetv/rec/{token}/aac{query}"))
        {
            Assert.Equal(HttpStatusCode.OK, res.StatusCode);
            Assert.Equal("video/mp4", res.Content.Headers.ContentType?.MediaType);
            Assert.True(res.Headers.CacheControl?.NoStore);
            AssertWildcardOrigin(res);
            Assert.Equal("FMP4|MKV-BYTES", await res.Content.ReadAsStringAsync());
        }

        Assert.Equal(expectedStart, Assert.Single(host.Transcoder.FileStarts));
        Assert.Equal(0, host.Registry.ActiveCount);
    }

    [Theory]
    [InlineData("-1")]
    [InlineData("abc")]
    [InlineData("99999")]
    [InlineData("NaN")]
    [InlineData("Infinity")]
    [InlineData("1,5")]
    [InlineData("")]
    public async Task AacFile_InvalidStart_Returns400_WithoutTranscoding(string start)
    {
        await using var host = await AacHost.CreateAsync(this);
        host.SetCompleted("MKV");
        var token = await host.PlayTokenAsync();

        using var res = await host.Anon.GetAsync($"/livetv/rec/{token}/aac?start={start}");

        await AssertProblemAsync(res, HttpStatusCode.BadRequest, GatewayProblemCodes.InvalidRequest);
        Assert.Empty(host.Transcoder.FileStarts);
    }

    [Fact]
    public async Task AacRoutes_RejectBadAndExpiredTokens_AndHideRecordingsWithoutAnOwner()
    {
        await using var host = await AacHost.CreateAsync(this);
        host.SetCompleted("MKV");
        var token = await host.PlayTokenAsync();
        string[] routes = ["aac", "aac/index.m3u8", "aac/seg/seg_00001.ts"];

        foreach (var route in routes)
        {
            using var bad = await host.Anon.GetAsync($"/livetv/rec/not-a-token/{route}");
            Assert.Equal(HttpStatusCode.Unauthorized, bad.StatusCode);
        }

        using (var deleted = await host.Alice.DeleteAsync($"/livetv/api/v1/recordings/{Uri.EscapeDataString(host.RecordingId)}"))
        {
            Assert.Equal(HttpStatusCode.NoContent, deleted.StatusCode);
        }

        foreach (var route in routes)
        {
            using var ownerless = await host.Anon.GetAsync($"/livetv/rec/{token}/{route}");
            await AssertProblemAsync(ownerless, HttpStatusCode.NotFound, GatewayProblemCodes.NotFound);
        }

        host.Clock.Advance(TimeSpan.FromSeconds(RecordingTokenCodec.LifetimeSeconds + 1));
        foreach (var route in routes)
        {
            using var expired = await host.Anon.GetAsync($"/livetv/rec/{token}/{route}");
            Assert.Equal(HttpStatusCode.Unauthorized, expired.StatusCode);
        }
    }

    [Fact]
    public async Task AacRoutes_ShareTheAudioTranscodeCap_WhileSourceStaysAvailable()
    {
        await using var host = await AacHost.CreateAsync(this, streamLimit: 4, maxAudioTranscodes: 1);
        host.SetCompleted("MKV");
        var token = await host.PlayTokenAsync();
        host.Transcoder.HoldFiles();

        using var first = await host.Anon.GetAsync($"/livetv/rec/{token}/aac", HttpCompletionOption.ResponseHeadersRead);
        Assert.Equal(HttpStatusCode.OK, first.StatusCode);

        foreach (var route in new[] { "aac", "aac/index.m3u8", "aac/seg/seg_00001.ts" })
        {
            using var over = await host.Anon.GetAsync($"/livetv/rec/{token}/{route}");
            Assert.Equal(HttpStatusCode.TooManyRequests, over.StatusCode);
            AssertWildcardOrigin(over);
            using var doc = JsonDocument.Parse(await over.Content.ReadAsStringAsync());
            Assert.Equal("audio_transcode_limit_reached", doc.RootElement.GetProperty("reason").GetString());
        }

        using (var source = await host.Anon.GetAsync($"/livetv/rec/{token}"))
        {
            Assert.Equal("MKV", await source.Content.ReadAsStringAsync());
        }

        host.Transcoder.Release();
        Assert.Equal("FMP4|MKV", await first.Content.ReadAsStringAsync());
        using var next = await host.Anon.GetAsync($"/livetv/rec/{token}/aac");
        Assert.Equal(HttpStatusCode.OK, next.StatusCode);
    }

    [Fact]
    public async Task AacFile_UpstreamRefusals_AreAnsweredBeforeTranscoding()
    {
        await using var host = await AacHost.CreateAsync(this, streamLimit: 1);
        var token = await host.PlayTokenAsync();

        using (var missing = await host.Anon.GetAsync($"/livetv/rec/{token}/aac"))
        {
            Assert.Equal(HttpStatusCode.NotFound, missing.StatusCode);
        }

        host.SetInProgress();
        host.Backend.RedirectFileToHls = true;
        using (var inProgress = await host.Anon.GetAsync($"/livetv/rec/{token}/aac"))
        {
            await AssertProblemAsync(inProgress, HttpStatusCode.Conflict, "recording_in_progress");
            Assert.Null(inProgress.Headers.Location);
            AssertWildcardOrigin(inProgress);
        }

        host.Backend.OffOriginRedirectUrl = "http://evil.example/steal";
        using (var evil = await host.Anon.GetAsync($"/livetv/rec/{token}/aac"))
        {
            Assert.Equal(HttpStatusCode.BadGateway, evil.StatusCode);
            Assert.Null(evil.Headers.Location);
        }

        Assert.Empty(host.Transcoder.FileStarts);
        Assert.Equal(0, host.Registry.ActiveCount);
    }

    [Theory]
    [InlineData(RecordingTranscodeStatus.Failed, HttpStatusCode.BadGateway)]
    [InlineData(RecordingTranscodeStatus.Unavailable, HttpStatusCode.ServiceUnavailable)]
    public async Task AacRoutes_TranscoderWithoutOutput_IsNeverAnEmpty200(
        RecordingTranscodeStatus status,
        HttpStatusCode expected)
    {
        await using var host = await AacHost.CreateAsync(this);
        host.SetInProgress();
        host.SetCompleted("MKV");
        var token = await host.PlayTokenAsync();
        host.Transcoder.FailWith = status;

        foreach (var route in new[] { "aac", "aac/seg/seg_00001.ts" })
        {
            using var res = await host.Anon.GetAsync($"/livetv/rec/{token}/{route}");
            Assert.Equal(expected, res.StatusCode);
            Assert.True(res.Headers.CacheControl?.NoStore);
        }

        Assert.Equal(0, host.Registry.ActiveCount);
    }

    [Fact]
    public async Task AacFile_SourceHandedToTheTranscoder_CarriesTheKeyUpstreamOnly()
    {
        await using var host = await AacHost.CreateAsync(this);
        host.SetCompleted("0123456789");
        var token = await host.PlayTokenAsync();
        host.Backend.ObservedRequests.Clear();
        string? seenByFfmpeg = null;
        host.Transcoder.OnFile = async openSource =>
        {
            await using var proxy = await LoopbackRecordingSourceProxy.StartAsync(openSource, CancellationToken.None);
            using var http = new HttpClient();
            using var request = new HttpRequestMessage(HttpMethod.Get, proxy.SourceUri);
            request.Headers.TryAddWithoutValidation("Range", "bytes=2-5");
            using var response = await http.SendAsync(request);
            Assert.Equal("2345", await response.Content.ReadAsStringAsync());
            seenByFfmpeg = $"{proxy.SourceUri} {response.Headers} {response.Content.Headers}";
        };

        using var res = await host.Anon.GetAsync($"/livetv/rec/{token}/aac");

        Assert.Equal(HttpStatusCode.OK, res.StatusCode);
        Assert.NotNull(seenByFfmpeg);
        Assert.DoesNotContain(BackendAdminKey, seenByFfmpeg, StringComparison.Ordinal);
        Assert.DoesNotContain(BackendHost, seenByFfmpeg, StringComparison.Ordinal);
        Assert.All(host.Backend.ObservedRequests, request => Assert.Equal(BackendAdminKey, request.ApiKey));
    }

    [Fact]
    public async Task AacHls_RewritesPlaylistToAacSegments_TranscodesTsOnly_InItsOwnSession()
    {
        await using var host = await AacHost.CreateAsync(this, streamLimit: 2);
        host.SetInProgress();
        var token = await host.PlayTokenAsync();

        using (var playlist = await host.Anon.GetAsync($"/livetv/rec/{token}/aac/index.m3u8"))
        {
            Assert.Equal(HttpStatusCode.OK, playlist.StatusCode);
            var text = await playlist.Content.ReadAsStringAsync();
            Assert.Contains($"\n/livetv/rec/{token}/aac/seg/seg_00001.ts\n", text, StringComparison.Ordinal);
            Assert.Contains($"URI=\"/livetv/rec/{token}/aac/seg/init.mp4\"", text, StringComparison.Ordinal);
            Assert.DoesNotContain(BackendHost, text, StringComparison.Ordinal);
        }

        using (var segment = await host.Anon.GetAsync($"/livetv/rec/{token}/aac/seg/seg_00001.ts"))
        {
            Assert.Equal(HttpStatusCode.OK, segment.StatusCode);
            Assert.Equal("video/mp2t", segment.Content.Headers.ContentType?.MediaType);
            Assert.True(segment.Headers.CacheControl?.NoStore);
            Assert.Equal("AAC|TS-1", await segment.Content.ReadAsStringAsync());
        }

        using (var init = await host.Anon.GetAsync($"/livetv/rec/{token}/aac/seg/init.mp4"))
        {
            Assert.Equal("INIT", await init.Content.ReadAsStringAsync());
        }

        using (var unsafeName = await host.Anon.GetAsync($"/livetv/rec/{token}/aac/seg/passwd"))
        {
            Assert.Equal(HttpStatusCode.BadRequest, unsafeName.StatusCode);
        }

        Assert.Equal(1, host.Registry.ActiveCount);

        // The source session of the same token is separate: raw segments, its own slot.
        using (var source = await host.Anon.GetAsync($"/livetv/rec/{token}/index.m3u8"))
        {
            Assert.Contains($"\n/livetv/rec/{token}/seg/seg_00001.ts\n", await source.Content.ReadAsStringAsync(), StringComparison.Ordinal);
        }

        using (var raw = await host.Anon.GetAsync($"/livetv/rec/{token}/seg/seg_00001.ts"))
        {
            Assert.Equal("TS-1", await raw.Content.ReadAsStringAsync());
        }

        Assert.Equal(2, host.Relay.HlsSessionCount);
        Assert.Equal(2, host.Registry.ActiveCount);
    }

    [Fact]
    public async Task AacHls_WhenRecordingCompletes_Returns409_AndASingleStreamUserCanSwitchToFmp4()
    {
        await using var host = await AacHost.CreateAsync(this, streamLimit: 1);
        host.SetInProgress();
        var token = await host.PlayTokenAsync();
        using (var playlist = await host.Anon.GetAsync($"/livetv/rec/{token}/aac/index.m3u8"))
        {
            Assert.Equal(HttpStatusCode.OK, playlist.StatusCode);
        }

        host.SetCompleted("MKV");
        host.Backend.RedirectHlsToFile = true;
        using (var completed = await host.Anon.GetAsync($"/livetv/rec/{token}/aac/index.m3u8"))
        {
            await AssertProblemAsync(completed, HttpStatusCode.Conflict, "recording_completed");
            AssertWildcardOrigin(completed);
        }

        using var fmp4 = await host.Anon.GetAsync($"/livetv/rec/{token}/aac");
        Assert.Equal(HttpStatusCode.OK, fmp4.StatusCode);
        Assert.Equal("FMP4|MKV", await fmp4.Content.ReadAsStringAsync());
    }

    [Theory]
    [InlineData("index.m3u8", "aac/index.m3u8")]
    [InlineData("aac/index.m3u8", "index.m3u8")]
    public async Task DeleteHls_FreesOnlyThatSessionNow_AndItCannotReopen(string route, string otherRoute)
    {
        await using var host = await AacHost.CreateAsync(this, streamLimit: 2);
        host.SetInProgress();
        var token = await host.PlayTokenAsync();
        foreach (var opened in new[] { route, otherRoute })
        {
            using var res = await host.Anon.GetAsync($"/livetv/rec/{token}/{opened}");
            Assert.Equal(HttpStatusCode.OK, res.StatusCode);
        }

        Assert.Equal(2, host.Registry.ActiveCount);

        for (var attempt = 0; attempt < 2; attempt++)
        {
            using var ended = await host.Anon.DeleteAsync($"/livetv/rec/{token}/{route}");
            Assert.Equal(HttpStatusCode.NoContent, ended.StatusCode);
            Assert.Equal(1, host.Registry.ActiveCount);
        }

        using (var stale = await host.Anon.GetAsync($"/livetv/rec/{token}/{route}"))
        {
            Assert.Equal(HttpStatusCode.NotFound, stale.StatusCode);
        }

        using (var other = await host.Anon.GetAsync($"/livetv/rec/{token}/{otherRoute}"))
        {
            Assert.Equal(HttpStatusCode.OK, other.StatusCode);
        }

        Assert.Equal(1, host.Registry.ActiveCount);

        using var forged = await host.Anon.DeleteAsync($"/livetv/rec/not-a-token/{route}");
        Assert.Equal(HttpStatusCode.Unauthorized, forged.StatusCode);
    }

    [Fact]
    public async Task DeleteAacHls_StopsASegmentTranscodeInFlight()
    {
        await using var host = await AacHost.CreateAsync(this);
        host.SetInProgress();
        var token = await host.PlayTokenAsync();
        var transcoding = host.Transcoder.HoldSegments();

        var segment = host.Anon.GetAsync($"/livetv/rec/{token}/aac/seg/seg_00001.ts");
        await transcoding.WaitAsync(TimeSpan.FromSeconds(5));
        using (var ended = await host.Anon.DeleteAsync($"/livetv/rec/{token}/aac/index.m3u8"))
        {
            Assert.Equal(HttpStatusCode.NoContent, ended.StatusCode);
        }

        using var stopped = await segment.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal(HttpStatusCode.ServiceUnavailable, stopped.StatusCode);
        Assert.Equal(0, host.Registry.ActiveCount);
    }

    [Fact]
    public async Task AacHls_WhenRecordingCompletes_StopsASegmentTranscodeInFlight()
    {
        await using var host = await AacHost.CreateAsync(this, streamLimit: 1, maxAudioTranscodes: 1);
        host.SetInProgress();
        var token = await host.PlayTokenAsync();
        var transcoding = host.Transcoder.HoldSegments();
        var segment = host.Anon.GetAsync($"/livetv/rec/{token}/aac/seg/seg_00001.ts");
        await transcoding.WaitAsync(TimeSpan.FromSeconds(5));

        host.SetCompleted("MKV");
        host.Backend.RedirectHlsToFile = true;
        using (var completed = await host.Anon.GetAsync($"/livetv/rec/{token}/aac/index.m3u8"))
        {
            await AssertProblemAsync(completed, HttpStatusCode.Conflict, "recording_completed");
        }

        using var stopped = await segment.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal(HttpStatusCode.ServiceUnavailable, stopped.StatusCode);
        Assert.Equal(0, host.Registry.ActiveCount);
        using var fmp4 = await host.Anon.GetAsync($"/livetv/rec/{token}/aac");
        Assert.Equal(HttpStatusCode.OK, fmp4.StatusCode);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task AacHls_BoundsSegmentTranscodesPerSession(bool endedWhileQueued)
    {
        await using var host = await AacHost.CreateAsync(this);
        host.SetInProgress();
        var token = await host.PlayTokenAsync();
        var transcoding = host.Transcoder.HoldSegments();

        var segments = Enumerable.Range(0, 4)
            .Select(_ => host.Anon.GetAsync($"/livetv/rec/{token}/aac/seg/seg_00001.ts"))
            .ToArray();
        await transcoding.WaitAsync(TimeSpan.FromSeconds(5));

        // Gives an unbounded session time to start all four.
        await Task.Delay(300);
        Assert.Equal(RecordingRelay.MaxSegmentTranscodesPerSession, host.Transcoder.SegmentStarts);

        if (endedWhileQueued)
        {
            using var ended = await host.Anon.DeleteAsync($"/livetv/rec/{token}/aac/index.m3u8");
            Assert.Equal(HttpStatusCode.NoContent, ended.StatusCode);
        }
        else
        {
            host.Transcoder.Release();
        }

        foreach (var res in await Task.WhenAll(segments).WaitAsync(TimeSpan.FromSeconds(5)))
        {
            using (res)
            {
                Assert.Equal(endedWhileQueued ? HttpStatusCode.ServiceUnavailable : HttpStatusCode.OK, res.StatusCode);
            }
        }

        Assert.Equal(endedWhileQueued ? 2 : 4, host.Transcoder.SegmentStarts);
        Assert.Equal(endedWhileQueued ? 0 : 1, host.Registry.ActiveCount);
    }

    [Fact]
    public async Task EndedWhileOpening_NeitherTheOpenerNorAQueuedRequestTakesTheSlot()
    {
        await using var host = await AacHost.CreateAsync(this);
        const string rawToken = "raw-ended-while-opening";
        var claims = new RecordingToken("42", "alpha", 1, 0, host.Clock.GetUtcNow().AddMinutes(5).ToUnixTimeSeconds());
        var acquiring = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var acquired = 0;
        async Task<int> OpenAsync()
        {
            var context = new DefaultHttpContext();
            await host.Relay.RelayPlaylistAsync(
                context,
                claims,
                rawToken,
                async _ =>
                {
                    Interlocked.Increment(ref acquired);
                    acquiring.TrySetResult();
                    await release.Task;
                    return (host.Registry.TryRegister("42", userStreamLimit: 2, dispatcharrRecordingId: 1).Registration, null);
                },
                CancellationToken.None,
                transcodeAudio: true);
            return context.Response.StatusCode;
        }

        var opener = OpenAsync();
        await acquiring.Task.WaitAsync(TimeSpan.FromSeconds(5));
        var queued = OpenAsync();
        await host.Relay.EndHlsSessionAsync(rawToken, transcodeAudio: true);
        release.TrySetResult();

        Assert.Equal(StatusCodes.Status404NotFound, await opener.WaitAsync(TimeSpan.FromSeconds(5)));
        Assert.Equal(StatusCodes.Status404NotFound, await queued.WaitAsync(TimeSpan.FromSeconds(5)));
        Assert.Equal(1, acquired);
        Assert.Equal(0, host.Registry.ActiveCount);
        Assert.Equal(0, host.Relay.HlsSessionCount);
    }

    [Fact]
    public async Task AacFile_DeletingRecording_CancelsTheTranscode()
    {
        await using var host = await AacHost.CreateAsync(this);
        host.SetCompleted("MKV");
        var token = await host.PlayTokenAsync();
        host.Transcoder.HoldFiles();
        using var res = await host.Anon.GetAsync($"/livetv/rec/{token}/aac", HttpCompletionOption.ResponseHeadersRead);
        Assert.Equal(HttpStatusCode.OK, res.StatusCode);

        using var deleted = await host.Alice.DeleteAsync($"/livetv/api/v1/recordings/{Uri.EscapeDataString(host.RecordingId)}");

        Assert.Equal(HttpStatusCode.NoContent, deleted.StatusCode);
        await host.Transcoder.Cancelled.WaitAsync(TimeSpan.FromSeconds(5));
    }

    private static void AssertWildcardOrigin(HttpResponseMessage response) =>
        Assert.Equal("*", Assert.Single(response.Headers.GetValues("Access-Control-Allow-Origin")));

    private static async Task AssertProblemAsync(HttpResponseMessage response, HttpStatusCode status, string code)
    {
        Assert.Equal(status, response.StatusCode);
        using var doc = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        Assert.Equal(code, doc.RootElement.GetProperty("code").GetString());
    }

    /// <summary>A gateway with one recording owned by Alice and a fake transcoder.</summary>
    private sealed class AacHost : IAsyncDisposable
    {
        private readonly WebApplicationFactory<Program> _factory;

        private AacHost(
            WebApplicationFactory<Program> factory,
            MutableTimeProvider clock,
            FakeDispatcharrDvrServer backend,
            FakeTranscoder transcoder)
        {
            _factory = factory;
            Clock = clock;
            Backend = backend;
            Transcoder = transcoder;
            Alice = CreateClientForPort(factory, PublicPort, AliceToken);
            Anon = CreateClientForPort(factory, PublicPort, token: null);
        }

        public MutableTimeProvider Clock { get; }
        public FakeDispatcharrDvrServer Backend { get; }
        public FakeTranscoder Transcoder { get; }
        public HttpClient Alice { get; }
        public HttpClient Anon { get; }
        public string RecordingId { get; private set; } = string.Empty;
        public ActiveStreamRegistry Registry => _factory.Services.GetRequiredService<ActiveStreamRegistry>();
        public RecordingRelay Relay => _factory.Services.GetRequiredService<RecordingRelay>();

        public static async Task<AacHost> CreateAsync(
            DvrEndpointTests test,
            int streamLimit = 2,
            int? maxAudioTranscodes = null)
        {
            var clock = new MutableTimeProvider(new DateTimeOffset(2026, 12, 3, 12, 0, 0, TimeSpan.Zero));
            var backend = new FakeDispatcharrDvrServer();
            var transcoder = new FakeTranscoder();
            var factory = test.CreateFactory(
                backend.HandleAsync,
                clock,
                CreateCatalog("alpha", 101),
                transcoder: transcoder,
                maxAudioTranscodes: maxAudioTranscodes);
            await EnableUserAsync(factory, "42", "alice", "alpha", streamLimit);
            var host = new AacHost(factory, clock, backend, transcoder);
            host.RecordingId = await CreateRecordingAsync(
                host.Alice,
                101,
                clock.GetUtcNow().AddHours(1),
                clock.GetUtcNow().AddHours(2));
            return host;
        }

        public void SetCompleted(string bytes) => Backend.SetFileBytes(1, Encoding.ASCII.GetBytes(bytes), "video/x-matroska");

        public void SetInProgress() => Backend.SetInProgressHls(1, TwoSegmentPlaylist, new Dictionary<string, byte[]>
        {
            ["init.mp4"] = "INIT"u8.ToArray(),
            ["seg_00001.ts"] = "TS-1"u8.ToArray(),
            ["seg_00002.ts"] = "TS-2"u8.ToArray(),
        });

        public Task<HttpResponseMessage> PlayAsync(string query) =>
            Alice.PostAsync($"/livetv/api/v1/recordings/{Uri.EscapeDataString(RecordingId)}/play{query}", content: null);

        public async Task<string> PlayTokenAsync()
        {
            using var res = await PlayAsync("?variant=aac");
            Assert.Equal(HttpStatusCode.OK, res.StatusCode);
            return (await res.Content.ReadFromJsonAsync<RecordingPlayResponse>())!.Token;
        }

        public async ValueTask DisposeAsync()
        {
            Transcoder.Release();
            Alice.Dispose();
            Anon.Dispose();
            await _factory.DisposeAsync();
        }
    }

    /// <summary>Prefixes the real source bytes, so a test sees both that it ran and what it was given.</summary>
    private sealed class FakeTranscoder : IRecordingAudioTranscoder
    {
        private readonly TaskCompletionSource _cancelled = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly TaskCompletionSource _segmentStarted = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly TaskCompletionSource _release = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private bool _holdFiles;
        private bool _holdSegments;
        private int _segmentStarts;

        public ConcurrentQueue<double> FileStarts { get; } = new();
        public int SegmentStarts => Volatile.Read(ref _segmentStarts);
        public RecordingTranscodeStatus? FailWith { get; set; }
        public Func<RecordingSourceOpener, Task>? OnFile { get; set; }
        public Task Cancelled => _cancelled.Task;

        /// <summary>Keeps file transcodes running after their first bytes until released.</summary>
        public void HoldFiles() => _holdFiles = true;

        public void Release() => _release.TrySetResult();

        /// <summary>Keeps segment transcodes from producing output; completes when one has started.</summary>
        public Task HoldSegments()
        {
            _holdSegments = true;
            return _segmentStarted.Task;
        }

        public async Task<RecordingTranscodeStatus> TranscodeFileToFmp4Async(
            HttpContext context,
            RecordingSourceOpener openSource,
            double startSeconds,
            CancellationToken cancellationToken)
        {
            FileStarts.Enqueue(startSeconds);
            if (FailWith is { } failure)
            {
                return failure;
            }

            if (OnFile is not null)
            {
                await OnFile(openSource);
            }

            using var source = (await openSource(null, cancellationToken))!;
            context.Response.ContentType = "video/mp4";
            context.Response.Headers.CacheControl = "no-store";
            await context.Response.WriteAsync("FMP4|", cancellationToken);
            await context.Response.Body.FlushAsync(cancellationToken);
            if (_holdFiles && !await WaitAsync(_release.Task, cancellationToken))
            {
                return RecordingTranscodeStatus.Aborted;
            }

            await source.Content.CopyToAsync(context.Response.Body, cancellationToken);
            return RecordingTranscodeStatus.Completed;
        }

        public async Task<RecordingTranscodeStatus> TranscodeSegmentAsync(
            HttpContext context,
            Stream source,
            CancellationToken cancellationToken)
        {
            if (FailWith is { } failure)
            {
                return failure;
            }

            Interlocked.Increment(ref _segmentStarts);
            _segmentStarted.TrySetResult();
            if (_holdSegments && !await WaitAsync(_release.Task, cancellationToken))
            {
                return RecordingTranscodeStatus.Aborted;
            }

            context.Response.ContentType = "video/mp2t";
            context.Response.Headers.CacheControl = "no-store";
            await context.Response.WriteAsync("AAC|", cancellationToken);
            await source.CopyToAsync(context.Response.Body, cancellationToken);
            return RecordingTranscodeStatus.Completed;
        }

        private async Task<bool> WaitAsync(Task task, CancellationToken cancellationToken)
        {
            try
            {
                await task.WaitAsync(cancellationToken);
                return true;
            }
            catch (OperationCanceledException)
            {
                _cancelled.TrySetResult();
                return false;
            }
        }
    }
}
