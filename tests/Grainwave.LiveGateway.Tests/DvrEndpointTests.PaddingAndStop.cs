// SPDX-License-Identifier: AGPL-3.0-or-later
using System.Globalization;
using System.Net;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using Dapper;
using Grainwave.LiveGateway.Auth;
using Grainwave.LiveGateway.Configuration;
using Grainwave.LiveGateway.Dvr;
using Grainwave.LiveGateway.Endpoints;
using Grainwave.LiveGateway.Guide;
using Grainwave.LiveGateway.Storage;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;

namespace Grainwave.LiveGateway.Tests;

/// <summary>
/// Phase 4 DVR padding and stop-and-keep contract tests.
/// </summary>
public sealed partial class DvrEndpointTests
{
    [Fact]
    public async Task InfoAndMe_AdvertiseDvrPaddingAndDvrStop()
    {
        var clock = new MutableTimeProvider(new DateTimeOffset(2026, 12, 26, 12, 0, 0, TimeSpan.Zero));
        var backend = new FakeDispatcharrDvrServer();
        var catalog = CreateCatalog("alpha", 101);

        using var factory = CreateFactory(backend.HandleAsync, clock, catalog);
        await EnableUserAsync(factory, "42", "alice", "alpha");
        using var alice = CreateClientForPort(factory, PublicPort, AliceToken);

        foreach (var path in new[] { "/livetv/api/v1/info", "/livetv/api/v1/me" })
        {
            using var res = await alice.GetAsync(path);
            Assert.Equal(HttpStatusCode.OK, res.StatusCode);
            using var doc = JsonDocument.Parse(await res.Content.ReadAsStringAsync());
            var features = doc.RootElement.GetProperty("features").EnumerateArray()
                .Select(static e => e.GetString())
                .ToHashSet(StringComparer.Ordinal);
            Assert.Contains(GatewayFeatures.DvrPadding, features);
            Assert.Contains(GatewayFeatures.DvrStop, features);
        }
    }

    [Fact]
    public async Task CreateRecording_OldClientWithoutPaddingFields_BehavesAsBefore()
    {
        var clock = new MutableTimeProvider(new DateTimeOffset(2026, 12, 26, 12, 0, 0, TimeSpan.Zero));
        var backend = new FakeDispatcharrDvrServer();
        var catalog = CreateCatalog("alpha", 101);

        using var factory = CreateFactory(backend.HandleAsync, clock, catalog);
        await EnableUserAsync(factory, "42", "alice", "alpha");
        using var alice = CreateClientForPort(factory, PublicPort, AliceToken);

        var start = clock.GetUtcNow().AddHours(1);
        var end = start.AddHours(1);

        using var res = await alice.PostAsJsonAsync(
            "/livetv/api/v1/recordings",
            new
            {
                channelId = 101,
                start = start.ToString("O", CultureInfo.InvariantCulture),
                end = end.ToString("O", CultureInfo.InvariantCulture),
                title = "Classic Client Show",
            });

        Assert.Equal(HttpStatusCode.Created, res.StatusCode);
        using var doc = JsonDocument.Parse(await res.Content.ReadAsStringAsync());
        var root = doc.RootElement;
        Assert.Equal(start, root.GetProperty("start").GetDateTimeOffset());
        Assert.Equal(end, root.GetProperty("end").GetDateTimeOffset());
        Assert.Equal(start, root.GetProperty("recordStart").GetDateTimeOffset());
        Assert.Equal(end, root.GetProperty("recordEnd").GetDateTimeOffset());
        Assert.Equal(JsonValueKind.Null, root.GetProperty("notice").ValueKind);
    }

    [Theory]
    [InlineData(-1, 0)]
    [InlineData(0, -1)]
    [InlineData(61, 0)]
    [InlineData(0, 61)]
    [InlineData(120, 120)]
    public async Task CreateRecording_PaddingOutOfRange_Returns400InvalidRequest(int padStart, int padEnd)
    {
        var clock = new MutableTimeProvider(new DateTimeOffset(2026, 12, 26, 12, 0, 0, TimeSpan.Zero));
        var backend = new FakeDispatcharrDvrServer();
        var catalog = CreateCatalog("alpha", 101);

        using var factory = CreateFactory(backend.HandleAsync, clock, catalog);
        await EnableUserAsync(factory, "42", "alice", "alpha");
        using var alice = CreateClientForPort(factory, PublicPort, AliceToken);

        var start = clock.GetUtcNow().AddHours(2);
        var end = start.AddHours(1);

        using var res = await alice.PostAsJsonAsync(
            "/livetv/api/v1/recordings",
            new
            {
                channelId = 101,
                start = start.ToString("O", CultureInfo.InvariantCulture),
                end = end.ToString("O", CultureInfo.InvariantCulture),
                padStartMinutes = padStart,
                padEndMinutes = padEnd,
            });

        await AssertProblemAsync(res, HttpStatusCode.BadRequest, GatewayProblemCodes.InvalidRequest);
        Assert.DoesNotContain(
            backend.ObservedRequests,
            r => r.Path.StartsWith("/api/channels/recordings/", StringComparison.Ordinal));
    }

    [Fact]
    public async Task CreateRecording_ValidPaddingBoundsAndNulls_Succeed()
    {
        var clock = new MutableTimeProvider(new DateTimeOffset(2026, 12, 26, 12, 0, 0, TimeSpan.Zero));
        var backend = new FakeDispatcharrDvrServer();
        var catalog = CreateCatalog("alpha", 101);

        using var factory = CreateFactory(backend.HandleAsync, clock, catalog);
        await EnableUserAsync(factory, "42", "alice", "alpha");
        using var alice = CreateClientForPort(factory, PublicPort, AliceToken);

        var t0 = clock.GetUtcNow().AddHours(2);
        using (var nullPad = await alice.PostAsJsonAsync(
                   "/livetv/api/v1/recordings",
                   new
                   {
                       channelId = 101,
                       start = t0.ToString("O", CultureInfo.InvariantCulture),
                       end = t0.AddHours(1).ToString("O", CultureInfo.InvariantCulture),
                       padStartMinutes = (int?)null,
                       padEndMinutes = (int?)null,
                   }))
        {
            Assert.Equal(HttpStatusCode.Created, nullPad.StatusCode);
            using var doc = JsonDocument.Parse(await nullPad.Content.ReadAsStringAsync());
            Assert.Equal(t0, doc.RootElement.GetProperty("recordStart").GetDateTimeOffset());
            Assert.Equal(t0.AddHours(1), doc.RootElement.GetProperty("recordEnd").GetDateTimeOffset());
        }

        var t1 = clock.GetUtcNow().AddHours(6);
        using (var maxPad = await alice.PostAsJsonAsync(
                   "/livetv/api/v1/recordings",
                   new
                   {
                       channelId = 101,
                       start = t1.ToString("O", CultureInfo.InvariantCulture),
                       end = t1.AddHours(1).ToString("O", CultureInfo.InvariantCulture),
                       padStartMinutes = 60,
                       padEndMinutes = 60,
                   }))
        {
            Assert.Equal(HttpStatusCode.Created, maxPad.StatusCode);
            using var doc = JsonDocument.Parse(await maxPad.Content.ReadAsStringAsync());
            Assert.Equal(t1.AddMinutes(-60), doc.RootElement.GetProperty("recordStart").GetDateTimeOffset());
            Assert.Equal(t1.AddHours(1).AddMinutes(60), doc.RootElement.GetProperty("recordEnd").GetDateTimeOffset());
        }
    }

