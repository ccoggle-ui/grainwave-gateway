// SPDX-License-Identifier: AGPL-3.0-or-later

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace Grainwave.Sports.Tests;

/// <summary>
/// Guide titles that name a game ESPN does not have at that time, run through the game index and the
/// schedule catalog. Titles and times come from the 2026-12-22 live guide.
/// </summary>
public sealed class GuideReplayTests : IDisposable
{
    private const string PatriotsAtChiefs = "NFL Football: New England Patriots at Kansas City Chiefs";

    private static readonly DateTimeOffset Now = new(2026, 12, 22, 0, 43, 0, TimeSpan.Zero);
    private static readonly DateTimeOffset Kickoff = new(2026, 12, 22, 1, 15, 0, TimeSpan.Zero);
    private static readonly DateTimeOffset ReplayStart = new(2026, 12, 22, 5, 15, 0, TimeSpan.Zero);

    private readonly string _dataDirectory = Path.Combine(Path.GetTempPath(), "grainwave-replay-" + Guid.NewGuid().ToString("N"));
    private readonly HttpClient _http = new(new NoNetworkHandler());
    private readonly LeagueScheduleService _leagueSchedules;
    private readonly ScheduleCatalog _catalog;

    public GuideReplayTests()
    {
        var time = new FixedTimeProvider();
        _leagueSchedules = new LeagueScheduleService(new SingleClientFactory(_http), NullLogger<LeagueScheduleService>.Instance, timeProvider: time);
        _catalog = new ScheduleCatalog(_leagueSchedules, NullLogger<ScheduleCatalog>.Instance, _dataDirectory, time);
    }

    public void Dispose()
    {
        _catalog.Dispose();
        _leagueSchedules.Dispose();
        _http.Dispose();
        if (Directory.Exists(_dataDirectory))
        {
            Directory.Delete(_dataDirectory, recursive: true);
        }
    }

    [Theory]
    [InlineData(PatriotsAtChiefs)]
    [InlineData("NFL Football: Kansas City Chiefs vs. New England Patriots")]
    public void Replay_IsNotAGame_AndDoesNotJoinTheRealOne(string title)
    {
        var games = Publish([Airing("live", PatriotsAtChiefs, Kickoff), Airing("replay", title, ReplayStart)], [PatriotsChiefs()]);

        var game = Assert.Single(games);
        Assert.Equal("espn:1", game.Id);
        Assert.Equal("live", Assert.Single(game.Channels).Id);
    }

    [Fact]
    public void ReplayPublishedBeforeItsEspnDay_DisappearsWhenTheDayArrives()
    {
        GameGuideProgramme[] airings = [Airing("replay", PatriotsAtChiefs, ReplayStart)];
        Assert.StartsWith("t:", Assert.Single(Publish(airings, [])).Id, StringComparison.Ordinal);

        Assert.True(_catalog.ApplyDaysRefreshed([Day(PatriotsChiefs())]));

        var game = Assert.Single(_catalog.Current!.Games);
        Assert.Equal("espn:1", game.Id);
        Assert.Empty(game.Channels);
    }

    [Theory]
    [InlineData("none")]
    [InlineData("later")]
    [InlineData("over a day earlier")]
    [InlineData("postponed")]
    [InlineData("other opponent")]
    public void TitleOnlyGame_WithoutAnEarlierEspnGame_Survives(string espn)
    {
        ScheduledGame[] schedule = espn switch
        {
            "later" => [PatriotsChiefs(ReplayStart.AddHours(5))],
            "over a day earlier" => [PatriotsChiefs(ReplayStart.AddHours(-24.5))],
            "postponed" => [PatriotsChiefs() with { State = "postponed" }],
            "other opponent" => [PatriotsChiefs() with { HomeNames = ["buffalo bills", "bills"], Home = new ScheduledTeam("2", "Buffalo Bills", "BUF") }],
            _ => [],
        };

        var games = Publish([Airing("a", PatriotsAtChiefs, ReplayStart)], schedule);

        var game = Assert.Single(games, g => g.Id.StartsWith("t:", StringComparison.Ordinal));
        Assert.Equal("nfl", game.League);
        Assert.Equal(ReplayStart.UtcDateTime, game.StartUtc);
    }

    [Fact]
    public void BackToBack_WithBothGamesOnEspn_KeepsEachChannelOnItsOwnGame()
    {
        const string title = "NBA Basketball: Philadelphia 76ers at Charlotte Hornets";
        var first = new ScheduledGame(
            "nba",
            "PHI @ CHA",
            Now.UtcDateTime,
            ["philadelphia 76ers", "76ers"],
            ["charlotte hornets", "hornets"],
            "10",
            new ScheduledTeam("20", "Philadelphia 76ers", "PHI"),
            new ScheduledTeam("30", "Charlotte Hornets", "CHA"),
            "in");
        var second = first with { StartUtc = Now.UtcDateTime.AddHours(23), EventId = "11", State = "pre" };

        var games = Publish([Airing("a", title, Now), Airing("b", title, Now.AddHours(23))], [first, second]);

        Assert.Equal(["espn:10", "espn:11"], games.Select(g => g.Id));
        Assert.Equal(["a", "b"], games.Select(g => Assert.Single(g.Channels).Id));
    }

