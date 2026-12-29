// SPDX-License-Identifier: AGPL-3.0-or-later
using System.Collections.Concurrent;
using System.Globalization;
using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using Grainwave.LiveGateway.Auth;
using Grainwave.LiveGateway.Backends;
using Grainwave.LiveGateway.Catalog;
using Grainwave.LiveGateway.Configuration;
using Grainwave.LiveGateway.Dvr;
using Grainwave.LiveGateway.Endpoints;
using Grainwave.LiveGateway.Providers;
using Grainwave.LiveGateway.Provisioning;
using Grainwave.LiveGateway.Storage;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace Grainwave.LiveGateway.Tests;

/// <summary>
/// Step 6c provider-list recording reconciliation: keeping limited users' scheduled
/// recordings on allowed channels (moving to copies or back to source, preserving times
/// without sending custom_properties, waiting when denied far from start or while a copy is
/// missing, cancelling with audit close to start, leaving in-progress/unlimited/unowned/finished
/// recordings untouched, running again shortly while one that starts soon is unsettled, locking against concurrent cancels/reschedules/list changes, isolating
/// per-recording failures, and hosted-service refresh signalling).
/// </summary>
public sealed class ProviderRecordingReconcilerTests : IDisposable
{
    private const int PublicPort = 18996;
    private const int AdminPort = 18997;

    private const string AliceToken = "synthetic-alice-token";
    private const string BackendAdminKey = "synthetic-alpha-admin-key-recmove";
    private const string BackendBaseUrl = "http://127.0.0.1:19192";

    private static readonly SiloAccount AliceAccount = new("42", "alice", "user", null);

    private static readonly IReadOnlyList<DispatcharrProviderConfig> AlphaProviders =
    [
        new("xtream", "Xtream Live", [2]),
        new("primehub-backup", "PrimeHub Backup", [3]),
        new("bluefire", "BlueFire", [4]),
    ];

    private static readonly ProviderList BluefireOnly = ProviderList.Create(["bluefire"]);
    private static readonly ProviderList XtreamOnly = ProviderList.Create(["xtream"]);

    private readonly string _tempDir = CreateTempDir();
    private readonly string _alphaKeyFile;
    private readonly string _signingKeyFile;
    private readonly string _backendsFile;

    public ProviderRecordingReconcilerTests()
    {
        _alphaKeyFile = Path.Combine(_tempDir, "alpha-admin.key");
        File.WriteAllText(_alphaKeyFile, BackendAdminKey + "\n");
        _signingKeyFile = Path.Combine(_tempDir, "stream-signing.key");
        _backendsFile = WriteBackendsFile(new DispatcharrBackendConfig(
            "alpha",
            "Alpha",
            BackendBaseUrl,
            _alphaKeyFile,
            ChannelProfileId: 1,
            Providers: AlphaProviders));
    }

    [Fact]
    public async Task Reconcile_MovesScheduledRecordingToCopy_PreservesIdTimesAndSourceChannel_AndOmitsCustomProperties()
    {
        var clock = new MutableTimeProvider(new DateTimeOffset(2026, 12, 28, 12, 0, 0, TimeSpan.Zero));
        var backend = new FakeDispatcharrServer();
        var catalog = CreateCatalog("alpha", 101, 102);
        var resolver = new StubProviderChannelResolver((_, _, channelId) => channelId switch
        {
            101 => ProviderChannelResolution.Copy(9001, "20"),
            102 => ProviderChannelResolution.Copy(9002, "21"),
            _ => ProviderChannelResolution.Denied,
        });

        using var factory = CreateFactory(backend.HandleAsync, clock, catalog, resolver);
        await EnableUserAsync(factory, "42", "alice", "alpha");
        await SetUserProviderListAsync(factory, "42", BluefireOnly);

        var ownerStore = factory.Services.GetRequiredService<IRecordingOwnerStore>();
        var dvrService = factory.Services.GetRequiredService<DvrService>();
        var now = clock.GetUtcNow();

        // Recording 1: padded start (5m early) and padded end (10m late), with source_channel_id = 101.
        var progStart = now.AddHours(2);
        var progEnd = now.AddHours(3);
        var recStart = progStart.AddMinutes(-5);
        var recEnd = progEnd.AddMinutes(10);
        var rec1 = backend.SeedRecording(101, recStart, recEnd, status: "scheduled", title: "Big Game");
        await ownerStore.AddRecordingOwnerAsync($"alpha:{rec1}", "alpha", "42", progStart, progEnd, 5, 10, sourceChannelId: 101);

        // Recording 2: legacy pre-010 row with NULL source_channel_id on channel 102.
        var rec2 = backend.SeedRecording(102, now.AddHours(4), now.AddHours(5), status: "scheduled", title: "Legacy Show");
        await ownerStore.AddRecordingOwnerAsync($"alpha:{rec2}", "alpha", "42", now.AddHours(4), now.AddHours(5), 0, 0, sourceChannelId: null);

        var result = await dvrService.ReconcileLimitedRecordingsAsync("alpha");
        Assert.Equal(2, result.Moved);
        Assert.Equal(0, result.Cancelled);
        Assert.Equal(0, result.Failed);

        // Both moved to their copy channels in Dispatcharr while preserving recording ids and exact times.
        Assert.Equal(9001, backend.TryGetStored(rec1)?.ChannelId);
        Assert.Equal(recStart, backend.TryGetStored(rec1)?.Start);
        Assert.Equal(recEnd, backend.TryGetStored(rec1)?.End);
        Assert.Equal(9002, backend.TryGetStored(rec2)?.ChannelId);

        // PATCH payload sent exact start/end times and never sent custom_properties.
        var patch1 = Assert.Single(backend.ObservedPatchBodies, p => p.RecordingId == rec1);
        using (var doc = JsonDocument.Parse(patch1.RawBody))
        {
            var root = doc.RootElement;
            Assert.Equal(9001, root.GetProperty("channel").GetInt32());
            Assert.Equal(
                recStart.UtcDateTime.ToString("yyyy-MM-ddTHH:mm:ssZ", CultureInfo.InvariantCulture),
                root.GetProperty("start_time").GetString());
            Assert.Equal(
                recEnd.UtcDateTime.ToString("yyyy-MM-ddTHH:mm:ssZ", CultureInfo.InvariantCulture),
                root.GetProperty("end_time").GetString());
            Assert.False(root.TryGetProperty("custom_properties", out _));
        }

        // Legacy row backfilled source_channel_id = 102 so copy id 9002 never leaks to apps.
        var storedOwner2 = await ownerStore.FindUserRecordingAsync($"alpha:{rec2}", "42", "alpha");
        Assert.NotNull(storedOwner2);
        Assert.Equal(102, storedOwner2.SourceChannelId);

        // Public recordings list still exposes the same recording ids and source channel ids/names.
        using var alice = CreateClientForPort(factory, PublicPort, AliceToken);
        using var listRes = await alice.GetAsync("/livetv/api/v1/recordings");
        Assert.Equal(HttpStatusCode.OK, listRes.StatusCode);
        using var listDoc = JsonDocument.Parse(await listRes.Content.ReadAsStringAsync());
        var items = listDoc.RootElement.GetProperty("recordings").EnumerateArray().ToList();
        Assert.Equal(2, items.Count);
        var dto1 = Assert.Single(items, i => i.GetProperty("id").GetString() == $"alpha:{rec1}");
        Assert.Equal(101, dto1.GetProperty("channelId").GetInt32());
        Assert.Equal("Channel 101", dto1.GetProperty("channelName").GetString());
        var dto2 = Assert.Single(items, i => i.GetProperty("id").GetString() == $"alpha:{rec2}");
        Assert.Equal(102, dto2.GetProperty("channelId").GetInt32());
        Assert.Equal("Channel 102", dto2.GetProperty("channelName").GetString());
    }

    [Fact]
    public async Task Reconcile_MovesScheduledRecordingBackToSource_WhenSourceMatchesListAgain()
    {
        var clock = new MutableTimeProvider(new DateTimeOffset(2026, 12, 28, 12, 0, 0, TimeSpan.Zero));
        var backend = new FakeDispatcharrServer();
        var catalog = CreateCatalog("alpha", 101);
        var resolver = new StubProviderChannelResolver((_, _, channelId) =>
            channelId == 101
                ? ProviderChannelResolution.Source(101)
                : ProviderChannelResolution.Denied);

        using var factory = CreateFactory(backend.HandleAsync, clock, catalog, resolver);
        await EnableUserAsync(factory, "42", "alice", "alpha");
        await SetUserProviderListAsync(factory, "42", BluefireOnly);

        var ownerStore = factory.Services.GetRequiredService<IRecordingOwnerStore>();
        var dvrService = factory.Services.GetRequiredService<DvrService>();
        var now = clock.GetUtcNow();

        var start = now.AddHours(3);
        var end = now.AddHours(4);
        var recId = backend.SeedRecording(9001, start, end, status: "scheduled", title: "Returned To Source");
        await ownerStore.AddRecordingOwnerAsync($"alpha:{recId}", "alpha", "42", start, end, 0, 0, sourceChannelId: 101);

        var result = await dvrService.ReconcileLimitedRecordingsAsync("alpha");
        Assert.Equal(1, result.Moved);
        Assert.Equal(101, backend.TryGetStored(recId)?.ChannelId);
        Assert.Equal(start, backend.TryGetStored(recId)?.Start);
        Assert.Equal(end, backend.TryGetStored(recId)?.End);

        // Next reconcile sees matching channel on snapshot and makes no fresh call and no PATCH.
        resolver.ClearCalls();
        var second = await dvrService.ReconcileLimitedRecordingsAsync("alpha");
        Assert.Equal(LimitedRecordingReconcileResult.Empty, second);
        Assert.Single(resolver.SnapshotCalls);
        Assert.Empty(resolver.FreshCalls);
        Assert.Single(backend.ObservedPatchBodies);
    }

