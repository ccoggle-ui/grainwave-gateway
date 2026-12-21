// SPDX-License-Identifier: AGPL-3.0-or-later

using System;
using System.Collections.Generic;
using System.Linq;
using Xunit;

namespace Grainwave.Sports.Tests.ChannelClassification;

public sealed class SportsChannelClassifierTests
{
    private static readonly SportsTeamCatalog Catalog = EspnTeamFixtureLoader.LoadCatalog();

    private static SportsTeam FindTeam(string league, string displayName)
        => Catalog.Teams.Single(t =>
            string.Equals(t.League, league, StringComparison.OrdinalIgnoreCase)
            && string.Equals(t.DisplayName, displayName, StringComparison.OrdinalIgnoreCase));

    // --- Required channel walkthrough tests ---

    [Fact]
    public void Classify_NbaTeamsGroup_UtahJazz()
    {
        var jazz = FindTeam("nba", "Utah Jazz");

        var result = SportsChannelClassifier.Classify("[NBA]  UTAH JAZZ", "NBA TEAMS", Catalog);

        Assert.Equal(SportsChannelKind.Team, result.Kind);
        Assert.Equal(new[] { "nba" }, result.Leagues);
        Assert.Equal(jazz.EspnId, result.EspnTeamId);
        Assert.Null(result.NetworkKey);
        Assert.True(string.IsNullOrEmpty(result.Label));
    }

    [Fact]
    public void Classify_NflTeamsGroup_DallasCowboys()
    {
        var cowboys = FindTeam("nfl", "Dallas Cowboys");

        var result = SportsChannelClassifier.Classify("[NFL] DALLAS COWBOYS", "NFL TEAMS", Catalog);

        Assert.Equal(SportsChannelKind.Team, result.Kind);
        Assert.Equal(new[] { "nfl" }, result.Leagues);
        Assert.Equal(cowboys.EspnId, result.EspnTeamId);
        Assert.True(string.IsNullOrEmpty(result.Label));
    }

    [Fact]
    public void Classify_NflTeamsAffiliate_DallasCowboysWithFoxCallsignLabel()
    {
        var cowboys = FindTeam("nfl", "Dallas Cowboys");

        var result = SportsChannelClassifier.Classify(
            "NFL Teams: FOX Cowboys (KDFW) Dallas TX",
            "USA | NFL Teams 🏈",
            Catalog);

        Assert.Equal(SportsChannelKind.Team, result.Kind);
        Assert.Equal(new[] { "nfl" }, result.Leagues);
        Assert.Equal(cowboys.EspnId, result.EspnTeamId);
        Assert.Equal("FOX (KDFW)", result.Label);
    }

    [Fact]
    public void Classify_NflTeamsBackup_BareTokenDallasCowboys()
    {
        var cowboys = FindTeam("nfl", "Dallas Cowboys");

        var result = SportsChannelClassifier.Classify(
            "NFL DALLAS COWBOYS",
            "USA | NFL Teams Backup 🏈",
            Catalog);

        Assert.Equal(SportsChannelKind.Team, result.Kind);
        Assert.Equal(new[] { "nfl" }, result.Leagues);
        Assert.Equal(cowboys.EspnId, result.EspnTeamId);
        Assert.True(string.IsNullOrEmpty(result.Label));
    }

    [Fact]
    public void Classify_NhlMatchupWithFeedNoteAndDate()
    {
        const string name = "NHL 02: Philadelphia Flyers vs. Boston Bruins (Bruins Broadcast) @ 20 Dec 12:30 PM ET";

        var result = SportsChannelClassifier.Classify(name, "USA | NHL 🏒", Catalog);

        Assert.Equal(SportsChannelKind.Matchup, result.Kind);
        Assert.Equal(new[] { "nhl" }, result.Leagues);
        Assert.Equal("Bruins Broadcast", result.Label);

        var parsed = MatchupNameParser.Parse(name, result.Leagues);
        Assert.NotNull(parsed);
        Assert.Equal("Philadelphia Flyers", parsed!.AwaySide);
        Assert.Equal("Boston Bruins", parsed.HomeSide);
        Assert.Equal(new PartialDate(12, 20), parsed.Date);
        Assert.Equal(new TimeOnly(12, 30), parsed.Time);
        Assert.Equal("America/New_York", parsed.TimeZoneId);
        Assert.Equal("Bruins Broadcast", parsed.FeedNote);
    }

