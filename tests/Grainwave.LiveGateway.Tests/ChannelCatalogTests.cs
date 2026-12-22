// SPDX-License-Identifier: AGPL-3.0-or-later
using System.Collections.Concurrent;
using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using Grainwave.LiveGateway.Auth;
using Grainwave.LiveGateway.Backends;
using Grainwave.LiveGateway.Catalog;
using Grainwave.LiveGateway.Configuration;
using Grainwave.LiveGateway.Endpoints;
using Grainwave.LiveGateway.Hosting;
using Grainwave.LiveGateway.Provisioning;
using Grainwave.LiveGateway.Storage;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Grainwave.LiveGateway.Tests;

/// <summary>
/// Task 15 channel catalog, groups, and logo proxy cache contract: shared per-backend
/// 10-minute + admin-demand snapshots, deterministic SHA-1 ETags, If-None-Match 304,
/// stale retention on backend failure, user-backend routing and isolation, public logo
/// proxy with 200 MB LRU disk cache, singleflight coalescing, and real loopback HTTP.
/// </summary>
public sealed partial class ChannelCatalogTests : IDisposable
{
    private const int PublicPort = 18996;
    private const int AdminPort = 18997;

    private const string AdminToken = "synthetic-admin-token";
    private const string AliceToken = "synthetic-alice-token";
    private const string BobToken = "synthetic-bob-token";
    private const string CharlieToken = "synthetic-charlie-token";

    private const string MainAdminKey = "synthetic-main-admin-key-0001";
    private const string BetaAdminKey = "synthetic-beta-admin-key-0002";

    private static readonly SiloAccount AdminAccount = new("7", "root", "admin", null);
    private static readonly SiloAccount AliceAccount = new("42", "alice", "user", null);
    private static readonly SiloAccount BobAccount = new("43", "bob", "user", null);
    private static readonly SiloAccount CharlieAccount = new("44", "charlie", "user", null);

    private readonly string _tempDir;
    private readonly string _mainKeyFile;
    private readonly string _betaKeyFile;

    public ChannelCatalogTests()
    {
        _tempDir = Path.Combine(
            Path.GetTempPath(),
            $"grainwave-catalog-tests-{Guid.NewGuid():N}");
        Directory.CreateDirectory(_tempDir);

        _mainKeyFile = Path.Combine(_tempDir, "main-admin.key");
        _betaKeyFile = Path.Combine(_tempDir, "beta-admin.key");
        File.WriteAllText(_mainKeyFile, MainAdminKey + "\n");
        File.WriteAllText(_betaKeyFile, BetaAdminKey + "\n");
    }