    [Fact]
    public async Task Reconcile_DeniedFarFromStartWaits_AndCopyAppearingInTimeMovesInsteadOfCancelling()
    {
        var clock = new MutableTimeProvider(new DateTimeOffset(2026, 12, 28, 12, 0, 0, TimeSpan.Zero));
        var backend = new FakeDispatcharrServer();
        var catalog = CreateCatalog("alpha", 101, 102);

        var snapshot101 = ProviderChannelResolution.Denied;
        var fresh101 = ProviderChannelResolution.Denied;
        var resolver = new StubProviderChannelResolver(
            onSnapshot: (_, _, ch) => ch switch
            {
                101 => snapshot101,
                102 => ProviderChannelResolution.Denied,
                _ => ProviderChannelResolution.Denied,
            },
            onFresh: (_, _, ch) => ch switch
            {
                101 => fresh101,
                // Copy for 102 appears between snapshot and fresh check inside the 5m window.
                102 => ProviderChannelResolution.Copy(9002, "22"),
                _ => ProviderChannelResolution.Denied,
            });

        using var factory = CreateFactory(backend.HandleAsync, clock, catalog, resolver);
        await EnableUserAsync(factory, "42", "alice", "alpha");
        await SetUserProviderListAsync(factory, "42", BluefireOnly);

        var ownerStore = factory.Services.GetRequiredService<IRecordingOwnerStore>();
        var gatewayStore = factory.Services.GetRequiredService<IGatewayStore>();
        var dvrService = factory.Services.GetRequiredService<DvrService>();
        var now = clock.GetUtcNow();

        // Recording 1 starts in 10 minutes (> 5m) and is Denied -> must wait without cancelling.
        var rec1 = backend.SeedRecording(101, now.AddMinutes(10), now.AddMinutes(70), status: "scheduled", title: "Waiting For Copy");
        await ownerStore.AddRecordingOwnerAsync($"alpha:{rec1}", "alpha", "42", now.AddMinutes(10), now.AddMinutes(70), 0, 0, sourceChannelId: 101);

        var first = await dvrService.ReconcileLimitedRecordingsAsync("alpha");
        Assert.Equal(0, first.Moved);
        Assert.Equal(0, first.Cancelled);
        Assert.Equal(1, first.Deferred);
        Assert.Equal(101, backend.TryGetStored(rec1)?.ChannelId);
        Assert.Empty(resolver.FreshCalls);
        Assert.Empty(backend.ObservedPatchBodies);
        Assert.DoesNotContain(await gatewayStore.ListAuditAsync(), a => a.Action == DvrService.ProviderCancelAuditAction);

        // Copy appears before recording 1 starts (now 4 minutes away); also seed rec2 3 minutes away whose copy appears on fresh check.
        clock.Advance(TimeSpan.FromMinutes(6));
        snapshot101 = ProviderChannelResolution.Copy(9001, "20");
        fresh101 = ProviderChannelResolution.Copy(9001, "20");

        var rec2 = backend.SeedRecording(102, clock.GetUtcNow().AddMinutes(3), clock.GetUtcNow().AddMinutes(63), status: "scheduled", title: "Just In Time Copy");
        await ownerStore.AddRecordingOwnerAsync($"alpha:{rec2}", "alpha", "42", clock.GetUtcNow().AddMinutes(3), clock.GetUtcNow().AddMinutes(63), 0, 0, sourceChannelId: 102);

        var second = await dvrService.ReconcileLimitedRecordingsAsync("alpha");
        Assert.Equal(2, second.Moved);
        Assert.Equal(0, second.Cancelled);
        Assert.Equal(9001, backend.TryGetStored(rec1)?.ChannelId);
        Assert.Equal(9002, backend.TryGetStored(rec2)?.ChannelId);
        Assert.DoesNotContain(await gatewayStore.ListAuditAsync(), a => a.Action == DvrService.ProviderCancelAuditAction);
    }

    [Fact]
    public async Task Reconcile_DeniedWithinFiveMinutesOfActualPaddedStart_CancelsDeletesOwnerWritesAuditAndLogsWarning()
    {
        var clock = new MutableTimeProvider(new DateTimeOffset(2026, 12, 28, 12, 0, 0, TimeSpan.Zero));
        var backend = new FakeDispatcharrServer();
        var catalog = CreateCatalog("alpha", 101);
        var logs = new CapturingLoggerProvider();
        var resolver = new StubProviderChannelResolver((_, _, _) => ProviderChannelResolution.Denied);

        using var factory = CreateFactory(backend.HandleAsync, clock, catalog, resolver, loggerProvider: logs);
        await EnableUserAsync(factory, "42", "alice", "alpha");
        await SetUserProviderListAsync(factory, "42", BluefireOnly);

        var ownerStore = factory.Services.GetRequiredService<IRecordingOwnerStore>();
        var gatewayStore = factory.Services.GetRequiredService<IGatewayStore>();
        var dvrService = factory.Services.GetRequiredService<DvrService>();
        var now = clock.GetUtcNow();

        // Programme starts in 8 minutes, but 5m pre-padding puts actual start at 3 minutes (<= 5m).
        var progStart = now.AddMinutes(8);
        var progEnd = now.AddMinutes(68);
        var actualStart = progStart.AddMinutes(-5);
        var recId = backend.SeedRecording(101, actualStart, progEnd, status: "scheduled", title: "Denied Match");
        await ownerStore.AddRecordingOwnerAsync($"alpha:{recId}", "alpha", "42", progStart, progEnd, 5, 0, sourceChannelId: 101);

        var result = await dvrService.ReconcileLimitedRecordingsAsync("alpha");
        Assert.Equal(0, result.Moved);
        Assert.Equal(1, result.Cancelled);
        Assert.Equal(0, result.Failed);

        // Deleted in Dispatcharr and owner row removed.
        Assert.Null(backend.TryGetStored(recId));
        Assert.Null(await ownerStore.FindUserRecordingAsync($"alpha:{recId}", "42", "alpha"));

        // Fresh check was performed before deleting.
        Assert.Equal(2, resolver.FreshCalls.Count);

        // Audit entry recorded with actor "system", user, title, channel, and reason.
        var audit = Assert.Single(
            await gatewayStore.ListAuditAsync(),
            a => a.Action == DvrService.ProviderCancelAuditAction);
        Assert.Equal("system", audit.Actor);
        Assert.Contains("alice", audit.Target, StringComparison.Ordinal);
        Assert.Contains("42", audit.Target, StringComparison.Ordinal);
        Assert.Contains("Denied Match", audit.Target, StringComparison.Ordinal);
        Assert.Contains("101", audit.Target, StringComparison.Ordinal);
        Assert.Contains("Channel 101", audit.Target, StringComparison.Ordinal);
        Assert.Contains("provider_denied", audit.Target, StringComparison.Ordinal);

        // Warning logged.
        Assert.Contains(
            logs.Snapshot(),
            m => m.StartsWith("Warning:", StringComparison.Ordinal)
                && m.Contains($"alpha:{recId}", StringComparison.Ordinal)
                && m.Contains("Denied Match", StringComparison.Ordinal));
    }

    [Fact]
    public async Task Reconcile_TemporarilyUnavailable_LeavesRecordingUntouchedAndRetriesNextRun()
    {
        var clock = new MutableTimeProvider(new DateTimeOffset(2026, 12, 28, 12, 0, 0, TimeSpan.Zero));
        var backend = new FakeDispatcharrServer();
        var catalog = CreateCatalog("alpha", 101);

        var snapshotResult = ProviderChannelResolution.TemporarilyUnavailable;
        var freshResult = ProviderChannelResolution.TemporarilyUnavailable;
        var resolver = new StubProviderChannelResolver(
            onSnapshot: (_, _, _) => snapshotResult,
            onFresh: (_, _, _) => freshResult);

        using var factory = CreateFactory(backend.HandleAsync, clock, catalog, resolver);
        await EnableUserAsync(factory, "42", "alice", "alpha");
        await SetUserProviderListAsync(factory, "42", BluefireOnly);

        var ownerStore = factory.Services.GetRequiredService<IRecordingOwnerStore>();
        var dvrService = factory.Services.GetRequiredService<DvrService>();
        var now = clock.GetUtcNow();

        var nothingYet = LimitedRecordingReconcileResult.Empty with { RetrySoon = true };
        var recId = backend.SeedRecording(101, now.AddMinutes(6), now.AddMinutes(66), status: "scheduled", title: "Transient Show");
        await ownerStore.AddRecordingOwnerAsync($"alpha:{recId}", "alpha", "42", now.AddMinutes(6), now.AddMinutes(66), 0, 0, sourceChannelId: 101);

        // 1) Snapshot TemporarilyUnavailable -> untouched, and no fresh call until 5 minutes before the start.
        Assert.Equal(nothingYet, await dvrService.ReconcileLimitedRecordingsAsync("alpha"));
        Assert.Empty(resolver.FreshCalls);
        clock.Advance(TimeSpan.FromMinutes(3));
        Assert.Equal(nothingYet, await dvrService.ReconcileLimitedRecordingsAsync("alpha"));
        Assert.Single(resolver.FreshCalls);
        Assert.Equal(101, backend.TryGetStored(recId)?.ChannelId);

        // 2) Snapshot Denied, fresh TemporarilyUnavailable -> still untouched (never cancelled!).
        snapshotResult = ProviderChannelResolution.Denied;
        freshResult = ProviderChannelResolution.TemporarilyUnavailable;
        Assert.Equal(nothingYet, await dvrService.ReconcileLimitedRecordingsAsync("alpha"));
        Assert.Equal(2, resolver.FreshCalls.Count);
        Assert.Equal(101, backend.TryGetStored(recId)?.ChannelId);
        Assert.NotNull(await ownerStore.FindUserRecordingAsync($"alpha:{recId}", "42", "alpha"));

        // 3) The snapshot is still missing, but the fresh read recovers -> moves to copy 9001.
        snapshotResult = ProviderChannelResolution.TemporarilyUnavailable;
        freshResult = ProviderChannelResolution.Copy(9001, "20");
        var run3 = await dvrService.ReconcileLimitedRecordingsAsync("alpha");
        Assert.Equal(1, run3.Moved);
        Assert.Equal(9001, backend.TryGetStored(recId)?.ChannelId);
    }

