// SPDX-License-Identifier: AGPL-3.0-or-later
using System.Collections.Concurrent;
using System.Net;
using System.Net.Http.Json;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using Grainwave.LiveGateway.Auth;
using Grainwave.LiveGateway.Backends;
using Grainwave.LiveGateway.Catalog;
using Grainwave.LiveGateway.Configuration;
using Grainwave.LiveGateway.Endpoints;
using Grainwave.LiveGateway.Guide;
using Grainwave.LiveGateway.Hosting;
using Grainwave.LiveGateway.Logging;
using Grainwave.LiveGateway.Provisioning;
using Grainwave.LiveGateway.Storage;
using Grainwave.LiveGateway.Streams;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Grainwave.LiveGateway.Tests;

/// <summary>
/// Task 19 signed stream token issuance and MPEG-TS relay contract:
/// short-lived HMAC tokens, constant-time signature verification, enabled/epoch checks,
/// per-user and global concurrency caps, admin-disable and client-abort cancellation,
/// response-header streaming, non-redirecting upstream relay, log redaction, and real
/// Kestrel loopback verification against a real Kestrel mock upstream.
/// </summary>
public sealed class StreamRelayTests : IDisposable
{
    private const int PublicPort = 18996;
    private const int AdminPort = 18997;

    private const string AdminToken = "synthetic-admin-token";
    private const string AliceToken = "synthetic-alice-token";
    private const string BobToken = "synthetic-bob-token";

    private const string AliceXcPassword = "xc-secret-alice-password-9988";
    private const string BobXcPassword = "xc-secret-bob-password-7766";

    private static readonly SiloAccount AdminAccount = new("7", "root", "admin", null);
    private static readonly SiloAccount AliceAccount = new("42", "alice", "user", null);
    private static readonly SiloAccount BobAccount = new("43", "bob", "user", null);

    private readonly string _tempDir = CreateTempDir();
    private readonly string _alphaKeyFile;
    private readonly string _signingKeyFile;
    private readonly string _backendsFile;

    public StreamRelayTests()
    {
        _alphaKeyFile = Path.Combine(_tempDir, "alpha-admin.key");
        File.WriteAllText(_alphaKeyFile, "synthetic-alpha-admin-key-0001\n");
        _signingKeyFile = Path.Combine(_tempDir, "stream-signing.key");
        _backendsFile = WriteBackendsFile(
            new DispatcharrBackendConfig("alpha", "Alpha", "http://127.0.0.1:19191", _alphaKeyFile, 1));
    }

    [Fact]
    public async Task IssueStream_ValidChannel_ReturnsSignedUrlAndExpiresInFiveMinutes()
    {
        var clock = new MutableTimeProvider(new DateTimeOffset(2026, 12, 3, 12, 0, 0, TimeSpan.Zero));
        var catalog = new FakeChannelCatalog();
        catalog.SetSnapshot(BuildSnapshot("alpha", 101));

        using var factory = CreateFactory(clock: clock, catalog: catalog);
        await EnableUserAsync(factory, "42", "alice", "alpha", streamLimit: 2);
        using var alice = CreateClientForPort(factory, PublicPort, AliceToken);

        // Info advertises streams capability.
        using (var infoRes = await alice.GetAsync("/livetv/api/v1/info"))
        {
            Assert.Equal(HttpStatusCode.OK, infoRes.StatusCode);
            using var infoDoc = JsonDocument.Parse(await infoRes.Content.ReadAsStringAsync());
            var features = infoDoc.RootElement.GetProperty("features").EnumerateArray().Select(e => e.GetString()).ToList();
            Assert.Contains("streams", features);
        }

        // Valid channel returns signed URL and expiresAt = now + 5 min.
        using (var res = await alice.PostAsync("/livetv/api/v1/streams/101", content: null))
        {
            Assert.Equal(HttpStatusCode.OK, res.StatusCode);
            Assert.Equal("no-store", res.Headers.CacheControl?.ToString());

            using var doc = JsonDocument.Parse(await res.Content.ReadAsStringAsync());
            var url = doc.RootElement.GetProperty("url").GetString()!;
            var expiresAt = doc.RootElement.GetProperty("expiresAt").GetDateTimeOffset();

            Assert.StartsWith("http://localhost/livetv/stream/", url, StringComparison.Ordinal);
            Assert.EndsWith(".ts", url, StringComparison.Ordinal);
            Assert.Equal(clock.GetUtcNow().AddSeconds(StreamTokenCodec.LifetimeSeconds), expiresAt);
            Assert.True(File.Exists(_signingKeyFile));
        }

        // Unknown channel -> 404.
        using (var missing = await alice.PostAsync("/livetv/api/v1/streams/999", content: null))
        {
            Assert.Equal(HttpStatusCode.NotFound, missing.StatusCode);
        }

        // Unauthenticated -> 401.
        using var anon = CreateClientForPort(factory, PublicPort, token: null);
        using (var unauth = await anon.PostAsync("/livetv/api/v1/streams/101", content: null))
        {
            Assert.Equal(HttpStatusCode.Unauthorized, unauth.StatusCode);
        }
    }

