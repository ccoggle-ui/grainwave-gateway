// SPDX-License-Identifier: AGPL-3.0-or-later

using System.Globalization;
using System.IO.Compression;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Grainwave.LiveGateway.Auth;
using Grainwave.LiveGateway.Catalog;
using Grainwave.LiveGateway.Configuration;
using Grainwave.LiveGateway.Providers;
using Grainwave.LiveGateway.Sports;
using Grainwave.LiveGateway.Storage;
using Grainwave.Sports;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Options;
using SportsFollowedTeamDto = Grainwave.Sports.FollowedTeamDto;
using SportsUserFollows = Grainwave.Sports.IUserFollows;

namespace Grainwave.LiveGateway.Endpoints;

/// <summary>
/// The v2 sports API: the multi-day schedule hub, demand-driven live scores, the game calendar,
/// channel-first game detail and per-game ESPN enrichment.
/// </summary>
/// <remarks>
/// <para>
/// Every route requires the <c>LiveTvUser</c> policy and is scoped to the caller's own backend:
/// a game's channel count, its detail channel list and the calendar counts are computed from the
/// caller's backend channel catalog, so a user on one backend never sees another backend's
/// channels.
/// </para>
/// <para>
/// The schedule is ordered by <c>GRAINWAVE_SPORTS_PRIORITY_LEAGUES</c>, then the caller's followed
/// leagues, then the engine's own league order. It is cached for
/// <see cref="SportsScheduleResponseCache.Ttl"/> per backend and followed-team set, so re-opening
/// the hub costs one dictionary lookup instead of a rebuild.
/// </para>
/// </remarks>
public static class SportsEndpoints
{
    private const int MaxGameIdLength = 128;

    /// <summary>The longest calendar window the endpoint answers.</summary>
    public const int MaxCalendarDays = 14;

    private const string JsonContentType = "application/json; charset=utf-8";

    private static readonly TimeZoneInfo DefaultTimeZone = ResolveDefaultTimeZone();

    /// <summary>
    /// Maps the sports routes under <c>/api/v1/sports</c>.
    /// </summary>
    /// <param name="endpoints">The endpoint route builder.</param>
    /// <returns>The same builder, for chaining.</returns>
    public static IEndpointRouteBuilder MapSportsEndpoints(this IEndpointRouteBuilder endpoints)
    {
        // A host that composes only part of the gateway (a focused test, for example) has no
        // sports engine; mapping the routes there would fail request-delegate construction.
        if (endpoints.ServiceProvider.GetService<SportsService>() is null)
        {
            return endpoints;
        }

        var group = endpoints
            .MapGroup("/api/v1/sports")
            .RequireAuthorization(GatewayPolicies.LiveTvUser);

        group.MapGet("/schedule", GetScheduleAsync);
        group.MapGet("/live", GetLiveAsync);
        group.MapGet("/calendar", GetCalendarAsync);
        group.MapGet("/games/{id}", GetGameAsync);
        group.MapGet("/games/{id}/enrichment", GetGameEnrichmentAsync);

        return endpoints;
    }

