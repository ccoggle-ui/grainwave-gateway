// SPDX-License-Identifier: AGPL-3.0-or-later
using System.Collections.Concurrent;
using System.Globalization;
using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Grainwave.LiveGateway.Auth;
using Grainwave.LiveGateway.Backends;
using Grainwave.LiveGateway.Dvr;
using Grainwave.LiveGateway.Endpoints;
using Grainwave.LiveGateway.Providers;
using Grainwave.LiveGateway.Storage;
using Microsoft.Extensions.DependencyInjection;

namespace Grainwave.LiveGateway.Tests;

/// <summary>
/// Provider-list DVR enforcement: fresh upstream resolution on create, source channel id
/// round-tripping across create/list/stop/reschedule/planner, shared user lock serialization,
/// proposed-list conflict detection (step 7), and live upstream channel usage checks (step 6).
/// </summary>
public sealed partial class DvrEndpointTests
{
    private static readonly ProviderList BluefireOnly = ProviderList.Create(["bluefire"]);
    private static readonly ProviderList XtreamOnly = ProviderList.Create(["xtream"]);

    [Fact]
    public async Task LimitedCreate_UsesCopyUpstream_ReturnsSourceIdAndName_AndPersistsSourceChannelId()
    {
        var clock = new MutableTimeProvider(new DateTimeOffset(2026, 12, 28, 12, 0, 0, TimeSpan.Zero));
        var backend = new FakeDispatcharrDvrServer();
        var catalog = CreateCatalog("alpha", 101);
        var resolver = new StubProviderChannelResolver((_, _, channelId) =>
            channelId == 101
                ? ProviderChannelResolution.Copy(9001, "20")
                : ProviderChannelResolution.Denied);

        using var factory = CreateFactory(backend.HandleAsync, clock, catalog, providerResolver: resolver);
        await EnableUserAsync(factory, "42", "alice", "alpha");
        await SetUserProviderListAsync(factory, "42", BluefireOnly);

        using var alice = CreateClientForPort(factory, PublicPort, AliceToken);
        var start = clock.GetUtcNow().AddHours(1);
        var end = start.AddHours(1);

        using (var res = await alice.PostAsJsonAsync(
                   "/livetv/api/v1/recordings",
                   new
                   {
                       channelId = 101,
                       start = start.ToString("O", CultureInfo.InvariantCulture),
                       end = end.ToString("O", CultureInfo.InvariantCulture),
                       title = "Copy Channel Show",
                   }))
        {
            Assert.Equal(HttpStatusCode.Created, res.StatusCode);
            using var doc = JsonDocument.Parse(await res.Content.ReadAsStringAsync());
            var root = doc.RootElement;
            Assert.Equal("alpha:1", root.GetProperty("id").GetString());
            Assert.Equal(101, root.GetProperty("channelId").GetInt32());
            Assert.Equal("Channel 101", root.GetProperty("channelName").GetString());
        }

        // Dispatcharr recorded on the copy channel id, never exposing it in the gateway DTO.
        Assert.Equal(9001, backend.TryGetStoredChannel(1));

        // Fresh resolution was used (not snapshot).
        var freshCall = Assert.Single(resolver.FreshCalls);
        Assert.Equal(("alpha", BluefireOnly, 101), freshCall);
        Assert.Empty(resolver.SnapshotCalls);

        // Source channel id persisted in recordings_owner.
        var ownerStore = factory.Services.GetRequiredService<IRecordingOwnerStore>();
        var owner = await ownerStore.FindUserRecordingAsync("alpha:1", "42", "alpha");
        Assert.NotNull(owner);
        Assert.Equal(101, owner.SourceChannelId);
    }

