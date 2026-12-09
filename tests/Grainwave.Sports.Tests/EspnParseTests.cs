// SPDX-License-Identifier: AGPL-3.0-or-later
// Ported from W-Live TV (owner-authored)

using System;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.Json;
using Grainwave.Sports;
using Xunit;

namespace Grainwave.Sports.Tests;

public sealed class EspnParseTests
{
    private static readonly string FixturesDir = FindFixturesDir();

    [Fact]
    public void CapturedNflFixture_ParsesStatusScoresRecordsLogosBroadcastsAndVenue()
    {
        var league = Leagues.All.Single(l => l.Id == "nfl");
        var games = ParseFixture("espn2-nfl-*.json", league);

        Assert.NotEmpty(games);
        var active = Assert.Single(games, g => g.State is "in" or "post");
        Assert.False(string.IsNullOrWhiteSpace(active.Detail));
        Assert.NotNull(active.Away);
        Assert.NotNull(active.Home);
        Assert.False(string.IsNullOrWhiteSpace(active.Away!.Score));
        Assert.False(string.IsNullOrWhiteSpace(active.Home!.Score));
        Assert.Matches(@"^\d+-\d+", active.Away.Record!);
        Assert.Matches(@"^\d+-\d+", active.Home.Record!);
        Assert.StartsWith("https://a.espncdn.com/combiner/i?img=", active.Away.Logo!, StringComparison.Ordinal);
        Assert.EndsWith("&w=64&h=64", active.Away.Logo!, StringComparison.Ordinal);
        Assert.StartsWith("https://a.espncdn.com/combiner/i?img=", active.Home.Logo!, StringComparison.Ordinal);
        Assert.NotNull(active.Broadcasts);
        Assert.Contains(active.Broadcasts!, b => !string.IsNullOrWhiteSpace(b.Market) && b.Names.Count > 0);
        Assert.NotNull(active.Venue);
        Assert.False(string.IsNullOrWhiteSpace(active.Venue!.Name));
    }

    [Theory]
    [InlineData("nba", "espn2-nba-*.json")]
    [InlineData("nhl", "espn2-nhl-*.json")]
    [InlineData("mens-college-basketball", "espn2-mens-college-basketball-*.json")]
    public void CapturedTeamFixtures_ParseLiveOrFinalStateScoresWinnersRecordsLogosAndBroadcasts(string leagueId, string pattern)
    {
        var league = Leagues.All.Single(l => l.Id == leagueId);
        var games = ParseFixture(pattern, league);

        Assert.NotEmpty(games);

        var liveOrFinal = games.Where(g => g.State is "in" or "post").ToList();
        Assert.NotEmpty(liveOrFinal);
        Assert.Contains(liveOrFinal, g =>
            g.Away is { Score.Length: > 0, Logo.Length: > 0 }
            && g.Home is { Score.Length: > 0, Logo.Length: > 0 }
            && g.Away.Logo!.StartsWith("https://a.espncdn.com/combiner/i?img=", StringComparison.Ordinal)
            && g.Broadcasts is { Count: > 0 }
            && g.Venue is { Name.Length: > 0 });

        var finals = games.Where(g => g.State == "post").ToList();
        if (finals.Count > 0)
        {
            Assert.Contains(finals, g =>
                (g.Away?.Winner == true && g.Home?.Winner == false)
                || (g.Home?.Winner == true && g.Away?.Winner == false));
        }

        Assert.Contains(games, g =>
            g.Away?.Record is not null
            && g.Home?.Record is not null);

        if (leagueId == "nba")
        {
            var withOdds = Assert.Single(games, g => g.Odds is not null);
            Assert.False(string.IsNullOrWhiteSpace(withOdds.Odds!.Provider));
            Assert.NotNull(withOdds.Odds.OverUnder);
            Assert.NotNull(withOdds.Odds.Spread);
            Assert.NotNull(withOdds.Odds.AwayMoneyline);
            Assert.NotNull(withOdds.Odds.HomeMoneyline);
        }
    }