    private static async Task<IResult> GetScheduleAsync(
        string? date,
        string? from,
        int? days,
        string? tz,
        string? league,
        HttpContext context,
        [FromServices] IUserStore users,
        [FromServices] IChannelCatalog channels,
        [FromServices] IProviderCatalogFilter providerCatalogFilter,
        [FromServices] ScheduleCatalog scheduleCatalog,
        [FromServices] SportsService sports,
        [FromServices] SportsScheduleResponseCache cache,
        [FromServices] SportsCatalogRefresher refresher,
        [FromServices] SportsUserFollows follows,
        [FromServices] IOptions<GatewayOptions> gatewayOptions,
        CancellationToken cancellationToken)
    {
        if (date is not null && from is not null)
        {
            return InvalidRequest();
        }

        if (!SportsService.TryResolveScheduleWindow(
                date ?? from,
                days ?? 1,
                tz,
                sports.GetUtcNow(),
                out var rangeStart,
                out var rangeEnd,
                out var timeZone,
                out var resolvedTz,
                out _))
        {
            return InvalidRequest();
        }

        if (!TryResolveLeagueFilter(league, out var leagueId))
        {
            return InvalidRequest();
        }

        var (caller, error) = await ResolveCallerAsync(
            context,
            users,
            channels,
            providerCatalogFilter,
            cancellationToken);
        if (caller is null)
        {
            return error!;
        }

        var snapshot = scheduleCatalog.Current;
        if (snapshot is null)
        {
            refresher.RequestBuild();
            return SportsNotReady();
        }

        var followed = await follows.GetFollowsAsync(caller.User.SiloUserId, cancellationToken);
        var cacheKey = BuildScheduleCacheKey(
            caller.User.BackendId,
            caller.VisibilityHash,
            snapshot.Generation,
            followed,
            rangeStart,
            rangeEnd,
            resolvedTz,
            leagueId,
            caller.AllowedSetHash);
        if (cache.TryGet(cacheKey, out var cached))
        {
            return WritePayload(context, cached, maxAgeSeconds: (int)SportsScheduleResponseCache.Ttl.TotalSeconds);
        }

        var prepared = await sports.PrepareScheduleAsync(
            caller.User.SiloUserId,
            caller.Channels.ETag,
            caller.VisibilityHash,
            caller.VisibleChannelIds,
            snapshot,
            rangeStart,
            rangeEnd,
            rangeEnd.DayNumber - rangeStart.DayNumber + 1,
            timeZone,
            resolvedTz,
            cancellationToken: cancellationToken);

        var built = prepared.BuildPayload();
        var ordered = SportsScheduleOrdering.Apply(
            built.Response,
            gatewayOptions.Value.SportsPriorityLeagues,
            followed,
            leagueId);
        var utf8 = JsonSerializer.SerializeToUtf8Bytes(ordered);
        var payload = new CachedSportsPayload(prepared.Token, utf8, CompressGzip(utf8));
        cache.Set(cacheKey, payload);

        return WritePayload(context, payload, maxAgeSeconds: (int)SportsScheduleResponseCache.Ttl.TotalSeconds);
    }

    private static async Task<IResult> GetLiveAsync(
        string? tz,
        HttpContext context,
        [FromServices] IUserStore users,
        [FromServices] IChannelCatalog channels,
        [FromServices] IProviderCatalogFilter providerCatalogFilter,
        [FromServices] ScheduleCatalog scheduleCatalog,
        [FromServices] LiveScoreService liveScores,
        [FromServices] SportsService sports,
        [FromServices] SportsCatalogRefresher refresher,
        CancellationToken cancellationToken)
    {
        if (tz is not null && !TryResolveTimeZone(tz, out _))
        {
            return InvalidRequest();
        }

        var user = await GatewayEndpoints.ResolveLiveTvUserAsync(context, users, cancellationToken);
        if (user is null)
        {
            return GatewayProblem.Result(
                StatusCodes.Status403Forbidden,
                SiloAuthFailureCodes.LiveTvNotEnabled);
        }

        SportsCaller? limitedCaller = null;
        if (user.EffectiveProviderList is not null)
        {
            var (caller, error) = await ResolveCallerAsync(
                context,
                users,
                channels,
                providerCatalogFilter,
                cancellationToken);
            if (caller is null)
            {
                return error!;
            }

            limitedCaller = caller;
        }

        var live = liveScores.GetLiveState();
        if (live is null)
        {
            refresher.RequestBuild();
            return SportsNotReady();
        }

        if (limitedCaller is not null)
        {
            var filteredGames = new List<LiveGameTuple>(live.Games.Count);
            foreach (var tuple in live.Games)
            {
                if (tuple.Id.StartsWith("t:", StringComparison.Ordinal))
                {
                    var game = scheduleCatalog.Resolve(tuple.Id);
                    if (game is null || IsHiddenTitleOnlyGame(game, limitedCaller.VisibleChannelIds, live.NowUtc))
                    {
                        continue;
                    }
                }

                filteredGames.Add(tuple);
            }

            var filteredToken = ComputeFilteredLiveToken(filteredGames, limitedCaller.Channels.ETag);
            live = new LiveStateSnapshot(filteredToken, live.NowUtc, live.CatalogGeneration, filteredGames);
        }

        var built = sports.BuildLive(live);
        return WritePayload(
            context,
            new CachedSportsPayload(built.Response.Token, built.Utf8Bytes, built.GzipBytes),
            maxAgeSeconds: null);
    }