    [Fact]
    public async Task LimitedCreate_DeniedReturns404NotFound_AndUnavailableReturns503BackendUnavailable()
    {
        var clock = new MutableTimeProvider(new DateTimeOffset(2026, 12, 28, 12, 0, 0, TimeSpan.Zero));
        var backend = new FakeDispatcharrDvrServer();
        var catalog = CreateCatalog("alpha", 101, 102);
        var resolver = new StubProviderChannelResolver((_, _, channelId) => channelId switch
        {
            101 => ProviderChannelResolution.Denied,
            102 => ProviderChannelResolution.TemporarilyUnavailable,
            _ => ProviderChannelResolution.Denied,
        });

        using var factory = CreateFactory(backend.HandleAsync, clock, catalog, providerResolver: resolver);
        await EnableUserAsync(factory, "42", "alice", "alpha");
        await SetUserProviderListAsync(factory, "42", BluefireOnly);

        using var alice = CreateClientForPort(factory, PublicPort, AliceToken);
        var start = clock.GetUtcNow().AddHours(1).ToString("O", CultureInfo.InvariantCulture);
        var end = clock.GetUtcNow().AddHours(2).ToString("O", CultureInfo.InvariantCulture);

        // Denied answers identically to an unknown channel (404 not_found).
        using (var unknownRes = await alice.PostAsJsonAsync(
                   "/livetv/api/v1/recordings",
                   new { channelId = 999, start, end }))
        using (var deniedRes = await alice.PostAsJsonAsync(
                   "/livetv/api/v1/recordings",
                   new { channelId = 101, start, end }))
        {
            Assert.Equal(HttpStatusCode.NotFound, unknownRes.StatusCode);
            Assert.Equal(HttpStatusCode.NotFound, deniedRes.StatusCode);
            Assert.Equal(
                await unknownRes.Content.ReadAsStringAsync(),
                await deniedRes.Content.ReadAsStringAsync());
        }

        // TemporarilyUnavailable answers 503 backend_unavailable.
        using (var unavailableRes = await alice.PostAsJsonAsync(
                   "/livetv/api/v1/recordings",
                   new { channelId = 102, start, end }))
        {
            await AssertProblemAsync(
                unavailableRes,
                HttpStatusCode.ServiceUnavailable,
                GatewayProblemCodes.BackendUnavailable);
        }

        Assert.DoesNotContain(
            backend.ObservedRequests,
            r => r.Method == "POST" && r.Path == "/api/channels/recordings/");
    }

    [Fact]
    public async Task CopyRecordings_ListStopAndNeighbourReschedule_MapBackToSourceAndPreserveUpstreamChannel()
    {
        var clock = new MutableTimeProvider(new DateTimeOffset(2026, 12, 28, 12, 0, 0, TimeSpan.Zero));
        var backend = new FakeDispatcharrDvrServer();
        var catalog = CreateCatalog("alpha", 101, 102);
        var resolver = new StubProviderChannelResolver((_, _, channelId) => channelId switch
        {
            101 => ProviderChannelResolution.Copy(9001, "20"),
            102 => ProviderChannelResolution.Copy(9002, "21"),
            _ => ProviderChannelResolution.Denied,
        });

        using var factory = CreateFactory(backend.HandleAsync, clock, catalog, providerResolver: resolver);
        await EnableUserAsync(factory, "42", "alice", "alpha");
        await SetUserProviderListAsync(factory, "42", BluefireOnly);

        using var alice = CreateClientForPort(factory, PublicPort, AliceToken);
        var t1 = clock.GetUtcNow().AddHours(2);
        var t2 = t1.AddHours(1);
        var t3 = t2.AddHours(1);

        // First recording on source 101 (copy 9001) with 5m end padding.
        string firstId;
        using (var first = await alice.PostAsJsonAsync(
                   "/livetv/api/v1/recordings",
                   new
                   {
                       channelId = 101,
                       start = t1.ToString("O", CultureInfo.InvariantCulture),
                       end = t2.ToString("O", CultureInfo.InvariantCulture),
                       padEndMinutes = 5,
                       title = "First Copy Show",
                   }))
        {
            Assert.Equal(HttpStatusCode.Created, first.StatusCode);
            using var doc = JsonDocument.Parse(await first.Content.ReadAsStringAsync());
            firstId = doc.RootElement.GetProperty("id").GetString()!;
            Assert.Equal(101, doc.RootElement.GetProperty("channelId").GetInt32());
            Assert.Equal("Channel 101", doc.RootElement.GetProperty("channelName").GetString());
        }

        // Second recording back-to-back on source 102 (copy 9002) triggers neighbour reschedule on recording 1.
        using (var second = await alice.PostAsJsonAsync(
                   "/livetv/api/v1/recordings",
                   new
                   {
                       channelId = 102,
                       start = t2.ToString("O", CultureInfo.InvariantCulture),
                       end = t3.ToString("O", CultureInfo.InvariantCulture),
                       padStartMinutes = 5,
                       title = "Second Copy Show",
                   }))
        {
            Assert.Equal(HttpStatusCode.Created, second.StatusCode);
            using var doc = JsonDocument.Parse(await second.Content.ReadAsStringAsync());
            Assert.Equal(102, doc.RootElement.GetProperty("channelId").GetInt32());
            Assert.Equal("Channel 102", doc.RootElement.GetProperty("channelName").GetString());
            Assert.Equal(RecordingNotices.PaddingShortened, doc.RootElement.GetProperty("notice").GetString());
        }

        // Neighbour PATCH never sends a channel field and never changes recording 1's upstream copy channel.
        var (patchedId, rawPatch) = Assert.Single(backend.ObservedPatchBodies);
        Assert.Equal(1, patchedId);
        using (var patchDoc = JsonDocument.Parse(rawPatch))
        {
            Assert.False(patchDoc.RootElement.TryGetProperty("channel", out _));
        }

        Assert.Equal(9001, backend.TryGetStoredChannel(1));
        Assert.Equal(9002, backend.TryGetStoredChannel(2));

        // List maps both recordings back to source channel ids and catalog names.
        using (var listRes = await alice.GetAsync("/livetv/api/v1/recordings"))
        {
            Assert.Equal(HttpStatusCode.OK, listRes.StatusCode);
            using var doc = JsonDocument.Parse(await listRes.Content.ReadAsStringAsync());
            var items = doc.RootElement.GetProperty("recordings").EnumerateArray().ToList();
            Assert.Equal(2, items.Count);

            var rec1 = Assert.Single(items, i => i.GetProperty("id").GetString() == firstId);
            Assert.Equal(101, rec1.GetProperty("channelId").GetInt32());
            Assert.Equal("Channel 101", rec1.GetProperty("channelName").GetString());
            Assert.Equal(t2, rec1.GetProperty("recordEnd").GetDateTimeOffset());

            var rec2 = Assert.Single(items, i => i.GetProperty("id").GetString() == "alpha:2");
            Assert.Equal(102, rec2.GetProperty("channelId").GetInt32());
            Assert.Equal("Channel 102", rec2.GetProperty("channelName").GetString());
        }

        // Stop maps back to source channel id and name.
        backend.SetRecordingState(1, "recording", hasFile: false, isHls: true);
        clock.Advance(TimeSpan.FromHours(2).Add(TimeSpan.FromMinutes(15)));
        using (var stopRes = await alice.PostAsync($"/livetv/api/v1/recordings/{Uri.EscapeDataString(firstId)}/stop", content: null))
        {
            Assert.Equal(HttpStatusCode.OK, stopRes.StatusCode);
            using var doc = JsonDocument.Parse(await stopRes.Content.ReadAsStringAsync());
            Assert.Equal(101, doc.RootElement.GetProperty("channelId").GetInt32());
            Assert.Equal("Channel 101", doc.RootElement.GetProperty("channelName").GetString());
            Assert.Equal(RecordingStatuses.Stopped, doc.RootElement.GetProperty("status").GetString());
        }
    }

