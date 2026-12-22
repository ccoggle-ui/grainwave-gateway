// SPDX-License-Identifier: AGPL-3.0-or-later
// Ported from JellyLive (owner-authored, relicensed by the author).

using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.DependencyInjection;

namespace Grainwave.Sports;

/// <summary>
/// Built and pre-serialized v2 sports schedule payload.
/// </summary>
public sealed record ScheduleResult(
    ScheduleResponse Response,
    byte[] Utf8Bytes,
    byte[] GzipBytes);

/// <summary>
/// Pre-serialization schedule token and deferred payload builder so 304 responses avoid DTO construction and JSON serialization.
/// </summary>
public sealed record PreparedSchedule(
    string Token,
    Func<ScheduleResult> BuildPayload);

/// <summary>
/// Built and pre-serialized v2 live scores payload.
/// </summary>
public sealed record LiveResult(
    LiveResponse Response,
    byte[] Utf8Bytes,
    byte[] GzipBytes);

/// <summary>
/// Built and pre-serialized v2 game detail payload.
/// </summary>
public sealed record GameDetailResult(
    GameDetailResponse Response,
    byte[] Utf8Bytes,
    byte[] GzipBytes);

/// <summary>
/// Pre-serialization detail token and deferred payload builder so 304 responses avoid DTO construction and JSON serialization.
/// </summary>
public sealed record PreparedGameDetail(
    string Token,
    Func<GameDetailResult> BuildPayload);

/// <summary>
/// Built and pre-serialized v2 game enrichment payload.
/// </summary>
public sealed record GameEnrichmentPayloadResult(
    GameEnrichmentResponse Response,
    byte[] Utf8Bytes,
    byte[] GzipBytes);

/// <summary>
/// Pre-serialization enrichment token and deferred payload builder so 304 responses avoid DTO construction and JSON serialization.
/// </summary>
public sealed record PreparedGameEnrichment(
    string Token,
    Func<GameEnrichmentPayloadResult> BuildPayload);

/// <summary>
/// Filters, ranks, and shapes v2 <see cref="ScheduleCatalogSnapshot"/>, <see cref="LiveStateSnapshot"/>,
/// and <see cref="GameEnrichmentResult"/> entries for a user's visible channels and <see cref="IUserFollows"/>.
/// </summary>
public sealed class SportsService
{
    /// <summary>
    /// Minimum allowed <c>days</c> query parameter for the v2 schedule endpoint.
    /// </summary>
    public const int MinScheduleDays = 1;

    /// <summary>
    /// Maximum allowed <c>days</c> query parameter for the v2 schedule endpoint.
    /// </summary>
    public const int MaxScheduleDays = 8;

    /// <summary>
    /// Default <c>days</c> query parameter for the v2 schedule endpoint.
    /// </summary>
    public const int DefaultScheduleDays = 8;

    /// <summary>
    /// Default IANA time zone for the v2 schedule endpoint.
    /// </summary>
    public const string DefaultTimeZoneId = "America/New_York";

    private static readonly string EmptyHash = Convert.ToHexStringLower(SHA256.HashData(Array.Empty<byte>()));
    private static readonly TimeZoneInfo EasternTimeZone = ResolveEasternTimeZone();
    private static readonly Dictionary<string, int> SportOrder = BuildSportOrderMap();
    private static readonly Dictionary<string, int> LeagueOrder = BuildLeagueOrderMap();

    private readonly IUserFollows? _userFollows;
    private readonly Func<DateTime> _utcNow;
    private readonly Func<ScheduleResponse, byte[]> _scheduleSerializer;
    private readonly Func<GameDetailResponse, byte[]> _detailSerializer;

    /// <summary>
    /// Initializes a new instance of the <see cref="SportsService"/> class using <see cref="TimeProvider.System"/>.
    /// </summary>
    public SportsService()
        : this(userFollows: null, timeProvider: null, scheduleSerializer: null, detailSerializer: null)
    {
    }

    /// <summary>
    /// Initializes a new instance of the <see cref="SportsService"/> class for DI.
    /// </summary>
    [ActivatorUtilitiesConstructor]
    public SportsService(
        IUserFollows? userFollows = null,
        TimeProvider? timeProvider = null)
        : this(userFollows, timeProvider, scheduleSerializer: null, detailSerializer: null)
    {
    }

    /// <summary>
    /// Initializes a new instance of the <see cref="SportsService"/> class with an injectable
    /// <see cref="TimeProvider"/> and optional serializers.
    /// </summary>
    public SportsService(
        IUserFollows? userFollows,
        TimeProvider? timeProvider,
        Func<ScheduleResponse, byte[]>? scheduleSerializer,
        Func<GameDetailResponse, byte[]>? detailSerializer)
        : this(
            () => (timeProvider ?? TimeProvider.System).GetUtcNow().UtcDateTime,
            userFollows,
            scheduleSerializer,
            detailSerializer)
    {
    }

    /// <summary>
    /// Initializes a new instance of the <see cref="SportsService"/> class with an injectable clock
    /// and optional serializers.
    /// </summary>
    public SportsService(
        Func<DateTime> utcNow,
        IUserFollows? userFollows = null,
        Func<ScheduleResponse, byte[]>? scheduleSerializer = null,
        Func<GameDetailResponse, byte[]>? detailSerializer = null)
    {
        ArgumentNullException.ThrowIfNull(utcNow);
        _utcNow = utcNow;
        _userFollows = userFollows;
        _scheduleSerializer = scheduleSerializer ?? (response => JsonSerializer.SerializeToUtf8Bytes(response));
        _detailSerializer = detailSerializer ?? (response => JsonSerializer.SerializeToUtf8Bytes(response));
    }

    /// <summary>
    /// Returns the current UTC timestamp from the configured clock.
    /// </summary>
    public DateTime GetUtcNow() => EnsureUtc(_utcNow());