    [Fact]
    public async Task IssueStream_MappedVariant_IsSignedIntoTheTokenAndRelayedWithItsOutputProfile()
    {
        var backendsFile = WriteBackendsFile(new DispatcharrBackendConfig(
            "alpha", "Alpha", "http://127.0.0.1:19191", _alphaKeyFile, 1,
            new Dictionary<string, int> { [StreamVariants.P720At60] = 3 }));
        var catalog = new FakeChannelCatalog();
        catalog.SetSnapshot(BuildSnapshot("alpha", 101));
        var seen = new ConcurrentQueue<Uri>();
        var upstream = new StubUpstreamHandler((req, _) =>
        {
            seen.Enqueue(req.RequestUri!);
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new ByteArrayContent(new byte[] { 0x47, 0x40, 0x00, 0x10 }),
            });
        });

        using var factory = CreateFactory(catalog: catalog, upstreamHandler: upstream, backendsFile: backendsFile);
        await EnableUserAsync(factory, "42", "alice", "alpha", streamLimit: 2);
        using var alice = CreateClientForPort(factory, PublicPort, AliceToken);

        using var issued = await alice.PostAsync(
            $"/livetv/api/v1/streams/101?variant={StreamVariants.P720At60}", content: null);
        Assert.Equal(HttpStatusCode.OK, issued.StatusCode);
        using var doc = JsonDocument.Parse(await issued.Content.ReadAsStringAsync());
        Assert.Equal(StreamVariants.P720At60, doc.RootElement.GetProperty("variant").GetString());

        var url = doc.RootElement.GetProperty("url").GetString()!;
        var tokenText = Path.GetFileNameWithoutExtension(new Uri(url).AbsolutePath);
        var codec = factory.Services.GetRequiredService<StreamTokenCodec>();
        var validation = codec.Validate(tokenText, DateTimeOffset.UtcNow.ToUnixTimeSeconds());
        Assert.True(validation.IsValid);
        Assert.Equal(StreamVariants.P720At60, validation.Token!.Variant);

        using var anon = CreateClientForPort(factory, PublicPort, token: null);
        using var relayed = await anon.GetAsync(new Uri(url).PathAndQuery);
        Assert.Equal(HttpStatusCode.OK, relayed.StatusCode);
        Assert.Equal("?output_profile=3", Assert.Single(seen).Query);
    }

    [Fact]
    public async Task IssueStream_UnmappedOrUnknownVariant_FallsBackToTheSourceStream()
    {
        var backendsFile = WriteBackendsFile(new DispatcharrBackendConfig(
            "alpha", "Alpha", "http://127.0.0.1:19191", _alphaKeyFile, 1,
            new Dictionary<string, int> { [StreamVariants.P720At60] = 3 }));
        var catalog = new FakeChannelCatalog();
        catalog.SetSnapshot(BuildSnapshot("alpha", 101));
        var seen = new ConcurrentQueue<Uri>();
        var upstream = new StubUpstreamHandler((req, _) =>
        {
            seen.Enqueue(req.RequestUri!);
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new ByteArrayContent(new byte[] { 0x47, 0x40, 0x00, 0x10 }),
            });
        });

        using var factory = CreateFactory(catalog: catalog, upstreamHandler: upstream, backendsFile: backendsFile);
        await EnableUserAsync(factory, "42", "alice", "alpha", streamLimit: 2);
        using var alice = CreateClientForPort(factory, PublicPort, AliceToken);
        using var anon = CreateClientForPort(factory, PublicPort, token: null);

        foreach (var requested in new[] { StreamVariants.P1080At30, "bogus", "source" })
        {
            using var issued = await alice.PostAsync($"/livetv/api/v1/streams/101?variant={requested}", content: null);
            Assert.Equal(HttpStatusCode.OK, issued.StatusCode);
            using var doc = JsonDocument.Parse(await issued.Content.ReadAsStringAsync());
            Assert.Equal(StreamVariants.Source, doc.RootElement.GetProperty("variant").GetString());

            var url = doc.RootElement.GetProperty("url").GetString()!;
            using var relayed = await anon.GetAsync(new Uri(url).PathAndQuery);
            Assert.Equal(HttpStatusCode.OK, relayed.StatusCode);
        }

        Assert.Equal(3, seen.Count);
        Assert.All(seen, uri => Assert.Equal(string.Empty, uri.Query));
    }

    [Fact]
    public async Task RelayStream_VariantBeyondTheTranscodeCap_Returns429WithItsOwnReason()
    {
        var backendsFile = WriteBackendsFile(new DispatcharrBackendConfig(
            "alpha", "Alpha", "http://127.0.0.1:19191", _alphaKeyFile, 1,
            new Dictionary<string, int> { [StreamVariants.P720At60] = 3 }));
        var catalog = new FakeChannelCatalog();
        catalog.SetSnapshot(BuildSnapshot("alpha", 101));
        var firstChunkArrived = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var allowSecondChunk = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var upstream = new StubUpstreamHandler((_, _) => Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new StreamContent(new ChunkedPipeStream(
                new byte[] { 0x47, 0x40, 0x00, 0x10 },
                firstChunkArrived,
                allowSecondChunk,
                new byte[] { 0x47, 0x00, 0x01, 0x11 })),
        }));

        using var factory = CreateFactory(
            catalog: catalog, upstreamHandler: upstream, backendsFile: backendsFile, maxTranscodes: 1);
        await EnableUserAsync(factory, "42", "alice", "alpha", streamLimit: 3);
        using var alice = CreateClientForPort(factory, PublicPort, AliceToken);
        using var anon = CreateClientForPort(factory, PublicPort, token: null);

        async Task<string> IssueVariantUrlAsync()
        {
            using var issued = await alice.PostAsync(
                $"/livetv/api/v1/streams/101?variant={StreamVariants.P720At60}", content: null);
            using var doc = JsonDocument.Parse(await issued.Content.ReadAsStringAsync());
            return doc.RootElement.GetProperty("url").GetString()!;
        }

        using var first = await anon.GetAsync(
            new Uri(await IssueVariantUrlAsync()).PathAndQuery,
            HttpCompletionOption.ResponseHeadersRead);
        Assert.Equal(HttpStatusCode.OK, first.StatusCode);

        using var second = await anon.GetAsync(new Uri(await IssueVariantUrlAsync()).PathAndQuery);
        Assert.Equal(HttpStatusCode.TooManyRequests, second.StatusCode);
        using var body = JsonDocument.Parse(await second.Content.ReadAsStringAsync());
        Assert.Equal(StreamRelayError.TranscodeLimitReached, body.RootElement.GetProperty("reason").GetString());

        allowSecondChunk.TrySetResult();
    }

    [Fact]
    public async Task IssueStream_AacVariant_IsSignedIntoTheTokenAndRelayedWithOutputProfile_ForTsAndHls()
    {
        var backendsFile = WriteBackendsFile(new DispatcharrBackendConfig(
            "alpha", "Alpha", "http://127.0.0.1:19191", _alphaKeyFile, 1,
            new Dictionary<string, int> { [StreamVariants.Aac] = 2 }));
        var catalog = new FakeChannelCatalog();
        catalog.SetSnapshot(BuildSnapshot("alpha", 101));
        var seen = new ConcurrentQueue<Uri>();
        var upstream = new StubUpstreamHandler((req, _) =>
        {
            seen.Enqueue(req.RequestUri!);
            var path = req.RequestUri!.AbsolutePath;
            if (path.EndsWith("/101.m3u8", StringComparison.Ordinal))
            {
                var redirect = new HttpResponseMessage(HttpStatusCode.Found);
                redirect.Headers.Location = new Uri("/proxy/hls/up-aac-1/index.m3u8", UriKind.Relative);
                return Task.FromResult(redirect);
            }

            if (path == "/proxy/hls/up-aac-1/index.m3u8")
            {
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent("#EXTM3U\n#EXT-X-VERSION:3\n#EXTINF:2.0,\n1.ts\n", Encoding.UTF8, "application/vnd.apple.mpegurl"),
                });
            }

            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new ByteArrayContent(new byte[] { 0x47, 0x40, 0x00, 0x10 }),
            });
        });

        using var factory = CreateFactory(
            catalog: catalog, upstreamHandler: upstream, backendsFile: backendsFile);
        await EnableUserAsync(factory, "42", "alice", "alpha", streamLimit: 2);
        using var alice = CreateClientForPort(factory, PublicPort, AliceToken);
        using var anon = CreateClientForPort(factory, PublicPort, token: null);
        var codec = factory.Services.GetRequiredService<StreamTokenCodec>();

        // Progressive MPEG-TS
        using (var issued = await alice.PostAsync(
            $"/livetv/api/v1/streams/101?variant={StreamVariants.Aac}", content: null))
        {
            Assert.Equal(HttpStatusCode.OK, issued.StatusCode);
            using var doc = JsonDocument.Parse(await issued.Content.ReadAsStringAsync());
            Assert.Equal(StreamVariants.Aac, doc.RootElement.GetProperty("variant").GetString());

            var url = doc.RootElement.GetProperty("url").GetString()!;
            var tokenText = Path.GetFileNameWithoutExtension(new Uri(url).AbsolutePath);
            var validation = codec.Validate(tokenText, DateTimeOffset.UtcNow.ToUnixTimeSeconds());
            Assert.True(validation.IsValid);
            Assert.Equal(StreamVariants.Aac, validation.Token!.Variant);
            Assert.False(validation.Token.IsHls);

            using var relayed = await anon.GetAsync(new Uri(url).PathAndQuery);
            Assert.Equal(HttpStatusCode.OK, relayed.StatusCode);
        }

        // HLS
        using (var hlsIssued = await alice.PostAsync(
            $"/livetv/api/v1/streams/101?format=hls&variant={StreamVariants.Aac}", content: null))
        {
            Assert.Equal(HttpStatusCode.OK, hlsIssued.StatusCode);
            using var doc = JsonDocument.Parse(await hlsIssued.Content.ReadAsStringAsync());
            Assert.Equal(StreamVariants.Aac, doc.RootElement.GetProperty("variant").GetString());

            var url = doc.RootElement.GetProperty("url").GetString()!;
            var sessionPath = new Uri(url).AbsolutePath;
            var tokenText = sessionPath.Split('/')[^2];
            var validation = codec.Validate(tokenText, DateTimeOffset.UtcNow.ToUnixTimeSeconds());
            Assert.True(validation.IsValid);
            Assert.Equal(StreamVariants.Aac, validation.Token!.Variant);
            Assert.True(validation.Token.IsHls);

            using var playlist = await anon.GetAsync(sessionPath);
            Assert.Equal(HttpStatusCode.OK, playlist.StatusCode);
            using var ended = await anon.DeleteAsync(sessionPath);
            Assert.Equal(HttpStatusCode.NoContent, ended.StatusCode);
        }

        var uris = seen.ToArray();
        Assert.Contains(uris, u => u.AbsolutePath.EndsWith("/101.ts", StringComparison.Ordinal) && u.Query == "?output_profile=2");
        Assert.Contains(uris, u => u.AbsolutePath.EndsWith("/101.m3u8", StringComparison.Ordinal) && u.Query == "?output_profile=2");
    }

    [Fact]
    public async Task IssueStream_AacVariant_FallsBackToSource_WhenUnmappedOrCapIsZero()
    {
        var catalog = new FakeChannelCatalog();
        catalog.SetSnapshot(BuildSnapshot("alpha", 101));
        var seen = new ConcurrentQueue<Uri>();
        var upstream = new StubUpstreamHandler((req, _) =>
        {
            seen.Enqueue(req.RequestUri!);
            var path = req.RequestUri!.AbsolutePath;
            if (path.EndsWith("/101.m3u8", StringComparison.Ordinal))
            {
                var redirect = new HttpResponseMessage(HttpStatusCode.Found);
                redirect.Headers.Location = new Uri("/proxy/hls/up-fallback/index.m3u8", UriKind.Relative);
                return Task.FromResult(redirect);
            }

            if (path == "/proxy/hls/up-fallback/index.m3u8")
            {
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent(
                        "#EXTM3U\n#EXT-X-VERSION:3\n#EXTINF:2.0,\n1.ts\n",
                        Encoding.UTF8,
                        "application/vnd.apple.mpegurl"),
                });
            }

            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new ByteArrayContent(new byte[] { 0x47, 0x40, 0x00, 0x10 }),
            });
        });

        // 1) Unmapped in backends.json (only video variant mapped).
        var unmappedBackends = WriteBackendsFile(new DispatcharrBackendConfig(
            "alpha", "Alpha", "http://127.0.0.1:19191", _alphaKeyFile, 1,
            new Dictionary<string, int> { [StreamVariants.P720At60] = 3 }));
        using (var factory = CreateFactory(
            catalog: catalog, upstreamHandler: upstream, backendsFile: unmappedBackends))
        {
            await EnableUserAsync(factory, "42", "alice", "alpha", streamLimit: 2);
            using var alice = CreateClientForPort(factory, PublicPort, AliceToken);
            using var anon = CreateClientForPort(factory, PublicPort, token: null);
            var codec = factory.Services.GetRequiredService<StreamTokenCodec>();

            using var issued = await alice.PostAsync(
                $"/livetv/api/v1/streams/101?variant={StreamVariants.Aac}", content: null);
            Assert.Equal(HttpStatusCode.OK, issued.StatusCode);
            using var doc = JsonDocument.Parse(await issued.Content.ReadAsStringAsync());
            Assert.Equal(StreamVariants.Source, doc.RootElement.GetProperty("variant").GetString());

            using var relayed = await anon.GetAsync(new Uri(doc.RootElement.GetProperty("url").GetString()!).PathAndQuery);
            Assert.Equal(HttpStatusCode.OK, relayed.StatusCode);

            await AssertHlsFallbackAsync(alice, anon, codec);
        }

        // 2) Mapped in backends.json, but GRAINWAVE_MAX_AUDIO_TRANSCODES=0.
        var mappedBackends = WriteBackendsFile(new DispatcharrBackendConfig(
            "alpha", "Alpha", "http://127.0.0.1:19191", _alphaKeyFile, 1,
            new Dictionary<string, int> { [StreamVariants.Aac] = 2 }));
        using (var factory = CreateFactory(
            catalog: catalog, upstreamHandler: upstream, backendsFile: mappedBackends, maxAudioTranscodes: 0))
        {
            await EnableUserAsync(factory, "42", "alice", "alpha", streamLimit: 2);
            using var alice = CreateClientForPort(factory, PublicPort, AliceToken);
            using var anon = CreateClientForPort(factory, PublicPort, token: null);
            var codec = factory.Services.GetRequiredService<StreamTokenCodec>();

            using var issued = await alice.PostAsync(
                $"/livetv/api/v1/streams/101?variant={StreamVariants.Aac}", content: null);
            Assert.Equal(HttpStatusCode.OK, issued.StatusCode);
            using var doc = JsonDocument.Parse(await issued.Content.ReadAsStringAsync());
            Assert.Equal(StreamVariants.Source, doc.RootElement.GetProperty("variant").GetString());

            using var relayed = await anon.GetAsync(new Uri(doc.RootElement.GetProperty("url").GetString()!).PathAndQuery);
            Assert.Equal(HttpStatusCode.OK, relayed.StatusCode);

            await AssertHlsFallbackAsync(alice, anon, codec);
        }

        Assert.Equal(6, seen.Count);
        Assert.All(seen, uri => Assert.Equal(string.Empty, uri.Query));

        async Task AssertHlsFallbackAsync(HttpClient alice, HttpClient anon, StreamTokenCodec codec)
        {
            using var hlsIssued = await alice.PostAsync(
                $"/livetv/api/v1/streams/101?format=hls&variant={StreamVariants.Aac}", content: null);
            Assert.Equal(HttpStatusCode.OK, hlsIssued.StatusCode);
            using var hlsDoc = JsonDocument.Parse(await hlsIssued.Content.ReadAsStringAsync());
            Assert.Equal(StreamVariants.Source, hlsDoc.RootElement.GetProperty("variant").GetString());

            var sessionPath = new Uri(hlsDoc.RootElement.GetProperty("url").GetString()!).AbsolutePath;
            var tokenText = sessionPath.Split('/')[^2];
            var validation = codec.Validate(tokenText, DateTimeOffset.UtcNow.ToUnixTimeSeconds());
            Assert.True(validation.IsValid);
            Assert.True(validation.Token!.IsHls);
            Assert.Equal(StreamVariants.Source, validation.Token.Variant);

            using var playlist = await anon.GetAsync(sessionPath);
            Assert.Equal(HttpStatusCode.OK, playlist.StatusCode);
            using var ended = await anon.DeleteAsync(sessionPath);
            Assert.Equal(HttpStatusCode.NoContent, ended.StatusCode);
        }
    }

    [Fact]
    public async Task HlsRelay_AacVariantBeyondAudioTranscodeCap_Returns429AndReleasesSlotOnDelete()
    {
        var backendsFile = WriteBackendsFile(new DispatcharrBackendConfig(
            "alpha", "Alpha", "http://127.0.0.1:19191", _alphaKeyFile, 1,
            new Dictionary<string, int> { [StreamVariants.Aac] = 2 }));
        var catalog = new FakeChannelCatalog();
        catalog.SetSnapshot(BuildSnapshot("alpha", 101));
        var clock = new MutableTimeProvider(new DateTimeOffset(2026, 12, 3, 12, 0, 0, TimeSpan.Zero));
        var seen = new ConcurrentQueue<Uri>();
        var upstream = new StubUpstreamHandler((req, _) =>
        {
            seen.Enqueue(req.RequestUri!);
            var path = req.RequestUri!.AbsolutePath;
            if (path.EndsWith("/101.m3u8", StringComparison.Ordinal))
            {
                var redirect = new HttpResponseMessage(HttpStatusCode.Found);
                redirect.Headers.Location = new Uri("/proxy/hls/up-aac-1/index.m3u8", UriKind.Relative);
                return Task.FromResult(redirect);
            }

            if (path == "/proxy/hls/up-aac-1/index.m3u8")
            {
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent(
                        "#EXTM3U\n#EXT-X-VERSION:3\n#EXTINF:2.0,\n1.ts\n",
                        Encoding.UTF8,
                        "application/vnd.apple.mpegurl"),
                });
            }

            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.NotFound));
        });

        using var factory = CreateFactory(
            clock: clock,
            catalog: catalog,
            upstreamHandler: upstream,
            backendsFile: backendsFile,
            maxAudioTranscodes: 1);
        await EnableUserAsync(factory, "42", "alice", "alpha", streamLimit: 3);
        using var alice = CreateClientForPort(factory, PublicPort, AliceToken);
        using var anon = CreateClientForPort(factory, PublicPort, token: null);

        async Task<string> IssueAacHlsSessionPathAsync()
        {
            using var issued = await alice.PostAsync(
                $"/livetv/api/v1/streams/101?format=hls&variant={StreamVariants.Aac}", content: null);
            Assert.Equal(HttpStatusCode.OK, issued.StatusCode);
            using var doc = JsonDocument.Parse(await issued.Content.ReadAsStringAsync());
            Assert.Equal(StreamVariants.Aac, doc.RootElement.GetProperty("variant").GetString());
            return new Uri(doc.RootElement.GetProperty("url").GetString()!).AbsolutePath;
        }

        var firstSessionPath = await IssueAacHlsSessionPathAsync();
        using (var first = await anon.GetAsync(firstSessionPath))
        {
            Assert.Equal(HttpStatusCode.OK, first.StatusCode);
        }

        Assert.Contains(seen, u => u.AbsolutePath.EndsWith("/101.m3u8", StringComparison.Ordinal)
            && u.Query == "?output_profile=2");

        // A distinct issuance needs a distinct token; HLS sessions are keyed by token.
        clock.Advance(TimeSpan.FromSeconds(1));
        var secondSessionPath = await IssueAacHlsSessionPathAsync();
        Assert.NotEqual(firstSessionPath, secondSessionPath);
        using (var second = await anon.GetAsync(secondSessionPath))
        {
            Assert.Equal(HttpStatusCode.TooManyRequests, second.StatusCode);
            using var body = JsonDocument.Parse(await second.Content.ReadAsStringAsync());
            Assert.Equal(StreamRelayError.AudioTranscodeLimitReached, body.RootElement.GetProperty("reason").GetString());
        }

        using (var ended = await anon.DeleteAsync(firstSessionPath))
        {
            Assert.Equal(HttpStatusCode.NoContent, ended.StatusCode);
        }

        clock.Advance(TimeSpan.FromSeconds(1));
        var thirdSessionPath = await IssueAacHlsSessionPathAsync();
        using (var third = await anon.GetAsync(thirdSessionPath))
        {
            Assert.Equal(HttpStatusCode.OK, third.StatusCode);
        }
    }

    [Fact]
    public async Task RelayStream_PreMintedAacTokensWhenAudioCapIsZero_Return429WithZeroUpstreamRequests()
    {
        var backendsFile = WriteBackendsFile(new DispatcharrBackendConfig(
            "alpha", "Alpha", "http://127.0.0.1:19191", _alphaKeyFile, 1,
            new Dictionary<string, int> { [StreamVariants.Aac] = 2 }));
        var catalog = new FakeChannelCatalog();
        catalog.SetSnapshot(BuildSnapshot("alpha", 101));
        var upstreamCalls = 0;
        var upstream = new StubUpstreamHandler((_, _) =>
        {
            Interlocked.Increment(ref upstreamCalls);
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new ByteArrayContent(new byte[] { 0x47, 0x40, 0x00, 0x10 }),
            });
        });

        using var factory = CreateFactory(
            catalog: catalog,
            upstreamHandler: upstream,
            backendsFile: backendsFile,
            maxAudioTranscodes: 0);
        await EnableUserAsync(factory, "42", "alice", "alpha", streamLimit: 2);
        using var anon = CreateClientForPort(factory, PublicPort, token: null);

        var codec = factory.Services.GetRequiredService<StreamTokenCodec>();
        var expiresAt = DateTimeOffset.UtcNow.AddSeconds(StreamTokenCodec.HlsLifetimeSeconds).ToUnixTimeSeconds();
        var tsToken = codec.Issue(new StreamToken(
            "42", "alpha", 101, 0, expiresAt, StreamVariants.Aac, IsHls: false));
        var hlsToken = codec.Issue(new StreamToken(
            "42", "alpha", 101, 0, expiresAt, StreamVariants.Aac, IsHls: true));

        using (var tsResponse = await anon.GetAsync($"/livetv/stream/{tsToken}.ts"))
        {
            Assert.Equal(HttpStatusCode.TooManyRequests, tsResponse.StatusCode);
            using var body = JsonDocument.Parse(await tsResponse.Content.ReadAsStringAsync());
            Assert.Equal(StreamRelayError.AudioTranscodeLimitReached, body.RootElement.GetProperty("reason").GetString());
        }

        using (var hlsResponse = await anon.GetAsync($"/livetv/hls/{hlsToken}/index.m3u8"))
        {
            Assert.Equal(HttpStatusCode.TooManyRequests, hlsResponse.StatusCode);
            using var body = JsonDocument.Parse(await hlsResponse.Content.ReadAsStringAsync());
            Assert.Equal(StreamRelayError.AudioTranscodeLimitReached, body.RootElement.GetProperty("reason").GetString());
        }

        Assert.Equal(0, upstreamCalls);
    }

    [Fact]
    public async Task RelayStream_AacVariantBeyondAudioTranscodeCap_Returns429WithItsOwnReason()
    {
        var backendsFile = WriteBackendsFile(new DispatcharrBackendConfig(
            "alpha", "Alpha", "http://127.0.0.1:19191", _alphaKeyFile, 1,
            new Dictionary<string, int> { [StreamVariants.Aac] = 2 }));
        var catalog = new FakeChannelCatalog();
        catalog.SetSnapshot(BuildSnapshot("alpha", 101));
        var firstChunkArrived = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var allowSecondChunk = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var upstream = new StubUpstreamHandler((_, _) => Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new StreamContent(new ChunkedPipeStream(
                new byte[] { 0x47, 0x40, 0x00, 0x10 },
                firstChunkArrived,
                allowSecondChunk,
                new byte[] { 0x47, 0x00, 0x01, 0x11 })),
        }));

        using var factory = CreateFactory(
            catalog: catalog, upstreamHandler: upstream, backendsFile: backendsFile, maxAudioTranscodes: 1);
        await EnableUserAsync(factory, "42", "alice", "alpha", streamLimit: 3);
        using var alice = CreateClientForPort(factory, PublicPort, AliceToken);
        using var anon = CreateClientForPort(factory, PublicPort, token: null);

        async Task<string> IssueAacUrlAsync()
        {
            using var issued = await alice.PostAsync(
                $"/livetv/api/v1/streams/101?variant={StreamVariants.Aac}", content: null);
            using var doc = JsonDocument.Parse(await issued.Content.ReadAsStringAsync());
            return doc.RootElement.GetProperty("url").GetString()!;
        }

        using var first = await anon.GetAsync(
            new Uri(await IssueAacUrlAsync()).PathAndQuery,
            HttpCompletionOption.ResponseHeadersRead);
        Assert.Equal(HttpStatusCode.OK, first.StatusCode);

        using var second = await anon.GetAsync(new Uri(await IssueAacUrlAsync()).PathAndQuery);
        Assert.Equal(HttpStatusCode.TooManyRequests, second.StatusCode);
        using var body = JsonDocument.Parse(await second.Content.ReadAsStringAsync());
        Assert.Equal(StreamRelayError.AudioTranscodeLimitReached, body.RootElement.GetProperty("reason").GetString());

        allowSecondChunk.TrySetResult();
        await DrainToEndAsync(await first.Content.ReadAsStreamAsync()).WaitAsync(TimeSpan.FromSeconds(5));

        using var followUp = await anon.GetAsync(new Uri(await IssueAacUrlAsync()).PathAndQuery);
        Assert.Equal(HttpStatusCode.OK, followUp.StatusCode);

        var registry = factory.Services.GetRequiredService<ActiveStreamRegistry>();
        Assert.Equal(0, registry.ActiveCount);
    }

    [Fact]
    public async Task RelayStream_VideoAndAudioTranscodeCaps_AreIndependent()
    {
        var backendsFile = WriteBackendsFile(new DispatcharrBackendConfig(
            "alpha", "Alpha", "http://127.0.0.1:19191", _alphaKeyFile, 1,
            new Dictionary<string, int>
            {
                [StreamVariants.P720At60] = 3,
                [StreamVariants.Aac] = 2,
            }));
        var catalog = new FakeChannelCatalog();
        catalog.SetSnapshot(BuildSnapshot("alpha", 101));
        var releaseAll = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var upstream = new StubUpstreamHandler((_, ct) => Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new StreamContent(new WaitThenEndStream(releaseAll.Task, ct)),
        }));

        using var factory = CreateFactory(
            catalog: catalog,
            upstreamHandler: upstream,
            backendsFile: backendsFile,
            maxStreams: 6,
            maxTranscodes: 1,
            maxAudioTranscodes: 1);
        await EnableUserAsync(factory, "42", "alice", "alpha", streamLimit: 4);
        using var alice = CreateClientForPort(factory, PublicPort, AliceToken);
        using var anon = CreateClientForPort(factory, PublicPort, token: null);

        async Task<string> IssueVariantUrlAsync(string variant)
        {
            using var issued = await alice.PostAsync(
                $"/livetv/api/v1/streams/101?variant={variant}", content: null);
            using var doc = JsonDocument.Parse(await issued.Content.ReadAsStringAsync());
            return doc.RootElement.GetProperty("url").GetString()!;
        }

        // Fill video cap (1/1); a second video request fails, while AAC still succeeds.
        using var video1 = await anon.GetAsync(
            new Uri(await IssueVariantUrlAsync(StreamVariants.P720At60)).PathAndQuery,
            HttpCompletionOption.ResponseHeadersRead);
        Assert.Equal(HttpStatusCode.OK, video1.StatusCode);

        using var video2 = await anon.GetAsync(new Uri(await IssueVariantUrlAsync(StreamVariants.P720At60)).PathAndQuery);
        Assert.Equal(HttpStatusCode.TooManyRequests, video2.StatusCode);
        using (var body = JsonDocument.Parse(await video2.Content.ReadAsStringAsync()))
        {
            Assert.Equal(StreamRelayError.TranscodeLimitReached, body.RootElement.GetProperty("reason").GetString());
        }

        using var audio1 = await anon.GetAsync(
            new Uri(await IssueVariantUrlAsync(StreamVariants.Aac)).PathAndQuery,
            HttpCompletionOption.ResponseHeadersRead);
        Assert.Equal(HttpStatusCode.OK, audio1.StatusCode);

        // Now audio cap is also full (1/1); a second AAC request fails with its own reason.
        using var audio2 = await anon.GetAsync(new Uri(await IssueVariantUrlAsync(StreamVariants.Aac)).PathAndQuery);
        Assert.Equal(HttpStatusCode.TooManyRequests, audio2.StatusCode);
        using (var body = JsonDocument.Parse(await audio2.Content.ReadAsStringAsync()))
        {
            Assert.Equal(StreamRelayError.AudioTranscodeLimitReached, body.RootElement.GetProperty("reason").GetString());
        }

        releaseAll.TrySetResult();

        // Confirm the reverse order too: fill audio cap first, verify video still succeeds.
        var releaseReverse = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var audioOnlyFactory = CreateFactory(
            catalog: catalog,
            upstreamHandler: new StubUpstreamHandler((_, ct) => Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StreamContent(new WaitThenEndStream(releaseReverse.Task, ct)),
            })),
            backendsFile: backendsFile,
            maxStreams: 6,
            maxTranscodes: 1,
            maxAudioTranscodes: 1);
        await EnableUserAsync(audioOnlyFactory, "42", "alice", "alpha", streamLimit: 4);
        using var alice2 = CreateClientForPort(audioOnlyFactory, PublicPort, AliceToken);
        using var anon2 = CreateClientForPort(audioOnlyFactory, PublicPort, token: null);

        async Task<string> IssueVariantUrl2Async(string variant)
        {
            using var issued = await alice2.PostAsync(
                $"/livetv/api/v1/streams/101?variant={variant}", content: null);
            using var doc = JsonDocument.Parse(await issued.Content.ReadAsStringAsync());
            return doc.RootElement.GetProperty("url").GetString()!;
        }

        using var aFirst = await anon2.GetAsync(
            new Uri(await IssueVariantUrl2Async(StreamVariants.Aac)).PathAndQuery,
            HttpCompletionOption.ResponseHeadersRead);
        Assert.Equal(HttpStatusCode.OK, aFirst.StatusCode);

        using var aSecond = await anon2.GetAsync(new Uri(await IssueVariantUrl2Async(StreamVariants.Aac)).PathAndQuery);
        Assert.Equal(HttpStatusCode.TooManyRequests, aSecond.StatusCode);
        using (var body = JsonDocument.Parse(await aSecond.Content.ReadAsStringAsync()))
        {
            Assert.Equal(StreamRelayError.AudioTranscodeLimitReached, body.RootElement.GetProperty("reason").GetString());
        }

        using var vAfterA = await anon2.GetAsync(
            new Uri(await IssueVariantUrl2Async(StreamVariants.P720At60)).PathAndQuery,
            HttpCompletionOption.ResponseHeadersRead);
        Assert.Equal(HttpStatusCode.OK, vAfterA.StatusCode);

        releaseReverse.TrySetResult();
    }

    [Theory]
    [InlineData("-1")]
    [InlineData("65")]
    [InlineData("abc")]
    public void GatewayOptionsValidator_RejectsInvalidMaxAudioTranscodes(string rawValue)
    {
        var config = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["GRAINWAVE_SILO_BASE_URL"] = "http://127.0.0.1:8095",
                ["GRAINWAVE_PUBLIC_URLS"] = $"http://127.0.0.1:{PublicPort}",
                ["GRAINWAVE_ADMIN_URLS"] = $"http://127.0.0.1:{AdminPort}",
                ["GRAINWAVE_MAX_AUDIO_TRANSCODES"] = rawValue,
            })
            .Build();

        var options = GatewayOptions.FromConfiguration(config);
        var result = new GatewayOptionsValidator().Validate(name: null, options);

        Assert.True(result.Failed);
        Assert.Contains(result.Failures!, f => f.Contains("GRAINWAVE_MAX_AUDIO_TRANSCODES", StringComparison.Ordinal));
    }

    [Fact]
    public void GatewayOptionsValidator_AcceptsDefaultAndBoundaryMaxAudioTranscodes()
    {
        var baseSettings = new Dictionary<string, string?>
        {
            ["GRAINWAVE_SILO_BASE_URL"] = "http://127.0.0.1:8095",
            ["GRAINWAVE_PUBLIC_URLS"] = $"http://127.0.0.1:{PublicPort}",
            ["GRAINWAVE_ADMIN_URLS"] = $"http://127.0.0.1:{AdminPort}",
        };

        var defaultConfig = new ConfigurationBuilder()
            .AddInMemoryCollection(baseSettings)
            .Build();
        var defaultOptions = GatewayOptions.FromConfiguration(defaultConfig);
        Assert.Equal(6, GatewayOptions.DefaultMaxAudioTranscodes);
        Assert.Equal(GatewayOptions.DefaultMaxAudioTranscodes, defaultOptions.MaxAudioTranscodes);
        var defaultResult = new GatewayOptionsValidator().Validate(name: null, defaultOptions);
        Assert.True(defaultResult.Succeeded);

        foreach (var rawValue in new[] { "0", "64" })
        {
            var settings = new Dictionary<string, string?>(baseSettings)
            {
                ["GRAINWAVE_MAX_AUDIO_TRANSCODES"] = rawValue,
            };
            var config = new ConfigurationBuilder()
                .AddInMemoryCollection(settings)
                .Build();
            var options = GatewayOptions.FromConfiguration(config);
            var result = new GatewayOptionsValidator().Validate(name: null, options);
            Assert.True(result.Succeeded, $"GRAINWAVE_MAX_AUDIO_TRANSCODES={rawValue} failed validation.");
        }
    }

    [Fact]
    public void FileBackendRegistry_AcceptsAacOutputProfileAndRejectsUnknownVariant()
    {
        var validFile = WriteBackendsFile(new DispatcharrBackendConfig(
            "alpha", "Alpha", "http://127.0.0.1:19191", _alphaKeyFile, 1,
            new Dictionary<string, int> { [StreamVariants.Aac] = 2 }));
        var validRegistry = new FileBackendRegistry(Options.Create(new GatewayOptions { BackendsFile = validFile }));
        Assert.Equal(2, validRegistry.Find("alpha")!.OutputProfiles![StreamVariants.Aac]);

        var invalidFile = WriteBackendsFile(new DispatcharrBackendConfig(
            "alpha", "Alpha", "http://127.0.0.1:19191", _alphaKeyFile, 1,
            new Dictionary<string, int> { ["opus_bad"] = 4 }));
        var ex = Assert.Throws<InvalidOperationException>(() =>
            new FileBackendRegistry(Options.Create(new GatewayOptions { BackendsFile = invalidFile })));
        Assert.Contains("opus_bad", ex.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void FileBackendRegistry_ValidatesProvidersConfiguration()
    {
        var omittedPath = Path.Combine(_tempDir, "backends-omitted-providers.json");
        File.WriteAllText(
            omittedPath,
            $$"""
            [
              {
                "id": "alpha",
                "name": "Alpha",
                "baseUrl": "http://127.0.0.1:19191",
                "adminApiKeyFile": {{JsonSerializer.Serialize(_alphaKeyFile)}},
                "channelProfileId": 1
              },
              {
                "id": "beta",
                "name": "Beta",
                "baseUrl": "http://127.0.0.1:19192",
                "adminApiKeyFile": {{JsonSerializer.Serialize(_alphaKeyFile)}},
                "channelProfileId": 1,
                "providers": []
              }
            ]
            """);

        var omittedRegistry = new FileBackendRegistry(Options.Create(new GatewayOptions { BackendsFile = omittedPath }));
        Assert.Null(omittedRegistry.Find("alpha")!.Providers);
        Assert.Null(omittedRegistry.Find("beta")!.Providers);

        var validPath = Path.Combine(_tempDir, "backends-valid-providers.json");
        File.WriteAllText(
            validPath,
            $$"""
            [
              {
                "id": "alpha",
                "name": "Alpha",
                "baseUrl": "http://127.0.0.1:19191",
                "adminApiKeyFile": {{JsonSerializer.Serialize(_alphaKeyFile)}},
                "channelProfileId": 1,
                "providers": [
                  { "id": " xtream ", "name": " Xtream Live ", "m3uAccountIds": [2, 3] },
                  { "id": "Xtream", "name": "BlueFire", "m3uAccountIds": [4] }
                ]
              }
            ]
            """);

        var validRegistry = new FileBackendRegistry(Options.Create(new GatewayOptions { BackendsFile = validPath }));
        var providers = validRegistry.Find("alpha")!.Providers;
        Assert.NotNull(providers);
        Assert.Equal(2, providers.Count);
        Assert.Equal("xtream", providers[0].Id);
        Assert.Equal("Xtream Live", providers[0].Name);
        Assert.Equal([2, 3], providers[0].M3uAccountIds);
        Assert.Equal("Xtream", providers[1].Id);
        Assert.Equal([4], providers[1].M3uAccountIds);

        var invalidCases = new[]
        {
            """[{ "id": "  ", "name": "Xtream", "m3uAccountIds": [2] }]""",
            """[{ "id": "xtream", "name": "A", "m3uAccountIds": [2] }, { "id": "xtream", "name": "B", "m3uAccountIds": [3] }]""",
            """[{ "id": "xtream", "name": "  ", "m3uAccountIds": [2] }]""",
            """[{ "id": "xtream", "name": "Xtream", "m3uAccountIds": [] }]""",
            """[{ "id": "xtream", "name": "Xtream" }]""",
            """[{ "id": "xtream", "name": "Xtream", "m3uAccountIds": [0] }]""",
            """[{ "id": "xtream", "name": "Xtream", "m3uAccountIds": [-1] }]""",
            """[{ "id": "xtream", "name": "A", "m3uAccountIds": [2] }, { "id": "bluefire", "name": "B", "m3uAccountIds": [2] }]""",
            """[{ "id": "xtream", "name": "A", "m3uAccountIds": [2, 2] }]""",
            """[null]""",
        };

        for (var i = 0; i < invalidCases.Length; i++)
        {
            var invalidPath = Path.Combine(_tempDir, $"backends-invalid-providers-{i}.json");
            File.WriteAllText(
                invalidPath,
                $$"""
                [
                  {
                    "id": "alpha",
                    "name": "Alpha",
                    "baseUrl": "http://127.0.0.1:19191",
                    "adminApiKeyFile": {{JsonSerializer.Serialize(_alphaKeyFile)}},
                    "channelProfileId": 1,
                    "providers": {{invalidCases[i]}}
                  }
                ]
                """);

            Assert.Throws<InvalidOperationException>(() =>
                new FileBackendRegistry(Options.Create(new GatewayOptions { BackendsFile = invalidPath })));
        }
    }

    [Fact]
    public async Task Hls_PlaylistAndSegments_AreRelayedUnderTheGatewaySessionTokenAndTheTsRelayRefusesIt()
    {
        var catalog = new FakeChannelCatalog();
        catalog.SetSnapshot(BuildSnapshot("alpha", 101));
        var seen = new ConcurrentQueue<string>();
        var upstream = new StubUpstreamHandler((req, _) =>
        {
            var path = req.RequestUri!.AbsolutePath;
            seen.Enqueue(path);
            if (path.StartsWith("/live/", StringComparison.Ordinal) && path.EndsWith("/101.m3u8", StringComparison.Ordinal))
            {
                var redirect = new HttpResponseMessage(HttpStatusCode.Found);
                redirect.Headers.Location = new Uri("/proxy/hls/up-token_1/index.m3u8", UriKind.Relative);
                return Task.FromResult(redirect);
            }

            if (path == "/proxy/hls/up-token_1/index.m3u8")
            {
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent("#EXTM3U\n#EXT-X-VERSION:3\n#EXTINF:2.0,\n7.ts\n", Encoding.UTF8, "application/vnd.apple.mpegurl"),
                });
            }

            if (path == "/proxy/hls/up-token_1/7.ts")
            {
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new ByteArrayContent(new byte[] { 0x47, 0x40, 0x00, 0x10 }),
                });
            }

            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.NotFound));
        });

        using var factory = CreateFactory(catalog: catalog, upstreamHandler: upstream);
        await EnableUserAsync(factory, "42", "alice", "alpha", streamLimit: 2);
        using var alice = CreateClientForPort(factory, PublicPort, AliceToken);
        using var anon = CreateClientForPort(factory, PublicPort, token: null);

        using var issued = await alice.PostAsync("/livetv/api/v1/streams/101?format=hls", content: null);
        Assert.Equal(HttpStatusCode.OK, issued.StatusCode);
        using var doc = JsonDocument.Parse(await issued.Content.ReadAsStringAsync());
        var url = doc.RootElement.GetProperty("url").GetString()!;
        Assert.EndsWith("/index.m3u8", url, StringComparison.Ordinal);
        Assert.Contains("/livetv/hls/", url, StringComparison.Ordinal);
        var sessionPath = new Uri(url).AbsolutePath;
        var segmentPath = sessionPath[..^"index.m3u8".Length] + "7.ts";

        // A segment asked for before any playlist has no session behind it.
        using (var early = await anon.GetAsync(segmentPath))
        {
            Assert.Equal(HttpStatusCode.NotFound, early.StatusCode);
        }

        using (var playlist = await anon.GetAsync(sessionPath))
        {
            Assert.Equal(HttpStatusCode.OK, playlist.StatusCode);
            Assert.Equal("application/vnd.apple.mpegurl", playlist.Content.Headers.ContentType?.MediaType);
            Assert.True(playlist.Headers.TryGetValues("Access-Control-Allow-Origin", out var origin));
            Assert.Equal("*", Assert.Single(origin));
            Assert.Contains("7.ts", await playlist.Content.ReadAsStringAsync(), StringComparison.Ordinal);
        }

        using (var segment = await anon.GetAsync(segmentPath))
        {
            Assert.Equal(HttpStatusCode.OK, segment.StatusCode);
            Assert.Equal(new byte[] { 0x47, 0x40, 0x00, 0x10 }, await segment.Content.ReadAsByteArrayAsync());
        }

        var tokenText = sessionPath.Split('/')[^2];
        using (var asTs = await anon.GetAsync($"/livetv/stream/{tokenText}.ts"))
        {
            Assert.Equal(HttpStatusCode.Unauthorized, asTs.StatusCode);
        }

        var paths = seen.ToArray();
        Assert.Equal(3, paths.Length);

        // Ending the session frees its slot, and a receiver that keeps polling cannot reopen it.
        using (var ended = await anon.DeleteAsync(sessionPath))
        {
            Assert.Equal(HttpStatusCode.NoContent, ended.StatusCode);
        }

        using (var again = await anon.GetAsync(sessionPath))
        {
            Assert.Equal(HttpStatusCode.NotFound, again.StatusCode);
        }

        using (var forged = await anon.DeleteAsync(sessionPath.Replace(tokenText, tokenText + "x", StringComparison.Ordinal)))
        {
            Assert.Equal(HttpStatusCode.Unauthorized, forged.StatusCode);
        }

        Assert.Contains(paths, p => p.EndsWith("/101.m3u8", StringComparison.Ordinal));
        Assert.Contains("/proxy/hls/up-token_1/index.m3u8", paths);
        Assert.Contains("/proxy/hls/up-token_1/7.ts", paths);
    }

    [Fact]
    public async Task IssueStream_AdvertisesTheStreamVariantsFeature()
    {
        using var factory = CreateFactory();
        await EnableUserAsync(factory, "42", "alice", "alpha", streamLimit: 1);
        using var alice = CreateClientForPort(factory, PublicPort, AliceToken);
        using var info = await alice.GetAsync("/livetv/api/v1/info");
        using var doc = JsonDocument.Parse(await info.Content.ReadAsStringAsync());
        Assert.Contains(
            "stream_variants",
            doc.RootElement.GetProperty("features").EnumerateArray().Select(e => e.GetString()));
    }

    [Fact]
    public async Task IssueStream_ForwardedProtoFromATrustedProxy_ReturnsAnHttpsUrl()
    {
        var catalog = new FakeChannelCatalog();
        catalog.SetSnapshot(BuildSnapshot("alpha", 101));

        using var factory = CreateFactory(catalog: catalog);
        await EnableUserAsync(factory, "42", "alice", "alpha", streamLimit: 2);
        using var alice = CreateClientForPort(factory, PublicPort, AliceToken);
        alice.DefaultRequestHeaders.Add("X-Test-Remote-Ip", "172.17.0.2");
        alice.DefaultRequestHeaders.TryAddWithoutValidation("X-Forwarded-Proto", "https");
        alice.DefaultRequestHeaders.TryAddWithoutValidation(
            "X-Forwarded-Host",
            "attacker.example.test");

        var url = await IssueStreamUrlAsync(alice, 101);

        // The forwarded scheme reaches the token URL; the forwarded host never does.
        Assert.StartsWith("https://localhost/livetv/stream/", url, StringComparison.Ordinal);
        Assert.EndsWith(".ts", url, StringComparison.Ordinal);
    }

    [Fact]
    public async Task IssueStream_ForwardedProtoFromAnUntrustedAddress_ReturnsAnHttpUrl()
    {
        var catalog = new FakeChannelCatalog();
        catalog.SetSnapshot(BuildSnapshot("alpha", 101));

        using var factory = CreateFactory(catalog: catalog);
        await EnableUserAsync(factory, "42", "alice", "alpha", streamLimit: 2);
        using var alice = CreateClientForPort(factory, PublicPort, AliceToken);
        alice.DefaultRequestHeaders.Add("X-Test-Remote-Ip", "203.0.113.10");
        alice.DefaultRequestHeaders.TryAddWithoutValidation("X-Forwarded-Proto", "https");

        var url = await IssueStreamUrlAsync(alice, 101);

        Assert.StartsWith("http://localhost/livetv/stream/", url, StringComparison.Ordinal);
    }

    [Fact]
    public async Task RelayStream_ValidToken_StreamsMpegTsBytesAndHeadersWithoutBuffering()
    {
        var clock = new MutableTimeProvider(new DateTimeOffset(2026, 12, 3, 12, 0, 0, TimeSpan.Zero));
        var catalog = new FakeChannelCatalog();
        catalog.SetSnapshot(BuildSnapshot("alpha", 101));

        var firstChunkArrived = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var allowSecondChunk = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var upstream = new StubUpstreamHandler(async (req, ct) =>
        {
            Assert.Equal("/live/gw-42/" + AliceXcPassword + "/101.ts", req.RequestUri!.AbsolutePath);
            var stream = new ChunkedPipeStream(
                new byte[] { 0x47, 0x40, 0x00, 0x10 },
                firstChunkArrived,
                allowSecondChunk,
                new byte[] { 0x47, 0x00, 0x01, 0x11 });
            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StreamContent(stream),
            };
        });

        using var factory = CreateFactory(clock: clock, catalog: catalog, upstreamHandler: upstream);
        await EnableUserAsync(factory, "42", "alice", "alpha", streamLimit: 2);
        using var alice = CreateClientForPort(factory, PublicPort, AliceToken);
        var streamUrl = await IssueStreamUrlAsync(alice, 101);

        using var anon = CreateClientForPort(factory, PublicPort, token: null);
        using var response = await anon.GetAsync(
            new Uri(streamUrl).PathAndQuery,
            HttpCompletionOption.ResponseHeadersRead);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal("video/mp2t", response.Content.Headers.ContentType?.MediaType);
        Assert.Equal("no-store", response.Headers.CacheControl?.ToString());
        Assert.True(response.Headers.TryGetValues("X-Accel-Buffering", out var accel));
        Assert.Equal("no", Assert.Single(accel));

        await using var body = await response.Content.ReadAsStreamAsync();
        var buf = new byte[4];
        var read1 = await ReadExactOrLessAsync(body, buf, CancellationToken.None).WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal(4, read1);
        Assert.Equal(new byte[] { 0x47, 0x40, 0x00, 0x10 }, buf);

        // Release second chunk and verify stream completes cleanly.
        allowSecondChunk.TrySetResult();
        var read2 = await ReadExactOrLessAsync(body, buf, CancellationToken.None).WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal(4, read2);
        Assert.Equal(new byte[] { 0x47, 0x00, 0x01, 0x11 }, buf);

        var eof = await body.ReadAsync(buf);
        Assert.Equal(0, eof);
    }

    [Fact]
    public async Task RelayStream_ExpiredToken_Returns401()
    {
        var clock = new MutableTimeProvider(new DateTimeOffset(2026, 12, 3, 12, 0, 0, TimeSpan.Zero));
        var catalog = new FakeChannelCatalog();
        catalog.SetSnapshot(BuildSnapshot("alpha", 101));

        using var factory = CreateFactory(clock: clock, catalog: catalog);
        await EnableUserAsync(factory, "42", "alice", "alpha", streamLimit: 1);
        using var alice = CreateClientForPort(factory, PublicPort, AliceToken);
        var streamUrl = await IssueStreamUrlAsync(alice, 101);

        // Advance past the 5-minute lifetime.
        clock.Advance(TimeSpan.FromSeconds(StreamTokenCodec.LifetimeSeconds));

        using var anon = CreateClientForPort(factory, PublicPort, token: null);
        using var response = await anon.GetAsync(new Uri(streamUrl).PathAndQuery);
        Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
    }

    [Fact]
    public async Task RelayStream_TamperedOrMalformedToken_Returns401()
    {
        var catalog = new FakeChannelCatalog();
        catalog.SetSnapshot(BuildSnapshot("alpha", 101));

        using var factory = CreateFactory(catalog: catalog);
        await EnableUserAsync(factory, "42", "alice", "alpha", streamLimit: 1);
        using var alice = CreateClientForPort(factory, PublicPort, AliceToken);
        var streamUrl = await IssueStreamUrlAsync(alice, 101);
        var path = new Uri(streamUrl).PathAndQuery;

        // Flip a character in the signature (before ".ts").
        var chars = path.ToCharArray();
        var sigIndex = path.Length - 4; // character right before ".ts"
        chars[sigIndex] = chars[sigIndex] == 'A' ? 'B' : 'A';
        var tamperedSigPath = new string(chars);

        using var anon = CreateClientForPort(factory, PublicPort, token: null);
        using (var res1 = await anon.GetAsync(tamperedSigPath))
        {
            Assert.Equal(HttpStatusCode.Unauthorized, res1.StatusCode);
        }

        using (var res2 = await anon.GetAsync("/livetv/stream/not-a-valid-token.ts"))
        {
            Assert.Equal(HttpStatusCode.Unauthorized, res2.StatusCode);
        }
    }

    [Fact]
    public async Task RelayStream_DisabledUserOrEpochMismatch_Returns401()
    {
        var catalog = new FakeChannelCatalog();
        catalog.SetSnapshot(BuildSnapshot("alpha", 101));

        using var factory = CreateFactory(catalog: catalog);
        await EnableUserAsync(factory, "42", "alice", "alpha", streamLimit: 1);
        using var alice = CreateClientForPort(factory, PublicPort, AliceToken);
        var streamUrl = await IssueStreamUrlAsync(alice, 101);
        var path = new Uri(streamUrl).PathAndQuery;

        // Disable then re-enable: epoch bumps 0 -> 1, so old token is stale even while re-enabled.
        await DisableUserAsync(factory, "42", "alice");
        using var anon = CreateClientForPort(factory, PublicPort, token: null);
        using (var disabledRes = await anon.GetAsync(path))
        {
            Assert.Equal(HttpStatusCode.Unauthorized, disabledRes.StatusCode);
        }

        await EnableUserAsync(factory, "42", "alice", "alpha", streamLimit: 1);
        using (var staleEpochRes = await anon.GetAsync(path))
        {
            Assert.Equal(HttpStatusCode.Unauthorized, staleEpochRes.StatusCode);
        }
    }

    [Fact]
    public async Task RelayStream_EpochBumpViaAdminDisable_KillsInFlightStreamWithinOneSecond()
    {
        var catalog = new FakeChannelCatalog();
        catalog.SetSnapshot(BuildSnapshot("alpha", 101));

        var upstreamConnected = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var upstreamCancelled = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        var upstream = new StubUpstreamHandler((req, ct) =>
        {
            upstreamConnected.TrySetResult();
            var stream = new BlockingStream(ct, upstreamCancelled);
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StreamContent(stream),
            });
        });

        using var factory = CreateFactory(catalog: catalog, upstreamHandler: upstream);
        await EnableUserAsync(factory, "42", "alice", "alpha", streamLimit: 1);
        using var alice = CreateClientForPort(factory, PublicPort, AliceToken);
        var streamUrl = await IssueStreamUrlAsync(alice, 101);

        using var anon = CreateClientForPort(factory, PublicPort, token: null);
        using var response = await anon.GetAsync(
            new Uri(streamUrl).PathAndQuery,
            HttpCompletionOption.ResponseHeadersRead);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);

        await upstreamConnected.Task.WaitAsync(TimeSpan.FromSeconds(5));

        await using var body = await response.Content.ReadAsStreamAsync();
        var drainTask = DrainToEndAsync(body);

        // Admin disable bumps revocation_epoch and cancels active streams for uid "42".
        await DisableUserAsync(factory, "42", "alice");

        await Task.WhenAll(upstreamCancelled.Task, drainTask).WaitAsync(TimeSpan.FromSeconds(1));
        var registry = factory.Services.GetRequiredService<ActiveStreamRegistry>();
        Assert.Equal(0, registry.ActiveCount);
    }

    [Fact]
    public async Task RelayStream_PerUserAndGlobalLimits_Return429WithReasonAndReleaseSlots()
    {
        var catalog = new FakeChannelCatalog();
        catalog.SetSnapshot(BuildSnapshot("alpha", 101));

        var stream1Started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var stream2Started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseAll = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var count = 0;

        var upstream = new StubUpstreamHandler((req, ct) =>
        {
            var idx = Interlocked.Increment(ref count);
            if (idx == 1)
            {
                stream1Started.TrySetResult();
            }
            else if (idx == 2)
            {
                stream2Started.TrySetResult();
            }

            var stream = new WaitThenEndStream(releaseAll.Task, ct);
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StreamContent(stream),
            });
        });

        // Global limit = 2, Alice limit = 1, Bob limit = 2.
        using var factory = CreateFactory(
            catalog: catalog,
            upstreamHandler: upstream,
            maxStreams: 2);
        await EnableUserAsync(factory, "42", "alice", "alpha", streamLimit: 1);
        await EnableUserAsync(factory, "43", "bob", "alpha", streamLimit: 2);

        using var alice = CreateClientForPort(factory, PublicPort, AliceToken);
        using var bob = CreateClientForPort(factory, PublicPort, BobToken);
        var aliceUrl = await IssueStreamUrlAsync(alice, 101);
        var bobUrl = await IssueStreamUrlAsync(bob, 101);

        using var anon = CreateClientForPort(factory, PublicPort, token: null);

        // Alice stream 1 occupies Alice's 1 slot (global 1/2).
        using var aliceRes1 = await anon.GetAsync(new Uri(aliceUrl).PathAndQuery, HttpCompletionOption.ResponseHeadersRead);
        Assert.Equal(HttpStatusCode.OK, aliceRes1.StatusCode);
        await stream1Started.Task.WaitAsync(TimeSpan.FromSeconds(5));

        // Alice stream 2 hits per-user limit -> 429 user_limit_reached.
        using (var aliceRes2 = await anon.GetAsync(new Uri(aliceUrl).PathAndQuery))
        {
            Assert.Equal(HttpStatusCode.TooManyRequests, aliceRes2.StatusCode);
            using var doc = JsonDocument.Parse(await aliceRes2.Content.ReadAsStringAsync());
            Assert.Equal(StreamRelayError.UserLimitReached, doc.RootElement.GetProperty("reason").GetString());
        }

        // Bob stream 1 occupies global 2/2.
        using var bobRes1 = await anon.GetAsync(new Uri(bobUrl).PathAndQuery, HttpCompletionOption.ResponseHeadersRead);
        Assert.Equal(HttpStatusCode.OK, bobRes1.StatusCode);
        await stream2Started.Task.WaitAsync(TimeSpan.FromSeconds(5));

        // Bob stream 2 hits global limit -> 429 global_limit_reached.
        using (var bobRes2 = await anon.GetAsync(new Uri(bobUrl).PathAndQuery))
        {
            Assert.Equal(HttpStatusCode.TooManyRequests, bobRes2.StatusCode);
            using var doc = JsonDocument.Parse(await bobRes2.Content.ReadAsStringAsync());
            Assert.Equal(StreamRelayError.GlobalLimitReached, doc.RootElement.GetProperty("reason").GetString());
        }

        // Release upstream streams and drain responses so slots are freed.
        releaseAll.TrySetResult();
        await DrainToEndAsync(await aliceRes1.Content.ReadAsStreamAsync()).WaitAsync(TimeSpan.FromSeconds(5));
        await DrainToEndAsync(await bobRes1.Content.ReadAsStreamAsync()).WaitAsync(TimeSpan.FromSeconds(5));

        var registry = factory.Services.GetRequiredService<ActiveStreamRegistry>();
        Assert.Equal(0, registry.ActiveCount);
    }

    [Fact]
    public async Task RelayStream_Upstream503And429_ForwardsStatusAndRetryAfterWithoutBody()
    {
        var catalog = new FakeChannelCatalog();
        catalog.SetSnapshot(BuildSnapshot("alpha", 101));

        var nextStatus = HttpStatusCode.ServiceUnavailable;
        var upstream = new StubUpstreamHandler((req, ct) =>
        {
            var res = new HttpResponseMessage(nextStatus)
            {
                Content = new StringContent("upstream-internal-secret-body", Encoding.UTF8, "text/plain"),
            };
            if (nextStatus == HttpStatusCode.ServiceUnavailable)
            {
                res.Headers.TryAddWithoutValidation("Retry-After", "17");
            }

            return Task.FromResult(res);
        });

        using var factory = CreateFactory(catalog: catalog, upstreamHandler: upstream);
        await EnableUserAsync(factory, "42", "alice", "alpha", streamLimit: 1);
        using var alice = CreateClientForPort(factory, PublicPort, AliceToken);
        var streamUrl = await IssueStreamUrlAsync(alice, 101);
        var path = new Uri(streamUrl).PathAndQuery;

        using var anon = CreateClientForPort(factory, PublicPort, token: null);

        using (var res503 = await anon.GetAsync(path))
        {
            Assert.Equal(HttpStatusCode.ServiceUnavailable, res503.StatusCode);
            Assert.True(res503.Headers.TryGetValues("Retry-After", out var retryAfter));
            Assert.Equal("17", Assert.Single(retryAfter));
            Assert.Empty(await res503.Content.ReadAsStringAsync());
        }

        nextStatus = HttpStatusCode.TooManyRequests;
        using (var res429 = await anon.GetAsync(path))
        {
            Assert.Equal(HttpStatusCode.TooManyRequests, res429.StatusCode);
            Assert.Empty(await res429.Content.ReadAsStringAsync());
        }
    }

    [Fact]
    public async Task RelayStream_UpstreamCrossOriginRedirect_DoesNotFollowRedirectOrLeakLocation()
    {
        var catalog = new FakeChannelCatalog();
        catalog.SetSnapshot(BuildSnapshot("alpha", 101));

        var seenHosts = new ConcurrentQueue<string>();
        var upstream = new StubUpstreamHandler((req, ct) =>
        {
            seenHosts.Enqueue(req.RequestUri!.Host);
            var redirect = new HttpResponseMessage(HttpStatusCode.Found);
            redirect.Headers.Location = new Uri("http://evil.example.test/steal");
            return Task.FromResult(redirect);
        });

        using var factory = CreateFactory(catalog: catalog, upstreamHandler: upstream);
        await EnableUserAsync(factory, "42", "alice", "alpha", streamLimit: 1);
        using var alice = CreateClientForPort(factory, PublicPort, AliceToken);
        var streamUrl = await IssueStreamUrlAsync(alice, 101);

        using var anon = CreateClientForPort(factory, PublicPort, token: null);
        using var response = await anon.GetAsync(new Uri(streamUrl).PathAndQuery);

        Assert.Equal(HttpStatusCode.ServiceUnavailable, response.StatusCode);
        Assert.Null(response.Headers.Location);
        Assert.Equal(["127.0.0.1"], seenHosts.ToArray());

        using var doc = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        Assert.Equal(StreamRelayError.BackendUnavailable, doc.RootElement.GetProperty("reason").GetString());
    }

    [Fact]
    public async Task RelayStream_ClientAbort_DisposesUpstreamWithin500ms()
    {
        var catalog = new FakeChannelCatalog();
        catalog.SetSnapshot(BuildSnapshot("alpha", 101));

        var upstreamConnected = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var upstreamCancelled = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        var upstream = new StubUpstreamHandler((req, ct) =>
        {
            upstreamConnected.TrySetResult();
            var stream = new BlockingStream(ct, upstreamCancelled);
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StreamContent(stream),
            });
        });

        using var factory = CreateFactory(catalog: catalog, upstreamHandler: upstream);
        await EnableUserAsync(factory, "42", "alice", "alpha", streamLimit: 1);
        using var alice = CreateClientForPort(factory, PublicPort, AliceToken);
        var streamUrl = await IssueStreamUrlAsync(alice, 101);

        using var anon = CreateClientForPort(factory, PublicPort, token: null);
        using var clientCts = new CancellationTokenSource();
        using var response = await anon.GetAsync(
            new Uri(streamUrl).PathAndQuery,
            HttpCompletionOption.ResponseHeadersRead,
            clientCts.Token);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);

        await upstreamConnected.Task.WaitAsync(TimeSpan.FromSeconds(5));

        clientCts.Cancel();
        response.Dispose();

        await upstreamCancelled.Task.WaitAsync(TimeSpan.FromMilliseconds(500));

        var registry = factory.Services.GetRequiredService<ActiveStreamRegistry>();
        Assert.True(SpinWait.SpinUntil(() => registry.ActiveCount == 0, TimeSpan.FromSeconds(1)));
    }

    [Fact]
    public async Task RelayStream_DoesNotLogStreamTokenOrXcCredentials()
    {
        var catalog = new FakeChannelCatalog();
        catalog.SetSnapshot(BuildSnapshot("alpha", 101));
        var logSink = new CapturingLoggerProvider();

        var upstream = new StubUpstreamHandler((req, ct) =>
            Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new ByteArrayContent([0x47, 0x40, 0x00, 0x10]),
            }));

        using var factory = CreateFactory(catalog: catalog, upstreamHandler: upstream, extraLogger: logSink);
        await EnableUserAsync(factory, "42", "alice", "alpha", streamLimit: 1);
        using var alice = CreateClientForPort(factory, PublicPort, AliceToken);
        var streamUrl = await IssueStreamUrlAsync(alice, 101);

        var tokenSegment = new Uri(streamUrl).Segments.Last();
        var rawToken = tokenSegment.EndsWith(".ts", StringComparison.Ordinal)
            ? tokenSegment[..^3]
            : tokenSegment;

        using var anon = CreateClientForPort(factory, PublicPort, token: null);
        using var response = await anon.GetAsync(new Uri(streamUrl).PathAndQuery);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        _ = await response.Content.ReadAsByteArrayAsync();

        var allLogs = logSink.Snapshot();
        Assert.DoesNotContain(allLogs, line => line.Contains(rawToken, StringComparison.Ordinal));
        Assert.DoesNotContain(allLogs, line => line.Contains(AliceXcPassword, StringComparison.Ordinal));
        Assert.DoesNotContain(allLogs, line => line.Contains("gw-42", StringComparison.Ordinal));
    }

    [Fact]
    public async Task RealKestrelLoopback_IssueRelayAbortAndRevoke_WithRealKestrelMockUpstream()
    {
        var upstreamConnected = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var upstreamCancelled = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var mode = "stream";

        var mockUpstreamBuilder = WebApplication.CreateBuilder();
        mockUpstreamBuilder.Logging.ClearProviders();
        mockUpstreamBuilder.WebHost.ConfigureKestrel(kestrel => kestrel.Listen(IPAddress.Loopback, 0));
        await using var mockUpstream = mockUpstreamBuilder.Build();

        mockUpstream.MapGet("/live/{xcUser}/{xcPass}/{channelId:int}.ts", async (
            string xcUser,
            string xcPass,
            int channelId,
            HttpContext ctx) =>
        {
            if (mode == "503")
            {
                ctx.Response.StatusCode = StatusCodes.Status503ServiceUnavailable;
                ctx.Response.Headers.RetryAfter = "12";
                await ctx.Response.WriteAsync("busy");
                return;
            }

            if (mode == "oneshot")
            {
                ctx.Response.StatusCode = StatusCodes.Status200OK;
                ctx.Response.ContentType = "video/mp2t";
                await ctx.Response.Body.WriteAsync(new byte[] { 0x47, 0x40, 0x00, 0x10 }, ctx.RequestAborted);
                await ctx.Response.Body.FlushAsync(ctx.RequestAborted);
                return;
            }

            upstreamConnected.TrySetResult();
            ctx.Response.StatusCode = StatusCodes.Status200OK;
            ctx.Response.ContentType = "video/mp2t";
            await ctx.Response.StartAsync(ctx.RequestAborted);
            await ctx.Response.Body.WriteAsync(new byte[] { 0x47, 0x40, 0x00, 0x10 }, ctx.RequestAborted);
            await ctx.Response.Body.FlushAsync(ctx.RequestAborted);

            try
            {
                await Task.Delay(Timeout.InfiniteTimeSpan, ctx.RequestAborted);
            }
            catch (OperationCanceledException)
            {
                upstreamCancelled.TrySetResult();
            }
        });

        await mockUpstream.StartAsync();
        var upstreamBaseUrl = mockUpstream.Urls.Single();

        var localBackendsFile = Path.Combine(_tempDir, "kestrel-backends.json");
        File.WriteAllText(
            localBackendsFile,
            JsonSerializer.Serialize(new[]
            {
                new DispatcharrBackendConfig("alpha", "Alpha", upstreamBaseUrl, _alphaKeyFile, 1),
            }));

        var publicPort = GetFreeTcpPort();
        var adminPort = GetFreeTcpPort();
        var kestrelDataDir = Path.Combine(_tempDir, "kestrel-data");
        Directory.CreateDirectory(kestrelDataDir);
        var keyFile = Path.Combine(_tempDir, "kestrel-data.key");
        var signingKeyFile = Path.Combine(_tempDir, "kestrel-signing.key");

        var catalog = new FakeChannelCatalog();
        catalog.SetSnapshot(BuildSnapshot("alpha", 101));

        var gwBuilder = WebApplication.CreateBuilder();
        gwBuilder.Logging.ClearProviders();
        gwBuilder.Configuration.AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["GRAINWAVE_SILO_BASE_URL"] = "http://127.0.0.1:8095",
            ["GRAINWAVE_DATA_DIR"] = kestrelDataDir,
            ["GRAINWAVE_DATA_KEY_FILE"] = keyFile,
            ["GRAINWAVE_SIGNING_KEY_FILE"] = signingKeyFile,
            ["GRAINWAVE_BACKENDS_FILE"] = localBackendsFile,
            ["GRAINWAVE_PUBLIC_URLS"] = $"http://127.0.0.1:{publicPort}",
            ["GRAINWAVE_ADMIN_URLS"] = $"http://127.0.0.1:{adminPort}",
            ["GRAINWAVE_MAX_STREAMS"] = "4",
        });

        gwBuilder.Services
            .AddOptions<GatewayOptions>()
            .Configure<IConfiguration>((o, c) => o.Load(c))
            .ValidateOnStart();
        gwBuilder.Services.AddSingleton<IValidateOptions<GatewayOptions>, GatewayOptionsValidator>();
        gwBuilder.Services.AddGatewayAuthentication();
        gwBuilder.Services.AddGatewayStorage();
        gwBuilder.Services.AddDispatcharrProvisioning();
        gwBuilder.Services.AddGatewayCatalog();
        gwBuilder.Services.AddGatewayGuide();
        gwBuilder.Services.AddGatewayStreams();

        gwBuilder.Services.Replace(ServiceDescriptor.Singleton<ISiloAccountApi>(new FakeSiloAccountApi()));
        gwBuilder.Services.Replace(ServiceDescriptor.Singleton<IDispatcharrProvisioner>(new FakeProvisioner()));
        gwBuilder.Services.Replace(ServiceDescriptor.Singleton<IChannelCatalog>(catalog));

        gwBuilder.WebHost.ConfigureKestrel((context, kestrel) =>
        {
            var options = GatewayOptions.FromConfiguration(context.Configuration);
            KestrelListeners.Apply(kestrel, options);
        });

        await using var gateway = gwBuilder.Build();
        gateway.UseMiddleware<PublicPathBaseMiddleware>();
        gateway.UseRouting();
        gateway.UseMiddleware<FailedAuthRateLimitMiddleware>();
        gateway.UseAuthentication();
        gateway.UseAuthorization();
        gateway.MapGatewayEndpoints();
        gateway.MapAdminEndpoints();

        await gateway.StartAsync();

        using var adminHttp = new HttpClient { BaseAddress = new Uri($"http://127.0.0.1:{adminPort}") };
        using var aliceHttp = new HttpClient { BaseAddress = new Uri($"http://127.0.0.1:{publicPort}") };
        using var anonHttp = new HttpClient { BaseAddress = new Uri($"http://127.0.0.1:{publicPort}") };

        // Enable Alice via admin listener.
        using (var enableReq = new HttpRequestMessage(HttpMethod.Put, "/admin/api/users/42"))
        {
            enableReq.Headers.TryAddWithoutValidation("Authorization", $"Bearer {AdminToken}");
            enableReq.Headers.TryAddWithoutValidation("X-Grainwave-Admin", "1");
            enableReq.Content = JsonContent.Create(new
            {
                username = "alice",
                enabled = true,
                backendId = "alpha",
                streamLimit = 2,
            });
            using var enableRes = await adminHttp.SendAsync(enableReq);
            Assert.Equal(HttpStatusCode.OK, enableRes.StatusCode);
        }

        // Issue signed stream URL over real Kestrel.
        string streamUrl;
        using (var issueReq = new HttpRequestMessage(HttpMethod.Post, "/livetv/api/v1/streams/101"))
        {
            issueReq.Headers.TryAddWithoutValidation("Authorization", $"Bearer {AliceToken}");
            using var issueRes = await aliceHttp.SendAsync(issueReq);
            Assert.Equal(HttpStatusCode.OK, issueRes.StatusCode);
            using var doc = JsonDocument.Parse(await issueRes.Content.ReadAsStringAsync());
            streamUrl = doc.RootElement.GetProperty("url").GetString()!;
        }

        // 1) One-shot MPEG-TS byte flow.
        mode = "oneshot";
        using (var oneshotRes = await anonHttp.GetAsync(new Uri(streamUrl).PathAndQuery))
        {
            Assert.Equal(HttpStatusCode.OK, oneshotRes.StatusCode);
            Assert.Equal("video/mp2t", oneshotRes.Content.Headers.ContentType?.MediaType);
            var bytes = await oneshotRes.Content.ReadAsByteArrayAsync();
            Assert.Equal(new byte[] { 0x47, 0x40, 0x00, 0x10 }, bytes);
        }

        // 2) Upstream 503 forwards Retry-After with empty body.
        mode = "503";
        using (var rejectedRes = await anonHttp.GetAsync(new Uri(streamUrl).PathAndQuery))
        {
            Assert.Equal(HttpStatusCode.ServiceUnavailable, rejectedRes.StatusCode);
            Assert.True(rejectedRes.Headers.TryGetValues("Retry-After", out var retry));
            Assert.Equal("12", Assert.Single(retry));
            Assert.Empty(await rejectedRes.Content.ReadAsStringAsync());
        }

        // 3) Live stream + client abort cancels real Kestrel upstream within 500 ms.
        mode = "stream";
        using (var abortCts = new CancellationTokenSource())
        {
            using var liveRes = await anonHttp.GetAsync(
                new Uri(streamUrl).PathAndQuery,
                HttpCompletionOption.ResponseHeadersRead,
                abortCts.Token);
            Assert.Equal(HttpStatusCode.OK, liveRes.StatusCode);
            await upstreamConnected.Task.WaitAsync(TimeSpan.FromSeconds(5));

            var body = await liveRes.Content.ReadAsStreamAsync(abortCts.Token);
            var first = new byte[4];
            var n = await ReadExactOrLessAsync(body, first, abortCts.Token).WaitAsync(TimeSpan.FromSeconds(5));
            Assert.Equal(4, n);

            abortCts.Cancel();
            await body.DisposeAsync();
            liveRes.Dispose();
            await upstreamCancelled.Task.WaitAsync(TimeSpan.FromSeconds(3));
        }

        // 4) Admin disable kills active stream + invalidates token.
        upstreamConnected = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        upstreamCancelled = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using (var liveRes2 = await anonHttp.GetAsync(
            new Uri(streamUrl).PathAndQuery,
            HttpCompletionOption.ResponseHeadersRead))
        {
            Assert.Equal(HttpStatusCode.OK, liveRes2.StatusCode);
            await upstreamConnected.Task.WaitAsync(TimeSpan.FromSeconds(5));

            using var disableReq = new HttpRequestMessage(HttpMethod.Put, "/admin/api/users/42");
            disableReq.Headers.TryAddWithoutValidation("Authorization", $"Bearer {AdminToken}");
            disableReq.Headers.TryAddWithoutValidation("X-Grainwave-Admin", "1");
            disableReq.Content = JsonContent.Create(new { username = "alice", enabled = false });
            using var disableRes = await adminHttp.SendAsync(disableReq);
            Assert.Equal(HttpStatusCode.OK, disableRes.StatusCode);

            await upstreamCancelled.Task.WaitAsync(TimeSpan.FromSeconds(1));
        }

        using (var afterDisable = await anonHttp.GetAsync(new Uri(streamUrl).PathAndQuery))
        {
            Assert.Equal(HttpStatusCode.Unauthorized, afterDisable.StatusCode);
        }

        await gateway.StopAsync();
        await mockUpstream.StopAsync();
    }

    [Fact]
    public async Task RelayStream_DisableDuringRegistrationRace_Returns401AndDoesNotStream()
    {
        var catalog = new FakeChannelCatalog();
        catalog.SetSnapshot(BuildSnapshot("alpha", 101));
        var upstreamCalls = 0;
        var upstream = new StubUpstreamHandler((req, ct) =>
        {
            Interlocked.Increment(ref upstreamCalls);
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new ByteArrayContent([0x47, 0x40, 0x00, 0x10]),
            });
        });

        StallingStreamAccountDirectory? stallingDirectory = null;
        using var factory = CreateFactory(
            catalog: catalog,
            upstreamHandler: upstream,
            wrapAccountDirectory: inner => stallingDirectory = new StallingStreamAccountDirectory(inner));

        await EnableUserAsync(factory, "42", "alice", "alpha", streamLimit: 2);
        using var alice = CreateClientForPort(factory, PublicPort, AliceToken);
        var streamUrl = await IssueStreamUrlAsync(alice, 101);
        var registry = factory.Services.GetRequiredService<ActiveStreamRegistry>();

        stallingDirectory!.Arm();
        using var anon = CreateClientForPort(factory, PublicPort, token: null);
        var pendingRelay = anon.GetAsync(
            new Uri(streamUrl).PathAndQuery,
            HttpCompletionOption.ResponseHeadersRead);

        await stallingDirectory.ReadObserved.Task.WaitAsync(TimeSpan.FromSeconds(5));
        await DisableUserAsync(factory, "42", "alice");
        Assert.Equal(0, registry.ActiveCount);

        stallingDirectory.ReleaseStall();
        using var response = await pendingRelay.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
        Assert.Equal(0, upstreamCalls);
        Assert.Equal(0, registry.ActiveCount);
    }

    [Fact]
    public async Task RelayStream_PendingAuthAndBackendRevocationHolds_BlockRelayAndCancelInFlightStream()
    {
        var backendsFile = WriteBackendsFile(
            new DispatcharrBackendConfig("alpha", "Alpha", "http://127.0.0.1:19191", _alphaKeyFile, 1),
            new DispatcharrBackendConfig("beta", "Beta", "http://127.0.0.1:19192", _alphaKeyFile, 1));
        var catalog = new FakeChannelCatalog();
        catalog.SetSnapshot(BuildSnapshot("alpha", 101));
        catalog.SetSnapshot(BuildSnapshot("beta", 201));

        var upstreamConnected = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var upstreamCancelled = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var upstreamCalls = 0;
        var upstream = new StubUpstreamHandler((req, ct) =>
        {
            Interlocked.Increment(ref upstreamCalls);
            upstreamConnected.TrySetResult();
            var stream = new BlockingStream(ct, upstreamCancelled);
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StreamContent(stream),
            });
        });

        var provisioner = new GatedProvisioner();
        using var factory = CreateFactory(
            catalog: catalog,
            upstreamHandler: upstream,
            provisioner: provisioner,
            backendsFile: backendsFile);

        await EnableUserAsync(factory, "42", "alice", "alpha", streamLimit: 2);
        using var alice = CreateClientForPort(factory, PublicPort, AliceToken);
        var streamUrl = await IssueStreamUrlAsync(alice, 101);
        var path = new Uri(streamUrl).PathAndQuery;

        var store = factory.Services.GetRequiredService<IGatewayStore>();
        using var anon = CreateClientForPort(factory, PublicPort, token: null);

        // 1) Stored pending_auth_revocations blocks pre-existing token relay.
        await store.RecordPendingAuthRevocationAsync("42", "test_auth_hold");
        using (var authHoldRes = await anon.GetAsync(path))
        {
            Assert.Equal(HttpStatusCode.Unauthorized, authHoldRes.StatusCode);
        }
        await store.ClearPendingAuthRevocationAsync("42");

        // 2) Stored pending_backend_revocations blocks pre-existing token relay.
        await store.RecordPendingBackendRevocationAsync("42", "alpha", 142, "gw-42");
        using (var backendHoldRes = await anon.GetAsync(path))
        {
            Assert.Equal(HttpStatusCode.Unauthorized, backendHoldRes.StatusCode);
        }
        await store.ClearPendingBackendRevocationAsync("42", "alpha");
        Assert.Equal(0, upstreamCalls);

        // 3) In-flight hold behavior: start an active stream, then initiate a backend switch
        // that pauses inside provisioner after recording pending holds.
        using var liveResponse = await anon.GetAsync(path, HttpCompletionOption.ResponseHeadersRead);
        Assert.Equal(HttpStatusCode.OK, liveResponse.StatusCode);
        await upstreamConnected.Task.WaitAsync(TimeSpan.FromSeconds(5));

        await using var body = await liveResponse.Content.ReadAsStreamAsync();
        var drainTask = DrainToEndAsync(body);

        provisioner.Arm();
        using var admin = CreateClientForPort(factory, AdminPort, AdminToken);
        var switchTask = admin.PutAsJsonAsync(
            "/admin/api/users/42",
            new { username = "alice", enabled = true, backendId = "beta", streamLimit = 2 });

        await provisioner.EnsureEntered.Task.WaitAsync(TimeSpan.FromSeconds(5));

        // Active stream must be cancelled immediately when the hold is recorded.
        await Task.WhenAll(upstreamCancelled.Task, drainTask).WaitAsync(TimeSpan.FromSeconds(1));
        var registry = factory.Services.GetRequiredService<ActiveStreamRegistry>();
        Assert.True(SpinWait.SpinUntil(() => registry.ActiveCount == 0, TimeSpan.FromSeconds(1)));

        // New relay attempt during the in-flight hold must also be rejected.
        using (var duringHoldRes = await anon.GetAsync(path))
        {
            Assert.Equal(HttpStatusCode.Unauthorized, duringHoldRes.StatusCode);
        }

        provisioner.Release();
        using var switchRes = await switchTask.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal(HttpStatusCode.OK, switchRes.StatusCode);
    }

    [Fact]
    public async Task IssueStream_BackendSwitchDuringCatalogLookup_DoesNotMintMismatchedBackendToken()
    {
        var backendsFile = WriteBackendsFile(
            new DispatcharrBackendConfig("alpha", "Alpha", "http://127.0.0.1:19191", _alphaKeyFile, 1),
            new DispatcharrBackendConfig("beta", "Beta", "http://127.0.0.1:19192", _alphaKeyFile, 1));
        var gatedCatalog = new GatedChannelCatalog();
        gatedCatalog.SetSnapshot(BuildSnapshot("alpha", 101));
        gatedCatalog.SetSnapshot(BuildSnapshot("beta", 201));

        using var factory = CreateFactory(catalog: gatedCatalog, backendsFile: backendsFile);
        await EnableUserAsync(factory, "42", "alice", "alpha", streamLimit: 2);
        using var alice = CreateClientForPort(factory, PublicPort, AliceToken);

        gatedCatalog.Arm("alpha");
        var issueTask = alice.PostAsync("/livetv/api/v1/streams/101", content: null);
        await gatedCatalog.LookupEntered.Task.WaitAsync(TimeSpan.FromSeconds(5));

        await EnableUserAsync(factory, "42", "alice", "beta", streamLimit: 2);
        gatedCatalog.Release();

        using var issueRes = await issueTask.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal(HttpStatusCode.NotFound, issueRes.StatusCode);
    }

    public void Dispose()
    {
        Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
        if (Directory.Exists(_tempDir))
        {
            Directory.Delete(_tempDir, recursive: true);
        }
    }

    private WebApplicationFactory<Program> CreateFactory(
        TimeProvider? clock = null,
        IChannelCatalog? catalog = null,
        HttpMessageHandler? upstreamHandler = null,
        int maxStreams = 6,
        int maxTranscodes = 2,
        int maxAudioTranscodes = GatewayOptions.DefaultMaxAudioTranscodes,
        ILoggerProvider? extraLogger = null,
        IDispatcharrProvisioner? provisioner = null,
        Func<IStreamAccountDirectory, IStreamAccountDirectory>? wrapAccountDirectory = null,
        string? backendsFile = null)
    {
        var testDataDir = Path.Combine(_tempDir, $"data-{Guid.NewGuid():N}");
        Directory.CreateDirectory(testDataDir);
        var dataKeyFile = Path.Combine(_tempDir, $"{Guid.NewGuid():N}.key");

        return new WebApplicationFactory<Program>().WithWebHostBuilder(builder =>
        {
            builder.ConfigureLogging(logging =>
            {
                logging.ClearProviders();
                if (extraLogger is not null)
                {
                    logging.AddProvider(extraLogger);
                    logging.SetMinimumLevel(LogLevel.Information);
                }
            });

            builder.ConfigureAppConfiguration((_, config) =>
            {
                config.AddInMemoryCollection(new Dictionary<string, string?>
                {
                    ["GRAINWAVE_SILO_BASE_URL"] = "http://127.0.0.1:8095",
                    ["GRAINWAVE_DATA_DIR"] = testDataDir,
                    ["GRAINWAVE_DATA_KEY_FILE"] = dataKeyFile,
                    ["GRAINWAVE_SIGNING_KEY_FILE"] = _signingKeyFile,
                    ["GRAINWAVE_BACKENDS_FILE"] = backendsFile ?? _backendsFile,
                    ["GRAINWAVE_PUBLIC_URLS"] = $"http://127.0.0.1:{PublicPort}",
                    ["GRAINWAVE_ADMIN_URLS"] = $"http://127.0.0.1:{AdminPort}",
                    ["GRAINWAVE_MAX_STREAMS"] = maxStreams.ToString(),
                    ["GRAINWAVE_MAX_TRANSCODES"] = maxTranscodes.ToString(),
                    ["GRAINWAVE_MAX_AUDIO_TRANSCODES"] = maxAudioTranscodes.ToString(),
                });
            });

            builder.ConfigureServices(services =>
            {
                services.AddSingleton<IStartupFilter, TestConnectionStartupFilter>();
                services.Replace(ServiceDescriptor.Singleton<ISiloAccountApi>(new FakeSiloAccountApi()));
                services.Replace(ServiceDescriptor.Singleton<IDispatcharrProvisioner>(provisioner ?? new FakeProvisioner()));

                if (clock is not null)
                {
                    services.Replace(ServiceDescriptor.Singleton(clock));
                }

                if (catalog is not null)
                {
                    services.Replace(ServiceDescriptor.Singleton(catalog));
                }

                if (wrapAccountDirectory is not null)
                {
                    services.Replace(ServiceDescriptor.Singleton<IStreamAccountDirectory>(sp =>
                        wrapAccountDirectory(new GatewayStoreStreamAccountDirectory(
                            sp.GetRequiredService<IGatewayStore>()))));
                }

                if (upstreamHandler is not null)
                {
                    services.AddHttpClient(StreamRelay.HttpClientName)
                        .ConfigurePrimaryHttpMessageHandler(() => upstreamHandler);
                }
            });
        });
    }

    private static HttpClient CreateClientForPort(
        WebApplicationFactory<Program> factory,
        int port,
        string? token)
    {
        var client = factory.CreateClient(new WebApplicationFactoryClientOptions
        {
            AllowAutoRedirect = false,
        });
        client.DefaultRequestHeaders.Add("X-Test-Local-Port", port.ToString());
        if (port == AdminPort)
        {
            client.DefaultRequestHeaders.TryAddWithoutValidation("X-Grainwave-Admin", "1");
        }
        if (token is not null)
        {
            client.DefaultRequestHeaders.TryAddWithoutValidation("Authorization", $"Bearer {token}");
        }

        return client;
    }

    private static async Task EnableUserAsync(
        WebApplicationFactory<Program> factory,
        string siloUserId,
        string username,
        string backendId,
        int streamLimit)
    {
        using var admin = CreateClientForPort(factory, AdminPort, AdminToken);
        using var response = await admin.PutAsJsonAsync(
            $"/admin/api/users/{siloUserId}",
            new { username, enabled = true, backendId, streamLimit });
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
    }

    private static async Task DisableUserAsync(
        WebApplicationFactory<Program> factory,
        string siloUserId,
        string username)
    {
        using var admin = CreateClientForPort(factory, AdminPort, AdminToken);
        using var response = await admin.PutAsJsonAsync(
            $"/admin/api/users/{siloUserId}",
            new { username, enabled = false });
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
    }

    private static async Task<string> IssueStreamUrlAsync(HttpClient client, int channelId)
    {
        using var response = await client.PostAsync($"/livetv/api/v1/streams/{channelId}", content: null);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        using var doc = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        return doc.RootElement.GetProperty("url").GetString()!;
    }

    private static ChannelCatalogSnapshot BuildSnapshot(string backendId, params int[] channelIds) =>
        new(
            backendId,
            "etag-1",
            DateTimeOffset.UtcNow,
            stale: false,
            [new CatalogGroup(1, "Sports", 1)],
            channelIds.Select((id, idx) => new CatalogChannel(
                id,
                $"uuid-{id}",
                idx + 1,
                $"Channel {id}",
                $"ch-{id}",
                null,
                1,
                null,
                null)).ToList());

    private string WriteBackendsFile(params DispatcharrBackendConfig[] backends)
    {
        var path = Path.Combine(_tempDir, "backends.json");
        File.WriteAllText(path, JsonSerializer.Serialize(backends));
        return path;
    }

    private static async Task<int> ReadExactOrLessAsync(Stream stream, byte[] buffer, CancellationToken ct)
    {
        var total = 0;
        while (total < buffer.Length)
        {
            var n = await stream.ReadAsync(buffer.AsMemory(total), ct);
            if (n == 0)
            {
                break;
            }

            total += n;
        }

        return total;
    }

    private static async Task DrainToEndAsync(Stream stream)
    {
        var buffer = new byte[4096];
        while (await stream.ReadAsync(buffer) > 0)
        {
        }
    }

    private static int GetFreeTcpPort()
    {
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        return ((IPEndPoint)listener.LocalEndpoint).Port;
    }

    private static string CreateTempDir()
    {
        var path = Path.Combine(Path.GetTempPath(), $"gw-stream-tests-{Guid.NewGuid():N}");
        Directory.CreateDirectory(path);
        return path;
    }

    private sealed class TestConnectionStartupFilter : IStartupFilter
    {
        public Action<IApplicationBuilder> Configure(Action<IApplicationBuilder> next) =>
            app =>
            {
                app.Use(async (context, forward) =>
                {
                    if (context.Request.Headers.TryGetValue("X-Test-Local-Port", out var header)
                        && int.TryParse(header.ToString(), out var port))
                    {
                        context.Connection.LocalPort = port;
                    }

                    // The in-memory server reports no peer address; a test that needs one names it.
                    if (context.Request.Headers.TryGetValue("X-Test-Remote-Ip", out var remoteIp)
                        && IPAddress.TryParse(remoteIp.ToString(), out var address))
                    {
                        context.Connection.RemoteIpAddress = address;
                    }

                    await forward();
                });

                next(app);
            };
    }

    private sealed class MutableTimeProvider(DateTimeOffset initialUtc) : TimeProvider
    {
        private DateTimeOffset _utcNow = initialUtc;

        public override DateTimeOffset GetUtcNow() => _utcNow;

        public void Advance(TimeSpan delta) => _utcNow += delta;
    }

    private sealed class FakeSiloAccountApi : ISiloAccountApi
    {
        public Task<SiloAccountResult> GetAccountAsync(string token, CancellationToken cancellationToken) =>
            Task.FromResult(token switch
            {
                AdminToken => SiloAccountResult.Valid(AdminAccount),
                AliceToken => SiloAccountResult.Valid(AliceAccount),
                BobToken => SiloAccountResult.Valid(BobAccount),
                _ => SiloAccountResult.Unauthorized(),
            });
    }

    private sealed class FakeProvisioner : IDispatcharrProvisioner
    {
        public Task<DispatcharrProvisionedAccount> EnsureUserAsync(
            DispatcharrEnsureUserRequest user,
            DispatcharrBackendConfig backend,
            CancellationToken cancellationToken = default)
        {
            var pw = user.SiloUserId == "43" ? BobXcPassword : AliceXcPassword;
            var uid = int.TryParse(user.SiloUserId, out var parsed) ? parsed + 100 : 199;
            return Task.FromResult(new DispatcharrProvisionedAccount(
                uid,
                $"gw-{user.SiloUserId}",
                $"api-key-{user.SiloUserId}",
                pw));
        }

        public Task DisableUserAsync(
            DispatcharrDisableUserRequest user,
            DispatcharrBackendConfig backend,
            CancellationToken cancellationToken = default) =>
            Task.CompletedTask;
    }

    private sealed class FakeChannelCatalog : IChannelCatalog
    {
        public event EventHandler<ChannelCatalogSnapshotChangedEventArgs>? SnapshotChanged { add { } remove { } }

        private readonly ConcurrentDictionary<string, ChannelCatalogSnapshot> _snapshots = new(StringComparer.Ordinal);

        public void SetSnapshot(ChannelCatalogSnapshot snapshot) =>
            _snapshots[snapshot.BackendId] = snapshot;

        public ChannelCatalogSnapshot? GetSnapshot(string backendId) =>
            _snapshots.TryGetValue(backendId, out var snapshot) ? snapshot : null;

        public Task<ChannelCatalogSnapshot?> GetSnapshotAsync(string backendId, CancellationToken cancellationToken = default) =>
            Task.FromResult(GetSnapshot(backendId));

        public Task<CatalogRefreshResult> RefreshBackendAsync(string backendId, CancellationToken cancellationToken = default) =>
            Task.FromResult(new CatalogRefreshResult(false, GetSnapshot(backendId), null));
    }

    private sealed class StubUpstreamHandler(Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> responder)
        : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            responder(request, cancellationToken);
    }

    private sealed class ChunkedPipeStream(
        byte[] firstChunk,
        TaskCompletionSource firstChunkSent,
        TaskCompletionSource allowSecondChunk,
        byte[] secondChunk) : Stream
    {
        private int _stage;

        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }

        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            if (_stage == 0)
            {
                _stage = 1;
                firstChunk.CopyTo(buffer);
                firstChunkSent.TrySetResult();
                return firstChunk.Length;
            }

            if (_stage == 1)
            {
                _stage = 2;
                await allowSecondChunk.Task.WaitAsync(cancellationToken);
                secondChunk.CopyTo(buffer);
                return secondChunk.Length;
            }

            return 0;
        }

        public override void Flush() { }
        public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }

    private sealed class BlockingStream(CancellationToken upstreamCt, TaskCompletionSource observedCancel) : Stream
    {
        private bool _sentHeader;

        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }

        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            if (!_sentHeader)
            {
                _sentHeader = true;
                buffer.Span[0] = 0x47;
                return 1;
            }

            using var linked = CancellationTokenSource.CreateLinkedTokenSource(upstreamCt, cancellationToken);
            try
            {
                await Task.Delay(Timeout.InfiniteTimeSpan, linked.Token);
            }
            catch (OperationCanceledException)
            {
                observedCancel.TrySetResult();
            }

            return 0;
        }

        protected override void Dispose(bool disposing)
        {
            observedCancel.TrySetResult();
            base.Dispose(disposing);
        }

        public override void Flush() { }
        public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }

    private sealed class WaitThenEndStream(Task releaseTask, CancellationToken upstreamCt) : Stream
    {
        private bool _sentFirst;

        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }

        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            if (!_sentFirst)
            {
                _sentFirst = true;
                buffer.Span[0] = 0x47;
                return 1;
            }

            using var linked = CancellationTokenSource.CreateLinkedTokenSource(upstreamCt, cancellationToken);
            await releaseTask.WaitAsync(linked.Token);
            return 0;
        }

        public override void Flush() { }
        public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }

    private sealed class CapturingLoggerProvider : ILoggerProvider
    {
        private readonly ConcurrentQueue<string> _messages = new();

        public ILogger CreateLogger(string categoryName) => new CapturingLogger(categoryName, _messages);

        public IReadOnlyList<string> Snapshot() => _messages.ToArray();

        public void Dispose() { }

        private sealed class CapturingLogger(string category, ConcurrentQueue<string> messages) : ILogger
        {
            public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
            public bool IsEnabled(LogLevel logLevel) => true;

            public void Log<TState>(
                LogLevel logLevel,
                EventId eventId,
                TState state,
                Exception? exception,
                Func<TState, Exception?, string> formatter)
            {
                messages.Enqueue($"{logLevel}:{category}:{formatter(state, exception)}");
            }
        }
    }

    private sealed class StallingStreamAccountDirectory(IStreamAccountDirectory inner) : IStreamAccountDirectory
    {
        private int _armed;
        private TaskCompletionSource _release = NewGate();

        public TaskCompletionSource ReadObserved { get; private set; } = NewGate();

        public void Arm()
        {
            ReadObserved = NewGate();
            _release = NewGate();
            Interlocked.Exchange(ref _armed, 1);
        }

        public void ReleaseStall() => _release.TrySetResult();

        public async Task<StreamAccount?> FindAsync(
            string siloUserId,
            CancellationToken cancellationToken = default)
        {
            var account = await inner.FindAsync(siloUserId, cancellationToken);
            if (Interlocked.CompareExchange(ref _armed, 2, 1) == 1)
            {
                ReadObserved.TrySetResult();
                await _release.Task.WaitAsync(cancellationToken);
            }

            return account;
        }

        private static TaskCompletionSource NewGate() =>
            new(TaskCreationOptions.RunContinuationsAsynchronously);
    }

    private sealed class GatedProvisioner : IDispatcharrProvisioner
    {
        private readonly FakeProvisioner _inner = new();
        private int _armed;
        private TaskCompletionSource _release = NewGate();

        public TaskCompletionSource EnsureEntered { get; private set; } = NewGate();

        public void Arm()
        {
            EnsureEntered = NewGate();
            _release = NewGate();
            Interlocked.Exchange(ref _armed, 1);
        }

        public void Release() => _release.TrySetResult();

        public async Task<DispatcharrProvisionedAccount> EnsureUserAsync(
            DispatcharrEnsureUserRequest user,
            DispatcharrBackendConfig backend,
            CancellationToken cancellationToken = default)
        {
            if (Interlocked.CompareExchange(ref _armed, 2, 1) == 1)
            {
                EnsureEntered.TrySetResult();
                await _release.Task.WaitAsync(cancellationToken);
            }

            return await _inner.EnsureUserAsync(user, backend, cancellationToken);
        }

        public Task DisableUserAsync(
            DispatcharrDisableUserRequest user,
            DispatcharrBackendConfig backend,
            CancellationToken cancellationToken = default) =>
            _inner.DisableUserAsync(user, backend, cancellationToken);

        private static TaskCompletionSource NewGate() =>
            new(TaskCreationOptions.RunContinuationsAsynchronously);
    }

    private sealed class GatedChannelCatalog : IChannelCatalog
    {
        public event EventHandler<ChannelCatalogSnapshotChangedEventArgs>? SnapshotChanged { add { } remove { } }

        private readonly FakeChannelCatalog _inner = new();
        private string? _armedBackendId;
        private TaskCompletionSource _release = NewGate();

        public TaskCompletionSource LookupEntered { get; private set; } = NewGate();

        public void SetSnapshot(ChannelCatalogSnapshot snapshot) => _inner.SetSnapshot(snapshot);

        public void Arm(string backendId)
        {
            LookupEntered = NewGate();
            _release = NewGate();
            Volatile.Write(ref _armedBackendId, backendId);
        }

        public void Release() => _release.TrySetResult();

        public ChannelCatalogSnapshot? GetSnapshot(string backendId) => _inner.GetSnapshot(backendId);

        public async Task<ChannelCatalogSnapshot?> GetSnapshotAsync(
            string backendId,
            CancellationToken cancellationToken = default)
        {
            if (string.Equals(Interlocked.CompareExchange(ref _armedBackendId, null, backendId), backendId, StringComparison.Ordinal))
            {
                LookupEntered.TrySetResult();
                await _release.Task.WaitAsync(cancellationToken);
            }

            return await _inner.GetSnapshotAsync(backendId, cancellationToken);
        }

        public Task<CatalogRefreshResult> RefreshBackendAsync(
            string backendId,
            CancellationToken cancellationToken = default) =>
            _inner.RefreshBackendAsync(backendId, cancellationToken);

        private static TaskCompletionSource NewGate() =>
            new(TaskCreationOptions.RunContinuationsAsynchronously);
    }
}