    [Fact]
    public async Task Reconcile_InProgressRecordings_AreUntouchedAndLoggedOnce_AndImminentOnesAreCancelledIfTheirChannelDoesNotFit()
    {
        var clock = new MutableTimeProvider(new DateTimeOffset(2026, 12, 28, 12, 0, 0, TimeSpan.Zero));
        var backend = new FakeDispatcharrServer();
        backend.ChannelAccounts[102] = [4, 4];
        backend.ChannelAccounts[104] = [4, 2];
        var catalog = CreateCatalog("alpha", 101, 102, 103, 104);
        var logs = new CapturingLoggerProvider();
        var resolver = new StubProviderChannelResolver((_, _, ch) => ch switch
        {
            101 => ProviderChannelResolution.Copy(9001, "20"),
            102 => ProviderChannelResolution.Copy(9002, "21"),
            103 => ProviderChannelResolution.Denied,
            104 => ProviderChannelResolution.Copy(9004, "23"),
            _ => ProviderChannelResolution.Denied,
        });

        using var factory = CreateFactory(backend.HandleAsync, clock, catalog, resolver, loggerProvider: logs);
        await EnableUserAsync(factory, "42", "alice", "alpha");
        await SetUserProviderListAsync(factory, "42", BluefireOnly);

        var ownerStore = factory.Services.GetRequiredService<IRecordingOwnerStore>();
        var gatewayStore = factory.Services.GetRequiredService<IGatewayStore>();
        var dvrService = factory.Services.GetRequiredService<DvrService>();
        var now = clock.GetUtcNow();

        // 1) In-progress recording on source 101 (now resolves to copy 9001).
        var recInProgress = backend.SeedRecording(101, now.AddMinutes(-10), now.AddMinutes(50), status: "recording", title: "Live Match", isHls: true);
        await ownerStore.AddRecordingOwnerAsync($"alpha:{recInProgress}", "alpha", "42", now.AddMinutes(-10), now.AddMinutes(50), 0, 0, sourceChannelId: 101);

        // 2) Scheduled recording starting in 20 seconds (< 30s) resolving to copy 9002 -> must not PATCH;
        //    its present channel has only allowed streams, so it may stay.
        var recImminent = backend.SeedRecording(102, now.AddSeconds(20), now.AddHours(1), status: "scheduled", title: "Imminent Show");
        await ownerStore.AddRecordingOwnerAsync($"alpha:{recImminent}", "alpha", "42", now.AddSeconds(20), now.AddHours(1), 0, 0, sourceChannelId: 102);

        // 3) Scheduled recording whose start passed 10 seconds ago and is Denied -> treat as in-progress, do not delete.
        var recPastStart = backend.SeedRecording(103, now.AddSeconds(-10), now.AddHours(1), status: "scheduled", title: "Just Started");
        await ownerStore.AddRecordingOwnerAsync($"alpha:{recPastStart}", "alpha", "42", now.AddSeconds(-10), now.AddHours(1), 0, 0, sourceChannelId: 103);

        // 4) Like 2), but its present channel has a stream of another provider.
        var recWrong = backend.SeedRecording(104, now.AddSeconds(20), now.AddHours(1), status: "scheduled", title: "Imminent On Wrong Channel");
        await ownerStore.AddRecordingOwnerAsync($"alpha:{recWrong}", "alpha", "42", now.AddSeconds(20), now.AddHours(1), 0, 0, sourceChannelId: 104);

        var run1 = await dvrService.ReconcileLimitedRecordingsAsync("alpha");
        Assert.Equal(0, run1.Moved);
        Assert.Equal(1, run1.Cancelled);
        Assert.Equal(3, run1.InProgressMismatched);

        // Run a second time: still untouched and NO duplicate warning logs.
        var run2 = await dvrService.ReconcileLimitedRecordingsAsync("alpha");
        Assert.Equal(0, run2.Moved);
        Assert.Equal(0, run2.Cancelled);
        Assert.Equal(3, run2.InProgressMismatched);

        Assert.Empty(backend.ObservedPatchBodies);
        Assert.Null(backend.TryGetStored(recWrong));
        Assert.Single(backend.ObservedRequests, r => r.Method == "DELETE");
        Assert.DoesNotContain(backend.ObservedRequests, r => r.Path.EndsWith("/stop/", StringComparison.Ordinal));
        Assert.Equal(101, backend.TryGetStored(recInProgress)?.ChannelId);
        Assert.Equal(102, backend.TryGetStored(recImminent)?.ChannelId);
        Assert.Equal(103, backend.TryGetStored(recPastStart)?.ChannelId);
        var audit = Assert.Single(await gatewayStore.ListAuditAsync(), a => a.Action == DvrService.ProviderCancelAuditAction);
        Assert.Contains("Imminent On Wrong Channel", audit.Target, StringComparison.Ordinal);

        var warnings = logs.Snapshot()
            .Where(m => m.StartsWith("Warning:", StringComparison.Ordinal)
                && m.Contains("untouched", StringComparison.Ordinal))
            .ToList();
        Assert.Equal(3, warnings.Count);
        Assert.Single(warnings, m => m.Contains($"alpha:{recInProgress}", StringComparison.Ordinal));
        Assert.Single(warnings, m => m.Contains($"alpha:{recImminent}", StringComparison.Ordinal));
        Assert.Single(warnings, m => m.Contains($"alpha:{recPastStart}", StringComparison.Ordinal));
    }

    [Fact]
    public async Task Reconcile_IgnoresUnlimitedDisabledUnownedAndFinished_WhileHandlingGroupInheritedList()
    {
        var clock = new MutableTimeProvider(new DateTimeOffset(2026, 12, 28, 12, 0, 0, TimeSpan.Zero));
        var backend = new FakeDispatcharrServer();
        var catalog = CreateCatalog("alpha", 101);
        var resolver = new StubProviderChannelResolver((_, _, _) => ProviderChannelResolution.Copy(9001, "20"));

        using var factory = CreateFactory(backend.HandleAsync, clock, catalog, resolver);
        var store = factory.Services.GetRequiredService<IGatewayStore>();
        var ownerStore = factory.Services.GetRequiredService<IRecordingOwnerStore>();
        var dvrService = factory.Services.GetRequiredService<DvrService>();

        // Group with BluefireOnly -> Charlie inherits it.
        var group = await store.CreateGroupAsync(new CreateStreamGroupCommand("Limited Group", 2, Actor: "test"));
        await store.SetGroupProviderListAsync(new SetGroupProviderListCommand(group.Id, BluefireOnly, Actor: "test"));

        await EnableUserAsync(factory, "42", "alice", "alpha"); // unlimited
        await EnableUserAsync(factory, "43", "bob", "alpha");   // limited, then disabled
        await SetUserProviderListAsync(factory, "43", BluefireOnly);
        await store.DisableUserAsync(new DisableUserCommand("43", "bob", "alpha", 1, Actor: "test", SkipPendingRevocation: true));
        await EnableUserAsync(factory, "44", "charlie", "alpha", groupId: group.Id); // limited via group

        var now = clock.GetUtcNow();

        // 1) Unlimited user's scheduled recording.
        var aliceRec = backend.SeedRecording(101, now.AddHours(1), now.AddHours(2), status: "scheduled", title: "Alice Unlimited");
        await ownerStore.AddRecordingOwnerAsync($"alpha:{aliceRec}", "alpha", "42", now.AddHours(1), now.AddHours(2), 0, 0, sourceChannelId: 101);

        // 2) Disabled limited user's scheduled recording.
        var bobRec = backend.SeedRecording(101, now.AddHours(1), now.AddHours(2), status: "scheduled", title: "Bob Disabled");
        await ownerStore.AddRecordingOwnerAsync($"alpha:{bobRec}", "alpha", "43", now.AddHours(1), now.AddHours(2), 0, 0, sourceChannelId: 101);

        // 3) Unowned scheduled recording in Dispatcharr.
        var unownedRec = backend.SeedRecording(101, now.AddHours(1), now.AddHours(2), status: "scheduled", title: "Unowned");

        // 4-6) Finished recordings (completed, stopped, failed) owned by limited user Charlie.
        var completedRec = backend.SeedRecording(101, now.AddHours(-3), now.AddHours(-2), status: "completed", title: "Completed", hasFile: true);
        await ownerStore.AddRecordingOwnerAsync($"alpha:{completedRec}", "alpha", "44", now.AddHours(-3), now.AddHours(-2), 0, 0, sourceChannelId: 101);

        var stoppedRec = backend.SeedRecording(101, now.AddHours(-2), now.AddHours(-1), status: "stopped", title: "Stopped", hasFile: true);
        await ownerStore.AddRecordingOwnerAsync($"alpha:{stoppedRec}", "alpha", "44", now.AddHours(-2), now.AddHours(-1), 0, 0, sourceChannelId: 101);

        var failedRec = backend.SeedRecording(101, now.AddHours(-4), now.AddHours(-3), status: "failed", title: "Failed");
        await ownerStore.AddRecordingOwnerAsync($"alpha:{failedRec}", "alpha", "44", now.AddHours(-4), now.AddHours(-3), 0, 0, sourceChannelId: 101);

        // 7) Scheduled recording owned by Charlie (group-inherited list) -> ONLY this one should move!
        var charlieRec = backend.SeedRecording(101, now.AddHours(2), now.AddHours(3), status: "scheduled", title: "Charlie Group Limited");
        await ownerStore.AddRecordingOwnerAsync($"alpha:{charlieRec}", "alpha", "44", now.AddHours(2), now.AddHours(3), 0, 0, sourceChannelId: 101);

        var result = await dvrService.ReconcileLimitedRecordingsAsync("alpha");
        Assert.Equal(1, result.Moved);
        Assert.Equal(0, result.Cancelled);

        Assert.Equal(9001, backend.TryGetStored(charlieRec)?.ChannelId);
        Assert.Equal(101, backend.TryGetStored(aliceRec)?.ChannelId);
        Assert.Equal(101, backend.TryGetStored(bobRec)?.ChannelId);
        Assert.Equal(101, backend.TryGetStored(unownedRec)?.ChannelId);
        Assert.Equal(101, backend.TryGetStored(completedRec)?.ChannelId);
        Assert.Equal(101, backend.TryGetStored(stoppedRec)?.ChannelId);
        Assert.Equal(101, backend.TryGetStored(failedRec)?.ChannelId);

        // Only Charlie's single scheduled recording was resolved.
        Assert.Single(resolver.SnapshotCalls);
        Assert.Single(resolver.FreshCalls);
    }