    [Fact]
    public void CapturedEng1Fixture_ParsesOddsBroadcastsVenueAndLogos()
    {
        var league = Leagues.All.Single(l => l.Id == "premier-league");
        var games = ParseFixture("espn2-eng.1-*.json", league);

        Assert.NotEmpty(games);
        var withOdds = Assert.Single(games.Where(g => g.Odds is not null).Take(1));
        Assert.False(string.IsNullOrWhiteSpace(withOdds.Odds!.Provider));
        Assert.False(string.IsNullOrWhiteSpace(withOdds.Odds.Details));
        Assert.NotNull(withOdds.Odds.OverUnder);
        Assert.NotNull(withOdds.Odds.Spread);
        Assert.NotNull(withOdds.Odds.AwayMoneyline);
        Assert.NotNull(withOdds.Odds.HomeMoneyline);
        Assert.Contains(withOdds.Broadcasts!, b => b.Names.Count > 0);
        Assert.NotNull(withOdds.Venue);
        Assert.StartsWith("https://a.espncdn.com/combiner/i?img=", withOdds.Home!.Logo!, StringComparison.Ordinal);
    }

    [Fact]
    public void CapturedF1Fixture_YieldsZeroGames()
    {
        var f1League = new League("f1", "F1", "racing/f1", Array.Empty<string>());
        var games = ParseFixture("espn2-f1-*.json", f1League);

        Assert.Empty(games);
    }

    [Fact]
    public void LegacyTrimmedFixtures_StillParseWithUnknownStateAndNullExtendedFields()
    {
        var nfl = Leagues.All.Single(l => l.Id == "nfl");
        var path = Path.Combine(FixturesDir, "espn-nfl-20261127.json");
        var games = LeagueScheduleService.ParseScoreboard(nfl, File.ReadAllBytes(path));

        var game = Assert.Single(games);
        Assert.Equal("401873083", game.EventId);
        Assert.Equal("DEN @ PIT", game.Label);
        Assert.Equal("unknown", game.State);
        Assert.Null(game.Detail);
        Assert.Empty(game.Broadcasts!);
        Assert.Null(game.Venue);
        Assert.Null(game.Odds);
        Assert.Null(game.Away?.Logo);
        Assert.Null(game.Away?.Record);
        Assert.Null(game.Away?.Score);
        Assert.Null(game.Away?.Winner);

        // Old positional constructors remain valid with defaults.
        var legacyTeam = new ScheduledTeam("1", "Team A", "TMA");
        var legacyGame = new ScheduledGame("nfl", "TMA @ TMB", game.StartUtc, new[] { "team a" }, new[] { "team b" }, "100", legacyTeam, legacyTeam);
        Assert.Equal("unknown", legacyGame.State);
        // Every existing legacy espn-*.json fixture continues to parse cleanly.
        var totalLegacyGames = 0;
        foreach (var file in Directory.GetFiles(FixturesDir, "espn-*.json"))
        {
            var match = System.Text.RegularExpressions.Regex.Match(
                Path.GetFileName(file),
                @"^espn-(?<league>.+)-(?<date>\d{8})(?:-g\d+)?\.json$");
            if (!match.Success)
            {
                continue;
            }

            var league = Leagues.All.FirstOrDefault(l => l.Id == match.Groups["league"].Value);
            if (league is null)
            {
                continue;
            }

            var parsed = LeagueScheduleService.ParseScoreboard(league, File.ReadAllBytes(file));
            totalLegacyGames += parsed.Count;
            Assert.All(parsed, g => Assert.Equal("unknown", g.State));
        }

        Assert.True(totalLegacyGames > 0);
    }

