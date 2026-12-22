// SPDX-License-Identifier: AGPL-3.0-or-later
// Ported from JellyLive (owner-authored, relicensed by the author).

using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging;

namespace Grainwave.Sports;

/// <summary>
/// An immutable rebuild of the game index: every game on now or coming up in
/// <c>built - 6 h .. built + 24 h</c> with all the channels carrying it.
/// </summary>
/// <param name="BuiltUtc">When the snapshot was built (UTC).</param>
/// <param name="Games">The games, ordered by start time.</param>
/// <param name="ChannelCount">How many channels the build considered.</param>
/// <param name="ProgrammeCount">How many guide programmes the build considered.</param>
/// <param name="BuildSequence">Monotonic build number, incremented per successful build.</param>
public sealed record GameIndexSnapshot(
    DateTimeOffset BuiltUtc,
    IReadOnlyList<ChannelGame> Games,
    int ChannelCount,
    int ProgrammeCount,
    long BuildSequence = 0);

/// <summary>
/// Merges Teamarr event channels, Teamarr-less event channels and linear airings into one
/// <see cref="ChannelGame"/> per game, matched against the ESPN league schedules.
/// </summary>
/// <remarks>
/// <para>
/// The index is built in two layers so it never touches a network or a database per request:
/// <see cref="RebuildAsync"/> reads the injected <see cref="IGameGuideSource"/> and
/// <see cref="ITeamarrEventChannelSource"/>, fetches the ESPN priority window through
/// <see cref="LeagueScheduleService"/>, and calls the pure <see cref="Build"/>.
/// <see cref="GetGames"/> only reads <see cref="Current"/>.
/// </para>
/// <para>
/// The matching rules are ported unchanged from the JellyLive game index: teamarr channels are
/// identified by Teamarr's own metadata, by the <c>teamarr-event-</c> EPG id, or by the legacy
/// <c>Live Sports</c>/7000-7999 heuristics; every other channel is scanned for ESPN-matched or
/// self-described games. Games merge on the ESPN event id, then on canonical teams plus start
/// time, so a simulcast on forty affiliates is one game with forty channels.
/// </para>
/// </remarks>
public sealed class GameIndex : IGameChannelSource
{
    /// <summary>How far before "now" the index looks.</summary>
    public static readonly TimeSpan WindowBack = TimeSpan.FromHours(6);

    /// <summary>How many hours after "now" the index looks.</summary>
    public const int WindowAheadHours = 24;

    /// <summary>How far after "now" the index looks.</summary>
    public static readonly TimeSpan WindowAhead = TimeSpan.FromHours(WindowAheadHours);

    /// <summary>The EPG id prefix Teamarr gives the channels it creates.</summary>
    public const string TeamarrEventTvgIdPrefix = "teamarr-event-";

    private const string TeamarrSource = "teamarr";
    private const string LinearSource = "linear";
    private const string OtherLeagueId = "other";
    private const string DefaultLeagueName = "Sports";
    private const string LiveSportsGroupPrefix = "Live Sports";
    private const int TeamarrNumberMin = 7000;
    private const int TeamarrNumberMax = 7999;

    /// <summary>
    /// Air window assumed for a Teamarr event channel whose EPG has not arrived yet, so the
    /// channel is still listed for its game.
    /// </summary>
    private static readonly TimeSpan DefaultEventAirDuration = TimeSpan.FromHours(3);

    private static readonly Regex TeamarrSidesSeparatorRegex = new(@"\s+(?:vs\.?|v|versus|@|at)\s+", RegexOptions.IgnoreCase | RegexOptions.Compiled);
    private static readonly Regex SidesSeparatorRegex = new(@"\s+(?:vs\.?|v|versus|contre|x|@|at|[-\u2013\u2014/\u00d7])\s+", RegexOptions.IgnoreCase | RegexOptions.Compiled);

    // The last ':' or '|' in a title, skipping the colon of a clock time ("8:20pm").
    private static readonly Regex HeadDelimiterRegex = new(@"\||:(?!\d{2}\s*[ap]m\b)", RegexOptions.IgnoreCase | RegexOptions.RightToLeft | RegexOptions.Compiled);
    private static readonly Regex NonAlphanumericRegex = new("[^a-z0-9]+", RegexOptions.Compiled);

    private readonly LeagueScheduleService _leagueSchedules;
    private readonly IGameGuideSource _guideSource;
    private readonly ITeamarrEventChannelSource? _teamarrSource;
    private readonly ISportsChannelLinkSource? _channelLinkSource;
    private readonly ILogger<GameIndex>? _logger;
    private readonly TimeProvider _timeProvider;
    private readonly Func<SportsOptions> _optionsProvider;

    private GameIndexSnapshot? _current;
    private long _buildSequence;

    /// <summary>
    /// Initializes a new instance of the <see cref="GameIndex"/> class.
    /// </summary>
    /// <param name="leagueSchedules">The ESPN schedule service.</param>
    /// <param name="guideSource">The channel and guide programme source.</param>
    /// <param name="teamarrSource">Optional Teamarr event channel source.</param>
    /// <param name="logger">Optional logger.</param>
    /// <param name="timeProvider">Optional clock, for tests.</param>
    /// <param name="optionsProvider">Optional options provider, for tests.</param>
    /// <param name="channelLinkSource">Optional channel classification link source.</param>
    public GameIndex(
        LeagueScheduleService leagueSchedules,
        IGameGuideSource guideSource,
        ITeamarrEventChannelSource? teamarrSource = null,
        ILogger<GameIndex>? logger = null,
        TimeProvider? timeProvider = null,
        Func<SportsOptions>? optionsProvider = null,
        ISportsChannelLinkSource? channelLinkSource = null)
    {
        ArgumentNullException.ThrowIfNull(leagueSchedules);
        ArgumentNullException.ThrowIfNull(guideSource);

        _leagueSchedules = leagueSchedules;
        _guideSource = guideSource;
        _teamarrSource = teamarrSource;
        _channelLinkSource = channelLinkSource;
        _logger = logger;
        _timeProvider = timeProvider ?? TimeProvider.System;
        _optionsProvider = optionsProvider ?? (() => new SportsOptions());
    }

    /// <summary>Gets the current snapshot without building or blocking.</summary>
    public GameIndexSnapshot? Current => Volatile.Read(ref _current);

