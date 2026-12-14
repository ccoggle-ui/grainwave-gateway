// SPDX-License-Identifier: AGPL-3.0-or-later
using System.Collections.Concurrent;
using System.Globalization;
using System.IO.Compression;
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
/// Task 17 channel and programme search endpoint contract: authenticated per-backend
/// case/diacritic-insensitive contains matching over ChannelCatalog names and IGuideIndex
/// programme title/subTitle in the next 48 h, channels ranked before programmes sorted by
/// start time, q >= 2 validation, limit boundary enforcement, zero per-request upstream
/// calls, snapshot coherence/staleness, and real loopback HTTP verification.
/// </summary>
public sealed class SearchEndpointTests : IDisposable
{
    private const int PublicPort = 18996;
    private const int AdminPort = 18997;

    private const string AdminToken = "synthetic-admin-token";
    private const string AliceToken = "synthetic-alice-token";
    private const string BobToken = "synthetic-bob-token";
    private const string CharlieToken = "synthetic-charlie-token";

    private const string AlphaAdminKey = "synthetic-alpha-admin-key-0001";
    private const string BetaAdminKey = "synthetic-beta-admin-key-0002";

    private static readonly SiloAccount AdminAccount = new("7", "root", "admin", null);
    private static readonly SiloAccount AliceAccount = new("42", "alice", "user", null);
    private static readonly SiloAccount BobAccount = new("43", "bob", "user", null);
    private static readonly SiloAccount CharlieAccount = new("44", "charlie", "user", null);

    private readonly string _tempDir = CreateTempDir();
    private readonly string _alphaKeyFile;
    private readonly string _betaKeyFile;

    public SearchEndpointTests()
    {
        _alphaKeyFile = Path.Combine(_tempDir, "alpha-admin.key");
        _betaKeyFile = Path.Combine(_tempDir, "beta-admin.key");
        File.WriteAllText(_alphaKeyFile, AlphaAdminKey + "\n");
        File.WriteAllText(_betaKeyFile, BetaAdminKey + "\n");
    }

    [Fact]
    public async Task Search_MatchesChannelNamesAndTitleOrSubTitle_SortsProgrammesByStart_AndMakesZeroPerRequestCalls()
    {
        var backendsFile = WriteBackendsFile(
            new DispatcharrBackendConfig("alpha", "Alpha", "http://127.0.0.1:19191", _alphaKeyFile, 1));

        var now = new DateTimeOffset(2026, 12, 3, 12, 0, 0, TimeSpan.Zero);
        var clock = new TestTimeProvider(now);
        var dispatcharr = new FakeDispatcharrHttp();

        dispatcharr.SetBackend(
            "alpha",
            """[{"id":1,"name":"Sports","channel_count":3}]""",
            """
            [
              {"id":10,"uuid":"uuid-10","channel_number":206,"name":"ESPN","tvg_id":"espn.us","channel_group_id":1,"logo_id":88},
              {"id":11,"uuid":"uuid-11","channel_number":207,"name":"FS1","tvg_id":"fs1.us","channel_group_id":1,"logo_id":89},
              {"id":12,"uuid":"uuid-12","channel_number":208,"name":"Local News","tvg_id":"local.us","channel_group_id":1}
            ]
            """,
            """
            {
              "data": [
                {
                  "id": "p-later",
                  "start_time": "2026-12-03T15:00:00Z",
                  "end_time": "2026-12-03T16:00:00Z",
                  "title": "College Basketball",
                  "sub_title": "ESPN Classic Rewind",
                  "description": "Retro broadcast.",
                  "tvg_id": "fs1.us"
                },
                {
                  "id": "p-desc-only",
                  "start_time": "2026-12-03T13:00:00Z",
                  "end_time": "2026-12-03T14:00:00Z",
                  "title": "Weather Report",
                  "sub_title": "Afternoon Update",
                  "description": "Sponsored by ESPN radio.",
                  "tvg_id": "local.us"
                },
                {
                  "id": "p-earlier",
                  "start_time": "2026-12-03T12:30:00Z",
                  "end_time": "2026-12-03T13:30:00Z",
                  "title": "ESPN First Take",
                  "sub_title": "Debate",
                  "description": "Morning panel.",
                  "tvg_id": "espn.us",
                  "is_new": true,
                  "is_live": true,
                  "is_premiere": true
                },
                {
                  "id": "p-tie-fs1",
                  "start_time": "2026-12-03T14:00:00Z",
                  "end_time": "2026-12-03T15:00:00Z",
                  "title": "ESPN Radio Live",
                  "tvg_id": "fs1.us"
                },
                {
                  "id": "p-tie-espn",
                  "start_time": "2026-12-03T14:00:00Z",
                  "end_time": "2026-12-03T15:00:00Z",
                  "title": "ESPN SportsCenter",
                  "tvg_id": "espn.us"
                }
              ]
            }
            """);

        using var factory = CreateFactory(backendsFile, dispatcharr, clock);
        await EnableUserAsync(factory, "42", "alice", "alpha");

        var requestsBeforeSearch = dispatcharr.Requests.Count;

        using var aliceClient = CreateClientForPort(factory, PublicPort, AliceToken);
        using var infoResponse = await aliceClient.GetAsync("/livetv/api/v1/info");
        Assert.Equal(HttpStatusCode.OK, infoResponse.StatusCode);
        using (var infoDoc = JsonDocument.Parse(await infoResponse.Content.ReadAsStringAsync()))
        {
            var features = infoDoc.RootElement.GetProperty("features").EnumerateArray().Select(e => e.GetString()).ToList();
            Assert.Contains("search", features);
        }

        using var response = await aliceClient.GetAsync("/livetv/api/v1/search?q=espn");
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal(requestsBeforeSearch, dispatcharr.Requests.Count);

        using var doc = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        var root = doc.RootElement;

        var channels = root.GetProperty("channels").EnumerateArray().ToList();
        Assert.Single(channels);
        Assert.Equal(10, channels[0].GetProperty("id").GetInt32());
        Assert.Equal("ESPN", channels[0].GetProperty("name").GetString());
        Assert.Equal("/livetv/api/v1/logos/alpha/88", channels[0].GetProperty("logoUrl").GetString());

        var programmes = root.GetProperty("programmes").EnumerateArray().ToList();
        Assert.Equal(4, programmes.Count);
        Assert.Equal("p-earlier", programmes[0].GetProperty("programme").GetProperty("id").GetString());
        Assert.Equal(10, programmes[0].GetProperty("channelId").GetInt32());
        Assert.True(programmes[0].GetProperty("programme").GetProperty("isLive").GetBoolean());
        Assert.True(programmes[0].GetProperty("programme").GetProperty("isNew").GetBoolean());
        Assert.True(programmes[0].GetProperty("programme").GetProperty("isPremiere").GetBoolean());

        // Tie at 14:00Z breaks deterministically by channel number (206 < 207).
        Assert.Equal("p-tie-espn", programmes[1].GetProperty("programme").GetProperty("id").GetString());
        Assert.Equal(10, programmes[1].GetProperty("channelId").GetInt32());
        Assert.Equal("p-tie-fs1", programmes[2].GetProperty("programme").GetProperty("id").GetString());
        Assert.Equal(11, programmes[2].GetProperty("channelId").GetInt32());

        // SubTitle-only match is included and description-only match is excluded.
        Assert.Equal("p-later", programmes[3].GetProperty("programme").GetProperty("id").GetString());
        Assert.Equal(11, programmes[3].GetProperty("channelId").GetInt32());
    }