    private static async Task<IResult> GetCalendarAsync(
        string? from,
        string? to,
        string? tz,
        HttpContext context,
        [FromServices] IUserStore users,
        [FromServices] IChannelCatalog channels,
        [FromServices] IProviderCatalogFilter providerCatalogFilter,
        [FromServices] ScheduleCatalog scheduleCatalog,
        [FromServices] SportsCatalogRefresher refresher,
        [FromServices] TimeProvider clock,
        CancellationToken cancellationToken)
    {
        if (!TryParseDate(from, out var rangeStart)
            || !TryParseDate(to, out var rangeEnd)
            || rangeEnd < rangeStart
            || rangeEnd.DayNumber - rangeStart.DayNumber + 1 > MaxCalendarDays)
        {
            return InvalidRequest();
        }

        if (!TryResolveTimeZone(tz, out var timeZone))
        {
            return InvalidRequest();
        }

        var (caller, error) = await ResolveCallerAsync(
            context,
            users,
            channels,
            providerCatalogFilter,
            cancellationToken);
        if (caller is null)
        {
            return error!;
        }

        var snapshot = scheduleCatalog.Current;
        if (snapshot is null)
        {
            refresher.RequestBuild();
            return SportsNotReady();
        }

        var nowUtc = clock.GetUtcNow().UtcDateTime;
        var totals = new Dictionary<DateOnly, (int Games, int Live)>();
        for (var day = rangeStart; day <= rangeEnd; day = day.AddDays(1))
        {
            totals[day] = (0, 0);
        }

        foreach (var game in snapshot.Games)
        {
            var localDay = DateOnly.FromDateTime(
                TimeZoneInfo.ConvertTimeFromUtc(NormalizeUtc(game.StartUtc), timeZone));
            if (!totals.TryGetValue(localDay, out var dayTotals))
            {
                continue;
            }

            if (IsHiddenTitleOnlyGame(game, caller.VisibleChannelIds, nowUtc))
            {
                // Hidden from the schedule too, so the counts match the games it lists.
                continue;
            }

            var live = string.Equals(game.State, "in", StringComparison.OrdinalIgnoreCase);
            totals[localDay] = (dayTotals.Games + 1, dayTotals.Live + (live ? 1 : 0));
        }

        var days = new List<SportsCalendarDay>(totals.Count);
        for (var day = rangeStart; day <= rangeEnd; day = day.AddDays(1))
        {
            var (games, live) = totals[day];
            days.Add(new SportsCalendarDay(FormatDate(day), games, live));
        }

        context.Response.Headers.CacheControl = "private, no-cache";
        return Results.Ok(new SportsCalendarResponse(
            FormatDate(rangeStart),
            FormatDate(rangeEnd),
            tz?.Trim() ?? SportsService.DefaultTimeZoneId,
            days));
    }

    private static async Task<IResult> GetGameAsync(
        string id,
        string? tz,
        HttpContext context,
        [FromServices] IUserStore users,
        [FromServices] IChannelCatalog channels,
        [FromServices] IProviderCatalogFilter providerCatalogFilter,
        [FromServices] ScheduleCatalog scheduleCatalog,
        [FromServices] SportsService sports,
        [FromServices] IUserSyncStore syncStore,
        [FromServices] SportsCatalogRefresher refresher,
        CancellationToken cancellationToken)
    {
        if (!TryResolveTimeZone(tz, out var timeZone))
        {
            return InvalidRequest();
        }

        var (caller, error) = await ResolveCallerAsync(
            context,
            users,
            channels,
            providerCatalogFilter,
            cancellationToken);
        if (caller is null)
        {
            return error!;
        }

        var snapshot = scheduleCatalog.Current;
        if (snapshot is null)
        {
            refresher.RequestBuild();
            return SportsNotReady();
        }

        if (!TryValidateGameId(id, out var gameId))
        {
            return InvalidRequest();
        }

        var game = scheduleCatalog.Resolve(gameId);
        if (game is null || IsHiddenTitleOnlyGame(game, caller.VisibleChannelIds, sports.GetUtcNow()))
        {
            return GameNotFound();
        }

        var favorites = await syncStore.GetFavoritesAsync(caller.User.SiloUserId, cancellationToken);
        var favoriteChannels = new HashSet<string>(favorites.Items.Count, StringComparer.Ordinal);
        foreach (var favorite in favorites.Items)
        {
            if (int.TryParse(favorite, NumberStyles.Integer, CultureInfo.InvariantCulture, out var channelId))
            {
                favoriteChannels.Add(SportsChannelId.Encode(caller.User.BackendId, channelId));
            }
        }

        var prepared = await sports.PrepareGameDetailAsync(
            caller.User.SiloUserId,
            caller.Channels.ETag,
            caller.VisibilityHash,
            caller.VisibleChannelIds,
            snapshot,
            game,
            favoriteChannels,
            localChannelIds: null,
            timeZone,
            tz?.Trim() ?? SportsService.DefaultTimeZoneId,
            cancellationToken: cancellationToken);

        var built = prepared.BuildPayload();
        return WritePayload(
            context,
            new CachedSportsPayload(prepared.Token, built.Utf8Bytes, built.GzipBytes),
            maxAgeSeconds: null);
    }

