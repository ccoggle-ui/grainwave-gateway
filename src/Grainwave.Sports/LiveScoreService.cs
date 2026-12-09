using System;
// SPDX-License-Identifier: AGPL-3.0-or-later
// Ported from JellyLive (owner-authored, relicensed by the author).

using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace Grainwave.Sports;

/// <summary>
/// Minimal live score and status tuple for an active, imminent, or recently ended game.
/// </summary>
public sealed record LiveGameTuple(
    string Id,
    string State,
    string? Detail,
    string? AwayScore,
    string? HomeScore,
    bool? AwayWinner,
    bool? HomeWinner);

/// <summary>
/// Coherent point-in-time live state snapshot captured from <see cref="ScheduleCatalog"/>,
/// with a pre-computed weak ETag token derived from the live tuples.
/// </summary>
public sealed record LiveStateSnapshot(
    string Token,
    DateTime NowUtc,
    long CatalogGeneration,
    IReadOnlyList<LiveGameTuple> Games);

/// <summary>
/// Demand-driven 30-second live score refresher and snapshot provider for <c>/WLiveTv/Sports/Live</c>.
/// Refreshes only enabled ESPN leagues that have games in progress or starting/ending within 15 minutes
/// while a client has polled within the last 2 minutes, updating <see cref="ScheduleCatalog"/> in place
/// via <see cref="ScheduleCatalog.ApplyLiveScores"/> without triggering a <see cref="GameIndex"/> rebuild
/// or guide prewarm.
/// </summary>
/// <remarks>
/// Subtask 8.2 DI registration MUST share a single singleton instance across injection and hosting:
/// <c>serviceCollection.AddSingleton&lt;LiveScoreService&gt;();</c>
/// <c>serviceCollection.AddHostedService(sp =&gt; sp.GetRequiredService&lt;LiveScoreService&gt;());</c>
/// </remarks>
public sealed class LiveScoreService : IHostedService, IDisposable
{
    /// <summary>Interval between demand-driven ESPN scoreboard refresh ticks.</summary>
    public static readonly TimeSpan RefreshInterval = TimeSpan.FromSeconds(30);

    /// <summary>Duration after the last Live request before demand is considered inactive.</summary>
    public static readonly TimeSpan DemandTimeout = TimeSpan.FromMinutes(2);

    /// <summary>Pre-start and post-end window for live state inclusion and league refresh eligibility.</summary>
    public static readonly TimeSpan EligibilityWindow = TimeSpan.FromMinutes(15);

    private static readonly TimeSpan DelayedMaxDuration = TimeSpan.FromHours(4);
    private static readonly TimeSpan ObservedEndedRetention = TimeSpan.FromHours(1);
    private static readonly TimeZoneInfo EasternTimeZone = ResolveEasternTimeZone();
    private static readonly IReadOnlyDictionary<string, League> LeaguesById = Leagues.All.ToDictionary(
        l => l.Id,
        StringComparer.OrdinalIgnoreCase);

    private readonly ScheduleCatalog _scheduleCatalog;
    private readonly LeagueScheduleService _leagueSchedules;
    private readonly TimeProvider _timeProvider;
    private readonly Func<SportsOptions> _optionsProvider;
    private readonly ILogger<LiveScoreService>? _logger;
    private readonly object _gate = new();
    private readonly CancellationTokenSource _disposeCts = new();
    private readonly Dictionary<string, string> _lastStates = new(StringComparer.Ordinal);
    private readonly Dictionary<string, DateTime> _observedEndedUtc = new(StringComparer.Ordinal);

    private ITimer? _timer;
    private CancellationTokenSource? _runCts;
    private Task? _inFlightRefresh;
    private DateTime? _lastDemandUtc;
    private DateTime? _lastRefreshStartUtc;
    private DateTime? _lastRefreshCompletedUtc;
    private long _lastObservedGeneration;
    private int _activeRefreshCount = 1; // 1 for the service itself; released after _disposeCts.Cancel() in Dispose()
    private bool _started;
    private volatile bool _disposed;

