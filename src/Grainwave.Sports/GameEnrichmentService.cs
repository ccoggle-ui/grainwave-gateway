using System;
// SPDX-License-Identifier: AGPL-3.0-or-later
// Ported from JellyLive (owner-authored, relicensed by the author).

using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace Grainwave.Sports;

/// <summary>
/// Normalized injury entry for a player from an ESPN event summary.
/// </summary>
/// <param name="Name">Player display name.</param>
/// <param name="Position">Abbreviated position, e.g. "LB" or "G".</param>
/// <param name="Status">Injury status, e.g. "Questionable" or "Out".</param>
/// <param name="Type">Injury type or category, e.g. "Hamstring".</param>
/// <param name="Detail">Specific injury detail, e.g. "Strain".</param>
/// <param name="ReturnDate">Expected return date string when reported by ESPN.</param>
public sealed record GameInjuryEntry(
    string Name,
    string? Position,
    string Status,
    string? Type,
    string? Detail,
    string? ReturnDate);

/// <summary>
/// Normalized team injury group inside <see cref="GameInjuriesResult"/>.
/// </summary>
/// <param name="EspnId">ESPN team identifier.</param>
/// <param name="Name">Team display name.</param>
/// <param name="Entries">Normalized player injury entries (empty when the team reported no injuries).</param>
public sealed record GameInjuryTeam(
    string EspnId,
    string Name,
    IReadOnlyList<GameInjuryEntry> Entries);

/// <summary>
/// Normalized injury block for <c>/WLiveTv/Sports/Games/{id}/Enrichment</c>.
/// </summary>
/// <param name="State">Block state: <c>"ok"</c>, <c>"unavailable"</c>, or <c>"disabled"</c>.</param>
/// <param name="AsOfUtc">UTC fetch timestamp when <see cref="State"/> is <c>"ok"</c>.</param>
/// <param name="Teams">Team injury lists (empty when unavailable, disabled, or an explicitly empty report).</param>
public sealed record GameInjuriesResult(
    string State,
    DateTime? AsOfUtc,
    IReadOnlyList<GameInjuryTeam> Teams);

/// <summary>
/// Normalized odds block for <c>/WLiveTv/Sports/Games/{id}/Enrichment</c>.
/// </summary>
/// <param name="State">Block state: <c>"ok"</c>, <c>"unavailable"</c>, or <c>"disabled"</c>.</param>
/// <param name="Line">Primary finite odds line (preferring meaningful <c>pickcenter[0]</c>, then <c>odds[0]</c>).</param>
/// <param name="AsOfUtc">UTC fetch timestamp when <see cref="State"/> is <c>"ok"</c>.</param>
public sealed record GameOddsResult(
    string State,
    ScheduledOdds? Line,
    DateTime? AsOfUtc);

/// <summary>
/// Normalized enrichment payload returned by <see cref="GameEnrichmentService"/>.
/// Contains no per-user data and is safe to share across callers via the bounded LRU cache.
/// </summary>
/// <param name="Injuries">Normalized injury report block.</param>
/// <param name="Odds">Normalized odds block.</param>
public sealed record GameEnrichmentResult(
    GameInjuriesResult Injuries,
    GameOddsResult Odds);

/// <summary>
/// Fetches, normalizes, and caches per-game ESPN summary enrichment (injuries and odds)
/// over the shared <see cref="LeagueScheduleService"/> rate budget, concurrency semaphore,
/// Retry-After suspension tracker, and single-flight coordinator.
/// </summary>
public sealed class GameEnrichmentService
{
    /// <summary>Maximum number of normalized event enrichment entries retained in the LRU cache.</summary>
    public const int MaxCacheEntries = 200;

    /// <summary>Contract enrichment state when data was successfully fetched and parsed.</summary>
    public const string StateOk = "ok";

    /// <summary>Contract enrichment state when data is absent, unsupported, timed out, or failed.</summary>
    public const string StateUnavailable = "unavailable";

    /// <summary>Contract enrichment state when ESPN enrichment is disabled globally or for the league.</summary>
    public const string StateDisabled = "disabled";

    /// <summary>Total enrichment deadline measured from service entry (including budget queue wait).</summary>
    public static readonly TimeSpan DefaultEnrichmentDeadline = TimeSpan.FromSeconds(4);

    /// <summary>Cache lifetime when the target game is live (<c>state == "in"</c>).</summary>
    public static readonly TimeSpan LiveCacheTtl = TimeSpan.FromSeconds(60);

