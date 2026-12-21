// SPDX-License-Identifier: AGPL-3.0-or-later

using System;
using System.Collections.Generic;
using System.Globalization;
using System.Text.RegularExpressions;

namespace Grainwave.Sports;

/// <summary>A calendar date parsed from a channel name, optionally without a year.</summary>
public readonly record struct PartialDate(int Month, int Day, int? Year = null);

/// <summary>Structured fields extracted from a provider per-game (matchup) channel name.</summary>
/// <param name="AwaySide">First side text (cleaned of rankings, state parens, and quality tags).</param>
/// <param name="HomeSide">Second side text (cleaned of rankings, state parens, and quality tags).</param>
/// <param name="Leagues">League ids supplying context for game resolution.</param>
/// <param name="Date">Explicit calendar date parsed from the name, if any.</param>
/// <param name="ImpliedDayOfWeek">Weekday implied by a broadcast slot token (<c>SNF</c>, <c>MNF</c>, <c>TNF</c>), if any.</param>
/// <param name="Time">Kickoff/tipoff time of day parsed from the name, if any.</param>
/// <param name="TimeZoneId">IANA timezone id (e.g. <c>America/New_York</c>) if stated, else <see langword="null"/> (defaults to Eastern).</param>
/// <param name="FeedNote">Optional parenthesised broadcast/feed note (e.g. "Bruins Broadcast", "English").</param>
public sealed record ParsedMatchup(
    string AwaySide,
    string HomeSide,
    IReadOnlyList<string> Leagues,
    PartialDate? Date,
    DayOfWeek? ImpliedDayOfWeek,
    TimeOnly? Time,
    string? TimeZoneId,
    string? FeedNote);

/// <summary>
/// Pure parser for provider per-game channel names such as
/// <c>NHL 02: Philadelphia Flyers vs. Boston Bruins (Bruins Broadcast) @ 20 Dec 12:30 PM ET</c>
/// or <c>NFL | 14 - 4:25pm Cowboys at Rams</c>.
/// </summary>
public static class MatchupNameParser
{
    private static readonly Dictionary<string, int> MonthNames = new(StringComparer.OrdinalIgnoreCase)
    {
        ["jan"] = 1, ["january"] = 1,
        ["feb"] = 2, ["february"] = 2,
        ["mar"] = 3, ["march"] = 3,
        ["apr"] = 4, ["april"] = 4,
        ["may"] = 5,
        ["jun"] = 6, ["june"] = 6,
        ["jul"] = 7, ["july"] = 7,
        ["aug"] = 8, ["august"] = 8,
        ["sep"] = 9, ["sept"] = 9, ["september"] = 9,
        ["oct"] = 10, ["october"] = 10,
        ["nov"] = 11, ["november"] = 11,
        ["dec"] = 12, ["december"] = 12,
    };

    private static readonly Dictionary<string, string> TimeZoneAliases = new(StringComparer.OrdinalIgnoreCase)
    {
        ["et"] = "America/New_York",
        ["est"] = "America/New_York",
        ["edt"] = "America/New_York",
        ["ct"] = "America/Chicago",
        ["cst"] = "America/Chicago",
        ["cdt"] = "America/Chicago",
        ["mt"] = "America/Denver",
        ["mst"] = "America/Denver",
        ["mdt"] = "America/Denver",
        ["pt"] = "America/Los_Angeles",
        ["pst"] = "America/Los_Angeles",
        ["pdt"] = "America/Los_Angeles",
        ["at"] = "America/Halifax",
        ["ast"] = "America/Halifax",
        ["adt"] = "America/Halifax",
        ["utc"] = "UTC",
        ["gmt"] = "UTC",
        ["bst"] = "Europe/London",
        ["uk"] = "Europe/London",
        ["cet"] = "Europe/Paris",
        ["cest"] = "Europe/Paris",
    };

    private static readonly Dictionary<string, DayOfWeek> DayTokenMap = new(StringComparer.OrdinalIgnoreCase)
    {
        ["snf"] = DayOfWeek.Sunday,
        ["mnf"] = DayOfWeek.Monday,
        ["tnf"] = DayOfWeek.Thursday,
    };

