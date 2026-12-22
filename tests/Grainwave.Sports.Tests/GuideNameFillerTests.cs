// SPDX-License-Identifier: AGPL-3.0-or-later

using System;
using System.Collections.Generic;
using System.Linq;
using Xunit;

namespace Grainwave.Sports.Tests;

/// <summary>
/// Matchup channels whose guide only repeats the channel name in back-to-back 4-hour blocks. Names,
/// block times and "now" come from the 2026-12-22T00:43Z live capture (Monday evening, US time).
/// </summary>
public sealed class GuideNameFillerTests
{
    private const string StaleSnf = "NFL   | 4k - SNF 8:20pm Lions at Vikings";
    private const string TonightMnf = "[NFL 16] MNF New England Patriots @ Kansas City Chiefs | 8:15 PM ET | Dec 21";
    private const string StaleMls = "MLS 01 | Vancouver Whitecaps FC vs. New England Revolution (English) @ 18 Dec 08:25 PM ET";

    private static readonly DateTimeOffset Now = new(2026, 12, 22, 0, 43, 0, TimeSpan.Zero);
    private static readonly DateTimeOffset MnfKickoff = new(2026, 12, 22, 1, 15, 0, TimeSpan.Zero);

    private static readonly ScheduledGame MnfGame = new(
        "nfl",
        "NE @ KC",
        MnfKickoff.UtcDateTime,
        ["new england patriots", "patriots", "ne"],
        ["kansas city chiefs", "chiefs", "kc"],
        "401873139",
        new ScheduledTeam("17", "New England Patriots", "NE"),
        new ScheduledTeam("12", "Kansas City Chiefs", "KC"),
        "pre");

    [Theory]
    [InlineData(StaleSnf)]
    [InlineData(StaleMls)]
    public void FillerNamingAPastGame_ProducesNothing(string name)
    {
        Assert.Empty(Build([Channel("a", name)], Filler("a", name), [MnfGame]));
    }