    [Theory]
    [InlineData("STATUS_POSTPONED", "pre", "Postponed", "postponed")]
    [InlineData("STATUS_CANCELED", "post", "Canceled", "canceled")]
    [InlineData("STATUS_CANCELLED", "pre", "Cancelled", "canceled")]
    [InlineData("STATUS_DELAYED", "in", "Weather Delay", "delayed")]
    [InlineData("STATUS_RAIN_DELAY", "in", "Rain Delay", "delayed")]
    [InlineData("STATUS_OTHER", "weird", "Weird", "unknown")]
    [InlineData("STATUS_SCHEDULED", "pre", "7:00 PM EST", "pre")]
    [InlineData("STATUS_IN_PROGRESS", "in", "Q3 4:12", "in")]
    [InlineData("STATUS_FINAL", "post", "Final/OT", "post")]
    public void StatusOverridesAndUnknownState_MapCorrectly(string typeName, string rawState, string shortDetail, string expectedState)
    {
        var json = $$"""
        {
          "events": [
            {
              "id": "1",
              "date": "2026-11-30T20:00Z",
              "shortName": "AWAY @ HOME",
              "status": {
                "type": {
                  "name": "{{typeName}}",
                  "state": "{{rawState}}",
                  "shortDetail": "{{shortDetail}}"
                }
              },
              "competitions": [
                {
                  "competitors": [
                    { "homeAway": "away", "team": { "id": "10", "displayName": "Away Team", "abbreviation": "AWY" } },
                    { "homeAway": "home", "team": { "id": "20", "displayName": "Home Team", "abbreviation": "HOM" } }
                  ]
                }
              ]
            }
          ]
        }
        """;

        var nfl = Leagues.All.Single(l => l.Id == "nfl");
        var game = Assert.Single(LeagueScheduleService.ParseScoreboard(nfl, Encoding.UTF8.GetBytes(json)));

        Assert.Equal(expectedState, game.State);
        Assert.Equal(shortDetail, game.Detail);
    }

    [Fact]
    public void MissingOrMalformedStatus_ParsesUnknownWithoutException()
    {
        const string json = """
        {
          "events": [
            {
              "id": "1",
              "date": "2026-11-30T20:00Z",
              "shortName": "A @ B",
              "competitions": [
                {
                  "competitors": [
                    { "homeAway": "away", "team": { "id": "1", "displayName": "Alpha", "abbreviation": "ALP" } },
                    { "homeAway": "home", "team": { "id": "2", "displayName": "Beta", "abbreviation": "BET" } }
                  ]
                }
              ]
            },
            {
              "id": "2",
              "date": "2026-11-30T21:00Z",
              "shortName": "C @ D",
              "status": "bad",
              "competitions": [
                {
                  "competitors": [
                    { "homeAway": "away", "team": { "id": "3", "displayName": "Gamma", "abbreviation": "GAM" } },
                    { "homeAway": "home", "team": { "id": "4", "displayName": "Delta", "abbreviation": "DEL" } }
                  ]
                }
              ]
            }
          ]
        }
        """;

        var nfl = Leagues.All.Single(l => l.Id == "nfl");
        var games = LeagueScheduleService.ParseScoreboard(nfl, Encoding.UTF8.GetBytes(json));

        Assert.Equal(2, games.Count);
        Assert.All(games, g =>
        {
            Assert.Equal("unknown", g.State);
            Assert.Null(g.Detail);
        });
    }

    [Fact]
    public void NonTeamAndInvalidCompetitorShapes_AreSkipped()
    {
        const string json = """
        {
          "events": [
            {
              "id": "one-competitor",
              "date": "2026-11-30T20:00Z",
              "competitions": [
                {
                  "competitors": [
                    { "homeAway": "home", "team": { "id": "1", "displayName": "Solo", "abbreviation": "SOL" } }
                  ]
                }
              ]
            },
            {
              "id": "three-competitors",
              "date": "2026-11-30T20:00Z",
              "competitions": [
                {
                  "competitors": [
                    { "homeAway": "away", "team": { "id": "1", "displayName": "Team One", "abbreviation": "T1" } },
                    { "homeAway": "home", "team": { "id": "2", "displayName": "Team Two", "abbreviation": "T2" } },
                    { "homeAway": "neutral", "team": { "id": "3", "displayName": "Team Three", "abbreviation": "T3" } }
                  ]
                }
              ]
            },
            {
              "id": "missing-homeaway",
              "date": "2026-11-30T20:00Z",
              "competitions": [
                {
                  "competitors": [
                    { "homeAway": "home", "team": { "id": "1", "displayName": "Team One", "abbreviation": "T1" } },
                    { "team": { "id": "2", "displayName": "Team Two", "abbreviation": "T2" } }
                  ]
                }
              ]
            },
            {
              "id": "duplicate-home",
              "date": "2026-11-30T20:00Z",
              "competitions": [
                {
                  "competitors": [
                    { "homeAway": "home", "team": { "id": "1", "displayName": "Team One", "abbreviation": "T1" } },
                    { "homeAway": "home", "team": { "id": "2", "displayName": "Team Two", "abbreviation": "T2" } }
                  ]
                }
              ]
            },
            {
              "id": "non-team-athlete",
              "date": "2026-11-30T20:00Z",
              "competitions": [
                {
                  "competitors": [
                    { "id": "100", "homeAway": "away" },
                    { "id": "101", "homeAway": "home" }
                  ]
                }
              ]
            }
          ]
        }
        """;

        var nfl = Leagues.All.Single(l => l.Id == "nfl");
        var games = LeagueScheduleService.ParseScoreboard(nfl, Encoding.UTF8.GetBytes(json));

        Assert.Empty(games);
    }

