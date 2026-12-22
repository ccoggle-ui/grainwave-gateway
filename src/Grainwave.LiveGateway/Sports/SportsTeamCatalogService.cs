// SPDX-License-Identifier: AGPL-3.0-or-later

using Grainwave.LiveGateway.Storage;
using Grainwave.Sports;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace Grainwave.LiveGateway.Sports;

/// <summary>
/// Provides the current ESPN sports team catalogue snapshot loaded from SQLite and refreshed
/// daily via the shared ESPN request budget.
/// </summary>
public interface ISportsTeamCatalogProvider
{
    /// <summary>Gets the current catalogue snapshot.</summary>
    SportsTeamCatalog Current { get; }

    /// <summary>Raised when the catalogue revision changes.</summary>
    event EventHandler? Changed;

    /// <summary>
    /// Completes once the catalogue has been read from SQLite at startup, before any ESPN refresh.
    /// </summary>
    Task Loaded { get; }
}

/// <summary>
/// SQLite-backed ESPN sports team catalogue provider for NFL, NBA, WNBA, NHL, MLB and MLS.
/// </summary>
public sealed class SportsTeamCatalogService : ISportsTeamCatalogProvider, IDisposable
{
    /// <summary>The league ids included in the team catalogue.</summary>
    public static readonly IReadOnlyList<string> CatalogLeagueIds =
        ["nfl", "nba", "wnba", "nhl", "mlb", "mls"];

    /// <summary>The resolved <see cref="League"/> definitions in <see cref="CatalogLeagueIds"/> order.</summary>
    public static readonly IReadOnlyList<League> CatalogLeagues = Leagues.Resolve(CatalogLeagueIds);

    /// <summary>How often the catalogue refreshes from ESPN.</summary>
    public static readonly TimeSpan RefreshInterval = TimeSpan.FromHours(24);

    private readonly ISportsTeamStore _store;
    private readonly LeagueScheduleService _scheduleService;
    private readonly SportsFixtureMode _fixtureMode;
    private readonly TimeProvider _timeProvider;
    private readonly ILogger<SportsTeamCatalogService> _logger;
    private readonly TaskCompletionSource _loadedTcs = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly SemaphoreSlim _refreshLock = new(1, 1);
    private readonly object _stateGate = new();
    private SportsTeamCatalog _current = SportsTeamCatalog.Empty;
    private Dictionary<string, DateTimeOffset> _leagueFetchedAt = new(StringComparer.Ordinal);
    private bool _disposed;

    public SportsTeamCatalogService(
        ISportsTeamStore store,
        LeagueScheduleService scheduleService,
        SportsFixtureMode fixtureMode,
        TimeProvider timeProvider,
        ILogger<SportsTeamCatalogService> logger)
    {
        ArgumentNullException.ThrowIfNull(store);
        ArgumentNullException.ThrowIfNull(scheduleService);
        ArgumentNullException.ThrowIfNull(fixtureMode);
        ArgumentNullException.ThrowIfNull(timeProvider);
        ArgumentNullException.ThrowIfNull(logger);

        _store = store;
        _scheduleService = scheduleService;
        _fixtureMode = fixtureMode;
        _timeProvider = timeProvider;
        _logger = logger;
    }

    /// <inheritdoc />
    public SportsTeamCatalog Current
    {
        get
        {
            lock (_stateGate)
            {
                return _current;
            }
        }
    }

    /// <inheritdoc />
    public event EventHandler? Changed;

    /// <inheritdoc />
    public Task Loaded => _loadedTcs.Task;

    /// <summary>Gets whether fixture mode is active for this service.</summary>
    public bool IsFixtureMode => _fixtureMode.Enabled;

    /// <summary>
    /// Loads the persisted catalogue from SQLite and marks <see cref="Loaded"/> complete.
    /// </summary>
    public async Task LoadFromStoreAsync(CancellationToken cancellationToken = default)
    {
        try
        {
            await _refreshLock.WaitAsync(cancellationToken).ConfigureAwait(false);
            try
            {
                await ReloadSnapshotFromStoreAsync(cancellationToken).ConfigureAwait(false);
            }
            finally
            {
                _refreshLock.Release();
            }
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            _loadedTcs.TrySetCanceled(cancellationToken);
            throw;
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Could not load sports team catalogue from SQLite at startup; starting empty");
        }
        finally
        {
            _loadedTcs.TrySetResult();
        }
    }

    /// <summary>
    /// Returns the catalogue leagues that are missing from SQLite or whose last fetch is older
    /// than <paramref name="maxAge"/>.
    /// </summary>
    public IReadOnlyList<League> GetStaleLeagues(DateTimeOffset nowUtc, TimeSpan maxAge)
    {
        Dictionary<string, DateTimeOffset> fetchedSnapshot;
        lock (_stateGate)
        {
            fetchedSnapshot = new Dictionary<string, DateTimeOffset>(_leagueFetchedAt, StringComparer.Ordinal);
        }

        var stale = new List<League>(CatalogLeagues.Count);
        foreach (var league in CatalogLeagues)
        {
            if (!fetchedSnapshot.TryGetValue(league.Id, out var fetchedAt)
                || nowUtc - fetchedAt > maxAge)
            {
                stale.Add(league);
            }
        }

        return stale;
    }