    [Fact]
    public void Classify_NflBracketSlotMatchupWithPipeDateAndTime()
    {
        const string name = "[NFL 13] Dallas Cowboys @ Los Angeles Rams | 4:25 PM ET | Dec 20";

        var result = SportsChannelClassifier.Classify(name, "NFL ZONE", Catalog);

        Assert.Equal(SportsChannelKind.Matchup, result.Kind);
        Assert.Equal(new[] { "nfl" }, result.Leagues);
        Assert.Null(result.Label);

        var parsed = MatchupNameParser.Parse(name, result.Leagues);
        Assert.NotNull(parsed);
        Assert.Equal("Dallas Cowboys", parsed!.AwaySide);
        Assert.Equal("Los Angeles Rams", parsed.HomeSide);
        Assert.Equal(new PartialDate(12, 20), parsed.Date);
        Assert.Equal(new TimeOnly(16, 25), parsed.Time);
        Assert.Equal("America/New_York", parsed.TimeZoneId);
    }

    [Fact]
    public void Classify_NflPipeSlotMatchupTimeOnly()
    {
        const string name = "NFL  | 14 - 4:25pm Cowboys at Rams";

        var result = SportsChannelClassifier.Classify(name, "USA | NFL Backup 🏈", Catalog);

        Assert.Equal(SportsChannelKind.Matchup, result.Kind);
        Assert.Equal(new[] { "nfl" }, result.Leagues);

        var parsed = MatchupNameParser.Parse(name, result.Leagues);
        Assert.NotNull(parsed);
        Assert.Equal("Cowboys", parsed!.AwaySide);
        Assert.Equal("Rams", parsed.HomeSide);
        Assert.Null(parsed.Date);
        Assert.Null(parsed.ImpliedDayOfWeek);
        Assert.Equal(new TimeOnly(16, 25), parsed.Time);
        Assert.Null(parsed.TimeZoneId);
    }

    [Fact]
    public void Classify_NcaabMatchup_DualLeaguesAndGroupNarrowing()
    {
        const string name = "NCAAB 24: Utah Tech vs. Cal State Fullerton @ 20 Dec 05:00 PM ET";

        var unnarrowed = SportsChannelClassifier.Classify(name, "NCAAB EVENTS", Catalog);
        Assert.Equal(SportsChannelKind.Matchup, unnarrowed.Kind);
        Assert.Equal(new[] { "mens-college-basketball", "womens-college-basketball" }, unnarrowed.Leagues);

        var mens = SportsChannelClassifier.Classify(name, "USA | NCAA MEN's BASKETBALL 🏀", Catalog);
        Assert.Equal(SportsChannelKind.Matchup, mens.Kind);
        Assert.Equal(new[] { "mens-college-basketball" }, mens.Leagues);

        var womens = SportsChannelClassifier.Classify(name, "USA | NCAA WOMEN's BASKETBALL", Catalog);
        Assert.Equal(SportsChannelKind.Matchup, womens.Kind);
        Assert.Equal(new[] { "womens-college-basketball" }, womens.Leagues);
    }

    [Fact]
    public void Classify_Placeholder_IsNone()
    {
        var result = SportsChannelClassifier.Classify("NHL 14: NO EVENT", "USA | NHL 🏒", Catalog);

        Assert.Equal(SportsChannelKind.None, result.Kind);
        Assert.Equal("placeholder", result.Reason);
    }