    [Fact]
    public async Task CreateRecording_NonIntegerPadding_Returns400InvalidRequest()
    {
        var clock = new MutableTimeProvider(new DateTimeOffset(2026, 12, 26, 12, 0, 0, TimeSpan.Zero));
        var backend = new FakeDispatcharrDvrServer();
        var catalog = CreateCatalog("alpha", 101);

        using var factory = CreateFactory(backend.HandleAsync, clock, catalog);
        await EnableUserAsync(factory, "42", "alice", "alpha");
        using var alice = CreateClientForPort(factory, PublicPort, AliceToken);

        var start = clock.GetUtcNow().AddHours(2).ToString("O", CultureInfo.InvariantCulture);
        var end = clock.GetUtcNow().AddHours(3).ToString("O", CultureInfo.InvariantCulture);

        foreach (var rawJson in new[]
                 {
                     $$"""{"channelId":101,"start":"{{start}}","end":"{{end}}","padStartMinutes":1.5}""",
                     $$"""{"channelId":101,"start":"{{start}}","end":"{{end}}","padEndMinutes":"five"}""",
                 })
        {
            using var content = new StringContent(rawJson, Encoding.UTF8, "application/json");
            using var res = await alice.PostAsync("/livetv/api/v1/recordings", content);
            await AssertProblemAsync(res, HttpStatusCode.BadRequest, GatewayProblemCodes.InvalidRequest);
        }
    }

    [Fact]
    public async Task CreateAndList_StartEndStayProgrammeTimes_WhileRecordStartEndArePadded()
    {
        var clock = new MutableTimeProvider(new DateTimeOffset(2026, 12, 26, 12, 10, 0, TimeSpan.Zero));
        var backend = new FakeDispatcharrDvrServer();
        var catalog = CreateCatalog("alpha", 101);

        using var factory = CreateFactory(backend.HandleAsync, clock, catalog);
        await EnableUserAsync(factory, "42", "alice", "alpha");
        using var alice = CreateClientForPort(factory, PublicPort, AliceToken);

        // Future recording with 10m pre-pad and 15m post-pad.
        var futureStart = new DateTimeOffset(2026, 12, 26, 14, 0, 0, TimeSpan.Zero);
        var futureEnd = futureStart.AddHours(1);
        using (var createFuture = await alice.PostAsJsonAsync(
                   "/livetv/api/v1/recordings",
                   new
                   {
                       channelId = 101,
                       start = futureStart.ToString("O", CultureInfo.InvariantCulture),
                       end = futureEnd.ToString("O", CultureInfo.InvariantCulture),
                       padStartMinutes = 10,
                       padEndMinutes = 15,
                       title = "Future Show",
                   }))
        {
            Assert.Equal(HttpStatusCode.Created, createFuture.StatusCode);
            using var doc = JsonDocument.Parse(await createFuture.Content.ReadAsStringAsync());
            var root = doc.RootElement;
            Assert.Equal(futureStart, root.GetProperty("start").GetDateTimeOffset());
            Assert.Equal(futureEnd, root.GetProperty("end").GetDateTimeOffset());
            Assert.Equal(futureStart.AddMinutes(-10), root.GetProperty("recordStart").GetDateTimeOffset());
            Assert.Equal(futureEnd.AddMinutes(15), root.GetProperty("recordEnd").GetDateTimeOffset());
            Assert.Equal(JsonValueKind.Null, root.GetProperty("notice").ValueKind);
        }

        // Already-started programme (12:00-13:00 while now is 12:10): start stays 12:00, recordStart clamps to 12:10, no notice.
        var startedProgStart = new DateTimeOffset(2026, 12, 26, 12, 0, 0, TimeSpan.Zero);
        var startedProgEnd = new DateTimeOffset(2026, 12, 26, 13, 0, 0, TimeSpan.Zero);
        using (var createStarted = await alice.PostAsJsonAsync(
                   "/livetv/api/v1/recordings",
                   new
                   {
                       channelId = 101,
                       start = startedProgStart.ToString("O", CultureInfo.InvariantCulture),
                       end = startedProgEnd.ToString("O", CultureInfo.InvariantCulture),
                       padStartMinutes = 5,
                       padEndMinutes = 5,
                       title = "Already Begun",
                   }))
        {
            Assert.Equal(HttpStatusCode.Created, createStarted.StatusCode);
            using var doc = JsonDocument.Parse(await createStarted.Content.ReadAsStringAsync());
            var root = doc.RootElement;
            Assert.Equal(startedProgStart, root.GetProperty("start").GetDateTimeOffset());
            Assert.Equal(startedProgEnd, root.GetProperty("end").GetDateTimeOffset());
            Assert.Equal(clock.GetUtcNow(), root.GetProperty("recordStart").GetDateTimeOffset());
            Assert.Equal(startedProgEnd.AddMinutes(5), root.GetProperty("recordEnd").GetDateTimeOffset());
            Assert.Equal(JsonValueKind.Null, root.GetProperty("notice").ValueKind);
        }

        // GET list preserves programme times, record times, and returns null notice.
        using (var listRes = await alice.GetAsync("/livetv/api/v1/recordings"))
        {
            Assert.Equal(HttpStatusCode.OK, listRes.StatusCode);
            using var doc = JsonDocument.Parse(await listRes.Content.ReadAsStringAsync());
            var items = doc.RootElement.GetProperty("recordings").EnumerateArray().ToList();
            Assert.Equal(2, items.Count);

            var futureItem = Assert.Single(items, i => i.GetProperty("title").GetString() == "Future Show");
            Assert.Equal(futureStart, futureItem.GetProperty("start").GetDateTimeOffset());
            Assert.Equal(futureEnd, futureItem.GetProperty("end").GetDateTimeOffset());
            Assert.Equal(futureStart.AddMinutes(-10), futureItem.GetProperty("recordStart").GetDateTimeOffset());
            Assert.Equal(futureEnd.AddMinutes(15), futureItem.GetProperty("recordEnd").GetDateTimeOffset());
            Assert.Equal(JsonValueKind.Null, futureItem.GetProperty("notice").ValueKind);

            var startedItem = Assert.Single(items, i => i.GetProperty("title").GetString() == "Already Begun");
            Assert.Equal(startedProgStart, startedItem.GetProperty("start").GetDateTimeOffset());
            Assert.Equal(startedProgEnd, startedItem.GetProperty("end").GetDateTimeOffset());
            Assert.Equal(clock.GetUtcNow(), startedItem.GetProperty("recordStart").GetDateTimeOffset());
            Assert.Equal(startedProgEnd.AddMinutes(5), startedItem.GetProperty("recordEnd").GetDateTimeOffset());
        }
    }

