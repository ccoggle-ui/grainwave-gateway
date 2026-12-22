// SPDX-License-Identifier: AGPL-3.0-or-later
// Ported from JellyLive (owner-authored, relicensed by the author).

using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.DependencyInjection;

namespace Grainwave.Sports.Tests;

public sealed class SportsServiceShapeTests
{
    private static readonly DateTime FixedNowUtc = new(2026, 11, 29, 18, 0, 0, DateTimeKind.Utc);

    [Fact]
    public async Task ScheduleV2_MatchesGoldenJson()
    {
        var (catalog, visibleChannelIds, follows, timeZone) = CreateFakeScheduleFixture();
        var userFollows = new FakeUserFollows(new Dictionary<string, IReadOnlyList<FollowedTeamDto>>(StringComparer.Ordinal)
        {
            ["user-42"] = follows,
        });
        var service = new SportsService(() => FixedNowUtc, userFollows);

        Assert.True(SportsService.TryResolveScheduleWindow(
            from: null,
            days: SportsService.DefaultScheduleDays,
            tz: SportsService.DefaultTimeZoneId,
            nowUtc: service.GetUtcNow(),
            out var rangeStart,
            out var rangeEnd,
            out var resolvedTimeZone,
            out var resolvedTz,
            out var error));
        Assert.Null(error);

        var preparedSync = service.PrepareSchedule(
            channelToken: "ch-tok-001",
            visibilityHash: "0",
            visibleChannelIds: visibleChannelIds,
            catalogSnapshot: catalog,
            follows: follows,
            rangeStart: rangeStart,
            rangeEnd: rangeEnd,
            days: SportsService.DefaultScheduleDays,
            timeZone: timeZone,
            resolvedTz: resolvedTz);

        var preparedAsync = await service.PrepareScheduleAsync(
            userId: "user-42",
            channelToken: "ch-tok-001",
            visibilityHash: "0",
            visibleChannelIds: visibleChannelIds,
            catalogSnapshot: catalog,
            rangeStart: rangeStart,
            rangeEnd: rangeEnd,
            days: SportsService.DefaultScheduleDays,
            timeZone: resolvedTimeZone,
            resolvedTz: resolvedTz);

        Assert.Equal(preparedSync.Token, preparedAsync.Token);

        var result = preparedAsync.BuildPayload();
        Assert.Equal(2, result.Response.Version);
        Assert.Equal(preparedSync.Token, result.Response.Token);
        Assert.Equal(3, result.Response.Games.Count);

        // Verify gzip payload round-trips to the exact UTF-8 bytes.
        Assert.Equal(result.Utf8Bytes, DecompressGzip(result.GzipBytes));

        var actualPrettyJson = FormatIndentedJson(result.Utf8Bytes);
        var goldenPath = Path.Combine(AppContext.BaseDirectory, "Golden", "schedule-v2.json");
        Assert.True(File.Exists(goldenPath), $"Golden file not found at {goldenPath}");
        var goldenJson = NormalizeLineEndings(File.ReadAllText(goldenPath, Encoding.UTF8)).TrimEnd('\n');

        AssertMatchesGolden(goldenJson, actualPrettyJson);
    }

    [Fact]
    public void Schedule_ListsATitleOnlyGame_OnlyToCallersWhoSeeOneOfItsChannels()
    {
        var (catalog, visibleChannelIds, follows, timeZone) = CreateFakeScheduleFixture();
        var service = new SportsService(() => FixedNowUtc);
        Assert.DoesNotContain("ch-hidden-999", visibleChannelIds);

        bool Lists(IReadOnlySet<string> visible) => service.PrepareSchedule(
            channelToken: "ch-tok-001",
            visibilityHash: "0",
            visibleChannelIds: visible,
            catalogSnapshot: catalog,
            follows: follows,
            rangeStart: new DateOnly(2026, 11, 29),
            rangeEnd: new DateOnly(2026, 12, 6),
            days: 8,
            timeZone: timeZone,
            resolvedTz: SportsService.DefaultTimeZoneId).BuildPayload().Response.Games.Any(g => g.Id == "t:abcdef012345");

        Assert.False(Lists(visibleChannelIds));
        Assert.True(Lists(new HashSet<string>(StringComparer.Ordinal) { "ch-hidden-999" }));
    }