    private static async Task<IResult> GetGameEnrichmentAsync(
        string id,
        HttpContext context,
        [FromServices] IUserStore users,
        [FromServices] IChannelCatalog channels,
        [FromServices] IProviderCatalogFilter providerCatalogFilter,
        [FromServices] ScheduleCatalog scheduleCatalog,
        [FromServices] SportsService sports,
        [FromServices] GameEnrichmentService enrichment,
        [FromServices] SportsCatalogRefresher refresher,
        CancellationToken cancellationToken)
    {
        var (caller, error) = await ResolveCallerAsync(
            context,
            users,
            channels,
            providerCatalogFilter,
            cancellationToken);
        if (caller is null)
        {
            return error!;
        }

        var snapshot = scheduleCatalog.Current;
        if (snapshot is null)
        {
            refresher.RequestBuild();
            return SportsNotReady();
        }

        if (!TryValidateGameId(id, out var gameId))
        {
            return InvalidRequest();
        }

        var game = scheduleCatalog.Resolve(gameId);
        if (game is null || IsHiddenTitleOnlyGame(game, caller.VisibleChannelIds, sports.GetUtcNow()))
        {
            return GameNotFound();
        }

        var result = await enrichment.GetEnrichmentAsync(game, cancellationToken);
        var prepared = sports.PrepareGameEnrichment(game.Id, result);
        var built = prepared.BuildPayload();
        return WritePayload(
            context,
            new CachedSportsPayload(prepared.Token, built.Utf8Bytes, built.GzipBytes),
            maxAgeSeconds: null);
    }

    internal static async Task<(SportsCaller? Caller, IResult? Error)> ResolveCallerAsync(
        HttpContext context,
        IUserStore users,
        IChannelCatalog channels,
        IProviderCatalogFilter providerCatalogFilter,
        CancellationToken cancellationToken)
    {
        var user = await GatewayEndpoints.ResolveLiveTvUserAsync(context, users, cancellationToken);
        if (user is null)
        {
            return (null, GatewayProblem.Result(
                StatusCodes.Status403Forbidden,
                SiloAuthFailureCodes.LiveTvNotEnabled));
        }

        var rawSnapshot = await channels.GetSnapshotAsync(user.BackendId, cancellationToken);
        if (rawSnapshot is null)
        {
            return (null, GatewayProblem.Result(
                StatusCodes.Status503ServiceUnavailable,
                GatewayProblemCodes.CatalogUnavailable));
        }

        var filtered = await providerCatalogFilter.FilterAsync(user, rawSnapshot, cancellationToken);
        if (!filtered.IsAvailable)
        {
            return (null, GatewayProblem.Result(
                StatusCodes.Status503ServiceUnavailable,
                GatewayProblemCodes.CatalogUnavailable));
        }

        var snapshot = filtered.Snapshot!;
        var visible = new HashSet<string>(snapshot.Channels.Count, StringComparer.Ordinal);
        foreach (var channel in snapshot.Channels)
        {
            visible.Add(SportsChannelId.Encode(user.BackendId, channel.Id));
        }

        return (
            new SportsCaller(
                user,
                rawSnapshot,
                snapshot,
                visible,
                HashChannels(visible),
                filtered.AllowedSetHash),
            null);
    }