    [Fact]
    public async Task OldDatabaseRowsWithoutStoredTimes_FallBackToDispatcharrTimes()
    {
        var clock = new MutableTimeProvider(new DateTimeOffset(2026, 12, 26, 12, 0, 0, TimeSpan.Zero));
        var backend = new FakeDispatcharrDvrServer();
        var catalog = CreateCatalog("alpha", 101, 102);

        using var factory = CreateFactory(backend.HandleAsync, clock, catalog);
        await EnableUserAsync(factory, "42", "alice", "alpha");

        var legacyStart = clock.GetUtcNow().AddHours(1);
        var legacyEnd = legacyStart.AddHours(1);
        var legacyId = backend.SeedRecording(101, legacyStart, legacyEnd, status: "scheduled", title: "Legacy Row");

        // Insert a pre-009 style owner row with NULL programme_start/programme_end/pad columns.
        var ownerStore = factory.Services.GetRequiredService<IRecordingOwnerStore>();
        await ownerStore.AddRecordingOwnerAsync(
            SqliteStore.FormatRecordingKey("alpha", legacyId),
            "alpha",
            "42");

        using var alice = CreateClientForPort(factory, PublicPort, AliceToken);
        using (var listRes = await alice.GetAsync("/livetv/api/v1/recordings"))
        {
            Assert.Equal(HttpStatusCode.OK, listRes.StatusCode);
            using var doc = JsonDocument.Parse(await listRes.Content.ReadAsStringAsync());
            var item = Assert.Single(doc.RootElement.GetProperty("recordings").EnumerateArray());
            Assert.Equal(legacyStart, item.GetProperty("start").GetDateTimeOffset());
            Assert.Equal(legacyEnd, item.GetProperty("end").GetDateTimeOffset());
            Assert.Equal(legacyStart, item.GetProperty("recordStart").GetDateTimeOffset());
            Assert.Equal(legacyEnd, item.GetProperty("recordEnd").GetDateTimeOffset());
        }

        // Overlapping the legacy row's Dispatcharr times -> 409 conflict.
        using (var overlapRes = await alice.PostAsJsonAsync(
                   "/livetv/api/v1/recordings",
                   new
                   {
                       channelId = 102,
                       start = legacyStart.AddMinutes(30).ToString("O", CultureInfo.InvariantCulture),
                       end = legacyEnd.AddMinutes(30).ToString("O", CultureInfo.InvariantCulture),
                   }))
        {
            await AssertProblemAsync(overlapRes, HttpStatusCode.Conflict, GatewayProblemCodes.RecordingConflict);
        }
    }

    [Fact]
    public async Task CreateRecording_MaxLengthUsesPaddedWindowBeforeTrimming()
    {
        var clock = new MutableTimeProvider(new DateTimeOffset(2026, 12, 26, 12, 0, 0, TimeSpan.Zero));
        var backend = new FakeDispatcharrDvrServer();
        var catalog = CreateCatalog("alpha", 101, 102);

        using var factory = CreateFactory(backend.HandleAsync, clock, catalog);
        await EnableUserAsync(factory, "42", "alice", "alpha");
        using var alice = CreateClientForPort(factory, PublicPort, AliceToken);

        // Seed a neighbour that would trim N's start padding back under 24h if trimming ran first.
        var neighbourStart = clock.GetUtcNow().AddHours(1);
        var neighbourEnd = clock.GetUtcNow().AddHours(2);
        await CreateRecordingAsync(alice, 101, neighbourStart, neighbourEnd);

        // Programme is 23h55m, padStart=10m -> padded window is 24h05m (> 24h max) -> 400.
        var longStart = neighbourEnd;
        var longEnd = longStart.AddHours(23).AddMinutes(55);
        using var tooLong = await alice.PostAsJsonAsync(
            "/livetv/api/v1/recordings",
            new
            {
                channelId = 102,
                start = longStart.ToString("O", CultureInfo.InvariantCulture),
                end = longEnd.ToString("O", CultureInfo.InvariantCulture),
                padStartMinutes = 10,
                padEndMinutes = 0,
            });

        await AssertProblemAsync(tooLong, HttpStatusCode.BadRequest, GatewayProblemCodes.InvalidRequest);
    }

    [Fact]
    public async Task CreateRecording_NeighbourPatchSendsBothTimesWithoutCustomProperties_AndCreateRunsFirst()
    {
        var clock = new MutableTimeProvider(new DateTimeOffset(2026, 12, 26, 12, 0, 0, TimeSpan.Zero));
        var backend = new FakeDispatcharrDvrServer();
        var catalog = CreateCatalog("alpha", 101, 102);

        using var factory = CreateFactory(backend.HandleAsync, clock, catalog);
        await EnableUserAsync(factory, "42", "alice", "alpha");
        using var alice = CreateClientForPort(factory, PublicPort, AliceToken);

        var t1 = clock.GetUtcNow().AddHours(2);
        var t2 = t1.AddHours(1);
        var t3 = t2.AddHours(1);

        // First recording on channel 101 with 5m end padding.
        using (var first = await alice.PostAsJsonAsync(
                   "/livetv/api/v1/recordings",
                   new
                   {
                       channelId = 101,
                       start = t1.ToString("O", CultureInfo.InvariantCulture),
                       end = t2.ToString("O", CultureInfo.InvariantCulture),
                       padStartMinutes = 0,
                       padEndMinutes = 5,
                       title = "First Show",
                   }))
        {
            Assert.Equal(HttpStatusCode.Created, first.StatusCode);
        }

        backend.ObservedRequests.Clear();

        // Second recording back-to-back on channel 102 with 5m start padding.
        using (var second = await alice.PostAsJsonAsync(
                   "/livetv/api/v1/recordings",
                   new
                   {
                       channelId = 102,
                       start = t2.ToString("O", CultureInfo.InvariantCulture),
                       end = t3.ToString("O", CultureInfo.InvariantCulture),
                       padStartMinutes = 5,
                       padEndMinutes = 5,
                       title = "Second Show",
                   }))
        {
            Assert.Equal(HttpStatusCode.Created, second.StatusCode);
            using var doc = JsonDocument.Parse(await second.Content.ReadAsStringAsync());
            var root = doc.RootElement;
            Assert.Equal(t2, root.GetProperty("start").GetDateTimeOffset());
            Assert.Equal(t3, root.GetProperty("end").GetDateTimeOffset());
            Assert.Equal(t2, root.GetProperty("recordStart").GetDateTimeOffset());
            Assert.Equal(t3.AddMinutes(5), root.GetProperty("recordEnd").GetDateTimeOffset());
            Assert.Equal(RecordingNotices.PaddingShortened, root.GetProperty("notice").GetString());
        }

        // Order check: POST create happened before PATCH move.
        var writeOps = backend.ObservedRequests
            .Where(r => r.Method is "POST" or "PATCH")
            .Select(r => $"{r.Method} {r.Path}")
            .ToList();
        Assert.Equal(["POST /api/channels/recordings/", "PATCH /api/channels/recordings/1/"], writeOps);

        // PATCH body carries both start_time and end_time and NO custom_properties.
        var (patchedId, rawPatchBody) = Assert.Single(backend.ObservedPatchBodies);
        Assert.Equal(1, patchedId);
        using (var patchDoc = JsonDocument.Parse(rawPatchBody))
        {
            var root = patchDoc.RootElement;
            Assert.True(root.TryGetProperty("start_time", out var st));
            Assert.True(root.TryGetProperty("end_time", out var et));
            Assert.False(root.TryGetProperty("custom_properties", out _));
            Assert.Equal(t1, DateTimeOffset.Parse(st.GetString()!, CultureInfo.InvariantCulture));
            Assert.Equal(t2, DateTimeOffset.Parse(et.GetString()!, CultureInfo.InvariantCulture));
        }

        var storedFirst = backend.TryGetStored(1);
        Assert.NotNull(storedFirst);
        Assert.Equal(t1, storedFirst.Value.Start);
        Assert.Equal(t2, storedFirst.Value.End);
    }

