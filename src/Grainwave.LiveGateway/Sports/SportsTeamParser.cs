// SPDX-License-Identifier: AGPL-3.0-or-later

using System.Globalization;
using System.Text.Json;
using Grainwave.Sports;

namespace Grainwave.LiveGateway.Sports;

/// <summary>
/// Parses ESPN's <c>/apis/site/v2/sports/{sport}/{league}/teams?limit=500</c> payload into
/// <see cref="SportsTeam"/> records.
/// </summary>
public static class SportsTeamParser
{
    /// <summary>
    /// Parses an ESPN teams document for <paramref name="leagueId"/>, throwing
    /// <see cref="FormatException"/> when the payload is not valid JSON or does not match the
    /// expected <c>sports[0].leagues[0].teams</c> shape.
    /// </summary>
    public static IReadOnlyList<SportsTeam> Parse(string leagueId, ReadOnlySpan<byte> json)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(leagueId);
        return TryParse(leagueId, json, out var teams)
            ? teams
            : throw new FormatException($"ESPN teams payload for league '{leagueId}' is invalid.");
    }

    /// <summary>
    /// Attempts to parse an ESPN teams document for <paramref name="leagueId"/>.
    /// </summary>
    public static bool TryParse(string leagueId, ReadOnlySpan<byte> json, out IReadOnlyList<SportsTeam> teams)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(leagueId);
        teams = [];

        if (json.IsEmpty)
        {
            return false;
        }

        try
        {
            using var document = JsonDocument.Parse(json.ToArray());
            var root = document.RootElement;
            if (root.ValueKind != JsonValueKind.Object
                || !root.TryGetProperty("sports", out var sports)
                || sports.ValueKind != JsonValueKind.Array
                || sports.GetArrayLength() == 0)
            {
                return false;
            }

            var sport = sports[0];
            if (sport.ValueKind != JsonValueKind.Object
                || !sport.TryGetProperty("leagues", out var leagues)
                || leagues.ValueKind != JsonValueKind.Array
                || leagues.GetArrayLength() == 0)
            {
                return false;
            }

            var league = leagues[0];
            if (league.ValueKind != JsonValueKind.Object
                || !league.TryGetProperty("teams", out var teamEntries)
                || teamEntries.ValueKind != JsonValueKind.Array)
            {
                return false;
            }

            var normalizedLeague = leagueId.Trim().ToLowerInvariant();
            var parsed = new List<SportsTeam>(teamEntries.GetArrayLength());
            var seenIds = new HashSet<string>(StringComparer.Ordinal);

            foreach (var entry in teamEntries.EnumerateArray())
            {
                if (entry.ValueKind != JsonValueKind.Object
                    || !entry.TryGetProperty("team", out var team)
                    || team.ValueKind != JsonValueKind.Object)
                {
                    continue;
                }

                var espnId = ReadId(team, "id");
                var displayName = ReadString(team, "displayName");
                if (string.IsNullOrWhiteSpace(espnId) || string.IsNullOrWhiteSpace(displayName))
                {
                    continue;
                }

                if (!seenIds.Add(espnId))
                {
                    continue;
                }

                parsed.Add(new SportsTeam(
                    League: normalizedLeague,
                    EspnId: espnId,
                    DisplayName: displayName,
                    ShortDisplayName: ReadString(team, "shortDisplayName") ?? string.Empty,
                    Abbreviation: ReadString(team, "abbreviation") ?? string.Empty,
                    Location: ReadString(team, "location") ?? string.Empty,
                    Nickname: ReadString(team, "name") ?? string.Empty,
                    Color: NormalizeHexColor(ReadString(team, "color")),
                    AltColor: NormalizeHexColor(ReadString(team, "alternateColor")),
                    Logo: ReadFirstLogoHref(team)));
            }

            teams = parsed;
            return true;
        }
        catch (JsonException)
        {
            return false;
        }
    }

    internal static string? NormalizeHexColor(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw))
        {
            return null;
        }

        var span = raw.AsSpan().Trim();
        if (span.Length == 7 && span[0] == '#')
        {
            span = span[1..];
        }

        if (span.Length != 6)
        {
            return null;
        }

        for (var i = 0; i < 6; i++)
        {
            if (!Uri.IsHexDigit(span[i]))
            {
                return null;
            }
        }

        return string.Create(7, span, static (dest, src) =>
        {
            dest[0] = '#';
            for (var i = 0; i < 6; i++)
            {
                dest[i + 1] = char.ToLowerInvariant(src[i]);
            }
        });
    }

    private static string? ReadFirstLogoHref(JsonElement team)
    {
        if (!team.TryGetProperty("logos", out var logos)
            || logos.ValueKind != JsonValueKind.Array
            || logos.GetArrayLength() == 0)
        {
            return null;
        }

        var first = logos[0];
        if (first.ValueKind != JsonValueKind.Object)
        {
            return null;
        }

        var href = ReadString(first, "href");
        return string.IsNullOrWhiteSpace(href) ? null : href;
    }

    private static string? ReadId(JsonElement element, string propertyName)
    {
        if (!element.TryGetProperty(propertyName, out var value))
        {
            return null;
        }

        return value.ValueKind switch
        {
            JsonValueKind.String => value.GetString()?.Trim(),
            JsonValueKind.Number => value.TryGetInt64(out var id)
                ? id.ToString(CultureInfo.InvariantCulture)
                : null,
            _ => null,
        };
    }

    private static string? ReadString(JsonElement element, string propertyName)
        => element.TryGetProperty(propertyName, out var value) && value.ValueKind == JsonValueKind.String
            ? value.GetString()
            : null;
}
