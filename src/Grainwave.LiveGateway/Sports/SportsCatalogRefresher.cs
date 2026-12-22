// SPDX-License-Identifier: AGPL-3.0-or-later

using Grainwave.Sports;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace Grainwave.LiveGateway.Sports;

/// <summary>
/// Keeps the v2 <see cref="ScheduleCatalog"/> warm from the <see cref="GameIndex"/> snapshot.
/// </summary>
/// <remarks>
/// <para>
/// The catalog publishes the schedule every endpoint reads, and building it is the only step
/// that touches ESPN. It is rebuilt after every <see cref="GameIndex"/> build (even when the
/// index has no games), on demand when a request arrives before the first build has happened,
/// and on a periodic watch fallback. Overlapping requests are coalesced into a single follow-up
/// build, and the game index sequence is captured before each build so an index build finishing
/// mid-run is never missed.
/// </para>
/// </remarks>
public sealed class SportsCatalogRefresher : BackgroundService
{
    /// <summary>How often the refresher checks whether the game index has a newer build.</summary>
    public static readonly TimeSpan WatchInterval = TimeSpan.FromSeconds(30);

    /// <summary>How long the refresher waits before its first watch check, so startup stays fast.</summary>
    public static readonly TimeSpan InitialDelay = TimeSpan.FromSeconds(10);

    private readonly GameIndex _gameIndex;
    private readonly ScheduleCatalog _catalog;
    private readonly GameIndexHostedService? _gameIndexHostedService;
    private readonly TimeProvider _timeProvider;
    private readonly ILogger<SportsCatalogRefresher> _logger;
    private readonly CoalescingSignal _signal = new();
    private long _lastBuiltIndexSequence = -1;
    private int _subscribed;

    /// <summary>
    /// Initializes a new instance of the <see cref="SportsCatalogRefresher"/> class.
    /// </summary>
    /// <param name="gameIndex">The game index whose snapshot the catalog publishes.</param>
    /// <param name="catalog">The catalog to keep warm.</param>
    /// <param name="logger">The logger.</param>
    /// <param name="gameIndexHostedService">Optional game index hosted service whose rebuilds trigger catalog builds.</param>
    /// <param name="timeProvider">Optional clock used for the fallback watch timer.</param>
    public SportsCatalogRefresher(
        GameIndex gameIndex,
        ScheduleCatalog catalog,
        ILogger<SportsCatalogRefresher> logger,
        GameIndexHostedService? gameIndexHostedService = null,
        TimeProvider? timeProvider = null)
    {
        ArgumentNullException.ThrowIfNull(gameIndex);
        ArgumentNullException.ThrowIfNull(catalog);
        ArgumentNullException.ThrowIfNull(logger);

        _gameIndex = gameIndex;
        _catalog = catalog;
        _logger = logger;
        _gameIndexHostedService = gameIndexHostedService;
        _timeProvider = timeProvider ?? TimeProvider.System;
    }

    /// <summary>
    /// Requests a background catalog build. Overlapping requests while a build is running are
    /// coalesced into exactly one follow-up build.
    /// </summary>
    /// <returns><see langword="true"/> when this call scheduled a new pending build.</returns>
    public bool RequestBuild() => _signal.Request();

    internal Task WaitUntilIdleAsync(CancellationToken cancellationToken = default)
        => _signal.WaitUntilIdleAsync(cancellationToken);

    /// <inheritdoc />
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        SubscribeEvents();
        using var watchCts = CancellationTokenSource.CreateLinkedTokenSource(stoppingToken);
        var watchTask = RunWatchLoopAsync(watchCts.Token);

        try
        {
            // Catch up immediately if the game index already built before we subscribed.
            RequestIfIndexAdvanced();

            while (!stoppingToken.IsCancellationRequested)
            {
                await _signal.WaitAsync(stoppingToken).ConfigureAwait(false);
                stoppingToken.ThrowIfCancellationRequested();
                await RunBuildAsync(stoppingToken).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
        {
            // Shutting down.
        }
        finally
        {
            UnsubscribeEvents();

            await watchCts.CancelAsync().ConfigureAwait(false);
            try
            {
                await watchTask.ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                // Watch loop shut down cleanly.
            }
        }
    }

    /// <inheritdoc />
    public override void Dispose()
    {
        UnsubscribeEvents();
        _signal.Stop();
        base.Dispose();
    }

    private void SubscribeEvents()
    {
        if (Interlocked.Exchange(ref _subscribed, 1) != 0)
        {
            return;
        }

        if (_gameIndexHostedService is not null)
        {
            _gameIndexHostedService.IndexRebuilt += OnIndexRebuilt;
        }
    }

    private void UnsubscribeEvents()
    {
        if (Interlocked.Exchange(ref _subscribed, 0) == 0)
        {
            return;
        }

        if (_gameIndexHostedService is not null)
        {
            _gameIndexHostedService.IndexRebuilt -= OnIndexRebuilt;
        }
    }

    private void OnIndexRebuilt(object? sender, EventArgs args) => RequestBuild();

    private async Task RunWatchLoopAsync(CancellationToken cancellationToken)
    {
        try
        {
            if (InitialDelay > TimeSpan.Zero)
            {
                await Task.Delay(InitialDelay, _timeProvider, cancellationToken).ConfigureAwait(false);
            }

            RequestIfIndexAdvanced();

            using var timer = new PeriodicTimer(WatchInterval, _timeProvider);
            while (await timer.WaitForNextTickAsync(cancellationToken).ConfigureAwait(false))
            {
                RequestIfIndexAdvanced();
            }
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            // Normal shutdown.
        }
    }

    private void RequestIfIndexAdvanced()
    {
        var index = _gameIndex.Current;
        if (index is not null && index.BuildSequence != Volatile.Read(ref _lastBuiltIndexSequence))
        {
            RequestBuild();
        }
    }

    private async Task RunBuildAsync(CancellationToken cancellationToken)
    {
        // Capture the game index sequence BEFORE building so an index build that finishes
        // mid-run is seen after this build completes and schedules a follow-up build.
        var observedSequence = _gameIndex.Current?.BuildSequence;

        try
        {
            var built = await _catalog.BuildAsync(cancellationToken: cancellationToken).ConfigureAwait(false);
            if (built is not null)
            {
                if (observedSequence.HasValue)
                {
                    Volatile.Write(ref _lastBuiltIndexSequence, observedSequence.Value);
                }

                _logger.LogInformation(
                    "Sports catalog rebuilt for {GameCount} games at generation {Generation}",
                    built.Games.Count,
                    built.Generation);

                if (!cancellationToken.IsCancellationRequested
                    && _gameIndex.Current is { } latest
                    && latest.BuildSequence != observedSequence)
                {
                    _signal.Request();
                }
            }
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Sports catalog rebuild failed; the previous snapshot stays in use");
        }
    }
}