    [Fact]
    public async Task BackToBackPadding_BetweenSourceAndCopyOfSameChannel_AllowsOverlapWithoutTrimOrPatch()
    {
        var clock = new MutableTimeProvider(new DateTimeOffset(2026, 12, 28, 12, 0, 0, TimeSpan.Zero));
        var backend = new FakeDispatcharrDvrServer();
        var catalog = CreateCatalog("alpha", 101);
        var resolver = new StubProviderChannelResolver((_, _, channelId) =>
            channelId == 101
                ? ProviderChannelResolution.Copy(9001, "20")
                : ProviderChannelResolution.Denied);

        using var factory = CreateFactory(backend.HandleAsync, clock, catalog, providerResolver: resolver);
        await EnableUserAsync(factory, "42", "alice", "alpha");
        using var alice = CreateClientForPort(factory, PublicPort, AliceToken);

        var t1 = clock.GetUtcNow().AddHours(2);
        var t2 = t1.AddHours(1);
        var t3 = t2.AddHours(1);
        var t4 = t3.AddHours(1);

        // Recording 1 created while unlimited -> recorded upstream on source channel 101.
        using (var first = await alice.PostAsJsonAsync(
                   "/livetv/api/v1/recordings",
                   new
                   {
                       channelId = 101,
                       start = t1.ToString("O", CultureInfo.InvariantCulture),
                       end = t2.ToString("O", CultureInfo.InvariantCulture),
                       padEndMinutes = 5,
                   }))
        {
            Assert.Equal(HttpStatusCode.Created, first.StatusCode);
        }

        Assert.Equal(101, backend.TryGetStoredChannel(1));

        // Now Alice gets a provider list that maps source 101 -> copy 9001.
        await SetUserProviderListAsync(factory, "42", BluefireOnly);

        // Recording 2 back-to-back on source 101 (copy 9001) keeps full padding and does not patch recording 1.
        using (var second = await alice.PostAsJsonAsync(
                   "/livetv/api/v1/recordings",
                   new
                   {
                       channelId = 101,
                       start = t2.ToString("O", CultureInfo.InvariantCulture),
                       end = t3.ToString("O", CultureInfo.InvariantCulture),
                       padStartMinutes = 5,
                       padEndMinutes = 5,
                   }))
        {
            Assert.Equal(HttpStatusCode.Created, second.StatusCode);
            using var doc = JsonDocument.Parse(await second.Content.ReadAsStringAsync());
            var root = doc.RootElement;
            Assert.Equal(101, root.GetProperty("channelId").GetInt32());
            Assert.Equal(t2.AddMinutes(-5), root.GetProperty("recordStart").GetDateTimeOffset());
            Assert.Equal(t3.AddMinutes(5), root.GetProperty("recordEnd").GetDateTimeOffset());
            Assert.Equal(JsonValueKind.Null, root.GetProperty("notice").ValueKind);
        }

        Assert.Equal(9001, backend.TryGetStoredChannel(2));
        Assert.Empty(backend.ObservedPatchBodies);

        // Remove list again: recording 3 back-to-back on source 101 after copy 9001 also keeps full padding.
        await SetUserProviderListAsync(factory, "42", null);
        using (var third = await alice.PostAsJsonAsync(
                   "/livetv/api/v1/recordings",
                   new
                   {
                       channelId = 101,
                       start = t3.ToString("O", CultureInfo.InvariantCulture),
                       end = t4.ToString("O", CultureInfo.InvariantCulture),
                       padStartMinutes = 5,
                   }))
        {
            Assert.Equal(HttpStatusCode.Created, third.StatusCode);
            using var doc = JsonDocument.Parse(await third.Content.ReadAsStringAsync());
            var root = doc.RootElement;
            Assert.Equal(101, root.GetProperty("channelId").GetInt32());
            Assert.Equal(t3.AddMinutes(-5), root.GetProperty("recordStart").GetDateTimeOffset());
            Assert.Equal(JsonValueKind.Null, root.GetProperty("notice").ValueKind);
        }

        Assert.Equal(101, backend.TryGetStoredChannel(3));
        Assert.Empty(backend.ObservedPatchBodies);

        // Overlapping programme window on source 101 against copy recording 2 still returns 409 conflict.
        using (var overlap = await alice.PostAsJsonAsync(
                   "/livetv/api/v1/recordings",
                   new
                   {
                       channelId = 101,
                       start = t2.AddMinutes(15).ToString("O", CultureInfo.InvariantCulture),
                       end = t3.AddMinutes(15).ToString("O", CultureInfo.InvariantCulture),
                   }))
        {
            await AssertProblemAsync(overlap, HttpStatusCode.Conflict, GatewayProblemCodes.RecordingConflict);
        }
    }