    /// <summary>Cache lifetime for non-live games.</summary>
    public static readonly TimeSpan DefaultCacheTtl = TimeSpan.FromMinutes(15);

    /// <summary>Negative-cache lifetime after HTTP or schema failures (excluding timeouts, cancellations, disables, and 429/503 suspensions).</summary>
    public static readonly TimeSpan NegativeCacheLifetime = TimeSpan.FromMinutes(2);

    private const string EspnIdPrefix = "espn:";
    private const int MaxEspnEventIdLength = 20;

    private static readonly GameEnrichmentResult DisabledResult = new(
        new GameInjuriesResult(StateDisabled, null, Array.Empty<GameInjuryTeam>()),
        new GameOddsResult(StateDisabled, null, null));

    private static readonly GameEnrichmentResult UnavailableResult = new(
        new GameInjuriesResult(StateUnavailable, null, Array.Empty<GameInjuryTeam>()),
        new GameOddsResult(StateUnavailable, null, null));

    private readonly LeagueScheduleService _leagueSchedules;
    private readonly ILogger<GameEnrichmentService>? _logger;
    private readonly TimeProvider _timeProvider;
    private readonly Func<SportsOptions> _optionsProvider;
    private readonly TimeSpan _enrichmentDeadline;
    private readonly BoundedLruCache<string, SummaryCacheEntry> _cache = new(MaxCacheEntries, StringComparer.Ordinal);

    /// <summary>
    /// Initializes a new instance of the <see cref="GameEnrichmentService"/> class for dependency injection.
    /// </summary>
    /// <param name="leagueSchedules">The shared ESPN coordinator-backed schedule service.</param>
    /// <param name="logger">The logger.</param>
    [ActivatorUtilitiesConstructor]
    public GameEnrichmentService(
        LeagueScheduleService leagueSchedules,
        ILogger<GameEnrichmentService> logger)
        : this(leagueSchedules, logger, timeProvider: null, optionsProvider: null, enrichmentDeadline: null)
    {
    }

    /// <summary>
    /// Initializes a new instance of the <see cref="GameEnrichmentService"/> class with optional test overrides.
    /// </summary>
    /// <param name="leagueSchedules">The shared ESPN coordinator-backed schedule service.</param>
    /// <param name="logger">Optional logger.</param>
    /// <param name="timeProvider">Optional injectable clock/timer provider (defaults to <see cref="TimeProvider.System"/>).</param>
    /// <param name="optionsProvider">Optional options provider (defaults to a fresh <see cref="SportsOptions"/>).</param>
    /// <param name="enrichmentDeadline">Optional overall deadline override (defaults to <see cref="DefaultEnrichmentDeadline"/>, 4 s).</param>
    public GameEnrichmentService(
        LeagueScheduleService leagueSchedules,
        ILogger<GameEnrichmentService>? logger = null,
        TimeProvider? timeProvider = null,
        Func<SportsOptions>? optionsProvider = null,
        TimeSpan? enrichmentDeadline = null)
    {
        ArgumentNullException.ThrowIfNull(leagueSchedules);
        if (enrichmentDeadline.HasValue && enrichmentDeadline.Value <= TimeSpan.Zero)
        {
            throw new ArgumentOutOfRangeException(nameof(enrichmentDeadline));
        }

        _leagueSchedules = leagueSchedules;
        _logger = logger;
        _timeProvider = timeProvider ?? TimeProvider.System;
        _optionsProvider = optionsProvider ?? (() => new SportsOptions());
        _enrichmentDeadline = enrichmentDeadline ?? DefaultEnrichmentDeadline;
    }

    /// <summary>Gets the current number of entries stored in the bounded enrichment LRU cache.</summary>
    public int CacheEntryCount => _cache.Count;

