// SPDX-License-Identifier: AGPL-3.0-or-later

using Grainwave.LiveGateway.Catalog;
using Grainwave.LiveGateway.Guide;
using Grainwave.Sports;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace Grainwave.LiveGateway.Sports;

/// <summary>
/// Rebuilds the <see cref="GameIndex"/> on a five-minute timer and whenever its inputs change
/// (guide refresh, channel catalog ETag change, sports team catalogue change, or explicit
/// <see cref="RequestRebuild"/>), serializing builds and coalescing overlapping requests so
/// no trigger is ever dropped.
/// </summary>
public sealed class GameIndexHostedService : BackgroundService, ISportsRebuildTrigger
{
    /// <summary>How often the index is rebuilt when nothing else triggers it.</summary>
    public static readonly TimeSpan RebuildInterval = TimeSpan.FromMinutes(5);

    /// <summary>
    /// Maximum time the first build waits for <see cref="ISportsTeamCatalogProvider.Loaded"/>
    /// before proceeding with whatever team catalogue is available.
    /// </summary>
    public static readonly TimeSpan TeamCatalogLoadTimeout = TimeSpan.FromSeconds(30);

    private readonly GameIndex _gameIndex;
    private readonly TeamarrEventChannelSource? _teamarrSource;
    private readonly IGuideIndex? _guideIndex;
    private readonly IChannelCatalog? _channelCatalog;
    private readonly ISportsTeamCatalogProvider? _teamCatalog;
    private readonly SportsChannelOverrideStore? _overrideStore;
    private readonly TimeProvider _timeProvider;
    private readonly ILogger<GameIndexHostedService> _logger;
    private readonly CoalescingSignal _signal = new();
    private int _subscribed;

    /// <summary>
    /// Initializes a new instance of the <see cref="GameIndexHostedService"/> class.
    /// </summary>
    /// <param name="gameIndex">The game index to keep warm.</param>
    /// <param name="logger">The logger.</param>
    /// <param name="teamarrSource">Optional Teamarr source, refreshed with each build.</param>
    /// <param name="guideIndex">Optional guide index, whose refresh triggers a rebuild.</param>
    /// <param name="channelCatalog">Optional channel catalog, whose ETag changes trigger a rebuild.</param>
    /// <param name="teamCatalog">Optional team catalogue provider, waited on before the first build and subscribed for changes.</param>
    /// <param name="timeProvider">Optional clock used for timers and the startup wait timeout.</param>
    /// <param name="overrideStore">Optional sports channel override store, ensured loaded before the first build.</param>
    public GameIndexHostedService(
        GameIndex gameIndex,
        ILogger<GameIndexHostedService> logger,
        TeamarrEventChannelSource? teamarrSource = null,
        IGuideIndex? guideIndex = null,
        IChannelCatalog? channelCatalog = null,
        ISportsTeamCatalogProvider? teamCatalog = null,
        TimeProvider? timeProvider = null,
        SportsChannelOverrideStore? overrideStore = null)
    {
        ArgumentNullException.ThrowIfNull(gameIndex);
        ArgumentNullException.ThrowIfNull(logger);

        _gameIndex = gameIndex;
        _logger = logger;
        _teamarrSource = teamarrSource;
        _guideIndex = guideIndex;
        _channelCatalog = channelCatalog;
        _teamCatalog = teamCatalog;
        _timeProvider = timeProvider ?? TimeProvider.System;
        _overrideStore = overrideStore;
    }

    /// <summary>
    /// Raised after a rebuild advances <see cref="GameIndexSnapshot.BuildSequence"/>.
    /// </summary>
    public event EventHandler? IndexRebuilt;

    /// <summary>
    /// Requests a background rebuild of the <see cref="GameIndex"/>.
    /// </summary>
    /// <remarks>
    /// Requests are coalesced: one or many calls while a rebuild is already running schedule
    /// exactly one follow-up rebuild once the current build finishes.
    /// </remarks>
    public void RequestRebuild() => _signal.Request();

    internal Task WaitUntilIdleAsync(CancellationToken cancellationToken = default)
        => _signal.WaitUntilIdleAsync(cancellationToken);

    /// <inheritdoc />
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        SubscribeEvents();
        CancellationTokenSource? timerCts = null;
        Task timerTask = Task.CompletedTask;