    /// <summary>
    /// Initializes a new instance of the <see cref="LiveScoreService"/> class for DI.
    /// </summary>
    [ActivatorUtilitiesConstructor]
    public LiveScoreService(
        ScheduleCatalog scheduleCatalog,
        LeagueScheduleService leagueSchedules,
        ILogger<LiveScoreService> logger)
        : this(scheduleCatalog, leagueSchedules, logger, timeProvider: null, optionsProvider: null)
    {
    }

    /// <summary>
    /// Initializes a new instance of the <see cref="LiveScoreService"/> class with optional test overrides.
    /// </summary>
    public LiveScoreService(
        ScheduleCatalog scheduleCatalog,
        LeagueScheduleService leagueSchedules,
        ILogger<LiveScoreService>? logger = null,
        TimeProvider? timeProvider = null,
        Func<SportsOptions>? optionsProvider = null)
    {
        ArgumentNullException.ThrowIfNull(scheduleCatalog);
        ArgumentNullException.ThrowIfNull(leagueSchedules);

        _scheduleCatalog = scheduleCatalog;
        _leagueSchedules = leagueSchedules;
        _logger = logger;
        _timeProvider = timeProvider ?? TimeProvider.System;
        _optionsProvider = optionsProvider ?? (() => new SportsOptions());

        _scheduleCatalog.Updated += OnCatalogUpdated;

        if (_scheduleCatalog.Current is { } initialCatalog)
        {
            var nowUtc = EnsureUtc(_timeProvider.GetUtcNow().UtcDateTime);
            lock (_gate)
            {
                ObserveCatalogSnapshotLocked(initialCatalog, nowUtc);
            }
        }
    }

    /// <summary>Gets the UTC timestamp of the most recent Live demand signal, if any.</summary>
    public DateTime? LastDemandUtc
    {
        get
        {
            lock (_gate)
            {
                return _lastDemandUtc;
            }
        }
    }

    /// <summary>Gets the UTC timestamp when the most recent refresh pass started, if any.</summary>
    public DateTime? LastRefreshStartUtc
    {
        get
        {
            lock (_gate)
            {
                return _lastRefreshStartUtc;
            }
        }
    }

    /// <summary>Gets the UTC timestamp when the most recent refresh pass finished, if any.</summary>
    public DateTime? LastRefreshCompletedUtc
    {
        get
        {
            lock (_gate)
            {
                return _lastRefreshCompletedUtc;
            }
        }
    }

    /// <summary>Gets a value indicating whether live-score demand is currently active.</summary>
    public bool IsDemandActive => IsDemandActiveAt(EnsureUtc(_timeProvider.GetUtcNow().UtcDateTime));

    /// <summary>
    /// Returns whether demand is active at <paramref name="utcNow"/> (a request arrived less than 2 minutes ago).
    /// </summary>
    public bool IsDemandActiveAt(DateTime utcNow)
    {
        var normalized = EnsureUtc(utcNow);
        lock (_gate)
        {
            return IsDemandActiveLocked(normalized);
        }
    }