    [Fact]
    public async Task CreateRecording_NeighbourMoveFailure_LogsWarningAndStillReturns201()
    {
        var clock = new MutableTimeProvider(new DateTimeOffset(2026, 12, 26, 12, 0, 0, TimeSpan.Zero));
        var backend = new FakeDispatcharrDvrServer();
        var catalog = CreateCatalog("alpha", 101, 102);
        var loggerProvider = new CapturingLoggerProvider();

        using var factory = CreateFactory(backend.HandleAsync, clock, catalog, loggerProvider: loggerProvider);
        await EnableUserAsync(factory, "42", "alice", "alpha");
        using var alice = CreateClientForPort(factory, PublicPort, AliceToken);

        var t1 = clock.GetUtcNow().AddHours(2);
        var t2 = t1.AddHours(1);
        var t3 = t2.AddHours(1);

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

        backend.FailPatchWithStatus = HttpStatusCode.InternalServerError;

        using (var second = await alice.PostAsJsonAsync(
                   "/livetv/api/v1/recordings",
                   new
                   {
                       channelId = 102,
                       start = t2.ToString("O", CultureInfo.InvariantCulture),
                       end = t3.ToString("O", CultureInfo.InvariantCulture),
                       padStartMinutes = 5,
                   }))
        {
            Assert.Equal(HttpStatusCode.Created, second.StatusCode);
            using var doc = JsonDocument.Parse(await second.Content.ReadAsStringAsync());
            Assert.Equal(RecordingNotices.PaddingShortened, doc.RootElement.GetProperty("notice").GetString());
        }

        Assert.Single(backend.ObservedPatchBodies);
        Assert.Contains(
            loggerProvider.Snapshot(),
            line => line.Contains("Failed to adjust neighbouring recording", StringComparison.Ordinal));
    }

    [Fact]
    public async Task StopRecording_InProgressOk_ClampsRecordEnd_Repeats200_AndLeavesActiveStreamsRunning()
    {
        var clock = new MutableTimeProvider(new DateTimeOffset(2026, 12, 26, 12, 0, 0, TimeSpan.Zero));
        var backend = new FakeDispatcharrDvrServer();
        var catalog = CreateCatalog("alpha", 101);

        var upstreamCancelled = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        backend.BlockingFileStreamCancelObserver = upstreamCancelled;

        using var factory = CreateFactory(backend.HandleAsync, clock, catalog);
        await EnableUserAsync(factory, "42", "alice", "alpha");
        using var alice = CreateClientForPort(factory, PublicPort, AliceToken);
        using var anon = CreateClientForPort(factory, PublicPort, token: null);

        var progStart = clock.GetUtcNow();
        var progEnd = progStart.AddHours(1);
        string recId;
        using (var createRes = await alice.PostAsJsonAsync(
                   "/livetv/api/v1/recordings",
                   new
                   {
                       channelId = 101,
                       start = progStart.ToString("O", CultureInfo.InvariantCulture),
                       end = progEnd.ToString("O", CultureInfo.InvariantCulture),
                       padEndMinutes = 10,
                       title = "Live Match",
                   }))
        {
            Assert.Equal(HttpStatusCode.Created, createRes.StatusCode);
            using var doc = JsonDocument.Parse(await createRes.Content.ReadAsStringAsync());
            recId = doc.RootElement.GetProperty("id").GetString()!;
        }

        // Mark recording as actively running and start a viewer stream.
        backend.SetRecordingState(1, "recording", hasFile: false, isHls: true);
        var play = await PlayRecordingAsync(alice, recId);

        using var viewerRes = await anon.GetAsync($"/livetv/rec/{play.Token}", HttpCompletionOption.ResponseHeadersRead);
        Assert.Equal(HttpStatusCode.OK, viewerRes.StatusCode);
        await using var viewerStream = await viewerRes.Content.ReadAsStreamAsync();
        var buf = new byte[1];
        Assert.Equal(1, await viewerStream.ReadAsync(buf));

        // Stop at 12:25:00.123456Z.
        var stoppedAt = new DateTimeOffset(2026, 12, 26, 12, 25, 0, TimeSpan.Zero).AddTicks(1_234_560);
        clock.Advance(TimeSpan.FromMinutes(25));
        backend.StoppedAtClock = () => stoppedAt;

        using (var stopRes = await alice.PostAsync($"/livetv/api/v1/recordings/{Uri.EscapeDataString(recId)}/stop", content: null))
        {
            Assert.Equal(HttpStatusCode.OK, stopRes.StatusCode);
            Assert.True(stopRes.Headers.CacheControl?.NoStore);
            using var doc = JsonDocument.Parse(await stopRes.Content.ReadAsStringAsync());
            var root = doc.RootElement;
            Assert.Equal(RecordingStatuses.Stopped, root.GetProperty("status").GetString());
            Assert.Equal(progStart, root.GetProperty("start").GetDateTimeOffset());
            Assert.Equal(progEnd, root.GetProperty("end").GetDateTimeOffset());
            Assert.Equal(progStart, root.GetProperty("recordStart").GetDateTimeOffset());
            Assert.Equal(stoppedAt, root.GetProperty("recordEnd").GetDateTimeOffset());
            Assert.Equal(JsonValueKind.Null, root.GetProperty("notice").ValueKind);
        }

        // Active playback stream was NOT cancelled by stop.
        Assert.False(upstreamCancelled.Task.IsCompleted);

        // Repeat stop on already-stopped recording -> 200 with same stopped_at and no extra Dispatcharr stop call.
        var stopCallsBeforeRepeat = backend.ObservedRequests.Count(r => r.Method == "POST" && r.Path.EndsWith("/stop/", StringComparison.Ordinal));
        Assert.Equal(1, stopCallsBeforeRepeat);

        clock.Advance(TimeSpan.FromMinutes(5));
        backend.StoppedAtClock = () => clock.GetUtcNow();

        using (var repeatRes = await alice.PostAsync($"/livetv/api/v1/recordings/{Uri.EscapeDataString(recId)}/stop", content: null))
        {
            Assert.Equal(HttpStatusCode.OK, repeatRes.StatusCode);
            using var doc = JsonDocument.Parse(await repeatRes.Content.ReadAsStringAsync());
            var root = doc.RootElement;
            Assert.Equal(RecordingStatuses.Stopped, root.GetProperty("status").GetString());
            Assert.Equal(stoppedAt, root.GetProperty("recordEnd").GetDateTimeOffset());
        }

        var stopCallsAfterRepeat = backend.ObservedRequests.Count(r => r.Method == "POST" && r.Path.EndsWith("/stop/", StringComparison.Ordinal));
        Assert.Equal(1, stopCallsAfterRepeat);
    }