    [Fact]
    public void TeamSchedule_ListsOnlyTheTeamsGames_AndHidesItsTitleOnlyGamesWithoutAChannel()
    {
        var (catalog, visibleChannelIds, follows, timeZone) = CreateFakeScheduleFixture();
        var service = new SportsService(() => FixedNowUtc);
        var chiefsGame = catalog.Games.Single(g => g.Id == "espn:401772891");
        var withTitleOnlyGame = new ScheduleCatalogSnapshot(
            catalog.Generation,
            catalog.BuiltUtc,
            catalog.GuideGeneration,
            catalog.SourceToken,
            catalog.MinEtDate,
            catalog.MaxEtDate,
            catalog.ChannelMatchHorizonHours,
            catalog.EnrichmentStatus,
            catalog.EspnAsOfUtc,
            catalog.EspnAsOfByLeagueDay,
            [
                .. catalog.Games,
                chiefsGame with
                {
                    Id = "t:0123456789ab",
                    Aliases = [],
                    Away = null,
                    Home = new CatalogTeam(null, "Buffalo Bills", "BUF"),
                    StartUtc = new DateTime(2026, 11, 30, 18, 0, 0, DateTimeKind.Utc),
                    EndUtc = null,
                    Channels = chiefsGame.Channels.Where(c => c.Id == "ch-hidden-999").ToList(),
                },
            ]);

        // The NBA team with the same ESPN id is not the Bills.
        var bills = new SportsTeam("nfl", "2", "Buffalo Bills", "Bills", "BUF", "Buffalo", "Bills", null, null, null);
        string[] Ids(IReadOnlySet<string> visible) => service.PrepareTeamSchedule(
            bills,
            channelToken: "ch-tok-001",
            visibilityHash: "0",
            visibleChannelIds: visible,
            catalogSnapshot: withTitleOnlyGame,
            follows: follows,
            rangeStart: new DateOnly(2026, 11, 28),
            rangeEnd: new DateOnly(2026, 12, 5),
            days: SportsService.MaxScheduleDays,
            timeZone: timeZone,
            resolvedTz: SportsService.DefaultTimeZoneId).BuildPayload().Response.Games.Select(g => g.Id).ToArray();

        Assert.Equal(["espn:401772891"], Ids(visibleChannelIds));
        Assert.Equal(
            ["espn:401772891", "t:0123456789ab"],
            Ids(new HashSet<string>(StringComparer.Ordinal) { "ch-hidden-999" }));
    }