    /// <summary>
    /// Records a client Live demand signal at the current clock time.
    /// </summary>
    public void RecordDemand()
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        var nowUtc = EnsureUtc(_timeProvider.GetUtcNow().UtcDateTime);
        lock (_gate)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            RecordDemandLocked(nowUtc);
        }
    }

    /// <summary>
    /// Captures a coherent live-state snapshot from <see cref="ScheduleCatalog.Current"/>,
    /// optionally recording client demand, or returns <see langword="null"/> when the catalog is not yet built.
    /// </summary>
    /// <param name="recordDemand">When <see langword="true"/>, refreshes the 2-minute demand window.</param>
    /// <returns>The captured <see cref="LiveStateSnapshot"/>, or <see langword="null"/> before first catalog build.</returns>
    public LiveStateSnapshot? GetLiveState(bool recordDemand = true)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);

        var nowUtc = EnsureUtc(_timeProvider.GetUtcNow().UtcDateTime);
        var catalog = _scheduleCatalog.Current;

        List<LiveGameTuple>? tuples = null;
        if (catalog is null)
        {
            if (recordDemand)
            {
                lock (_gate)
                {
                    ObjectDisposedException.ThrowIf(_disposed, this);
                    RecordDemandLocked(nowUtc);
                }
            }

            return null;
        }

        lock (_gate)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            if (recordDemand)
            {
                RecordDemandLocked(nowUtc);
            }

            ObserveCatalogSnapshotLocked(catalog, nowUtc);
            tuples = BuildLiveTuplesLocked(catalog, nowUtc);
        }

        var token = ComputeLiveToken(tuples);
        return new LiveStateSnapshot(token, nowUtc, catalog.Generation, tuples);
    }

    /// <inheritdoc />
    public Task StartAsync(CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        Start();
        return Task.CompletedTask;
    }

    /// <summary>
    /// Starts the 30-second demand-driven live refresh timer. Calling twice is a no-op.
    /// </summary>
    public void Start()
    {
        lock (_gate)
        {
            if (_disposed || _started)
            {
                return;
            }

            _started = true;
            _runCts = CancellationTokenSource.CreateLinkedTokenSource(_disposeCts.Token);
            _timer = _timeProvider.CreateTimer(
                static state => ((LiveScoreService)state!).OnTimerTick(),
                this,
                RefreshInterval,
                RefreshInterval);
        }
    }

    /// <inheritdoc />
    public async Task StopAsync(CancellationToken cancellationToken)
    {
        ITimer? timer;
        CancellationTokenSource? runCts;
        Task? inFlight;

        lock (_gate)
        {
            _started = false;
            timer = _timer;
            _timer = null;
            runCts = _runCts;
            _runCts = null;
            inFlight = _inFlightRefresh;
        }

        timer?.Dispose();
        if (runCts is not null)
        {
            try
            {
                runCts.Cancel();
            }
            catch (ObjectDisposedException)
            {
            }
        }

        try
        {
            if (inFlight is not null)
            {
                await inFlight.WaitAsync(cancellationToken).ConfigureAwait(false);
            }
        }
        finally
        {
            if (runCts is not null)
            {
                runCts.Dispose();
            }
        }
    }

    /// <summary>
    /// Awaits any currently running background refresh pass (primarily for deterministic testing and shutdown).
    /// </summary>
    public Task WaitForPendingRefreshAsync()
    {
        Task? inFlight;
        lock (_gate)
        {
            inFlight = _inFlightRefresh;
        }

        return inFlight ?? Task.CompletedTask;
    }

    /// <inheritdoc />
    public void Dispose()
    {
        ITimer? timer;
        CancellationTokenSource? runCts;

        lock (_gate)
        {
            if (_disposed)
            {
                return;
            }

            _disposed = true;
            _started = false;
            timer = _timer;
            _timer = null;
            runCts = _runCts;
        }

        _scheduleCatalog.Updated -= OnCatalogUpdated;
        timer?.Dispose();
        if (runCts is not null)
        {
            try
            {
                runCts.Cancel();
            }
            catch (ObjectDisposedException)
            {
            }
        }

        _disposeCts.Cancel();

        var shouldDisposeCts = false;
        lock (_gate)
        {
            _activeRefreshCount--;
            if (_activeRefreshCount == 0)
            {
                _runCts = null;
                shouldDisposeCts = true;
            }
        }

        if (shouldDisposeCts)
        {
            runCts?.Dispose();
            _disposeCts.Dispose();
        }
    }

    private void OnCatalogUpdated()
    {
        var catalog = _scheduleCatalog.Current;
        if (catalog is null || _disposed)
        {
            return;
        }

        var nowUtc = EnsureUtc(_timeProvider.GetUtcNow().UtcDateTime);
        lock (_gate)
        {
            if (_disposed)
            {
                return;
            }

            ObserveCatalogSnapshotLocked(catalog, nowUtc);
        }
    }

    private void OnTimerTick()
    {
        _ = TryStartRefreshPass();
    }

    private Task? TryStartRefreshPass()
    {
        List<(League League, DateOnly EtDate)> targets;
        TaskCompletionSource completion;
        CancellationToken runToken;

        lock (_gate)
        {
            if (_disposed || !_started || _runCts is null)
            {
                return null;
            }

            if (_inFlightRefresh is not null && !_inFlightRefresh.IsCompleted)
            {
                return null;
            }

            var nowUtc = EnsureUtc(_timeProvider.GetUtcNow().UtcDateTime);
            if (!IsDemandActiveLocked(nowUtc))
            {
                return null;
            }

            if (_lastRefreshStartUtc.HasValue && nowUtc - _lastRefreshStartUtc.Value < RefreshInterval)
            {
                return null;
            }

            var catalog = _scheduleCatalog.Current;
            if (catalog is null)
            {
                return null;
            }

            var options = _optionsProvider();
            if (!options.EnableEspnEnrichment)
            {
                return null;
            }

            ObserveCatalogSnapshotLocked(catalog, nowUtc);
            targets = CollectRefreshTargetsLocked(catalog, options, nowUtc);
            if (targets.Count == 0)
            {
                return null;
            }

            _lastRefreshStartUtc = nowUtc;
            _activeRefreshCount++;
            runToken = _runCts.Token;
            completion = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            _inFlightRefresh = completion.Task;
        }

        return ExecuteRefreshPassAsync(targets, completion, runToken);
    }

    private async Task ExecuteRefreshPassAsync(
        List<(League League, DateOnly EtDate)> targets,
        TaskCompletionSource completion,
        CancellationToken runToken)
    {
        try
        {
            var tasks = new List<Task<IReadOnlyList<EspnDayResult>>>(targets.Count);
            foreach (var (league, etDate) in targets)
            {
                if (runToken.IsCancellationRequested)
                {
                    break;
                }

                tasks.Add(FetchTargetSafeAsync(league, etDate, runToken));
            }

            var batches = await Task.WhenAll(tasks).ConfigureAwait(false);
            if (runToken.IsCancellationRequested)
            {
                return;
            }

            foreach (var dayResults in batches)
            {
                foreach (var dayResult in dayResults)
                {
                    if (runToken.IsCancellationRequested)
                    {
                        return;
                    }

                    if (dayResult.Status == EspnFetchStatus.Ok
                        && dayResult.Games is { Count: > 0 }
                        && dayResult.AsOfUtc.HasValue)
                    {
                        _scheduleCatalog.ApplyLiveScores(dayResult.Games, dayResult.AsOfUtc.Value);
                    }
                }
            }

            var completedUtc = EnsureUtc(_timeProvider.GetUtcNow().UtcDateTime);
            lock (_gate)
            {
                if (!_disposed)
                {
                    _lastRefreshCompletedUtc = completedUtc;
                }
            }
        }
        catch (OperationCanceledException) when (runToken.IsCancellationRequested)
        {
        }
        catch (Exception ex)
        {
            _logger?.LogError(ex, "Unexpected error during LiveScoreService refresh pass");
        }
        finally
        {
            CancellationTokenSource? disposeRunCts = null;
            CancellationTokenSource? disposeRootCts = null;

            lock (_gate)
            {
                if (ReferenceEquals(_inFlightRefresh, completion.Task))
                {
                    _inFlightRefresh = null;
                }

                _activeRefreshCount--;
                if (_disposed && _activeRefreshCount == 0)
                {
                    disposeRunCts = _runCts;
                    _runCts = null;
                    disposeRootCts = _disposeCts;
                }
            }

            completion.TrySetResult();
            disposeRunCts?.Dispose();
            disposeRootCts?.Dispose();
        }
    }

    private async Task<IReadOnlyList<EspnDayResult>> FetchTargetSafeAsync(
        League league,
        DateOnly etDate,
        CancellationToken cancellationToken)
    {
        try
        {
            return await _leagueSchedules
                .FetchLeagueDayAsync(league, etDate, forceFresh: true, cancellationToken)
                .ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            return Array.Empty<EspnDayResult>();
        }
        catch (Exception ex)
        {
            _logger?.LogWarning(ex, "Failed live scoreboard refresh for {LeagueId} on {Date}", league.Id, etDate);
            return Array.Empty<EspnDayResult>();
        }
    }

    private void RecordDemandLocked(DateTime nowUtc)
    {
        if (!_lastDemandUtc.HasValue || nowUtc > _lastDemandUtc.Value)
        {
            _lastDemandUtc = nowUtc;
        }
    }

    private bool IsDemandActiveLocked(DateTime nowUtc)
        => _lastDemandUtc.HasValue && nowUtc - _lastDemandUtc.Value < DemandTimeout;

    private void ObserveCatalogSnapshotLocked(ScheduleCatalogSnapshot catalog, DateTime nowUtc)
    {
        if (_lastObservedGeneration == catalog.Generation)
        {
            return;
        }

        _lastObservedGeneration = catalog.Generation;

        foreach (var game in catalog.Games)
        {
            _lastStates.TryGetValue(game.Id, out var prevState);
            if (string.Equals(game.State, "post", StringComparison.Ordinal))
            {
                if (prevState is not null && !string.Equals(prevState, "post", StringComparison.Ordinal))
                {
                    _observedEndedUtc[game.Id] = nowUtc;
                }
            }
            else
            {
                _observedEndedUtc.Remove(game.Id);
            }

            _lastStates[game.Id] = game.State;
        }

        if (_lastStates.Count > catalog.GamesById.Count)
        {
            List<string>? staleStateKeys = null;
            foreach (var key in _lastStates.Keys)
            {
                if (!catalog.GamesById.ContainsKey(key))
                {
                    staleStateKeys ??= new List<string>();
                    staleStateKeys.Add(key);
                }
            }

            if (staleStateKeys is not null)
            {
                foreach (var key in staleStateKeys)
                {
                    _lastStates.Remove(key);
                }
            }
        }

        if (_observedEndedUtc.Count > 0)
        {
            List<string>? expiredEndedKeys = null;
            foreach (var kv in _observedEndedUtc)
            {
                if (!catalog.GamesById.ContainsKey(kv.Key) || nowUtc - kv.Value > ObservedEndedRetention)
                {
                    expiredEndedKeys ??= new List<string>();
                    expiredEndedKeys.Add(kv.Key);
                }
            }

            if (expiredEndedKeys is not null)
            {
                foreach (var key in expiredEndedKeys)
                {
                    _observedEndedUtc.Remove(key);
                }
            }
        }
    }

    private List<LiveGameTuple> BuildLiveTuplesLocked(ScheduleCatalogSnapshot catalog, DateTime nowUtc)
    {
        var tuples = new List<LiveGameTuple>();
        foreach (var game in catalog.Games)
        {
            if (!IsGameEligibleLocked(game, nowUtc))
            {
                continue;
            }

            tuples.Add(new LiveGameTuple(
                game.Id,
                game.State,
                game.Detail,
                game.Away?.Score,
                game.Home?.Score,
                game.Away?.Winner,
                game.Home?.Winner));
        }

        return tuples;
    }

    private List<(League League, DateOnly EtDate)> CollectRefreshTargetsLocked(
        ScheduleCatalogSnapshot catalog,
        SportsOptions options,
        DateTime nowUtc)
    {
        var targets = new List<(League League, DateOnly EtDate)>();
        var seen = new HashSet<(string LeagueId, DateOnly EtDate)>();

        foreach (var game in catalog.Games)
        {
            if (!game.Id.StartsWith("espn:", StringComparison.Ordinal)
                || string.Equals(game.Sport, "other", StringComparison.Ordinal)
                || !LeaguesById.TryGetValue(game.League, out var league)
                || IsLeagueDisabled(league.Id, options))
            {
                continue;
            }

            if (!IsGameEligibleLocked(game, nowUtc))
            {
                continue;
            }

            var etDate = DateOnly.FromDateTime(ToEasternDateTime(EnsureUtc(game.StartUtc)));
            if (seen.Add((league.Id, etDate)))
            {
                targets.Add((league, etDate));
            }
        }

        return targets;
    }

    private bool IsGameEligibleLocked(CatalogGame game, DateTime nowUtc)
    {
        var state = game.State;
        if (string.Equals(state, "in", StringComparison.Ordinal))
        {
            return true;
        }

        if (string.Equals(state, "postponed", StringComparison.Ordinal)
            || string.Equals(state, "canceled", StringComparison.Ordinal))
        {
            return false;
        }

        var startUtc = EnsureUtc(game.StartUtc);
        if (string.Equals(state, "delayed", StringComparison.Ordinal))
        {
            var effectiveEnd = game.EndUtc is { } endUtc
                ? EnsureUtc(endUtc)
                : startUtc.Add(DelayedMaxDuration);
            return nowUtc >= startUtc - EligibilityWindow
                && nowUtc <= effectiveEnd + EligibilityWindow;
        }

        if (string.Equals(state, "post", StringComparison.Ordinal))
        {
            if (_observedEndedUtc.TryGetValue(game.Id, out var observedEndedUtc))
            {
                return nowUtc >= observedEndedUtc && nowUtc - observedEndedUtc <= EligibilityWindow;
            }

            if (game.EndUtc is { } endUtc)
            {
                var normalizedEnd = EnsureUtc(endUtc);
                return normalizedEnd >= nowUtc - EligibilityWindow
                    && normalizedEnd <= nowUtc + EligibilityWindow;
            }

            return false;
        }

        // "pre" or "unknown": eligible starting within 15 min (with 15 min post-start grace for delayed status flip).
        return startUtc >= nowUtc - EligibilityWindow
            && startUtc <= nowUtc + EligibilityWindow;
    }

    private static bool IsLeagueDisabled(string leagueId, SportsOptions options)
        => options.EspnDisabledLeagues.Any(id => string.Equals(id, leagueId, StringComparison.OrdinalIgnoreCase));

    private static string ComputeLiveToken(IReadOnlyList<LiveGameTuple> games)
    {
        using var hasher = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        AppendHashPart(hasher, "live-v2");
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

        var hash = hasher.GetHashAndReset();
        return Convert.ToHexStringLower(hash)[..32];
    }

    private static void AppendHashPart(IncrementalHash hasher, string value)
    {
        var bytes = Encoding.UTF8.GetBytes(value);
        Span<byte> lenPrefix = stackalloc byte[4];
        BitConverter.TryWriteBytes(lenPrefix, bytes.Length);
        hasher.AppendData(lenPrefix);
        hasher.AppendData(bytes);
    }

    private static DateTime EnsureUtc(DateTime value)
        => value.Kind == DateTimeKind.Utc
            ? value
            : value.Kind == DateTimeKind.Unspecified
                ? DateTime.SpecifyKind(value, DateTimeKind.Utc)
                : value.ToUniversalTime();

    private static DateTime ToEasternDateTime(DateTime utc)
        => TimeZoneInfo.ConvertTimeFromUtc(EnsureUtc(utc), EasternTimeZone);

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
}