    internal static readonly HashSet<string> UsStateAndCanadianProvinceCodes = new(StringComparer.OrdinalIgnoreCase)
    {
        // US states + DC
        "AL", "AK", "AZ", "AR", "CA", "CO", "CT", "DE", "FL", "GA",
        "HI", "ID", "IL", "IN", "IA", "KS", "KY", "LA", "ME", "MD",
        "MA", "MI", "MN", "MS", "MO", "MT", "NE", "NV", "NH", "NJ",
        "NM", "NY", "NC", "ND", "OH", "OK", "OR", "PA", "RI", "SC",
        "SD", "TN", "TX", "UT", "VT", "VA", "WA", "WV", "WI", "WY",
        "DC",
        // Canadian provinces & territories
        "AB", "BC", "MB", "NB", "NL", "NS", "NT", "NU", "ON", "PE",
        "QC", "SK", "YT",
    };

    private const string MonthPattern =
        @"(?:Jan(?:uary)?|Feb(?:ruary)?|Mar(?:ch)?|Apr(?:il)?|May|Jun(?:e)?|Jul(?:y)?|Aug(?:ust)?|Sep(?:t(?:ember)?)?|Oct(?:ober)?|Nov(?:ember)?|Dec(?:ember)?)\.?";

    private const string ZonePattern =
        @"(?:EST|EDT|ET|CST|CDT|CT|MST|MDT|MT|PST|PDT|PT|AST|ADT|UTC|GMT|BST|CET|CEST)";

    // Time token: 4:25pm, 08:25 PM ET, 730PM, 1230 PM, 2PM, 11AM ET.
    // Atomic group around the optional timezone prevents backtracking from leaving a bare "ET" token behind.
    private const string TimeTokenPattern =
        @"(?:(?<h1>\d{1,2}):(?<m1>\d{2})\s*(?<ap1>am|pm)|(?<h2>\d{1,2})(?<m2>\d{2})\s*(?<ap2>am|pm)|(?<h3>\d{1,2})\s*(?<ap3>am|pm))(?>\s+(?<tz>" + ZonePattern + @")\b)?\b";

