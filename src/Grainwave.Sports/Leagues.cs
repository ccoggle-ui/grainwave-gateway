// SPDX-License-Identifier: AGPL-3.0-or-later
// Ported from W-Live TV (owner-authored)

using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;

namespace Grainwave.Sports;

/// <summary>
/// A sport category in display order.
/// </summary>
/// <param name="Id">Stable lowercase sport id, e.g. "football".</param>
/// <param name="Name">Display name, e.g. "Football".</param>
public sealed record SportInfo(string Id, string Name);

/// <summary>
/// A league whose schedule can be matched, and where ESPN publishes it.
/// </summary>
/// <param name="Id">Stable id stored in rules.</param>
/// <param name="Name">Display name.</param>
/// <param name="SportPath">ESPN's sport/league path, e.g. "hockey/nhl".</param>
/// <param name="ScoreboardGroups">ESPN scoreboard <c>groups</c> values to fetch, one request each; empty for one request without it.</param>
/// <param name="Shows">
/// Whip-around shows that cover the league's games without naming one, e.g.
/// RedZone. A title containing one (compared like team names, ignoring case
/// and punctuation) counts as the league while one of its games is on.
/// </param>
public record League(string Id, string Name, string SportPath, IReadOnlyList<string> ScoreboardGroups, IReadOnlyList<string> Shows)
{
    /// <summary>
    /// Initializes a new instance of the <see cref="League"/> record without shows.
    /// </summary>
    /// <param name="id">Stable id stored in rules.</param>
    /// <param name="name">Display name.</param>
    /// <param name="sportPath">ESPN's sport/league path.</param>
    /// <param name="scoreboardGroups">ESPN scoreboard <c>groups</c> values to fetch.</param>
    public League(string id, string name, string sportPath, IReadOnlyList<string> scoreboardGroups)
        : this(id, name, sportPath, scoreboardGroups, Array.Empty<string>())
    {
    }

    /// <summary>
    /// Gets the canonical sport id derived from the first segment of <see cref="SportPath"/>.
    /// </summary>
    public string Sport => Leagues.SportFromPath(SportPath);
}

/// <summary>
/// The league presets offered by the League match mode.
/// </summary>
public static class Leagues
{
    /// <summary>
    /// Gets every supported sport category, in display order.
    /// </summary>
    public static IReadOnlyList<SportInfo> Sports { get; } = new[]
    {
        new SportInfo("football", "Football"),
        new SportInfo("basketball", "Basketball"),
        new SportInfo("hockey", "Hockey"),
        new SportInfo("soccer", "Soccer"),
        new SportInfo("baseball", "Baseball"),
        new SportInfo("other", "Other"),
    };

    /// <summary>
    /// Gets every supported league, in display order.
    /// </summary>
    public static IReadOnlyList<League> All { get; } = new[]
    {
        new League("nfl", "NFL", "football/nfl", Array.Empty<string>(), new[] { "RedZone", "Red Zone" }),

        // 80 = FBS, 81 = FCS; without groups ESPN only lists featured games.
        new League("college-football", "College Football", "football/college-football", new[] { "80", "81" }),
        new League("nba", "NBA", "basketball/nba", Array.Empty<string>()),
        new League("wnba", "WNBA", "basketball/wnba", Array.Empty<string>()),

        // 50 = all of Division I.
        new League("mens-college-basketball", "Men's College Basketball", "basketball/mens-college-basketball", new[] { "50" }),
        new League("womens-college-basketball", "Women's College Basketball", "basketball/womens-college-basketball", new[] { "50" }),
        new League("nhl", "NHL", "hockey/nhl", Array.Empty<string>()),
        new League("mens-college-hockey", "Men's College Hockey", "hockey/mens-college-hockey", Array.Empty<string>()),
        new League("womens-college-hockey", "Women's College Hockey", "hockey/womens-college-hockey", Array.Empty<string>()),
        new League("mlb", "MLB", "baseball/mlb", Array.Empty<string>()),
        new League("mls", "MLS", "soccer/usa.1", Array.Empty<string>()),
        new League("premier-league", "Premier League", "soccer/eng.1", Array.Empty<string>()),

        // The European competitions Teamarr subscribes to, so linear airings
        // and Teamarr channels merge on the same ESPN event.
        new League("la-liga", "La Liga", "soccer/esp.1", Array.Empty<string>()),
        new League("bundesliga", "Bundesliga", "soccer/ger.1", Array.Empty<string>()),
        new League("serie-a", "Serie A", "soccer/ita.1", Array.Empty<string>()),
        new League("ligue-1", "Ligue 1", "soccer/fra.1", Array.Empty<string>()),
        new League("champions-league", "UEFA Champions League", "soccer/uefa.champions", Array.Empty<string>())
    };