    [Fact]
    public async Task OldRowsWithNullSourceChannelId_FallBackToRecordingChannelAcrossListStopPlannerAndCheck()
    {
        var clock = new MutableTimeProvider(new DateTimeOffset(2026, 12, 28, 12, 0, 0, TimeSpan.Zero));
        var backend = new FakeDispatcharrDvrServer();
        var catalog = CreateCatalog("alpha", 101);
        var resolver = new StubProviderChannelResolver((_, _, channelId) =>
            channelId == 101
                ? ProviderChannelResolution.Copy(9001, "20")
                : ProviderChannelResolution.Denied);

        using var factory = CreateFactory(backend.HandleAsync, clock, catalog, providerResolver: resolver);
        await EnableUserAsync(factory, "42", "alice", "alpha");
        await SetUserProviderListAsync(factory, "42", BluefireOnly);

        var t1 = clock.GetUtcNow().AddHours(2);
        var t2 = t1.AddHours(1);
        var t3 = t2.AddHours(1);

        var legacyId = backend.SeedRecording(101, t1, t2.AddMinutes(5), status: "scheduled", title: "Pre-010 Recording");
        var ownerStore = factory.Services.GetRequiredService<IRecordingOwnerStore>();
        await ownerStore.AddRecordingOwnerAsync(
            SqliteStore.FormatRecordingKey("alpha", legacyId),
            "alpha",
            "42",
            t1,
            t2,
            0,
            5);

        var storedLegacy = await ownerStore.FindUserRecordingAsync($"alpha:{legacyId}", "42", "alpha");
        Assert.NotNull(storedLegacy);
        Assert.Null(storedLegacy.SourceChannelId);

        using var alice = CreateClientForPort(factory, PublicPort, AliceToken);

        // List falls back to Dispatcharr's channel id (101) and resolves its catalog name.
        using (var listRes = await alice.GetAsync("/livetv/api/v1/recordings"))
        {
            Assert.Equal(HttpStatusCode.OK, listRes.StatusCode);
            using var doc = JsonDocument.Parse(await listRes.Content.ReadAsStringAsync());
            var item = Assert.Single(doc.RootElement.GetProperty("recordings").EnumerateArray());
            Assert.Equal(101, item.GetProperty("channelId").GetInt32());
            Assert.Equal("Channel 101", item.GetProperty("channelName").GetString());
        }

        // Back-to-back recording on copy 9001 for source 101 recognizes legacy NULL row as same channel.
        using (var second = await alice.PostAsJsonAsync(
                   "/livetv/api/v1/recordings",
                   new
                   {
                       channelId = 101,
                       start = t2.ToString("O", CultureInfo.InvariantCulture),
                       end = t3.ToString("O", CultureInfo.InvariantCulture),
                       padStartMinutes = 5,
                   }))
        {
            Assert.Equal(HttpStatusCode.Created, second.StatusCode);
            using var doc = JsonDocument.Parse(await second.Content.ReadAsStringAsync());
            Assert.Equal(t2.AddMinutes(-5), doc.RootElement.GetProperty("recordStart").GetDateTimeOffset());
            Assert.Equal(JsonValueKind.Null, doc.RootElement.GetProperty("notice").ValueKind);
        }

        Assert.Empty(backend.ObservedPatchBodies);

        // Proposed-list check treats the legacy row's source channel as 101, flagging conflict against copy 9001.
        var dvrService = factory.Services.GetRequiredService<DvrService>();
        var check = await dvrService.FindConflictingRecordingsForProviderListAsync("42", "alpha", BluefireOnly);
        Assert.Equal(ProviderListRecordingCheckStatus.Ok, check.Status);
        var conflict = Assert.Single(check.Recordings);
        Assert.Equal($"alpha:{legacyId}", conflict.Id);
        Assert.Equal(101, conflict.SourceChannelId);
        Assert.Equal("Pre-010 Recording", conflict.Title);
        Assert.Equal(t1, conflict.StartTime);
        Assert.Equal(RecordingStatuses.Scheduled, conflict.State);

        // Stop on legacy NULL row also returns channelId 101 and Channel 101.
        backend.SetRecordingState(legacyId, "recording", hasFile: false, isHls: true);
        using (var stopRes = await alice.PostAsync($"/livetv/api/v1/recordings/alpha%3A{legacyId}/stop", content: null))
        {
            Assert.Equal(HttpStatusCode.OK, stopRes.StatusCode);
            using var doc = JsonDocument.Parse(await stopRes.Content.ReadAsStringAsync());
            Assert.Equal(101, doc.RootElement.GetProperty("channelId").GetInt32());
            Assert.Equal("Channel 101", doc.RootElement.GetProperty("channelName").GetString());
        }
    }