    [Fact]
    public async Task Reconcile_NoLimitedUserOwningRecordings_MakesNoDispatcharrCalls()
    {
        var clock = new MutableTimeProvider(new DateTimeOffset(2026, 12, 28, 12, 0, 0, TimeSpan.Zero));
        var backend = new FakeDispatcharrServer();
        var catalog = CreateCatalog("alpha", 101);
        var resolver = new StubProviderChannelResolver((_, _, _) =>
            throw new InvalidOperationException("Resolver must not be called when no limited user owns recordings."));

        using var factory = CreateFactory(backend.HandleAsync, clock, catalog, resolver);
        var ownerStore = factory.Services.GetRequiredService<IRecordingOwnerStore>();
        var dvrService = factory.Services.GetRequiredService<DvrService>();
        var now = clock.GetUtcNow();

        // Unlimited user owns a recording; limited user owns none.
        await EnableUserAsync(factory, "42", "alice", "alpha");
        await EnableUserAsync(factory, "43", "bob", "alpha");
        await SetUserProviderListAsync(factory, "43", BluefireOnly);

        var aliceRec = backend.SeedRecording(101, now.AddHours(1), now.AddHours(2), status: "scheduled", title: "Unlimited Only");
        await ownerStore.AddRecordingOwnerAsync($"alpha:{aliceRec}", "alpha", "42", now.AddHours(1), now.AddHours(2), 0, 0, sourceChannelId: 101);

        var result = await dvrService.ReconcileLimitedRecordingsAsync("alpha");
        Assert.Equal(LimitedRecordingReconcileResult.Empty, result);
        Assert.Empty(backend.ObservedRequests);
        Assert.Empty(resolver.SnapshotCalls);
        Assert.Empty(resolver.FreshCalls);
    }

    [Fact]
    public async Task Reconcile_RaceWithCancelAndReschedule_SkipsDisappeared_AndMovesRescheduledWithItsNewTimes()
    {
        var clock = new MutableTimeProvider(new DateTimeOffset(2026, 12, 28, 12, 0, 0, TimeSpan.Zero));
        var listCompleted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var backend = new FakeDispatcharrServer
        {
            OnListRecordings = () => listCompleted.TrySetResult(),
        };
        var catalog = CreateCatalog("alpha", 101, 102);
        var resolver = new StubProviderChannelResolver((_, _, ch) => ch switch
        {
            101 => ProviderChannelResolution.Denied,          // would cancel if still present
            102 => ProviderChannelResolution.Copy(9002, "21"),
            _ => ProviderChannelResolution.Denied,
        });

        using var factory = CreateFactory(backend.HandleAsync, clock, catalog, resolver);
        await EnableUserAsync(factory, "42", "alice", "alpha");
        await SetUserProviderListAsync(factory, "42", BluefireOnly);

        var ownerStore = factory.Services.GetRequiredService<IRecordingOwnerStore>();
        var gatewayStore = factory.Services.GetRequiredService<IGatewayStore>();
        var userLocks = factory.Services.GetRequiredService<UserAdminLockProvider>();
        var dvrService = factory.Services.GetRequiredService<DvrService>();
        var now = clock.GetUtcNow();

        // Rec 1: starts in 3m, Denied -> will be cancelled by user while reconcile waits on lock.
        var rec1 = backend.SeedRecording(101, now.AddMinutes(3), now.AddMinutes(63), status: "scheduled", title: "User Cancelled");
        await ownerStore.AddRecordingOwnerAsync($"alpha:{rec1}", "alpha", "42", now.AddMinutes(3), now.AddMinutes(63), 0, 0, sourceChannelId: 101);

        // Rec 2: starts in 2h, resolves to copy 9002 -> will be rescheduled (EndTime trimmed) while reconcile waits on lock.
        var rec2Start = now.AddHours(2);
        var rec2End = now.AddHours(3);
        var rec2 = backend.SeedRecording(102, rec2Start, rec2End, status: "scheduled", title: "Rescheduled Neighbour");
        await ownerStore.AddRecordingOwnerAsync($"alpha:{rec2}", "alpha", "42", rec2Start, rec2End, 0, 0, sourceChannelId: 102);

        Task<LimitedRecordingReconcileResult> reconcileTask;
        await using (await userLocks.AcquireAsync("42", CancellationToken.None))
        {
            // Initial ListRecordingsAsync must NOT hold the user lock, so it completes while we hold the lock.
            reconcileTask = dvrService.ReconcileLimitedRecordingsAsync("alpha");
            await listCompleted.Task.WaitAsync(TimeSpan.FromSeconds(5));
            await Task.Delay(75);
            Assert.False(reconcileTask.IsCompleted);

            // Simulate user cancel of rec1 and neighbour reschedule of rec2 while holding Alice's lock.
            backend.RemoveRecording(rec1);
            await ownerStore.DeleteRecordingOwnerAsync($"alpha:{rec1}", "42", "alpha");
            backend.UpdateRecordingTimes(rec2, rec2Start, rec2End.AddMinutes(-5));
        }

        var result = await reconcileTask.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal(LimitedRecordingReconcileResult.Empty with { Moved = 1 }, result);

        // The cancelled one was neither PATCHed nor DELETEd, and no system cancel audit entry was written.
        Assert.Equal(rec2, Assert.Single(backend.ObservedPatchBodies).RecordingId);
        Assert.DoesNotContain(backend.ObservedRequests, r => r.Method == "DELETE");
        Assert.DoesNotContain(await gatewayStore.ListAuditAsync(), a => a.Action == DvrService.ProviderCancelAuditAction);
        Assert.Equal(9002, backend.TryGetStored(rec2)?.ChannelId);
        Assert.Equal(rec2End.AddMinutes(-5), backend.TryGetStored(rec2)?.End);

        // Also verify DvrService.DeleteAsync serializes behind UserAdminLockProvider (cannot race reconcile).
        var rec3 = backend.SeedRecording(101, now.AddMinutes(3), now.AddMinutes(63), status: "scheduled", title: "Live Cancel");
        await ownerStore.AddRecordingOwnerAsync($"alpha:{rec3}", "alpha", "42", now.AddMinutes(3), now.AddMinutes(63), 0, 0, sourceChannelId: 101);
        var alice = new LiveTvUser("42", "alice", Enabled: true, "alpha", 2, EffectiveProviderList: BluefireOnly);

        Task<DvrOperationStatus> deleteTask;
        await using (await userLocks.AcquireAsync("42", CancellationToken.None))
        {
            deleteTask = dvrService.DeleteAsync(alice, $"alpha:{rec3}", CancellationToken.None);
            await Task.Delay(75);
            Assert.False(deleteTask.IsCompleted);
        }

        Assert.Equal(DvrOperationStatus.Ok, await deleteTask.WaitAsync(TimeSpan.FromSeconds(5)));
        Assert.Null(backend.TryGetStored(rec3));
    }

