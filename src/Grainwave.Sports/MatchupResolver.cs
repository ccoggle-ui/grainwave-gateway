// SPDX-License-Identifier: AGPL-3.0-or-later

using System;
using System.Collections.Generic;
using System.Linq;

namespace Grainwave.Sports;

/// <summary>Result of resolving a parsed matchup channel against candidate scheduled games.</summary>
/// <param name="Game">The matched scheduled game.</param>
/// <param name="Confirmed">
/// <see langword="true"/> when the channel name carried a date matching the game's Eastern calendar day;
/// <see langword="false"/> when linked using only a time or undated team pair on today's Eastern slate.
/// </param>
public sealed record MatchupResolution(ScheduledGame Game, bool Confirmed);

/// <summary>
/// Pure resolver linking a <see cref="ParsedMatchup"/> to a single <see cref="ScheduledGame"/>
/// using <see cref="GameMatcher.FindGames"/> filtered by league context and Eastern calendar day / time rules.
/// </summary>
public static class MatchupResolver
{
    /// <summary>Tolerance for time-only matchup channels without a date in the name.</summary>
    public static readonly TimeSpan TimeOnlyTolerance = TimeSpan.FromMinutes(15);

    private static readonly TimeZoneInfo EasternTimeZone = ResolveTimeZone("America/New_York", "Eastern Standard Time");

    /// <summary>
    /// Resolves <paramref name="parsed"/> against <paramref name="candidateGames"/> at <paramref name="nowUtc"/>.
    /// Returns <see langword="null"/> when no single game satisfies the league, team, date, and time rules.
    /// </summary>
    public static MatchupResolution? Resolve(
        ParsedMatchup? parsed,
        IReadOnlyList<ScheduledGame>? candidateGames,
        DateTime nowUtc)
    {
        if (parsed is null || candidateGames is null || candidateGames.Count == 0)
        {
            return null;
        }

        var filtered = FilterByLeagues(candidateGames, parsed.Leagues);
        if (filtered.Count == 0)
        {
            return null;
        }

        var matcher = new GameMatcher(filtered);
        var matchedGames = matcher.FindGames($"{parsed.AwaySide} vs {parsed.HomeSide}");
        if (matchedGames.Count == 0)
        {
            return null;
        }

        var utcNow = EnsureUtc(nowUtc);
        var todayEastern = ToEasternDate(utcNow);
        var sourceZone = ResolveZoneOrDefault(parsed.TimeZoneId);

        // Case 1: Explicit date or implied weekday token (SNF / MNF / TNF).
        if (parsed.Date is { } partialDate)
        {
            var resolvedDate = ResolveNearestDate(partialDate, todayEastern);
            if (resolvedDate is null)
            {
                return null;
            }

            return ResolveWithDate(matchedGames, resolvedDate.Value, parsed.Time, sourceZone);
        }

        if (parsed.ImpliedDayOfWeek is { } impliedDow)
        {
            var resolvedDate = ResolveNearestDayOfWeek(impliedDow, todayEastern);
            return ResolveWithDate(matchedGames, resolvedDate, parsed.Time, sourceZone);
        }

        // Case 2: Time only (no date) — must match exactly one game on today's Eastern slate within 15 min.
        if (parsed.Time is { } timeOnly)
        {
            var matches = new List<ScheduledGame>();
            foreach (var game in matchedGames)
            {
                var gameUtc = EnsureUtc(game.StartUtc);
                if (ToEasternDate(gameUtc) != todayEastern)
                {
                    continue;
                }

                var dateInZone = ReferenceEquals(sourceZone, EasternTimeZone)
                    ? todayEastern
                    : DateOnly.FromDateTime(TimeZoneInfo.ConvertTimeFromUtc(gameUtc, sourceZone));
                var channelUtc = ConvertLocalToUtc(dateInZone, timeOnly, sourceZone);

                if ((channelUtc - gameUtc).Duration() <= TimeOnlyTolerance)
                {
                    matches.Add(game);
                }
            }

            return matches.Count == 1 ? new MatchupResolution(matches[0], Confirmed: false) : null;
        }

        // Case 3: Neither date nor time — link only when exactly one game on today's Eastern slate has both teams.
        var todaysGames = matchedGames
            .Where(g => ToEasternDate(EnsureUtc(g.StartUtc)) == todayEastern)
            .ToList();

        return todaysGames.Count == 1 ? new MatchupResolution(todaysGames[0], Confirmed: false) : null;
    }

