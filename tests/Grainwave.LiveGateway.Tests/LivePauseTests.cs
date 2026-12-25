// SPDX-License-Identifier: AGPL-3.0-or-later
using System.Collections.Concurrent;
using System.Net;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using Grainwave.LiveGateway.Auth;
using Grainwave.LiveGateway.Backends;
using Grainwave.LiveGateway.Catalog;
using Grainwave.LiveGateway.Configuration;
using Grainwave.LiveGateway.Hosting;
using Grainwave.LiveGateway.Provisioning;
using Grainwave.LiveGateway.Storage;
using Grainwave.LiveGateway.Streams;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Logging;

namespace Grainwave.LiveGateway.Tests;

public sealed class LivePauseTests : IDisposable
{
    private const int PublicPort = 18996;
    private const int AdminPort = 18997;

    private const string AdminToken = "synthetic-admin-token";
    private const string AliceToken = "synthetic-alice-token";
    private const string BobToken = "synthetic-bob-token";

    private const string BackendAdminKey = "synthetic-alpha-admin-key-pause-tests";
    private const string BackendBaseUrl = "http://127.0.0.1:19191";

    private static readonly SiloAccount AdminAccount = new("7", "root", "admin", null);
    private static readonly SiloAccount AliceAccount = new("42", "alice", "user", null);
    private static readonly SiloAccount BobAccount = new("43", "bob", "user", null);

    private readonly string _tempDir = CreateTempDir();
    private readonly string _alphaKeyFile;
    private readonly string _signingKeyFile;
    private readonly string _backendsFile;

    public LivePauseTests()
    {
        _alphaKeyFile = Path.Combine(_tempDir, "alpha-admin.key");
        File.WriteAllText(_alphaKeyFile, BackendAdminKey + "\n");
        _signingKeyFile = Path.Combine(_tempDir, "stream-signing.key");
        _backendsFile = WriteBackendsFile(
            new DispatcharrBackendConfig(
                "alpha",
                "Alpha",
                BackendBaseUrl,
                _alphaKeyFile,
                1,
                new Dictionary<string, int>
                {
                    [StreamVariants.P720At60] = 3,
                    [StreamVariants.Aac] = 2,
                },
                LivePause: true),
            new DispatcharrBackendConfig("beta", "Beta", BackendBaseUrl, _alphaKeyFile, 1));
    }

