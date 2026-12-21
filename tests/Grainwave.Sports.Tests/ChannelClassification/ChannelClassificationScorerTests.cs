// SPDX-License-Identifier: AGPL-3.0-or-later

using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Text.Json.Serialization;
using Xunit;
using Xunit.Abstractions;

namespace Grainwave.Sports.Tests.ChannelClassification;

/// <summary>
/// Scorer tests and the baseline/target harness for the future sports channel classifier.
/// The real-lineup tests read <c>Fixtures/lineup/20261221/lineup.json</c> and
/// <c>ground-truth.json</c> (written by hand, same order as the lineup).
/// </summary>
public sealed class ChannelClassificationScorerTests
{
    private static readonly string FixturesDir = Path.Combine(AppContext.BaseDirectory, "Fixtures");
    private static readonly string LineupFixturesDir = Path.Combine(FixturesDir, "lineup", "20261221");

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNameCaseInsensitive = true,
        NumberHandling = JsonNumberHandling.AllowReadingFromString,
    };

    private readonly ITestOutputHelper _output;

    public ChannelClassificationScorerTests(ITestOutputHelper output)
    {
        _output = output;
    }

    [Fact]
    public void Baseline_CurrentGatewayBehaviour()
    {
        var fixture = LoadFixture();

        Assert.Equal(2393, fixture.Lineup.Count);
        Assert.Equal(fixture.Lineup.Count, fixture.Truth.Count);
        Assert.Equal(fixture.Lineup.Select(l => l.Name), fixture.Truth.Select(t => t.Name));

        var report = ChannelClassificationScorer.Score(fixture.Truth, BaselineClassify);
        _output.WriteLine(report.ToString());
    }

    [Fact]
    public void Targets_SportsChannelClassifier()
    {
        var fixture = LoadFixture();
        var catalog = EspnTeamFixtureLoader.LoadCatalog();
        var teamByKey = catalog.Teams.ToDictionary(
            t => (t.League.ToLowerInvariant(), t.EspnId),
            t => t.DisplayName);
        var (nowUtc, espnGames, _) = EspnTeamFixtureLoader.LoadScheduleFixture(catalog);

        ScorerPrediction ClassifyForScorer(ScorerChannel channel)
        {
            if (IsTeamarr(channel))
            {
                return new ScorerPrediction("teamarr", Array.Empty<string>(), null, null);
            }

            var result = SportsChannelClassifier.Classify(channel.Name, channel.Group, catalog);
            var kind = result.Kind switch
            {
                SportsChannelKind.Team => "team",
                SportsChannelKind.Network => "network",
                SportsChannelKind.Matchup => "matchup",
                _ => "none",
            };

            string? teamName = null;
            if (result.Kind == SportsChannelKind.Team
                && result.Leagues.Count > 0
                && result.EspnTeamId is not null
                && teamByKey.TryGetValue((result.Leagues[0].ToLowerInvariant(), result.EspnTeamId), out var display))
            {
                teamName = display;
            }

            // Ground-truth rows use shorthand college ids (ncaam/ncaaw/ncaaf); translate canonical Leagues.cs ids.
            var scorerLeagues = result.Leagues.Select(ToGroundTruthLeagueId).ToArray();
            return new ScorerPrediction(kind, scorerLeagues, teamName, result.NetworkKey);
        }

        var report = ChannelClassificationScorer.Score(fixture.Truth, ClassifyForScorer);
        _output.WriteLine(report.ToString());

        Assert.Equal(1.0, report.Group("NBA TEAMS").Recall ?? 0.0, 3);
        Assert.Equal(1.0, report.Group("NFL TEAMS").Recall ?? 0.0, 3);
        Assert.True(
            (report.Group("USA | NFL Teams 🏈").Recall ?? 0.0) >= 0.90,
            $"USA | NFL Teams recall was {report.Group("USA | NFL Teams 🏈").Recall:F3}");
        Assert.True(
            (report.Group("USA | NFL Teams Backup 🏈").Recall ?? 0.0) >= 0.90,
            $"USA | NFL Teams Backup recall was {report.Group("USA | NFL Teams Backup 🏈").Recall:F3}");
        Assert.Equal(0, report.FalseTeamMatches);

        // Matchup channels whose truth says linkExpected == false must still classify as matchup,
        // and must NOT link to a game when resolved against the schedule fixture.
        var linkedCount = 0;
        for (var i = 0; i < fixture.Truth.Count; i++)
        {
            var truth = fixture.Truth[i];
            if (!string.Equals(truth.Kind, "matchup", StringComparison.Ordinal))
            {
                continue;
            }

            var channel = ToChannel(truth);
            var classified = SportsChannelClassifier.Classify(channel.Name, channel.Group, catalog);
            Assert.Equal(SportsChannelKind.Matchup, classified.Kind);

            var parsed = MatchupNameParser.Parse(channel.Name, classified.Leagues);
            Assert.NotNull(parsed);

            var resolution = MatchupResolver.Resolve(parsed, espnGames, nowUtc);
            if (truth.LinkExpected == false)
            {
                Assert.Null(resolution);
            }
            else if (resolution is not null)
            {
                linkedCount++;
            }
        }

        // At least the real Dec 21 ESPN matchups (MNF + 2 NCAAF bowl games) link.
        Assert.True(linkedCount >= 4, $"Expected at least 4 linked Dec 21 ESPN matchup channels, got {linkedCount}");
    }

    [Fact]
    public void Score_TeamPredictions_CountTruePositivesAndGroupRecall()
    {
        var rows = new List<GroundTruthRow>
        {
            MakeRow(1, "NBA TEAMS", "team", "Atlanta Hawks", new[] { "nba" }),
            MakeRow(2, "NFL TEAMS", "team", "Buffalo Bills", new[] { "nfl" }),
            MakeRow(3, "USA | NFL Teams 🏈", "team", "Kansas City Chiefs", new[] { "nfl" }),
            MakeRow(4, "USA | NFL Teams Backup 🏈", "team", "Dallas Cowboys", new[] { "nfl" }),
            MakeRow(5, "USA SPORTS", "network", null, new[] { "nfl" }, network: "espn"),
            MakeRow(6, "USA SPORTS", "matchup", null, new[] { "nba" }),
            MakeRow(7, "USA GENERAL", "none", null, Array.Empty<string>()),
            MakeRow(8, "Live Sports | NFL", "teamarr", null, Array.Empty<string>()),
        };

        var report = ChannelClassificationScorer.Score(rows, channel => channel.Number switch
        {
            1 => Prediction("team", new[] { "nba" }, team: "atlanta hawks"),
            2 => Prediction("team", new[] { "nfl" }, team: "Buffalo Bills"),
            3 => Prediction("team", new[] { "nfl" }, team: "Kansas City Chiefs"),
            4 => Prediction("team", new[] { "nfl" }, team: "Dallas Cowboys"),
            5 => Prediction("network", new[] { "nfl" }, network: "ESPN"),
            6 => Prediction("matchup", new[] { "nba" }),
            7 => Prediction("none", Array.Empty<string>()),
            _ => Prediction("teamarr", Array.Empty<string>()),
        });

        var team = report.Kinds("team");
        Assert.Equal(4, team.TruePositives);
        Assert.Equal(0, team.FalsePositives);
        Assert.Equal(0, team.FalseNegatives);
        Assert.Equal(1.0, team.Precision, 3);
        Assert.Equal(1.0, team.Recall, 3);
        Assert.Equal(1, report.Kinds("network").TruePositives);
        Assert.Equal(1, report.Kinds("matchup").TruePositives);
        Assert.Equal(1, report.Kinds("none").TruePositives);
        Assert.Equal(1, report.Kinds("teamarr").TruePositives);
        Assert.Equal(0, report.FalseTeamMatches);

        Assert.Equal((1, 1), Counter(report.Group("NBA TEAMS")));
        Assert.Equal((1, 1), Counter(report.Group("NFL TEAMS")));
        Assert.Equal((1, 1), Counter(report.Group("USA | NFL Teams 🏈")));
        Assert.Equal((1, 1), Counter(report.Group("USA | NFL Teams Backup 🏈")));
    }

    [Fact]
    public void Score_WrongTeam_IsFalsePositiveFalseNegativeAndFalseTeamMatch()
    {
        var rows = new List<GroundTruthRow>
        {
            MakeRow(1, "NBA TEAMS", "team", "Boston Celtics", new[] { "nba" }),
        };

        var report = ChannelClassificationScorer.Score(
            rows,
            _ => Prediction("team", new[] { "nba" }, team: "Los Angeles Lakers"));

        var team = report.Kinds("team");
        Assert.Equal(0, team.TruePositives);
        Assert.Equal(1, team.FalsePositives);
        Assert.Equal(1, team.FalseNegatives);
        Assert.Equal(0.0, team.Precision, 3);
        Assert.Equal(0.0, team.Recall, 3);
        Assert.Equal(1, report.FalseTeamMatches);
        Assert.Equal((0, 1), Counter(report.Group("NBA TEAMS")));
    }

    [Fact]
    public void Score_MissedTeamAndFalseTeamOnNone_AreCountedEachWay()
    {
        var rows = new List<GroundTruthRow>
        {
            MakeRow(1, "NFL TEAMS", "team", "Buffalo Bills", new[] { "nfl" }),
            MakeRow(2, "USA GENERAL", "none", null, Array.Empty<string>()),
        };

        var report = ChannelClassificationScorer.Score(rows, channel => channel.Number == 1
            ? Prediction("none", Array.Empty<string>())
            : Prediction("team", new[] { "nfl" }, team: "Buffalo Bills"));

        var team = report.Kinds("team");
        Assert.Equal(0, team.TruePositives);
        Assert.Equal(1, team.FalsePositives);
        Assert.Equal(1, team.FalseNegatives);
        Assert.Equal(1, report.FalseTeamMatches);

        var none = report.Kinds("none");
        Assert.Equal(0, none.TruePositives);
        Assert.Equal(1, none.FalsePositives);
        Assert.Equal(1, none.FalseNegatives);

        Assert.Equal((0, 1), Counter(report.Group("NFL TEAMS")));
    }

    [Fact]
    public void Score_NetworkAndMatchup_RequireKeyAndLeagueOverlap()
    {
        var rows = new List<GroundTruthRow>
        {
            MakeRow(1, "USA SPORTS", "network", null, new[] { "nhl" }, network: "espn"),
            MakeRow(2, "USA SPORTS", "network", null, new[] { "nba" }, network: "espn"),
            MakeRow(3, "USA SPORTS", "network", null, new[] { "mlb" }, network: "mlb-network"),
            MakeRow(4, "USA SPORTS", "matchup", null, new[] { "nba" }),
            MakeRow(5, "USA SPORTS", "matchup", null, new[] { "nba" }),
            MakeRow(6, "Live Sports | NFL", "teamarr", null, Array.Empty<string>()),
        };

        var report = ChannelClassificationScorer.Score(rows, channel => channel.Number switch
        {
            1 => Prediction("network", new[] { "nfl" }, network: "espn"),
            2 => Prediction("network", new[] { "nba" }, network: "tnt"),
            3 => Prediction("network", new[] { "mlb" }, network: "MLB-NETWORK"),
            4 => Prediction("matchup", new[] { "nfl" }),
            5 => Prediction("matchup", new[] { "NBA" }),
            _ => Prediction("matchup", Array.Empty<string>()),
        });

        var network = report.Kinds("network");
        Assert.Equal(1, network.TruePositives);
        Assert.Equal(2, network.FalsePositives);
        Assert.Equal(2, network.FalseNegatives);

        var matchup = report.Kinds("matchup");
        Assert.Equal(1, matchup.TruePositives);
        Assert.Equal(2, matchup.FalsePositives);
        Assert.Equal(1, matchup.FalseNegatives);

        var teamarr = report.Kinds("teamarr");
        Assert.Equal(0, teamarr.TruePositives);
        Assert.Equal(1, teamarr.FalseNegatives);
        Assert.Equal(0, report.FalseTeamMatches);
    }

    private static (int Hits, int Total) Counter(GroupRecall group) => (group.Hits, group.Total);

    private static bool IsTeamarr(ScorerChannel channel)
    {
        var group = channel.Group?.Trim();
        var tvgId = channel.TvgId?.Trim();
        return (!string.IsNullOrEmpty(group)
                && group.StartsWith("Live Sports", StringComparison.OrdinalIgnoreCase))
            || (!string.IsNullOrEmpty(tvgId)
                && tvgId.StartsWith("teamarr-event-", StringComparison.OrdinalIgnoreCase))
            || (channel.Number >= 7000 && channel.Number <= 7999);
    }

    private static string ToGroundTruthLeagueId(string leagueId) => leagueId.ToLowerInvariant() switch
    {
        "college-football" => "ncaaf",
        "mens-college-basketball" => "ncaam",
        "womens-college-basketball" => "ncaaw",
        _ => leagueId,
    };

    private static ScorerPrediction BaselineClassify(ScorerChannel channel)
    {
        return IsTeamarr(channel)
            ? new ScorerPrediction("teamarr", Array.Empty<string>(), null, null)
            : new ScorerPrediction("none", Array.Empty<string>(), null, null);
    }

    private static ScorerChannel ToChannel(GroundTruthRow row)
        => new(row.Number, row.TvgId, row.Group, row.Name);

    private static GroundTruthRow MakeRow(
        double number,
        string group,
        string kind,
        string? team,
        IReadOnlyList<string> leagues,
        string? network = null)
        => new()
        {
            Number = number,
            TvgId = number.ToString(CultureInfo.InvariantCulture),
            Name = $"channel {number}",
            Group = group,
            Kind = kind,
            Leagues = leagues,
            Team = team,
            Network = network,
            LinkExpected = null,
            Reason = "unit test",
        };

    private static ScorerPrediction Prediction(
        string kind,
        IReadOnlyList<string> leagues,
        string? team = null,
        string? network = null)
        => new(kind, leagues, team, network);

    private static Fixture LoadFixture()
    {
        var lineupPath = Path.Combine(LineupFixturesDir, "lineup.json");
        Assert.True(File.Exists(lineupPath), $"lineup fixture missing at {lineupPath}");
        var lineup = Deserialize<List<LineupRow>>(lineupPath);
        Assert.NotNull(lineup);
        Assert.NotEmpty(lineup!);

        var truthPath = Path.Combine(LineupFixturesDir, "ground-truth.json");
        Assert.True(
            File.Exists(truthPath),
            $"ground-truth fixture missing at {truthPath}; expected the hand-labelled ground truth for the 20261221 lineup (array in lineup order).");
        var truth = Deserialize<List<GroundTruthRow>>(truthPath);
        Assert.NotNull(truth);
        Assert.NotEmpty(truth!);

        Assert.True(
            truth!.Count == lineup!.Count,
            $"ground-truth.json has {truth.Count} rows but lineup.json has {lineup.Count} rows");

        var enriched = new List<GroundTruthRow>(truth.Count);
        for (var i = 0; i < truth.Count; i++)
        {
            enriched.Add(truth[i] with { TvgId = lineup[i].TvgId });
        }

        return new Fixture(lineup, enriched);
    }

    private static T? Deserialize<T>(string path)
    {
        var json = File.ReadAllText(path);
        return JsonSerializer.Deserialize<T>(json, JsonOptions);
    }

    private sealed record LineupRow(double Number, string TvgId, string Group, string Name);

    private sealed record Fixture(IReadOnlyList<LineupRow> Lineup, IReadOnlyList<GroundTruthRow> Truth);
}
