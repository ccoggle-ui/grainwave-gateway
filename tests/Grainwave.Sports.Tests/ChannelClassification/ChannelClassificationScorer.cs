// SPDX-License-Identifier: AGPL-3.0-or-later

using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text;

namespace Grainwave.Sports.Tests.ChannelClassification;

/// <summary>A channel from the lineup fixture, in the shape the classifier sees.</summary>
public sealed record ScorerChannel(double Number, string TvgId, string Group, string Name);

/// <summary>The classifier's output. <paramref name="Kind"/> uses the ground-truth kind strings.</summary>
public sealed record ScorerPrediction(
    string Kind,
    IReadOnlyList<string> Leagues,
    string? Team,
    string? Network);

/// <summary>
/// One row of the hand-labelled ground truth (Fixtures/lineup/20261221/ground-truth.json).
/// <see cref="TvgId"/> is not in the JSON; tests fill it from the lineup so the classifier sees it.
/// </summary>
public sealed record GroundTruthRow
{
    public double Number { get; init; }

    public string Name { get; init; } = string.Empty;

    public string Group { get; init; } = string.Empty;

    public string Kind { get; init; } = "none";

    public IReadOnlyList<string> Leagues { get; init; } = Array.Empty<string>();

    public string? Team { get; init; }

    public string? Network { get; init; }

    public bool? LinkExpected { get; init; }

    public string Reason { get; init; } = string.Empty;

    public string TvgId { get; init; } = string.Empty;
}

/// <summary>Precision/recall counters for one kind.</summary>
public sealed record KindScore(string Kind, int TruePositives, int FalsePositives, int FalseNegatives)
{
    public double Precision => TruePositives + FalsePositives == 0
        ? 0.0
        : (double)TruePositives / (TruePositives + FalsePositives);

    public double Recall => TruePositives + FalseNegatives == 0
        ? 0.0
        : (double)TruePositives / (TruePositives + FalseNegatives);
}

/// <summary>Team recall for one of the team-channel groups.</summary>
public sealed record GroupRecall(string Group, int Hits, int Total)
{
    public double? Recall => Total == 0 ? null : (double)Hits / Total;
}

/// <summary>The full scoring result.</summary>
public sealed class ScoreReport
{
    private static readonly string[] KindOrder = { "teamarr", "team", "matchup", "network", "none" };

    internal ScoreReport(
        IReadOnlyDictionary<string, KindScore> byKind,
        int falseTeamMatches,
        IReadOnlyList<GroupRecall> groupRecalls)
    {
        ByKind = byKind;
        FalseTeamMatches = falseTeamMatches;
        GroupRecalls = groupRecalls;
    }

    public IReadOnlyDictionary<string, KindScore> ByKind { get; }

    public int FalseTeamMatches { get; }

    public IReadOnlyList<GroupRecall> GroupRecalls { get; }

    public KindScore Kinds(string kind) => ByKind.TryGetValue(kind, out var score)
        ? score
        : new KindScore(kind, 0, 0, 0);

    public GroupRecall Group(string group) => GroupRecalls.First(
        g => string.Equals(g.Group, group, StringComparison.OrdinalIgnoreCase));

    public override string ToString()
    {
        var sb = new StringBuilder();
        sb.AppendLine(string.Format(
            CultureInfo.InvariantCulture,
            "{0,-10} {1,5} {2,5} {3,5} {4,10} {5,8}",
            "Kind", "TP", "FP", "FN", "Precision", "Recall"));
        sb.AppendLine(new string('-', 47));
        foreach (var kind in KindOrder)
        {
            var s = Kinds(kind);
            sb.AppendLine(string.Format(
                CultureInfo.InvariantCulture,
                "{0,-10} {1,5} {2,5} {3,5} {4,10:F3} {5,8:F3}",
                s.Kind, s.TruePositives, s.FalsePositives, s.FalseNegatives, s.Precision, s.Recall));
        }

        sb.AppendLine();
        sb.AppendLine($"False team matches: {FalseTeamMatches}");
        sb.AppendLine();
        sb.AppendLine("Group team recall:");
        foreach (var g in GroupRecalls)
        {
            var recall = g.Recall is { } value ? value.ToString("F3", CultureInfo.InvariantCulture) : "n/a";
            sb.AppendLine($"{g.Group} {g.Hits}/{g.Total} = {recall}");
        }

        return sb.ToString();
    }
}

/// <summary>
/// Scores a channel classifier against the hand-labelled ground truth. Counting rules:
/// a team prediction is a TP only when the truth is kind "team", the team name matches
/// case-insensitively and the leagues overlap; a wrong team is an FP (and a false team match)
/// plus an FN. Network needs kind + network key + league overlap, matchup needs kind + league
/// overlap, teamarr and none need only the kind. A prediction's kind is credited as TP when
/// correct, otherwise as FP for the predicted kind and FN for the truth kind.
/// </summary>
public static class ChannelClassificationScorer
{
    private static readonly string[] GroupTargets =
    {
        "NBA TEAMS",
        "NFL TEAMS",
        "USA | NFL Teams 🏈",
        "USA | NFL Teams Backup 🏈",
    };

