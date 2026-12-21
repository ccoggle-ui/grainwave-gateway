// SPDX-License-Identifier: AGPL-3.0-or-later

using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.RegularExpressions;

namespace Grainwave.Sports;

/// <summary>League context resolved from a channel's leading prefix or its team group.</summary>
public sealed record LeagueContext(
    IReadOnlyList<string> Leagues,
    string Remainder,
    bool IsTeamGroup,
    bool FromNamePrefix);

/// <summary>
/// Maps channel-name and group-name league tokens (such as <c>NCAAB</c>, <c>NCAAF</c>, <c>NFL</c>)
/// to canonical league ids from <see cref="Leagues"/>.
/// </summary>
public static class LeagueTokens
{
    /// <summary>Pro leagues eligible for single-team channel matching.</summary>
    public static IReadOnlySet<string> ProTeamLeagues { get; } = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
    {
        "nfl",
        "nba",
        "wnba",
        "nhl",
        "mlb",
        "mls",
    };

    private static readonly string[] MensCollegeBasketball = { "mens-college-basketball" };
    private static readonly string[] WomensCollegeBasketball = { "womens-college-basketball" };
    private static readonly string[] BothCollegeBasketball = { "mens-college-basketball", "womens-college-basketball" };
    private static readonly string[] MensCollegeHockey = { "mens-college-hockey" };
    private static readonly string[] WomensCollegeHockey = { "womens-college-hockey" };
    private static readonly string[] BothCollegeHockey = { "mens-college-hockey", "womens-college-hockey" };

    /// <summary>Channel prefix tokens -> canonical league ids from <see cref="Leagues"/>.</summary>
    public static IReadOnlyDictionary<string, IReadOnlyList<string>> Table { get; } =
        new Dictionary<string, IReadOnlyList<string>>(StringComparer.OrdinalIgnoreCase)
        {
            ["NFL"] = new[] { "nfl" },
            ["NBA"] = new[] { "nba" },
            ["WNBA"] = new[] { "wnba" },
            ["NHL"] = new[] { "nhl" },
            ["MLB"] = new[] { "mlb" },
            ["MLS"] = new[] { "mls" },
            ["NCAAF"] = new[] { "college-football" },
            ["CFB"] = new[] { "college-football" },
            ["NCAAM"] = MensCollegeBasketball,
            ["NCAAW"] = WomensCollegeBasketball,
            ["NCAAB"] = BothCollegeBasketball,
            ["CBB"] = BothCollegeBasketball,
            ["NCAAH"] = BothCollegeHockey,
            ["EPL"] = new[] { "premier-league" },
            ["LALIGA"] = new[] { "la-liga" },
            ["BUNDESLIGA"] = new[] { "bundesliga" },
            ["SERIEA"] = new[] { "serie-a" },
            ["LIGUE1"] = new[] { "ligue-1" },
            ["UCL"] = new[] { "champions-league" },
        };

    // Accepted leading shapes:
    // 1. Bracketed with optional slot: [NBA], [NFL 13]
    private static readonly Regex BracketPrefixRegex = new(
        @"^\[\s*(?<tok>[A-Za-z][A-Za-z0-9]*)(?:\s+\d+)?\s*\](?:\s*[:|\-]\s*|\s+|$)",
        RegexOptions.Compiled);