    [Fact]
    public async Task CreateRecording_UsesSharedUserAdminLockAndReReadsUserInsideLock()
    {
        var clock = new MutableTimeProvider(new DateTimeOffset(2026, 12, 28, 12, 0, 0, TimeSpan.Zero));
        var backend = new FakeDispatcharrDvrServer();
        var catalog = CreateCatalog("alpha", 101);
        var resolver = new StubProviderChannelResolver((_, _, _) => ProviderChannelResolution.Denied);

        using var factory = CreateFactory(backend.HandleAsync, clock, catalog, providerResolver: resolver);
        await EnableUserAsync(factory, "42", "alice", "alpha");

        var userLocks = factory.Services.GetRequiredService<UserAdminLockProvider>();
        using var alice = CreateClientForPort(factory, PublicPort, AliceToken);

        var start = clock.GetUtcNow().AddHours(1).ToString("O", CultureInfo.InvariantCulture);
        var end = clock.GetUtcNow().AddHours(2).ToString("O", CultureInfo.InvariantCulture);

        Task<HttpResponseMessage> createTask;
        await using (await userLocks.AcquireAsync("42", CancellationToken.None))
        {
            // Alice is still unlimited when the request starts, so pre-lock auth sees no list.
            createTask = alice.PostAsJsonAsync(
                "/livetv/api/v1/recordings",
                new { channelId = 101, start, end });

            // Give the request a moment to reach the shared lock, then update Alice's list while holding it.
            await Task.Delay(100);
            Assert.False(createTask.IsCompleted);

            await SetUserProviderListAsync(factory, "42", BluefireOnly);
        }

        using var res = await createTask;
        await AssertProblemAsync(res, HttpStatusCode.NotFound, GatewayProblemCodes.NotFound);
        Assert.Single(resolver.FreshCalls);
        Assert.DoesNotContain(
            backend.ObservedRequests,
            r => r.Method == "POST" && r.Path == "/api/channels/recordings/");
    }