    [Fact]
    public void Classify_MlbMatchup_NoDateOrTime()
    {
        const string name = "MLB 05: Angels at Athletics";

        var result = SportsChannelClassifier.Classify(name, "USA | MLB ⚾", Catalog);

        Assert.Equal(SportsChannelKind.Matchup, result.Kind);
        Assert.Equal(new[] { "mlb" }, result.Leagues);

        var parsed = MatchupNameParser.Parse(name, result.Leagues);
        Assert.NotNull(parsed);
        Assert.Equal("Angels", parsed!.AwaySide);
        Assert.Equal("Athletics", parsed.HomeSide);
        Assert.Null(parsed.Date);
        Assert.Null(parsed.Time);
        Assert.Null(parsed.ImpliedDayOfWeek);
    }

    [Fact]
    public void Classify_LocalAffiliateChannel_IsNone()
    {
        var result = SportsChannelClassifier.Classify("UT | Salt Lake City | Utah 16 KUPX", "USA GENERAL", Catalog);

        Assert.Equal(SportsChannelKind.None, result.Kind);
    }

    [Fact]
    public void Classify_SpectrumSportsNetLakers_IsNetworkEvenInsideTeamGroup()
    {
        var result = SportsChannelClassifier.Classify("[USA] SPECTRUM SPORTSNET LAKERS", "NBA TEAMS", Catalog);

        Assert.Equal(SportsChannelKind.Network, result.Kind);
        Assert.Equal("spectrum-sportsnet-lakers", result.NetworkKey);
        Assert.Null(result.EspnTeamId);
    }

    [Fact]
    public void Classify_EspnPlusDistinctFromEspn_AndLeagueNetworksMatch()
    {
        var espn = SportsChannelClassifier.Classify("ESPN", "USA SPORTS", Catalog);
        var espnPlus = SportsChannelClassifier.Classify("ESPN+", "USA SPORTS", Catalog);

        Assert.Equal(SportsChannelKind.Network, espn.Kind);
        Assert.Equal("espn", espn.NetworkKey);
        Assert.NotEqual(espn.NetworkKey, espnPlus.NetworkKey);
        Assert.Equal(SportsChannelKind.Network, espnPlus.Kind);
        Assert.Equal("espn-plus", espnPlus.NetworkKey);

        var nflNet = SportsChannelClassifier.Classify("NFL Network", "USA SPORTS", Catalog);
        Assert.Equal(SportsChannelKind.Network, nflNet.Kind);
        Assert.Equal("nfl-network", nflNet.NetworkKey);
        Assert.Equal(new[] { "nfl" }, nflNet.Leagues);

        var nbaTv = SportsChannelClassifier.Classify("NBA TV", "USA SPORTS", Catalog);
        Assert.Equal(SportsChannelKind.Network, nbaTv.Kind);
        Assert.Equal("nba-tv", nbaTv.NetworkKey);
        Assert.Equal(new[] { "nba" }, nbaTv.Leagues);

        var mlbNet = SportsChannelClassifier.Classify("MLB Network", "USA SPORTS", Catalog);
        Assert.Equal(SportsChannelKind.Network, mlbNet.Kind);
        Assert.Equal("mlb-network", mlbNet.NetworkKey);
        Assert.Equal(new[] { "mlb" }, mlbNet.Leagues);

        var nhlNet = SportsChannelClassifier.Classify("NHL Network", "USA SPORTS", Catalog);
        Assert.Equal(SportsChannelKind.Network, nhlNet.Kind);
        Assert.Equal("nhl-network", nhlNet.NetworkKey);
        Assert.Equal(new[] { "nhl" }, nhlNet.Leagues);
    }

    [Theory]
    [InlineData("Live at the Apollo")]
    [InlineData("[US] Batman vs Superman")]
    public void Classify_NonSportsTitlesWithAtOrVs_AreNone(string channelName)
    {
        var result = SportsChannelClassifier.Classify(channelName, "USA MOVIES", Catalog);

        Assert.Equal(SportsChannelKind.None, result.Kind);
    }

    // --- Rule-gap tests: team aliases, RSN rebrands, streaming-only, matchup parsing details ---

