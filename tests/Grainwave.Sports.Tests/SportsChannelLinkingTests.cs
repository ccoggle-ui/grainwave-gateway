// SPDX-License-Identifier: AGPL-3.0-or-later

using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Threading;
using System.Threading.Tasks;
using Grainwave.Sports.Tests.ChannelClassification;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace Grainwave.Sports.Tests;

public sealed class SportsChannelLinkingTests : IDisposable
{
    private static readonly string LineupFixturesDir = Path.Combine(AppContext.BaseDirectory, "Fixtures", "lineup", "20261221");

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNameCaseInsensitive = true,
        NumberHandling = JsonNumberHandling.AllowReadingFromString,
    };

    private readonly string _tempDir;

    public SportsChannelLinkingTests()
    {
        _tempDir = Path.Combine(Path.GetTempPath(), "grainwave-linking-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_tempDir);
    }

    public void Dispose()
    {
        if (Directory.Exists(_tempDir))
        {
            Directory.Delete(_tempDir, recursive: true);
        }
    }

    [Fact]
    public void PlaceholderBeforeTheGame_IsNotOnNow_AndCarriesTheGameStart()
    {
        var gameStart = new DateTime(2026, 12, 23, 1, 0, 0, DateTimeKind.Utc);
        var dayBefore = gameStart.AddHours(-19);
        var channel = new CatalogChannel(
            0, "ch-1", "7093", "NBA | DET/OKC", "teamarr", "DET @ OKC", dayBefore.AddHours(-2), gameStart.AddHours(4));
        var visible = new HashSet<string>(StringComparer.Ordinal) { "ch-1" };
        var game = MakeCatalogGame("espn:90002", "nba", gameStart, "pre", new[] { channel });

        ScheduleCatalog.CountVisibleChannels(game, visible, dayBefore, out var early);
        Assert.False(early);
        var tile = Assert.Single(SportsService.RankVisibleChannels(game, visible, null, null, dayBefore));
        Assert.False(tile.OnNow);
        Assert.Equal(gameStart, tile.AirStartUtc);

        ScheduleCatalog.CountVisibleChannels(game, visible, gameStart.AddMinutes(-10), out var justBefore);
        Assert.True(justBefore);
    }
    [Fact]
    public void AfterTheFinal_GameChannelIsNotOnNow_ButANetworkReplayIs()
    {
        var gameStart = new DateTime(2026, 12, 22, 3, 0, 0, DateTimeKind.Utc);
        var afterFinal = gameStart.AddHours(3.5);
        var visible = new HashSet<string>(StringComparer.Ordinal) { "ch-1" };
        CatalogGame Final(string source) => MakeCatalogGame("espn:90003", "nba", gameStart, "post", new[]
        {
            new CatalogChannel(0, "ch-1", "7001", "NBA | IND/LAL", source, "IND @ LAL", gameStart.AddHours(3), gameStart.AddHours(6)),
        });

        ScheduleCatalog.CountVisibleChannels(Final("teamarr"), visible, afterFinal, out var gameChannel);
        Assert.False(gameChannel);
        var tile = Assert.Single(SportsService.RankVisibleChannels(Final("teamarr"), visible, null, null, afterFinal));
        Assert.Equal(gameStart, tile.AirStartUtc);
        ScheduleCatalog.CountVisibleChannels(Final("linear"), visible, afterFinal, out var network);
        Assert.True(network);
    }

    [Fact]
    public void BeforePreGame_LinearWithRunningProgrammeIsOnNowAndKeepsAirStart_WhileTeamarrIsNot()
    {
        var gameStart = new DateTime(2026, 12, 23, 1, 0, 0, DateTimeKind.Utc);
        var fortyFiveBefore = gameStart.AddMinutes(-45);
        var airStart = gameStart.AddMinutes(-60);
        var airEnd = gameStart.AddHours(3);
        var visibleSet = new HashSet<string>(StringComparer.Ordinal) { "ch-1" };
        var visibleMap = new Dictionary<string, int>(StringComparer.Ordinal) { ["ch-1"] = 0 };

        CatalogGame PreGame(string source) => MakeCatalogGame("espn:90004", "nba", gameStart, "pre", new[]
        {
            new CatalogChannel(0, "ch-1", "206", "ESPN", source, "Pre-Game Show", airStart, airEnd),
        });

        var linearGame = PreGame("linear");
        ScheduleCatalog.CountVisibleChannels(linearGame, visibleSet, fortyFiveBefore, out var linearSetOnNow);
        ScheduleCatalog.CountVisibleChannels(linearGame, visibleMap, fortyFiveBefore, out var linearMapOnNow);
        Assert.True(linearSetOnNow);
        Assert.True(linearMapOnNow);
        var linearTile = Assert.Single(SportsService.RankVisibleChannels(linearGame, visibleSet, null, null, fortyFiveBefore));
        Assert.True(linearTile.OnNow);
        Assert.Equal(airStart, linearTile.AirStartUtc);

        var teamarrGame = PreGame("teamarr");
        ScheduleCatalog.CountVisibleChannels(teamarrGame, visibleSet, fortyFiveBefore, out var teamarrSetOnNow);
        ScheduleCatalog.CountVisibleChannels(teamarrGame, visibleMap, fortyFiveBefore, out var teamarrMapOnNow);
        Assert.False(teamarrSetOnNow);
        Assert.False(teamarrMapOnNow);
        var teamarrTile = Assert.Single(SportsService.RankVisibleChannels(teamarrGame, visibleSet, null, null, fortyFiveBefore));
        Assert.False(teamarrTile.OnNow);
        Assert.Equal(gameStart, teamarrTile.AirStartUtc);
    }

    [Fact]
    public void DefaultNetworkTable_AllMappedEspnBroadcastKeysExist_AndExcludedNamesAreUnmapped()
    {
        var expectedByKey = new Dictionary<string, string[]>(StringComparer.Ordinal)
        {
            ["espn"] = ["ESPN"],
            ["espn2"] = ["ESPN2"],
            ["espnu"] = ["ESPNU"],
            ["espnews"] = ["ESPNEWS"],
            ["fs1"] = ["FS1"],
            ["fs2"] = ["FS2"],
            ["cbs-sports-network"] = ["CBSSN"],
            ["nbcsn"] = ["NBCSN"],
            ["tnt"] = ["TNT"],
            ["tbs"] = ["TBS"],
            ["trutv"] = ["truTV"],
            ["usa-network"] = ["USA Net"],
            ["acc-network"] = ["ACC Network"],
            ["big-ten-network"] = ["BTN"],
            ["sec-network"] = ["SEC Network"],
            ["nba-tv"] = ["NBA TV"],
            ["nfl-network"] = ["NFL Net"],
            ["mlb-network"] = ["MLB Net"],
            ["nhl-network"] = ["NHL Net"],
            ["altitude-sports"] = ["Altitude Sports"],
            ["altitude-sports-2"] = ["Altitude 2 Sports"],
            ["marquee"] = ["Marquee Sports Net"],
            ["masn"] = ["MASN"],
            ["monumental-sports-network"] = ["MNMT"],
            ["monumental-sports-network-2"] = ["MNMT2"],
            ["msg"] = ["MSG"],
            ["msg2"] = ["MSG2"],
            ["msg-plus"] = ["MSGSN"],
            ["nbc-sports-bay-area"] = ["NBC Sports BA"],
            ["nbc-sports-bay-area-plus"] = ["NBC Sports BA +"],
            ["nbc-sports-california"] = ["NBC Sports CA"],
            ["nbc-sports-california-plus"] = ["NBCSCA+"],
            ["nbc-sports-philadelphia"] = ["NBC Sports Phil"],
            ["nbc-sports-philadelphia-plus"] = ["NBC Sports Phil +"],
            ["chicago-sports-network"] = ["CHSN"],
            ["nesn"] = ["NESN"],
            ["nesn-plus"] = ["NESN+"],
            ["sny"] = ["SNY"],
            ["space-city-home-network"] = ["Space City Home Network"],
            ["space-city-home-network-alternate"] = ["Space City Home (Alt.)", "Space City Home Network 2"],
            ["spectrum-sportsnet-lakers"] = ["Spectrum Sports Net"],
            ["spectrum-sportsnet-dodgers"] = ["SportsNet LA"],
            ["yes"] = ["YES"],
            ["sportsnet-one"] = ["Sportsnet One"],
            ["fanduel-sports-network-west"] = ["FanDuel SN West"],
        };

        var allByKey = SportsNetworkTable.All.ToDictionary(static d => d.Key, StringComparer.Ordinal);
        Assert.Equal("beIN Sports en Español", allByKey["bein-sports-espanol"].DisplayName);

        var index = SportsNetworkTable.BuildEspnBroadcastIndex();
        foreach (var (key, expectedNames) in expectedByKey)
        {
            Assert.True(allByKey.TryGetValue(key, out var def), $"Mapped key '{key}' is missing from SportsNetworkTable.All.");
            Assert.Equal(expectedNames, def!.EspnBroadcastNames);
            foreach (var name in expectedNames)
            {
                Assert.True(index.TryGetValue(name, out var mappedKeys), $"ESPN broadcast name '{name}' missing from index.");
                Assert.Contains(key, mappedKeys, StringComparer.Ordinal);
            }
        }

        // No unmapped network carries ESPN broadcast names.
        foreach (var def in SportsNetworkTable.All)
        {
            if (!expectedByKey.ContainsKey(def.Key))
            {
                Assert.Empty(def.EspnBroadcastNames);
            }
        }

        string[] excludedNames =
        {
            "ABC", "CBS", "Fox", "FOX", "NBC",
            "ESPN+", "Peacock", "Prime Video", "Apple TV", "Apple TV+", "Netflix",
            "Sportsnet",
        };
        foreach (var excluded in excludedNames)
        {
            Assert.False(index.ContainsKey(excluded), $"Excluded ESPN broadcast name '{excluded}' must not be mapped.");
        }
    }

    [Fact]
    public void BroadcastLinking_DefaultTable_LinksUsaNet_SkipsExcluded_AndLinksAdminNetworkOverride()
    {
        var now = new DateTimeOffset(2026, 12, 21, 14, 0, 0, TimeSpan.Zero);
        var start = now.AddHours(2);

        var usaGame = new ScheduledGame(
            "nhl",
            "NYR @ BOS",
            start.UtcDateTime,
            new[] { "new york rangers", "rangers", "nyr" },
            new[] { "boston bruins", "bruins", "bos" },
            EventId: "85101",
            Away: new ScheduledTeam("13", "New York Rangers", "NYR"),
            Home: new ScheduledTeam("1", "Boston Bruins", "BOS"),
            State: "pre",
            Broadcasts: new[] { new ScheduledBroadcast("national", new[] { "USA Net" }) });

        var excludedGame = new ScheduledGame(
            "nba",
            "LAL @ BOS",
            start.AddMinutes(30).UtcDateTime,
            new[] { "los angeles lakers", "lakers", "lal" },
            new[] { "boston celtics", "celtics", "bos" },
            EventId: "85102",
            Away: new ScheduledTeam("13", "Los Angeles Lakers", "LAL"),
            Home: new ScheduledTeam("2", "Boston Celtics", "BOS"),
            State: "pre",
            Broadcasts: new[]
            {
                new ScheduledBroadcast("national", new[]
                {
                    "ABC", "CBS", "Fox", "NBC", "ESPN+", "Peacock", "Prime Video", "Apple TV", "Netflix", "Sportsnet",
                }),
            });

        var usaChannel = new GameGuideChannel("b1:301", "301", "[USA] USA Network HD", "USA SPORTS", null, null, 0);
        var overrideChannel = new GameGuideChannel("b1:302", "302", "Custom Feed 9", "GENERAL", null, null, 1);
        var espnPlusChannel = new GameGuideChannel("b1:303", "303", "[USA] ESPN+", "USA SPORTS", null, null, 2);
        var sportsnetOneChannel = new GameGuideChannel("b1:304", "304", "[CA] Sportsnet One", "CA SPORTS", null, null, 3);

        var emptyTeams = SportsTeamCatalog.Empty;
        var classifications = new Dictionary<string, SportsChannelClassification>(StringComparer.Ordinal)
        {
            [usaChannel.ChannelId] = SportsChannelClassifier.Classify(usaChannel.Name, usaChannel.Group, emptyTeams),
            [overrideChannel.ChannelId] = SportsChannelClassifier.Classify(
                overrideChannel.Name,
                overrideChannel.Group,
                emptyTeams,
                SportsChannelOverride.ForNetwork("usa-network", "Main Feed")),
            [espnPlusChannel.ChannelId] = SportsChannelClassifier.Classify(espnPlusChannel.Name, espnPlusChannel.Group, emptyTeams),
            [sportsnetOneChannel.ChannelId] = SportsChannelClassifier.Classify(sportsnetOneChannel.Name, sportsnetOneChannel.Group, emptyTeams),
        };

        // Uses the DEFAULT network table (networkDefinitions omitted).
        var snapshot = GameIndex.Build(
            [usaChannel, overrideChannel, espnPlusChannel, sportsnetOneChannel],
            [],
            [],
            [usaGame, excludedGame],
            now,
            classifications: classifications);

        var linkedUsa = Assert.Single(snapshot.Games);
        Assert.Equal("espn:85101", linkedUsa.Id);
        Assert.Equal(2, linkedUsa.Channels!.Count);

        var autoLink = Assert.Single(linkedUsa.Channels, c => c.ChannelId == "b1:301");
        Assert.Equal("broadcast", autoLink.Source);
        Assert.False(autoLink.Confirmed);

        var overrideLink = Assert.Single(linkedUsa.Channels, c => c.ChannelId == "b1:302");
        Assert.Equal("broadcast", overrideLink.Source);
        Assert.False(overrideLink.Confirmed);
        Assert.Equal("Main Feed", overrideLink.Label);

        Assert.DoesNotContain(snapshot.Games, g => g.Id == "espn:85102");
    }

    [Fact]
    public void Overtime_InPastFourHourWindow_StaysOnNow_AndPreOrDelayedIsNotOnNow()
    {
        var gameStart = new DateTime(2026, 12, 21, 18, 0, 0, DateTimeKind.Utc);
        var overtimeNow = gameStart.AddHours(4).AddMinutes(30); // past synthetic 4h window
        var inWindowNow = gameStart.AddMinutes(30);

        var teamChannel = new CatalogChannel(
            0,
            "ch-team-1",
            "100",
            "[NBA] BOSTON CELTICS",
            "team",
            "BOS @ NYK",
            gameStart,
            gameStart.AddHours(4),
            Confirmed: false,
            Label: null,
            TeamId: "2");

        var broadcastChannel = new CatalogChannel(
            1,
            "ch-net-1",
            "200",
            "[USA] ESPN",
            "broadcast",
            "BOS @ NYK",
            gameStart,
            gameStart.AddHours(4),
            Confirmed: false);

        var eventChannel = new CatalogChannel(
            2,
            "ch-evt-1",
            "300",
            "NBA 01: Celtics at Knicks @ 21 Dec 1:00 PM ET",
            "event",
            "BOS @ NYK",
            gameStart,
            gameStart.AddHours(4),
            Confirmed: true,
            Label: "Celtics Feed");

        var visibleSet = new HashSet<string>(StringComparer.Ordinal) { "ch-team-1", "ch-net-1", "ch-evt-1" };
        var visibleMap = new Dictionary<string, int>(StringComparer.Ordinal)
        {
            ["ch-team-1"] = 0,
            ["ch-net-1"] = 1,
            ["ch-evt-1"] = 2,
        };

        var inGame = MakeCatalogGame("espn:90001", "nba", gameStart, "in", new[] { teamChannel, broadcastChannel, eventChannel });
        var preGame = inGame with { State = "pre" };
        var delayedGame = inGame with { State = "delayed" };
        var postGame = inGame with { State = "post" };

        var service = new SportsService(() => overtimeNow);
        var snapshot = MakeSnapshot(overtimeNow, new[] { inGame, preGame, delayedGame, postGame });
        var tz = TimeZoneInfo.Utc;

        // 1. Overtime ("in" past 4h window): onNow == true in all three places.
        Assert.Equal(3, ScheduleCatalog.CountVisibleChannels(inGame, visibleSet, overtimeNow, out var onNowSet, out var confirmedSet));
        Assert.True(onNowSet);
        Assert.Equal(1, confirmedSet);

        Assert.Equal(3, ScheduleCatalog.CountVisibleChannels(inGame, visibleMap, overtimeNow, out var onNowMap, out var confirmedMap));
        Assert.True(onNowMap);
        Assert.Equal(1, confirmedMap);

        var detailIn = service.PrepareGameDetail("tok", "vis", visibleSet, snapshot, inGame, Array.Empty<FollowedTeamDto>(), null, null, tz, "UTC", overtimeNow).BuildPayload().Response;
        Assert.True(detailIn.Game.OnNow);
        Assert.Equal(3, detailIn.Game.ChannelCount);
        Assert.Equal(1, detailIn.Game.ConfirmedChannelCount);
        Assert.All(detailIn.Channels, c => Assert.True(c.OnNow));

        // 2. Pre-game inside synthetic air window: NOT onNow in all three places.
        Assert.Equal(3, ScheduleCatalog.CountVisibleChannels(preGame, visibleSet, inWindowNow, out var preOnNowSet));
        Assert.False(preOnNowSet);
        Assert.Equal(3, ScheduleCatalog.CountVisibleChannels(preGame, visibleMap, inWindowNow, out var preOnNowMap));
        Assert.False(preOnNowMap);
        var detailPre = service.PrepareGameDetail("tok", "vis", visibleSet, snapshot, preGame, Array.Empty<FollowedTeamDto>(), null, null, tz, "UTC", inWindowNow).BuildPayload().Response;
        Assert.False(detailPre.Game.OnNow);
        Assert.All(detailPre.Channels, c => Assert.False(c.OnNow));

        // 3. Delayed inside synthetic air window: delayed is NOT "in" -> NOT onNow in all three places.
        Assert.Equal(3, ScheduleCatalog.CountVisibleChannels(delayedGame, visibleSet, inWindowNow, out var delOnNowSet));
        Assert.False(delOnNowSet);
        Assert.Equal(3, ScheduleCatalog.CountVisibleChannels(delayedGame, visibleMap, inWindowNow, out var delOnNowMap));
        Assert.False(delOnNowMap);
        var detailDelayed = service.PrepareGameDetail("tok", "vis", visibleSet, snapshot, delayedGame, Array.Empty<FollowedTeamDto>(), null, null, tz, "UTC", inWindowNow).BuildPayload().Response;
        Assert.False(detailDelayed.Game.OnNow);
        Assert.All(detailDelayed.Channels, c => Assert.False(c.OnNow));

        // 4. Post inside synthetic air window: NOT onNow.
        Assert.Equal(3, ScheduleCatalog.CountVisibleChannels(postGame, visibleSet, inWindowNow, out var postOnNowSet));
        Assert.False(postOnNowSet);
    }

    [Fact]
    public void TeamChannel_TwoGamesInWindow_AttachesToBothHomeAndAway()
    {
        var now = new DateTimeOffset(2026, 12, 21, 14, 0, 0, TimeSpan.Zero);
        var game1Start = now.AddHours(2).UtcDateTime;
        var game2Start = now.AddHours(22).UtcDateTime;

        var schedule = new[]
        {
            new ScheduledGame(
                "nhl",
                "BOS @ NYR",
                game1Start,
                new[] { "boston bruins", "bruins", "bos" },
                new[] { "new york rangers", "rangers", "nyr" },
                EventId: "80001",
                Away: new ScheduledTeam("1", "Boston Bruins", "BOS"),
                Home: new ScheduledTeam("13", "New York Rangers", "NYR"),
                State: "pre"),
            new ScheduledGame(
                "nhl",
                "TOR @ BOS",
                game2Start,
                new[] { "toronto maple leafs", "maple leafs", "tor" },
                new[] { "boston bruins", "bruins", "bos" },
                EventId: "80002",
                Away: new ScheduledTeam("21", "Toronto Maple Leafs", "TOR"),
                Home: new ScheduledTeam("1", "Boston Bruins", "BOS"),
                State: "pre"),
        };

        var channel = new GameGuideChannel("b1:101", "101", "[NHL] BOSTON BRUINS", "NHL TEAMS", null, null, 0);
        var classifications = new Dictionary<string, SportsChannelClassification>(StringComparer.Ordinal)
        {
            ["b1:101"] = new(SportsChannelKind.Team, new[] { "nhl" }, "1", null, "NESN", "team nickname"),
        };

        var snapshot = GameIndex.Build([channel], [], [], schedule, now, classifications: classifications);

        Assert.Equal(2, snapshot.Games.Count);
        var g1 = Assert.Single(snapshot.Games, g => g.Id == "espn:80001");
        var g2 = Assert.Single(snapshot.Games, g => g.Id == "espn:80002");

        foreach (var (game, expectedStart) in new[] { (g1, game1Start), (g2, game2Start) })
        {
            Assert.Null(game.EndUtc);
            var ch = Assert.Single(game.Channels!);
            Assert.Equal("b1:101", ch.ChannelId);
            Assert.Equal("team", ch.Source);
            Assert.False(ch.Confirmed);
            Assert.Equal("NESN", ch.Label);
            Assert.Equal("1", ch.TeamId);
            Assert.Equal(new DateTimeOffset(expectedStart, TimeSpan.Zero), ch.AirStartUtc);
            Assert.Equal(new DateTimeOffset(expectedStart.AddHours(4), TimeSpan.Zero), ch.AirEndUtc);
        }
    }

    [Fact]
    public void ChannelBothGuideConfirmedAndTeam_ShowsAsLinearWithLinearAirWindow()
    {
        var now = new DateTimeOffset(2026, 12, 21, 14, 0, 0, TimeSpan.Zero);
        var start = now.AddHours(2);
        var linearEnd = start.AddHours(2.5); // 2.5h real guide window (shorter than 4h synthetic window)

        var game = new ScheduledGame(
            "nfl",
            "DAL @ PHI",
            start.UtcDateTime,
            new[] { "dallas cowboys", "cowboys", "dal" },
            new[] { "philadelphia eagles", "eagles", "phi" },
            EventId: "81001",
            Away: new ScheduledTeam("6", "Dallas Cowboys", "DAL"),
            Home: new ScheduledTeam("21", "Philadelphia Eagles", "PHI"),
            State: "pre");

        var channel = new GameGuideChannel("b1:1110", "1110", "NFL Teams: FOX Cowboys (KDFW) Dallas TX", "USA | NFL Teams", null, null, 0);
        var programme = new GameGuideProgramme(
            "b1:1110",
            "NFL Football",
            "Dallas Cowboys at Philadelphia Eagles",
            null,
            start,
            linearEnd);

        var classifications = new Dictionary<string, SportsChannelClassification>(StringComparer.Ordinal)
        {
            ["b1:1110"] = new(SportsChannelKind.Team, new[] { "nfl" }, "6", null, "FOX (KDFW)", "team nickname"),
        };

        var indexSnap = GameIndex.Build([channel], [programme], [], [game], now, classifications: classifications);
        var indexedGame = Assert.Single(indexSnap.Games);
        Assert.Equal("espn:81001", indexedGame.Id);
        Assert.Equal(linearEnd, indexedGame.EndUtc);

        var indexedCh = Assert.Single(indexedGame.Channels!);
        Assert.Equal("linear", indexedCh.Source);
        Assert.True(indexedCh.Confirmed);
        Assert.Null(indexedCh.Label);
        Assert.Null(indexedCh.TeamId);
        Assert.Equal(start, indexedCh.AirStartUtc);
        Assert.Equal(linearEnd, indexedCh.AirEndUtc);

        // Also verify ScheduleCatalog.AddOrMergeChannel when team arrives BEFORE linear:
        // linear replaces team and keeps linear's air window without widening to team's 4h window.
        var clock = new FakeTimeProvider(now);
        using var leagueService = CreateLeagueService(clock);
        using var catalog = new ScheduleCatalog(leagueService, NullLogger<ScheduleCatalog>.Instance, _tempDir, clock);

        var teamFirst = new ChannelGame(
            "espn:81001",
            "nfl",
            "DAL @ PHI",
            start,
            null,
            "Dallas Cowboys",
            "Philadelphia Eagles",
            new[]
            {
                new ChannelGameChannel("b1:1110", "1110", channel.Name, "team", "DAL @ PHI", start, start.AddHours(4), Confirmed: false, Label: "FOX (KDFW)", TeamId: "6"),
            });
        var linearSecond = new ChannelGame(
            "espn:81001",
            "nfl",
            "Dallas Cowboys at Philadelphia Eagles",
            start,
            linearEnd,
            "Dallas Cowboys",
            "Philadelphia Eagles",
            new[]
            {
                new ChannelGameChannel("b1:1110", "1110", channel.Name, "linear", "Dallas Cowboys at Philadelphia Eagles", start, linearEnd, Confirmed: true),
            });

        var nfl = Leagues.Resolve(new[] { "nfl" }).Single();
        var espnWindow = new EspnWindowResult(
            new[] { new EspnDayResult(nfl, string.Empty, new DateOnly(2026, 12, 21), EspnFetchStatus.Ok, new[] { game }, now.UtcDateTime) },
            false,
            leagueService.GetHealth());

        var catalogSnap = catalog.PublishBuild(new[] { teamFirst, linearSecond }, espnWindow, now.UtcDateTime);
        var catalogGame = Assert.Single(catalogSnap.Games, g => g.Id == "espn:81001");
        Assert.Equal(linearEnd.UtcDateTime, catalogGame.EndUtc);

        var catalogCh = Assert.Single(catalogGame.Channels);
        Assert.Equal("linear", catalogCh.Source);
        Assert.True(catalogCh.Confirmed);
        Assert.Null(catalogCh.Label);
        Assert.Null(catalogCh.TeamId);
        Assert.Equal(start.UtcDateTime, catalogCh.AirStartUtc);
        Assert.Equal(linearEnd.UtcDateTime, catalogCh.AirEndUtc);
    }

    [Fact]
    public void GameWithOnlyTeamChannel_HasNoEndTime_AndWritesNoAlias()
    {
        var now = new DateTimeOffset(2026, 12, 21, 14, 0, 0, TimeSpan.Zero);
        var start = now.AddHours(2);
        var clock = new FakeTimeProvider(now);
        using var leagueService = CreateLeagueService(clock);
        using var catalog = new ScheduleCatalog(leagueService, NullLogger<ScheduleCatalog>.Instance, _tempDir, clock);

        var espnGame = new ScheduledGame(
            "nba",
            "UTA @ DEN",
            start.UtcDateTime,
            new[] { "utah jazz", "jazz", "uta" },
            new[] { "denver nuggets", "nuggets", "den" },
            EventId: "82001",
            Away: new ScheduledTeam("26", "Utah Jazz", "UTA"),
            Home: new ScheduledTeam("7", "Denver Nuggets", "DEN"),
            State: "pre");

        // First publish a snapshot with an unmatched t: game on the same channel+start to verify
        // that a later team-only ESPN link does NOT enter espnChannelMap or write an alias.
        var priorProvisional = new ChannelGame(
            "t:deadbeef0001",
            "nba",
            "Utah Jazz at Denver Nuggets",
            start,
            start.AddHours(2.5),
            "Utah Jazz",
            "Denver Nuggets",
            new[]
            {
                new ChannelGameChannel("b1:50", "50", "[NBA] UTAH JAZZ", "linear", "Utah Jazz at Denver Nuggets", start, start.AddHours(2.5)),
            });

        var emptyWindow = new EspnWindowResult(Array.Empty<EspnDayResult>(), false, leagueService.GetHealth());
        var snap1 = catalog.PublishBuild(new[] { priorProvisional }, emptyWindow, now.UtcDateTime);
        Assert.Contains(snap1.Games, g => g.Id == "t:deadbeef0001");

        // Now build a team-only ChannelGame via GameIndex (no guide programme).
        var channel = new GameGuideChannel("b1:50", "50", "[NBA] UTAH JAZZ", "NBA TEAMS", null, null, 0);
        var classifications = new Dictionary<string, SportsChannelClassification>(StringComparer.Ordinal)
        {
            ["b1:50"] = new(SportsChannelKind.Team, new[] { "nba" }, "26", null, null, "team nickname"),
        };

        var indexSnap = GameIndex.Build([channel], [], [], [espnGame], now, classifications: classifications);
        var teamOnlyChannelGame = Assert.Single(indexSnap.Games);
        Assert.Null(teamOnlyChannelGame.EndUtc);

        var nba = Leagues.Resolve(new[] { "nba" }).Single();
        var espnWindow = new EspnWindowResult(
            new[] { new EspnDayResult(nba, string.Empty, new DateOnly(2026, 12, 21), EspnFetchStatus.Ok, new[] { espnGame }, now.UtcDateTime) },
            false,
            leagueService.GetHealth());

        var snap2 = catalog.PublishBuild(indexSnap.Games, espnWindow, now.UtcDateTime.AddMinutes(1));
        var catalogGame = Assert.Single(snap2.Games, g => g.Id == "espn:82001");
        Assert.Null(catalogGame.EndUtc);
        Assert.Empty(catalogGame.Aliases);
        Assert.Equal(0, catalog.AliasCount);
        Assert.Equal("t:deadbeef0001", catalog.ResolveId("t:deadbeef0001"));
    }

    [Fact]
    public async Task TeamarrOnlyGame_OutputIsIdentical_WithNullOrEmptyLinkSource()
    {
        var now = new DateTimeOffset(2026, 11, 27, 15, 0, 0, TimeSpan.Zero);
        var kickoff = new DateTimeOffset(2026, 11, 27, 18, 0, 0, TimeSpan.Zero);
        var channel = new GameGuideChannel("ch-teamarr", "7010", "NHL | TOR/BOS", "Live Sports | NHL", "teamarr-event-401892795", null, 0);
        var programme = new GameGuideProgramme("ch-teamarr", "NHL | TOR/BOS", null, null, kickoff, kickoff.AddHours(3));
        var teamarrEvent = new TeamarrEventChannel(
            "ch-teamarr",
            "401892795",
            "nhl",
            "hockey",
            "Boston Bruins",
            "Toronto Maple Leafs",
            "Toronto Maple Leafs at Boston Bruins",
            kickoff,
            "teamarr-event-401892795",
            "7010");
        var schedule = new[]
        {
            new ScheduledGame(
                "nhl",
                "TOR @ BOS",
                kickoff.UtcDateTime,
                new[] { "toronto maple leafs", "tor" },
                new[] { "boston bruins", "bos" },
                EventId: "401892795",
                Away: new ScheduledTeam("21", "Toronto Maple Leafs", "TOR"),
                Home: new ScheduledTeam("1", "Boston Bruins", "BOS"),
                State: "pre"),
        };

        var snapNull = GameIndex.Build([channel], [programme], [teamarrEvent], schedule, now, buildSequence: 1, classifications: null);
        var snapEmpty = GameIndex.Build([channel], [programme], [teamarrEvent], schedule, now, buildSequence: 1, classifications: new Dictionary<string, SportsChannelClassification>());

        Assert.Equal(JsonSerializer.Serialize(snapNull), JsonSerializer.Serialize(snapEmpty));

        // Also verify via GameIndex.RebuildAsync with null vs empty ISportsChannelLinkSource.
        var guide = new StubGuideSource([channel], [programme]);
        var teamarrSource = new StubTeamarrSource([teamarrEvent]);
        var clock = new FakeTimeProvider(now);
        using var leagueService = CreateLeagueService(clock);

        var idxNull = new GameIndex(leagueService, guide, teamarrSource, timeProvider: clock, channelLinkSource: null);
        var idxEmpty = new GameIndex(leagueService, guide, teamarrSource, timeProvider: clock, channelLinkSource: new EmptyLinkSource());

        var rebuiltNull = await idxNull.RebuildAsync(CancellationToken.None);
        var rebuiltEmpty = await idxEmpty.RebuildAsync(CancellationToken.None);

        Assert.NotNull(rebuiltNull);
        Assert.NotNull(rebuiltEmpty);
        Assert.Equal(JsonSerializer.Serialize(rebuiltNull), JsonSerializer.Serialize(rebuiltEmpty));
    }

    [Fact]
    public void Ranking_SixTiersWithFavouritesWithinTier_AndFinalZeroBasedIdx()
    {
        var now = new DateTime(2026, 12, 21, 19, 0, 0, DateTimeKind.Utc);
        var start = new DateTime(2026, 12, 21, 18, 0, 0, DateTimeKind.Utc);
        var end = start.AddHours(3);

        var channels = new[]
        {
            // Deliberately scrambled order and high/low numbers + favourites in lower tiers.
            new CatalogChannel(99, "ch-team-nonfav", "10", "Team A", "team", "BOS @ NYK", start, start.AddHours(4), Confirmed: false, Label: "FOX (KDFW)", TeamId: "2"),
            new CatalogChannel(98, "ch-team-fav", "50", "Team B Fav", "team", "BOS @ NYK", start, start.AddHours(4), Confirmed: false, Label: "CBS", TeamId: "18"),
            new CatalogChannel(97, "ch-bcast-nonfav", "11", "ESPN", "broadcast", "BOS @ NYK", start, start.AddHours(4), Confirmed: false),
            new CatalogChannel(96, "ch-bcast-fav", "51", "ESPN2 Fav", "broadcast", "BOS @ NYK", start, start.AddHours(4), Confirmed: false),
            new CatalogChannel(95, "ch-evt-unconf-nonfav", "12", "NBA 01", "event", "BOS @ NYK", start, start.AddHours(4), Confirmed: false),
            new CatalogChannel(94, "ch-evt-unconf-fav", "52", "NBA 02 Fav", "event", "BOS @ NYK", start, start.AddHours(4), Confirmed: false, Label: "Home Feed"),
            new CatalogChannel(93, "ch-evt-conf-nonfav", "13", "NBA 03", "event", "BOS @ NYK", start, start.AddHours(4), Confirmed: true),
            new CatalogChannel(92, "ch-evt-conf-fav", "53", "NBA 04 Fav", "event", "BOS @ NYK", start, start.AddHours(4), Confirmed: true, Label: "Away Feed"),
            new CatalogChannel(91, "ch-lin-local", "2", "Local CBS", "linear", "BOS @ NYK", start, end, Confirmed: true),
            new CatalogChannel(90, "ch-lin-nat", "20", "National TNT", "linear", "BOS @ NYK", start, end, Confirmed: true),
            new CatalogChannel(89, "ch-lin-fav", "60", "Fav Linear", "linear", "BOS @ NYK", start, end, Confirmed: true),
            new CatalogChannel(88, "ch-tmr-nonfav", "7001", "Teamarr 1", "teamarr", "BOS @ NYK", start, end, Confirmed: true),
            new CatalogChannel(87, "ch-tmr-fav", "7099", "Teamarr 2 Fav", "teamarr", "BOS @ NYK", start, end, Confirmed: true),
        };

        var game = MakeCatalogGame("espn:83001", "nba", start, "in", channels);
        var visible = channels.Select(c => c.Id).ToHashSet(StringComparer.Ordinal);
        var favorites = new HashSet<string>(StringComparer.Ordinal)
        {
            "ch-tmr-fav",
            "ch-lin-fav",
            "ch-evt-conf-fav",
            "ch-evt-unconf-fav",
            "ch-bcast-fav",
            "ch-team-fav",
        };
        var locals = new HashSet<string>(StringComparer.Ordinal) { "ch-lin-local" };

        var service = new SportsService(() => now);
        var snapshot = MakeSnapshot(now, new[] { game });
        var detail = service.PrepareGameDetail("tok", "vis", visible, snapshot, game, Array.Empty<FollowedTeamDto>(), favorites, locals, TimeZoneInfo.Utc, "UTC", now)
            .BuildPayload()
            .Response;

        var expectedOrder = new[]
        {
            ("ch-tmr-fav", "teamarr", true),
            ("ch-tmr-nonfav", "teamarr", true),
            ("ch-lin-fav", "linear", true),
            ("ch-lin-nat", "linear", true),
            ("ch-lin-local", "linear", true),
            ("ch-evt-conf-fav", "event", true),
            ("ch-evt-conf-nonfav", "event", true),
            ("ch-evt-unconf-fav", "event", false),
            ("ch-evt-unconf-nonfav", "event", false),
            ("ch-bcast-fav", "broadcast", false),
            ("ch-bcast-nonfav", "broadcast", false),
            ("ch-team-fav", "team", false),
            ("ch-team-nonfav", "team", false),
        };

        Assert.Equal(expectedOrder.Length, detail.Channels.Count);
        for (var i = 0; i < expectedOrder.Length; i++)
        {
            var actual = detail.Channels[i];
            Assert.Equal(i, actual.Idx);
            Assert.Equal(expectedOrder[i].Item1, actual.Id);
            Assert.Equal(expectedOrder[i].Item2, actual.Source);
            Assert.Equal(expectedOrder[i].Item3, actual.Confirmed);
        }

        Assert.Equal(13, detail.Game.ChannelCount);
        Assert.Equal(7, detail.Game.ConfirmedChannelCount);
        Assert.Equal("FOX (KDFW)", detail.Channels[^1].Label);
        Assert.Equal("2", detail.Channels[^1].TeamId);
        Assert.Equal("Away Feed", detail.Channels[5].Label);
        Assert.Null(detail.Channels[0].Label);
        Assert.Null(detail.Channels[0].TeamId);
    }

    [Fact]
    public void Excluded_RemovesGuideLinks_WhileTeamarrCannotBeOverridden()
    {
        var now = new DateTimeOffset(2026, 12, 21, 14, 0, 0, TimeSpan.Zero);
        var start = now.AddHours(2);
        var end = start.AddHours(3);

        var game = new ScheduledGame(
            "nfl",
            "BUF @ KC",
            start.UtcDateTime,
            new[] { "buffalo bills", "bills", "buf" },
            new[] { "kansas city chiefs", "chiefs", "kc" },
            EventId: "84001",
            Away: new ScheduledTeam("2", "Buffalo Bills", "BUF"),
            Home: new ScheduledTeam("12", "Kansas City Chiefs", "KC"),
            State: "pre");

        var linearCh = new GameGuideChannel("b1:488", "488", "[USA] ESPN", "USA SPORTS", "espn.us", null, 0);
        var teamarrCh = new GameGuideChannel("b1:7010", "7010", "NFL | BUF/KC", "Live Sports | NFL", "teamarr-event-84001", null, 1);

        var programmes = new[]
        {
            new GameGuideProgramme("b1:488", "NFL Football", "Buffalo Bills at Kansas City Chiefs", null, start, end),
            new GameGuideProgramme("b1:7010", "NFL | BUF/KC", null, null, start, end),
        };

        var classifications = new Dictionary<string, SportsChannelClassification>(StringComparer.Ordinal)
        {
            ["b1:488"] = new(SportsChannelKind.Excluded, Array.Empty<string>(), null, null, null, "override: excluded"),
            ["b1:7010"] = new(SportsChannelKind.Excluded, Array.Empty<string>(), null, null, null, "override: excluded"),
        };

        var snapshot = GameIndex.Build([linearCh, teamarrCh], programmes, [], [game], now, classifications: classifications);

        var linkedGame = Assert.Single(snapshot.Games);
        Assert.Equal("espn:84001", linkedGame.Id);
        // Linear channel was excluded (even though it had a matching guide programme); Teamarr channel stayed.
        var remaining = Assert.Single(linkedGame.Channels!);
        Assert.Equal("b1:7010", remaining.ChannelId);
        Assert.Equal("teamarr", remaining.Source);
    }

    [Fact]
    public void BroadcastLinking_WithTestNetworkTableEntry_LinksWithoutGuideData_AndYieldsToLinear()
    {
        var now = new DateTimeOffset(2026, 12, 21, 14, 0, 0, TimeSpan.Zero);
        var start = now.AddHours(2);
        var linearEnd = start.AddHours(2.5);

        var game = new ScheduledGame(
            "nba",
            "LAL @ BOS",
            start.UtcDateTime,
            new[] { "los angeles lakers", "lakers", "lal" },
            new[] { "boston celtics", "celtics", "bos" },
            EventId: "85001",
            Away: new ScheduledTeam("13", "Los Angeles Lakers", "LAL"),
            Home: new ScheduledTeam("2", "Boston Celtics", "BOS"),
            State: "pre",
            Broadcasts: new[] { new ScheduledBroadcast("national", new[] { "ESPN", "ABC" }) });

        var espnNoGuide = new GameGuideChannel("b1:488", "488", "[USA] ESPN", "USA SPORTS", null, null, 0);
        var espnWithGuide = new GameGuideChannel("b1:489", "489", "[USA] ESPN WEST", "USA SPORTS", null, null, 1);
        var guideProgrammes = new[]
        {
            new GameGuideProgramme("b1:489", "NBA Basketball", "Los Angeles Lakers at Boston Celtics", null, start, linearEnd),
        };

        var classifications = new Dictionary<string, SportsChannelClassification>(StringComparer.Ordinal)
        {
            ["b1:488"] = new(SportsChannelKind.Network, Array.Empty<string>(), null, "espn", null, "network"),
            ["b1:489"] = new(SportsChannelKind.Network, Array.Empty<string>(), null, "espn", null, "network"),
        };

        var testNetworkTable = new[]
        {
            new SportsNetworkDefinition("espn", "ESPN", Array.Empty<string>(), new[] { "espn" }, new[] { "ESPN" }),
        };

        var snapshot = GameIndex.Build(
            [espnNoGuide, espnWithGuide],
            guideProgrammes,
            [],
            [game],
            now,
            classifications: classifications,
            networkDefinitions: testNetworkTable);

        var linked = Assert.Single(snapshot.Games);
        Assert.Equal("espn:85001", linked.Id);
        Assert.Equal(linearEnd, linked.EndUtc); // derived from linear only, not broadcast's 4h window
        Assert.Equal(2, linked.Channels!.Count);

        // Linear ranks ahead of broadcast.
        var lin = linked.Channels[0];
        Assert.Equal("b1:489", lin.ChannelId);
        Assert.Equal("linear", lin.Source);
        Assert.True(lin.Confirmed);
        Assert.Equal(linearEnd, lin.AirEndUtc);

        var bcast = linked.Channels[1];
        Assert.Equal("b1:488", bcast.ChannelId);
        Assert.Equal("broadcast", bcast.Source);
        Assert.False(bcast.Confirmed);
        Assert.Equal(start, bcast.AirStartUtc);
        Assert.Equal(start.AddHours(4), bcast.AirEndUtc);
    }

    [Fact]
    public void AvailabilityHorizon_TiedToGameIndexWindowAhead_Games24To72HoursOutReadPending()
    {
        Assert.Equal(GameIndex.WindowAheadHours, ScheduleCatalog.DefaultChannelMatchHorizonHours);
        Assert.Equal(24, ScheduleCatalog.DefaultChannelMatchHorizonHours);

        var now = new DateTime(2026, 12, 21, 14, 0, 0, DateTimeKind.Utc);
        var within24h = MakeCatalogGame("espn:86001", "nba", now.AddHours(12), "pre", Array.Empty<CatalogChannel>());
        var between24And72h = MakeCatalogGame("espn:86002", "nba", now.AddHours(36), "pre", Array.Empty<CatalogChannel>());

        Assert.Equal("none", ScheduleCatalog.GetAvailability(within24h, 0, now, ScheduleCatalog.DefaultChannelMatchHorizonHours));
        Assert.Equal("pending", ScheduleCatalog.GetAvailability(between24And72h, 0, now, ScheduleCatalog.DefaultChannelMatchHorizonHours));
        Assert.Equal("available", ScheduleCatalog.GetAvailability(between24And72h, 1, now, ScheduleCatalog.DefaultChannelMatchHorizonHours));
    }

    [Fact]
    public void Fixture20261221_ExpectedMatchupRowsLink_AndNonExpectedMatchupRowsLinkToNothing()
    {
        var catalog = EspnTeamFixtureLoader.LoadCatalog();
        var (nowUtc, rawEspnGames, _) = EspnTeamFixtureLoader.LoadScheduleFixture(catalog);

        // Strip "espn:" prefix from gateway schedule DTO ids so GameIndex sees raw ESPN event ids.
        var schedule = rawEspnGames
            .Select(g => g with
            {
                EventId = g.EventId is not null && g.EventId.StartsWith("espn:", StringComparison.OrdinalIgnoreCase)
                    ? g.EventId["espn:".Length..]
                    : g.EventId,
            })
            .ToList();

        var lineup = JsonSerializer.Deserialize<List<LineupRow>>(
            File.ReadAllText(Path.Combine(LineupFixturesDir, "lineup.json")),
            JsonOptions)!;
        var truth = JsonSerializer.Deserialize<List<GroundTruthRow>>(
            File.ReadAllText(Path.Combine(LineupFixturesDir, "ground-truth.json")),
            JsonOptions)!;
        Assert.Equal(lineup.Count, truth.Count);

        var guideChannels = new List<GameGuideChannel>(lineup.Count);
        var classifications = new Dictionary<string, SportsChannelClassification>(StringComparer.Ordinal);
        var channelIdByIndex = new string[lineup.Count];

        for (var i = 0; i < lineup.Count; i++)
        {
            var row = lineup[i];
            var channelId = $"b1:{i}";
            channelIdByIndex[i] = channelId;

            var guideChannel = new GameGuideChannel(
                channelId,
                row.Number.ToString("0.###", CultureInfo.InvariantCulture),
                row.Name,
                row.Group,
                row.TvgId,
                null,
                i);
            guideChannels.Add(guideChannel);

            // Classify non-Teamarr channels with SportsChannelClassifier.
            var classified = SportsChannelClassifier.Classify(row.Name, row.Group, catalog);
            if (classified.Kind != SportsChannelKind.None)
            {
                classifications[channelId] = classified;
            }
        }

        var snapshot = GameIndex.Build(
            guideChannels,
            Array.Empty<GameGuideProgramme>(),
            Array.Empty<TeamarrEventChannel>(),
            schedule,
            new DateTimeOffset(DateTime.SpecifyKind(nowUtc, DateTimeKind.Utc)),
            classifications: classifications);

        var eventLinksByChannelId = new Dictionary<string, List<(ChannelGame Game, ChannelGameChannel Channel)>>(StringComparer.Ordinal);
        foreach (var game in snapshot.Games)
        {
            if (game.Channels is null)
            {
                continue;
            }

            foreach (var ch in game.Channels)
            {
                if (!string.Equals(ch.Source, "event", StringComparison.Ordinal))
                {
                    continue;
                }

                if (!eventLinksByChannelId.TryGetValue(ch.ChannelId, out var list))
                {
                    list = new List<(ChannelGame, ChannelGameChannel)>();
                    eventLinksByChannelId[ch.ChannelId] = list;
                }

                list.Add((game, ch));
            }
        }

        // The four ground-truth rows with linkExpected: true (numbers 1116, 1791, 1879, 1880) link to their game.
        int[] expectedLinkedNumbers = { 1116, 1791, 1879, 1880 };
        foreach (var num in expectedLinkedNumbers)
        {
            var idx = truth.FindIndex(t => Math.Abs(t.Number - num) < 0.001);
            Assert.True(idx >= 0, $"Missing ground-truth row for channel #{num}");
            var truthRow = truth[idx];
            Assert.True(truthRow.LinkExpected, $"Expected row {num} to have linkExpected=true");

            var channelId = channelIdByIndex[idx];
            Assert.True(
                eventLinksByChannelId.TryGetValue(channelId, out var links) && links.Count == 1,
                $"Expected matchup channel #{num} ({truthRow.Name}) to link to exactly 1 game, got {links?.Count ?? 0}");
            Assert.StartsWith("espn:", links![0].Game.Id, StringComparison.Ordinal);
        }

        // Every ground-truth matchup row with linkExpected: false links to nothing.
        var falseMatchupCount = 0;
        for (var i = 0; i < truth.Count; i++)
        {
            var row = truth[i];
            if (!string.Equals(row.Kind, "matchup", StringComparison.Ordinal) || row.LinkExpected != false)
            {
                continue;
            }

            falseMatchupCount++;
            var channelId = channelIdByIndex[i];
            Assert.False(
                eventLinksByChannelId.ContainsKey(channelId),
                $"Expected matchup channel #{row.Number} ({row.Name}) with linkExpected=false to link to nothing");
        }

        Assert.True(falseMatchupCount > 0);
    }

    private static CatalogGame MakeCatalogGame(
        string id,
        string league,
        DateTime startUtc,
        string state,
        IReadOnlyList<CatalogChannel> channels)
        => new(
            Id: id,
            Aliases: Array.Empty<string>(),
            Sport: Leagues.SportOf(league),
            League: league,
            LeagueName: Leagues.DisplayName(league),
            Kind: "matchup",
            Title: "BOS @ NYK",
            Away: new CatalogTeam("2", "Boston Celtics", "BOS"),
            Home: new CatalogTeam("18", "New York Knicks", "NYK"),
            StartUtc: startUtc,
            EndUtc: null,
            State: state,
            Detail: null,
            Network: null,
            Broadcasts: Array.Empty<ScheduledBroadcast>(),
            Venue: null,
            Odds: null,
            OddsAsOfUtc: null,
            Channels: channels);

    private static ScheduleCatalogSnapshot MakeSnapshot(DateTime nowUtc, IReadOnlyList<CatalogGame> games)
        => new(
            generation: 1,
            builtUtc: nowUtc,
            guideGeneration: 1,
            sourceToken: "tok",
            minEtDate: new DateOnly(2026, 12, 20),
            maxEtDate: new DateOnly(2026, 12, 28),
            channelMatchHorizonHours: ScheduleCatalog.DefaultChannelMatchHorizonHours,
            enrichmentStatus: "on",
            espnAsOfUtc: nowUtc,
            espnAsOfByLeagueDay: new Dictionary<(string LeagueId, DateOnly Date), DateTime>(),
            games: games);

    private static LeagueScheduleService CreateLeagueService(TimeProvider clock)
        => new(
            new StaticHttpClientFactory("""{"events":[]}"""),
            NullLogger<LeagueScheduleService>.Instance,
            scoreboardBaseUrl: "http://espn.test",
            timeProvider: clock);

    private sealed record LineupRow(double Number, string TvgId, string Group, string Name);

    private sealed class EmptyLinkSource : ISportsChannelLinkSource
    {
        public IReadOnlyDictionary<string, SportsChannelClassification> GetClassifications()
            => new Dictionary<string, SportsChannelClassification>();
    }

    private sealed class StubGuideSource : IGameGuideSource
    {
        private readonly IReadOnlyList<GameGuideChannel> _channels;
        private readonly IReadOnlyList<GameGuideProgramme> _programmes;

        public StubGuideSource(IReadOnlyList<GameGuideChannel> channels, IReadOnlyList<GameGuideProgramme> programmes)
        {
            _channels = channels;
            _programmes = programmes;
        }

        public IReadOnlyList<GameGuideChannel> GetChannels() => _channels;

        public IReadOnlyList<GameGuideProgramme> GetProgrammes(DateTimeOffset fromUtc, DateTimeOffset toUtc) => _programmes;
    }

    private sealed class StubTeamarrSource : ITeamarrEventChannelSource
    {
        private readonly IReadOnlyList<TeamarrEventChannel> _events;

        public StubTeamarrSource(IReadOnlyList<TeamarrEventChannel> events) => _events = events;

        public IReadOnlyList<TeamarrEventChannel> GetEventChannels() => _events;
    }

    private sealed class StaticHttpClientFactory : IHttpClientFactory
    {
        private readonly StaticHandler _handler;

        public StaticHttpClientFactory(string json) => _handler = new StaticHandler(json);

        public HttpClient CreateClient(string name) => new(_handler, disposeHandler: false);

        private sealed class StaticHandler : HttpMessageHandler
        {
            private readonly string _json;

            public StaticHandler(string json) => _json = json;

            protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
                => Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent(_json, Encoding.UTF8, "application/json"),
                });
        }
    }

    private sealed class FakeTimeProvider : TimeProvider
    {
        private readonly DateTimeOffset _utcNow;

        public FakeTimeProvider(DateTimeOffset utcNow) => _utcNow = utcNow;

        public override DateTimeOffset GetUtcNow() => _utcNow;
    }
}