    [Fact]
    public async Task FindConflictingRecordingsForProviderList_CoversAllowedDisallowedRunningFinishedAndUnavailable()
    {
        var clock = new MutableTimeProvider(new DateTimeOffset(2026, 12, 28, 12, 0, 0, TimeSpan.Zero));
        var backend = new FakeDispatcharrDvrServer();
        var catalog = CreateCatalog("alpha", 101, 102, 103, 104, 105, 106, 107);

        ProviderChannelResolution ResolveForTest(string _, ProviderList? list, int sourceId)
        {
            if (list == XtreamOnly)
            {
                return sourceId switch
                {
                    101 => ProviderChannelResolution.Copy(9001, "20"), // matches existing copy 9001 -> allowed
                    102 => ProviderChannelResolution.Source(102),      // matches existing source 102 -> allowed
                    103 => ProviderChannelResolution.Denied,           // scheduled, denied -> conflict
                    104 => ProviderChannelResolution.Copy(9042, "42"), // scheduled on 9041, now resolves to 9042 -> conflict
                    105 => ProviderChannelResolution.Denied,           // running, denied -> conflict
                    106 => ProviderChannelResolution.TemporarilyUnavailable, // finished -> must be ignored!
                    107 => ProviderChannelResolution.Denied,           // stopped/failed -> must be ignored!
                    _ => ProviderChannelResolution.Denied,
                };
            }

            return ProviderChannelResolution.TemporarilyUnavailable;
        }

        var resolver = new StubProviderChannelResolver(ResolveForTest);

        using var factory = CreateFactory(backend.HandleAsync, clock, catalog, providerResolver: resolver);
        await EnableUserAsync(factory, "42", "alice", "alpha");

        var ownerStore = factory.Services.GetRequiredService<IRecordingOwnerStore>();
        var now = clock.GetUtcNow();

        // 1. Scheduled on copy 9001 (source 101) - allowed under XtreamOnly, conflicting under null (unlimited).
        var rec1 = backend.SeedRecording(9001, now.AddHours(3), now.AddHours(4), status: "scheduled", title: "Allowed Copy");
        await ownerStore.AddRecordingOwnerAsync($"alpha:{rec1}", "alpha", "42", now.AddHours(3), now.AddHours(4), 0, 0, sourceChannelId: 101);

        // 2. Scheduled on source 102 - allowed under both XtreamOnly and null.
        var rec2 = backend.SeedRecording(102, now.AddHours(4), now.AddHours(5), status: "scheduled", title: "Allowed Source");
        await ownerStore.AddRecordingOwnerAsync($"alpha:{rec2}", "alpha", "42", now.AddHours(4), now.AddHours(5), 0, 0, sourceChannelId: 102);

        // 3. Scheduled on source 103 - denied under XtreamOnly.
        var rec3 = backend.SeedRecording(103, now.AddHours(2), now.AddHours(3), status: "scheduled", title: "Denied Scheduled");
        await ownerStore.AddRecordingOwnerAsync($"alpha:{rec3}", "alpha", "42", now.AddHours(2), now.AddHours(3), 0, 0, sourceChannelId: 103);

        // 4. Scheduled on copy 9041 (source 104) - resolves to different copy 9042 under XtreamOnly.
        var rec4 = backend.SeedRecording(9041, now.AddHours(5), now.AddHours(6), status: "scheduled", title: "Moved Copy");
        await ownerStore.AddRecordingOwnerAsync($"alpha:{rec4}", "alpha", "42", now.AddHours(5), now.AddHours(6), 0, 0, sourceChannelId: 104);

        // 5. Running (in_progress) on source 105 - denied under XtreamOnly.
        var rec5 = backend.SeedRecording(105, now.AddMinutes(-15), now.AddMinutes(45), status: "recording", title: "Running Match", isHls: true);
        await ownerStore.AddRecordingOwnerAsync($"alpha:{rec5}", "alpha", "42", now.AddMinutes(-15), now.AddMinutes(45), 0, 0, sourceChannelId: 105);

        // 6-8. Finished recordings (completed, stopped, failed) - never included, never resolved.
        var rec6 = backend.SeedRecording(106, now.AddHours(-3), now.AddHours(-2), status: "completed", title: "Completed Show", hasFile: true);
        await ownerStore.AddRecordingOwnerAsync($"alpha:{rec6}", "alpha", "42", now.AddHours(-3), now.AddHours(-2), 0, 0, sourceChannelId: 106);

        var rec7 = backend.SeedRecording(107, now.AddHours(-2), now.AddHours(-1), status: "stopped", title: "Stopped Show", hasFile: true);
        await ownerStore.AddRecordingOwnerAsync($"alpha:{rec7}", "alpha", "42", now.AddHours(-2), now.AddHours(-1), 0, 0, sourceChannelId: 107);

        var rec8 = backend.SeedRecording(107, now.AddHours(-4), now.AddHours(-3), status: "failed", title: "Failed Show");
        await ownerStore.AddRecordingOwnerAsync($"alpha:{rec8}", "alpha", "42", now.AddHours(-4), now.AddHours(-3), 0, 0, sourceChannelId: 107);

        var dvrService = factory.Services.GetRequiredService<DvrService>();

        // Proposed list XtreamOnly: returns rec5 (running), rec3 (denied), rec4 (different upstream), sorted by StartTime.
        var xtreamCheck = await dvrService.FindConflictingRecordingsForProviderListAsync("42", "alpha", XtreamOnly);
        Assert.Equal(ProviderListRecordingCheckStatus.Ok, xtreamCheck.Status);
        Assert.False(xtreamCheck.IsUnavailable);
        Assert.Equal(3, xtreamCheck.Recordings.Count);

        Assert.Equal(
            new ConflictingRecordingSummary($"alpha:{rec5}", "Running Match", 105, now.AddMinutes(-15), RecordingStatuses.InProgress),
            xtreamCheck.Recordings[0]);
        Assert.Equal(
            new ConflictingRecordingSummary($"alpha:{rec3}", "Denied Scheduled", 103, now.AddHours(2), RecordingStatuses.Scheduled),
            xtreamCheck.Recordings[1]);
        Assert.Equal(
            new ConflictingRecordingSummary($"alpha:{rec4}", "Moved Copy", 104, now.AddHours(5), RecordingStatuses.Scheduled),
            xtreamCheck.Recordings[2]);

        // Finished channel 106 was never passed to the resolver.
        Assert.DoesNotContain(resolver.FreshCalls, c => c.ChannelId == 106);

        // Proposed list null (unlimited): makes no resolver calls, flags copy recordings (rec1, rec4) whose upstream != source.
        resolver.ClearCalls();
        var nullCheck = await dvrService.FindConflictingRecordingsForProviderListAsync("42", "alpha", proposedEffectiveList: null);
        Assert.Equal(ProviderListRecordingCheckStatus.Ok, nullCheck.Status);
        Assert.Empty(resolver.FreshCalls);
        Assert.Equal(
            [$"alpha:{rec1}", $"alpha:{rec4}"],
            nullCheck.Recordings.Select(static r => r.Id).ToList());

        // Unavailable from resolver -> reports Unavailable (not empty Ok).
        var unavailableResolver = await dvrService.FindConflictingRecordingsForProviderListAsync("42", "alpha", BluefireOnly);
        Assert.Equal(ProviderListRecordingCheckStatus.Unavailable, unavailableResolver.Status);
        Assert.True(unavailableResolver.IsUnavailable);
        Assert.Empty(unavailableResolver.Recordings);

        // Unavailable from Dispatcharr ListRecordingsAsync -> reports Unavailable (not empty Ok).
        backend.FailListWithStatus = HttpStatusCode.BadGateway;
        var unavailableBackend = await dvrService.FindConflictingRecordingsForProviderListAsync("42", "alpha", proposedEffectiveList: null);
        Assert.Equal(ProviderListRecordingCheckStatus.Unavailable, unavailableBackend.Status);
        Assert.True(unavailableBackend.IsUnavailable);
    }

