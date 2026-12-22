// SPDX-License-Identifier: AGPL-3.0-or-later

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;

namespace Grainwave.Sports.Tests.ChannelClassification;

/// <summary>
/// Test-side loader that builds a <see cref="SportsTeamCatalog"/> from the ESPN team JSON fixtures
/// under <c>Fixtures/teams/20261221/</c> and builds <see cref="ScheduledGame"/> lists from the
/// schedule fixture <c>Fixtures/lineup/20261221/gateway-sports-schedule.json</c>.
/// </summary>
internal static class EspnTeamFixtureLoader
{
    private static readonly string FixturesDir = Path.Combine(AppContext.BaseDirectory, "Fixtures");
    private static readonly string TeamsDir = Path.Combine(FixturesDir, "teams", "20261221");
    private static readonly string SchedulePath = Path.Combine(FixturesDir, "lineup", "20261221", "gateway-sports-schedule.json");

    private static readonly string[] ProLeagueFiles = { "nfl", "nba", "wnba", "nhl", "mlb", "mls" };

    public static SportsTeamCatalog LoadCatalog()
    {
        var teams = new List<SportsTeam>();
        foreach (var league in ProLeagueFiles)
        {
            var path = Path.Combine(TeamsDir, $"{league}.json");
            if (!File.Exists(path))
            {
                throw new FileNotFoundException($"Missing ESPN team fixture for {league}", path);
            }

            using var doc = JsonDocument.Parse(File.ReadAllText(path));
            var teamArray = doc.RootElement
                .GetProperty("sports")[0]
                .GetProperty("leagues")[0]
                .GetProperty("teams");

            foreach (var entry in teamArray.EnumerateArray())
            {
                var team = entry.GetProperty("team");
                var id = GetString(team, "id") ?? string.Empty;
                var displayName = GetString(team, "displayName") ?? string.Empty;
                var shortDisplayName = GetString(team, "shortDisplayName") ?? string.Empty;
                var abbreviation = GetString(team, "abbreviation") ?? string.Empty;
                var location = GetString(team, "location") ?? string.Empty;
                // ESPN's "name" field holds the nickname ("Cardinals", "Jazz"); ESPN's "nickname" holds the city for NBA/NHL/MLB.
                var nickname = GetString(team, "name") ?? string.Empty;
                var color = FormatColor(GetString(team, "color"));
                var altColor = FormatColor(GetString(team, "alternateColor"));
                string? logo = null;
                if (team.TryGetProperty("logos", out var logos)
                    && logos.ValueKind == JsonValueKind.Array
                    && logos.GetArrayLength() > 0)
                {
                    logo = GetString(logos[0], "href");
                }

                teams.Add(new SportsTeam(
                    league,
                    id,
                    displayName,
                    shortDisplayName,
                    abbreviation,
                    location,
                    nickname,
                    color,
                    altColor,
                    logo));
            }
        }

        return new SportsTeamCatalog(Revision: 1, teams);
    }

    public static (DateTime NowUtc, IReadOnlyList<ScheduledGame> EspnGames, IReadOnlyList<ScheduledGame> AllGames)
        LoadScheduleFixture(SportsTeamCatalog catalog)
    {
        var byLeagueAndId = catalog.Teams
            .ToDictionary(t => (t.League.ToLowerInvariant(), t.EspnId), t => t);

        var json = File.ReadAllText(SchedulePath);
        var schedule = JsonSerializer.Deserialize<ScheduleResponse>(json)
            ?? throw new InvalidOperationException($"Could not deserialize {SchedulePath}");

        var allGames = new List<ScheduledGame>();
        var espnGames = new List<ScheduledGame>();

        foreach (var dto in schedule.Games)
        {
            if (dto.Away is null || dto.Home is null)
            {
                continue;
            }

            var awayNames = BuildSideNames(dto.League, dto.Away, byLeagueAndId);
            var homeNames = BuildSideNames(dto.League, dto.Home, byLeagueAndId);
            if (awayNames.Count == 0 || homeNames.Count == 0)
            {
                continue;
            }

            var game = new ScheduledGame(
                dto.League,
                dto.Title,
                dto.StartUtc,
                awayNames,
                homeNames,
                EventId: dto.Id,
                Away: new ScheduledTeam(dto.Away.EspnId, dto.Away.Name, dto.Away.Abbr),
                Home: new ScheduledTeam(dto.Home.EspnId, dto.Home.Name, dto.Home.Abbr),
                State: dto.State,
                Detail: dto.Detail);

            allGames.Add(game);
            if (dto.Id.StartsWith("espn:", StringComparison.OrdinalIgnoreCase))
            {
                espnGames.Add(game);
            }
        }

        return (schedule.NowUtc, espnGames, allGames);
    }

    private static HashSet<string> BuildSideNames(
        string league,
        ScheduleTeamDto side,
        Dictionary<(string League, string EspnId), SportsTeam> catalogIndex)
    {
        var names = new HashSet<string>(StringComparer.Ordinal);
        AddNormalized(names, side.Name);
        AddNormalized(names, side.Abbr);

        if (!string.IsNullOrWhiteSpace(side.EspnId)
            && catalogIndex.TryGetValue((league.ToLowerInvariant(), side.EspnId), out var team))
        {
            AddNormalized(names, team.DisplayName);
            AddNormalized(names, team.ShortDisplayName);
            AddNormalized(names, team.Location);
            AddNormalized(names, team.Nickname);
            AddNormalized(names, team.Abbreviation);
        }
        else
        {
            // College team DTOs carry DisplayName (e.g. "App State Mountaineers", "Middle Tennessee Blue Raiders").
            // Mirror ESPN's location field by adding leading school-name prefixes (without 1- or 2-word mascot).
            var norm = GameMatcher.Normalize(side.Name);
            var words = norm.Split(' ', StringSplitOptions.RemoveEmptyEntries);
            if (words.Length >= 2)
            {
                AddNormalized(names, string.Join(' ', words[..^1]));
            }

            if (words.Length >= 3)
            {
                AddNormalized(names, string.Join(' ', words[..^2]));
            }
        }

        return names;
    }

    private static void AddNormalized(HashSet<string> set, string? value)
    {
        var norm = GameMatcher.Normalize(value);
        if (norm.Length >= 2)
        {
            set.Add(norm);
        }
    }

    private static string? GetString(JsonElement element, string property)
    {
        if (element.TryGetProperty(property, out var value) && value.ValueKind == JsonValueKind.String)
        {
            var s = value.GetString();
            return string.IsNullOrWhiteSpace(s) ? null : s.Trim();
        }

        return null;
    }

    private static string? FormatColor(string? hex)
    {
        if (string.IsNullOrWhiteSpace(hex))
        {
            return null;
        }

        return hex.StartsWith('#') ? hex : "#" + hex;
    }
}