    private static string ComputeFilteredLiveToken(
        IReadOnlyList<LiveGameTuple> games,
        string filteredCatalogETag)
    {
        using var hasher = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        AppendHashPart(hasher, "live-provider-v2");
        AppendHashPart(hasher, filteredCatalogETag);
        AppendHashPart(hasher, games.Count.ToString(CultureInfo.InvariantCulture));

        foreach (var g in games)
        {
            AppendHashPart(hasher, g.Id);
            AppendHashPart(hasher, g.State);
            AppendHashPart(hasher, g.Detail is null ? "0" : "1:" + g.Detail);
            AppendHashPart(hasher, g.AwayScore is null ? "0" : "1:" + g.AwayScore);
            AppendHashPart(hasher, g.HomeScore is null ? "0" : "1:" + g.HomeScore);
            AppendHashPart(hasher, g.AwayWinner switch { true => "T", false => "F", null => "N" });
            AppendHashPart(hasher, g.HomeWinner switch { true => "T", false => "F", null => "N" });
        }

        return Convert.ToHexStringLower(hasher.GetHashAndReset())[..32];
    }

    private static void AppendHashPart(IncrementalHash hasher, string value)
    {
        var bytes = Encoding.UTF8.GetBytes(value);
        Span<byte> length = stackalloc byte[4];
        BitConverter.TryWriteBytes(length, bytes.Length);
        hasher.AppendData(length);
        hasher.AppendData(bytes);
    }

    private static string HashChannels(IReadOnlySet<string> channelIds)
    {
        using var hasher = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        Span<byte> length = stackalloc byte[4];
        foreach (var channelId in channelIds.OrderBy(static id => id, StringComparer.Ordinal))
        {
            var bytes = Encoding.UTF8.GetBytes(channelId);
            BitConverter.TryWriteBytes(length, bytes.Length);
            hasher.AppendData(length);
            hasher.AppendData(bytes);
        }

        return Convert.ToHexStringLower(hasher.GetHashAndReset())[..32];
    }

    internal static string BuildScheduleCacheKey(
        string backendId,
        string visibilityHash,
        long snapshotGeneration,
        IReadOnlyList<SportsFollowedTeamDto> followed,
        DateOnly rangeStart,
        DateOnly rangeEnd,
        string resolvedTz,
        string? leagueId,
        string? allowedSetHash = null)
    {
        var builder = new StringBuilder(256);
        builder.Append(backendId).Append('|')
            .Append(visibilityHash).Append('|')
            .Append(snapshotGeneration.ToString(CultureInfo.InvariantCulture)).Append('|')
            .Append(FormatDate(rangeStart)).Append('|')
            .Append(FormatDate(rangeEnd)).Append('|')
            .Append(resolvedTz).Append('|')
            .Append(leagueId ?? "*").Append('|');

        foreach (var follow in followed
            .Select(static f => $"{f.League.Trim().ToLowerInvariant()}:{f.EspnId.Trim().ToLowerInvariant()}:{f.Name.Trim().ToLowerInvariant()}")
            .OrderBy(static f => f, StringComparer.Ordinal))
        {
            builder.Append(follow).Append(',');
        }

        if (allowedSetHash is not null)
        {
            builder.Append("|p:").Append(allowedSetHash);
        }

        return builder.ToString();
    }

    internal static IResult WritePayload(
        HttpContext context,
        CachedSportsPayload payload,
        int? maxAgeSeconds)
    {
        var token = payload.Token;
        context.Response.Headers.ETag = $"W/\"{token}\"";
        context.Response.Headers.CacheControl = maxAgeSeconds is { } seconds
            ? string.Create(CultureInfo.InvariantCulture, $"private, max-age={seconds}")
            : "private, no-cache";
        context.Response.Headers.Vary = "Accept-Encoding";

        if (GatewayEndpoints.MatchesIfNoneMatch(context.Request.Headers.IfNoneMatch, token))
        {
            return Results.StatusCode(StatusCodes.Status304NotModified);
        }

        if (GatewayEndpoints.AcceptsGzip(context.Request.Headers.AcceptEncoding))
        {
            context.Response.Headers.ContentEncoding = "gzip";
            return Results.Bytes(payload.GzipBytes, JsonContentType);
        }

        return Results.Bytes(payload.Utf8Bytes, JsonContentType);
    }

    private static bool TryResolveLeagueFilter(string? league, out string? leagueId)
    {
        leagueId = null;
        if (league is null)
        {
            return true;
        }

        var trimmed = league.Trim();
        if (trimmed.Length == 0 || trimmed.Length > 64 || trimmed.Any(char.IsControl))
        {
            return false;
        }

        var known = Leagues.Resolve([trimmed]);
        if (known.Count == 0)
        {
            return false;
        }

        leagueId = known[0].Id;
        return true;
    }

