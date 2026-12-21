// SPDX-License-Identifier: AGPL-3.0-or-later
using System.Collections.Concurrent;
using System.Diagnostics;
using System.Globalization;
using System.IO.Compression;
using System.Net;
using System.Net.Http.Json;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using Grainwave.LiveGateway.Auth;
using Grainwave.LiveGateway.Backends;
using Grainwave.LiveGateway.Catalog;
using Grainwave.LiveGateway.Configuration;
using Grainwave.LiveGateway.Endpoints;
using Grainwave.LiveGateway.Guide;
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
using Xunit.Abstractions;

namespace Grainwave.LiveGateway.Tests;

/// <summary>
/// Task 16 windowed guide cache and endpoint contract: 15-minute background refresh over
/// now-2h..now+48h, per-channel sorted snapshots, 150 MB budget / 280-char description
/// truncation, window boundary slicing, 12 h / 400-channel query caps, gzip + ETag + 304,
/// /now, IGuideIndex, malformed row counting in /healthz, stale retention, 2500-channel
/// performance target (&lt; 60 ms median of 20), and real loopback HTTP verification.
/// </summary>
public sealed partial class GuideCacheTests(ITestOutputHelper output) : IDisposable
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

    private readonly string _tempDir = CreateTempDir();
    private readonly string _mainKeyFile = string.Empty;
    private readonly string _betaKeyFile = string.Empty;

    private static string CreateTempDir()
    {
        var dir = Path.Combine(
            Path.GetTempPath(),
            $"grainwave-guide-tests-{Guid.NewGuid():N}");
        Directory.CreateDirectory(dir);
        return dir;
    }

    private (string MainKeyFile, string BetaKeyFile) EnsureKeyFiles()
    {
        var main = string.IsNullOrEmpty(_mainKeyFile) ? Path.Combine(_tempDir, "main-admin.key") : _mainKeyFile;
        var beta = string.IsNullOrEmpty(_betaKeyFile) ? Path.Combine(_tempDir, "beta-admin.key") : _betaKeyFile;
        if (!File.Exists(main))
        {
            File.WriteAllText(main, MainAdminKey + "\n");
        }

        if (!File.Exists(beta))
        {
            File.WriteAllText(beta, BetaAdminKey + "\n");
        }

        return (main, beta);
    }

    [Fact]
    public async Task GuideCache_RefreshesEvery15MinutesOverNowMinus2hToPlus48h_SortsPerChannel_AndAvoidsPerRequestCalls()
    {
        var (mainKey, betaKey) = EnsureKeyFiles();
        var backendsFile = WriteBackendsFile(
            new DispatcharrBackendConfig("alpha", "Alpha", "http://127.0.0.1:19191", mainKey, 1),
            new DispatcharrBackendConfig("beta", "Beta", "http://127.0.0.1:19192", betaKey, 2));

        var startNow = new DateTimeOffset(2026, 12, 3, 12, 0, 0, TimeSpan.Zero);
        var clock = new TestTimeProvider(startNow);
        var dispatcharr = new FakeDispatcharrHttp();

        dispatcharr.SetBackend(
            "alpha",
            """[{"id":1,"name":"Sports","channel_count":2}]""",
            """
            [
              {"id":10,"uuid":"uuid-10","channel_number":10,"name":"ESPN","tvg_id":"espn.us","channel_group_id":1},
              {"id":11,"uuid":"uuid-11","channel_number":11,"name":"ESPN Alt","tvg_id":"espn.us","channel_group_id":1},
              {"id":12,"uuid":"uuid-12","channel_number":12,"name":"Dummy Ch","tvg_id":null,"channel_group_id":1}
            ]
            """,
            """
            {
              "data": [
                {
                  "id": "p-later",
                  "start_time": "2026-12-03T13:00:00Z",
                  "end_time": "2026-12-03T14:00:00Z",
                  "title": "NBA Countdown",
                  "sub_title": "Pregame",
                  "description": "Studio preview.",
                  "tvg_id": "espn.us",
                  "categories": ["Sports", "Basketball"],
                  "is_new": false,
                  "is_live": false,
                  "is_premiere": true
                },
                {
                  "id": "p-earlier",
                  "start_time": "2026-12-03T12:00:00Z",
                  "end_time": "2026-12-03T13:00:00Z",
                  "title": "SportsCenter",
                  "sub_title": "Live Edition",
                  "description": "Daily highlights.",
                  "tvg_id": "espn.us",
                  "category": "Sports",
                  "is_new": true,
                  "is_live": true,
                  "is_premiere": false
                },
                {
                  "id": "dummy-12",
                  "start_time": "2026-12-03T12:00:00Z",
                  "end_time": "2026-12-03T16:00:00Z",
                  "title": "Dummy Block",
                  "tvg_id": "uuid-12",
                  "is_new": false,
                  "is_live": false,
                  "is_premiere": false
                }
              ]
            }
            """);

        dispatcharr.SetBackend(
            "beta",
            """[{"id":2,"name":"News","channel_count":1}]""",
            """[{"id":20,"uuid":"uuid-20","channel_number":20,"name":"Beta News","tvg_id":"beta.us","channel_group_id":2}]""",
            """
            {
              "data": [
                {
                  "id": "b-1",
                  "start_time": "2026-12-03T12:00:00Z",
                  "end_time": "2026-12-03T13:00:00Z",
                  "title": "Beta Hour",
                  "tvg_id": "beta.us",
                  "is_live": true
                }
              ]
            }
            """);

        using var factory = CreateFactory(backendsFile, dispatcharr, clock);
        await EnableUserAsync(factory, "42", "alice", "alpha");
        await EnableUserAsync(factory, "44", "charlie", "beta");

        Assert.Equal(1, dispatcharr.GridPullCount("alpha"));
        Assert.Equal(1, dispatcharr.GridPullCount("beta"));

        var initialAlphaReq = dispatcharr.Requests.First(r => r.BackendId == "alpha" && r.Path == "/api/epg/grid/");
        Assert.Contains("start=2026-12-03T10%3A00%3A00Z", initialAlphaReq.PathAndQuery, StringComparison.Ordinal);
        Assert.Contains("end=2026-12-05T12%3A00%3A00Z", initialAlphaReq.PathAndQuery, StringComparison.Ordinal);
        Assert.Contains("channel_profile_id=1", initialAlphaReq.PathAndQuery, StringComparison.Ordinal);
        Assert.Equal(MainAdminKey, initialAlphaReq.ApiKeyHeader);

        var initialBetaReq = dispatcharr.Requests.First(r => r.BackendId == "beta" && r.Path == "/api/epg/grid/");
        Assert.Contains("channel_profile_id=2", initialBetaReq.PathAndQuery, StringComparison.Ordinal);
        Assert.Equal(BetaAdminKey, initialBetaReq.ApiKeyHeader);

        // Before 15 minutes: no periodic refresh.
        clock.Advance(TimeSpan.FromMinutes(14) + TimeSpan.FromSeconds(59));
        await Task.Delay(50);
        Assert.Equal(1, dispatcharr.GridPullCount("alpha"));
        Assert.Equal(1, dispatcharr.GridPullCount("beta"));

        // At 15 minutes: both backends refresh once with shifted now-2h..now+48h window.
        clock.Advance(TimeSpan.FromSeconds(1));
        await WaitUntilAsync(() => dispatcharr.GridPullCount("alpha") == 2 && dispatcharr.GridPullCount("beta") == 2);

        var secondAlphaReq = dispatcharr.Requests.Last(r => r.BackendId == "alpha" && r.Path == "/api/epg/grid/");
        Assert.Contains("start=2026-12-03T10%3A15%3A00Z", secondAlphaReq.PathAndQuery, StringComparison.Ordinal);
        Assert.Contains("end=2026-12-05T12%3A15%3A00Z", secondAlphaReq.PathAndQuery, StringComparison.Ordinal);

        using var aliceClient = CreateClientForPort(factory, PublicPort, AliceToken);
        using var charlieClient = CreateClientForPort(factory, PublicPort, CharlieToken);

        // Info endpoint advertises "guide" feature.
        using (var infoRes = await aliceClient.GetAsync("/livetv/api/v1/info"))
        using (var infoDoc = JsonDocument.Parse(await infoRes.Content.ReadAsStringAsync()))
        {
            var features = infoDoc.RootElement.GetProperty("features").EnumerateArray().Select(e => e.GetString()).ToList();
            Assert.Contains("channels", features);
            Assert.Contains("guide", features);
        }

        // Multiple guide + now requests make zero Dispatcharr calls and stay isolated per backend.
        var pullsBeforeQueries = dispatcharr.GridPullCount("alpha") + dispatcharr.GridPullCount("beta");
        using (var alphaRes = await aliceClient.GetAsync("/livetv/api/v1/guide?start=2026-12-03T12:00:00Z&end=2026-12-03T15:00:00Z"))
        {
            Assert.Equal(HttpStatusCode.OK, alphaRes.StatusCode);
            using var doc = JsonDocument.Parse(await alphaRes.Content.ReadAsStringAsync());
            var programmes = doc.RootElement.GetProperty("programmes");
            Assert.False(doc.RootElement.TryGetProperty("stale", out _));

            // Fan-out via tvg_id to channels 10 and 11, sorted by start time, plus dummy channel 12 via uuid.
            var ch10 = programmes.GetProperty("10").EnumerateArray().ToList();
            Assert.Equal(2, ch10.Count);
            Assert.Equal("p-earlier", ch10[0].GetProperty("id").GetString());
            Assert.Equal("SportsCenter", ch10[0].GetProperty("title").GetString());
            Assert.Equal("Live Edition", ch10[0].GetProperty("subTitle").GetString());
            Assert.Equal("Daily highlights.", ch10[0].GetProperty("desc").GetString());
            Assert.True(ch10[0].GetProperty("isLive").GetBoolean());
            Assert.True(ch10[0].GetProperty("isNew").GetBoolean());
            Assert.False(ch10[0].TryGetProperty("isPremiere", out _));
            Assert.Equal(new[] { "Sports" }, ch10[0].GetProperty("category").EnumerateArray().Select(e => e.GetString()).ToArray());

            Assert.Equal("p-later", ch10[1].GetProperty("id").GetString());
            Assert.False(ch10[1].TryGetProperty("isLive", out _));
            Assert.False(ch10[1].TryGetProperty("isNew", out _));
            Assert.True(ch10[1].GetProperty("isPremiere").GetBoolean());
            Assert.Equal(new[] { "Sports", "Basketball" }, ch10[1].GetProperty("category").EnumerateArray().Select(e => e.GetString()).ToArray());

            var ch11 = programmes.GetProperty("11").EnumerateArray().ToList();
            Assert.Equal(2, ch11.Count);

            var ch12 = programmes.GetProperty("12").EnumerateArray().ToList();
            Assert.Single(ch12);
            Assert.Equal("dummy-12", ch12[0].GetProperty("id").GetString());
            Assert.False(ch12[0].TryGetProperty("isLive", out _));
            Assert.False(ch12[0].TryGetProperty("isNew", out _));
            Assert.False(ch12[0].TryGetProperty("isPremiere", out _));
            Assert.False(programmes.TryGetProperty("20", out _));
        }

        using (var betaRes = await charlieClient.GetAsync("/livetv/api/v1/guide?start=2026-12-03T12:00:00Z&end=2026-12-03T15:00:00Z"))
        using (var betaDoc = JsonDocument.Parse(await betaRes.Content.ReadAsStringAsync()))
        {
            var programmes = betaDoc.RootElement.GetProperty("programmes");
            Assert.Single(programmes.GetProperty("20").EnumerateArray());
            Assert.False(programmes.TryGetProperty("10", out _));
        }

        Assert.Equal(pullsBeforeQueries, dispatcharr.GridPullCount("alpha") + dispatcharr.GridPullCount("beta"));
    }

    [Fact]
    public async Task GuideCache_SuperscriptTitleMarkers_AreStrippedAndOrIntoFlags()
    {
        var (mainKey, _) = EnsureKeyFiles();
        var backendsFile = WriteBackendsFile(
            new DispatcharrBackendConfig("main", "Main", "http://127.0.0.1:19191", mainKey, 1));

        var clock = new TestTimeProvider(new DateTimeOffset(2026, 12, 3, 12, 0, 0, TimeSpan.Zero));
        var dispatcharr = new FakeDispatcharrHttp();
        dispatcharr.SetBackend(
            "main",
            """[{"id":1,"name":"News","channel_count":1}]""",
            """[{"id":201,"uuid":"u201","channel_number":206,"name":"ABC","tvg_id":"abc.us","channel_group_id":1}]""",
            """
            {"data":[
              {"id":"p-news","start_time":"2026-12-03T12:00:00Z","end_time":"2026-12-03T12:30:00Z","title":"ABC World News Now  ᴺᵉʷ","tvg_id":"abc.us","is_new":false,"is_live":false},
              {"id":"p-live","start_time":"2026-12-03T12:30:00Z","end_time":"2026-12-03T13:00:00Z","title":"Good Morning Tri-State at 6am  ᴸᶦᵛᵉ","tvg_id":"abc.us","is_live":false},
              {"id":"p-plain","start_time":"2026-12-03T13:00:00Z","end_time":"2026-12-03T13:30:00Z","title":"Plain Show","tvg_id":"abc.us"}
            ]}
            """);

        using var factory = CreateFactory(backendsFile, dispatcharr, clock);
        await EnableUserAsync(factory, "42", "alice", "main");
        using var aliceClient = CreateClientForPort(factory, PublicPort, AliceToken);

        using var res = await aliceClient.GetAsync("/livetv/api/v1/guide?start=2026-12-03T12:00:00Z&end=2026-12-03T15:00:00Z&channelIds=201");
        Assert.Equal(HttpStatusCode.OK, res.StatusCode);
        using var doc = JsonDocument.Parse(await res.Content.ReadAsStringAsync());
        var programmes = doc.RootElement.GetProperty("programmes").GetProperty("201").EnumerateArray().ToList();
        Assert.Equal(3, programmes.Count);

        Assert.Equal("ABC World News Now", programmes[0].GetProperty("title").GetString());
        Assert.True(programmes[0].GetProperty("isNew").GetBoolean());
        Assert.False(programmes[0].TryGetProperty("isLive", out _));

        Assert.Equal("Good Morning Tri-State at 6am", programmes[1].GetProperty("title").GetString());
        Assert.True(programmes[1].GetProperty("isLive").GetBoolean());
        Assert.False(programmes[1].TryGetProperty("isNew", out _));

        Assert.Equal("Plain Show", programmes[2].GetProperty("title").GetString());
        Assert.False(programmes[2].TryGetProperty("isLive", out _));
        Assert.False(programmes[2].TryGetProperty("isNew", out _));
        Assert.False(programmes[2].TryGetProperty("isPremiere", out _));
    }

    [Fact]
    public async Task GuideEndpoint_BoundarySlicing_Enforces12hAnd400ChannelCaps_AndUsesFirst400ByNumberWhenOmitted()
    {
        var (mainKey, _) = EnsureKeyFiles();
        var backendsFile = WriteBackendsFile(
            new DispatcharrBackendConfig("main", "Main", "http://127.0.0.1:19191", mainKey, 1));

        var clock = new TestTimeProvider(new DateTimeOffset(2026, 12, 3, 10, 0, 0, TimeSpan.Zero));
        var dispatcharr = new FakeDispatcharrHttp();

        // Build 450 channels with channel numbers inverted vs channel IDs so "first 400 by number"
        // is distinguishable from "first 400 by id".
        var channelsList = new List<object>(450);
        for (var i = 1; i <= 450; i++)
        {
            var id = 1000 + i;
            var number = 5000.0 - i; // id=1450 -> number 4550 (lowest); id=1001 -> number 4999 (highest).
            channelsList.Add(new
            {
                id,
                uuid = $"uuid-{id}",
                channel_number = number,
                name = $"Channel {id}",
                tvg_id = $"tvg-{id}",
                channel_group_id = 1,
            });
        }

        var gridProgrammes = new object[]
        {
            // Channel 1450 (lowest number, 4550.0) boundary test programmes around 10:00..13:00.
            new { id = "ends-at-start", start_time = "2026-12-03T09:00:00Z", end_time = "2026-12-03T10:00:00Z", title = "Ends At Start", tvg_id = "tvg-1450" },
            new { id = "overlaps-start", start_time = "2026-12-03T09:30:00Z", end_time = "2026-12-03T10:30:00Z", title = "Overlaps Start", tvg_id = "tvg-1450" },
            new { id = "starts-at-start", start_time = "2026-12-03T10:00:00Z", end_time = "2026-12-03T10:30:00Z", title = "Starts At Start", tvg_id = "tvg-1450" },
            new { id = "overlaps-end", start_time = "2026-12-03T10:30:00Z", end_time = "2026-12-03T13:30:00Z", title = "Overlaps End", tvg_id = "tvg-1450" },
            new { id = "ends-at-end", start_time = "2026-12-03T12:30:00Z", end_time = "2026-12-03T13:00:00Z", title = "Ends At End", tvg_id = "tvg-1450" },
            new { id = "starts-at-end", start_time = "2026-12-03T13:00:00Z", end_time = "2026-12-03T14:00:00Z", title = "Starts At End", tvg_id = "tvg-1450" },
            // Channel 1449 has a long programme spanning across the whole window preceded by an earlier show.
            new { id = "early-finished", start_time = "2026-12-03T06:00:00Z", end_time = "2026-12-03T08:00:00Z", title = "Early", tvg_id = "tvg-1449" },
            new { id = "long-spanning", start_time = "2026-12-03T08:00:00Z", end_time = "2026-12-03T15:00:00Z", title = "Long Movie", tvg_id = "tvg-1449" },
            new { id = "short-after-long", start_time = "2026-12-03T08:30:00Z", end_time = "2026-12-03T09:00:00Z", title = "Short Early", tvg_id = "tvg-1449" },
        };

        dispatcharr.SetBackend(
            "main",
            """[{"id":1,"name":"All","channel_count":450}]""",
            JsonSerializer.Serialize(channelsList),
            JsonSerializer.Serialize(new { data = gridProgrammes }));

        using var factory = CreateFactory(backendsFile, dispatcharr, clock);
        await EnableUserAsync(factory, "42", "alice", "main");
        using var aliceClient = CreateClientForPort(factory, PublicPort, AliceToken);

        // Exact boundary slicing on 10:00..13:00.
        using (var res = await aliceClient.GetAsync("/livetv/api/v1/guide?start=2026-12-03T10:00:00Z&end=2026-12-03T13:00:00Z&channelIds=1450,1449"))
        {
            Assert.Equal(HttpStatusCode.OK, res.StatusCode);
            using var doc = JsonDocument.Parse(await res.Content.ReadAsStringAsync());
            var programmes = doc.RootElement.GetProperty("programmes");

            var ch1450Ids = programmes.GetProperty("1450").EnumerateArray().Select(e => e.GetProperty("id").GetString()!).ToArray();
            Assert.Equal(["overlaps-start", "starts-at-start", "overlaps-end", "ends-at-end"], ch1450Ids);

            var ch1449Ids = programmes.GetProperty("1449").EnumerateArray().Select(e => e.GetProperty("id").GetString()!).ToArray();
            Assert.Equal(["long-spanning"], ch1449Ids);
        }

        // Omitted channelIds returns first 400 channels ordered by channel number (1450 down to 1051).
        using (var defaultRes = await aliceClient.GetAsync("/livetv/api/v1/guide?start=2026-12-03T10:00:00Z&end=2026-12-03T13:00:00Z"))
        {
            Assert.Equal(HttpStatusCode.OK, defaultRes.StatusCode);
            using var doc = JsonDocument.Parse(await defaultRes.Content.ReadAsStringAsync());
            var keys = doc.RootElement.GetProperty("programmes").EnumerateObject().Select(p => p.Name).ToHashSet(StringComparer.Ordinal);
            Assert.Equal(400, keys.Count);
            Assert.Contains("1450", keys);
            Assert.Contains("1051", keys);
            Assert.DoesNotContain("1050", keys);
            Assert.DoesNotContain("1001", keys);
        }

        // Exact 12 h span -> 200 OK; 12 h + 1 s -> 400 invalid_request; end <= start -> 400.
        using (var maxSpanRes = await aliceClient.GetAsync("/livetv/api/v1/guide?start=2026-12-03T10:00:00Z&end=2026-12-03T22:00:00Z&channelIds=1450"))
        {
            Assert.Equal(HttpStatusCode.OK, maxSpanRes.StatusCode);
        }

        foreach (var badUrl in new[]
                 {
                     "/livetv/api/v1/guide?start=2026-12-03T10:00:00Z&end=2026-12-03T22:00:01Z&channelIds=1450",
                     "/livetv/api/v1/guide?start=2026-12-03T10:00:00Z&end=2026-12-03T10:00:00Z&channelIds=1450",
                     "/livetv/api/v1/guide?start=2026-12-03T12:00:00Z&end=2026-12-03T10:00:00Z&channelIds=1450",
                     "/livetv/api/v1/guide?start=not-a-date&end=2026-12-03T12:00:00Z&channelIds=1450",
                     "/livetv/api/v1/guide?start=2026-12-03T10:00:00Z&end=not-a-date&channelIds=1450",
                     "/livetv/api/v1/guide?start=2026-12-03T10:00:00Z&end=2026-12-03T12:00:00Z&channelIds=abc",
                     "/livetv/api/v1/guide?start=2026-12-03T10:00:00Z&end=2026-12-03T12:00:00Z&channelIds=1,,2",
                     "/livetv/api/v1/guide?start=2026-12-03T10:00:00Z&end=2026-12-03T12:00:00Z&channelIds=0",
                     "/livetv/api/v1/guide?start=2026-12-03T10:00:00Z&end=2026-12-03T12:00:00Z&channelIds="
                         + string.Join(",", Enumerable.Range(1001, 401)),
                 })
        {
            using var badRes = await aliceClient.GetAsync(badUrl);
            Assert.Equal(HttpStatusCode.BadRequest, badRes.StatusCode);
            Assert.Equal(GatewayProblemCodes.InvalidRequest, await ReadProblemCodeAsync(badRes));
        }

        // Exact 400 explicit channelIds -> 200 OK.
        using (var ok400Res = await aliceClient.GetAsync(
            "/livetv/api/v1/guide?start=2026-12-03T10:00:00Z&end=2026-12-03T12:00:00Z&channelIds="
            + string.Join(",", Enumerable.Range(1001, 400))))
        {
            Assert.Equal(HttpStatusCode.OK, ok400Res.StatusCode);
        }
    }

    [Fact]
    public async Task GuideEndpoint_ServesGzipWhenAccepted_EmitsPerRefreshSha1ETag_AndReturns304OnIfNoneMatch()
    {
        var (mainKey, _) = EnsureKeyFiles();
        var backendsFile = WriteBackendsFile(
            new DispatcharrBackendConfig("main", "Main", "http://127.0.0.1:19191", mainKey, 1));

        var clock = new TestTimeProvider(new DateTimeOffset(2026, 12, 3, 12, 0, 0, TimeSpan.Zero));
        var dispatcharr = new FakeDispatcharrHttp();
        dispatcharr.SetBackend(
            "main",
            """[{"id":1,"name":"Sports","channel_count":1}]""",
            """[{"id":201,"uuid":"u201","channel_number":206,"name":"ESPN","tvg_id":"espn.us","channel_group_id":1}]""",
            """{"data":[{"id":"p1","start_time":"2026-12-03T12:00:00Z","end_time":"2026-12-03T13:00:00Z","title":"Show 1","tvg_id":"espn.us"}]}""");

        using var factory = CreateFactory(backendsFile, dispatcharr, clock);
        await EnableUserAsync(factory, "42", "alice", "main");
        using var aliceClient = CreateClientForPort(factory, PublicPort, AliceToken);

        string etag1;
        using (var req = new HttpRequestMessage(HttpMethod.Get, "/livetv/api/v1/guide?start=2026-12-03T12:00:00Z&end=2026-12-03T15:00:00Z"))
        {
            req.Headers.TryAddWithoutValidation("Accept-Encoding", "gzip");
            using var res = await aliceClient.SendAsync(req);

            Assert.Equal(HttpStatusCode.OK, res.StatusCode);
            Assert.Contains("gzip", res.Content.Headers.ContentEncoding, StringComparer.OrdinalIgnoreCase);
            Assert.Contains("Accept-Encoding", res.Headers.Vary, StringComparer.OrdinalIgnoreCase);
            Assert.NotNull(res.Headers.ETag);

            var rawTag = res.Headers.ETag!.Tag.Trim('"');
            Assert.Matches(Sha1HexRegex(), rawTag);
            etag1 = rawTag;

            var gzipBytes = await res.Content.ReadAsByteArrayAsync();
            using var doc = DecompressGzipJson(gzipBytes);
            var item = Assert.Single(doc.RootElement.GetProperty("programmes").GetProperty("201").EnumerateArray());
            Assert.Equal("Show 1", item.GetProperty("title").GetString());
        }

        // If-None-Match for the same gzip representation (quoted, weak, *) -> 304 Not Modified.
        foreach (var tag in new[] { $"\"{etag1}\"", $"W/\"{etag1}\"", "*" })
        {
            using var req304 = new HttpRequestMessage(HttpMethod.Get, "/livetv/api/v1/guide?start=2026-12-03T12:00:00Z&end=2026-12-03T15:00:00Z");
            req304.Headers.TryAddWithoutValidation("Accept-Encoding", "gzip");
            req304.Headers.TryAddWithoutValidation("If-None-Match", tag);
            using var res304 = await aliceClient.SendAsync(req304);
            Assert.Equal(HttpStatusCode.NotModified, res304.StatusCode);
            Assert.Equal($"\"{etag1}\"", res304.Headers.ETag?.Tag);
            Assert.Contains("Accept-Encoding", res304.Headers.Vary, StringComparer.OrdinalIgnoreCase);
            Assert.Empty(await res304.Content.ReadAsByteArrayAsync());
        }

        // Uncompressed request with gzip strong ETag -> 200 OK with distinct identity ETag.
        using (var identityReq = new HttpRequestMessage(HttpMethod.Get, "/livetv/api/v1/guide?start=2026-12-03T12:00:00Z&end=2026-12-03T15:00:00Z"))
        {
            identityReq.Headers.TryAddWithoutValidation("If-None-Match", $"\"{etag1}\"");
            using var identityRes = await aliceClient.SendAsync(identityReq);
            Assert.Equal(HttpStatusCode.OK, identityRes.StatusCode);
            Assert.NotEqual($"\"{etag1}\"", identityRes.Headers.ETag?.Tag);
        }

        // Refresh with updated programme -> new snapshot + representation ETag, old If-None-Match returns 200 OK.
        var guideCache = factory.Services.GetRequiredService<IGuideCache>();
        var snapshotEtag1 = guideCache.GetSnapshot("main")!.ETag;

        dispatcharr.SetBackend(
            "main",
            """[{"id":1,"name":"Sports","channel_count":1}]""",
            """[{"id":201,"uuid":"u201","channel_number":206,"name":"ESPN","tvg_id":"espn.us","channel_group_id":1}]""",
            """{"data":[{"id":"p1","start_time":"2026-12-03T12:00:00Z","end_time":"2026-12-03T13:00:00Z","title":"Show 2","tvg_id":"espn.us"}]}""");

        var refreshResult = await guideCache.RefreshBackendAsync("main");
        Assert.True(refreshResult.Succeeded);
        Assert.NotEqual(snapshotEtag1, refreshResult.Snapshot!.ETag);

        using (var staleReq = new HttpRequestMessage(HttpMethod.Get, "/livetv/api/v1/guide?start=2026-12-03T12:00:00Z&end=2026-12-03T15:00:00Z"))
        {
            staleReq.Headers.TryAddWithoutValidation("Accept-Encoding", "gzip");
            staleReq.Headers.TryAddWithoutValidation("If-None-Match", $"\"{etag1}\"");
            using var res200 = await aliceClient.SendAsync(staleReq);
            Assert.Equal(HttpStatusCode.OK, res200.StatusCode);
            var etag2 = res200.Headers.ETag?.Tag.Trim('"');
            Assert.NotNull(etag2);
            Assert.Matches(Sha1HexRegex(), etag2);
            Assert.NotEqual(etag1, etag2);
            using var doc = DecompressGzipJson(await res200.Content.ReadAsByteArrayAsync());
            var item = Assert.Single(doc.RootElement.GetProperty("programmes").GetProperty("201").EnumerateArray());
            Assert.Equal("Show 2", item.GetProperty("title").GetString());
        }
    }

    [Fact]
    public async Task GuideEndpoint_RepresentationAwareETag_NeverReturnsFalse304AcrossWindowsChannelsCatalogEncodingOrStale()
    {
        var (mainKey, _) = EnsureKeyFiles();
        var backendsFile = WriteBackendsFile(
            new DispatcharrBackendConfig("main", "Main", "http://127.0.0.1:19191", mainKey, 1));

        var startNow = new DateTimeOffset(2026, 12, 3, 12, 0, 0, TimeSpan.Zero);
        var clock = new TestTimeProvider(startNow);
        var dispatcharr = new FakeDispatcharrHttp();

        // 450 channels with channel 10 (num 1) and channel 11 (num 2) at the front, plus 448 others.
        var channelsList = new List<object>(450)
        {
            new { id = 10, uuid = "u10", channel_number = 1.0, name = "Ch 10", tvg_id = "t10", channel_group_id = 1 },
            new { id = 11, uuid = "u11", channel_number = 2.0, name = "Ch 11", tvg_id = "t11", channel_group_id = 1 },
        };
        for (var i = 1; i <= 448; i++)
        {
            var id = 1000 + i;
            channelsList.Add(new { id, uuid = $"u{id}", channel_number = 10.0 + i, name = $"Ch {id}", tvg_id = $"t{id}", channel_group_id = 1 });
        }

        var gridJson = """
            {
              "data": [
                {"id":"p10-12","start_time":"2026-12-03T12:00:00Z","end_time":"2026-12-03T13:00:00Z","title":"Ch10 Noon","tvg_id":"t10"},
                {"id":"p10-15","start_time":"2026-12-03T15:00:00Z","end_time":"2026-12-03T16:00:00Z","title":"Ch10 Afternoon","tvg_id":"t10"},
                {"id":"p11-12","start_time":"2026-12-03T12:00:00Z","end_time":"2026-12-03T13:00:00Z","title":"Ch11 Noon","tvg_id":"t11"},
                {"id":"p1448-12","start_time":"2026-12-03T12:00:00Z","end_time":"2026-12-03T13:00:00Z","title":"Ch1448 Noon","tvg_id":"t1448"}
              ]
            }
            """;

        dispatcharr.SetBackend(
            "main",
            """[{"id":1,"name":"All","channel_count":450}]""",
            JsonSerializer.Serialize(channelsList),
            gridJson);

        using var factory = CreateFactory(backendsFile, dispatcharr, clock);
        await EnableUserAsync(factory, "42", "alice", "main");
        using var aliceClient = CreateClientForPort(factory, PublicPort, AliceToken);

        // 1. Gzip vs Identity strong validators & Vary: Accept-Encoding.
        string gzipEtag;
        using (var req = new HttpRequestMessage(HttpMethod.Get, "/livetv/api/v1/guide?start=2026-12-03T12:00:00Z&end=2026-12-03T15:00:00Z&channelIds=10,11"))
        {
            req.Headers.TryAddWithoutValidation("Accept-Encoding", "gzip");
            using var res = await aliceClient.SendAsync(req);
            Assert.Equal(HttpStatusCode.OK, res.StatusCode);
            Assert.NotNull(res.Headers.ETag);
            Assert.False(res.Headers.ETag!.IsWeak);
            Assert.Contains("Accept-Encoding", res.Headers.Vary, StringComparer.OrdinalIgnoreCase);
            Assert.Contains("gzip", res.Content.Headers.ContentEncoding, StringComparer.OrdinalIgnoreCase);
            gzipEtag = res.Headers.ETag!.Tag.Trim('"');
            Assert.Matches(Sha1HexRegex(), gzipEtag);
        }

        // Identity request presenting gzip ETag MUST return 200 OK with a different strong ETag.
        string identityEtag;
        using (var reqIdentity = new HttpRequestMessage(HttpMethod.Get, "/livetv/api/v1/guide?start=2026-12-03T12:00:00Z&end=2026-12-03T15:00:00Z&channelIds=10,11"))
        {
            reqIdentity.Headers.TryAddWithoutValidation("If-None-Match", $"\"{gzipEtag}\"");
            using var resIdentity = await aliceClient.SendAsync(reqIdentity);
            Assert.Equal(HttpStatusCode.OK, resIdentity.StatusCode);
            Assert.Empty(resIdentity.Content.Headers.ContentEncoding);
            Assert.Contains("Accept-Encoding", resIdentity.Headers.Vary, StringComparer.OrdinalIgnoreCase);
            Assert.NotNull(resIdentity.Headers.ETag);
            Assert.False(resIdentity.Headers.ETag!.IsWeak);
            identityEtag = resIdentity.Headers.ETag!.Tag.Trim('"');
            Assert.NotEqual(gzipEtag, identityEtag);
        }

        // Gzip request presenting identity ETag MUST return 200 OK with gzipEtag.
        using (var reqGzipCross = new HttpRequestMessage(HttpMethod.Get, "/livetv/api/v1/guide?start=2026-12-03T12:00:00Z&end=2026-12-03T15:00:00Z&channelIds=10,11"))
        {
            reqGzipCross.Headers.TryAddWithoutValidation("Accept-Encoding", "gzip");
            reqGzipCross.Headers.TryAddWithoutValidation("If-None-Match", $"\"{identityEtag}\"");
            using var resCross = await aliceClient.SendAsync(reqGzipCross);
            Assert.Equal(HttpStatusCode.OK, resCross.StatusCode);
            Assert.Contains("gzip", resCross.Content.Headers.ContentEncoding, StringComparer.OrdinalIgnoreCase);
            Assert.Equal($"\"{gzipEtag}\"", resCross.Headers.ETag?.Tag);
        }

        // Exact repeat (gzip and identity) -> 304 Not Modified with Vary: Accept-Encoding.
        using (var reqGzip304 = new HttpRequestMessage(HttpMethod.Get, "/livetv/api/v1/guide?start=2026-12-03T12:00:00Z&end=2026-12-03T15:00:00Z&channelIds=10,11"))
        {
            reqGzip304.Headers.TryAddWithoutValidation("Accept-Encoding", "gzip");
            reqGzip304.Headers.TryAddWithoutValidation("If-None-Match", $"\"{gzipEtag}\"");
            using var res304 = await aliceClient.SendAsync(reqGzip304);
            Assert.Equal(HttpStatusCode.NotModified, res304.StatusCode);
            Assert.Equal($"\"{gzipEtag}\"", res304.Headers.ETag?.Tag);
            Assert.Contains("Accept-Encoding", res304.Headers.Vary, StringComparer.OrdinalIgnoreCase);
        }

        using (var reqIdentity304 = new HttpRequestMessage(HttpMethod.Get, "/livetv/api/v1/guide?start=2026-12-03T12:00:00Z&end=2026-12-03T15:00:00Z&channelIds=10,11"))
        {
            reqIdentity304.Headers.TryAddWithoutValidation("If-None-Match", $"\"{identityEtag}\"");
            using var res304 = await aliceClient.SendAsync(reqIdentity304);
            Assert.Equal(HttpStatusCode.NotModified, res304.StatusCode);
            Assert.Equal($"\"{identityEtag}\"", res304.Headers.ETag?.Tag);
            Assert.Contains("Accept-Encoding", res304.Headers.Vary, StringComparer.OrdinalIgnoreCase);
        }

        // 2. Distinct explicit time windows MUST NOT return 304 for prior window's ETag.
        using (var reqNextWindow = new HttpRequestMessage(HttpMethod.Get, "/livetv/api/v1/guide?start=2026-12-03T15:00:00Z&end=2026-12-03T18:00:00Z&channelIds=10,11"))
        {
            reqNextWindow.Headers.TryAddWithoutValidation("If-None-Match", $"\"{identityEtag}\"");
            using var resNextWindow = await aliceClient.SendAsync(reqNextWindow);
            Assert.Equal(HttpStatusCode.OK, resNextWindow.StatusCode);
            Assert.NotEqual($"\"{identityEtag}\"", resNextWindow.Headers.ETag?.Tag);
            using var doc = JsonDocument.Parse(await resNextWindow.Content.ReadAsStringAsync());
            var ch10 = Assert.Single(doc.RootElement.GetProperty("programmes").GetProperty("10").EnumerateArray());
            Assert.Equal("p10-15", ch10.GetProperty("id").GetString());
        }

        // Equivalent UTC offset for the same window -> 304 Not Modified.
        using (var reqSameInstant = new HttpRequestMessage(HttpMethod.Get, "/livetv/api/v1/guide?start=2026-12-03T07:00:00-05:00&end=2026-12-03T10:00:00-05:00&channelIds=10,11"))
        {
            reqSameInstant.Headers.TryAddWithoutValidation("If-None-Match", $"\"{identityEtag}\"");
            using var resSameInstant = await aliceClient.SendAsync(reqSameInstant);
            Assert.Equal(HttpStatusCode.NotModified, resSameInstant.StatusCode);
        }

        // 3. Distinct explicit channelIds and channel ordering MUST NOT return 304.
        foreach (var chQuery in new[] { "10", "11,10" })
        {
            using var reqOtherIds = new HttpRequestMessage(HttpMethod.Get, $"/livetv/api/v1/guide?start=2026-12-03T12:00:00Z&end=2026-12-03T15:00:00Z&channelIds={chQuery}");
            reqOtherIds.Headers.TryAddWithoutValidation("If-None-Match", $"\"{identityEtag}\"");
            using var resOtherIds = await aliceClient.SendAsync(reqOtherIds);
            Assert.Equal(HttpStatusCode.OK, resOtherIds.StatusCode);
            Assert.NotEqual($"\"{identityEtag}\"", resOtherIds.Headers.ETag?.Tag);
        }

        // 4. Clock-advanced default window (omitted start/end) MUST NOT return 304 when clock advances.
        string defaultWindowEtag;
        using (var reqDefault1 = new HttpRequestMessage(HttpMethod.Get, "/livetv/api/v1/guide?channelIds=10"))
        using (var resDefault1 = await aliceClient.SendAsync(reqDefault1))
        {
            Assert.Equal(HttpStatusCode.OK, resDefault1.StatusCode);
            defaultWindowEtag = resDefault1.Headers.ETag!.Tag.Trim('"');
        }

        clock.Advance(TimeSpan.FromMinutes(30)); // 12:30Z -> default window shifts to 12:30..15:30 (picks up p10-15!).
        using (var reqDefault2 = new HttpRequestMessage(HttpMethod.Get, "/livetv/api/v1/guide?channelIds=10"))
        {
            reqDefault2.Headers.TryAddWithoutValidation("If-None-Match", $"\"{defaultWindowEtag}\"");
            using var resDefault2 = await aliceClient.SendAsync(reqDefault2);
            Assert.Equal(HttpStatusCode.OK, resDefault2.StatusCode);
            Assert.NotEqual($"\"{defaultWindowEtag}\"", resDefault2.Headers.ETag?.Tag);
            using var doc = JsonDocument.Parse(await resDefault2.Content.ReadAsStringAsync());
            var ids = doc.RootElement.GetProperty("programmes").GetProperty("10").EnumerateArray().Select(e => e.GetProperty("id").GetString()!).ToArray();
            Assert.Equal(["p10-12", "p10-15"], ids);
        }

        // 5. Changed catalog default selection & ordering (omitted channelIds) MUST NOT return 304.
        string catalogDefaultEtag1;
        using (var reqCatalog1 = new HttpRequestMessage(HttpMethod.Get, "/livetv/api/v1/guide?start=2026-12-03T12:00:00Z&end=2026-12-03T15:00:00Z"))
        using (var resCatalog1 = await aliceClient.SendAsync(reqCatalog1))
        {
            Assert.Equal(HttpStatusCode.OK, resCatalog1.StatusCode);
            catalogDefaultEtag1 = resCatalog1.Headers.ETag!.Tag.Trim('"');
            using var doc = JsonDocument.Parse(await resCatalog1.Content.ReadAsStringAsync());
            var keys = doc.RootElement.GetProperty("programmes").EnumerateObject().Select(p => p.Name).ToList();
            Assert.Equal("10", keys[0]);
            Assert.Equal("11", keys[1]);
            Assert.DoesNotContain("1448", keys);
        }

        // Reorder Ch 11 ahead of Ch 10 and move Ch 1448 into first 400 in catalog WITHOUT refreshing GuideCache.
        channelsList[0] = new { id = 10, uuid = "u10", channel_number = 5.0, name = "Ch 10", tvg_id = "t10", channel_group_id = 1 };
        channelsList[1] = new { id = 11, uuid = "u11", channel_number = 1.0, name = "Ch 11", tvg_id = "t11", channel_group_id = 1 };
        channelsList[^1] = new { id = 1448, uuid = "u1448", channel_number = 0.5, name = "Ch 1448", tvg_id = "t1448", channel_group_id = 1 };
        dispatcharr.SetBackend(
            "main",
            """[{"id":1,"name":"All","channel_count":450}]""",
            JsonSerializer.Serialize(channelsList),
            gridJson);

        var catalog = factory.Services.GetRequiredService<IChannelCatalog>();
        var catalogRefresh = await catalog.RefreshBackendAsync("main");
        Assert.True(catalogRefresh.Succeeded);

        string catalogDefaultEtag2;
        using (var reqCatalog2 = new HttpRequestMessage(HttpMethod.Get, "/livetv/api/v1/guide?start=2026-12-03T12:00:00Z&end=2026-12-03T15:00:00Z"))
        {
            reqCatalog2.Headers.TryAddWithoutValidation("If-None-Match", $"\"{catalogDefaultEtag1}\"");
            using var resCatalog2 = await aliceClient.SendAsync(reqCatalog2);
            Assert.Equal(HttpStatusCode.OK, resCatalog2.StatusCode);
            catalogDefaultEtag2 = resCatalog2.Headers.ETag!.Tag.Trim('"');
            Assert.NotEqual(catalogDefaultEtag1, catalogDefaultEtag2);
            using var doc = JsonDocument.Parse(await resCatalog2.Content.ReadAsStringAsync());
            var keys = doc.RootElement.GetProperty("programmes").EnumerateObject().Select(p => p.Name).ToList();
            Assert.Equal("1448", keys[0]);
            Assert.Equal("11", keys[1]);
            Assert.Equal("10", keys[2]);
        }

        // Exact repeat after catalog change -> 304 Not Modified.
        using (var reqCatalogRepeat = new HttpRequestMessage(HttpMethod.Get, "/livetv/api/v1/guide?start=2026-12-03T12:00:00Z&end=2026-12-03T15:00:00Z"))
        {
            reqCatalogRepeat.Headers.TryAddWithoutValidation("If-None-Match", $"\"{catalogDefaultEtag2}\"");
            using var resCatalogRepeat = await aliceClient.SendAsync(reqCatalogRepeat);
            Assert.Equal(HttpStatusCode.NotModified, resCatalogRepeat.StatusCode);
        }

        // 6. Stale indicator transitions (fresh -> stale -> recovered with identical data) MUST NOT return false 304.
        dispatcharr.FailGrid("main", HttpStatusCode.ServiceUnavailable);
        var guideCache = factory.Services.GetRequiredService<IGuideCache>();
        var failedRefresh = await guideCache.RefreshBackendAsync("main");
        Assert.False(failedRefresh.Succeeded);

        string staleEtag;
        using (var reqStale = new HttpRequestMessage(HttpMethod.Get, "/livetv/api/v1/guide?start=2026-12-03T12:00:00Z&end=2026-12-03T15:00:00Z&channelIds=10,11"))
        {
            reqStale.Headers.TryAddWithoutValidation("If-None-Match", $"\"{identityEtag}\"");
            using var resStale = await aliceClient.SendAsync(reqStale);
            Assert.Equal(HttpStatusCode.OK, resStale.StatusCode);
            staleEtag = resStale.Headers.ETag!.Tag.Trim('"');
            Assert.NotEqual(identityEtag, staleEtag);
            using var doc = JsonDocument.Parse(await resStale.Content.ReadAsStringAsync());
            Assert.True(doc.RootElement.GetProperty("stale").GetBoolean());
        }

        // Recover with identical grid data -> stale clears, must return 200 (not 304) for staleEtag.
        dispatcharr.SetBackend(
            "main",
            """[{"id":1,"name":"All","channel_count":450}]""",
            JsonSerializer.Serialize(channelsList),
            gridJson);
        var recoveredRefresh = await guideCache.RefreshBackendAsync("main");
        Assert.True(recoveredRefresh.Succeeded);

        using (var reqRecovered = new HttpRequestMessage(HttpMethod.Get, "/livetv/api/v1/guide?start=2026-12-03T12:00:00Z&end=2026-12-03T15:00:00Z&channelIds=10,11"))
        {
            reqRecovered.Headers.TryAddWithoutValidation("If-None-Match", $"\"{staleEtag}\"");
            using var resRecovered = await aliceClient.SendAsync(reqRecovered);
            Assert.Equal(HttpStatusCode.OK, resRecovered.StatusCode);
            using var doc = JsonDocument.Parse(await resRecovered.Content.ReadAsStringAsync());
            Assert.False(doc.RootElement.TryGetProperty("stale", out _));
        }

        // 7. Malformed query remains 400 even when If-None-Match: * is sent.
        using (var reqBad = new HttpRequestMessage(HttpMethod.Get, "/livetv/api/v1/guide?start=not-a-date&end=2026-12-03T15:00:00Z"))
        {
            reqBad.Headers.TryAddWithoutValidation("If-None-Match", "*");
            using var resBad = await aliceClient.SendAsync(reqBad);
            Assert.Equal(HttpStatusCode.BadRequest, resBad.StatusCode);
            Assert.Equal(GatewayProblemCodes.InvalidRequest, await ReadProblemCodeAsync(resBad));
        }
    }

    [Fact]
    public async Task GuideCache_DisposeAndDisposeAsync_DoNotRaceWithInFlightRefreshesOrTimedOutStop()
    {
        var (mainKey, _) = EnsureKeyFiles();
        var clock = new TestTimeProvider(new DateTimeOffset(2026, 12, 3, 12, 0, 0, TimeSpan.Zero));
        var backend = new DispatcharrBackendConfig("main", "Main", "http://127.0.0.1:19191", mainKey, 1);
        var registry = new FileBackendRegistry([backend]);
        var statusTracker = new BackendStatusTracker(clock);
        var catalogSnapshot = new ChannelCatalogSnapshot(
            "main",
            "0123456789abcdef0123456789abcdef01234567",
            clock.GetUtcNow(),
            stale: false,
            [new CatalogGroup(1, "All", 0)],
            [new CatalogChannel(10, "u10", 1.0, "Ch 10", "t10", null, 1, null, null)]);
        var catalog = new StubChannelCatalog(catalogSnapshot);

        // Scenario A: StopAsync times out while worker is still inside GetGridAsync holding RefreshLock;
        // then DisposeAsync and Dispose run concurrently while worker unwinds on cancellation.
        var enteredGrid = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var allowUnwindAfterCancel = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseLockCompleted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var blockingClient = new BlockingGridDispatcharrClient(
            enteredGrid,
            allowUnwindAfterCancel,
            releaseLockCompleted);

        var loggerA = new CapturingGuideLogger();
        var cacheA = new GuideCache(
            registry,
            catalog,
            blockingClient,
            statusTracker,
            Options.Create(new GuideCacheOptions { StartupWaitTimeout = TimeSpan.Zero }),
            clock,
            loggerA);

        await cacheA.StartAsync(CancellationToken.None);
        await enteredGrid.Task.WaitAsync(TimeSpan.FromSeconds(5));

        // Time out StopAsync immediately while worker is blocked inside GetGridAsync.
        using (var stopTimeout = new CancellationTokenSource())
        {
            stopTimeout.Cancel();
            await cacheA.StopAsync(stopTimeout.Token);
        }

        // Start DisposeAsync and Dispose concurrently while worker has not yet unwound.
        var barrier = new Barrier(2);
        var disposeTask1 = Task.Run(async () =>
        {
            barrier.SignalAndWait();
            await cacheA.DisposeAsync();
        });
        var disposeTask2 = Task.Run(() =>
        {
            barrier.SignalAndWait();
            cacheA.Dispose();
        });

        // Unblock worker unwind deterministically; must exit RefreshStateAsync without ObjectDisposedException.
        allowUnwindAfterCancel.TrySetResult();
        await Task.WhenAll(disposeTask1, disposeTask2).WaitAsync(TimeSpan.FromSeconds(5));
        await releaseLockCompleted.Task.WaitAsync(TimeSpan.FromSeconds(5));

        Assert.DoesNotContain(loggerA.Entries, entry => entry.Level >= LogLevel.Error || entry.Exception is ObjectDisposedException);
        await Assert.ThrowsAsync<ObjectDisposedException>(() => cacheA.StartAsync(CancellationToken.None));
        await Assert.ThrowsAsync<ObjectDisposedException>(() => cacheA.RefreshBackendAsync("main"));

        // Scenario B: Direct RefreshBackendAsync in-flight when synchronous Dispose runs.
        var enteredDirect = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var allowDirectUnwind = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var directUnwound = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var directClient = new BlockingGridDispatcharrClient(
            enteredDirect,
            allowDirectUnwind,
            directUnwound);

        var loggerB = new CapturingGuideLogger();
        var cacheB = new GuideCache(
            registry,
            catalog,
            directClient,
            statusTracker,
            Options.Create(new GuideCacheOptions { StartupWaitTimeout = TimeSpan.Zero }),
            clock,
            loggerB);

        var refreshTask = cacheB.RefreshBackendAsync("main");
        await enteredDirect.Task.WaitAsync(TimeSpan.FromSeconds(5));

        var syncDisposeTask = Task.Run(() => cacheB.Dispose());
        allowDirectUnwind.TrySetResult();

        await syncDisposeTask.WaitAsync(TimeSpan.FromSeconds(5));
        await directUnwound.Task.WaitAsync(TimeSpan.FromSeconds(5));
        var ex = await Record.ExceptionAsync(() => refreshTask);
        Assert.IsAssignableFrom<OperationCanceledException>(ex);
        Assert.DoesNotContain(loggerB.Entries, entry => entry.Level >= LogLevel.Error || entry.Exception is ObjectDisposedException);
    }

    [Fact]
    public async Task NowEndpoint_ReturnsCurrentAndNextPerChannel_AcrossBoundariesAndGaps()
    {
        var (mainKey, _) = EnsureKeyFiles();
        var backendsFile = WriteBackendsFile(
            new DispatcharrBackendConfig("main", "Main", "http://127.0.0.1:19191", mainKey, 1));

        var clock = new TestTimeProvider(new DateTimeOffset(2026, 12, 3, 12, 15, 0, TimeSpan.Zero));
        var dispatcharr = new FakeDispatcharrHttp();
        dispatcharr.SetBackend(
            "main",
            """[{"id":1,"name":"All","channel_count":4}]""",
            """
            [
              {"id":1,"uuid":"u1","channel_number":1,"name":"Ch 1","tvg_id":"c1","channel_group_id":1},
              {"id":2,"uuid":"u2","channel_number":2,"name":"Ch 2","tvg_id":"c2","channel_group_id":1},
              {"id":3,"uuid":"u3","channel_number":3,"name":"Ch 3","tvg_id":"c3","channel_group_id":1},
              {"id":4,"uuid":"u4","channel_number":4,"name":"Ch 4","tvg_id":"c4","channel_group_id":1}
            ]
            """,
            """
            {
              "data": [
                {"id":"c1-now","start_time":"2026-12-03T12:00:00Z","end_time":"2026-12-03T12:30:00Z","title":"C1 Now","tvg_id":"c1","is_live":true},
                {"id":"c1-next","start_time":"2026-12-03T12:30:00Z","end_time":"2026-12-03T13:00:00Z","title":"C1 Next","tvg_id":"c1"},
                {"id":"c1-later","start_time":"2026-12-03T13:00:00Z","end_time":"2026-12-03T13:30:00Z","title":"C1 Later","tvg_id":"c1"},
                {"id":"c2-future","start_time":"2026-12-03T12:45:00Z","end_time":"2026-12-03T13:15:00Z","title":"C2 Future","tvg_id":"c2"},
                {"id":"c3-only","start_time":"2026-12-03T12:00:00Z","end_time":"2026-12-03T12:30:00Z","title":"C3 Only","tvg_id":"c3"}
              ]
            }
            """);

        using var factory = CreateFactory(backendsFile, dispatcharr, clock);
        await EnableUserAsync(factory, "42", "alice", "main");
        using var aliceClient = CreateClientForPort(factory, PublicPort, AliceToken);

        // At 12:15: Ch1 has c1-now + c1-next; Ch2 has null + c2-future; Ch3 has c3-only + null; Ch4 has null + null.
        using (var req = new HttpRequestMessage(HttpMethod.Get, "/livetv/api/v1/now"))
        {
            req.Headers.TryAddWithoutValidation("Accept-Encoding", "gzip");
            using var res = await aliceClient.SendAsync(req);
            Assert.Equal(HttpStatusCode.OK, res.StatusCode);
            Assert.Contains("gzip", res.Content.Headers.ContentEncoding, StringComparer.OrdinalIgnoreCase);

            using var doc = DecompressGzipJson(await res.Content.ReadAsByteArrayAsync());
            var channels = doc.RootElement.GetProperty("channels");

            Assert.Equal("c1-now", channels.GetProperty("1").GetProperty("current").GetProperty("id").GetString());
            Assert.Equal("c1-next", channels.GetProperty("1").GetProperty("next").GetProperty("id").GetString());

            Assert.Equal(JsonValueKind.Null, channels.GetProperty("2").GetProperty("current").ValueKind);
            Assert.Equal("c2-future", channels.GetProperty("2").GetProperty("next").GetProperty("id").GetString());

            Assert.Equal("c3-only", channels.GetProperty("3").GetProperty("current").GetProperty("id").GetString());
            Assert.Equal(JsonValueKind.Null, channels.GetProperty("3").GetProperty("next").ValueKind);

            Assert.Equal(JsonValueKind.Null, channels.GetProperty("4").GetProperty("current").ValueKind);
            Assert.Equal(JsonValueKind.Null, channels.GetProperty("4").GetProperty("next").ValueKind);
        }

        // Advance to exact boundary 12:30:00 without refreshing Dispatcharr: Ch1 advances to c1-next + c1-later, Ch3 current becomes null.
        clock.Advance(TimeSpan.FromMinutes(15));
        using (var res2 = await aliceClient.GetAsync("/livetv/api/v1/now"))
        using (var doc2 = JsonDocument.Parse(await res2.Content.ReadAsStringAsync()))
        {
            var channels = doc2.RootElement.GetProperty("channels");
            Assert.Equal("c1-next", channels.GetProperty("1").GetProperty("current").GetProperty("id").GetString());
            Assert.Equal("c1-later", channels.GetProperty("1").GetProperty("next").GetProperty("id").GetString());
            Assert.Equal(JsonValueKind.Null, channels.GetProperty("3").GetProperty("current").ValueKind);
        }
    }

    [Fact]
    public async Task GuideCache_Enforces150MbBudgetAndTruncatesDescriptionsBeyond280CharsWhenExceeded()
    {
        Assert.Equal(150L * 1024 * 1024, GuideCacheOptions.DefaultMaxMemoryBytesPerBackend);
        Assert.Equal(280, GuideCacheOptions.DefaultMaxDescriptionCharsWhenOverBudget);

        var (mainKey, _) = EnsureKeyFiles();
        var backendsFile = WriteBackendsFile(
            new DispatcharrBackendConfig("main", "Main", "http://127.0.0.1:19191", mainKey, 1));

        var clock = new TestTimeProvider(new DateTimeOffset(2026, 12, 3, 12, 0, 0, TimeSpan.Zero));
        var dispatcharr = new FakeDispatcharrHttp();
        var longDesc = new string('A', 1200);
        var shortDesc = new string('B', 120);

        dispatcharr.SetBackend(
            "main",
            """[{"id":1,"name":"All","channel_count":1}]""",
            """[{"id":10,"uuid":"u10","channel_number":10,"name":"Test Ch","tvg_id":"t10","channel_group_id":1}]""",
            JsonSerializer.Serialize(new
            {
                data = new[]
                {
                    new { id = "long-1", start_time = "2026-12-03T12:00:00Z", end_time = "2026-12-03T13:00:00Z", title = "Long", description = longDesc, tvg_id = "t10" },
                    new { id = "short-1", start_time = "2026-12-03T13:00:00Z", end_time = "2026-12-03T14:00:00Z", title = "Short", description = shortDesc, tvg_id = "t10" },
                },
            }));

        using var factory = CreateFactory(backendsFile, dispatcharr, clock, maxMemoryBytesPerBackend: 2048);
        await EnableUserAsync(factory, "42", "alice", "main");

        var guideIndex = factory.Services.GetRequiredService<IGuideIndex>();
        var snapshot = guideIndex.GetSnapshot("main");
        Assert.NotNull(snapshot);
        Assert.True(snapshot.DescriptionsTruncated);
        Assert.Equal(1, snapshot.TruncatedDescriptionCount);

        using var aliceClient = CreateClientForPort(factory, PublicPort, AliceToken);
        using var res = await aliceClient.GetAsync("/livetv/api/v1/guide?start=2026-12-03T12:00:00Z&end=2026-12-03T15:00:00Z");
        using var doc = JsonDocument.Parse(await res.Content.ReadAsStringAsync());
        var items = doc.RootElement.GetProperty("programmes").GetProperty("10").EnumerateArray().ToList();

        Assert.Equal(280, items[0].GetProperty("desc").GetString()!.Length);
        Assert.Equal(120, items[1].GetProperty("desc").GetString()!.Length);
    }

    [Fact]
    public async Task GuideCache_SkipsMalformedRows_AndCountsThemInHealthzAndAdminBackends()
    {
        var (mainKey, _) = EnsureKeyFiles();
        var backendsFile = WriteBackendsFile(
            new DispatcharrBackendConfig("main", "Main", "http://127.0.0.1:19191", mainKey, 1));

        var clock = new TestTimeProvider(new DateTimeOffset(2026, 12, 3, 12, 0, 0, TimeSpan.Zero));
        var dispatcharr = new FakeDispatcharrHttp();
        dispatcharr.SetBackend(
            "main",
            """[{"id":1,"name":"Sports","channel_count":1}]""",
            """[{"id":201,"uuid":"5cd035df-6a9d-44d6-aa57-833d8e394fa7","channel_number":206,"name":"ESPN","tvg_id":"espn.us","channel_group_id":1}]""",
            """
            {
              "data": [
                {
                  "id": 9001,
                  "start_time": "2026-12-03T12:00:00Z",
                  "end_time": "2026-12-03T13:00:00Z",
                  "title": "Valid Show",
                  "tvg_id": "espn.us"
                },
                {
                  "id": 9002,
                  "start_time": "not-an-iso-timestamp",
                  "end_time": "2026-12-03T14:00:00Z",
                  "title": "Bad Timestamp",
                  "tvg_id": "espn.us"
                },
                {
                  "id": 9003,
                  "start_time": "2026-12-03T14:00:00Z",
                  "end_time": "2026-12-03T14:00:00Z",
                  "title": "Zero Duration",
                  "tvg_id": "espn.us"
                }
              ]
            }
            """);

        using var factory = CreateFactory(backendsFile, dispatcharr, clock);
        await EnableUserAsync(factory, "42", "alice", "main");

        using var publicClient = CreateClientForPort(factory, PublicPort, token: null);
        using (var healthRes = await publicClient.GetAsync("/livetv/healthz"))
        {
            Assert.Equal(HttpStatusCode.OK, healthRes.StatusCode);
            using var healthDoc = JsonDocument.Parse(await healthRes.Content.ReadAsStringAsync());
            Assert.Equal("ok", healthDoc.RootElement.GetProperty("status").GetString());
            Assert.Equal(2, healthDoc.RootElement.GetProperty("guideParseErrors").GetInt32());
        }

        using var adminClient = CreateClientForPort(factory, AdminPort, AdminToken);
        using (var backendsRes = await adminClient.GetAsync("/admin/api/backends"))
        using (var backendsDoc = JsonDocument.Parse(await backendsRes.Content.ReadAsStringAsync()))
        {
            var backend = Assert.Single(backendsDoc.RootElement.GetProperty("backends").EnumerateArray());
            Assert.Equal(2, backend.GetProperty("guideParseErrors").GetInt32());
            Assert.False(backend.GetProperty("guideStale").GetBoolean());
            Assert.NotEqual(JsonValueKind.Null, backend.GetProperty("guideAgeSeconds").ValueKind);
        }

        using var aliceClient = CreateClientForPort(factory, PublicPort, AliceToken);
        using (var guideRes = await aliceClient.GetAsync("/livetv/api/v1/guide?start=2026-12-03T12:00:00Z&end=2026-12-03T15:00:00Z"))
        using (var guideDoc = JsonDocument.Parse(await guideRes.Content.ReadAsStringAsync()))
        {
            var item = Assert.Single(guideDoc.RootElement.GetProperty("programmes").GetProperty("201").EnumerateArray());
            Assert.Equal("9001", item.GetProperty("id").GetString());
        }
    }

    [Fact]
    public async Task GuideCache_RetainsStaleSnapshotOnFailure_ClearsOnRecovery_AndReturns503WhenNeverPopulated()
    {
        var (mainKey, betaKey) = EnsureKeyFiles();
        var backendsFile = WriteBackendsFile(
            new DispatcharrBackendConfig("main", "Main", "http://127.0.0.1:19191", mainKey, 1),
            new DispatcharrBackendConfig("down", "Down", "http://127.0.0.1:19192", betaKey, 1));

        var clock = new TestTimeProvider(new DateTimeOffset(2026, 12, 3, 12, 0, 0, TimeSpan.Zero));
        var dispatcharr = new FakeDispatcharrHttp();
        dispatcharr.SetBackend(
            "main",
            """[{"id":1,"name":"Sports","channel_count":1}]""",
            """[{"id":201,"uuid":"u201","channel_number":206,"name":"ESPN","tvg_id":"espn.us","channel_group_id":1}]""",
            """{"data":[{"id":"p1","start_time":"2026-12-03T12:00:00Z","end_time":"2026-12-03T13:00:00Z","title":"Live Show","tvg_id":"espn.us"}]}""");
        dispatcharr.FailBackend("down", HttpStatusCode.BadGateway);

        using var factory = CreateFactory(backendsFile, dispatcharr, clock);
        await EnableUserAsync(factory, "42", "alice", "main");
        await EnableUserAsync(factory, "43", "bob", "down");

        using var aliceClient = CreateClientForPort(factory, PublicPort, AliceToken);
        using var bobClient = CreateClientForPort(factory, PublicPort, BobToken);
        using var adminClient = CreateClientForPort(factory, AdminPort, AdminToken);

        // Unpopulated backend -> 503 guide_unavailable on /guide and /now.
        using (var downGuide = await bobClient.GetAsync("/livetv/api/v1/guide?start=2026-12-03T12:00:00Z&end=2026-12-03T15:00:00Z"))
        {
            Assert.Equal(HttpStatusCode.ServiceUnavailable, downGuide.StatusCode);
            Assert.Equal(GatewayProblemCodes.GuideUnavailable, await ReadProblemCodeAsync(downGuide));
        }

        using (var downNow = await bobClient.GetAsync("/livetv/api/v1/now"))
        {
            Assert.Equal(HttpStatusCode.ServiceUnavailable, downNow.StatusCode);
            Assert.Equal(GatewayProblemCodes.GuideUnavailable, await ReadProblemCodeAsync(downNow));
        }

        // Initial populated snapshot on main.
        string initialEtag;
        using (var okGuide = await aliceClient.GetAsync("/livetv/api/v1/guide?start=2026-12-03T12:00:00Z&end=2026-12-03T15:00:00Z"))
        {
            Assert.Equal(HttpStatusCode.OK, okGuide.StatusCode);
            initialEtag = okGuide.Headers.ETag!.Tag.Trim('"');
            using var doc = JsonDocument.Parse(await okGuide.Content.ReadAsStringAsync());
            Assert.False(doc.RootElement.TryGetProperty("stale", out _));
        }

        // Backend grid fails -> retained snapshot served with stale: true.
        dispatcharr.FailGrid("main", HttpStatusCode.ServiceUnavailable);
        var guideCache = factory.Services.GetRequiredService<IGuideCache>();
        var failedRefresh = await guideCache.RefreshBackendAsync("main");
        Assert.False(failedRefresh.Succeeded);

        string staleEtag;
        using (var staleReq = new HttpRequestMessage(HttpMethod.Get, "/livetv/api/v1/guide?start=2026-12-03T12:00:00Z&end=2026-12-03T15:00:00Z"))
        {
            staleReq.Headers.TryAddWithoutValidation("If-None-Match", $"\"{initialEtag}\"");
            using var staleGuide = await aliceClient.SendAsync(staleReq);
            Assert.Equal(HttpStatusCode.OK, staleGuide.StatusCode);
            staleEtag = staleGuide.Headers.ETag!.Tag.Trim('"');
            Assert.NotEqual(initialEtag, staleEtag);
            using var doc = JsonDocument.Parse(await staleGuide.Content.ReadAsStringAsync());
            Assert.True(doc.RootElement.GetProperty("stale").GetBoolean());
            Assert.Single(doc.RootElement.GetProperty("programmes").GetProperty("201").EnumerateArray());
        }

        using (var staleNow = await aliceClient.GetAsync("/livetv/api/v1/now"))
        using (var doc = JsonDocument.Parse(await staleNow.Content.ReadAsStringAsync()))
        {
            Assert.True(doc.RootElement.GetProperty("stale").GetBoolean());
        }

        using (var backendsRes = await adminClient.GetAsync("/admin/api/backends"))
        using (var doc = JsonDocument.Parse(await backendsRes.Content.ReadAsStringAsync()))
        {
            var mainStatus = doc.RootElement.GetProperty("backends").EnumerateArray().Single(b => b.GetProperty("id").GetString() == "main");
            Assert.True(mainStatus.GetProperty("guideStale").GetBoolean());
        }

        // Recovery clears stale flag and changes ETag back so staleEtag does not get false 304.
        dispatcharr.SetBackend(
            "main",
            """[{"id":1,"name":"Sports","channel_count":1}]""",
            """[{"id":201,"uuid":"u201","channel_number":206,"name":"ESPN","tvg_id":"espn.us","channel_group_id":1}]""",
            """{"data":[{"id":"p1","start_time":"2026-12-03T12:00:00Z","end_time":"2026-12-03T13:00:00Z","title":"Live Show","tvg_id":"espn.us"}]}""");
        var recovered = await guideCache.RefreshBackendAsync("main");
        Assert.True(recovered.Succeeded);

        using (var recoveredReq = new HttpRequestMessage(HttpMethod.Get, "/livetv/api/v1/guide?start=2026-12-03T12:00:00Z&end=2026-12-03T15:00:00Z"))
        {
            recoveredReq.Headers.TryAddWithoutValidation("If-None-Match", $"\"{staleEtag}\"");
            using var recoveredGuide = await aliceClient.SendAsync(recoveredReq);
            Assert.Equal(HttpStatusCode.OK, recoveredGuide.StatusCode);
            Assert.Equal($"\"{initialEtag}\"", recoveredGuide.Headers.ETag?.Tag);
            using var doc = JsonDocument.Parse(await recoveredGuide.Content.ReadAsStringAsync());
            Assert.False(doc.RootElement.TryGetProperty("stale", out _));
        }
    }

    [Fact]
    public async Task GuideIndex_ExposesWindowQueriesEnumerateAndRefreshNotifications()
    {
        var (mainKey, _) = EnsureKeyFiles();
        var backendsFile = WriteBackendsFile(
            new DispatcharrBackendConfig("main", "Main", "http://127.0.0.1:19191", mainKey, 1));

        var clock = new TestTimeProvider(new DateTimeOffset(2026, 12, 3, 12, 0, 0, TimeSpan.Zero));
        var dispatcharr = new FakeDispatcharrHttp();
        dispatcharr.SetBackend(
            "main",
            """[{"id":1,"name":"Sports","channel_count":2}]""",
            """
            [
              {"id":10,"uuid":"u10","channel_number":10,"name":"ESPN","tvg_id":"espn.us","channel_group_id":1},
              {"id":11,"uuid":"u11","channel_number":11,"name":"Empty Ch","tvg_id":"empty.us","channel_group_id":1}
            ]
            """,
            """{"data":[{"id":"g1","start_time":"2026-12-03T12:00:00Z","end_time":"2026-12-03T13:00:00Z","title":"Game 1","tvg_id":"espn.us","is_live":true}]}""");

        using var factory = CreateFactory(backendsFile, dispatcharr, clock);
        var guideIndex = factory.Services.GetRequiredService<IGuideIndex>();
        var guideCache = factory.Services.GetRequiredService<IGuideCache>();

        var notifications = new List<GuideRefreshedEventArgs>();
        guideIndex.GuideRefreshed += (_, args) => notifications.Add(args);

        var start = new DateTimeOffset(2026, 12, 3, 12, 0, 0, TimeSpan.Zero);
        var end = start.AddHours(3);

        var singleChannel = guideIndex.GetChannelProgrammes("main", 10, start, end);
        Assert.Single(singleChannel);
        Assert.Equal("Game 1", singleChannel[0].Title);

        var window = guideIndex.QueryWindow("main", start, end, [10, 11]);
        Assert.Single(window[10]);
        Assert.Empty(window[11]);

        var enumerated = guideIndex.EnumerateWindow("main", start, end).ToList();
        var entry = Assert.Single(enumerated);
        Assert.Equal(10, entry.ChannelId);
        Assert.Single(entry.Programmes);

        var (current, next) = guideIndex.GetCurrentAndNext("main", 10, start.AddMinutes(10));
        Assert.Equal("g1", current?.Id);
        Assert.Null(next);

        await guideCache.RefreshBackendAsync("main");
        var notification = Assert.Single(notifications);
        Assert.Equal("main", notification.BackendId);
        Assert.Matches(Sha1HexRegex(), notification.ETag);
    }

    [Fact]
    public async Task GuideEndpoint_Performance_400Channels3HoursOver2500ChannelDataset_Under60MsMedianOf20()
    {
        var (mainKey, _) = EnsureKeyFiles();
        var backendsFile = WriteBackendsFile(
            new DispatcharrBackendConfig("main", "Main", "http://127.0.0.1:19191", mainKey, 1));

        var baseTime = new DateTimeOffset(2026, 12, 3, 12, 0, 0, TimeSpan.Zero);
        var clock = new TestTimeProvider(baseTime);

        const int channelCount = 2500;
        const int slotsPerChannel = 100; // 50 hours of 30-min slots = 250,000 programmes.

        var channels = new List<DispatcharrChannel>(channelCount);
        for (var i = 1; i <= channelCount; i++)
        {
            channels.Add(new DispatcharrChannel(
                Id: i,
                Uuid: $"uuid-{i}",
                ChannelNumber: i,
                Name: $"Channel {i}",
                TvgId: $"tvg-{i}",
                EpgDataId: i,
                ChannelGroupId: 1,
                LogoId: null,
                HiddenFromOutput: false,
                IsAdult: false,
                CatchupDays: 0,
                AutoCreated: false,
                EffectiveName: $"Channel {i}",
                EffectiveChannelNumber: i,
                EffectiveChannelGroupId: 1,
                EffectiveLogoId: 0,
                EffectiveTvgId: $"tvg-{i}",
                EffectiveEpgDataId: i));
        }

        var gridPrograms = new List<DispatcharrGridProgram>(channelCount * slotsPerChannel);
        var windowStart = baseTime.AddHours(-2);
        var categories = new[] { "Sports", "General" };

        for (var c = 1; c <= channelCount; c++)
        {
            var tvgId = $"tvg-{c}";
            for (var s = 0; s < slotsPerChannel; s++)
            {
                var pStart = windowStart.AddMinutes(s * 30);
                var pEnd = pStart.AddMinutes(30);
                gridPrograms.Add(new DispatcharrGridProgram(
                    Id: $"{c}-{s}",
                    StartTime: pStart,
                    EndTime: pEnd,
                    Title: $"Channel {c} Show {s}",
                    SubTitle: $"Ep {s}",
                    Description: "Synthetic 30-minute programme entry.",
                    TvgId: tvgId,
                    Season: 1,
                    Episode: s,
                    IsNew: false,
                    IsLive: s % 10 == 0,
                    IsPremiere: false,
                    IsFinale: false,
                    Categories: categories));
            }
        }

        var fakeClient = new SyntheticBulkDispatcharrClient(
            [new DispatcharrCategory(1, "All", channelCount)],
            channels,
            new DispatcharrGridResult(gridPrograms, ParseErrors: 0));

        using var factory = new WebApplicationFactory<Program>().WithWebHostBuilder(builder =>
        {
            builder.ConfigureAppConfiguration((_, configuration) =>
                configuration.AddInMemoryCollection(new Dictionary<string, string?>
                {
                    ["GRAINWAVE_SILO_BASE_URL"] = "http://127.0.0.1:8095",
                    ["GRAINWAVE_PUBLIC_URLS"] = $"http://127.0.0.1:{PublicPort}",
                    ["GRAINWAVE_ADMIN_URLS"] = $"http://127.0.0.1:{AdminPort}",
                    ["GRAINWAVE_DATA_DIR"] = _tempDir,
                    ["GRAINWAVE_DATA_KEY_FILE"] = Path.Combine(_tempDir, "perf.key"),
                    ["GRAINWAVE_BACKENDS_FILE"] = backendsFile,
                }));

            builder.ConfigureTestServices(services =>
            {
                services.RemoveAll<ISiloAccountApi>();
                services.AddSingleton<ISiloAccountApi>(new SyntheticSiloAccountApi());
                services.RemoveAll<IDispatcharrProvisioner>();
                services.AddSingleton<IDispatcharrProvisioner>(new FakeProvisioner());
                services.AddSingleton<IStartupFilter, SimulatedListenerPortStartupFilter>();
                services.Replace(ServiceDescriptor.Singleton<TimeProvider>(clock));
                services.RemoveAll<IDispatcharrClient>();
                services.AddSingleton<IDispatcharrClient>(fakeClient);
            });
        });

        await EnableUserAsync(factory, "42", "alice", "main");
        using var aliceClient = CreateClientForPort(factory, PublicPort, AliceToken);

        var queryIds = string.Join(",", Enumerable.Range(500, 400));
        var url = $"/livetv/api/v1/guide?start=2026-12-03T12:00:00Z&end=2026-12-03T15:00:00Z&channelIds={queryIds}";

        // Warmup 2 requests so JIT, route matching, and serializer metadata are warm.
        for (var w = 0; w < 2; w++)
        {
            using var warmReq = new HttpRequestMessage(HttpMethod.Get, url);
            warmReq.Headers.TryAddWithoutValidation("Accept-Encoding", "gzip");
            using var warmRes = await aliceClient.SendAsync(warmReq);
            Assert.Equal(HttpStatusCode.OK, warmRes.StatusCode);
            _ = await warmRes.Content.ReadAsByteArrayAsync();
        }

        var timingsMs = new double[20];
        var sw = new Stopwatch();
        for (var iter = 0; iter < 20; iter++)
        {
            using var req = new HttpRequestMessage(HttpMethod.Get, url);
            req.Headers.TryAddWithoutValidation("Accept-Encoding", "gzip");

            sw.Restart();
            using var res = await aliceClient.SendAsync(req);
            var bytes = await res.Content.ReadAsByteArrayAsync();
            sw.Stop();

            Assert.Equal(HttpStatusCode.OK, res.StatusCode);
            Assert.Contains("gzip", res.Content.Headers.ContentEncoding, StringComparer.OrdinalIgnoreCase);
            if (iter == 0)
            {
                using var doc = DecompressGzipJson(bytes);
                var programmes = doc.RootElement.GetProperty("programmes");
                Assert.Equal(400, programmes.EnumerateObject().Count());
                Assert.Equal(6, programmes.GetProperty("500").GetArrayLength());
            }

            timingsMs[iter] = sw.Elapsed.TotalMilliseconds;
        }

        Array.Sort(timingsMs);
        var medianMs = (timingsMs[9] + timingsMs[10]) / 2.0;
        var minMs = timingsMs[0];
        var maxMs = timingsMs[^1];
        output.WriteLine(
            "400ch x 3h over 2500ch (250k programmes) HTTP+gzip timings (ms): min={0:F2}, median={1:F2}, max={2:F2}",
            minMs,
            medianMs,
            maxMs);

        Assert.True(
            medianMs < 60.0,
            $"Expected 400ch x 3h query median < 60 ms over 2500 channels, observed {medianMs:F2} ms (min={minMs:F2}, max={maxMs:F2}).");
    }

    [Fact]
    public async Task RealLoopbackHttp_ExercisesGuideNowHealthzGzipEtagStaleAndFixtureSchema()
    {
        var (mainKey, _) = EnsureKeyFiles();
        var mockDispatcharrPort = AllocateFreeLoopbackPort();
        var failGrid = false;

        var categoriesJson = LoadFixture("categories.json");
        var channelsJson = LoadFixture("channels-profile-1.json");
        var baseNow = new DateTimeOffset(2026, 12, 3, 2, 0, 0, TimeSpan.Zero);
        var clock = new TestTimeProvider(baseNow);

        // Matches Dispatcharr 0.34.1 /api/epg/grid/ schema (including one malformed row and one dummy row).
        var gridJson = LoadFixture("epg-grid.json");

        var mockBuilder = WebApplication.CreateBuilder(new WebApplicationOptions { EnvironmentName = "Production" });
        mockBuilder.WebHost.UseUrls($"http://127.0.0.1:{mockDispatcharrPort}");
        mockBuilder.Logging.ClearProviders();

        await using var mockDispatcharr = mockBuilder.Build();
        mockDispatcharr.MapGet("/api/channels/groups/", (HttpRequest req) =>
            req.Headers["X-API-Key"].ToString() == MainAdminKey
                ? Results.Text(categoriesJson, "application/json")
                : Results.Unauthorized());
        mockDispatcharr.MapGet("/api/channels/channels/", (HttpRequest req) =>
            req.Headers["X-API-Key"].ToString() == MainAdminKey
                ? Results.Text(channelsJson, "application/json")
                : Results.Unauthorized());
        mockDispatcharr.MapGet("/api/epg/grid/", (HttpRequest req) =>
        {
            if (Volatile.Read(ref failGrid))
            {
                return Results.StatusCode(StatusCodes.Status503ServiceUnavailable);
            }

            if (req.Headers["X-API-Key"].ToString() != MainAdminKey)
            {
                return Results.Unauthorized();
            }

            return Results.Text(gridJson, "application/json");
        });

        await mockDispatcharr.StartAsync();
        try
        {
            var backendsFile = WriteBackendsFile(new DispatcharrBackendConfig(
                "main",
                "Loopback Dispatcharr",
                $"http://127.0.0.1:{mockDispatcharrPort}",
                mainKey,
                ChannelProfileId: 1));

            var realPublicPort = AllocateFreeLoopbackPort();
            var realAdminPort = AllocateFreeLoopbackPort();
            while (realAdminPort == realPublicPort)
            {
                realAdminPort = AllocateFreeLoopbackPort();
            }

            var builder = WebApplication.CreateBuilder(new WebApplicationOptions { EnvironmentName = "Production" });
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
            builder.Services.AddSingleton<TimeProvider>(clock);
            builder.Services.AddGatewayAuthentication();
            builder.Services.AddGatewayStorage();
            builder.Services.AddDispatcharrProvisioning();
            builder.Services.AddGatewayCatalog();
            builder.Services.AddGatewayGuide();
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
                using var handler = new HttpClientHandler
                {
                    AutomaticDecompression = DecompressionMethods.None,
                };
                using var http = new HttpClient(handler);

                // Admin enables synthetic user 42 over real admin TCP port.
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

                // /livetv/healthz counts the malformed row in epg-grid.json (1 parse error).
                using (var healthRes = await http.GetAsync($"http://127.0.0.1:{realPublicPort}/livetv/healthz"))
                {
                    Assert.Equal(HttpStatusCode.OK, healthRes.StatusCode);
                    using var healthDoc = JsonDocument.Parse(await healthRes.Content.ReadAsStringAsync());
                    Assert.Equal("ok", healthDoc.RootElement.GetProperty("status").GetString());
                    Assert.Equal(1, healthDoc.RootElement.GetProperty("guideParseErrors").GetInt32());
                }

                // GET /livetv/api/v1/guide over real TCP with Accept-Encoding: gzip (boundary includes 01:00..02:00? No, starts at 01:30 -> overlaps 01:00..02:00 + 02:00..06:00).
                string etag;
                using (var guideReq = new HttpRequestMessage(
                    HttpMethod.Get,
                    $"http://127.0.0.1:{realPublicPort}/livetv/api/v1/guide?start=2026-12-03T01:30:00Z&end=2026-12-03T04:30:00Z"))
                {
                    guideReq.Headers.Authorization = new("Bearer", AliceToken);
                    guideReq.Headers.TryAddWithoutValidation("Accept-Encoding", "gzip");
                    using var guideRes = await http.SendAsync(guideReq);

                    Assert.Equal(HttpStatusCode.OK, guideRes.StatusCode);
                    Assert.Contains("gzip", guideRes.Content.Headers.ContentEncoding, StringComparer.OrdinalIgnoreCase);
                    etag = guideRes.Headers.ETag!.Tag.Trim('"');
                    Assert.Matches(Sha1HexRegex(), etag);

                    using var doc = DecompressGzipJson(await guideRes.Content.ReadAsByteArrayAsync());
                    var ch201 = doc.RootElement.GetProperty("programmes").GetProperty("201").EnumerateArray().ToList();
                    Assert.Equal(2, ch201.Count);
                    Assert.Equal("9001", ch201[0].GetProperty("id").GetString());
                    Assert.Equal("dummy-standard-201-20261203T020000", ch201[1].GetProperty("id").GetString());
                }

                // Exact repeat with matching Accept-Encoding: gzip -> 304 Not Modified over real TCP.
                using (var notModReq = new HttpRequestMessage(
                    HttpMethod.Get,
                    $"http://127.0.0.1:{realPublicPort}/livetv/api/v1/guide?start=2026-12-03T01:30:00Z&end=2026-12-03T04:30:00Z"))
                {
                    notModReq.Headers.Authorization = new("Bearer", AliceToken);
                    notModReq.Headers.TryAddWithoutValidation("Accept-Encoding", "gzip");
                    notModReq.Headers.TryAddWithoutValidation("If-None-Match", $"\"{etag}\"");
                    using var notModRes = await http.SendAsync(notModReq);
                    Assert.Equal(HttpStatusCode.NotModified, notModRes.StatusCode);
                    Assert.Equal($"\"{etag}\"", notModRes.Headers.ETag?.Tag);
                    Assert.Contains("Accept-Encoding", notModRes.Headers.Vary, StringComparer.OrdinalIgnoreCase);
                }

                // Identity request with gzip strong ETag -> 200 OK with distinct identity ETag over real TCP.
                using (var identityReq = new HttpRequestMessage(
                    HttpMethod.Get,
                    $"http://127.0.0.1:{realPublicPort}/livetv/api/v1/guide?start=2026-12-03T01:30:00Z&end=2026-12-03T04:30:00Z"))
                {
                    identityReq.Headers.Authorization = new("Bearer", AliceToken);
                    identityReq.Headers.TryAddWithoutValidation("If-None-Match", $"\"{etag}\"");
                    using var identityRes = await http.SendAsync(identityReq);
                    Assert.Equal(HttpStatusCode.OK, identityRes.StatusCode);
                    Assert.Empty(identityRes.Content.Headers.ContentEncoding);
                    Assert.NotEqual($"\"{etag}\"", identityRes.Headers.ETag?.Tag);
                }

                // Different window with prior ETag -> 200 OK over real TCP.
                using (var otherWinReq = new HttpRequestMessage(
                    HttpMethod.Get,
                    $"http://127.0.0.1:{realPublicPort}/livetv/api/v1/guide?start=2026-12-03T02:30:00Z&end=2026-12-03T05:30:00Z"))
                {
                    otherWinReq.Headers.Authorization = new("Bearer", AliceToken);
                    otherWinReq.Headers.TryAddWithoutValidation("Accept-Encoding", "gzip");
                    otherWinReq.Headers.TryAddWithoutValidation("If-None-Match", $"\"{etag}\"");
                    using var otherWinRes = await http.SendAsync(otherWinReq);
                    Assert.Equal(HttpStatusCode.OK, otherWinRes.StatusCode);
                    Assert.NotEqual($"\"{etag}\"", otherWinRes.Headers.ETag?.Tag);
                }

                // GET /livetv/api/v1/now over real TCP (at 02:00:00Z, current is dummy-standard-201-20261203T020000).
                using (var nowReq = new HttpRequestMessage(HttpMethod.Get, $"http://127.0.0.1:{realPublicPort}/livetv/api/v1/now"))
                {
                    nowReq.Headers.Authorization = new("Bearer", AliceToken);
                    using var nowRes = await http.SendAsync(nowReq);
                    Assert.Equal(HttpStatusCode.OK, nowRes.StatusCode);
                    using var nowDoc = JsonDocument.Parse(await nowRes.Content.ReadAsStringAsync());
                    Assert.Equal(
                        "dummy-standard-201-20261203T020000",
                        nowDoc.RootElement.GetProperty("channels").GetProperty("201").GetProperty("current").GetProperty("id").GetString());
                }

                // Failure path: 13 h span -> 400 invalid_request even with If-None-Match: *.
                using (var badReq = new HttpRequestMessage(
                    HttpMethod.Get,
                    $"http://127.0.0.1:{realPublicPort}/livetv/api/v1/guide?start=2026-12-03T00:00:00Z&end=2026-12-03T13:00:00Z"))
                {
                    badReq.Headers.Authorization = new("Bearer", AliceToken);
                    badReq.Headers.TryAddWithoutValidation("If-None-Match", "*");
                    using var badRes = await http.SendAsync(badReq);
                    Assert.Equal(HttpStatusCode.BadRequest, badRes.StatusCode);
                    Assert.Equal(GatewayProblemCodes.InvalidRequest, await ReadProblemCodeAsync(badRes));
                }

                // Failure path: Dispatcharr /api/epg/grid/ goes down -> retained snapshot served with stale: true (not hidden by 304).
                Volatile.Write(ref failGrid, true);
                var guideCache = gateway.Services.GetRequiredService<IGuideCache>();
                var failedRefresh = await guideCache.RefreshBackendAsync("main");
                Assert.False(failedRefresh.Succeeded);

                using (var staleReq = new HttpRequestMessage(
                    HttpMethod.Get,
                    $"http://127.0.0.1:{realPublicPort}/livetv/api/v1/guide?start=2026-12-03T01:30:00Z&end=2026-12-03T04:30:00Z"))
                {
                    staleReq.Headers.Authorization = new("Bearer", AliceToken);
                    staleReq.Headers.TryAddWithoutValidation("Accept-Encoding", "gzip");
                    staleReq.Headers.TryAddWithoutValidation("If-None-Match", $"\"{etag}\"");
                    using var staleRes = await http.SendAsync(staleReq);
                    Assert.Equal(HttpStatusCode.OK, staleRes.StatusCode);
                    Assert.NotEqual($"\"{etag}\"", staleRes.Headers.ETag?.Tag);
                    using var staleDoc = DecompressGzipJson(await staleRes.Content.ReadAsByteArrayAsync());
                    Assert.True(staleDoc.RootElement.GetProperty("stale").GetBoolean());
                    Assert.Equal(2, staleDoc.RootElement.GetProperty("programmes").GetProperty("201").GetArrayLength());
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
        long? maxMemoryBytesPerBackend = null)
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

                if (maxMemoryBytesPerBackend.HasValue)
                {
                    services.Configure<GuideCacheOptions>(options =>
                        options.MaxMemoryBytesPerBackend = maxMemoryBytesPerBackend.Value);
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
        client.DefaultRequestHeaders.Add("X-Test-Local-Port", localPort.ToString(CultureInfo.InvariantCulture));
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

    private static JsonDocument DecompressGzipJson(byte[] gzipBytes)
    {
        using var ms = new MemoryStream(gzipBytes);
        using var gzip = new GZipStream(ms, CompressionMode.Decompress);
        return JsonDocument.Parse(gzip);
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

    private sealed class SyntheticBulkDispatcharrClient(
        IReadOnlyList<DispatcharrCategory> categories,
        IReadOnlyList<DispatcharrChannel> channels,
        DispatcharrGridResult gridResult) : IDispatcharrClient
    {
        public Task<DispatcharrUser?> GetUserByUsernameAsync(DispatcharrBackendConfig backend, string username, CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();

        public Task<DispatcharrUser?> GetUserByIdAsync(DispatcharrBackendConfig backend, int userId, CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();

        public Task<DispatcharrUser> CreateUserAsync(DispatcharrBackendConfig backend, DispatcharrCreateUserRequest request, CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();

        public Task<DispatcharrUser> UpdateUserAsync(DispatcharrBackendConfig backend, int userId, DispatcharrUpdateUserRequest request, CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();

        public Task<string> GenerateApiKeyAsync(DispatcharrBackendConfig backend, int userId, string? fallbackUsername = null, string? fallbackPassword = null, CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();

        public Task RevokeApiKeyAsync(DispatcharrBackendConfig backend, int userId, CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();

        public Task<IReadOnlyList<DispatcharrChannel>> GetChannelsAsync(DispatcharrBackendConfig backend, int profileId, CancellationToken cancellationToken = default) =>
            Task.FromResult(channels);

        public Task<IReadOnlyList<DispatcharrCategory>> GetCategoriesAsync(DispatcharrBackendConfig backend, CancellationToken cancellationToken = default) =>
            Task.FromResult(categories);

        public Task<DispatcharrGridResult> GetGridAsync(DispatcharrBackendConfig backend, DateTimeOffset start, DateTimeOffset end, int profileId, CancellationToken cancellationToken = default) =>
            Task.FromResult(gridResult);

        public Task<IReadOnlyList<DispatcharrCurrentProgram>> GetCurrentProgramsAsync(DispatcharrBackendConfig backend, IReadOnlyList<string>? channelUuids = null, IReadOnlyList<int>? epgDataIds = null, CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();

        public Task<DispatcharrLogoResult?> GetLogoAsync(DispatcharrBackendConfig backend, int logoId, CancellationToken cancellationToken = default) =>
            Task.FromResult<DispatcharrLogoResult?>(null);
    }

    private sealed class FakeDispatcharrHttp : HttpMessageHandler
    {
        private readonly ConcurrentDictionary<string, BackendStub> _backends = new(StringComparer.Ordinal);
        private readonly ConcurrentDictionary<string, int> _gridPullCounts = new(StringComparer.Ordinal);
        private readonly ConcurrentQueue<CapturedRequest> _requests = new();

        public IReadOnlyList<CapturedRequest> Requests => _requests.ToArray();

        public void SetBackend(string backendId, string categoriesJson, string channelsJson, string gridJson) =>
            _backends[backendId] = new BackendStub(categoriesJson, channelsJson, gridJson, CatalogFailure: null, GridFailure: null);

        public void FailBackend(string backendId, HttpStatusCode status) =>
            _backends[backendId] = new BackendStub("[]", "[]", """{"data":[]}""", CatalogFailure: status, GridFailure: status);

        public void FailGrid(string backendId, HttpStatusCode status)
        {
            if (_backends.TryGetValue(backendId, out var current))
            {
                _backends[backendId] = current with { GridFailure = status };
            }
        }

        public int GridPullCount(string backendId) => _gridPullCounts.GetValueOrDefault(backendId);

        protected override Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request,
            CancellationToken cancellationToken)
        {
            var uri = request.RequestUri!;
            var apiKey = request.Headers.TryGetValues("X-API-Key", out var vals) ? vals.FirstOrDefault() : null;
            var backendId = ResolveBackendId(apiKey, uri);
            _requests.Enqueue(new CapturedRequest(backendId, uri.AbsolutePath, uri.PathAndQuery, apiKey));

            var path = uri.AbsolutePath;
            if (path == "/api/channels/groups/")
            {
                return Task.FromResult(RespondCatalog(backendId, static stub => stub.CategoriesJson));
            }

            if (path == "/api/channels/channels/")
            {
                return Task.FromResult(RespondCatalog(backendId, static stub => stub.ChannelsJson));
            }

            if (path == "/api/epg/grid/")
            {
                _gridPullCounts.AddOrUpdate(backendId, 1, static (_, c) => c + 1);
                return Task.FromResult(RespondGrid(backendId));
            }

            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.NotFound));
        }

        private HttpResponseMessage RespondCatalog(string backendId, Func<BackendStub, string> selectJson)
        {
            if (!_backends.TryGetValue(backendId, out var stub))
            {
                return new HttpResponseMessage(HttpStatusCode.NotFound);
            }

            if (stub.CatalogFailure is HttpStatusCode failure)
            {
                return new HttpResponseMessage(failure);
            }

            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(selectJson(stub), Encoding.UTF8, "application/json"),
            };
        }

        private HttpResponseMessage RespondGrid(string backendId)
        {
            if (!_backends.TryGetValue(backendId, out var stub))
            {
                return new HttpResponseMessage(HttpStatusCode.NotFound);
            }

            if (stub.GridFailure is HttpStatusCode failure)
            {
                return new HttpResponseMessage(failure);
            }

            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(stub.GridJson, Encoding.UTF8, "application/json"),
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

        private sealed record BackendStub(
            string CategoriesJson,
            string ChannelsJson,
            string GridJson,
            HttpStatusCode? CatalogFailure,
            HttpStatusCode? GridFailure);

        public sealed record CapturedRequest(string BackendId, string Path, string PathAndQuery, string? ApiKeyHeader);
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

    private sealed class StubChannelCatalog(ChannelCatalogSnapshot snapshot) : IChannelCatalog
    {
        public event EventHandler<ChannelCatalogSnapshotChangedEventArgs>? SnapshotChanged { add { } remove { } }

        public ChannelCatalogSnapshot? GetSnapshot(string backendId) =>
            string.Equals(backendId, snapshot.BackendId, StringComparison.Ordinal) ? snapshot : null;

        public Task<ChannelCatalogSnapshot?> GetSnapshotAsync(string backendId, CancellationToken cancellationToken = default) =>
            Task.FromResult(GetSnapshot(backendId));

        public Task<CatalogRefreshResult> RefreshBackendAsync(string backendId, CancellationToken cancellationToken = default) =>
            Task.FromResult(new CatalogRefreshResult(true, GetSnapshot(backendId), null));
    }

    private sealed class CapturingGuideLogger : ILogger<GuideCache>
    {
        private readonly ConcurrentQueue<(LogLevel Level, Exception? Exception, string Message)> _entries = new();

        public IReadOnlyList<(LogLevel Level, Exception? Exception, string Message)> Entries => _entries.ToArray();

        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(
            LogLevel logLevel,
            EventId eventId,
            TState state,
            Exception? exception,
            Func<TState, Exception?, string> formatter) =>
            _entries.Enqueue((logLevel, exception, formatter(state, exception)));
    }

    private sealed class BlockingGridDispatcharrClient(
        TaskCompletionSource enteredGrid,
        TaskCompletionSource allowUnwindAfterCancel,
        TaskCompletionSource unwindCompleted) : IDispatcharrClient
    {
        public Task<DispatcharrUser?> GetUserByUsernameAsync(DispatcharrBackendConfig backend, string username, CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();

        public Task<DispatcharrUser?> GetUserByIdAsync(DispatcharrBackendConfig backend, int userId, CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();

        public Task<DispatcharrUser> CreateUserAsync(DispatcharrBackendConfig backend, DispatcharrCreateUserRequest request, CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();

        public Task<DispatcharrUser> UpdateUserAsync(DispatcharrBackendConfig backend, int userId, DispatcharrUpdateUserRequest request, CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();

        public Task<string> GenerateApiKeyAsync(DispatcharrBackendConfig backend, int userId, string? fallbackUsername = null, string? fallbackPassword = null, CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();

        public Task RevokeApiKeyAsync(DispatcharrBackendConfig backend, int userId, CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();

        public Task<IReadOnlyList<DispatcharrChannel>> GetChannelsAsync(DispatcharrBackendConfig backend, int profileId, CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();

        public Task<IReadOnlyList<DispatcharrCategory>> GetCategoriesAsync(DispatcharrBackendConfig backend, CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();

        public async Task<DispatcharrGridResult> GetGridAsync(
            DispatcharrBackendConfig backend,
            DateTimeOffset start,
            DateTimeOffset end,
            int profileId,
            CancellationToken cancellationToken = default)
        {
            enteredGrid.TrySetResult();
            var cancelled = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            await using var reg = cancellationToken.Register(() => cancelled.TrySetResult());
            try
            {
                await cancelled.Task;
                await allowUnwindAfterCancel.Task;
                cancellationToken.ThrowIfCancellationRequested();
                return new DispatcharrGridResult([], 0);
            }
            finally
            {
                unwindCompleted.TrySetResult();
            }
        }

        public Task<IReadOnlyList<DispatcharrCurrentProgram>> GetCurrentProgramsAsync(DispatcharrBackendConfig backend, IReadOnlyList<string>? channelUuids = null, IReadOnlyList<int>? epgDataIds = null, CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();

        public Task<DispatcharrLogoResult?> GetLogoAsync(DispatcharrBackendConfig backend, int logoId, CancellationToken cancellationToken = default) =>
            Task.FromResult<DispatcharrLogoResult?>(null);
    }
}