    // Teamarr's group suffix (the text after "Live Sports | ") or another
    // provider's league label -> our league id.
    private static readonly Dictionary<string, string> GroupSuffixes = new(StringComparer.OrdinalIgnoreCase)
    {
        ["nfl"] = "nfl",
        ["nba"] = "nba",
        ["nhl"] = "nhl",
        ["mlb"] = "mlb",
        ["wnba"] = "wnba",
        ["ncaaf"] = "college-football",
        ["ncaam"] = "mens-college-basketball",
        ["ncaaw"] = "womens-college-basketball",
        ["ncaa hockey"] = "mens-college-hockey",
        ["ncaa men's hockey"] = "mens-college-hockey",
        ["ncaa womens hockey"] = "womens-college-hockey",
        ["ncaa women's hockey"] = "womens-college-hockey",
        ["mls"] = "mls",
        ["la liga"] = "la-liga",
        ["laliga"] = "la-liga",
        ["bundesliga"] = "bundesliga",
        ["serie a"] = "serie-a",
        ["ligue 1"] = "ligue-1",
        ["premier league"] = "premier-league",
        ["champions league"] = "champions-league",
        ["uefa champions league"] = "champions-league",
    };

    // Compact aliases added for sports-v2 taxonomy only; legacy v1 GameIndex matching
    // keeps the original GroupSuffixes map so league ids, t: hashes, and ESPN pools stay identical.
    private static readonly Dictionary<string, string> CompactV2GroupSuffixes = new(StringComparer.OrdinalIgnoreCase)
    {
        ["seriea"] = "serie-a",
        ["ligue1"] = "ligue-1",
        ["epl"] = "premier-league",
        ["ucl"] = "champions-league",
    };

    // SportMatching's competition keys -> our league ids.
    private static readonly Dictionary<string, string> CompetitionKeys = new(StringComparer.Ordinal)
    {
        ["nfl"] = "nfl",
        ["nba"] = "nba",
        ["nhl"] = "nhl",
        ["mlb"] = "mlb",
        ["wnba"] = "wnba",
        ["mls"] = "mls",
        ["epl"] = "premier-league",
        ["laliga"] = "la-liga",
        ["bundesliga"] = "bundesliga",
        ["seriea"] = "serie-a",
        ["ligue1"] = "ligue-1",
        ["ucl"] = "champions-league",
    };

    private static readonly Dictionary<string, string> KnownUnknownTokens = new(StringComparer.OrdinalIgnoreCase)
    {
        ["f1"] = "F1",
        ["ufc"] = "UFC",
        ["pga"] = "PGA",
        ["lpga"] = "LPGA",
        ["nascar"] = "NASCAR",
        ["wwe"] = "WWE",
        ["aew"] = "AEW",
        ["mma"] = "MMA",
        ["atp"] = "ATP",
        ["wta"] = "WTA",
        ["liv"] = "LIV",
        ["motogp"] = "MotoGP",
        ["indycar"] = "IndyCar",
        ["uel"] = "UEL",
        ["uecl"] = "UECL",
        ["afcon"] = "AFCON",
        ["ligaportugal"] = "Liga Portugal",
        ["ligamx"] = "Liga MX",
        ["coupedefrance"] = "Coupe de France",
    };

    /// <summary>
    /// Looks up the known league for a provider's group suffix using only the
    /// legacy v1 alias map (preserving v1 league ids, hashes, and ESPN pools).
    /// </summary>
    /// <param name="suffix">The group suffix or league label.</param>
    /// <returns>The league, or <see langword="null"/>.</returns>
    public static League? FromLegacyGroupSuffix(string? suffix)
    {
        var cleaned = (suffix ?? string.Empty).Trim();
        if (cleaned.Length == 0)
        {
            return null;
        }

        if (GroupSuffixes.TryGetValue(cleaned, out var id))
        {
            return All.FirstOrDefault(l => l.Id == id);
        }

        return All.FirstOrDefault(l =>
            string.Equals(l.Id, cleaned, StringComparison.OrdinalIgnoreCase)
            || string.Equals(l.Name, cleaned, StringComparison.OrdinalIgnoreCase));
    }

    /// <summary>
    /// Looks up the known league for a provider's group suffix, e.g. Teamarr's
    /// <c>Live Sports | NHL</c> gives "NHL", including compact v2 aliases such as
    /// <c>"ligue1"</c>. Unknown suffixes (UFC, F1, NASCAR) return <see langword="null"/>;
    /// they have no ESPN team schedule.
    /// </summary>
    /// <param name="suffix">The group suffix or league label.</param>
    /// <returns>The league, or <see langword="null"/>.</returns>
    public static League? FromGroupSuffix(string? suffix)
    {
        var legacy = FromLegacyGroupSuffix(suffix);
        if (legacy is not null)
        {
            return legacy;
        }

        var cleaned = (suffix ?? string.Empty).Trim();
        if (cleaned.Length == 0)
        {
            return null;
        }

        return CompactV2GroupSuffixes.TryGetValue(cleaned, out var id)
            ? All.FirstOrDefault(l => l.Id == id)
            : null;
    }