    [Fact]
    public void Classify_LeagueScopedAliases_BeatUniqueLocationFallback()
    {
        var commanders = FindTeam("nfl", "Washington Commanders");
        var guardians = FindTeam("mlb", "Cleveland Guardians");

        // Baltimore is a unique NFL location (Ravens), yet Redskins alias must resolve to Commanders first.
        var redskins = SportsChannelClassifier.Classify(
            "NFL Teams: FOX Redskins (WBFF) Baltimore MD",
            "USA | NFL Teams 🏈",
            Catalog);
        Assert.Equal(SportsChannelKind.Team, redskins.Kind);
        Assert.Equal(commanders.EspnId, redskins.EspnTeamId);

        var wft = SportsChannelClassifier.Classify(
            "NFL Teams: FOX Football Team (WTTG) Washington DC",
            "USA | NFL Teams 🏈",
            Catalog);
        Assert.Equal(SportsChannelKind.Team, wft.Kind);
        Assert.Equal(commanders.EspnId, wft.EspnTeamId);

        var indians = SportsChannelClassifier.Classify(
            "MLB Teams: Indians Cleveland OH",
            "MLB TEAMS",
            Catalog);
        Assert.Equal(SportsChannelKind.Team, indians.Kind);
        Assert.Equal(guardians.EspnId, indians.EspnTeamId);
    }

    [Fact]
    public void Classify_RsnRebrandAliases_AndStreamingOnlyExcluded()
    {
        Assert.Equal(
            "sportsnet-pittsburgh",
            SportsChannelClassifier.Classify("[USA] AT&T SPORTSNET PITTSBURGH", "USA SPORTS", Catalog).NetworkKey);
        Assert.Equal(
            "monumental-sports-network",
            SportsChannelClassifier.Classify("[USA] NBC SPORTS WASHINGTON", "USA SPORTS", Catalog).NetworkKey);
        Assert.Equal(
            "msg-plus",
            SportsChannelClassifier.Classify("[USA] MSGSN", "USA SPORTS", Catalog).NetworkKey);
        Assert.Equal(
            "fanduel-sports-network-detroit",
            SportsChannelClassifier.Classify("[USA] Bally Sports Detroit HD", "USA SPORTS", Catalog).NetworkKey);

        // Streaming-only and outdoor channels are never networks.
        Assert.Equal(SportsChannelKind.None, SportsChannelClassifier.Classify("[USA] PURSUITUP", "USA SPORTS", Catalog).Kind);
        Assert.Equal(SportsChannelKind.None, SportsChannelClassifier.Classify("[USA] REDBULL TV", "USA SPORTS", Catalog).Kind);
        Assert.Equal(SportsChannelKind.None, SportsChannelClassifier.Classify("[USA] WWE NETWORK", "USA SPORTS", Catalog).Kind);
        Assert.Equal(SportsChannelKind.None, SportsChannelClassifier.Classify("[USA] HUNT CHANNEL", "USA SPORTS", Catalog).Kind);
    }

    [Fact]
    public void Classify_TeamGroup_AmbiguousCityAndMultipleTeams_AreUnresolvedNone()
    {
        var ambiguousNy = SportsChannelClassifier.Classify("NFL Teams: CBS New York NY", "USA | NFL Teams 🏈", Catalog);
        Assert.Equal(SportsChannelKind.None, ambiguousNy.Kind);
        Assert.Contains("unresolved", ambiguousNy.Reason, StringComparison.OrdinalIgnoreCase);

        var multi = SportsChannelClassifier.Classify(
            "NFL Teams: CBS Bills Giants Jets (WCBS) New York NY",
            "USA | NFL Teams 🏈",
            Catalog);
        Assert.Equal(SportsChannelKind.None, multi.Kind);
        Assert.Contains("unresolved", multi.Reason, StringComparison.OrdinalIgnoreCase);

        // Outside a team group, extra words do not match as a team.
        var outsideExtra = SportsChannelClassifier.Classify("NFL FOX Cowboys Extra", "USA SPORTS", Catalog);
        Assert.Equal(SportsChannelKind.None, outsideExtra.Kind);

        // Outside a team group, exact team name DOES match.
        var outsideExact = SportsChannelClassifier.Classify("NFL Dallas Cowboys", "USA SPORTS", Catalog);
        Assert.Equal(SportsChannelKind.Team, outsideExact.Kind);
        Assert.Equal(FindTeam("nfl", "Dallas Cowboys").EspnId, outsideExact.EspnTeamId);
    }