    [Fact]
    public async Task Reconcile_RaceWithListChange_ReReadsEffectiveListUnderLock()
    {
        var clock = new MutableTimeProvider(new DateTimeOffset(2026, 12, 28, 12, 0, 0, TimeSpan.Zero));
        var listCompleted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var backend = new FakeDispatcharrServer
        {
            OnListRecordings = () => listCompleted.TrySetResult(),
        };
        var catalog = CreateCatalog("alpha", 101);
        var resolver = new StubProviderChannelResolver((_, list, ch) =>
        {
            if (ch != 101)
            {
                return ProviderChannelResolution.Denied;
            }

            if (list == BluefireOnly)
            {
                return ProviderChannelResolution.Copy(9001, "20");
            }

            if (list == XtreamOnly)
            {
                return ProviderChannelResolution.Copy(9002, "30");
            }

            return ProviderChannelResolution.Source(101);
        });

        using var factory = CreateFactory(backend.HandleAsync, clock, catalog, resolver);
        await EnableUserAsync(factory, "42", "alice", "alpha");
        await EnableUserAsync(factory, "43", "bob", "alpha");
        await SetUserProviderListAsync(factory, "42", BluefireOnly);
        await SetUserProviderListAsync(factory, "43", BluefireOnly);

        var ownerStore = factory.Services.GetRequiredService<IRecordingOwnerStore>();
        var userLocks = factory.Services.GetRequiredService<UserAdminLockProvider>();
        var dvrService = factory.Services.GetRequiredService<DvrService>();
        var now = clock.GetUtcNow();

        var aliceRec = backend.SeedRecording(101, now.AddHours(2), now.AddHours(3), status: "scheduled", title: "Alice Becomes Unlimited");
        await ownerStore.AddRecordingOwnerAsync($"alpha:{aliceRec}", "alpha", "42", now.AddHours(2), now.AddHours(3), 0, 0, sourceChannelId: 101);

        var bobRec = backend.SeedRecording(101, now.AddHours(2), now.AddHours(3), status: "scheduled", title: "Bob Switches List");
        await ownerStore.AddRecordingOwnerAsync($"alpha:{bobRec}", "alpha", "43", now.AddHours(2), now.AddHours(3), 0, 0, sourceChannelId: 101);

        Task<LimitedRecordingReconcileResult> reconcileTask;
        await using (await userLocks.AcquireAsync("42", CancellationToken.None))
        await using (await userLocks.AcquireAsync("43", CancellationToken.None))
        {
            reconcileTask = dvrService.ReconcileLimitedRecordingsAsync("alpha");
            await listCompleted.Task.WaitAsync(TimeSpan.FromSeconds(5));
            await Task.Delay(75);
            Assert.False(reconcileTask.IsCompleted);

            // Alice becomes unlimited; Bob switches from BluefireOnly (9001) to XtreamOnly (9002).
            await SetUserProviderListAsync(factory, "42", null);
            await SetUserProviderListAsync(factory, "43", XtreamOnly);
        }

        var result = await reconcileTask.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal(1, result.Moved);
        Assert.Equal(0, result.Cancelled);

        // Alice's recording stayed on source 101; Bob's moved to 9002 (not stale 9001).
        Assert.Equal(101, backend.TryGetStored(aliceRec)?.ChannelId);
        Assert.Equal(9002, backend.TryGetStored(bobRec)?.ChannelId);
    }

    [Fact]
    public async Task Reconcile_OneFailingRecordingDoesNotStopOthers()
    {
        var clock = new MutableTimeProvider(new DateTimeOffset(2026, 12, 28, 12, 0, 0, TimeSpan.Zero));
        var backend = new FakeDispatcharrServer();
        var catalog = CreateCatalog("alpha", 101, 102, 103);
        var resolver = new StubProviderChannelResolver((_, _, ch) => ch switch
        {
            101 => ProviderChannelResolution.Copy(9001, "20"),
            102 => ProviderChannelResolution.Copy(9002, "21"),
            103 => ProviderChannelResolution.Denied,
            _ => ProviderChannelResolution.Denied,
        });

        using var factory = CreateFactory(backend.HandleAsync, clock, catalog, resolver);
        await EnableUserAsync(factory, "42", "alice", "alpha");
        await SetUserProviderListAsync(factory, "42", BluefireOnly);

        var ownerStore = factory.Services.GetRequiredService<IRecordingOwnerStore>();
        var gatewayStore = factory.Services.GetRequiredService<IGatewayStore>();
        var dvrService = factory.Services.GetRequiredService<DvrService>();
        var now = clock.GetUtcNow();

        var rec1 = backend.SeedRecording(101, now.AddHours(2), now.AddHours(3), status: "scheduled", title: "Fails Patch");
        await ownerStore.AddRecordingOwnerAsync($"alpha:{rec1}", "alpha", "42", now.AddHours(2), now.AddHours(3), 0, 0, sourceChannelId: 101);
        backend.FailPatchForRecordingId = rec1;

        var rec2 = backend.SeedRecording(102, now.AddHours(3), now.AddHours(4), status: "scheduled", title: "Still Moves");
        await ownerStore.AddRecordingOwnerAsync($"alpha:{rec2}", "alpha", "42", now.AddHours(3), now.AddHours(4), 0, 0, sourceChannelId: 102);

        var rec3 = backend.SeedRecording(103, now.AddMinutes(3), now.AddMinutes(63), status: "scheduled", title: "Still Cancels");
        await ownerStore.AddRecordingOwnerAsync($"alpha:{rec3}", "alpha", "42", now.AddMinutes(3), now.AddMinutes(63), 0, 0, sourceChannelId: 103);

        var result = await dvrService.ReconcileLimitedRecordingsAsync("alpha");
        Assert.Equal(1, result.Failed);
        Assert.Equal(1, result.Moved);
        Assert.Equal(1, result.Cancelled);

        Assert.Equal(101, backend.TryGetStored(rec1)?.ChannelId);
        Assert.Equal(9002, backend.TryGetStored(rec2)?.ChannelId);
        Assert.Null(backend.TryGetStored(rec3));
        Assert.Single(await gatewayStore.ListAuditAsync(), a => a.Action == DvrService.ProviderCancelAuditAction);
    }

    [Fact]
    public async Task HostedService_ReconcilesAfterEveryRefresh_CoalescesTriggers_AndContainsExceptions()
    {
        var clock = new MutableTimeProvider(new DateTimeOffset(2026, 12, 28, 12, 0, 0, TimeSpan.Zero));
        var streamIndex = new ManualStreamIndex();
        var logs = new CapturingLoggerProvider();

        var runCount = 0;
        var activeRuns = 0;
        var maxConcurrentRuns = 0;
        var firstRunEntered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseFirstRun = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var throwOnNextList = false;

        var backend = new FakeDispatcharrServer
        {
            OnListRecordingsAsync = async ct =>
            {
                var current = Interlocked.Increment(ref activeRuns);
                while (true)
                {
                    var observed = Volatile.Read(ref maxConcurrentRuns);
                    if (current <= observed || Interlocked.CompareExchange(ref maxConcurrentRuns, current, observed) == observed)
                    {
                        break;
                    }
                }

                try
                {
                    var n = Interlocked.Increment(ref runCount);
                    if (n == 1)
                    {
                        firstRunEntered.TrySetResult();
                        await releaseFirstRun.Task.WaitAsync(ct);
                    }

                    if (throwOnNextList)
                    {
                        throwOnNextList = false;
                        throw new InvalidOperationException("Simulated unexpected failure");
                    }
                }
                finally
                {
                    Interlocked.Decrement(ref activeRuns);
                }
            },
        };

        var catalog = CreateCatalog("alpha", 101);
        var resolver = new StubProviderChannelResolver((_, _, ch) =>
            ch == 101
                ? ProviderChannelResolution.Copy(9001, "20")
                : ProviderChannelResolution.Denied);

        using var factory = CreateFactory(
            backend.HandleAsync,
            clock,
            catalog,
            resolver,
            streamIndex: streamIndex,
            loggerProvider: logs);

        await EnableUserAsync(factory, "42", "alice", "alpha");
        await SetUserProviderListAsync(factory, "42", BluefireOnly);

        var ownerStore = factory.Services.GetRequiredService<IRecordingOwnerStore>();
        var hostedService = factory.Services.GetRequiredService<ProviderRecordingReconcileService>();
        var now = clock.GetUtcNow();

        var recId = backend.SeedRecording(101, now.AddHours(2), now.AddHours(3), status: "scheduled", title: "Hosted Move");
        await ownerStore.AddRecordingOwnerAsync($"alpha:{recId}", "alpha", "42", now.AddHours(2), now.AddHours(3), 0, 0, sourceChannelId: 101);

        // Ensure host is started before firing events.
        _ = factory.Services.GetRequiredService<DvrService>();

        // 1) A failed refresh starts run 1 too: a recording that starts soon must not wait for the index.
        //    While run 1 is blocked, 3 more refreshes coalesce into 1 follow-up run.
        streamIndex.RaiseRefreshCompleted("alpha", succeeded: false, version: null, now);
        await firstRunEntered.Task.WaitAsync(TimeSpan.FromSeconds(5));

        streamIndex.RaiseRefreshCompleted("alpha", succeeded: true, version: 2, now);
        streamIndex.RaiseRefreshCompleted("alpha", succeeded: true, version: 3, now);
        streamIndex.RaiseRefreshCompleted("alpha", succeeded: true, version: 4, now);

        releaseFirstRun.TrySetResult();
        await hostedService.WaitUntilIdleAsync().WaitAsync(TimeSpan.FromSeconds(5));

        Assert.Equal(1, Volatile.Read(ref maxConcurrentRuns));
        Assert.Equal(2, Volatile.Read(ref runCount));
        Assert.Equal(9001, backend.TryGetStored(recId)?.ChannelId);

        // 2) Unexpected exception inside reconciliation is contained; a later refresh still runs.
        throwOnNextList = true;
        streamIndex.RaiseRefreshCompleted("alpha", succeeded: true, version: 5, now);
        await hostedService.WaitUntilIdleAsync().WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal(3, Volatile.Read(ref runCount));
        Assert.Contains(
            logs.Snapshot(),
            m => m.StartsWith("Error:", StringComparison.Ordinal)
                && m.Contains("provider recording reconciliation", StringComparison.Ordinal));

        streamIndex.RaiseRefreshCompleted("alpha", succeeded: true, version: 6, now);
        await hostedService.WaitUntilIdleAsync().WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal(4, Volatile.Read(ref runCount));

        // 3) A changed list asks for a run without waiting for a refresh.
        hostedService.RequestReconcile("alpha");
        await hostedService.WaitUntilIdleAsync().WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal(5, Volatile.Read(ref runCount));
    }