    [Fact]
    public void OddsAndLogos_HandleNumericStringsAndNonEspnHosts()
    {
        const string json = """
        {
          "events": [
            {
              "id": "odds-strings",
              "date": "2026-11-30T20:00Z",
              "shortName": "AWY @ HOM",
              "competitions": [
                {
                  "competitors": [
                    {
                      "homeAway": "away",
                      "score": 21,
                      "team": {
                        "id": "1",
                        "displayName": "Away Bears",
                        "abbreviation": "AWY",
                        "logo": "https://cdn.example.com/bears.png"
                      }
                    },
                    {
                      "homeAway": "home",
                      "score": "24",
                      "winner": true,
                      "team": {
                        "id": "2",
                        "displayName": "Home Lions",
                        "abbreviation": "HOM",
                        "logo": "https://a.espncdn.com/combiner/i?img=/i/teamlogos/nfl/500/det.png&w=64&h=64"
                      }
                    }
                  ],
                  "odds": [
                    {
                      "provider": { "name": "DraftKings" },
                      "details": "HOM -3.5",
                      "overUnder": "44.5",
                      "spread": "-3.5",
                      "awayTeamOdds": { "moneyLine": "+155" },
                      "homeTeamOdds": { "moneyLine": -185 }
                    }
                  ]
                }
              ]
            }
          ]
        }
        """;

        var nfl = Leagues.All.Single(l => l.Id == "nfl");
        var game = Assert.Single(LeagueScheduleService.ParseScoreboard(nfl, Encoding.UTF8.GetBytes(json)));

        Assert.Equal("21", game.Away?.Score);
        Assert.Equal("24", game.Home?.Score);
        Assert.True(game.Home?.Winner);
        Assert.Equal("https://cdn.example.com/bears.png", game.Away?.Logo);
        Assert.Equal("https://a.espncdn.com/combiner/i?img=/i/teamlogos/nfl/500/det.png&w=64&h=64", game.Home?.Logo);

        Assert.NotNull(game.Odds);
        Assert.Equal("DraftKings", game.Odds!.Provider);
        Assert.Equal("HOM -3.5", game.Odds.Details);
        Assert.Equal(44.5, game.Odds.OverUnder);
        Assert.Equal(-3.5, game.Odds.Spread);
        Assert.Equal(155, game.Odds.AwayMoneyline);
        Assert.Equal(-185, game.Odds.HomeMoneyline);
    }

    [Theory]
    [InlineData("[]")]
    [InlineData("null")]
    [InlineData("\"scoreboard\"")]
    [InlineData("123")]
    [InlineData("{}")]
    [InlineData("{\"events\":null}")]
    public void NonObjectOrMissingEventsRoot_ReturnsEmptyWithoutException(string rawJson)
    {
        var nfl = Leagues.All.Single(l => l.Id == "nfl");
        var games = LeagueScheduleService.ParseScoreboard(nfl, Encoding.UTF8.GetBytes(rawJson));

        Assert.Empty(games);
    }