    [Fact]
    public async Task Search_IsCaseAndDiacriticInsensitive_AcrossChannelNamesAndProgrammes()
    {
        var backendsFile = WriteBackendsFile(
            new DispatcharrBackendConfig("alpha", "Alpha", "http://127.0.0.1:19191", _alphaKeyFile, 1));

        var now = new DateTimeOffset(2026, 12, 3, 12, 0, 0, TimeSpan.Zero);
        var clock = new TestTimeProvider(now);
        var dispatcharr = new FakeDispatcharrHttp();

        dispatcharr.SetBackend(
            "alpha",
            """[{"id":1,"name":"Intl","channel_count":2}]""",
            """
            [
              {"id":10,"uuid":"uuid-10","channel_number":10,"name":"Café Deportes","tvg_id":"cafe.es","channel_group_id":1},
              {"id":11,"uuid":"uuid-11","channel_number":11,"name":"Cafe Mundo","tvg_id":"mundo.es","channel_group_id":1}
            ]
            """,
            """
            {
              "data": [
                {
                  "id": "p-nfd",
                  "start_time": "2026-12-03T12:30:00Z",
                  "end_time": "2026-12-03T13:30:00Z",
                  "title": "Fútbol Café\u0301",
                  "tvg_id": "cafe.es"
                },
                {
                  "id": "p-ascii",
                  "start_time": "2026-12-03T13:00:00Z",
                  "end_time": "2026-12-03T14:00:00Z",
                  "title": "Morning Show",
                  "sub_title": "Live from CAFE Studio",
                  "tvg_id": "mundo.es"
                }
              ]
            }
            """);

        using var factory = CreateFactory(backendsFile, dispatcharr, clock);
        await EnableUserAsync(factory, "42", "alice", "alpha");
        using var aliceClient = CreateClientForPort(factory, PublicPort, AliceToken);

        // Plain ASCII lowercase query matches accented NFC and NFD characters.
        using (var res = await aliceClient.GetAsync("/livetv/api/v1/search?q=cafe"))
        {
            Assert.Equal(HttpStatusCode.OK, res.StatusCode);
            using var doc = JsonDocument.Parse(await res.Content.ReadAsStringAsync());
            Assert.Equal(2, doc.RootElement.GetProperty("channels").GetArrayLength());
            Assert.Equal(2, doc.RootElement.GetProperty("programmes").GetArrayLength());
        }

        // Accented uppercase query matches ASCII channels and programmes too.
        using (var res = await aliceClient.GetAsync($"/livetv/api/v1/search?q={Uri.EscapeDataString("CAFÉ")}"))
        {
            Assert.Equal(HttpStatusCode.OK, res.StatusCode);
            using var doc = JsonDocument.Parse(await res.Content.ReadAsStringAsync());
            Assert.Equal(2, doc.RootElement.GetProperty("channels").GetArrayLength());
            Assert.Equal(2, doc.RootElement.GetProperty("programmes").GetArrayLength());
        }

        // Plain "futbol" matches "Fútbol Café".
        using (var res = await aliceClient.GetAsync("/livetv/api/v1/search?q=futbol"))
        {
            Assert.Equal(HttpStatusCode.OK, res.StatusCode);
            using var doc = JsonDocument.Parse(await res.Content.ReadAsStringAsync());
            Assert.Empty(doc.RootElement.GetProperty("channels").EnumerateArray());
            var programmes = doc.RootElement.GetProperty("programmes").EnumerateArray().ToList();
            Assert.Single(programmes);
            Assert.Equal("p-nfd", programmes[0].GetProperty("programme").GetProperty("id").GetString());
        }

        // Valid 2-text-element accented query (NFC and NFD) still succeeds and matches.
        foreach (var twoCharAccented in new[] { "fé", "fe\u0301", "\u0301ca" })
        {
            using var res = await aliceClient.GetAsync($"/livetv/api/v1/search?q={Uri.EscapeDataString(twoCharAccented)}");
            Assert.Equal(HttpStatusCode.OK, res.StatusCode);
            using var doc = JsonDocument.Parse(await res.Content.ReadAsStringAsync());
            Assert.NotEmpty(doc.RootElement.GetProperty("channels").EnumerateArray());
            Assert.NotEmpty(doc.RootElement.GetProperty("programmes").EnumerateArray());
        }
    }