    /// <summary>
    /// Returns normalized injuries and odds enrichment for <paramref name="game"/> within a single
    /// 4-second overall deadline (including token-bucket and concurrency waits).
    /// Returns <see cref="StateDisabled"/> when disabled, <see cref="StateUnavailable"/> for non-ESPN games,
    /// invalid event ids, timeouts, or upstream errors, and propagates <see cref="OperationCanceledException"/>
    /// when <paramref name="cancellationToken"/> is canceled by the caller.
    /// </summary>
    /// <param name="game">The catalog game resolved by the caller.</param>
    /// <param name="cancellationToken">Caller/request cancellation token (e.g., <c>HttpContext.RequestAborted</c>).</param>
    /// <param name="requestArrivalUtc">
    /// Optional request arrival timestamp if the controller wishes to anchor the single 4-second budget
    /// before catalog lookup without creating a second competing timer.
    /// </param>
    /// <returns>Normalized enrichment result containing independent injury and odds blocks.</returns>
    public async Task<GameEnrichmentResult> GetEnrichmentAsync(
        CatalogGame game,
        CancellationToken cancellationToken = default,
        DateTimeOffset? requestArrivalUtc = null)
    {
        ArgumentNullException.ThrowIfNull(game);
        cancellationToken.ThrowIfCancellationRequested();

        if (!IsEnabledForLeague(game.League))
        {
            return DisabledResult;
        }

        if (!TryResolveTrustedTarget(game, out var league, out var eventId))
        {
            return UnavailableResult;
        }

        if (!IsEnabledForLeague(league.Id))
        {
            return DisabledResult;
        }

        var cacheKey = BuildCacheKey(league.Id, eventId);
        var ttl = GetTtlForGame(game);
        var nowOffset = _timeProvider.GetUtcNow();
        var nowUtc = EnsureUtc(nowOffset.UtcDateTime);

        if (TryServeCachedOrNegative(cacheKey, ttl, nowUtc, out var immediate))
        {
            return immediate;
        }

        var remainingDeadline = ComputeRemainingDeadline(nowOffset, requestArrivalUtc);
        if (remainingDeadline <= TimeSpan.Zero)
        {
            return UnavailableResult;
        }

        using var deadlineCts = new CancellationTokenSource(remainingDeadline, _timeProvider);
        using var overallCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, deadlineCts.Token);

        try
        {
            return await _leagueSchedules.RunSingleFlightAsync(
                $"summary|{cacheKey}",
                async sharedCt =>
                {
                    if (!IsEnabledForLeague(league.Id))
                    {
                        return DisabledResult;
                    }

                    var currentUtc = EnsureUtc(_timeProvider.GetUtcNow().UtcDateTime);
                    if (TryServeCachedOrNegative(cacheKey, ttl, currentUtc, out var cachedInFlight))
                    {
                        return cachedInFlight;
                    }

                    var path = BuildTrustedSummaryPath(league, eventId);
                    var raw = await _leagueSchedules
                        .SendBudgetedGetAsync(league.Id, path, sharedCt, EspnRequestPriority.Interactive)
                        .ConfigureAwait(false);

                    if (!raw.IsSuccess)
                    {
                        if (raw.FailureReason == EspnMissingReason.Disabled)
                        {
                            return DisabledResult;
                        }

                        if (raw.FailureReason is not EspnMissingReason.Suspended
                            and not EspnMissingReason.Disabled
                            and not EspnMissingReason.Canceled
                            and not EspnMissingReason.Timeout)
                        {
                            RecordNegativeCache(cacheKey, EnsureUtc(_timeProvider.GetUtcNow().UtcDateTime));
                        }

                        return UnavailableResult;
                    }

                    var fetchedUtc = EnsureUtc(raw.FetchedUtc ?? _timeProvider.GetUtcNow().UtcDateTime);
                    if (!TryParseSummary(raw.Body!, fetchedUtc, out var parsed))
                    {
                        _leagueSchedules.RecordHealthError(fetchedUtc);
                        RecordNegativeCache(cacheKey, fetchedUtc);
                        _logger?.LogWarning(
                            "Invalid ESPN summary schema for {LeagueId} event {EventId}",
                            league.Id,
                            eventId);
                        return UnavailableResult;
                    }

                    _cache.Set(cacheKey, new SummaryCacheEntry(parsed, fetchedUtc, NegativeUntilUtc: null));
                    return parsed;
                },
                overallCts.Token,
                keepRunningOnCallerCancel: false).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (OperationCanceledException)
        {
            _logger?.LogDebug(
                "ESPN summary enrichment deadline exceeded for {LeagueId} event {EventId}",
                league.Id,
                eventId);
            return UnavailableResult;
        }
    }