    [Fact]
    public void MalformedJsonSyntax_StillThrowsJsonException()
    {
        var nfl = Leagues.All.Single(l => l.Id == "nfl");
        Assert.ThrowsAny<JsonException>(() =>
            LeagueScheduleService.ParseScoreboard(nfl, Encoding.UTF8.GetBytes("{invalid")));
    }

    [Fact]
    public void InvalidOrNonStringEventDates_SkipOnlyMalformedEvents()
    {
        const string json = """
        {
          "events": [
            {
              "id": "numeric-date",
              "date": 1732996800,
              "competitions": [
                {
                  "competitors": [
                    { "homeAway": "away", "team": { "id": "1", "displayName": "Alpha", "abbreviation": "ALP" } },
                    { "homeAway": "home", "team": { "id": "2", "displayName": "Beta", "abbreviation": "BET" } }
                  ]
                }
              ]
            },
            {
              "id": "object-date",
              "date": { "utc": "2026-11-30T20:00Z" },
              "competitions": [
                {
                  "competitors": [
                    { "homeAway": "away", "team": { "id": "3", "displayName": "Gamma", "abbreviation": "GAM" } },
                    { "homeAway": "home", "team": { "id": "4", "displayName": "Delta", "abbreviation": "DEL" } }
                  ]
                }
              ]
            },
            {
              "id": "bad-string-date",
              "date": "not-a-date",
              "competitions": [
                {
                  "competitors": [
                    { "homeAway": "away", "team": { "id": "5", "displayName": "Epsilon", "abbreviation": "EPS" } },
                    { "homeAway": "home", "team": { "id": "6", "displayName": "Zeta", "abbreviation": "ZET" } }
                  ]
                }
              ]
            },
            {
              "id": "valid-sibling",
              "date": "2026-11-30T20:00Z",
              "shortName": "AWY @ HOM",
              "competitions": [
                {
                  "competitors": [
                    { "homeAway": "away", "team": { "id": "7", "displayName": "Away Bears", "abbreviation": "AWY" } },
                    { "homeAway": "home", "team": { "id": "8", "displayName": "Home Lions", "abbreviation": "HOM" } }
                  ]
                }
              ]
            }
          ]
        }
        """;

        var nfl = Leagues.All.Single(l => l.Id == "nfl");
        var game = Assert.Single(LeagueScheduleService.ParseScoreboard(nfl, Encoding.UTF8.GetBytes(json)));

        Assert.Equal("valid-sibling", game.EventId);
        Assert.Equal("AWY @ HOM", game.Label);
    }

    [Theory]
    [InlineData("\"NaN\"", "\"Infinity\"", null, null)]
    [InlineData("\"-Infinity\"", "\"1e309\"", null, null)]
    [InlineData("1e309", "-1e309", null, null)]
    [InlineData("44.5", "\"-3.5\"", 44.5, -3.5)]
    public void NonFiniteOdds_AreDroppedAndNormalizedOddsAreSerializable(
        string overUnderJson,
        string spreadJson,
        double? expectedOverUnder,
        double? expectedSpread)
    {
        var json = $$"""
        {
          "events": [
            {
              "id": "odds-finite",
              "date": "2026-11-30T20:00Z",
              "shortName": "AWY @ HOM",
              "competitions": [
                {
                  "competitors": [
                    { "homeAway": "away", "team": { "id": "1", "displayName": "Away Bears", "abbreviation": "AWY" } },
                    { "homeAway": "home", "team": { "id": "2", "displayName": "Home Lions", "abbreviation": "HOM" } }
                  ],
                  "odds": [
                    {
                      "provider": { "name": "DraftKings" },
                      "details": "HOM -3.5",
                      "overUnder": {{overUnderJson}},
                      "spread": {{spreadJson}},
                      "awayTeamOdds": { "moneyLine": "+155" },
                      "homeTeamOdds": { "moneyLine": -185 }
                    }
                  ]
                }
              ]
            }
          ]
        }
        """;

        var nfl = Leagues.All.Single(l => l.Id == "nfl");
        var game = Assert.Single(LeagueScheduleService.ParseScoreboard(nfl, Encoding.UTF8.GetBytes(json)));

        Assert.NotNull(game.Odds);
        Assert.Equal("DraftKings", game.Odds!.Provider);
        Assert.Equal(expectedOverUnder, game.Odds.OverUnder);
        Assert.Equal(expectedSpread, game.Odds.Spread);
        Assert.Equal(155, game.Odds.AwayMoneyline);
        Assert.Equal(-185, game.Odds.HomeMoneyline);

        var serialized = JsonSerializer.Serialize(game.Odds);
        using var roundTrip = JsonDocument.Parse(serialized);
        Assert.Equal("DraftKings", roundTrip.RootElement.GetProperty("Provider").GetString());
    }