    [Fact]
    public void Classify_Overrides_ShortCircuitAllRules()
    {
        var cowboys = FindTeam("nfl", "Dallas Cowboys");

        var teamOverride = SportsChannelClassifier.Classify(
            "Random Channel",
            "USA GENERAL",
            Catalog,
            SportsChannelOverride.ForTeam("nfl", cowboys.EspnId, "Local"));
        Assert.Equal(SportsChannelKind.Team, teamOverride.Kind);
        Assert.Equal(cowboys.EspnId, teamOverride.EspnTeamId);
        Assert.Equal("Local", teamOverride.Label);

        var netOverride = SportsChannelClassifier.Classify(
            "Random Channel",
            "USA GENERAL",
            Catalog,
            SportsChannelOverride.ForNetwork("nfl-network"));
        Assert.Equal(SportsChannelKind.Network, netOverride.Kind);
        Assert.Equal("nfl-network", netOverride.NetworkKey);
        Assert.Equal(new[] { "nfl" }, netOverride.Leagues);

        var excludedOverride = SportsChannelClassifier.Classify(
            "[USA] ESPN",
            "USA SPORTS",
            Catalog,
            SportsChannelOverride.NotSports());
        Assert.Equal(SportsChannelKind.Excluded, excludedOverride.Kind);
    }

    [Fact]
    public void MatchupParser_StripsRankingsColonlessTimesStateParensAndDayTokens()
    {
        var ranked = MatchupNameParser.Parse(
            "NCAAB 08: #3 Houston vs. Florida State @ 20 Dec 01:00 PM ET",
            new[] { "mens-college-basketball" });
        Assert.NotNull(ranked);
        Assert.Equal("Houston", ranked!.AwaySide);
        Assert.Equal("Florida State", ranked.HomeSide);
        Assert.Equal(new PartialDate(12, 20), ranked.Date);
        Assert.Equal(new TimeOnly(13, 0), ranked.Time);

        var colonless = MatchupNameParser.Parse(
            "NCAAB 9 Illinois vs Missouri 730PM",
            new[] { "mens-college-basketball", "womens-college-basketball" });
        Assert.NotNull(colonless);
        Assert.Equal("Illinois", colonless!.AwaySide);
        Assert.Equal("Missouri", colonless.HomeSide);
        Assert.Equal(new TimeOnly(19, 30), colonless.Time);
        Assert.Null(colonless.Date);

        var stateParen = MatchupNameParser.Parse(
            "NCAAB 14: Bethany College (WV) vs. Youngstown State @ 20 Dec 02:00 PM ET",
            new[] { "mens-college-basketball" });
        Assert.NotNull(stateParen);
        Assert.Equal("Bethany College", stateParen!.AwaySide);
        Assert.Equal("Youngstown State", stateParen.HomeSide);
        Assert.Null(stateParen.FeedNote);

        var snf = MatchupNameParser.Parse("NFL   | 4k - SNF 8:20pm Lions at Vikings", new[] { "nfl" });
        Assert.NotNull(snf);
        Assert.Equal("Lions", snf!.AwaySide);
        Assert.Equal("Vikings", snf.HomeSide);
        Assert.Equal(DayOfWeek.Sunday, snf.ImpliedDayOfWeek);
        Assert.Equal(new TimeOnly(20, 20), snf.Time);
    }

    // --- MatchupResolver tests ---

