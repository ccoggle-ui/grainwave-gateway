// SPDX-License-Identifier: AGPL-3.0-or-later

using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;

namespace Grainwave.Sports;

/// <summary>
/// Pure name-based classifier for non-Teamarr live TV channels.
/// Applies rules in strict order (first match wins):
/// 1. Override -> 2. Placeholder -> 3. Network -> 4. Matchup -> 5. Single-team -> None.
/// </summary>
public static class SportsChannelClassifier
{
    private static readonly Regex CallsignRegex = new(
        @"\((?<cs>[A-Za-z][A-Za-z0-9\-]{2,11})\)",
        RegexOptions.Compiled);

    private static readonly Regex LeadingBracketCountryRegex = new(
        @"^[\[\(]\s*(?:USA|US|UK|GB|CA|CAN|AU|AUS|MX|MEX)\s*[\]\)]\s*",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private static readonly Regex LeadingDelimitedCountryRegex = new(
        @"^(?:USA|US|UK|GB|CA|CAN|AU|AUS|MX|MEX)\s*[:|\-]\s*",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private static readonly HashSet<string> TeamNoiseWords = new(StringComparer.Ordinal)
    {
        "team", "teams", "backup",
        "hd", "fhd", "uhd", "sd", "4k", "8k", "1080", "1080p", "720", "720p",
        "60fps", "hevc", "h265", "raw", "vip", "hq", "lq",
        "usa", "us", "uk", "ca", "can",
    };

    // League-scoped aliases: (leagueId, normalizedAlias) -> canonical normalized displayName or nickname.
    // Checked BEFORE the unique-location fallback so e.g. "FOX Redskins (WBFF) Baltimore MD"
    // resolves to Washington Commanders rather than Baltimore Ravens.
    private static readonly IReadOnlyDictionary<string, IReadOnlyDictionary<string, string>> LeagueTeamAliases =
        BuildLeagueTeamAliases();

    // Expanded location forms for team location stripping & location uniqueness
    // (e.g. "LA Clippers" has ESPN location "LA" which shares Los Angeles with "Los Angeles Lakers").
    private static readonly Dictionary<string, string> CanonicalLocationAliases = new(StringComparer.Ordinal)
    {
        ["la"] = "los angeles",
        ["ny"] = "new york",
        ["sf"] = "san francisco",
        ["kc"] = "kansas city",
        ["gb"] = "green bay",
        ["tb"] = "tampa bay",
        ["ne"] = "new england",
        ["no"] = "new orleans",
        ["lv"] = "las vegas",
        ["sj"] = "san jose",
        ["nj"] = "new jersey",
        ["saint louis"] = "st louis",
    };

    /// <summary>
    /// Classifies a single non-Teamarr channel using its raw name, optional group name,
    /// team catalogue, and optional override.
    /// </summary>
    public static SportsChannelClassification Classify(
        string channelName,
        string? groupName,
        SportsTeamCatalog catalog,
        SportsChannelOverride? channelOverride = null)
    {
        // Step 1: Override
        if (channelOverride is not null)
        {
            return ApplyOverride(channelOverride);
        }

        if (string.IsNullOrWhiteSpace(channelName))
        {
            return SportsChannelClassification.None("empty");
        }

        // Step 2: Placeholder
        if (SportPlaceholders.IsPlaceholderChannel(channelName))
        {
            return SportsChannelClassification.None("placeholder");
        }

        // Step 3: Network (ignores group; preserves league tokens and '+')
        if (SportsNetworkTable.TryMatchChannelName(channelName, out var network))
        {
            return new SportsChannelClassification(
                SportsChannelKind.Network,
                network.Leagues,
                null,
                network.Key,
                null,
                "network");
        }

        // League context for steps 4 and 5
        var context = LeagueTokens.ResolveContext(channelName, groupName);
        if (context is null || context.Leagues.Count == 0)
        {
            return SportsChannelClassification.None("no league context");
        }

        // Step 4: Matchup (never falls through to step 5)
        var parsedMatchup = MatchupNameParser.Parse(channelName, context.Leagues);
        if (parsedMatchup is not null)
        {
            return new SportsChannelClassification(
                SportsChannelKind.Matchup,
                context.Leagues,
                null,
                null,
                parsedMatchup.FeedNote,
                "matchup");
        }

        // Step 5: Single-team rule (pro leagues only)
        return ClassifySingleTeam(context, catalog ?? SportsTeamCatalog.Empty);
    }

    private static SportsChannelClassification ApplyOverride(SportsChannelOverride channelOverride)
    {
        switch (channelOverride.Kind)
        {
            case SportsChannelKind.Team:
            {
                var leagues = string.IsNullOrWhiteSpace(channelOverride.League)
                    ? Array.Empty<string>()
                    : new[] { channelOverride.League.Trim() };
                return new SportsChannelClassification(
                    SportsChannelKind.Team,
                    leagues,
                    channelOverride.EspnTeamId,
                    null,
                    channelOverride.Label,
                    "override: team");
            }

            case SportsChannelKind.Network:
            {
                var leagues = SportsNetworkTable.TryGetByKey(channelOverride.NetworkKey, out var def)
                    ? def.Leagues
                    : Array.Empty<string>();
                return new SportsChannelClassification(
                    SportsChannelKind.Network,
                    leagues,
                    null,
                    channelOverride.NetworkKey,
                    channelOverride.Label,
                    "override: network");
            }

            case SportsChannelKind.Excluded:
                return new SportsChannelClassification(
                    SportsChannelKind.Excluded,
                    Array.Empty<string>(),
                    null,
                    null,
                    null,
                    "override: excluded");

            default:
                return SportsChannelClassification.None("override: none");
        }
    }

    private static SportsChannelClassification ClassifySingleTeam(
        LeagueContext context,
        SportsTeamCatalog catalog)
    {
        if (context.Leagues.Count != 1 || !LeagueTokens.ProTeamLeagues.Contains(context.Leagues[0]))
        {
            return SportsChannelClassification.None("not a pro team league");
        }

        var leagueId = context.Leagues[0];
        var leagueTeams = catalog.Teams
            .Where(t => string.Equals(t.League, leagueId, StringComparison.OrdinalIgnoreCase))
            .ToList();
        if (leagueTeams.Count == 0)
        {
            return SportsChannelClassification.None("unresolved: empty league catalog");
        }

        // 1. Pull out any parenthesised callsign first and keep it for the label.
        var working = context.Remainder;
        string? callsign = null;
        working = CallsignRegex.Replace(working, m =>
        {
            var candidate = m.Groups["cs"].Value.Trim();
            if (callsign is null && !TeamNoiseWords.Contains(candidate.ToLowerInvariant()))
            {
                callsign = candidate;
                return " ";
            }

            return " ";
        });

        // 2. Drop leading country tags, punctuation, quality words, "teams", "backup".
        working = StripLeadingCountryTags(working);
        var tokens = TokenizeForTeam(working, leagueId);
        if (tokens.Count == 0)
        {
            return SportsChannelClassification.None("unresolved: empty name");
        }

        var normWords = tokens.Select(t => t.Norm).ToArray();
        var fullNormalized = string.Join(' ', normWords);

        // Build per-team index for this league.
        var entries = BuildLeagueTeamEntries(leagueId, leagueTeams);

        if (!context.IsTeamGroup)
        {
            // Outside a team group: exact match only against one of the team's accepted forms.
            var exactMatches = new List<(TeamEntry Entry, string MatchedForm)>();
            foreach (var entry in entries)
            {
                if (entry.ExactForms.Contains(fullNormalized))
                {
                    exactMatches.Add((entry, fullNormalized));
                }
            }

            if (exactMatches.Count == 1)
            {
                var hit = exactMatches[0];
                var label = BuildTeamLabel(tokens, hit.Entry, hit.MatchedForm, callsign);
                return new SportsChannelClassification(
                    SportsChannelKind.Team,
                    context.Leagues,
                    hit.Entry.Team.EspnId,
                    null,
                    label,
                    "team exact");
            }

            return SportsChannelClassification.None(
                exactMatches.Count > 1 ? "unresolved: multiple teams" : "no exact team match");
        }

        // Inside a team group:
        // Pass A: match by whole-word nickname or league-scoped alias (checked BEFORE unique-location fallback).
        var nicknameMatches = new Dictionary<string, (TeamEntry Entry, string MatchedForm)>(StringComparer.Ordinal);
        foreach (var entry in entries)
        {
            foreach (var seq in entry.InGroupMatchSequences)
            {
                if (ContainsWholeWordSequence(normWords, seq.Tokens))
                {
                    if (!nicknameMatches.TryGetValue(entry.Team.EspnId, out var existing)
                        || seq.Form.Length > existing.MatchedForm.Length)
                    {
                        nicknameMatches[entry.Team.EspnId] = (entry, seq.Form);
                    }
                }
            }
        }

        if (nicknameMatches.Count == 1)
        {
            var hit = nicknameMatches.Values.First();
            var label = BuildTeamLabel(tokens, hit.Entry, hit.MatchedForm, callsign);
            return new SportsChannelClassification(
                SportsChannelKind.Team,
                context.Leagues,
                hit.Entry.Team.EspnId,
                null,
                label,
                "team nickname");
        }

        if (nicknameMatches.Count > 1)
        {
            return SportsChannelClassification.None("unresolved: multiple teams");
        }

        // Pass B: fallback to location that is unique in the league.
        var locationGroups = BuildLocationGroups(entries);
        var matchedTeamsByLoc = new Dictionary<string, (TeamEntry Entry, string MatchedLoc)>(StringComparer.Ordinal);
        var matchedAmbiguousLocation = false;

        foreach (var (locNorm, locTokens, teamsAtLoc) in locationGroups)
        {
            if (!ContainsWholeWordSequence(normWords, locTokens))
            {
                continue;
            }

            if (teamsAtLoc.Count > 1)
            {
                matchedAmbiguousLocation = true;
            }
            else if (teamsAtLoc.Count == 1)
            {
                var onlyTeam = teamsAtLoc[0];
                if (!matchedTeamsByLoc.TryGetValue(onlyTeam.Team.EspnId, out var existing)
                    || locNorm.Length > existing.MatchedLoc.Length)
                {
                    matchedTeamsByLoc[onlyTeam.Team.EspnId] = (onlyTeam, locNorm);
                }
            }
        }

        if (matchedAmbiguousLocation && matchedTeamsByLoc.Count == 0)
        {
            return SportsChannelClassification.None("unresolved: ambiguous location");
        }

        if (matchedTeamsByLoc.Count == 1 && !matchedAmbiguousLocation)
        {
            var hit = matchedTeamsByLoc.Values.First();
            var label = BuildTeamLabel(tokens, hit.Entry, hit.MatchedLoc, callsign);
            return new SportsChannelClassification(
                SportsChannelKind.Team,
                context.Leagues,
                hit.Entry.Team.EspnId,
                null,
                label,
                "team location");
        }

        if (matchedTeamsByLoc.Count > 1 || (matchedAmbiguousLocation && matchedTeamsByLoc.Count > 0))
        {
            return SportsChannelClassification.None("unresolved: multiple teams");
        }

        return SportsChannelClassification.None("unresolved: no team match");
    }

    private static string? BuildTeamLabel(
        IReadOnlyList<DisplayToken> tokens,
        TeamEntry entry,
        string matchedForm,
        string? callsign)
    {
        var remove = new bool[tokens.Count];
        var normWords = tokens.Select(t => t.Norm).ToArray();

        // Remove the matched nickname / alias sequence.
        MarkSequence(normWords, SplitWords(matchedForm), remove);

        // Remove the team's own nickname and location word sequences.
        foreach (var seq in entry.LabelStripSequences)
        {
            MarkSequence(normWords, seq, remove);
        }

        var kept = new List<DisplayToken>(tokens.Count);
        for (var i = 0; i < tokens.Count; i++)
        {
            if (!remove[i])
            {
                kept.Add(tokens[i]);
            }
        }

        // Drop a two-letter US state / DC / Canadian province code at the very end of the name.
        if (kept.Count > 0
            && kept[^1].Norm.Length == 2
            && MatchupNameParser.UsStateAndCanadianProvinceCodes.Contains(kept[^1].Norm))
        {
            kept.RemoveAt(kept.Count - 1);
        }

        var parts = kept.Select(k => k.Display).ToList();
        if (!string.IsNullOrWhiteSpace(callsign))
        {
            parts.Add($"({callsign})");
        }

        if (parts.Count == 0)
        {
            return null;
        }

        return string.Join(' ', parts);
    }

    private static void MarkSequence(string[] words, string[] seq, bool[] remove)
    {
        if (seq.Length == 0 || seq.Length > words.Length)
        {
            return;
        }

        for (var i = 0; i <= words.Length - seq.Length; i++)
        {
            var match = true;
            for (var j = 0; j < seq.Length; j++)
            {
                if (!string.Equals(words[i + j], seq[j], StringComparison.Ordinal))
                {
                    match = false;
                    break;
                }
            }

            if (match)
            {
                for (var j = 0; j < seq.Length; j++)
                {
                    remove[i + j] = true;
                }
            }
        }
    }

    private static bool ContainsWholeWordSequence(string[] words, string[] seq)
    {
        if (seq.Length == 0 || seq.Length > words.Length)
        {
            return false;
        }

        for (var i = 0; i <= words.Length - seq.Length; i++)
        {
            var match = true;
            for (var j = 0; j < seq.Length; j++)
            {
                if (!string.Equals(words[i + j], seq[j], StringComparison.Ordinal))
                {
                    match = false;
                    break;
                }
            }

            if (match)
            {
                return true;
            }
        }

        return false;
    }

    private static string StripLeadingCountryTags(string text)
    {
        var working = text.Trim();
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

        return working;
    }

    private static List<DisplayToken> TokenizeForTeam(string text, string leagueId)
    {
        var result = new List<DisplayToken>();
        var rawParts = Regex.Split(text, @"[\s|/:\[\],;]+");
        foreach (var raw in rawParts)
        {
            if (string.IsNullOrWhiteSpace(raw))
            {
                continue;
            }

            // Split hyphenated display words like "Minneapolis-St." into separate matchable words
            // while dropping bare punctuation.
            var subParts = raw.Split('-', StringSplitOptions.RemoveEmptyEntries);
            foreach (var sub in subParts)
            {
                var display = sub.Trim('\'', '"', '(', ')', '!', '?', '•', '–', '—');
                var norm = NormalizeWords(display);
                if (norm.Length == 0)
                {
                    continue;
                }

                // A token containing internal punctuation might yield multiple words (e.g. "D.C." -> "d c" or "St.Louis").
                var normPieces = norm.Split(' ', StringSplitOptions.RemoveEmptyEntries);
                if (normPieces.Length == 1)
                {
                    var single = normPieces[0];
                    if (TeamNoiseWords.Contains(single)
                        || string.Equals(single, leagueId, StringComparison.OrdinalIgnoreCase))
                    {
                        continue;
                    }

                    result.Add(new DisplayToken(display, single));
                }
                else
                {
                    foreach (var piece in normPieces)
                    {
                        if (TeamNoiseWords.Contains(piece)
                            || string.Equals(piece, leagueId, StringComparison.OrdinalIgnoreCase))
                        {
                            continue;
                        }

                        result.Add(new DisplayToken(piece, piece));
                    }
                }
            }
        }

        return result;
    }

    private static List<TeamEntry> BuildLeagueTeamEntries(string leagueId, IReadOnlyList<SportsTeam> teams)
    {
        LeagueTeamAliases.TryGetValue(leagueId, out var aliasMap);

        var entries = new List<TeamEntry>(teams.Count);
        foreach (var team in teams)
        {
            var dispNorm = NormalizeWords(team.DisplayName);
            var shortNorm = NormalizeWords(team.ShortDisplayName);
            var locNorm = NormalizeWords(team.Location);
            var nickNorm = NormalizeWords(team.Nickname);

            var exactForms = new HashSet<string>(StringComparer.Ordinal);
            AddIfNonEmpty(exactForms, dispNorm);
            AddIfNonEmpty(exactForms, shortNorm);
            AddIfNonEmpty(exactForms, nickNorm);
            if (locNorm.Length > 0 && nickNorm.Length > 0 && !string.Equals(locNorm, nickNorm, StringComparison.Ordinal))
            {
                exactForms.Add($"{locNorm} {nickNorm}");
            }

            // Sequences matched inside a team group during Pass A (nicknames + league-scoped aliases).
            var inGroupForms = new HashSet<string>(StringComparer.Ordinal);
            if (nickNorm.Length > 0)
            {
                inGroupForms.Add(nickNorm);
            }

            // In pro US leagues (NFL/NBA/WNBA/NHL/MLB), ShortDisplayName is the nickname;
            // in MLS, DisplayName/Nickname is the club name ("Chicago Fire FC") while ShortDisplayName
            // can be just the city ("Chicago", "Atlanta") — so only add ShortDisplayName when it isn't
            // a bare city in MLS (aliases carry MLS nicknames like "Fire", "Timbers", "Sounders").
            if (!string.Equals(leagueId, "mls", StringComparison.OrdinalIgnoreCase))
            {
                AddIfNonEmpty(inGroupForms, shortNorm);
            }
            else
            {
                AddIfNonEmpty(inGroupForms, dispNorm);
            }

            // Add league-scoped aliases that target this team.
            if (aliasMap is not null)
            {
                foreach (var (alias, target) in aliasMap)
                {
                    if (string.Equals(target, dispNorm, StringComparison.Ordinal)
                        || string.Equals(target, nickNorm, StringComparison.Ordinal))
                    {
                        exactForms.Add(alias);
                        inGroupForms.Add(alias);
                    }
                }
            }

            // Sequences to remove from display label once this team matches.
            var labelStrips = new List<string[]>();
            if (nickNorm.Length > 0)
            {
                labelStrips.Add(SplitWords(nickNorm));
            }

            if (shortNorm.Length > 0 && !string.Equals(shortNorm, nickNorm, StringComparison.Ordinal))
            {
                labelStrips.Add(SplitWords(shortNorm));
            }

            if (locNorm.Length > 0)
            {
                labelStrips.Add(SplitWords(locNorm));
                if (CanonicalLocationAliases.TryGetValue(locNorm, out var expandedLoc))
                {
                    labelStrips.Add(SplitWords(expandedLoc));
                }
            }

            // Sort longest sequences first so multi-word names strip completely.
            labelStrips.Sort((a, b) => b.Length.CompareTo(a.Length));

            var inGroupSequences = inGroupForms
                .Select(f => new WordSequence(f, SplitWords(f)))
                .Where(s => s.Tokens.Length > 0)
                .OrderByDescending(s => s.Tokens.Length)
                .ToArray();

            entries.Add(new TeamEntry(team, locNorm, exactForms, inGroupSequences, labelStrips));
        }

        return entries;
    }

    private static List<(string LocNorm, string[] Tokens, List<TeamEntry> Teams)> BuildLocationGroups(
        IReadOnlyList<TeamEntry> entries)
    {
        var byCanonicalLoc = new Dictionary<string, List<TeamEntry>>(StringComparer.Ordinal);
        var surfaceFormsPerCanonical = new Dictionary<string, HashSet<string>>(StringComparer.Ordinal);

        foreach (var entry in entries)
        {
            if (entry.LocationNorm.Length == 0)
            {
                continue;
            }

            var canonical = CanonicalLocationAliases.TryGetValue(entry.LocationNorm, out var mapped)
                ? mapped
                : entry.LocationNorm;

            if (!byCanonicalLoc.TryGetValue(canonical, out var list))
            {
                list = new List<TeamEntry>();
                byCanonicalLoc[canonical] = list;
                surfaceFormsPerCanonical[canonical] = new HashSet<string>(StringComparer.Ordinal) { canonical };
            }

            list.Add(entry);
            surfaceFormsPerCanonical[canonical].Add(entry.LocationNorm);

            if (string.Equals(canonical, "st louis", StringComparison.Ordinal))
            {
                surfaceFormsPerCanonical[canonical].Add("saint louis");
            }
        }

        var result = new List<(string LocNorm, string[] Tokens, List<TeamEntry> Teams)>();
        foreach (var (canonical, teams) in byCanonicalLoc)
        {
            foreach (var surface in surfaceFormsPerCanonical[canonical])
            {
                // Avoid single-token 2-letter abbreviations (like "la", "ny") as standalone location fallbacks
                // unless they are multi-team ambiguous cities; full names like "los angeles" / "new york"
                // always participate.
                var toks = SplitWords(surface);
                if (toks.Length == 1 && toks[0].Length <= 2 && teams.Count == 1)
                {
                    continue;
                }

                result.Add((surface, toks, teams));
            }
        }

        return result;
    }

    private static void AddIfNonEmpty(HashSet<string> set, string value)
    {
        if (value.Length > 0)
        {
            set.Add(value);
        }
    }

    private static string[] SplitWords(string normalized)
        => normalized.Split(' ', StringSplitOptions.RemoveEmptyEntries);

    internal static string NormalizeWords(string? text)
    {
        if (string.IsNullOrWhiteSpace(text))
        {
            return string.Empty;
        }

        var decomposed = text.Normalize(NormalizationForm.FormKD);
        var sb = new StringBuilder(decomposed.Length);
        foreach (var ch in decomposed)
        {
            if (CharUnicodeInfo.GetUnicodeCategory(ch) == UnicodeCategory.NonSpacingMark)
            {
                continue;
            }

            if (ch == '.')
            {
                // Drop periods so "St. Louis" -> "st louis" and "D.C." -> "dc".
                continue;
            }

            if (char.IsLetterOrDigit(ch))
            {
                sb.Append(char.ToLowerInvariant(ch));
            }
            else
            {
                sb.Append(' ');
            }
        }

        return string.Join(' ', sb.ToString().Split(' ', StringSplitOptions.RemoveEmptyEntries));
    }

    private static IReadOnlyDictionary<string, IReadOnlyDictionary<string, string>> BuildLeagueTeamAliases()
    {
        return new Dictionary<string, IReadOnlyDictionary<string, string>>(StringComparer.OrdinalIgnoreCase)
        {
            ["nfl"] = new Dictionary<string, string>(StringComparer.Ordinal)
            {
                ["redskins"] = "washington commanders",
                ["washington redskins"] = "washington commanders",
                ["football team"] = "washington commanders",
                ["washington football team"] = "washington commanders",
                ["niners"] = "san francisco 49ers",
                ["san francisco niners"] = "san francisco 49ers",
                ["sf 49ers"] = "san francisco 49ers",
                ["bucs"] = "tampa bay buccaneers",
                ["tampa bay bucs"] = "tampa bay buccaneers",
                ["pats"] = "new england patriots",
                ["jags"] = "jacksonville jaguars",
                ["oakland raiders"] = "las vegas raiders",
                ["lv raiders"] = "las vegas raiders",
                ["san diego chargers"] = "los angeles chargers",
                ["la chargers"] = "los angeles chargers",
                ["st louis rams"] = "los angeles rams",
                ["la rams"] = "los angeles rams",
                ["ny giants"] = "new york giants",
                ["ny jets"] = "new york jets",
                ["kc chiefs"] = "kansas city chiefs",
                ["gb packers"] = "green bay packers",
                ["no saints"] = "new orleans saints",
            },
            ["nba"] = new Dictionary<string, string>(StringComparer.Ordinal)
            {
                ["los angeles clippers"] = "la clippers",
                ["la lakers"] = "los angeles lakers",
                ["cavs"] = "cleveland cavaliers",
                ["cleveland cavs"] = "cleveland cavaliers",
                ["mavs"] = "dallas mavericks",
                ["dallas mavs"] = "dallas mavericks",
                ["wolves"] = "minnesota timberwolves",
                ["twolves"] = "minnesota timberwolves",
                ["t wolves"] = "minnesota timberwolves",
                ["sixers"] = "philadelphia 76ers",
                ["philadelphia sixers"] = "philadelphia 76ers",
                ["blazers"] = "portland trail blazers",
                ["portland blazers"] = "portland trail blazers",
                ["okc thunder"] = "oklahoma city thunder",
                ["gs warriors"] = "golden state warriors",
                ["ny knicks"] = "new york knicks",
                ["sa spurs"] = "san antonio spurs",
                ["no pelicans"] = "new orleans pelicans",
            },
            ["mlb"] = new Dictionary<string, string>(StringComparer.Ordinal)
            {
                ["indians"] = "cleveland guardians",
                ["cleveland indians"] = "cleveland guardians",
                ["oakland athletics"] = "athletics",
                ["sacramento athletics"] = "athletics",
                ["dbacks"] = "arizona diamondbacks",
                ["d backs"] = "arizona diamondbacks",
                ["arizona dbacks"] = "arizona diamondbacks",
                ["la angels"] = "los angeles angels",
                ["anaheim angels"] = "los angeles angels",
                ["la dodgers"] = "los angeles dodgers",
                ["ny yankees"] = "new york yankees",
                ["yanks"] = "new york yankees",
                ["ny mets"] = "new york mets",
                ["saint louis cardinals"] = "st louis cardinals",
                ["devil rays"] = "tampa bay rays",
                ["tampa bay devil rays"] = "tampa bay rays",
                ["nats"] = "washington nationals",
            },
            ["nhl"] = new Dictionary<string, string>(StringComparer.Ordinal)
            {
                ["utah hockey club"] = "utah mammoth",
                ["utah hc"] = "utah mammoth",
                ["habs"] = "montreal canadiens",
                ["montreal habs"] = "montreal canadiens",
                ["leafs"] = "toronto maple leafs",
                ["bolts"] = "tampa bay lightning",
                ["avs"] = "colorado avalanche",
                ["pens"] = "pittsburgh penguins",
                ["caps"] = "washington capitals",
                ["isles"] = "new york islanders",
                ["las vegas golden knights"] = "vegas golden knights",
                ["saint louis blues"] = "st louis blues",
                ["ny rangers"] = "new york rangers",
                ["ny islanders"] = "new york islanders",
                ["la kings"] = "los angeles kings",
            },
            ["wnba"] = new Dictionary<string, string>(StringComparer.Ordinal)
            {
                ["la sparks"] = "los angeles sparks",
                ["ny liberty"] = "new york liberty",
                ["lv aces"] = "las vegas aces",
            },
            ["mls"] = new Dictionary<string, string>(StringComparer.Ordinal)
            {
                ["atlanta united"] = "atlanta united fc",
                ["montreal impact"] = "cf montreal",
                ["chicago fire"] = "chicago fire fc",
                ["fire"] = "chicago fire fc",
                ["rapids"] = "colorado rapids",
                ["crew"] = "columbus crew",
                ["dynamo"] = "houston dynamo fc",
                ["houston dynamo"] = "houston dynamo fc",
                ["inter miami"] = "inter miami cf",
                ["galaxy"] = "la galaxy",
                ["los angeles galaxy"] = "la galaxy",
                ["los angeles fc"] = "lafc",
                ["minnesota united"] = "minnesota united fc",
                ["revolution"] = "new england revolution",
                ["nycfc"] = "new york city fc",
                ["orlando city"] = "orlando city sc",
                ["union"] = "philadelphia union",
                ["timbers"] = "portland timbers",
                ["red bulls"] = "red bull new york",
                ["new york red bulls"] = "red bull new york",
                ["ny red bulls"] = "red bull new york",
                ["earthquakes"] = "san jose earthquakes",
                ["sounders"] = "seattle sounders fc",
                ["seattle sounders"] = "seattle sounders fc",
                ["sporting kc"] = "sporting kansas city",
                ["st louis city"] = "st louis city sc",
                ["whitecaps"] = "vancouver whitecaps",
                ["vancouver whitecaps fc"] = "vancouver whitecaps",
            },
        };
    }

    private readonly record struct DisplayToken(string Display, string Norm);
    private readonly record struct WordSequence(string Form, string[] Tokens);

    private sealed record TeamEntry(
        SportsTeam Team,
        string LocationNorm,
        HashSet<string> ExactForms,
        WordSequence[] InGroupMatchSequences,
        List<string[]> LabelStripSequences);
}
