// SPDX-License-Identifier: AGPL-3.0-or-later
// Ported from W-Live TV (owner-authored)

using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Net.Http;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging;

namespace Grainwave.Sports;

/// <summary>
/// Fetches league schedules from ESPN's public scoreboard API with bounded concurrency,
/// global rate budgeting, single-flight deduplication, bounded LRU caching,
/// per-league Retry-After backoff, and stale-if-error fallback.
/// </summary>
public class LeagueScheduleService : IDisposable
{
    private const string DefaultScoreboardBaseUrl = "https://site.api.espn.com";

    /// <summary>Maximum number of scoreboard day entries retained in the in-memory LRU cache.</summary>
    public const int MaxScoreboardCacheEntries = 400;

    /// <summary>Maximum number of priority requests (18 league/group pairs x 3 days: yesterday, today, tomorrow).</summary>
    public const int MaxPriorityRequests = 54;

    /// <summary>Total deadline across the synchronous priority window fetch.</summary>
    public static readonly TimeSpan DefaultPriorityDeadline = TimeSpan.FromSeconds(15);

    private static readonly TimeSpan TodayYesterdayTtl = TimeSpan.FromMinutes(10);
    private static readonly TimeSpan TomorrowTtl = TimeSpan.FromMinutes(30);
    private static readonly TimeSpan FurtherDayTtl = TimeSpan.FromHours(6);
    private static readonly TimeSpan NegativeCacheLifetime = TimeSpan.FromMinutes(2);
    private static readonly TimeZoneInfo EasternTimeZone = ResolveEasternTimeZone();

    private readonly ILogger<LeagueScheduleService> _logger;
    private readonly string _scoreboardBaseUrl;
    private readonly TimeProvider _timeProvider;
    private readonly Func<SportsOptions> _optionsProvider;
    private readonly EspnFetchCoordinator _coordinator;
    private readonly BoundedLruCache<string, ScoreboardCacheEntry> _cache = new(MaxScoreboardCacheEntries, StringComparer.Ordinal);
    private readonly ConcurrentDictionary<int, Task> _backgroundTasks = new();
    private readonly object _backfillGate = new();
    private readonly object _priorityBatchGate = new();
    private BackfillRun? _activeBackfill;
    private long _priorityBatchSequence;
    private int _nextBackgroundTaskId;
    private volatile bool _disposed;

    /// <summary>
    /// Initializes a new instance of the <see cref="LeagueScheduleService"/> class using the default
    /// ESPN base URL, the system clock and default <see cref="SportsOptions"/>.
    /// </summary>
    /// <param name="httpClientFactory">The HTTP client factory.</param>
    /// <param name="logger">The logger.</param>
    public LeagueScheduleService(
        IHttpClientFactory httpClientFactory,
        ILogger<LeagueScheduleService> logger)
        : this(httpClientFactory, logger, scoreboardBaseUrl: null, timeProvider: null, optionsProvider: null)
    {
    }

    /// <summary>
    /// Initializes a new instance of the <see cref="LeagueScheduleService"/> class.
    /// </summary>
    /// <param name="httpClientFactory">The HTTP client factory; the coordinator resolves the named <see cref="EspnHttpClient.Name"/> client.</param>
    /// <param name="logger">The logger.</param>
    /// <param name="scoreboardBaseUrl">
    /// Override for ESPN's base URL, used by tests to point at an unroutable
    /// host. Leave <see langword="null"/> for the real API.
    /// </param>
    /// <param name="timeProvider">Optional injectable clock and timer provider (defaults to <see cref="TimeProvider.System"/>).</param>
    /// <param name="optionsProvider">Optional options provider (defaults to a fresh <see cref="SportsOptions"/>).</param>
    public LeagueScheduleService(
        IHttpClientFactory httpClientFactory,
        ILogger<LeagueScheduleService> logger,
        string? scoreboardBaseUrl = null,
        TimeProvider? timeProvider = null,
        Func<SportsOptions>? optionsProvider = null)
    {
        ArgumentNullException.ThrowIfNull(httpClientFactory);
        ArgumentNullException.ThrowIfNull(logger);

        _logger = logger;
        _scoreboardBaseUrl = (string.IsNullOrWhiteSpace(scoreboardBaseUrl) ? DefaultScoreboardBaseUrl : scoreboardBaseUrl)
            .TrimEnd('/');
        _timeProvider = timeProvider ?? TimeProvider.System;
        _optionsProvider = optionsProvider ?? (() => new SportsOptions());
        _coordinator = new EspnFetchCoordinator(httpClientFactory, logger, _timeProvider, _optionsProvider);
    }

    /// <summary>
    /// Raised incrementally when late priority requests or background backfill requests complete
    /// with usable schedule data (fresh, empty, or stale fallback).
    /// </summary>
    public event Action<IReadOnlyList<EspnDayResult>>? OnDaysRefreshed;

    /// <summary>
    /// Raised after coordinator health transitions from degraded back to healthy (for example,
    /// when all pending requests in a timed-out priority batch complete cleanly).
    /// Never invoked under internal locks.
    /// </summary>
    public event Action<EspnHealthSnapshot>? OnHealthChanged;

    /// <summary>
    /// Gets the current number of entries stored in the bounded scoreboard LRU cache.
    /// </summary>
    public int CacheEntryCount => _cache.Count;

    /// <summary>
    /// Gets a snapshot of ESPN enrichment health, timestamps, and active league suspensions.
    /// </summary>
    /// <returns>The current <see cref="EspnHealthSnapshot"/>.</returns>
    public EspnHealthSnapshot GetHealth() => _coordinator.GetHealth();

    /// <summary>
    /// Fetches the synchronous priority ESPN window (yesterday, today, tomorrow in US Eastern time;
    /// at most <see cref="MaxPriorityRequests"/> requests) bounded by a total deadline across all priority
    /// requests started. If the deadline expires, returns immediately with cached/stale or
    /// <see cref="EspnFetchStatus.Missing"/> results while outstanding requests keep running and report
    /// completions via <see cref="OnDaysRefreshed"/>.
    /// </summary>
    /// <param name="leagues">Optional league subset; defaults to <see cref="Leagues.All"/>.</param>
    /// <param name="scheduleDays">Optional schedule day count (1..7); kept for caller symmetry (priority always covers yesterday..tomorrow ET for v1 compatibility).</param>
    /// <param name="priorityDeadline">Optional total priority deadline; defaults to <see cref="DefaultPriorityDeadline"/> (15 s).</param>
    /// <param name="cancellationToken">Build/shutdown cancellation token.</param>
    /// <returns>The priority window result and health snapshot.</returns>
    public async Task<EspnWindowResult> FetchPriorityWindowAsync(
        IReadOnlyList<League>? leagues = null,
        int? scheduleDays = null,
        TimeSpan? priorityDeadline = null,
        CancellationToken cancellationToken = default)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        cancellationToken.ThrowIfCancellationRequested();