    /// <inheritdoc />
    public IReadOnlyList<ChannelGame> GetGames(DateTimeOffset from, DateTimeOffset to)
    {
        var snapshot = Current;
        if (snapshot is null || to <= from)
        {
            return Array.Empty<ChannelGame>();
        }

        var games = new List<ChannelGame>(snapshot.Games.Count);
        foreach (var game in snapshot.Games)
        {
            if (game.Channels is not { Count: > 0 } channels)
            {
                continue;
            }

            List<ChannelGameChannel>? activeChannels = null;
            foreach (var channel in channels)
            {
                if (string.IsNullOrWhiteSpace(channel.ChannelId)
                    || channel.AirStartUtc >= to
                    || channel.AirEndUtc <= from)
                {
                    continue;
                }

                activeChannels ??= new List<ChannelGameChannel>(channels.Count);
                activeChannels.Add(channel);
            }

            if (activeChannels is null)
            {
                continue;
            }

            games.Add(activeChannels.Count == channels.Count
                ? game
                : game with { Channels = activeChannels });
        }

        return games;
    }

    /// <summary>
    /// Rebuilds the index: reads the guide and Teamarr snapshots, fetches the ESPN priority
    /// window, and swaps in a new <see cref="Current"/>. Faults are logged, never thrown.
    /// </summary>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <returns>The new snapshot, the previous one when the build faulted, or <see langword="null"/> before the first build.</returns>
    public async Task<GameIndexSnapshot?> RebuildAsync(CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();

        try
        {
            var options = _optionsProvider();
            var now = _timeProvider.GetUtcNow();
            var windowStart = now - WindowBack;
            var windowEnd = now + WindowAhead;

            // The guide, Teamarr, and classification reads are in-memory snapshot reads, so they are
            // taken before the ESPN fetch instead of racing it: no branch can then be left unobserved.
            var channels = _guideSource.GetChannels();
            var programmes = _guideSource.GetProgrammes(windowStart, windowEnd);
            var teamarrEvents = _teamarrSource?.GetEventChannels() ?? Array.Empty<TeamarrEventChannel>();
            var classifications = _channelLinkSource?.GetClassifications();

            var scheduleDays = Math.Clamp(
                options.ScheduleDays,
                SportsOptions.MinScheduleDays,
                SportsOptions.MaxScheduleDays);
            var espnWindow = await _leagueSchedules
                .FetchPriorityWindowAsync(Leagues.All, scheduleDays, cancellationToken: cancellationToken)
                .ConfigureAwait(false);

            var schedule = ExtractWindowGames(espnWindow, windowStart.UtcDateTime, windowEnd.UtcDateTime);
            var sequence = Interlocked.Increment(ref _buildSequence);
            var snapshot = Build(channels, programmes, teamarrEvents, schedule, now, sequence, classifications);

            Volatile.Write(ref _current, snapshot);
            _logger?.LogInformation(
                "game index built: {GameCount} games in {ChannelCount} channels, {ProgrammeCount} programmes, {EspnGameCount} espn games, enrichment {EnrichmentStatus}",
                snapshot.Games.Count,
                snapshot.ChannelCount,
                snapshot.ProgrammeCount,
                schedule.Count,
                espnWindow.Health.EnrichmentStatus);

            return snapshot;
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex)
        {
            _logger?.LogError(ex, "Failed to build the game index");
            return Current;
        }
    }

    /// <summary>
    /// Builds a snapshot from already-loaded input. Pure: no clock, network or cache access,
    /// so tests can run it on fixtures.
    /// </summary>
    /// <param name="channels">The channels, with their snapshot indexes and groups.</param>
    /// <param name="programmes">Guide programmes (anything outside the window is ignored).</param>
    /// <param name="teamarrEvents">Teamarr's event channels; empty when Teamarr is not configured.</param>
    /// <param name="schedule">The ESPN games of the leagues.</param>
    /// <param name="nowUtc">The time the index is built for.</param>
    /// <param name="buildSequence">Optional monotonic build number, recorded on the snapshot.</param>
    /// <param name="classifications">Optional per-channel classifications keyed by encoded channel id.</param>
    /// <param name="networkDefinitions">Optional network table override for broadcast linking (defaults to <see cref="SportsNetworkTable.All"/>).</param>
    /// <returns>The immutable snapshot.</returns>
    public static GameIndexSnapshot Build(
        IReadOnlyList<GameGuideChannel> channels,
        IReadOnlyList<GameGuideProgramme> programmes,
        IReadOnlyList<TeamarrEventChannel> teamarrEvents,
        IReadOnlyList<ScheduledGame> schedule,
        DateTimeOffset nowUtc,
        long buildSequence = 0,
        IReadOnlyDictionary<string, SportsChannelClassification>? classifications = null,
        IReadOnlyList<SportsNetworkDefinition>? networkDefinitions = null)
    {
        ArgumentNullException.ThrowIfNull(channels);
        ArgumentNullException.ThrowIfNull(programmes);
        ArgumentNullException.ThrowIfNull(teamarrEvents);
        ArgumentNullException.ThrowIfNull(schedule);

        var now = nowUtc.UtcDateTime;
        var windowStart = now - WindowBack;
        var windowEnd = now + WindowAhead;
        var filteredSchedule = schedule
            .Where(g => g.StartUtc >= windowStart && g.StartUtc <= windowEnd)
            .ToList();

        var programmesByChannel = new Dictionary<string, List<GameGuideProgramme>>(StringComparer.Ordinal);
        foreach (var programme in programmes)
        {
            if (string.IsNullOrWhiteSpace(programme.ChannelId)
                || string.IsNullOrWhiteSpace(programme.Title)
                || programme.StartUtc.UtcDateTime >= windowEnd
                || programme.EndUtc.UtcDateTime < windowStart
                || programme.EndUtc <= programme.StartUtc)
            {
                continue;
            }

            if (!programmesByChannel.TryGetValue(programme.ChannelId, out var list))
            {
                list = new List<GameGuideProgramme>(4);
                programmesByChannel[programme.ChannelId] = list;
            }

            list.Add(programme);
        }

        foreach (var list in programmesByChannel.Values)
        {
            if (list.Count > 1)
            {
                list.Sort((a, b) => a.StartUtc.CompareTo(b.StartUtc));
            }
        }

        var teamarrByChannel = new Dictionary<string, TeamarrEventChannel>(StringComparer.Ordinal);
        foreach (var teamarrEvent in teamarrEvents)
        {
            if (!string.IsNullOrWhiteSpace(teamarrEvent.ChannelId))
            {
                teamarrByChannel[teamarrEvent.ChannelId] = teamarrEvent;
            }
        }

        var accumulator = new GameAccumulator(
            now,
            windowStart,
            windowEnd,
            new GameMatcher(filteredSchedule),
            filteredSchedule,
            teamarrByChannel,
            hasClassifications: classifications is { Count: > 0 },
            networkDefinitions: networkDefinitions);

        foreach (var channel in channels)
        {
            programmesByChannel.TryGetValue(channel.ChannelId, out var channelProgrammes);
            if (IsTeamarr(channel, teamarrByChannel))
            {
                accumulator.AddTeamarr(channel, channelProgrammes ?? (IReadOnlyList<GameGuideProgramme>)Array.Empty<GameGuideProgramme>());
                continue;
            }

            SportsChannelClassification? classification = null;
            if (classifications is not null && !string.IsNullOrWhiteSpace(channel.ChannelId))
            {
                classifications.TryGetValue(channel.ChannelId, out classification);
            }

            if (classification?.Kind == SportsChannelKind.Excluded)
            {
                continue;
            }

            var guideRepeatsName = channelProgrammes is not null
                && accumulator.AddLinear(channel, channelProgrammes);
            if (guideRepeatsName || classification?.Kind == SportsChannelKind.Matchup)
            {
                accumulator.AddEvent(channel, classification, guideRepeatsName);
            }

            if (classification is null)
            {
                continue;
            }

            switch (classification.Kind)
            {
                case SportsChannelKind.Network:
                    accumulator.AddBroadcast(channel, classification);
                    break;
                case SportsChannelKind.Team:
                    accumulator.AddTeam(channel, classification);
                    break;
            }
        }

        accumulator.AddUnscheduledEvents();

        return new GameIndexSnapshot(nowUtc, accumulator.ToGames(), channels.Count, programmes.Count, buildSequence);
    }

