// SPDX-License-Identifier: AGPL-3.0-or-later

using System.Collections.Concurrent;
using System.Net;
using System.Text;
using Grainwave.LiveGateway.Backends;
using Grainwave.LiveGateway.Catalog;
using Grainwave.LiveGateway.Configuration;
using Grainwave.LiveGateway.Guide;
using Grainwave.LiveGateway.Provisioning;
using Grainwave.LiveGateway.Sports;
using Grainwave.LiveGateway.Storage;
using Grainwave.Sports;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.FileProviders;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;

namespace Grainwave.LiveGateway.Tests;

/// <summary>
/// Deterministic tests for the sports rebuild chain:
/// <c>IChannelCatalog.SnapshotChanged</c>, <c>ISportsTeamCatalogProvider</c> startup/change wiring,
/// coalescing &amp; serialization in <see cref="GameIndexHostedService"/> and
/// <see cref="SportsCatalogRefresher"/>, and singleton DI registration.
/// </summary>
public sealed class SportsRebuildChainTests : IDisposable
{
    private static readonly DateTimeOffset BaseNow = new(2026, 12, 3, 12, 0, 0, TimeSpan.Zero);
    private static readonly TimeSpan GateTimeout = TimeSpan.FromSeconds(5);

    private readonly string _tempDir;

    public SportsRebuildChainTests()
    {
        _tempDir = Path.Combine(
            Path.GetTempPath(),
            $"grainwave-rebuild-chain-tests-{Guid.NewGuid():N}");
        Directory.CreateDirectory(_tempDir);
    }

    public void Dispose()
    {
        try
        {
            if (Directory.Exists(_tempDir))
            {
                Directory.Delete(_tempDir, recursive: true);
            }
        }
        catch
        {
            // Best-effort temp cleanup.
        }
    }

    [Fact]
    public async Task GameIndexHostedService_RequestDuringBuild_CausesExactlyOneMoreBuild()
    {
        var clock = new ManualTimeProvider(BaseNow);
        var teamarrHandler = new GatedHttpHandler(EmptyTeamarrJson);
        using var harness = CreateGameIndexHarness(clock, teamarrHandler);

        var build1 = teamarrHandler.EnqueueGate();
        var build2 = teamarrHandler.EnqueueGate();

        await harness.Service.StartAsync(CancellationToken.None);
        try
        {
            await build1.Entered.WaitAsync(GateTimeout);
            Assert.Equal(1, teamarrHandler.MaxConcurrency);

            // One request while build 1 is active must schedule exactly one follow-up build.
            harness.Service.RequestRebuild();

            build1.Release();
            await build2.Entered.WaitAsync(GateTimeout);
            Assert.Equal(1, teamarrHandler.MaxConcurrency);

            build2.Release();
            await harness.Service.WaitUntilIdleAsync().WaitAsync(GateTimeout);

            Assert.Equal(2, teamarrHandler.TotalRequests);
            Assert.Equal(2, harness.GameIndex.Current!.BuildSequence);
            Assert.Equal(2, harness.RebuiltCount);
        }
        finally
        {
            await harness.Service.StopAsync(CancellationToken.None);
        }
    }

    [Fact]
    public async Task GameIndexHostedService_ManyRequestsDuringBuild_CausesExactlyOneMoreBuild()
    {
        var clock = new ManualTimeProvider(BaseNow);
        var teamarrHandler = new GatedHttpHandler(EmptyTeamarrJson);
        using var harness = CreateGameIndexHarness(clock, teamarrHandler);

        var build1 = teamarrHandler.EnqueueGate();
        var build2 = teamarrHandler.EnqueueGate();

        await harness.Service.StartAsync(CancellationToken.None);
        try
        {
            await build1.Entered.WaitAsync(GateTimeout);

            // Burst of direct requests and input events during build 1 must coalesce into 1 follow-up.
            for (var i = 0; i < 8; i++)
            {
                harness.Service.RequestRebuild();
            }

            harness.GuideIndex.RaiseRefreshed();
            harness.ChannelCatalog.RaiseSnapshotChanged("alpha", "etag-2");
            harness.TeamCatalog.RaiseChanged();

            build1.Release();
            await build2.Entered.WaitAsync(GateTimeout);
            Assert.Equal(1, teamarrHandler.MaxConcurrency);

            build2.Release();
            await harness.Service.WaitUntilIdleAsync().WaitAsync(GateTimeout);

            Assert.Equal(2, teamarrHandler.TotalRequests);
            Assert.Equal(2, harness.GameIndex.Current!.BuildSequence);
            Assert.Equal(2, harness.RebuiltCount);
        }
        finally
        {
            await harness.Service.StopAsync(CancellationToken.None);
        }
    }

    [Fact]
    public async Task GameIndexHostedService_RequestsWhenIdle_BuildOnce()
    {
        var clock = new ManualTimeProvider(BaseNow);
        var teamarrHandler = new GatedHttpHandler(EmptyTeamarrJson);
        using var harness = CreateGameIndexHarness(clock, teamarrHandler);

        await harness.Service.StartAsync(CancellationToken.None);
        try
        {
            // Initial startup build completes and parks idle.
            await harness.WaitForBuildCountAsync(1).WaitAsync(GateTimeout);
            await harness.Service.WaitUntilIdleAsync().WaitAsync(GateTimeout);
            Assert.Equal(1, teamarrHandler.TotalRequests);

            // Direct idle request -> builds once.
            harness.Service.RequestRebuild();
            await harness.WaitForBuildCountAsync(2).WaitAsync(GateTimeout);
            await harness.Service.WaitUntilIdleAsync().WaitAsync(GateTimeout);
            Assert.Equal(2, teamarrHandler.TotalRequests);

            // SnapshotChanged when idle -> builds once.
            harness.ChannelCatalog.RaiseSnapshotChanged("alpha", "etag-changed");
            await harness.WaitForBuildCountAsync(3).WaitAsync(GateTimeout);
            await harness.Service.WaitUntilIdleAsync().WaitAsync(GateTimeout);
            Assert.Equal(3, teamarrHandler.TotalRequests);

            // GuideRefreshed when idle -> builds once.
            harness.GuideIndex.RaiseRefreshed();
            await harness.WaitForBuildCountAsync(4).WaitAsync(GateTimeout);
            await harness.Service.WaitUntilIdleAsync().WaitAsync(GateTimeout);
            Assert.Equal(4, teamarrHandler.TotalRequests);

            // 5-minute periodic timer tick when idle -> builds once.
            clock.Advance(GameIndexHostedService.RebuildInterval);
            await harness.WaitForBuildCountAsync(5).WaitAsync(GateTimeout);
            await harness.Service.WaitUntilIdleAsync().WaitAsync(GateTimeout);
            Assert.Equal(5, teamarrHandler.TotalRequests);
        }
        finally
        {
            await harness.Service.StopAsync(CancellationToken.None);
        }
    }

    [Fact]
    public async Task GameIndexHostedService_TeamCatalogChanged_TriggersRebuild()
    {
        var clock = new ManualTimeProvider(BaseNow);
        var teamarrHandler = new GatedHttpHandler(EmptyTeamarrJson);
        using var harness = CreateGameIndexHarness(clock, teamarrHandler);

        await harness.Service.StartAsync(CancellationToken.None);
        try
        {
            await harness.WaitForBuildCountAsync(1).WaitAsync(GateTimeout);
            await harness.Service.WaitUntilIdleAsync().WaitAsync(GateTimeout);

            // First boot started empty; later ESPN team catalogue load raises Changed -> rebuilds once.
            harness.TeamCatalog.RaiseChanged();
            await harness.WaitForBuildCountAsync(2).WaitAsync(GateTimeout);
            await harness.Service.WaitUntilIdleAsync().WaitAsync(GateTimeout);

            Assert.Equal(2, teamarrHandler.TotalRequests);
            Assert.Equal(2, harness.GameIndex.Current!.BuildSequence);
        }
        finally
        {
            await harness.Service.StopAsync(CancellationToken.None);
        }
    }