    /// <summary>
    /// Loads team fixtures from <see cref="SportsFixtureMode.Directory"/> without making any
    /// network requests, persisting changes to SQLite.
    /// </summary>
    public async Task LoadFromFixturesAsync(CancellationToken cancellationToken = default)
    {
        if (!_fixtureMode.Enabled || string.IsNullOrWhiteSpace(_fixtureMode.Directory))
        {
            return;
        }

        await _refreshLock.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            var anyChanged = false;
            var fetchedAt = _timeProvider.GetUtcNow();

            foreach (var league in CatalogLeagues)
            {
                cancellationToken.ThrowIfCancellationRequested();

                var bytes = SportsFixtureFiles.TryReadTeamsBytes(_fixtureMode.Directory, league.Id);
                if (bytes is null)
                {
                    _logger.LogWarning(
                        "Sports team fixture for {League} ({LeagueId}) was not found in {Directory}; keeping stored teams",
                        league.Name,
                        league.Id,
                        _fixtureMode.Directory);
                    continue;
                }

                if (!SportsTeamParser.TryParse(league.Id, bytes, out var teams) || teams.Count == 0)
                {
                    _logger.LogWarning(
                        "Sports team fixture for {League} ({LeagueId}) was invalid or empty; keeping stored teams",
                        league.Name,
                        league.Id);
                    continue;
                }

                var result = await _store
                    .ReplaceLeagueTeamsAsync(league.Id, ToStoredTeams(teams, fetchedAt), cancellationToken)
                    .ConfigureAwait(false);
                anyChanged |= result.Changed;
            }

            await ReloadSnapshotFromStoreAsync(cancellationToken, notifyOnlyIfChanged: anyChanged).ConfigureAwait(false);
        }
        finally
        {
            _refreshLock.Release();
        }
    }

    /// <summary>
    /// Refreshes the specified leagues from ESPN through <see cref="LeagueScheduleService.SendBudgetedGetAsync"/>.
    /// Failures keep that league's stored teams intact and log a warning.
    /// </summary>
    public async Task RefreshFromEspnAsync(
        IReadOnlyList<League> leagues,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(leagues);
        if (leagues.Count == 0)
        {
            return;
        }

        await _refreshLock.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            var anyChanged = false;
            var anyUpdated = false;

            foreach (var league in leagues)
            {
                cancellationToken.ThrowIfCancellationRequested();

                try
                {
                    var url = $"apis/site/v2/sports/{league.SportPath}/teams?limit=500";
                    var response = await _scheduleService
                        .SendBudgetedGetAsync(league.Id, url, cancellationToken, EspnRequestPriority.Backfill)
                        .ConfigureAwait(false);

                    if (!response.IsSuccess || response.Body is null)
                    {
                        _logger.LogWarning(
                            "Could not refresh {League} ({LeagueId}) teams from ESPN ({Reason}: {Detail}); keeping stored teams",
                            league.Name,
                            league.Id,
                            response.FailureReason,
                            response.FailureDetail ?? "no detail");
                        continue;
                    }

                    if (!SportsTeamParser.TryParse(league.Id, response.Body, out var teams) || teams.Count == 0)
                    {
                        _scheduleService.RecordHealthError(_timeProvider.GetUtcNow().UtcDateTime);
                        _logger.LogWarning(
                            "ESPN teams payload for {League} ({LeagueId}) was invalid or empty; keeping stored teams",
                            league.Name,
                            league.Id);
                        continue;
                    }

                    var fetchedAt = response.FetchedUtc.HasValue
                        ? new DateTimeOffset(DateTime.SpecifyKind(response.FetchedUtc.Value, DateTimeKind.Utc))
                        : _timeProvider.GetUtcNow();

                    var result = await _store
                        .ReplaceLeagueTeamsAsync(league.Id, ToStoredTeams(teams, fetchedAt), cancellationToken)
                        .ConfigureAwait(false);
                    anyUpdated = true;
                    anyChanged |= result.Changed;
                }
                catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
                {
                    throw;
                }
                catch (Exception ex)
                {
                    _logger.LogWarning(
                        ex,
                        "Failed to refresh {League} ({LeagueId}) teams from ESPN; keeping stored teams",
                        league.Name,
                        league.Id);
                }
            }

            if (anyChanged)
            {
                await ReloadSnapshotFromStoreAsync(cancellationToken).ConfigureAwait(false);
            }
            else if (anyUpdated)
            {
                await RefreshFetchedTimestampsOnlyAsync(cancellationToken).ConfigureAwait(false);
            }
        }
        finally
        {
            _refreshLock.Release();
        }
    }

    /// <inheritdoc />
    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        _refreshLock.Dispose();
    }

    private async Task ReloadSnapshotFromStoreAsync(
        CancellationToken cancellationToken,
        bool notifyOnlyIfChanged = true)
    {
        var stored = await _store.GetSportsTeamCatalogAsync(cancellationToken).ConfigureAwait(false);
        await MigrateFollowKeysAsync(cancellationToken).ConfigureAwait(false);
        var fetchedAt = BuildLeagueFetchedMap(stored.Teams);
        var catalog = new SportsTeamCatalog(
            stored.Revision,
            stored.Teams.Select(static t => new SportsTeam(
                t.League,
                t.EspnId,
                t.DisplayName,
                t.ShortDisplayName,
                t.Abbreviation,
                t.Location,
                t.Nickname,
                t.Color,
                t.AltColor,
                t.Logo)).ToList());

        EventHandler? handler = null;
        lock (_stateGate)
        {
            _leagueFetchedAt = fetchedAt;
            var revisionChanged = _current.Revision != catalog.Revision;
            _current = catalog;
            if (revisionChanged && notifyOnlyIfChanged)
            {
                handler = Changed;
            }
        }

        handler?.Invoke(this, EventArgs.Empty);
    }

    private async Task MigrateFollowKeysAsync(CancellationToken cancellationToken)
    {
        try
        {
            var migrated = await _store.MigrateFollowKeysAsync(cancellationToken).ConfigureAwait(false);
            if (migrated > 0)
            {
                _logger.LogInformation("Moved {Count} followed teams to their ESPN team ids", migrated);
            }
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            // The catalogue is still usable, and the migration runs again on the next load.
            _logger.LogWarning(ex, "Could not move followed teams to their ESPN team ids");
        }
    }

    private async Task RefreshFetchedTimestampsOnlyAsync(CancellationToken cancellationToken)
    {
        var stored = await _store.GetSportsTeamCatalogAsync(cancellationToken).ConfigureAwait(false);
        var fetchedAt = BuildLeagueFetchedMap(stored.Teams);
        lock (_stateGate)
        {
            _leagueFetchedAt = fetchedAt;
        }
    }

    private static Dictionary<string, DateTimeOffset> BuildLeagueFetchedMap(IReadOnlyList<StoredSportsTeam> teams)
    {
        var map = new Dictionary<string, DateTimeOffset>(StringComparer.Ordinal);
        foreach (var team in teams)
        {
            if (!map.TryGetValue(team.League, out var existing) || team.FetchedAt < existing)
            {
                map[team.League] = team.FetchedAt;
            }
        }

        return map;
    }

    private static IReadOnlyList<StoredSportsTeam> ToStoredTeams(
        IReadOnlyList<SportsTeam> teams,
        DateTimeOffset fetchedAt)
        => teams.Select(t => new StoredSportsTeam(
            t.League,
            t.EspnId,
            t.DisplayName,
            t.ShortDisplayName,
            t.Abbreviation,
            t.Location,
            t.Nickname,
            t.Color,
            t.AltColor,
            t.Logo,
            fetchedAt)).ToList();
}