    /// <summary>
    /// Gets whether the channel carries a Teamarr event, from Teamarr's own metadata, the
    /// <c>teamarr-event-</c> EPG id prefix, or the legacy group/number heuristics.
    /// </summary>
    /// <param name="channel">The channel.</param>
    /// <param name="teamarrByChannel">Teamarr's event channels, keyed by channel id.</param>
    /// <returns><see langword="true"/> when every remaining programme on the channel is an event.</returns>
    internal static bool IsTeamarr(
        GameGuideChannel channel,
        IReadOnlyDictionary<string, TeamarrEventChannel> teamarrByChannel)
    {
        if (teamarrByChannel.ContainsKey(channel.ChannelId))
        {
            return true;
        }

        var tvgId = channel.TvgId?.Trim();
        if (!string.IsNullOrEmpty(tvgId) && tvgId.StartsWith(TeamarrEventTvgIdPrefix, StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        var group = channel.Group?.Trim();
        if (!string.IsNullOrEmpty(group) && group.StartsWith(LiveSportsGroupPrefix, StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        return int.TryParse(channel.Number, NumberStyles.Integer, CultureInfo.InvariantCulture, out var number)
            && number is >= TeamarrNumberMin and <= TeamarrNumberMax;
    }

    internal static string BuildUnmatchedGameId(
        string league,
        ParsedEvent? parsed,
        string title,
        DateTime startUtc,
        string? firstChannelId)
    {
        var seed = parsed is not null
            ? FormattableString.Invariant($"{league}|{parsed.Key}|{startUtc:yyyyMMddHHmm}")
            : FormattableString.Invariant($"{league}|{title}|{startUtc:yyyyMMddHHmm}|{firstChannelId}");
        return "t:" + Convert.ToHexString(SHA1.HashData(Encoding.UTF8.GetBytes(seed)), 0, 6).ToLowerInvariant();
    }

    internal static string FirstNonEmptyNotPlaceholder(params string?[] values)
        => values.FirstOrDefault(v => !string.IsNullOrWhiteSpace(v) && !SportPlaceholders.IsPlaceholderChannel(v))?.Trim() ?? string.Empty;

    internal static ParsedEvent? ParseLinearEvent(
        GameGuideProgramme programme,
        out string matchedTitle,
        out string? competition)
    {
        var description = programme.Description;
        var overviewHead = description is { Length: > 120 }
            ? description[..120]
            : description;

        foreach (var text in new[] { programme.SubTitle, programme.Title })
        {
            if (string.IsNullOrWhiteSpace(text))
            {
                continue;
            }

            var parsed = SportMatching.Parse(text);
            if (!parsed.IsMatch)
            {
                continue;
            }

            competition = parsed.Competition
                ?? SportMatching.CompetitionOf(programme.SubTitle)
                ?? SportMatching.CompetitionOf(programme.Title)
                ?? SportMatching.CompetitionOf(overviewHead);
            if (competition is null)
            {
                continue;
            }

            matchedTitle = text;
            return SplitScheduledSides(text) is { } sides && ParsedFromSides(sides[0], sides[1], competition) is { } scheduled
                ? scheduled
                : new ParsedEvent(competition, parsed.Key, true);
        }

        matchedTitle = string.Empty;
        competition = null;
        return null;
    }

    internal static ParsedEvent? ParsedFromTeams(ScheduledGame? game)
    {
        if (game?.Away is not { } away || game.Home is not { } home)
        {
            return null;
        }

        return ParsedFromSides(away.Name, home.Name, game.LeagueId);
    }

    internal static ParsedEvent? ParsedFromSides(string away, string home, string competition)
    {
        var a = SportMatching.CanonTeam(away);
        var b = SportMatching.CanonTeam(home);
        if (a.Length == 0 || b.Length == 0 || string.Equals(a, b, StringComparison.Ordinal))
        {
            return null;
        }

        var pair = string.CompareOrdinal(a, b) <= 0 ? $"{a}|{b}" : $"{b}|{a}";
        return new ParsedEvent(competition, pair, true);
    }

    internal static string? GroupSuffix(string? group)
    {
        var cleaned = (group ?? string.Empty).Trim();
        if (cleaned.Length == 0)
        {
            return null;
        }

        if (cleaned.StartsWith(LiveSportsGroupPrefix, StringComparison.OrdinalIgnoreCase))
        {
            var bar = cleaned.IndexOf('|');
            return bar >= 0 ? Clean(cleaned[(bar + 1)..]) : null;
        }

        return Clean(cleaned);
    }

    internal static string[]? SplitTeamarrSides(string? name)
    {
        if (string.IsNullOrWhiteSpace(name))
        {
            return null;
        }

        var s = SportMatching.MatchupLine(name).Trim();
        var bar = s.IndexOf('|');
        if (bar >= 0)
        {
            s = s[(bar + 1)..].Trim();
        }
        else
        {
            var colon = s.IndexOf(':');
            if (colon >= 0)
            {
                s = s[(colon + 1)..].Trim();
            }
        }

        var parts = s.Split('/', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        if (parts.Length != 2)
        {
            parts = TeamarrSidesSeparatorRegex.Split(s).Where(p => p.Length > 0).Select(p => p.Trim()).ToArray();
        }

        if (parts.Length != 2)
        {
            return null;
        }

        return parts[0].Length is >= 2 and <= 40 && parts[1].Length is >= 2 and <= 40 ? parts : null;
    }

    internal static string[]? SplitSides(string? text)
    {
        if (string.IsNullOrWhiteSpace(text))
        {
            return null;
        }

        text = SportMatching.MatchupLine(text);
        if (SplitScheduledSides(text) is { } scheduled)
        {
            return scheduled;
        }

        var parts = SidesSeparatorRegex.Split(StripCompetitionHead(text)).Select(p => p.Trim()).Where(p => p.Length > 0).ToArray();
        return parts.Length == 2 ? parts : null;
    }

    /// <summary>
    /// Splits a title that also states a kickoff date or time, such as
    /// <c>NFL | SNF 8:20pm Lions at Vikings</c>, without leaving the schedule text in a side.
    /// </summary>
    /// <param name="text">The title.</param>
    /// <returns>The two sides, or <see langword="null"/> when the title states no date or time.</returns>
    internal static string[]? SplitScheduledSides(string text)
    {
        text = SportMatching.MatchupLine(text);
        foreach (var candidate in new[] { text, StripCompetitionHead(text) })
        {
            if (MatchupNameParser.Parse(candidate) is { } parsed
                && (parsed.Date is not null || parsed.ImpliedDayOfWeek is not null || parsed.Time is not null))
            {
                return new[] { parsed.AwaySide, parsed.HomeSide };
            }
        }

        return null;
    }

    internal static string FirstNonEmpty(params string?[] values)
        => values.FirstOrDefault(v => !string.IsNullOrWhiteSpace(v))?.Trim() ?? string.Empty;

    internal static bool IsPlaceholderProgramme(GameGuideProgramme programme)
    {
        var titlePlaceholder = string.IsNullOrWhiteSpace(programme.Title)
            || SportPlaceholders.IsPlaceholderChannel(programme.Title);
        var subtitlePlaceholder = string.IsNullOrWhiteSpace(programme.SubTitle)
            || SportPlaceholders.IsPlaceholderChannel(programme.SubTitle);
        return titlePlaceholder && subtitlePlaceholder;
    }

    internal static string Slug(string text)
        => NonAlphanumericRegex.Replace(text.Trim().ToLowerInvariant(), "-").Trim('-');

    internal static decimal ParseChannelNumber(string? number)
        => decimal.TryParse(number, NumberStyles.AllowDecimalPoint, CultureInfo.InvariantCulture, out var value)
            ? value
            : decimal.MaxValue;

    /// <summary>
    /// Gets whether the guide explicitly says the programme is not sport. A guide with no
    /// categories (<see langword="null"/>) is unknown, not non-sport.
    /// </summary>
    /// <param name="programme">The programme.</param>
    /// <returns><see langword="true"/> only when categories are present and none is a sport category.</returns>
    internal static bool IsExplicitNonSport(GameGuideProgramme programme)
    {
        var categories = programme.Categories;
        if (categories is null || categories.Count == 0)
        {
            return false;
        }

        return !categories.Any(category => SportDetector.IsSportChannel(null, category));
    }

    internal static bool HasSportTitle(GameGuideProgramme programme)
        => SportDetector.IsSportProgramme(programme.SubTitle)
            || SportDetector.IsSportProgramme(programme.Title, programme.Description);

    private static IReadOnlyList<ScheduledGame> ExtractWindowGames(
        EspnWindowResult window,
        DateTime windowStart,
        DateTime windowEnd)
    {
        if (window.Days.Count == 0)
        {
            return Array.Empty<ScheduledGame>();
        }

        var games = new List<ScheduledGame>();
        var seenEventIds = new HashSet<string>(StringComparer.Ordinal);
        foreach (var day in window.Days)
        {
            if (day.Games is null || day.Games.Count == 0)
            {
                continue;
            }

            foreach (var game in day.Games)
            {
                if (game.StartUtc < windowStart || game.StartUtc > windowEnd)
                {
                    continue;
                }

                if (!string.IsNullOrWhiteSpace(game.EventId))
                {
                    if (seenEventIds.Add(game.EventId))
                    {
                        games.Add(game);
                    }
                }
                else
                {
                    games.Add(game);
                }
            }
        }

        return games
            .OrderBy(g => g.StartUtc)
            .ThenBy(g => g.LeagueId, StringComparer.Ordinal)
            .ToList();
    }

    private static string StripCompetitionHead(string text)
    {
        var s = text.Trim();
        var delimiter = HeadDelimiterRegex.Match(s);
        if (delimiter.Success && delimiter.Index > 0 && delimiter.Index < s.Length - 1)
        {
            var head = s[..delimiter.Index].Trim();
            if (SportMatching.CompetitionOf(head) is not null || SportDetector.IsSportProgramme(head))
            {
                return s[(delimiter.Index + 1)..].Trim();
            }
        }

        return s;
    }

    /// <summary>
    /// Finds the guide blocks that only repeat a matchup channel's own name. Providers fill such a
    /// channel's guide with back-to-back blocks, so their times say nothing about the game. A single
    /// name-titled block is a real airing unless the name states its own date.
    /// </summary>
    private static HashSet<GameGuideProgramme>? FindNameFiller(
        GameGuideChannel channel,
        IReadOnlyList<GameGuideProgramme> programmes)
    {
        if (MatchupNameParser.Parse(channel.Name) is not { } named)
        {
            return null;
        }

        var name = GameMatcher.Normalize(channel.Name);
        var filler = programmes
            .Where(p => string.Equals(GameMatcher.Normalize(p.Title), name, StringComparison.Ordinal))
            .ToHashSet<GameGuideProgramme>(ReferenceEqualityComparer.Instance);
        var statesDate = named.Date is not null || named.ImpliedDayOfWeek is not null;
        return filler.Count > 1 || (filler.Count == 1 && statesDate) ? filler : null;
    }

    private static string? Clean(string? value)
    {
        var cleaned = (value ?? string.Empty).Trim();
        return cleaned.Length == 0 ? null : cleaned;
    }

    /// <summary>
    /// Accumulates channels into games, merging by ESPN event id when known and otherwise by
    /// canonical teams + competition + start time.
    /// </summary>
    private sealed class GameAccumulator
    {
        private readonly DateTime _nowUtc;
        private readonly DateTime _windowStart;
        private readonly DateTime _windowEnd;
        private readonly GameMatcher _matcher;
        private readonly IReadOnlyList<ScheduledGame> _schedule;
        private readonly IReadOnlyDictionary<string, TeamarrEventChannel> _teamarrByChannel;
        private readonly Dictionary<(string LeagueId, string EspnTeamId), List<ScheduledGame>> _gamesByTeam;
        private readonly Dictionary<string, List<ScheduledGame>> _gamesByNetworkKey;
        private readonly Dictionary<string, GameBuilder> _byEventId = new(StringComparer.Ordinal);
        private readonly List<GameBuilder> _unmatched = new();
        private readonly List<GameBuilder> _unique = new();
        private readonly List<(GameGuideChannel Channel, ParsedMatchup Parsed, string? Label)> _unscheduledEvents = new();

        public GameAccumulator(
            DateTime nowUtc,
            DateTime windowStart,
            DateTime windowEnd,
            GameMatcher matcher,
            IReadOnlyList<ScheduledGame> schedule,
            IReadOnlyDictionary<string, TeamarrEventChannel> teamarrByChannel,
            bool hasClassifications,
            IReadOnlyList<SportsNetworkDefinition>? networkDefinitions)
        {
            _nowUtc = nowUtc;
            _windowStart = windowStart;
            _windowEnd = windowEnd;
            _matcher = matcher;
            _schedule = schedule;
            _teamarrByChannel = teamarrByChannel;
            _gamesByTeam = new Dictionary<(string LeagueId, string EspnTeamId), List<ScheduledGame>>();
            _gamesByNetworkKey = new Dictionary<string, List<ScheduledGame>>(StringComparer.OrdinalIgnoreCase);

            if (hasClassifications && schedule.Count > 0)
            {
                IndexScheduleForClassifications(schedule, networkDefinitions);
            }
        }

        private void IndexScheduleForClassifications(
            IReadOnlyList<ScheduledGame> schedule,
            IReadOnlyList<SportsNetworkDefinition>? networkDefinitions)
        {
            var broadcastIndex = SportsNetworkTable.BuildEspnBroadcastIndex(networkDefinitions);

            foreach (var game in schedule)
            {
                var leagueKey = (game.LeagueId ?? string.Empty).Trim().ToLowerInvariant();
                if (leagueKey.Length > 0)
                {
                    var awayId = game.Away?.EspnId?.Trim();
                    if (!string.IsNullOrEmpty(awayId))
                    {
                        AddTeamIndexEntry((leagueKey, awayId.ToLowerInvariant()), game);
                    }

                    var homeId = game.Home?.EspnId?.Trim();
                    if (!string.IsNullOrEmpty(homeId)
                        && !string.Equals(homeId, awayId, StringComparison.OrdinalIgnoreCase))
                    {
                        AddTeamIndexEntry((leagueKey, homeId.ToLowerInvariant()), game);
                    }
                }

                if (broadcastIndex.Count > 0 && game.Broadcasts is { Count: > 0 } broadcasts)
                {
                    HashSet<string>? matchedKeys = null;
                    foreach (var broadcast in broadcasts)
                    {
                        if (broadcast.Names is null)
                        {
                            continue;
                        }

                        foreach (var rawName in broadcast.Names)
                        {
                            var trimmed = rawName?.Trim();
                            if (string.IsNullOrEmpty(trimmed)
                                || !broadcastIndex.TryGetValue(trimmed, out var keys))
                            {
                                continue;
                            }

                            matchedKeys ??= new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                            foreach (var key in keys)
                            {
                                if (matchedKeys.Add(key))
                                {
                                    if (!_gamesByNetworkKey.TryGetValue(key, out var list))
                                    {
                                        list = new List<ScheduledGame>(4);
                                        _gamesByNetworkKey[key] = list;
                                    }

                                    list.Add(game);
                                }
                            }
                        }
                    }
                }
            }
        }

        private void AddTeamIndexEntry((string LeagueId, string EspnTeamId) key, ScheduledGame game)
        {
            if (!_gamesByTeam.TryGetValue(key, out var list))
            {
                list = new List<ScheduledGame>(2);
                _gamesByTeam[key] = list;
            }

            list.Add(game);
        }

        public void AddTeamarr(GameGuideChannel channel, IReadOnlyList<GameGuideProgramme> programmes)
        {
            if (SportPlaceholders.IsPlaceholderChannel(channel.Name))
            {
                return;
            }

            _teamarrByChannel.TryGetValue(channel.ChannelId, out var teamarrEvent);
            var programme = SelectTeamarrProgramme(programmes);

            // Teamarr creates the channel before Dispatcharr's EPG arrives for it, so an event
            // channel is still listed from Teamarr's own metadata when the guide has nothing.
            if (programme is null && teamarrEvent?.EventStartUtc is null)
            {
                return;
            }

            var suffix = GroupSuffix(channel.Group);
            var teamarrLeague = ResolveTeamarrLeague(teamarrEvent, suffix);
            var title = FirstNonEmptyNotPlaceholder(
                programme?.SubTitle,
                teamarrEvent?.EventName,
                programme?.Title,
                channel.Name);
            if (title.Length == 0)
            {
                return;
            }

            var airStart = programme?.StartUtc ?? teamarrEvent!.EventStartUtc!.Value;
            var airEnd = programme?.EndUtc ?? airStart + DefaultEventAirDuration;
            var espn = FindTeamarrSchedule(channel, teamarrEvent, title, teamarrLeague?.Id, airStart.UtcDateTime);
            var sides = SplitTeamarrSides(channel.Name);
            var leagueId = espn?.LeagueId
                ?? teamarrLeague?.Id
                ?? (suffix is not null ? Slug(suffix) : OtherLeagueId);
            var leagueName = espn is not null
                ? Leagues.DisplayName(espn.LeagueId)
                : teamarrLeague?.Name ?? suffix ?? DefaultLeagueName;

            var awayTeam = espn?.Away is { } away
                ? away.Name
                : teamarrEvent?.AwayTeam ?? sides?[0];
            var homeTeam = espn?.Home is { } home
                ? home.Name
                : teamarrEvent?.HomeTeam ?? sides?[1];
            var parsed = ParsedFromTeams(espn)
                ?? ParsedFromEventTeams(teamarrEvent, leagueId)
                ?? (sides is not null ? ParsedFromSides(sides[0], sides[1], leagueId) : null);

            AddCandidate(
                new GameBuilder
                {
                    EventId = espn?.EventId ?? TeamarrEventId(teamarrEvent),
                    League = leagueId,
                    LeagueName = leagueName,
                    Title = title,
                    Away = awayTeam,
                    Home = homeTeam,
                    StartUtc = espn?.StartUtc ?? airStart.UtcDateTime,
                    EndUtc = airEnd.UtcDateTime,
                    Parsed = parsed,
                },
                channel,
                TeamarrSource,
                title,
                airStart,
                airEnd);
        }

        /// <summary>Adds the channel's guide airings.</summary>
        /// <returns>
        /// <see langword="true"/> when the guide repeats the channel's own matchup name, so the game has to
        /// come from that name through <see cref="AddEvent"/>.
        /// </returns>
        public bool AddLinear(GameGuideChannel channel, IReadOnlyList<GameGuideProgramme> programmes)
        {
            var nameFiller = FindNameFiller(channel, programmes);
            foreach (var programme in programmes)
            {
                if (nameFiller is not null && nameFiller.Contains(programme))
                {
                    continue;
                }

                if (programme.StartUtc.UtcDateTime > _windowEnd || programme.EndUtc.UtcDateTime < _windowStart)
                {
                    continue;
                }

                if (string.IsNullOrWhiteSpace(programme.Title) && string.IsNullOrWhiteSpace(programme.SubTitle))
                {
                    continue;
                }

                if (IsPlaceholderProgramme(programme))
                {
                    continue;
                }

                var espn = FindLinearSchedule(programme);
                if (espn is not null)
                {
                    var title = FirstNonEmpty(programme.SubTitle, programme.Title, channel.Name);
                    AddCandidate(
                        new GameBuilder
                        {
                            EventId = espn.EventId,
                            League = espn.LeagueId,
                            LeagueName = Leagues.DisplayName(espn.LeagueId),
                            Title = title,
                            Away = espn.Away?.Name,
                            Home = espn.Home?.Name,
                            StartUtc = espn.StartUtc,
                            EndUtc = programme.EndUtc.UtcDateTime,
                            Parsed = ParsedFromTeams(espn),
                        },
                        channel,
                        LinearSource,
                        title,
                        programme.StartUtc,
                        programme.EndUtc);
                    continue;
                }

                if (IsExplicitNonSport(programme) && !HasSportTitle(programme))
                {
                    continue;
                }

                var parsed = ParseLinearEvent(programme, out var matchedTitle, out var competition);
                if (parsed is null || competition is null)
                {
                    continue;
                }

                var sides = SplitSides(matchedTitle);
                AddCandidate(
                    new GameBuilder
                    {
                        EventId = null,
                        League = competition,
                        LeagueName = Leagues.DisplayName(competition),
                        Title = matchedTitle,
                        Away = sides?[0],
                        Home = sides?[1],
                        StartUtc = programme.StartUtc.UtcDateTime,
                        EndUtc = programme.EndUtc.UtcDateTime,
                        Parsed = parsed,
                    },
                    channel,
                    LinearSource,
                    matchedTitle,
                    programme.StartUtc,
                    programme.EndUtc);
            }

            return nameFiller is not null;
        }

        public void AddEvent(GameGuideChannel channel, SportsChannelClassification? classification, bool guideRepeatsName)
        {
            var parsed = MatchupNameParser.Parse(channel.Name, classification?.Leagues);
            if (parsed is null)
            {
                return;
            }

            var label = !string.IsNullOrWhiteSpace(classification?.Label) ? classification.Label : parsed.FeedNote;
            var resolution = MatchupResolver.Resolve(parsed, _schedule, _nowUtc);
            if (resolution is null)
            {
                if (guideRepeatsName)
                {
                    _unscheduledEvents.Add((channel, parsed, label));
                }

                return;
            }

            var game = resolution.Game;
            var airStartUtc = MatchupResolver.ResolveChannelStartUtc(parsed, game, _nowUtc);
            var airStart = new DateTimeOffset(airStartUtc, TimeSpan.Zero);
            var airEnd = airStart + SportsChannelLinks.SyntheticAirDuration;
            var title = ResolveScheduledGameTitle(game, channel.Name);

            AddCandidate(
                BuildSyntheticCandidate(game, title),
                channel,
                SportsChannelLinks.EventSource,
                title,
                airStart,
                airEnd,
                confirmed: resolution.Confirmed,
                label: label,
                teamId: null);
        }

        /// <summary>
        /// Adds the filler channels whose named game ESPN does not have, at the start the name states.
        /// Runs after every channel so they can join a game another channel's guide described.
        /// </summary>
        public void AddUnscheduledEvents()
        {
            foreach (var (channel, parsed, label) in _unscheduledEvents)
            {
                if (SportMatching.CompetitionOf(channel.Name) is not { } competition
                    || ParsedFromSides(parsed.AwaySide, parsed.HomeSide, competition) is not { } parsedEvent
                    || MatchupResolver.ResolveStatedStartUtc(parsed, _nowUtc) is not { } statedStart)
                {
                    continue;
                }

                var existing = _unmatched.FirstOrDefault(b =>
                    b.Parsed is not null
                    && SportMatching.SameEvent(b.Parsed, b.StartUtc, parsedEvent, b.StartUtc)
                    && (b.StartUtc - statedStart).Duration() <= GameMatcher.StartTolerance);
                if (existing is null
                    && (statedStart + SportsChannelLinks.SyntheticAirDuration <= _nowUtc
                        || IsScheduledNearby(parsed, statedStart)))
                {
                    // The stated date has passed, or ESPN has the game but the name did not pin it down.
                    continue;
                }

                var airStart = new DateTimeOffset(statedStart, TimeSpan.Zero);
                var title = $"{parsed.AwaySide} @ {parsed.HomeSide}";
                AddCandidate(
                    new GameBuilder
                    {
                        League = competition,
                        LeagueName = Leagues.DisplayName(competition),
                        Title = title,
                        Away = parsed.AwaySide,
                        Home = parsed.HomeSide,
                        StartUtc = existing?.StartUtc ?? statedStart,
                        Parsed = parsedEvent,
                    },
                    channel,
                    SportsChannelLinks.EventSource,
                    title,
                    airStart,
                    airStart + SportsChannelLinks.SyntheticAirDuration,
                    label: label);
            }
        }

        private bool IsScheduledNearby(ParsedMatchup parsed, DateTime startUtc)
            => _matcher.FindGames($"{parsed.AwaySide} vs {parsed.HomeSide}")
                .Any(g => (g.StartUtc - startUtc).Duration() < TimeSpan.FromHours(12));

        public void AddBroadcast(GameGuideChannel channel, SportsChannelClassification classification)
        {
            var networkKey = classification.NetworkKey?.Trim();
            if (string.IsNullOrEmpty(networkKey)
                || !_gamesByNetworkKey.TryGetValue(networkKey, out var games))
            {
                return;
            }

            foreach (var game in games)
            {
                if (classification.Leagues.Count > 0
                    && !classification.Leagues.Any(l => string.Equals(l, game.LeagueId, StringComparison.OrdinalIgnoreCase)))
                {
                    continue;
                }

                var airStart = new DateTimeOffset(EnsureUtc(game.StartUtc), TimeSpan.Zero);
                var airEnd = airStart + SportsChannelLinks.SyntheticAirDuration;
                var title = ResolveScheduledGameTitle(game, channel.Name);

                AddCandidate(
                    BuildSyntheticCandidate(game, title),
                    channel,
                    SportsChannelLinks.BroadcastSource,
                    title,
                    airStart,
                    airEnd,
                    confirmed: false,
                    label: classification.Label,
                    teamId: null);
            }
        }

        public void AddTeam(GameGuideChannel channel, SportsChannelClassification classification)
        {
            var teamId = classification.EspnTeamId?.Trim();
            if (string.IsNullOrEmpty(teamId) || classification.Leagues.Count == 0)
            {
                return;
            }

            var normalizedTeamId = teamId.ToLowerInvariant();
            foreach (var league in classification.Leagues)
            {
                var leagueKey = (league ?? string.Empty).Trim().ToLowerInvariant();
                if (leagueKey.Length == 0
                    || !_gamesByTeam.TryGetValue((leagueKey, normalizedTeamId), out var games))
                {
                    continue;
                }

                foreach (var game in games)
                {
                    var airStart = new DateTimeOffset(EnsureUtc(game.StartUtc), TimeSpan.Zero);
                    var airEnd = airStart + SportsChannelLinks.SyntheticAirDuration;
                    var title = ResolveScheduledGameTitle(game, channel.Name);

                    AddCandidate(
                        BuildSyntheticCandidate(game, title),
                        channel,
                        SportsChannelLinks.TeamSource,
                        title,
                        airStart,
                        airEnd,
                        confirmed: false,
                        label: classification.Label,
                        teamId: teamId);
                }
            }
        }

        public IReadOnlyList<ChannelGame> ToGames()
        {
            var builders = _byEventId.Values
                .Concat(_unmatched)
                .Concat(_unique)
                .Where(b => b.StartUtc <= _windowEnd
                    && (b.EndUtc is { } endUtc
                        ? endUtc >= _windowStart
                        : b.StartUtc >= _windowStart || b.Channels.Any(c => c.AirEndUtc.UtcDateTime >= _windowStart)))
                .ToList();

            return builders
                .OrderBy(b => b.StartUtc)
                .ThenBy(b => b.LeagueName, StringComparer.OrdinalIgnoreCase)
                .ThenBy(b => b.Title, StringComparer.OrdinalIgnoreCase)
                .Select(b => new ChannelGame(
                    b.Id ?? BuildGameId(b),
                    b.League,
                    b.Title,
                    new DateTimeOffset(b.StartUtc, TimeSpan.Zero),
                    b.EndUtc is { } endUtc ? new DateTimeOffset(endUtc, TimeSpan.Zero) : null,
                    b.Away,
                    b.Home,
                    b.Channels
                        .OrderBy(c => SportsChannelLinks.GetSourceRank(c.Source, c.Confirmed))
                        .ThenBy(c => ParseChannelNumber(c.Number))
                        .ThenBy(c => c.Name, StringComparer.OrdinalIgnoreCase)
                        .ToList(),
                    b.LeagueName))
                .ToList();
        }

        private static GameBuilder BuildSyntheticCandidate(ScheduledGame game, string title)
            => new()
            {
                EventId = game.EventId,
                League = game.LeagueId,
                LeagueName = Leagues.DisplayName(game.LeagueId),
                Title = title,
                Away = game.Away?.Name,
                Home = game.Home?.Name,
                StartUtc = EnsureUtc(game.StartUtc),
                EndUtc = null,
                Parsed = ParsedFromTeams(game),
            };

        private static string ResolveScheduledGameTitle(ScheduledGame game, string fallbackChannelName)
        {
            if (!string.IsNullOrWhiteSpace(game.Label))
            {
                return game.Label.Trim();
            }

            if (game.Away is not null && game.Home is not null)
            {
                return $"{game.Away.Name} @ {game.Home.Name}";
            }

            return fallbackChannelName;
        }

        private static DateTime EnsureUtc(DateTime value) => value.Kind switch
        {
            DateTimeKind.Utc => value,
            DateTimeKind.Local => value.ToUniversalTime(),
            _ => DateTime.SpecifyKind(value, DateTimeKind.Utc),
        };

        private static string BuildGameId(GameBuilder builder)
            => !string.IsNullOrEmpty(builder.EventId)
                ? "espn:" + builder.EventId
                : BuildUnmatchedGameId(builder.League, builder.Parsed, builder.Title, builder.StartUtc, builder.Channels.FirstOrDefault()?.ChannelId);

        private static string? TeamarrEventId(TeamarrEventChannel? teamarrEvent)
        {
            var eventId = teamarrEvent?.EventId?.Trim();
            return string.IsNullOrEmpty(eventId) ? null : eventId;
        }

        private static ParsedEvent? ParsedFromEventTeams(TeamarrEventChannel? teamarrEvent, string leagueId)
            => teamarrEvent?.AwayTeam is { Length: > 0 } away && teamarrEvent?.HomeTeam is { Length: > 0 } home
                ? ParsedFromSides(away, home, leagueId)
                : null;

        private static League? ResolveTeamarrLeague(TeamarrEventChannel? teamarrEvent, string? suffix)
            => Leagues.FromLegacyGroupSuffix(teamarrEvent?.League)
                ?? Leagues.FromGroupSuffix(teamarrEvent?.League)
                ?? Leagues.FromLegacyGroupSuffix(suffix)
                ?? Leagues.FromGroupSuffix(suffix);

        private void AddCandidate(
            GameBuilder candidate,
            GameGuideChannel channel,
            string source,
            string title,
            DateTimeOffset airStart,
            DateTimeOffset airEnd,
            bool confirmed = true,
            string? label = null,
            string? teamId = null)
        {
            GameBuilder? target = null;
            if (!string.IsNullOrEmpty(candidate.EventId))
            {
                if (!_byEventId.TryGetValue(candidate.EventId, out target) && candidate.Parsed is not null)
                {
                    // A linear airing that could not be matched to ESPN may already describe this
                    // game; promote it instead of emitting the same game twice.
                    var promoted = _unmatched.FirstOrDefault(b => IsSameUnmatchedEvent(b, candidate));
                    if (promoted is not null)
                    {
                        _unmatched.Remove(promoted);
                        promoted.EventId = candidate.EventId;
                        promoted.League = candidate.League;
                        promoted.LeagueName = candidate.LeagueName;
                        promoted.StartUtc = candidate.StartUtc;
                        promoted.Away = candidate.Away ?? promoted.Away;
                        promoted.Home = candidate.Home ?? promoted.Home;
                        _byEventId[candidate.EventId] = promoted;
                        target = promoted;
                    }
                }
            }
            else if (candidate.Parsed is not null)
            {
                target = _unmatched.FirstOrDefault(b => IsSameUnmatchedEvent(b, candidate))
                    ?? _byEventId.Values.FirstOrDefault(b => IsSameUnmatchedEvent(b, candidate));
            }

            if (target is null)
            {
                candidate.Channels.Add(new ChannelGameChannel(
                    channel.ChannelId,
                    channel.Number,
                    channel.Name,
                    source,
                    title,
                    airStart,
                    airEnd,
                    channel.LogoUrl,
                    channel.Group,
                    channel.Index,
                    confirmed,
                    label,
                    teamId));

                if (!string.IsNullOrEmpty(candidate.EventId))
                {
                    _byEventId[candidate.EventId] = candidate;
                }
                else if (candidate.Parsed is not null)
                {
                    _unmatched.Add(candidate);
                }
                else
                {
                    _unique.Add(candidate);
                }

                return;
            }

            target.Merge(candidate, channel, source, title, airStart, airEnd, confirmed, label, teamId);
        }

        private static bool IsSameUnmatchedEvent(GameBuilder existing, GameBuilder candidate)
            => existing.Parsed is not null
                && candidate.Parsed is not null
                && SportMatching.SameEvent(existing.Parsed, existing.StartUtc, candidate.Parsed, candidate.StartUtc);

        private GameGuideProgramme? SelectTeamarrProgramme(IReadOnlyList<GameGuideProgramme> programmes)
        {
            var usable = programmes
                .Where(p => p.StartUtc.UtcDateTime < _windowEnd && p.EndUtc.UtcDateTime > _windowStart)
                .Where(p => !IsExplicitNonSport(p))
                .Where(p => !IsPlaceholderProgramme(p))
                .ToList();
            if (usable.Count == 0)
            {
                return null;
            }

            return usable.FirstOrDefault(p => p.StartUtc.UtcDateTime <= _nowUtc && p.EndUtc.UtcDateTime > _nowUtc)
                ?? usable.FirstOrDefault(p => p.StartUtc.UtcDateTime > _nowUtc)
                ?? usable[0];
        }

        private ScheduledGame? FindLinearSchedule(GameGuideProgramme programme)
        {
            ScheduledGame? best = null;
            var bestDelta = TimeSpan.MaxValue;
            foreach (var text in new[] { programme.SubTitle, programme.Title })
            {
                if (string.IsNullOrWhiteSpace(text))
                {
                    continue;
                }

                foreach (var game in _matcher.FindGames(text))
                {
                    if (!GameMatcher.StartsNear(game, programme.StartUtc.UtcDateTime))
                    {
                        continue;
                    }

                    var delta = (game.StartUtc - programme.StartUtc.UtcDateTime).Duration();
                    if (delta < bestDelta)
                    {
                        best = game;
                        bestDelta = delta;
                    }
                }
            }

            return best;
        }

        private ScheduledGame? FindTeamarrSchedule(
            GameGuideChannel channel,
            TeamarrEventChannel? teamarrEvent,
            string title,
            string? leagueId,
            DateTime startUtc)
        {
            // Teamarr's own event id is authoritative: trust it without a second lookup.
            var eventId = TeamarrEventId(teamarrEvent);
            if (eventId is not null)
            {
                var byId = _schedule.FirstOrDefault(g => string.Equals(g.EventId, eventId, StringComparison.Ordinal));
                if (byId is not null)
                {
                    return byId;
                }
            }

            var pool = leagueId is null
                ? _schedule
                : _schedule.Where(g => string.Equals(g.LeagueId, leagueId, StringComparison.Ordinal)).ToList();

            ScheduledGame? best = null;
            var bestDelta = TimeSpan.MaxValue;
            foreach (var game in _matcher.FindGames(title).Concat(_matcher.FindGames(channel.Name)))
            {
                if (!pool.Contains(game) || !GameMatcher.StartsNear(game, startUtc))
                {
                    continue;
                }

                var delta = (game.StartUtc - startUtc).Duration();
                if (delta < bestDelta)
                {
                    best = game;
                    bestDelta = delta;
                }
            }

            if (best is not null)
            {
                return best;
            }

            var sides = SplitTeamarrSides(channel.Name)
                ?? SplitTeamarrSides(title)
                ?? SplitTeamarrSides(teamarrEvent?.EventName);
            if (sides is null)
            {
                return null;
            }

            var a = GameMatcher.Normalize(sides[0]);
            var b = GameMatcher.Normalize(sides[1]);
            if (a.Length == 0 || b.Length == 0 || string.Equals(a, b, StringComparison.Ordinal))
            {
                return null;
            }

            foreach (var game in pool)
            {
                if (!GameMatcher.StartsNear(game, startUtc))
                {
                    continue;
                }

                var sameOrder = game.AwayNames.Contains(a) && game.HomeNames.Contains(b);
                var reversed = game.AwayNames.Contains(b) && game.HomeNames.Contains(a);
                if (!sameOrder && !reversed)
                {
                    continue;
                }

                var delta = (game.StartUtc - startUtc).Duration();
                if (delta < bestDelta)
                {
                    best = game;
                    bestDelta = delta;
                }
            }

            return best;
        }

        private sealed class GameBuilder
        {
            public string? EventId { get; set; }

            public string League { get; set; } = OtherLeagueId;

            public string LeagueName { get; set; } = DefaultLeagueName;

            public string Title { get; set; } = string.Empty;

            public string? Away { get; set; }

            public string? Home { get; set; }

            public DateTime StartUtc { get; set; }

            public DateTime? EndUtc { get; set; }

            public ParsedEvent? Parsed { get; init; }

            public List<ChannelGameChannel> Channels { get; } = new();

            public string? Id => string.IsNullOrEmpty(EventId) ? null : "espn:" + EventId;

            public void Merge(
                GameBuilder other,
                GameGuideChannel channel,
                string source,
                string title,
                DateTimeOffset airStart,
                DateTimeOffset airEnd,
                bool confirmed,
                string? label,
                string? teamId)
            {
                // Derive game end time only from real-window sources (teamarr / linear).
                if (SportsChannelLinks.HasRealAirWindow(source)
                    && other.EndUtc is { } otherEnd
                    && (!EndUtc.HasValue || otherEnd > EndUtc.Value))
                {
                    EndUtc = otherEnd;
                }

                if (string.IsNullOrWhiteSpace(Title) && !string.IsNullOrWhiteSpace(other.Title))
                {
                    Title = other.Title;
                }

                if (Away is null && other.Away is not null)
                {
                    Away = other.Away;
                }

                if (Home is null && other.Home is not null)
                {
                    Home = other.Home;
                }

                var incoming = new ChannelGameChannel(
                    channel.ChannelId,
                    channel.Number,
                    channel.Name,
                    source,
                    title,
                    airStart,
                    airEnd,
                    channel.LogoUrl,
                    channel.Group,
                    channel.Index,
                    confirmed,
                    label,
                    teamId);

                var incomingRank = SportsChannelLinks.GetSourceRank(source, confirmed);
                for (var i = 0; i < Channels.Count; i++)
                {
                    var existing = Channels[i];
                    if (string.Equals(existing.ChannelId, channel.ChannelId, StringComparison.Ordinal))
                    {
                        // Higher-ranked source replaces lower-ranked one, keeping the winner's air window.
                        if (incomingRank < SportsChannelLinks.GetSourceRank(existing.Source, existing.Confirmed))
                        {
                            Channels[i] = incoming;
                        }

                        return;
                    }
                }

                Channels.Add(incoming);
            }
        }
    }
}