    [Fact]
    public void SingleNameTitledBlock_WithAPastDate_ProducesNothing()
    {
        Assert.Empty(Build([Channel("a", StaleMls)], [Block("a", StaleMls, Now.AddHours(1), 4)], []));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void FillerNamingTonightsGame_LinksItsEspnGameOnce_WithoutTheBlockTimes(bool classified)
    {
        var games = Build([Channel("a", TonightMnf)], Filler("a", TonightMnf), [MnfGame], classified);

        var game = Assert.Single(games);
        Assert.Equal("espn:401873139", game.Id);
        Assert.Null(game.EndUtc);
        var link = Assert.Single(game.Channels!);
        Assert.Equal("event", link.Source);
        Assert.True(link.Confirmed);
        Assert.Equal(MnfKickoff, link.AirStartUtc);
    }

    [Fact]
    public void FillerNamingAnUpcomingGameEspnLacks_IsOneGameAtTheStatedTime()
    {
        const string english = "MLS 01 | Vancouver Whitecaps FC vs. New England Revolution (English) @ 21 Dec 10:25 PM ET";
        const string spanish = "MLS 02 | Vancouver Whitecaps FC vs. New England Revolution (Spanish) @ 21 Dec 10:25 PM ET";

        var games = Build(
            [Channel("a", english), Channel("b", spanish)],
            [.. Filler("a", english), .. Filler("b", spanish)],
            []);

        var game = Assert.Single(games);
        Assert.StartsWith("t:", game.Id, StringComparison.Ordinal);
        Assert.Equal("mls", game.League);
        Assert.Equal("Vancouver Whitecaps FC", game.AwayTeam);
        Assert.Equal("New England Revolution", game.HomeTeam);
        Assert.Equal(new DateTimeOffset(2026, 12, 22, 3, 25, 0, TimeSpan.Zero), game.StartUtc);
        Assert.Equal(["a", "b"], game.Channels!.Select(c => c.ChannelId).Order());
        Assert.All(game.Channels!, c => Assert.Equal("event", c.Source));
    }

    [Fact]
    public void Filler_JoinsTheTitleDerivedGameFromAnotherChannelsGuide()
    {
        // The filler channel comes first and the real airing starts with a pregame show.
        var airing = Block("b", "NFL Football: New England Patriots at Kansas City Chiefs", MnfKickoff.AddMinutes(-30), 4);

        var games = Build(
            [Channel("a", TonightMnf), Channel("b", "[USA] ESPN")],
            [.. Filler("a", TonightMnf), airing],
            []);

        var game = Assert.Single(games);
        Assert.Equal(airing.StartUtc, game.StartUtc);
        Assert.Equal(airing.EndUtc, game.EndUtc);
        Assert.Equal(["linear", "event"], game.Channels!.Select(c => c.Source));
    }

    [Fact]
    public void FillerWhoseStatedTimeDisagreesWithEspn_DoesNotInventASecondGame()
    {
        var delayed = MnfGame with { StartUtc = MnfKickoff.UtcDateTime.AddHours(3) };

        Assert.Empty(Build([Channel("a", TonightMnf)], Filler("a", TonightMnf), [delayed]));
    }

    [Fact]
    public void TitleDerivedGames_WithoutAnEspnMatch_Survive()
    {
        var hornets = Block("a", "NBA Basketball: Philadelphia 76ers at Charlotte Hornets", Now.AddHours(4), 2);
        var benfica = Block("b", "Primeira Liga Soccer: Rio Ave FC vs. Benfica", Now.AddHours(-1), 2);

        // One block titled like its channel is a real airing, not filler.
        const string single = "NBA 03: Golden State Warriors at Milwaukee Bucks";
        var warriors = Block("c", single, Now.AddHours(2), 3);

        var games = Build(
            [Channel("a", "[USA] NBA TV"), Channel("b", "[USA] GOLTV"), Channel("c", single)],
            [hornets, benfica, warriors],
            []);

        Assert.Equal(3, games.Count);
        foreach (var airing in new[] { hornets, benfica, warriors })
        {
            var game = Assert.Single(games, g => g.Title == airing.Title);
            Assert.Equal(airing.StartUtc, game.StartUtc);
            Assert.Equal(airing.EndUtc, game.EndUtc);
            Assert.Equal("linear", Assert.Single(game.Channels!).Source);
        }
    }

    [Theory]
    [InlineData("NFL Football: SNF 8:20pm Lions at Vikings", "Lions", "Vikings")]
    [InlineData("NFL   | 4k - SNF 8:20pm Lions at Vikings", "Lions", "Vikings")]
    [InlineData(TonightMnf, "New England Patriots", "Kansas City Chiefs")]
    [InlineData(StaleMls, "Vancouver Whitecaps FC", "New England Revolution")]
    [InlineData("NFL Football : Kansas City Chiefs at Buffalo Bills", "Kansas City Chiefs", "Buffalo Bills")]
    public void SidesNeverKeepTheStatedKickoff(string title, string away, string home)
    {
        var airing = Block("a", title, Now.AddHours(1), 3);

        var game = Assert.Single(Build([Channel("a", "[USA] SPORTS 1")], [airing], []));

        Assert.Equal(away, game.AwayTeam);
        Assert.Equal(home, game.HomeTeam);
    }

    private static IReadOnlyList<ChannelGame> Build(
        IReadOnlyList<GameGuideChannel> channels,
        IReadOnlyList<GameGuideProgramme> programmes,
        IReadOnlyList<ScheduledGame> schedule,
        bool classified = true)
    {
        var classifications = classified
            ? channels.ToDictionary(
                c => c.ChannelId,
                c => SportsChannelClassifier.Classify(c.Name, c.Group, SportsTeamCatalog.Empty))
            : null;
        return GameIndex.Build(channels, programmes, [], schedule, Now, classifications: classifications).Games;
    }

    private static GameGuideChannel Channel(string id, string name) => new(id, "1", name, null, null, null, 0);

    private static GameGuideProgramme Block(string channelId, string title, DateTimeOffset start, double hours)
        => new(channelId, title, null, null, start, start.AddHours(hours));

    private static GameGuideProgramme[] Filler(string channelId, string title)
        => Enumerable.Range(0, 4)
            .Select(i => Block(channelId, title, new DateTimeOffset(2026, 12, 21, 20, 0, 0, TimeSpan.Zero).AddHours(4 * i), 4))
            .ToArray();
}