    [Fact]
    public async Task StopRecording_NotOwner404_NonActive409_AndDispatcharrFailure503()
    {
        var clock = new MutableTimeProvider(new DateTimeOffset(2026, 12, 26, 12, 0, 0, TimeSpan.Zero));
        var backend = new FakeDispatcharrDvrServer();
        var catalog = CreateCatalog("alpha", 101);

        using var factory = CreateFactory(backend.HandleAsync, clock, catalog);
        await EnableUserAsync(factory, "42", "alice", "alpha");
        await EnableUserAsync(factory, "43", "bob", "alpha");

        using var alice = CreateClientForPort(factory, PublicPort, AliceToken);
        using var bob = CreateClientForPort(factory, PublicPort, BobToken);

        var recId = await CreateRecordingAsync(alice, 101, clock.GetUtcNow().AddHours(1), clock.GetUtcNow().AddHours(2));

        // Not owner -> 404.
        using (var bobStop = await bob.PostAsync($"/livetv/api/v1/recordings/{Uri.EscapeDataString(recId)}/stop", content: null))
        {
            await AssertProblemAsync(bobStop, HttpStatusCode.NotFound, GatewayProblemCodes.NotFound);
        }

        // Scheduled -> 409 recording_not_active.
        using (var scheduledStop = await alice.PostAsync($"/livetv/api/v1/recordings/{Uri.EscapeDataString(recId)}/stop", content: null))
        {
            await AssertProblemAsync(scheduledStop, HttpStatusCode.Conflict, GatewayProblemCodes.RecordingNotActive);
        }

        // Completed -> 409 recording_not_active.
        backend.SetRecordingState(1, "completed", hasFile: true, isHls: false);
        using (var completedStop = await alice.PostAsync($"/livetv/api/v1/recordings/{Uri.EscapeDataString(recId)}/stop", content: null))
        {
            await AssertProblemAsync(completedStop, HttpStatusCode.Conflict, GatewayProblemCodes.RecordingNotActive);
        }

        // Failed -> 409 recording_not_active.
        backend.SetRecordingState(1, "failed", hasFile: false, isHls: false);
        using (var failedStop = await alice.PostAsync($"/livetv/api/v1/recordings/{Uri.EscapeDataString(recId)}/stop", content: null))
        {
            await AssertProblemAsync(failedStop, HttpStatusCode.Conflict, GatewayProblemCodes.RecordingNotActive);
        }

        // In-progress, Dispatcharr returns 409 (race with completion) -> 409 recording_not_active.
        backend.SetRecordingState(1, "recording", hasFile: false, isHls: true);
        backend.FailStopWithStatus = HttpStatusCode.Conflict;
        using (var raceStop = await alice.PostAsync($"/livetv/api/v1/recordings/{Uri.EscapeDataString(recId)}/stop", content: null))
        {
            await AssertProblemAsync(raceStop, HttpStatusCode.Conflict, GatewayProblemCodes.RecordingNotActive);
        }

        // In-progress, Dispatcharr returns 500 -> 503 backend_unavailable.
        backend.FailStopWithStatus = HttpStatusCode.InternalServerError;
        using (var failedUpstream = await alice.PostAsync($"/livetv/api/v1/recordings/{Uri.EscapeDataString(recId)}/stop", content: null))
        {
            await AssertProblemAsync(failedUpstream, HttpStatusCode.ServiceUnavailable, GatewayProblemCodes.BackendUnavailable);
        }
    }