    [Fact]
    public async Task GameIndexHostedService_FirstBuildWaitsForLoaded_AndBuildsOnceWhenLoadedCompletes()
    {
        var clock = new ManualTimeProvider(BaseNow);
        var teamarrHandler = new GatedHttpHandler(EmptyTeamarrJson);
        using var harness = CreateGameIndexHarness(clock, teamarrHandler, startLoaded: false);

        await harness.Service.StartAsync(CancellationToken.None);
        try
        {
            // Wait until the startup wait timer (30s) has been registered on the fake clock.
            await clock.WaitForTimerCountAsync(1).WaitAsync(GateTimeout);
            Assert.Equal(0, teamarrHandler.TotalRequests);

            // Events arriving before Loaded completes must not start a build early and must
            // coalesce with the initial build.
            harness.ChannelCatalog.RaiseSnapshotChanged("alpha", "etag-1");
            harness.GuideIndex.RaiseRefreshed();
            harness.TeamCatalog.RaiseChanged();
            Assert.Equal(0, teamarrHandler.TotalRequests);

            harness.TeamCatalog.CompleteLoaded();

            await harness.WaitForBuildCountAsync(1).WaitAsync(GateTimeout);
            await harness.Service.WaitUntilIdleAsync().WaitAsync(GateTimeout);

            Assert.Equal(1, teamarrHandler.TotalRequests);
            Assert.Equal(1, harness.GameIndex.Current!.BuildSequence);
        }
        finally
        {
            await harness.Service.StopAsync(CancellationToken.None);
        }
    }

    [Fact]
    public async Task GameIndexHostedService_FirstBuildProceedsAfterLoadedTimeout_AndLogsWarning()
    {
        var clock = new ManualTimeProvider(BaseNow);
        var teamarrHandler = new GatedHttpHandler(EmptyTeamarrJson);
        var logger = new CapturingLogger<GameIndexHostedService>();
        using var harness = CreateGameIndexHarness(clock, teamarrHandler, startLoaded: false, logger: logger);

        await harness.Service.StartAsync(CancellationToken.None);
        try
        {
            await clock.WaitForTimerCountAsync(1).WaitAsync(GateTimeout);

            // Advancing short of the 30s timeout keeps waiting.
            clock.Advance(GameIndexHostedService.TeamCatalogLoadTimeout - TimeSpan.FromSeconds(1));
            Assert.Equal(0, teamarrHandler.TotalRequests);

            // Crossing the 30s timeout logs a warning and builds anyway.
            clock.Advance(TimeSpan.FromSeconds(1));
            await harness.WaitForBuildCountAsync(1).WaitAsync(GateTimeout);
            await harness.Service.WaitUntilIdleAsync().WaitAsync(GateTimeout);

            Assert.Equal(1, teamarrHandler.TotalRequests);
            Assert.Contains(
                logger.Entries,
                entry => entry.Level == LogLevel.Warning
                    && entry.Message.Contains("Timed out", StringComparison.OrdinalIgnoreCase));
        }
        finally
        {
            await harness.Service.StopAsync(CancellationToken.None);
        }
    }

    [Fact]
    public async Task SportsCatalogRefresher_RequestDuringBuild_CausesExactlyOneMoreBuild()
    {
        var refresherClock = new ManualTimeProvider(BaseNow);
        var espnClock = new ManualTimeProvider(BaseNow);
        var espnGate = new WaveGatedHttpHandler(EmptyEspnScoreboardJson);
        using var harness = CreateRefresherHarness(refresherClock, espnClock, espnGate);

        var build1Gate = espnGate.ArmWave();
        await harness.Refresher.StartAsync(CancellationToken.None);
        try
        {
            await harness.Refresher.WaitUntilIdleAsync().WaitAsync(GateTimeout);
            Assert.Equal(0, harness.Catalog.Generation);

            Assert.True(harness.Refresher.RequestBuild());
            await build1Gate.Entered.WaitAsync(GateTimeout);

            // One request while schedule build 1 is running -> exactly one follow-up build.
            Assert.True(harness.Refresher.RequestBuild());

            build1Gate.Release();
            await harness.WaitForCatalogGenerationAsync(2).WaitAsync(GateTimeout);
            await harness.Refresher.WaitUntilIdleAsync().WaitAsync(GateTimeout);

            Assert.Equal(2, harness.Catalog.Generation);
            Assert.Equal(2, harness.ChannelSource.GetGamesCalls);
        }
        finally
        {
            await harness.Refresher.StopAsync(CancellationToken.None);
        }
    }

    [Fact]
    public async Task SportsCatalogRefresher_ManyRequestsDuringBuild_CausesExactlyOneMoreBuild()
    {
        var refresherClock = new ManualTimeProvider(BaseNow);
        var espnClock = new ManualTimeProvider(BaseNow);
        var espnGate = new WaveGatedHttpHandler(EmptyEspnScoreboardJson);
        using var harness = CreateRefresherHarness(refresherClock, espnClock, espnGate);

        var build1Gate = espnGate.ArmWave();
        await harness.Refresher.StartAsync(CancellationToken.None);
        try
        {
            await harness.Refresher.WaitUntilIdleAsync().WaitAsync(GateTimeout);

            Assert.True(harness.Refresher.RequestBuild());
            await build1Gate.Entered.WaitAsync(GateTimeout);

            // Many overlapping requests during build 1 coalesce into exactly one follow-up build.
            Assert.True(harness.Refresher.RequestBuild());
            for (var i = 0; i < 9; i++)
            {
                Assert.False(harness.Refresher.RequestBuild());
            }

            build1Gate.Release();
            await harness.WaitForCatalogGenerationAsync(2).WaitAsync(GateTimeout);
            await harness.Refresher.WaitUntilIdleAsync().WaitAsync(GateTimeout);

            Assert.Equal(2, harness.Catalog.Generation);
            Assert.Equal(2, harness.ChannelSource.GetGamesCalls);
        }
        finally
        {
            await harness.Refresher.StopAsync(CancellationToken.None);
        }
    }

    [Fact]
    public async Task SportsCatalogRefresher_RequestWhenIdle_BuildsOnce()
    {
        var refresherClock = new ManualTimeProvider(BaseNow);
        var espnClock = new ManualTimeProvider(BaseNow);
        var espnGate = new WaveGatedHttpHandler(EmptyEspnScoreboardJson);
        using var harness = CreateRefresherHarness(refresherClock, espnClock, espnGate);

        await harness.Refresher.StartAsync(CancellationToken.None);
        try
        {
            await harness.Refresher.WaitUntilIdleAsync().WaitAsync(GateTimeout);
            Assert.Equal(0, harness.Catalog.Generation);

            Assert.True(harness.Refresher.RequestBuild());
            await harness.WaitForCatalogGenerationAsync(1).WaitAsync(GateTimeout);
            await harness.Refresher.WaitUntilIdleAsync().WaitAsync(GateTimeout);

            Assert.Equal(1, harness.Catalog.Generation);
            Assert.Equal(1, harness.ChannelSource.GetGamesCalls);
        }
        finally
        {
            await harness.Refresher.StopAsync(CancellationToken.None);
        }
    }