    public static ScoreReport Score(
        IReadOnlyList<GroundTruthRow> truth,
        Func<ScorerChannel, ScorerPrediction> classify)
    {
        ArgumentNullException.ThrowIfNull(truth);
        ArgumentNullException.ThrowIfNull(classify);

        var tps = new Dictionary<string, int>(StringComparer.Ordinal);
        var fps = new Dictionary<string, int>(StringComparer.Ordinal);
        var fns = new Dictionary<string, int>(StringComparer.Ordinal);
        foreach (var kind in KindOrder())
        {
            tps[kind] = 0;
            fps[kind] = 0;
            fns[kind] = 0;
        }

        var falseTeamMatches = 0;
        var groupHits = GroupTargets.ToDictionary(g => g, _ => 0, StringComparer.OrdinalIgnoreCase);
        var groupTotals = GroupTargets.ToDictionary(g => g, _ => 0, StringComparer.OrdinalIgnoreCase);

        foreach (var row in truth)
        {
            var channel = new ScorerChannel(row.Number, row.TvgId, row.Group, row.Name);
            var prediction = classify(channel);
            var predictedKind = prediction.Kind ?? "none";
            var truthKind = row.Kind ?? "none";

            var correct = IsCorrect(row, prediction);
            if (correct)
            {
                Increment(tps, predictedKind);
            }
            else
            {
                Increment(fps, predictedKind);
                Increment(fns, truthKind);
            }

            if (string.Equals(predictedKind, "team", StringComparison.Ordinal)
                && !(string.Equals(truthKind, "team", StringComparison.Ordinal)
                    && TeamNamesEqual(prediction.Team, row.Team)))
            {
                falseTeamMatches++;
            }

            foreach (var target in GroupTargets)
            {
                if (!GroupMatches(row.Group, target))
                {
                    continue;
                }

                if (string.Equals(truthKind, "team", StringComparison.Ordinal))
                {
                    groupTotals[target]++;
                    if (correct)
                    {
                        groupHits[target]++;
                    }
                }
            }
        }

        var byKind = KindOrder().ToDictionary(
            k => k,
            k => new KindScore(k, tps[k], fps[k], fns[k]),
            StringComparer.Ordinal);
        var groupRecalls = GroupTargets
            .Select(g => new GroupRecall(g, groupHits[g], groupTotals[g]))
            .ToList();

        return new ScoreReport(byKind, falseTeamMatches, groupRecalls);
    }

    private static string[] KindOrder() => new[] { "teamarr", "team", "matchup", "network", "none" };

    private static void Increment(Dictionary<string, int> counters, string kind)
    {
        if (counters.TryGetValue(kind, out var current))
        {
            counters[kind] = current + 1;
        }
    }

    private static bool IsCorrect(GroundTruthRow truth, ScorerPrediction prediction)
    {
        var truthKind = truth.Kind ?? "none";
        var predictedKind = prediction.Kind ?? "none";
        if (!string.Equals(truthKind, predictedKind, StringComparison.Ordinal))
        {
            return false;
        }

        switch (truthKind)
        {
            case "teamarr":
            case "none":
                return true;
            case "team":
                return TeamNamesEqual(prediction.Team, truth.Team) && LeaguesOverlap(prediction.Leagues, truth.Leagues);
            case "network":
                return NamesEqual(prediction.Network, truth.Network) && NetworkLeaguesMatch(prediction.Leagues, truth.Leagues);
            case "matchup":
                return LeaguesOverlap(prediction.Leagues, truth.Leagues);
            default:
                return false;
        }
    }

    private static bool TeamNamesEqual(string? a, string? b) => NamesEqual(a, b);

    private static bool NamesEqual(string? a, string? b)
        => !string.IsNullOrWhiteSpace(a)
            && !string.IsNullOrWhiteSpace(b)
            && string.Equals(a.Trim(), b.Trim(), StringComparison.OrdinalIgnoreCase);

    private static bool NetworkLeaguesMatch(IReadOnlyList<string>? a, IReadOnlyList<string>? b)
    {
        var aEmpty = a is null || a.Count == 0 || a.All(string.IsNullOrWhiteSpace);
        var bEmpty = b is null || b.Count == 0 || b.All(string.IsNullOrWhiteSpace);
        if (aEmpty && bEmpty)
        {
            return true;
        }

        return LeaguesOverlap(a, b);
    }

    private static bool LeaguesOverlap(IReadOnlyList<string>? a, IReadOnlyList<string>? b)
    {
        if (a is null || b is null || a.Count == 0 || b.Count == 0)
        {
            return false;
        }

        foreach (var left in a)
        {
            if (string.IsNullOrWhiteSpace(left))
            {
                continue;
            }

            foreach (var right in b)
            {
                if (!string.IsNullOrWhiteSpace(right)
                    && string.Equals(left.Trim(), right.Trim(), StringComparison.OrdinalIgnoreCase))
                {
                    return true;
                }
            }
        }

        return false;
    }

    private static bool GroupMatches(string? group, string target)
    {
        if (string.IsNullOrWhiteSpace(group))
        {
            return false;
        }

        var g = group.Trim();
        var targetBase = BaseText(target);
        if (g.StartsWith(targetBase, StringComparison.OrdinalIgnoreCase))
        {
            // "USA | NFL Teams" must not also match "USA | NFL Teams Backup".
            if (string.Equals(targetBase, "USA | NFL Teams", StringComparison.OrdinalIgnoreCase)
                && g.StartsWith("USA | NFL Teams Backup", StringComparison.OrdinalIgnoreCase))
            {
                return false;
            }

            return true;
        }

        return false;
    }

    private static string BaseText(string value)
        => new string(value.TakeWhile(c => c <= 0x7F).ToArray()).TrimEnd();
}