    [Fact]
    public async Task ChannelsEndpoint_BuildsSortedSha1Snapshot_FiltersHidden_AndExposesNoSecretsOrStreamUrls()
    {
        var backendsFile = WriteBackendsFile(new DispatcharrBackendConfig(
            "main",
            "Primary Dispatcharr",
            "http://127.0.0.1:19191",
            _mainKeyFile,
            ChannelProfileId: 1));

        var dispatcharr = new FakeDispatcharrHttp();
        dispatcharr.SetBackendResponse(
            "main",
            LoadFixture("categories.json"),
            """
            [
              {
                "id": 300,
                "uuid": "uuid-hidden",
                "channel_number": 99.0,
                "name": "Hidden Channel",
                "tvg_id": "hidden.us",
                "epg_data_id": 5099,
                "channel_group_id": 15,
                "logo_id": 99,
                "hidden_from_output": true,
                "is_adult": false,
                "catchup_days": 0,
                "auto_created": false,
                "effective_name": "Hidden Channel",
                "effective_channel_number": 99.0,
                "effective_channel_group_id": 15,
                "effective_logo_id": 99,
                "effective_tvg_id": "hidden.us",
                "effective_epg_data_id": 5099
              },
              {
                "id": 201,
                "uuid": "5cd035df-6a9d-44d6-aa57-833d8e394fa7",
                "channel_number": 206.0,
                "name": "ESPN",
                "tvg_id": "espn.us",
                "epg_data_id": 5001,
                "channel_group_id": 12,
                "logo_id": 88,
                "hidden_from_output": false,
                "is_adult": false,
                "catchup_days": 0,
                "auto_created": false,
                "effective_name": "ESPN HD",
                "effective_channel_number": 206.0,
                "effective_channel_group_id": 12,
                "effective_logo_id": 88,
                "effective_tvg_id": "espn.us",
                "effective_epg_data_id": 5001
              },
              {
                "id": 102,
                "uuid": "11111111-2222-3333-4444-555555555555",
                "channel_number": 10.0,
                "name": "News Raw",
                "tvg_id": null,
                "epg_data_id": null,
                "channel_group_id": 15,
                "logo_id": null,
                "hidden_from_output": false,
                "is_adult": false,
                "catchup_days": 0,
                "auto_created": false,
                "effective_name": "News 10",
                "effective_channel_number": 10.0,
                "effective_channel_group_id": 15,
                "effective_logo_id": null,
                "effective_tvg_id": null,
                "effective_epg_data_id": null
              }
            ]
            """);

        using var factory = CreateFactory(backendsFile, dispatcharr);
        await EnableUserAsync(factory, "42", "alice", "main");

        using var aliceClient = CreateClientForPort(factory, PublicPort, AliceToken);
        using var response = await aliceClient.GetAsync("/livetv/api/v1/channels");

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal("application/json", response.Content.Headers.ContentType?.MediaType);
        Assert.NotNull(response.Headers.ETag);

        var body = await response.Content.ReadAsStringAsync();
        Assert.DoesNotContain(MainAdminKey, body, StringComparison.Ordinal);
        Assert.DoesNotContain("/live/", body, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("/proxy/ts/", body, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("Hidden Channel", body, StringComparison.Ordinal);

        using var doc = JsonDocument.Parse(body);
        var root = doc.RootElement;

        var etag = root.GetProperty("etag").GetString();
        Assert.NotNull(etag);
        Assert.Matches(Sha1HexRegex(), etag);
        Assert.Equal($"\"{etag}\"", response.Headers.ETag.Tag);
        Assert.False(root.TryGetProperty("stale", out _));

        var groups = root.GetProperty("groups").EnumerateArray().ToList();
        Assert.Equal(2, groups.Count);
        Assert.Equal(12, groups[0].GetProperty("id").GetInt32());
        Assert.Equal("Sports", groups[0].GetProperty("name").GetString());
        Assert.Equal(0, groups[0].GetProperty("order").GetInt32());
        Assert.Equal(1, groups[0].GetProperty("channelCount").GetInt32());
        Assert.Equal(15, groups[1].GetProperty("id").GetInt32());
        Assert.Equal("News", groups[1].GetProperty("name").GetString());
        Assert.Equal(1, groups[1].GetProperty("order").GetInt32());
        Assert.Equal(1, groups[1].GetProperty("channelCount").GetInt32());

        var channels = root.GetProperty("channels").EnumerateArray().ToList();
        Assert.Equal(2, channels.Count);

        // Sorted by channel number: 10.0 before 206.0.
        Assert.Equal(102, channels[0].GetProperty("id").GetInt32());
        Assert.Equal(10.0, channels[0].GetProperty("number").GetDouble());
        Assert.Equal("News 10", channels[0].GetProperty("name").GetString());
        Assert.Equal(JsonValueKind.Null, channels[0].GetProperty("tvgId").ValueKind);
        Assert.Equal(15, channels[0].GetProperty("groupId").GetInt32());
        Assert.Equal(JsonValueKind.Null, channels[0].GetProperty("logoUrl").ValueKind);

        Assert.Equal(201, channels[1].GetProperty("id").GetInt32());
        Assert.Equal(206.0, channels[1].GetProperty("number").GetDouble());
        Assert.Equal("ESPN HD", channels[1].GetProperty("name").GetString());
        Assert.Equal("espn.us", channels[1].GetProperty("tvgId").GetString());
        Assert.Equal(12, channels[1].GetProperty("groupId").GetInt32());
        Assert.Equal("/livetv/api/v1/logos/main/88", channels[1].GetProperty("logoUrl").GetString());

        // Service account API key was sent on catalog pulls, never user credentials.
        Assert.True(dispatcharr.Requests.Count >= 2);
        Assert.All(
            dispatcharr.Requests.Where(r => r.Path.StartsWith("/api/channels/", StringComparison.Ordinal) && !r.Path.EndsWith("/cache", StringComparison.Ordinal)),
            req => Assert.Equal(MainAdminKey, req.ApiKeyHeader));
        Assert.Contains(
            dispatcharr.Requests,
            r => r.PathAndQuery == "/api/channels/channels/?channel_profile_id=1");
    }

    [Fact]
    public async Task ChannelsEndpoint_OmitsEmptyGroups_AndCountsFilteredChannelsPerGroup()
    {
        var backendsFile = WriteBackendsFile(new DispatcharrBackendConfig(
            "main",
            "Primary Dispatcharr",
            "http://127.0.0.1:19191",
            _mainKeyFile,
            ChannelProfileId: 1));

        var dispatcharr = new FakeDispatcharrHttp();
        dispatcharr.SetBackendResponse(
            "main",
            """
            [
              {"id":12,"name":"Sports","channel_count":99},
              {"id":15,"name":"News","channel_count":1},
              {"id":20,"name":"Empty","channel_count":77}
            ]
            """,
            """
            [
              {"id":201,"uuid":"u201","channel_number":206,"name":"ESPN","channel_group_id":12,"hidden_from_output":false},
              {"id":202,"uuid":"u202","channel_number":207,"name":"FS1","channel_group_id":12,"hidden_from_output":false},
              {"id":203,"uuid":"u203","channel_number":10,"name":"CNN","channel_group_id":15,"hidden_from_output":false},
              {"id":204,"uuid":"u204","channel_number":11,"name":"Hidden News","channel_group_id":15,"hidden_from_output":true},
              {"id":205,"uuid":"u205","channel_number":12,"name":"Ungrouped","channel_group_id":0,"hidden_from_output":false}
            ]
            """);

        using var factory = CreateFactory(backendsFile, dispatcharr);
        await EnableUserAsync(factory, "42", "alice", "main");

        using var aliceClient = CreateClientForPort(factory, PublicPort, AliceToken);
        using var response = await aliceClient.GetAsync("/livetv/api/v1/channels");

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);

        using var doc = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        var root = doc.RootElement;

        var groups = root.GetProperty("groups").EnumerateArray().ToList();
        Assert.Equal(2, groups.Count);
        Assert.Equal(12, groups[0].GetProperty("id").GetInt32());
        Assert.Equal("Sports", groups[0].GetProperty("name").GetString());
        Assert.Equal(0, groups[0].GetProperty("order").GetInt32());
        Assert.Equal(2, groups[0].GetProperty("channelCount").GetInt32());
        Assert.Equal(15, groups[1].GetProperty("id").GetInt32());
        Assert.Equal("News", groups[1].GetProperty("name").GetString());
        Assert.Equal(1, groups[1].GetProperty("order").GetInt32());
        Assert.Equal(1, groups[1].GetProperty("channelCount").GetInt32());

        var channels = root.GetProperty("channels").EnumerateArray().ToList();
        Assert.Equal(4, channels.Count);
        Assert.DoesNotContain(channels, static c => c.GetProperty("name").GetString() == "Hidden News");
        Assert.Contains(channels, static c => c.GetProperty("groupId").GetInt32() == 0);
    }

    [Fact]
    public async Task ChannelsEndpoint_SharesSnapshotAcrossUsers_HasStableETag_AndHonoursIfNoneMatch304()
    {
        var backendsFile = WriteBackendsFile(new DispatcharrBackendConfig(
            "main",
            "Primary Dispatcharr",
            "http://127.0.0.1:19191",
            _mainKeyFile,
            ChannelProfileId: 1));

        var dispatcharr = new FakeDispatcharrHttp();
        var ch1 = """{"id":201,"uuid":"u1","channel_number":206,"name":"ESPN","tvg_id":"espn.us","channel_group_id":12,"logo_id":88,"hidden_from_output":false}""";
        var ch2 = """{"id":202,"uuid":"u2","channel_number":10,"name":"CNN","tvg_id":"cnn.us","channel_group_id":15,"logo_id":89,"hidden_from_output":false}""";
        dispatcharr.SetBackendResponse("main", LoadFixture("categories.json"), $"[{ch1},{ch2}]");

        using var factory = CreateFactory(backendsFile, dispatcharr);
        await EnableUserAsync(factory, "42", "alice", "main");
        await EnableUserAsync(factory, "43", "bob", "main");

        var requestsAfterStartup = dispatcharr.CatalogPullCount("main");

        using var aliceClient = CreateClientForPort(factory, PublicPort, AliceToken);
        using var bobClient = CreateClientForPort(factory, PublicPort, BobToken);

        // Multiple users hit /channels: zero additional Dispatcharr pulls.
        using var aliceRes = await aliceClient.GetAsync("/livetv/api/v1/channels");
        using var bobRes = await bobClient.GetAsync("/livetv/api/v1/channels");
        Assert.Equal(HttpStatusCode.OK, aliceRes.StatusCode);
        Assert.Equal(HttpStatusCode.OK, bobRes.StatusCode);
        Assert.Equal(requestsAfterStartup, dispatcharr.CatalogPullCount("main"));

        using var aliceDoc = JsonDocument.Parse(await aliceRes.Content.ReadAsStringAsync());
        var etag1 = aliceDoc.RootElement.GetProperty("etag").GetString()!;

        // Reorder channels on Dispatcharr with identical data -> SHA-1 ETag stays identical.
        dispatcharr.SetBackendResponse("main", LoadFixture("categories.json"), $"[{ch2},{ch1}]");
        var catalog = factory.Services.GetRequiredService<IChannelCatalog>();
        var refreshSame = await catalog.RefreshBackendAsync("main");
        Assert.True(refreshSame.Succeeded);
        Assert.Equal(etag1, refreshSame.Snapshot!.ETag);

        // If-None-Match (quoted, unquoted, weak, and multi-tag) -> 304 Not Modified.
        foreach (var headerValue in new[]
                 {
                     $"\"{etag1}\"",
                     etag1,
                     $"W/\"{etag1}\"",
                     $"\"other-etag\", \"{etag1}\"",
                 })
        {
            using var req = new HttpRequestMessage(HttpMethod.Get, "/livetv/api/v1/channels");
            req.Headers.TryAddWithoutValidation("If-None-Match", headerValue);
            using var res304 = await aliceClient.SendAsync(req);
            Assert.Equal(HttpStatusCode.NotModified, res304.StatusCode);
            Assert.Equal($"\"{etag1}\"", res304.Headers.ETag?.Tag);
            Assert.Empty(await res304.Content.ReadAsByteArrayAsync());
        }

        // Mutate channel name -> ETag changes and old If-None-Match returns 200.
        var ch1Updated = """{"id":201,"uuid":"u1","channel_number":206,"name":"ESPN 2","tvg_id":"espn.us","channel_group_id":12,"logo_id":88,"hidden_from_output":false}""";
        dispatcharr.SetBackendResponse("main", LoadFixture("categories.json"), $"[{ch2},{ch1Updated}]");
        var refreshChanged = await catalog.RefreshBackendAsync("main");
        Assert.True(refreshChanged.Succeeded);
        var etag2 = refreshChanged.Snapshot!.ETag;
        Assert.NotEqual(etag1, etag2);

        using (var staleReq = new HttpRequestMessage(HttpMethod.Get, "/livetv/api/v1/channels"))
        {
            staleReq.Headers.TryAddWithoutValidation("If-None-Match", $"\"{etag1}\"");
            using var res200 = await aliceClient.SendAsync(staleReq);
            Assert.Equal(HttpStatusCode.OK, res200.StatusCode);
            Assert.Equal($"\"{etag2}\"", res200.Headers.ETag?.Tag);
        }
    }

    [Fact]
    public async Task ChannelCatalog_RefreshesEvery10MinutesAndOnAdminDemand_WithPerBackendIsolation()
    {
        var backendsFile = WriteBackendsFile(
            new DispatcharrBackendConfig("alpha", "Alpha", "http://127.0.0.1:19191", _mainKeyFile, 1),
            new DispatcharrBackendConfig("beta", "Beta", "http://127.0.0.1:19192", _betaKeyFile, 2));

        var clock = new TestTimeProvider(new DateTimeOffset(2026, 12, 3, 12, 0, 0, TimeSpan.Zero));
        var dispatcharr = new FakeDispatcharrHttp();
        dispatcharr.SetBackendResponse(
            "alpha",
            """[{"id":1,"name":"Alpha Group","channel_count":1}]""",
            """[{"id":10,"uuid":"a10","channel_number":10,"name":"Alpha TV","channel_group_id":1,"logo_id":501}]""");
        dispatcharr.SetBackendResponse(
            "beta",
            """[{"id":2,"name":"Beta Group","channel_count":1}]""",
            """[{"id":20,"uuid":"b20","channel_number":20,"name":"Beta TV","channel_group_id":2,"logo_id":502}]""");

        using var factory = CreateFactory(backendsFile, dispatcharr, clock);
        await EnableUserAsync(factory, "42", "alice", "alpha");
        await EnableUserAsync(factory, "44", "charlie", "beta");

        var alphaPullsAfterStart = dispatcharr.CatalogPullCount("alpha");
        var betaPullsAfterStart = dispatcharr.CatalogPullCount("beta");
        Assert.Equal(1, alphaPullsAfterStart);
        Assert.Equal(1, betaPullsAfterStart);

        // Before 10 minutes: no periodic refresh.
        clock.Advance(TimeSpan.FromMinutes(9) + TimeSpan.FromSeconds(59));
        await Task.Delay(50);
        Assert.Equal(1, dispatcharr.CatalogPullCount("alpha"));
        Assert.Equal(1, dispatcharr.CatalogPullCount("beta"));

        // At 10 minutes: both backends refresh once.
        clock.Advance(TimeSpan.FromSeconds(1));
        await WaitUntilAsync(
            () => dispatcharr.CatalogPullCount("alpha") == 2 && dispatcharr.CatalogPullCount("beta") == 2);

        // User routing is strictly per-backend.
        using var aliceClient = CreateClientForPort(factory, PublicPort, AliceToken);
        using var charlieClient = CreateClientForPort(factory, PublicPort, CharlieToken);

        using (var alphaRes = await aliceClient.GetAsync("/livetv/api/v1/channels"))
        using (var alphaDoc = JsonDocument.Parse(await alphaRes.Content.ReadAsStringAsync()))
        {
            var ch = Assert.Single(alphaDoc.RootElement.GetProperty("channels").EnumerateArray());
            Assert.Equal("Alpha TV", ch.GetProperty("name").GetString());
            Assert.Equal("/livetv/api/v1/logos/alpha/501", ch.GetProperty("logoUrl").GetString());
        }

        using (var betaRes = await charlieClient.GetAsync("/livetv/api/v1/channels"))
        using (var betaDoc = JsonDocument.Parse(await betaRes.Content.ReadAsStringAsync()))
        {
            var ch = Assert.Single(betaDoc.RootElement.GetProperty("channels").EnumerateArray());
            Assert.Equal("Beta TV", ch.GetProperty("name").GetString());
            Assert.Equal("/livetv/api/v1/logos/beta/502", ch.GetProperty("logoUrl").GetString());
        }

        // Admin demand refresh on alpha only touches alpha (and is refused on public port / non-admin).
        using var publicAdminAttempt = CreateClientForPort(factory, PublicPort, AdminToken);
        using (var pubRefresh = await publicAdminAttempt.PostAsync("/admin/api/backends/alpha/refresh", content: null))
        {
            Assert.Equal(HttpStatusCode.NotFound, pubRefresh.StatusCode);
        }

        using (var nonAdminAttempt = CreateClientForPort(factory, AdminPort, AliceToken))
        using (var nonAdminRefresh = await nonAdminAttempt.PostAsync("/admin/api/backends/alpha/refresh", content: null))
        {
            Assert.Equal(HttpStatusCode.Forbidden, nonAdminRefresh.StatusCode);
        }

        dispatcharr.SetBackendResponse(
            "alpha",
            """[{"id":1,"name":"Alpha Group","channel_count":1}]""",
            """[{"id":10,"uuid":"a10","channel_number":10,"name":"Alpha TV Updated","channel_group_id":1,"logo_id":501}]""");

        using var adminClient = CreateClientForPort(factory, AdminPort, AdminToken);
        using var refreshRes = await adminClient.PostAsync("/admin/api/backends/alpha/refresh", content: null);
        Assert.Equal(HttpStatusCode.OK, refreshRes.StatusCode);
        Assert.Equal(3, dispatcharr.CatalogPullCount("alpha"));
        Assert.Equal(2, dispatcharr.CatalogPullCount("beta"));

        using var refreshDoc = JsonDocument.Parse(await refreshRes.Content.ReadAsStringAsync());
        Assert.Equal("alpha", refreshDoc.RootElement.GetProperty("backendId").GetString());
        Assert.False(refreshDoc.RootElement.GetProperty("stale").GetBoolean());

        using var alphaUpdated = await aliceClient.GetAsync("/livetv/api/v1/channels");
        Assert.Contains("Alpha TV Updated", await alphaUpdated.Content.ReadAsStringAsync(), StringComparison.Ordinal);

        // Alpha failing leaves beta healthy and unaffected.
        dispatcharr.FailBackend("alpha", HttpStatusCode.ServiceUnavailable);
        using var failedRefresh = await adminClient.PostAsync("/admin/api/backends/alpha/refresh", content: null);
        Assert.Equal(HttpStatusCode.ServiceUnavailable, failedRefresh.StatusCode);

        using var betaStillHealthy = await charlieClient.GetAsync("/livetv/api/v1/channels");
        Assert.Equal(HttpStatusCode.OK, betaStillHealthy.StatusCode);
        using var betaHealthyDoc = JsonDocument.Parse(await betaStillHealthy.Content.ReadAsStringAsync());
        Assert.False(betaHealthyDoc.RootElement.TryGetProperty("stale", out _));
    }

    [Fact]
    public async Task ChannelCatalog_RetainsLastSnapshotWithStaleTrueOnFailure_And503WhenNeverPopulated()
    {
        var backendsFile = WriteBackendsFile(
            new DispatcharrBackendConfig("main", "Main", "http://127.0.0.1:19191", _mainKeyFile, 1),
            new DispatcharrBackendConfig("down", "Down", "http://127.0.0.1:19192", _betaKeyFile, 1));

        var dispatcharr = new FakeDispatcharrHttp();
        dispatcharr.SetBackendResponse(
            "main",
            LoadFixture("categories.json"),
            LoadFixture("channels-profile-1.json"));
        dispatcharr.FailBackend("down", HttpStatusCode.BadGateway);

        using var factory = CreateFactory(backendsFile, dispatcharr);
        await EnableUserAsync(factory, "42", "alice", "main");
        await EnableUserAsync(factory, "43", "bob", "down");

        using var aliceClient = CreateClientForPort(factory, PublicPort, AliceToken);
        using var bobClient = CreateClientForPort(factory, PublicPort, BobToken);
        using var adminClient = CreateClientForPort(factory, AdminPort, AdminToken);

        // Never-populated backend -> 503 catalog_unavailable.
        using (var downRes = await bobClient.GetAsync("/livetv/api/v1/channels"))
        {
            Assert.Equal(HttpStatusCode.ServiceUnavailable, downRes.StatusCode);
            Assert.Equal(GatewayProblemCodes.CatalogUnavailable, await ReadProblemCodeAsync(downRes));
        }

        // Initial populated snapshot on main.
        string initialEtag;
        using (var initialRes = await aliceClient.GetAsync("/livetv/api/v1/channels"))
        {
            Assert.Equal(HttpStatusCode.OK, initialRes.StatusCode);
            using var doc = JsonDocument.Parse(await initialRes.Content.ReadAsStringAsync());
            initialEtag = doc.RootElement.GetProperty("etag").GetString()!;
            Assert.False(doc.RootElement.TryGetProperty("stale", out _));
        }

        // Backend goes down -> retains last snapshot and adds stale: true.
        dispatcharr.FailBackend("main", HttpStatusCode.InternalServerError);
        using (var adminRefresh = await adminClient.PostAsync("/admin/api/backends/main/refresh", content: null))
        {
            Assert.Equal(HttpStatusCode.ServiceUnavailable, adminRefresh.StatusCode);
        }

        using (var staleRes = await aliceClient.GetAsync("/livetv/api/v1/channels"))
        {
            Assert.Equal(HttpStatusCode.OK, staleRes.StatusCode);
            using var doc = JsonDocument.Parse(await staleRes.Content.ReadAsStringAsync());
            Assert.Equal(initialEtag, doc.RootElement.GetProperty("etag").GetString());
            Assert.True(doc.RootElement.GetProperty("stale").GetBoolean());
            var ch = Assert.Single(doc.RootElement.GetProperty("channels").EnumerateArray());
            Assert.Equal("ESPN HD", ch.GetProperty("name").GetString());
        }

        using (var backendsRes = await adminClient.GetAsync("/admin/api/backends"))
        using (var backendsDoc = JsonDocument.Parse(await backendsRes.Content.ReadAsStringAsync()))
        {
            var mainStatus = backendsDoc.RootElement.GetProperty("backends")
                .EnumerateArray()
                .Single(b => b.GetProperty("id").GetString() == "main");
            Assert.True(mainStatus.GetProperty("catalogStale").GetBoolean());
            Assert.NotEqual(JsonValueKind.Null, mainStatus.GetProperty("catalogAgeSeconds").ValueKind);
        }

        // Recovery clears stale flag.
        dispatcharr.SetBackendResponse(
            "main",
            LoadFixture("categories.json"),
            LoadFixture("channels-profile-1.json"));
        using (var recoverRefresh = await adminClient.PostAsync("/admin/api/backends/main/refresh", content: null))
        {
            Assert.Equal(HttpStatusCode.OK, recoverRefresh.StatusCode);
        }

        using (var recoveredRes = await aliceClient.GetAsync("/livetv/api/v1/channels"))
        {
            Assert.Equal(HttpStatusCode.OK, recoveredRes.StatusCode);
            using var doc = JsonDocument.Parse(await recoveredRes.Content.ReadAsStringAsync());
            Assert.Equal(initialEtag, doc.RootElement.GetProperty("etag").GetString());
            Assert.False(doc.RootElement.TryGetProperty("stale", out _));
        }
    }

    [Fact]
    public async Task LogoProxyAndDiskCache_ServesPublicHeaders_EnforcesLruAndBackendIsolation_AndCoalescesRaces()
    {
        Assert.Equal(200L * 1024 * 1024, ChannelCatalogOptions.DefaultLogoCacheMaxBytes);
        Assert.Equal(86400, ChannelCatalogOptions.DefaultLogoMaxAgeSeconds);

        var pngA = Enumerable.Range(1, 180).Select(static i => (byte)(i & 0xFF)).ToArray();
        var pngB = Enumerable.Range(1, 180).Select(static i => (byte)((i * 3) & 0xFF)).ToArray();
        var pngC = Enumerable.Range(1, 180).Select(static i => (byte)((i * 7) & 0xFF)).ToArray();
        var pngBeta88 = Enumerable.Range(1, 120).Select(static i => (byte)(0xAA ^ (i & 0x3F))).ToArray();

        // Each .logo record adds 6 + "image/png".Length (9) = 15 bytes overhead -> 195 bytes per logo.
        // Cap at 420 bytes fits 2 logos (390 bytes) and forces eviction on the 3rd (585 > 420).
        const long testCapBytes = 420;

        var backendsFile = WriteBackendsFile(
            new DispatcharrBackendConfig("main", "Main", "http://127.0.0.1:19191", _mainKeyFile, 1),
            new DispatcharrBackendConfig("beta", "Beta", "http://127.0.0.1:19192", _betaKeyFile, 1));

        var clock = new TestTimeProvider(new DateTimeOffset(2026, 12, 3, 12, 0, 0, TimeSpan.Zero));
        var dispatcharr = new FakeDispatcharrHttp();
        dispatcharr.SetBackendResponse("main", LoadFixture("categories.json"), LoadFixture("channels-profile-1.json"));
        dispatcharr.SetBackendResponse("beta", LoadFixture("categories.json"), LoadFixture("channels-profile-1.json"));
        dispatcharr.SetLogo("main", 1, pngA, "image/png");
        dispatcharr.SetLogo("main", 2, pngB, "image/png");
        dispatcharr.SetLogo("main", 3, pngC, "image/webp");
        dispatcharr.SetLogo("beta", 1, pngBeta88, "image/jpeg");

        using (var factory = CreateFactory(backendsFile, dispatcharr, clock, logoMaxBytes: testCapBytes))
        {
            // No Authorization header required on logo proxy.
            using var anonClient = CreateClientForPort(factory, PublicPort, token: null);

            // Concurrent cold race for main/1 coalesces to exactly 1 upstream fetch.
            var raceGate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            dispatcharr.PauseLogo("main", 1, raceGate.Task);

            var parallelTasks = Enumerable.Range(0, 16)
                .Select(_ => anonClient.GetAsync("/livetv/api/v1/logos/main/1"))
                .ToArray();

            await WaitUntilAsync(() => dispatcharr.LogoFetchCount("main", 1) == 1);
            raceGate.SetResult();

            var raceResponses = await Task.WhenAll(parallelTasks);
            Assert.Equal(1, dispatcharr.LogoFetchCount("main", 1));
            foreach (var res in raceResponses)
            {
                Assert.Equal(HttpStatusCode.OK, res.StatusCode);
                Assert.Equal("image/png", res.Content.Headers.ContentType?.MediaType);
                Assert.Equal("public, max-age=86400", res.Headers.CacheControl?.ToString());
                Assert.Equal(pngA, await res.Content.ReadAsByteArrayAsync());
                res.Dispose();
            }

            // Second fetch of main/1 hits disk cache (0 additional upstream calls).
            clock.Advance(TimeSpan.FromSeconds(5));
            using (var hit1 = await anonClient.GetAsync("/livetv/api/v1/logos/main/1"))
            {
                Assert.Equal(HttpStatusCode.OK, hit1.StatusCode);
                Assert.Equal(1, dispatcharr.LogoFetchCount("main", 1));
            }

            // Fetch main/2 (cache total: 195 + 195 = 390 <= 420).
            clock.Advance(TimeSpan.FromSeconds(5));
            using (var res2 = await anonClient.GetAsync("/livetv/api/v1/logos/main/2"))
            {
                Assert.Equal(HttpStatusCode.OK, res2.StatusCode);
                Assert.Equal(pngB, await res2.Content.ReadAsByteArrayAsync());
            }

            // Touch main/1 so main/2 becomes the least-recently-used entry.
            clock.Advance(TimeSpan.FromSeconds(5));
            using (var touch1 = await anonClient.GetAsync("/livetv/api/v1/logos/main/1"))
            {
                Assert.Equal(HttpStatusCode.OK, touch1.StatusCode);
            }

            // Fetch main/3 -> evicts LRU (main/2), retaining main/1 and main/3.
            clock.Advance(TimeSpan.FromSeconds(5));
            using (var res3 = await anonClient.GetAsync("/livetv/api/v1/logos/main/3"))
            {
                Assert.Equal(HttpStatusCode.OK, res3.StatusCode);
                Assert.Equal("image/webp", res3.Content.Headers.ContentType?.MediaType);
                Assert.Equal(pngC, await res3.Content.ReadAsByteArrayAsync());
            }

            var logoCache = Assert.IsType<LogoCache>(factory.Services.GetRequiredService<ILogoCache>());
            Assert.True(logoCache.TotalCachedBytes <= testCapBytes);
            Assert.Equal(2, logoCache.CachedCount);

            // Verify disk files match LRU survival: main/1 and main/3 present, main/2 deleted.
            var logosDir = Path.Combine(_tempDir, "logos");
            var diskFiles = Directory.GetFiles(logosDir, "*.logo", SearchOption.AllDirectories)
                .Select(static p => Path.GetFileName(p)!)
                .OrderBy(static n => n, StringComparer.Ordinal)
                .ToArray();
            Assert.Equal(new[] { "1.logo", "3.logo" }, diskFiles);

            // main/1 is still a disk cache hit (even while main/2 was evicted).
            using (var hit1Again = await anonClient.GetAsync("/livetv/api/v1/logos/main/1"))
            {
                Assert.Equal(HttpStatusCode.OK, hit1Again.StatusCode);
                Assert.Equal(1, dispatcharr.LogoFetchCount("main", 1));
            }

            // Unknown backend, invalid id, and missing upstream logo -> 404 without caching.
            using (var badBackend = await anonClient.GetAsync("/livetv/api/v1/logos/unknown/1"))
            {
                Assert.Equal(HttpStatusCode.NotFound, badBackend.StatusCode);
            }

            using (var missingLogo = await anonClient.GetAsync("/livetv/api/v1/logos/main/999"))
            {
                Assert.Equal(HttpStatusCode.NotFound, missingLogo.StatusCode);
            }
        }

        // Restart persistence & backend isolation: new factory on same $DATA/logos serves main/1
        // from disk even if Dispatcharr fails, while beta/1 fetches beta's distinct logo.
        dispatcharr.FailLogos("main", HttpStatusCode.ServiceUnavailable);
        using (var restartedFactory = CreateFactory(backendsFile, dispatcharr, clock, logoMaxBytes: testCapBytes))
        {
            using var anonClient = CreateClientForPort(restartedFactory, PublicPort, token: null);

            using var persistedHit = await anonClient.GetAsync("/livetv/api/v1/logos/main/1");
            Assert.Equal(HttpStatusCode.OK, persistedHit.StatusCode);
            Assert.Equal("image/png", persistedHit.Content.Headers.ContentType?.MediaType);
            Assert.Equal(pngA, await persistedHit.Content.ReadAsByteArrayAsync());
            Assert.Equal(1, dispatcharr.LogoFetchCount("main", 1));

            // Backend beta logoId=1 is isolated from main logoId=1.
            using var betaLogo = await anonClient.GetAsync("/livetv/api/v1/logos/beta/1");
            Assert.Equal(HttpStatusCode.OK, betaLogo.StatusCode);
            Assert.Equal("image/jpeg", betaLogo.Content.Headers.ContentType?.MediaType);
            Assert.Equal(pngBeta88, await betaLogo.Content.ReadAsByteArrayAsync());
            Assert.Equal(1, dispatcharr.LogoFetchCount("beta", 1));
        }
    }

    [Fact]
    public async Task ChannelsEndpoint_EnforcesLiveTvUserAuthAndDisabledUser()
    {
        var backendsFile = WriteBackendsFile(new DispatcharrBackendConfig(
            "main",
            "Main",
            "http://127.0.0.1:19191",
            _mainKeyFile,
            1));

        var dispatcharr = new FakeDispatcharrHttp();
        dispatcharr.SetBackendResponse(
            "main",
            LoadFixture("categories.json"),
            LoadFixture("channels-profile-1.json"));

        using var factory = CreateFactory(backendsFile, dispatcharr);

        using var unauthClient = CreateClientForPort(factory, PublicPort, token: null);
        using (var unauthRes = await unauthClient.GetAsync("/livetv/api/v1/channels"))
        {
            Assert.Equal(HttpStatusCode.Unauthorized, unauthRes.StatusCode);
            Assert.Equal(SiloAuthFailureCodes.AuthenticationRequired, await ReadProblemCodeAsync(unauthRes));
        }

        // Bob is authenticated by Silo, but not allowlisted.
        using var bobClient = CreateClientForPort(factory, PublicPort, BobToken);
        using (var notAllowlistedRes = await bobClient.GetAsync("/livetv/api/v1/channels"))
        {
            Assert.Equal(HttpStatusCode.Forbidden, notAllowlistedRes.StatusCode);
            Assert.Equal(SiloAuthFailureCodes.LiveTvNotEnabled, await ReadProblemCodeAsync(notAllowlistedRes));
        }

        // Enable Alice, confirm 200, then disable Alice -> 403.
        await EnableUserAsync(factory, "42", "alice", "main");
        using var aliceClient = CreateClientForPort(factory, PublicPort, AliceToken);
        using (var enabledRes = await aliceClient.GetAsync("/livetv/api/v1/channels"))
        {
            Assert.Equal(HttpStatusCode.OK, enabledRes.StatusCode);
        }

        using (var adminClient = CreateClientForPort(factory, AdminPort, AdminToken))
        using (var disableRes = await adminClient.PutAsJsonAsync(
                   "/admin/api/users/42",
                   new { username = "alice", enabled = false, backendId = "main", streamLimit = 2 }))
        {
            Assert.Equal(HttpStatusCode.OK, disableRes.StatusCode);
        }

        using (var disabledRes = await aliceClient.GetAsync("/livetv/api/v1/channels"))
        {
            Assert.Equal(HttpStatusCode.Forbidden, disabledRes.StatusCode);
            Assert.Equal(SiloAuthFailureCodes.LiveTvNotEnabled, await ReadProblemCodeAsync(disabledRes));
        }
    }

    [Fact]
    public async Task LogoCache_CancelledWaiterDoesNotBreakSingleflightCoalescing()
    {
        var logoBytes = new byte[] { 0x89, 0x50, 0x4E, 0x47, 0x11, 0x22, 0x33, 0x44 };
        var backendsFile = WriteBackendsFile(new DispatcharrBackendConfig(
            "main",
            "Main",
            "http://127.0.0.1:19191",
            _mainKeyFile,
            1));

        var dispatcharr = new FakeDispatcharrHttp();
        dispatcharr.SetBackendResponse("main", LoadFixture("categories.json"), LoadFixture("channels-profile-1.json"));
        dispatcharr.SetLogo("main", 77, logoBytes, "image/png");

        var gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        dispatcharr.PauseLogo("main", 77, gate.Task);

        using var factory = CreateFactory(backendsFile, dispatcharr);
        var logoCache = factory.Services.GetRequiredService<ILogoCache>();
        var backend = factory.Services.GetRequiredService<IBackendRegistry>().Find("main")!;

        using var cts1 = new CancellationTokenSource();
        var task1 = logoCache.GetLogoAsync(backend, 77, cts1.Token);
        var task2 = logoCache.GetLogoAsync(backend, 77);

        await WaitUntilAsync(() => dispatcharr.LogoFetchCount("main", 77) == 1);

        // First waiter cancels while upstream is still paused.
        await cts1.CancelAsync();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => task1);

        // Third caller arrives before upstream finishes -> must coalesce onto the same singleflight task.
        var task3 = logoCache.GetLogoAsync(backend, 77);

        gate.SetResult();
        var res2 = await task2;
        var res3 = await task3;

        Assert.Equal(1, dispatcharr.LogoFetchCount("main", 77));
        Assert.Equal(LogoFetchStatus.Found, res2.Status);
        Assert.Equal(LogoFetchStatus.Found, res3.Status);
        Assert.Equal(logoBytes, res2.Content);
        Assert.Equal(logoBytes, res3.Content);
    }