    /// <summary>
    /// Looks up the known league for a <see cref="SportMatching"/>
    /// competition key, e.g. "laliga" gives the La Liga preset.
    /// </summary>
    /// <param name="competitionKey">The competition key.</param>
    /// <returns>The league, or <see langword="null"/> when there is no preset.</returns>
    public static League? FromCompetitionKey(string? competitionKey)
    {
        if (string.IsNullOrWhiteSpace(competitionKey))
        {
            return null;
        }

        return CompetitionKeys.TryGetValue(competitionKey, out var id)
            ? All.FirstOrDefault(l => l.Id == id)
            : null;
    }

    /// <summary>
    /// Looks up the known leagues among the given ids, ignoring unknown ones.
    /// </summary>
    /// <param name="ids">League ids, e.g. from a rule.</param>
    /// <returns>The matching leagues.</returns>
    public static IReadOnlyList<League> Resolve(IEnumerable<string>? ids)
    {
        var wanted = (ids ?? Enumerable.Empty<string>()).ToHashSet(StringComparer.OrdinalIgnoreCase);
        return All.Where(l => wanted.Contains(l.Id)).ToList();
    }

    /// <summary>
    /// Derives the canonical sport id from the first segment of an ESPN <c>SportPath</c>.
    /// </summary>
    /// <param name="sportPath">ESPN sport/league path, e.g. "football/nfl".</param>
    /// <returns>One of the known sport ids, or <c>"other"</c>.</returns>
    public static string SportFromPath(string? sportPath)
    {
        if (string.IsNullOrWhiteSpace(sportPath))
        {
            return "other";
        }

        var slash = sportPath.IndexOf('/');
        var segment = (slash >= 0 ? sportPath[..slash] : sportPath).Trim().ToLowerInvariant();
        return segment switch
        {
            "football" or "basketball" or "hockey" or "soccer" or "baseball" => segment,
            _ => "other",
        };
    }

    /// <summary>
    /// Resolves the canonical sport id for a league id, group suffix, or competition key.
    /// Unknown and non-team leagues (F1, UFC, PGA/golf, NASCAR, boxing, WWE) map to <c>"other"</c>.
    /// </summary>
    /// <param name="leagueIdOrSuffix">The league id, group suffix, or competition key.</param>
    /// <returns>A sport id from <see cref="Sports"/>.</returns>
    public static string SportOf(string? leagueIdOrSuffix)
        => ResolveAny(leagueIdOrSuffix)?.Sport ?? "other";

    /// <summary>
    /// Resolves the clean display name for a league id, group suffix, or competition key.
    /// Unknown/non-team suffixes are formatted with clean title casing (e.g. "f1" becomes "F1").
    /// </summary>
    /// <param name="leagueIdOrSuffix">The league id, group suffix, or competition key.</param>
    /// <returns>The display name.</returns>
    public static string DisplayName(string? leagueIdOrSuffix)
    {
        if (string.IsNullOrWhiteSpace(leagueIdOrSuffix))
        {
            return "Other";
        }

        var trimmed = leagueIdOrSuffix.Trim();
        if (string.Equals(trimmed, "other", StringComparison.OrdinalIgnoreCase))
        {
            return "Other";
        }

        var known = ResolveAny(trimmed);
        if (known is not null)
        {
            return known.Name;
        }

        return FormatUnknownDisplayName(trimmed);
    }

    private static League? ResolveAny(string? value)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            return null;
        }

        var trimmed = value.Trim();
        return FromGroupSuffix(trimmed)
            ?? FromCompetitionKey(trimmed)
            ?? FromCompetitionKey(trimmed.ToLowerInvariant());
    }

    private static string FormatUnknownDisplayName(string raw)
    {
        var words = raw.Split(new[] { ' ', '-', '_' }, StringSplitOptions.RemoveEmptyEntries);
        if (words.Length == 0)
        {
            return "Other";
        }

        for (var i = 0; i < words.Length; i++)
        {
            words[i] = FormatSlashSegments(words[i]);
        }

        return string.Join(' ', words);
    }

    private static string FormatSlashSegments(string word)
    {
        if (!word.Contains('/', StringComparison.Ordinal))
        {
            return FormatSingleToken(word);
        }

        var parts = word.Split('/', StringSplitOptions.RemoveEmptyEntries);
        for (var i = 0; i < parts.Length; i++)
        {
            parts[i] = FormatSingleToken(parts[i]);
        }

        return string.Join('/', parts);
    }

    private static string FormatSingleToken(string token)
    {
        if (KnownUnknownTokens.TryGetValue(token, out var canonical))
        {
            return canonical;
        }

        return CultureInfo.InvariantCulture.TextInfo.ToTitleCase(token.ToLowerInvariant());
    }
}
