// SPDX-License-Identifier: AGPL-3.0-or-later

using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;

namespace Grainwave.Sports;

/// <summary>
/// A known national or regional sports network.
/// </summary>
/// <param name="Key">Stable lowercase slug (e.g. <c>espn</c>, <c>nfl-network</c>, <c>sportsnet-pittsburgh</c>).</param>
/// <param name="DisplayName">Human-readable network name.</param>
/// <param name="Leagues">League ids for league-specific networks (e.g. <c>nfl</c> for NFL Network), or empty.</param>
/// <param name="AcceptedChannelForms">Normalized channel-name forms accepted for this network, including rebrand aliases.</param>
/// <param name="EspnBroadcastNames">
/// ESPN scoreboard broadcast names mapped to this network for <c>broadcast</c> channel linking, or empty.
/// </param>
public sealed record SportsNetworkDefinition(
    string Key,
    string DisplayName,
    IReadOnlyList<string> Leagues,
    IReadOnlyList<string> AcceptedChannelForms,
    IReadOnlyList<string> EspnBroadcastNames);

/// <summary>
/// Table of linear national and regional sports networks for channel-name classification.
/// Deliberately excludes broadcast affiliates (ABC, CBS, FOX, NBC), streaming-only services
/// (PursuitUP, Red Bull TV, WWE Network), and outdoor/hunting/fishing channels.
/// </summary>
public static class SportsNetworkTable
{
    private static readonly string[] NoLeagues = Array.Empty<string>();
    private static readonly string[] EmptyEspnNames = Array.Empty<string>();
    private static readonly string[] NflOnly = { "nfl" };
    private static readonly string[] NbaOnly = { "nba" };
    private static readonly string[] MlbOnly = { "mlb" };
    private static readonly string[] NhlOnly = { "nhl" };

    // Real ESPN broadcasts[].names mapped to canonical network keys.
    // Deliberately excludes broadcast affiliates (ABC, CBS, Fox, NBC), streaming services
    // (ESPN+, Peacock, Prime Video, Apple TV, Netflix), and the regionally ambiguous "Sportsnet".
    private static readonly IReadOnlyDictionary<string, IReadOnlyList<string>> EspnBroadcastNamesByKey =
        new Dictionary<string, IReadOnlyList<string>>(StringComparer.Ordinal)
        {
            ["espn"] = ["ESPN"],
            ["espn2"] = ["ESPN2"],
            ["espnu"] = ["ESPNU"],
            ["espnews"] = ["ESPNEWS"],
            ["fs1"] = ["FS1"],
            ["fs2"] = ["FS2"],
            ["cbs-sports-network"] = ["CBSSN"],
            ["nbcsn"] = ["NBCSN"],
            ["tnt"] = ["TNT"],
            ["tbs"] = ["TBS"],
            ["trutv"] = ["truTV"],
            ["usa-network"] = ["USA Net"],
            ["acc-network"] = ["ACC Network"],
            ["big-ten-network"] = ["BTN"],
            ["sec-network"] = ["SEC Network"],
            ["nba-tv"] = ["NBA TV"],
            ["nfl-network"] = ["NFL Net"],
            ["mlb-network"] = ["MLB Net"],
            ["nhl-network"] = ["NHL Net"],
            ["altitude-sports"] = ["Altitude Sports"],
            ["altitude-sports-2"] = ["Altitude 2 Sports"],
            ["marquee"] = ["Marquee Sports Net"],
            ["masn"] = ["MASN"],
            ["monumental-sports-network"] = ["MNMT"],
            ["monumental-sports-network-2"] = ["MNMT2"],
            ["msg"] = ["MSG"],
            ["msg2"] = ["MSG2"],
            ["msg-plus"] = ["MSGSN"],
            ["nbc-sports-bay-area"] = ["NBC Sports BA"],
            ["nbc-sports-bay-area-plus"] = ["NBC Sports BA +"],
            ["nbc-sports-california"] = ["NBC Sports CA"],
            ["nbc-sports-california-plus"] = ["NBCSCA+"],
            ["nbc-sports-philadelphia"] = ["NBC Sports Phil"],
            ["nbc-sports-philadelphia-plus"] = ["NBC Sports Phil +"],
            ["chicago-sports-network"] = ["CHSN"],
            ["nesn"] = ["NESN"],
            ["nesn-plus"] = ["NESN+"],
            ["sny"] = ["SNY"],
            ["space-city-home-network"] = ["Space City Home Network"],
            ["space-city-home-network-alternate"] = ["Space City Home (Alt.)", "Space City Home Network 2"],
            ["spectrum-sportsnet-lakers"] = ["Spectrum Sports Net"],
            ["spectrum-sportsnet-dodgers"] = ["SportsNet LA"],
            ["yes"] = ["YES"],
            ["sportsnet-one"] = ["Sportsnet One"],
            ["fanduel-sports-network-west"] = ["FanDuel SN West"],
        };