        _ = scheduleDays;
        var batchId = Interlocked.Increment(ref _priorityBatchSequence);
        var targetLeagues = leagues ?? Leagues.All;
        var easternToday = GetEasternToday();

        // Priority always covers yesterday, today, and tomorrow ET within the 54-request budget
        // so v1 GameIndex (-6h..+24h) retains tomorrow coverage even when v2 ScheduleDays == 1.
        var priorityDates = new[]
        {
            easternToday.AddDays(-1),
            easternToday,
            easternToday.AddDays(1),
        };

        var keys = ExpandKeys(targetLeagues, priorityDates);
        if (keys.Count > MaxPriorityRequests)
        {
            keys = keys.Take(MaxPriorityRequests).ToList();
        }

        if (keys.Count == 0)
        {
            lock (_priorityBatchGate)
            {
                if (!_disposed
                    && !cancellationToken.IsCancellationRequested
                    && Volatile.Read(ref _priorityBatchSequence) == batchId)
                {
                    _coordinator.SetPriorityDegraded(false);
                }
            }

            return new EspnWindowResult(Array.Empty<EspnDayResult>(), false, GetHealth());
        }

        var effectiveDeadline = priorityDeadline ?? DefaultPriorityDeadline;
        using var deadlineCts = new CancellationTokenSource(effectiveDeadline, _timeProvider);
        using var waitCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, deadlineCts.Token);

        var tasks = new List<Task<EspnDayResult>>(keys.Count);
        foreach (var (league, group, date) in keys)
        {
            tasks.Add(FetchDayInternalAsync(
                league,
                group,
                date,
                forceFresh: false,
                priority: EspnRequestPriority.Interactive,
                cancellationToken));
        }

        var timedOut = false;
        try
        {
            await Task.WhenAll(tasks).WaitAsync(waitCts.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested && deadlineCts.IsCancellationRequested)
        {
            timedOut = true;
        }

        var results = new EspnDayResult[keys.Count];
        var pendingTasks = new List<Task<EspnDayResult>>();
        var anyDegraded = false;
        var anyCompletedDegraded = false;

        for (var i = 0; i < keys.Count; i++)
        {
            var task = tasks[i];
            if (task.IsCompletedSuccessfully)
            {
                var res = task.Result;
                results[i] = res;
                if (IsDegradedResult(res))
                {
                    anyDegraded = true;
                    anyCompletedDegraded = true;
                }
            }
            else
            {
                var (league, group, date) = keys[i];
                results[i] = BuildPendingTimeoutFallback(league, group, date);
                anyDegraded = true;
                pendingTasks.Add(task);
            }
        }

        lock (_priorityBatchGate)
        {
            if (!_disposed
                && !cancellationToken.IsCancellationRequested
                && Volatile.Read(ref _priorityBatchSequence) == batchId)
            {
                _coordinator.SetPriorityDegraded(anyDegraded);
            }
        }

        if (pendingTasks.Count > 0 && !_disposed && !cancellationToken.IsCancellationRequested)
        {
            ObserveLatePriorityTasks(pendingTasks, anyCompletedDegraded, batchId, cancellationToken);
        }

        return new EspnWindowResult(results, timedOut, GetHealth());
    }

    /// <summary>
    /// Launches asynchronous backfill of schedule days beyond the priority window (day+2..day+ScheduleDays-1),
    /// canceling any prior backfill run and reporting completed days incrementally via <see cref="OnDaysRefreshed"/>.
    /// </summary>
    /// <param name="leagues">Optional league subset; defaults to <see cref="Leagues.All"/>.</param>
    /// <param name="scheduleDays">Optional schedule day count (1..7); defaults to <see cref="SportsOptions.ScheduleDays"/>.</param>
    /// <param name="cancellationToken">Optional cancellation token.</param>
    public void StartBackfill(
        IReadOnlyList<League>? leagues = null,
        int? scheduleDays = null,
        CancellationToken cancellationToken = default)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        _ = TrackBackgroundTask(RunBackfillAsync(leagues, scheduleDays, cancellationToken));
    }

    /// <summary>
    /// Runs backfill for days beyond the priority window (day+2..day+ScheduleDays-1) through the global
    /// rate budget, raising <see cref="OnDaysRefreshed"/> incrementally as each day completes.
    /// </summary>
    /// <param name="leagues">Optional league subset; defaults to <see cref="Leagues.All"/>.</param>
    /// <param name="scheduleDays">Optional schedule day count (1..7); defaults to <see cref="SportsOptions.ScheduleDays"/>.</param>
    /// <param name="cancellationToken">Optional cancellation token.</param>
    /// <returns>The backfill day results completed before cancellation.</returns>
    public async Task<IReadOnlyList<EspnDayResult>> RunBackfillAsync(
        IReadOnlyList<League>? leagues = null,
        int? scheduleDays = null,
        CancellationToken cancellationToken = default)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);

        BackfillRun run;
        BackfillRun? prior;
        lock (_backfillGate)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);

            prior = _activeBackfill;
            run = new BackfillRun(_coordinator.ShutdownToken, cancellationToken);
            _activeBackfill = run;
        }

        try
        {
            if (prior is not null)
            {
                try
                {
                    prior.Cancel();
                }
                finally
                {
                    prior.Release();
                }
            }

            var token = run.Token;
            if (token.IsCancellationRequested)
            {
                return Array.Empty<EspnDayResult>();
            }

            var options = _optionsProvider();
            if (!options.EnableEspnEnrichment)
            {
                return Array.Empty<EspnDayResult>();
            }

            var effectiveDays = Math.Clamp(
                scheduleDays ?? options.ScheduleDays,
                SportsOptions.MinScheduleDays,
                SportsOptions.MaxScheduleDays);

            if (effectiveDays <= 2)
            {
                return Array.Empty<EspnDayResult>();
            }

            var targetLeagues = leagues ?? Leagues.All;
            var easternToday = GetEasternToday();
            var backfillDates = new List<DateOnly>();
            for (var offset = 2; offset < effectiveDays; offset++)
            {
                backfillDates.Add(easternToday.AddDays(offset));
            }

            // Order by date ascending so nearer days populate the catalog first,
            // and run sequentially through the Low/Backfill bucket priority so interactive traffic is never starved.
            var results = new List<EspnDayResult>();
            foreach (var date in backfillDates)
            {
                foreach (var league in targetLeagues)
                {
                    var groups = league.ScoreboardGroups.Count > 0 ? league.ScoreboardGroups : new[] { string.Empty };
                    foreach (var group in groups)
                    {
                        if (token.IsCancellationRequested)
                        {
                            return results;
                        }

                        try
                        {
                            var res = await FetchDayInternalAsync(
                                league,
                                group,
                                date,
                                forceFresh: false,
                                priority: EspnRequestPriority.Backfill,
                                token).ConfigureAwait(false);

                            results.Add(res);
                            if (res.Status is EspnFetchStatus.Ok or EspnFetchStatus.OkEmpty or EspnFetchStatus.Stale)
                            {
                                SafeInvokeDaysRefreshed(new[] { res });
                            }
                        }
                        catch (OperationCanceledException) when (token.IsCancellationRequested)
                        {
                            return results;
                        }
                    }
                }
            }

            return results;
        }
        finally
        {
            var ownsSlotRef = false;
            lock (_backfillGate)
            {
                if (ReferenceEquals(_activeBackfill, run))
                {
                    _activeBackfill = null;
                    ownsSlotRef = true;
                }
            }

            run.Release();
            if (ownsSlotRef)
            {
                run.Release();
            }
        }
    }

    /// <summary>
    /// Fetches a single league's scoreboard(s) for an Eastern calendar date, optionally bypassing fresh TTL
    /// (used by Task 8 live score refresh while still honouring single-flight, rate budget, and Retry-After).
    /// </summary>
    /// <param name="league">The target league.</param>
    /// <param name="date">The US Eastern calendar date.</param>
    /// <param name="forceFresh">When <see langword="true"/>, bypasses cached TTL (still respects Retry-After suspension and config disable).</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <returns>One result per scoreboard group configured on <paramref name="league"/>.</returns>
    public async Task<IReadOnlyList<EspnDayResult>> FetchLeagueDayAsync(
        League league,
        DateOnly date,
        bool forceFresh = false,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(league);
        ObjectDisposedException.ThrowIf(_disposed, this);

        var groups = league.ScoreboardGroups.Count > 0 ? league.ScoreboardGroups : new[] { string.Empty };
        var tasks = new List<Task<EspnDayResult>>(groups.Count);
        foreach (var group in groups)
        {
            tasks.Add(FetchDayInternalAsync(
                league,
                group,
                date,
                forceFresh,
                EspnRequestPriority.Interactive,
                cancellationToken));
        }

        return await Task.WhenAll(tasks).ConfigureAwait(false);
    }

    /// <summary>
    /// Runs an asynchronous operation under single-flight deduplication for <paramref name="key"/>.
    /// Independently canceled callers exit immediately without canceling shared work while other callers
    /// remain; if all callers cancel (unless <paramref name="keepRunningOnCallerCancel"/> is set), the
    /// shared token cancels immediately.
    /// </summary>
    /// <typeparam name="T">Result type.</typeparam>
    /// <param name="key">Unique single-flight deduplication key.</param>
    /// <param name="action">Work factory receiving the shared cancellation token.</param>
    /// <param name="cancellationToken">Caller cancellation token.</param>
    /// <param name="keepRunningOnCallerCancel">Keep shared work running even if all callers cancel.</param>
    /// <returns>The operation result.</returns>
    public Task<T> RunSingleFlightAsync<T>(
        string key,
        Func<CancellationToken, Task<T>> action,
        CancellationToken cancellationToken,
        bool keepRunningOnCallerCancel = false)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(key);
        ArgumentNullException.ThrowIfNull(action);
        ObjectDisposedException.ThrowIf(_disposed, this);
        return _coordinator.RunSingleFlightAsync(key, action, cancellationToken, keepRunningOnCallerCancel);
    }

    /// <summary>
    /// Executes a GET request against ESPN through the shared global 60/min token bucket,
    /// 8-way concurrency semaphore, per-league Retry-After suspension check, and 6-second
    /// post-acquisition transport timeout (used by Task 9 summary enrichment).
    /// </summary>
    /// <param name="leagueId">The league id for disable/suspension enforcement.</param>
    /// <param name="relativeOrAbsoluteUrl">Absolute ESPN URL or path relative to <c>scoreboardBaseUrl</c>.</param>
    /// <param name="cancellationToken">Overall caller cancellation token (cancels bucket/semaphore waits as well as HTTP).</param>
    /// <param name="priority">Budget queue priority.</param>
    /// <returns>The raw transport response.</returns>
    public async Task<EspnRawResponse> SendBudgetedGetAsync(
        string leagueId,
        string relativeOrAbsoluteUrl,
        CancellationToken cancellationToken,
        EspnRequestPriority priority = EspnRequestPriority.Interactive)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(relativeOrAbsoluteUrl);
        ObjectDisposedException.ThrowIf(_disposed, this);

        var url = relativeOrAbsoluteUrl.StartsWith("http://", StringComparison.OrdinalIgnoreCase)
            || relativeOrAbsoluteUrl.StartsWith("https://", StringComparison.OrdinalIgnoreCase)
            ? relativeOrAbsoluteUrl
            : $"{_scoreboardBaseUrl}/{relativeOrAbsoluteUrl.TrimStart('/')}";

        var response = await _coordinator.SendBudgetedGetAsync(leagueId, url, cancellationToken, priority).ConfigureAwait(false);
        if (response.IsSuccess && response.FetchedUtc.HasValue)
        {
            _coordinator.RecordSuccess(response.FetchedUtc.Value);
        }

        return response;
    }

    /// <summary>
    /// Records an ESPN transport/parse success timestamp for health reporting (for callers validating responses externally).
    /// </summary>
    /// <param name="utcNow">UTC timestamp of success.</param>
    public void RecordHealthSuccess(DateTime utcNow) => _coordinator.RecordSuccess(utcNow);

    /// <summary>
    /// Records an ESPN transport/parse error timestamp for health reporting (for callers validating responses externally).
    /// </summary>
    /// <param name="utcNow">UTC timestamp of failure.</param>
    public void RecordHealthError(DateTime utcNow) => _coordinator.RecordError(utcNow);

    /// <summary>
    /// Gets the games of the given leagues scheduled between two times.
    /// </summary>
    /// <param name="leagues">The leagues.</param>
    /// <param name="fromUtc">Start of the window.</param>
    /// <param name="toUtc">End of the window.</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <param name="failIfAnyMissing">
    /// When <see langword="true"/> (the apply pass), returns <see langword="null"/>
    /// if any league or day could not be fetched and none of it is cached, so
    /// callers can skip instead of applying an empty schedule. When
    /// <see langword="false"/> (the game index), returns the leagues that were
    /// fetched plus each failing league's cached copy.
    /// </param>
    /// <returns>
    /// The games; <see langword="null"/> only when <paramref name="failIfAnyMissing"/>
    /// is set and part of the schedule is unavailable.
    /// </returns>
    public async Task<IReadOnlyList<ScheduledGame>?> GetGamesAsync(
        IReadOnlyList<League> leagues,
        DateTime fromUtc,
        DateTime toUtc,
        CancellationToken cancellationToken,
        bool failIfAnyMissing = true)
    {
        ArgumentNullException.ThrowIfNull(leagues);
        ObjectDisposedException.ThrowIf(_disposed, this);

        if (leagues.Count == 0 || toUtc < fromUtc)
        {
            return Array.Empty<ScheduledGame>();
        }

        // ESPN's scoreboard dates are US Eastern days; subtracting 5h from fromUtc covers early-AM ET
        // games filed under the prior Eastern day without over-fetching extra days.
        var fromEtDate = DateOnly.FromDateTime(ToEasternDateTime(fromUtc).AddHours(-5));
        var toEtDate = DateOnly.FromDateTime(ToEasternDateTime(toUtc));
        if (toEtDate < fromEtDate)
        {
            toEtDate = fromEtDate;
        }

        var days = new List<DateOnly>();
        for (var day = fromEtDate; day <= toEtDate; day = day.AddDays(1))
        {
            days.Add(day);
        }

        var results = new LeagueFetch[leagues.Count];
        var tasks = new List<Task>(leagues.Count);
        for (var i = 0; i < leagues.Count; i++)
        {
            tasks.Add(FetchLeagueAsync(i, leagues[i], days, fromUtc, toUtc, results, cancellationToken));
        }

        await Task.WhenAll(tasks).ConfigureAwait(false);

        if (failIfAnyMissing && results.Any(r => r.Missing))
        {
            return null;
        }

        return results
            .SelectMany(r => r.Games ?? Array.Empty<ScheduledGame>())
            .OrderBy(g => g.StartUtc)
            .ThenBy(g => g.LeagueId, StringComparer.Ordinal)
            .ToList();
    }

    /// <summary>
    /// Parses an ESPN scoreboard payload into scheduled games. Public so tests
    /// can feed committed scoreboard fixtures without any network access.
    /// </summary>
    /// <param name="league">The league the payload belongs to.</param>
    /// <param name="json">The scoreboard bytes, gzip-compressed or plain.</param>
    /// <returns>The games found.</returns>
    public static IReadOnlyList<ScheduledGame> ParseScoreboard(League league, byte[] json)
    {
        ArgumentNullException.ThrowIfNull(league);
        ArgumentNullException.ThrowIfNull(json);
        TryParseScoreboard(league, EspnFetchCoordinator.Decompress(json), out var games);
        return games;
    }

    /// <summary>
    /// Awaits all currently tracked background late-priority and backfill tasks.
    /// </summary>
    /// <returns>A task completing when active background tasks finish.</returns>
    public async Task WaitForBackgroundTasksAsync()
    {
        var snapshot = _backgroundTasks.Values.ToArray();
        if (snapshot.Length > 0)
        {
            await Task.WhenAll(snapshot).ConfigureAwait(false);
        }
    }

    private async Task FetchLeagueAsync(
        int index,
        League league,
        IReadOnlyList<DateOnly> days,
        DateTime fromUtc,
        DateTime toUtc,
        LeagueFetch[] results,
        CancellationToken cancellationToken)
    {
        var groups = league.ScoreboardGroups.Count > 0 ? league.ScoreboardGroups : new[] { string.Empty };
        var dayTasks = new List<Task<EspnDayResult>>(groups.Count * days.Count);
        foreach (var group in groups)
        {
            foreach (var day in days)
            {
                dayTasks.Add(FetchDayInternalAsync(
                    league,
                    group,
                    day,
                    forceFresh: false,
                    priority: EspnRequestPriority.Interactive,
                    cancellationToken));
            }
        }

        var dayResults = await Task.WhenAll(dayTasks).ConfigureAwait(false);

        var games = new List<ScheduledGame>();
        var failures = new List<string>();
        var missing = false;
        foreach (var dayResult in dayResults)
        {
            if (dayResult.Games is null)
            {
                missing = true;
            }
            else
            {
                games.AddRange(dayResult.Games.Where(g => g.StartUtc >= fromUtc && g.StartUtc <= toUtc));
            }

            if (dayResult.Status == EspnFetchStatus.Stale)
            {
                failures.Add($"{dayResult.Date:yyyyMMdd}: {dayResult.FailureDetail ?? dayResult.MissingReason.ToString()} (using the cached copy)");
            }
            else if (dayResult.Status == EspnFetchStatus.Missing)
            {
                failures.Add($"{dayResult.Date:yyyyMMdd}: {dayResult.FailureDetail ?? dayResult.MissingReason.ToString()}");
            }
        }

        // One warning per league, however many of its days failed.
        if (failures.Count > 0)
        {
            _logger.LogWarning(
                "Could not fetch part of the {League} schedule; {Failed} day(s) unavailable: {Failures}",
                league.Name,
                failures.Count,
                string.Join("; ", failures));
        }

        results[index] = new LeagueFetch(games, missing);
    }

    private async Task<EspnDayResult> FetchDayInternalAsync(
        League league,
        string group,
        DateOnly date,
        bool forceFresh,
        EspnRequestPriority priority,
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();

        if (!_coordinator.IsEnabledForLeague(league.Id, out _))
        {
            return new EspnDayResult(league, group, date, EspnFetchStatus.Missing, null, null, EspnMissingReason.Disabled, "Disabled");
        }

        var key = BuildCacheKey(league.Id, group, date);
        if (TryServeCachedOrGuarded(league, group, date, key, forceFresh, out var immediate))
        {
            return immediate;
        }

        var singleFlightKey = $"scoreboard|{key}";
        return await _coordinator.RunSingleFlightAsync(
            singleFlightKey,
            async sharedCt =>
            {
                if (!_coordinator.IsEnabledForLeague(league.Id, out _))
                {
                    return new EspnDayResult(league, group, date, EspnFetchStatus.Missing, null, null, EspnMissingReason.Disabled, "Disabled");
                }

                if (TryServeCachedOrGuarded(league, group, date, key, forceFresh, out var cachedInFlight))
                {
                    return cachedInFlight;
                }

                var dateStr = date.ToString("yyyyMMdd", CultureInfo.InvariantCulture);
                var url = string.Format(
                    CultureInfo.InvariantCulture,
                    "{0}/apis/site/v2/sports/{1}/scoreboard?dates={2}&limit=500{3}&enable=odds",
                    _scoreboardBaseUrl,
                    league.SportPath,
                    dateStr,
                    group.Length > 0 ? "&groups=" + group : string.Empty);

                var raw = await _coordinator.SendBudgetedGetAsync(league.Id, url, sharedCt, priority).ConfigureAwait(false);
                if (!raw.IsSuccess)
                {
                    if (raw.FailureReason is not EspnMissingReason.Suspended
                        and not EspnMissingReason.Disabled
                        and not EspnMissingReason.Canceled)
                    {
                        RecordNegativeCache(key, _timeProvider.GetUtcNow().UtcDateTime);
                    }

                    return BuildFallbackResult(league, group, date, key, raw.FailureReason, raw.FailureDetail);
                }

                IReadOnlyList<ScheduledGame> games;
                bool validSchema;
                string? schemaDetail = null;
                try
                {
                    validSchema = TryParseScoreboard(league, raw.Body!, out games);
                    if (!validSchema)
                    {
                        schemaDetail = "InvalidScoreboardSchema";
                    }
                }
                catch (JsonException ex)
                {
                    validSchema = false;
                    games = Array.Empty<ScheduledGame>();
                    schemaDetail = ex.GetType().Name;
                }

                var nowUtc = raw.FetchedUtc ?? _timeProvider.GetUtcNow().UtcDateTime;
                if (!validSchema)
                {
                    _coordinator.RecordError(nowUtc);
                    RecordNegativeCache(key, nowUtc);
                    return BuildFallbackResult(league, group, date, key, EspnMissingReason.InvalidSchema, schemaDetail);
                }

                _coordinator.RecordSuccess(nowUtc);
                _cache.Set(key, new ScoreboardCacheEntry(games, nowUtc, NegativeUntilUtc: null));

                var status = games.Count > 0 ? EspnFetchStatus.Ok : EspnFetchStatus.OkEmpty;
                return new EspnDayResult(league, group, date, status, games, nowUtc);
            },
            cancellationToken,
            keepRunningOnCallerCancel: false).ConfigureAwait(false);
    }

    private bool TryServeCachedOrGuarded(
        League league,
        string group,
        DateOnly date,
        string key,
        bool forceFresh,
        out EspnDayResult result)
    {
        var nowUtc = _timeProvider.GetUtcNow().UtcDateTime;

        if (!forceFresh && _cache.TryGet(key, out var cached))
        {
            if (cached.Games is not null && cached.LastGoodUtc.HasValue)
            {
                var ttl = GetTtlForDate(date, nowUtc);
                if (nowUtc - cached.LastGoodUtc.Value < ttl)
                {
                    var status = cached.Games.Count > 0 ? EspnFetchStatus.Ok : EspnFetchStatus.OkEmpty;
                    result = new EspnDayResult(league, group, date, status, cached.Games, cached.LastGoodUtc.Value);
                    return true;
                }
            }

            if (cached.NegativeUntilUtc.HasValue && nowUtc < cached.NegativeUntilUtc.Value)
            {
                result = cached.Games is not null && cached.LastGoodUtc.HasValue
                    ? new EspnDayResult(league, group, date, EspnFetchStatus.Stale, cached.Games, cached.LastGoodUtc.Value, EspnMissingReason.NegativeCached, "NegativeCached")
                    : new EspnDayResult(league, group, date, EspnFetchStatus.Missing, null, null, EspnMissingReason.NegativeCached, "NegativeCached");
                return true;
            }
        }

        if (_coordinator.TryGetLeagueSuspension(league.Id, out _))
        {
            result = BuildFallbackResult(league, group, date, key, EspnMissingReason.Suspended, "LeagueSuspended");
            return true;
        }

        result = default!;
        return false;
    }

    private void RecordNegativeCache(string key, DateTime utcNow)
    {
        _cache.TryPeek(key, out var existing);
        _cache.Set(key, new ScoreboardCacheEntry(
            existing?.Games,
            existing?.LastGoodUtc,
            utcNow + NegativeCacheLifetime));
    }

    private EspnDayResult BuildFallbackResult(
        League league,
        string group,
        DateOnly date,
        string key,
        EspnMissingReason reason,
        string? detail)
    {
        if (_cache.TryGet(key, out var existing) && existing.Games is not null && existing.LastGoodUtc.HasValue)
        {
            return new EspnDayResult(
                league,
                group,
                date,
                EspnFetchStatus.Stale,
                existing.Games,
                existing.LastGoodUtc.Value,
                reason,
                detail);
        }

        return new EspnDayResult(
            league,
            group,
            date,
            EspnFetchStatus.Missing,
            Games: null,
            AsOfUtc: null,
            MissingReason: reason,
            FailureDetail: detail);
    }

    private EspnDayResult BuildPendingTimeoutFallback(League league, string group, DateOnly date)
    {
        var key = BuildCacheKey(league.Id, group, date);
        if (_cache.TryPeek(key, out var existing) && existing.Games is not null && existing.LastGoodUtc.HasValue)
        {
            return new EspnDayResult(
                league,
                group,
                date,
                EspnFetchStatus.Stale,
                existing.Games,
                existing.LastGoodUtc.Value,
                EspnMissingReason.DeadlineExceeded,
                "PriorityDeadlineExceeded");
        }

        return new EspnDayResult(
            league,
            group,
            date,
            EspnFetchStatus.Missing,
            Games: null,
            AsOfUtc: null,
            MissingReason: EspnMissingReason.DeadlineExceeded,
            FailureDetail: "PriorityDeadlineExceeded");
    }

    private void ObserveLatePriorityTasks(
        IReadOnlyList<Task<EspnDayResult>> pendingTasks,
        bool anyCompletedDegraded,
        long batchId,
        CancellationToken buildCancellationToken)
    {
        var batch = new LatePriorityBatchState(batchId, pendingTasks.Count, anyCompletedDegraded);
        var observers = new List<Task>(pendingTasks.Count);
        foreach (var pending in pendingTasks)
        {
            observers.Add(ObserveSingleLateTaskAsync(pending, batch, buildCancellationToken));
        }

        _ = TrackBackgroundTask(Task.WhenAll(observers));
    }

    private async Task ObserveSingleLateTaskAsync(
        Task<EspnDayResult> task,
        LatePriorityBatchState batch,
        CancellationToken buildCancellationToken)
    {
        EspnDayResult? result = null;
        bool degraded;
        try
        {
            result = await task.ConfigureAwait(false);
            degraded = IsDegradedResult(result);
        }
        catch (OperationCanceledException)
        {
            degraded = true;
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Unexpected error completing late ESPN priority scoreboard fetch");
            degraded = true;
        }

        if (_disposed
            || buildCancellationToken.IsCancellationRequested
            || Volatile.Read(ref _priorityBatchSequence) != batch.BatchId)
        {
            return;
        }

        bool isFinal;
        bool batchHealthy;
        lock (batch.Gate)
        {
            if (degraded)
            {
                batch.AnyDegraded = true;
            }

            batch.Remaining--;
            isFinal = batch.Remaining == 0;
            batchHealthy = !batch.AnyDegraded;
        }

        if (_disposed
            || buildCancellationToken.IsCancellationRequested
            || Volatile.Read(ref _priorityBatchSequence) != batch.BatchId)
        {
            return;
        }

        EspnHealthSnapshot? transitionedHealth = null;
        if (isFinal && batchHealthy)
        {
            // Clear priority degradation BEFORE emitting the final OnDaysRefreshed callback so
            // subscribers observe fresh health on the single final update (and OnHealthChanged if filtered).
            lock (_priorityBatchGate)
            {
                if (!_disposed
                    && !buildCancellationToken.IsCancellationRequested
                    && Volatile.Read(ref _priorityBatchSequence) == batch.BatchId)
                {
                    var health = _coordinator.GetHealth();
                    if (health.SuspendedLeagues.Count == 0
                        && (!health.LastErrorUtc.HasValue || (health.LastSuccessUtc.HasValue && health.LastSuccessUtc.Value >= health.LastErrorUtc.Value)))
                    {
                        var wasDegraded = health.IsDegraded;
                        _coordinator.SetPriorityDegraded(false);
                        var after = _coordinator.GetHealth();
                        if (wasDegraded && !after.IsDegraded)
                        {
                            transitionedHealth = after;
                        }
                    }
                }
            }
        }

        if (_disposed
            || buildCancellationToken.IsCancellationRequested
            || Volatile.Read(ref _priorityBatchSequence) != batch.BatchId)
        {
            return;
        }

        if (result is not null && result.Status is EspnFetchStatus.Ok or EspnFetchStatus.OkEmpty or EspnFetchStatus.Stale)
        {
            SafeInvokeDaysRefreshed(new[] { result });
        }

        if (transitionedHealth is not null
            && !_disposed
            && !buildCancellationToken.IsCancellationRequested
            && Volatile.Read(ref _priorityBatchSequence) == batch.BatchId)
        {
            SafeInvokeHealthChanged(transitionedHealth);
        }
    }

    private Task TrackBackgroundTask(Task task)
    {
        var id = Interlocked.Increment(ref _nextBackgroundTaskId);
        _backgroundTasks[id] = task;
        _ = task.ContinueWith(
            static (t, state) =>
            {
                var (dict, taskId) = ((ConcurrentDictionary<int, Task>, int))state!;
                dict.TryRemove(taskId, out _);
                _ = t.Exception;
            },
            (_backgroundTasks, id),
            CancellationToken.None,
            TaskContinuationOptions.ExecuteSynchronously,
            TaskScheduler.Default);
        return task;
    }

    private void SafeInvokeDaysRefreshed(IReadOnlyList<EspnDayResult> days)
    {
        try
        {
            OnDaysRefreshed?.Invoke(days);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Subscriber failed handling OnDaysRefreshed");
        }
    }

    private void SafeInvokeHealthChanged(EspnHealthSnapshot health)
    {
        try
        {
            OnHealthChanged?.Invoke(health);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Subscriber failed handling OnHealthChanged");
        }
    }

    private sealed class LatePriorityBatchState
    {
        public LatePriorityBatchState(long batchId, int remaining, bool anyDegraded)
        {
            BatchId = batchId;
            Remaining = remaining;
            AnyDegraded = anyDegraded;
        }

        public long BatchId { get; }

        public object Gate { get; } = new();

        public int Remaining { get; set; }

        public bool AnyDegraded { get; set; }
    }

    private DateOnly GetEasternToday()
        => DateOnly.FromDateTime(ToEasternDateTime(_timeProvider.GetUtcNow().UtcDateTime));

    private static DateTime ToEasternDateTime(DateTime utc)
    {
        var normalized = utc.Kind == DateTimeKind.Utc
            ? utc
            : DateTime.SpecifyKind(utc, DateTimeKind.Utc);
        return TimeZoneInfo.ConvertTimeFromUtc(normalized, EasternTimeZone);
    }

    private static TimeSpan GetTtlForDate(DateOnly targetDate, DateTime utcNow)
    {
        var easternToday = DateOnly.FromDateTime(ToEasternDateTime(utcNow));
        if (targetDate == easternToday || targetDate == easternToday.AddDays(-1))
        {
            return TodayYesterdayTtl;
        }

        if (targetDate == easternToday.AddDays(1))
        {
            return TomorrowTtl;
        }

        return FurtherDayTtl;
    }

    private static string BuildCacheKey(string leagueId, string group, DateOnly date)
        => $"{leagueId}|{group}|{date:yyyyMMdd}";

    private static List<(League League, string Group, DateOnly Date)> ExpandKeys(
        IReadOnlyList<League> leagues,
        IReadOnlyList<DateOnly> dates)
    {
        var keys = new List<(League, string, DateOnly)>(leagues.Count * dates.Count);
        foreach (var league in leagues)
        {
            var groups = league.ScoreboardGroups.Count > 0 ? league.ScoreboardGroups : new[] { string.Empty };
            foreach (var group in groups)
            {
                foreach (var date in dates)
                {
                    keys.Add((league, group, date));
                }
            }
        }

        return keys;
    }

    private static bool IsDegradedResult(EspnDayResult result)
        => (result.Status == EspnFetchStatus.Missing && result.MissingReason != EspnMissingReason.Disabled)
            || result.Status == EspnFetchStatus.Stale;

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

    internal static bool TryParseScoreboard(League league, byte[] json, out IReadOnlyList<ScheduledGame> games)
    {
        using var doc = JsonDocument.Parse(json);
        if (doc.RootElement.ValueKind != JsonValueKind.Object
            || !doc.RootElement.TryGetProperty("events", out var events)
            || events.ValueKind != JsonValueKind.Array)
        {
            games = Array.Empty<ScheduledGame>();
            return false;
        }

        games = ParseEvents(league, events);
        return true;
    }

    private static List<ScheduledGame> ParseEvents(League league, JsonElement events)
    {
        var games = new List<ScheduledGame>();
        foreach (var ev in events.EnumerateArray())
        {
            if (ev.ValueKind != JsonValueKind.Object
                || !ev.TryGetProperty("date", out var dateEl)
                || dateEl.ValueKind != JsonValueKind.String
                || !DateTime.TryParse(dateEl.GetString(), CultureInfo.InvariantCulture, DateTimeStyles.AdjustToUniversal | DateTimeStyles.AssumeUniversal, out var start)
                || !ev.TryGetProperty("competitions", out var competitions)
                || competitions.ValueKind != JsonValueKind.Array
                || competitions.GetArrayLength() == 0)
            {
                continue;
            }

            var competition = competitions[0];
            if (competition.ValueKind != JsonValueKind.Object
                || !competition.TryGetProperty("competitors", out var competitors)
                || competitors.ValueKind != JsonValueKind.Array
                || competitors.GetArrayLength() != 2)
            {
                continue;
            }

            IReadOnlyCollection<string>? home = null, away = null;
            ScheduledTeam? homeTeam = null, awayTeam = null;
            var validSides = true;
            foreach (var competitor in competitors.EnumerateArray())
            {
                if (competitor.ValueKind != JsonValueKind.Object
                    || !competitor.TryGetProperty("team", out var team)
                    || team.ValueKind != JsonValueKind.Object)
                {
                    validSides = false;
                    break;
                }

                var side = Text(competitor, "homeAway");
                var isHome = string.Equals(side, "home", StringComparison.OrdinalIgnoreCase);
                var isAway = string.Equals(side, "away", StringComparison.OrdinalIgnoreCase);
                if (!isHome && !isAway)
                {
                    validSides = false;
                    break;
                }

                var names = new[] { "location", "name", "displayName", "shortDisplayName", "abbreviation" }
                    .Select(p => team.TryGetProperty(p, out var v) && v.ValueKind == JsonValueKind.String ? GameMatcher.Normalize(v.GetString()) : string.Empty)
                    .Where(n => n.Length >= 2)
                    .ToHashSet(StringComparer.Ordinal);

                var teamInfo = ReadTeam(competitor, team);
                if (isHome)
                {
                    if (home is not null)
                    {
                        validSides = false;
                        break;
                    }

                    home = names;
                    homeTeam = teamInfo;
                }
                else
                {
                    if (away is not null)
                    {
                        validSides = false;
                        break;
                    }

                    away = names;
                    awayTeam = teamInfo;
                }
            }

            if (validSides && home is { Count: > 0 } && away is { Count: > 0 })
            {
                var label = Text(ev, "shortName") ?? Text(ev, "name");
                var eventId = Text(ev, "id");
                var (state, detail) = ReadStatus(ev, competition);
                var broadcasts = ReadBroadcasts(competition);
                var venue = ReadVenue(competition);
                var odds = ReadOdds(competition);
                games.Add(new ScheduledGame(
                    league.Id,
                    label ?? string.Empty,
                    start,
                    away,
                    home,
                    eventId,
                    awayTeam,
                    homeTeam,
                    state,
                    detail,
                    broadcasts,
                    venue,
                    odds));
            }
        }

        return games;
    }

    private static ScheduledTeam? ReadTeam(JsonElement competitor, JsonElement team)
    {
        var abbreviation = Text(team, "abbreviation") ?? string.Empty;
        var name = Text(team, "displayName")
            ?? Text(team, "shortDisplayName")
            ?? Text(team, "name")
            ?? Text(team, "location")
            ?? abbreviation;
        if (string.IsNullOrWhiteSpace(name))
        {
            return null;
        }

        var rawLogo = Text(team, "logo");
        var logo = ToBoundedLogoUrl(rawLogo);
        var logoLarge = ToBoundedLogoUrl(rawLogo, size: 160);
        var color = NormalizeTeamColor(Text(team, "color"));
        var altColor = NormalizeTeamColor(Text(team, "alternateColor"));
        var record = ReadTotalRecord(competitor);
        var score = ReadScore(competitor);
        bool? winner = competitor.TryGetProperty("winner", out var winnerEl)
            && (winnerEl.ValueKind == JsonValueKind.True || winnerEl.ValueKind == JsonValueKind.False)
            ? winnerEl.GetBoolean()
            : null;

        return new ScheduledTeam(
            Text(team, "id"),
            name,
            abbreviation,
            logo,
            record,
            score,
            winner,
            color,
            altColor,
            logoLarge,
            Text(team, "shortDisplayName"),
            ToDarkLogoUrl(rawLogo));
    }

    private static (string State, string? Detail) ReadStatus(JsonElement ev, JsonElement competition)
    {
        JsonElement status;
        if (!ev.TryGetProperty("status", out status) || status.ValueKind != JsonValueKind.Object)
        {
            if (!competition.TryGetProperty("status", out status) || status.ValueKind != JsonValueKind.Object)
            {
                return ("unknown", null);
            }
        }

        if (!status.TryGetProperty("type", out var statusType) || statusType.ValueKind != JsonValueKind.Object)
        {
            return ("unknown", null);
        }

        var detail = Text(statusType, "shortDetail");
        var typeName = Text(statusType, "name");
        if (!string.IsNullOrEmpty(typeName))
        {
            if (string.Equals(typeName, "STATUS_POSTPONED", StringComparison.OrdinalIgnoreCase))
            {
                return ("postponed", detail);
            }

            if (string.Equals(typeName, "STATUS_CANCELED", StringComparison.OrdinalIgnoreCase)
                || string.Equals(typeName, "STATUS_CANCELLED", StringComparison.OrdinalIgnoreCase))
            {
                return ("canceled", detail);
            }

            if (string.Equals(typeName, "STATUS_DELAYED", StringComparison.OrdinalIgnoreCase)
                || typeName.EndsWith("_DELAY", StringComparison.OrdinalIgnoreCase)
                || typeName.EndsWith("_DELAYED", StringComparison.OrdinalIgnoreCase))
            {
                return ("delayed", detail);
            }
        }

        var rawState = Text(statusType, "state")?.ToLowerInvariant();
        var state = rawState switch
        {
            "pre" or "in" or "post" or "postponed" or "canceled" or "delayed" => rawState,
            _ => "unknown",
        };
        return (state, detail);
    }

    private static string? NormalizeTeamColor(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw))
        {
            return null;
        }

        var trimmed = raw.Trim();
        if (trimmed.Length != 6)
        {
            return null;
        }

        foreach (var ch in trimmed)
        {
            if (!char.IsAsciiHexDigit(ch))
            {
                return null;
            }
        }

        return $"#{trimmed.ToLowerInvariant()}";
    }

    /// <summary>
    /// Rewrites an ESPN CDN logo URL to the resizing combiner at <paramref name="size"/> pixels square.
    /// Logos from other hosts are returned as they are.
    /// </summary>
    public static string? ToBoundedLogoUrl(string? rawLogo, int size = 64, int depth = 0)
    {
        if (depth > 2 || string.IsNullOrWhiteSpace(rawLogo))
        {
            return null;
        }

        var trimmed = rawLogo.Trim();
        if (!Uri.TryCreate(trimmed, UriKind.Absolute, out var uri)
            || !uri.Host.Equals("a.espncdn.com", StringComparison.OrdinalIgnoreCase))
        {
            return trimmed;
        }

        if (uri.Scheme != Uri.UriSchemeHttp && uri.Scheme != Uri.UriSchemeHttps)
        {
            return null;
        }

        string imgPath;
        if (uri.AbsolutePath.TrimEnd('/').Equals("/combiner/i", StringComparison.OrdinalIgnoreCase))
        {
            var rawImg = ParseImgQueryValue(uri.Query);
            if (string.IsNullOrEmpty(rawImg) || rawImg.StartsWith("//", StringComparison.Ordinal))
            {
                return null;
            }

            // Paths starting with '/' parse as file:// URIs on Unix with UriKind.Absolute.
            if (!rawImg.StartsWith('/')
                && Uri.TryCreate(rawImg, UriKind.Absolute, out var nestedUri))
            {
                if (nestedUri.Scheme != Uri.UriSchemeHttp && nestedUri.Scheme != Uri.UriSchemeHttps)
                {
                    return null;
                }

                if (nestedUri.Host.Equals("a.espncdn.com", StringComparison.OrdinalIgnoreCase))
                {
                    return ToBoundedLogoUrl(rawImg, size, depth + 1);
                }

                imgPath = Uri.EscapeDataString(rawImg);
            }
            else
            {
                var normalizedImg = rawImg.TrimStart('/');
                if (normalizedImg.Equals("combiner/i", StringComparison.OrdinalIgnoreCase)
                    || normalizedImg.StartsWith("combiner/i?", StringComparison.OrdinalIgnoreCase))
                {
                    return null;
                }

                imgPath = string.Join('/', rawImg.Split('/').Select(Uri.EscapeDataString));
            }
        }
        else
        {
            if (string.IsNullOrEmpty(uri.AbsolutePath) || uri.AbsolutePath == "/")
            {
                return null;
            }

            imgPath = uri.AbsolutePath;
        }

        return $"https://a.espncdn.com/combiner/i?img={imgPath}&w={size}&h={size}";
    }

    /// <summary>
    /// Derives the 160-pixel logo ESPN draws for dark backgrounds, or <see langword="null"/> when
    /// <paramref name="rawLogo"/> is not an ESPN CDN logo with a <c>/500/</c> path segment.
    /// ESPN lacks the dark variant of some teams, so the URL can answer 404.
    /// </summary>
    public static string? ToDarkLogoUrl(string? rawLogo)
        => ToBoundedLogoUrl(rawLogo, size: 160) is { } bounded
            && bounded.StartsWith("https://a.espncdn.com/combiner/i?img=/", StringComparison.Ordinal)
            && bounded.Contains("/500/", StringComparison.Ordinal)
            ? bounded.Replace("/500/", "/500-dark/", StringComparison.Ordinal)
            : null;

    private static string? ParseImgQueryValue(string? query)
    {
        if (string.IsNullOrEmpty(query))
        {
            return null;
        }

        foreach (var pair in query.TrimStart('?').Split('&', StringSplitOptions.RemoveEmptyEntries))
        {
            var separator = pair.IndexOf('=', StringComparison.Ordinal);
            if (separator <= 0
                || !string.Equals(Uri.UnescapeDataString(pair[..separator]), "img", StringComparison.Ordinal))
            {
                continue;
            }

            var value = Uri.UnescapeDataString(pair[(separator + 1)..].Replace("+", " ", StringComparison.Ordinal)).Trim();
            if (value.Length > 0)
            {
                return value;
            }
        }

        return null;
    }

    private static string? ReadTotalRecord(JsonElement competitor)
    {
        if (!competitor.TryGetProperty("records", out var records) || records.ValueKind != JsonValueKind.Array)
        {
            return null;
        }

        foreach (var rec in records.EnumerateArray())
        {
            if (rec.ValueKind != JsonValueKind.Object)
            {
                continue;
            }

            if (string.Equals(Text(rec, "type"), "total", StringComparison.OrdinalIgnoreCase))
            {
                var summary = Text(rec, "summary");
                if (summary is not null)
                {
                    return summary;
                }
            }
        }

        return null;
    }

    private static string? ReadScore(JsonElement competitor)
    {
        if (!competitor.TryGetProperty("score", out var scoreEl))
        {
            return null;
        }

        return scoreEl.ValueKind switch
        {
            JsonValueKind.String => string.IsNullOrWhiteSpace(scoreEl.GetString()) ? null : scoreEl.GetString()!.Trim(),
            JsonValueKind.Number => scoreEl.GetRawText(),
            _ => null,
        };
    }

    private static IReadOnlyList<ScheduledBroadcast> ReadBroadcasts(JsonElement competition)
    {
        if (!competition.TryGetProperty("broadcasts", out var broadcastsEl) || broadcastsEl.ValueKind != JsonValueKind.Array)
        {
            return Array.Empty<ScheduledBroadcast>();
        }

        var list = new List<ScheduledBroadcast>();
        foreach (var item in broadcastsEl.EnumerateArray())
        {
            if (item.ValueKind != JsonValueKind.Object
                || !item.TryGetProperty("names", out var namesEl)
                || namesEl.ValueKind != JsonValueKind.Array)
            {
                continue;
            }

            var names = new List<string>();
            foreach (var nameEl in namesEl.EnumerateArray())
            {
                if (nameEl.ValueKind == JsonValueKind.String && !string.IsNullOrWhiteSpace(nameEl.GetString()))
                {
                    names.Add(nameEl.GetString()!.Trim());
                }
            }

            if (names.Count > 0)
            {
                list.Add(new ScheduledBroadcast(Text(item, "market") ?? string.Empty, names));
            }
        }

        return list.Count > 0 ? list : Array.Empty<ScheduledBroadcast>();
    }

    private static ScheduledVenue? ReadVenue(JsonElement competition)
    {
        if (!competition.TryGetProperty("venue", out var venueEl) || venueEl.ValueKind != JsonValueKind.Object)
        {
            return null;
        }

        var name = Text(venueEl, "fullName");
        if (name is null)
        {
            return null;
        }

        string? city = null;
        if (venueEl.TryGetProperty("address", out var addrEl) && addrEl.ValueKind == JsonValueKind.Object)
        {
            city = Text(addrEl, "city");
        }

        return new ScheduledVenue(name, city);
    }

    private static ScheduledOdds? ReadOdds(JsonElement competition)
    {
        if (!competition.TryGetProperty("odds", out var oddsArr)
            || oddsArr.ValueKind != JsonValueKind.Array
            || oddsArr.GetArrayLength() == 0)
        {
            return null;
        }

        var oddsEl = oddsArr[0];
        if (oddsEl.ValueKind != JsonValueKind.Object)
        {
            return null;
        }

        string? provider = null;
        if (oddsEl.TryGetProperty("provider", out var providerEl) && providerEl.ValueKind == JsonValueKind.Object)
        {
            provider = Text(providerEl, "name") ?? Text(providerEl, "displayName");
        }

        if (provider is null)
        {
            return null;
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

        return new ScheduledOdds(provider, details, overUnder, spread, awayMoneyline, homeMoneyline);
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

    /// <inheritdoc />
    public void Dispose()
    {
        BackfillRun? prior;
        lock (_backfillGate)
        {
            if (_disposed)
            {
                return;
            }

            _disposed = true;
            prior = _activeBackfill;
            _activeBackfill = null;
        }

        if (prior is not null)
        {
            try
            {
                prior.Cancel();
            }
            finally
            {
                prior.Release();
            }
        }

        _coordinator.Dispose();
        GC.SuppressFinalize(this);
    }

    private sealed class BackfillRun
    {
        private readonly CancellationTokenSource _cts;
        private int _refCount = 2; // 1 for the owning RunBackfillAsync, 1 for the _activeBackfill slot

        public BackfillRun(CancellationToken shutdownToken, CancellationToken callerToken)
        {
            _cts = CancellationTokenSource.CreateLinkedTokenSource(shutdownToken, callerToken);
        }

        public CancellationToken Token => _cts.Token;

        public void Cancel() => _cts.Cancel();

        public void Release()
        {
            if (Interlocked.Decrement(ref _refCount) == 0)
            {
                _cts.Dispose();
            }
        }
    }

    private sealed record ScoreboardCacheEntry(
        IReadOnlyList<ScheduledGame>? Games,
        DateTime? LastGoodUtc,
        DateTime? NegativeUntilUtc);

    private readonly record struct LeagueFetch(IReadOnlyList<ScheduledGame>? Games, bool Missing);
}