    [Fact]
    public async Task CheckUpstreamChannelRecordings_ReportsInUseForAnyOwnerOrStatus_NoneWhenAbsent_AndUnknownOnFailure()
    {
        var clock = new MutableTimeProvider(new DateTimeOffset(2026, 12, 28, 12, 0, 0, TimeSpan.Zero));
        var backend = new FakeDispatcharrDvrServer();
        var catalog = CreateCatalog("alpha", 101);

        using var factory = CreateFactory(backend.HandleAsync, clock, catalog);
        await EnableUserAsync(factory, "43", "bob", "alpha");
        var dvrService = factory.Services.GetRequiredService<DvrService>();
        var now = clock.GetUtcNow();

        // Seed completed unowned recording on copy 9001 and failed recording for Bob on copy 9002.
        backend.SeedRecording(9001, now.AddHours(-2), now.AddHours(-1), status: "completed", title: "Unowned Finished", hasFile: true);
        var bobRec = backend.SeedRecording(9002, now.AddHours(-3), now.AddHours(-2), status: "failed", title: "Bob Failed");
        var ownerStore = factory.Services.GetRequiredService<IRecordingOwnerStore>();
        await ownerStore.AddRecordingOwnerAsync($"alpha:{bobRec}", "alpha", "43", now.AddHours(-3), now.AddHours(-2), 0, 0, sourceChannelId: 101);

        Assert.Equal(
            UpstreamChannelRecordingUsage.InUse,
            await dvrService.CheckUpstreamChannelRecordingsAsync("alpha", 9001));
        Assert.Equal(
            UpstreamChannelRecordingUsage.InUse,
            await dvrService.CheckUpstreamChannelRecordingsAsync("alpha", 9002));
        Assert.Equal(
            UpstreamChannelRecordingUsage.None,
            await dvrService.CheckUpstreamChannelRecordingsAsync("alpha", 9999));

        // Dispatcharr failure must be reported as Unknown, never None.
        backend.FailListWithStatus = HttpStatusCode.InternalServerError;
        Assert.Equal(
            UpstreamChannelRecordingUsage.Unknown,
            await dvrService.CheckUpstreamChannelRecordingsAsync("alpha", 9999));

        // Unknown backend must also be reported as Unknown, never None.
        backend.FailListWithStatus = null;
        Assert.Equal(
            UpstreamChannelRecordingUsage.Unknown,
            await dvrService.CheckUpstreamChannelRecordingsAsync("no-such-backend", 9001));
    }