    // Date token: "Dec 20", "Dec 20, 2026", "20 Dec", "20 Dec 2026", "2026-12-20", "12/20"
    private static readonly Regex MonthDayRegex = new(
        @"^(?<mon>" + MonthPattern + @")\s+(?<day>\d{1,2})(?:st|nd|rd|th)?(?:,?\s+(?<yr>\d{4}))?$",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private static readonly Regex DayMonthRegex = new(
        @"^(?<day>\d{1,2})(?:st|nd|rd|th)?\s+(?<mon>" + MonthPattern + @")(?:,?\s+(?<yr>\d{4}))?$",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private static readonly Regex IsoDateRegex = new(
        @"^(?<yr>\d{4})-(?<mon>\d{1,2})-(?<day>\d{1,2})$",
        RegexOptions.Compiled);

    private static readonly Regex SlashDateRegex = new(
        @"^(?<mon>\d{1,2})/(?<day>\d{1,2})(?:/(?<yr>\d{2,4}))?$",
        RegexOptions.Compiled);

    private static readonly Regex FullTimeRegex = new(
        @"^" + TimeTokenPattern + @"$",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private static readonly Regex LeadingDateRegex = new(
        @"^(?:(?<mon>" + MonthPattern + @")\s+(?<day>\d{1,2})(?:st|nd|rd|th)?(?:,?\s+(?<yr>\d{4}))?|(?<day2>\d{1,2})(?:st|nd|rd|th)?\s+(?<mon2>" + MonthPattern + @")(?:,?\s+(?<yr2>\d{4}))?)(?:\s*[-:|,]\s*|\s+)",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private static readonly Regex TrailingDateRegex = new(
        @"(?:\s*[-:|,]\s*|\s+)(?:(?<mon>" + MonthPattern + @")\s+(?<day>\d{1,2})(?:st|nd|rd|th)?(?:,?\s+(?<yr>\d{4}))?|(?<day2>\d{1,2})(?:st|nd|rd|th)?\s+(?<mon2>" + MonthPattern + @")(?:,?\s+(?<yr2>\d{4}))?)$",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private static readonly Regex LeadingTimeRegex = new(
        @"^" + TimeTokenPattern + @"(?:\s*[-:|,]\s*|\s+)",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private static readonly Regex TrailingTimeRegex = new(
        @"(?:\s*[-:|,]\s*|\s+)" + TimeTokenPattern + @"$",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private static readonly Regex LeadingDayTokenRegex = new(
        @"^(?<dt>SNF|MNF|TNF)(?:\s*[-:|]\s*|\s+)",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private static readonly Regex TrailingDayTokenRegex = new(
        @"(?:\s*[-:|]\s*|\s+)(?<dt>SNF|MNF|TNF)$",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private static readonly Regex MatchupSeparatorRegex = new(
        @"\s+(?:vs\.?|at|@)\s+",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private static readonly Regex RankingRegex = new(
        @"(?:^|\s)#\d+(?=\s|$)",
        RegexOptions.Compiled);

    private static readonly Regex ParenGroupRegex = new(
        @"\(([^()]+)\)",
        RegexOptions.Compiled);

    private static readonly Regex TrailingQualityRegex = new(
        @"(?:\s+(?:HD|FHD|UHD|SD|4K|8K|1080P?|720P?|60FPS|HEVC|RAW))+$",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private static readonly Regex MultiSpaceRegex = new(@"\s+", RegexOptions.Compiled);

    /// <summary>
    /// Parses a provider per-game channel name into its two sides plus optional schedule metadata and feed note.
    /// Returns <see langword="null"/> when the text does not contain two sides joined by <c>vs</c>, <c>vs.</c>,
    /// <c>at</c>, or <c>@</c> after removing prefix and date/time fragments.
    /// </summary>
    public static ParsedMatchup? Parse(string? name, IReadOnlyList<string>? leagues = null)
    {
        if (string.IsNullOrWhiteSpace(name))
        {
            return null;
        }

        var working = name.Trim();
        IReadOnlyList<string> effectiveLeagues = leagues is { Count: > 0 } ? leagues : Array.Empty<string>();

        if (LeagueTokens.TryStripLeadingPrefix(working, out var prefixLeagues, out var afterPrefix))
        {
            working = afterPrefix;
            if (effectiveLeagues.Count == 0)
            {
                effectiveLeagues = prefixLeagues;
            }
        }

        if (string.IsNullOrWhiteSpace(working))
        {
            return null;
        }

        PartialDate? date = null;
        TimeOnly? time = null;
        string? timeZoneId = null;
        DayOfWeek? impliedDayOfWeek = null;

        // 1. Peel trailing pipe-separated schedule fragments (e.g. "| 4:25 PM ET | Dec 20").
        while (true)
        {
            var pipeIdx = working.LastIndexOf('|');
            if (pipeIdx < 0)
            {
                break;
            }

            var tail = working[(pipeIdx + 1)..].Trim();
            if (TryParseScheduleFragment(tail, ref date, ref time, ref timeZoneId, ref impliedDayOfWeek))
            {
                working = working[..pipeIdx].TrimEnd();
                continue;
            }

            break;
        }

        // 2. Peel trailing '@' schedule fragment (e.g. "@ 20 Dec 12:30 PM ET").
        // Only removed when everything after the last '@' is purely date/time/zone metadata,
        // never when '@' joins two team sides ("Cowboys @ Rams").
        var lastAt = working.LastIndexOf('@');
        if (lastAt >= 0)
        {
            var tail = working[(lastAt + 1)..].Trim();
            if (TryParseScheduleFragment(tail, ref date, ref time, ref timeZoneId, ref impliedDayOfWeek))
            {
                working = working[..lastAt].TrimEnd();
            }
        }

        // 3. Peel leading day token, date, and/or time fragments (e.g. "SNF 8:20pm ...", "MNF ...").
        var changed = true;
        while (changed && working.Length > 0)
        {
            changed = false;

            var dtLead = LeadingDayTokenRegex.Match(working);
            if (dtLead.Success && DayTokenMap.TryGetValue(dtLead.Groups["dt"].Value, out var dow))
            {
                impliedDayOfWeek ??= dow;
                working = working[dtLead.Length..].TrimStart();
                changed = true;
                continue;
            }

            var timeLead = LeadingTimeRegex.Match(working);
            if (timeLead.Success && TryExtractTime(timeLead, out var parsedTime, out var parsedTz))
            {
                time ??= parsedTime;
                timeZoneId ??= parsedTz;
                working = working[timeLead.Length..].TrimStart();
                changed = true;
                continue;
            }

            var dateLead = LeadingDateRegex.Match(working);
            if (dateLead.Success && TryExtractDateMatch(dateLead, out var parsedDate))
            {
                date ??= parsedDate;
                working = working[dateLead.Length..].TrimStart();
                changed = true;
            }
        }

        // 4. Peel trailing bare date, time, or day token fragments (e.g. "... 730PM", "... 2PM").
        changed = true;
        while (changed && working.Length > 0)
        {
            changed = false;

            var timeTrail = TrailingTimeRegex.Match(working);
            if (timeTrail.Success && TryExtractTime(timeTrail, out var parsedTime, out var parsedTz))
            {
                time ??= parsedTime;
                timeZoneId ??= parsedTz;
                working = working[..timeTrail.Index].TrimEnd();
                changed = true;
                continue;
            }

            var dateTrail = TrailingDateRegex.Match(working);
            if (dateTrail.Success && TryExtractDateMatch(dateTrail, out var parsedDate))
            {
                date ??= parsedDate;
                working = working[..dateTrail.Index].TrimEnd();
                changed = true;
                continue;
            }

            var dtTrail = TrailingDayTokenRegex.Match(working);
            if (dtTrail.Success && DayTokenMap.TryGetValue(dtTrail.Groups["dt"].Value, out var dow))
            {
                impliedDayOfWeek ??= dow;
                working = working[..dtTrail.Index].TrimEnd();
                changed = true;
            }
        }

        // 5. Split remaining matchup text on vs / vs. / at / @.
        var sepMatch = MatchupSeparatorRegex.Match(working);
        if (!sepMatch.Success)
        {
            return null;
        }

        var rawLeft = working[..sepMatch.Index].Trim();
        var rawRight = working[(sepMatch.Index + sepMatch.Length)..].Trim();

        string? feedNote = null;
        var awaySide = CleanSide(rawLeft, ref feedNote, allowFeedNote: false);
        var homeSide = CleanSide(rawRight, ref feedNote, allowFeedNote: true);

        if (string.IsNullOrWhiteSpace(awaySide) || string.IsNullOrWhiteSpace(homeSide))
        {
            return null;
        }

        return new ParsedMatchup(
            awaySide,
            homeSide,
            effectiveLeagues,
            date,
            impliedDayOfWeek,
            time,
            timeZoneId,
            feedNote);
    }

    private static string CleanSide(string rawSide, ref string? feedNote, bool allowFeedNote)
    {
        if (string.IsNullOrWhiteSpace(rawSide))
        {
            return string.Empty;
        }

        var working = rawSide.Trim();

        // Extract or strip parenthesised fragments: 2-letter state/province codes like (WV) are
        // stripped without becoming feed notes; trailing feed notes like (Bruins Broadcast) or (English)
        // become the FeedNote label.
        var extractedFeedNote = feedNote;
        working = ParenGroupRegex.Replace(working, m =>
        {
            var inner = m.Groups[1].Value.Trim();
            if (inner.Length == 0)
            {
                return " ";
            }

            if (UsStateAndCanadianProvinceCodes.Contains(inner))
            {
                return " ";
            }

            if (allowFeedNote && extractedFeedNote is null)
            {
                extractedFeedNote = inner;
            }

            return " ";
        });
        feedNote = extractedFeedNote;

        // Strip AP rankings like "#3" or "#16".
        working = RankingRegex.Replace(working, " ");

        // Strip trailing quality tags if present.
        working = TrailingQualityRegex.Replace(working.Trim(), string.Empty);

        // Trim leftover separator punctuation around the edges.
        working = working.Trim(' ', '-', ':', '|', ',');
        return MultiSpaceRegex.Replace(working, " ").Trim();
    }

    private static bool TryParseScheduleFragment(
        string fragment,
        ref PartialDate? date,
        ref TimeOnly? time,
        ref string? timeZoneId,
        ref DayOfWeek? impliedDayOfWeek)
    {
        var text = fragment.Trim(' ', '-', ',', ':');
        if (text.Length == 0)
        {
            return false;
        }

        PartialDate? localDate = null;
        TimeOnly? localTime = null;
        string? localTz = null;
        DayOfWeek? localDow = null;

        // Try whole fragment as date, time, or day token first.
        if (TryParseDateExact(text, out var exactDate))
        {
            date ??= exactDate;
            return true;
        }

        var fullTime = FullTimeRegex.Match(text);
        if (fullTime.Success && TryExtractTime(fullTime, out var exactTime, out var exactTz))
        {
            time ??= exactTime;
            timeZoneId ??= exactTz;
            return true;
        }

        if (DayTokenMap.TryGetValue(text, out var exactDow))
        {
            impliedDayOfWeek ??= exactDow;
            return true;
        }

        // Otherwise try peeling a combination of day token + date + time (in any order)
        // and require that the ENTIRE fragment is consumed.
        var rem = text;
        var matchedAny = false;
        while (rem.Length > 0)
        {
            // Check exact remaining fragment first so a final "01:00 PM ET" or "20 Dec" is consumed cleanly.
            if (TryParseDateExact(rem, out var dEnd))
            {
                localDate ??= dEnd;
                rem = string.Empty;
                matchedAny = true;
                continue;
            }

            var tEnd = FullTimeRegex.Match(rem);
            if (tEnd.Success && TryExtractTime(tEnd, out var te, out var tze))
            {
                localTime ??= te;
                localTz ??= tze;
                rem = string.Empty;
                matchedAny = true;
                continue;
            }

            if (DayTokenMap.TryGetValue(rem, out var dowEnd))
            {
                localDow ??= dowEnd;
                rem = string.Empty;
                matchedAny = true;
                continue;
            }

            var dt = LeadingDayTokenRegex.Match(rem);
            if (dt.Success && DayTokenMap.TryGetValue(dt.Groups["dt"].Value, out var dow))
            {
                localDow ??= dow;
                rem = rem[dt.Length..].TrimStart(' ', '-', ',', ':');
                matchedAny = true;
                continue;
            }

            var ld = LeadingDateRegex.Match(rem);
            if (ld.Success && TryExtractDateMatch(ld, out var d))
            {
                localDate ??= d;
                rem = rem[ld.Length..].TrimStart(' ', '-', ',', ':');
                matchedAny = true;
                continue;
            }

            var lt = LeadingTimeRegex.Match(rem);
            if (lt.Success && TryExtractTime(lt, out var t, out var tz))
            {
                localTime ??= t;
                localTz ??= tz;
                rem = rem[lt.Length..].TrimStart(' ', '-', ',', ':');
                matchedAny = true;
                continue;
            }

            // Unconsumed non-schedule tokens remain -> not a pure schedule fragment.
            return false;
        }

        if (!matchedAny)
        {
            return false;
        }

        date ??= localDate;
        time ??= localTime;
        timeZoneId ??= localTz;
        impliedDayOfWeek ??= localDow;
        return true;
    }

    private static bool TryParseDateExact(string text, out PartialDate date)
    {
        var m = MonthDayRegex.Match(text);
        if (m.Success)
        {
            return TryBuildPartialDate(m.Groups["mon"].Value, m.Groups["day"].Value, m.Groups["yr"].Value, out date);
        }

        m = DayMonthRegex.Match(text);
        if (m.Success)
        {
            return TryBuildPartialDate(m.Groups["mon"].Value, m.Groups["day"].Value, m.Groups["yr"].Value, out date);
        }

        m = IsoDateRegex.Match(text);
        if (m.Success
            && int.TryParse(m.Groups["yr"].Value, CultureInfo.InvariantCulture, out var isoYear)
            && int.TryParse(m.Groups["mon"].Value, CultureInfo.InvariantCulture, out var isoMon)
            && int.TryParse(m.Groups["day"].Value, CultureInfo.InvariantCulture, out var isoDay)
            && IsValidMonthDay(isoMon, isoDay, isoYear))
        {
            date = new PartialDate(isoMon, isoDay, isoYear);
            return true;
        }

        m = SlashDateRegex.Match(text);
        if (m.Success
            && int.TryParse(m.Groups["mon"].Value, CultureInfo.InvariantCulture, out var sMon)
            && int.TryParse(m.Groups["day"].Value, CultureInfo.InvariantCulture, out var sDay))
        {
            int? sYear = null;
            if (m.Groups["yr"].Success && int.TryParse(m.Groups["yr"].Value, CultureInfo.InvariantCulture, out var rawYr))
            {
                sYear = rawYr < 100 ? 2000 + rawYr : rawYr;
            }

            if (IsValidMonthDay(sMon, sDay, sYear))
            {
                date = new PartialDate(sMon, sDay, sYear);
                return true;
            }
        }

        date = default;
        return false;
    }

    private static bool TryExtractDateMatch(Match match, out PartialDate date)
    {
        if (match.Groups["mon"].Success)
        {
            return TryBuildPartialDate(
                match.Groups["mon"].Value,
                match.Groups["day"].Value,
                match.Groups["yr"].Value,
                out date);
        }

        if (match.Groups["mon2"].Success)
        {
            return TryBuildPartialDate(
                match.Groups["mon2"].Value,
                match.Groups["day2"].Value,
                match.Groups["yr2"].Value,
                out date);
        }

        date = default;
        return false;
    }

    private static bool TryBuildPartialDate(string rawMonth, string rawDay, string rawYear, out PartialDate date)
    {
        var monKey = rawMonth.TrimEnd('.');
        if (!MonthNames.TryGetValue(monKey, out var month)
            || !int.TryParse(rawDay, CultureInfo.InvariantCulture, out var day))
        {
            date = default;
            return false;
        }

        int? year = null;
        if (!string.IsNullOrEmpty(rawYear) && int.TryParse(rawYear, CultureInfo.InvariantCulture, out var parsedYear))
        {
            year = parsedYear;
        }

        if (!IsValidMonthDay(month, day, year))
        {
            date = default;
            return false;
        }

        date = new PartialDate(month, day, year);
        return true;
    }

    private static bool IsValidMonthDay(int month, int day, int? year)
    {
        if (month < 1 || month > 12 || day < 1)
        {
            return false;
        }

        // Allow Feb 29 when year is omitted (resolved against leap year if nearest).
        var checkYear = year ?? 2024;
        return day <= DateTime.DaysInMonth(checkYear, month);
    }

    private static bool TryExtractTime(Match match, out TimeOnly time, out string? timeZoneId)
    {
        int hour;
        int minute;
        string ampm;

        if (match.Groups["h1"].Success)
        {
            hour = int.Parse(match.Groups["h1"].Value, CultureInfo.InvariantCulture);
            minute = int.Parse(match.Groups["m1"].Value, CultureInfo.InvariantCulture);
            ampm = match.Groups["ap1"].Value;
        }
        else if (match.Groups["h2"].Success)
        {
            hour = int.Parse(match.Groups["h2"].Value, CultureInfo.InvariantCulture);
            minute = int.Parse(match.Groups["m2"].Value, CultureInfo.InvariantCulture);
            ampm = match.Groups["ap2"].Value;
        }
        else if (match.Groups["h3"].Success)
        {
            hour = int.Parse(match.Groups["h3"].Value, CultureInfo.InvariantCulture);
            minute = 0;
            ampm = match.Groups["ap3"].Value;
        }
        else
        {
            time = default;
            timeZoneId = null;
            return false;
        }

        if (hour < 1 || hour > 12 || minute < 0 || minute > 59)
        {
            time = default;
            timeZoneId = null;
            return false;
        }

        var isPm = string.Equals(ampm, "pm", StringComparison.OrdinalIgnoreCase);
        var hour24 = (hour % 12) + (isPm ? 12 : 0);
        time = new TimeOnly(hour24, minute);

        timeZoneId = null;
        if (match.Groups["tz"].Success && TimeZoneAliases.TryGetValue(match.Groups["tz"].Value, out var resolvedTz))
        {
            timeZoneId = resolvedTz;
        }

        return true;
    }
}