    // Leading country tags: "[USA]", "[US]", "(USA)", "USA |", "US:", "UK -", etc.
    // Bare "USA " without delimiter is NOT stripped so "USA NETWORK" remains intact.
    private static readonly Regex LeadingBracketCountryRegex = new(
        @"^[\[\(]\s*(?:USA|US|UK|GB|CA|CAN|AU|AUS|MX|MEX|FR|DE|ES|IT|NL|PT|BR|AR|IN|NZ|IE|EN)\s*[\]\)]\s*",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private static readonly Regex LeadingDelimitedCountryRegex = new(
        @"^(?:USA|US|UK|GB|CA|CAN|AU|AUS|MX|MEX|FR|DE|ES|IT|NL|PT|BR|AR|IN|NZ|IE)\s*[:|\-]\s*",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private static readonly HashSet<string> QualityWords = new(StringComparer.Ordinal)
    {
        "hd", "fhd", "uhd", "sd", "4k", "8k", "1080", "1080p", "720", "720p",
        "60fps", "hevc", "h265", "raw", "backup", "vip", "hq", "lq",
    };

    private static readonly IReadOnlyList<SportsNetworkDefinition> Definitions = BuildDefinitions();
    private static readonly Dictionary<string, SportsNetworkDefinition> ByForm = BuildFormIndex(Definitions);
    private static readonly Dictionary<string, SportsNetworkDefinition> ByKey = Definitions
        .ToDictionary(d => d.Key, StringComparer.OrdinalIgnoreCase);
    private static readonly IReadOnlyDictionary<string, IReadOnlyList<string>> DefaultEspnBroadcastIndex =
        BuildEspnBroadcastIndex(Definitions);

    /// <summary>Gets all known sports network definitions.</summary>
    public static IReadOnlyList<SportsNetworkDefinition> All => Definitions;

    /// <summary>
    /// Builds a case-insensitive lookup from trimmed ESPN broadcast name to canonical network keys.
    /// When <paramref name="definitions"/> is <see langword="null"/>, returns the cached index for <see cref="All"/>.
    /// </summary>
    public static IReadOnlyDictionary<string, IReadOnlyList<string>> BuildEspnBroadcastIndex(
        IReadOnlyList<SportsNetworkDefinition>? definitions = null)
    {
        if (definitions is null)
        {
            return DefaultEspnBroadcastIndex;
        }

        var map = new Dictionary<string, List<string>>(StringComparer.OrdinalIgnoreCase);
        foreach (var def in definitions)
        {
            if (string.IsNullOrWhiteSpace(def.Key)
                || def.EspnBroadcastNames is null
                || def.EspnBroadcastNames.Count == 0)
            {
                continue;
            }

            foreach (var rawName in def.EspnBroadcastNames)
            {
                var trimmed = rawName?.Trim();
                if (string.IsNullOrEmpty(trimmed))
                {
                    continue;
                }

                if (!map.TryGetValue(trimmed, out var keys))
                {
                    keys = new List<string>(1);
                    map[trimmed] = keys;
                }

                if (!keys.Contains(def.Key, StringComparer.OrdinalIgnoreCase))
                {
                    keys.Add(def.Key);
                }
            }
        }

        var result = new Dictionary<string, IReadOnlyList<string>>(map.Count, StringComparer.OrdinalIgnoreCase);
        foreach (var (name, keys) in map)
        {
            result[name] = keys;
        }

        return result;
    }

    /// <summary>Looks up a network definition by its canonical key.</summary>
    public static bool TryGetByKey(string? networkKey, out SportsNetworkDefinition network)
    {
        if (!string.IsNullOrWhiteSpace(networkKey) && ByKey.TryGetValue(networkKey.Trim(), out var found))
        {
            network = found;
            return true;
        }

        network = null!;
        return false;
    }

    /// <summary>
    /// Attempts to match a raw channel name against the network table after dropping only
    /// country tags, quality words, and punctuation other than <c>+</c>.
    /// League tokens are preserved so league networks (NFL Network, NBA TV, etc.) match here.
    /// </summary>
    public static bool TryMatchChannelName(string? channelName, out SportsNetworkDefinition network)
    {
        var normalized = NormalizeChannelName(channelName);
        if (normalized.Length > 0 && ByForm.TryGetValue(normalized, out var found))
        {
            network = found;
            return true;
        }

        network = null!;
        return false;
    }

    /// <summary>
    /// Normalizes a channel name for exact network-table lookup: strips leading country tags,
    /// folds diacritics to ASCII lowercase, drops punctuation other than <c>+</c>, attaches
    /// <c>+</c> to the preceding token, and removes quality/resolution words.
    /// </summary>
    public static string NormalizeChannelName(string? channelName)
    {
        if (string.IsNullOrWhiteSpace(channelName))
        {
            return string.Empty;
        }

        var working = channelName.Trim();

        // Strip leading country tags repeatedly (e.g. "[USA] US | ESPN").
        while (true)
        {
            var next = LeadingBracketCountryRegex.Replace(working, string.Empty);
            if (!ReferenceEquals(next, working))
            {
                working = next.TrimStart();
                continue;
            }

            next = LeadingDelimitedCountryRegex.Replace(working, string.Empty);
            if (!ReferenceEquals(next, working))
            {
                working = next.TrimStart();
                continue;
            }

            break;
        }

        // Fold diacritics and keep only letters, digits, and '+'; replace everything else with space.
        var decomposed = working.Normalize(NormalizationForm.FormKD);
        var sb = new StringBuilder(decomposed.Length);
        foreach (var ch in decomposed)
        {
            if (CharUnicodeInfo.GetUnicodeCategory(ch) == UnicodeCategory.NonSpacingMark)
            {
                continue;
            }

            if (char.IsLetterOrDigit(ch))
            {
                sb.Append(char.ToLowerInvariant(ch));
            }
            else if (ch == '+')
            {
                // Keep '+' distinct and attach to the preceding token if separated by spaces ("ESPN +" -> "espn+").
                while (sb.Length > 0 && sb[^1] == ' ')
                {
                    sb.Length--;
                }

                sb.Append('+');
                sb.Append(' ');
            }
            else
            {
                sb.Append(' ');
            }
        }

        var tokens = sb.ToString()
            .Split(' ', StringSplitOptions.RemoveEmptyEntries)
            .Where(t => !QualityWords.Contains(t))
            .ToArray();

        return string.Join(' ', tokens);
    }

    private static SportsNetworkDefinition Net(
        string key,
        string displayName,
        IReadOnlyList<string> leagues,
        params string[] forms)
        => new(
            key,
            displayName,
            leagues,
            forms.Select(NormalizeChannelName).Where(f => f.Length > 0).Distinct(StringComparer.Ordinal).ToArray(),
            EspnBroadcastNamesByKey.TryGetValue(key, out var espnNames) ? espnNames : EmptyEspnNames);

    private static IReadOnlyList<SportsNetworkDefinition> BuildDefinitions()
    {
        var list = new List<SportsNetworkDefinition>
        {
            // League-owned networks
            Net("nfl-network", "NFL Network", NflOnly, "NFL Network"),
            Net("nfl-redzone", "NFL RedZone", NflOnly, "NFL RedZone", "NFL Red Zone", "NFL RedZone Sunday", "NFL Red Zone Sunday"),
            Net("nba-tv", "NBA TV", NbaOnly, "NBA TV", "NBATV"),
            Net("mlb-network", "MLB Network", MlbOnly, "MLB Network", "MLBN"),
            Net("nhl-network", "NHL Network", NhlOnly, "NHL Network", "NHLN"),

            // National multi-sport & general cable carrying live games
            Net("espn", "ESPN", NoLeagues, "ESPN", "ESPN East", "ESPN West"),
            Net("espn-plus", "ESPN+", NoLeagues, "ESPN+", "ESPN Plus"),
            Net("espn2", "ESPN2", NoLeagues, "ESPN2", "ESPN 2"),
            Net("espnu", "ESPNU", NoLeagues, "ESPNU", "ESPN U"),
            Net("espnews", "ESPNEWS", NoLeagues, "ESPNEWS", "ESPN News"),
            Net("espn-deportes", "ESPN Deportes", NoLeagues, "ESPN Deportes"),
            Net("fs1", "FS1", NoLeagues, "FS1", "Fox Sports 1"),
            Net("fs2", "FS2", NoLeagues, "FS2", "Fox Sports 2"),
            Net("fox-deportes", "Fox Deportes", NoLeagues, "Fox Deportes"),
            Net("fox-soccer-plus", "Fox Soccer Plus", NoLeagues, "Fox Soccer Plus", "Fox Soccer+"),
            Net("cbs-sports-network", "CBS Sports Network", NoLeagues, "CBS Sports Network", "CBSSN"),
            Net("nbcsn", "NBCSN", NoLeagues, "NBCSN", "NBC Sports Network"),
            Net("tnt", "TNT", NoLeagues, "TNT", "TNT East", "TNT West"),
            Net("tbs", "TBS", NoLeagues, "TBS", "TBS East", "TBS West"),
            Net("trutv", "truTV", NoLeagues, "truTV", "truTV East", "truTV West"),
            Net("usa-network", "USA Network", NoLeagues, "USA Network", "USA Network East", "USA Network West"),

            // College conference networks
            Net("acc-network", "ACC Network", NoLeagues, "ACC Network", "ACCN"),
            Net("big-ten-network", "Big Ten Network", NoLeagues, "Big Ten Network", "BTN"),
            Net("big-ten-overflow-1", "Big Ten Overflow 1", NoLeagues, "Big Ten Overflow 1", "BTN Overflow 1"),
            Net("big-ten-overflow-2", "Big Ten Overflow 2", NoLeagues, "Big Ten Overflow 2", "BTN Overflow 2"),
            Net("big-ten-overflow-3", "Big Ten Overflow 3", NoLeagues, "Big Ten Overflow 3", "BTN Overflow 3"),
            Net("sec-network", "SEC Network", NoLeagues, "SEC Network", "SECN"),
            Net("pac-12-network", "Pac-12 Network", NoLeagues, "Pac-12 Network", "Pac 12 Network"),
            Net("pac-12-bay-area", "Pac-12 Bay Area", NoLeagues, "Pac-12 Bay Area", "Pac 12 Bay Area"),
            Net("pac-12-mountain", "Pac-12 Mountain", NoLeagues, "Pac-12 Mountain", "Pac 12 Mountain"),
            Net("pac-12-oregon", "Pac-12 Oregon", NoLeagues, "Pac-12 Oregon", "Pac 12 Oregon"),
            Net("pac-12-washington", "Pac-12 Washington", NoLeagues, "Pac-12 Washington", "Pac 12 Washington"),
            Net("longhorn-network", "Longhorn Network", NoLeagues, "Longhorn Network"),

            // Specialty & international linear sports networks
            Net("bein-sports", "beIN Sports", NoLeagues, "beIN Sports", "beIN Sport"),
            Net("bein-sports-4", "beIN Sports 4", NoLeagues, "beIN Sports 4"),
            Net("bein-sports-5", "beIN Sports 5", NoLeagues, "beIN Sports 5"),
            Net("bein-sports-6", "beIN Sports 6", NoLeagues, "beIN Sports 6"),
            Net("bein-sports-7", "beIN Sports 7", NoLeagues, "beIN Sports 7"),
            Net("bein-sports-8", "beIN Sports 8", NoLeagues, "beIN Sports 8"),
            Net("bein-sports-espanol", "beIN Sports en Español", NoLeagues, "beIN Sports Espanol", "beIN Sports en Espanol"),
            Net("bein-sports-la-liga", "beIN Sports La Liga", NoLeagues, "beIN Sports La Liga"),
            Net("bein-sports-xtra", "beIN Sports XTRA", NoLeagues, "beIN Sports XTRA", "beIN Sports Extra"),
            Net("tudn", "TUDN", NoLeagues, "TUDN", "Univision Deportes", "UDN"),
            Net("golf-channel", "Golf Channel", NoLeagues, "Golf Channel", "The Golf Channel"),
            Net("tennis-channel", "Tennis Channel", NoLeagues, "Tennis Channel"),
            Net("fight-network", "Fight Network", NoLeagues, "Fight Network", "The Fight Network"),
            Net("mavtv", "MAVTV", NoLeagues, "MAVTV", "MAV TV"),
            Net("motorvision-tv", "Motorvision TV", NoLeagues, "Motorvision TV", "Motorvision"),
            Net("next-level-sports", "Next Level Sports", NoLeagues, "Next Level Sports"),
            Net("stadium-1", "Stadium 1", NoLeagues, "Stadium 1", "Stadium"),
            Net("tvg", "TVG", NoLeagues, "TVG", "FanDuel TV"),
            Net("tvg2", "TVG2", NoLeagues, "TVG2", "TVG 2", "FanDuel Racing"),
            Net("vsin", "VSiN", NoLeagues, "VSiN"),
            Net("willow-cricket", "Willow Cricket", NoLeagues, "Willow Cricket", "Willow TV", "Willow"),
            Net("willow-extra", "Willow Extra", NoLeagues, "Willow Extra", "Willow Xtra"),

            // Regional Sports Networks (RSNs) + rebrand aliases
            Net("altitude-sports", "Altitude Sports", NoLeagues, "Altitude Sports", "Altitude"),
            Net("altitude-sports-2", "Altitude Sports 2", NoLeagues, "Altitude Sports 2", "Altitude 2"),
            Net("marquee", "Marquee Sports Network", NoLeagues, "Marquee Sports Network"),
            Net("masn", "MASN", NoLeagues, "MASN"),
            Net("masn2", "MASN 2", NoLeagues, "MASN 2", "MASN2"),
            Net(
                "monumental-sports-network",
                "Monumental Sports Network",
                NoLeagues,
                "Monumental Sports Network",
                "Monumental Sports",
                "NBC Sports Washington",
                "NBCS Washington",
                "CSN Mid-Atlantic",
                "Comcast SportsNet Mid-Atlantic"),
            Net(
                "monumental-sports-network-2",
                "Monumental Sports Network 2",
                NoLeagues,
                "Monumental Sports Network 2",
                "Monumental Sports Network Plus",
                "Monumental Sports Network+",
                "NBC Sports Washington Plus",
                "NBC Sports Washington+"),
            Net("msg", "MSG", NoLeagues, "MSG", "MSG Network"),
            Net("msg2", "MSG 2", NoLeagues, "MSG2", "MSG 2"),
            Net("msg-plus", "MSG+", NoLeagues, "MSG+", "MSG Plus", "MSGSN", "MSG Sportsnet"),
            Net("msg-plus-2", "MSG+ 2", NoLeagues, "MSG+ 2", "MSG Plus 2", "MSGSN 2"),
            Net("nbc-sports-bay-area", "NBC Sports Bay Area", NoLeagues, "NBC Sports Bay Area", "CSN Bay Area"),
            Net("nbc-sports-bay-area-plus", "NBC Sports Bay Area Plus", NoLeagues, "NBC Sports Bay Area Plus", "NBC Sports Bay Area+"),
            Net("nbc-sports-boston", "NBC Sports Boston", NoLeagues, "NBC Sports Boston", "CSN New England"),
            Net("nbc-sports-california", "NBC Sports California", NoLeagues, "NBC Sports California", "CSN California"),
            Net("nbc-sports-california-plus", "NBC Sports California Plus", NoLeagues, "NBC Sports California Plus", "NBC Sports California+"),
            Net("nbc-sports-chicago", "NBC Sports Chicago", NoLeagues, "NBC Sports Chicago", "CSN Chicago"),
            Net("nbc-sports-chicago-plus", "NBC Sports Chicago Plus", NoLeagues, "NBC Sports Chicago Plus", "NBC Sports Chicago+"),
            Net("chicago-sports-network", "Chicago Sports Network", NoLeagues, "Chicago Sports Network", "CHSN"),
            Net("nbc-sports-philadelphia", "NBC Sports Philadelphia", NoLeagues, "NBC Sports Philadelphia", "CSN Philadelphia"),
            Net("nbc-sports-philadelphia-plus", "NBC Sports Philadelphia Plus", NoLeagues, "NBC Sports Philadelphia Plus", "NBC Sports Philadelphia+"),
            Net("nesn", "NESN", NoLeagues, "NESN"),
            Net("nesn-plus", "NESN+", NoLeagues, "NESN+", "NESN Plus"),
            Net("root-sports", "ROOT Sports", NoLeagues, "ROOT Sports", "ROOT Sports Northwest"),
            Net("sny", "SNY", NoLeagues, "SNY", "SportsNet NY", "SportsNet New York"),
            Net("space-city-home-network", "Space City Home Network", NoLeagues, "Space City Home Network", "AT&T SportsNet Southwest", "ATT SportsNet Southwest"),
            Net("space-city-home-network-alternate", "Space City Home Network Alternate", NoLeagues, "Space City Home Network Alternate", "AT&T SportsNet Southwest Alternate"),
            Net("sportsnet-southwest-alternate", "SportsNet Southwest Alternate", NoLeagues, "SportsNet Southwest Alternate"),
            Net(
                "sportsnet-pittsburgh",
                "SportsNet Pittsburgh",
                NoLeagues,
                "SportsNet Pittsburgh",
                "AT&T SportsNet Pittsburgh",
                "ATT SportsNet Pittsburgh",
                "ROOT Sports Pittsburgh"),
            Net("spectrum-sportsnet-dodgers", "Spectrum SportsNet LA", NoLeagues, "Spectrum SportsNet Dodgers", "Spectrum SportsNet LA"),
            Net("spectrum-sportsnet-lakers", "Spectrum SportsNet", NoLeagues, "Spectrum SportsNet Lakers", "Spectrum SportsNet"),
            Net("yes", "YES Network", NoLeagues, "YES Network", "YES"),

            // Canadian national sports networks
            Net("tsn1", "TSN 1", NoLeagues, "TSN1", "TSN 1"),
            Net("tsn2", "TSN 2", NoLeagues, "TSN2", "TSN 2"),
            Net("tsn3", "TSN 3", NoLeagues, "TSN3", "TSN 3"),
            Net("tsn4", "TSN 4", NoLeagues, "TSN4", "TSN 4"),
            Net("tsn5", "TSN 5", NoLeagues, "TSN5", "TSN 5"),
            Net("sportsnet-east", "Sportsnet East", NoLeagues, "Sportsnet East", "SN East"),
            Net("sportsnet-ontario", "Sportsnet Ontario", NoLeagues, "Sportsnet Ontario", "SN Ontario"),
            Net("sportsnet-west", "Sportsnet West", NoLeagues, "Sportsnet West", "SN West"),
            Net("sportsnet-pacific", "Sportsnet Pacific", NoLeagues, "Sportsnet Pacific", "SN Pacific"),
            Net("sportsnet-one", "Sportsnet One", NoLeagues, "Sportsnet One", "SN One"),
            Net("sportsnet-360", "Sportsnet 360", NoLeagues, "Sportsnet 360", "SN 360"),
        };

        // FanDuel Sports Network (rebranded from Bally Sports, formerly Fox Sports regional)
        string[] fanduelRegions =
        {
            "Detroit", "Florida", "Great Lakes", "Indiana", "Kansas City",
            "Midwest", "North", "Ohio", "Oklahoma", "SoCal", "South",
            "Southeast", "Southwest", "Sun", "West", "Wisconsin",
        };
        foreach (var region in fanduelRegions)
        {
            var slug = "fanduel-sports-network-" + region.ToLowerInvariant().Replace(' ', '-');
            list.Add(Net(
                slug,
                $"FanDuel Sports Network {region}",
                NoLeagues,
                $"FanDuel Sports Network {region}",
                $"FanDuel Sports {region}",
                $"Bally Sports {region}",
                $"Fox Sports {region}"));
        }

        var keys = new HashSet<string>(list.Select(static d => d.Key), StringComparer.Ordinal);
        foreach (var mappedKey in EspnBroadcastNamesByKey.Keys)
        {
            if (!keys.Contains(mappedKey))
            {
                throw new InvalidOperationException(
                    $"ESPN broadcast mapping references unknown sports network key '{mappedKey}'.");
            }
        }

        return list;
    }

    private static Dictionary<string, SportsNetworkDefinition> BuildFormIndex(IReadOnlyList<SportsNetworkDefinition> definitions)
    {
        var map = new Dictionary<string, SportsNetworkDefinition>(StringComparer.Ordinal);
        foreach (var def in definitions)
        {
            foreach (var form in def.AcceptedChannelForms)
            {
                map[form] = def;
            }
        }

        return map;
    }
}
