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
/// that touches ESPN. It is rebuilt once the game index reports a new build (the index rebuilds
/// every five minutes and on every guide refresh), plus on demand when a request arrives before
/// the first build has happened. A request never waits for a build: it reports
/// <c>sports_not_ready</c> and this service fills the catalog in the background.
/// </para>
/// <para>
/// With no channels matched into games yet there is nothing to publish, so the refresher stays
/// idle instead of polling ESPN for an empty catalog.
/// </para>
/// </remarks>
public sealed class SportsCatalogRefresher : BackgroundService
{
    /// <summary>How often the refresher checks whether the game index has a newer build.</summary>
    public static readonly TimeSpan WatchInterval = TimeSpan.FromSeconds(30);

    /// <summary>How long the refresher waits before its first check, so startup stays fast.</summary>
    public static readonly TimeSpan InitialDelay = TimeSpan.FromSeconds(10);

    private readonly GameIndex _gameIndex;
    private readonly ScheduleCatalog _catalog;
    private readonly ILogger<SportsCatalogRefresher> _logger;
    private readonly SemaphoreSlim _buildLock = new(1, 1);
    private long _lastBuiltIndexSequence = -1;

    /// <summary>
    /// Initializes a new instance of the <see cref="SportsCatalogRefresher"/> class.
    /// </summary>
    /// <param name="gameIndex">The game index whose snapshot the catalog publishes.</param>
    /// <param name="catalog">The catalog to keep warm.</param>
    /// <param name="logger">The logger.</param>
    public SportsCatalogRefresher(
        GameIndex gameIndex,
        ScheduleCatalog catalog,
        ILogger<SportsCatalogRefresher> logger)
    {
        ArgumentNullException.ThrowIfNull(gameIndex);
        ArgumentNullException.ThrowIfNull(catalog);
        ArgumentNullException.ThrowIfNull(logger);

        _gameIndex = gameIndex;
        _catalog = catalog;
        _logger = logger;
    }

    /// <summary>
    /// Starts a background catalog build when one is not already running.
    /// </summary>
    /// <returns><see langword="true"/> when this call took the build slot.</returns>
    public bool RequestBuild()
    {
        if (!_buildLock.Wait(0))
        {
            return false;
        }

        _ = Task.Run(async () =>
        {
            try
            {
                var built = await _catalog.BuildAsync().ConfigureAwait(false);
                if (built is not null && _gameIndex.Current is { } index)
                {
                    _lastBuiltIndexSequence = index.BuildSequence;
                }
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "Sports catalog build failed; the previous snapshot stays in use");
            }
            finally
            {
                _buildLock.Release();
            }
        });

        return true;
    }

    /// <inheritdoc />
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        try
        {
            await Task.Delay(InitialDelay, stoppingToken).ConfigureAwait(false);

            using var timer = new PeriodicTimer(WatchInterval);
            await RefreshIfNeededAsync(stoppingToken).ConfigureAwait(false);
            while (await timer.WaitForNextTickAsync(stoppingToken).ConfigureAwait(false))
            {
                await RefreshIfNeededAsync(stoppingToken).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
        {
            // Shutting down.
        }
    }

    private async Task RefreshIfNeededAsync(CancellationToken cancellationToken)
    {
        var index = _gameIndex.Current;
        if (index is not { Games.Count: > 0 } || index.BuildSequence == _lastBuiltIndexSequence)
        {
            return;
        }

        if (!await _buildLock.WaitAsync(0, cancellationToken).ConfigureAwait(false))
        {
            return;
        }

        try
        {
            var built = await _catalog.BuildAsync(cancellationToken: cancellationToken).ConfigureAwait(false);
            if (built is not null)
            {
                _lastBuiltIndexSequence = index.BuildSequence;
                _logger.LogInformation(
                    "Sports catalog rebuilt for {GameCount} games at generation {Generation}",
                    built.Games.Count,
                    built.Generation);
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
        finally
        {
            _buildLock.Release();
        }
    }
}