    /// <summary>
    /// Validates and resolves <c>from</c>, <c>days</c>, and <c>tz</c> query parameters for the v2 schedule endpoint.
    /// </summary>
    public static bool TryResolveScheduleWindow(
        string? from,
        int days,
        string? tz,
        DateTime nowUtc,
        out DateOnly rangeStart,
        out DateOnly rangeEnd,
        out TimeZoneInfo timeZone,
        out string resolvedTz,
        out string? errorMessage)
    {
        rangeStart = default;
        rangeEnd = default;
        timeZone = TimeZoneInfo.Utc;
        resolvedTz = DefaultTimeZoneId;

        if (days < MinScheduleDays || days > MaxScheduleDays)
        {
            errorMessage = "days must be between 1 and 8.";
            return false;
        }

        if (tz is null)
        {
            resolvedTz = DefaultTimeZoneId;
        }
        else if (string.IsNullOrWhiteSpace(tz))
        {
            errorMessage = "Invalid time zone.";
            return false;
        }
        else
        {
            resolvedTz = tz.Trim();
        }

        try
        {
            timeZone = TimeZoneInfo.FindSystemTimeZoneById(resolvedTz);
        }
        catch (Exception ex) when (ex is TimeZoneNotFoundException or InvalidTimeZoneException)
        {
            errorMessage = "Invalid time zone.";
            return false;
        }

        var normalizedNow = EnsureUtc(nowUtc);
        var todayInTz = DateOnly.FromDateTime(TimeZoneInfo.ConvertTimeFromUtc(normalizedNow, timeZone));

        if (from is null)
        {
            rangeStart = days == DefaultScheduleDays
                ? todayInTz.AddDays(-1)
                : todayInTz;
        }
        else if (!DateOnly.TryParseExact(
            from.Trim(),
            "yyyy-MM-dd",
            CultureInfo.InvariantCulture,
            DateTimeStyles.None,
            out rangeStart))
        {
            errorMessage = "from must be a valid YYYY-MM-DD date.";
            return false;
        }

        rangeEnd = rangeStart.AddDays(days - 1);
        errorMessage = null;
        return true;
    }

    /// <summary>
    /// Loads the caller's followed teams via <see cref="IUserFollows"/> and prepares the v2 schedule payload.
    /// </summary>
    public async Task<PreparedSchedule> PrepareScheduleAsync(
        string userId,
        string channelToken,
        string visibilityHash,
        IReadOnlySet<string> visibleChannelIds,
        ScheduleCatalogSnapshot catalogSnapshot,
        DateOnly rangeStart,
        DateOnly rangeEnd,
        int days,
        TimeZoneInfo timeZone,
        string resolvedTz,
        DateTime? nowUtcOverride = null,
        CancellationToken cancellationToken = default)
    {
        var follows = await GetFollowsOrEmptyAsync(userId, cancellationToken).ConfigureAwait(false);
        return PrepareSchedule(
            channelToken,
            visibilityHash,
            visibleChannelIds,
            catalogSnapshot,
            follows,
            rangeStart,
            rangeEnd,
            days,
            timeZone,
            resolvedTz,
            nowUtcOverride);
    }

    /// <summary>
    /// Loads the caller's followed teams via <see cref="IUserFollows"/> and prepares the v2 schedule payload
    /// with view-remapped channel indexes.
    /// </summary>
    public async Task<PreparedSchedule> PrepareScheduleAsync(
        string userId,
        string channelToken,
        string visibilityHash,
        IReadOnlyDictionary<string, int> visibleChannelIndexes,
        ScheduleCatalogSnapshot catalogSnapshot,
        DateOnly rangeStart,
        DateOnly rangeEnd,
        int days,
        TimeZoneInfo timeZone,
        string resolvedTz,
        DateTime? nowUtcOverride = null,
        CancellationToken cancellationToken = default)
    {
        var follows = await GetFollowsOrEmptyAsync(userId, cancellationToken).ConfigureAwait(false);
        return PrepareSchedule(
            channelToken,
            visibilityHash,
            visibleChannelIndexes,
            catalogSnapshot,
            follows,
            rangeStart,
            rangeEnd,
            days,
            timeZone,
            resolvedTz,
            nowUtcOverride);
    }

    /// <summary>
    /// Filters the catalog for the requested schedule window, computes the pre-serialization weak ETag,
    /// and defers DTO construction and JSON serialization until the caller confirms a 200 response is needed.
    /// </summary>
    public PreparedSchedule PrepareSchedule(
        string channelToken,
        string visibilityHash,
        IReadOnlySet<string> visibleChannelIds,
        ScheduleCatalogSnapshot catalogSnapshot,
        IReadOnlyList<FollowedTeamDto> follows,
        DateOnly rangeStart,
        DateOnly rangeEnd,
        int days,
        TimeZoneInfo timeZone,
        string resolvedTz,
        DateTime? nowUtcOverride = null)
    {
        ArgumentNullException.ThrowIfNull(visibleChannelIds);
        return PrepareScheduleCore(
            channelToken,
            visibilityHash,
            catalogSnapshot,
            follows,
            rangeStart,
            rangeEnd,
            days,
            timeZone,
            resolvedTz,
            nowUtcOverride,
            (CatalogGame g, DateTime now, out bool onNow, out int confirmedCount) =>
                ScheduleCatalog.CountVisibleChannels(g, visibleChannelIds, now, out onNow, out confirmedCount));
    }

    /// <summary>
    /// Filters the catalog for the requested schedule window using <paramref name="visibleChannelIndexes"/>,
    /// computes the pre-serialization weak ETag, and defers DTO construction and JSON serialization until needed.
    /// </summary>
    public PreparedSchedule PrepareSchedule(
        string channelToken,
        string visibilityHash,
        IReadOnlyDictionary<string, int> visibleChannelIndexes,
        ScheduleCatalogSnapshot catalogSnapshot,
        IReadOnlyList<FollowedTeamDto> follows,
        DateOnly rangeStart,
        DateOnly rangeEnd,
        int days,
        TimeZoneInfo timeZone,
        string resolvedTz,
        DateTime? nowUtcOverride = null)
    {
        ArgumentNullException.ThrowIfNull(visibleChannelIndexes);
        return PrepareScheduleCore(
            channelToken,
            visibilityHash,
            catalogSnapshot,
            follows,
            rangeStart,
            rangeEnd,
            days,
            timeZone,
            resolvedTz,
            nowUtcOverride,
            (CatalogGame g, DateTime now, out bool onNow, out int confirmedCount) =>
                ScheduleCatalog.CountVisibleChannels(g, visibleChannelIndexes, now, out onNow, out confirmedCount));
    }