/// <summary>
/// Loads the sports team catalogue from SQLite at startup, refreshes stale leagues from ESPN
/// (or reads fixture files in fixture mode), and refreshes all catalogue leagues daily.
/// </summary>
public sealed class SportsTeamCatalogHostedService : BackgroundService
{
    private readonly SportsTeamCatalogService _catalog;
    private readonly TimeProvider _timeProvider;
    private readonly ILogger<SportsTeamCatalogHostedService> _logger;

    public SportsTeamCatalogHostedService(
        SportsTeamCatalogService catalog,
        TimeProvider timeProvider,
        ILogger<SportsTeamCatalogHostedService> logger)
    {
        ArgumentNullException.ThrowIfNull(catalog);
        ArgumentNullException.ThrowIfNull(timeProvider);
        ArgumentNullException.ThrowIfNull(logger);

        _catalog = catalog;
        _timeProvider = timeProvider;
        _logger = logger;
    }

    /// <inheritdoc />
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        try
        {
            await _catalog.LoadFromStoreAsync(stoppingToken).ConfigureAwait(false);

            if (_catalog.IsFixtureMode)
            {
                await _catalog.LoadFromFixturesAsync(stoppingToken).ConfigureAwait(false);
                return;
            }

            var stale = _catalog.GetStaleLeagues(_timeProvider.GetUtcNow(), SportsTeamCatalogService.RefreshInterval);
            if (stale.Count > 0)
            {
                await _catalog.RefreshFromEspnAsync(stale, stoppingToken).ConfigureAwait(false);
            }

            using var timer = new PeriodicTimer(SportsTeamCatalogService.RefreshInterval, _timeProvider);
            while (await timer.WaitForNextTickAsync(stoppingToken).ConfigureAwait(false))
            {
                await _catalog
                    .RefreshFromEspnAsync(SportsTeamCatalogService.CatalogLeagues, stoppingToken)
                    .ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
        {
            // Shutting down.
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Sports team catalogue background loop stopped unexpectedly");
        }
    }
}