    [Fact]
    public async Task Migration009_UpgradesExisting008Database_PreservesRows_AndAllowsLegacyThreeColumnInsert()
    {
        var dbPath = Path.Combine(_tempDir, "upgrade-v8.db");
        var keyPath = Path.Combine(_tempDir, "upgrade-v8.key");
        var keyProvider = new DataKeyProvider(Options.Create(new GatewayOptions
        {
            SiloBaseUrl = "http://127.0.0.1:8095",
            DataDir = _tempDir,
            DataKeyFile = keyPath,
        }));
        using var protector = new SecretProtector(keyProvider.LoadOrCreateKey());

        var assembly = typeof(SqliteStore).Assembly;
        await using (var seedConn = new SqliteConnection($"Data Source={dbPath}"))
        {
            await seedConn.OpenAsync();
            await seedConn.ExecuteAsync(
                """
                CREATE TABLE schema_migrations (
                    id         TEXT PRIMARY KEY,
                    applied_at TEXT NOT NULL
                );
                """);

            foreach (var migrationId in new[]
                     {
                         "001_initial.sql",
                         "002_pending_backend_revocations.sql",
                         "003_pending_backend_revocations_nullable_id.sql",
                         "004_pending_auth_revocations.sql",
                         "005_stream_groups.sql",
                         "006_sports_teams.sql",
                         "007_sports_channel_overrides.sql",
                         "008_channel_group_layout.sql",
                     })
            {
                using var stream = assembly.GetManifestResourceStream(
                    $"Grainwave.LiveGateway.Storage.Migrations.{migrationId}")
                    ?? throw new InvalidOperationException($"Missing embedded migration '{migrationId}'.");
                using var reader = new StreamReader(stream);
                await seedConn.ExecuteAsync(await reader.ReadToEndAsync());
                await seedConn.ExecuteAsync(
                    "INSERT INTO schema_migrations (id, applied_at) VALUES (@Id, '2026-12-01T00:00:00Z');",
                    new { Id = migrationId });
            }

            await seedConn.ExecuteAsync(
                """
                INSERT INTO users (
                    silo_user_id, username, enabled, backend_id, stream_limit,
                    revocation_epoch, created_at, updated_at)
                VALUES (
                    '42', 'alice', 1, 'alpha', 2,
                    0, '2026-12-01T00:00:00Z', '2026-12-01T00:00:00Z');
                INSERT INTO recordings_owner (dispatcharr_recording_id, backend_id, silo_user_id)
                VALUES ('alpha:10', 'alpha', '42');
                """);
        }

        using var store = new SqliteStore(dbPath, protector, TimeProvider.System);
        await store.InitializeAsync();
        await store.InitializeAsync();

        // Pre-existing row preserved with null programme/padding metadata.
        var legacyRow = await store.FindUserRecordingAsync("alpha:10", "42", "alpha");
        Assert.NotNull(legacyRow);
        Assert.Equal(10, legacyRow.DispatcharrRecordingId);
        Assert.Null(legacyRow.ProgrammeStart);
        Assert.Null(legacyRow.ProgrammeEnd);
        Assert.Null(legacyRow.PadStartMinutes);
        Assert.Null(legacyRow.PadEndMinutes);

        // New rows round-trip programme times and requested padding.
        var progStart = new DateTimeOffset(2026, 12, 26, 20, 0, 0, TimeSpan.Zero);
        var progEnd = progStart.AddHours(1);
        await store.AddRecordingOwnerAsync("alpha:11", "alpha", "42", progStart, progEnd, 5, 10);
        var paddedRow = await store.FindUserRecordingAsync("alpha:11", "42", "alpha");
        Assert.NotNull(paddedRow);
        Assert.Equal(progStart, paddedRow.ProgrammeStart);
        Assert.Equal(progEnd, paddedRow.ProgrammeEnd);
        Assert.Equal(5, paddedRow.PadStartMinutes);
        Assert.Equal(10, paddedRow.PadEndMinutes);

        // An older gateway image inserting only the original 3 columns still succeeds on the migrated schema.
        await using (var legacyClientConn = new SqliteConnection($"Data Source={dbPath}"))
        {
            await legacyClientConn.OpenAsync();
            await legacyClientConn.ExecuteAsync(
                """
                INSERT INTO recordings_owner (dispatcharr_recording_id, backend_id, silo_user_id)
                VALUES ('alpha:12', 'alpha', '42');
                """);

            var migrations = (await legacyClientConn.QueryAsync<string>(
                    "SELECT id FROM schema_migrations ORDER BY id ASC;"))
                .ToList();
            Assert.Contains("009_recording_padding.sql", migrations);
        }

        var fromOldImage = await store.FindUserRecordingAsync("alpha:12", "42", "alpha");
        Assert.NotNull(fromOldImage);
        Assert.Null(fromOldImage.ProgrammeStart);
        Assert.Null(fromOldImage.PadStartMinutes);
    }

    [Fact]
    public async Task CreateRecording_FreshNowAfterWaitingForLock_RejectsEndedProgramme()
    {
        var clock = new MutableTimeProvider(new DateTimeOffset(2026, 12, 26, 12, 0, 0, TimeSpan.Zero));
        var backend = new FakeDispatcharrDvrServer();
        var catalog = CreateCatalog("alpha", 101, 102);

        var progStart = new DateTimeOffset(2026, 12, 26, 12, 0, 0, TimeSpan.Zero);
        var progEnd = progStart.AddMinutes(5);
        var baseGuide = CreateGuide(
            "alpha",
            101,
            new GuideProgramme("prog-ending", progStart, progEnd, "Ending Soon", null, null, [], IsLive: true));

        var firstInLock = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseFirst = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var secondResolvedWindow = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var pausedOnce = 0;

        var guide = new AdvancingGuideIndex(baseGuide, () =>
        {
            clock.Advance(TimeSpan.FromMinutes(10));
            secondResolvedWindow.TrySetResult();
        });

        async Task<HttpResponseMessage> Handler(HttpRequestMessage request, CancellationToken ct)
        {
            if (request.Method == HttpMethod.Get
                && request.RequestUri!.AbsolutePath == "/api/channels/recordings/"
                && Interlocked.Exchange(ref pausedOnce, 1) == 0)
            {
                firstInLock.TrySetResult();
                await releaseFirst.Task.WaitAsync(TimeSpan.FromSeconds(5), ct);
            }

            return await backend.HandleAsync(request, ct);
        }

        using var factory = CreateFactory(Handler, clock, catalog, guide);
        await EnableUserAsync(factory, "42", "alice", "alpha");
        using var alice = CreateClientForPort(factory, PublicPort, AliceToken);

        var firstStart = new DateTimeOffset(2026, 12, 26, 14, 0, 0, TimeSpan.Zero);
        var firstTask = alice.PostAsJsonAsync(
            "/livetv/api/v1/recordings",
            new
            {
                channelId = 102,
                start = firstStart.ToString("O", CultureInfo.InvariantCulture),
                end = firstStart.AddHours(1).ToString("O", CultureInfo.InvariantCulture),
                title = "Lock Holder",
            });

        await firstInLock.Task.WaitAsync(TimeSpan.FromSeconds(5));

        var secondTask = alice.PostAsJsonAsync(
            "/livetv/api/v1/recordings",
            new
            {
                channelId = 101,
                programmeId = "prog-ending",
            });

        await secondResolvedWindow.Task.WaitAsync(TimeSpan.FromSeconds(5));
        releaseFirst.TrySetResult();

        using var firstRes = await firstTask;
        using var secondRes = await secondTask;

        Assert.Equal(HttpStatusCode.Created, firstRes.StatusCode);
        await AssertProblemAsync(secondRes, HttpStatusCode.BadRequest, GatewayProblemCodes.InvalidRequest);
        Assert.Equal(1, backend.ObservedRequests.Count(r => r.Method == "POST" && r.Path == "/api/channels/recordings/"));
    }

    [Fact]
    public async Task CreateRecording_FractionalTimesCollapsingAfterFloor_Returns400InvalidRequest()
    {
        var clock = new MutableTimeProvider(new DateTimeOffset(2026, 12, 26, 12, 0, 0, TimeSpan.Zero));
        var backend = new FakeDispatcharrDvrServer();
        var catalog = CreateCatalog("alpha", 101);

        using var factory = CreateFactory(backend.HandleAsync, clock, catalog);
        await EnableUserAsync(factory, "42", "alice", "alpha");
        using var alice = CreateClientForPort(factory, PublicPort, AliceToken);

        using var res = await alice.PostAsJsonAsync(
            "/livetv/api/v1/recordings",
            new
            {
                channelId = 101,
                start = "2026-12-26T14:00:00.200Z",
                end = "2026-12-26T14:00:00.900Z",
            });

        await AssertProblemAsync(res, HttpStatusCode.BadRequest, GatewayProblemCodes.InvalidRequest);
        Assert.DoesNotContain(
            backend.ObservedRequests,
            r => r.Method == "POST" && r.Path == "/api/channels/recordings/");
    }