    [Fact]
    public async Task Reconcile_CopyMissing_WaitsUntilTheLastMinute_AndCancelsOnlyIfThePresentChannelDoesNotFit()
    {
        var clock = new MutableTimeProvider(new DateTimeOffset(2026, 12, 28, 12, 0, 0, TimeSpan.Zero));
        var backend = new FakeDispatcharrServer();
        backend.ChannelAccounts[101] = [2, 4];
        backend.ChannelAccounts[9002] = [4];
        var resolver = new StubProviderChannelResolver((_, _, _) => ProviderChannelResolution.DeniedUntilCopied);
        using var factory = CreateFactory(backend.HandleAsync, clock, CreateCatalog("alpha", 101, 102), resolver);
        await EnableUserAsync(factory, "42", "alice", "alpha");
        await SetUserProviderListAsync(factory, "42", BluefireOnly);
        var ownerStore = factory.Services.GetRequiredService<IRecordingOwnerStore>();
        var dvrService = factory.Services.GetRequiredService<DvrService>();

        var start = clock.GetUtcNow().AddMinutes(4);
        var onSource = backend.SeedRecording(101, start, start.AddHours(1), title: "On Mixed Source");
        await ownerStore.AddRecordingOwnerAsync($"alpha:{onSource}", "alpha", "42", start, start.AddHours(1), 0, 0, sourceChannelId: 101);
        var onOldCopy = backend.SeedRecording(9002, start, start.AddHours(1), title: "On Older Copy");
        await ownerStore.AddRecordingOwnerAsync($"alpha:{onOldCopy}", "alpha", "42", start, start.AddHours(1), 0, 0, sourceChannelId: 102);

        // Its streams are allowed now, but Teamarr can change them during the recording.
        backend.ChannelAccounts[7001] = [4];
        var onTeamarr = backend.SeedRecording(7001, start, start.AddHours(1), title: "On Teamarr Channel");
        await ownerStore.AddRecordingOwnerAsync($"alpha:{onTeamarr}", "alpha", "42", start, start.AddHours(1), 0, 0, sourceChannelId: 7001);

        var waiting = LimitedRecordingReconcileResult.Empty with { Deferred = 3, RetrySoon = true };
        Assert.Equal(waiting, await dvrService.ReconcileLimitedRecordingsAsync("alpha"));
        clock.Advance(TimeSpan.FromSeconds(170));
        Assert.Equal(waiting, await dvrService.ReconcileLimitedRecordingsAsync("alpha"));

        clock.Advance(TimeSpan.FromSeconds(20));
        Assert.Equal(
            LimitedRecordingReconcileResult.Empty with { Cancelled = 2, InProgressMismatched = 1 },
            await dvrService.ReconcileLimitedRecordingsAsync("alpha"));
        Assert.Null(backend.TryGetStored(onSource));
        Assert.Null(backend.TryGetStored(onTeamarr));
        Assert.Equal(9002, backend.TryGetStored(onOldCopy)?.ChannelId);
    }

    [Fact]
    public async Task Reconcile_IndexStillShowsTheOldStreams_MovesARecordingThatIsAboutToStart()
    {
        var clock = new MutableTimeProvider(new DateTimeOffset(2026, 12, 28, 12, 0, 0, TimeSpan.Zero));
        var backend = new FakeDispatcharrServer();
        var resolver = new StubProviderChannelResolver(
            onSnapshot: (_, _, channelId) => ProviderChannelResolution.Source(channelId),
            onFresh: (_, _, _) => ProviderChannelResolution.Copy(9001, "20"));
        using var factory = CreateFactory(backend.HandleAsync, clock, CreateCatalog("alpha", 101), resolver);
        await EnableUserAsync(factory, "42", "alice", "alpha");
        await SetUserProviderListAsync(factory, "42", BluefireOnly);
        var dvrService = factory.Services.GetRequiredService<DvrService>();
        var start = clock.GetUtcNow().AddMinutes(6);
        var id = backend.SeedRecording(101, start, start.AddHours(1), title: "Starts Soon");
        await factory.Services.GetRequiredService<IRecordingOwnerStore>()
            .AddRecordingOwnerAsync($"alpha:{id}", "alpha", "42", start, start.AddHours(1), 0, 0, sourceChannelId: 101);

        Assert.Equal(LimitedRecordingReconcileResult.Empty, await dvrService.ReconcileLimitedRecordingsAsync("alpha"));
        clock.Advance(TimeSpan.FromMinutes(2));

        Assert.Equal(
            LimitedRecordingReconcileResult.Empty with { Moved = 1 },
            await dvrService.ReconcileLimitedRecordingsAsync("alpha"));
        Assert.Equal(9001, backend.TryGetStored(id)?.ChannelId);
    }

    [Fact]
    public async Task Reconcile_ShutdownDuringCancel_StillRemovesTheOwnerRowAndWritesTheAuditEntry()
    {
        var clock = new MutableTimeProvider(new DateTimeOffset(2026, 12, 28, 12, 0, 0, TimeSpan.Zero));
        using var shutdown = new CancellationTokenSource();
        var backend = new FakeDispatcharrServer { OnDeleted = shutdown.Cancel };
        var resolver = new StubProviderChannelResolver((_, _, _) => ProviderChannelResolution.Denied);
        using var factory = CreateFactory(backend.HandleAsync, clock, CreateCatalog("alpha", 101), resolver);
        await EnableUserAsync(factory, "42", "alice", "alpha");
        await SetUserProviderListAsync(factory, "42", BluefireOnly);
        var ownerStore = factory.Services.GetRequiredService<IRecordingOwnerStore>();
        var start = clock.GetUtcNow().AddMinutes(3);
        var id = backend.SeedRecording(101, start, start.AddHours(1), title: "Denied Match");
        await ownerStore.AddRecordingOwnerAsync($"alpha:{id}", "alpha", "42", start, start.AddHours(1), 0, 0, sourceChannelId: 101);

        await factory.Services.GetRequiredService<DvrService>().ReconcileLimitedRecordingsAsync("alpha", shutdown.Token);

        Assert.True(shutdown.IsCancellationRequested);
        Assert.Null(backend.TryGetStored(id));
        Assert.Null(await ownerStore.FindUserRecordingAsync($"alpha:{id}", "42", "alpha"));
        Assert.Single(
            await factory.Services.GetRequiredService<IGatewayStore>().ListAuditAsync(),
            a => a.Action == DvrService.ProviderCancelAuditAction);
    }