    [Fact]
    public void MultiLineTitles_TakeTheTeamsFromTheMatchupLine_AndAreNotLaLiga()
    {
        var games = Publish(
            [
                Airing("a", "Primeira Liga Soccer\nRio Ave FC vs. Benfica", ReplayStart),
                Airing("b", "F\u00fatbol Portugu\u00e9s Primeira Liga\r\nRio Ave FC vs. Benfica", ReplayStart),
            ],
            []);

        var game = Assert.Single(games);
        Assert.Equal("Rio Ave FC", game.Away?.Name);
        Assert.Equal("Benfica", game.Home?.Name);
        Assert.Equal("ligaportugal", game.League);
        Assert.Equal("Liga Portugal", game.LeagueName);
        Assert.Equal(2, game.Channels.Count);
    }

    [Theory]
    [InlineData("Liga MX Soccer\nCruz Azul vs. Toluca")]
    [InlineData("F\u00fatbol Mexicano Primera Divisi\u00f3n\nCruz Azul vs. Toluca")]
    public void MexicanLeagueTitles_AreNotLaLiga(string title)
    {
        var game = Assert.Single(Publish([Airing("a", title, ReplayStart)], []));

        Assert.Equal("ligamx", game.League);
        Assert.Equal("Liga MX", game.LeagueName);
    }

    [Theory]
    [InlineData("https://a.espncdn.com/i/teamlogos/nba/500/utah.png", "/i/teamlogos/nba/500-dark/utah.png")]
    [InlineData("https://a.espncdn.com/combiner/i?img=%2Fi%2Fteamlogos%2Fnba%2F500%2Futah.png&w=40", "/i/teamlogos/nba/500-dark/utah.png")]
    [InlineData("https://a.espncdn.com/i/teamlogos/nba/utah.png", null)]
    [InlineData("https://logos.example.com/nba/500/utah.png", null)]
    [InlineData(null, null)]
    public void DarkLogo_ExistsOnlyForEspnLogosWithASizeSegment(string? logo, string? darkPath)
    {
        Assert.Equal(
            darkPath is null ? null : $"https://a.espncdn.com/combiner/i?img={darkPath}&w=160&h=160",
            LeagueScheduleService.ToDarkLogoUrl(logo));
    }

    private IReadOnlyList<CatalogGame> Publish(GameGuideProgramme[] programmes, ScheduledGame[] schedule)
    {
        var channels = programmes
            .Select((p, i) => new GameGuideChannel(p.ChannelId, "1", "[USA] SPORTS " + p.ChannelId, null, null, null, i))
            .ToArray();
        var index = GameIndex.Build(channels, programmes, [], schedule, Now);
        var window = new EspnWindowResult(schedule.Select(g => Day(g)).ToArray(), false, _leagueSchedules.GetHealth());
        return _catalog.PublishBuild(index.Games, window, Now.UtcDateTime).Games;
    }

    private static EspnDayResult Day(ScheduledGame game)
        => new(
            Leagues.All.Single(l => l.Id == game.LeagueId),
            string.Empty,
            DateOnly.FromDateTime(game.StartUtc.AddHours(-5)),
            EspnFetchStatus.Ok,
            [game],
            Now.UtcDateTime);

    private static ScheduledGame PatriotsChiefs(DateTimeOffset? start = null)
        => new(
            "nfl",
            "NE @ KC",
            (start ?? Kickoff).UtcDateTime,
            ["new england patriots", "patriots", "ne"],
            ["kansas city chiefs", "chiefs", "kc"],
            "1",
            new ScheduledTeam("17", "New England Patriots", "NE"),
            new ScheduledTeam("12", "Kansas City Chiefs", "KC"),
            "pre");

    private static GameGuideProgramme Airing(string channelId, string title, DateTimeOffset start)
        => new(channelId, title, null, null, start, start.AddHours(3));

    private sealed class FixedTimeProvider : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => Now;
    }

    private sealed class SingleClientFactory(HttpClient client) : IHttpClientFactory
    {
        public HttpClient CreateClient(string name) => client;
    }

    private sealed class NoNetworkHandler : HttpMessageHandler
    {
        protected override System.Threading.Tasks.Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request,
            System.Threading.CancellationToken cancellationToken)
            => System.Threading.Tasks.Task.FromResult(new HttpResponseMessage(HttpStatusCode.NotFound));
    }
}