    /// <summary>
    /// Prepares the v2 schedule payload for <paramref name="team"/>'s games only. Games and the weak ETag
    /// follow the same rules as the full schedule, and a game matches the team as it would a followed team.
    /// </summary>
    public PreparedSchedule PrepareTeamSchedule(
        SportsTeam team,
        string channelToken,
        string visibilityHash,
        IReadOnlySet<string> visibleChannelIds,
        ScheduleCatalogSnapshot catalogSnapshot,
        IReadOnlyList<FollowedTeamDto> follows,
        DateOnly rangeStart,
        DateOnly rangeEnd,
        int days,
        TimeZoneInfo timeZone,
        string resolvedTz,
        DateTime? nowUtcOverride = null)
    {
        ArgumentNullException.ThrowIfNull(team);
        ArgumentNullException.ThrowIfNull(catalogSnapshot);

        FollowedTeamDto[] match = [new FollowedTeamDto(team.League, team.EspnId, team.DisplayName)];
        var teamSnapshot = new ScheduleCatalogSnapshot(
            catalogSnapshot.Generation,
            catalogSnapshot.BuiltUtc,
            catalogSnapshot.GuideGeneration,
            catalogSnapshot.SourceToken,
            catalogSnapshot.MinEtDate,
            catalogSnapshot.MaxEtDate,
            catalogSnapshot.ChannelMatchHorizonHours,
            catalogSnapshot.EnrichmentStatus,
            catalogSnapshot.EspnAsOfUtc,
            catalogSnapshot.EspnAsOfByLeagueDay,
            catalogSnapshot.Games.Where(game => IsGameFollowed(game, match)).ToList());

        return PrepareSchedule(
            channelToken,
            visibilityHash,
            visibleChannelIds,
            teamSnapshot,
            follows,
            rangeStart,
            rangeEnd,
            days,
            timeZone,
            resolvedTz,
            nowUtcOverride);
    }

    /// <summary>
    /// Loads the caller's followed teams via <see cref="IUserFollows"/> and prepares a channel-first
    /// <see cref="GameDetailResponse"/> for <paramref name="game"/> without touching ESPN.
    /// </summary>
    public async Task<PreparedGameDetail> PrepareGameDetailAsync(
        string userId,
        string channelToken,
        string visibilityHash,
        IReadOnlySet<string> visibleChannelIds,
        ScheduleCatalogSnapshot catalogSnapshot,
        CatalogGame game,
        IReadOnlySet<string>? favoriteChannelIds,
        IReadOnlySet<string>? localChannelIds,
        TimeZoneInfo timeZone,
        string resolvedTz,
        DateTime? nowUtcOverride = null,
        CancellationToken cancellationToken = default)
    {
        var follows = await GetFollowsOrEmptyAsync(userId, cancellationToken).ConfigureAwait(false);
        return PrepareGameDetail(
            channelToken,
            visibilityHash,
            visibleChannelIds,
            catalogSnapshot,
            game,
            follows,
            favoriteChannelIds,
            localChannelIds,
            timeZone,
            resolvedTz,
            nowUtcOverride);
    }

    /// <summary>
    /// Loads the caller's followed teams via <see cref="IUserFollows"/> and prepares a channel-first
    /// <see cref="GameDetailResponse"/> for <paramref name="game"/> with view-remapped channel indexes.
    /// </summary>
    public async Task<PreparedGameDetail> PrepareGameDetailAsync(
        string userId,
        string channelToken,
        string visibilityHash,
        IReadOnlyDictionary<string, int> visibleChannelIndexes,
        ScheduleCatalogSnapshot catalogSnapshot,
        CatalogGame game,
        IReadOnlySet<string>? favoriteChannelIds,
        IReadOnlySet<string>? localChannelIds,
        TimeZoneInfo timeZone,
        string resolvedTz,
        DateTime? nowUtcOverride = null,
        CancellationToken cancellationToken = default)
    {
        var follows = await GetFollowsOrEmptyAsync(userId, cancellationToken).ConfigureAwait(false);
        return PrepareGameDetail(
            channelToken,
            visibilityHash,
            visibleChannelIndexes,
            catalogSnapshot,
            game,
            follows,
            favoriteChannelIds,
            localChannelIds,
            timeZone,
            resolvedTz,
            nowUtcOverride);
    }

    /// <summary>
    /// Prepares a channel-first <see cref="GameDetailResponse"/> for <paramref name="game"/> without touching ESPN,
    /// computing the pre-serialization weak ETag and deferring DTO allocation and JSON serialization until needed.
    /// </summary>
    public PreparedGameDetail PrepareGameDetail(
        string channelToken,
        string visibilityHash,
        IReadOnlySet<string> visibleChannelIds,
        ScheduleCatalogSnapshot catalogSnapshot,
        CatalogGame game,
        IReadOnlyList<FollowedTeamDto> follows,
        IReadOnlySet<string>? favoriteChannelIds,
        IReadOnlySet<string>? localChannelIds,
        TimeZoneInfo timeZone,
        string resolvedTz,
        DateTime? nowUtcOverride = null)
    {
        ArgumentNullException.ThrowIfNull(visibleChannelIds);
        ArgumentNullException.ThrowIfNull(game);
        var nowUtc = EnsureUtc(nowUtcOverride ?? _utcNow());
        var rankedChannels = RankVisibleChannels(game, visibleChannelIds, favoriteChannelIds, localChannelIds, nowUtc);
        return PrepareGameDetailCore(
            channelToken,
            visibilityHash,
            catalogSnapshot,
            game,
            follows,
            favoriteChannelIds,
            timeZone,
            resolvedTz,
            nowUtc,
            rankedChannels);
    }

    /// <summary>
    /// Prepares a channel-first <see cref="GameDetailResponse"/> for <paramref name="game"/> with
    /// view-remapped channel indexes without touching ESPN.
    /// </summary>
    public PreparedGameDetail PrepareGameDetail(
        string channelToken,
        string visibilityHash,
        IReadOnlyDictionary<string, int> visibleChannelIndexes,
        ScheduleCatalogSnapshot catalogSnapshot,
        CatalogGame game,
        IReadOnlyList<FollowedTeamDto> follows,
        IReadOnlySet<string>? favoriteChannelIds,
        IReadOnlySet<string>? localChannelIds,
        TimeZoneInfo timeZone,
        string resolvedTz,
        DateTime? nowUtcOverride = null)
    {
        ArgumentNullException.ThrowIfNull(visibleChannelIndexes);
        ArgumentNullException.ThrowIfNull(game);
        var nowUtc = EnsureUtc(nowUtcOverride ?? _utcNow());
        var rankedChannels = RankVisibleChannels(game, visibleChannelIndexes, favoriteChannelIds, localChannelIds, nowUtc);
        return PrepareGameDetailCore(
            channelToken,
            visibilityHash,
            catalogSnapshot,
            game,
            follows,
            favoriteChannelIds,
            timeZone,
            resolvedTz,
            nowUtc,
            rankedChannels);
    }

