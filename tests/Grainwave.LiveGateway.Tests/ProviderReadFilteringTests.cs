// SPDX-License-Identifier: AGPL-3.0-or-later
using System.Collections.Concurrent;
using System.Collections.Immutable;
using System.Globalization;
using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using Grainwave.LiveGateway.Auth;
using Grainwave.LiveGateway.Backends;
using Grainwave.LiveGateway.Catalog;
using Grainwave.LiveGateway.Endpoints;
using Grainwave.LiveGateway.Guide;
using Grainwave.LiveGateway.Providers;
using Grainwave.LiveGateway.Provisioning;
using Grainwave.LiveGateway.Sports;
using Grainwave.LiveGateway.Storage;
using Grainwave.Sports;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Logging;

namespace Grainwave.LiveGateway.Tests;

/// <summary>
/// Step 3 provider-list read filtering and user-sync merge contract: verifies every
/// viewer read endpoint (<c>/channels</c>, <c>/search</c>, <c>/guide</c>, <c>/now</c>,
/// <c>/sports/schedule</c>, <c>/sports/live</c>, <c>/sports/calendar</c>,
/// <c>/sports/games/{id}</c>, <c>/sports/games/{id}/enrichment</c>, <c>/sports/teams</c>,
/// <c>/sports/teams/{league}/{teamId}</c>) and <c>/me/favorites</c> + <c>/me/channel-order</c>
/// writes for a limited and an unlimited user on the same two-provider backend.
/// </summary>
public sealed class ProviderReadFilteringTests : IDisposable
{
    private const int PublicPort = 18996;
    private const int AdminPort = 18997;

    private const string AdminToken = "synthetic-provider-read-admin-token";
    private const string AliceToken = "synthetic-provider-read-alice-token";
    private const string BobToken = "synthetic-provider-read-bob-token";
    private const string CharlieToken = "synthetic-provider-read-charlie-token";

    private static readonly SiloAccount AdminAccount = new("7", "root", "admin", null);
    private static readonly SiloAccount AliceAccount = new("42", "alice", "user", null);
    private static readonly SiloAccount BobAccount = new("43", "bob", "user", null);
    private static readonly SiloAccount CharlieAccount = new("44", "charlie", "user", null);

    // Matches the live/20261203 ESPN fixture window (2026-12-04T00:30Z Heat/Wizards, 03:00Z Jazz/Blazers).
    private static readonly DateTimeOffset TestNow = new(2026, 12, 3, 12, 0, 0, TimeSpan.Zero);
    private const string JazzGameId = "espn:401910089";
    private const string HeatGameId = "espn:401910086";

    private const int ProvAAccountId = 2;
    private const int ProvBAccountId = 3;

    private static readonly SportsTeam UtahJazz = new(
        "nba", "26", "Utah Jazz", "Jazz", "UTAH", "Utah", "Jazz", "#4e008e", "#79a3dc",
        "https://a.espncdn.com/i/teamlogos/nba/500/utah.png");
    private static readonly SportsTeam PortlandTrailBlazers = new(
        "nba", "22", "Portland Trail Blazers", "Trail Blazers", "POR", "Portland", "Trail Blazers", null, null, null);
    private static readonly SportsTeam MiamiHeat = new(
        "nba", "14", "Miami Heat", "Heat", "MIA", "Miami", "Heat", null, null, null);

    private static readonly SportsTeam[] AllTeams = [UtahJazz, PortlandTrailBlazers, MiamiHeat];

    private readonly string _tempDir;
    private readonly string _alphaKeyFile;
    private readonly string _backendsFile;
    private readonly FakeChannelCatalog _catalog = new();
    private readonly FakeChannelStreamIndex _streamIndex = new();
    private readonly MutableTeamCatalogProvider _teams = new(new SportsTeamCatalog(1, AllTeams));
    private readonly CountingProviderChannelResolverFactory _resolverSpy = new();

    public ProviderReadFilteringTests()
    {
        _tempDir = Path.Combine(
            Path.GetTempPath(),
            $"grainwave-provider-read-tests-{Guid.NewGuid():N}");
        Directory.CreateDirectory(_tempDir);
        _alphaKeyFile = Path.Combine(_tempDir, "alpha-admin.key");
        File.WriteAllText(_alphaKeyFile, "synthetic-alpha-admin-key-0001\n");
        _backendsFile = WriteBackendsFile();
        _catalog.SetSnapshot(BuildTwoProviderCatalogSnapshot("alpha-raw-etag-1"));
        _streamIndex.SetSnapshot(BuildInitialStreamIndexSnapshot(version: 1));
    }

