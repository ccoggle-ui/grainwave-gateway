// SPDX-License-Identifier: AGPL-3.0-or-later

using Grainwave.LiveGateway.Guide;
using Grainwave.Sports;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace Grainwave.LiveGateway.Sports;

/// <summary>
/// Rebuilds the <see cref="GameIndex"/> every five minutes and whenever a backend guide refresh
/// completes, so sports responses read a warm snapshot and never wait on ESPN or Dispatcharr.
/// </summary>
public sealed class GameIndexHostedService : BackgroundService
{
    /// <summary>How often the index is rebuilt when nothing else triggers it.</summary>
    public static readonly TimeSpan RebuildInterval = TimeSpan.FromMinutes(5);

    private readonly GameIndex _gameIndex;
    private readonly TeamarrEventChannelSource? _teamarrSource;
    private readonly IGuideIndex? _guideIndex;
    private readonly ILogger<GameIndexHostedService> _logger;
    private readonly SemaphoreSlim _rebuildLock = new(1, 1);

    /// <summary>
    /// Initializes a new instance of the <see cref="GameIndexHostedService"/> class.
    /// </summary>
    /// <param name="gameIndex">The game index to keep warm.</param>
    /// <param name="logger">The logger.</param>
    /// <param name="teamarrSource">Optional Teamarr source, refreshed with each build.</param>
    /// <param name="guideIndex">Optional guide index, whose refresh triggers an extra build.</param>
    public GameIndexHostedService(
        GameIndex gameIndex,
        ILogger<GameIndexHostedService> logger,
        TeamarrEventChannelSource? teamarrSource = null,
        IGuideIndex? guideIndex = null)
    {
        ArgumentNullException.ThrowIfNull(gameIndex);
        ArgumentNullException.ThrowIfNull(logger);

        _gameIndex = gameIndex;
        _logger = logger;
        _teamarrSource = teamarrSource;
        _guideIndex = guideIndex;
    }

    /// <inheritdoc />
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        if (_guideIndex is not null)
        {
            _guideIndex.GuideRefreshed += OnGuideRefreshed;
        }

        try
        {
            using var timer = new PeriodicTimer(RebuildInterval);
            await RebuildAsync(stoppingToken).ConfigureAwait(false);

            while (await timer.WaitForNextTickAsync(stoppingToken).ConfigureAwait(false))
            {
                await RebuildAsync(stoppingToken).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
        {
            // Shutting down.
        }
        finally
        {
            if (_guideIndex is not null)
            {
                _guideIndex.GuideRefreshed -= OnGuideRefreshed;
            }
        }
    }

    /// <inheritdoc />
    public override void Dispose()
    {
        _rebuildLock.Dispose();
        base.Dispose();
    }

    private void OnGuideRefreshed(object? sender, GuideRefreshedEventArgs args)
        => _ = Task.Run(() => RebuildAsync(CancellationToken.None), CancellationToken.None);

    private async Task RebuildAsync(CancellationToken cancellationToken)
    {
        // One rebuild at a time: the timer and the guide refresh event can race.
        if (!await _rebuildLock.WaitAsync(0, cancellationToken).ConfigureAwait(false))
        {
            return;
        }

        try
        {
            if (_teamarrSource is { IsConfigured: true })
            {
                await _teamarrSource.RefreshAsync(cancellationToken).ConfigureAwait(false);
            }

            await _gameIndex.RebuildAsync(cancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Sports game index rebuild failed; the previous snapshot stays in use");
        }
        finally
        {
            _rebuildLock.Release();
        }
    }
}