    /// <summary>
    /// Prepares a <see cref="GameEnrichmentResponse"/> from a normalized <see cref="GameEnrichmentResult"/>,
    /// computing the pre-serialization weak ETag and deferring DTO allocation and JSON serialization until needed.
    /// </summary>
    public PreparedGameEnrichment PrepareGameEnrichment(
        string gameId,
        GameEnrichmentResult enrichment,
        DateTime? nowUtcOverride = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(gameId);
        ArgumentNullException.ThrowIfNull(enrichment);

        var nowUtc = EnsureUtc(nowUtcOverride ?? _utcNow());
        var token = ComputeEnrichmentWeakToken(gameId, enrichment);
        return new PreparedGameEnrichment(token, () => BuildGameEnrichmentResult(enrichment, nowUtc));
    }

    /// <summary>
    /// Shapes and serializes a <see cref="LiveStateSnapshot"/> into a v2 <see cref="LiveResult"/>.
    /// </summary>
    public LiveResult BuildLive(LiveStateSnapshot liveSnapshot)
    {
        ArgumentNullException.ThrowIfNull(liveSnapshot);

        var games = new List<LiveGameStateDto>(liveSnapshot.Games.Count);
        foreach (var tuple in liveSnapshot.Games)
        {
            games.Add(new LiveGameStateDto(
                tuple.Id,
                tuple.State,
                tuple.Detail,
                tuple.AwayScore,
                tuple.HomeScore,
                tuple.AwayWinner,
                tuple.HomeWinner));
        }

        var response = new LiveResponse(liveSnapshot.Token, EnsureUtc(liveSnapshot.NowUtc), games);
        var utf8Bytes = JsonSerializer.SerializeToUtf8Bytes(response);
        var gzipBytes = CompressGzip(utf8Bytes);
        return new LiveResult(response, utf8Bytes, gzipBytes);
    }

    /// <summary>
    /// Filters <paramref name="game"/> channels to those present in <paramref name="visibleChannelIds"/> and ranks
    /// them using the shared tier/number/name channel ordering without any cap.
    /// </summary>
    public static IReadOnlyList<DetailChannel> RankVisibleChannels(
        CatalogGame game,
        IReadOnlySet<string> visibleChannelIds,
        IReadOnlySet<string>? favoriteChannelIds,
        IReadOnlySet<string>? localChannelIds,
        DateTime nowUtc)
    {
        ArgumentNullException.ThrowIfNull(game);
        ArgumentNullException.ThrowIfNull(visibleChannelIds);

        var visibleChannels = ScheduleCatalog.GetVisibleChannels(game, visibleChannelIds);
        return RankChannelList(visibleChannels, game.State, game.StartUtc, favoriteChannelIds, localChannelIds, nowUtc);
    }

    /// <summary>
    /// Filters <paramref name="game"/> channels to those present in <paramref name="visibleChannelIndexes"/>
    /// and ranks them using the shared tier/number/name channel ordering without any cap, assigning
    /// <see cref="DetailChannel.Idx"/> to the final 0-based rank.
    /// </summary>
    public static IReadOnlyList<DetailChannel> RankVisibleChannels(
        CatalogGame game,
        IReadOnlyDictionary<string, int> visibleChannelIndexes,
        IReadOnlySet<string>? favoriteChannelIds,
        IReadOnlySet<string>? localChannelIds,
        DateTime nowUtc)
    {
        ArgumentNullException.ThrowIfNull(game);
        ArgumentNullException.ThrowIfNull(visibleChannelIndexes);

        var visibleChannels = ScheduleCatalog.GetVisibleChannels(game, visibleChannelIndexes);
        return RankChannelList(visibleChannels, game.State, game.StartUtc, favoriteChannelIds, localChannelIds, nowUtc);
    }

    /// <summary>
    /// Builds a concise reminder label from a <see cref="CatalogGame"/>.
    /// </summary>
    public static string BuildReminderLabel(CatalogGame game)
    {
        ArgumentNullException.ThrowIfNull(game);
        return game.Away is not null && game.Home is not null
            ? $"{game.Away.Name} @ {game.Home.Name}"
            : game.Title;
    }

    private delegate int ChannelCounter(CatalogGame game, DateTime nowUtc, out bool onNow, out int confirmedChannelCount);

    private async Task<IReadOnlyList<FollowedTeamDto>> GetFollowsOrEmptyAsync(
        string userId,
        CancellationToken cancellationToken)
    {
        if (_userFollows is null || string.IsNullOrWhiteSpace(userId))
        {
            return Array.Empty<FollowedTeamDto>();
        }

        return await _userFollows.GetFollowsAsync(userId, cancellationToken).ConfigureAwait(false);
    }