    [Fact]
    public async Task RealLoopbackHttp_ExercisesHappyAndFailurePathsWithSyntheticMocks()
    {
        var mockDispatcharrBuilder = WebApplication.CreateBuilder(new WebApplicationOptions
        {
            EnvironmentName = "Production",
        });
        var mockDispatcharrPort = AllocateFreeLoopbackPort();
        mockDispatcharrBuilder.WebHost.UseUrls($"http://127.0.0.1:{mockDispatcharrPort}");
        mockDispatcharrBuilder.Logging.ClearProviders();

        var failDispatcharr = false;
        var samplePng = new byte[] { 0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A, 0x01, 0x02 };
        var categoriesJson = LoadFixture("categories.json");
        var channelsJson = LoadFixture("channels-profile-1.json");

        await using var mockDispatcharr = mockDispatcharrBuilder.Build();
        mockDispatcharr.MapGet("/api/channels/groups/", (HttpRequest req) =>
        {
            if (Volatile.Read(ref failDispatcharr))
            {
                return Results.StatusCode(StatusCodes.Status503ServiceUnavailable);
            }

            if (req.Headers["X-API-Key"].ToString() != MainAdminKey)
            {
                return Results.Unauthorized();
            }

            return Results.Text(categoriesJson, "application/json");
        });
        mockDispatcharr.MapGet("/api/channels/channels/", (HttpRequest req) =>
        {
            if (Volatile.Read(ref failDispatcharr))
            {
                return Results.StatusCode(StatusCodes.Status503ServiceUnavailable);
            }

            if (req.Headers["X-API-Key"].ToString() != MainAdminKey)
            {
                return Results.Unauthorized();
            }

            return Results.Text(channelsJson, "application/json");
        });
        mockDispatcharr.MapGet("/api/channels/logos/{id:int}/cache", (int id) =>
        {
            if (Volatile.Read(ref failDispatcharr))
            {
                return Results.StatusCode(StatusCodes.Status503ServiceUnavailable);
            }

            return id == 88
                ? Results.Bytes(samplePng, "image/png")
                : Results.NotFound();
        });

        await mockDispatcharr.StartAsync();
        try
        {
            var backendsFile = WriteBackendsFile(new DispatcharrBackendConfig(
                "main",
                "Loopback Dispatcharr",
                $"http://127.0.0.1:{mockDispatcharrPort}",
                _mainKeyFile,
                ChannelProfileId: 1));

            var realPublicPort = AllocateFreeLoopbackPort();
            var realAdminPort = AllocateFreeLoopbackPort();
            while (realAdminPort == realPublicPort)
            {
                realAdminPort = AllocateFreeLoopbackPort();
            }

            var builder = WebApplication.CreateBuilder(new WebApplicationOptions
            {
                EnvironmentName = "Production",
            });
            builder.Configuration.AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["GRAINWAVE_SILO_BASE_URL"] = "http://127.0.0.1:8095",
                ["GRAINWAVE_PUBLIC_URLS"] = $"http://127.0.0.1:{realPublicPort}",
                ["GRAINWAVE_ADMIN_URLS"] = $"http://127.0.0.1:{realAdminPort}",
                ["GRAINWAVE_DATA_DIR"] = _tempDir,
                ["GRAINWAVE_DATA_KEY_FILE"] = Path.Combine(_tempDir, "loopback.key"),
                ["GRAINWAVE_BACKENDS_FILE"] = backendsFile,
            });
            builder.Logging.ClearProviders();