    // 2. Token + "Teams" with optional separator: NFL Teams: ...
    private static readonly Regex TeamsPrefixRegex = new(
        @"^(?<tok>[A-Za-z][A-Za-z0-9]*)\s+teams?(?:\s*[:|\-]\s*|\s+|$)",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    // 3. Token + pipe + slot or quality tag + optional dash/colon: NFL  | 14 - ..., NFL   | 4k - ...
    private static readonly Regex PipeSlotPrefixRegex = new(
        @"^(?<tok>[A-Za-z][A-Za-z0-9]*)\s*\|\s*(?:\d+|4k|8k|uhd|fhd|hd|sd)(?:\s*[-:|]\s*|\s+|$)",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    // 4. Token + slot number + optional separator: NHL 02:, NCAAB 24:, MLS 01 |, NCAAB  5 ...
    private static readonly Regex NumberedSlotPrefixRegex = new(
        @"^(?<tok>[A-Za-z][A-Za-z0-9]*)\s+\d+(?:\s*[:|\-]\s*|\s+|$)",
        RegexOptions.Compiled);

    // 5. Bare token + separator or whitespace: NFL DALLAS COWBOYS, NBA: ...
    private static readonly Regex BareTokenPrefixRegex = new(
        @"^(?<tok>[A-Za-z][A-Za-z0-9]*)(?:\s*[:|]\s*|\s+)",
        RegexOptions.Compiled);

    private static readonly Regex WordTokenRegex = new(@"[A-Za-z0-9]+", RegexOptions.Compiled);
    private static readonly Regex WomensRegex = new(@"\bwomen(?:'?s)?\b", RegexOptions.IgnoreCase | RegexOptions.Compiled);
    private static readonly Regex MensRegex = new(@"\bmen(?:'?s)?\b", RegexOptions.IgnoreCase | RegexOptions.Compiled);

    /// <summary>Looks up a single league token (e.g. <c>NCAAB</c>, <c>NCAAF</c>).</summary>
    public static bool TryResolveToken(string? token, out IReadOnlyList<string> leagues)
    {
        if (!string.IsNullOrWhiteSpace(token))
        {
            var trimmed = token.Trim();
            if (Table.TryGetValue(trimmed, out var found))
            {
                leagues = found;
                return true;
            }
        }

        leagues = Array.Empty<string>();
        return false;
    }

    /// <summary>
    /// Attempts to match and strip a leading league token prefix (and optional slot number) from a channel name.
    /// </summary>
    public static bool TryStripLeadingPrefix(
        string? channelName,
        out IReadOnlyList<string> leagues,
        out string remainder)
    {
        if (string.IsNullOrWhiteSpace(channelName))
        {
            leagues = Array.Empty<string>();
            remainder = string.Empty;
            return false;
        }

        var trimmed = channelName.Trim();
        if (TryMatchPrefix(BracketPrefixRegex, trimmed, out leagues, out remainder)
            || TryMatchPrefix(TeamsPrefixRegex, trimmed, out leagues, out remainder)
            || TryMatchPrefix(PipeSlotPrefixRegex, trimmed, out leagues, out remainder)
            || TryMatchPrefix(NumberedSlotPrefixRegex, trimmed, out leagues, out remainder)
            || TryMatchPrefix(BareTokenPrefixRegex, trimmed, out leagues, out remainder))
        {
            return true;
        }

        leagues = Array.Empty<string>();
        remainder = trimmed;
        return false;
    }

    /// <summary>
    /// Detects a team group: a group name containing a known league token as a whole word
    /// plus the word "team" or "teams".
    /// </summary>
    public static bool TryMatchTeamGroup(string? groupName, out IReadOnlyList<string> leagues)
    {
        if (string.IsNullOrWhiteSpace(groupName))
        {
            leagues = Array.Empty<string>();
            return false;
        }

        var words = WordTokenRegex.Matches(groupName).Select(m => m.Value).ToList();
        var hasTeamWord = words.Any(w =>
            string.Equals(w, "team", StringComparison.OrdinalIgnoreCase)
            || string.Equals(w, "teams", StringComparison.OrdinalIgnoreCase));
        if (!hasTeamWord)
        {
            leagues = Array.Empty<string>();
            return false;
        }

        foreach (var word in words)
        {
            if (Table.TryGetValue(word, out var found))
            {
                leagues = NarrowLeaguesFromGroup(found, groupName);
                return true;
            }
        }

        leagues = Array.Empty<string>();
        return false;
    }

    /// <summary>
    /// Narrows dual-gender college league contexts (such as <c>NCAAB</c>) when the group name
    /// explicitly specifies men's or women's basketball/hockey.
    /// </summary>
    public static IReadOnlyList<string> NarrowLeaguesFromGroup(IReadOnlyList<string> leagues, string? groupName)
    {
        if (leagues.Count < 2 || string.IsNullOrWhiteSpace(groupName))
        {
            return leagues;
        }

        var hasMensBball = leagues.Contains("mens-college-basketball", StringComparer.OrdinalIgnoreCase);
        var hasWomensBball = leagues.Contains("womens-college-basketball", StringComparer.OrdinalIgnoreCase);
        if (hasMensBball && hasWomensBball)
        {
            if (WomensRegex.IsMatch(groupName))
            {
                return WomensCollegeBasketball;
            }

            if (MensRegex.IsMatch(groupName))
            {
                return MensCollegeBasketball;
            }
        }

        var hasMensHockey = leagues.Contains("mens-college-hockey", StringComparer.OrdinalIgnoreCase);
        var hasWomensHockey = leagues.Contains("womens-college-hockey", StringComparer.OrdinalIgnoreCase);
        if (hasMensHockey && hasWomensHockey)
        {
            if (WomensRegex.IsMatch(groupName))
            {
                return WomensCollegeHockey;
            }

            if (MensRegex.IsMatch(groupName))
            {
                return MensCollegeHockey;
            }
        }

        return leagues;
    }

    /// <summary>
    /// Resolves a channel's league context: first from a leading league token in the channel name,
    /// otherwise from a team group; narrows dual-gender college leagues using the group name.
    /// </summary>
    public static LeagueContext? ResolveContext(string? channelName, string? groupName)
    {
        var hasTeamGroup = TryMatchTeamGroup(groupName, out var groupLeagues);

        if (TryStripLeadingPrefix(channelName, out var nameLeagues, out var remainder))
        {
            var narrowed = NarrowLeaguesFromGroup(nameLeagues, groupName);
            var inMatchingTeamGroup = hasTeamGroup
                && groupLeagues.Any(gl => narrowed.Contains(gl, StringComparer.OrdinalIgnoreCase));
            return new LeagueContext(narrowed, remainder, inMatchingTeamGroup, FromNamePrefix: true);
        }

        if (hasTeamGroup)
        {
            return new LeagueContext(groupLeagues, (channelName ?? string.Empty).Trim(), IsTeamGroup: true, FromNamePrefix: false);
        }

        return null;
    }

    private static bool TryMatchPrefix(
        Regex regex,
        string input,
        out IReadOnlyList<string> leagues,
        out string remainder)
    {
        var m = regex.Match(input);
        if (m.Success && Table.TryGetValue(m.Groups["tok"].Value, out var found))
        {
            leagues = found;
            remainder = input[m.Length..].Trim();
            return true;
        }

        leagues = Array.Empty<string>();
        remainder = input;
        return false;
    }
}