    private PreparedSchedule PrepareScheduleCore(
        string channelToken,
        string visibilityHash,
        ScheduleCatalogSnapshot catalogSnapshot,
        IReadOnlyList<FollowedTeamDto> follows,
        DateOnly rangeStart,
        DateOnly rangeEnd,
        int days,
        TimeZoneInfo timeZone,
        string resolvedTz,
        DateTime? nowUtcOverride,
        ChannelCounter countVisible)
    {
        ArgumentNullException.ThrowIfNull(catalogSnapshot);
        ArgumentNullException.ThrowIfNull(follows);
        ArgumentNullException.ThrowIfNull(timeZone);
        ArgumentException.ThrowIfNullOrWhiteSpace(resolvedTz);

        var normalizedChannelToken = string.IsNullOrWhiteSpace(channelToken) ? "0" : channelToken;
        var normalizedVisHash = string.IsNullOrWhiteSpace(visibilityHash) ? "0" : visibilityHash;
        var nowUtc = EnsureUtc(nowUtcOverride ?? _utcNow());
        var selected = new List<SelectedScheduleGame>();
        var includedLeagueDays = new HashSet<(string LeagueId, DateOnly EtDate)>();

        foreach (var game in catalogSnapshot.Games)
        {
            var startUtc = EnsureUtc(game.StartUtc);
            var localStart = TimeZoneInfo.ConvertTimeFromUtc(startUtc, timeZone);
            var localDay = DateOnly.FromDateTime(localStart);
            if (localDay < rangeStart || localDay > rangeEnd)
            {
                continue;
            }

            var channelCount = countVisible(game, nowUtc, out var onNow, out var confirmedChannelCount);
            if (channelCount == 0 && game.Id.StartsWith("t:", StringComparison.Ordinal))
            {
                // Known only from a channel title, and none of those channels are visible to this caller.
                continue;
            }

            var availability = ScheduleCatalog.GetAvailability(game, channelCount, nowUtc, catalogSnapshot.ChannelMatchHorizonHours);
            selected.Add(new SelectedScheduleGame(game, localDay, channelCount, confirmedChannelCount, onNow, availability));

            var etDate = DateOnly.FromDateTime(TimeZoneInfo.ConvertTimeFromUtc(startUtc, EasternTimeZone));
            includedLeagueDays.Add((game.League, etDate));
        }

        var token = ComputeScheduleWeakToken(
            normalizedChannelToken,
            normalizedVisHash,
            catalogSnapshot,
            follows,
            resolvedTz,
            rangeStart,
            days,
            includedLeagueDays,
            selected);

        return new PreparedSchedule(token, () => BuildScheduleResult(
            catalogSnapshot,
            follows,
            resolvedTz,
            nowUtc,
            token,
            selected));
    }

    private PreparedGameDetail PrepareGameDetailCore(
        string channelToken,
        string visibilityHash,
        ScheduleCatalogSnapshot catalogSnapshot,
        CatalogGame game,
        IReadOnlyList<FollowedTeamDto> follows,
        IReadOnlySet<string>? favoriteChannelIds,
        TimeZoneInfo timeZone,
        string resolvedTz,
        DateTime nowUtc,
        IReadOnlyList<DetailChannel> rankedChannels)
    {
        ArgumentNullException.ThrowIfNull(catalogSnapshot);
        ArgumentNullException.ThrowIfNull(follows);
        ArgumentNullException.ThrowIfNull(timeZone);
        ArgumentException.ThrowIfNullOrWhiteSpace(resolvedTz);

        var normalizedChannelToken = string.IsNullOrWhiteSpace(channelToken) ? "0" : channelToken;
        var normalizedVisHash = string.IsNullOrWhiteSpace(visibilityHash) ? "0" : visibilityHash;
        var onNow = rankedChannels.Any(c => c.OnNow);
        var availability = ScheduleCatalog.GetAvailability(
            game,
            rankedChannels.Count,
            nowUtc,
            catalogSnapshot.ChannelMatchHorizonHours);

        var token = ComputeDetailWeakToken(
            normalizedChannelToken,
            normalizedVisHash,
            catalogSnapshot,
            game,
            follows,
            favoriteChannelIds,
            resolvedTz,
            availability,
            onNow,
            rankedChannels);

        return new PreparedGameDetail(token, () => BuildGameDetailResult(
            catalogSnapshot,
            game,
            follows,
            timeZone,
            nowUtc,
            rankedChannels,
            onNow,
            availability));
    }

    private static IReadOnlyList<DetailChannel> RankChannelList(
        IReadOnlyList<CatalogChannel> visibleChannels,
        string? gameState,
        DateTime gameStartUtc,
        IReadOnlySet<string>? favoriteChannelIds,
        IReadOnlySet<string>? localChannelIds,
        DateTime nowUtc)
    {
        if (visibleChannels.Count == 0)
        {
            return Array.Empty<DetailChannel>();
        }

        var normalizedNow = EnsureUtc(nowUtc);
        var candidates = new List<(int SourceTier, int SubTier, decimal Number, string Name, string RawNum, string Id, DetailChannel Dto)>(visibleChannels.Count);
        foreach (var ch in visibleChannels)
        {
            var sourceTier = SportsChannelLinks.GetSourceRank(ch.Source, ch.Confirmed);
            var subTier = ComputeWithinTierPriority(ch.Id, favoriteChannelIds, localChannelIds);
            var hasWindow = ch.AirStartUtc != default && ch.AirEndUtc != default;
            var airStart = hasWindow ? EnsureUtc(ch.AirStartUtc) : (DateTime?)null;
            var airEnd = hasWindow ? EnsureUtc(ch.AirEndUtc) : (DateTime?)null;
            var channelOnNow = SportsChannelLinks.IsChannelOnNow(ch, gameState, gameStartUtc, normalizedNow);
            if (airStart <= normalizedNow
                && (SportsChannelLinks.IsBeforePreGame(ch.Source, gameState, gameStartUtc, normalizedNow)
                    || SportsChannelLinks.IsGameChannelAfterFinal(ch.Source, gameState)))
            {
                // A placeholder around the game is running; the viewer wants to know when the game is on.
                airStart = EnsureUtc(gameStartUtc);
                airEnd = airEnd > airStart ? airEnd : null;
            }

            var dto = new DetailChannel(
                0,
                ch.Id,
                ch.Num,
                ch.Name,
                ch.Source,
                ch.Title,
                airStart,
                airEnd,
                channelOnNow,
                ch.Confirmed,
                ch.Label,
                ch.TeamId);
            candidates.Add((sourceTier, subTier, ParseChannelNumber(ch.Num), ch.Name, ch.Num, ch.Id, dto));
        }

        var ordered = candidates
            .OrderBy(c => c.SourceTier)
            .ThenBy(c => c.SubTier)
            .ThenBy(c => c.Number)
            .ThenBy(c => c.Name, StringComparer.OrdinalIgnoreCase)
            .ThenBy(c => c.RawNum, StringComparer.OrdinalIgnoreCase)
            .ThenBy(c => c.Id, StringComparer.Ordinal)
            .ToList();

        var ranked = new List<DetailChannel>(ordered.Count);
        for (var i = 0; i < ordered.Count; i++)
        {
            ranked.Add(ordered[i].Dto with { Idx = i });
        }

        return ranked;
    }

    private static int ComputeWithinTierPriority(
        string channelId,
        IReadOnlySet<string>? favoriteChannelIds,
        IReadOnlySet<string>? localChannelIds)
    {
        if (favoriteChannelIds is not null && favoriteChannelIds.Contains(channelId))
        {
            return 0;
        }

        return localChannelIds is not null && localChannelIds.Contains(channelId) ? 2 : 1;
    }