    [Theory]
    [InlineData(
        "http://a.espncdn.com/combiner/i?img=/i/teamlogos/nfl/500/det.png&w=500&h=500",
        "https://a.espncdn.com/combiner/i?img=/i/teamlogos/nfl/500/det.png&w=64&h=64")]
    [InlineData(
        "https://a.espncdn.com/combiner/i?img=/i/teamlogos/nfl/500/det.png",
        "https://a.espncdn.com/combiner/i?img=/i/teamlogos/nfl/500/det.png&w=64&h=64")]
    [InlineData(
        "https://a.espncdn.com/combiner/i?w=200&h=200&img=%2Fi%2Fteamlogos%2Fnfl%2F500%2Fdet.png&scale=crop",
        "https://a.espncdn.com/combiner/i?img=/i/teamlogos/nfl/500/det.png&w=64&h=64")]
    [InlineData(
        "https://a.espncdn.com/combiner/i?img=https://a.espncdn.com/i/teamlogos/nfl/500/det.png&w=500",
        "https://a.espncdn.com/combiner/i?img=/i/teamlogos/nfl/500/det.png&w=64&h=64")]
    [InlineData(
        "http://a.espncdn.com/i/teamlogos/nfl/500/det.png",
        "https://a.espncdn.com/combiner/i?img=/i/teamlogos/nfl/500/det.png&w=64&h=64")]
    [InlineData(
        "https://a.espncdn.com/combiner/i?w=64&h=64",
        null)]
    [InlineData(
        "https://a.espncdn.com/combiner/i?img=&w=64&h=64",
        null)]
    [InlineData(
        "https://a.espncdn.com/combiner/i",
        null)]
    [InlineData(
        "https://cdn.example.com/bears.png",
        "https://cdn.example.com/bears.png")]
    public void Logos_NormalizePreCombinedAndRejectMalformedCombinerUrls(string rawLogo, string? expectedLogo)
    {
        var json = $$"""
        {
          "events": [
            {
              "id": "logo-norm",
              "date": "2026-11-30T20:00Z",
              "shortName": "AWY @ HOM",
              "competitions": [
                {
                  "competitors": [
                    {
                      "homeAway": "away",
                      "team": { "id": "1", "displayName": "Away Bears", "abbreviation": "AWY" }
                    },
                    {
                      "homeAway": "home",
                      "team": { "id": "2", "displayName": "Home Lions", "abbreviation": "HOM", "logo": "{{rawLogo}}" }
                    }
                  ]
                }
              ]
            }
          ]
        }
        """;

        var nfl = Leagues.All.Single(l => l.Id == "nfl");
        var game = Assert.Single(LeagueScheduleService.ParseScoreboard(nfl, Encoding.UTF8.GetBytes(json)));

        Assert.Equal(expectedLogo, game.Home?.Logo);
    }

    private static IReadOnlyList<ScheduledGame> ParseFixture(string pattern, League league)
    {
        var files = Directory.GetFiles(FixturesDir, pattern);
        var path = Assert.Single(files);
        return LeagueScheduleService.ParseScoreboard(league, File.ReadAllBytes(path));
    }

    private static string FindFixturesDir()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null)
        {
            var candidate = Path.Combine(dir.FullName, "Fixtures");
            if (Directory.Exists(candidate))
            {
                return candidate;
            }

            dir = dir.Parent;
        }

        throw new DirectoryNotFoundException("Could not find Fixtures directory.");
    }
}