            builder.Services
                .AddOptions<GatewayOptions>()
                .Configure<IConfiguration>((options, configuration) => options.Load(configuration))
                .ValidateOnStart();
            builder.Services.AddSingleton<IValidateOptions<GatewayOptions>, GatewayOptionsValidator>();
            builder.Services.AddGatewayAuthentication();
            builder.Services.AddGatewayStorage();
            builder.Services.AddDispatcharrProvisioning();
            builder.Services.AddGatewayCatalog();
            builder.Services.RemoveAll<ISiloAccountApi>();
            builder.Services.AddSingleton<ISiloAccountApi>(new SyntheticSiloAccountApi());
            builder.Services.RemoveAll<IDispatcharrProvisioner>();
            builder.Services.AddSingleton<IDispatcharrProvisioner>(new FakeProvisioner());

            builder.WebHost.ConfigureKestrel((context, kestrel) =>
            {
                var options = GatewayOptions.FromConfiguration(context.Configuration);
                KestrelListeners.Apply(kestrel, options);
            });

            await using var gateway = builder.Build();
            gateway.UseMiddleware<PublicPathBaseMiddleware>();
            gateway.UseRouting();
            gateway.UseMiddleware<FailedAuthRateLimitMiddleware>();
            gateway.UseAuthentication();
            gateway.UseAuthorization();
            gateway.MapGatewayEndpoints();
            gateway.MapAdminEndpoints();