    [Fact]
    public async Task CreateRecording_RunningNeighbourWithFractionalEnd_CeilsEndForNewStart()
    {
        var clock = new MutableTimeProvider(new DateTimeOffset(2026, 12, 26, 12, 0, 0, TimeSpan.Zero));
        var backend = new FakeDispatcharrDvrServer();
        var catalog = CreateCatalog("alpha", 101, 102);

        var existingProgStart = new DateTimeOffset(2026, 12, 26, 11, 0, 0, TimeSpan.Zero);
        var existingProgEnd = new DateTimeOffset(2026, 12, 26, 12, 0, 0, TimeSpan.Zero);
        var fractionalEnd = new DateTimeOffset(2026, 12, 26, 12, 5, 0, TimeSpan.Zero).AddMilliseconds(250);
        var existingId = backend.SeedRecording(
            101,
            existingProgStart,
            new DateTimeOffset(2026, 12, 26, 12, 5, 0, TimeSpan.Zero),
            status: "recording",
            title: "Running Show",
            isHls: true);

        string? postedStartTime = null;
        async Task<HttpResponseMessage> Handler(HttpRequestMessage request, CancellationToken ct)
        {
            if (request.Method == HttpMethod.Get && request.RequestUri!.AbsolutePath == "/api/channels/recordings/")
            {
                var payload = new[]
                {
                    new
                    {
                        id = existingId,
                        channel = 101,
                        start_time = "2026-12-26T11:00:00Z",
                        end_time = "2026-12-26T12:05:00.250Z",
                        task_id = $"task-{existingId}",
                        custom_properties = new
                        {
                            status = "recording",
                            _hls_dir = $"/data/recordings/hls_{existingId}",
                            program = new { title = "Running Show" },
                        },
                    },
                };
                return new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent(JsonSerializer.Serialize(payload), Encoding.UTF8, "application/json"),
                };
            }

            if (request.Method == HttpMethod.Post && request.RequestUri!.AbsolutePath == "/api/channels/recordings/")
            {
                var raw = await request.Content!.ReadAsStringAsync(ct);
                using var bodyDoc = JsonDocument.Parse(raw);
                postedStartTime = bodyDoc.RootElement.GetProperty("start_time").GetString();
            }

            return await backend.HandleAsync(request, ct);
        }

        using var factory = CreateFactory(Handler, clock, catalog);
        await EnableUserAsync(factory, "42", "alice", "alpha");
        var ownerStore = factory.Services.GetRequiredService<IRecordingOwnerStore>();
        await ownerStore.AddRecordingOwnerAsync(
            SqliteStore.FormatRecordingKey("alpha", existingId),
            "alpha",
            "42",
            existingProgStart,
            existingProgEnd,
            0,
            5);

        using var alice = CreateClientForPort(factory, PublicPort, AliceToken);
        using var res = await alice.PostAsJsonAsync(
            "/livetv/api/v1/recordings",
            new
            {
                channelId = 102,
                start = "2026-12-26T12:00:00Z",
                end = "2026-12-26T13:00:00Z",
                padStartMinutes = 5,
            });