    /// <summary>
    /// Parses a raw or gzip-compressed ESPN summary JSON payload into normalized injuries and odds blocks.
    /// </summary>
    /// <param name="json">Summary payload bytes (plain UTF-8, UTF-8 with BOM, or gzip).</param>
    /// <param name="fetchedUtc">UTC timestamp when the payload was fetched.</param>
    /// <param name="result">Parsed result, or <see cref="UnavailableResult"/> when invalid.</param>
    /// <returns><see langword="true"/> if the payload was a valid JSON object; otherwise <see langword="false"/>.</returns>
    public static bool TryParseSummary(byte[] json, DateTime fetchedUtc, out GameEnrichmentResult result)
    {
        ArgumentNullException.ThrowIfNull(json);

        var normalizedFetchedUtc = EnsureUtc(fetchedUtc);
        var decompressed = EspnFetchCoordinator.Decompress(json);

        try
        {
            using var doc = JsonDocument.Parse(decompressed);
            if (doc.RootElement.ValueKind != JsonValueKind.Object)
            {
                result = UnavailableResult;
                return false;
            }

            var root = doc.RootElement;
            var injuries = ParseInjuries(root, normalizedFetchedUtc);
            var odds = ParseOdds(root, normalizedFetchedUtc);
            result = new GameEnrichmentResult(injuries, odds);
            return true;
        }
        catch (JsonException)
        {
            result = UnavailableResult;
            return false;
        }
    }