    [Fact]
    public async Task Search_PreservesUnicodeTextElementSemantics_ForValidEmojiAndCombiningMarks()
    {
        var backendsFile = WriteBackendsFile(
            new DispatcharrBackendConfig("alpha", "Alpha", "http://127.0.0.1:19191", _alphaKeyFile, 1));

        var now = new DateTimeOffset(2026, 12, 3, 12, 0, 0, TimeSpan.Zero);
        var clock = new TestTimeProvider(now);
        var dispatcharr = new FakeDispatcharrHttp();

        dispatcharr.SetBackend(
            "alpha",
            """[{"id":1,"name":"Intl","channel_count":1}]""",
            """
            [
              {"id":10,"uuid":"uuid-10","channel_number":10,"name":"Sports 🏈⚽","tvg_id":"emoji.us","channel_group_id":1}
            ]
            """,
            """
            {
              "data": [
                {
                  "id": "p-family",
                  "start_time": "2026-12-03T12:30:00Z",
                  "end_time": "2026-12-03T13:30:00Z",
                  "title": "👨‍👩‍👧📺 Family Night",
                  "tvg_id": "emoji.us"
                }
              ]
            }
            """);

        using var factory = CreateFactory(backendsFile, dispatcharr, clock);
        await EnableUserAsync(factory, "42", "alice", "alpha");
        using var aliceClient = CreateClientForPort(factory, PublicPort, AliceToken);

        // Single emoji (surrogate pair or ZWJ sequence) is 1 text element -> 400 invalid_request.
        foreach (var singleEmoji in new[] { "🏈", "👨‍👩‍👧", "👍🏽" })
        {
            using var badRes = await aliceClient.GetAsync($"/livetv/api/v1/search?q={Uri.EscapeDataString(singleEmoji)}");
            Assert.Equal(HttpStatusCode.BadRequest, badRes.StatusCode);
            Assert.Equal(GatewayProblemCodes.InvalidRequest, await ReadProblemCodeAsync(badRes));
        }

        // Two-emoji queries (>= 2 text elements) succeed and match.
        using (var pairRes = await aliceClient.GetAsync($"/livetv/api/v1/search?q={Uri.EscapeDataString("🏈⚽")}"))
        {
            Assert.Equal(HttpStatusCode.OK, pairRes.StatusCode);
            using var doc = JsonDocument.Parse(await pairRes.Content.ReadAsStringAsync());
            var channels = doc.RootElement.GetProperty("channels").EnumerateArray().ToList();
            Assert.Single(channels);
            Assert.Equal(10, channels[0].GetProperty("id").GetInt32());
        }

        using (var zwjPairRes = await aliceClient.GetAsync($"/livetv/api/v1/search?q={Uri.EscapeDataString("👨‍👩‍👧📺")}"))
        {
            Assert.Equal(HttpStatusCode.OK, zwjPairRes.StatusCode);
            using var doc = JsonDocument.Parse(await zwjPairRes.Content.ReadAsStringAsync());
            var programmes = doc.RootElement.GetProperty("programmes").EnumerateArray().ToList();
            Assert.Single(programmes);
            Assert.Equal("p-family", programmes[0].GetProperty("programme").GetProperty("id").GetString());
        }
    }

    [Fact]
    public async Task Search_LimitsProgrammesToNext48Hours()
    {
        var backendsFile = WriteBackendsFile(
            new DispatcharrBackendConfig("alpha", "Alpha", "http://127.0.0.1:19191", _alphaKeyFile, 1));

        var now = new DateTimeOffset(2026, 12, 3, 12, 0, 0, TimeSpan.Zero);
        var clock = new TestTimeProvider(now);
        var dispatcharr = new FakeDispatcharrHttp();

        dispatcharr.SetBackend(
            "alpha",
            """[{"id":1,"name":"Sports","channel_count":1}]""",
            """[{"id":10,"uuid":"uuid-10","channel_number":10,"name":"Channel Ten","tvg_id":"ten.us","channel_group_id":1}]""",
            """
            {
              "data": [
                {
                  "id": "p-past",
                  "start_time": "2026-12-03T10:30:00Z",
                  "end_time": "2026-12-03T12:00:00Z",
                  "title": "Derby Past",
                  "tvg_id": "ten.us"
                },
                {
                  "id": "p-airing",
                  "start_time": "2026-12-03T11:30:00Z",
                  "end_time": "2026-12-03T12:30:00Z",
                  "title": "Derby Airing",
                  "tvg_id": "ten.us"
                },
                {
                  "id": "p-edge-in",
                  "start_time": "2026-12-05T11:59:59Z",
                  "end_time": "2026-12-05T12:59:59Z",
                  "title": "Derby Inside 48h",
                  "tvg_id": "ten.us"
                },
                {
                  "id": "p-edge-out",
                  "start_time": "2026-12-05T12:00:00Z",
                  "end_time": "2026-12-05T13:00:00Z",
                  "title": "Derby Outside 48h",
                  "tvg_id": "ten.us"
                }
              ]
            }
            """);

        using var factory = CreateFactory(backendsFile, dispatcharr, clock);
        await EnableUserAsync(factory, "42", "alice", "alpha");
        using var aliceClient = CreateClientForPort(factory, PublicPort, AliceToken);

        using var response = await aliceClient.GetAsync("/livetv/api/v1/search?q=derby");
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);