        Assert.Equal(HttpStatusCode.Created, res.StatusCode);
        using var doc = JsonDocument.Parse(await res.Content.ReadAsStringAsync());
        var root = doc.RootElement;
        var expectedStart = new DateTimeOffset(2026, 12, 26, 12, 5, 1, TimeSpan.Zero);
        Assert.Equal(expectedStart, root.GetProperty("recordStart").GetDateTimeOffset());
        Assert.True(root.GetProperty("recordStart").GetDateTimeOffset() >= fractionalEnd);
        Assert.Equal(RecordingNotices.StartsLate, root.GetProperty("notice").GetString());
        Assert.Equal("2026-12-26T12:05:01Z", postedStartTime);
    }

    [Fact]
    public async Task CreateRecording_NeighbourMoveThrowsNonDispatcharrException_SecondMoveStillRunsAndReturns201()
    {
        var clock = new MutableTimeProvider(new DateTimeOffset(2026, 12, 26, 12, 0, 0, TimeSpan.Zero));
        var backend = new FakeDispatcharrDvrServer();
        var catalog = CreateCatalog("alpha", 101, 102, 103);
        var loggerProvider = new CapturingLoggerProvider();
        var firstPatchThrew = false;

        async Task<HttpResponseMessage> Handler(HttpRequestMessage request, CancellationToken ct)
        {
            if (request.Method == HttpMethod.Patch && request.RequestUri!.AbsolutePath == "/api/channels/recordings/1/")
            {
                firstPatchThrew = true;
                throw new InvalidOperationException("Simulated non-Dispatcharr failure");
            }

            return await backend.HandleAsync(request, ct);
        }

        using var factory = CreateFactory(Handler, clock, catalog, loggerProvider: loggerProvider);
        await EnableUserAsync(factory, "42", "alice", "alpha");
        using var alice = CreateClientForPort(factory, PublicPort, AliceToken);

        var t1 = clock.GetUtcNow().AddHours(1);
        var t2 = t1.AddHours(1);
        var t3 = t2.AddHours(1);
        var t4 = t3.AddHours(1);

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

        using (var second = await alice.PostAsJsonAsync(
                   "/livetv/api/v1/recordings",
                   new
                   {
                       channelId = 103,
                       start = t3.ToString("O", CultureInfo.InvariantCulture),
                       end = t4.ToString("O", CultureInfo.InvariantCulture),
                       padStartMinutes = 5,
                   }))
        {
            Assert.Equal(HttpStatusCode.Created, second.StatusCode);
        }

        using (var middle = await alice.PostAsJsonAsync(
                   "/livetv/api/v1/recordings",
                   new
                   {
                       channelId = 102,
                       start = t2.ToString("O", CultureInfo.InvariantCulture),
                       end = t3.ToString("O", CultureInfo.InvariantCulture),
                       padStartMinutes = 5,
                       padEndMinutes = 5,
                   }))
        {
            Assert.Equal(HttpStatusCode.Created, middle.StatusCode);
            using var doc = JsonDocument.Parse(await middle.Content.ReadAsStringAsync());
            Assert.Equal(RecordingNotices.PaddingShortened, doc.RootElement.GetProperty("notice").GetString());
        }

        Assert.True(firstPatchThrew);
        var secondPatch = Assert.Single(backend.ObservedPatchBodies);
        Assert.Equal(2, secondPatch.RecordingId);
        Assert.Equal(t3, backend.TryGetStored(2)!.Value.Start);
        Assert.Contains(
            loggerProvider.Snapshot(),
            line => line.Contains("Failed to adjust neighbouring recording 1", StringComparison.Ordinal)
                    && line.Contains(nameof(InvalidOperationException), StringComparison.Ordinal));
    }

    [Fact]
    public async Task CreateRecording_ImmediateStartWithDispatcharrClockAhead_ReturnsInProgress()
    {
        var clock = new MutableTimeProvider(new DateTimeOffset(2026, 12, 26, 12, 0, 0, TimeSpan.Zero));
        var backend = new FakeDispatcharrDvrServer();
        var catalog = CreateCatalog("alpha", 101);
        var nextId = 1;

        Task<HttpResponseMessage> Handler(HttpRequestMessage request, CancellationToken ct)
        {
            if (request.Method == HttpMethod.Post && request.RequestUri!.AbsolutePath == "/api/channels/recordings/")
            {
                var id = nextId++;
                var isImmediate = id == 1;
                var startStr = isImmediate ? "2026-12-26T12:00:00.500Z" : "2026-12-26T14:00:00Z";
                var endStr = isImmediate ? "2026-12-26T13:00:00Z" : "2026-12-26T15:00:00Z";
                var created = new
                {
                    id,
                    channel = 101,
                    start_time = startStr,
                    end_time = endStr,
                    task_id = $"task-{id}",
                    custom_properties = new
                    {
                        program = new { title = isImmediate ? "Starting Now" : "Future Show" },
                    },
                };
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.Created)
                {
                    Content = new StringContent(JsonSerializer.Serialize(created), Encoding.UTF8, "application/json"),
                });
            }

            return backend.HandleAsync(request, ct);
        }

        using var factory = CreateFactory(Handler, clock, catalog);
        await EnableUserAsync(factory, "42", "alice", "alpha");
        using var alice = CreateClientForPort(factory, PublicPort, AliceToken);

        using (var immediate = await alice.PostAsJsonAsync(
                   "/livetv/api/v1/recordings",
                   new
                   {
                       channelId = 101,
                       start = "2026-12-26T12:00:00Z",
                       end = "2026-12-26T13:00:00Z",
                       title = "Starting Now",
                   }))
        {
            Assert.Equal(HttpStatusCode.Created, immediate.StatusCode);
            using var doc = JsonDocument.Parse(await immediate.Content.ReadAsStringAsync());
            Assert.Equal(RecordingStatuses.InProgress, doc.RootElement.GetProperty("status").GetString());
        }

        using (var future = await alice.PostAsJsonAsync(
                   "/livetv/api/v1/recordings",
                   new
                   {
                       channelId = 101,
                       start = "2026-12-26T14:00:00Z",
                       end = "2026-12-26T15:00:00Z",
                       title = "Future Show",
                   }))
        {
            Assert.Equal(HttpStatusCode.Created, future.StatusCode);
            using var doc = JsonDocument.Parse(await future.Content.ReadAsStringAsync());
            Assert.Equal(RecordingStatuses.Scheduled, doc.RootElement.GetProperty("status").GetString());
        }
    }

    [Fact]
    public async Task ListRecordings_StoppedAtBeforeRecordStart_ClampsRecordEndToRecordStart()
    {
        var clock = new MutableTimeProvider(new DateTimeOffset(2026, 12, 26, 13, 0, 0, TimeSpan.Zero));
        var backend = new FakeDispatcharrDvrServer();
        var catalog = CreateCatalog("alpha", 101);

        var recStart = new DateTimeOffset(2026, 12, 26, 12, 0, 0, TimeSpan.Zero);
        var recEnd = new DateTimeOffset(2026, 12, 26, 13, 0, 0, TimeSpan.Zero);
        var id = backend.SeedRecording(
            101,
            recStart,
            recEnd,
            status: "stopped",
            title: "Stopped Early",
            hasFile: true,
            stoppedAtRaw: "2026-12-26 11:55:00.123456+00:00");

        using var factory = CreateFactory(backend.HandleAsync, clock, catalog);
        await EnableUserAsync(factory, "42", "alice", "alpha");
        var ownerStore = factory.Services.GetRequiredService<IRecordingOwnerStore>();
        await ownerStore.AddRecordingOwnerAsync(
            SqliteStore.FormatRecordingKey("alpha", id),
            "alpha",
            "42",
            recStart,
            recEnd,
            0,
            0);

        using var alice = CreateClientForPort(factory, PublicPort, AliceToken);
        using var listRes = await alice.GetAsync("/livetv/api/v1/recordings");
        Assert.Equal(HttpStatusCode.OK, listRes.StatusCode);
        using var doc = JsonDocument.Parse(await listRes.Content.ReadAsStringAsync());
        var item = Assert.Single(doc.RootElement.GetProperty("recordings").EnumerateArray());
        Assert.Equal(RecordingStatuses.Stopped, item.GetProperty("status").GetString());
        Assert.Equal(recStart, item.GetProperty("recordStart").GetDateTimeOffset());
        Assert.Equal(recStart, item.GetProperty("recordEnd").GetDateTimeOffset());
    }

    private sealed class AdvancingGuideIndex(IGuideIndex inner, Action onGetSnapshotAsync) : IGuideIndex
    {
        public event EventHandler<GuideRefreshedEventArgs>? GuideRefreshed
        {
            add => inner.GuideRefreshed += value;
            remove => inner.GuideRefreshed -= value;
        }

        public GuideBackendSnapshot? GetSnapshot(string backendId) => inner.GetSnapshot(backendId);

        public Task<GuideBackendSnapshot?> GetSnapshotAsync(string backendId, CancellationToken cancellationToken = default)
        {
            onGetSnapshotAsync();
            return inner.GetSnapshotAsync(backendId, cancellationToken);
        }

        public IReadOnlyList<GuideProgramme> GetChannelProgrammes(string backendId, int channelId, DateTimeOffset start, DateTimeOffset end) =>
            inner.GetChannelProgrammes(backendId, channelId, start, end);

        public IReadOnlyDictionary<int, IReadOnlyList<GuideProgramme>> QueryWindow(string backendId, DateTimeOffset start, DateTimeOffset end, IReadOnlyList<int> channelIds) =>
            inner.QueryWindow(backendId, start, end, channelIds);

        public IEnumerable<ChannelGuideProgrammes> EnumerateWindow(string backendId, DateTimeOffset start, DateTimeOffset end) =>
            inner.EnumerateWindow(backendId, start, end);

        public (GuideProgramme? Current, GuideProgramme? Next) GetCurrentAndNext(string backendId, int channelId, DateTimeOffset asOf) =>
            inner.GetCurrentAndNext(backendId, channelId, asOf);
    }
}