    // 1. A user with limit 1 on .ts can open HLS with replaces; counts stay 1;
    //    the old stream closing changes nothing; ending the HLS session brings it to 0.
    [Fact]
    public async Task Handover_UserWithLimitOne_TakesOverSlotKeepsVariantAndReleasesOnDelete()
    {
        var clock = new MutableTimeProvider(new DateTimeOffset(2026, 12, 25, 12, 0, 0, TimeSpan.Zero));
        var catalog = CreateCatalog("alpha", 101);
        var tsStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseTs = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var seenHlsOpenQueries = new ConcurrentQueue<string>();

        var upstream = new StubUpstreamHandler((req, ct) =>
        {
            var path = req.RequestUri!.AbsolutePath;
            if (path.EndsWith("/101.ts", StringComparison.Ordinal))
            {
                tsStarted.TrySetResult();
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StreamContent(new WaitThenEndStream(releaseTs.Task, ct)),
                });
            }

            if (path.EndsWith("/101.m3u8", StringComparison.Ordinal))
            {
                seenHlsOpenQueries.Enqueue(req.RequestUri.Query);
                var redirect = new HttpResponseMessage(HttpStatusCode.Found);
                redirect.Headers.Location = new Uri("/proxy/hls/up-handover-1/index.m3u8", UriKind.Relative);
                return Task.FromResult(redirect);
            }

            if (path == "/proxy/hls/up-handover-1/index.m3u8")
            {
                return Task.FromResult(PlaylistResponse());
            }

            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.NotFound));
        });

        using var factory = CreateFactory(clock: clock, catalog: catalog, upstream: upstream, livePauseSeconds: 1800);
        await EnableUserAsync(factory, "42", "alice", "alpha", streamLimit: 1);

        var store = factory.Services.GetRequiredService<IGatewayStore>();
        var group = await store.CreateGroupAsync(new CreateStreamGroupCommand("Pause Group", StreamLimit: 1, "root"));
        await store.SetUserGroupAsync(new SetUserGroupCommand("42", group.Id, "root"));

        using var alice = CreateClientForPort(factory, PublicPort, AliceToken);
        using var anon = CreateClientForPort(factory, PublicPort, token: null);
        var registry = factory.Services.GetRequiredService<ActiveStreamRegistry>();

        // Start a transcoded .ts stream so we also verify the variant is carried over.
        var (tsUrl, tsVariant) = await IssueStreamAsync(alice, 101, variant: StreamVariants.P720At60);
        Assert.Equal(StreamVariants.P720At60, tsVariant);
        var tsToken = ExtractTsToken(tsUrl);

        using var tsResponse = await anon.GetAsync(new Uri(tsUrl).PathAndQuery, HttpCompletionOption.ResponseHeadersRead);
        Assert.Equal(HttpStatusCode.OK, tsResponse.StatusCode);
        await tsStarted.Task.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal(1, registry.ActiveCount);
        Assert.Equal(1, registry.ActiveCountForUser("42"));
        Assert.Equal(1, registry.ActiveCountForGroup(group.Id));

        // Issue HLS with replaces (asking for a different variant must still keep the .ts variant).
        var (hlsUrl, hlsVariant) = await IssueStreamAsync(
            alice,
            101,
            format: "hls",
            variant: StreamVariants.Aac,
            replaces: tsToken);
        Assert.Equal(StreamVariants.P720At60, hlsVariant);
        var hlsToken = ExtractHlsToken(hlsUrl);

        // Open HLS playlist -> takes over the .ts slot with counts staying at 1.
        using (var playlistRes = await anon.GetAsync(new Uri(hlsUrl).AbsolutePath))
        {
            Assert.Equal(HttpStatusCode.OK, playlistRes.StatusCode);
        }

        Assert.Equal("?output_profile=3", Assert.Single(seenHlsOpenQueries));
        Assert.Equal(1, registry.ActiveCount);
        Assert.Equal(1, registry.ActiveCountForUser("42"));
        Assert.Equal(1, registry.ActiveCountForGroup(group.Id));

        // Closing the old .ts stream changes nothing because it no longer owns a slot.
        releaseTs.TrySetResult();
        await DrainAsync(tsResponse);

        Assert.Equal(1, registry.ActiveCount);
        Assert.Equal(1, registry.ActiveCountForUser("42"));
        Assert.Equal(1, registry.ActiveCountForGroup(group.Id));

        // Ending the HLS session via DELETE /hls/{token} frees the slot before DELETE answers.
        using (var deleteRes = await anon.DeleteAsync($"/livetv/hls/{hlsToken}"))
        {
            Assert.Equal(HttpStatusCode.NoContent, deleteRes.StatusCode);
            Assert.Equal(0, registry.ActiveCount);
            Assert.Equal(0, registry.ActiveCountForUser("42"));
            Assert.Equal(0, registry.ActiveCountForGroup(group.Id));
        }
    }

    // 2. replaces from another user, another channel, or with a bad signature gives 400 replaces_invalid;
    //    an expired but valid ticket of a running stream is accepted.
    [Fact]
    public async Task Handover_InvalidReplacesRejected_ExpiredValidTicketOfRunningStreamAccepted()
    {
        var clock = new MutableTimeProvider(new DateTimeOffset(2026, 12, 25, 12, 0, 0, TimeSpan.Zero));
        var catalog = CreateCatalog("alpha", 101, 102);
        var tsStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseTs = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        var upstream = new StubUpstreamHandler((req, ct) =>
        {
            var path = req.RequestUri!.AbsolutePath;
            if (path.EndsWith("/101.ts", StringComparison.Ordinal))
            {
                tsStarted.TrySetResult();
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StreamContent(new WaitThenEndStream(releaseTs.Task, ct)),
                });
            }

            if (path.EndsWith("/101.m3u8", StringComparison.Ordinal))
            {
                var redirect = new HttpResponseMessage(HttpStatusCode.Found);
                redirect.Headers.Location = new Uri("/proxy/hls/up-expired-ok/index.m3u8", UriKind.Relative);
                return Task.FromResult(redirect);
            }

            if (path == "/proxy/hls/up-expired-ok/index.m3u8")
            {
                return Task.FromResult(PlaylistResponse());
            }

            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.NotFound));
        });

        using var factory = CreateFactory(clock: clock, catalog: catalog, upstream: upstream, livePauseSeconds: 1800);
        await EnableUserAsync(factory, "42", "alice", "alpha", streamLimit: 1);
        await EnableUserAsync(factory, "43", "bob", "alpha", streamLimit: 1);

        using var alice = CreateClientForPort(factory, PublicPort, AliceToken);
        using var bob = CreateClientForPort(factory, PublicPort, BobToken);
        using var anon = CreateClientForPort(factory, PublicPort, token: null);
        var registry = factory.Services.GetRequiredService<ActiveStreamRegistry>();

        var (aliceTs101Url, _) = await IssueStreamAsync(alice, 101);
        var aliceTs101Token = ExtractTsToken(aliceTs101Url);
        var (bobTs101Url, _) = await IssueStreamAsync(bob, 101);
        var bobTs101Token = ExtractTsToken(bobTs101Url);
        var (aliceTs102Url, _) = await IssueStreamAsync(alice, 102);
        var aliceTs102Token = ExtractTsToken(aliceTs102Url);

        // Start Alice's .ts stream on channel 101.
        using var tsResponse = await anon.GetAsync(new Uri(aliceTs101Url).PathAndQuery, HttpCompletionOption.ResponseHeadersRead);
        Assert.Equal(HttpStatusCode.OK, tsResponse.StatusCode);
        await tsStarted.Task.WaitAsync(TimeSpan.FromSeconds(5));

        // Another user's token -> 400 replaces_invalid.
        using (var wrongUser = await alice.PostAsJsonAsync("/livetv/api/v1/streams/101?format=hls", new { replaces = bobTs101Token }))
        {
            Assert.Equal(HttpStatusCode.BadRequest, wrongUser.StatusCode);
            Assert.Equal(GatewayProblemCodes.ReplacesInvalid, await ReadProblemCodeAsync(wrongUser));
        }

        // Another channel's token -> 400 replaces_invalid.
        using (var wrongChannel = await alice.PostAsJsonAsync("/livetv/api/v1/streams/101?format=hls", new { replaces = aliceTs102Token }))
        {
            Assert.Equal(HttpStatusCode.BadRequest, wrongChannel.StatusCode);
            Assert.Equal(GatewayProblemCodes.ReplacesInvalid, await ReadProblemCodeAsync(wrongChannel));
        }

        // Tampered signature -> 400 replaces_invalid.
        var tampered = aliceTs101Token[..^1] + (aliceTs101Token[^1] == 'A' ? 'B' : 'A');
        using (var badSig = await alice.PostAsJsonAsync("/livetv/api/v1/streams/101?format=hls", new { replaces = tampered }))
        {
            Assert.Equal(HttpStatusCode.BadRequest, badSig.StatusCode);
            Assert.Equal(GatewayProblemCodes.ReplacesInvalid, await ReadProblemCodeAsync(badSig));
        }

        // Advance well past the 300 s .ts ticket lifetime while the stream is still running.
        clock.Advance(TimeSpan.FromSeconds(StreamTokenCodec.LifetimeSeconds + 600));

        var (hlsUrl, _) = await IssueStreamAsync(alice, 101, format: "hls", replaces: aliceTs101Token);
        using (var playlistRes = await anon.GetAsync(new Uri(hlsUrl).AbsolutePath))
        {
            Assert.Equal(HttpStatusCode.OK, playlistRes.StatusCode);
        }

        Assert.Equal(1, registry.ActiveCount);

        releaseTs.TrySetResult();
        await DrainAsync(tsResponse);
        using var del = await anon.DeleteAsync($"/livetv/hls/{ExtractHlsToken(hlsUrl)}");
        Assert.Equal(HttpStatusCode.NoContent, del.StatusCode);
    }

    // 3. Two different viewers still count as two; one stream cannot be replaced twice.
    [Fact]
    public async Task Handover_TwoViewersCountAsTwo_AndOneStreamCannotBeReplacedTwice()
    {
        var clock = new MutableTimeProvider(new DateTimeOffset(2026, 12, 25, 12, 0, 0, TimeSpan.Zero));
        var catalog = CreateCatalog("alpha", 101);
        var aliceStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var bobStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseAll = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var hlsCounter = 0;

        var upstream = new StubUpstreamHandler((req, ct) =>
        {
            var path = req.RequestUri!.AbsolutePath;
            if (path.EndsWith("/101.ts", StringComparison.Ordinal))
            {
                if (path.Contains("/gw-42/", StringComparison.Ordinal))
                {
                    aliceStarted.TrySetResult();
                }
                else if (path.Contains("/gw-43/", StringComparison.Ordinal))
                {
                    bobStarted.TrySetResult();
                }

                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StreamContent(new WaitThenEndStream(releaseAll.Task, ct)),
                });
            }

            if (path.EndsWith("/101.m3u8", StringComparison.Ordinal))
            {
                var id = Interlocked.Increment(ref hlsCounter);
                var redirect = new HttpResponseMessage(HttpStatusCode.Found);
                redirect.Headers.Location = new Uri($"/proxy/hls/up-two-{id}/index.m3u8", UriKind.Relative);
                return Task.FromResult(redirect);
            }

            if (path.StartsWith("/proxy/hls/up-two-", StringComparison.Ordinal) && path.EndsWith("/index.m3u8", StringComparison.Ordinal))
            {
                return Task.FromResult(PlaylistResponse());
            }

            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.NotFound));
        });

        using var factory = CreateFactory(clock: clock, catalog: catalog, upstream: upstream, maxStreams: 4, livePauseSeconds: 1800);
        await EnableUserAsync(factory, "42", "alice", "alpha", streamLimit: 1);
        await EnableUserAsync(factory, "43", "bob", "alpha", streamLimit: 1);

        using var alice = CreateClientForPort(factory, PublicPort, AliceToken);
        using var bob = CreateClientForPort(factory, PublicPort, BobToken);
        using var anon = CreateClientForPort(factory, PublicPort, token: null);
        var registry = factory.Services.GetRequiredService<ActiveStreamRegistry>();

        var (aliceTsUrl, _) = await IssueStreamAsync(alice, 101);
        var (bobTsUrl, _) = await IssueStreamAsync(bob, 101);
        var aliceTsToken = ExtractTsToken(aliceTsUrl);

        using var aliceTsRes = await anon.GetAsync(new Uri(aliceTsUrl).PathAndQuery, HttpCompletionOption.ResponseHeadersRead);
        Assert.Equal(HttpStatusCode.OK, aliceTsRes.StatusCode);
        await aliceStarted.Task.WaitAsync(TimeSpan.FromSeconds(5));

        using var bobTsRes = await anon.GetAsync(new Uri(bobTsUrl).PathAndQuery, HttpCompletionOption.ResponseHeadersRead);
        Assert.Equal(HttpStatusCode.OK, bobTsRes.StatusCode);
        await bobStarted.Task.WaitAsync(TimeSpan.FromSeconds(5));

        // Two viewers on the same channel count as two.
        Assert.Equal(2, registry.ActiveCount);

        // First replacement of Alice's .ts stream succeeds; global count stays 2.
        var (hls1Url, _) = await IssueStreamAsync(alice, 101, format: "hls", replaces: aliceTsToken);
        using (var res1 = await anon.GetAsync(new Uri(hls1Url).AbsolutePath))
        {
            Assert.Equal(HttpStatusCode.OK, res1.StatusCode);
        }

        Assert.Equal(2, registry.ActiveCount);

        // A second replacement of the same .ts stream gets a distinct HLS token, cannot take over
        // the already-replaced stream, and hits Alice's limit of 1.
        clock.Advance(TimeSpan.FromSeconds(1));
        var (hls2Url, _) = await IssueStreamAsync(alice, 101, format: "hls", replaces: aliceTsToken);
        Assert.NotEqual(hls1Url, hls2Url);
        using (var res2 = await anon.GetAsync(new Uri(hls2Url).AbsolutePath))
        {
            Assert.Equal(HttpStatusCode.TooManyRequests, res2.StatusCode);
            Assert.Equal(StreamRelayError.UserLimitReached, await ReadReasonAsync(res2));
        }

        Assert.Equal(2, registry.ActiveCount);

        releaseAll.TrySetResult();
        await DrainAsync(aliceTsRes);
        await DrainAsync(bobTsRes);
        using var del = await anon.DeleteAsync($"/livetv/hls/{ExtractHlsToken(hls1Url)}");
        Assert.Equal(HttpStatusCode.NoContent, del.StatusCode);
        Assert.Equal(0, registry.ActiveCount);
    }

    // 4. HLS open failing upstream gives the slot back to the running .ts stream.
    [Fact]
    public async Task Handover_UpstreamHlsOpenFailure_ReturnsSlotToRunningTsStream()
    {
        var clock = new MutableTimeProvider(new DateTimeOffset(2026, 12, 25, 12, 0, 0, TimeSpan.Zero));
        var catalog = CreateCatalog("alpha", 101);
        var tsStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseTs = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        var upstream = new StubUpstreamHandler((req, ct) =>
        {
            var path = req.RequestUri!.AbsolutePath;
            if (path.EndsWith("/101.ts", StringComparison.Ordinal))
            {
                tsStarted.TrySetResult();
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StreamContent(new WaitThenEndStream(releaseTs.Task, ct)),
                });
            }

            if (path.EndsWith("/101.m3u8", StringComparison.Ordinal))
            {
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.ServiceUnavailable));
            }

            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.NotFound));
        });

        using var factory = CreateFactory(clock: clock, catalog: catalog, upstream: upstream, livePauseSeconds: 1800);
        await EnableUserAsync(factory, "42", "alice", "alpha", streamLimit: 1);

        using var alice = CreateClientForPort(factory, PublicPort, AliceToken);
        using var anon = CreateClientForPort(factory, PublicPort, token: null);
        var registry = factory.Services.GetRequiredService<ActiveStreamRegistry>();

        var (tsUrl, _) = await IssueStreamAsync(alice, 101);
        var tsToken = ExtractTsToken(tsUrl);

        using var tsResponse = await anon.GetAsync(new Uri(tsUrl).PathAndQuery, HttpCompletionOption.ResponseHeadersRead);
        Assert.Equal(HttpStatusCode.OK, tsResponse.StatusCode);
        await tsStarted.Task.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal(1, registry.ActiveCount);

        var (hlsUrl, _) = await IssueStreamAsync(alice, 101, format: "hls", replaces: tsToken);
        using (var failedHls = await anon.GetAsync(new Uri(hlsUrl).AbsolutePath))
        {
            Assert.Equal(HttpStatusCode.ServiceUnavailable, failedHls.StatusCode);
        }

        // Slot was returned to the still-running .ts stream, not leaked or dropped to 0.
        Assert.Equal(1, registry.ActiveCount);
        Assert.Equal(1, registry.ActiveCountForUser("42"));

        // Advancing past the 15 s grace window does not cancel the .ts stream since handover failed.
        clock.Advance(TimeSpan.FromSeconds(HlsRelay.ReplacedGraceSeconds + 5));
        Assert.Equal(1, registry.ActiveCount);

        // Because the .ts stream still owns the slot, another unrelated stream is refused.
        var (otherTsUrl, _) = await IssueStreamAsync(alice, 101);
        using (var blocked = await anon.GetAsync(new Uri(otherTsUrl).PathAndQuery))
        {
            Assert.Equal(HttpStatusCode.TooManyRequests, blocked.StatusCode);
            Assert.Equal(StreamRelayError.UserLimitReached, await ReadReasonAsync(blocked));
        }

        // Closing the .ts stream now releases its returned slot back to 0.
        releaseTs.TrySetResult();
        await DrainAsync(tsResponse);
        Assert.Equal(0, registry.ActiveCount);
    }

    // 5. A paused session survives well past 45 s with no player requests, and upstream sees
    //    playlist fetches; after resume, 45 s idle ends it.
    [Fact]
    public async Task PauseAndResume_KeepsSessionAlivePastIdleWithUpstreamFetches_ThenIdleSweepsAfterResume()
    {
        var clock = new MutableTimeProvider(new DateTimeOffset(2026, 12, 25, 12, 0, 0, TimeSpan.Zero));
        var catalog = CreateCatalog("alpha", 101);
        var upstreamPlaylistFetches = 0;

        var upstream = new StubUpstreamHandler((req, _) =>
        {
            var path = req.RequestUri!.AbsolutePath;
            if (path.EndsWith("/101.m3u8", StringComparison.Ordinal))
            {
                var redirect = new HttpResponseMessage(HttpStatusCode.Found);
                redirect.Headers.Location = new Uri("/proxy/hls/up-pause-1/index.m3u8", UriKind.Relative);
                return Task.FromResult(redirect);
            }

            if (path == "/proxy/hls/up-pause-1/index.m3u8")
            {
                Interlocked.Increment(ref upstreamPlaylistFetches);
                return Task.FromResult(PlaylistResponse());
            }

            if (path == "/proxy/hls/up-pause-1/1.ts")
            {
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new ByteArrayContent([0x47, 0x40, 0x00, 0x10]),
                });
            }

            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.NotFound));
        });

        using var factory = CreateFactory(clock: clock, catalog: catalog, upstream: upstream, livePauseSeconds: 600);
        await EnableUserAsync(factory, "42", "alice", "alpha", streamLimit: 1);

        using var alice = CreateClientForPort(factory, PublicPort, AliceToken);
        using var anon = CreateClientForPort(factory, PublicPort, token: null);
        var registry = factory.Services.GetRequiredService<ActiveStreamRegistry>();
        var hlsRelay = factory.Services.GetRequiredService<HlsRelay>();

        var (hlsUrl, _) = await IssueStreamAsync(alice, 101, format: "hls");
        var hlsToken = ExtractHlsToken(hlsUrl);

        // Pausing before any session exists returns 404 and never creates a session.
        using (var earlyPause = await anon.PostAsync($"/livetv/hls/{hlsToken}/pause", content: null))
        {
            Assert.Equal(HttpStatusCode.NotFound, earlyPause.StatusCode);
        }

        Assert.Equal(0, registry.ActiveCount);

        // Open the HLS session (1st upstream playlist fetch).
        using (var playlistRes = await anon.GetAsync(new Uri(hlsUrl).AbsolutePath))
        {
            Assert.Equal(HttpStatusCode.OK, playlistRes.StatusCode);
        }

        Assert.Equal(1, Volatile.Read(ref upstreamPlaylistFetches));

        // Pause is 204 and idempotent.
        using (var pause1 = await anon.PostAsync($"/livetv/hls/{hlsToken}/pause", content: null))
        {
            Assert.Equal(HttpStatusCode.NoContent, pause1.StatusCode);
        }

        using (var pause2 = await anon.PostAsync($"/livetv/hls/{hlsToken}/pause", content: null))
        {
            Assert.Equal(HttpStatusCode.NoContent, pause2.StatusCode);
        }

        // Advance 100 s (well past the 45 s idle timeout) in 4 s steps with no player requests.
        var fetchesBefore = Volatile.Read(ref upstreamPlaylistFetches);
        for (var round = 1; round <= 25; round++)
        {
            clock.Advance(TimeSpan.FromSeconds(HlsRelay.PauseKeepaliveIntervalSeconds));
            await WaitUntilAsync(
                () => Volatile.Read(ref upstreamPlaylistFetches) >= fetchesBefore + round
                    && clock.HasTimerAt(clock.GetUtcNow() + TimeSpan.FromSeconds(HlsRelay.PauseKeepaliveIntervalSeconds)),
                TimeSpan.FromSeconds(5));
        }

        hlsRelay.Sweep();
        Assert.Equal(1, registry.ActiveCount);
        Assert.Equal(1, hlsRelay.SessionCount);
        Assert.Equal(fetchesBefore + 25, Volatile.Read(ref upstreamPlaylistFetches));

        // Segment fetches from the player still work while paused.
        using (var seg = await anon.GetAsync($"/livetv/hls/{hlsToken}/1.ts"))
        {
            Assert.Equal(HttpStatusCode.OK, seg.StatusCode);
        }

        // Resume stops the keepalive rounds and restarts the 45 s idle clock from now.
        using (var resume1 = await anon.PostAsync($"/livetv/hls/{hlsToken}/resume", content: null))
        {
            Assert.Equal(HttpStatusCode.NoContent, resume1.StatusCode);
        }

        using (var resume2 = await anon.PostAsync($"/livetv/hls/{hlsToken}/resume", content: null))
        {
            Assert.Equal(HttpStatusCode.NoContent, resume2.StatusCode);
        }

        var fetchesAtResume = Volatile.Read(ref upstreamPlaylistFetches);

        // Advancing 40 s does not sweep yet and causes no keepalive fetches.
        clock.Advance(TimeSpan.FromSeconds(40));
        hlsRelay.Sweep();
        Assert.Equal(1, registry.ActiveCount);
        Assert.Equal(fetchesAtResume, Volatile.Read(ref upstreamPlaylistFetches));

        // Advancing past 45 s total idle ends the resumed session.
        clock.Advance(TimeSpan.FromSeconds(6));
        hlsRelay.Sweep();
        Assert.Equal(0, registry.ActiveCount);
        Assert.Equal(0, hlsRelay.SessionCount);
    }

    // 6. A paused session ends at livePauseSeconds + 300 s, when the account is disabled,
    //    and on upstream 410; it survives a 503.
    [Fact]
    public async Task PausedSession_EndsOnMaxDurationDisableAnd410_Survives503()
    {
        var clock = new MutableTimeProvider(new DateTimeOffset(2026, 12, 25, 12, 0, 0, TimeSpan.Zero));
        var catalog = CreateCatalog("alpha", 101);
        var upstreamPlaylistStatus = HttpStatusCode.OK;
        var upstreamFetches = 0;
        var sessionCounter = 0;

        var upstream = new StubUpstreamHandler((req, _) =>
        {
            var path = req.RequestUri!.AbsolutePath;
            if (path.EndsWith("/101.m3u8", StringComparison.Ordinal))
            {
                var id = Interlocked.Increment(ref sessionCounter);
                var redirect = new HttpResponseMessage(HttpStatusCode.Found);
                redirect.Headers.Location = new Uri($"/proxy/hls/up-end-{id}/index.m3u8", UriKind.Relative);
                return Task.FromResult(redirect);
            }

            if (path.StartsWith("/proxy/hls/up-end-", StringComparison.Ordinal) && path.EndsWith("/index.m3u8", StringComparison.Ordinal))
            {
                Interlocked.Increment(ref upstreamFetches);
                return Task.FromResult(upstreamPlaylistStatus == HttpStatusCode.OK
                    ? PlaylistResponse()
                    : new HttpResponseMessage(upstreamPlaylistStatus));
            }

            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.NotFound));
        });

        const int livePauseSeconds = 60;
        using var factory = CreateFactory(
            clock: clock,
            catalog: catalog,
            upstream: upstream,
            livePauseSeconds: livePauseSeconds);
        await EnableUserAsync(factory, "42", "alice", "alpha", streamLimit: 1);

        using var alice = CreateClientForPort(factory, PublicPort, AliceToken);
        using var anon = CreateClientForPort(factory, PublicPort, token: null);
        var registry = factory.Services.GetRequiredService<ActiveStreamRegistry>();
        var hlsRelay = factory.Services.GetRequiredService<HlsRelay>();

        // --- Part A: survives 503, then ends on 410 ---
        var (hlsUrlA, _) = await IssueStreamAsync(alice, 101, format: "hls");
        var hlsTokenA = ExtractHlsToken(hlsUrlA);
        using (var p = await anon.GetAsync(new Uri(hlsUrlA).AbsolutePath))
        {
            Assert.Equal(HttpStatusCode.OK, p.StatusCode);
        }

        using (var pauseA = await anon.PostAsync($"/livetv/hls/{hlsTokenA}/pause", content: null))
        {
            Assert.Equal(HttpStatusCode.NoContent, pauseA.StatusCode);
        }

        upstreamPlaylistStatus = HttpStatusCode.ServiceUnavailable;
        var before503 = Volatile.Read(ref upstreamFetches);
        clock.Advance(TimeSpan.FromSeconds(HlsRelay.PauseKeepaliveIntervalSeconds));
        await WaitUntilAsync(
            () => Volatile.Read(ref upstreamFetches) >= before503 + 1
                && clock.HasTimerAt(clock.GetUtcNow() + TimeSpan.FromSeconds(HlsRelay.PauseKeepaliveIntervalSeconds)),
            TimeSpan.FromSeconds(5));
        Assert.Equal(1, registry.ActiveCount);
        Assert.Equal(1, hlsRelay.SessionCount);

        upstreamPlaylistStatus = HttpStatusCode.Gone;
        var before410 = Volatile.Read(ref upstreamFetches);
        clock.Advance(TimeSpan.FromSeconds(HlsRelay.PauseKeepaliveIntervalSeconds));
        await WaitUntilAsync(
            () => Volatile.Read(ref upstreamFetches) >= before410 + 1
                && registry.ActiveCount == 0
                && hlsRelay.SessionCount == 0,
            TimeSpan.FromSeconds(5));

        using (var after410 = await anon.PostAsync($"/livetv/hls/{hlsTokenA}/resume", content: null))
        {
            Assert.Equal(HttpStatusCode.NotFound, after410.StatusCode);
        }

        // --- Part B: ends at livePauseSeconds + 300 s ---
        upstreamPlaylistStatus = HttpStatusCode.OK;
        clock.Advance(TimeSpan.FromSeconds(1));
        var (hlsUrlB, _) = await IssueStreamAsync(alice, 101, format: "hls");
        var hlsTokenB = ExtractHlsToken(hlsUrlB);
        using (var p = await anon.GetAsync(new Uri(hlsUrlB).AbsolutePath))
        {
            Assert.Equal(HttpStatusCode.OK, p.StatusCode);
        }

        using (var pauseB = await anon.PostAsync($"/livetv/hls/{hlsTokenB}/pause", content: null))
        {
            Assert.Equal(HttpStatusCode.NoContent, pauseB.StatusCode);
        }

        // Just before livePauseSeconds + 300 s (356 s): still alive.
        var beforeLimit = Volatile.Read(ref upstreamFetches);
        clock.Advance(TimeSpan.FromSeconds(livePauseSeconds + HlsRelay.PauseMaxGraceSeconds - 4));
        await WaitUntilAsync(
            () => Volatile.Read(ref upstreamFetches) >= beforeLimit + 1
                && clock.HasTimerAt(clock.GetUtcNow() + TimeSpan.FromSeconds(HlsRelay.PauseKeepaliveIntervalSeconds)),
            TimeSpan.FromSeconds(5));
        Assert.Equal(1, registry.ActiveCount);

        // Reaching livePauseSeconds + 300 s (360 s): ends the session.
        clock.Advance(TimeSpan.FromSeconds(4));
        await WaitUntilAsync(
            () => registry.ActiveCount == 0 && hlsRelay.SessionCount == 0,
            TimeSpan.FromSeconds(5));

        // --- Part C: ends when account is disabled ---
        clock.Advance(TimeSpan.FromSeconds(1));
        var (hlsUrlC, _) = await IssueStreamAsync(alice, 101, format: "hls");
        var hlsTokenC = ExtractHlsToken(hlsUrlC);
        using (var p = await anon.GetAsync(new Uri(hlsUrlC).AbsolutePath))
        {
            Assert.Equal(HttpStatusCode.OK, p.StatusCode);
        }

        using (var pauseC = await anon.PostAsync($"/livetv/hls/{hlsTokenC}/pause", content: null))
        {
            Assert.Equal(HttpStatusCode.NoContent, pauseC.StatusCode);
        }

        Assert.Equal(1, registry.ActiveCount);

        await DisableUserAsync(factory, "42", "alice");
        await WaitUntilAsync(
            () => registry.ActiveCount == 0 && hlsRelay.SessionCount == 0,
            TimeSpan.FromSeconds(5));
    }

    // 7. A paused session is given up for the same user's new stream at the limit;
    //    an unpaused one is not.
    [Fact]
    public async Task PausedSessionEviction_ReclaimsSameUsersLongestPausedSlot_NeverUnpausedOrOtherUsers()
    {
        var clock = new MutableTimeProvider(new DateTimeOffset(2026, 12, 25, 12, 0, 0, TimeSpan.Zero));
        var catalog = CreateCatalog("alpha", 101, 102);
        var tsStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseTs = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var hlsCounter = 0;

        var upstream = new StubUpstreamHandler((req, ct) =>
        {
            var path = req.RequestUri!.AbsolutePath;
            if (path.EndsWith(".ts", StringComparison.Ordinal))
            {
                tsStarted.TrySetResult();
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StreamContent(new WaitThenEndStream(releaseTs.Task, ct)),
                });
            }

            if (path.EndsWith(".m3u8", StringComparison.Ordinal) && path.StartsWith("/live/", StringComparison.Ordinal))
            {
                var id = Interlocked.Increment(ref hlsCounter);
                var redirect = new HttpResponseMessage(HttpStatusCode.Found);
                redirect.Headers.Location = new Uri($"/proxy/hls/up-evict-{id}/index.m3u8", UriKind.Relative);
                return Task.FromResult(redirect);
            }

            if (path.StartsWith("/proxy/hls/up-evict-", StringComparison.Ordinal) && path.EndsWith("/index.m3u8", StringComparison.Ordinal))
            {
                return Task.FromResult(PlaylistResponse());
            }

            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.NotFound));
        });

        using var factory = CreateFactory(clock: clock, catalog: catalog, upstream: upstream, livePauseSeconds: 1800);
        await EnableUserAsync(factory, "42", "alice", "alpha", streamLimit: 1);
        await EnableUserAsync(factory, "43", "bob", "alpha", streamLimit: 2);

        var store = factory.Services.GetRequiredService<IGatewayStore>();
        var group = await store.CreateGroupAsync(new CreateStreamGroupCommand("Evict Group", StreamLimit: 1, "root"));
        await store.SetUserGroupAsync(new SetUserGroupCommand("42", group.Id, "root"));
        await store.SetUserGroupAsync(new SetUserGroupCommand("43", group.Id, "root"));

        using var alice = CreateClientForPort(factory, PublicPort, AliceToken);
        using var bob = CreateClientForPort(factory, PublicPort, BobToken);
        using var anon = CreateClientForPort(factory, PublicPort, token: null);
        var registry = factory.Services.GetRequiredService<ActiveStreamRegistry>();
        var hlsRelay = factory.Services.GetRequiredService<HlsRelay>();

        // 1) Unpaused HLS session is NOT evicted when Alice opens a second stream.
        var (hlsUrl, _) = await IssueStreamAsync(alice, 101, format: "hls");
        var hlsToken = ExtractHlsToken(hlsUrl);
        using (var playlistRes = await anon.GetAsync(new Uri(hlsUrl).AbsolutePath))
        {
            Assert.Equal(HttpStatusCode.OK, playlistRes.StatusCode);
        }

        var (aliceNewTsUrl, _) = await IssueStreamAsync(alice, 102);
        using (var blocked = await anon.GetAsync(new Uri(aliceNewTsUrl).PathAndQuery))
        {
            Assert.Equal(HttpStatusCode.TooManyRequests, blocked.StatusCode);
            Assert.Equal(StreamRelayError.UserLimitReached, await ReadReasonAsync(blocked));
        }

        Assert.Equal(1, registry.ActiveCount);
        Assert.Equal(1, hlsRelay.SessionCount);

        // 2) Pause Alice's HLS session. Bob (same group, group limit 1) MUST NOT evict Alice's pause.
        using (var pauseRes = await anon.PostAsync($"/livetv/hls/{hlsToken}/pause", content: null))
        {
            Assert.Equal(HttpStatusCode.NoContent, pauseRes.StatusCode);
        }

        var (bobTsUrl, _) = await IssueStreamAsync(bob, 101);
        using (var bobBlocked = await anon.GetAsync(new Uri(bobTsUrl).PathAndQuery))
        {
            Assert.Equal(HttpStatusCode.TooManyRequests, bobBlocked.StatusCode);
            Assert.Equal(StreamRelayError.GroupLimitReached, await ReadReasonAsync(bobBlocked));
        }

        Assert.Equal(1, hlsRelay.SessionCount);

        // 3) Alice opens a new stream at her limit -> her own paused session is evicted and its slot is used.
        using var aliceNewTsRes = await anon.GetAsync(new Uri(aliceNewTsUrl).PathAndQuery, HttpCompletionOption.ResponseHeadersRead);
        Assert.Equal(HttpStatusCode.OK, aliceNewTsRes.StatusCode);
        await tsStarted.Task.WaitAsync(TimeSpan.FromSeconds(5));

        Assert.Equal(1, registry.ActiveCount);
        Assert.Equal(1, registry.ActiveCountForUser("42"));
        Assert.Equal(0, hlsRelay.SessionCount);

        // The evicted session is gone (404).
        using (var deadPause = await anon.PostAsync($"/livetv/hls/{hlsToken}/resume", content: null))
        {
            Assert.Equal(HttpStatusCode.NotFound, deadPause.StatusCode);
        }

        releaseTs.TrySetResult();
        await DrainAsync(aliceNewTsRes);
        Assert.Equal(0, registry.ActiveCount);
    }

    // 8. The feature and field appear in /info and /me only when the setting is above 0;
    //    an invalid setting fails validation.
    [Fact]
    public async Task FeatureAdvertisingAndValidation_RespectsLivePauseSeconds()
    {
        var catalog = CreateCatalog("alpha", 101);

        // Disabled (0 / default): neither live.pause nor livePauseSeconds appears, and pause/resume 404.
        using (var offFactory = CreateFactory(catalog: catalog, livePauseSeconds: 0))
        {
            await EnableUserAsync(offFactory, "42", "alice", "alpha", streamLimit: 1);
            using var alice = CreateClientForPort(offFactory, PublicPort, AliceToken);
            using var anon = CreateClientForPort(offFactory, PublicPort, token: null);

            using (var infoRes = await anon.GetAsync("/livetv/api/v1/info"))
            {
                Assert.Equal(HttpStatusCode.OK, infoRes.StatusCode);
                using var doc = JsonDocument.Parse(await infoRes.Content.ReadAsStringAsync());
                var features = doc.RootElement.GetProperty("features").EnumerateArray().Select(e => e.GetString()).ToList();
                Assert.DoesNotContain("live.pause", features);
                Assert.False(doc.RootElement.TryGetProperty("livePauseSeconds", out _));
            }

            using (var meRes = await alice.GetAsync("/livetv/api/v1/me"))
            {
                Assert.Equal(HttpStatusCode.OK, meRes.StatusCode);
                using var doc = JsonDocument.Parse(await meRes.Content.ReadAsStringAsync());
                var features = doc.RootElement.GetProperty("features").EnumerateArray().Select(e => e.GetString()).ToList();
                Assert.DoesNotContain("live.pause", features);
                Assert.False(doc.RootElement.TryGetProperty("livePauseSeconds", out _));
            }

            var (hlsUrl, _) = await IssueStreamAsync(alice, 101, format: "hls");
            var hlsToken = ExtractHlsToken(hlsUrl);
            using (var pauseOff = await anon.PostAsync($"/livetv/hls/{hlsToken}/pause", content: null))
            {
                Assert.Equal(HttpStatusCode.NotFound, pauseOff.StatusCode);
            }

            using (var resumeOff = await anon.PostAsync($"/livetv/hls/{hlsToken}/resume", content: null))
            {
                Assert.Equal(HttpStatusCode.NotFound, resumeOff.StatusCode);
            }
        }

        // Enabled (1800): /me advertises live.pause and livePauseSeconds = 1800, /info never does,
        // and CORS preflight allows POST on /hls/.
        using (var onFactory = CreateFactory(catalog: catalog, livePauseSeconds: 1800))
        {
            await EnableUserAsync(onFactory, "42", "alice", "alpha", streamLimit: 1);
            using var alice = CreateClientForPort(onFactory, PublicPort, AliceToken);
            using var anon = CreateClientForPort(onFactory, PublicPort, token: null);

            using (var infoRes = await anon.GetAsync("/livetv/api/v1/info"))
            {
                Assert.Equal(HttpStatusCode.OK, infoRes.StatusCode);
                using var doc = JsonDocument.Parse(await infoRes.Content.ReadAsStringAsync());
                var features = doc.RootElement.GetProperty("features").EnumerateArray().Select(e => e.GetString()).ToList();
                Assert.DoesNotContain("live.pause", features);
                Assert.False(doc.RootElement.TryGetProperty("livePauseSeconds", out _));
            }

            using (var meRes = await alice.GetAsync("/livetv/api/v1/me"))
            {
                Assert.Equal(HttpStatusCode.OK, meRes.StatusCode);
                using var doc = JsonDocument.Parse(await meRes.Content.ReadAsStringAsync());
                var features = doc.RootElement.GetProperty("features").EnumerateArray().Select(e => e.GetString()).ToList();
                Assert.Contains("live.pause", features);
                Assert.Equal(1800, doc.RootElement.GetProperty("livePauseSeconds").GetInt32());
            }

            using var preflight = new HttpRequestMessage(HttpMethod.Options, "/livetv/hls/tok/pause");
            preflight.Headers.TryAddWithoutValidation("Origin", "http://192.168.0.17:8095");
            preflight.Headers.TryAddWithoutValidation("Access-Control-Request-Method", "POST");
            using var preflightRes = await anon.SendAsync(preflight);
            Assert.Equal(HttpStatusCode.NoContent, preflightRes.StatusCode);
            Assert.True(preflightRes.Headers.TryGetValues("Access-Control-Allow-Methods", out var methods));
            Assert.Contains("POST", Assert.Single(methods), StringComparison.Ordinal);
        }

        // Validation: 0, 60, 7200 pass; -1, 59, 7201, abc fail.
        var baseSettings = new Dictionary<string, string?>
        {
            ["GRAINWAVE_SILO_BASE_URL"] = "http://127.0.0.1:8095",
            ["GRAINWAVE_PUBLIC_URLS"] = $"http://127.0.0.1:{PublicPort}",
            ["GRAINWAVE_ADMIN_URLS"] = $"http://127.0.0.1:{AdminPort}",
        };

        foreach (var valid in new[] { "0", "60", "7200" })
        {
            var settings = new Dictionary<string, string?>(baseSettings)
            {
                ["GRAINWAVE_LIVE_PAUSE_SECONDS"] = valid,
            };
            var options = GatewayOptions.FromConfiguration(new ConfigurationBuilder().AddInMemoryCollection(settings).Build());
            var result = new GatewayOptionsValidator().Validate(name: null, options);
            Assert.True(result.Succeeded, $"Expected GRAINWAVE_LIVE_PAUSE_SECONDS={valid} to succeed.");
        }

        foreach (var invalid in new[] { "-1", "59", "7201", "abc" })
        {
            var settings = new Dictionary<string, string?>(baseSettings)
            {
                ["GRAINWAVE_LIVE_PAUSE_SECONDS"] = invalid,
            };
            var options = GatewayOptions.FromConfiguration(new ConfigurationBuilder().AddInMemoryCollection(settings).Build());
            var result = new GatewayOptionsValidator().Validate(name: null, options);
            Assert.True(result.Failed, $"Expected GRAINWAVE_LIVE_PAUSE_SECONDS={invalid} to fail.");
            Assert.Contains(result.Failures!, f => f.Contains("GRAINWAVE_LIVE_PAUSE_SECONDS", StringComparison.Ordinal));
        }
    }

    // 9. The replaced .ts stream is cancelled 15 s after the hand-over; the HLS session keeps the slot.
    [Fact]
    public async Task Handover_GraceTimerElapses_CancelsOldStreamAndKeepsHlsSlot()
    {
        var clock = new MutableTimeProvider(new DateTimeOffset(2026, 12, 25, 12, 0, 0, TimeSpan.Zero));
        var upstream = new PauseUpstream();
        using var factory = CreateFactory(clock: clock, catalog: CreateCatalog("alpha", 101), upstream: upstream, livePauseSeconds: 1800);
        await EnableUserAsync(factory, "42", "alice", "alpha", streamLimit: 1);

        using var alice = CreateClientForPort(factory, PublicPort, AliceToken);
        using var anon = CreateClientForPort(factory, PublicPort, token: null);
        var registry = factory.Services.GetRequiredService<ActiveStreamRegistry>();

        var (tsUrl, _) = await IssueStreamAsync(alice, 101);
        using var tsResponse = await OpenTsAsync(anon, tsUrl);
        var tsEnded = DrainAsync(tsResponse);

        var hlsToken = await OpenHlsAsync(alice, anon, 101, replaces: ExtractTsToken(tsUrl));
        Assert.True(clock.HasTimerAt(clock.GetUtcNow() + TimeSpan.FromSeconds(15)));
        Assert.False(tsEnded.IsCompleted);

        // Nothing releases the .ts upstream here, so only a cancellation can end it.
        clock.Advance(TimeSpan.FromSeconds(15));
        await tsEnded.WaitAsync(TimeSpan.FromSeconds(5));

        Assert.Equal(1, registry.ActiveCount);
        using var playlist = await anon.GetAsync($"/livetv/hls/{hlsToken}/index.m3u8");
        Assert.Equal(HttpStatusCode.OK, playlist.StatusCode);
    }

    // 10. Cancelling a user ends an unpaused HLS session at once and frees every count it held.
    [Fact]
    public async Task CancelUser_UnpausedHlsSession_ReleasesEveryCount()
    {
        var clock = new MutableTimeProvider(new DateTimeOffset(2026, 12, 25, 12, 0, 0, TimeSpan.Zero));
        var upstream = new PauseUpstream();
        using var factory = CreateFactory(clock: clock, catalog: CreateCatalog("alpha", 101), upstream: upstream, livePauseSeconds: 1800);
        await EnableUserAsync(factory, "42", "alice", "alpha", streamLimit: 1);
        var store = factory.Services.GetRequiredService<IGatewayStore>();
        var group = await store.CreateGroupAsync(new CreateStreamGroupCommand("Cancel Group", StreamLimit: 1, "root"));
        await store.SetUserGroupAsync(new SetUserGroupCommand("42", group.Id, "root"));

        using var alice = CreateClientForPort(factory, PublicPort, AliceToken);
        using var anon = CreateClientForPort(factory, PublicPort, token: null);
        var registry = factory.Services.GetRequiredService<ActiveStreamRegistry>();
        var hlsRelay = factory.Services.GetRequiredService<HlsRelay>();

        await OpenHlsAsync(alice, anon, 101, variant: StreamVariants.P720At60);
        Assert.Equal(1, registry.ActiveCount);

        Assert.Equal(1, registry.CancelUser("42"));

        Assert.Equal(0, hlsRelay.SessionCount);
        Assert.Equal(0, registry.ActiveCount);
        Assert.Equal(0, registry.ActiveCountForUser("42"));
        Assert.Equal(0, registry.ActiveCountForGroup(group.Id));

        // Every video transcode slot is free again.
        for (var i = 0; i < registry.MaxTranscodes; i++)
        {
            Assert.Equal(
                StreamRegistrationStatus.Registered,
                registry.TryRegister($"probe-{i}", 1, null, StreamTranscodeKind.Video).Status);
        }
    }

    // 11. DELETE works while paused: the slot is free when it answers and the keepalive stops.
    [Fact]
    public async Task Delete_WhilePaused_FreesSlotAndStopsKeepalive()
    {
        var clock = new MutableTimeProvider(new DateTimeOffset(2026, 12, 25, 12, 0, 0, TimeSpan.Zero));
        var upstream = new PauseUpstream();
        using var factory = CreateFactory(clock: clock, catalog: CreateCatalog("alpha", 101), upstream: upstream, livePauseSeconds: 1800);
        await EnableUserAsync(factory, "42", "alice", "alpha", streamLimit: 1);

        using var alice = CreateClientForPort(factory, PublicPort, AliceToken);
        using var anon = CreateClientForPort(factory, PublicPort, token: null);
        var registry = factory.Services.GetRequiredService<ActiveStreamRegistry>();

        var hlsToken = await OpenHlsAsync(alice, anon, 101);
        await PostHlsAsync(anon, hlsToken, "pause", HttpStatusCode.NoContent);
        var nextRound = clock.GetUtcNow() + TimeSpan.FromSeconds(HlsRelay.PauseKeepaliveIntervalSeconds);
        Assert.True(clock.HasTimerAt(nextRound));

        using (var deleted = await anon.DeleteAsync($"/livetv/hls/{hlsToken}/index.m3u8"))
        {
            Assert.Equal(HttpStatusCode.NoContent, deleted.StatusCode);
        }

        Assert.Equal(0, registry.ActiveCount);
        Assert.Equal(0, registry.ActiveCountForUser("42"));
        Assert.False(clock.HasTimerAt(nextRound));
        await PostHlsAsync(anon, hlsToken, "resume", HttpStatusCode.NotFound);
    }

    // 12. DELETE within the grace period, or while the session is still opening upstream, frees the
    //     slot before it answers and cancels the old stream instead of leaving it uncounted.
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Delete_WithinHandoverGrace_CancelsOldStreamAndFreesSlot(bool whileOpening)
    {
        var clock = new MutableTimeProvider(new DateTimeOffset(2026, 12, 25, 12, 0, 0, TimeSpan.Zero));
        var opening = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var upstream = new PauseUpstream();
        if (whileOpening)
        {
            upstream.OnHlsOpen = async ct =>
            {
                opening.TrySetResult();
                await Task.Delay(Timeout.InfiniteTimeSpan, ct);
                throw new InvalidOperationException("Unreachable: the open only ends by cancellation.");
            };
        }

        using var factory = CreateFactory(clock: clock, catalog: CreateCatalog("alpha", 101), upstream: upstream, livePauseSeconds: 1800);
        await EnableUserAsync(factory, "42", "alice", "alpha", streamLimit: 1);

        using var alice = CreateClientForPort(factory, PublicPort, AliceToken);
        using var anon = CreateClientForPort(factory, PublicPort, token: null);
        var registry = factory.Services.GetRequiredService<ActiveStreamRegistry>();

        var (tsUrl, _) = await IssueStreamAsync(alice, 101);
        using var tsResponse = await OpenTsAsync(anon, tsUrl);
        var tsEnded = DrainAsync(tsResponse);

        var (hlsUrl, _) = await IssueStreamAsync(alice, 101, format: "hls", replaces: ExtractTsToken(tsUrl));
        var playlistTask = anon.GetAsync(new Uri(hlsUrl).AbsolutePath);
        if (whileOpening)
        {
            await opening.Task.WaitAsync(TimeSpan.FromSeconds(5));
        }
        else
        {
            using var opened = await playlistTask;
            Assert.Equal(HttpStatusCode.OK, opened.StatusCode);
        }

        Assert.Equal(1, registry.ActiveCount);
        Assert.False(tsEnded.IsCompleted);

        using (var deleted = await anon.DeleteAsync(new Uri(hlsUrl).AbsolutePath))
        {
            Assert.Equal(HttpStatusCode.NoContent, deleted.StatusCode);
            Assert.Equal(0, registry.ActiveCount);
        }

        await tsEnded.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal(0, registry.ActiveCount);
        Assert.Equal(0, registry.ActiveCountForUser("42"));

        if (whileOpening)
        {
            using var aborted = await playlistTask.WaitAsync(TimeSpan.FromSeconds(5));
            Assert.Equal(HttpStatusCode.NotFound, aborted.StatusCode);
        }
    }

    // 13. DELETE ?return=1 within the grace gives the slot back: the old stream outlives its
    //     15 s timer, stays counted, and can be replaced again.
    [Fact]
    public async Task DeleteWithReturn_WithinHandoverGrace_KeepsOldStreamCountedAndReplaceable()
    {
        var clock = new MutableTimeProvider(new DateTimeOffset(2026, 12, 25, 12, 0, 0, TimeSpan.Zero));
        var upstream = new PauseUpstream();
        using var factory = CreateFactory(clock: clock, catalog: CreateCatalog("alpha", 101), upstream: upstream, livePauseSeconds: 1800);
        await EnableUserAsync(factory, "42", "alice", "alpha", streamLimit: 1);

        using var alice = CreateClientForPort(factory, PublicPort, AliceToken);
        using var anon = CreateClientForPort(factory, PublicPort, token: null);
        var registry = factory.Services.GetRequiredService<ActiveStreamRegistry>();
        var hlsRelay = factory.Services.GetRequiredService<HlsRelay>();

        var (tsUrl, _) = await IssueStreamAsync(alice, 101);
        using var tsResponse = await OpenTsAsync(anon, tsUrl);
        var tsEnded = DrainAsync(tsResponse);

        // The second round only ends with a count of 1 when the old stream survived the first
        // round and its timer, and was taken over again.
        for (var round = 0; round < 2; round++)
        {
            var hlsToken = await OpenHlsAsync(alice, anon, 101, replaces: ExtractTsToken(tsUrl));
            Assert.Equal(1, registry.ActiveCount);

            using (var returned = await anon.DeleteAsync($"/livetv/hls/{hlsToken}/index.m3u8?return=1"))
            {
                Assert.Equal(HttpStatusCode.NoContent, returned.StatusCode);
            }

            Assert.Equal(0, hlsRelay.SessionCount);
            Assert.Equal(1, registry.ActiveCount);
            Assert.Equal(1, registry.ActiveCountForUser("42"));

            clock.Advance(TimeSpan.FromSeconds(HlsRelay.ReplacedGraceSeconds + 5));
        }

        Assert.False(tsEnded.IsCompleted);
        Assert.Equal(1, registry.ActiveCount);

        upstream.ReleaseTs.TrySetResult();
        await tsEnded.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal(0, registry.ActiveCount);
    }

    // 14. The old stream ends while HLS is still opening, then the open fails: the slot is released,
    //     not handed to a stream that is gone.
    [Fact]
    public async Task Handover_UpstreamOpenFailsAfterOldStreamEnded_ReleasesSlot()
    {
        var clock = new MutableTimeProvider(new DateTimeOffset(2026, 12, 25, 12, 0, 0, TimeSpan.Zero));
        var opening = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var failOpen = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var upstream = new PauseUpstream
        {
            OnHlsOpen = async ct =>
            {
                opening.TrySetResult();
                await failOpen.Task.WaitAsync(ct);
                return new HttpResponseMessage(HttpStatusCode.ServiceUnavailable);
            },
        };
        using var factory = CreateFactory(clock: clock, catalog: CreateCatalog("alpha", 101), upstream: upstream, livePauseSeconds: 1800);
        await EnableUserAsync(factory, "42", "alice", "alpha", streamLimit: 1);

        using var alice = CreateClientForPort(factory, PublicPort, AliceToken);
        using var anon = CreateClientForPort(factory, PublicPort, token: null);
        var registry = factory.Services.GetRequiredService<ActiveStreamRegistry>();

        var (tsUrl, _) = await IssueStreamAsync(alice, 101);
        using var tsResponse = await OpenTsAsync(anon, tsUrl);
        var (hlsUrl, _) = await IssueStreamAsync(alice, 101, format: "hls", replaces: ExtractTsToken(tsUrl));
        var playlistTask = anon.GetAsync(new Uri(hlsUrl).AbsolutePath);
        await opening.Task.WaitAsync(TimeSpan.FromSeconds(5));

        upstream.ReleaseTs.TrySetResult();
        await DrainAsync(tsResponse).WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal(1, registry.ActiveCount);

        failOpen.TrySetResult();
        using var failed = await playlistTask.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal(HttpStatusCode.ServiceUnavailable, failed.StatusCode);
        Assert.Equal(0, registry.ActiveCount);
        Assert.Equal(0, registry.ActiveCountForUser("42"));
    }

    // 15. With two paused sessions the longest-paused one is given up, whether the user limit or
    //     only the group limit is hit.
    [Theory]
    [InlineData(2, 5)]
    [InlineData(5, 2)]
    public async Task PausedSessionEviction_TwoPaused_EndsLongestPaused(int userLimit, int groupLimit)
    {
        var clock = new MutableTimeProvider(new DateTimeOffset(2026, 12, 25, 12, 0, 0, TimeSpan.Zero));
        var upstream = new PauseUpstream();
        using var factory = CreateFactory(clock: clock, catalog: CreateCatalog("alpha", 101, 102, 103), upstream: upstream, livePauseSeconds: 1800);
        await EnableUserAsync(factory, "42", "alice", "alpha", streamLimit: userLimit);
        var store = factory.Services.GetRequiredService<IGatewayStore>();
        var group = await store.CreateGroupAsync(new CreateStreamGroupCommand("Two Paused Group", StreamLimit: groupLimit, "root"));
        await store.SetUserGroupAsync(new SetUserGroupCommand("42", group.Id, "root"));

        using var alice = CreateClientForPort(factory, PublicPort, AliceToken);
        using var anon = CreateClientForPort(factory, PublicPort, token: null);
        var registry = factory.Services.GetRequiredService<ActiveStreamRegistry>();

        // Paused in the opposite order to opening, so opening order cannot decide the outcome.
        var openedFirst = await OpenHlsAsync(alice, anon, 101);
        var openedSecond = await OpenHlsAsync(alice, anon, 102);
        await PostHlsAsync(anon, openedSecond, "pause", HttpStatusCode.NoContent);
        clock.Advance(TimeSpan.FromSeconds(1));
        await PostHlsAsync(anon, openedFirst, "pause", HttpStatusCode.NoContent);

        var (tsUrl, _) = await IssueStreamAsync(alice, 103);
        using var tsResponse = await OpenTsAsync(anon, tsUrl);

        Assert.Equal(2, registry.ActiveCount);
        Assert.Equal(2, registry.ActiveCountForGroup(group.Id));
        await PostHlsAsync(anon, openedSecond, "resume", HttpStatusCode.NotFound);
        await PostHlsAsync(anon, openedFirst, "resume", HttpStatusCode.NoContent);
    }

    // 16. replaces is refused for another backend, an HLS token, and a token from before a revocation.
    [Fact]
    public async Task Handover_ReplacesFromOtherBackendHlsTokenOrOldEpoch_IsRefused()
    {
        var clock = new MutableTimeProvider(new DateTimeOffset(2026, 12, 25, 12, 0, 0, TimeSpan.Zero));
        using var factory = CreateFactory(clock: clock, catalog: CreateCatalog("alpha", 101), upstream: new PauseUpstream(), livePauseSeconds: 1800);
        await EnableUserAsync(factory, "42", "alice", "alpha", streamLimit: 1);
        using var alice = CreateClientForPort(factory, PublicPort, AliceToken);

        var (oldTsUrl, _) = await IssueStreamAsync(alice, 101);
        var oldTsToken = ExtractTsToken(oldTsUrl);
        await AssertReplacesAsync(alice, oldTsToken, HttpStatusCode.OK);

        await DisableUserAsync(factory, "42", "alice");
        await EnableUserAsync(factory, "42", "alice", "alpha", streamLimit: 1);
        await AssertReplacesAsync(alice, oldTsToken, HttpStatusCode.BadRequest);

        // Tokens that differ from an accepted one in a single claim.
        var account = await factory.Services.GetRequiredService<IStreamAccountDirectory>().FindAsync("42");
        var codec = factory.Services.GetRequiredService<StreamTokenCodec>();
        var accepted = new StreamToken(
            "42",
            "alpha",
            101,
            account!.RevocationEpoch,
            clock.GetUtcNow().AddSeconds(StreamTokenCodec.LifetimeSeconds).ToUnixTimeSeconds());
        await AssertReplacesAsync(alice, codec.Issue(accepted), HttpStatusCode.OK);
        await AssertReplacesAsync(alice, codec.Issue(accepted with { BackendId = "beta" }), HttpStatusCode.BadRequest);
        await AssertReplacesAsync(alice, codec.Issue(accepted with { IsHls = true }), HttpStatusCode.BadRequest);
    }

    // 17. With live pause off, replaces is refused and a hand-over is never remembered or used,
    //     while requests with no body or an empty body still work.
    [Fact]
    public async Task Handover_LivePauseOff_RefusesReplacesAndNeverTakesOverSlot()
    {
        var clock = new MutableTimeProvider(new DateTimeOffset(2026, 12, 25, 12, 0, 0, TimeSpan.Zero));
        var upstream = new PauseUpstream();
        using var factory = CreateFactory(clock: clock, catalog: CreateCatalog("alpha", 101), upstream: upstream, livePauseSeconds: 0);
        await EnableUserAsync(factory, "42", "alice", "alpha", streamLimit: 1);
        using var alice = CreateClientForPort(factory, PublicPort, AliceToken);
        using var anon = CreateClientForPort(factory, PublicPort, token: null);

        var (tsUrl, _) = await IssueStreamAsync(alice, 101);
        using var tsResponse = await OpenTsAsync(anon, tsUrl);
        await AssertReplacesAsync(alice, ExtractTsToken(tsUrl), HttpStatusCode.BadRequest);

        using (var emptyBody = await alice.PostAsync(
            "/livetv/api/v1/streams/101?format=hls",
            new StringContent(string.Empty, Encoding.UTF8, "application/json")))
        {
            Assert.Equal(HttpStatusCode.OK, emptyBody.StatusCode);
        }

        var (hlsUrl, _) = await IssueStreamAsync(alice, 101, format: "hls");
        factory.Services.GetRequiredService<HlsRelay>().RegisterHandover(ExtractHlsToken(hlsUrl), ExtractTsToken(tsUrl));
        using var blocked = await anon.GetAsync(new Uri(hlsUrl).AbsolutePath);
        Assert.Equal(HttpStatusCode.TooManyRequests, blocked.StatusCode);
        Assert.Equal(StreamRelayError.UserLimitReached, await ReadReasonAsync(blocked));
    }

    // A backend without livePause offers no pause to its users, whatever the global setting says.
    [Fact]
    public async Task LivePause_BackendNotOptedIn_IsNeitherOfferedNorAccepted()
    {
        using var factory = CreateFactory(catalog: CreateCatalog("beta", 101), upstream: new PauseUpstream(), livePauseSeconds: 1800);
        await EnableUserAsync(factory, "42", "alice", "beta", streamLimit: 2);
        using var alice = CreateClientForPort(factory, PublicPort, AliceToken);
        using var anon = CreateClientForPort(factory, PublicPort, token: null);

        using (var me = JsonDocument.Parse(await alice.GetStringAsync("/livetv/api/v1/me")))
        {
            Assert.DoesNotContain("live.pause", me.RootElement.GetProperty("features").EnumerateArray().Select(e => e.GetString()));
            Assert.False(me.RootElement.TryGetProperty("livePauseSeconds", out _));
        }

        var (tsUrl, _) = await IssueStreamAsync(alice, 101);
        await AssertReplacesAsync(alice, ExtractTsToken(tsUrl), HttpStatusCode.BadRequest);

        var (hlsUrl, _) = await IssueStreamAsync(alice, 101, format: "hls");
        using var opened = await anon.GetAsync(new Uri(hlsUrl).AbsolutePath);
        Assert.Equal(HttpStatusCode.OK, opened.StatusCode);
        using var pause = await anon.PostAsync($"/livetv/hls/{ExtractHlsToken(hlsUrl)}/pause", content: null);
        Assert.Equal(HttpStatusCode.NotFound, pause.StatusCode);
    }

    // 18. A transient account-store error is retried on the next round while the upstream history is
    //     still kept alive; any other failure ends the session instead of leaving it stranded.
    [Fact]
    public async Task PauseKeepalive_SurvivesStoreError_AndEndsSessionOnUnexpectedFailure()
    {
        var clock = new MutableTimeProvider(new DateTimeOffset(2026, 12, 25, 12, 0, 0, TimeSpan.Zero));
        var upstream = new PauseUpstream();
        FaultingStreamAccountDirectory? directory = null;
        using var factory = CreateFactory(
            clock: clock,
            catalog: CreateCatalog("alpha", 101),
            upstream: upstream,
            livePauseSeconds: 1800,
            wrapAccountDirectory: inner => directory = new FaultingStreamAccountDirectory(inner));
        await EnableUserAsync(factory, "42", "alice", "alpha", streamLimit: 1);

        using var alice = CreateClientForPort(factory, PublicPort, AliceToken);
        using var anon = CreateClientForPort(factory, PublicPort, token: null);
        var registry = factory.Services.GetRequiredService<ActiveStreamRegistry>();
        var hlsRelay = factory.Services.GetRequiredService<HlsRelay>();

        var hlsToken = await OpenHlsAsync(alice, anon, 101);
        await PostHlsAsync(anon, hlsToken, "pause", HttpStatusCode.NoContent);

        // One failing round, then one healthy round.
        foreach (var fault in new Exception?[] { new SqliteException("database is locked", 5), null })
        {
            directory!.Fault = fault;
            var fetches = upstream.PlaylistFetches;
            clock.Advance(TimeSpan.FromSeconds(HlsRelay.PauseKeepaliveIntervalSeconds));
            await WaitUntilAsync(
                () => upstream.PlaylistFetches == fetches + 1
                    && clock.HasTimerAt(clock.GetUtcNow() + TimeSpan.FromSeconds(HlsRelay.PauseKeepaliveIntervalSeconds)),
                TimeSpan.FromSeconds(5));
            Assert.Equal(1, registry.ActiveCount);
        }

        directory!.Fault = new InvalidOperationException("Simulated unexpected failure");
        clock.Advance(TimeSpan.FromSeconds(HlsRelay.PauseKeepaliveIntervalSeconds));
        await WaitUntilAsync(
            () => registry.ActiveCount == 0 && hlsRelay.SessionCount == 0,
            TimeSpan.FromSeconds(5));
    }

    public void Dispose()
    {
        SqliteConnection.ClearAllPools();
        if (Directory.Exists(_tempDir))
        {
            try
            {
                Directory.Delete(_tempDir, recursive: true);
            }
            catch (IOException)
            {
                // Best-effort temp cleanup.
            }
        }
    }

    private WebApplicationFactory<Program> CreateFactory(
        TimeProvider? clock = null,
        IChannelCatalog? catalog = null,
        HttpMessageHandler? upstream = null,
        int maxStreams = 6,
        int livePauseSeconds = 0,
        Func<IStreamAccountDirectory, IStreamAccountDirectory>? wrapAccountDirectory = null)
    {
        var dataDir = Path.Combine(_tempDir, $"data-{Guid.NewGuid():N}");
        Directory.CreateDirectory(dataDir);
        var dataKeyFile = Path.Combine(_tempDir, $"{Guid.NewGuid():N}.key");

        return new WebApplicationFactory<Program>().WithWebHostBuilder(builder =>
        {
            builder.ConfigureLogging(logging => logging.ClearProviders());

            builder.ConfigureAppConfiguration((_, config) =>
            {
                config.AddInMemoryCollection(new Dictionary<string, string?>
                {
                    ["GRAINWAVE_SILO_BASE_URL"] = "http://127.0.0.1:8095",
                    ["GRAINWAVE_DATA_DIR"] = dataDir,
                    ["GRAINWAVE_DATA_KEY_FILE"] = dataKeyFile,
                    ["GRAINWAVE_SIGNING_KEY_FILE"] = _signingKeyFile,
                    ["GRAINWAVE_BACKENDS_FILE"] = _backendsFile,
                    ["GRAINWAVE_PUBLIC_URLS"] = $"http://127.0.0.1:{PublicPort}",
                    ["GRAINWAVE_ADMIN_URLS"] = $"http://127.0.0.1:{AdminPort}",
                    ["GRAINWAVE_MAX_STREAMS"] = maxStreams.ToString(),
                    ["GRAINWAVE_LIVE_PAUSE_SECONDS"] = livePauseSeconds.ToString(),
                });
            });

            builder.ConfigureServices(services =>
            {
                services.AddSingleton<IStartupFilter, TestLocalPortStartupFilter>();
                services.Replace(ServiceDescriptor.Singleton<ISiloAccountApi>(new FakeSiloAccountApi()));
                services.Replace(ServiceDescriptor.Singleton<IDispatcharrProvisioner>(new FakeProvisioner()));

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
                        wrapAccountDirectory(ActivatorUtilities.CreateInstance<GatewayStoreStreamAccountDirectory>(sp))));
                }

                if (upstream is not null)
                {
                    services.AddHttpClient(StreamRelay.HttpClientName)
                        .ConfigurePrimaryHttpMessageHandler(() => upstream);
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
        client.DefaultRequestHeaders.TryAddWithoutValidation("X-Test-Local-Port", port.ToString());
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

    private static async Task<(string Url, string Variant)> IssueStreamAsync(
        HttpClient client,
        int channelId,
        string? format = null,
        string? variant = null,
        string? replaces = null)
    {
        var query = new List<string>();
        if (format is not null)
        {
            query.Add($"format={format}");
        }

        if (variant is not null)
        {
            query.Add($"variant={variant}");
        }

        var path = $"/livetv/api/v1/streams/{channelId}" + (query.Count > 0 ? "?" + string.Join("&", query) : string.Empty);
        using HttpResponseMessage response = replaces is null
            ? await client.PostAsync(path, content: null)
            : await client.PostAsJsonAsync(path, new { replaces });

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        using var doc = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        return (
            doc.RootElement.GetProperty("url").GetString()!,
            doc.RootElement.GetProperty("variant").GetString()!);
    }

    private static async Task<HttpResponseMessage> OpenTsAsync(HttpClient anon, string tsUrl)
    {
        var response = await anon.GetAsync(new Uri(tsUrl).PathAndQuery, HttpCompletionOption.ResponseHeadersRead);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        return response;
    }

    private static async Task<string> OpenHlsAsync(
        HttpClient client,
        HttpClient anon,
        int channelId,
        string? variant = null,
        string? replaces = null)
    {
        var (url, _) = await IssueStreamAsync(client, channelId, format: "hls", variant: variant, replaces: replaces);
        using var playlist = await anon.GetAsync(new Uri(url).AbsolutePath);
        Assert.Equal(HttpStatusCode.OK, playlist.StatusCode);
        return ExtractHlsToken(url);
    }

    private static async Task PostHlsAsync(HttpClient anon, string hlsToken, string action, HttpStatusCode expected)
    {
        using var response = await anon.PostAsync($"/livetv/hls/{hlsToken}/{action}", content: null);
        Assert.Equal(expected, response.StatusCode);
    }

    private static async Task AssertReplacesAsync(HttpClient client, string replaces, HttpStatusCode expected)
    {
        using var response = await client.PostAsJsonAsync("/livetv/api/v1/streams/101?format=hls", new { replaces });
        Assert.Equal(expected, response.StatusCode);
        if (expected == HttpStatusCode.BadRequest)
        {
            Assert.Equal(GatewayProblemCodes.ReplacesInvalid, await ReadProblemCodeAsync(response));
        }
    }

    private static string ExtractTsToken(string url) =>
        Path.GetFileNameWithoutExtension(new Uri(url).AbsolutePath);

    private static string ExtractHlsToken(string url) =>
        new Uri(url).AbsolutePath.Split('/')[^2];

    private static async Task<string?> ReadReasonAsync(HttpResponseMessage response)
    {
        using var doc = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        return doc.RootElement.GetProperty("reason").GetString();
    }

    private static async Task<string?> ReadProblemCodeAsync(HttpResponseMessage response)
    {
        using var doc = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        return doc.RootElement.GetProperty("code").GetString();
    }

    private static HttpResponseMessage PlaylistResponse() =>
        new(HttpStatusCode.OK)
        {
            Content = new StringContent(
                "#EXTM3U\n#EXT-X-VERSION:3\n#EXTINF:4.0,\n1.ts\n",
                Encoding.UTF8,
                "application/vnd.apple.mpegurl"),
        };

    private static async Task DrainAsync(HttpResponseMessage response)
    {
        await using var stream = await response.Content.ReadAsStreamAsync();
        var buffer = new byte[4096];
        while (await stream.ReadAsync(buffer) > 0)
        {
        }
    }

    private static async Task WaitUntilAsync(Func<bool> condition, TimeSpan timeout)
    {
        var deadline = DateTime.UtcNow + timeout;
        while (!condition())
        {
            if (DateTime.UtcNow >= deadline)
            {
                throw new TimeoutException($"Condition was not met within {timeout}.");
            }

            await Task.Delay(10);
        }
    }

    private static FakeChannelCatalog CreateCatalog(string backendId, params int[] channelIds)
    {
        var catalog = new FakeChannelCatalog();
        catalog.SetSnapshot(new ChannelCatalogSnapshot(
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
                null)).ToList()));
        return catalog;
    }

    private string WriteBackendsFile(params DispatcharrBackendConfig[] backends)
    {
        var path = Path.Combine(_tempDir, "backends.json");
        File.WriteAllText(path, JsonSerializer.Serialize(backends));
        return path;
    }

    private static string CreateTempDir()
    {
        var path = Path.Combine(Path.GetTempPath(), $"gw-pause-tests-{Guid.NewGuid():N}");
        Directory.CreateDirectory(path);
        return path;
    }

    private sealed class TestLocalPortStartupFilter : IStartupFilter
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

                    await forward();
                });

                next(app);
            };
    }

    private sealed class MutableTimeProvider(DateTimeOffset initialUtc) : TimeProvider
    {
        private readonly object _gate = new();
        private readonly List<FakeTimer> _timers = [];
        private DateTimeOffset _utcNow = initialUtc;

        public override DateTimeOffset GetUtcNow()
        {
            lock (_gate)
            {
                return _utcNow;
            }
        }

        public bool HasTimerAt(DateTimeOffset fireAtUtc)
        {
            lock (_gate)
            {
                return _timers.Any(t => !t.Disposed && t.NextFireUtc == fireAtUtc);
            }
        }

        public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period)
        {
            var timer = new FakeTimer(this, callback, state);
            timer.Change(dueTime, period);
            return timer;
        }

        public void Advance(TimeSpan delta)
        {
            List<(TimerCallback Callback, object? State)> due = [];
            lock (_gate)
            {
                _utcNow += delta;
                for (var i = _timers.Count - 1; i >= 0; i--)
                {
                    var timer = _timers[i];
                    if (timer.Disposed)
                    {
                        _timers.RemoveAt(i);
                        continue;
                    }

                    if (timer.NextFireUtc is { } next && next <= _utcNow)
                    {
                        due.Add((timer.Callback, timer.State));
                        timer.NextFireUtc = timer.Period is { } period && period > TimeSpan.Zero && period != Timeout.InfiniteTimeSpan
                            ? _utcNow + period
                            : null;
                    }
                }
            }

            foreach (var (callback, state) in due)
            {
                callback(state);
            }
        }

        private void Register(FakeTimer timer)
        {
            lock (_gate)
            {
                if (!_timers.Contains(timer))
                {
                    _timers.Add(timer);
                }
            }
        }

        private void Unregister(FakeTimer timer)
        {
            lock (_gate)
            {
                _timers.Remove(timer);
            }
        }

        private sealed class FakeTimer(MutableTimeProvider owner, TimerCallback callback, object? state) : ITimer
        {
            public TimerCallback Callback { get; } = callback;
            public object? State { get; } = state;
            public DateTimeOffset? NextFireUtc;
            public TimeSpan? Period;
            public bool Disposed;

            public bool Change(TimeSpan dueTime, TimeSpan period)
            {
                var fireImmediately = false;
                lock (owner._gate)
                {
                    if (Disposed)
                    {
                        return false;
                    }

                    Period = period;
                    if (dueTime == Timeout.InfiniteTimeSpan)
                    {
                        NextFireUtc = null;
                    }
                    else if (dueTime <= TimeSpan.Zero)
                    {
                        fireImmediately = true;
                        NextFireUtc = period > TimeSpan.Zero && period != Timeout.InfiniteTimeSpan
                            ? owner._utcNow + period
                            : null;
                        if (NextFireUtc is not null)
                        {
                            owner.Register(this);
                        }
                    }
                    else
                    {
                        NextFireUtc = owner._utcNow + dueTime;
                        owner.Register(this);
                    }
                }

                if (fireImmediately)
                {
                    Callback(State);
                }

                return true;
            }

            public void Dispose()
            {
                lock (owner._gate)
                {
                    Disposed = true;
                    NextFireUtc = null;
                }

                owner.Unregister(this);
            }

            public ValueTask DisposeAsync()
            {
                Dispose();
                return ValueTask.CompletedTask;
            }
        }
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
            var uid = int.TryParse(user.SiloUserId, out var parsed) ? parsed + 100 : 199;
            return Task.FromResult(new DispatcharrProvisionedAccount(
                uid,
                $"gw-{user.SiloUserId}",
                $"api-key-{user.SiloUserId}",
                $"xc-pass-{user.SiloUserId}"));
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

        public void SetSnapshot(ChannelCatalogSnapshot snapshot) => _snapshots[snapshot.BackendId] = snapshot;

        public ChannelCatalogSnapshot? GetSnapshot(string backendId) =>
            _snapshots.TryGetValue(backendId, out var s) ? s : null;

        public Task<ChannelCatalogSnapshot?> GetSnapshotAsync(string backendId, CancellationToken cancellationToken = default) =>
            Task.FromResult(GetSnapshot(backendId));

        public Task<CatalogRefreshResult> RefreshBackendAsync(string backendId, CancellationToken cancellationToken = default) =>
            Task.FromResult(new CatalogRefreshResult(false, GetSnapshot(backendId), null));
    }

    private sealed class StubUpstreamHandler(
        Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> responder) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            responder(request, cancellationToken);
    }

    /// <summary>Serves .ts streams that run until released or cancelled, and one HLS session per open.</summary>
    private sealed class PauseUpstream : HttpMessageHandler
    {
        private int _hlsSessions;
        private int _playlistFetches;

        public TaskCompletionSource ReleaseTs { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public Func<CancellationToken, Task<HttpResponseMessage>>? OnHlsOpen { get; set; }

        public int PlaylistFetches => Volatile.Read(ref _playlistFetches);

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var path = request.RequestUri!.AbsolutePath;
            if (path.StartsWith("/live/", StringComparison.Ordinal) && path.EndsWith(".ts", StringComparison.Ordinal))
            {
                return new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StreamContent(new WaitThenEndStream(ReleaseTs.Task, cancellationToken)),
                };
            }

            if (path.StartsWith("/live/", StringComparison.Ordinal))
            {
                if (OnHlsOpen is not null)
                {
                    return await OnHlsOpen(cancellationToken);
                }

                var redirect = new HttpResponseMessage(HttpStatusCode.Found);
                redirect.Headers.Location = new Uri(
                    $"/proxy/hls/up-{Interlocked.Increment(ref _hlsSessions)}/index.m3u8",
                    UriKind.Relative);
                return redirect;
            }

            Interlocked.Increment(ref _playlistFetches);
            return PlaylistResponse();
        }
    }

    private sealed class FaultingStreamAccountDirectory(IStreamAccountDirectory inner) : IStreamAccountDirectory
    {
        private Exception? _fault;

        public Exception? Fault
        {
            get => Volatile.Read(ref _fault);
            set => Volatile.Write(ref _fault, value);
        }

        public Task<StreamAccount?> FindAsync(string siloUserId, CancellationToken cancellationToken = default) =>
            Fault is { } fault ? Task.FromException<StreamAccount?>(fault) : inner.FindAsync(siloUserId, cancellationToken);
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
}