    [Fact]
    public void MatchupResolver_StaleDate_ReturnsNull()
    {
        // Now is Monday Dec 21, 2026 4:45 PM ET (21:45 UTC). Game is on Dec 21 8:15 PM ET (Dec 22 01:15 UTC).
        var nowUtc = new DateTime(2026, 12, 21, 21, 45, 0, DateTimeKind.Utc);
        var game = MakeGame("nfl", "Patriots", "New England Patriots", "Chiefs", "Kansas City Chiefs",
            new DateTime(2026, 12, 22, 1, 15, 0, DateTimeKind.Utc));

        // Channel carries Dec 20 (yesterday) -> stale, must not link.
        var parsed = MatchupNameParser.Parse(
            "[NFL 16] New England Patriots @ Kansas City Chiefs | 8:15 PM ET | Dec 20",
            new[] { "nfl" });

        Assert.Null(MatchupResolver.Resolve(parsed, new[] { game }, nowUtc));
    }

    [Fact]
    public void MatchupResolver_DateOnGamesEasternDayWithinTolerance_ReturnsConfirmedLink()
    {
        var nowUtc = new DateTime(2026, 12, 21, 21, 45, 0, DateTimeKind.Utc);
        // 8:15 PM ET on Dec 21 = 01:15 UTC on Dec 22.
        var game = MakeGame("nfl", "Patriots", "New England Patriots", "Chiefs", "Kansas City Chiefs",
            new DateTime(2026, 12, 22, 1, 15, 0, DateTimeKind.Utc));

        // Channel says 9:00 PM ET Dec 21 (45 min off, within 90-min tolerance and same Eastern day).
        var parsed = MatchupNameParser.Parse(
            "[NFL 16] MNF New England Patriots @ Kansas City Chiefs | 9:00 PM ET | Dec 21",
            new[] { "nfl" });

        var resolved = MatchupResolver.Resolve(parsed, new[] { game }, nowUtc);
        Assert.NotNull(resolved);
        Assert.Same(game, resolved!.Game);
        Assert.True(resolved.Confirmed);
    }

    [Fact]
    public void MatchupResolver_DayTokenSnfOnMonday_SkipsMondayGame_WhileMnfLinks()
    {
        var mondayNowUtc = new DateTime(2026, 12, 21, 21, 45, 0, DateTimeKind.Utc);
        var mondayLionsGame = MakeGame("nfl", "Lions", "Detroit Lions", "Vikings", "Minnesota Vikings",
            new DateTime(2026, 12, 22, 1, 20, 0, DateTimeKind.Utc)); // Mon Dec 21 8:20 PM ET
        var mondayPatriotsGame = MakeGame("nfl", "Patriots", "New England Patriots", "Chiefs", "Kansas City Chiefs",
            new DateTime(2026, 12, 22, 1, 15, 0, DateTimeKind.Utc)); // Mon Dec 21 8:15 PM ET

        // SNF implies Sunday Dec 20 -> must NOT link to a Monday Dec 21 game.
        var snf = MatchupNameParser.Parse("NFL | 15 - SNF 8:20pm Lions at Vikings", new[] { "nfl" });
        Assert.Null(MatchupResolver.Resolve(snf, new[] { mondayLionsGame }, mondayNowUtc));

        // MNF implies Monday Dec 21 -> links to Monday Dec 21 Patriots @ Chiefs.
        var mnf = MatchupNameParser.Parse("NFL | 16 - MNF 8:15pm Patriots at Chiefs", new[] { "nfl" });
        var mnfResolved = MatchupResolver.Resolve(mnf, new[] { mondayPatriotsGame }, mondayNowUtc);
        Assert.NotNull(mnfResolved);
        Assert.Same(mondayPatriotsGame, mnfResolved!.Game);
        Assert.True(mnfResolved.Confirmed);
    }