        using var doc = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        var ids = doc.RootElement.GetProperty("programmes")
            .EnumerateArray()
            .Select(p => p.GetProperty("programme").GetProperty("id").GetString())
            .ToList();

        Assert.Equal(["p-airing", "p-edge-in"], ids);
    }

    [Fact]
    public async Task Search_ValidatesQueryAndLimitBoundaries_AndRanksChannelsBeforeProgrammes()
    {
        var backendsFile = WriteBackendsFile(
            new DispatcharrBackendConfig("alpha", "Alpha", "http://127.0.0.1:19191", _alphaKeyFile, 1));

        var now = new DateTimeOffset(2026, 12, 3, 12, 0, 0, TimeSpan.Zero);
        var clock = new TestTimeProvider(now);
        var dispatcharr = new FakeDispatcharrHttp();

        var gridProgrammes = Enumerable.Range(0, 60).Select(i => new
        {
            id = $"p-{i:D2}",
            start_time = now.AddMinutes(i * 30).ToString("O"),
            end_time = now.AddMinutes((i + 1) * 30).ToString("O"),
            title = $"Sports Hour {i:D2}",
            tvg_id = "ch1.us",
        });

        dispatcharr.SetBackend(
            "alpha",
            """[{"id":1,"name":"Sports","channel_count":3}]""",
            """
            [
              {"id":10,"uuid":"uuid-10","channel_number":10,"name":"Sports 1","tvg_id":"ch1.us","channel_group_id":1},
              {"id":11,"uuid":"uuid-11","channel_number":11,"name":"Sports 2","tvg_id":"ch2.us","channel_group_id":1},
              {"id":12,"uuid":"uuid-12","channel_number":12,"name":"Sports 3","tvg_id":"ch3.us","channel_group_id":1}
            ]
            """,
            JsonSerializer.Serialize(new { data = gridProgrammes }));

        using var factory = CreateFactory(backendsFile, dispatcharr, clock);
        await EnableUserAsync(factory, "42", "alice", "alpha");
        using var aliceClient = CreateClientForPort(factory, PublicPort, AliceToken);

        // Invalid q inputs -> 400 invalid_request.
        string[] invalidQueries =
        [
            "/livetv/api/v1/search",
            "/livetv/api/v1/search?q=",
            "/livetv/api/v1/search?q=%20%20",
            "/livetv/api/v1/search?q=a",
            "/livetv/api/v1/search?q=%20a%20",
            $"/livetv/api/v1/search?q={Uri.EscapeDataString("e\u0301")}",
            $"/livetv/api/v1/search?q={Uri.EscapeDataString("\u00e9")}",
            "/livetv/api/v1/search?q=%CC%81a",
            "/livetv/api/v1/search?q=%CC%81a%CC%82",
            "/livetv/api/v1/search?q=%CC%81%CC%82",
            "/livetv/api/v1/search?q=%CC%81%20a",
        ];

        foreach (var path in invalidQueries)
        {
            using var badRes = await aliceClient.GetAsync(path);
            Assert.Equal(HttpStatusCode.BadRequest, badRes.StatusCode);
            Assert.Equal(GatewayProblemCodes.InvalidRequest, await ReadProblemCodeAsync(badRes));
        }

        // Invalid limit inputs -> 400 invalid_request.
        string[] invalidLimits =
        [
            "/livetv/api/v1/search?q=sports&limit=0",
            "/livetv/api/v1/search?q=sports&limit=-5",
            "/livetv/api/v1/search?q=sports&limit=201",
            "/livetv/api/v1/search?q=sports&limit=abc",
        ];

        foreach (var path in invalidLimits)
        {
            using var badRes = await aliceClient.GetAsync(path);
            Assert.Equal(HttpStatusCode.BadRequest, badRes.StatusCode);
            Assert.Equal(GatewayProblemCodes.InvalidRequest, await ReadProblemCodeAsync(badRes));
        }

        // Default limit = 50 total (3 channels + 47 earliest programmes).
        using (var defaultRes = await aliceClient.GetAsync("/livetv/api/v1/search?q=sports"))
        {
            Assert.Equal(HttpStatusCode.OK, defaultRes.StatusCode);
            using var doc = JsonDocument.Parse(await defaultRes.Content.ReadAsStringAsync());
            var channels = doc.RootElement.GetProperty("channels");
            var programmes = doc.RootElement.GetProperty("programmes");
            Assert.Equal(3, channels.GetArrayLength());
            Assert.Equal(47, programmes.GetArrayLength());
            Assert.Equal("p-00", programmes[0].GetProperty("programme").GetProperty("id").GetString());
            Assert.Equal("p-46", programmes[46].GetProperty("programme").GetProperty("id").GetString());
        }

        // Channels rank first within smaller limit=4 (3 channels + 1 earliest programme).
        using (var limit4Res = await aliceClient.GetAsync("/livetv/api/v1/search?q=sports&limit=4"))
        {
            Assert.Equal(HttpStatusCode.OK, limit4Res.StatusCode);
            using var doc = JsonDocument.Parse(await limit4Res.Content.ReadAsStringAsync());
            Assert.Equal(3, doc.RootElement.GetProperty("channels").GetArrayLength());
            var programmes = doc.RootElement.GetProperty("programmes").EnumerateArray().ToList();
            Assert.Single(programmes);
            Assert.Equal("p-00", programmes[0].GetProperty("programme").GetProperty("id").GetString());
        }

        // When channel hits fill limit=2, channels take all slots and programmes is empty.
        using (var limit2Res = await aliceClient.GetAsync("/livetv/api/v1/search?q=sports&limit=2"))
        {
            Assert.Equal(HttpStatusCode.OK, limit2Res.StatusCode);
            using var doc = JsonDocument.Parse(await limit2Res.Content.ReadAsStringAsync());
            var channels = doc.RootElement.GetProperty("channels").EnumerateArray().ToList();
            Assert.Equal(2, channels.Count);
            Assert.Equal(10, channels[0].GetProperty("id").GetInt32());
            Assert.Equal(11, channels[1].GetProperty("id").GetInt32());
            Assert.Empty(doc.RootElement.GetProperty("programmes").EnumerateArray());
        }
    }

    [Fact]
    public async Task Search_EnforcesAuthBackendIsolation_CoherentSnapshots_AndUnavailableStates()
    {
        var backendsFile = WriteBackendsFile(
            new DispatcharrBackendConfig("alpha", "Alpha", "http://127.0.0.1:19191", _alphaKeyFile, 1),
            new DispatcharrBackendConfig("beta", "Beta", "http://127.0.0.1:19192", _betaKeyFile, 2),
            new DispatcharrBackendConfig("down", "Down", "http://127.0.0.1:19193", _betaKeyFile, 3));

        var now = new DateTimeOffset(2026, 12, 3, 12, 0, 0, TimeSpan.Zero);
        var clock = new TestTimeProvider(now);
        var dispatcharr = new FakeDispatcharrHttp();

        dispatcharr.SetBackend(
            "alpha",
            """[{"id":1,"name":"Sports","channel_count":2}]""",
            """
            [
              {"id":10,"uuid":"uuid-10","channel_number":10,"name":"ESPN Alpha","tvg_id":"espn.alpha","channel_group_id":1},
              {"id":11,"uuid":"uuid-11","channel_number":11,"name":"Temp Alpha","tvg_id":"temp.alpha","channel_group_id":1}
            ]
            """,
            """
            {
              "data": [
                {
                  "id": "alpha-1",
                  "start_time": "2026-12-03T12:30:00Z",
                  "end_time": "2026-12-03T13:30:00Z",
                  "title": "Shared Match Alpha",
                  "tvg_id": "espn.alpha"
                },
                {
                  "id": "alpha-temp",
                  "start_time": "2026-12-03T12:30:00Z",
                  "end_time": "2026-12-03T13:30:00Z",
                  "title": "Shared Match Temp",
                  "tvg_id": "temp.alpha"
                }
              ]
            }
            """);

        dispatcharr.SetBackend(
            "beta",
            """[{"id":2,"name":"News","channel_count":1}]""",
            """[{"id":20,"uuid":"uuid-20","channel_number":20,"name":"Beta News","tvg_id":"news.beta","channel_group_id":2}]""",
            """
            {
              "data": [
                {
                  "id": "beta-1",
                  "start_time": "2026-12-03T12:30:00Z",
                  "end_time": "2026-12-03T13:30:00Z",
                  "title": "Shared Match Beta",
                  "tvg_id": "news.beta"
                }
              ]
            }
            """);

        dispatcharr.FailBackend("down", HttpStatusCode.ServiceUnavailable);

        using var factory = CreateFactory(backendsFile, dispatcharr, clock);
        await EnableUserAsync(factory, "42", "alice", "alpha");
        await EnableUserAsync(factory, "43", "bob", "beta");

        // Unauthenticated -> 401.
        using (var anonClient = CreateClientForPort(factory, PublicPort, token: null))
        using (var anonRes = await anonClient.GetAsync("/livetv/api/v1/search?q=shared"))
        {
            Assert.Equal(HttpStatusCode.Unauthorized, anonRes.StatusCode);
        }

        // User without LiveTV enabled -> 403.
        using (var charlieClient = CreateClientForPort(factory, PublicPort, CharlieToken))
        using (var charlieRes = await charlieClient.GetAsync("/livetv/api/v1/search?q=shared"))
        {
            Assert.Equal(HttpStatusCode.Forbidden, charlieRes.StatusCode);
            Assert.Equal(SiloAuthFailureCodes.LiveTvNotEnabled, await ReadProblemCodeAsync(charlieRes));
        }

        // Public search endpoint is 404 on the admin listener port.
        using (var adminPortClient = CreateClientForPort(factory, AdminPort, AliceToken))
        using (var adminPortRes = await adminPortClient.GetAsync("/livetv/api/v1/search?q=shared"))
        {
            Assert.Equal(HttpStatusCode.NotFound, adminPortRes.StatusCode);
        }

        // Backend isolation: Alice sees only alpha; Bob sees only beta.
        using var aliceClient = CreateClientForPort(factory, PublicPort, AliceToken);
        using var bobClient = CreateClientForPort(factory, PublicPort, BobToken);

        using (var aliceRes = await aliceClient.GetAsync("/livetv/api/v1/search?q=shared"))
        {
            Assert.Equal(HttpStatusCode.OK, aliceRes.StatusCode);
            using var doc = JsonDocument.Parse(await aliceRes.Content.ReadAsStringAsync());
            var ids = doc.RootElement.GetProperty("programmes")
                .EnumerateArray()
                .Select(p => p.GetProperty("programme").GetProperty("id").GetString())
                .ToList();
            Assert.Equal(["alpha-1", "alpha-temp"], ids);
        }

        using (var bobRes = await bobClient.GetAsync("/livetv/api/v1/search?q=shared"))
        {
            Assert.Equal(HttpStatusCode.OK, bobRes.StatusCode);
            using var doc = JsonDocument.Parse(await bobRes.Content.ReadAsStringAsync());
            var ids = doc.RootElement.GetProperty("programmes")
                .EnumerateArray()
                .Select(p => p.GetProperty("programme").GetProperty("id").GetString())
                .ToList();
            Assert.Equal(["beta-1"], ids);
        }

        // Coherent snapshot handling: catalog refreshes to hide channel 11 while guide still holds channel 11's programme.
        dispatcharr.SetBackend(
            "alpha",
            """[{"id":1,"name":"Sports","channel_count":1}]""",
            """
            [
              {"id":10,"uuid":"uuid-10","channel_number":10,"name":"ESPN Alpha","tvg_id":"espn.alpha","channel_group_id":1},
              {"id":11,"uuid":"uuid-11","channel_number":11,"name":"Temp Alpha","tvg_id":"temp.alpha","channel_group_id":1,"hidden_from_output":true}
            ]
            """,
            """{"data":[]}""");

        var catalog = factory.Services.GetRequiredService<ChannelCatalog>();
        var catalogRefresh = await catalog.RefreshBackendAsync("alpha");
        Assert.True(catalogRefresh.Succeeded);

        using (var coherentRes = await aliceClient.GetAsync("/livetv/api/v1/search?q=shared"))
        {
            Assert.Equal(HttpStatusCode.OK, coherentRes.StatusCode);
            using var doc = JsonDocument.Parse(await coherentRes.Content.ReadAsStringAsync());
            var ids = doc.RootElement.GetProperty("programmes")
                .EnumerateArray()
                .Select(p => p.GetProperty("programme").GetProperty("id").GetString())
                .ToList();
            Assert.Equal(["alpha-1"], ids);
        }

        // User on an unpopulated backend with no catalog or guide snapshot -> 503 backend_unavailable.
        await EnableUserAsync(factory, "43", "bob", "down");
        using (var downRes = await bobClient.GetAsync("/livetv/api/v1/search?q=shared"))
        {
            Assert.Equal(HttpStatusCode.ServiceUnavailable, downRes.StatusCode);
            Assert.Equal(GatewayProblemCodes.BackendUnavailable, await ReadProblemCodeAsync(downRes));
        }

        // Catalog populated while guide is still unpopulated -> 200 OK with channels only.
        dispatcharr.SetBackend(
            "down",
            """[{"id":3,"name":"DownCat","channel_count":1}]""",
            """[{"id":30,"uuid":"uuid-30","channel_number":30,"name":"Down Backup HD","tvg_id":"down.us","channel_group_id":3}]""",
            """{"data":[]}""");
        dispatcharr.FailGrid("down", HttpStatusCode.ServiceUnavailable);

        var downCatalogRefresh = await catalog.RefreshBackendAsync("down");
        Assert.True(downCatalogRefresh.Succeeded);

        using (var partialRes = await bobClient.GetAsync("/livetv/api/v1/search?q=backup"))
        {
            Assert.Equal(HttpStatusCode.OK, partialRes.StatusCode);
            using var doc = JsonDocument.Parse(await partialRes.Content.ReadAsStringAsync());
            var channels = doc.RootElement.GetProperty("channels").EnumerateArray().ToList();
            Assert.Single(channels);
            Assert.Equal(30, channels[0].GetProperty("id").GetInt32());
            Assert.Empty(doc.RootElement.GetProperty("programmes").EnumerateArray());
        }
    }

    [Fact]
    public async Task RealLoopbackHttp_ExercisesSearchHappyValidationStaleAndBackendIsolation()
    {
        var clock = new TestTimeProvider(new DateTimeOffset(2026, 12, 3, 1, 30, 0, TimeSpan.Zero));
        var categoriesJson = LoadFixture("categories.json");
        var channelsJson = LoadFixture("channels-profile-1.json");
        var gridJson = LoadFixture("epg-grid.json");
        var failGrid = false;

        var mockDispatcharrPort = AllocateFreeLoopbackPort();
        var mockBuilder = WebApplication.CreateBuilder();
        mockBuilder.WebHost.UseKestrel(kestrel => kestrel.Listen(IPAddress.Loopback, mockDispatcharrPort));
        mockBuilder.Logging.ClearProviders();

        await using var mockDispatcharr = mockBuilder.Build();
        mockDispatcharr.MapGet("/api/channels/groups/", (HttpRequest req) =>
        {
            var apiKey = req.Headers["X-API-Key"].ToString();
            return apiKey == BetaAdminKey
                ? Results.Text("""[{"id":9,"name":"Beta","channel_count":1}]""", "application/json")
                : Results.Text(categoriesJson, "application/json");
        });
        mockDispatcharr.MapGet("/api/channels/channels/", (HttpRequest req) =>
        {
            var apiKey = req.Headers["X-API-Key"].ToString();
            return apiKey == BetaAdminKey
                ? Results.Text("""[{"id":901,"uuid":"uuid-beta","channel_number":901,"name":"Beta Sports","tvg_id":"beta.us","channel_group_id":9}]""", "application/json")
                : Results.Text(channelsJson, "application/json");
        });
        mockDispatcharr.MapGet("/api/epg/grid/", (HttpRequest req) =>
        {
            if (Volatile.Read(ref failGrid))
            {
                return Results.StatusCode(StatusCodes.Status503ServiceUnavailable);
            }

            var apiKey = req.Headers["X-API-Key"].ToString();
            return apiKey == BetaAdminKey
                ? Results.Text("""{"data":[{"id":"beta-prog","start_time":"2026-12-03T02:00:00Z","end_time":"2026-12-03T03:00:00Z","title":"Beta Match","tvg_id":"beta.us"}]}""", "application/json")
                : Results.Text(gridJson, "application/json");
        });

        await mockDispatcharr.StartAsync();
        try
        {
            var backendsFile = WriteBackendsFile(
                new DispatcharrBackendConfig(
                    "alpha",
                    "Loopback Alpha",
                    $"http://127.0.0.1:{mockDispatcharrPort}",
                    _alphaKeyFile,
                    ChannelProfileId: 1),
                new DispatcharrBackendConfig(
                    "beta",
                    "Loopback Beta",
                    $"http://127.0.0.1:{mockDispatcharrPort}",
                    _betaKeyFile,
                    ChannelProfileId: 2));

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

                // Enable synthetic users on distinct backends over real admin TCP port.
                foreach (var (uid, username, backendId) in new[]
                {
                    ("42", "alice", "alpha"),
                    ("43", "bob", "beta"),
                })
                {
                    using var putReq = new HttpRequestMessage(HttpMethod.Put, $"http://127.0.0.1:{realAdminPort}/admin/api/users/{uid}");
                    putReq.Headers.Authorization = new("Bearer", AdminToken);
                    putReq.Headers.TryAddWithoutValidation("X-Grainwave-Admin", "1");
                    putReq.Content = new StringContent(
                        $$"""{"username":"{{username}}","enabled":true,"backendId":"{{backendId}}","streamLimit":2}""",
                        Encoding.UTF8,
                        "application/json");
                    using var putRes = await http.SendAsync(putReq);
                    Assert.Equal(HttpStatusCode.OK, putRes.StatusCode);
                }

                // Happy path over real TCP with Accept-Encoding: gzip: "espn" returns ESPN HD channel and dummy programme.
                using (var searchReq = new HttpRequestMessage(
                    HttpMethod.Get,
                    $"http://127.0.0.1:{realPublicPort}/livetv/api/v1/search?q=espn"))
                {
                    searchReq.Headers.Authorization = new("Bearer", AliceToken);
                    searchReq.Headers.TryAddWithoutValidation("Accept-Encoding", "gzip");
                    using var searchRes = await http.SendAsync(searchReq);

                    Assert.Equal(HttpStatusCode.OK, searchRes.StatusCode);
                    Assert.Contains("gzip", searchRes.Content.Headers.ContentEncoding, StringComparer.OrdinalIgnoreCase);

                    using var doc = DecompressGzipJson(await searchRes.Content.ReadAsByteArrayAsync());
                    var channels = doc.RootElement.GetProperty("channels").EnumerateArray().ToList();
                    Assert.Single(channels);
                    Assert.Equal(201, channels[0].GetProperty("id").GetInt32());
                    Assert.Equal("ESPN HD", channels[0].GetProperty("name").GetString());

                    var programmes = doc.RootElement.GetProperty("programmes").EnumerateArray().ToList();
                    Assert.Single(programmes);
                    Assert.Equal(201, programmes[0].GetProperty("channelId").GetInt32());
                    Assert.Equal("dummy-standard-201-20261203T020000", programmes[0].GetProperty("programme").GetProperty("id").GetString());
                }

                // Happy path: "live" matches SportsCenter via subTitle ("Live Edition").
                using (var subReq = new HttpRequestMessage(
                    HttpMethod.Get,
                    $"http://127.0.0.1:{realPublicPort}/livetv/api/v1/search?q=live"))
                {
                    subReq.Headers.Authorization = new("Bearer", AliceToken);
                    using var subRes = await http.SendAsync(subReq);
                    Assert.Equal(HttpStatusCode.OK, subRes.StatusCode);
                    using var doc = JsonDocument.Parse(await subRes.Content.ReadAsStringAsync());
                    Assert.Empty(doc.RootElement.GetProperty("channels").EnumerateArray());
                    var programmes = doc.RootElement.GetProperty("programmes").EnumerateArray().ToList();
                    Assert.Single(programmes);
                    Assert.Equal("9001", programmes[0].GetProperty("programme").GetProperty("id").GetString());
                }

                // Backend isolation over real TCP: Bob on beta sees no alpha ESPN hits.
                using (var bobReq = new HttpRequestMessage(
                    HttpMethod.Get,
                    $"http://127.0.0.1:{realPublicPort}/livetv/api/v1/search?q=espn"))
                {
                    bobReq.Headers.Authorization = new("Bearer", BobToken);
                    using var bobRes = await http.SendAsync(bobReq);
                    Assert.Equal(HttpStatusCode.OK, bobRes.StatusCode);
                    using var doc = JsonDocument.Parse(await bobRes.Content.ReadAsStringAsync());
                    Assert.Empty(doc.RootElement.GetProperty("channels").EnumerateArray());
                    Assert.Empty(doc.RootElement.GetProperty("programmes").EnumerateArray());
                }

                // Failure path: q="a" and q=%CC%81a -> 400 invalid_request; limit=201 -> 400 invalid_request.
                foreach (var badQueryPath in new[] { "/livetv/api/v1/search?q=a", "/livetv/api/v1/search?q=%CC%81a" })
                {
                    using var shortReq = new HttpRequestMessage(
                        HttpMethod.Get,
                        $"http://127.0.0.1:{realPublicPort}{badQueryPath}");
                    shortReq.Headers.Authorization = new("Bearer", AliceToken);
                    using var shortRes = await http.SendAsync(shortReq);
                    Assert.Equal(HttpStatusCode.BadRequest, shortRes.StatusCode);
                    Assert.Equal(GatewayProblemCodes.InvalidRequest, await ReadProblemCodeAsync(shortRes));
                }

                // Happy path with valid accented 2-character query over real TCP: "és" folds to "es" and matches ESPN HD.
                using (var accentedReq = new HttpRequestMessage(
                    HttpMethod.Get,
                    $"http://127.0.0.1:{realPublicPort}/livetv/api/v1/search?q={Uri.EscapeDataString("és")}"))
                {
                    accentedReq.Headers.Authorization = new("Bearer", AliceToken);
                    using var accentedRes = await http.SendAsync(accentedReq);
                    Assert.Equal(HttpStatusCode.OK, accentedRes.StatusCode);
                    using var doc = JsonDocument.Parse(await accentedRes.Content.ReadAsStringAsync());
                    var channels = doc.RootElement.GetProperty("channels").EnumerateArray().ToList();
                    Assert.Single(channels);
                    Assert.Equal(201, channels[0].GetProperty("id").GetInt32());
                }

                using (var badLimitReq = new HttpRequestMessage(
                    HttpMethod.Get,
                    $"http://127.0.0.1:{realPublicPort}/livetv/api/v1/search?q=espn&limit=201"))
                {
                    badLimitReq.Headers.Authorization = new("Bearer", AliceToken);
                    using var badLimitRes = await http.SendAsync(badLimitReq);
                    Assert.Equal(HttpStatusCode.BadRequest, badLimitRes.StatusCode);
                    Assert.Equal(GatewayProblemCodes.InvalidRequest, await ReadProblemCodeAsync(badLimitRes));
                }

                // Public search endpoint is 404 on admin port.
                using (var adminPortReq = new HttpRequestMessage(
                    HttpMethod.Get,
                    $"http://127.0.0.1:{realAdminPort}/livetv/api/v1/search?q=espn"))
                {
                    adminPortReq.Headers.Authorization = new("Bearer", AliceToken);
                    using var adminPortRes = await http.SendAsync(adminPortReq);
                    Assert.Equal(HttpStatusCode.NotFound, adminPortRes.StatusCode);
                }

                // Guide refresh failure keeps retained snapshot and marks search response stale: true.
                Volatile.Write(ref failGrid, true);
                var guideCache = gateway.Services.GetRequiredService<IGuideCache>();
                var failedRefresh = await guideCache.RefreshBackendAsync("alpha");
                Assert.False(failedRefresh.Succeeded);

                using (var staleReq = new HttpRequestMessage(
                    HttpMethod.Get,
                    $"http://127.0.0.1:{realPublicPort}/livetv/api/v1/search?q=espn"))
                {
                    staleReq.Headers.Authorization = new("Bearer", AliceToken);
                    using var staleRes = await http.SendAsync(staleReq);
                    Assert.Equal(HttpStatusCode.OK, staleRes.StatusCode);
                    using var doc = JsonDocument.Parse(await staleRes.Content.ReadAsStringAsync());
                    Assert.True(doc.RootElement.GetProperty("stale").GetBoolean());
                    Assert.Single(doc.RootElement.GetProperty("channels").EnumerateArray());
                    Assert.Single(doc.RootElement.GetProperty("programmes").EnumerateArray());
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

    private static string CreateTempDir()
    {
        var dir = Path.Combine(
            Path.GetTempPath(),
            $"grainwave-search-tests-{Guid.NewGuid():N}");
        Directory.CreateDirectory(dir);
        return dir;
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
        TimeProvider clock)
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
                services.Replace(ServiceDescriptor.Singleton(clock));

                services.RemoveAll<IDispatcharrClient>();
                services.AddSingleton<IDispatcharrClient>(provider =>
                    new DispatcharrClient(
                        new HttpClient(dispatcharr),
                        provider.GetRequiredService<ILogger<DispatcharrClient>>()));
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

    private static int AllocateFreeLoopbackPort()
    {
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        return ((IPEndPoint)listener.LocalEndpoint).Port;
    }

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

        protected override Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request,
            CancellationToken cancellationToken)
        {
            var uri = request.RequestUri!;
            var apiKey = request.Headers.TryGetValues("X-API-Key", out var vals) ? vals.FirstOrDefault() : null;
            var backendId = ResolveBackendId(apiKey, uri);
            _requests.Enqueue(new CapturedRequest(backendId, uri.AbsolutePath, uri.PathAndQuery));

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
            if (uri.Port == 19193)
            {
                return "down";
            }

            if (uri.Port == 19192 || string.Equals(apiKey, BetaAdminKey, StringComparison.Ordinal))
            {
                return _backends.ContainsKey("down") && _backends.ContainsKey("beta") == false ? "down" : "beta";
            }

            return "alpha";
        }

        private sealed record BackendStub(
            string CategoriesJson,
            string ChannelsJson,
            string GridJson,
            HttpStatusCode? CatalogFailure,
            HttpStatusCode? GridFailure);

        public sealed record CapturedRequest(string BackendId, string Path, string PathAndQuery);
    }

    private sealed class TestTimeProvider(DateTimeOffset start) : TimeProvider
    {
        private readonly Lock _lock = new();
        private DateTimeOffset _now = start;

        public override DateTimeOffset GetUtcNow()
        {
            lock (_lock)
            {
                return _now;
            }
        }
    }
}