    [Fact]
    public async Task UnlimitedUsers_MakeNoProviderResolverCalls()
    {
        var clock = new MutableTimeProvider(new DateTimeOffset(2026, 12, 28, 12, 0, 0, TimeSpan.Zero));
        var backend = new FakeDispatcharrDvrServer();
        var catalog = CreateCatalog("alpha", 101);
        var resolver = new StubProviderChannelResolver((_, _, _) =>
            throw new InvalidOperationException("Resolver must not be called for unlimited users."));

        using var factory = CreateFactory(backend.HandleAsync, clock, catalog, providerResolver: resolver);
        await EnableUserAsync(factory, "42", "alice", "alpha");

        using var alice = CreateClientForPort(factory, PublicPort, AliceToken);
        var start = clock.GetUtcNow().AddHours(1);
        var end = start.AddHours(1);

        var recId = await CreateRecordingAsync(alice, 101, start, end);
        Assert.Equal(101, backend.TryGetStoredChannel(1));

        using (var listRes = await alice.GetAsync("/livetv/api/v1/recordings"))
        {
            Assert.Equal(HttpStatusCode.OK, listRes.StatusCode);
        }

        backend.SetRecordingState(1, "recording", hasFile: false, isHls: true);
        using (var stopRes = await alice.PostAsync($"/livetv/api/v1/recordings/{Uri.EscapeDataString(recId)}/stop", content: null))
        {
            Assert.Equal(HttpStatusCode.OK, stopRes.StatusCode);
        }

        var dvrService = factory.Services.GetRequiredService<DvrService>();
        var check = await dvrService.FindConflictingRecordingsForProviderListAsync("42", "alpha", proposedEffectiveList: null);
        Assert.Equal(ProviderListRecordingCheckStatus.Ok, check.Status);
        Assert.Empty(check.Recordings);

        Assert.Empty(resolver.FreshCalls);
        Assert.Empty(resolver.SnapshotCalls);
    }

    private static async Task SetUserProviderListAsync(
        Microsoft.AspNetCore.Mvc.Testing.WebApplicationFactory<Program> factory,
        string siloUserId,
        ProviderList? providerList)
    {
        var store = factory.Services.GetRequiredService<IGatewayStore>();
        var result = await store.SetUserProviderListAsync(
            new SetUserProviderListCommand(siloUserId, providerList, Actor: "test"));
        Assert.NotNull(result);
    }

    private sealed class StubProviderChannelResolver(
        Func<string, ProviderList?, int, ProviderChannelResolution> onFresh)
        : IProviderChannelResolver
    {
        private readonly ConcurrentQueue<(string BackendId, ProviderList? List, int ChannelId)> _freshCalls = new();
        private readonly ConcurrentQueue<(string BackendId, ProviderList? List, int ChannelId)> _snapshotCalls = new();

        public IReadOnlyList<(string BackendId, ProviderList? List, int ChannelId)> FreshCalls => _freshCalls.ToArray();
        public IReadOnlyList<(string BackendId, ProviderList? List, int ChannelId)> SnapshotCalls => _snapshotCalls.ToArray();

        public void ClearCalls()
        {
            while (_freshCalls.TryDequeue(out _))
            {
            }

            while (_snapshotCalls.TryDequeue(out _))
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
            return Task.FromResult(onFresh(backendId, effectiveList, sourceChannelId));
        }

        public Task<ProviderChannelResolution> ResolveFreshAsync(
            string backendId,
            ProviderList? effectiveList,
            int sourceChannelId,
            CancellationToken cancellationToken = default)
        {
            _freshCalls.Enqueue((backendId, effectiveList, sourceChannelId));
            return Task.FromResult(onFresh(backendId, effectiveList, sourceChannelId));
        }

        public Task<AllowedSourceChannels> GetAllowedSourceChannelsAsync(
            string backendId,
            ProviderList effectiveList,
            CancellationToken cancellationToken = default) =>
            throw new NotSupportedException("Not expected in DVR tests.");

        public Task<IReadOnlyList<WantedProviderCopy>> GetWantedCopiesAsync(
            string backendId,
            ProviderList effectiveList,
            CancellationToken cancellationToken = default) =>
            throw new NotSupportedException("Not expected in DVR tests.");
    }
}