    private static decimal ParseChannelNumber(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw))
        {
            return decimal.MaxValue;
        }

        return decimal.TryParse(
            raw.Trim(),
            NumberStyles.AllowDecimalPoint,
            CultureInfo.InvariantCulture,
            out var value)
            ? value
            : decimal.MaxValue;
    }

    private static bool IsGameFollowed(CatalogGame game, IReadOnlyList<FollowedTeamDto> follows)
    {
        foreach (var follow in follows)
        {
            if (!string.Equals(follow.League, game.League, StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            if (TeamMatches(game.Away?.EspnId, game.Away?.Name, game.Away?.Abbr, follow)
                || TeamMatches(game.Home?.EspnId, game.Home?.Name, game.Home?.Abbr, follow))
            {
                return true;
            }
        }

        return false;
    }

    private static bool TeamMatches(string? espnId, string? name, string? abbr, FollowedTeamDto follow)
    {
        if (!string.IsNullOrWhiteSpace(espnId) && !string.IsNullOrWhiteSpace(follow.EspnId))
        {
            return string.Equals(espnId, follow.EspnId, StringComparison.OrdinalIgnoreCase);
        }

        return !string.IsNullOrWhiteSpace(follow.Name)
            && (string.Equals(name, follow.Name, StringComparison.OrdinalIgnoreCase)
                || string.Equals(abbr, follow.Name, StringComparison.OrdinalIgnoreCase));
    }

    private ScheduleResult BuildScheduleResult(
        ScheduleCatalogSnapshot catalogSnapshot,
        IReadOnlyList<FollowedTeamDto> follows,
        string resolvedTz,
        DateTime nowUtc,
        string token,
        List<SelectedScheduleGame> selected)
    {
        var gameDtos = new List<ScheduleGameDto>(selected.Count);
        foreach (var item in selected)
        {
            gameDtos.Add(ToScheduleGameDto(
                item.Game,
                item.LocalDay,
                IsGameFollowed(item.Game, follows),
                item.ChannelCount,
                item.ConfirmedChannelCount,
                item.OnNow,
                item.Availability,
                catalogSnapshot.EspnAsOfUtc,
                nowUtc));
        }

        var sports = BuildOrderedSports(selected);
        var espnAsOfUtc = catalogSnapshot.EspnAsOfUtc is { } asOf ? EnsureUtc(asOf) : (DateTime?)null;
        var response = new ScheduleResponse(
            2,
            token,
            nowUtc,
            resolvedTz,
            catalogSnapshot.EnrichmentStatus,
            espnAsOfUtc,
            sports,
            gameDtos);

        var utf8Bytes = _scheduleSerializer(response);
        var gzipBytes = CompressGzip(utf8Bytes);
        return new ScheduleResult(response, utf8Bytes, gzipBytes);
    }

    private GameDetailResult BuildGameDetailResult(
        ScheduleCatalogSnapshot catalogSnapshot,
        CatalogGame game,
        IReadOnlyList<FollowedTeamDto> follows,
        TimeZoneInfo timeZone,
        DateTime nowUtc,
        IReadOnlyList<DetailChannel> rankedChannels,
        bool onNow,
        string availability)
    {
        var startUtc = EnsureUtc(game.StartUtc);
        var localDay = DateOnly.FromDateTime(TimeZoneInfo.ConvertTimeFromUtc(startUtc, timeZone));
        var confirmedChannelCount = rankedChannels.Count(c => c.Confirmed);
        var gameDto = ToScheduleGameDto(
            game,
            localDay,
            IsGameFollowed(game, follows),
            rankedChannels.Count,
            confirmedChannelCount,
            onNow,
            availability,
            catalogSnapshot.EspnAsOfUtc,
            nowUtc);

        IReadOnlyList<BroadcastDto> broadcasts = game.Broadcasts.Count == 0
            ? Array.Empty<BroadcastDto>()
            : game.Broadcasts
                .Select(b => new BroadcastDto(b.Market, b.Names))
                .ToList();

        var venue = game.Venue is { } v
            ? new VenueDto(v.Name, v.City)
            : null;

        var response = new GameDetailResponse(gameDto, rankedChannels, broadcasts, venue);
        var utf8Bytes = _detailSerializer(response);
        var gzipBytes = CompressGzip(utf8Bytes);
        return new GameDetailResult(response, utf8Bytes, gzipBytes);
    }

    private static GameEnrichmentPayloadResult BuildGameEnrichmentResult(
        GameEnrichmentResult enrichment,
        DateTime nowUtc)
    {
        IReadOnlyList<InjuryTeamDto> teams = enrichment.Injuries.Teams.Count == 0
            ? Array.Empty<InjuryTeamDto>()
            : enrichment.Injuries.Teams
                .Select(t => new InjuryTeamDto(
                    t.EspnId,
                    t.Name,
                    t.Entries.Count == 0
                        ? (IReadOnlyList<InjuryEntryDto>)Array.Empty<InjuryEntryDto>()
                        : t.Entries
                            .Select(e => new InjuryEntryDto(
                                e.Name,
                                e.Position,
                                e.Status,
                                e.Type,
                                e.Detail,
                                e.ReturnDate))
                            .ToList()))
                .ToList();

        var injuriesDto = new InjuryBlockDto(
            enrichment.Injuries.State,
            enrichment.Injuries.AsOfUtc is { } injAsOf ? EnsureUtc(injAsOf) : null,
            teams);

        var oddsLineDto = enrichment.Odds.Line is { } line
            ? new OddsLineDto(
                line.Provider,
                line.Details,
                line.OverUnder,
                line.Spread,
                line.AwayMoneyline,
                line.HomeMoneyline,
                EnsureUtc(enrichment.Odds.AsOfUtc ?? nowUtc))
            : null;

        var oddsDto = new OddsBlockDto(enrichment.Odds.State, oddsLineDto);
        var response = new GameEnrichmentResponse(injuriesDto, oddsDto);
        var utf8Bytes = JsonSerializer.SerializeToUtf8Bytes(response);
        var gzipBytes = CompressGzip(utf8Bytes);
        return new GameEnrichmentPayloadResult(response, utf8Bytes, gzipBytes);
    }

    private static ScheduleGameDto ToScheduleGameDto(
        CatalogGame game,
        DateOnly localDay,
        bool followed,
        int channelCount,
        int confirmedChannelCount,
        bool onNow,
        string availability,
        DateTime? catalogEspnAsOfUtc,
        DateTime nowUtc)
    {
        var oddsDto = game.Odds is { } odds
            ? new OddsLineDto(
                odds.Provider,
                odds.Details,
                odds.OverUnder,
                odds.Spread,
                odds.AwayMoneyline,
                odds.HomeMoneyline,
                EnsureUtc(game.OddsAsOfUtc ?? catalogEspnAsOfUtc ?? nowUtc))
            : null;

        return new ScheduleGameDto(
            game.Id,
            game.Aliases,
            game.Sport,
            game.League,
            game.LeagueName,
            game.Kind,
            game.Title,
            ToScheduleTeamDto(game.Away),
            ToScheduleTeamDto(game.Home),
            localDay.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture),
            EnsureUtc(game.StartUtc),
            game.EndUtc is { } endUtc ? EnsureUtc(endUtc) : null,
            game.State,
            game.Detail,
            game.Network,
            oddsDto,
            followed,
            channelCount,
            onNow,
            availability,
            confirmedChannelCount);
    }

    private static ScheduleTeamDto? ToScheduleTeamDto(CatalogTeam? team)
        => team is null
            ? null
            : new ScheduleTeamDto(
                team.EspnId,
                team.Name,
                team.Abbr,
                team.Logo,
                team.Record,
                team.Score,
                team.Winner,
                team.Color,
                team.AltColor,
                team.LogoLarge,
                team.ShortName,
                team.LogoDark);

    private static IReadOnlyList<ScheduleSportDto> BuildOrderedSports(List<SelectedScheduleGame> selected)
    {
        if (selected.Count == 0)
        {
            return Array.Empty<ScheduleSportDto>();
        }

        var leaguesBySport = new Dictionary<string, Dictionary<string, string>>(StringComparer.Ordinal);
        foreach (var item in selected)
        {
            var g = item.Game;
            if (!leaguesBySport.TryGetValue(g.Sport, out var leagues))
            {
                leagues = new Dictionary<string, string>(StringComparer.Ordinal);
                leaguesBySport[g.Sport] = leagues;
            }

            leagues.TryAdd(g.League, g.LeagueName);
        }

        var sportEntries = new List<ScheduleSportDto>(leaguesBySport.Count);
        foreach (var sportId in leaguesBySport.Keys
            .OrderBy(id => SportOrder.TryGetValue(id, out var idx) ? idx : int.MaxValue)
            .ThenBy(id => id, StringComparer.Ordinal))
        {
            var leagues = leaguesBySport[sportId]
                .OrderBy(kv => LeagueOrder.TryGetValue(kv.Key, out var idx) ? idx : int.MaxValue)
                .ThenBy(kv => kv.Value, StringComparer.OrdinalIgnoreCase)
                .ThenBy(kv => kv.Key, StringComparer.Ordinal)
                .Select(kv => new ScheduleLeagueDto(kv.Key, kv.Value))
                .ToList();

            var sportName = Leagues.Sports.FirstOrDefault(s => string.Equals(s.Id, sportId, StringComparison.Ordinal))?.Name
                ?? "Other";
            sportEntries.Add(new ScheduleSportDto(sportId, sportName, leagues));
        }

        return sportEntries;
    }

    private static string ComputeScheduleWeakToken(
        string channelToken,
        string visibilityHash,
        ScheduleCatalogSnapshot catalogSnapshot,
        IReadOnlyList<FollowedTeamDto> follows,
        string resolvedTz,
        DateOnly rangeStart,
        int days,
        HashSet<(string LeagueId, DateOnly EtDate)> includedLeagueDays,
        List<SelectedScheduleGame> selected)
    {
        using var hasher = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);

        AppendHashPart(hasher, "v2");
        AppendHashPart(hasher, channelToken);
        AppendHashPart(hasher, visibilityHash);
        AppendHashPart(hasher, catalogSnapshot.Generation.ToString(CultureInfo.InvariantCulture));
        AppendHashPart(hasher, catalogSnapshot.EnrichmentStatus);
        AppendHashPart(
            hasher,
            catalogSnapshot.EspnAsOfUtc is { } globalAsOf
                ? EnsureUtc(globalAsOf).Ticks.ToString(CultureInfo.InvariantCulture)
                : "none");
        AppendHashPart(hasher, resolvedTz);
        AppendHashPart(hasher, rangeStart.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture));
        AppendHashPart(hasher, days.ToString(CultureInfo.InvariantCulture));

        AppendOrderedFollows(hasher, follows);

        foreach (var ld in includedLeagueDays
            .OrderBy(k => k.LeagueId, StringComparer.Ordinal)
            .ThenBy(k => k.EtDate))
        {
            var ticks = catalogSnapshot.EspnAsOfByLeagueDay.TryGetValue(ld, out var dayAsOf)
                ? EnsureUtc(dayAsOf).Ticks.ToString(CultureInfo.InvariantCulture)
                : "none";
            AppendHashPart(hasher, $"{ld.LeagueId}|{ld.EtDate:yyyy-MM-dd}|{ticks}");
        }

        foreach (var item in selected)
        {
            AppendHashPart(
                hasher,
                $"{item.Game.Id}|{item.ChannelCount}|{item.ConfirmedChannelCount}|{(item.OnNow ? '1' : '0')}|{item.Availability}");
        }

        var hash = hasher.GetHashAndReset();
        return Convert.ToHexStringLower(hash)[..32];
    }

    private static string ComputeDetailWeakToken(
        string channelToken,
        string visibilityHash,
        ScheduleCatalogSnapshot catalogSnapshot,
        CatalogGame game,
        IReadOnlyList<FollowedTeamDto> follows,
        IReadOnlySet<string>? favoriteChannelIds,
        string resolvedTz,
        string availability,
        bool onNow,
        IReadOnlyList<DetailChannel> rankedChannels)
    {
        using var hasher = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);

        AppendHashPart(hasher, "detail-v2");
        AppendHashPart(hasher, channelToken);
        AppendHashPart(hasher, visibilityHash);
        AppendHashPart(hasher, catalogSnapshot.Generation.ToString(CultureInfo.InvariantCulture));
        AppendHashPart(hasher, resolvedTz);
        AppendHashPart(hasher, game.Id);
        AppendHashPart(
            hasher,
            game.Odds is not null
                ? EnsureUtc(game.OddsAsOfUtc ?? catalogSnapshot.EspnAsOfUtc ?? DateTime.MinValue).Ticks.ToString(CultureInfo.InvariantCulture)
                : "no-odds");
        AppendHashPart(hasher, availability);
        AppendHashPart(hasher, onNow ? "1" : "0");

        AppendOrderedFollows(hasher, follows);

        if (favoriteChannelIds is null || favoriteChannelIds.Count == 0)
        {
            AppendHashPart(hasher, EmptyHash);
        }
        else
        {
            foreach (var favId in favoriteChannelIds.OrderBy(id => id, StringComparer.Ordinal))
            {
                AppendHashPart(hasher, favId);
            }
        }

        foreach (var ch in rankedChannels)
        {
            AppendHashPart(
                hasher,
                $"{ch.Idx}|{ch.Id}|{ch.Source}|{(ch.Confirmed ? '1' : '0')}|{ch.Label ?? string.Empty}|{ch.TeamId ?? string.Empty}|{ch.AirStartUtc?.Ticks ?? 0}|{ch.AirEndUtc?.Ticks ?? 0}|{(ch.OnNow ? '1' : '0')}");
        }

        var hash = hasher.GetHashAndReset();
        return Convert.ToHexStringLower(hash)[..32];
    }

    private static string ComputeEnrichmentWeakToken(string gameId, GameEnrichmentResult enrichment)
    {
        using var hasher = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);

        AppendHashPart(hasher, "enrichment-v2");
        AppendHashPart(hasher, gameId);
        AppendHashPart(hasher, enrichment.Injuries.State);
        AppendHashPart(
            hasher,
            enrichment.Injuries.AsOfUtc is { } injAsOf
                ? EnsureUtc(injAsOf).Ticks.ToString(CultureInfo.InvariantCulture)
                : "none");

        foreach (var team in enrichment.Injuries.Teams)
        {
            AppendHashPart(hasher, team.EspnId);
            AppendHashPart(hasher, team.Name);
            foreach (var entry in team.Entries)
            {
                AppendHashPart(
                    hasher,
                    $"{entry.Name}|{entry.Position ?? string.Empty}|{entry.Status}|{entry.Type ?? string.Empty}|{entry.Detail ?? string.Empty}|{entry.ReturnDate ?? string.Empty}");
            }
        }

        AppendHashPart(hasher, enrichment.Odds.State);
        AppendHashPart(
            hasher,
            enrichment.Odds.AsOfUtc is { } oddsAsOf
                ? EnsureUtc(oddsAsOf).Ticks.ToString(CultureInfo.InvariantCulture)
                : "none");

        if (enrichment.Odds.Line is { } line)
        {
            AppendHashPart(
                hasher,
                string.Create(
                    CultureInfo.InvariantCulture,
                    $"{line.Provider}|{line.Details ?? string.Empty}|{line.OverUnder?.ToString("R", CultureInfo.InvariantCulture) ?? string.Empty}|{line.Spread?.ToString("R", CultureInfo.InvariantCulture) ?? string.Empty}|{line.AwayMoneyline?.ToString(CultureInfo.InvariantCulture) ?? string.Empty}|{line.HomeMoneyline?.ToString(CultureInfo.InvariantCulture) ?? string.Empty}"));
        }

        var hash = hasher.GetHashAndReset();
        return Convert.ToHexStringLower(hash)[..32];
    }

    private static void AppendOrderedFollows(IncrementalHash hasher, IReadOnlyList<FollowedTeamDto> follows)
    {
        if (follows.Count == 0)
        {
            AppendHashPart(hasher, EmptyHash);
            return;
        }

        var orderedFollows = follows
            .Select(f => $"{f.League.Trim().ToLowerInvariant()}:{f.EspnId.Trim().ToLowerInvariant()}:{f.Name.Trim().ToLowerInvariant()}")
            .OrderBy(s => s, StringComparer.Ordinal);
        foreach (var f in orderedFollows)
        {
            AppendHashPart(hasher, f);
        }
    }

    private static void AppendHashPart(IncrementalHash hasher, string value)
    {
        var bytes = Encoding.UTF8.GetBytes(value);
        Span<byte> lenPrefix = stackalloc byte[4];
        BitConverter.TryWriteBytes(lenPrefix, bytes.Length);
        hasher.AppendData(lenPrefix);
        hasher.AppendData(bytes);
    }

    private static byte[] CompressGzip(byte[] utf8Bytes)
    {
        using var ms = new MemoryStream();
        using (var gz = new GZipStream(ms, CompressionLevel.Fastest, leaveOpen: true))
        {
            gz.Write(utf8Bytes, 0, utf8Bytes.Length);
        }

        return ms.ToArray();
    }

    private static DateTime EnsureUtc(DateTime value)
        => value.Kind == DateTimeKind.Utc
            ? value
            : value.Kind == DateTimeKind.Unspecified
                ? DateTime.SpecifyKind(value, DateTimeKind.Utc)
                : value.ToUniversalTime();

    private static TimeZoneInfo ResolveEasternTimeZone()
    {
        try
        {
            return TimeZoneInfo.FindSystemTimeZoneById("America/New_York");
        }
        catch (TimeZoneNotFoundException)
        {
            return TimeZoneInfo.FindSystemTimeZoneById("Eastern Standard Time");
        }
    }

    private static Dictionary<string, int> BuildSportOrderMap()
    {
        var map = new Dictionary<string, int>(Leagues.Sports.Count, StringComparer.Ordinal);
        for (var i = 0; i < Leagues.Sports.Count; i++)
        {
            map[Leagues.Sports[i].Id] = i;
        }

        return map;
    }

    private static Dictionary<string, int> BuildLeagueOrderMap()
    {
        var map = new Dictionary<string, int>(Leagues.All.Count, StringComparer.Ordinal);
        for (var i = 0; i < Leagues.All.Count; i++)
        {
            map[Leagues.All[i].Id] = i;
        }

        return map;
    }

    private sealed record SelectedScheduleGame(
        CatalogGame Game,
        DateOnly LocalDay,
        int ChannelCount,
        int ConfirmedChannelCount,
        bool OnNow,
        string Availability);
}