    internal static bool TryResolveTrustedTarget(CatalogGame game, out League league, out string eventId)
    {
        league = default!;
        eventId = string.Empty;

        if (string.Equals(game.Sport, "other", StringComparison.OrdinalIgnoreCase)
            || string.IsNullOrWhiteSpace(game.Id)
            || !game.Id.StartsWith(EspnIdPrefix, StringComparison.Ordinal))
        {
            return false;
        }

        var candidateEventId = game.Id[EspnIdPrefix.Length..];
        if (!IsValidEspnEventId(candidateEventId))
        {
            return false;
        }

        var trustedLeague = Leagues.All.FirstOrDefault(l =>
            string.Equals(l.Id, game.League, StringComparison.OrdinalIgnoreCase));
        if (trustedLeague is null || string.Equals(trustedLeague.Sport, "other", StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        league = trustedLeague;
        eventId = candidateEventId;
        return true;
    }

    internal static string BuildTrustedSummaryPath(League league, string eventId)
        => string.Format(
            CultureInfo.InvariantCulture,
            "apis/site/v2/sports/{0}/summary?event={1}",
            league.SportPath,
            Uri.EscapeDataString(eventId));

    private static bool IsValidEspnEventId(string value)
    {
        if (value.Length == 0 || value.Length > MaxEspnEventIdLength)
        {
            return false;
        }

        foreach (var c in value)
        {
            if (!char.IsAsciiDigit(c))
            {
                return false;
            }
        }

        return true;
    }

    private bool IsEnabledForLeague(string? leagueId)
    {
        var options = _optionsProvider();
        if (!options.EnableEspnEnrichment)
        {
            return false;
        }

        if (!string.IsNullOrEmpty(leagueId)
            && options.EspnDisabledLeagues.Any(id => string.Equals(id, leagueId, StringComparison.OrdinalIgnoreCase)))
        {
            return false;
        }

        return true;
    }

    private bool TryServeCachedOrNegative(
        string key,
        TimeSpan ttl,
        DateTime nowUtc,
        out GameEnrichmentResult result)
    {
        if (_cache.TryGet(key, out var cached))
        {
            if (cached.Entry is not null && cached.FetchedUtc.HasValue && nowUtc - cached.FetchedUtc.Value < ttl)
            {
                result = cached.Entry;
                return true;
            }

            if (cached.NegativeUntilUtc.HasValue && nowUtc < cached.NegativeUntilUtc.Value)
            {
                result = UnavailableResult;
                return true;
            }
        }

        result = default!;
        return false;
    }

    private void RecordNegativeCache(string key, DateTime utcNow)
    {
        _cache.Set(key, new SummaryCacheEntry(
            Entry: null,
            FetchedUtc: null,
            NegativeUntilUtc: utcNow + NegativeCacheLifetime));
    }

    private TimeSpan ComputeRemainingDeadline(DateTimeOffset nowOffset, DateTimeOffset? requestArrivalUtc)
    {
        if (!requestArrivalUtc.HasValue)
        {
            return _enrichmentDeadline;
        }

        var elapsed = nowOffset - requestArrivalUtc.Value.ToUniversalTime();
        if (elapsed <= TimeSpan.Zero)
        {
            return _enrichmentDeadline;
        }

        return _enrichmentDeadline - elapsed;
    }

    private static TimeSpan GetTtlForGame(CatalogGame game)
        => string.Equals(game.State, "in", StringComparison.OrdinalIgnoreCase)
            ? LiveCacheTtl
            : DefaultCacheTtl;

    private static string BuildCacheKey(string leagueId, string eventId)
        => $"{leagueId}|{eventId}";

    private static GameInjuriesResult ParseInjuries(JsonElement root, DateTime fetchedUtc)
    {
        if (!root.TryGetProperty("injuries", out var injuriesEl) || injuriesEl.ValueKind != JsonValueKind.Array)
        {
            return UnavailableResult.Injuries;
        }

        if (injuriesEl.GetArrayLength() == 0)
        {
            return new GameInjuriesResult(StateOk, fetchedUtc, Array.Empty<GameInjuryTeam>());
        }

        var teams = new List<GameInjuryTeam>();
        var sawValidTeamReport = false;

        foreach (var teamBlock in injuriesEl.EnumerateArray())
        {
            if (teamBlock.ValueKind != JsonValueKind.Object
                || !teamBlock.TryGetProperty("team", out var teamObj)
                || teamObj.ValueKind != JsonValueKind.Object
                || !teamBlock.TryGetProperty("injuries", out var teamInjuriesEl)
                || teamInjuriesEl.ValueKind != JsonValueKind.Array)
            {
                continue;
            }

            sawValidTeamReport = true;

            var teamId = Text(teamObj, "id") ?? string.Empty;
            var teamName = Text(teamObj, "displayName")
                ?? Text(teamObj, "shortDisplayName")
                ?? Text(teamObj, "name")
                ?? Text(teamObj, "abbreviation")
                ?? string.Empty;

            if (teamId.Length == 0 && teamName.Length == 0)
            {
                continue;
            }

            var entries = new List<GameInjuryEntry>();
            foreach (var entry in teamInjuriesEl.EnumerateArray())
            {
                if (entry.ValueKind != JsonValueKind.Object
                    || !entry.TryGetProperty("athlete", out var athleteObj)
                    || athleteObj.ValueKind != JsonValueKind.Object)
                {
                    continue;
                }

                var name = Text(athleteObj, "displayName")
                    ?? Text(athleteObj, "fullName")
                    ?? Text(athleteObj, "shortName");
                if (string.IsNullOrWhiteSpace(name))
                {
                    continue;
                }

                string? position = null;
                if (athleteObj.TryGetProperty("position", out var posObj) && posObj.ValueKind == JsonValueKind.Object)
                {
                    position = Text(posObj, "abbreviation") ?? Text(posObj, "name");
                }

                var hasTypeObj = entry.TryGetProperty("type", out var typeObj) && typeObj.ValueKind == JsonValueKind.Object;
                var hasDetailsObj = entry.TryGetProperty("details", out var detailsObj) && detailsObj.ValueKind == JsonValueKind.Object;

                var rawStatus = Text(entry, "status");
                var typeDesc = hasTypeObj ? (Text(typeObj, "description") ?? Text(typeObj, "name")) : null;
                var status = rawStatus ?? typeDesc ?? string.Empty;

                var type = (hasDetailsObj ? Text(detailsObj, "type") : null)
                    ?? (rawStatus is not null ? typeDesc : null);
                var detail = hasDetailsObj ? Text(detailsObj, "detail") : null;
                var returnDate = hasDetailsObj ? Text(detailsObj, "returnDate") : null;

                entries.Add(new GameInjuryEntry(name, position, status, type, detail, returnDate));
            }

            teams.Add(new GameInjuryTeam(teamId, teamName, entries));
        }

        return sawValidTeamReport
            ? new GameInjuriesResult(StateOk, fetchedUtc, teams)
            : UnavailableResult.Injuries;
    }

    private static GameOddsResult ParseOdds(JsonElement root, DateTime fetchedUtc)
    {
        if (TryReadFirstMeaningfulOdds(root, "pickcenter", out var pickOdds) && pickOdds is not null)
        {
            return new GameOddsResult(StateOk, pickOdds, fetchedUtc);
        }

        if (TryReadFirstMeaningfulOdds(root, "odds", out var fallbackOdds) && fallbackOdds is not null)
        {
            return new GameOddsResult(StateOk, fallbackOdds, fetchedUtc);
        }

        return UnavailableResult.Odds;
    }

    private static bool TryReadFirstMeaningfulOdds(JsonElement root, string arrayProperty, out ScheduledOdds? odds)
    {
        odds = null;
        if (!root.TryGetProperty(arrayProperty, out var arr)
            || arr.ValueKind != JsonValueKind.Array
            || arr.GetArrayLength() == 0)
        {
            return false;
        }

        return TryReadMeaningfulOdds(arr[0], out odds);
    }

    private static bool TryReadMeaningfulOdds(JsonElement oddsEl, out ScheduledOdds? odds)
    {
        odds = null;
        if (oddsEl.ValueKind != JsonValueKind.Object)
        {
            return false;
        }

        string? provider = null;
        if (oddsEl.TryGetProperty("provider", out var providerEl) && providerEl.ValueKind == JsonValueKind.Object)
        {
            provider = Text(providerEl, "name") ?? Text(providerEl, "displayName");
        }

        if (provider is null)
        {
            return false;
        }

        var details = Text(oddsEl, "details");
        var overUnder = ReadDouble(oddsEl, "overUnder");
        var spread = ReadDouble(oddsEl, "spread")
            ?? ReadPathDouble(oddsEl, "pointSpread", "home", "close", "line")
            ?? ReadPathDouble(oddsEl, "pointSpread", "home", "open", "line");
        var awayMoneyline = ReadPathInt(oddsEl, "awayTeamOdds", "moneyLine")
            ?? ReadPathInt(oddsEl, "moneyline", "away", "close", "odds")
            ?? ReadPathInt(oddsEl, "moneyline", "away", "open", "odds");
        var homeMoneyline = ReadPathInt(oddsEl, "homeTeamOdds", "moneyLine")
            ?? ReadPathInt(oddsEl, "moneyline", "home", "close", "odds")
            ?? ReadPathInt(oddsEl, "moneyline", "home", "open", "odds");

        if (details is null
            && !overUnder.HasValue
            && !spread.HasValue
            && !awayMoneyline.HasValue
            && !homeMoneyline.HasValue)
        {
            return false;
        }

        odds = new ScheduledOdds(provider, details, overUnder, spread, awayMoneyline, homeMoneyline);
        return true;
    }

    private static string? Text(JsonElement element, string property)
    {
        if (!element.TryGetProperty(property, out var value) || value.ValueKind != JsonValueKind.String)
        {
            return null;
        }

        var s = value.GetString();
        return string.IsNullOrWhiteSpace(s) ? null : s.Trim();
    }

    private static double? ReadDouble(JsonElement element, string property)
    {
        if (!element.TryGetProperty(property, out var value))
        {
            return null;
        }

        if (value.ValueKind == JsonValueKind.Number
            && value.TryGetDouble(out var num)
            && double.IsFinite(num))
        {
            return num;
        }

        if (value.ValueKind == JsonValueKind.String
            && double.TryParse(value.GetString(), NumberStyles.Float | NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out var parsed)
            && double.IsFinite(parsed))
        {
            return parsed;
        }

        return null;
    }

    private static int? ReadInt(JsonElement element, string property)
    {
        if (!element.TryGetProperty(property, out var value))
        {
            return null;
        }

        if (value.ValueKind == JsonValueKind.Number)
        {
            if (value.TryGetInt32(out var num))
            {
                return num;
            }

            if (value.TryGetDouble(out var dbl) && dbl == Math.Truncate(dbl) && dbl is >= int.MinValue and <= int.MaxValue)
            {
                return (int)dbl;
            }
        }

        if (value.ValueKind == JsonValueKind.String
            && int.TryParse(value.GetString(), NumberStyles.Integer, CultureInfo.InvariantCulture, out var parsed))
        {
            return parsed;
        }

        return null;
    }

    private static bool TryPath(JsonElement root, ReadOnlySpan<string> path, out JsonElement leaf)
    {
        leaf = root;
        for (var i = 0; i < path.Length - 1; i++)
        {
            if (!leaf.TryGetProperty(path[i], out var next) || next.ValueKind != JsonValueKind.Object)
            {
                return false;
            }

            leaf = next;
        }

        return true;
    }

    private static double? ReadPathDouble(JsonElement root, params string[] path)
        => TryPath(root, path, out var parent) ? ReadDouble(parent, path[^1]) : null;

    private static int? ReadPathInt(JsonElement root, params string[] path)
        => TryPath(root, path, out var parent) ? ReadInt(parent, path[^1]) : null;

    private static DateTime EnsureUtc(DateTime value)
        => value.Kind == DateTimeKind.Utc
            ? value
            : value.Kind == DateTimeKind.Unspecified
                ? DateTime.SpecifyKind(value, DateTimeKind.Utc)
                : value.ToUniversalTime();

    private sealed record SummaryCacheEntry(
        GameEnrichmentResult? Entry,
        DateTime? FetchedUtc,
        DateTime? NegativeUntilUtc);
}