    [Fact]
    public async Task SportsCatalogRefresher_IndexBuildFinishingMidScheduleBuild_IsPickedUpByFollowingScheduleBuild()
    {
        var refresherClock = new ManualTimeProvider(BaseNow);
        var espnClock = new ManualTimeProvider(BaseNow);
        var espnGate = new WaveGatedHttpHandler(EmptyEspnScoreboardJson);
        using var harness = CreateRefresherHarness(refresherClock, espnClock, espnGate);

        // Initial index build (sequence 1).
        var index1 = await harness.GameIndex.RebuildAsync();
        Assert.NotNull(index1);
        Assert.Equal(1, index1!.BuildSequence);

        var build1Gate = espnGate.ArmWave();
        await harness.Refresher.StartAsync(CancellationToken.None);
        try
        {
            // Startup catch-up starts schedule build 1 observing sequence 1 and pauses inside ESPN fetch.
            await build1Gate.Entered.WaitAsync(GateTimeout);

            // While schedule build 1 is in progress, the game index finishes build 2 (sequence 2)
            // directly — with no event fired — verifying the sequence was read BEFORE build 1.
            var index2 = await harness.GameIndex.RebuildAsync();
            Assert.NotNull(index2);
            Assert.Equal(2, index2!.BuildSequence);

            // Release build 1: it records sequence 1, immediately sees latest sequence 2 != 1,
            // and runs exactly one follow-up schedule build (build 2).
            build1Gate.Release();
            await harness.WaitForCatalogGenerationAsync(2).WaitAsync(GateTimeout);
            await harness.Refresher.WaitUntilIdleAsync().WaitAsync(GateTimeout);

            Assert.Equal(2, harness.Catalog.Generation);
            Assert.Equal(2, harness.ChannelSource.GetGamesCalls);
        }
        finally
        {
            await harness.Refresher.StopAsync(CancellationToken.None);
        }
    }

    [Fact]
    public async Task SportsCatalogRefresher_EmptyIndex_StillRebuildsScheduleAfterGameIndexBuild()
    {
        var clock = new ManualTimeProvider(BaseNow);
        var teamarrHandler = new GatedHttpHandler(EmptyTeamarrJson);
        using var indexHarness = CreateGameIndexHarness(clock, teamarrHandler);

        var espnClock = new ManualTimeProvider(BaseNow);
        var espnHandler = new WaveGatedHttpHandler(EmptyEspnScoreboardJson);
        using var refresherHarness = CreateRefresherHarness(
            clock,
            espnClock,
            espnHandler,
            existingGameIndex: indexHarness.GameIndex,
            gameIndexHostedService: indexHarness.Service);

        await refresherHarness.Refresher.StartAsync(CancellationToken.None);
        await indexHarness.Service.StartAsync(CancellationToken.None);
        try
        {
            // GameIndex builds with 0 channels / 0 games; IndexRebuilt still drives ScheduleCatalog.
            await indexHarness.WaitForBuildCountAsync(1).WaitAsync(GateTimeout);
            Assert.NotNull(indexHarness.GameIndex.Current);
            Assert.Empty(indexHarness.GameIndex.Current!.Games);

            await refresherHarness.WaitForCatalogGenerationAsync(1).WaitAsync(GateTimeout);
            await refresherHarness.Refresher.WaitUntilIdleAsync().WaitAsync(GateTimeout);

            Assert.NotNull(refresherHarness.Catalog.Current);
            Assert.Equal(1, refresherHarness.Catalog.Generation);
        }
        finally
        {
            await indexHarness.Service.StopAsync(CancellationToken.None);
            await refresherHarness.Refresher.StopAsync(CancellationToken.None);
        }
    }

    [Fact]
    public async Task ChannelCatalog_SnapshotChanged_FiresOnlyWhenETagChanges()
    {
        var clock = new ManualTimeProvider(BaseNow);
        var registry = CreateRegistry(("alpha", "Alpha"), ("beta", "Beta"));
        var client = new StubDispatcharrClient();
        var tracker = new BackendStatusTracker(clock);

        var category = new DispatcharrCategory(12, "Sports", 2);
        var ch1 = CreateRawChannel(101, 10, "ESPN", 12);
        var ch2 = CreateRawChannel(102, 11, "FS1", 12);
        client.SetBackend("alpha", [category], [ch1, ch2]);
        client.SetBackend("beta", [category], [ch1]);

        using var catalog = new ChannelCatalog(
            registry,
            client,
            tracker,
            Options.Create(new GatewayOptions()),
            Options.Create(new ChannelCatalogOptions { RefreshInterval = TimeSpan.Zero }),
            clock,
            NullLogger<ChannelCatalog>.Instance);

        var events = new List<ChannelCatalogSnapshotChangedEventArgs>();
        catalog.SnapshotChanged += (_, args) => events.Add(args);

        // Initial snapshot -> fires once for alpha.
        var r1 = await catalog.RefreshBackendAsync("alpha");
        Assert.True(r1.Succeeded);
        Assert.Single(events);
        Assert.Equal("alpha", events[0].BackendId);
        Assert.Equal(r1.Snapshot!.ETag, events[0].ETag);

        // Identical data in different channel order -> same SHA-1 ETag -> does NOT fire.
        client.SetBackend("alpha", [category], [ch2, ch1]);
        var r2 = await catalog.RefreshBackendAsync("alpha");
        Assert.True(r2.Succeeded);
        Assert.Equal(r1.Snapshot.ETag, r2.Snapshot!.ETag);
        Assert.Single(events);

        // Refresh failure marks snapshot stale without changing ETag -> does NOT fire.
        client.FailBackend("alpha");
        var rFail = await catalog.RefreshBackendAsync("alpha");
        Assert.False(rFail.Succeeded);
        Assert.True(rFail.Snapshot!.Stale);
        Assert.Single(events);

        // Recovery with same data clears stale without changing ETag -> does NOT fire.
        client.SetBackend("alpha", [category], [ch1, ch2]);
        var rRecover = await catalog.RefreshBackendAsync("alpha");
        Assert.True(rRecover.Succeeded);
        Assert.Equal(r1.Snapshot.ETag, rRecover.Snapshot!.ETag);
        Assert.Single(events);

        // Changed channel name -> new ETag -> fires again.
        client.SetBackend("alpha", [category], [CreateRawChannel(101, 10, "ESPN 2", 12), ch2]);
        var r3 = await catalog.RefreshBackendAsync("alpha");
        Assert.True(r3.Succeeded);
        Assert.NotEqual(r1.Snapshot.ETag, r3.Snapshot!.ETag);
        Assert.Equal(2, events.Count);
        Assert.Equal("alpha", events[1].BackendId);
        Assert.Equal(r3.Snapshot.ETag, events[1].ETag);

        // Independent backend fires with its own backend id.
        var rBeta = await catalog.RefreshBackendAsync("beta");
        Assert.True(rBeta.Succeeded);
        Assert.Equal(3, events.Count);
        Assert.Equal("beta", events[2].BackendId);
        Assert.Equal(rBeta.Snapshot!.ETag, events[2].ETag);
    }

