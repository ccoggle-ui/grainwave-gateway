// SPDX-License-Identifier: AGPL-3.0-or-later
// Ported from JellyLive (owner-authored, relicensed by the author).
//
// Source file: Jellyfin.Plugin.WLiveTv.Tests\GameIndexTests.cs
// GameSourceChannel/GameProgramme became GameGuideChannel/GameGuideProgramme, GameEntry became
// ChannelGame and GameTeam(Abbr) became the ChannelGame AwayTeam/HomeTeam display names, so
// assertions on abbreviations read as team display names here.
//
// Omitted, Jellyfin-only (they assert the Jellyfin library query layer, tuner M3U group reader and
// hosted start-up, none of which the gateway has):
//   - RebuildAsync_TimeSlicedLargeChannelCount_CapturesBoundaryProgrammesWithoutDuplicates
//       (SliceLibraryProxy/ChannelIndex/DtoOptions: the gateway reads the guide cache, not
//        InternalItemsQuery, so there is no slicing layer to assert)
//   - RebuildAsync_ColdStartupWithoutChannelSnapshot_BuildsGamesAndSkipsDuplicateSnapshotRebuild
//       (ChannelIndex.GetSnapshotAsync, GameIndex.Start() and the Built event: the gateway's
//        rebuild loop is GameIndexHostedService over the guide cache)
// Both are replaced by RebuildAsync_WithEspnOutage_StillBuildsTheIndexFromTheGuide.
//
// Added for the gateway seams: the live Dispatcharr/Teamarr/ESPN capture (todo 27) is replayed
// through GameIndex.Build to prove Teamarr event channels, Teamarr-less event channels and linear
// airings all land on one game, and GetGames window slicing.

using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Net.Http;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using Grainwave.Sports;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace Grainwave.Sports.Tests;