    public void Dispose()
    {
        try
        {
            if (Directory.Exists(_tempDir))
            {
                Directory.Delete(_tempDir, recursive: true);
            }
        }
        catch
        {
            // Best-effort temp cleanup.
        }
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Channels_FiltersAfterProjection_RecomputesGroupCounts_AndVariesETagByAllowedSet(
        bool limitedFirst)
    {
        using var factory = await StartAsync();
        await SetProviderListAsync(factory, "43", ["prov-a"]);
        await SetProviderListAsync(factory, "44", ["prov-empty"]);

        // Configure a layout override renaming group 10 -> "Pro Basketball" so we prove filtering
        // runs after ChannelLayoutProjection.Project without poisoning the projection cache.
        var layoutService = factory.Services.GetRequiredService<IChannelGroupLayoutService>();
        var saveLayout = await layoutService.PutAsync(
            "alpha",
            new ChannelGroupLayoutDocument(
                [new ChannelGroupOverride(10, DisplayName: "Pro Basketball")],
                [],
                []),
            IfMatchCondition.None,
            actor: "admin:7");
        Assert.Equal(ChannelGroupLayoutPutStatus.Succeeded, saveLayout.Status);

        using var alice = CreateClientForPort(factory, PublicPort, AliceToken);
        using var bob = CreateClientForPort(factory, PublicPort, BobToken);
        using var charlie = CreateClientForPort(factory, PublicPort, CharlieToken);

        string aliceEtag = string.Empty;
        string bobEtag = string.Empty;

        async Task VerifyAliceAsync()
        {
            var resolverCallsBefore = _resolverSpy.CallCount;
            using var res = await alice.GetAsync("/livetv/api/v1/channels");
            Assert.Equal(HttpStatusCode.OK, res.StatusCode);
            Assert.Equal(resolverCallsBefore, _resolverSpy.CallCount);
            aliceEtag = res.Headers.ETag!.ToString();

            using var doc = JsonDocument.Parse(await res.Content.ReadAsStringAsync());
            var groups = doc.RootElement.GetProperty("groups").EnumerateArray().ToList();
            Assert.Equal(2, groups.Count);
            Assert.Equal("Pro Basketball", groups[0].GetProperty("name").GetString());
            Assert.Equal(4, groups[0].GetProperty("channelCount").GetInt32());
            Assert.Equal(0, groups[0].GetProperty("order").GetInt32());
            Assert.Equal("ProvB News", groups[1].GetProperty("name").GetString());
            Assert.Equal(1, groups[1].GetProperty("channelCount").GetInt32());
            Assert.Equal(1, groups[1].GetProperty("order").GetInt32());

            var ids = doc.RootElement.GetProperty("channels").EnumerateArray()
                .Select(static c => c.GetProperty("id").GetInt32())
                .ToList();
            Assert.Equal([101, 102, 104, 105, 201], ids);
        }

        async Task VerifyBobAsync()
        {
            using var res = await bob.GetAsync("/livetv/api/v1/channels");
            Assert.Equal(HttpStatusCode.OK, res.StatusCode);
            bobEtag = res.Headers.ETag!.ToString();

            using var doc = JsonDocument.Parse(await res.Content.ReadAsStringAsync());
            var groups = doc.RootElement.GetProperty("groups").EnumerateArray().ToList();
            var onlyGroup = Assert.Single(groups);
            Assert.Equal(10, onlyGroup.GetProperty("id").GetInt32());
            Assert.Equal("Pro Basketball", onlyGroup.GetProperty("name").GetString());
            Assert.Equal(1, onlyGroup.GetProperty("channelCount").GetInt32());
            Assert.Equal(0, onlyGroup.GetProperty("order").GetInt32());

            var ids = doc.RootElement.GetProperty("channels").EnumerateArray()
                .Select(static c => c.GetProperty("id").GetInt32())
                .ToList();
            Assert.Equal([101], ids);
        }

        if (limitedFirst)
        {
            await VerifyBobAsync();
            await VerifyAliceAsync();
        }
        else
        {
            await VerifyAliceAsync();
            await VerifyBobAsync();
        }

        Assert.NotEqual(aliceEtag, bobEtag);
        await AssertNotModifiedAsync(alice, "/livetv/api/v1/channels", aliceEtag);
        await AssertNotModifiedAsync(bob, "/livetv/api/v1/channels", bobEtag);

        // Sending the unlimited user's ETag as the limited user must not 304.
        using (var crossReq = new HttpRequestMessage(HttpMethod.Get, "/livetv/api/v1/channels"))
        {
            crossReq.Headers.TryAddWithoutValidation("If-None-Match", aliceEtag);
            using var crossRes = await bob.SendAsync(crossReq);
            Assert.Equal(HttpStatusCode.OK, crossRes.StatusCode);
            Assert.Equal(bobEtag, crossRes.Headers.ETag!.ToString());
        }

        // Expand Bob's allowed set (channel 102 moves to prov-a) -> Bob's ETag & counts change, Alice's stays identical.
        _streamIndex.SetSnapshot(BuildExpandedStreamIndexSnapshot(version: 2));

        using (var bobChangedReq = new HttpRequestMessage(HttpMethod.Get, "/livetv/api/v1/channels"))
        {
            bobChangedReq.Headers.TryAddWithoutValidation("If-None-Match", bobEtag);
            using var bobChangedRes = await bob.SendAsync(bobChangedReq);
            Assert.Equal(HttpStatusCode.OK, bobChangedRes.StatusCode);
            var nextBobEtag = bobChangedRes.Headers.ETag!.ToString();
            Assert.NotEqual(bobEtag, nextBobEtag);
            Assert.NotEqual(aliceEtag, nextBobEtag);

            using var doc = JsonDocument.Parse(await bobChangedRes.Content.ReadAsStringAsync());
            Assert.Equal(2, doc.RootElement.GetProperty("groups")[0].GetProperty("channelCount").GetInt32());
            Assert.Equal(
                [101, 102],
                doc.RootElement.GetProperty("channels").EnumerateArray().Select(static c => c.GetProperty("id").GetInt32()).ToList());

            await AssertNotModifiedAsync(bob, "/livetv/api/v1/channels", nextBobEtag);
        }

        // Unlimited user still gets 304 with the exact same ETag and zero resolver calls.
        var callsBeforeAlice304 = _resolverSpy.CallCount;
        await AssertNotModifiedAsync(alice, "/livetv/api/v1/channels", aliceEtag);
        Assert.Equal(callsBeforeAlice304, _resolverSpy.CallCount);

        // Provider list allowing nothing answers 200 with empty groups and channels.
        using (var charlieRes = await charlie.GetAsync("/livetv/api/v1/channels"))
        {
            Assert.Equal(HttpStatusCode.OK, charlieRes.StatusCode);
            using var doc = JsonDocument.Parse(await charlieRes.Content.ReadAsStringAsync());
            Assert.Empty(doc.RootElement.GetProperty("groups").EnumerateArray());
            Assert.Empty(doc.RootElement.GetProperty("channels").EnumerateArray());
        }
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Search_FiltersChannelsAndProgrammes_AndFailsClosedWithoutCatalog(bool limitedFirst)
    {
        using var factory = await StartAsync();
        await SetProviderListAsync(factory, "43", ["prov-a"]);

        using var alice = CreateClientForPort(factory, PublicPort, AliceToken);
        using var bob = CreateClientForPort(factory, PublicPort, BobToken);

        async Task VerifyAliceAsync()
        {
            var callsBefore = _resolverSpy.CallCount;
            using var res = await alice.GetAsync("/livetv/api/v1/search?q=Showcase");
            Assert.Equal(HttpStatusCode.OK, res.StatusCode);
            Assert.Equal(callsBefore, _resolverSpy.CallCount);
            using var doc = JsonDocument.Parse(await res.Content.ReadAsStringAsync());
            var progChannelIds = doc.RootElement.GetProperty("programmes").EnumerateArray()
                .Select(static p => p.GetProperty("channelId").GetInt32())
                .OrderBy(static id => id)
                .ToList();
            Assert.Equal([101, 102, 201], progChannelIds);

            using var chRes = await alice.GetAsync("/livetv/api/v1/search?q=NBA");
            Assert.Equal(HttpStatusCode.OK, chRes.StatusCode);
            using var chDoc = JsonDocument.Parse(await chRes.Content.ReadAsStringAsync());
            Assert.Equal(
                [101, 102, 104, 105],
                chDoc.RootElement.GetProperty("channels").EnumerateArray().Select(static c => c.GetProperty("id").GetInt32()).ToList());
        }

        async Task VerifyBobAsync()
        {
            using var res = await bob.GetAsync("/livetv/api/v1/search?q=Showcase");
            Assert.Equal(HttpStatusCode.OK, res.StatusCode);
            using var doc = JsonDocument.Parse(await res.Content.ReadAsStringAsync());
            var progChannelIds = doc.RootElement.GetProperty("programmes").EnumerateArray()
                .Select(static p => p.GetProperty("channelId").GetInt32())
                .ToList();
            Assert.Equal([101], progChannelIds);

            using var chRes = await bob.GetAsync("/livetv/api/v1/search?q=NBA");
            Assert.Equal(HttpStatusCode.OK, chRes.StatusCode);
            using var chDoc = JsonDocument.Parse(await chRes.Content.ReadAsStringAsync());
            Assert.Equal(
                [101],
                chDoc.RootElement.GetProperty("channels").EnumerateArray().Select(static c => c.GetProperty("id").GetInt32()).ToList());
        }

        if (limitedFirst)
        {
            await VerifyBobAsync();
            await VerifyAliceAsync();
        }
        else
        {
            await VerifyAliceAsync();
            await VerifyBobAsync();
        }

        // Remove catalog while guide snapshot remains available: limited user fails closed with 503
        // instead of falling through to unfiltered guide programmes; unlimited user keeps working.
        _catalog.Clear("alpha");

        using (var bobMissingRes = await bob.GetAsync("/livetv/api/v1/search?q=Showcase"))
        {
            Assert.Equal(HttpStatusCode.ServiceUnavailable, bobMissingRes.StatusCode);
            Assert.Equal(GatewayProblemCodes.CatalogUnavailable, await ReadProblemCodeAsync(bobMissingRes));
        }

        using (var aliceMissingRes = await alice.GetAsync("/livetv/api/v1/search?q=Showcase"))
        {
            Assert.Equal(HttpStatusCode.OK, aliceMissingRes.StatusCode);
            using var doc = JsonDocument.Parse(await aliceMissingRes.Content.ReadAsStringAsync());
            Assert.NotEmpty(doc.RootElement.GetProperty("programmes").EnumerateArray());
        }
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task GuideAndNow_FilterDefaultSelection_TreatDisallowedIdsLikeUnknown_AndVaryGuideETag(
        bool limitedFirst)
    {
        using var factory = await StartAsync();
        await SetProviderListAsync(factory, "43", ["prov-a"]);

        using var alice = CreateClientForPort(factory, PublicPort, AliceToken);
        using var bob = CreateClientForPort(factory, PublicPort, BobToken);

        const string guideDefaultUrl = "/livetv/api/v1/guide?start=2026-12-03T12:00:00Z&end=2026-12-03T15:00:00Z";
        const string guideExplicitUrl = guideDefaultUrl + "&channelIds=101,102,999";
        const string nowDefaultUrl = "/livetv/api/v1/now";
        const string nowExplicitUrl = "/livetv/api/v1/now?channelIds=101,102,999";

        string aliceExplicitEtag = string.Empty;
        string bobExplicitEtag = string.Empty;

        async Task VerifyAliceAsync()
        {
            var callsBefore = _resolverSpy.CallCount;

            using (var res = await alice.GetAsync(guideDefaultUrl))
            {
                Assert.Equal(HttpStatusCode.OK, res.StatusCode);
                using var doc = JsonDocument.Parse(await res.Content.ReadAsStringAsync());
                var keys = doc.RootElement.GetProperty("programmes").EnumerateObject().Select(static p => p.Name).ToList();
                Assert.Equal(["101", "102", "104", "105", "201"], keys);
            }

            using (var res = await alice.GetAsync(guideExplicitUrl))
            {
                Assert.Equal(HttpStatusCode.OK, res.StatusCode);
                aliceExplicitEtag = res.Headers.ETag!.ToString();
                using var doc = JsonDocument.Parse(await res.Content.ReadAsStringAsync());
                var progs = doc.RootElement.GetProperty("programmes");
                Assert.NotEmpty(progs.GetProperty("101").EnumerateArray());
                Assert.NotEmpty(progs.GetProperty("102").EnumerateArray());
                Assert.Empty(progs.GetProperty("999").EnumerateArray());
            }

            using (var res = await alice.GetAsync(nowDefaultUrl))
            {
                Assert.Equal(HttpStatusCode.OK, res.StatusCode);
                using var doc = JsonDocument.Parse(await res.Content.ReadAsStringAsync());
                var keys = doc.RootElement.GetProperty("channels").EnumerateObject().Select(static p => p.Name).ToList();
                Assert.Equal(["101", "102", "104", "105", "201"], keys);
            }

            using (var res = await alice.GetAsync(nowExplicitUrl))
            {
                Assert.Equal(HttpStatusCode.OK, res.StatusCode);
                using var doc = JsonDocument.Parse(await res.Content.ReadAsStringAsync());
                var channels = doc.RootElement.GetProperty("channels");
                Assert.Equal(JsonValueKind.Object, channels.GetProperty("101").GetProperty("current").ValueKind);
                Assert.Equal(JsonValueKind.Object, channels.GetProperty("102").GetProperty("current").ValueKind);
                Assert.Equal(JsonValueKind.Null, channels.GetProperty("999").GetProperty("current").ValueKind);
                Assert.Equal(JsonValueKind.Null, channels.GetProperty("999").GetProperty("next").ValueKind);
            }

            Assert.Equal(callsBefore, _resolverSpy.CallCount);
        }

        async Task VerifyBobAsync()
        {
            using (var res = await bob.GetAsync(guideDefaultUrl))
            {
                Assert.Equal(HttpStatusCode.OK, res.StatusCode);
                using var doc = JsonDocument.Parse(await res.Content.ReadAsStringAsync());
                var keys = doc.RootElement.GetProperty("programmes").EnumerateObject().Select(static p => p.Name).ToList();
                Assert.Equal(["101"], keys);
            }

            using (var res = await bob.GetAsync(guideExplicitUrl))
            {
                Assert.Equal(HttpStatusCode.OK, res.StatusCode);
                bobExplicitEtag = res.Headers.ETag!.ToString();
                using var doc = JsonDocument.Parse(await res.Content.ReadAsStringAsync());
                var progs = doc.RootElement.GetProperty("programmes");
                Assert.NotEmpty(progs.GetProperty("101").EnumerateArray());
                Assert.Empty(progs.GetProperty("102").EnumerateArray());
                Assert.Empty(progs.GetProperty("999").EnumerateArray());
            }

            using (var res = await bob.GetAsync(nowDefaultUrl))
            {
                Assert.Equal(HttpStatusCode.OK, res.StatusCode);
                using var doc = JsonDocument.Parse(await res.Content.ReadAsStringAsync());
                var keys = doc.RootElement.GetProperty("channels").EnumerateObject().Select(static p => p.Name).ToList();
                Assert.Equal(["101"], keys);
            }

            using (var res = await bob.GetAsync(nowExplicitUrl))
            {
                Assert.Equal(HttpStatusCode.OK, res.StatusCode);
                using var doc = JsonDocument.Parse(await res.Content.ReadAsStringAsync());
                var channels = doc.RootElement.GetProperty("channels");
                Assert.Equal(JsonValueKind.Object, channels.GetProperty("101").GetProperty("current").ValueKind);
                Assert.Equal(JsonValueKind.Null, channels.GetProperty("102").GetProperty("current").ValueKind);
                Assert.Equal(JsonValueKind.Null, channels.GetProperty("102").GetProperty("next").ValueKind);
                Assert.Equal(JsonValueKind.Null, channels.GetProperty("999").GetProperty("current").ValueKind);
                Assert.Equal(JsonValueKind.Null, channels.GetProperty("999").GetProperty("next").ValueKind);
            }
        }

        if (limitedFirst)
        {
            await VerifyBobAsync();
            await VerifyAliceAsync();
        }
        else
        {
            await VerifyAliceAsync();
            await VerifyBobAsync();
        }

        Assert.NotEqual(aliceExplicitEtag, bobExplicitEtag);
        await AssertNotModifiedAsync(alice, guideExplicitUrl, aliceExplicitEtag);
        await AssertNotModifiedAsync(bob, guideExplicitUrl, bobExplicitEtag);

        // Once channel 102 becomes allowed for Bob, the guide ETag changes and 102's programmes appear.
        _streamIndex.SetSnapshot(BuildExpandedStreamIndexSnapshot(version: 2));

        using var updatedReq = new HttpRequestMessage(HttpMethod.Get, guideExplicitUrl);
        updatedReq.Headers.TryAddWithoutValidation("If-None-Match", bobExplicitEtag);
        using var updatedRes = await bob.SendAsync(updatedReq);
        Assert.Equal(HttpStatusCode.OK, updatedRes.StatusCode);
        Assert.NotEqual(bobExplicitEtag, updatedRes.Headers.ETag!.ToString());
        using var updatedDoc = JsonDocument.Parse(await updatedRes.Content.ReadAsStringAsync());
        Assert.NotEmpty(updatedDoc.RootElement.GetProperty("programmes").GetProperty("102").EnumerateArray());
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task SportsEndpoints_FilterAllSurfaces_InBothOrders_WithoutCacheLeak(bool limitedFirst)
    {
        using var factory = await StartAsync();
        await SetProviderListAsync(factory, "43", ["prov-a"]);

        // Discover the generated title-only live game id on prov-b channel 102.
        var scheduleCatalog = factory.Services.GetRequiredService<ScheduleCatalog>();
        var titleOnlyGame = Assert.Single(
            scheduleCatalog.Current!.Games,
            static g => g.Id.StartsWith("t:", StringComparison.Ordinal));
        var titleOnlyId = titleOnlyGame.Id;

        using var alice = CreateClientForPort(factory, PublicPort, AliceToken);
        using var bob = CreateClientForPort(factory, PublicPort, BobToken);

        const string scheduleUrl = "/livetv/api/v1/sports/schedule?from=2026-12-03&days=2&tz=UTC";
        const string liveUrl = "/livetv/api/v1/sports/live?tz=UTC";
        const string calendarUrl = "/livetv/api/v1/sports/calendar?from=2026-12-03&to=2026-12-04&tz=UTC";
        var jazzDetailUrl = $"/livetv/api/v1/sports/games/{Uri.EscapeDataString(JazzGameId)}?tz=UTC";
        var heatDetailUrl = $"/livetv/api/v1/sports/games/{Uri.EscapeDataString(HeatGameId)}?tz=UTC";
        var titleOnlyDetailUrl = $"/livetv/api/v1/sports/games/{Uri.EscapeDataString(titleOnlyId)}?tz=UTC";
        var titleOnlyEnrichmentUrl = $"/livetv/api/v1/sports/games/{Uri.EscapeDataString(titleOnlyId)}/enrichment";
        var jazzEnrichmentUrl = $"/livetv/api/v1/sports/games/{Uri.EscapeDataString(JazzGameId)}/enrichment";
        const string teamsUrl = "/livetv/api/v1/sports/teams";
        const string jazzTeamUrl = "/livetv/api/v1/sports/teams/nba/26?tz=UTC";
        const string blazersTeamUrl = "/livetv/api/v1/sports/teams/nba/22?tz=UTC";

        var aliceEtags = new Dictionary<string, string>(StringComparer.Ordinal);
        var bobEtags = new Dictionary<string, string>(StringComparer.Ordinal);
        int aliceDay1Games = 0, aliceDay1Live = 0;
        int bobDay1Games = 0, bobDay1Live = 0;

        async Task VerifyAliceAsync()
        {
            var callsBefore = _resolverSpy.CallCount;

            using (var res = await alice.GetAsync(scheduleUrl))
            {
                Assert.Equal(HttpStatusCode.OK, res.StatusCode);
                aliceEtags[scheduleUrl] = res.Headers.ETag!.ToString();
                using var doc = JsonDocument.Parse(await res.Content.ReadAsStringAsync());
                var games = doc.RootElement.GetProperty("games").EnumerateArray().ToList();
                var jazz = games.Single(g => g.GetProperty("id").GetString() == JazzGameId);
                Assert.Equal(3, jazz.GetProperty("channelCount").GetInt32());
                var heat = games.Single(g => g.GetProperty("id").GetString() == HeatGameId);
                Assert.Equal(1, heat.GetProperty("channelCount").GetInt32());
                Assert.NotEqual("none", heat.GetProperty("availability").GetString());
                Assert.Contains(games, g => g.GetProperty("id").GetString() == titleOnlyId);
            }

            using (var res = await alice.GetAsync(liveUrl))
            {
                Assert.Equal(HttpStatusCode.OK, res.StatusCode);
                aliceEtags[liveUrl] = res.Headers.ETag!.ToString();
                using var doc = JsonDocument.Parse(await res.Content.ReadAsStringAsync());
                var liveIds = doc.RootElement.GetProperty("games").EnumerateArray()
                    .Select(static g => g.GetProperty("id").GetString())
                    .ToList();
                Assert.Contains(titleOnlyId, liveIds);
            }

            using (var res = await alice.GetAsync(calendarUrl))
            {
                Assert.Equal(HttpStatusCode.OK, res.StatusCode);
                using var doc = JsonDocument.Parse(await res.Content.ReadAsStringAsync());
                var day1 = doc.RootElement.GetProperty("days")[0];
                aliceDay1Games = day1.GetProperty("games").GetInt32();
                aliceDay1Live = day1.GetProperty("liveGames").GetInt32();
            }

            using (var res = await alice.GetAsync(jazzDetailUrl))
            {
                Assert.Equal(HttpStatusCode.OK, res.StatusCode);
                aliceEtags[jazzDetailUrl] = res.Headers.ETag!.ToString();
                using var doc = JsonDocument.Parse(await res.Content.ReadAsStringAsync());
                var chIds = doc.RootElement.GetProperty("channels").EnumerateArray()
                    .Select(static c => c.GetProperty("id").GetString())
                    .OrderBy(static id => id, StringComparer.Ordinal)
                    .ToList();
                Assert.Equal(["alpha:101", "alpha:102", "alpha:104"], chIds);
            }

            using (var res = await alice.GetAsync(heatDetailUrl))
            {
                Assert.Equal(HttpStatusCode.OK, res.StatusCode);
                using var doc = JsonDocument.Parse(await res.Content.ReadAsStringAsync());
                var ch = Assert.Single(doc.RootElement.GetProperty("channels").EnumerateArray());
                Assert.Equal("alpha:105", ch.GetProperty("id").GetString());
            }

            using (var res = await alice.GetAsync(titleOnlyDetailUrl))
            {
                Assert.Equal(HttpStatusCode.OK, res.StatusCode);
            }

            using (var res = await alice.GetAsync(titleOnlyEnrichmentUrl))
            {
                Assert.Equal(HttpStatusCode.OK, res.StatusCode);
            }

            using (var res = await alice.GetAsync(jazzEnrichmentUrl))
            {
                Assert.Equal(HttpStatusCode.OK, res.StatusCode);
            }

            using (var res = await alice.GetAsync(teamsUrl))
            {
                Assert.Equal(HttpStatusCode.OK, res.StatusCode);
                aliceEtags[teamsUrl] = res.Headers.ETag!.ToString();
                using var doc = JsonDocument.Parse(await res.Content.ReadAsStringAsync());
                Assert.Equal(2, FindTeam(doc, "nba", "26").GetProperty("channelCount").GetInt32());
                Assert.Equal(1, FindTeam(doc, "nba", "22").GetProperty("channelCount").GetInt32());
                Assert.Equal(1, FindTeam(doc, "nba", "14").GetProperty("channelCount").GetInt32());
            }

            using (var res = await alice.GetAsync(jazzTeamUrl))
            {
                Assert.Equal(HttpStatusCode.OK, res.StatusCode);
                aliceEtags[jazzTeamUrl] = res.Headers.ETag!.ToString();
                using var doc = JsonDocument.Parse(await res.Content.ReadAsStringAsync());
                Assert.Equal(2, doc.RootElement.GetProperty("team").GetProperty("channelCount").GetInt32());
                Assert.Equal(
                    ["alpha:101", "alpha:104"],
                    doc.RootElement.GetProperty("channels").EnumerateArray().Select(static c => c.GetProperty("id").GetString()).ToList());
                var game = Assert.Single(doc.RootElement.GetProperty("games").EnumerateArray());
                Assert.Equal(3, game.GetProperty("channelCount").GetInt32());
            }

            using (var res = await alice.GetAsync(blazersTeamUrl))
            {
                Assert.Equal(HttpStatusCode.OK, res.StatusCode);
                using var doc = JsonDocument.Parse(await res.Content.ReadAsStringAsync());
                Assert.Equal(1, doc.RootElement.GetProperty("team").GetProperty("channelCount").GetInt32());
                Assert.Single(doc.RootElement.GetProperty("channels").EnumerateArray());
            }

            Assert.Equal(callsBefore, _resolverSpy.CallCount);
        }

        async Task VerifyBobAsync()
        {
            using (var res = await bob.GetAsync(scheduleUrl))
            {
                Assert.Equal(HttpStatusCode.OK, res.StatusCode);
                bobEtags[scheduleUrl] = res.Headers.ETag!.ToString();
                using var doc = JsonDocument.Parse(await res.Content.ReadAsStringAsync());
                var games = doc.RootElement.GetProperty("games").EnumerateArray().ToList();
                var jazz = games.Single(g => g.GetProperty("id").GetString() == JazzGameId);
                Assert.Equal(1, jazz.GetProperty("channelCount").GetInt32());
                var heat = games.Single(g => g.GetProperty("id").GetString() == HeatGameId);
                Assert.Equal(0, heat.GetProperty("channelCount").GetInt32());
                Assert.Equal("none", heat.GetProperty("availability").GetString());
                Assert.DoesNotContain(games, g => g.GetProperty("id").GetString() == titleOnlyId);
            }

            using (var res = await bob.GetAsync(liveUrl))
            {
                Assert.Equal(HttpStatusCode.OK, res.StatusCode);
                bobEtags[liveUrl] = res.Headers.ETag!.ToString();
                using var doc = JsonDocument.Parse(await res.Content.ReadAsStringAsync());
                var liveIds = doc.RootElement.GetProperty("games").EnumerateArray()
                    .Select(static g => g.GetProperty("id").GetString())
                    .ToList();
                Assert.DoesNotContain(titleOnlyId, liveIds);
            }

            using (var res = await bob.GetAsync(calendarUrl))
            {
                Assert.Equal(HttpStatusCode.OK, res.StatusCode);
                using var doc = JsonDocument.Parse(await res.Content.ReadAsStringAsync());
                var day1 = doc.RootElement.GetProperty("days")[0];
                bobDay1Games = day1.GetProperty("games").GetInt32();
                bobDay1Live = day1.GetProperty("liveGames").GetInt32();
            }

            using (var res = await bob.GetAsync(jazzDetailUrl))
            {
                Assert.Equal(HttpStatusCode.OK, res.StatusCode);
                bobEtags[jazzDetailUrl] = res.Headers.ETag!.ToString();
                using var doc = JsonDocument.Parse(await res.Content.ReadAsStringAsync());
                var ch = Assert.Single(doc.RootElement.GetProperty("channels").EnumerateArray());
                Assert.Equal("alpha:101", ch.GetProperty("id").GetString());
                Assert.Equal(1, doc.RootElement.GetProperty("game").GetProperty("channelCount").GetInt32());
            }

            using (var res = await bob.GetAsync(heatDetailUrl))
            {
                Assert.Equal(HttpStatusCode.OK, res.StatusCode);
                using var doc = JsonDocument.Parse(await res.Content.ReadAsStringAsync());
                Assert.Empty(doc.RootElement.GetProperty("channels").EnumerateArray());
                Assert.Equal(0, doc.RootElement.GetProperty("game").GetProperty("channelCount").GetInt32());
                Assert.Equal("none", doc.RootElement.GetProperty("game").GetProperty("availability").GetString());
            }

            using (var res = await bob.GetAsync(titleOnlyDetailUrl))
            {
                Assert.Equal(HttpStatusCode.NotFound, res.StatusCode);
            }

            using (var res = await bob.GetAsync(titleOnlyEnrichmentUrl))
            {
                Assert.Equal(HttpStatusCode.NotFound, res.StatusCode);
            }

            using (var res = await bob.GetAsync(jazzEnrichmentUrl))
            {
                Assert.Equal(HttpStatusCode.OK, res.StatusCode);
            }

            using (var res = await bob.GetAsync(teamsUrl))
            {
                Assert.Equal(HttpStatusCode.OK, res.StatusCode);
                bobEtags[teamsUrl] = res.Headers.ETag!.ToString();
                using var doc = JsonDocument.Parse(await res.Content.ReadAsStringAsync());
                Assert.Equal(1, FindTeam(doc, "nba", "26").GetProperty("channelCount").GetInt32());
                Assert.Equal(0, FindTeam(doc, "nba", "22").GetProperty("channelCount").GetInt32());
                Assert.Equal(0, FindTeam(doc, "nba", "14").GetProperty("channelCount").GetInt32());
            }

            using (var res = await bob.GetAsync(jazzTeamUrl))
            {
                Assert.Equal(HttpStatusCode.OK, res.StatusCode);
                bobEtags[jazzTeamUrl] = res.Headers.ETag!.ToString();
                using var doc = JsonDocument.Parse(await res.Content.ReadAsStringAsync());
                Assert.Equal(1, doc.RootElement.GetProperty("team").GetProperty("channelCount").GetInt32());
                var ch = Assert.Single(doc.RootElement.GetProperty("channels").EnumerateArray());
                Assert.Equal("alpha:101", ch.GetProperty("id").GetString());
                var game = Assert.Single(doc.RootElement.GetProperty("games").EnumerateArray());
                Assert.Equal(1, game.GetProperty("channelCount").GetInt32());
            }

            using (var res = await bob.GetAsync(blazersTeamUrl))
            {
                Assert.Equal(HttpStatusCode.OK, res.StatusCode);
                using var doc = JsonDocument.Parse(await res.Content.ReadAsStringAsync());
                Assert.Equal(0, doc.RootElement.GetProperty("team").GetProperty("channelCount").GetInt32());
                Assert.Empty(doc.RootElement.GetProperty("channels").EnumerateArray());
            }
        }

        if (limitedFirst)
        {
            await VerifyBobAsync();
            await VerifyAliceAsync();
        }
        else
        {
            await VerifyAliceAsync();
            await VerifyBobAsync();
        }

        // Calendar excludes the prov-b-only title-only game for Bob.
        Assert.Equal(aliceDay1Games - 1, bobDay1Games);
        Assert.Equal(aliceDay1Live, bobDay1Live);

        // ETags differ between Alice and Bob on every cached/ETag sports surface, and 304 works.
        foreach (var url in new[] { scheduleUrl, liveUrl, jazzDetailUrl, teamsUrl, jazzTeamUrl })
        {
            Assert.NotEqual(aliceEtags[url], bobEtags[url]);
            await AssertNotModifiedAsync(alice, url, aliceEtags[url]);
            await AssertNotModifiedAsync(bob, url, bobEtags[url]);
        }

        // When channel 102 becomes allowed for Bob, ETags change and schedule/live/detail/teams reflect 102.
        _streamIndex.SetSnapshot(BuildExpandedStreamIndexSnapshot(version: 2));

        foreach (var url in new[] { scheduleUrl, liveUrl, jazzDetailUrl, teamsUrl, jazzTeamUrl })
        {
            using var req = new HttpRequestMessage(HttpMethod.Get, url);
            req.Headers.TryAddWithoutValidation("If-None-Match", bobEtags[url]);
            using var res = await bob.SendAsync(req);
            Assert.Equal(HttpStatusCode.OK, res.StatusCode);
            Assert.NotEqual(bobEtags[url], res.Headers.ETag!.ToString());
        }

        using (var res = await bob.GetAsync(titleOnlyDetailUrl))
        {
            Assert.Equal(HttpStatusCode.OK, res.StatusCode);
        }
    }

    [Fact]
    public async Task IndexUnavailable_Returns503CatalogUnavailable_ForLimitedUserOnly()
    {
        using var factory = await StartAsync();
        await SetProviderListAsync(factory, "43", ["prov-a"]);

        // Seed stored favorites and channel order for Bob before the index drops so we verify no ids are lost.
        var syncStore = factory.Services.GetRequiredService<IUserSyncStore>();
        await syncStore.PutFavoritesAsync("43", ["101", "102"], IfMatchCondition.None);
        await syncStore.PutChannelOrderAsync("43", ["101", "102"], IfMatchCondition.None);

        _streamIndex.Clear("alpha");

        using var alice = CreateClientForPort(factory, PublicPort, AliceToken);
        using var bob = CreateClientForPort(factory, PublicPort, BobToken);

        var getPaths = new[]
        {
            "/livetv/api/v1/channels",
            "/livetv/api/v1/search?q=NBA",
            "/livetv/api/v1/guide?start=2026-12-03T12:00:00Z&end=2026-12-03T15:00:00Z",
            "/livetv/api/v1/now",
            "/livetv/api/v1/sports/schedule?from=2026-12-03&days=2&tz=UTC",
            "/livetv/api/v1/sports/live?tz=UTC",
            "/livetv/api/v1/sports/calendar?from=2026-12-03&to=2026-12-04&tz=UTC",
            $"/livetv/api/v1/sports/games/{Uri.EscapeDataString(JazzGameId)}?tz=UTC",
            $"/livetv/api/v1/sports/games/{Uri.EscapeDataString(JazzGameId)}/enrichment",
            "/livetv/api/v1/sports/teams",
            "/livetv/api/v1/sports/teams/nba/26?tz=UTC",
        };

        var callsBeforeAlice = _resolverSpy.CallCount;
        foreach (var path in getPaths)
        {
            using var aliceRes = await alice.GetAsync(path);
            Assert.Equal(HttpStatusCode.OK, aliceRes.StatusCode);
        }

        Assert.Equal(callsBeforeAlice, _resolverSpy.CallCount);

        foreach (var path in getPaths)
        {
            using var bobRes = await bob.GetAsync(path);
            Assert.Equal(HttpStatusCode.ServiceUnavailable, bobRes.StatusCode);
            Assert.Equal(GatewayProblemCodes.CatalogUnavailable, await ReadProblemCodeAsync(bobRes));
        }

        // PUT /me/favorites and PUT /me/channel-order also return 503 for Bob without losing stored ids,
        // while Alice's writes still succeed.
        foreach (var syncPath in new[] { "/livetv/api/v1/me/favorites", "/livetv/api/v1/me/channel-order" })
        {
            using var bobPut = await bob.PutAsJsonAsync(syncPath, new { channelIds = new[] { "101" } });
            Assert.Equal(HttpStatusCode.ServiceUnavailable, bobPut.StatusCode);
            Assert.Equal(GatewayProblemCodes.CatalogUnavailable, await ReadProblemCodeAsync(bobPut));

            using var alicePut = await alice.PutAsJsonAsync(syncPath, new { channelIds = new[] { "101" } });
            Assert.Equal(HttpStatusCode.OK, alicePut.StatusCode);
        }

        Assert.Equal(["101", "102"], (await syncStore.GetFavoritesAsync("43")).Items);
        Assert.Equal(["101", "102"], (await syncStore.GetChannelOrderAsync("43")).Items);
    }

    [Fact]
    public async Task UserSync_GetStaysAsStored_AndPutMergesHiddenIdsAtomicallyWithIfMatchAndLimits()
    {
        using var factory = await StartAsync();
        await SetProviderListAsync(factory, "43", ["prov-a"]);

        // Make 101 and 105 visible on prov-a, while 102, 104, 201 remain hidden on prov-b.
        _streamIndex.SetSnapshot(ChannelStreamIndexSnapshot.Create(
            "alpha",
            version: 10,
            TestNow,
            new Dictionary<int, ChannelStreamsEntry>
            {
                [101] = new(101, 501.0, [new ChannelStreamRef(1001, ProvAAccountId)]),
                [102] = new(102, 502.0, [new ChannelStreamRef(1002, ProvBAccountId)]),
                [104] = new(104, 504.0, [new ChannelStreamRef(1004, ProvBAccountId)]),
                [105] = new(105, 505.0, [new ChannelStreamRef(1005, ProvAAccountId)]),
                [201] = new(201, 601.0, [new ChannelStreamRef(2001, ProvBAccountId)]),
            }));

        var syncStore = factory.Services.GetRequiredService<IUserSyncStore>();
        var seededFav = await syncStore.PutFavoritesAsync("43", ["101", "102", "105", "104", "201"], IfMatchCondition.None);
        var seededOrder = await syncStore.PutChannelOrderAsync("43", ["101", "102", "105", "104", "201"], IfMatchCondition.None);
        await syncStore.UpsertReminderAsync(
            "43",
            new UserReminder("programme", "prog-hidden", "102", TestNow.AddHours(1), "Hidden Reminder"),
            IfMatchCondition.None);

        using var alice = CreateClientForPort(factory, PublicPort, AliceToken);
        using var bob = CreateClientForPort(factory, PublicPort, BobToken);

        // GET stays as stored (hidden ids still returned).
        using (var getFav = await bob.GetAsync("/livetv/api/v1/me/favorites"))
        {
            Assert.Equal(HttpStatusCode.OK, getFav.StatusCode);
            using var doc = JsonDocument.Parse(await getFav.Content.ReadAsStringAsync());
            Assert.Equal(["101", "102", "105", "104", "201"], ReadStringArray(doc.RootElement, "channelIds"));
        }

        using (var getOrder = await bob.GetAsync("/livetv/api/v1/me/channel-order"))
        {
            Assert.Equal(HttpStatusCode.OK, getOrder.StatusCode);
            using var doc = JsonDocument.Parse(await getOrder.Content.ReadAsStringAsync());
            Assert.Equal(["101", "102", "105", "104", "201"], ReadStringArray(doc.RootElement, "channelIds"));
        }

        using (var getRem = await bob.GetAsync("/livetv/api/v1/me/reminders"))
        {
            Assert.Equal(HttpStatusCode.OK, getRem.StatusCode);
            using var doc = JsonDocument.Parse(await getRem.Content.ReadAsStringAsync());
            var rem = Assert.Single(doc.RootElement.GetProperty("reminders").EnumerateArray());
            Assert.Equal("102", rem.GetProperty("channelId").GetString());
        }

        // Stale If-Match fails atomically with 412 and leaves stored favorites untouched.
        using (var staleReq = new HttpRequestMessage(HttpMethod.Put, "/livetv/api/v1/me/favorites"))
        {
            staleReq.Headers.TryAddWithoutValidation("If-Match", "\"stale-etag\"");
            staleReq.Content = JsonContent.Create(new { channelIds = new[] { "105" } });
            using var staleRes = await bob.SendAsync(staleReq);
            Assert.Equal(HttpStatusCode.PreconditionFailed, staleRes.StatusCode);
        }

        Assert.Equal(["101", "102", "105", "104", "201"], (await syncStore.GetFavoritesAsync("43")).Items);

        // Bob removes visible 101 and keeps visible 105 (sending only visible ["105"]):
        // hidden 102 had predecessor 101 (removed) -> moves to start;
        // hidden 104, 201 had predecessor 105 (still present) -> stay directly after 105 in order.
        string favEtagAfterDelete;
        using (var putFav = new HttpRequestMessage(HttpMethod.Put, "/livetv/api/v1/me/favorites"))
        {
            putFav.Headers.TryAddWithoutValidation("If-Match", $"\"{seededFav.Collection!.ETag}\"");
            putFav.Content = JsonContent.Create(new { channelIds = new[] { "105" } });
            using var res = await bob.SendAsync(putFav);
            Assert.Equal(HttpStatusCode.OK, res.StatusCode);
            favEtagAfterDelete = res.Headers.ETag!.ToString();
            using var doc = JsonDocument.Parse(await res.Content.ReadAsStringAsync());
            Assert.Equal(["102", "105", "104", "201"], ReadStringArray(doc.RootElement, "channelIds"));
        }

        // Bob clears all visible favorites ([]): all hidden favorites survive in relative order.
        using (var clearFav = new HttpRequestMessage(HttpMethod.Put, "/livetv/api/v1/me/favorites"))
        {
            clearFav.Headers.TryAddWithoutValidation("If-Match", favEtagAfterDelete);
            clearFav.Content = JsonContent.Create(new { channelIds = Array.Empty<string>() });
            using var res = await bob.SendAsync(clearFav);
            Assert.Equal(HttpStatusCode.OK, res.StatusCode);
            using var doc = JsonDocument.Parse(await res.Content.ReadAsStringAsync());
            Assert.Equal(["102", "104", "201"], ReadStringArray(doc.RootElement, "channelIds"));
        }

        // Channel-order merge: Bob reorders visible ids to ["105", "101"] -> 104, 201 follow 105 and 102 follows 101.
        using (var putOrder = new HttpRequestMessage(HttpMethod.Put, "/livetv/api/v1/me/channel-order"))
        {
            putOrder.Headers.TryAddWithoutValidation("If-Match", $"\"{seededOrder.Collection!.ETag}\"");
            putOrder.Content = JsonContent.Create(new { channelIds = new[] { "105", "101" } });
            using var res = await bob.SendAsync(putOrder);
            Assert.Equal(HttpStatusCode.OK, res.StatusCode);
            using var doc = JsonDocument.Parse(await res.Content.ReadAsStringAsync());
            Assert.Equal(["105", "104", "201", "101", "102"], ReadStringArray(doc.RootElement, "channelIds"));
        }

        // Max length respected without dropping hidden ids: 499 hidden + 1 visible stored = 500;
        // sending 2 visible ids would merge to 501 > 500 -> returns 400 InvalidRequest, stored list unchanged.
        var atLimit = Enumerable.Range(1000, 499).Select(static i => i.ToString(CultureInfo.InvariantCulture))
            .Append("101")
            .ToList();
        var seededLimit = await syncStore.PutFavoritesAsync("43", atLimit, IfMatchCondition.None);
        Assert.Equal(UserSyncMutationStatus.Succeeded, seededLimit.Status);

        using (var overLimitReq = new HttpRequestMessage(HttpMethod.Put, "/livetv/api/v1/me/favorites"))
        {
            overLimitReq.Headers.TryAddWithoutValidation("If-Match", $"\"{seededLimit.Collection!.ETag}\"");
            overLimitReq.Content = JsonContent.Create(new { channelIds = new[] { "101", "105" } });
            using var overLimitRes = await bob.SendAsync(overLimitReq);
            Assert.Equal(HttpStatusCode.BadRequest, overLimitRes.StatusCode);
            Assert.Equal(GatewayProblemCodes.InvalidRequest, await ReadProblemCodeAsync(overLimitRes));
        }

        Assert.Equal(500, (await syncStore.GetFavoritesAsync("43")).Items.Count);

        // Unlimited user writes replace directly without calling the resolver.
        await syncStore.PutFavoritesAsync("42", ["101", "102"], IfMatchCondition.None);
        var callsBeforeAlice = _resolverSpy.CallCount;
        using (var alicePut = await alice.PutAsJsonAsync("/livetv/api/v1/me/favorites", new { channelIds = new[] { "101" } }))
        {
            Assert.Equal(HttpStatusCode.OK, alicePut.StatusCode);
            using var doc = JsonDocument.Parse(await alicePut.Content.ReadAsStringAsync());
            Assert.Equal(["101"], ReadStringArray(doc.RootElement, "channelIds"));
        }

        Assert.Equal(callsBeforeAlice, _resolverSpy.CallCount);
    }

    [Fact]
    public async Task ProviderCatalogFilter_ProducesDeterministicETagAcrossInstances_AndBoundsCache()
    {
        var snapshot = BuildTwoProviderCatalogSnapshot("alpha-base-etag");
        var list = ProviderList.Create(["prov-a"]);
        var user = new LiveTvUser("43", "bob", Enabled: true, "alpha", 2, EffectiveProviderList: list);
        var allowed = new AllowedSourceChannels(
            new HashSet<int> { 101 }.ToImmutableHashSet(),
            SnapshotVersion: 1,
            CopiesVersion: ProviderCopyIndex.EmptyVersion,
            IndexAvailable: true);

        var resolver1 = new StaticAllowedResolver(allowed);
        var resolver2 = new StaticAllowedResolver(allowed);
        var filter1 = new ProviderCatalogFilter(resolver1);
        var filter2 = new ProviderCatalogFilter(resolver2);

        var r1 = await filter1.FilterAsync(user, snapshot);
        var r2 = await filter2.FilterAsync(user, snapshot);

        Assert.True(r1.IsAvailable);
        Assert.True(r2.IsAvailable);
        Assert.Equal(r1.Snapshot!.ETag, r2.Snapshot!.ETag);
        Assert.NotEqual(snapshot.ETag, r1.Snapshot.ETag);

        // Repeated call with same snapshot returns the cached filtered snapshot reference.
        var r1Again = await filter1.FilterAsync(user, snapshot);
        Assert.Same(r1.Snapshot, r1Again.Snapshot);

        // More than 256 distinct base ETags evicts older cached entries while keeping recent ones.
        ChannelCatalogSnapshot? lastInput = null;
        ProviderCatalogFilterResult? lastResult = null;
        for (var i = 0; i < 300; i++)
        {
            lastInput = BuildTwoProviderCatalogSnapshot($"alpha-etag-{i}");
            lastResult = await filter1.FilterAsync(user, lastInput);
            Assert.True(lastResult.IsAvailable);
            Assert.Single(lastResult.Snapshot!.Channels);
        }

        // The most recent entry is still cached, whereas the original entry was evicted by the bound.
        var lastAgain = await filter1.FilterAsync(user, lastInput!);
        Assert.Same(lastResult!.Snapshot, lastAgain.Snapshot);

        var r1AfterEviction = await filter1.FilterAsync(user, snapshot);
        Assert.True(r1AfterEviction.IsAvailable);
        Assert.NotSame(r1.Snapshot, r1AfterEviction.Snapshot);
        Assert.Equal(r1.Snapshot.ETag, r1AfterEviction.Snapshot!.ETag);
    }

    private async Task<WebApplicationFactory<Program>> StartAsync()
    {
        var factory = CreateFactory();

        await factory.Services.GetRequiredService<GameIndexHostedService>().StopAsync(CancellationToken.None);
        await factory.Services.GetRequiredService<SportsCatalogRefresher>().StopAsync(CancellationToken.None);

        await EnableUserAsync(factory, "42", "alice", "alpha");
        await EnableUserAsync(factory, "43", "bob", "alpha");
        await EnableUserAsync(factory, "44", "charlie", "alpha");

        var guideCache = factory.Services.GetRequiredService<GuideCache>();
        var guideRefresh = await guideCache.RefreshBackendAsync("alpha");
        Assert.True(guideRefresh.Succeeded, guideRefresh.ErrorMessage);

        var gameIndex = factory.Services.GetRequiredService<GameIndex>();
        Assert.NotNull(await gameIndex.RebuildAsync());

        var scheduleCatalog = factory.Services.GetRequiredService<ScheduleCatalog>();
        Assert.NotNull(await scheduleCatalog.BuildAsync());

        return factory;
    }

    private static async Task SetProviderListAsync(
        WebApplicationFactory<Program> factory,
        string siloUserId,
        IReadOnlyList<string> providerIds)
    {
        var store = factory.Services.GetRequiredService<IGatewayStore>();
        var result = await store.SetUserProviderListAsync(new SetUserProviderListCommand(
            siloUserId,
            ProviderList.Create(providerIds),
            Actor: "admin:7"));
        Assert.NotNull(result);
    }

    private WebApplicationFactory<Program> CreateFactory() =>
        new WebApplicationFactory<Program>().WithWebHostBuilder(builder =>
        {
            builder.UseEnvironment("Development");
            builder.ConfigureAppConfiguration((_, configuration) =>
                configuration.AddInMemoryCollection(new Dictionary<string, string?>
                {
                    ["GRAINWAVE_SILO_BASE_URL"] = "http://127.0.0.1:8095",
                    ["GRAINWAVE_PUBLIC_URLS"] = $"http://127.0.0.1:{PublicPort}",
                    ["GRAINWAVE_ADMIN_URLS"] = $"http://127.0.0.1:{AdminPort}",
                    ["GRAINWAVE_DATA_DIR"] = _tempDir,
                    ["GRAINWAVE_DATA_KEY_FILE"] = Path.Combine(_tempDir, "data.key"),
                    ["GRAINWAVE_BACKENDS_FILE"] = _backendsFile,
                    [SportsFixtureMode.ConfigKey] = FixtureDirectory(),
                    ["GRAINWAVE_SPORTS_PRIORITY_LEAGUES"] = "nba,nfl",
                }));

            builder.ConfigureTestServices(services =>
            {
                services.RemoveAll<ISiloAccountApi>();
                services.AddSingleton<ISiloAccountApi>(new SyntheticSiloAccountApi());
                services.RemoveAll<IDispatcharrProvisioner>();
                services.AddSingleton<IDispatcharrProvisioner>(new FakeProvisioner());
                services.RemoveAll<IDispatcharrClient>();
                services.AddSingleton<IDispatcharrClient>(provider =>
                    new DispatcharrClient(
                        new HttpClient(new FixtureGuideDispatcharrHandler()),
                        provider.GetRequiredService<ILogger<DispatcharrClient>>()));
                services.RemoveAll<IChannelCatalog>();
                services.AddSingleton<IChannelCatalog>(_catalog);
                services.RemoveAll<IChannelStreamIndex>();
                services.AddSingleton<IChannelStreamIndex>(_streamIndex);
                services.RemoveAll<IProviderChannelResolver>();
                services.AddSingleton<IProviderChannelResolver>(provider =>
                    _resolverSpy.Create(new ProviderChannelResolverService(
                        provider.GetRequiredService<IBackendRegistry>(),
                        provider.GetRequiredService<IChannelStreamIndex>(),
                        provider.GetRequiredService<IDispatcharrClient>(),
                        provider.GetRequiredService<IProviderCopyStore>(),
                        provider.GetRequiredService<ILogger<ProviderChannelResolverService>>())));
                services.RemoveAll<ISportsTeamCatalogProvider>();
                services.AddSingleton<ISportsTeamCatalogProvider>(_teams);
                services.RemoveAll<IGameGuideSource>();
                services.AddSingleton<IGameGuideSource>(new TwoProviderGameGuideSource(_catalog));
                services.RemoveAll<ITeamarrEventChannelSource>();
                services.AddSingleton<ITeamarrEventChannelSource>(new EmptyTeamarrEventChannelSource());
                services.RemoveAll<TimeProvider>();
                services.AddSingleton<TimeProvider>(new FixedTimeProvider(TestNow));
                services.AddSingleton<IStartupFilter, SimulatedListenerPortStartupFilter>();
            });
        });

    private static ChannelCatalogSnapshot BuildTwoProviderCatalogSnapshot(string etag) =>
        new(
            "alpha",
            etag,
            TestNow,
            stale: false,
            groups:
            [
                new CatalogGroup(10, "NBA", Order: 0, ChannelCount: 4),
                new CatalogGroup(20, "ProvB News", Order: 1, ChannelCount: 1),
            ],
            channels:
            [
                new(101, "uuid-101", 501.0, "NBA: Utah Jazz (KJZZ)", "utah-jazz.nba", 1, 10, 7, "/livetv/api/v1/logos/alpha/7"),
                new(102, "uuid-102", 502.0, "NBA: Portland Trail Blazers (KUNP)", "portland-trail-blazers.nba", 2, 10, 8, "/livetv/api/v1/logos/alpha/8"),
                new(104, "uuid-104", 504.0, "NBA: Utah Jazz Backup", "utah-jazz-alt.nba", 3, 10, 9, "/livetv/api/v1/logos/alpha/9"),
                new(105, "uuid-105", 505.0, "NBA: Miami Heat", "miami-heat.nba", 4, 10, null, null),
                new(201, "uuid-201", 601.0, "ProvB News Channel", "provb-news.us", 5, 20, null, null),
            ]);

    private static ChannelStreamIndexSnapshot BuildInitialStreamIndexSnapshot(long version) =>
        ChannelStreamIndexSnapshot.Create(
            "alpha",
            version,
            TestNow,
            new Dictionary<int, ChannelStreamsEntry>
            {
                [101] = new(101, 501.0, [new ChannelStreamRef(1001, ProvAAccountId)]),
                [102] = new(102, 502.0, [new ChannelStreamRef(1002, ProvBAccountId)]),
                [104] = new(104, 504.0, [new ChannelStreamRef(1004, ProvBAccountId)]),
                [105] = new(105, 505.0, [new ChannelStreamRef(1005, ProvBAccountId)]),
                [201] = new(201, 601.0, [new ChannelStreamRef(2001, ProvBAccountId)]),
            });

    private static ChannelStreamIndexSnapshot BuildExpandedStreamIndexSnapshot(long version) =>
        ChannelStreamIndexSnapshot.Create(
            "alpha",
            version,
            TestNow,
            new Dictionary<int, ChannelStreamsEntry>
            {
                [101] = new(101, 501.0, [new ChannelStreamRef(1001, ProvAAccountId)]),
                [102] = new(102, 502.0, [new ChannelStreamRef(1002, ProvAAccountId)]),
                [104] = new(104, 504.0, [new ChannelStreamRef(1004, ProvBAccountId)]),
                [105] = new(105, 505.0, [new ChannelStreamRef(1005, ProvBAccountId)]),
                [201] = new(201, 601.0, [new ChannelStreamRef(2001, ProvBAccountId)]),
            });

    private string WriteBackendsFile()
    {
        var path = Path.Combine(_tempDir, $"backends-{Guid.NewGuid():N}.json");
        var payload = new[]
        {
            new
            {
                id = "alpha",
                name = "Alpha",
                baseUrl = "http://127.0.0.1:19191",
                adminApiKeyFile = _alphaKeyFile,
                channelProfileId = 1,
                providers = new object[]
                {
                    new { id = "prov-a", name = "Provider A", m3uAccountIds = new[] { ProvAAccountId } },
                    new { id = "prov-b", name = "Provider B", m3uAccountIds = new[] { ProvBAccountId } },
                    new { id = "prov-empty", name = "Provider Empty", m3uAccountIds = new[] { 99 } },
                },
            },
        };
        File.WriteAllText(path, JsonSerializer.Serialize(payload));
        return path;
    }

    private static async Task EnableUserAsync(
        WebApplicationFactory<Program> factory,
        string siloUserId,
        string username,
        string backendId)
    {
        using var adminClient = CreateClientForPort(factory, AdminPort, AdminToken);
        using var response = await adminClient.PutAsJsonAsync(
            $"/admin/api/users/{siloUserId}",
            new { username, enabled = true, backendId, streamLimit = 2 });
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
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
            client.DefaultRequestHeaders.Add(
                AdminEndpoints.AdminCsrfHeaderName,
                AdminEndpoints.AdminCsrfHeaderValue);
        }

        if (token is not null)
        {
            client.DefaultRequestHeaders.Authorization = new("Bearer", token);
        }

        return client;
    }

    private static async Task AssertNotModifiedAsync(HttpClient client, string path, string etag)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, path);
        request.Headers.TryAddWithoutValidation("If-None-Match", etag);
        using var response = await client.SendAsync(request);
        Assert.Equal(HttpStatusCode.NotModified, response.StatusCode);
        Assert.Equal(etag, response.Headers.ETag!.ToString());
    }

    private static async Task<string?> ReadProblemCodeAsync(HttpResponseMessage response)
    {
        using var doc = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        return doc.RootElement.TryGetProperty("code", out var prop) ? prop.GetString() : null;
    }

    private static List<string> ReadStringArray(JsonElement element, string property) =>
        element.GetProperty(property).EnumerateArray().Select(static e => e.GetString()!).ToList();

    private static JsonElement FindTeam(JsonDocument document, string league, string id) =>
        document.RootElement.GetProperty("leagues").EnumerateArray()
            .Single(l => l.GetProperty("id").GetString() == league)
            .GetProperty("teams").EnumerateArray()
            .Single(t => t.GetProperty("id").GetString() == id);

    private static string FixtureDirectory()
    {
        var directory = new DirectoryInfo(AppContext.BaseDirectory);
        while (directory is not null)
        {
            var candidate = Path.Combine(
                directory.FullName,
                "tests",
                "Grainwave.Sports.Tests",
                "Fixtures",
                "live",
                "20261203");
            if (Directory.Exists(candidate))
            {
                return candidate;
            }

            directory = directory.Parent;
        }

        throw new DirectoryNotFoundException("Could not locate live sports fixtures.");
    }

    private sealed class CountingProviderChannelResolverFactory
    {
        private int _calls;

        public int CallCount => Volatile.Read(ref _calls);

        public IProviderChannelResolver Create(IProviderChannelResolver inner) =>
            new SpyResolver(inner, () => Interlocked.Increment(ref _calls));

        private sealed class SpyResolver(IProviderChannelResolver inner, Action onCall) : IProviderChannelResolver
        {
            public Task<ProviderChannelResolution> ResolveFromSnapshotAsync(
                string backendId,
                ProviderList? effectiveList,
                int sourceChannelId,
                CancellationToken cancellationToken = default)
            {
                onCall();
                return inner.ResolveFromSnapshotAsync(backendId, effectiveList, sourceChannelId, cancellationToken);
            }

            public Task<ProviderChannelResolution> ResolveFreshAsync(
                string backendId,
                ProviderList? effectiveList,
                int sourceChannelId,
                CancellationToken cancellationToken = default)
            {
                onCall();
                return inner.ResolveFreshAsync(backendId, effectiveList, sourceChannelId, cancellationToken);
            }

            public Task<AllowedSourceChannels> GetAllowedSourceChannelsAsync(
                string backendId,
                ProviderList effectiveList,
                CancellationToken cancellationToken = default)
            {
                onCall();
                return inner.GetAllowedSourceChannelsAsync(backendId, effectiveList, cancellationToken);
            }

            public Task<IReadOnlyList<WantedProviderCopy>> GetWantedCopiesAsync(
                string backendId,
                ProviderList effectiveList,
                CancellationToken cancellationToken = default)
            {
                onCall();
                return inner.GetWantedCopiesAsync(backendId, effectiveList, cancellationToken);
            }
        }
    }

    private sealed class StaticAllowedResolver(AllowedSourceChannels result) : IProviderChannelResolver
    {
        public Task<ProviderChannelResolution> ResolveFromSnapshotAsync(
            string backendId,
            ProviderList? effectiveList,
            int sourceChannelId,
            CancellationToken cancellationToken = default) =>
            Task.FromResult(ProviderChannelResolution.Denied);

        public Task<ProviderChannelResolution> ResolveFreshAsync(
            string backendId,
            ProviderList? effectiveList,
            int sourceChannelId,
            CancellationToken cancellationToken = default) =>
            Task.FromResult(ProviderChannelResolution.Denied);

        public Task<AllowedSourceChannels> GetAllowedSourceChannelsAsync(
            string backendId,
            ProviderList effectiveList,
            CancellationToken cancellationToken = default) =>
            Task.FromResult(result);

        public Task<IReadOnlyList<WantedProviderCopy>> GetWantedCopiesAsync(
            string backendId,
            ProviderList effectiveList,
            CancellationToken cancellationToken = default) =>
            Task.FromResult<IReadOnlyList<WantedProviderCopy>>([]);
    }

    private sealed class FakeChannelStreamIndex : IChannelStreamIndex
    {
        private readonly ConcurrentDictionary<string, ChannelStreamIndexSnapshot> _snapshots = new(StringComparer.Ordinal);

        public event EventHandler<ChannelStreamIndexChangedEventArgs>? SnapshotChanged;

        public event EventHandler<ChannelStreamIndexRefreshCompletedEventArgs>? RefreshCompleted
        {
            add { }
            remove { }
        }

        public void SetSnapshot(ChannelStreamIndexSnapshot snapshot)
        {
            _snapshots[snapshot.BackendId] = snapshot;
            SnapshotChanged?.Invoke(
                this,
                new ChannelStreamIndexChangedEventArgs(snapshot.BackendId, snapshot.Version, snapshot.RefreshedAtUtc));
        }

        public void Clear(string backendId) => _snapshots.TryRemove(backendId, out _);

        public ChannelStreamIndexSnapshot? GetSnapshot(string backendId) =>
            _snapshots.GetValueOrDefault(backendId);

        public Task<ChannelStreamIndexSnapshot?> GetSnapshotAsync(
            string backendId,
            CancellationToken cancellationToken = default) =>
            Task.FromResult(_snapshots.GetValueOrDefault(backendId));

        public Task<ChannelStreamIndexRefreshResult> RefreshBackendAsync(
            string backendId,
            CancellationToken cancellationToken = default) =>
            Task.FromResult(new ChannelStreamIndexRefreshResult(
                Succeeded: _snapshots.ContainsKey(backendId),
                Snapshot: _snapshots.GetValueOrDefault(backendId),
                ErrorMessage: null));
    }

    private sealed class FakeChannelCatalog : IChannelCatalog
    {
        private readonly ConcurrentDictionary<string, ChannelCatalogSnapshot> _snapshots = new(StringComparer.Ordinal);

        public event EventHandler<ChannelCatalogSnapshotChangedEventArgs>? SnapshotChanged;

        public void SetSnapshot(ChannelCatalogSnapshot snapshot)
        {
            _snapshots[snapshot.BackendId] = snapshot;
            SnapshotChanged?.Invoke(
                this,
                new ChannelCatalogSnapshotChangedEventArgs(snapshot.BackendId, snapshot.ETag, snapshot.RefreshedAtUtc));
        }

        public void Clear(string backendId) => _snapshots.TryRemove(backendId, out _);

        public ChannelCatalogSnapshot? GetSnapshot(string backendId) =>
            _snapshots.GetValueOrDefault(backendId);

        public Task<ChannelCatalogSnapshot?> GetSnapshotAsync(
            string backendId,
            CancellationToken cancellationToken = default) =>
            Task.FromResult(_snapshots.GetValueOrDefault(backendId));

        public Task<CatalogRefreshResult> RefreshBackendAsync(
            string backendId,
            CancellationToken cancellationToken = default) =>
            Task.FromResult(new CatalogRefreshResult(
                Succeeded: _snapshots.ContainsKey(backendId),
                Snapshot: _snapshots.GetValueOrDefault(backendId),
                ErrorMessage: null));
    }

    private sealed class TwoProviderGameGuideSource(FakeChannelCatalog catalog) : IGameGuideSource
    {
        public IReadOnlyList<GameGuideChannel> GetChannels()
        {
            var snapshot = catalog.GetSnapshot("alpha");
            if (snapshot is null)
            {
                return [];
            }

            return snapshot.Channels.Select(channel => new GameGuideChannel(
                SportsChannelId.Encode(snapshot.BackendId, channel.Id),
                channel.Number?.ToString("0.###", CultureInfo.InvariantCulture) ?? string.Empty,
                channel.Name,
                snapshot.Groups.First(group => group.Id == channel.GroupId).Name,
                channel.TvgId)).ToList();
        }

        public IReadOnlyList<GameGuideProgramme> GetProgrammes(DateTimeOffset from, DateTimeOffset to) =>
        [
            // Unmatched live sports programme exclusively on prov-b channel 102 -> produces a live t: game.
            new GameGuideProgramme(
                SportsChannelId.Encode("alpha", 102),
                "NBA Basketball: ProvB Lions vs ProvB Tigers",
                null,
                null,
                TestNow.AddMinutes(-5),
                TestNow.AddMinutes(90),
                Categories: ["Sports", "Basketball"],
                IsLive: true),
        ];
    }

    private sealed class EmptyTeamarrEventChannelSource : ITeamarrEventChannelSource
    {
        public IReadOnlyList<TeamarrEventChannel> GetEventChannels() => [];
    }

    private sealed class MutableTeamCatalogProvider(SportsTeamCatalog catalog) : ISportsTeamCatalogProvider
    {
        public SportsTeamCatalog Current { get; set; } = catalog;

        public Task Loaded => Task.CompletedTask;

        public event EventHandler? Changed
        {
            add { }
            remove { }
        }
    }

    private sealed class FixedTimeProvider(DateTimeOffset now) : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => now;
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

    private sealed class FixtureGuideDispatcharrHandler : HttpMessageHandler
    {
        private const string GuideJson =
            """
            {
              "data": [
                {
                  "id": "p-jazz-now",
                  "start_time": "2026-12-03T11:30:00Z",
                  "end_time": "2026-12-03T13:00:00Z",
                  "title": "ProvA Showcase Live",
                  "tvg_id": "utah-jazz.nba",
                  "is_live": true
                },
                {
                  "id": "p-jazz-next",
                  "start_time": "2026-12-03T13:00:00Z",
                  "end_time": "2026-12-03T14:00:00Z",
                  "title": "Jazz Postgame",
                  "tvg_id": "utah-jazz.nba"
                },
                {
                  "id": "p-blazers-now",
                  "start_time": "2026-12-03T11:30:00Z",
                  "end_time": "2026-12-03T13:00:00Z",
                  "title": "ProvB Showcase Live",
                  "tvg_id": "portland-trail-blazers.nba",
                  "is_live": true
                },
                {
                  "id": "p-news-now",
                  "start_time": "2026-12-03T11:30:00Z",
                  "end_time": "2026-12-03T13:00:00Z",
                  "title": "ProvB News Showcase",
                  "tvg_id": "provb-news.us"
                }
              ]
            }
            """;

        protected override Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request,
            CancellationToken cancellationToken)
        {
            var path = request.RequestUri?.AbsolutePath;
            var json = path == "/api/epg/grid/" ? GuideJson : "[]";
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(json, Encoding.UTF8, "application/json"),
            });
        }
    }
}