    /// <summary>
    /// Computes the UTC air-window start for a resolved matchup channel using the time stated in
    /// <paramref name="parsed"/> when present, falling back to <paramref name="game"/>'s scheduled start.
    /// </summary>
    public static DateTime ResolveChannelStartUtc(
        ParsedMatchup parsed,
        ScheduledGame game,
        DateTime nowUtc)
    {
        ArgumentNullException.ThrowIfNull(parsed);
        ArgumentNullException.ThrowIfNull(game);

        var gameUtc = EnsureUtc(game.StartUtc);
        if (parsed.Time is not { } parsedTime)
        {
            return gameUtc;
        }

        if (ResolveStatedStartUtc(parsed, nowUtc) is { } statedUtc)
        {
            return statedUtc;
        }

        var sourceZone = ResolveZoneOrDefault(parsed.TimeZoneId);
        var dateInZone = ReferenceEquals(sourceZone, EasternTimeZone)
            ? ToEasternDate(EnsureUtc(nowUtc))
            : DateOnly.FromDateTime(TimeZoneInfo.ConvertTimeFromUtc(gameUtc, sourceZone));
        return ConvertLocalToUtc(dateInZone, parsedTime, sourceZone);
    }

    /// <summary>
    /// Computes the UTC start a channel name states on its own, or <see langword="null"/> unless it
    /// carries both a time and a date (or an implied weekday such as <c>SNF</c>).
    /// </summary>
    public static DateTime? ResolveStatedStartUtc(ParsedMatchup parsed, DateTime nowUtc)
    {
        ArgumentNullException.ThrowIfNull(parsed);

        if (parsed.Time is not { } parsedTime)
        {
            return null;
        }

        var todayEastern = ToEasternDate(EnsureUtc(nowUtc));
        DateOnly? date = null;
        if (parsed.Date is { } partialDate)
        {
            date = ResolveNearestDate(partialDate, todayEastern);
        }
        else if (parsed.ImpliedDayOfWeek is { } impliedDow)
        {
            date = ResolveNearestDayOfWeek(impliedDow, todayEastern);
        }

        return date is { } resolvedDate
            ? ConvertLocalToUtc(resolvedDate, parsedTime, ResolveZoneOrDefault(parsed.TimeZoneId))
            : null;
    }

    private static MatchupResolution? ResolveWithDate(
        IReadOnlyList<ScheduledGame> matchedGames,
        DateOnly targetDateInSourceZone,
        TimeOnly? time,
        TimeZoneInfo sourceZone)
    {
        if (time is { } parsedTime)
        {
            var targetUtc = ConvertLocalToUtc(targetDateInSourceZone, parsedTime, sourceZone);
            var targetEasternDate = ToEasternDate(targetUtc);

            var matches = matchedGames
                .Where(g =>
                {
                    var gameUtc = EnsureUtc(g.StartUtc);
                    return ToEasternDate(gameUtc) == targetEasternDate
                        && GameMatcher.StartsNear(g, targetUtc);
                })
                .ToList();

            return matches.Count == 1 ? new MatchupResolution(matches[0], Confirmed: true) : null;
        }

        // Date without a time: match Eastern calendar day; if multiple (doubleheader), do not guess.
        var dayMatches = matchedGames
            .Where(g => ToEasternDate(EnsureUtc(g.StartUtc)) == targetDateInSourceZone)
            .ToList();

        return dayMatches.Count == 1 ? new MatchupResolution(dayMatches[0], Confirmed: true) : null;
    }