        try
        {
            if (_overrideStore is not null)
            {
                await EnsureOverridesLoadedAsync(stoppingToken).ConfigureAwait(false);
            }

            if (_teamCatalog is not null)
            {
                await WaitForTeamCatalogLoadedAsync(stoppingToken).ConfigureAwait(false);
            }

            timerCts = CancellationTokenSource.CreateLinkedTokenSource(stoppingToken);
            timerTask = RunTimerLoopAsync(timerCts.Token);

            // Queue the initial build (coalesces with any event that arrived while waiting for Loaded).
            RequestRebuild();

            while (!stoppingToken.IsCancellationRequested)
            {
                await _signal.WaitAsync(stoppingToken).ConfigureAwait(false);
                stoppingToken.ThrowIfCancellationRequested();
                await RunRebuildAsync(stoppingToken).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
        {
            // Shutting down.
        }
        finally
        {
            UnsubscribeEvents();

            if (timerCts is not null)
            {
                await timerCts.CancelAsync().ConfigureAwait(false);
                try
                {
                    await timerTask.ConfigureAwait(false);
                }
                catch (OperationCanceledException)
                {
                    // Timer loop shut down cleanly.
                }
                finally
                {
                    timerCts.Dispose();
                }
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

        if (_guideIndex is not null)
        {
            _guideIndex.GuideRefreshed += OnGuideRefreshed;
        }

        if (_channelCatalog is not null)
        {
            _channelCatalog.SnapshotChanged += OnChannelCatalogSnapshotChanged;
        }

        if (_teamCatalog is not null)
        {
            _teamCatalog.Changed += OnTeamCatalogChanged;
        }
    }

    private void UnsubscribeEvents()
    {
        if (Interlocked.Exchange(ref _subscribed, 0) == 0)
        {
            return;
        }

        if (_guideIndex is not null)
        {
            _guideIndex.GuideRefreshed -= OnGuideRefreshed;
        }

        if (_channelCatalog is not null)
        {
            _channelCatalog.SnapshotChanged -= OnChannelCatalogSnapshotChanged;
        }

        if (_teamCatalog is not null)
        {
            _teamCatalog.Changed -= OnTeamCatalogChanged;
        }
    }

    private void OnGuideRefreshed(object? sender, GuideRefreshedEventArgs args) => RequestRebuild();

    private void OnChannelCatalogSnapshotChanged(
        object? sender,
        ChannelCatalogSnapshotChangedEventArgs args) => RequestRebuild();

    private void OnTeamCatalogChanged(object? sender, EventArgs args) => RequestRebuild();

    private async Task EnsureOverridesLoadedAsync(CancellationToken stoppingToken)
    {
        try
        {
            await _overrideStore!.EnsureLoadedAsync(stoppingToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            _logger.LogWarning(
                ex,
                "Sports channel overrides did not load cleanly before the initial game index build; building anyway");
        }
    }

    private async Task WaitForTeamCatalogLoadedAsync(CancellationToken stoppingToken)
    {
        var loadedTask = _teamCatalog!.Loaded;
        if (loadedTask.IsCompletedSuccessfully)
        {
            return;
        }

        try
        {
            await loadedTask
                .WaitAsync(TeamCatalogLoadTimeout, _timeProvider, stoppingToken)
                .ConfigureAwait(false);
        }
        catch (TimeoutException)
        {
            ObserveFault(loadedTask);
            _logger.LogWarning(
                "Timed out after {TimeoutSeconds}s waiting for the sports team catalogue to load; building the game index anyway",
                (int)TeamCatalogLoadTimeout.TotalSeconds);
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            _logger.LogWarning(
                ex,
                "Sports team catalogue did not load cleanly before the initial game index build; building anyway");
        }
    }

    private async Task RunTimerLoopAsync(CancellationToken cancellationToken)
    {
        try
        {
            using var timer = new PeriodicTimer(RebuildInterval, _timeProvider);
            while (await timer.WaitForNextTickAsync(cancellationToken).ConfigureAwait(false))
            {
                RequestRebuild();
            }
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            // Normal shutdown.
        }
    }

    private async Task RunRebuildAsync(CancellationToken cancellationToken)
    {
        var previousSequence = _gameIndex.Current?.BuildSequence;

        try
        {
            if (_teamarrSource is { IsConfigured: true })
            {
                await _teamarrSource.RefreshAsync(cancellationToken).ConfigureAwait(false);
            }

            var snapshot = await _gameIndex.RebuildAsync(cancellationToken).ConfigureAwait(false);
            if (snapshot is not null && snapshot.BuildSequence != previousSequence)
            {
                NotifyIndexRebuilt();
            }
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Sports game index rebuild failed; the previous snapshot stays in use");
        }
    }

    private void NotifyIndexRebuilt()
    {
        var handler = IndexRebuilt;
        if (handler is null)
        {
            return;
        }

        foreach (var subscriber in handler.GetInvocationList())
        {
            try
            {
                ((EventHandler)subscriber)(this, EventArgs.Empty);
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "IndexRebuilt subscriber threw after game index rebuild");
            }
        }
    }

    private static void ObserveFault(Task task)
    {
        _ = task.ContinueWith(
            static t => _ = t.Exception,
            CancellationToken.None,
            TaskContinuationOptions.OnlyOnFaulted | TaskContinuationOptions.ExecuteSynchronously,
            TaskScheduler.Default);
    }
}