            await gateway.StartAsync();
            try
            {
                using var http = new HttpClient();

                // Admin enables user 42 on real admin TCP port.
                using (var putReq = new HttpRequestMessage(HttpMethod.Put, $"http://127.0.0.1:{realAdminPort}/admin/api/users/42"))
                {
                    putReq.Headers.Authorization = new("Bearer", AdminToken);
                    putReq.Headers.TryAddWithoutValidation("X-Grainwave-Admin", "1");
                    putReq.Content = new StringContent(
                        """{"username":"alice","enabled":true,"backendId":"main","streamLimit":2}""",
                        Encoding.UTF8,
                        "application/json");
                    using var putRes = await http.SendAsync(putReq);
                    Assert.Equal(HttpStatusCode.OK, putRes.StatusCode);
                }

                // Happy path: GET /livetv/api/v1/channels over real TCP.
                string etag;
                using (var chReq = new HttpRequestMessage(HttpMethod.Get, $"http://127.0.0.1:{realPublicPort}/livetv/api/v1/channels"))
                {
                    chReq.Headers.Authorization = new("Bearer", AliceToken);
                    using var chRes = await http.SendAsync(chReq);
                    Assert.Equal(HttpStatusCode.OK, chRes.StatusCode);
                    using var doc = JsonDocument.Parse(await chRes.Content.ReadAsStringAsync());
                    etag = doc.RootElement.GetProperty("etag").GetString()!;
                    var ch = Assert.Single(doc.RootElement.GetProperty("channels").EnumerateArray());
                    Assert.Equal("/livetv/api/v1/logos/main/88", ch.GetProperty("logoUrl").GetString());
                }

                // Happy path: If-None-Match -> 304 over real TCP.
                using (var notModReq = new HttpRequestMessage(HttpMethod.Get, $"http://127.0.0.1:{realPublicPort}/livetv/api/v1/channels"))
                {
                    notModReq.Headers.Authorization = new("Bearer", AliceToken);
                    notModReq.Headers.TryAddWithoutValidation("If-None-Match", $"\"{etag}\"");
                    using var notModRes = await http.SendAsync(notModReq);
                    Assert.Equal(HttpStatusCode.NotModified, notModRes.StatusCode);
                }

                // Happy path: unauthenticated logo proxy -> 200 with public Cache-Control.
                using (var logoRes = await http.GetAsync($"http://127.0.0.1:{realPublicPort}/livetv/api/v1/logos/main/88"))
                {
                    Assert.Equal(HttpStatusCode.OK, logoRes.StatusCode);
                    Assert.Equal("public, max-age=86400", logoRes.Headers.CacheControl?.ToString());
                    Assert.Equal(samplePng, await logoRes.Content.ReadAsByteArrayAsync());
                }

                // Failure path: Dispatcharr goes down -> admin refresh returns 503, channels keeps snapshot with stale: true.
                Volatile.Write(ref failDispatcharr, true);
                using (var refreshReq = new HttpRequestMessage(HttpMethod.Post, $"http://127.0.0.1:{realAdminPort}/admin/api/backends/main/refresh"))
                {
                    refreshReq.Headers.Authorization = new("Bearer", AdminToken);
                    refreshReq.Headers.TryAddWithoutValidation("X-Grainwave-Admin", "1");
                    using var refreshRes = await http.SendAsync(refreshReq);
                    Assert.Equal(HttpStatusCode.ServiceUnavailable, refreshRes.StatusCode);
                }

                using (var staleReq = new HttpRequestMessage(HttpMethod.Get, $"http://127.0.0.1:{realPublicPort}/livetv/api/v1/channels"))
                {
                    staleReq.Headers.Authorization = new("Bearer", AliceToken);
                    using var staleRes = await http.SendAsync(staleReq);
                    Assert.Equal(HttpStatusCode.OK, staleRes.StatusCode);
                    using var staleDoc = JsonDocument.Parse(await staleRes.Content.ReadAsStringAsync());
                    Assert.True(staleDoc.RootElement.GetProperty("stale").GetBoolean());
                    Assert.Equal(etag, staleDoc.RootElement.GetProperty("etag").GetString());
                }

                // Cached logo still serves 200 from disk; uncached logo returns 503.
                using (var cachedLogoRes = await http.GetAsync($"http://127.0.0.1:{realPublicPort}/livetv/api/v1/logos/main/88"))
                {
                    Assert.Equal(HttpStatusCode.OK, cachedLogoRes.StatusCode);
                    Assert.Equal(samplePng, await cachedLogoRes.Content.ReadAsByteArrayAsync());
                }

                using (var uncachedLogoRes = await http.GetAsync($"http://127.0.0.1:{realPublicPort}/livetv/api/v1/logos/main/99"))
                {
                    Assert.Equal(HttpStatusCode.ServiceUnavailable, uncachedLogoRes.StatusCode);
                }
            }
            finally
            {
                await gateway.StopAsync();
            }
        }
        finally
        {
            await mockDispatcharr.StopAsync();
        }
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

    private string WriteBackendsFile(params DispatcharrBackendConfig[] backends)
    {
        var path = Path.Combine(_tempDir, $"backends-{Guid.NewGuid():N}.json");
        var payload = backends.Select(static b => new
        {
            id = b.Id,
            name = b.Name,
            baseUrl = b.BaseUrl,
            adminApiKeyFile = b.AdminApiKeyFile,
            channelProfileId = b.ChannelProfileId,
        });
        File.WriteAllText(path, JsonSerializer.Serialize(payload));
        return path;
    }

    private WebApplicationFactory<Program> CreateFactory(
        string backendsFile,
        FakeDispatcharrHttp dispatcharr,
        TimeProvider? clock = null,
        long? logoMaxBytes = null)
    {
        return new WebApplicationFactory<Program>().WithWebHostBuilder(builder =>
        {
            builder.ConfigureAppConfiguration((_, configuration) =>
                configuration.AddInMemoryCollection(new Dictionary<string, string?>
                {
                    ["GRAINWAVE_SILO_BASE_URL"] = "http://127.0.0.1:8095",
                    ["GRAINWAVE_PUBLIC_URLS"] = $"http://127.0.0.1:{PublicPort}",
                    ["GRAINWAVE_ADMIN_URLS"] = $"http://127.0.0.1:{AdminPort}",
                    ["GRAINWAVE_DATA_DIR"] = _tempDir,
                    ["GRAINWAVE_DATA_KEY_FILE"] = Path.Combine(_tempDir, "data.key"),
                    ["GRAINWAVE_BACKENDS_FILE"] = backendsFile,
                }));

            builder.ConfigureTestServices(services =>
            {
                services.RemoveAll<ISiloAccountApi>();
                services.AddSingleton<ISiloAccountApi>(new SyntheticSiloAccountApi());
                services.RemoveAll<IDispatcharrProvisioner>();
                services.AddSingleton<IDispatcharrProvisioner>(new FakeProvisioner());
                services.AddSingleton<IStartupFilter, SimulatedListenerPortStartupFilter>();

                services.RemoveAll<IDispatcharrClient>();
                services.AddSingleton<IDispatcharrClient>(provider =>
                    new DispatcharrClient(
                        new HttpClient(dispatcharr),
                        provider.GetRequiredService<ILogger<DispatcharrClient>>()));

                if (clock is not null)
                {
                    services.Replace(ServiceDescriptor.Singleton(clock));
                }

                if (logoMaxBytes.HasValue)
                {
                    services.Configure<ChannelCatalogOptions>(options =>
                        options.LogoCacheMaxBytes = logoMaxBytes.Value);
                }
            });
        });
    }

    private static async Task EnableUserAsync(
        WebApplicationFactory<Program> factory,
        string siloUserId,
        string username,
        string backendId)
    {
        using var adminClient = CreateClientForPort(factory, AdminPort, AdminToken);
        using var res = await adminClient.PutAsJsonAsync(
            $"/admin/api/users/{siloUserId}",
            new { username, enabled = true, backendId, streamLimit = 2 });
        Assert.Equal(HttpStatusCode.OK, res.StatusCode);
    }

    private static HttpClient CreateClientForPort(
        WebApplicationFactory<Program> factory,
        int localPort,
        string? token)
    {
        var client = factory.CreateClient();
        client.DefaultRequestHeaders.Add("X-Test-Local-Port", localPort.ToString());
        if (localPort == AdminPort)
        {
            client.DefaultRequestHeaders.Add("X-Grainwave-Admin", "1");
        }
        if (token is not null)
        {
            client.DefaultRequestHeaders.Authorization = new("Bearer", token);
        }

        return client;
    }

    private static async Task<string?> ReadProblemCodeAsync(HttpResponseMessage response)
    {
        using var document = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        return document.RootElement.TryGetProperty("code", out var code) ? code.GetString() : null;
    }

    private static string LoadFixture(string name)
    {
        var path = Path.Combine(AppContext.BaseDirectory, "Fixtures", "dispatcharr", name);
        return File.ReadAllText(path);
    }

    private static async Task WaitUntilAsync(Func<bool> condition, int timeoutMs = 3000)
    {
        var deadline = DateTime.UtcNow.AddMilliseconds(timeoutMs);
        while (DateTime.UtcNow < deadline)
        {
            if (condition())
            {
                return;
            }

            await Task.Delay(10);
        }

        Assert.True(condition(), "Timed out waiting for async condition.");
    }

    private static int AllocateFreeLoopbackPort()
    {
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        return ((IPEndPoint)listener.LocalEndpoint).Port;
    }

    [GeneratedRegex("^[0-9a-f]{40}$")]
    private static partial Regex Sha1HexRegex();

    private sealed class SimulatedListenerPortStartupFilter : IStartupFilter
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

    private sealed class SyntheticSiloAccountApi : ISiloAccountApi
    {
        public Task<SiloAccountResult> GetAccountAsync(string token, CancellationToken cancellationToken)
        {
            var result = token switch
            {
                AdminToken => SiloAccountResult.Valid(AdminAccount),
                AliceToken => SiloAccountResult.Valid(AliceAccount),
                BobToken => SiloAccountResult.Valid(BobAccount),
                CharlieToken => SiloAccountResult.Valid(CharlieAccount),
                _ => SiloAccountResult.Unauthorized(),
            };

            return Task.FromResult(result);
        }
    }

    private sealed class FakeProvisioner : IDispatcharrProvisioner
    {
        private int _calls;

        public Task<DispatcharrProvisionedAccount> EnsureUserAsync(
            DispatcharrEnsureUserRequest user,
            DispatcharrBackendConfig backend,
            CancellationToken cancellationToken = default)
        {
            var call = Interlocked.Increment(ref _calls);
            return Task.FromResult(new DispatcharrProvisionedAccount(
                2000 + call,
                $"grainwave_{user.SiloUserId}",
                $"synthetic-api-key-{call}",
                $"synthetic-xc-pass-{call}"));
        }

        public Task DisableUserAsync(
            DispatcharrDisableUserRequest user,
            DispatcharrBackendConfig backend,
            CancellationToken cancellationToken = default) =>
            Task.CompletedTask;
    }

    private sealed class FakeDispatcharrHttp : HttpMessageHandler
    {
        private readonly ConcurrentDictionary<string, BackendStub> _backends = new(StringComparer.Ordinal);
        private readonly ConcurrentDictionary<string, (byte[] Bytes, string ContentType)> _logos = new(StringComparer.Ordinal);
        private readonly ConcurrentDictionary<string, Task> _logoPauses = new(StringComparer.Ordinal);
        private readonly ConcurrentDictionary<string, HttpStatusCode> _logoFailures = new(StringComparer.Ordinal);
        private readonly ConcurrentDictionary<string, int> _catalogPullCounts = new(StringComparer.Ordinal);
        private readonly ConcurrentDictionary<string, int> _logoFetchCounts = new(StringComparer.Ordinal);
        private readonly ConcurrentQueue<CapturedRequest> _requests = new();

        public IReadOnlyList<CapturedRequest> Requests => _requests.ToArray();

        public void SetBackendResponse(string backendId, string categoriesJson, string channelsJson) =>
            _backends[backendId] = new BackendStub(categoriesJson, channelsJson, FailureStatus: null);

        public void FailBackend(string backendId, HttpStatusCode status) =>
            _backends[backendId] = new BackendStub("[]", "[]", FailureStatus: status);

        public void SetLogo(string backendId, int logoId, byte[] bytes, string contentType)
        {
            var key = LogoKey(backendId, logoId);
            _logoFailures.TryRemove(key, out _);
            _logos[key] = (bytes, contentType);
        }

        public void FailLogos(string backendId, HttpStatusCode status) =>
            _logoFailures[backendId] = status;

        public void PauseLogo(string backendId, int logoId, Task gate) =>
            _logoPauses[LogoKey(backendId, logoId)] = gate;

        public int CatalogPullCount(string backendId) =>
            _catalogPullCounts.GetValueOrDefault(backendId);

        public int LogoFetchCount(string backendId, int logoId) =>
            _logoFetchCounts.GetValueOrDefault(LogoKey(backendId, logoId));

        protected override async Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request,
            CancellationToken cancellationToken)
        {
            var uri = request.RequestUri!;
            var apiKey = request.Headers.TryGetValues("X-API-Key", out var vals) ? vals.FirstOrDefault() : null;
            _requests.Enqueue(new CapturedRequest(request.Method, uri.AbsolutePath, uri.PathAndQuery, apiKey));

            var backendId = ResolveBackendId(apiKey, uri);
            var path = uri.AbsolutePath;

            if (path == "/api/channels/groups/")
            {
                _catalogPullCounts.AddOrUpdate(backendId, 1, static (_, c) => c + 1);
                return RespondCatalog(backendId, static stub => stub.CategoriesJson);
            }

            if (path == "/api/channels/channels/")
            {
                return RespondCatalog(backendId, static stub => stub.ChannelsJson);
            }

            if (path.StartsWith("/api/channels/logos/", StringComparison.Ordinal) && path.EndsWith("/cache", StringComparison.Ordinal))
            {
                var segments = path.Split('/', StringSplitOptions.RemoveEmptyEntries);
                var logoId = int.Parse(segments[3]);
                var key = LogoKey(backendId, logoId);
                _logoFetchCounts.AddOrUpdate(key, 1, static (_, c) => c + 1);

                if (_logoPauses.TryRemove(key, out var gate))
                {
                    await gate.WaitAsync(cancellationToken);
                }

                if (_logoFailures.TryGetValue(backendId, out var failStatus))
                {
                    return new HttpResponseMessage(failStatus);
                }

                if (_logos.TryGetValue(key, out var logo))
                {
                    var response = new HttpResponseMessage(HttpStatusCode.OK)
                    {
                        Content = new ByteArrayContent(logo.Bytes),
                    };
                    response.Content.Headers.ContentType = new MediaTypeHeaderValue(logo.ContentType);
                    return response;
                }

                return new HttpResponseMessage(HttpStatusCode.NotFound);
            }

            return new HttpResponseMessage(HttpStatusCode.NotFound);
        }

        private HttpResponseMessage RespondCatalog(string backendId, Func<BackendStub, string> selectJson)
        {
            if (!_backends.TryGetValue(backendId, out var stub))
            {
                return new HttpResponseMessage(HttpStatusCode.NotFound);
            }

            if (stub.FailureStatus is HttpStatusCode failure)
            {
                return new HttpResponseMessage(failure);
            }

            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(selectJson(stub), Encoding.UTF8, "application/json"),
            };
        }

        private string ResolveBackendId(string? apiKey, Uri uri)
        {
            if (uri.Port == 19192 || string.Equals(apiKey, BetaAdminKey, StringComparison.Ordinal))
            {
                return _backends.ContainsKey("down") ? "down" : "beta";
            }

            return _backends.ContainsKey("alpha") ? "alpha" : "main";
        }

        private static string LogoKey(string backendId, int logoId) => $"{backendId}:{logoId}";

        private sealed record BackendStub(string CategoriesJson, string ChannelsJson, HttpStatusCode? FailureStatus);

        public sealed record CapturedRequest(HttpMethod Method, string Path, string PathAndQuery, string? ApiKeyHeader);
    }

    private sealed class TestTimeProvider(DateTimeOffset start) : TimeProvider
    {
        private readonly Lock _lock = new();
        private readonly List<TestTimer> _timers = [];
        private DateTimeOffset _now = start;

        public override DateTimeOffset GetUtcNow()
        {
            lock (_lock)
            {
                return _now;
            }
        }

        public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period)
        {
            var timer = new TestTimer(this, callback, state, dueTime, period);
            lock (_lock)
            {
                _timers.Add(timer);
            }

            return timer;
        }

        public void Advance(TimeSpan by)
        {
            List<(TimerCallback Callback, object? State)> toFire = [];
            lock (_lock)
            {
                _now = _now.Add(by);
                foreach (var timer in _timers)
                {
                    timer.CollectDue(_now, toFire);
                }
            }

            foreach (var (callback, state) in toFire)
            {
                callback(state);
            }
        }

        internal void Remove(TestTimer timer)
        {
            lock (_lock)
            {
                _timers.Remove(timer);
            }
        }

        internal sealed class TestTimer : ITimer
        {
            private readonly TestTimeProvider _owner;
            private readonly TimerCallback _callback;
            private readonly object? _state;
            private DateTimeOffset? _nextFire;
            private TimeSpan _period;
            private bool _disposed;

            public TestTimer(
                TestTimeProvider owner,
                TimerCallback callback,
                object? state,
                TimeSpan dueTime,
                TimeSpan period)
            {
                _owner = owner;
                _callback = callback;
                _state = state;
                Apply(dueTime, period, owner.GetUtcNow());
            }

            public bool Change(TimeSpan dueTime, TimeSpan period)
            {
                lock (_owner._lock)
                {
                    if (_disposed)
                    {
                        return false;
                    }

                    Apply(dueTime, period, _owner._now);
                    return true;
                }
            }

            public void CollectDue(DateTimeOffset now, List<(TimerCallback, object?)> toFire)
            {
                if (_disposed || _nextFire is null || now < _nextFire.Value)
                {
                    return;
                }

                toFire.Add((_callback, _state));
                if (_period > TimeSpan.Zero && _period != Timeout.InfiniteTimeSpan)
                {
                    _nextFire = _nextFire.Value.Add(_period);
                }
                else
                {
                    _nextFire = null;
                }
            }

            public void Dispose()
            {
                _disposed = true;
                _nextFire = null;
                _owner.Remove(this);
            }

            public ValueTask DisposeAsync()
            {
                Dispose();
                return ValueTask.CompletedTask;
            }

            private void Apply(TimeSpan dueTime, TimeSpan period, DateTimeOffset now)
            {
                _period = period;
                _nextFire = dueTime == Timeout.InfiniteTimeSpan
                    ? null
                    : now.Add(dueTime);
            }
        }
    }
}
