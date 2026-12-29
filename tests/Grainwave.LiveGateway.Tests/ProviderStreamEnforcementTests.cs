// SPDX-License-Identifier: AGPL-3.0-or-later
using System.Collections.Concurrent;
using System.Collections.Immutable;
using System.Net;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using Dapper;
using Grainwave.LiveGateway.Auth;
using Grainwave.LiveGateway.Backends;
using Grainwave.LiveGateway.Catalog;
using Grainwave.LiveGateway.Configuration;
using Grainwave.LiveGateway.Hosting;
using Grainwave.LiveGateway.Providers;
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
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;

namespace Grainwave.LiveGateway.Tests;

/// <summary>
/// Step 4 provider-list enforcement for live streaming: issue-time fresh resolution,
/// upstream copy routing on .ts and HLS opens, re-resolution on reconnect and idle-evicted
/// HLS re-open, limited-user hand-over, registration channel tracking, and post-refresh
/// provider stream sweep across active, paused and unslotted registrations.
/// </summary>
public sealed class ProviderStreamEnforcementTests : IDisposable
{
    private const int PublicPort = 18996;
    private const int AdminPort = 18997;

    private const string AdminToken = "synthetic-admin-token";
    private const string AliceToken = "synthetic-alice-token";
    private const string BobToken = "synthetic-bob-token";
    private const string CharlieToken = "synthetic-charlie-token";

    private const string BackendBaseUrl = "http://127.0.0.1:19191";

    private static readonly SiloAccount AdminAccount = new("7", "root", "admin", null);
    private static readonly SiloAccount AliceAccount = new("42", "alice", "user", null);
    private static readonly SiloAccount BobAccount = new("43", "bob", "user", null);
    private static readonly SiloAccount CharlieAccount = new("44", "charlie", "user", null);

    private static readonly IReadOnlyList<DispatcharrProviderConfig> AlphaProviders =
    [
        new("xtream", "Xtream Live", [2]),
        new("primehub-backup", "PrimeHub Backup", [3]),
        new("bluefire", "BlueFire", [4]),
    ];

    private static readonly ProviderList BluefireOnly = ProviderList.Create(["bluefire"]);
    private static readonly ProviderList BluefireThenXtream = ProviderList.Create(["bluefire", "xtream"]);
    private static readonly ProviderList XtreamOnly = ProviderList.Create(["xtream"]);

    private readonly string _tempDir = CreateTempDir();
    private readonly string _alphaKeyFile;
    private readonly string _signingKeyFile;
    private readonly string _backendsFile;

    public ProviderStreamEnforcementTests()
    {
        _alphaKeyFile = Path.Combine(_tempDir, "alpha-admin.key");
        File.WriteAllText(_alphaKeyFile, "synthetic-alpha-admin-key-step4\n");
        _signingKeyFile = Path.Combine(_tempDir, "stream-signing.key");
        _backendsFile = WriteBackendsFile(new DispatcharrBackendConfig(
            "alpha",
            "Alpha",
            BackendBaseUrl,
            _alphaKeyFile,
            ChannelProfileId: 1,
            OutputProfiles: new Dictionary<string, int>
            {
                [StreamVariants.P720At60] = 3,
                [StreamVariants.Aac] = 2,
            },
            LivePause: true,
            Providers: AlphaProviders));
    }