    private static IReadOnlyList<ScheduledGame> FilterByLeagues(
        IReadOnlyList<ScheduledGame> games,
        IReadOnlyList<string> leagues)
    {
        if (leagues.Count == 0)
        {
            return games;
        }

        var allowed = new HashSet<string>(leagues, StringComparer.OrdinalIgnoreCase);
        return games.Where(g => allowed.Contains(g.LeagueId)).ToList();
    }

    internal static DateOnly? ResolveNearestDate(PartialDate partial, DateOnly referenceDate)
    {
        if (partial.Year is { } explicitYear)
        {
            if (partial.Day <= DateTime.DaysInMonth(explicitYear, partial.Month))
            {
                return new DateOnly(explicitYear, partial.Month, partial.Day);
            }

            return null;
        }

        DateOnly? best = null;
        var bestDistance = int.MaxValue;
        for (var deltaYear = -1; deltaYear <= 1; deltaYear++)
        {
            var candidateYear = referenceDate.Year + deltaYear;
            if (candidateYear < 1 || partial.Day > DateTime.DaysInMonth(candidateYear, partial.Month))
            {
                continue;
            }

            var candidate = new DateOnly(candidateYear, partial.Month, partial.Day);
            var distance = Math.Abs(candidate.DayNumber - referenceDate.DayNumber);
            if (distance < bestDistance)
            {
                bestDistance = distance;
                best = candidate;
            }
        }

        return best;
    }

    internal static DateOnly ResolveNearestDayOfWeek(DayOfWeek targetDow, DateOnly referenceDate)
    {
        // Offsets [-3..+3] cover all 7 days of the week uniquely without ties.
        for (var offset = -3; offset <= 3; offset++)
        {
            var candidate = referenceDate.AddDays(offset);
            if (candidate.DayOfWeek == targetDow)
            {
                return candidate;
            }
        }

        return referenceDate;
    }

    private static DateTime EnsureUtc(DateTime value) => value.Kind switch
    {
        DateTimeKind.Utc => value,
        DateTimeKind.Local => value.ToUniversalTime(),
        _ => DateTime.SpecifyKind(value, DateTimeKind.Utc),
    };

    private static DateOnly ToEasternDate(DateTime utc)
        => DateOnly.FromDateTime(TimeZoneInfo.ConvertTimeFromUtc(utc, EasternTimeZone));

    private static DateTime ConvertLocalToUtc(DateOnly date, TimeOnly time, TimeZoneInfo zone)
    {
        var local = DateTime.SpecifyKind(date.ToDateTime(time), DateTimeKind.Unspecified);
        if (zone.IsInvalidTime(local))
        {
            local = local.AddHours(1);
        }

        return TimeZoneInfo.ConvertTimeToUtc(local, zone);
    }

    private static TimeZoneInfo ResolveZoneOrDefault(string? timeZoneId)
    {
        if (string.IsNullOrWhiteSpace(timeZoneId))
        {
            return EasternTimeZone;
        }

        if (string.Equals(timeZoneId, "UTC", StringComparison.OrdinalIgnoreCase))
        {
            return TimeZoneInfo.Utc;
        }

        if (string.Equals(timeZoneId, "America/New_York", StringComparison.OrdinalIgnoreCase))
        {
            return EasternTimeZone;
        }

        try
        {
            return TimeZoneInfo.FindSystemTimeZoneById(timeZoneId);
        }
        catch (TimeZoneNotFoundException)
        {
            return EasternTimeZone;
        }
        catch (InvalidTimeZoneException)
        {
            return EasternTimeZone;
        }
    }

    private static TimeZoneInfo ResolveTimeZone(string ianaId, string windowsFallbackId)
    {
        try
        {
            return TimeZoneInfo.FindSystemTimeZoneById(ianaId);
        }
        catch (TimeZoneNotFoundException)
        {
            return TimeZoneInfo.FindSystemTimeZoneById(windowsFallbackId);
        }
    }
}