    [Fact]
    public async Task FixtureChannelCatalog_SnapshotChanged_FiresOnlyWhenETagChanges()
    {
        var fixtureDir = Path.Combine(_tempDir, "fixture-catalog");
        Directory.CreateDirectory(fixtureDir);
        var channelsFile = Path.Combine(fixtureDir, SportsFixtureFiles.ChannelsFileName);

        await File.WriteAllTextAsync(
            channelsFile,
            """
            {
              "channels": [
                { "id": 101, "uuid": "u-101", "channel_number": 10, "name": "ESPN", "tvg_id": "espn.us", "channel_group_id": 12 }
              ]
            }
            """);

        var config = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                [SportsFixtureMode.ConfigKey] = fixtureDir,
            })
            .Build();
        var mode = SportsFixtureMode.Resolve(config, new FakeHostEnvironment(SportsFixtureMode.AllowedEnvironment));
        var registry = CreateRegistry(("alpha", "Alpha"));
        var clock = new ManualTimeProvider(BaseNow);

        var catalog = new FixtureChannelCatalog(mode, registry, clock, NullLogger<FixtureChannelCatalog>.Instance);

        var events = new List<ChannelCatalogSnapshotChangedEventArgs>();
        catalog.SnapshotChanged += (_, args) => events.Add(args);

        // First load -> fires once.
        var snap1 = catalog.GetSnapshot("alpha");
        Assert.NotNull(snap1);
        Assert.Single(events);
        Assert.Equal("alpha", events[0].BackendId);
        Assert.Equal(snap1!.ETag, events[0].ETag);

        // Cached read -> does NOT fire.
        var snap1Again = catalog.GetSnapshot("alpha");
        Assert.Equal(snap1.ETag, snap1Again!.ETag);
        Assert.Single(events);

        // Refresh with unchanged fixture file -> same ETag -> does NOT fire.
        var unchanged = await catalog.RefreshBackendAsync("alpha");
        Assert.True(unchanged.Succeeded);
        Assert.Equal(snap1.ETag, unchanged.Snapshot!.ETag);
        Assert.Single(events);

        // Update fixture file -> ETag changes -> fires again.
        await File.WriteAllTextAsync(
            channelsFile,
            """
            {
              "channels": [
                { "id": 101, "uuid": "u-101", "channel_number": 10, "name": "ESPN 2", "tvg_id": "espn.us", "channel_group_id": 12 }
              ]
            }
            """);

        var changed = await catalog.RefreshBackendAsync("alpha");
        Assert.True(changed.Succeeded);
        Assert.NotEqual(snap1.ETag, changed.Snapshot!.ETag);
        Assert.Equal(2, events.Count);
        Assert.Equal("alpha", events[1].BackendId);
        Assert.Equal(changed.Snapshot.ETag, events[1].ETag);
    }

    [Fact]
    public async Task RebuildChain_UnsubscribesEventsOnStopAndDispose()
    {
        var clock = new ManualTimeProvider(BaseNow);
        var teamarrHandler = new GatedHttpHandler(EmptyTeamarrJson);
        using var indexHarness = CreateGameIndexHarness(clock, teamarrHandler);

        var espnClock = new ManualTimeProvider(BaseNow);
        var espnHandler = new WaveGatedHttpHandler(EmptyEspnScoreboardJson);
        using var refresherHarness = CreateRefresherHarness(
            clock,
            espnClock,
            espnHandler,
            existingGameIndex: indexHarness.GameIndex,
            gameIndexHostedService: indexHarness.Service);

        await indexHarness.Service.StartAsync(CancellationToken.None);
        await refresherHarness.Refresher.StartAsync(CancellationToken.None);

        await indexHarness.WaitForBuildCountAsync(1).WaitAsync(GateTimeout);
        await refresherHarness.WaitForCatalogGenerationAsync(1).WaitAsync(GateTimeout);

        Assert.Equal(1, indexHarness.GuideIndex.SubscriberCount);
        Assert.Equal(1, indexHarness.ChannelCatalog.SubscriberCount);
        Assert.Equal(1, indexHarness.TeamCatalog.SubscriberCount);

        await refresherHarness.Refresher.StopAsync(CancellationToken.None);
        await indexHarness.Service.StopAsync(CancellationToken.None);

        Assert.Equal(0, indexHarness.GuideIndex.SubscriberCount);
        Assert.Equal(0, indexHarness.ChannelCatalog.SubscriberCount);
        Assert.Equal(0, indexHarness.TeamCatalog.SubscriberCount);
    }

    [Fact]
    public void AddGatewaySports_ResolvesHostedServicesAsSameSingletonInstance()
    {
        var services = new ServiceCollection();
        services.AddSingleton<IConfiguration>(new ConfigurationBuilder().Build());
        services.AddSingleton<IHostEnvironment>(new FakeHostEnvironment("Production"));
        services.AddLogging();
        services.AddOptions<GatewayOptions>();
        services.AddSingleton<IBackendRegistry>(CreateRegistry(("alpha", "Alpha")));
        services.AddSingleton<IGuideIndex>(new TrackingGuideIndex());
        services.AddSingleton<ISportsTeamStore>(new UnusedSportsTeamStore());
        services.AddSingleton<ISportsChannelOverridePersistence>(
            new SportsAdaptersTests.UnusedSportsChannelOverridePersistence());

        services.AddGatewaySports();
        services.AddGatewaySportsEndpoints();
        services.AddSingleton<IChannelCatalog>(new TrackingChannelCatalog());

        using var provider = services.BuildServiceProvider();

        var directGameIndex = provider.GetRequiredService<GameIndexHostedService>();
        var hostedServices = provider.GetServices<IHostedService>().ToList();
        var hostedGameIndex = Assert.Single(hostedServices.OfType<GameIndexHostedService>());
        Assert.Same(directGameIndex, hostedGameIndex);
        Assert.Same(directGameIndex, provider.GetRequiredService<ISportsRebuildTrigger>());

        var loaderIndex = hostedServices.FindIndex(static s => s is SportsChannelOverrideLoaderHostedService);
        var gameIndexPos = hostedServices.FindIndex(static s => s is GameIndexHostedService);
        Assert.True(loaderIndex >= 0 && loaderIndex < gameIndexPos,
            $"Expected SportsChannelOverrideLoaderHostedService ({loaderIndex}) before GameIndexHostedService ({gameIndexPos}).");

        var directRefresher = provider.GetRequiredService<SportsCatalogRefresher>();
        var hostedRefresher = Assert.Single(hostedServices.OfType<SportsCatalogRefresher>());
        Assert.Same(directRefresher, hostedRefresher);
    }

    [Fact]
    public async Task GameIndexHostedService_FirstBuildEnsuresOverridesLoaded_RegardlessOfLoaderRegistration()
    {
        var clock = new ManualTimeProvider(BaseNow);
        var persistence = new SeededOverridePersistence(
            new StoredSportsChannelOverrideDocument(
                "alpha",
                Revision: 3,
                DocumentJson: """[{"channelId":"alpha:101","channelName":"Feed","kind":"network","networkKey":"espn"}]""",
                UpdatedAt: "2026-12-03T00:00:00Z",
                UpdatedBy: "root"));
        var overrideStore = new SportsChannelOverrideStore(
            persistence,
            NullLogger<SportsChannelOverrideStore>.Instance);

        long observedRevisionDuringFirstBuild = -1;
        var espnClientFactory = new SingleHandlerHttpClientFactory(new StaticHttpHandler(EmptyEspnScoreboardJson));
        using var leagueSchedules = new LeagueScheduleService(
            espnClientFactory,
            NullLogger<LeagueScheduleService>.Instance,
            scoreboardBaseUrl: "http://espn.test",
            timeProvider: clock,
            optionsProvider: () => new SportsOptions { ScheduleDays = 1 });

        var guideSource = new CallbackGameGuideSource(() =>
        {
            if (observedRevisionDuringFirstBuild < 0)
            {
                observedRevisionDuringFirstBuild = overrideStore.GetSnapshot("alpha").Revision;
            }
        });

        var gameIndex = new GameIndex(
            leagueSchedules,
            guideSource,
            teamarrSource: null,
            NullLogger<GameIndex>.Instance,
            clock,
            () => new SportsOptions { ScheduleDays = 1 });

        using var service = new GameIndexHostedService(
            gameIndex,
            NullLogger<GameIndexHostedService>.Instance,
            timeProvider: clock,
            overrideStore: overrideStore);

        var rebuilt = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        service.IndexRebuilt += (_, _) => rebuilt.TrySetResult();

        await service.StartAsync(CancellationToken.None);
        try
        {
            await rebuilt.Task.WaitAsync(GateTimeout);
            Assert.Equal(3L, observedRevisionDuringFirstBuild);
            Assert.Equal(1, persistence.ListCalls);
        }
        finally
        {
            await service.StopAsync(CancellationToken.None);
        }
    }

    [Fact]
    public async Task GameIndexHostedService_FailedOverrideLoad_StillStartsAndLogsWarning()
    {
        var clock = new ManualTimeProvider(BaseNow);
        var overrideStore = new SportsChannelOverrideStore(
            new FailingOverridePersistence(),
            NullLogger<SportsChannelOverrideStore>.Instance);
        var logger = new CapturingLogger<GameIndexHostedService>();

        var espnClientFactory = new SingleHandlerHttpClientFactory(new StaticHttpHandler(EmptyEspnScoreboardJson));
        using var leagueSchedules = new LeagueScheduleService(
            espnClientFactory,
            NullLogger<LeagueScheduleService>.Instance,
            scoreboardBaseUrl: "http://espn.test",
            timeProvider: clock,
            optionsProvider: () => new SportsOptions { ScheduleDays = 1 });

        var gameIndex = new GameIndex(
            leagueSchedules,
            new EmptyGameGuideSource(),
            teamarrSource: null,
            NullLogger<GameIndex>.Instance,
            clock,
            () => new SportsOptions { ScheduleDays = 1 });

        using var service = new GameIndexHostedService(
            gameIndex,
            logger,
            timeProvider: clock,
            overrideStore: overrideStore);

        var rebuilt = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        service.IndexRebuilt += (_, _) => rebuilt.TrySetResult();

        await service.StartAsync(CancellationToken.None);
        try
        {
            await rebuilt.Task.WaitAsync(GateTimeout);
            Assert.NotNull(gameIndex.Current);
            Assert.Equal(1, gameIndex.Current!.BuildSequence);
            Assert.Contains(
                logger.Entries,
                entry => entry.Level == LogLevel.Warning
                    && entry.Message.Contains("overrides", StringComparison.OrdinalIgnoreCase));
        }
        finally
        {
            await service.StopAsync(CancellationToken.None);
        }
    }

    private const string EmptyTeamarrJson = """{"total":0,"channels":[]}""";
    private const string EmptyEspnScoreboardJson = """{"events":[]}""";

    private GameIndexHarness CreateGameIndexHarness(
        ManualTimeProvider clock,
        GatedHttpHandler teamarrHandler,
        bool startLoaded = true,
        ILogger<GameIndexHostedService>? logger = null)
    {
        var espnClientFactory = new SingleHandlerHttpClientFactory(new StaticHttpHandler(EmptyEspnScoreboardJson));
        var leagueSchedules = new LeagueScheduleService(
            espnClientFactory,
            NullLogger<LeagueScheduleService>.Instance,
            scoreboardBaseUrl: "http://espn.test",
            timeProvider: clock,
            optionsProvider: () => new SportsOptions { ScheduleDays = 1 });

        var guideSource = new EmptyGameGuideSource();
        var backends = CreateRegistry(("alpha", "Alpha"));
        var channelCatalog = new TrackingChannelCatalog();
        var guideIndex = new TrackingGuideIndex();
        var teamCatalog = new FakeTeamCatalogProvider(startLoaded);

        var teamarrClient = new HttpClient(teamarrHandler) { BaseAddress = new Uri("http://teamarr.test/") };
        var teamarrSource = new TeamarrEventChannelSource(teamarrClient, backends, channelCatalog);

        var gameIndex = new GameIndex(
            leagueSchedules,
            guideSource,
            teamarrSource,
            NullLogger<GameIndex>.Instance,
            clock,
            () => new SportsOptions { ScheduleDays = 1 });

        var service = new GameIndexHostedService(
            gameIndex,
            logger ?? NullLogger<GameIndexHostedService>.Instance,
            teamarrSource,
            guideIndex,
            channelCatalog,
            teamCatalog,
            clock);

        return new GameIndexHarness(
            leagueSchedules,
            teamarrClient,
            gameIndex,
            service,
            guideIndex,
            channelCatalog,
            teamCatalog);
    }

    private RefresherHarness CreateRefresherHarness(
        ManualTimeProvider refresherClock,
        ManualTimeProvider espnClock,
        WaveGatedHttpHandler espnHandler,
        GameIndex? existingGameIndex = null,
        GameIndexHostedService? gameIndexHostedService = null)
    {
        LeagueScheduleService? ownedIndexSchedules = null;
        var gameIndex = existingGameIndex;
        if (gameIndex is null)
        {
            ownedIndexSchedules = new LeagueScheduleService(
                new SingleHandlerHttpClientFactory(new StaticHttpHandler(EmptyEspnScoreboardJson)),
                NullLogger<LeagueScheduleService>.Instance,
                scoreboardBaseUrl: "http://espn-index.test",
                timeProvider: espnClock,
                optionsProvider: () => new SportsOptions { ScheduleDays = 1 });
            gameIndex = new GameIndex(
                ownedIndexSchedules,
                new EmptyGameGuideSource(),
                teamarrSource: null,
                NullLogger<GameIndex>.Instance,
                espnClock,
                () => new SportsOptions { ScheduleDays = 1 });
        }

        var catalogSchedules = new LeagueScheduleService(
            new SingleHandlerHttpClientFactory(espnHandler),
            NullLogger<LeagueScheduleService>.Instance,
            scoreboardBaseUrl: "http://espn-catalog.test",
            timeProvider: espnClock,
            optionsProvider: () => new SportsOptions { ScheduleDays = 1 });

        var spySource = new SpyGameChannelSource(gameIndex);
        var catalog = new ScheduleCatalog(
            catalogSchedules,
            NullLogger<ScheduleCatalog>.Instance,
            dataDirectory: _tempDir,
            timeProvider: espnClock,
            optionsProvider: () => new SportsOptions { ScheduleDays = 1, DataDirectory = _tempDir },
            channelSource: spySource);

        var refresher = new SportsCatalogRefresher(
            gameIndex,
            catalog,
            NullLogger<SportsCatalogRefresher>.Instance,
            gameIndexHostedService,
            refresherClock);

        return new RefresherHarness(
            ownedIndexSchedules,
            catalogSchedules,
            gameIndex,
            spySource,
            catalog,
            refresher);
    }

    private static IBackendRegistry CreateRegistry(params (string Id, string Name)[] backends)
        => new FileBackendRegistry(backends.Select(b => new DispatcharrBackendConfig(
            b.Id,
            b.Name,
            "http://127.0.0.1:1",
            $"/tmp/{b.Id}.key",
            1)));

    private static DispatcharrChannel CreateRawChannel(int id, double number, string name, int groupId)
        => new(
            Id: id,
            Uuid: $"uuid-{id}",
            ChannelNumber: number,
            Name: name,
            TvgId: $"tvg-{id}",
            EpgDataId: null,
            ChannelGroupId: groupId,
            LogoId: null,
            HiddenFromOutput: false,
            IsAdult: false,
            CatchupDays: 0,
            AutoCreated: false,
            EffectiveName: name,
            EffectiveChannelNumber: number,
            EffectiveChannelGroupId: groupId,
            EffectiveLogoId: null,
            EffectiveTvgId: $"tvg-{id}",
            EffectiveEpgDataId: null);

    private sealed class CallbackGameGuideSource(Action onGetChannels) : IGameGuideSource
    {
        public IReadOnlyList<GameGuideChannel> GetChannels()
        {
            onGetChannels();
            return [];
        }

        public IReadOnlyList<GameGuideProgramme> GetProgrammes(DateTimeOffset fromUtc, DateTimeOffset toUtc) => [];
    }

    private sealed class SeededOverridePersistence(params StoredSportsChannelOverrideDocument[] docs)
        : ISportsChannelOverridePersistence
    {
        private int _listCalls;
        public int ListCalls => Volatile.Read(ref _listCalls);

        public Task<IReadOnlyList<StoredSportsChannelOverrideDocument>> ListSportsChannelOverrideDocumentsAsync(
            CancellationToken cancellationToken = default)
        {
            Interlocked.Increment(ref _listCalls);
            return Task.FromResult<IReadOnlyList<StoredSportsChannelOverrideDocument>>(docs);
        }

        public Task<StoredSportsChannelOverrideDocument?> GetSportsChannelOverrideDocumentAsync(
            string backendId,
            CancellationToken cancellationToken = default)
            => Task.FromResult(docs.FirstOrDefault(d => d.BackendId == backendId));

        public Task<ReplaceSportsChannelOverridesResult> ReplaceSportsChannelOverridesAsync(
            ReplaceSportsChannelOverridesCommand command,
            CancellationToken cancellationToken = default)
            => throw new NotSupportedException();
    }

    private sealed class FailingOverridePersistence : ISportsChannelOverridePersistence
    {
        public Task<IReadOnlyList<StoredSportsChannelOverrideDocument>> ListSportsChannelOverrideDocumentsAsync(
            CancellationToken cancellationToken = default)
            => throw new InvalidOperationException("Simulated SQLite read failure");

        public Task<StoredSportsChannelOverrideDocument?> GetSportsChannelOverrideDocumentAsync(
            string backendId,
            CancellationToken cancellationToken = default)
            => throw new InvalidOperationException("Simulated SQLite read failure");

        public Task<ReplaceSportsChannelOverridesResult> ReplaceSportsChannelOverridesAsync(
            ReplaceSportsChannelOverridesCommand command,
            CancellationToken cancellationToken = default)
            => throw new NotSupportedException();
    }

    private sealed class GameIndexHarness : IDisposable
    {
        private readonly LeagueScheduleService _schedules;
        private readonly HttpClient _teamarrClient;
        private readonly object _gate = new();
        private readonly List<(int Target, TaskCompletionSource Tcs)> _waiters = [];
        private int _rebuiltCount;

        public GameIndexHarness(
            LeagueScheduleService schedules,
            HttpClient teamarrClient,
            GameIndex gameIndex,
            GameIndexHostedService service,
            TrackingGuideIndex guideIndex,
            TrackingChannelCatalog channelCatalog,
            FakeTeamCatalogProvider teamCatalog)
        {
            _schedules = schedules;
            _teamarrClient = teamarrClient;
            GameIndex = gameIndex;
            Service = service;
            GuideIndex = guideIndex;
            ChannelCatalog = channelCatalog;
            TeamCatalog = teamCatalog;

            Service.IndexRebuilt += OnRebuilt;
        }

        public GameIndex GameIndex { get; }
        public GameIndexHostedService Service { get; }
        public TrackingGuideIndex GuideIndex { get; }
        public TrackingChannelCatalog ChannelCatalog { get; }
        public FakeTeamCatalogProvider TeamCatalog { get; }
        public int RebuiltCount => Volatile.Read(ref _rebuiltCount);

        public Task WaitForBuildCountAsync(int expectedCount)
        {
            lock (_gate)
            {
                if (_rebuiltCount >= expectedCount)
                {
                    return Task.CompletedTask;
                }

                var tcs = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                _waiters.Add((expectedCount, tcs));
                return tcs.Task;
            }
        }

        private void OnRebuilt(object? sender, EventArgs args)
        {
            List<TaskCompletionSource>? toComplete = null;
            lock (_gate)
            {
                _rebuiltCount++;
                for (var i = _waiters.Count - 1; i >= 0; i--)
                {
                    if (_rebuiltCount >= _waiters[i].Target)
                    {
                        toComplete ??= [];
                        toComplete.Add(_waiters[i].Tcs);
                        _waiters.RemoveAt(i);
                    }
                }
            }

            if (toComplete is not null)
            {
                foreach (var tcs in toComplete)
                {
                    tcs.TrySetResult();
                }
            }
        }

        public void Dispose()
        {
            Service.IndexRebuilt -= OnRebuilt;
            Service.Dispose();
            _teamarrClient.Dispose();
            _schedules.Dispose();
        }
    }

    private sealed class RefresherHarness : IDisposable
    {
        private readonly LeagueScheduleService? _ownedIndexSchedules;
        private readonly LeagueScheduleService _catalogSchedules;
        private readonly object _gate = new();
        private readonly List<(long Target, TaskCompletionSource Tcs)> _waiters = [];

        public RefresherHarness(
            LeagueScheduleService? ownedIndexSchedules,
            LeagueScheduleService catalogSchedules,
            GameIndex gameIndex,
            SpyGameChannelSource channelSource,
            ScheduleCatalog catalog,
            SportsCatalogRefresher refresher)
        {
            _ownedIndexSchedules = ownedIndexSchedules;
            _catalogSchedules = catalogSchedules;
            GameIndex = gameIndex;
            ChannelSource = channelSource;
            Catalog = catalog;
            Refresher = refresher;

            Catalog.Updated += OnCatalogUpdated;
        }

        public GameIndex GameIndex { get; }
        public SpyGameChannelSource ChannelSource { get; }
        public ScheduleCatalog Catalog { get; }
        public SportsCatalogRefresher Refresher { get; }

        public Task WaitForCatalogGenerationAsync(long targetGeneration)
        {
            lock (_gate)
            {
                if (Catalog.Generation >= targetGeneration)
                {
                    return Task.CompletedTask;
                }

                var tcs = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                _waiters.Add((targetGeneration, tcs));
                return tcs.Task;
            }
        }

        private void OnCatalogUpdated()
        {
            var generation = Catalog.Generation;
            List<TaskCompletionSource>? toComplete = null;
            lock (_gate)
            {
                for (var i = _waiters.Count - 1; i >= 0; i--)
                {
                    if (generation >= _waiters[i].Target)
                    {
                        toComplete ??= [];
                        toComplete.Add(_waiters[i].Tcs);
                        _waiters.RemoveAt(i);
                    }
                }
            }

            if (toComplete is not null)
            {
                foreach (var tcs in toComplete)
                {
                    tcs.TrySetResult();
                }
            }
        }

        public void Dispose()
        {
            Catalog.Updated -= OnCatalogUpdated;
            Refresher.Dispose();
            Catalog.Dispose();
            _catalogSchedules.Dispose();
            _ownedIndexSchedules?.Dispose();
        }
    }

    private sealed class RequestGate
    {
        private readonly TaskCompletionSource _entered = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly TaskCompletionSource _release = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public Task Entered => _entered.Task;
        public Task ReleaseTask => _release.Task;

        public void MarkEntered() => _entered.TrySetResult();
        public void Release() => _release.TrySetResult();
    }

    private sealed class GatedHttpHandler(string json) : HttpMessageHandler
    {
        private readonly ConcurrentQueue<RequestGate> _gates = new();
        private int _totalRequests;
        private int _active;
        private int _maxConcurrency;

        public int TotalRequests => Volatile.Read(ref _totalRequests);
        public int MaxConcurrency => Volatile.Read(ref _maxConcurrency);

        public RequestGate EnqueueGate()
        {
            var gate = new RequestGate();
            _gates.Enqueue(gate);
            return gate;
        }

        protected override async Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request,
            CancellationToken cancellationToken)
        {
            Interlocked.Increment(ref _totalRequests);
            var active = Interlocked.Increment(ref _active);
            UpdateMax(ref _maxConcurrency, active);
            try
            {
                if (_gates.TryDequeue(out var gate))
                {
                    gate.MarkEntered();
                    await gate.ReleaseTask.WaitAsync(cancellationToken).ConfigureAwait(false);
                }

                return new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent(json, Encoding.UTF8, "application/json"),
                };
            }
            finally
            {
                Interlocked.Decrement(ref _active);
            }
        }

        private static void UpdateMax(ref int target, int candidate)
        {
            while (true)
            {
                var current = Volatile.Read(ref target);
                if (candidate <= current)
                {
                    return;
                }

                if (Interlocked.CompareExchange(ref target, candidate, current) == current)
                {
                    return;
                }
            }
        }
    }

    private sealed class WaveGatedHttpHandler(string json) : HttpMessageHandler
    {
        private RequestGate? _activeWave;

        public RequestGate ArmWave()
        {
            var gate = new RequestGate();
            Volatile.Write(ref _activeWave, gate);
            return gate;
        }

        protected override async Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request,
            CancellationToken cancellationToken)
        {
            var gate = Interlocked.Exchange(ref _activeWave, null);
            if (gate is not null)
            {
                gate.MarkEntered();
                await gate.ReleaseTask.WaitAsync(cancellationToken).ConfigureAwait(false);
            }

            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(json, Encoding.UTF8, "application/json"),
            };
        }
    }

    private sealed class StaticHttpHandler(string json) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request,
            CancellationToken cancellationToken)
            => Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(json, Encoding.UTF8, "application/json"),
            });
    }

    private sealed class SingleHandlerHttpClientFactory(HttpMessageHandler handler) : IHttpClientFactory
    {
        public HttpClient CreateClient(string name) => new(handler, disposeHandler: false);
    }

    private sealed class EmptyGameGuideSource : IGameGuideSource
    {
        public IReadOnlyList<GameGuideChannel> GetChannels() => [];
        public IReadOnlyList<GameGuideProgramme> GetProgrammes(DateTimeOffset fromUtc, DateTimeOffset toUtc) => [];
    }

    private sealed class SpyGameChannelSource(GameIndex inner) : IGameChannelSource
    {
        private int _calls;

        public int GetGamesCalls => Volatile.Read(ref _calls);

        public IReadOnlyList<ChannelGame> GetGames(DateTimeOffset from, DateTimeOffset to)
        {
            Interlocked.Increment(ref _calls);
            return inner.GetGames(from, to);
        }
    }

    private sealed class TrackingChannelCatalog : IChannelCatalog
    {
        private event EventHandler<ChannelCatalogSnapshotChangedEventArgs>? _snapshotChanged;
        private int _subscriberCount;

        public int SubscriberCount => Volatile.Read(ref _subscriberCount);

        public event EventHandler<ChannelCatalogSnapshotChangedEventArgs>? SnapshotChanged
        {
            add
            {
                if (value is not null)
                {
                    _snapshotChanged += value;
                    Interlocked.Increment(ref _subscriberCount);
                }
            }
            remove
            {
                if (value is not null)
                {
                    _snapshotChanged -= value;
                    Interlocked.Decrement(ref _subscriberCount);
                }
            }
        }

        public void RaiseSnapshotChanged(string backendId, string etag)
            => _snapshotChanged?.Invoke(this, new ChannelCatalogSnapshotChangedEventArgs(backendId, etag, BaseNow));

        public ChannelCatalogSnapshot? GetSnapshot(string backendId) => null;
        public Task<ChannelCatalogSnapshot?> GetSnapshotAsync(string backendId, CancellationToken cancellationToken = default)
            => Task.FromResult<ChannelCatalogSnapshot?>(null);
        public Task<CatalogRefreshResult> RefreshBackendAsync(string backendId, CancellationToken cancellationToken = default)
            => Task.FromResult(new CatalogRefreshResult(false, null, "unused"));
    }

    private sealed class TrackingGuideIndex : IGuideIndex
    {
        private event EventHandler<GuideRefreshedEventArgs>? _guideRefreshed;
        private int _subscriberCount;

        public int SubscriberCount => Volatile.Read(ref _subscriberCount);

        public event EventHandler<GuideRefreshedEventArgs>? GuideRefreshed
        {
            add
            {
                if (value is not null)
                {
                    _guideRefreshed += value;
                    Interlocked.Increment(ref _subscriberCount);
                }
            }
            remove
            {
                if (value is not null)
                {
                    _guideRefreshed -= value;
                    Interlocked.Decrement(ref _subscriberCount);
                }
            }
        }

        public void RaiseRefreshed(string backendId = "alpha")
            => _guideRefreshed?.Invoke(this, new GuideRefreshedEventArgs(backendId, "etag", BaseNow));

        public GuideBackendSnapshot? GetSnapshot(string backendId) => null;
        public Task<GuideBackendSnapshot?> GetSnapshotAsync(string backendId, CancellationToken cancellationToken = default)
            => Task.FromResult<GuideBackendSnapshot?>(null);
        public IReadOnlyList<GuideProgramme> GetChannelProgrammes(string backendId, int channelId, DateTimeOffset start, DateTimeOffset end) => [];
        public IReadOnlyDictionary<int, IReadOnlyList<GuideProgramme>> QueryWindow(string backendId, DateTimeOffset start, DateTimeOffset end, IReadOnlyList<int> channelIds)
            => new Dictionary<int, IReadOnlyList<GuideProgramme>>();
        public IEnumerable<ChannelGuideProgrammes> EnumerateWindow(string backendId, DateTimeOffset start, DateTimeOffset end) => [];
        public (GuideProgramme? Current, GuideProgramme? Next) GetCurrentAndNext(string backendId, int channelId, DateTimeOffset asOf) => (null, null);
    }

    private sealed class FakeTeamCatalogProvider : ISportsTeamCatalogProvider
    {
        private readonly TaskCompletionSource _loaded = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private event EventHandler? _changed;
        private int _subscriberCount;

        public FakeTeamCatalogProvider(bool startLoaded = true)
        {
            if (startLoaded)
            {
                _loaded.TrySetResult();
            }
        }

        public int SubscriberCount => Volatile.Read(ref _subscriberCount);

        public SportsTeamCatalog Current { get; private set; } = SportsTeamCatalog.Empty;

        public Task Loaded => _loaded.Task;

        public event EventHandler? Changed
        {
            add
            {
                if (value is not null)
                {
                    _changed += value;
                    Interlocked.Increment(ref _subscriberCount);
                }
            }
            remove
            {
                if (value is not null)
                {
                    _changed -= value;
                    Interlocked.Decrement(ref _subscriberCount);
                }
            }
        }

        public void CompleteLoaded() => _loaded.TrySetResult();

        public void RaiseChanged()
        {
            Current = new SportsTeamCatalog(Current.Revision + 1, Current.Teams);
            _changed?.Invoke(this, EventArgs.Empty);
        }
    }

    private sealed class StubDispatcharrClient : IDispatcharrClient
    {
        private readonly Dictionary<string, (IReadOnlyList<DispatcharrCategory> Categories, IReadOnlyList<DispatcharrChannel> Channels, bool Fail)> _backends =
            new(StringComparer.Ordinal);

        public void SetBackend(
            string backendId,
            IReadOnlyList<DispatcharrCategory> categories,
            IReadOnlyList<DispatcharrChannel> channels)
            => _backends[backendId] = (categories, channels, false);

        public void FailBackend(string backendId)
        {
            if (_backends.TryGetValue(backendId, out var existing))
            {
                _backends[backendId] = (existing.Categories, existing.Channels, true);
            }
        }

        public Task<IReadOnlyList<DispatcharrCategory>> GetCategoriesAsync(
            DispatcharrBackendConfig backend,
            CancellationToken cancellationToken = default)
        {
            var entry = _backends[backend.Id];
            if (entry.Fail)
            {
                throw new HttpRequestException("Simulated backend outage");
            }

            return Task.FromResult(entry.Categories);
        }

        public Task<IReadOnlyList<DispatcharrChannel>> GetChannelsAsync(
            DispatcharrBackendConfig backend,
            int profileId,
            CancellationToken cancellationToken = default)
        {
            var entry = _backends[backend.Id];
            if (entry.Fail)
            {
                throw new HttpRequestException("Simulated backend outage");
            }

            return Task.FromResult(entry.Channels);
        }

        public Task<DispatcharrUser?> GetUserByUsernameAsync(DispatcharrBackendConfig backend, string username, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task<DispatcharrUser?> GetUserByIdAsync(DispatcharrBackendConfig backend, int userId, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task<DispatcharrUser> CreateUserAsync(DispatcharrBackendConfig backend, DispatcharrCreateUserRequest request, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task<DispatcharrUser> UpdateUserAsync(DispatcharrBackendConfig backend, int userId, DispatcharrUpdateUserRequest request, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task<string> GenerateApiKeyAsync(DispatcharrBackendConfig backend, int userId, string? fallbackUsername = null, string? fallbackPassword = null, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task RevokeApiKeyAsync(DispatcharrBackendConfig backend, int userId, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task<DispatcharrGridResult> GetGridAsync(DispatcharrBackendConfig backend, DateTimeOffset start, DateTimeOffset end, int profileId, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task<IReadOnlyList<DispatcharrCurrentProgram>> GetCurrentProgramsAsync(DispatcharrBackendConfig backend, IReadOnlyList<string>? channelUuids = null, IReadOnlyList<int>? epgDataIds = null, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task<DispatcharrLogoResult?> GetLogoAsync(DispatcharrBackendConfig backend, int logoId, CancellationToken cancellationToken = default) => throw new NotSupportedException();
    }

    private sealed class CapturingLogger<T> : ILogger<T>
    {
        private readonly ConcurrentQueue<(LogLevel Level, string Message)> _entries = new();

        public IReadOnlyList<(LogLevel Level, string Message)> Entries => _entries.ToArray();

        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(
            LogLevel logLevel,
            EventId eventId,
            TState state,
            Exception? exception,
            Func<TState, Exception?, string> formatter)
            => _entries.Enqueue((logLevel, formatter(state, exception)));
    }

    private sealed class FakeHostEnvironment(string environmentName) : IHostEnvironment
    {
        public string EnvironmentName { get; set; } = environmentName;
        public string ApplicationName { get; set; } = "Grainwave.LiveGateway.Tests";
        public string ContentRootPath { get; set; } = AppContext.BaseDirectory;
        public IFileProvider ContentRootFileProvider { get; set; } = new NullFileProvider();
    }

    private sealed class UnusedSportsTeamStore : ISportsTeamStore
    {
        public Task<int> MigrateFollowKeysAsync(CancellationToken cancellationToken = default)
            => throw new NotSupportedException();

        public Task<StoredSportsTeamCatalog> GetSportsTeamCatalogAsync(CancellationToken cancellationToken = default)
            => throw new NotSupportedException();

        public Task<ReplaceLeagueTeamsResult> ReplaceLeagueTeamsAsync(
            string league,
            IReadOnlyList<StoredSportsTeam> teams,
            CancellationToken cancellationToken = default)
            => throw new NotSupportedException();
    }

    private sealed class ManualTimeProvider(DateTimeOffset startUtc) : TimeProvider
    {
        private readonly object _lock = new();
        private readonly List<ManualTimer> _timers = [];
        private readonly List<(int Target, TaskCompletionSource Tcs)> _timerWaiters = [];
        private DateTimeOffset _now = startUtc;

        public override DateTimeOffset GetUtcNow()
        {
            lock (_lock)
            {
                return _now;
            }
        }

        public Task WaitForTimerCountAsync(int expectedCount)
        {
            lock (_lock)
            {
                if (_timers.Count >= expectedCount)
                {
                    return Task.CompletedTask;
                }

                var tcs = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                _timerWaiters.Add((expectedCount, tcs));
                return tcs.Task;
            }
        }

        public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period)
        {
            var timer = new ManualTimer(this, callback, state, dueTime, period);
            List<TaskCompletionSource>? toNotify = null;
            lock (_lock)
            {
                _timers.Add(timer);
                for (var i = _timerWaiters.Count - 1; i >= 0; i--)
                {
                    if (_timers.Count >= _timerWaiters[i].Target)
                    {
                        toNotify ??= [];
                        toNotify.Add(_timerWaiters[i].Tcs);
                        _timerWaiters.RemoveAt(i);
                    }
                }
            }

            if (toNotify is not null)
            {
                foreach (var tcs in toNotify)
                {
                    tcs.TrySetResult();
                }
            }

            return timer;
        }

        public void Advance(TimeSpan by)
        {
            List<(TimerCallback Callback, object? State)> toFire = [];
            lock (_lock)
            {
                _now = _now.Add(by);
                foreach (var timer in _timers)
                {
                    timer.CollectDue(_now, toFire);
                }
            }

            foreach (var (callback, state) in toFire)
            {
                callback(state);
            }
        }

        private void Remove(ManualTimer timer)
        {
            lock (_lock)
            {
                _timers.Remove(timer);
            }
        }

        private sealed class ManualTimer : ITimer
        {
            private readonly ManualTimeProvider _owner;
            private readonly TimerCallback _callback;
            private readonly object? _state;
            private DateTimeOffset? _nextFire;
            private TimeSpan _period;
            private bool _disposed;

            public ManualTimer(
                ManualTimeProvider owner,
                TimerCallback callback,
                object? state,
                TimeSpan dueTime,
                TimeSpan period)
            {
                _owner = owner;
                _callback = callback;
                _state = state;
                Apply(dueTime, period, owner.GetUtcNow());
            }

            public bool Change(TimeSpan dueTime, TimeSpan period)
            {
                lock (_owner._lock)
                {
                    if (_disposed)
                    {
                        return false;
                    }

                    Apply(dueTime, period, _owner._now);
                    return true;
                }
            }

            public void CollectDue(DateTimeOffset now, List<(TimerCallback, object?)> toFire)
            {
                if (_disposed || _nextFire is null || now < _nextFire.Value)
                {
                    return;
                }

                toFire.Add((_callback, _state));
                if (_period > TimeSpan.Zero && _period != Timeout.InfiniteTimeSpan)
                {
                    _nextFire = _nextFire.Value.Add(_period);
                }
                else
                {
                    _nextFire = null;
                }
            }

            public void Dispose()
            {
                _disposed = true;
                _nextFire = null;
                _owner.Remove(this);
            }

            public ValueTask DisposeAsync()
            {
                Dispose();
                return ValueTask.CompletedTask;
            }

            private void Apply(TimeSpan dueTime, TimeSpan period, DateTimeOffset now)
            {
                _period = period;
                _nextFire = dueTime == Timeout.InfiniteTimeSpan
                    ? null
                    : now.Add(dueTime);
            }
        }
    }
}