    private static bool TryValidateGameId(string? id, out string gameId)
    {
        gameId = string.Empty;
        if (string.IsNullOrWhiteSpace(id))
        {
            return false;
        }

        var trimmed = id.Trim();
        if (trimmed.Length > MaxGameIdLength || trimmed.Any(char.IsControl))
        {
            return false;
        }

        gameId = trimmed;
        return true;
    }

    private static bool TryParseDate(string? raw, out DateOnly date)
    {
        date = default;
        return raw is not null
            && DateOnly.TryParseExact(
                raw.Trim(),
                "yyyy-MM-dd",
                CultureInfo.InvariantCulture,
                DateTimeStyles.None,
                out date);
    }

    private static bool TryResolveTimeZone(string? tz, out TimeZoneInfo timeZone)
    {
        if (tz is null)
        {
            timeZone = DefaultTimeZone;
            return true;
        }

        if (string.IsNullOrWhiteSpace(tz))
        {
            timeZone = DefaultTimeZone;
            return false;
        }

        try
        {
            timeZone = TimeZoneInfo.FindSystemTimeZoneById(tz.Trim());
            return true;
        }
        catch (Exception ex) when (ex is TimeZoneNotFoundException or InvalidTimeZoneException)
        {
            timeZone = DefaultTimeZone;
            return false;
        }
    }

    private static string FormatDate(DateOnly date)
        => date.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);

    private static DateTime NormalizeUtc(DateTime value)
        => value.Kind == DateTimeKind.Utc
            ? value
            : value.Kind == DateTimeKind.Unspecified
                ? DateTime.SpecifyKind(value, DateTimeKind.Utc)
                : value.ToUniversalTime();

    internal static byte[] CompressGzip(byte[] utf8Bytes)
    {
        using var buffer = new MemoryStream();
        using (var gzip = new GZipStream(buffer, CompressionLevel.Fastest, leaveOpen: true))
        {
            gzip.Write(utf8Bytes, 0, utf8Bytes.Length);
        }

        return buffer.ToArray();
    }

    private static TimeZoneInfo ResolveDefaultTimeZone()
    {
        try
        {
            return TimeZoneInfo.FindSystemTimeZoneById(SportsService.DefaultTimeZoneId);
        }
        catch (Exception ex) when (ex is TimeZoneNotFoundException or InvalidTimeZoneException)
        {
            return TimeZoneInfo.Utc;
        }
    }

    internal static IResult InvalidRequest() =>
        GatewayProblem.Result(StatusCodes.Status400BadRequest, GatewayProblemCodes.InvalidRequest);

    internal static IResult SportsNotReady() =>
        GatewayProblem.Result(StatusCodes.Status503ServiceUnavailable, GatewayProblemCodes.SportsNotReady);

    private static bool IsHiddenTitleOnlyGame(
        CatalogGame game,
        IReadOnlySet<string> visibleChannelIds,
        DateTime nowUtc)
        => game.Id.StartsWith("t:", StringComparison.Ordinal)
            && ScheduleCatalog.CountVisibleChannels(game, visibleChannelIds, nowUtc, out _) == 0;

    private static IResult GameNotFound() =>
        GatewayProblem.Result(StatusCodes.Status404NotFound, GatewayProblemCodes.GameNotFound);

    internal sealed record SportsCaller(
        LiveTvUser User,
        ChannelCatalogSnapshot RawChannels,
        ChannelCatalogSnapshot Channels,
        IReadOnlySet<string> VisibleChannelIds,
        string VisibilityHash,
        string? AllowedSetHash);
}

/// <summary>
/// The per-day game counts the sports hub calendar shows.
/// </summary>
/// <param name="From">First day of the answered window (<c>yyyy-MM-dd</c>).</param>
/// <param name="To">Last day of the answered window (<c>yyyy-MM-dd</c>).</param>
/// <param name="Tz">The IANA time zone the days are bucketed in.</param>
/// <param name="Days">One entry per day in the window.</param>
public sealed record SportsCalendarResponse(
    string From,
    string To,
    string Tz,
    IReadOnlyList<SportsCalendarDay> Days);

/// <summary>
/// One calendar day for the caller: how many games they can watch and how many are on now.
/// </summary>
/// <param name="Date">The day (<c>yyyy-MM-dd</c>).</param>
/// <param name="Games">Games with at least one channel on the caller's backend.</param>
/// <param name="LiveGames">Of those, the games currently in progress.</param>
public sealed record SportsCalendarDay(
    string Date,
    int Games,
    int LiveGames);