/// <summary>
/// GameIndex tests. The real-data tests read the committed fixtures: <c>Fixtures/sports-*.json</c>
/// (Jellyfin capture: channels + guide programmes) and <c>Fixtures/espn-*.json</c> (trimmed ESPN
/// scoreboards), plus the todo 27 live capture under <c>Fixtures/live/20261203</c> (Dispatcharr
/// channels and grid, Teamarr managed channels, ESPN scoreboards). Synthetic cases are built in
/// memory and mirror documented cases (NO EVENT / NO GAME TODAY placeholders, Teamarr event
/// channels, RedZone).
/// </summary>
public sealed class GameIndexTests
{
    private static readonly string FixturesDir = Path.Combine(AppContext.BaseDirectory, "Fixtures");
    private static readonly string LiveFixturesDir = Path.Combine(FixturesDir, "live", "20261203");

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNameCaseInsensitive = true,
        NumberHandling = JsonNumberHandling.AllowReadingFromString,
    };

    [Fact]
    public void RealFixture_MergesEverySimulcastOfTheSameCollegeGame()
    {
        var fixture = LoadSportsFixture();
        var channels = ToGuideChannels(fixture.Channels);
        var programmes = ToProgrammes(fixture.Programmes);
        var schedule = LoadSchedule(FixturesDir);

        var snapshot = GameIndex.Build(channels, programmes, [], schedule, fixture.CapturedUtc);

        // ESPN fixture: Florida at Florida State, 401856759, 2026-11-27T20:30Z.
        // 188 ABC affiliates carry it in the captured guide; all must fold into one game entry.
        var game = Assert.Single(snapshot.Games, g => g.Id == "espn:401856759");
        Assert.Equal("college-football", game.League);
        Assert.Contains(game.Channels!, c => c.Number == "55"); // ABC 2 WSB, Atlanta
        Assert.True(game.Channels!.Count >= 50, $"expected the simulcast fleet, got {game.Channels.Count} channels");
        Assert.All(game.Channels, c => Assert.Equal("linear", c.Source));

        var sides = new[] { game.AwayTeam, game.HomeTeam };
        Assert.Contains(sides, s => s is not null && s.Contains("Florida", StringComparison.OrdinalIgnoreCase));
        Assert.Contains(sides, s => s is not null && s.Contains("Florida State", StringComparison.OrdinalIgnoreCase));
        Assert.True(game.EndUtc > game.StartUtc);
    }

    [Fact]
    public void TeamarrChannelAndTwoLinearAffiliates_ProduceOneGameWithThreeChannels()
    {
        var fixture = LoadSportsFixture();
        var schedule = LoadSchedule(FixturesDir)
            .Where(g => g.LeagueId == "nhl")
            .ToList();
        var game = Assert.Single(schedule, g => g.EventId == "401892795"); // TOR @ BOS, 18:00Z

        var channels = new List<GameGuideChannel>
        {
            new("ch-teamarr", "7010", "NHL | TOR/BOS", "Live Sports | NHL", "teamarr-event-401892795", null, 0),
            new("ch-espn", "488", "[USA] ESPN", "USA SPORTS", "espn.us", null, 1),
            new("ch-espn2", "601", "[USA] ESPN2", "USA SPORTS", "espn2.us", null, 2),
        };

        // Synthetic Teamarr programme (the test server had imported the 7000 channels but their EPG
        // had not arrived when the fixture was captured): the game lives in the channel name, as
        // documented.
        var programmes = new List<GameGuideProgramme>
        {
            new("ch-teamarr", "NHL | TOR/BOS", null, null, At(game.StartUtc), At(game.StartUtc.AddHours(3))),

            // Linear affiliate 1: generic name, matchup in the sub-title.
            new("ch-espn", "NHL Hockey", "Toronto Maple Leafs at Boston Bruins", null, At(game.StartUtc), At(game.StartUtc.AddHours(3))),

            // Linear affiliate 2: matchup in the title, no sub-title.
            new("ch-espn2", "Toronto Maple Leafs at Boston Bruins", null, "NHL Hockey", At(game.StartUtc), At(game.StartUtc.AddHours(3))),
        };

        var snapshot = GameIndex.Build(channels, programmes, [], schedule, fixture.CapturedUtc);

        var merged = Assert.Single(snapshot.Games, g => g.Id == "espn:401892795");
        Assert.Equal(3, merged.Channels!.Count);
        Assert.Equal("teamarr", merged.Channels[0].Source);
        Assert.Equal(new[] { "linear", "linear" }, merged.Channels.Skip(1).Select(c => c.Source));
        Assert.Contains("Toronto Maple Leafs", merged.AwayTeam, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("Boston Bruins", merged.HomeTeam, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void PlaceholderTeamarrChannels_NoEventAndNoGameToday_AreExcluded()
    {
        var now = new DateTimeOffset(2026, 11, 27, 14, 0, 0, TimeSpan.Zero);
        var channels = new List<GameGuideChannel>
        {
            new("ch-1", "7001", "NFL | NO EVENT", "Live Sports | NFL", "teamarr-event-1", null, 0),
            new("ch-2", "7002", "NBA | NO GAME TODAY", "Live Sports | NBA", "teamarr-event-2", null, 1),
        };
        var programmes = new List<GameGuideProgramme>
        {
            new("ch-1", "NO EVENT STREAMING NOW", null, null, now, now.AddHours(4)),
            new("ch-2", "NO GAME TODAY", null, null, now, now.AddHours(4)),
        };

        var snapshot = GameIndex.Build(channels, programmes, [], [], now);

        Assert.Empty(snapshot.Games);
    }

    [Fact]
    public void SameSchoolsInDifferentSports_HoursApart_StaySeparate()
    {
        var now = new DateTimeOffset(2026, 11, 27, 14, 0, 0, TimeSpan.Zero);
        var football = now.AddHours(2);
        var basketball = now.AddHours(8);

        var schedule = new List<ScheduledGame>
        {
            new("college-football", "FLA @ FSU", football.UtcDateTime, ["florida"], ["florida state"], "9001"),
            new("mens-college-basketball", "FLA @ FSU", basketball.UtcDateTime, ["florida"], ["florida state"], "9002"),
        };

        var channel = new GameGuideChannel("ch-espn", "488", "[USA] ESPN", "USA SPORTS", "espn.us", null, 0);
        var programmes = new List<GameGuideProgramme>
        {
            new("ch-espn", "College Football : Florida at Florida State", null, null, football, football.AddHours(3)),
            new("ch-espn", "College Basketball : Florida at Florida State", null, null, basketball, basketball.AddHours(3)),
        };

        var snapshot = GameIndex.Build([channel], programmes, [], schedule, now);

        Assert.Equal(new[] { "espn:9001", "espn:9002" }, snapshot.Games.Select(g => g.Id));
        Assert.All(snapshot.Games, g => Assert.Single(g.Channels!));
    }

    [Fact]
    public void NflRedZone_IsNotAGame()
    {
        var now = new DateTimeOffset(2026, 11, 27, 14, 0, 0, TimeSpan.Zero);
        var kickoff = now.AddHours(3);
        var schedule = LoadSchedule(FixturesDir).Where(g => g.LeagueId == "nfl").ToList();
        Assert.NotEmpty(schedule);

        var redZone = new GameGuideChannel("ch-redzone", "1078", "NFL REDZONE SUNDAY", "USA | NFL Backup", null, null, 0);
        var programmes = new List<GameGuideProgramme>
        {
            new("ch-redzone", "NFL RedZone", null, null, kickoff, kickoff.AddHours(7)),
        };

        var snapshot = GameIndex.Build([redZone], programmes, [], schedule, now);

        Assert.DoesNotContain(snapshot.Games, g => g.Channels!.Any(c => c.Number == "1078"));
        Assert.Empty(snapshot.Games);
    }

    [Fact]
    public void LinearNonGameProgramme_OnChannelWithLeagueInName_IsNotAGame()
    {
        var now = new DateTimeOffset(2026, 11, 27, 23, 0, 0, TimeSpan.Zero);
        var schedule = LoadSchedule(FixturesDir).Where(g => g.LeagueId == "nfl").ToList();
        Assert.NotEmpty(schedule);

        var channel = new GameGuideChannel(
            "ch-nfl-teams",
            "1110",
            "NFL Teams: CBS Falcons (WUPA) Atlanta GA",
            "USA | NFL Teams",
            null,
            null,
            0);
        var programmes = new List<GameGuideProgramme>
        {
            new(
                "ch-nfl-teams",
                "First Alert Weather Extra - Winter Forecast",
                null,
                "First Alert Weather Extra - Winter Forecast",
                now.AddMinutes(30),
                now.AddMinutes(60)),
        };

        var snapshot = GameIndex.Build([channel], programmes, [], schedule, now);

        Assert.Empty(snapshot.Games);
    }

    [Fact]
    public void LinearRealGame_OnChannelWithLeagueInName_StillMatchesViaEspnOrProgrammeTitle()
    {
        var now = new DateTimeOffset(2026, 11, 27, 14, 0, 0, TimeSpan.Zero);
        var nflSchedule = new List<ScheduledGame>
        {
            new("nfl", "CHI @ DET", now.AddHours(6).UtcDateTime, ["chicago bears", "bears"], ["detroit lions", "lions"], "77001"),
        };

        var channel = new GameGuideChannel(
            "ch-nfl-teams",
            "1110",
            "NFL Teams: CBS Falcons (WUPA) Atlanta GA",
            "USA | NFL Teams",
            null,
            null,
            0);
        var programmes = new List<GameGuideProgramme>
        {
            new(
                "ch-nfl-teams",
                "First Alert Weather Extra - Winter Forecast",
                null,
                "First Alert Weather Extra - Winter Forecast",
                now.AddMinutes(30),
                now.AddMinutes(60)),
            new("ch-nfl-teams", "NFL: Bears vs. Packers", null, null, now.AddHours(2), now.AddHours(5)),
            new("ch-nfl-teams", "Chicago Bears at Detroit Lions", null, null, now.AddHours(6), now.AddHours(9)),
        };

        var snapshot = GameIndex.Build([channel], programmes, [], nflSchedule, now);

        Assert.Equal(2, snapshot.Games.Count);
        Assert.DoesNotContain(snapshot.Games, g => g.Title.Contains("Weather", StringComparison.OrdinalIgnoreCase));
        Assert.Contains(snapshot.Games, g => g.Title == "NFL: Bears vs. Packers" && g.League == "nfl");
        Assert.Contains(snapshot.Games, g => g.Id == "espn:77001" && g.League == "nfl");
    }

    [Fact]
    public void LinearInfomercialWithDashAndCanInOverview_IsNotAGame()
    {
        var now = new DateTimeOffset(2026, 11, 28, 9, 0, 0, TimeSpan.Zero);
        var wdiv = new GameGuideChannel("ch-wdiv", "1974", "NBC Detroit (WDIV)", "USA NBC LOCALS", null, null, 0);
        var wdsu = new GameGuideChannel("ch-wdsu", "1969", "NBC New Orleans (WDSU)", "USA NBC LOCALS", null, null, 1);
        var other = new GameGuideChannel("ch-travel", "200", "Travel Channel", "USA GENERAL", null, null, 2);

        const string overview = "Superthotics is the first genuinely personalized orthotic available without a doctors visit that can instantly relieve pain in the feet, ankles, knees, hips, and back.";
        var programmes = new List<GameGuideProgramme>
        {
            new("ch-wdiv", "Superthotics - Relieve Pain with Every Step", null, overview, now.AddMinutes(30), now.AddMinutes(60)),
            new("ch-wdsu", "Superthotics - Relieve Pain with Every Step", null, overview, now.AddHours(2), now.AddHours(2.5)),
            new("ch-travel", "Paris - New York", null, "Watch how you can fly between Paris and New York.", now.AddHours(1), now.AddHours(2)),
        };

        var snapshot = GameIndex.Build([wdiv, wdsu, other], programmes, [], [], now);

        Assert.Empty(snapshot.Games);
    }

    [Fact]
    public void LinearRealSoonGames_MatchExpectedLeaguesAndTitles()
    {
        var now = new DateTimeOffset(2026, 11, 28, 9, 0, 0, TimeSpan.Zero);
        var ch1 = new GameGuideChannel("ch-cbs", "1135", "CBS", "USA CBS LOCALS", null, null, 0);
        var ch2 = new GameGuideChannel("ch-nfl01", "2099", "NFL 01", "USA | NFL Teams", null, null, 1);
        var ch3 = new GameGuideChannel("ch-nesn", "633", "NESN", "USA SPORTS", null, null, 2);
        var ch4 = new GameGuideChannel("ch-mls03", "1251", "MLS 03", "USA | MLS", null, null, 3);
        var ch5 = new GameGuideChannel("ch-deportes", "489", "ESPN Deportes", "USA SPORTS", null, null, 4);

        var programmes = new List<GameGuideProgramme>
        {
            new("ch-cbs", "NFL Football : Kansas City Chiefs at Buffalo Bills", null, null, now.AddHours(2), now.AddHours(5)),
            new("ch-nfl01", "[NFL 01] Denver Broncos @ Pittsburgh Steelers 3:00 PM ET Nov 27", null, null, now.AddHours(1), now.AddHours(4)),
            new("ch-nesn", "NHL Hockey / Toronto Maple Leafs at Boston Bruins", null, null, now.AddHours(1), now.AddHours(4)),
            new("ch-mls03", "MLS 03 | Nashville SC vs. FC Cincinnati (English) @ 22 Nov 05:10 PM ET", null, null, now.AddHours(2), now.AddHours(4)),
            new("ch-deportes", "F\u00fatbol LaLiga / Real Betis vs. Rayo Vallecano", null, null, now.AddHours(4), now.AddHours(6)),
        };

        var snapshot = GameIndex.Build([ch1, ch2, ch3, ch4, ch5], programmes, [], [], now);

        Assert.Equal(5, snapshot.Games.Count);
        Assert.Contains(snapshot.Games, g => g.League == "nfl" && g.Title.Contains("Kansas City Chiefs", StringComparison.Ordinal));
        Assert.Contains(snapshot.Games, g => g.League == "nfl" && g.Title.Contains("Denver Broncos", StringComparison.Ordinal));
        Assert.Contains(snapshot.Games, g => g.League == "nhl" && g.Title.Contains("Toronto Maple Leafs", StringComparison.Ordinal));
        Assert.Contains(snapshot.Games, g => g.League == "mls" && g.Title.Contains("Nashville SC", StringComparison.Ordinal));
        Assert.Contains(snapshot.Games, g => g.League == "laliga" && g.Title.Contains("Real Betis", StringComparison.Ordinal));
    }

    [Fact]
    public void EspnOutage_StillYieldsTeamarrGames()
    {
        var now = new DateTimeOffset(2026, 11, 27, 14, 0, 0, TimeSpan.Zero);
        var channel = new GameGuideChannel("ch-teamarr", "7010", "NHL | TOR/BOS", "Live Sports | NHL", "teamarr-event-401892795", null, 0);
        var programmes = new List<GameGuideProgramme>
        {
            new("ch-teamarr", "NHL | TOR/BOS", null, null, now.AddHours(4), now.AddHours(7)),
        };

        var snapshot = GameIndex.Build([channel], programmes, [], [], now);

        var game = Assert.Single(snapshot.Games);
        Assert.Equal("teamarr", game.Channels![0].Source);
        Assert.Equal("nhl", game.League);
        Assert.Equal("TOR", game.AwayTeam);
        Assert.Equal("BOS", game.HomeTeam);
    }

    [Fact]
    public void LargeGuide_BuildsUnderTwoSeconds()
    {
        var now = new DateTimeOffset(2026, 11, 27, 14, 0, 0, TimeSpan.Zero);
        const int channelCount = 2549;
        var channels = new List<GameGuideChannel>(channelCount);
        var programmes = new List<GameGuideProgramme>(channelCount * 4);
        var schedule = new List<ScheduledGame>();
        for (var i = 0; i < 500; i++)
        {
            var away = $"away{i}";
            var home = $"home{i}";
            schedule.Add(new ScheduledGame(
                "college-football",
                $"{away} @ {home}",
                now.AddHours(i % 24).UtcDateTime,
                [away],
                [home],
                $"900{i}"));
        }

        for (var i = 0; i < channelCount; i++)
        {
            var id = $"ch-{i}";
            channels.Add(new GameGuideChannel(id, (1000 + i).ToString(CultureInfo.InvariantCulture), $"Channel {i}", "Locals", null, null, i));

            // Non-sports filler plus programmes that parse but do not match the schedule, like a
            // real guide's news and talk shows.
            programmes.Add(new GameGuideProgramme(id, "Morning News at 7", null, null, now, now.AddHours(1)));
            programmes.Add(new GameGuideProgramme(id, "Godzilla vs. Kong", null, null, now.AddHours(1), now.AddHours(3)));

            if (i % 10 == 0)
            {
                var game = schedule[(i / 10) % schedule.Count];
                programmes.Add(new GameGuideProgramme(id, "College Football", $"{game.AwayNames.First()} at {game.HomeNames.First()}", null, At(game.StartUtc), At(game.StartUtc.AddHours(3))));
            }

            programmes.Add(new GameGuideProgramme(id, "Late Show", null, null, now.AddHours(5), now.AddHours(6)));
        }

        // Warm the static sport tables and the first JIT pass.
        _ = GameIndex.Build(channels, programmes, [], schedule, now);

        var stopwatch = Stopwatch.StartNew();
        var snapshot = GameIndex.Build(channels, programmes, [], schedule, now);
        stopwatch.Stop();

        Assert.NotEmpty(snapshot.Games);
        Assert.True(
            stopwatch.ElapsedMilliseconds < 2000,
            $"2,549-channel build took {stopwatch.ElapsedMilliseconds} ms");
    }

    [Fact]
    public void Leagues_HaveEspnSoccerPresetsAndGroupSuffixMap()
    {
        Assert.Contains(Leagues.All, l => l.Id == "la-liga" && l.SportPath == "soccer/esp.1");
        Assert.Contains(Leagues.All, l => l.Id == "bundesliga" && l.SportPath == "soccer/ger.1");
        Assert.Contains(Leagues.All, l => l.Id == "serie-a" && l.SportPath == "soccer/ita.1");
        Assert.Contains(Leagues.All, l => l.Id == "ligue-1" && l.SportPath == "soccer/fra.1");
        Assert.Contains(Leagues.All, l => l.Id == "champions-league" && l.SportPath == "soccer/uefa.champions");

        Assert.Equal("nhl", Leagues.FromGroupSuffix("NHL")?.Id);
        Assert.Equal("college-football", Leagues.FromGroupSuffix("NCAAF")?.Id);
        Assert.Equal("mens-college-basketball", Leagues.FromGroupSuffix("NCAAM")?.Id);
        Assert.Equal("la-liga", Leagues.FromGroupSuffix("La Liga")?.Id);
        Assert.Null(Leagues.FromGroupSuffix("UFC"));
    }

    [Fact]
    public async Task EspnOutage_LogsOneWarningPerLeague_AndDoesNotThrow()
    {
        var logger = new ListLogger<LeagueScheduleService>();
        using var service = new LeagueScheduleService(
            new StubHttpClientFactory(),
            logger,
            scoreboardBaseUrl: "http://127.0.0.1:9");

        var games = await service.GetGamesAsync(
            Leagues.Resolve(["nhl"]),
            new DateTime(2026, 11, 27, 0, 0, 0, DateTimeKind.Utc),
            new DateTime(2026, 11, 28, 0, 0, 0, DateTimeKind.Utc),
            CancellationToken.None,
            failIfAnyMissing: false);

        Assert.NotNull(games);
        Assert.Empty(games!);
        var warnings = logger.Entries.Where(e => e.Level == LogLevel.Warning).ToList();
        Assert.Single(warnings);
        Assert.Contains("NHL", warnings[0].Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task EspnOutage_FailIfAnyMissingStillReturnsNull()
    {
        using var service = new LeagueScheduleService(
            new StubHttpClientFactory(),
            NullLogger<LeagueScheduleService>.Instance,
            scoreboardBaseUrl: "http://127.0.0.1:9");

        var games = await service.GetGamesAsync(
            Leagues.Resolve(["nhl"]),
            new DateTime(2026, 11, 27, 0, 0, 0, DateTimeKind.Utc),
            new DateTime(2026, 11, 28, 0, 0, 0, DateTimeKind.Utc),
            CancellationToken.None,
            failIfAnyMissing: true);

        Assert.Null(games);
    }

    [Fact]
    public void TeamarrEventChannelWithoutGuideProgramme_IsStillListedFromTeamarrMetadata()
    {
        var now = new DateTimeOffset(2026, 11, 27, 14, 0, 0, TimeSpan.Zero);
        var kickoff = now.AddHours(3);
        var channel = new GameGuideChannel("ch-teamarr", "7123", "NCAAM | STAN/TA&M", null, "teamarr-event-401920811", null, 0);
        var teamarrEvent = new TeamarrEventChannel(
            "ch-teamarr",
            "401920811",
            "mens-college-basketball",
            "basketball",
            "Texas A&M Aggies",
            "Stanford Cardinal",
            "Stanford Cardinal at Texas A&M Aggies",
            kickoff,
            "teamarr-event-401920811",
            "7123");

        var snapshot = GameIndex.Build([channel], [], [teamarrEvent], [], now);

        var game = Assert.Single(snapshot.Games);
        Assert.Equal("espn:401920811", game.Id);
        Assert.Equal("mens-college-basketball", game.League);
        Assert.Equal("Stanford Cardinal", game.AwayTeam);
        Assert.Equal("Texas A&M Aggies", game.HomeTeam);
        Assert.Equal(kickoff, game.StartUtc);
        var merged = Assert.Single(game.Channels!);
        Assert.Equal("teamarr", merged.Source);
        Assert.Equal(kickoff, merged.AirStartUtc);
        Assert.Equal("7123", merged.Number);
    }

    [Fact]
    public void LiveFixture_WithTeamarr_TeamarrAndLinearChannelsShareOneGame()
    {
        var fixture = LoadLiveFixture();

        var snapshot = GameIndex.Build(
            fixture.Channels,
            fixture.Programmes,
            fixture.TeamarrEvents,
            fixture.Schedule,
            fixture.CapturedUtc);

        // Stanford at Texas A&M, 2026-12-03T02:15Z: Teamarr's event channel 7139 and the ESPNU
        // linear airing are one game.
        var game = Assert.Single(snapshot.Games, g => g.Id == "espn:401920811");
        Assert.Equal("mens-college-basketball", game.League);
        Assert.Contains(game.Channels!, c => c.Source == "teamarr");
        Assert.Contains(game.Channels!, c => c.Source == "linear");
        Assert.Contains(game.Channels!, c => c.Number == "7139");
        Assert.Contains(game.Channels!, c => c.Number == "602");

        // Teamarr event channels sort first.
        Assert.Equal("teamarr", game.Channels![0].Source);
        Assert.Equal(
            game.Channels.Count,
            game.Channels.DistinctBy(c => c.ChannelId).Count());
    }

    [Fact]
    public void LiveFixture_WithoutTeamarr_StillFindsTheEspnGamesViaGuideParsing()
    {
        var fixture = LoadLiveFixture();

        var snapshot = GameIndex.Build(
            fixture.Channels,
            fixture.Programmes,
            [],
            fixture.Schedule,
            fixture.CapturedUtc);

        // The same ESPN game is still found, through the ESPNU linear airing.
        var game = Assert.Single(snapshot.Games, g => g.Id == "espn:401920811");
        Assert.Contains(game.Channels!, c => c.Number == "602");
        Assert.Contains(game.Channels!, c => c.Source == "linear");

        // Teamarr event channels are still listed from the guide alone (teamarr-event- tvg ids and
        // the 7000-7999 numbers), so no channel carrying a game disappears without Teamarr.
        Assert.Contains(
            snapshot.Games,
            g => g.Id.StartsWith("t:", StringComparison.Ordinal) && g.Channels!.Any(c => c.Source == "teamarr"));
    }

    [Fact]
    public void LiveFixture_EspnLinearChannelIsMatchedToItsEspnGame()
    {
        var fixture = LoadLiveFixture();
        var espnu = Assert.Single(fixture.Channels, c => c.Name == "[USA] ESPNU");

        var snapshot = GameIndex.Build(
            fixture.Channels,
            fixture.Programmes,
            fixture.TeamarrEvents,
            fixture.Schedule,
            fixture.CapturedUtc);

        var gamesOnEspnu = snapshot.Games
            .Where(g => g.Channels!.Any(c => string.Equals(c.ChannelId, espnu.ChannelId, StringComparison.Ordinal)))
            .ToList();

        Assert.NotEmpty(gamesOnEspnu);
        Assert.Contains(gamesOnEspnu, g => g.Id == "espn:401920811");
        Assert.DoesNotContain(gamesOnEspnu, g => g.Title.Contains("SportsCenter", StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public async Task RebuildAsync_WithEspnOutage_StillBuildsTheIndexFromTheGuide()
    {
        var now = new DateTimeOffset(2026, 11, 27, 14, 0, 0, TimeSpan.Zero);
        var channel = new GameGuideChannel("ch-teamarr", "7010", "NHL | TOR/BOS", "Live Sports | NHL", "teamarr-event-401892795", null, 0);
        var programme = new GameGuideProgramme("ch-teamarr", "NHL | TOR/BOS", null, null, now.AddHours(1), now.AddHours(4));
        var guide = new FakeGameGuideSource([channel], [programme]);

        using var service = new LeagueScheduleService(
            new StubHttpClientFactory(),
            NullLogger<LeagueScheduleService>.Instance,
            scoreboardBaseUrl: "http://127.0.0.1:9",
            timeProvider: new FixedTimeProvider(now));
        var index = new GameIndex(service, guide, timeProvider: new FixedTimeProvider(now));

        var snapshot = await index.RebuildAsync(CancellationToken.None);

        Assert.NotNull(snapshot);
        Assert.Equal(now, snapshot!.BuiltUtc);
        Assert.Equal(1, snapshot.ChannelCount);
        Assert.Equal(1, snapshot.ProgrammeCount);
        var game = Assert.Single(snapshot.Games);
        Assert.Equal("nhl", game.League);
        Assert.Equal("teamarr", game.Channels![0].Source);
        Assert.NotNull(index.Current);
        Assert.Same(snapshot, index.Current);
    }

    [Fact]
    public async Task GetGames_SlicesTheCurrentSnapshotToTheWindow()
    {
        var now = new DateTimeOffset(2026, 11, 27, 15, 0, 0, TimeSpan.Zero);
        var kickoff = new DateTimeOffset(2026, 11, 27, 18, 0, 0, TimeSpan.Zero);
        var channel = new GameGuideChannel("ch-espn", "488", "[USA] ESPN", "USA SPORTS", "espn.us", null, 0);
        var programme = new GameGuideProgramme(
            "ch-espn",
            "NFL Football : Buffalo Bills at Kansas City Chiefs",
            null,
            null,
            kickoff,
            kickoff.AddHours(3));
        var guide = new FakeGameGuideSource([channel], [programme]);

        var handler = new StaticHttpHandler(ValidSingleGameJson);
        using var service = new LeagueScheduleService(
            new StubHttpClientFactory(handler),
            NullLogger<LeagueScheduleService>.Instance,
            scoreboardBaseUrl: "http://127.0.0.1:9",
            timeProvider: new FixedTimeProvider(now));
        var index = new GameIndex(service, guide, timeProvider: new FixedTimeProvider(now));

        await index.RebuildAsync(CancellationToken.None);

        var inWindow = index.GetGames(kickoff.AddMinutes(-30), kickoff.AddHours(1));
        var game = Assert.Single(inWindow);
        Assert.Equal("espn:401999001", game.Id);
        Assert.Single(game.Channels!);

        // The channel airs 18:00-21:00Z, so a window before it returns nothing.
        Assert.Empty(index.GetGames(kickoff.AddHours(-4), kickoff.AddHours(-2)));
        Assert.Empty(index.GetGames(kickoff.AddHours(1), kickoff.AddHours(-1)));
    }

    private static DateTimeOffset At(DateTime utc) => new(DateTime.SpecifyKind(utc, DateTimeKind.Utc));

    private static IReadOnlyList<ScheduledGame> LoadSchedule(string directory)
    {
        var games = new List<ScheduledGame>();
        foreach (var file in Directory.GetFiles(directory, "espn-*.json"))
        {
            var match = Regex.Match(Path.GetFileName(file), @"^espn-(?<league>.+)-(?<date>\d{8})(?:-g\d+)?\.json$");
            if (!match.Success)
            {
                continue;
            }

            var league = ResolveLeague(match.Groups["league"].Value);
            if (league is null)
            {
                continue;
            }

            games.AddRange(LeagueScheduleService.ParseScoreboard(league, File.ReadAllBytes(file)));
        }

        return games
            .DistinctBy(g => g.EventId ?? $"{g.LeagueId}|{g.Label}|{g.StartUtc:O}")
            .ToList();
    }

    private static League? ResolveLeague(string name)
        => Leagues.All.FirstOrDefault(l => string.Equals(l.Id, name, StringComparison.OrdinalIgnoreCase))
            ?? Leagues.All.FirstOrDefault(l => string.Equals(l.SportPath.Replace('/', '-'), name, StringComparison.OrdinalIgnoreCase));

    private static Fixture LoadSportsFixture()
    {
        var file = Directory.GetFiles(FixturesDir, "sports-*.json").OrderBy(f => f, StringComparer.Ordinal).Last();
        return JsonSerializer.Deserialize<Fixture>(File.ReadAllText(file), JsonOptions)!;
    }

    private static List<GameGuideChannel> ToGuideChannels(IReadOnlyList<FixtureChannel> channels)
    {
        var ordered = channels
            .OrderBy(c => decimal.TryParse(c.Num, NumberStyles.Number, CultureInfo.InvariantCulture, out var n) ? n : decimal.MaxValue)
            .ThenBy(c => c.Name, StringComparer.OrdinalIgnoreCase)
            .ToList();

        var result = new List<GameGuideChannel>(ordered.Count);
        for (var i = 0; i < ordered.Count; i++)
        {
            var c = ordered[i];
            result.Add(new GameGuideChannel(c.Id ?? string.Empty, c.Num, c.Name, c.Group, null, null, i));
        }

        return result;
    }

    private static List<GameGuideProgramme> ToProgrammes(IReadOnlyList<FixtureProgramme> programmes)
        => programmes
            .Select(p => new GameGuideProgramme(
                p.ChannelId,
                p.Name,
                p.EpisodeTitle,
                p.Overview,
                new DateTimeOffset(DateTime.SpecifyKind(p.StartUtc, DateTimeKind.Utc)),
                new DateTimeOffset(DateTime.SpecifyKind(p.EndUtc, DateTimeKind.Utc))))
            .ToList();

    /// <summary>
    /// Replays the todo 27 live capture through the sports interfaces: the Dispatcharr channel
    /// catalog, its EPG grid (keyed by <c>tvg_id</c>), Teamarr's managed channels and ESPN.
    /// </summary>
    private static LiveFixture LoadLiveFixture()
    {
        Assert.True(Directory.Exists(LiveFixturesDir), $"live fixtures missing at {LiveFixturesDir}");

        var channelsFile = Deserialize<LiveChannelsFile>(Path.Combine(LiveFixturesDir, "dispatcharr-channels.json"));
        var gridFile = DeserializeGzip<LiveGridFile>(Path.Combine(LiveFixturesDir, "dispatcharr-grid.json.gz"));
        var teamarrFile = Deserialize<TeamarrManagedFile>(Path.Combine(LiveFixturesDir, "teamarr-managed-channels.json"));

        var channels = new List<GameGuideChannel>();
        var channelIdsByTvgId = new Dictionary<string, List<string>>(StringComparer.OrdinalIgnoreCase);
        for (var i = 0; i < channelsFile.Channels.Count; i++)
        {
            var channel = channelsFile.Channels[i];
            var id = channel.Id.ToString(CultureInfo.InvariantCulture);
            channels.Add(new GameGuideChannel(
                id,
                channel.ChannelNumber?.ToString("0.###", CultureInfo.InvariantCulture) ?? string.Empty,
                channel.Name ?? string.Empty,
                null,
                channel.TvgId,
                null,
                i));

            var tvgId = channel.TvgId?.Trim();
            if (!string.IsNullOrEmpty(tvgId))
            {
                if (!channelIdsByTvgId.TryGetValue(tvgId, out var ids))
                {
                    ids = new List<string>(1);
                    channelIdsByTvgId[tvgId] = ids;
                }

                ids.Add(id);
            }
        }

        var programmes = new List<GameGuideProgramme>();
        foreach (var programme in gridFile.Programmes)
        {
            var tvgId = programme.TvgId?.Trim();
            if (string.IsNullOrEmpty(tvgId) || !channelIdsByTvgId.TryGetValue(tvgId, out var ids))
            {
                continue;
            }

            foreach (var id in ids)
            {
                programmes.Add(new GameGuideProgramme(
                    id,
                    programme.Title ?? string.Empty,
                    programme.SubTitle,
                    programme.Description,
                    programme.StartTime,
                    programme.EndTime));
            }
        }

        var teamarrEvents = new List<TeamarrEventChannel>();
        foreach (var managed in teamarrFile.Channels)
        {
            if (managed.DispatcharrChannelId is not { } dispatcharrChannelId)
            {
                continue;
            }

            teamarrEvents.Add(new TeamarrEventChannel(
                dispatcharrChannelId.ToString(CultureInfo.InvariantCulture),
                string.Equals(managed.EventProvider, "espn", StringComparison.OrdinalIgnoreCase) ? managed.EventId : null,
                managed.League,
                managed.Sport,
                managed.HomeTeam,
                managed.AwayTeam,
                managed.EventName,
                managed.EventDate,
                managed.TvgId,
                managed.ChannelNumber));
        }

        return new LiveFixture(
            channels,
            programmes,
            teamarrEvents,
            LoadSchedule(LiveFixturesDir),
            channelsFile.CapturedUtc);
    }

    private static T Deserialize<T>(string path)
        => JsonSerializer.Deserialize<T>(File.ReadAllText(path), JsonOptions)
            ?? throw new InvalidOperationException($"Could not read {path}");

    private static T DeserializeGzip<T>(string path)
    {
        using var file = File.OpenRead(path);
        using var gzip = new GZipStream(file, CompressionMode.Decompress);
        return JsonSerializer.Deserialize<T>(gzip, JsonOptions)
            ?? throw new InvalidOperationException($"Could not read {path}");
    }

    private const string ValidSingleGameJson = """
        {
          "events": [
            {
              "id": "401999001",
              "date": "2026-11-27T18:00Z",
              "shortName": "BUF @ KC",
              "status": {
                "type": {
                  "state": "pre",
                  "name": "STATUS_SCHEDULED",
                  "shortDetail": "11/27 - 1:00 PM EST"
                }
              },
              "competitions": [
                {
                  "competitors": [
                    {
                      "homeAway": "away",
                      "team": { "id": "2", "abbreviation": "BUF", "displayName": "Buffalo Bills" }
                    },
                    {
                      "homeAway": "home",
                      "team": { "id": "12", "abbreviation": "KC", "displayName": "Kansas City Chiefs" }
                    }
                  ]
                }
              ]
            }
          ]
        }
        """;

    private sealed record Fixture(
        DateTime CapturedUtc,
        DateTime WindowStartUtc,
        DateTime WindowEndUtc,
        IReadOnlyList<FixtureChannel> Channels,
        IReadOnlyList<FixtureProgramme> Programmes,
        IReadOnlyList<FixtureChannel> TeamarrChannels);

    private sealed record FixtureChannel(string? Id, string Num, string Name, string Group);

    private sealed record FixtureProgramme(
        string ChannelId,
        string Name,
        string? EpisodeTitle,
        string? Overview,
        DateTime StartUtc,
        DateTime EndUtc,
        bool? IsSports);

    private sealed record LiveFixture(
        IReadOnlyList<GameGuideChannel> Channels,
        IReadOnlyList<GameGuideProgramme> Programmes,
        IReadOnlyList<TeamarrEventChannel> TeamarrEvents,
        IReadOnlyList<ScheduledGame> Schedule,
        DateTimeOffset CapturedUtc);

    private sealed record LiveChannelsFile(
        DateTimeOffset CapturedUtc,
        IReadOnlyList<LiveChannel> Channels);

    private sealed record LiveChannel(
        int Id,
        [property: JsonPropertyName("channel_number")] double? ChannelNumber,
        string? Name,
        [property: JsonPropertyName("tvg_id")] string? TvgId);

    private sealed record LiveGridFile(
        IReadOnlyList<LiveProgramme> Programmes);

    private sealed record LiveProgramme(
        [property: JsonPropertyName("start_time")] DateTimeOffset StartTime,
        [property: JsonPropertyName("end_time")] DateTimeOffset EndTime,
        string? Title,
        [property: JsonPropertyName("sub_title")] string? SubTitle,
        string? Description,
        [property: JsonPropertyName("tvg_id")] string? TvgId);

    private sealed record TeamarrManagedFile(
        IReadOnlyList<TeamarrManagedChannel> Channels);

    private sealed record TeamarrManagedChannel(
        [property: JsonPropertyName("event_id")] string? EventId,
        [property: JsonPropertyName("event_provider")] string? EventProvider,
        [property: JsonPropertyName("tvg_id")] string? TvgId,
        [property: JsonPropertyName("dispatcharr_channel_id")] int? DispatcharrChannelId,
        [property: JsonPropertyName("home_team")] string? HomeTeam,
        [property: JsonPropertyName("away_team")] string? AwayTeam,
        [property: JsonPropertyName("event_name")] string? EventName,
        [property: JsonPropertyName("event_date")] DateTimeOffset? EventDate,
        string? League,
        string? Sport,
        [property: JsonPropertyName("channel_number")] string? ChannelNumber);

    private sealed class FakeGameGuideSource : IGameGuideSource
    {
        private readonly IReadOnlyList<GameGuideChannel> _channels;
        private readonly IReadOnlyList<GameGuideProgramme> _programmes;

        public FakeGameGuideSource(
            IReadOnlyList<GameGuideChannel> channels,
            IReadOnlyList<GameGuideProgramme> programmes)
        {
            _channels = channels;
            _programmes = programmes;
        }

        public IReadOnlyList<GameGuideChannel> GetChannels() => _channels;

        public IReadOnlyList<GameGuideProgramme> GetProgrammes(DateTimeOffset fromUtc, DateTimeOffset toUtc) => _programmes;
    }

    private sealed class FixedTimeProvider : TimeProvider
    {
        private readonly DateTimeOffset _now;

        public FixedTimeProvider(DateTimeOffset now) => _now = now.ToUniversalTime();

        public override DateTimeOffset GetUtcNow() => _now;
    }

    private sealed class StubHttpClientFactory : IHttpClientFactory
    {
        private readonly HttpMessageHandler _handler;

        public StubHttpClientFactory()
            : this(new StaticHttpHandler(responseJson: null))
        {
        }

        public StubHttpClientFactory(HttpMessageHandler handler) => _handler = handler;

        /// <summary>
        /// Fails every request as an unreachable network would when no handler is given, so the
        /// outage tests are deterministic and never touch a socket.
        /// </summary>
        public HttpClient CreateClient(string name) => new(_handler, disposeHandler: false);
    }

    private sealed class StaticHttpHandler : HttpMessageHandler
    {
        private readonly string? _json;

        public StaticHttpHandler(string? responseJson) => _json = responseJson;

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            if (_json is null)
            {
                throw new HttpRequestException("Network is unreachable");
            }

            return Task.FromResult(new HttpResponseMessage(System.Net.HttpStatusCode.OK)
            {
                Content = new StringContent(_json, System.Text.Encoding.UTF8, "application/json"),
            });
        }
    }

    private sealed class ListLogger<T> : ILogger<T>
    {
        public List<(LogLevel Level, string Message)> Entries { get; } = new();

        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(
            LogLevel logLevel,
            EventId eventId,
            TState state,
            Exception? exception,
            Func<TState, Exception?, string> formatter)
            => Entries.Add((logLevel, formatter(state, exception)));
    }
}
