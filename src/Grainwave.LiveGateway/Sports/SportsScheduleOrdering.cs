// SPDX-License-Identifier: AGPL-3.0-or-later

using Grainwave.Sports;

namespace Grainwave.LiveGateway.Sports;

/// <summary>
/// Applies the gateway's league priority to the v2 schedule payload and narrows it to one
/// league when the caller asks for one.
/// </summary>
/// <remarks>
/// The engine orders sports and leagues by its own taxonomy. The hub must instead lead with the
/// configured priority leagues (<c>GRAINWAVE_SPORTS_PRIORITY_LEAGUES</c>) and then with the
/// caller's followed teams' leagues, so games and the league rail are re-ordered here, at the
/// edge, instead of changing the shared DTO shape or the engine's ordering.
/// </remarks>
internal static class SportsScheduleOrdering
{
    /// <summary>
    /// Re-orders and optionally filters the schedule.
    /// </summary>
    /// <param name="response">The payload the engine built.</param>
    /// <param name="priorityLeagues">Configured priority league ids, most important first.</param>
    /// <param name="follows">The caller's followed teams.</param>
    /// <param name="leagueFilter">The single league the caller asked for, if any.</param>
    /// <returns>The payload to serialize.</returns>
    public static ScheduleResponse Apply(
        ScheduleResponse response,
        IReadOnlyList<string> priorityLeagues,
        IReadOnlyList<FollowedTeamDto> follows,
        string? leagueFilter)
    {
        ArgumentNullException.ThrowIfNull(response);
        ArgumentNullException.ThrowIfNull(priorityLeagues);
        ArgumentNullException.ThrowIfNull(follows);

        var ranks = BuildRanks(priorityLeagues, follows);

        var games = response.Games
            .Where(game => MatchesFilter(game.League, leagueFilter))
            .OrderBy(game => RankOf(ranks, game.League))
            .ThenBy(game => game.StartUtc)
            .ThenBy(game => game.Id, StringComparer.Ordinal)
            .ToList();

        var sports = response.Sports
            .Select((sport, index) => (
                Index: index,
                Sport: sport with
                {
                    Leagues = sport.Leagues
                        .Where(league => MatchesFilter(league.Id, leagueFilter))
                        .OrderBy(league => RankOf(ranks, league.Id))
                        .ThenBy(league => league.Name, StringComparer.OrdinalIgnoreCase)
                        .ThenBy(league => league.Id, StringComparer.Ordinal)
                        .ToList(),
                }))
            .Where(entry => entry.Sport.Leagues.Count > 0)
            .OrderBy(entry => entry.Sport.Leagues.Min(league => RankOf(ranks, league.Id)))
            .ThenBy(entry => entry.Index)
            .Select(entry => entry.Sport)
            .ToList();

        return response with { Sports = sports, Games = games };
    }

    private static Dictionary<string, int> BuildRanks(
        IReadOnlyList<string> priorityLeagues,
        IReadOnlyList<FollowedTeamDto> follows)
    {
        var ranks = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        var next = 0;
        foreach (var league in priorityLeagues)
        {
            var id = Normalize(league);
            if (id is not null && ranks.TryAdd(id, next))
            {
                next++;
            }
        }

        foreach (var follow in follows)
        {
            var id = Normalize(follow.League);
            if (id is not null && ranks.TryAdd(id, next))
            {
                next++;
            }
        }

        return ranks;
    }

    private static string? Normalize(string? league)
        => string.IsNullOrWhiteSpace(league) ? null : league.Trim().ToLowerInvariant();

    private static int RankOf(IReadOnlyDictionary<string, int> ranks, string? league)
    {
        var id = Normalize(league);
        return id is not null && ranks.TryGetValue(id, out var rank) ? rank : int.MaxValue;
    }

    private static bool MatchesFilter(string? league, string? leagueFilter)
        => leagueFilter is null
            || string.Equals(league, leagueFilter, StringComparison.OrdinalIgnoreCase);
}