    [Fact]
    public void MatchupResolver_TimeOnly_LinksOnlyWhenExactlyOneGameWithin15Min_Unconfirmed()
    {
        var nowUtc = new DateTime(2026, 12, 21, 18, 0, 0, DateTimeKind.Utc);
        // 4:25 PM ET on Dec 21 = 21:25 UTC.
        var gameAt425 = MakeGame("nfl", "Cowboys", "Dallas Cowboys", "Rams", "Los Angeles Rams",
            new DateTime(2026, 12, 21, 21, 25, 0, DateTimeKind.Utc));

        // 4:25pm vs 4:25 PM ET -> within 15 min -> unconfirmed link.
        var parsedExact = MatchupNameParser.Parse("NFL  | 14 - 4:25pm Cowboys at Rams", new[] { "nfl" });
        var resolved = MatchupResolver.Resolve(parsedExact, new[] { gameAt425 }, nowUtc);
        Assert.NotNull(resolved);
        Assert.Same(gameAt425, resolved!.Game);
        Assert.False(resolved.Confirmed);

        // 4:05pm vs 4:25 PM ET -> 20 min off (> 15 min) -> no link.
        var parsedTooFar = MatchupNameParser.Parse("NFL  | 14 - 4:05pm Cowboys at Rams", new[] { "nfl" });
        Assert.Null(MatchupResolver.Resolve(parsedTooFar, new[] { gameAt425 }, nowUtc));
    }

    [Fact]
    public void MatchupResolver_NoDateNoTime_SingleGameLinksUnconfirmed_DoubleheaderReturnsNull()
    {
        var nowUtc = new DateTime(2026, 7, 4, 16, 0, 0, DateTimeKind.Utc);
        var game1 = MakeGame("mlb", "Angels", "Los Angeles Angels", "Athletics", "Athletics",
            new DateTime(2026, 7, 4, 17, 5, 0, DateTimeKind.Utc)); // 1:05 PM EDT
        var game2 = MakeGame("mlb", "Angels", "Los Angeles Angels", "Athletics", "Athletics",
            new DateTime(2026, 7, 4, 23, 10, 0, DateTimeKind.Utc)); // 7:10 PM EDT

        var parsed = MatchupNameParser.Parse("MLB 05: Angels at Athletics", new[] { "mlb" });

        // Single game today -> unconfirmed link.
        var single = MatchupResolver.Resolve(parsed, new[] { game1 }, nowUtc);
        Assert.NotNull(single);
        Assert.Same(game1, single!.Game);
        Assert.False(single.Confirmed);

        // Doubleheader (2 games today) without time -> no link.
        Assert.Null(MatchupResolver.Resolve(parsed, new[] { game1, game2 }, nowUtc));
    }

    [Fact]
    public void MatchupResolver_NonEasternZoneAndYearRollover()
    {
        // Now is Jan 1, 2027 02:00 UTC (Dec 31, 2026 9:00 PM ET).
        // Game is Jan 2, 2027 01:00 UTC (Jan 1, 2027 8:00 PM ET = 5:00 PM PT).
        var nowUtc = new DateTime(2027, 1, 1, 2, 0, 0, DateTimeKind.Utc);
        var game = MakeGame("nba", "Lakers", "Los Angeles Lakers", "Celtics", "Boston Celtics",
            new DateTime(2027, 1, 2, 1, 0, 0, DateTimeKind.Utc));

        var parsed = MatchupNameParser.Parse(
            "[NBA 01] Lakers @ Celtics | 5:00 PM PT | Jan 1",
            new[] { "nba" });
        Assert.NotNull(parsed);
        Assert.Equal("America/Los_Angeles", parsed!.TimeZoneId);
        Assert.Equal(new PartialDate(1, 1), parsed.Date);

        var resolved = MatchupResolver.Resolve(parsed, new[] { game }, nowUtc);
        Assert.NotNull(resolved);
        Assert.Same(game, resolved!.Game);
        Assert.True(resolved.Confirmed);
    }

    private static ScheduledGame MakeGame(
        string leagueId,
        string awayNick,
        string awayFull,
        string homeNick,
        string homeFull,
        DateTime startUtc)
    {
        return new ScheduledGame(
            leagueId,
            $"{awayNick} @ {homeNick}",
            startUtc,
            new[] { GameMatcher.Normalize(awayNick), GameMatcher.Normalize(awayFull) },
            new[] { GameMatcher.Normalize(homeNick), GameMatcher.Normalize(homeFull) });
    }
}