    [Fact]
    public async Task TsAndHlsOpen_UseCopyIdUpstream_WhileTokensAndResponsesKeepSourceId()
    {
        var clock = new MutableTimeProvider(new DateTimeOffset(2026, 12, 28, 12, 0, 0, TimeSpan.Zero));
        var catalog = CreateCatalog("alpha", 101);
        var resolver = new StubProviderChannelResolver((_, _, channelId) =>
            channelId == 101
                ? ProviderChannelResolution.Copy(9001, "20")
                : ProviderChannelResolution.Denied);

        var seenUpstreamPaths = new ConcurrentQueue<string>();
        var upstream = new StubUpstreamHandler((req, _) =>
        {
            var path = req.RequestUri!.AbsolutePath;
            seenUpstreamPaths.Enqueue(path);

            if (path.EndsWith("/9001.ts", StringComparison.Ordinal))
            {
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new ByteArrayContent([0x47, 0x40, 0x00, 0x10]),
                });
            }

            if (path.EndsWith("/9001.m3u8", StringComparison.Ordinal))
            {
                var redirect = new HttpResponseMessage(HttpStatusCode.Found);
                redirect.Headers.Location = new Uri("/proxy/hls/up-copy-1/index.m3u8", UriKind.Relative);
                return Task.FromResult(redirect);
            }

            if (path == "/proxy/hls/up-copy-1/index.m3u8")
            {
                return Task.FromResult(PlaylistResponse());
            }

            if (path == "/proxy/hls/up-copy-1/1.ts")
            {
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new ByteArrayContent([0x47, 0x40, 0x00, 0x11]),
                });
            }

            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.NotFound));
        });

        using var factory = CreateFactory(clock: clock, catalog: catalog, upstream: upstream, providerResolver: resolver);
        await EnableUserAsync(factory, "42", "alice", "alpha", streamLimit: 2);
        await SetUserProviderListAsync(factory, "42", BluefireOnly);

        using var alice = CreateClientForPort(factory, PublicPort, AliceToken);
        using var anon = CreateClientForPort(factory, PublicPort, token: null);
        var codec = factory.Services.GetRequiredService<StreamTokenCodec>();

        // 1) .ts stream: token keeps source 101, upstream opens copy 9001.
        var (tsUrl, _) = await IssueStreamAsync(alice, 101);
        var tsToken = ExtractTsToken(tsUrl);
        var tsClaims = codec.Validate(tsToken, clock.GetUtcNow().ToUnixTimeSeconds()).Token!;
        Assert.Equal(101, tsClaims.ChannelId);

        using (var tsRes = await anon.GetAsync(new Uri(tsUrl).PathAndQuery))
        {
            Assert.Equal(HttpStatusCode.OK, tsRes.StatusCode);
            var bytes = await tsRes.Content.ReadAsByteArrayAsync();
            Assert.Equal([0x47, 0x40, 0x00, 0x10], bytes);
        }

        // 2) HLS stream: token keeps source 101, upstream opens copy 9001.
        var (hlsUrl, _) = await IssueStreamAsync(alice, 101, format: "hls");
        var hlsToken = ExtractHlsToken(hlsUrl);
        var hlsClaims = codec.Validate(hlsToken, clock.GetUtcNow().ToUnixTimeSeconds()).Token!;
        Assert.Equal(101, hlsClaims.ChannelId);

        using (var playlistRes = await anon.GetAsync(new Uri(hlsUrl).PathAndQuery))
        {
            Assert.Equal(HttpStatusCode.OK, playlistRes.StatusCode);
        }

        using (var segRes = await anon.GetAsync($"/livetv/hls/{hlsToken}/1.ts"))
        {
            Assert.Equal(HttpStatusCode.OK, segRes.StatusCode);
        }

        var paths = seenUpstreamPaths.ToArray();
        Assert.Contains(paths, p => p.EndsWith("/9001.ts", StringComparison.Ordinal));
        Assert.Contains(paths, p => p.EndsWith("/9001.m3u8", StringComparison.Ordinal));
        Assert.DoesNotContain(paths, p => p.EndsWith("/101.ts", StringComparison.Ordinal));
        Assert.DoesNotContain(paths, p => p.EndsWith("/101.m3u8", StringComparison.Ordinal));

        // Fresh resolution was used at issue AND at each upstream open (4 fresh calls, 0 snapshot calls).
        Assert.Equal(4, resolver.FreshCalls.Count);
        Assert.Empty(resolver.SnapshotCalls);
    }

    [Fact]
    public async Task IssueStream_DeniedMatchesUnknownChannel_AndTemporarilyUnavailableReturns503CatalogUnavailable()
    {
        var clock = new MutableTimeProvider(new DateTimeOffset(2026, 12, 28, 12, 0, 0, TimeSpan.Zero));
        var catalog = CreateCatalog("alpha", 101, 102);
        var resolver = new StubProviderChannelResolver((_, _, channelId) => channelId switch
        {
            101 => ProviderChannelResolution.Denied,
            102 => ProviderChannelResolution.TemporarilyUnavailable,
            _ => ProviderChannelResolution.Denied,
        });

        using var factory = CreateFactory(clock: clock, catalog: catalog, providerResolver: resolver);
        await EnableUserAsync(factory, "42", "alice", "alpha", streamLimit: 2);
        await SetUserProviderListAsync(factory, "42", BluefireOnly);

        using var alice = CreateClientForPort(factory, PublicPort, AliceToken);

        foreach (var suffix in new[] { "", "?format=hls" })
        {
            using var unknown = await alice.PostAsync($"/livetv/api/v1/streams/999{suffix}", content: null);
            using var denied = await alice.PostAsync($"/livetv/api/v1/streams/101{suffix}", content: null);
            Assert.Equal(HttpStatusCode.NotFound, unknown.StatusCode);
            Assert.Equal(HttpStatusCode.NotFound, denied.StatusCode);
            Assert.Equal(
                await unknown.Content.ReadAsStringAsync(),
                await denied.Content.ReadAsStringAsync());

            using var unavailable = await alice.PostAsync($"/livetv/api/v1/streams/102{suffix}", content: null);
            Assert.Equal(HttpStatusCode.ServiceUnavailable, unavailable.StatusCode);
            Assert.Equal(GatewayProblemCodes.CatalogUnavailable, await ReadProblemCodeAsync(unavailable));
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task OpenAfterIssue_ListChangeOrNewDisallowedStream_ReleasesRegistrationAndNeverOpensUpstream(bool useHls)
    {
        var clock = new MutableTimeProvider(new DateTimeOffset(2026, 12, 28, 12, 0, 0, TimeSpan.Zero));
        var catalog = CreateCatalog("alpha", 101);
        var allowChannel101 = true;

        var resolver = new StubProviderChannelResolver((_, list, channelId) =>
        {
            if (channelId != 101)
            {
                return ProviderChannelResolution.Denied;
            }

            if (list == BluefireOnly && allowChannel101)
            {
                return ProviderChannelResolution.Source(101);
            }

            return ProviderChannelResolution.Denied;
        });

        var upstreamCalls = 0;
        var upstream = new StubUpstreamHandler((_, _) =>
        {
            Interlocked.Increment(ref upstreamCalls);
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK));
        });

        using var factory = CreateFactory(clock: clock, catalog: catalog, upstream: upstream, providerResolver: resolver);
        await EnableUserAsync(factory, "42", "alice", "alpha", streamLimit: 1);
        await SetUserProviderListAsync(factory, "42", BluefireOnly);

        using var alice = CreateClientForPort(factory, PublicPort, AliceToken);
        using var anon = CreateClientForPort(factory, PublicPort, token: null);
        var registry = factory.Services.GetRequiredService<ActiveStreamRegistry>();

        // Issue two tokens while channel 101 is allowed for BluefireOnly.
        var (url1, _) = await IssueStreamAsync(alice, 101, format: useHls ? "hls" : null);
        var (url2, _) = await IssueStreamAsync(alice, 101, format: useHls ? "hls" : null);

        // Case A: Source channel gains a disallowed stream between issue and open -> 503 backend_unavailable, slot released.
        allowChannel101 = false;
        using (var res = await anon.GetAsync(new Uri(url1).PathAndQuery))
        {
            Assert.Equal(HttpStatusCode.ServiceUnavailable, res.StatusCode);
            Assert.Equal(StreamRelayError.BackendUnavailable, await ReadRelayReasonAsync(res));
        }

        Assert.Equal(0, registry.ActiveCount);
        Assert.Equal(0, upstreamCalls);

        // Case B: User's provider list changed (without epoch bump) between issue and open -> re-resolved with new list -> 503.
        allowChannel101 = true;
        await UpdateUserProviderListDirectlyWithoutEpochBumpAsync(factory, "42", XtreamOnly);

        using (var res = await anon.GetAsync(new Uri(url2).PathAndQuery))
        {
            Assert.Equal(HttpStatusCode.ServiceUnavailable, res.StatusCode);
            Assert.Equal(StreamRelayError.BackendUnavailable, await ReadRelayReasonAsync(res));
        }

        Assert.Equal(0, registry.ActiveCount);
        Assert.Equal(0, upstreamCalls);

        // Case C: Epoch bumped (standard list change) -> existing 401 check refuses before resolver runs.
        var resolverCallsBefore = resolver.FreshCalls.Count;
        await SetUserProviderListAsync(factory, "42", BluefireOnly);
        using (var res = await anon.GetAsync(new Uri(url1).PathAndQuery))
        {
            Assert.Equal(HttpStatusCode.Unauthorized, res.StatusCode);
            Assert.Equal(SiloAuthFailureCodes.InvalidCredential, await ReadProblemCodeAsync(res));
        }

        Assert.Equal(resolverCallsBefore, resolver.FreshCalls.Count);
        Assert.Equal(0, registry.ActiveCount);
        Assert.Equal(0, upstreamCalls);
    }

    [Fact]
    public async Task IdleEvictedHlsToken_ReopenIsReResolved_UsesNewCopyOrRefusesWhenDisallowed()
    {
        var clock = new MutableTimeProvider(new DateTimeOffset(2026, 12, 28, 12, 0, 0, TimeSpan.Zero));
        var catalog = CreateCatalog("alpha", 101);
        var currentResolution = ProviderChannelResolution.Source(101);
        var resolver = new StubProviderChannelResolver((_, _, channelId) =>
            channelId == 101 ? currentResolution : ProviderChannelResolution.Denied);

        var openCounter = 0;
        var seenOpenPaths = new ConcurrentQueue<string>();
        var upstream = new StubUpstreamHandler((req, _) =>
        {
            var path = req.RequestUri!.AbsolutePath;
            if (path.EndsWith(".m3u8", StringComparison.Ordinal) && path.Contains("/live/", StringComparison.Ordinal))
            {
                seenOpenPaths.Enqueue(path);
                var id = Interlocked.Increment(ref openCounter);
                var redirect = new HttpResponseMessage(HttpStatusCode.Found);
                redirect.Headers.Location = new Uri($"/proxy/hls/up-idle-{id}/index.m3u8", UriKind.Relative);
                return Task.FromResult(redirect);
            }

            if (path.StartsWith("/proxy/hls/up-idle-", StringComparison.Ordinal))
            {
                return Task.FromResult(PlaylistResponse());
            }

            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.NotFound));
        });

        using var factory = CreateFactory(clock: clock, catalog: catalog, upstream: upstream, providerResolver: resolver);
        await EnableUserAsync(factory, "42", "alice", "alpha", streamLimit: 1);
        await SetUserProviderListAsync(factory, "42", BluefireOnly);

        using var alice = CreateClientForPort(factory, PublicPort, AliceToken);
        using var anon = CreateClientForPort(factory, PublicPort, token: null);
        var registry = factory.Services.GetRequiredService<ActiveStreamRegistry>();
        var hlsRelay = factory.Services.GetRequiredService<HlsRelay>();

        var (hlsUrl, _) = await IssueStreamAsync(alice, 101, format: "hls");
        var playlistPath = new Uri(hlsUrl).PathAndQuery;

        // First open resolves to source 101.
        using (var first = await anon.GetAsync(playlistPath))
        {
            Assert.Equal(HttpStatusCode.OK, first.StatusCode);
        }

        Assert.Equal(1, registry.ActiveCount);
        Assert.Equal(1, hlsRelay.SessionCount);

        // Idle eviction removes session without marking token permanently ended.
        clock.Advance(TimeSpan.FromSeconds(HlsRelay.IdleSeconds + 15));
        hlsRelay.Sweep();
        Assert.Equal(0, registry.ActiveCount);
        Assert.Equal(0, hlsRelay.SessionCount);

        // Source now resolves to copy 9001; re-opening the same 8h token must open copy 9001.
        currentResolution = ProviderChannelResolution.Copy(9001, "20");
        using (var reopened = await anon.GetAsync(playlistPath))
        {
            Assert.Equal(HttpStatusCode.OK, reopened.StatusCode);
        }

        Assert.Equal(1, registry.ActiveCount);

        // Idle eviction again, then channel becomes Denied -> re-open refused with 503 and no upstream call.
        clock.Advance(TimeSpan.FromSeconds(HlsRelay.IdleSeconds + 15));
        hlsRelay.Sweep();
        Assert.Equal(0, registry.ActiveCount);

        currentResolution = ProviderChannelResolution.Denied;
        using (var refused = await anon.GetAsync(playlistPath))
        {
            Assert.Equal(HttpStatusCode.ServiceUnavailable, refused.StatusCode);
            Assert.Equal(StreamRelayError.BackendUnavailable, await ReadRelayReasonAsync(refused));
        }

        Assert.Equal(0, registry.ActiveCount);
        Assert.Equal(0, hlsRelay.SessionCount);

        var opened = seenOpenPaths.ToArray();
        Assert.Equal(2, opened.Length);
        Assert.EndsWith("/101.m3u8", opened[0], StringComparison.Ordinal);
        Assert.EndsWith("/9001.m3u8", opened[1], StringComparison.Ordinal);
    }

    [Fact]
    public async Task Handover_TsToHls_ForLimitedUser_ComparesSourceIdAndOpensCopyUpstream()
    {
        var clock = new MutableTimeProvider(new DateTimeOffset(2026, 12, 28, 12, 0, 0, TimeSpan.Zero));
        var catalog = CreateCatalog("alpha", 101);
        var resolver = new StubProviderChannelResolver((_, _, channelId) =>
            channelId == 101
                ? ProviderChannelResolution.Copy(9001, "20")
                : ProviderChannelResolution.Denied);

        var tsStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseTs = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var seenUpstreamPaths = new ConcurrentQueue<string>();

        var upstream = new StubUpstreamHandler((req, ct) =>
        {
            var path = req.RequestUri!.AbsolutePath;
            seenUpstreamPaths.Enqueue(path);

            if (path.EndsWith("/9001.ts", StringComparison.Ordinal))
            {
                tsStarted.TrySetResult();
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StreamContent(new WaitThenEndStream(releaseTs.Task, ct)),
                });
            }

            if (path.EndsWith("/9001.m3u8", StringComparison.Ordinal))
            {
                var redirect = new HttpResponseMessage(HttpStatusCode.Found);
                redirect.Headers.Location = new Uri("/proxy/hls/up-handover-copy/index.m3u8", UriKind.Relative);
                return Task.FromResult(redirect);
            }

            if (path == "/proxy/hls/up-handover-copy/index.m3u8")
            {
                return Task.FromResult(PlaylistResponse());
            }

            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.NotFound));
        });

        using var factory = CreateFactory(clock: clock, catalog: catalog, upstream: upstream, providerResolver: resolver);
        await EnableUserAsync(factory, "42", "alice", "alpha", streamLimit: 1);
        await SetUserProviderListAsync(factory, "42", BluefireOnly);

        using var alice = CreateClientForPort(factory, PublicPort, AliceToken);
        using var anon = CreateClientForPort(factory, PublicPort, token: null);
        var registry = factory.Services.GetRequiredService<ActiveStreamRegistry>();

        var (tsUrl, _) = await IssueStreamAsync(alice, 101);
        var tsToken = ExtractTsToken(tsUrl);

        using var tsResponse = await anon.GetAsync(new Uri(tsUrl).PathAndQuery, HttpCompletionOption.ResponseHeadersRead);
        Assert.Equal(HttpStatusCode.OK, tsResponse.StatusCode);
        await tsStarted.Task.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal(1, registry.ActiveCount);

        // Issue HLS with replaces using source id 101.
        var (hlsUrl, _) = await IssueStreamAsync(alice, 101, format: "hls", replaces: tsToken);
        var hlsToken = ExtractHlsToken(hlsUrl);

        using (var playlist = await anon.GetAsync(new Uri(hlsUrl).PathAndQuery))
        {
            Assert.Equal(HttpStatusCode.OK, playlist.StatusCode);
        }

        Assert.Equal(1, registry.ActiveCount);
        Assert.Equal(1, registry.ActiveCountForUser("42"));

        releaseTs.TrySetResult();
        await DrainAsync(tsResponse);
        Assert.Equal(1, registry.ActiveCount);

        using (var del = await anon.DeleteAsync($"/livetv/hls/{hlsToken}"))
        {
            Assert.Equal(HttpStatusCode.NoContent, del.StatusCode);
        }

        Assert.Equal(0, registry.ActiveCount);
        var paths = seenUpstreamPaths.ToArray();
        Assert.Contains(paths, p => p.EndsWith("/9001.ts", StringComparison.Ordinal));
        Assert.Contains(paths, p => p.EndsWith("/9001.m3u8", StringComparison.Ordinal));
        Assert.DoesNotContain(paths, p => p.EndsWith("/101.ts", StringComparison.Ordinal));
        Assert.DoesNotContain(paths, p => p.EndsWith("/101.m3u8", StringComparison.Ordinal));
    }

    [Fact]
    public async Task Sweep_CancelsActiveTs_ActiveHls_PausedHls_AndUnslottedHandoverTs_WhenSourceGainsDisallowedProvider()
    {
        var clock = new MutableTimeProvider(new DateTimeOffset(2026, 12, 28, 12, 0, 0, TimeSpan.Zero));
        var catalog = CreateCatalog("alpha", 101);

        var dispatcharr = new FakeProviderDispatcharrClient();
        dispatcharr.SetIndexChannels(ChannelDto(101, 101, (20, 4)));
        dispatcharr.SetSingleChannel(101, ChannelDto(101, 101, (20, 4)));

        var activeTsStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var handoverTsStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var keepOpen = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var tsOpenCount = 0;
        var hlsOpenCount = 0;

        var upstream = new StubUpstreamHandler((req, ct) =>
        {
            var path = req.RequestUri!.AbsolutePath;
            if (path.EndsWith("/101.ts", StringComparison.Ordinal))
            {
                var n = Interlocked.Increment(ref tsOpenCount);
                if (n == 1)
                {
                    activeTsStarted.TrySetResult();
                }
                else if (n == 2)
                {
                    handoverTsStarted.TrySetResult();
                }

                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StreamContent(new WaitThenEndStream(keepOpen.Task, ct)),
                });
            }

            if (path.EndsWith("/101.m3u8", StringComparison.Ordinal) || path.EndsWith("/9001.m3u8", StringComparison.Ordinal))
            {
                var n = Interlocked.Increment(ref hlsOpenCount);
                var redirect = new HttpResponseMessage(HttpStatusCode.Found);
                redirect.Headers.Location = new Uri($"/proxy/hls/up-sweep-{n}/index.m3u8", UriKind.Relative);
                return Task.FromResult(redirect);
            }

            if (path.StartsWith("/proxy/hls/up-sweep-", StringComparison.Ordinal))
            {
                return Task.FromResult(PlaylistResponse());
            }

            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.NotFound));
        });

        using var factory = CreateFactory(
            clock: clock,
            catalog: catalog,
            upstream: upstream,
            dispatcharrClient: dispatcharr);

        await EnableUserAsync(factory, "42", "alice", "alpha", streamLimit: 4);
        await SetUserProviderListAsync(factory, "42", BluefireOnly);

        var streamIndex = factory.Services.GetRequiredService<IChannelStreamIndex>();
        var sweepService = factory.Services.GetRequiredService<ProviderStreamSweepService>();
        var registry = factory.Services.GetRequiredService<ActiveStreamRegistry>();
        var hlsRelay = factory.Services.GetRequiredService<HlsRelay>();

        using var alice = CreateClientForPort(factory, PublicPort, AliceToken);
        using var anon = CreateClientForPort(factory, PublicPort, token: null);

        // Initial index refresh: channel 101 is clean (only bluefire acct 4).
        var initialRefresh = await streamIndex.RefreshBackendAsync("alpha");
        Assert.True(initialRefresh.Succeeded);
        await sweepService.WaitUntilIdleAsync();

        // 1) Active .ts stream on source 101.
        var (activeTsUrl, _) = await IssueStreamAsync(alice, 101);
        using var activeTsRes = await anon.GetAsync(new Uri(activeTsUrl).PathAndQuery, HttpCompletionOption.ResponseHeadersRead);
        Assert.Equal(HttpStatusCode.OK, activeTsRes.StatusCode);
        await activeTsStarted.Task.WaitAsync(TimeSpan.FromSeconds(5));
        var activeTsDrain = DrainAsync(activeTsRes);

        // 2) Active (unpaused) HLS session on source 101.
        var (activeHlsUrl, _) = await IssueStreamAsync(alice, 101, format: "hls");
        var activeHlsToken = ExtractHlsToken(activeHlsUrl);
        using (var res = await anon.GetAsync(new Uri(activeHlsUrl).PathAndQuery))
        {
            Assert.Equal(HttpStatusCode.OK, res.StatusCode);
        }

        // 3) Paused HLS session on source 101 (advance 1s so the signed token is distinct).
        clock.Advance(TimeSpan.FromSeconds(1));
        var (pausedHlsUrl, _) = await IssueStreamAsync(alice, 101, format: "hls");
        var pausedHlsToken = ExtractHlsToken(pausedHlsUrl);
        Assert.NotEqual(activeHlsToken, pausedHlsToken);
        using (var res = await anon.GetAsync(new Uri(pausedHlsUrl).PathAndQuery))
        {
            Assert.Equal(HttpStatusCode.OK, res.StatusCode);
        }

        using (var pauseRes = await anon.PostAsync($"/livetv/hls/{pausedHlsToken}/pause", content: null))
        {
            Assert.Equal(HttpStatusCode.NoContent, pauseRes.StatusCode);
        }

        var nextKeepaliveAt = clock.GetUtcNow() + TimeSpan.FromSeconds(HlsRelay.PauseKeepaliveIntervalSeconds);
        Assert.True(clock.HasTimerAt(nextKeepaliveAt));

        // 4) Unslotted .ts stream on source 101 during hand-over grace, replaced by an HLS session on COPY 9001.
        clock.Advance(TimeSpan.FromSeconds(1));
        var (handoverTsUrl, _) = await IssueStreamAsync(alice, 101);
        var handoverTsToken = ExtractTsToken(handoverTsUrl);
        using var handoverTsRes = await anon.GetAsync(new Uri(handoverTsUrl).PathAndQuery, HttpCompletionOption.ResponseHeadersRead);
        Assert.Equal(HttpStatusCode.OK, handoverTsRes.StatusCode);
        await handoverTsStarted.Task.WaitAsync(TimeSpan.FromSeconds(5));
        var handoverTsDrain = DrainAsync(handoverTsRes);

        // Before the hand-over HLS opens, register an active copy 9001 for stream_key "20" and add disallowed acct 2
        // to Dispatcharr's single-channel response so the hand-over HLS opens on copy 9001 while handoverTs stays on source 101.
        await InsertProviderCopyAsync(factory, "alpha", 101, "20", 9001, ProviderCopyStates.Active);
        dispatcharr.SetSingleChannel(101, ChannelDto(101, 101, (20, 4), (21, 2)));

        var (handoverHlsUrl, _) = await IssueStreamAsync(alice, 101, format: "hls", replaces: handoverTsToken);
        var handoverHlsToken = ExtractHlsToken(handoverHlsUrl);
        using (var res = await anon.GetAsync(new Uri(handoverHlsUrl).PathAndQuery))
        {
            Assert.Equal(HttpStatusCode.OK, res.StatusCode);
        }

        // All 4 slots are active; handoverTs is now unslotted in _unslottedByUser on source 101.
        Assert.Equal(4, registry.ActiveCount);

        // Now refresh the stream index with channel 101 having disallowed acct 2 -> triggers ProviderStreamSweepService!
        dispatcharr.SetIndexChannels(ChannelDto(101, 101, (20, 4), (21, 2)));
        var refresh = await streamIndex.RefreshBackendAsync("alpha");
        Assert.True(refresh.Succeeded);
        await sweepService.WaitUntilIdleAsync();

        // Both source .ts streams (active + unslotted during hand-over) must terminate promptly!
        await Task.WhenAll(activeTsDrain, handoverTsDrain).WaitAsync(TimeSpan.FromSeconds(5));

        // Active HLS and paused HLS on source 101 are ended FOR GOOD (404 on playlist, segment, resume),
        // keepalive timer is gone, while the copy HLS session (9001) stays alive and playable!
        Assert.Equal(1, registry.ActiveCount);
        Assert.Equal(1, hlsRelay.SessionCount);
        Assert.False(clock.HasTimerAt(nextKeepaliveAt));

        using (var res = await anon.GetAsync($"/livetv/hls/{activeHlsToken}/index.m3u8"))
        {
            Assert.Equal(HttpStatusCode.NotFound, res.StatusCode);
        }

        using (var res = await anon.GetAsync($"/livetv/hls/{activeHlsToken}/1.ts"))
        {
            Assert.Equal(HttpStatusCode.NotFound, res.StatusCode);
        }

        using (var res = await anon.GetAsync($"/livetv/hls/{pausedHlsToken}/index.m3u8"))
        {
            Assert.Equal(HttpStatusCode.NotFound, res.StatusCode);
        }

        using (var res = await anon.PostAsync($"/livetv/hls/{pausedHlsToken}/resume", content: null))
        {
            Assert.Equal(HttpStatusCode.NotFound, res.StatusCode);
        }

        // The safe copy HLS session is untouched!
        using (var res = await anon.GetAsync($"/livetv/hls/{handoverHlsToken}/index.m3u8"))
        {
            Assert.Equal(HttpStatusCode.OK, res.StatusCode);
        }

        keepOpen.TrySetResult();
    }

    [Fact]
    public async Task Sweep_CancelsSourceStreamThatBecomesTeamarr7xxx_AndLeavesCopiesReordersUnlimitedAndUnavailableAlone()
    {
        var clock = new MutableTimeProvider(new DateTimeOffset(2026, 12, 28, 12, 0, 0, TimeSpan.Zero));
        var backend = new DispatcharrBackendConfig(
            "alpha",
            "Alpha",
            BackendBaseUrl,
            _alphaKeyFile,
            ChannelProfileId: 1,
            Providers: AlphaProviders);
        var backends = new StubBackendRegistry(backend);

        var streamIndex = new ManualStreamIndex();
        var dispatcharr = new FakeProviderDispatcharrClient();
        var userStore = new CountingUserStore
        {
            ["alice"] = new LiveTvUser("alice", "alice", true, "alpha", 10, EffectiveProviderList: BluefireThenXtream),
            ["bob"] = new LiveTvUser("bob", "bob", true, "alpha", 10, EffectiveProviderList: null),
            ["charlie"] = new LiveTvUser("charlie", "charlie", true, "alpha", 10, EffectiveProviderList: BluefireThenXtream),
        };
        var registry = new ActiveStreamRegistry(maxStreams: 20);
        var logger = new CapturingLogger<ProviderStreamSweepService>();

        var sweep = new ProviderStreamSweepService(
            streamIndex,
            backends,
            dispatcharr,
            userStore,
            logger,
            registry);

        // Register streams:
        // 1. Alice on source 101 -> will become Teamarr 7042 (still only allowed acct 4) -> MUST CANCEL.
        var aliceTeamarr = registry.TryRegister("alice", 10).Registration!;
        registry.SetResolvedChannel(aliceTeamarr, "alpha", 101, 101);

        // 2. Alice on COPY 9002 for source 102 -> source 102 gains disallowed acct 3 -> MUST STAY ALIVE.
        var aliceCopy = registry.TryRegister("alice", 10).Registration!;
        registry.SetResolvedChannel(aliceCopy, "alpha", 102, 9002);

        // 3. Alice on source 103 -> reordered + gained another allowed stream (acct 2 + acct 4) -> MUST STAY ALIVE.
        var aliceReordered = registry.TryRegister("alice", 10).Registration!;
        registry.SetResolvedChannel(aliceReordered, "alpha", 103, 103);

        // 4. Alice on source 104 -> missing from snapshot, fresh read fails -> MUST STAY ALIVE and log warning.
        var aliceUnavailable = registry.TryRegister("alice", 10).Registration!;
        registry.SetResolvedChannel(aliceUnavailable, "alpha", 104, 104);

        // 5. Alice on source 105 -> missing from snapshot, fresh read shows disallowed acct 3 -> MUST CANCEL.
        var aliceMissingNowDisallowed = registry.TryRegister("alice", 10).Registration!;
        registry.SetResolvedChannel(aliceMissingNowDisallowed, "alpha", 105, 105);

        // 6. Bob (unlimited) on source 102 (has disallowed acct 3) -> MUST STAY ALIVE.
        var bobUnlimited = registry.TryRegister("bob", 10).Registration!;
        registry.SetResolvedChannel(bobUnlimited, "alpha", 102, 102);

        // 7. Charlie starts limited on clean source 102; after an initial sweep, his list is removed -> MUST STAY ALIVE.
        var charlieCleared = registry.TryRegister("charlie", 10).Registration!;
        registry.SetResolvedChannel(charlieCleared, "alpha", 102, 102);

        // 8. DVR registration -> Resolved channel fields must stay null even if SetResolvedChannel is called.
        var dvrReg = registry.TryRegister("alice", 10, dispatcharrRecordingId: 55).Registration!;
        registry.SetResolvedChannel(dvrReg, "alpha", 101, 101);
        Assert.Null(dvrReg.BackendId);
        Assert.Null(dvrReg.SourceChannelId);
        Assert.Null(dvrReg.UpstreamChannelId);
        Assert.Equal("alpha", aliceCopy.BackendId);
        Assert.Equal(102, aliceCopy.SourceChannelId);
        Assert.Equal(9002, aliceCopy.UpstreamChannelId);

        // First sweep with clean channels while Charlie still has a list -> nothing cancelled.
        streamIndex.Snapshot = ChannelStreamIndexSnapshot.Create(
            "alpha",
            version: 1,
            clock.GetUtcNow(),
            new Dictionary<int, ChannelStreamsEntry>
            {
                [101] = new(101, 101, [new(11, 4)]),
                [102] = new(102, 102, [new(12, 4)]),
                [103] = new(103, 103, [new(14, 4)]),
                [104] = new(104, 104, [new(18, 4)]),
                [105] = new(105, 105, [new(16, 4)]),
            });
        Assert.Equal(0, await sweep.SweepBackendAsync("alpha"));
        Assert.Equal(1, userStore.CallCount("charlie"));

        // Remove Charlie's list before channel 102 gains disallowed acct 3.
        userStore["charlie"] = userStore["charlie"] with { EffectiveProviderList = null };

        streamIndex.Snapshot = ChannelStreamIndexSnapshot.Create(
            "alpha",
            version: 2,
            clock.GetUtcNow(),
            new Dictionary<int, ChannelStreamsEntry>
            {
                [101] = new(101, 7042, [new(11, 4)]),
                [102] = new(102, 102, [new(12, 4), new(13, 3)]),
                [103] = new(103, 103, [new(14, 2), new(15, 4)]),
            });

        dispatcharr.SetSingleChannelException(104, new DispatcharrClientException("Dispatcharr timeout", HttpStatusCode.BadGateway));
        dispatcharr.SetSingleChannel(105, ChannelDto(105, 105, (16, 4), (17, 3)));

        var aliceCallsBefore = userStore.CallCount("alice");
        var bobCallsBefore = userStore.CallCount("bob");
        var charlieCallsBefore = userStore.CallCount("charlie");

        var cancelled = await sweep.SweepBackendAsync("alpha");
        Assert.Equal(2, cancelled);

        Assert.True(aliceTeamarr.IsCancellationRequested);
        Assert.True(aliceMissingNowDisallowed.IsCancellationRequested);

        Assert.False(aliceCopy.IsCancellationRequested);
        Assert.False(aliceReordered.IsCancellationRequested);
        Assert.False(aliceUnavailable.IsCancellationRequested);
        Assert.False(bobUnlimited.IsCancellationRequested);
        Assert.False(charlieCleared.IsCancellationRequested);
        Assert.False(dvrReg.IsCancellationRequested);

        // Each user's list was read exactly ONCE per sweep despite Alice having 4 source candidates.
        Assert.Equal(aliceCallsBefore + 1, userStore.CallCount("alice"));
        Assert.Equal(bobCallsBefore + 1, userStore.CallCount("bob"));
        Assert.Equal(charlieCallsBefore + 1, userStore.CallCount("charlie"));

        // Unavailable fresh read was logged at Warning level.
        Assert.Contains(logger.Entries, e => e.Level == LogLevel.Warning && e.Message.Contains("104", StringComparison.Ordinal));

        await aliceTeamarr.DisposeAsync();
        await aliceCopy.DisposeAsync();
        await aliceReordered.DisposeAsync();
        await aliceUnavailable.DisposeAsync();
        await aliceMissingNowDisallowed.DisposeAsync();
        await bobUnlimited.DisposeAsync();
        await charlieCleared.DisposeAsync();
        await dvrReg.DisposeAsync();
    }

    [Fact]
    public async Task ChannelStreamIndex_RefreshCompleted_FiresOnUnchangedContentAndFailedRefresh()
    {
        var clock = new MutableTimeProvider(new DateTimeOffset(2026, 12, 28, 12, 0, 0, TimeSpan.Zero));
        var backend = new DispatcharrBackendConfig(
            "alpha",
            "Alpha",
            BackendBaseUrl,
            _alphaKeyFile,
            ChannelProfileId: 1,
            Providers: AlphaProviders);
        var backends = new StubBackendRegistry(backend);
        var dispatcharr = new FakeProviderDispatcharrClient();
        dispatcharr.SetIndexChannels(ChannelDto(101, 101, (20, 4)));

        var copyStore = new StubProviderCopyStore { HasEnabledUsers = true };
        using var index = new ChannelStreamIndex(
            backends,
            dispatcharr,
            copyStore,
            Options.Create(new ChannelStreamIndexOptions { RefreshInterval = TimeSpan.Zero }),
            clock,
            NullLogger<ChannelStreamIndex>.Instance);

        var snapshotChangedCount = 0;
        var refreshEvents = new List<ChannelStreamIndexRefreshCompletedEventArgs>();
        index.SnapshotChanged += (_, _) => snapshotChangedCount++;
        index.RefreshCompleted += (_, args) => refreshEvents.Add(args);

        // 1st refresh: content changed -> both SnapshotChanged and RefreshCompleted fire.
        var r1 = await index.RefreshBackendAsync("alpha");
        Assert.True(r1.Succeeded);
        Assert.Equal(1, snapshotChangedCount);
        Assert.Single(refreshEvents);
        Assert.True(refreshEvents[0].Succeeded);

        // 2nd refresh with identical content: SnapshotChanged does NOT fire, RefreshCompleted DOES fire.
        var r2 = await index.RefreshBackendAsync("alpha");
        Assert.True(r2.Succeeded);
        Assert.Equal(1, snapshotChangedCount);
        Assert.Equal(2, refreshEvents.Count);
        Assert.True(refreshEvents[1].Succeeded);

        // 3rd refresh fails: RefreshCompleted fires with Succeeded == false.
        dispatcharr.IndexException = new DispatcharrClientException("upstream 503", HttpStatusCode.ServiceUnavailable);
        var r3 = await index.RefreshBackendAsync("alpha");
        Assert.False(r3.Succeeded);
        Assert.Equal(1, snapshotChangedCount);
        Assert.Equal(3, refreshEvents.Count);
        Assert.False(refreshEvents[2].Succeeded);
    }

    [Fact]
    public async Task UnlimitedUser_MakesNoResolverCalls_AcrossIssueTsHlsIdleReopenHandoverAndSweep()
    {
        var clock = new MutableTimeProvider(new DateTimeOffset(2026, 12, 28, 12, 0, 0, TimeSpan.Zero));
        var catalog = CreateCatalog("alpha", 101);
        var resolver = new StubProviderChannelResolver((_, _, _) =>
            throw new InvalidOperationException("Resolver must never be called for an unlimited user."));

        var tsStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseTs = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var hlsCounter = 0;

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
                var id = Interlocked.Increment(ref hlsCounter);
                var redirect = new HttpResponseMessage(HttpStatusCode.Found);
                redirect.Headers.Location = new Uri($"/proxy/hls/up-unlim-{id}/index.m3u8", UriKind.Relative);
                return Task.FromResult(redirect);
            }

            if (path.StartsWith("/proxy/hls/up-unlim-", StringComparison.Ordinal))
            {
                return Task.FromResult(PlaylistResponse());
            }

            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.NotFound));
        });

        using var factory = CreateFactory(clock: clock, catalog: catalog, upstream: upstream, providerResolver: resolver);
        await EnableUserAsync(factory, "43", "bob", "alpha", streamLimit: 2);

        using var bob = CreateClientForPort(factory, PublicPort, BobToken);
        using var anon = CreateClientForPort(factory, PublicPort, token: null);
        var hlsRelay = factory.Services.GetRequiredService<HlsRelay>();
        var sweepService = factory.Services.GetRequiredService<ProviderStreamSweepService>();

        // Issue and open .ts.
        var (tsUrl, _) = await IssueStreamAsync(bob, 101);
        using var tsRes = await anon.GetAsync(new Uri(tsUrl).PathAndQuery, HttpCompletionOption.ResponseHeadersRead);
        Assert.Equal(HttpStatusCode.OK, tsRes.StatusCode);
        await tsStarted.Task.WaitAsync(TimeSpan.FromSeconds(5));

        // Hand-over .ts -> HLS.
        var (hlsUrl, _) = await IssueStreamAsync(bob, 101, format: "hls", replaces: ExtractTsToken(tsUrl));
        using (var playlist = await anon.GetAsync(new Uri(hlsUrl).PathAndQuery))
        {
            Assert.Equal(HttpStatusCode.OK, playlist.StatusCode);
        }

        // Sweep while Bob has both HLS and unslotted .ts active.
        Assert.Equal(0, await sweepService.SweepBackendAsync("alpha"));

        releaseTs.TrySetResult();
        await DrainAsync(tsRes);

        // Idle evict and re-open HLS.
        clock.Advance(TimeSpan.FromSeconds(HlsRelay.IdleSeconds + 15));
        hlsRelay.Sweep();
        using (var reopened = await anon.GetAsync(new Uri(hlsUrl).PathAndQuery))
        {
            Assert.Equal(HttpStatusCode.OK, reopened.StatusCode);
        }

        Assert.Empty(resolver.FreshCalls);
        Assert.Empty(resolver.SnapshotCalls);
    }

    [Fact]
    public async Task HlsRelay_StalledUpstreamOpen_DoesNotBlockOtherSessions_DeduplicatesSameToken_AndTimesOutAfter20Seconds()
    {
        var clock = new MutableTimeProvider(new DateTimeOffset(2026, 12, 28, 12, 0, 0, TimeSpan.Zero));
        var catalog = CreateCatalog("alpha", 101, 102);

        var aliceOpenStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var charlieOpenStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseCharlieOpen = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var charlieOpenCount = 0;

        var upstream = new StubUpstreamHandler(async (req, ct) =>
        {
            var path = req.RequestUri!.AbsolutePath;
            if (path.Contains("/gw-42/", StringComparison.Ordinal) && path.EndsWith("/101.m3u8", StringComparison.Ordinal))
            {
                aliceOpenStarted.TrySetResult();
                await Task.Delay(Timeout.InfiniteTimeSpan, ct);
            }

            if (path.Contains("/gw-43/", StringComparison.Ordinal) && path.EndsWith("/102.m3u8", StringComparison.Ordinal))
            {
                var redirect = new HttpResponseMessage(HttpStatusCode.Found);
                redirect.Headers.Location = new Uri("/proxy/hls/up-bob-fast/index.m3u8", UriKind.Relative);
                return redirect;
            }

            if (path.Contains("/gw-44/", StringComparison.Ordinal) && path.EndsWith("/102.m3u8", StringComparison.Ordinal))
            {
                Interlocked.Increment(ref charlieOpenCount);
                charlieOpenStarted.TrySetResult();
                await releaseCharlieOpen.Task.WaitAsync(ct);
                var redirect = new HttpResponseMessage(HttpStatusCode.Found);
                redirect.Headers.Location = new Uri("/proxy/hls/up-charlie-once/index.m3u8", UriKind.Relative);
                return redirect;
            }

            if (path is "/proxy/hls/up-bob-fast/index.m3u8" or "/proxy/hls/up-charlie-once/index.m3u8")
            {
                return PlaylistResponse();
            }

            return new HttpResponseMessage(HttpStatusCode.NotFound);
        });

        using var factory = CreateFactory(clock: clock, catalog: catalog, upstream: upstream);
        await EnableUserAsync(factory, "42", "alice", "alpha", streamLimit: 2);
        await EnableUserAsync(factory, "43", "bob", "alpha", streamLimit: 2);
        await EnableUserAsync(factory, "44", "charlie", "alpha", streamLimit: 2);

        using var alice = CreateClientForPort(factory, PublicPort, AliceToken);
        using var bob = CreateClientForPort(factory, PublicPort, BobToken);
        using var charlie = CreateClientForPort(factory, PublicPort, CharlieToken);
        using var anon = CreateClientForPort(factory, PublicPort, token: null);
        var registry = factory.Services.GetRequiredService<ActiveStreamRegistry>();
        var hlsRelay = factory.Services.GetRequiredService<HlsRelay>();

        var (aliceUrl, _) = await IssueStreamAsync(alice, 101, format: "hls");
        var (bobUrl, _) = await IssueStreamAsync(bob, 102, format: "hls");
        var (charlieUrl, _) = await IssueStreamAsync(charlie, 102, format: "hls");

        // 1) Alice's upstream HLS open stalls.
        var aliceTask = anon.GetAsync(new Uri(aliceUrl).PathAndQuery);
        await aliceOpenStarted.Task.WaitAsync(TimeSpan.FromSeconds(5));

        // 2) While Alice is stalled, Bob starts his HLS session immediately without blocking.
        using (var bobRes = await anon.GetAsync(new Uri(bobUrl).PathAndQuery).WaitAsync(TimeSpan.FromSeconds(5)))
        {
            Assert.Equal(HttpStatusCode.OK, bobRes.StatusCode);
        }

        // 3) Two concurrent requests for Charlie's SAME token still create only one session,
        //    and a third aborted waiter cleans up cleanly without racing semaphore disposal.
        var charliePath = new Uri(charlieUrl).PathAndQuery;
        var charlieFirst = anon.GetAsync(charliePath);
        await charlieOpenStarted.Task.WaitAsync(TimeSpan.FromSeconds(5));

        var charlieSecond = anon.GetAsync(charliePath);
        using var waiterCts = new CancellationTokenSource();
        var charlieAborted = anon.GetAsync(charliePath, waiterCts.Token);
        await Task.Delay(50);
        waiterCts.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(
            () => charlieAborted.WaitAsync(TimeSpan.FromSeconds(5)));

        releaseCharlieOpen.TrySetResult();
        using var charlieRes1 = await charlieFirst.WaitAsync(TimeSpan.FromSeconds(5));
        using var charlieRes2 = await charlieSecond.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal(HttpStatusCode.OK, charlieRes1.StatusCode);
        Assert.Equal(HttpStatusCode.OK, charlieRes2.StatusCode);
        Assert.Equal(1, Volatile.Read(ref charlieOpenCount));

        // 4) Advancing the clock to UpstreamOpenTimeoutSeconds (20 s) bounds Alice's stalled open,
        //    returns 503 backend_unavailable, releases her slot, and leaves zero leaked gates.
        clock.Advance(TimeSpan.FromSeconds(HlsRelay.UpstreamOpenTimeoutSeconds));
        using var aliceRes = await aliceTask.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal(HttpStatusCode.ServiceUnavailable, aliceRes.StatusCode);
        Assert.Equal(StreamRelayError.BackendUnavailable, await ReadRelayReasonAsync(aliceRes));
        Assert.Equal(0, registry.ActiveCountForUser("42"));
        Assert.Equal(0, hlsRelay.CreateGateCount);
    }

    [Fact]
    public async Task Handover_TsToHls_ProviderDeniedEndsReplacedTsStream_WhileTemporarilyUnavailableAndAbortReturnSlot()
    {
        var clock = new MutableTimeProvider(new DateTimeOffset(2026, 12, 28, 12, 0, 0, TimeSpan.Zero));
        var catalog = CreateCatalog("alpha", 101);

        var resolveMode = "allow";
        var resolverEntered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var resolver = new AsyncStubProviderChannelResolver(async (_, _, channelId, ct) =>
        {
            if (channelId != 101)
            {
                return ProviderChannelResolution.Denied;
            }

            if (resolveMode == "abort")
            {
                resolverEntered.TrySetResult();
                await Task.Delay(Timeout.InfiniteTimeSpan, ct);
            }

            return resolveMode switch
            {
                "allow" => ProviderChannelResolution.Source(101),
                "denied" => ProviderChannelResolution.Denied,
                "unavailable" => ProviderChannelResolution.TemporarilyUnavailable,
                _ => ProviderChannelResolution.Denied,
            };
        });

        var tsStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseTs = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var upstream = new StubUpstreamHandler((req, ct) =>
        {
            if (req.RequestUri!.AbsolutePath.EndsWith("/101.ts", StringComparison.Ordinal))
            {
                tsStarted.TrySetResult();
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StreamContent(new WaitThenEndStream(releaseTs.Task, ct)),
                });
            }

            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.NotFound));
        });

        using var factory = CreateFactory(clock: clock, catalog: catalog, upstream: upstream, providerResolver: resolver);
        await EnableUserAsync(factory, "42", "alice", "alpha", streamLimit: 1);
        await SetUserProviderListAsync(factory, "42", BluefireOnly);

        using var alice = CreateClientForPort(factory, PublicPort, AliceToken);
        using var anon = CreateClientForPort(factory, PublicPort, token: null);
        var registry = factory.Services.GetRequiredService<ActiveStreamRegistry>();

        // --- Case 1: Denied ends the replaced .ts stream too ---
        var (ts1Url, _) = await IssueStreamAsync(alice, 101);
        using var ts1Res = await anon.GetAsync(new Uri(ts1Url).PathAndQuery, HttpCompletionOption.ResponseHeadersRead)
            .WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal(HttpStatusCode.OK, ts1Res.StatusCode);
        await tsStarted.Task.WaitAsync(TimeSpan.FromSeconds(5));
        var ts1Drain = DrainAsync(ts1Res);

        var (hls1Url, _) = await IssueStreamAsync(alice, 101, format: "hls", replaces: ExtractTsToken(ts1Url));
        resolveMode = "denied";

        using (var deniedRes = await anon.GetAsync(new Uri(hls1Url).PathAndQuery).WaitAsync(TimeSpan.FromSeconds(5)))
        {
            Assert.Equal(HttpStatusCode.ServiceUnavailable, deniedRes.StatusCode);
            Assert.Equal(StreamRelayError.BackendUnavailable, await ReadRelayReasonAsync(deniedRes));
        }

        await ts1Drain.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal(0, registry.ActiveCount);

        // --- Case 2: TemporarilyUnavailable returns the slot to the replaced .ts stream ---
        resolveMode = "allow";
        tsStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        releaseTs = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        clock.Advance(TimeSpan.FromSeconds(1));

        var (ts2Url, _) = await IssueStreamAsync(alice, 101);
        using var ts2Res = await anon.GetAsync(new Uri(ts2Url).PathAndQuery, HttpCompletionOption.ResponseHeadersRead)
            .WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal(HttpStatusCode.OK, ts2Res.StatusCode);
        await tsStarted.Task.WaitAsync(TimeSpan.FromSeconds(5));
        var ts2Drain = DrainAsync(ts2Res);

        var (hls2Url, _) = await IssueStreamAsync(alice, 101, format: "hls", replaces: ExtractTsToken(ts2Url));
        resolveMode = "unavailable";

        using (var unavailRes = await anon.GetAsync(new Uri(hls2Url).PathAndQuery).WaitAsync(TimeSpan.FromSeconds(5)))
        {
            Assert.Equal(HttpStatusCode.ServiceUnavailable, unavailRes.StatusCode);
            Assert.Equal(StreamRelayError.BackendUnavailable, await ReadRelayReasonAsync(unavailRes));
        }

        Assert.Equal(1, registry.ActiveCount);
        Assert.False(ts2Drain.IsCompleted);

        // --- Case 3: RequestAborted during lookup returns the slot to the same replaced .ts stream ---
        resolveMode = "allow";
        clock.Advance(TimeSpan.FromSeconds(1));
        var (hls3Url, _) = await IssueStreamAsync(alice, 101, format: "hls", replaces: ExtractTsToken(ts2Url));
        resolveMode = "abort";

        using var abortCts = new CancellationTokenSource();
        var abortedTask = anon.GetAsync(new Uri(hls3Url).PathAndQuery, abortCts.Token);
        await resolverEntered.Task.WaitAsync(TimeSpan.FromSeconds(5));
        abortCts.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(
            () => abortedTask.WaitAsync(TimeSpan.FromSeconds(5)));

        // Wait briefly for server-side finally block to return the slot.
        await Task.Delay(50);
        Assert.Equal(1, registry.ActiveCount);
        Assert.False(ts2Drain.IsCompleted);

        releaseTs.TrySetResult();
        await ts2Drain.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal(0, registry.ActiveCount);
    }

    [Fact]
    public async Task Sweep_CancelsLimitedSourceStreamsWhenSnapshotExpiredOrBackendRemovedAndFreshReadFails_LeavesCopiesAndUnlimitedAlone()
    {
        var backend = new DispatcharrBackendConfig(
            "alpha",
            "Alpha",
            BackendBaseUrl,
            _alphaKeyFile,
            ChannelProfileId: 1,
            Providers: AlphaProviders);
        var backends = new StubBackendRegistry(backend);

        var streamIndex = new ManualStreamIndex { Snapshot = null };
        var dispatcharr = new FakeProviderDispatcharrClient();
        dispatcharr.SetSingleChannelException(101, new DispatcharrClientException("Dispatcharr down", HttpStatusCode.BadGateway));
        dispatcharr.SetSingleChannel(102, ChannelDto(102, 102, (20, 4)));

        var userStore = new CountingUserStore
        {
            ["alice"] = new LiveTvUser("alice", "alice", true, "alpha", 10, EffectiveProviderList: BluefireOnly),
            ["bob"] = new LiveTvUser("bob", "bob", true, "alpha", 10, EffectiveProviderList: null),
        };
        var registry = new ActiveStreamRegistry(maxStreams: 20);
        var logger = new CapturingLogger<ProviderStreamSweepService>();

        var sweep = new ProviderStreamSweepService(
            streamIndex,
            backends,
            dispatcharr,
            userStore,
            logger,
            registry);

        // Expired snapshot on "alpha":
        var aliceExpiredFail = registry.TryRegister("alice", 10).Registration!;
        registry.SetResolvedChannel(aliceExpiredFail, "alpha", 101, 101);

        var aliceExpiredFreshOk = registry.TryRegister("alice", 10).Registration!;
        registry.SetResolvedChannel(aliceExpiredFreshOk, "alpha", 102, 102);

        var aliceCopy = registry.TryRegister("alice", 10).Registration!;
        registry.SetResolvedChannel(aliceCopy, "alpha", 101, 9001);

        var bobUnlimited = registry.TryRegister("bob", 10).Registration!;
        registry.SetResolvedChannel(bobUnlimited, "alpha", 101, 101);

        var cancelledAlpha = await sweep.SweepBackendAsync("alpha").WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal(1, cancelledAlpha);
        Assert.True(aliceExpiredFail.IsCancellationRequested);
        Assert.False(aliceExpiredFreshOk.IsCancellationRequested);
        Assert.False(aliceCopy.IsCancellationRequested);
        Assert.False(bobUnlimited.IsCancellationRequested);

        // Backend removed from configuration ("gone"):
        var aliceGoneSource = registry.TryRegister("alice", 10).Registration!;
        registry.SetResolvedChannel(aliceGoneSource, "gone", 101, 101);

        var aliceGoneCopy = registry.TryRegister("alice", 10).Registration!;
        registry.SetResolvedChannel(aliceGoneCopy, "gone", 101, 9002);

        var bobGoneUnlimited = registry.TryRegister("bob", 10).Registration!;
        registry.SetResolvedChannel(bobGoneUnlimited, "gone", 101, 101);

        var cancelledGone = await sweep.SweepBackendAsync("gone").WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal(1, cancelledGone);
        Assert.True(aliceGoneSource.IsCancellationRequested);
        Assert.False(aliceGoneCopy.IsCancellationRequested);
        Assert.False(bobGoneUnlimited.IsCancellationRequested);

        await aliceExpiredFail.DisposeAsync();
        await aliceExpiredFreshOk.DisposeAsync();
        await aliceCopy.DisposeAsync();
        await bobUnlimited.DisposeAsync();
        await aliceGoneSource.DisposeAsync();
        await aliceGoneCopy.DisposeAsync();
        await bobGoneUnlimited.DisposeAsync();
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
            }
        }
    }

    private WebApplicationFactory<Program> CreateFactory(
        MutableTimeProvider clock,
        FakeChannelCatalog catalog,
        HttpMessageHandler? upstream = null,
        IProviderChannelResolver? providerResolver = null,
        IDispatcharrClient? dispatcharrClient = null)
    {
        var dataDir = Path.Combine(_tempDir, $"data-{Guid.NewGuid():N}");
        Directory.CreateDirectory(dataDir);
        var dataKeyFile = Path.Combine(dataDir, "data.key");

        return new WebApplicationFactory<Program>()
            .WithWebHostBuilder(builder =>
            {
                builder.UseEnvironment("Development");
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
                        ["GRAINWAVE_MAX_STREAMS"] = "16",
                        ["GRAINWAVE_LIVE_PAUSE_SECONDS"] = "1800",
                    });
                });

                builder.ConfigureServices(services =>
                {
                    services.AddSingleton<IStartupFilter, TestLocalPortStartupFilter>();
                    services.Replace(ServiceDescriptor.Singleton<TimeProvider>(clock));
                    services.Replace(ServiceDescriptor.Singleton<ISiloAccountApi>(new FakeSiloAccountApi()));
                    services.Replace(ServiceDescriptor.Singleton<IDispatcharrProvisioner>(new FakeProvisioner()));
                    services.Replace(ServiceDescriptor.Singleton<IChannelCatalog>(catalog));
                    services.Configure<ChannelStreamIndexOptions>(opts =>
                    {
                        opts.RefreshInterval = TimeSpan.Zero;
                        opts.StartupWaitTimeout = TimeSpan.Zero;
                    });

                    if (dispatcharrClient is not null)
                    {
                        services.Replace(ServiceDescriptor.Singleton(dispatcharrClient));
                    }

                    if (providerResolver is not null)
                    {
                        services.Replace(ServiceDescriptor.Singleton(providerResolver));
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
        int streamLimit = 2)
    {
        using var admin = CreateClientForPort(factory, AdminPort, AdminToken);
        admin.DefaultRequestHeaders.TryAddWithoutValidation("X-Grainwave-Admin", "1");

        using var response = await admin.PutAsJsonAsync(
            $"/admin/api/users/{siloUserId}",
            new
            {
                username,
                enabled = true,
                backendId,
                streamLimit,
            });
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
    }

    private static async Task SetUserProviderListAsync(
        WebApplicationFactory<Program> factory,
        string siloUserId,
        ProviderList? list)
    {
        var store = factory.Services.GetRequiredService<IGatewayStore>();
        await store.SetUserProviderListAsync(new SetUserProviderListCommand(siloUserId, list, "root"));
    }

    private static async Task UpdateUserProviderListDirectlyWithoutEpochBumpAsync(
        WebApplicationFactory<Program> factory,
        string siloUserId,
        ProviderList? list)
    {
        var options = factory.Services.GetRequiredService<IOptions<GatewayOptions>>().Value;
        var dbPath = Path.Combine(options.DataDir, "grainwave.db");
        await using var conn = new SqliteConnection($"Data Source={dbPath}");
        await conn.OpenAsync();
        await conn.ExecuteAsync(
            "UPDATE users SET provider_list = @List WHERE silo_user_id = @SiloUserId;",
            new { List = list?.ToJson(), SiloUserId = siloUserId });
    }

    private static async Task InsertProviderCopyAsync(
        WebApplicationFactory<Program> factory,
        string backendId,
        int sourceChannelId,
        string streamKey,
        int copyChannelId,
        string state)
    {
        var options = factory.Services.GetRequiredService<IOptions<GatewayOptions>>().Value;
        var dbPath = Path.Combine(options.DataDir, "grainwave.db");
        await using var conn = new SqliteConnection($"Data Source={dbPath}");
        await conn.OpenAsync();
        await conn.ExecuteAsync(
            """
            INSERT INTO provider_copies (backend_id, source_channel_id, stream_key, copy_channel_id, state, updated_at)
            VALUES (@BackendId, @SourceChannelId, @StreamKey, @CopyChannelId, @State, '2026-12-28T12:00:00.0000000+00:00');
            """,
            new
            {
                BackendId = backendId,
                SourceChannelId = sourceChannelId,
                StreamKey = streamKey,
                CopyChannelId = copyChannelId,
                State = state,
            });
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
        using var response = replaces is null
            ? await client.PostAsync(path, content: null)
            : await client.PostAsJsonAsync(path, new { replaces });
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);

        using var doc = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        return (
            doc.RootElement.GetProperty("url").GetString()!,
            doc.RootElement.GetProperty("variant").GetString()!);
    }

    private static string ExtractTsToken(string url) =>
        Path.GetFileNameWithoutExtension(new Uri(url).AbsolutePath);

    private static string ExtractHlsToken(string url)
    {
        var segments = new Uri(url).AbsolutePath.Split('/', StringSplitOptions.RemoveEmptyEntries);
        return segments[^2];
    }

    private static async Task<string> ReadProblemCodeAsync(HttpResponseMessage response)
    {
        using var doc = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        return doc.RootElement.GetProperty("code").GetString()!;
    }

    private static async Task<string> ReadRelayReasonAsync(HttpResponseMessage response)
    {
        using var doc = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        return doc.RootElement.GetProperty("reason").GetString()!;
    }

    private static async Task DrainAsync(HttpResponseMessage response)
    {
        await using var stream = await response.Content.ReadAsStreamAsync();
        var buffer = new byte[4096];
        try
        {
            while (await stream.ReadAsync(buffer) > 0)
            {
            }
        }
        catch (IOException)
        {
        }
    }

    private static HttpResponseMessage PlaylistResponse() =>
        new(HttpStatusCode.OK)
        {
            Content = new StringContent(
                "#EXTM3U\n#EXT-X-VERSION:3\n#EXTINF:2.0,\n1.ts\n",
                Encoding.UTF8,
                "application/vnd.apple.mpegurl"),
        };

    private static FakeChannelCatalog CreateCatalog(string backendId, params int[] channelIds)
    {
        var catalog = new FakeChannelCatalog();
        catalog.SetSnapshot(new ChannelCatalogSnapshot(
            backendId,
            "etag-1",
            DateTimeOffset.UtcNow,
            stale: false,
            [new CatalogGroup(1, "General", channelIds.Length)],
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

    private static DispatcharrChannelStreams ChannelDto(
        int id,
        double? number,
        params (int StreamId, int? AccountId)[] streams) =>
        new(
            id,
            number,
            streams.Select(static s => new DispatcharrChannelStream(s.StreamId, s.AccountId)).ToArray());

    private string WriteBackendsFile(params DispatcharrBackendConfig[] backends)
    {
        var path = Path.Combine(_tempDir, $"backends-{Guid.NewGuid():N}.json");
        File.WriteAllText(path, JsonSerializer.Serialize(backends));
        return path;
    }

    private static string CreateTempDir()
    {
        var path = Path.Combine(Path.GetTempPath(), $"grainwave-provider-stream-tests-{Guid.NewGuid():N}");
        Directory.CreateDirectory(path);
        return path;
    }

    private sealed class StubProviderChannelResolver(
        Func<string, ProviderList, int, ProviderChannelResolution> resolve) : IProviderChannelResolver
    {
        public ConcurrentQueue<(string BackendId, ProviderList List, int ChannelId)> FreshCalls { get; } = new();
        public ConcurrentQueue<(string BackendId, ProviderList List, int ChannelId)> SnapshotCalls { get; } = new();

        public Task<ProviderChannelResolution> ResolveFromSnapshotAsync(
            string backendId,
            ProviderList? effectiveList,
            int sourceChannelId,
            CancellationToken cancellationToken = default)
        {
            if (effectiveList is null)
            {
                return Task.FromResult(ProviderChannelResolution.Source(sourceChannelId));
            }

            SnapshotCalls.Enqueue((backendId, effectiveList, sourceChannelId));
            return Task.FromResult(resolve(backendId, effectiveList, sourceChannelId));
        }

        public Task<ProviderChannelResolution> ResolveFreshAsync(
            string backendId,
            ProviderList? effectiveList,
            int sourceChannelId,
            CancellationToken cancellationToken = default)
        {
            if (effectiveList is null)
            {
                return Task.FromResult(ProviderChannelResolution.Source(sourceChannelId));
            }

            FreshCalls.Enqueue((backendId, effectiveList, sourceChannelId));
            return Task.FromResult(resolve(backendId, effectiveList, sourceChannelId));
        }

        public Task<AllowedSourceChannels> GetAllowedSourceChannelsAsync(
            string backendId,
            ProviderList effectiveList,
            CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();

        public Task<IReadOnlyList<WantedProviderCopy>> GetWantedCopiesAsync(
            string backendId,
            ProviderList effectiveList,
            CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();
    }

    private sealed class AsyncStubProviderChannelResolver(
        Func<string, ProviderList, int, CancellationToken, Task<ProviderChannelResolution>> resolve) : IProviderChannelResolver
    {
        public Task<ProviderChannelResolution> ResolveFromSnapshotAsync(
            string backendId,
            ProviderList? effectiveList,
            int sourceChannelId,
            CancellationToken cancellationToken = default) =>
            effectiveList is null
                ? Task.FromResult(ProviderChannelResolution.Source(sourceChannelId))
                : resolve(backendId, effectiveList, sourceChannelId, cancellationToken);

        public Task<ProviderChannelResolution> ResolveFreshAsync(
            string backendId,
            ProviderList? effectiveList,
            int sourceChannelId,
            CancellationToken cancellationToken = default) =>
            effectiveList is null
                ? Task.FromResult(ProviderChannelResolution.Source(sourceChannelId))
                : resolve(backendId, effectiveList, sourceChannelId, cancellationToken);

        public Task<AllowedSourceChannels> GetAllowedSourceChannelsAsync(
            string backendId,
            ProviderList effectiveList,
            CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();

        public Task<IReadOnlyList<WantedProviderCopy>> GetWantedCopiesAsync(
            string backendId,
            ProviderList effectiveList,
            CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();
    }

    private sealed class FakeProviderDispatcharrClient : IDispatcharrClient
    {
        private readonly object _gate = new();
        private IReadOnlyList<DispatcharrChannelStreams> _indexChannels = [];
        private readonly Dictionary<int, DispatcharrChannelStreams?> _singleChannels = new();
        private readonly Dictionary<int, Exception> _singleExceptions = new();

        public Exception? IndexException { get; set; }

        public void SetIndexChannels(params DispatcharrChannelStreams[] channels)
        {
            lock (_gate)
            {
                _indexChannels = channels;
            }
        }

        public void SetSingleChannel(int channelId, DispatcharrChannelStreams? channel)
        {
            lock (_gate)
            {
                _singleExceptions.Remove(channelId);
                _singleChannels[channelId] = channel;
            }
        }

        public void SetSingleChannelException(int channelId, Exception ex)
        {
            lock (_gate)
            {
                _singleExceptions[channelId] = ex;
            }
        }

        public Task<IReadOnlyList<DispatcharrChannelStreams>> GetChannelsWithStreamsAsync(
            DispatcharrBackendConfig backend,
            int profileId,
            CancellationToken cancellationToken = default)
        {
            if (IndexException is not null)
            {
                throw IndexException;
            }

            lock (_gate)
            {
                return Task.FromResult(_indexChannels);
            }
        }

        public Task<DispatcharrChannelStreams?> GetChannelWithStreamsAsync(
            DispatcharrBackendConfig backend,
            int channelId,
            CancellationToken cancellationToken = default)
        {
            lock (_gate)
            {
                if (_singleExceptions.TryGetValue(channelId, out var ex))
                {
                    throw ex;
                }

                return Task.FromResult(_singleChannels.TryGetValue(channelId, out var ch) ? ch : null);
            }
        }

        public Task<DispatcharrUser?> GetUserByUsernameAsync(DispatcharrBackendConfig backend, string username, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task<DispatcharrUser?> GetUserByIdAsync(DispatcharrBackendConfig backend, int userId, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task<DispatcharrUser> CreateUserAsync(DispatcharrBackendConfig backend, DispatcharrCreateUserRequest request, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task<DispatcharrUser> UpdateUserAsync(DispatcharrBackendConfig backend, int userId, DispatcharrUpdateUserRequest request, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task<string> GenerateApiKeyAsync(DispatcharrBackendConfig backend, int userId, string? fallbackUsername = null, string? fallbackPassword = null, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task RevokeApiKeyAsync(DispatcharrBackendConfig backend, int userId, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task<IReadOnlyList<DispatcharrChannel>> GetChannelsAsync(DispatcharrBackendConfig backend, int profileId, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task<IReadOnlyList<DispatcharrCategory>> GetCategoriesAsync(DispatcharrBackendConfig backend, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task<DispatcharrGridResult> GetGridAsync(DispatcharrBackendConfig backend, DateTimeOffset start, DateTimeOffset end, int profileId, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task<IReadOnlyList<DispatcharrCurrentProgram>> GetCurrentProgramsAsync(DispatcharrBackendConfig backend, IReadOnlyList<string>? channelUuids = null, IReadOnlyList<int>? epgDataIds = null, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task<DispatcharrLogoResult?> GetLogoAsync(DispatcharrBackendConfig backend, int logoId, CancellationToken cancellationToken = default) => throw new NotSupportedException();
    }

    private sealed class ManualStreamIndex : IChannelStreamIndex
    {
        public ChannelStreamIndexSnapshot? Snapshot { get; set; }

        public event EventHandler<ChannelStreamIndexChangedEventArgs>? SnapshotChanged
        {
            add { }
            remove { }
        }

        public event EventHandler<ChannelStreamIndexRefreshCompletedEventArgs>? RefreshCompleted
        {
            add { }
            remove { }
        }

        public ChannelStreamIndexSnapshot? GetSnapshot(string backendId) => Snapshot;

        public Task<ChannelStreamIndexSnapshot?> GetSnapshotAsync(
            string backendId,
            CancellationToken cancellationToken = default) =>
            Task.FromResult(Snapshot);

        public Task<ChannelStreamIndexRefreshResult> RefreshBackendAsync(
            string backendId,
            CancellationToken cancellationToken = default) =>
            Task.FromResult(new ChannelStreamIndexRefreshResult(Snapshot is not null, Snapshot, null));
    }

    private sealed class StubProviderCopyStore : IProviderCopyStore
    {
        public bool HasEnabledUsers { get; set; }

        public Task<IReadOnlyList<ProviderCopyRecord>> ListActiveProviderCopiesAsync(
            string backendId,
            CancellationToken cancellationToken = default) =>
            Task.FromResult<IReadOnlyList<ProviderCopyRecord>>([]);

        public Task<bool> HasEnabledUserWithProviderListAsync(
            string backendId,
            CancellationToken cancellationToken = default) =>
            Task.FromResult(HasEnabledUsers);
    }

    private sealed class StubBackendRegistry(params DispatcharrBackendConfig[] backends) : IBackendRegistry
    {
        private readonly Dictionary<string, DispatcharrBackendConfig> _byId =
            backends.ToDictionary(static b => b.Id, StringComparer.Ordinal);

        public IReadOnlyList<DispatcharrBackendConfig> GetAll() => backends;

        public DispatcharrBackendConfig? Find(string backendId) =>
            _byId.TryGetValue(backendId, out var backend) ? backend : null;
    }

    private sealed class CountingUserStore : Dictionary<string, LiveTvUser>, IUserStore
    {
        private readonly ConcurrentDictionary<string, int> _calls = new(StringComparer.Ordinal);

        public int CallCount(string siloUserId) => _calls.GetValueOrDefault(siloUserId);

        public Task<LiveTvUser?> FindAsync(string siloUserId, CancellationToken cancellationToken = default)
        {
            _calls.AddOrUpdate(siloUserId, 1, static (_, count) => count + 1);
            return Task.FromResult(TryGetValue(siloUserId, out var user) ? user : null);
        }
    }

    private sealed class CapturingLogger<T> : ILogger<T>
    {
        public ConcurrentQueue<(LogLevel Level, string Message)> Entries { get; } = new();

        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(
            LogLevel logLevel,
            EventId eventId,
            TState state,
            Exception? exception,
            Func<TState, Exception?, string> formatter) =>
            Entries.Enqueue((logLevel, formatter(state, exception)));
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

    private sealed class FakeSiloAccountApi : ISiloAccountApi
    {
        public Task<SiloAccountResult> GetAccountAsync(string token, CancellationToken cancellationToken) =>
            Task.FromResult(token switch
            {
                AdminToken => SiloAccountResult.Valid(AdminAccount),
                AliceToken => SiloAccountResult.Valid(AliceAccount),
                BobToken => SiloAccountResult.Valid(BobAccount),
                CharlieToken => SiloAccountResult.Valid(CharlieAccount),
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
        private readonly ConcurrentDictionary<string, ChannelCatalogSnapshot> _snapshots = new(StringComparer.Ordinal);

        public event EventHandler<ChannelCatalogSnapshotChangedEventArgs>? SnapshotChanged
        {
            add { }
            remove { }
        }

        public void SetSnapshot(ChannelCatalogSnapshot snapshot) => _snapshots[snapshot.BackendId] = snapshot;

        public ChannelCatalogSnapshot? GetSnapshot(string backendId) =>
            _snapshots.TryGetValue(backendId, out var snapshot) ? snapshot : null;

        public Task<ChannelCatalogSnapshot?> GetSnapshotAsync(
            string backendId,
            CancellationToken cancellationToken = default) =>
            Task.FromResult(GetSnapshot(backendId));

        public Task<CatalogRefreshResult> RefreshBackendAsync(
            string backendId,
            CancellationToken cancellationToken = default) =>
            Task.FromResult(new CatalogRefreshResult(true, GetSnapshot(backendId), null));
    }

    private sealed class StubUpstreamHandler(
        Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> handler) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request,
            CancellationToken cancellationToken) =>
            handler(request, cancellationToken);
    }

    private sealed class WaitThenEndStream(Task release, CancellationToken cancellationToken) : Stream
    {
        private bool _sentFirstChunk;

        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
        public override void Flush() { }
        public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();

        public override async ValueTask<int> ReadAsync(
            Memory<byte> buffer,
            CancellationToken readCancellationToken = default)
        {
            if (!_sentFirstChunk)
            {
                _sentFirstChunk = true;
                byte[] header = [0x47, 0x40, 0x00, 0x10];
                header.CopyTo(buffer.Span);
                return header.Length;
            }

            using var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, readCancellationToken);
            await release.WaitAsync(linked.Token);
            return 0;
        }
    }

    private sealed class MutableTimeProvider(DateTimeOffset startUtc) : TimeProvider
    {
        private readonly object _gate = new();
        private DateTimeOffset _now = startUtc;
        private readonly List<FakeTimer> _timers = [];

        public override DateTimeOffset GetUtcNow()
        {
            lock (_gate)
            {
                return _now;
            }
        }

        public bool HasTimerAt(DateTimeOffset when)
        {
            lock (_gate)
            {
                return _timers.Any(t => !t.Disposed && t.NextDue == when);
            }
        }

        public void Advance(TimeSpan delta)
        {
            List<(TimerCallback Callback, object? State)> due = [];
            lock (_gate)
            {
                _now += delta;
                foreach (var timer in _timers.ToArray())
                {
                    if (timer.Disposed || timer.NextDue is null || timer.NextDue > _now)
                    {
                        continue;
                    }

                    due.Add((timer.Callback, timer.State));
                    timer.NextDue = timer.Period == Timeout.InfiniteTimeSpan || timer.Period <= TimeSpan.Zero
                        ? null
                        : _now + timer.Period;
                }
            }

            foreach (var (callback, state) in due)
            {
                callback(state);
            }
        }

        public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period)
        {
            var timer = new FakeTimer(this, callback, state);
            timer.Change(dueTime, period);
            lock (_gate)
            {
                _timers.Add(timer);
            }

            return timer;
        }

        private sealed class FakeTimer(MutableTimeProvider owner, TimerCallback callback, object? state) : ITimer
        {
            public TimerCallback Callback { get; } = callback;
            public object? State { get; } = state;
            public DateTimeOffset? NextDue;
            public TimeSpan Period;
            public bool Disposed;

            public bool Change(TimeSpan dueTime, TimeSpan period)
            {
                lock (owner._gate)
                {
                    if (Disposed)
                    {
                        return false;
                    }

                    Period = period;
                    NextDue = dueTime == Timeout.InfiniteTimeSpan ? null : owner._now + dueTime;
                    return true;
                }
            }

            public void Dispose()
            {
                lock (owner._gate)
                {
                    Disposed = true;
                    NextDue = null;
                    owner._timers.Remove(this);
                }
            }

            public ValueTask DisposeAsync()
            {
                Dispose();
                return ValueTask.CompletedTask;
            }
        }
    }
}