    [Theory]
    [InlineData("copy missing", 10, true)]
    [InlineData("unavailable", 10, true)]
    [InlineData("move fails", 10, true)]
    [InlineData("list fails", 10, true)]
    [InlineData("copy missing", 20, false)]
    [InlineData("no allowed stream", 10, false)]
    public async Task HostedService_RunsAgainShortly_OnlyWhileARecordingThatStartsSoonIsUnsettled(
        string problem,
        int startsInMinutes,
        bool expectRetry)
    {
        var clock = new ProviderListHarness.ManualClock(new DateTimeOffset(2026, 12, 28, 12, 0, 0, TimeSpan.Zero));
        var broken = true;
        var backend = new FakeDispatcharrServer
        {
            OnListRecordingsAsync = _ => broken && problem == "list fails"
                ? throw new HttpRequestException("synthetic failure")
                : Task.CompletedTask,
        };
        var copy = ProviderChannelResolution.Copy(9001, "20");
        var resolver = new StubProviderChannelResolver((_, _, _) => (broken ? problem : "") switch
        {
            "copy missing" => ProviderChannelResolution.DeniedUntilCopied,
            "unavailable" => ProviderChannelResolution.TemporarilyUnavailable,
            "no allowed stream" => ProviderChannelResolution.Denied,
            _ => copy,
        });
        using var factory = CreateFactory(backend.HandleAsync, clock, CreateCatalog("alpha", 101), resolver);
        await EnableUserAsync(factory, "42", "alice", "alpha");
        await SetUserProviderListAsync(factory, "42", BluefireOnly);
        var hostedService = factory.Services.GetRequiredService<ProviderRecordingReconcileService>();

        async Task<int> PassesAsync(TimeSpan advance)
        {
            clock.Advance(advance);
            await hostedService.WaitUntilIdleAsync().WaitAsync(TimeSpan.FromSeconds(5));
            return backend.ObservedRequests.Count(r => r is { Method: "GET", Path: "/api/channels/recordings/" });
        }

        // A limited user without recordings costs nothing.
        var timers = clock.TimerCount;
        hostedService.RequestReconcile("alpha");
        Assert.Equal(0, await PassesAsync(TimeSpan.Zero));
        Assert.Equal(timers, clock.TimerCount);

        var start = clock.GetUtcNow().AddMinutes(startsInMinutes);
        var id = backend.SeedRecording(101, start, start.AddHours(1), title: "Starts Soon");
        await factory.Services.GetRequiredService<IRecordingOwnerStore>()
            .AddRecordingOwnerAsync($"alpha:{id}", "alpha", "42", start, start.AddHours(1), 0, 0, sourceChannelId: 101);
        backend.FailPatchForRecordingId = problem == "move fails" ? id : null;

        // However many passes were asked for, one timer is left.
        hostedService.RequestReconcile("alpha");
        await PassesAsync(TimeSpan.Zero);
        hostedService.RequestReconcile("alpha");
        var passes = await PassesAsync(TimeSpan.Zero);
        Assert.Equal(timers + (expectRetry ? 1 : 0), clock.TimerCount);
        Assert.Equal(passes, await PassesAsync(TimeSpan.FromSeconds(20)));
        Assert.Equal(passes + (expectRetry ? 1 : 0), await PassesAsync(TimeSpan.FromSeconds(10)));
        if (!expectRetry)
        {
            return;
        }

        broken = false;
        backend.FailPatchForRecordingId = null;
        Assert.Equal(passes + 2, await PassesAsync(TimeSpan.FromSeconds(30)));
        Assert.Equal(9001, backend.TryGetStored(id)?.ChannelId);
        Assert.Equal(timers, clock.TimerCount);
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
            // Best-effort cleanup.
        }
    }

    private WebApplicationFactory<Program> CreateFactory(
        Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> backendHandler,
        TimeProvider clock,
        IChannelCatalog catalog,
        IProviderChannelResolver providerResolver,
        IChannelStreamIndex? streamIndex = null,
        ILoggerProvider? loggerProvider = null)
    {
        var dataDir = Path.Combine(_tempDir, $"data-{Guid.NewGuid():N}");
        Directory.CreateDirectory(dataDir);

        return new WebApplicationFactory<Program>()
            .WithWebHostBuilder(builder =>
            {
                builder.UseEnvironment("Development");
                builder.ConfigureLogging(logging => logging.ClearProviders());
                builder.ConfigureAppConfiguration((_, config) =>
                {
                    config.AddInMemoryCollection(new Dictionary<string, string?>
                    {
                        ["GRAINWAVE_SILO_BASE_URL"] = "http://127.0.0.1:18080",
                        ["GRAINWAVE_DATA_DIR"] = dataDir,
                        ["GRAINWAVE_BACKENDS_FILE"] = _backendsFile,
                        ["GRAINWAVE_PUBLIC_URLS"] = $"http://127.0.0.1:{PublicPort}",
                        ["GRAINWAVE_ADMIN_URLS"] = $"http://127.0.0.1:{AdminPort}",
                        ["GRAINWAVE_SIGNING_KEY_FILE"] = _signingKeyFile,
                    });
                });

                builder.ConfigureServices(services =>
                {
                    // Remove unrelated background pollers (catalog, guide, sports/ESPN, stream index)
                    // so tests never make stray upstream or external network calls.
                    for (var i = services.Count - 1; i >= 0; i--)
                    {
                        var descriptor = services[i];
                        if (descriptor.ServiceType != typeof(IHostedService))
                        {
                            continue;
                        }

                        var keep = descriptor.ImplementationType == typeof(SqliteStoreInitializationHostedService)
                            || descriptor.ImplementationType == typeof(ProviderRecordingReconcileService);
                        if (!keep)
                        {
                            services.RemoveAt(i);
                        }
                    }

                    services.AddHostedService(provider => provider.GetRequiredService<ProviderRecordingReconcileService>());

                    services.Insert(0, ServiceDescriptor.Singleton<IStartupFilter, TestLocalPortStartupFilter>());
                    services.Replace(ServiceDescriptor.Singleton<TimeProvider>(clock));
                    services.Replace(ServiceDescriptor.Singleton<ISiloAccountApi>(new FakeSiloAccountApi()));
                    services.Replace(ServiceDescriptor.Singleton<IChannelCatalog>(catalog));
                    services.Replace(ServiceDescriptor.Singleton<IProviderChannelResolver>(providerResolver));

                    if (streamIndex is not null)
                    {
                        services.Replace(ServiceDescriptor.Singleton<IChannelStreamIndex>(streamIndex));
                    }

                    services.AddHttpClient<IDispatcharrClient, DispatcharrClient>()
                        .ConfigurePrimaryHttpMessageHandler(() => new StubUpstreamHandler(backendHandler));

                    if (loggerProvider is not null)
                    {
                        services.AddSingleton<ILoggerProvider>(loggerProvider);
                    }
                });
            });
    }

    private static HttpClient CreateClientForPort(WebApplicationFactory<Program> factory, int port, string? token)
    {
        var client = factory.CreateClient(new WebApplicationFactoryClientOptions
        {
            AllowAutoRedirect = false,
        });
        client.DefaultRequestHeaders.Add("X-Test-Local-Port", port.ToString(CultureInfo.InvariantCulture));
        if (!string.IsNullOrEmpty(token))
        {
            client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", token);
        }

        return client;
    }

    private static async Task EnableUserAsync(
        WebApplicationFactory<Program> factory,
        string siloUserId,
        string username,
        string backendId,
        string? groupId = null)
    {
        var store = factory.Services.GetRequiredService<IGatewayStore>();
        var dispatcharrUid = int.TryParse(siloUserId, out var parsed) ? parsed + 100 : 199;
        await store.UpsertEnabledUserAsync(new UpsertEnabledUserCommand(
            siloUserId,
            username,
            backendId,
            StreamLimit: 2,
            DispatcharrUserId: dispatcharrUid,
            DispatcharrUsername: $"grainwave_{siloUserId}",
            ApiKey: $"user-key-{siloUserId}",
            XcPassword: $"xc-pass-{siloUserId}",
            Actor: "test",
            UpdateGroupId: groupId is not null,
            GroupId: groupId));
    }

    private static async Task SetUserProviderListAsync(
        WebApplicationFactory<Program> factory,
        string siloUserId,
        ProviderList? providerList)
    {
        var store = factory.Services.GetRequiredService<IGatewayStore>();
        var result = await store.SetUserProviderListAsync(
            new SetUserProviderListCommand(siloUserId, providerList, Actor: "test"));
        Assert.NotNull(result);
    }

    private static FakeChannelCatalog CreateCatalog(string backendId, params int[] channelIds)
    {
        var channels = channelIds
            .Select(id => new CatalogChannel(
                id,
                $"uuid-{id}",
                id,
                $"Channel {id}",
                $"tvg-{id}",
                id,
                1,
                id,
                $"/livetv/api/v1/logos/{backendId}/{id}"))
            .ToArray();
        var catalog = new FakeChannelCatalog();
        catalog.SetSnapshot(new ChannelCatalogSnapshot(
            backendId,
            "etag-1",
            DateTimeOffset.UtcNow,
            stale: false,
            [new CatalogGroup(1, "All", 0)],
            channels));
        return catalog;
    }

    private string WriteBackendsFile(params DispatcharrBackendConfig[] backends)
    {
        var path = Path.Combine(_tempDir, "backends.json");
        var payload = backends.Select(b => new
        {
            id = b.Id,
            name = b.Name,
            baseUrl = b.BaseUrl,
            adminApiKeyFile = b.AdminApiKeyFile,
            channelProfileId = b.ChannelProfileId,
            providers = b.Providers?.Select(p => new
            {
                id = p.Id,
                name = p.Name,
                m3uAccountIds = p.M3uAccountIds,
            }),
        });
        File.WriteAllText(path, JsonSerializer.Serialize(payload));
        return path;
    }

    private static string CreateTempDir()
    {
        var path = Path.Combine(Path.GetTempPath(), $"gw-recmove-tests-{Guid.NewGuid():N}");
        Directory.CreateDirectory(path);
        return path;
    }

    private sealed record ObservedRequest(string Method, string Path);

    private sealed record StoredRec(
        int Id,
        int ChannelId,
        DateTimeOffset Start,
        DateTimeOffset End,
        string Status,
        string? Title,
        bool HasFile,
        bool IsHls);

    private sealed class FakeDispatcharrServer
    {
        private readonly object _gate = new();
        private readonly Dictionary<int, StoredRec> _recordings = new();
        private int _nextId = 1;

        public ConcurrentQueue<ObservedRequest> ObservedRequests { get; } = new();
        public ConcurrentQueue<(int RecordingId, string RawBody)> ObservedPatchBodies { get; } = new();
        public int? FailPatchForRecordingId { get; set; }
        public Action? OnListRecordings { get; set; }
        public Action? OnDeleted { get; set; }

        /// <summary>The M3U accounts of each channel's streams; other channels do not exist.</summary>
        public ConcurrentDictionary<int, int[]> ChannelAccounts { get; } = new();
        public Func<CancellationToken, Task>? OnListRecordingsAsync { get; set; }

        public int SeedRecording(
            int channelId,
            DateTimeOffset start,
            DateTimeOffset end,
            string status = "scheduled",
            string? title = null,
            bool hasFile = false,
            bool isHls = false)
        {
            lock (_gate)
            {
                var id = _nextId++;
                _recordings[id] = new StoredRec(id, channelId, start, end, status, title, hasFile, isHls);
                return id;
            }
        }

        public StoredRec? TryGetStored(int id)
        {
            lock (_gate)
            {
                return _recordings.TryGetValue(id, out var rec) ? rec : null;
            }
        }

        public void RemoveRecording(int id)
        {
            lock (_gate)
            {
                _recordings.Remove(id);
            }
        }

        public void UpdateRecordingTimes(int id, DateTimeOffset start, DateTimeOffset end)
        {
            lock (_gate)
            {
                if (_recordings.TryGetValue(id, out var rec))
                {
                    _recordings[id] = rec with { Start = start, End = end };
                }
            }
        }

        public async Task<HttpResponseMessage> HandleAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var path = request.RequestUri!.AbsolutePath;
            ObservedRequests.Enqueue(new ObservedRequest(request.Method.Method, path));

            if (path == "/api/channels/recordings/" && request.Method == HttpMethod.Get)
            {
                if (OnListRecordingsAsync is not null)
                {
                    await OnListRecordingsAsync(cancellationToken);
                }

                List<object> list;
                lock (_gate)
                {
                    list = _recordings.Values.Select(SerializeRecording).ToList();
                }

                OnListRecordings?.Invoke();
                return JsonResponse(HttpStatusCode.OK, list);
            }

            if (path.StartsWith("/api/channels/channels/", StringComparison.Ordinal)
                && int.TryParse(path.Split('/')[4], NumberStyles.None, CultureInfo.InvariantCulture, out var channelId)
                && ChannelAccounts.TryGetValue(channelId, out var accounts))
            {
                return JsonResponse(HttpStatusCode.OK, new
                {
                    id = channelId,
                    channel_number = channelId,
                    streams = accounts.Select((account, i) => new { id = (channelId * 10) + i, m3u_account = account }),
                });
            }

            if (path.StartsWith("/api/channels/recordings/", StringComparison.Ordinal))
            {
                var rest = path["/api/channels/recordings/".Length..];
                var parts = rest.Split('/', StringSplitOptions.RemoveEmptyEntries);
                if (parts.Length == 1 && int.TryParse(parts[0], NumberStyles.None, CultureInfo.InvariantCulture, out var id))
                {
                    if (request.Method == HttpMethod.Get)
                    {
                        lock (_gate)
                        {
                            return _recordings.TryGetValue(id, out var rec)
                                ? JsonResponse(HttpStatusCode.OK, SerializeRecording(rec))
                                : new HttpResponseMessage(HttpStatusCode.NotFound);
                        }
                    }

                    if (request.Method == HttpMethod.Patch)
                    {
                        var body = request.Content is null
                            ? string.Empty
                            : await request.Content.ReadAsStringAsync(cancellationToken);
                        ObservedPatchBodies.Enqueue((id, body));

                        if (FailPatchForRecordingId == id)
                        {
                            return new HttpResponseMessage(HttpStatusCode.InternalServerError);
                        }

                        using var doc = JsonDocument.Parse(body);
                        var root = doc.RootElement;
                        if (!root.TryGetProperty("start_time", out var startEl)
                            || !root.TryGetProperty("end_time", out var endEl))
                        {
                            return new HttpResponseMessage(HttpStatusCode.BadRequest);
                        }

                        var newStart = DateTimeOffset.Parse(startEl.GetString()!, CultureInfo.InvariantCulture);
                        var newEnd = DateTimeOffset.Parse(endEl.GetString()!, CultureInfo.InvariantCulture);
                        int? newChannel = root.TryGetProperty("channel", out var chEl) ? chEl.GetInt32() : null;

                        lock (_gate)
                        {
                            if (!_recordings.TryGetValue(id, out var rec))
                            {
                                return new HttpResponseMessage(HttpStatusCode.NotFound);
                            }

                            var updated = rec with
                            {
                                ChannelId = newChannel ?? rec.ChannelId,
                                Start = newStart,
                                End = newEnd,
                            };
                            _recordings[id] = updated;
                            return JsonResponse(HttpStatusCode.OK, SerializeRecording(updated));
                        }
                    }

                    if (request.Method == HttpMethod.Delete)
                    {
                        bool removed;
                        lock (_gate)
                        {
                            removed = _recordings.Remove(id);
                        }

                        OnDeleted?.Invoke();
                        return new HttpResponseMessage(removed ? HttpStatusCode.NoContent : HttpStatusCode.NotFound);
                    }
                }
            }

            return new HttpResponseMessage(HttpStatusCode.NotFound);
        }

        private static object SerializeRecording(StoredRec rec) => new
        {
            id = rec.Id,
            channel = rec.ChannelId,
            start_time = rec.Start.UtcDateTime.ToString("yyyy-MM-ddTHH:mm:ssZ", CultureInfo.InvariantCulture),
            end_time = rec.End.UtcDateTime.ToString("yyyy-MM-ddTHH:mm:ssZ", CultureInfo.InvariantCulture),
            task_id = $"task-{rec.Id}",
            custom_properties = new
            {
                status = rec.Status,
                file_path = rec.HasFile ? $"/data/recordings/rec_{rec.Id}.mp4" : null,
                _hls_dir = rec.IsHls ? $"/data/recordings/hls_{rec.Id}" : null,
                program = rec.Title is null ? null : new { title = rec.Title },
            },
        };

        private static HttpResponseMessage JsonResponse(HttpStatusCode status, object payload) =>
            new(status)
            {
                Content = new StringContent(JsonSerializer.Serialize(payload), Encoding.UTF8, "application/json"),
            };
    }

    private sealed class StubProviderChannelResolver : IProviderChannelResolver
    {
        private readonly Func<string, ProviderList?, int, ProviderChannelResolution> _onSnapshot;
        private readonly Func<string, ProviderList?, int, ProviderChannelResolution> _onFresh;
        private readonly ConcurrentQueue<(string BackendId, ProviderList? List, int ChannelId)> _snapshotCalls = new();
        private readonly ConcurrentQueue<(string BackendId, ProviderList? List, int ChannelId)> _freshCalls = new();

        public StubProviderChannelResolver(
            Func<string, ProviderList?, int, ProviderChannelResolution> onResolve)
            : this(onResolve, onResolve)
        {
        }

        public StubProviderChannelResolver(
            Func<string, ProviderList?, int, ProviderChannelResolution> onSnapshot,
            Func<string, ProviderList?, int, ProviderChannelResolution> onFresh)
        {
            _onSnapshot = onSnapshot;
            _onFresh = onFresh;
        }

        public IReadOnlyList<(string BackendId, ProviderList? List, int ChannelId)> SnapshotCalls => _snapshotCalls.ToArray();
        public IReadOnlyList<(string BackendId, ProviderList? List, int ChannelId)> FreshCalls => _freshCalls.ToArray();

        public void ClearCalls()
        {
            while (_snapshotCalls.TryDequeue(out _))
            {
            }

            while (_freshCalls.TryDequeue(out _))
            {
            }
        }

        public Task<ProviderChannelResolution> ResolveFromSnapshotAsync(
            string backendId,
            ProviderList? effectiveList,
            int sourceChannelId,
            CancellationToken cancellationToken = default)
        {
            _snapshotCalls.Enqueue((backendId, effectiveList, sourceChannelId));
            return Task.FromResult(_onSnapshot(backendId, effectiveList, sourceChannelId));
        }

        public Task<ProviderChannelResolution> ResolveFreshAsync(
            string backendId,
            ProviderList? effectiveList,
            int sourceChannelId,
            CancellationToken cancellationToken = default)
        {
            _freshCalls.Enqueue((backendId, effectiveList, sourceChannelId));
            return Task.FromResult(_onFresh(backendId, effectiveList, sourceChannelId));
        }

        public Task<AllowedSourceChannels> GetAllowedSourceChannelsAsync(
            string backendId,
            ProviderList effectiveList,
            CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();

        public Task<IReadOnlyList<WantedProviderCopy>> GetWantedCopiesAsync(
            string backendId,
            ProviderList effectiveList,
            CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();
    }

    private sealed class ManualStreamIndex : IChannelStreamIndex
    {
        public event EventHandler<ChannelStreamIndexChangedEventArgs>? SnapshotChanged { add { } remove { } }
        public event EventHandler<ChannelStreamIndexRefreshCompletedEventArgs>? RefreshCompleted;

        public void RaiseRefreshCompleted(string backendId, bool succeeded, long? version, DateTimeOffset at) =>
            RefreshCompleted?.Invoke(this, new ChannelStreamIndexRefreshCompletedEventArgs(backendId, succeeded, version, at));

        public ChannelStreamIndexSnapshot? GetSnapshot(string backendId) => null;
        public Task<ChannelStreamIndexSnapshot?> GetSnapshotAsync(string backendId, CancellationToken cancellationToken = default) =>
            Task.FromResult<ChannelStreamIndexSnapshot?>(null);
        public Task<ChannelStreamIndexRefreshResult> RefreshBackendAsync(string backendId, CancellationToken cancellationToken = default) =>
            Task.FromResult(new ChannelStreamIndexRefreshResult(false, null, "Not implemented"));
    }

    private sealed class TestLocalPortStartupFilter : IStartupFilter
    {
        public Action<IApplicationBuilder> Configure(Action<IApplicationBuilder> next) =>
            app =>
            {
                app.Use(async (context, forward) =>
                {
                    if (context.Request.Headers.TryGetValue("X-Test-Local-Port", out var header)
                        && int.TryParse(header.ToString(), out var port))
                    {
                        context.Connection.LocalPort = port;
                    }

                    await forward();
                });

                next(app);
            };
    }

    private sealed class MutableTimeProvider(DateTimeOffset initialUtc) : TimeProvider
    {
        private DateTimeOffset _utcNow = initialUtc;
        public override DateTimeOffset GetUtcNow() => _utcNow;
        public void Advance(TimeSpan delta) => _utcNow += delta;
    }

    private sealed class FakeSiloAccountApi : ISiloAccountApi
    {
        public Task<SiloAccountResult> GetAccountAsync(string token, CancellationToken cancellationToken) =>
            Task.FromResult(token == AliceToken
                ? SiloAccountResult.Valid(AliceAccount)
                : SiloAccountResult.Unauthorized());
    }

    private sealed class FakeChannelCatalog : IChannelCatalog
    {
        public event EventHandler<ChannelCatalogSnapshotChangedEventArgs>? SnapshotChanged { add { } remove { } }
        private readonly ConcurrentDictionary<string, ChannelCatalogSnapshot> _snapshots = new(StringComparer.Ordinal);
        public void SetSnapshot(ChannelCatalogSnapshot snapshot) => _snapshots[snapshot.BackendId] = snapshot;
        public ChannelCatalogSnapshot? GetSnapshot(string backendId) => _snapshots.TryGetValue(backendId, out var s) ? s : null;
        public Task<ChannelCatalogSnapshot?> GetSnapshotAsync(string backendId, CancellationToken cancellationToken = default) => Task.FromResult(GetSnapshot(backendId));
        public Task<CatalogRefreshResult> RefreshBackendAsync(string backendId, CancellationToken cancellationToken = default) => Task.FromResult(new CatalogRefreshResult(false, GetSnapshot(backendId), null));
    }

    private sealed class StubUpstreamHandler(Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> responder)
        : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            responder(request, cancellationToken);
    }

    private sealed class CapturingLoggerProvider : ILoggerProvider
    {
        private readonly ConcurrentQueue<string> _messages = new();
        public ILogger CreateLogger(string categoryName) => new CapturingLogger(categoryName, _messages);
        public IReadOnlyList<string> Snapshot() => _messages.ToArray();
        public void Dispose() { }

        private sealed class CapturingLogger(string category, ConcurrentQueue<string> messages) : ILogger
        {
            public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
            public bool IsEnabled(LogLevel logLevel) => true;

            public void Log<TState>(
                LogLevel logLevel,
                EventId eventId,
                TState state,
                Exception? exception,
                Func<TState, Exception?, string> formatter)
            {
                messages.Enqueue($"{logLevel}:{category}:{formatter(state, exception)}");
            }
        }
    }
}