    [Fact]
    public void GoldenComparator_ReportsVisibleDiff_OnDrift()
    {
        const string golden = "{\n  \"v\": 2,\n  \"tz\": \"America/New_York\"\n}";
        const string drifted = "{\n  \"v\": 2,\n  \"tz\": \"America/Chicago\"\n}";

        var ex = Assert.Throws<Xunit.Sdk.FailException>(() => AssertMatchesGolden(golden, drifted));
        Assert.Contains("Golden JSON mismatch", ex.Message, StringComparison.Ordinal);
        Assert.Contains("-   \"tz\": \"America/New_York\"", ex.Message, StringComparison.Ordinal);
        Assert.Contains("+   \"tz\": \"America/Chicago\"", ex.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task GameDetailV2_RanksChannelsAcrossAllFourTiers_AndShapesJsonContract()
    {
        var (catalog, _, follows, timeZone) = CreateFakeScheduleFixture();
        var userFollows = new FakeUserFollows(new Dictionary<string, IReadOnlyList<FollowedTeamDto>>(StringComparer.Ordinal)
        {
            ["user-42"] = follows,
        });
        var service = new SportsService(() => FixedNowUtc, userFollows);

        var baseGame = catalog.Games[1]; // espn:401772891
        var multiTierGame = baseGame with
        {
            Channels = new[]
            {
                new CatalogChannel(0, "ch-local-2", "2.1", "WGRZ NBC Local", "linear", "NFL Live", FixedNowUtc.AddHours(-1), FixedNowUtc.AddHours(2)),
                new CatalogChannel(1, "ch-espn-488", "488", "[USA] ESPN", "linear", "NFL Football", FixedNowUtc.AddHours(-1), FixedNowUtc.AddHours(2)),
                new CatalogChannel(2, "ch-fav-cbs", "204", "CBS Sports", "linear", "NFL on CBS", FixedNowUtc.AddHours(-1), FixedNowUtc.AddHours(2)),
                new CatalogChannel(3, "ch-teamarr-nfl-1", "7001", "NFL 01: KC @ BUF", "teamarr", "Chiefs at Bills", FixedNowUtc.AddHours(-1), FixedNowUtc.AddHours(2)),
                new CatalogChannel(4, "ch-hidden-999", "999", "Hidden", "linear", "Hidden", FixedNowUtc.AddHours(-1), FixedNowUtc.AddHours(2)),
            },
        };

        var visibleIndexes = new Dictionary<string, int>(StringComparer.Ordinal)
        {
            ["ch-local-2"] = 10,
            ["ch-espn-488"] = 20,
            ["ch-fav-cbs"] = 30,
            ["ch-teamarr-nfl-1"] = 40,
        };
        var favorites = new HashSet<string>(StringComparer.Ordinal) { "ch-fav-cbs" };
        var locals = new HashSet<string>(StringComparer.Ordinal) { "ch-local-2" };

        var prepared = await service.PrepareGameDetailAsync(
            userId: "user-42",
            channelToken: "ch-tok-001",
            visibilityHash: "0",
            visibleChannelIndexes: visibleIndexes,
            catalogSnapshot: catalog,
            game: multiTierGame,
            favoriteChannelIds: favorites,
            localChannelIds: locals,
            timeZone: timeZone,
            resolvedTz: SportsService.DefaultTimeZoneId);

        var result = prepared.BuildPayload();
        Assert.Equal(result.Utf8Bytes, DecompressGzip(result.GzipBytes));

        // Expected tier order: teamarr (0) -> favorite linear (1) -> national linear (2) -> local linear (3)
        // idx is the final 0-based rank (0..3).
        Assert.Collection(
            result.Response.Channels,
            c => { Assert.Equal("ch-teamarr-nfl-1", c.Id); Assert.Equal(0, c.Idx); Assert.True(c.OnNow); Assert.True(c.Confirmed); },
            c => { Assert.Equal("ch-fav-cbs", c.Id); Assert.Equal(1, c.Idx); Assert.True(c.Confirmed); },
            c => { Assert.Equal("ch-espn-488", c.Id); Assert.Equal(2, c.Idx); Assert.True(c.Confirmed); },
            c => { Assert.Equal("ch-local-2", c.Id); Assert.Equal(3, c.Idx); Assert.True(c.Confirmed); });

        using var doc = JsonDocument.Parse(result.Utf8Bytes);
        var root = doc.RootElement;
        Assert.True(root.TryGetProperty("game", out var gameEl));
        Assert.True(gameEl.GetProperty("followed").GetBoolean());
        Assert.Equal(4, gameEl.GetProperty("channelCount").GetInt32());
        Assert.Equal(4, gameEl.GetProperty("confirmedChannelCount").GetInt32());
        Assert.True(root.TryGetProperty("channels", out var channelsEl));
        Assert.Equal(4, channelsEl.GetArrayLength());
        Assert.Equal("ch-teamarr-nfl-1", channelsEl[0].GetProperty("id").GetString());
        Assert.Equal("2026-11-29T17:00:00Z", channelsEl[0].GetProperty("airStartUtc").GetString());
        Assert.Equal("2026-11-29T20:00:00Z", channelsEl[0].GetProperty("airEndUtc").GetString());
        Assert.Equal("national", root.GetProperty("broadcasts")[0].GetProperty("market").GetString());
        Assert.Equal("Highmark Stadium", root.GetProperty("venue").GetProperty("name").GetString());
        Assert.Equal("Orchard Park, NY", root.GetProperty("venue").GetProperty("city").GetString());
    }

    [Fact]
    public void GameEnrichmentV2_AndLiveV2_ShapeJsonContract()
    {
        var service = new SportsService(() => FixedNowUtc);

        var enrichment = new GameEnrichmentResult(
            new GameInjuriesResult(
                GameEnrichmentService.StateOk,
                FixedNowUtc.AddMinutes(-1),
                new[]
                {
                    new GameInjuryTeam(
                        "12",
                        "Kansas City Chiefs",
                        new[]
                        {
                            new GameInjuryEntry("Player One", "WR", "Questionable", "Ankle", "Limited", "2026-11-29"),
                        }),
                }),
            new GameOddsResult(
                GameEnrichmentService.StateOk,
                new ScheduledOdds("ESPN BET", "KC -2.5", 47.5, -2.5, -135, 115),
                FixedNowUtc.AddMinutes(-2)));

        var enrichmentPayload = service.PrepareGameEnrichment("espn:401772891", enrichment).BuildPayload();
        using (var doc = JsonDocument.Parse(enrichmentPayload.Utf8Bytes))
        {
            var root = doc.RootElement;
            Assert.Equal("ok", root.GetProperty("injuries").GetProperty("state").GetString());
            Assert.Equal("2026-11-29T17:59:00Z", root.GetProperty("injuries").GetProperty("asOfUtc").GetString());
            Assert.Equal("Player One", root.GetProperty("injuries").GetProperty("teams")[0].GetProperty("entries")[0].GetProperty("name").GetString());
            Assert.Equal("ok", root.GetProperty("odds").GetProperty("state").GetString());
            Assert.Equal("ESPN BET", root.GetProperty("odds").GetProperty("line").GetProperty("provider").GetString());
            Assert.Equal("2026-11-29T17:58:00Z", root.GetProperty("odds").GetProperty("line").GetProperty("asOfUtc").GetString());
        }

        var liveSnapshot = new LiveStateSnapshot(
            "live-tok-99",
            FixedNowUtc,
            42,
            new[]
            {
                new LiveGameTuple("espn:401772891", "in", "Q3 08:42", "21", "17", null, null),
            });

        var livePayload = service.BuildLive(liveSnapshot);
        using (var doc = JsonDocument.Parse(livePayload.Utf8Bytes))
        {
            var root = doc.RootElement;
            Assert.Equal("live-tok-99", root.GetProperty("token").GetString());
            Assert.Equal("2026-11-29T18:00:00Z", root.GetProperty("now").GetString());
            var game = root.GetProperty("games")[0];
            Assert.Equal("espn:401772891", game.GetProperty("id").GetString());
            Assert.Equal("in", game.GetProperty("state").GetString());
            Assert.Equal("Q3 08:42", game.GetProperty("detail").GetString());
            Assert.Equal("21", game.GetProperty("awayScore").GetString());
            Assert.Equal("17", game.GetProperty("homeScore").GetString());
            Assert.False(game.TryGetProperty("awayWinner", out _));
            Assert.False(game.TryGetProperty("homeWinner", out _));
        }
    }

    [Fact]
    public void TryResolveScheduleWindow_ValidatesBoundaries()
    {
        Assert.False(SportsService.TryResolveScheduleWindow(null, 0, null, FixedNowUtc, out _, out _, out _, out _, out _));
        Assert.False(SportsService.TryResolveScheduleWindow(null, 9, null, FixedNowUtc, out _, out _, out _, out _, out _));
        Assert.False(SportsService.TryResolveScheduleWindow(null, 1, "Invalid/Zone", FixedNowUtc, out _, out _, out _, out _, out _));
        Assert.False(SportsService.TryResolveScheduleWindow("2026/11/29", 1, null, FixedNowUtc, out _, out _, out _, out _, out _));

        Assert.True(SportsService.TryResolveScheduleWindow(
            from: null,
            days: 8,
            tz: null,
            nowUtc: FixedNowUtc,
            out var start,
            out var end,
            out _,
            out var resolvedTz,
            out var error));
        Assert.Null(error);
        Assert.Equal("America/New_York", resolvedTz);
        Assert.Equal(new DateOnly(2026, 11, 28), start);
        Assert.Equal(new DateOnly(2026, 12, 5), end);
    }

    [Fact]
    public void AddGrainwaveSports_RegistersSportsServiceAsSingleton()
    {
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddGrainwaveSports();

        using var provider = services.BuildServiceProvider();
        var first = provider.GetRequiredService<SportsService>();
        var second = provider.GetRequiredService<SportsService>();
        Assert.Same(first, second);
    }

    private static (
        ScheduleCatalogSnapshot Catalog,
        HashSet<string> VisibleChannelIds,
        IReadOnlyList<FollowedTeamDto> Follows,
        TimeZoneInfo TimeZone) CreateFakeScheduleFixture()
    {
        var tz = ResolveEasternTimeZone();

        var asOfByLeagueDay = new Dictionary<(string LeagueId, DateOnly Date), DateTime>
        {
            [("nba", new DateOnly(2026, 11, 28))] = new DateTime(2026, 11, 29, 17, 57, 0, DateTimeKind.Utc),
            [("nfl", new DateOnly(2026, 11, 29))] = new DateTime(2026, 11, 29, 17, 58, 0, DateTimeKind.Utc),
            [("nfl", new DateOnly(2026, 12, 3))] = new DateTime(2026, 11, 29, 17, 56, 0, DateTimeKind.Utc),
        };

        var games = new[]
        {
            new CatalogGame(
                Id: "espn:401772800",
                Aliases: Array.Empty<string>(),
                Sport: "basketball",
                League: "nba",
                LeagueName: "NBA",
                Kind: "matchup",
                Title: "Boston Celtics @ New York Knicks",
                Away: new CatalogTeam("2", "Boston Celtics", "BOS", null, "14-4", "112", true),
                Home: new CatalogTeam("18", "New York Knicks", "NYK", null, "10-8", "104", false),
                StartUtc: new DateTime(2026, 11, 29, 0, 30, 0, DateTimeKind.Utc),
                EndUtc: new DateTime(2026, 11, 29, 3, 0, 0, DateTimeKind.Utc),
                State: "post",
                Detail: "Final",
                Network: "TNT",
                Broadcasts: Array.Empty<ScheduledBroadcast>(),
                Venue: null,
                Odds: null,
                OddsAsOfUtc: null,
                Channels: new[]
                {
                    new CatalogChannel(3, "ch-tnt-502", "502", "TNT HD", "linear", "NBA: Celtics at Knicks", new DateTime(2026, 11, 29, 0, 30, 0, DateTimeKind.Utc), new DateTime(2026, 11, 29, 3, 0, 0, DateTimeKind.Utc)),
                }),
            new CatalogGame(
                Id: "espn:401772891",
                Aliases: new[] { "t:112233445566" },
                Sport: "football",
                League: "nfl",
                LeagueName: "NFL",
                Kind: "matchup",
                Title: "Kansas City Chiefs @ Buffalo Bills",
                Away: new CatalogTeam("12", "Kansas City Chiefs", "KC", "https://a.espncdn.com/i/teamlogos/nfl/500/kc.png", "10-1", "21", null),
                Home: new CatalogTeam("2", "Buffalo Bills", "BUF", "https://a.espncdn.com/i/teamlogos/nfl/500/buf.png", "9-2", "17", null),
                StartUtc: new DateTime(2026, 11, 29, 17, 0, 0, DateTimeKind.Utc),
                EndUtc: new DateTime(2026, 11, 29, 20, 30, 0, DateTimeKind.Utc),
                State: "in",
                Detail: "Q3 08:42",
                Network: "CBS",
                Broadcasts: new[] { new ScheduledBroadcast("national", new[] { "CBS" }) },
                Venue: new ScheduledVenue("Highmark Stadium", "Orchard Park, NY"),
                Odds: new ScheduledOdds("ESPN BET", "KC -2.5", 47.5, -2.5, -135, 115),
                OddsAsOfUtc: new DateTime(2026, 11, 29, 17, 58, 0, DateTimeKind.Utc),
                Channels: new[]
                {
                    new CatalogChannel(0, "ch-teamarr-nfl-1", "7001", "NFL 01: KC @ BUF", "teamarr", "Kansas City Chiefs at Buffalo Bills", new DateTime(2026, 11, 29, 17, 0, 0, DateTimeKind.Utc), new DateTime(2026, 11, 29, 20, 30, 0, DateTimeKind.Utc)),
                    new CatalogChannel(1, "ch-espn-488", "488", "[USA] ESPN", "linear", "NFL Football: Chiefs at Bills", new DateTime(2026, 11, 29, 17, 0, 0, DateTimeKind.Utc), new DateTime(2026, 11, 29, 20, 30, 0, DateTimeKind.Utc)),
                    new CatalogChannel(2, "ch-hidden-999", "999", "Hidden Channel", "linear", "Hidden", new DateTime(2026, 11, 29, 17, 0, 0, DateTimeKind.Utc), new DateTime(2026, 11, 29, 20, 30, 0, DateTimeKind.Utc)),
                }),
            new CatalogGame(
                Id: "t:abcdef012345",
                Aliases: Array.Empty<string>(),
                Sport: "other",
                League: "other",
                LeagueName: "Other",
                Kind: "event",
                Title: "Formula 1 Qatar Grand Prix",
                Away: null,
                Home: null,
                StartUtc: new DateTime(2026, 11, 30, 16, 0, 0, DateTimeKind.Utc),
                EndUtc: null,
                State: "unknown",
                Detail: null,
                Network: null,
                Broadcasts: Array.Empty<ScheduledBroadcast>(),
                Venue: null,
                Odds: null,
                OddsAsOfUtc: null,
                Channels: new[]
                {
                    new CatalogChannel(2, "ch-hidden-999", "999", "Hidden Channel", "linear", "F1", new DateTime(2026, 11, 30, 16, 0, 0, DateTimeKind.Utc), new DateTime(2026, 11, 30, 18, 0, 0, DateTimeKind.Utc)),
                }),
            new CatalogGame(
                Id: "espn:401773100",
                Aliases: Array.Empty<string>(),
                Sport: "football",
                League: "nfl",
                LeagueName: "NFL",
                Kind: "matchup",
                Title: "Green Bay Packers @ Detroit Lions",
                Away: new CatalogTeam("9", "Green Bay Packers", "GB", null, "8-3", null, null),
                Home: new CatalogTeam("8", "Detroit Lions", "DET", null, "10-1", null, null),
                StartUtc: new DateTime(2026, 12, 4, 1, 15, 0, DateTimeKind.Utc),
                EndUtc: null,
                State: "pre",
                Detail: "Thu, Dec 3 at 8:15 PM EST",
                Network: "Prime Video",
                Broadcasts: Array.Empty<ScheduledBroadcast>(),
                Venue: null,
                Odds: null,
                OddsAsOfUtc: null,
                Channels: Array.Empty<CatalogChannel>()),
            new CatalogGame(
                Id: "espn:401779999",
                Aliases: Array.Empty<string>(),
                Sport: "football",
                League: "nfl",
                LeagueName: "NFL",
                Kind: "matchup",
                Title: "Out Of Window Game",
                Away: new CatalogTeam("1", "Atlanta Falcons", "ATL"),
                Home: new CatalogTeam("27", "Tampa Bay Buccaneers", "TB"),
                StartUtc: new DateTime(2026, 12, 6, 18, 0, 0, DateTimeKind.Utc),
                EndUtc: null,
                State: "pre",
                Detail: null,
                Network: null,
                Broadcasts: Array.Empty<ScheduledBroadcast>(),
                Venue: null,
                Odds: null,
                OddsAsOfUtc: null,
                Channels: Array.Empty<CatalogChannel>()),
        };

        var catalog = new ScheduleCatalogSnapshot(
            generation: 42,
            builtUtc: new DateTime(2026, 11, 29, 17, 55, 0, DateTimeKind.Utc),
            guideGeneration: 7,
            sourceToken: "ch-tok-001",
            minEtDate: new DateOnly(2026, 11, 28),
            maxEtDate: new DateOnly(2026, 12, 5),
            channelMatchHorizonHours: ScheduleCatalog.DefaultChannelMatchHorizonHours,
            enrichmentStatus: "on",
            espnAsOfUtc: new DateTime(2026, 11, 29, 17, 58, 0, DateTimeKind.Utc),
            espnAsOfByLeagueDay: asOfByLeagueDay,
            games: games);

        var visibleChannelIds = new HashSet<string>(StringComparer.Ordinal)
        {
            "ch-teamarr-nfl-1",
            "ch-espn-488",
            "ch-tnt-502",
        };

        IReadOnlyList<FollowedTeamDto> follows = new[]
        {
            new FollowedTeamDto("nfl", "12", "Kansas City Chiefs"),
        };

        return (catalog, visibleChannelIds, follows, tz);
    }

    private static TimeZoneInfo ResolveEasternTimeZone()
    {
        try
        {
            return TimeZoneInfo.FindSystemTimeZoneById("America/New_York");
        }
        catch (TimeZoneNotFoundException)
        {
            return TimeZoneInfo.FindSystemTimeZoneById("Eastern Standard Time");
        }
    }

    private static byte[] DecompressGzip(byte[] gzipBytes)
    {
        using var input = new MemoryStream(gzipBytes);
        using var gz = new GZipStream(input, CompressionMode.Decompress);
        using var output = new MemoryStream();
        gz.CopyTo(output);
        return output.ToArray();
    }

    private static string FormatIndentedJson(byte[] utf8Bytes)
    {
        using var doc = JsonDocument.Parse(utf8Bytes);
        using var ms = new MemoryStream();
        using (var writer = new Utf8JsonWriter(ms, new JsonWriterOptions { Indented = true }))
        {
            doc.WriteTo(writer);
        }

        return NormalizeLineEndings(Encoding.UTF8.GetString(ms.ToArray())).TrimEnd('\n');
    }

    private static string NormalizeLineEndings(string value)
        => value.Replace("\r\n", "\n", StringComparison.Ordinal).Replace('\r', '\n');

    private static void AssertMatchesGolden(string expected, string actual)
    {
        if (string.Equals(expected, actual, StringComparison.Ordinal))
        {
            return;
        }

        var expectedLines = expected.Split('\n');
        var actualLines = actual.Split('\n');
        var maxLines = Math.Max(expectedLines.Length, actualLines.Length);
        var diff = new StringBuilder();
        diff.AppendLine($"Golden JSON mismatch (expected {expectedLines.Length} lines, actual {actualLines.Length} lines):");

        var shownHunks = 0;
        for (var i = 0; i < maxLines; i++)
        {
            var exp = i < expectedLines.Length ? expectedLines[i] : null;
            var act = i < actualLines.Length ? actualLines[i] : null;
            if (string.Equals(exp, act, StringComparison.Ordinal))
            {
                continue;
            }

            if (shownHunks >= 20)
            {
                diff.AppendLine("... (additional diff lines omitted)");
                break;
            }

            diff.AppendLine($"@@ line {i + 1} @@");
            if (exp is not null)
            {
                diff.AppendLine($"- {exp}");
            }

            if (act is not null)
            {
                diff.AppendLine($"+ {act}");
            }

            shownHunks++;
        }

        Assert.Fail(diff.ToString());
    }

    private sealed class FakeUserFollows : IUserFollows
    {
        private readonly IReadOnlyDictionary<string, IReadOnlyList<FollowedTeamDto>> _byUser;

        public FakeUserFollows(IReadOnlyDictionary<string, IReadOnlyList<FollowedTeamDto>> byUser)
            => _byUser = byUser;

        public Task<IReadOnlyList<FollowedTeamDto>> GetFollowsAsync(
            string userId,
            CancellationToken cancellationToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested();
            return Task.FromResult(_byUser.TryGetValue(userId, out var list)
                ? list
                : (IReadOnlyList<FollowedTeamDto>)Array.Empty<FollowedTeamDto>());
        }
    }
}
