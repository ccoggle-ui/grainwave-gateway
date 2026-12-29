// SPDX-License-Identifier: AGPL-3.0-or-later
using System.Net;
using Grainwave.LiveGateway.Backends;
using Grainwave.LiveGateway.Providers;
using Grainwave.LiveGateway.Provisioning;
using Grainwave.LiveGateway.Storage;
using Grainwave.LiveGateway.Streams;
using Microsoft.Data.Sqlite;

namespace Grainwave.LiveGateway.Tests;

/// <summary>
/// Step 6b2 tests: hidden copy channels and list profiles converge from any state, against a
/// stateful Dispatcharr and the real SQLite store and profile service.
/// </summary>
public sealed partial class ProviderCopySyncServiceTests : IDisposable
{
    private static readonly DateTimeOffset BaseUtc = new(2026, 12, 28, 12, 0, 0, TimeSpan.Zero);

    private static readonly DispatcharrBackendConfig Backend = new(
        "boxd",
        "Box D",
        "http://127.0.0.1:19191",
        "unused.key",
        ChannelProfileId: 1,
        Providers:
        [
            new("xtream", "Xtream Live", [2]),
            new("primehub", "PrimeHub Backup", [3]),
            new("bluefire", "BlueFire", [4]),
        ]);

    private static readonly ProviderList Bluefire = ProviderList.Create(["bluefire"]);
    private static readonly ProviderList BluefireXtream = ProviderList.Create(["bluefire", "xtream"]);

    private readonly string _tempDir = Path.Combine(Path.GetTempPath(), $"grainwave-copy-sync-{Guid.NewGuid():N}");

    [Fact]
    public async Task IdleInstall_MakesNoDispatcharrCalls()
    {
        using var h = await CreateAsync();
        h.Index.Set(null);

        await h.Service.StartAsync(CancellationToken.None);
        await h.Service.WaitUntilIdleAsync(Backend.Id);
        h.Clock.Advance(TimeSpan.FromMinutes(10));
        await h.Service.WaitUntilIdleAsync(Backend.Id);
        h.Service.RequestSync(Backend.Id);
        h.Service.RequestSync("unknown");
        await h.Service.WaitUntilIdleAsync(Backend.Id);
        await h.Service.StopAsync(CancellationToken.None);

        Assert.Equal(0, h.Dispatcharr.Calls);
        var status = h.Service.GetStatus(Backend.Id)!;
        Assert.Equal(BaseUtc.AddMinutes(10), status.LastRunAtUtc);
        Assert.Null(status.LastError);
        Assert.Empty(status.Lists);
        Assert.Null(h.Service.GetStatus("unknown"));
    }

    [Fact]
    public async Task FirstList_CreatesCopies_EnablesThemInTheProfile_AndOnlyThenActivatesThem()
    {
        using var h = await CreateAsync();
        await h.SetListAsync("u1", "bluefire");
        h.Store.OnActivating = channelId =>
        {
            Assert.Contains(channelId, h.Dispatcharr.Profile(Bluefire).Channels);
            return Task.CompletedTask;
        };

        await h.RefreshAndRunAsync();

        // 102 and 103 lose a stream; 7005 is a Teamarr channel, which always gets a copy.
        var rows = await h.ActiveRowsAsync();
        Assert.Equal([(102, "2002"), (103, "3002"), (7005, "70051")], rows.Select(r => (r.SourceChannelId, r.StreamKey)));
        await h.AssertConvergedAsync();

        var copy = h.Dispatcharr.Channels[rows[0].CopyChannelId];
        Assert.Matches(@"^Channel 102 \[gw 102 [0-9a-f]{8}\]$", copy.Name);
        Assert.Equal((1020, 6), (copy.LogoId, copy.StreamProfileId));
        Assert.Equal("Grainwave provider copies", h.Dispatcharr.Groups[copy.GroupId!.Value]);

        var status = Assert.Single(h.Service.GetStatus(Backend.Id)!.Lists);
        Assert.Equal((Bluefire, 3, 3), (status.List, status.Wanted, status.Ready));
        Assert.Equal("Grainwave providers: bluefire", h.Dispatcharr.Profiles[status.ProfileId!.Value].Name);
        Assert.DoesNotContain(1, h.Dispatcharr.ChangedProfiles);

        // Nothing changed: nothing is written.
        var creations = h.Dispatcharr.CreateTimes.Count;
        h.Dispatcharr.ChangedProfiles.Clear();
        await h.RefreshAndRunAsync();
        Assert.Equal(creations, h.Dispatcharr.CreateTimes.Count);
        Assert.Empty(h.Dispatcharr.ChangedProfiles);
    }

    [Fact]
    public async Task SecondList_SharesCopiesWithTheSameStreams()
    {
        using var h = await CreateAsync();
        await h.SetListAsync("u1", "bluefire");
        await h.RefreshAndRunAsync();
        h.Dispatcharr.CreatedForSource.Clear();

        await h.SetListAsync("u2", "bluefire", "xtream");
        await h.RefreshAndRunAsync();

        // Only 102 has an extra stream for the second list.
        Assert.Equal([102], h.Dispatcharr.CreatedForSource);
        await h.AssertConvergedAsync();
        Assert.Equal(2, h.Dispatcharr.Profile(Bluefire).Channels.Intersect(h.Dispatcharr.Profile(BluefireXtream).Channels)
            .Count(id => h.Dispatcharr.Channels[id].Hidden));
    }

    [Fact]
    public async Task SourceStreamsChange_GetNewCopies_AndExistingCopiesAreNeverEdited()
    {
        using var h = await CreateAsync();
        await h.SetListAsync("u1", "bluefire", "xtream");
        await h.RefreshAndRunAsync();
        var before = h.Dispatcharr.CopyChannels.ToDictionary(c => c.Id, c => c.StreamIds);

        h.Dispatcharr.AddSource(102, 11, (2002, 4), (2001, 2), (2003, 4));  // gained one
        h.Dispatcharr.AddSource(103, 12, (3002, 4), (3003, 4));             // lost the PrimeHub one, gained one
        h.Dispatcharr.AddSource(7005, 7005, (70052, 4), (70051, 4));        // Teamarr reordered and added
        h.Dispatcharr.AddSource(105, 14, (5001, 2), (5002, 4));             // wrong order for the list
        await h.RefreshAndRunAsync();

        await h.AssertActiveCopiesArePlayableAsync();
        var active = (await h.ActiveRowsAsync()).Select(r => (r.SourceChannelId, r.StreamKey)).ToHashSet();
        Assert.Contains((102, "2002,2003,2001"), active);
        Assert.Contains((7005, "70052,70051"), active);
        Assert.Contains((105, "5002,5001"), active);
        Assert.DoesNotContain(active, key => key.SourceChannelId == 103 && key.StreamKey != "3002");
        Assert.All(before, copy => Assert.Equal(copy.Value, h.Dispatcharr.Channels[copy.Key].StreamIds));

        // The old copies are out of the profile now, retired after 30 minutes, gone after 60.
        Assert.Empty(before.Keys.Intersect(h.Dispatcharr.Profile(BluefireXtream).Channels));
        await h.RunForAsync(TimeSpan.FromMinutes(64));
        Assert.Empty(before.Keys.Intersect(h.Dispatcharr.Channels.Keys));
        await h.AssertConvergedAsync();
    }

    [Fact]
    public async Task CrashAfterAnyWriteWhileCreating_ConvergesWithoutDuplicates()
    {
        for (var crashAfter = 1; ; crashAfter++)
        {
            using var h = await CreateAsync();
            h.Options.CreateBatchSize = 2;
            await h.SetListAsync("u1", "bluefire");
            await h.SetListAsync("u2", "bluefire", "xtream");
            h.Refresh();

            var crashed = await RunWithCrashAsync(h, crashAfter);
            await h.AssertActiveCopiesArePlayableAsync();
            h.Restart();
            await h.RefreshAndRunAsync();

            await h.AssertConvergedAsync();
            Assert.Equal(4, h.Dispatcharr.CopyChannels.Count);
            Assert.Equal(4, h.Dispatcharr.CreateTimes.Count);
            if (!crashed)
            {
                Assert.True(crashAfter > 12, "The run made fewer writes than expected.");
                break;
            }
        }
    }

    [Fact]
    public async Task CrashAfterAnyWriteWhileReplacingRetiringAndDeleting_ConvergesWithoutLosingChannels()
    {
        for (var crashAfter = 1; ; crashAfter++)
        {
            using var h = await CreateAsync();
            await h.SetListAsync("u1", "bluefire");
            await h.RefreshAndRunAsync();
            var rows = await h.ActiveRowsAsync();

            // One copy unwanted and due for retiring, one retired and due for deleting, one changed by hand.
            // All three are handled by the run that crashes, not by one before it.
            h.Dispatcharr.AddSource(103, 12, (3002, 4));
            await h.RunForAsync(TimeSpan.FromMinutes(2));
            var old = h.Dispatcharr.AddChannel(
                ProviderCopyChannelName.Format("Old", 102, "2009"), CopyGroupId(h), hidden: true, 2009);
            await h.Store.InsertRetiredProviderCopyAsync(Backend.Id, 102, "2009", old);
            await h.RunForAsync(TimeSpan.FromMinutes(28));
            Assert.Empty(h.Dispatcharr.DeletedChannels);
            Assert.Equal(3, (await h.ActiveRowsAsync()).Length);
            ChangeStreams(h, rows[2].CopyChannelId, 2001);
            h.Clock.Advance(TimeSpan.FromMinutes(2));
            h.Refresh();

            var crashed = await RunWithCrashAsync(h, crashAfter);
            await h.AssertActiveCopiesArePlayableAsync();
            Assert.True(crashed || h.Dispatcharr.DeletedChannels.Contains(old));
            var tracked = (await h.RowsAsync()).Select(r => r.CopyChannelId).ToHashSet();
            Assert.All(
                [old, .. rows.Select(r => r.CopyChannelId)],
                id => Assert.True(tracked.Contains(id) || !h.Dispatcharr.Channels.ContainsKey(id)));
            h.Restart();
            await h.RefreshAndRunAsync();
            await h.AssertActiveCopiesArePlayableAsync();
            Assert.Equal(
                h.Dispatcharr.CopyChannels.Select(c => c.Id).Order(),
                (await h.RowsAsync()).Select(r => r.CopyChannelId).Order());

            await h.RunForAsync(TimeSpan.FromMinutes(70));
            await h.AssertConvergedAsync();
            Assert.Equal(2, h.Dispatcharr.CopyChannels.Count);
            if (!crashed)
            {
                Assert.True(crashAfter > 7, "The run made fewer writes than expected.");
                break;
            }
        }
    }

    [Fact]
    public async Task CopyWithChangedStreams_IsRetiredFirst_Replaced_AndKeptWhileItHasARecording()
    {
        using var h = await CreateAsync();
        await h.SetListAsync("u1", "bluefire");
        await h.RefreshAndRunAsync();
        var old = (await h.ActiveRowsAsync())[0];
        h.Dispatcharr.RecordOn(old.CopyChannelId);
        ChangeStreams(h, old.CopyChannelId, 2002, 2001);

        await h.RefreshAndRunAsync();

        var rows = await h.RowsAsync();
        var replacement = Assert.Single(rows, r => r.SourceChannelId == 102 && r.State == ProviderCopyStates.Active);
        Assert.Equal("2002", replacement.StreamKey);
        Assert.NotEqual(old.CopyChannelId, replacement.CopyChannelId);
        var tracked = Assert.Single(rows, r => r.CopyChannelId == old.CopyChannelId);
        Assert.Equal((ProviderCopyStates.Retired, "2002,2001"), (tracked.State, tracked.StreamKey));
        Assert.DoesNotContain(old.CopyChannelId, h.Dispatcharr.Profile(Bluefire).Channels);

        await h.RunForAsync(TimeSpan.FromMinutes(70));
        Assert.Contains(old.CopyChannelId, h.Dispatcharr.Channels);
        h.Dispatcharr.Recordings.Clear();
        await h.RefreshAndRunAsync();
        Assert.DoesNotContain(old.CopyChannelId, h.Dispatcharr.Channels);
        await h.AssertConvergedAsync();
    }

    [Fact]
    public async Task ViewersOfACopy_AreStoppedOnlyWhenItGetsOtherStreams()
    {
        using var h = await CreateAsync();
        await h.SetListAsync("u1", "bluefire", "xtream");
        await h.RefreshAndRunAsync();
        var gained = Assert.Single(await h.ActiveRowsAsync(), r => r.StreamKey == "2002,2001");
        var lost = Assert.Single(await h.ActiveRowsAsync(), r => r.StreamKey == "70051");
        await using var ts = Register(h, gained.CopyChannelId, tokenKey: "ts");
        Assert.True(h.Streams.TryTakeOverSlot("ts", "viewer", out var hls));
        h.Streams.SetResolvedChannel(hls!, Backend.Id, 102, gained.CopyChannelId);
        await using var onSource = Register(h, 102, tokenKey: null);
        await using var onLost = Register(h, lost.CopyChannelId, tokenKey: null);
        ChangeStreams(h, gained.CopyChannelId, 2002, 2001, 3001);
        ChangeStreams(h, lost.CopyChannelId);

        await h.RefreshAndRunAsync();

        Assert.True(ts.IsCancellationRequested);
        Assert.True(hls!.IsCancellationRequested);
        Assert.False(onSource.IsCancellationRequested);
        Assert.False(onLost.IsCancellationRequested);
        await hls.DisposeAsync();
    }

    [Fact]
    public async Task ChangedCopy_WhoseNewStreamsAreAlreadyRecorded_GetsAKeyOfItsOwn()
    {
        using var h = await CreateAsync();
        await h.SetListAsync("u1", "bluefire");
        await h.SetListAsync("u2", "bluefire", "xtream");
        await h.RefreshAndRunAsync();
        var both = Assert.Single(await h.ActiveRowsAsync(), r => r.StreamKey == "2002,2001");
        ChangeStreams(h, both.CopyChannelId, 2002);

        await h.RefreshAndRunAsync();

        var rows = await h.RowsAsync();
        Assert.True(ProviderStreamKey.IsReplacedCopy(rows.Single(r => r.CopyChannelId == both.CopyChannelId).StreamKey));
        await h.AssertActiveCopiesArePlayableAsync();
        Assert.Contains(rows, r => r.StreamKey == "2002,2001" && r.State == ProviderCopyStates.Active);
    }

    [Fact]
    public async Task CopyMadeVisible_IsReplacedButNeverDeleted_AndAMissingOneIsForgottenAndRecreated()
    {
        using var h = await CreateAsync();
        await h.SetListAsync("u1", "bluefire");
        await h.RefreshAndRunAsync();
        var rows = await h.ActiveRowsAsync();
        var visible = h.Dispatcharr.Channels[rows[0].CopyChannelId] with { Hidden = false };
        h.Dispatcharr.Channels[visible.Id] = visible;
        h.Dispatcharr.Channels.Remove(rows[1].CopyChannelId);
        h.Dispatcharr.Profile(Bluefire).Channels.Remove(rows[1].CopyChannelId);

        await h.RefreshAndRunAsync();

        var after = await h.RowsAsync();
        Assert.DoesNotContain(after, r => r.CopyChannelId == rows[1].CopyChannelId);
        Assert.Equal(ProviderCopyStates.Retired, after.Single(r => r.CopyChannelId == visible.Id).State);
        Assert.Equal(3, after.Count(r => r.State == ProviderCopyStates.Active));
        await h.AssertActiveCopiesArePlayableAsync();

        await h.RunForAsync(TimeSpan.FromMinutes(70));
        Assert.Same(visible, h.Dispatcharr.Channels[visible.Id]);
        Assert.Empty(h.Dispatcharr.DeletedChannels);
    }

    [Fact]
    public async Task Leftovers_AreAdoptedWhenWanted_DeletedLaterWhenNot_AndForeignChannelsAreNeverTouched()
    {
        using var h = await CreateAsync();
        var d = h.Dispatcharr;
        d.Groups[7] = ProviderCopyChannelName.GroupName;
        var wantedName = ProviderCopyChannelName.Format("Channel 102", 102, "2002");
        var adopted = d.AddChannel(wantedName, 7, hidden: true, 2002);
        var duplicate = d.AddChannel(wantedName, 7, hidden: true, 2002);
        var wrongStreams = d.AddChannel(ProviderCopyChannelName.Format("Channel 103", 103, "3002"), 7, hidden: true, 3002, 3001);
        var withoutStreams = d.AddChannel(ProviderCopyChannelName.Format("Channel 104", 104, "4001"), 7, hidden: true);
        int[] foreign =
        [
            d.AddChannel(wantedName, 1, hidden: true, 2002),
            d.AddChannel(wantedName, null, hidden: true, 2002),
            d.AddChannel("Hidden by hand", 7, hidden: true, 2002),
            d.AddChannel(wantedName, 7, hidden: false, 2002),
        ];
        var foreignChannels = foreign.Select(id => d.Channels[id]).ToArray();
        await h.SetListAsync("u1", "bluefire");

        await h.RefreshAndRunAsync();

        Assert.Equal([103, 7005], d.CreatedForSource.Order());
        var active = await h.ActiveRowsAsync();
        Assert.Contains(active, r => r.CopyChannelId == adopted && r.StreamKey == "2002");
        Assert.Empty(active.Select(r => r.CopyChannelId).Intersect([duplicate, wrongStreams, withoutStreams, .. foreign]));
        await h.AssertActiveCopiesArePlayableAsync();

        await h.RunForAsync(TimeSpan.FromMinutes(34));
        Assert.Equal([duplicate, wrongStreams, withoutStreams], d.DeletedChannels.Order());
        Assert.Equal(foreignChannels, foreign.Select(id => d.Channels[id]));
        Assert.Empty((await h.RowsAsync()).Select(r => r.CopyChannelId).Intersect(foreign));
    }

    [Fact]
    public async Task RenamedOrMovedCopy_IsNeverDeleted()
    {
        using var h = await CreateAsync();
        await h.SetListAsync("u1", "bluefire");
        await h.RefreshAndRunAsync();
        var rows = await h.ActiveRowsAsync();
        h.Dispatcharr.Channels[rows[0].CopyChannelId] = h.Dispatcharr.Channels[rows[0].CopyChannelId] with { Name = "Mine now" };
        h.Dispatcharr.Channels[rows[1].CopyChannelId] = h.Dispatcharr.Channels[rows[1].CopyChannelId] with { GroupId = 1 };

        await h.SetListAsync("u1");
        await h.RunForAsync(TimeSpan.FromMinutes(90));

        Assert.Equal([rows[2].CopyChannelId], h.Dispatcharr.DeletedChannels);
        Assert.Equal(1, h.Logs.Entries.Count(e => e.Contains($"Copy channel {rows[0].CopyChannelId} ", StringComparison.Ordinal)));
    }

    [Theory]
    [InlineData("missing")]
    [InlineData("stale")]
    [InlineData("empty")]
    public async Task UnusableSnapshot_ChangesNothing(string kind)
    {
        using var h = await CreateAsync();
        await h.SetListAsync("u1", "bluefire");
        await h.RefreshAndRunAsync();
        h.Dispatcharr.AddSource(103, 12, (3002, 4));
        await h.RefreshAndRunAsync();
        var rows = await h.RowsAsync();
        ChangeStreams(h, rows[0].CopyChannelId, 2001);
        var sources = h.Dispatcharr.Sources.ToArray();
        if (kind == "empty")
        {
            h.Dispatcharr.Sources.Clear();
        }

        var calls = h.Dispatcharr.Calls;
        for (var i = 0; i < 10; i++)
        {
            h.Clock.Advance(TimeSpan.FromMinutes(10));
            h.Refresh(stale: kind == "stale");
            if (kind == "missing")
            {
                h.Index.Set(null);
            }

            await h.Service.RunBackendAsync(Backend.Id);
        }

        Assert.Equal(calls, h.Dispatcharr.Calls);
        Assert.Equal(rows, await h.RowsAsync());
        Assert.NotNull(h.Service.GetStatus(Backend.Id)!.LastError);

        // The copy of 103 was unwanted before; time without a usable snapshot does not count.
        foreach (var source in sources)
        {
            h.Dispatcharr.Sources[source.Key] = source.Value;
        }

        await h.RefreshAndRunAsync();
        await h.RunForAsync(TimeSpan.FromMinutes(28));
        Assert.Contains(await h.ActiveRowsAsync(), r => r.SourceChannelId == 103);
        await h.RunForAsync(TimeSpan.FromMinutes(2));
        Assert.DoesNotContain(await h.ActiveRowsAsync(), r => r.SourceChannelId == 103);
    }

    [Fact]
    public async Task MuchSmallerSnapshot_RetiresNothingUntilThreeRefreshesInARowAgree_ButStillCreates()
    {
        using var h = await CreateAsync();
        await h.SetListAsync("u1", "bluefire");
        await h.RefreshAndRunAsync();
        Assert.Equal(3, (await h.ActiveRowsAsync()).Length);

        var all = h.Dispatcharr.Sources.ToDictionary();
        h.Dispatcharr.Sources.Clear();
        h.Dispatcharr.AddSource(106, 15, (6001, 2), (6002, 4));
        h.Dispatcharr.AddSource(107, 16, (7001, 4));

        // Two small refreshes, a failed one, two more: never three in a row, so no time counts.
        await h.Service.StartAsync(CancellationToken.None);
        await h.Service.WaitUntilIdleAsync(Backend.Id);
        foreach (var succeeded in new[] { true, true, false, true, true })
        {
            h.Clock.Advance(TimeSpan.FromMinutes(2));
            h.Refresh();
            h.Index.RaiseRefreshCompleted(succeeded);
            await h.Service.WaitUntilIdleAsync(Backend.Id);
        }

        await h.Service.StopAsync(CancellationToken.None);
        Assert.Equal(4, (await h.ActiveRowsAsync()).Length);
        Assert.Contains(await h.ActiveRowsAsync(), r => r.SourceChannelId == 106);
        Assert.DoesNotContain(await h.RowsAsync(), r => r.State == ProviderCopyStates.Retired);

        // The same refresh seen twice is not another one that agrees; a new one is.
        await h.Service.RunBackendAsync(Backend.Id);
        Assert.Contains("not retiring", h.Logs.Entries.Last(), StringComparison.Ordinal);
        await h.RunForAsync(TimeSpan.FromMinutes(32));
        Assert.Equal([106], (await h.ActiveRowsAsync()).Select(r => r.SourceChannelId));
        Assert.Equal(5, all.Count);
    }

    [Fact]
    public async Task Clock_RetiresAfter30Minutes_AndDeletesAfter30More_UnlessARecordingOrStreamUsesTheCopy()
    {
        using var h = await CreateAsync();
        await h.SetListAsync("u1", "bluefire", "xtream");
        await h.RefreshAndRunAsync();
        var rows = await h.ActiveRowsAsync();
        var (recorded, streamed, handedOver) = (rows[0].CopyChannelId, rows[1].CopyChannelId, rows[2].CopyChannelId);
        h.Dispatcharr.RecordOn(recorded, "scheduled");
        var stream = Register(h, streamed, tokenKey: null);
        var ts = Register(h, handedOver, tokenKey: "ts");
        Assert.True(h.Streams.TryTakeOverSlot("ts", "viewer", out var hls));

        await h.SetListAsync("u1", "primehub");
        await h.RefreshAndRunAsync();
        await h.RunForAsync(TimeSpan.FromMinutes(28));
        Assert.Equal(3, (await h.ActiveRowsAsync()).Count(r => rows.Any(old => old.CopyChannelId == r.CopyChannelId)));
        await h.RunForAsync(TimeSpan.FromMinutes(2));
        Assert.DoesNotContain(await h.ActiveRowsAsync(), r => rows.Any(old => old.CopyChannelId == r.CopyChannelId));
        Assert.False(stream.IsCancellationRequested || hls!.IsCancellationRequested);

        await h.RunForAsync(TimeSpan.FromMinutes(40));
        Assert.Empty(h.Dispatcharr.DeletedChannels);

        // Unknown recordings keep everything.
        await stream.DisposeAsync();
        await ts.DisposeAsync();
        await hls!.DisposeAsync();
        h.Dispatcharr.RecordingsFailure = new DispatcharrClientException("down", HttpStatusCode.BadGateway);
        await h.RefreshAndRunAsync();
        Assert.Empty(h.Dispatcharr.DeletedChannels);
        Assert.Equal("recordings read: HTTP 502", h.Service.GetStatus(Backend.Id)!.LastError);

        h.Dispatcharr.RecordingsFailure = null;
        var reads = h.Dispatcharr.RecordingReads;
        await h.RefreshAndRunAsync();
        Assert.Equal(reads + 1, h.Dispatcharr.RecordingReads);
        Assert.Equal([streamed, handedOver], h.Dispatcharr.DeletedChannels.Order());
        Assert.Contains(await h.RowsAsync(), r => r.CopyChannelId == recorded);
    }

    [Fact]
    public async Task RetiredCopyWantedAgain_IsReactivatedInsteadOfCreated()
    {
        using var h = await CreateAsync();
        await h.SetListAsync("u1", "bluefire");
        await h.RefreshAndRunAsync();
        var rows = await h.ActiveRowsAsync();
        await h.SetListAsync("u1", "xtream");
        await h.RefreshAndRunAsync();
        await h.RunForAsync(TimeSpan.FromMinutes(32));
        Assert.Empty((await h.ActiveRowsAsync()).IntersectBy(rows.Select(r => r.CopyChannelId), r => r.CopyChannelId));
        h.Dispatcharr.CreateTimes.Clear();

        await h.SetListAsync("u1", "bluefire");
        await h.RefreshAndRunAsync();

        Assert.Empty(h.Dispatcharr.CreateTimes);
        Assert.Empty(rows.Select(r => r.CopyChannelId).Except((await h.ActiveRowsAsync()).Select(r => r.CopyChannelId)));
        await h.AssertActiveCopiesArePlayableAsync();
    }

    [Fact]
    public async Task LastListRemoved_IsCleanedUpByTheTimer_ThenGoesQuiet_AndNoProfileIsDeleted()
    {
        using var h = await CreateAsync();
        h.Dispatcharr.Profiles[2] = new FakeProfile("PrimeHubOnly", [101, 104]);
        await h.SetListAsync("u1", "bluefire");
        h.Refresh();
        await h.Service.StartAsync(CancellationToken.None);
        await h.Service.WaitUntilIdleAsync(Backend.Id);
        Assert.Equal(3, h.Dispatcharr.CopyChannels.Count);

        // The index no longer refreshes; its snapshot goes away.
        await h.SetListAsync("u1");
        h.Index.Set(null);
        for (var i = 0; i < 9; i++)
        {
            h.Clock.Advance(TimeSpan.FromMinutes(10));
            await h.Service.WaitUntilIdleAsync(Backend.Id);
        }

        Assert.Empty(await h.RowsAsync());
        Assert.Empty(h.Dispatcharr.CopyChannels);
        Assert.Empty(h.Dispatcharr.Profile(Bluefire).Channels);
        Assert.Equal([101, 102], h.Dispatcharr.Profiles[1].Channels.Order());
        Assert.Equal([101, 104], h.Dispatcharr.Profiles[2].Channels.Order());

        var calls = h.Dispatcharr.Calls;
        h.Clock.Advance(TimeSpan.FromMinutes(10));
        await h.Service.WaitUntilIdleAsync(Backend.Id);
        await h.Service.StopAsync(CancellationToken.None);
        Assert.Equal(calls, h.Dispatcharr.Calls);
    }

    [Fact]
    public async Task UnusedProfile_IsEmptiedAfterAnHour_ButNotIfItsListComesBackMeanwhile()
    {
        using var h = await CreateAsync();
        await h.SetListAsync("u1", "bluefire");
        await h.SetListAsync("u2", "xtream");
        await h.RefreshAndRunAsync();
        await h.SetListAsync("u1", "xtream");
        await h.RefreshAndRunAsync();
        await h.RunForAsync(TimeSpan.FromMinutes(58));
        Assert.NotEmpty(h.Dispatcharr.Profile(Bluefire).Channels);

        // The list is saved again after the run looked at the lists and before the profile's lock
        // is taken. The listings are the sync of the used list, the search for unused profiles,
        // and then the lookup of the profile to empty.
        h.Clock.Advance(TimeSpan.FromMinutes(2));
        h.Refresh();
        var listings = 0;
        h.Dispatcharr.OnListProfiles = () =>
        {
            if (++listings == 3)
            {
                h.SetListAsync("u1", "bluefire").GetAwaiter().GetResult();
            }
        };
        await h.Service.RunBackendAsync(Backend.Id);
        Assert.Equal(3, listings);
        Assert.NotEmpty(h.Dispatcharr.Profile(Bluefire).Channels);

        h.Dispatcharr.OnListProfiles = null;
        await h.SetListAsync("u1", "xtream");
        await h.RefreshAndRunAsync();
        Assert.Empty(h.Dispatcharr.Profile(Bluefire).Channels);
    }

    [Fact]
    public async Task ThreeFailuresInARow_StopTheRun_AndBackOff()
    {
        using var h = await CreateAsync();
        for (var id = 201; id < 210; id++)
        {
            h.Dispatcharr.AddSource(id, id, (id * 10, 2), ((id * 10) + 1, 4));
        }

        await h.SetListAsync("u1", "bluefire");
        h.Refresh();
        h.Dispatcharr.OnCreate = _ =>
        {
            h.Service.RequestSync(Backend.Id);
            throw new DispatcharrClientException("http://user:secret@provider", HttpStatusCode.InternalServerError);
        };
        await h.Service.StartAsync(CancellationToken.None);
        await h.Service.WaitUntilIdleAsync(Backend.Id);

        Assert.Equal(3, h.Dispatcharr.CreateTimes.Count);
        var status = h.Service.GetStatus(Backend.Id)!;
        Assert.Equal("copy creation: HTTP 500", status.LastError);
        Assert.Equal(status.LastRunAtUtc!.Value.AddMinutes(1), status.BackoffUntilUtc);
        Assert.True(status.Pending);

        // Requests wait for the back-off, which grows with each failed run.
        var calls = h.Dispatcharr.Calls;
        h.Service.RequestSync(Backend.Id);
        h.Index.RaiseRefreshCompleted(succeeded: true);
        await h.Service.WaitUntilIdleAsync(Backend.Id);
        Assert.Equal(calls, h.Dispatcharr.Calls);
        foreach (var minutes in new[] { 2, 5, 10, 10 })
        {
            h.Clock.Advance(h.Service.GetStatus(Backend.Id)!.BackoffUntilUtc!.Value - h.Clock.GetUtcNow());
            await h.Service.WaitUntilIdleAsync(Backend.Id);
            status = h.Service.GetStatus(Backend.Id)!;
            Assert.Equal(status.LastRunAtUtc!.Value.AddMinutes(minutes), status.BackoffUntilUtc);
        }

        h.Dispatcharr.OnCreate = null;
        h.Clock.Advance(TimeSpan.FromMinutes(10));
        await h.Service.WaitUntilIdleAsync(Backend.Id);
        await h.Service.StopAsync(CancellationToken.None);
        Assert.Null(h.Service.GetStatus(Backend.Id)!.LastError);
        Assert.Null(h.Service.GetStatus(Backend.Id)!.BackoffUntilUtc);
        await h.AssertConvergedAsync();
        Assert.DoesNotContain(h.Logs.Entries, e => e.Contains("secret", StringComparison.Ordinal));
    }

    [Fact]
    public async Task CreationThatTimedOutButHappened_IsAdoptedByTheNextRun()
    {
        using var h = await CreateAsync();
        await h.SetListAsync("u1", "bluefire");
        h.Dispatcharr.ChangeCreated = _ => throw new DispatcharrClientException("timeout");

        await h.RefreshAndRunAsync();
        Assert.Empty(await h.ActiveRowsAsync());
        Assert.Equal(3, h.Dispatcharr.CopyChannels.Count);

        h.Dispatcharr.ChangeCreated = null;
        await h.RefreshAndRunAsync();
        Assert.Equal(3, h.Dispatcharr.CreateTimes.Count);
        await h.AssertConvergedAsync();
    }

    [Fact]
    public async Task RejectedChannel_IsSkippedUntilTheNextRefresh_WithoutStoppingTheRest()
    {
        using var h = await CreateAsync();
        await h.SetListAsync("u1", "bluefire");
        h.Dispatcharr.DeletedStreams.Add(2002);

        await h.RefreshAndRunAsync();
        Assert.Equal([103, 7005], (await h.ActiveRowsAsync()).Select(r => r.SourceChannelId));
        Assert.Null(h.Service.GetStatus(Backend.Id)!.BackoffUntilUtc);

        h.Dispatcharr.CreateTimes.Clear();
        h.Clock.Advance(TimeSpan.FromMinutes(1));
        await h.Service.RunBackendAsync(Backend.Id);
        Assert.Empty(h.Dispatcharr.CreateTimes);

        h.Dispatcharr.DeletedStreams.Clear();
        await h.RefreshAndRunAsync();
        await h.AssertConvergedAsync();
    }

    [Fact]
    public async Task ChannelCreatedWithOtherStreams_IsNeverActivated_AndDeletedLater()
    {
        using var h = await CreateAsync();
        await h.SetListAsync("u1", "bluefire");
        h.Dispatcharr.ChangeCreated = created =>
        {
            if (!created.Name.Contains("[gw 102 ", StringComparison.Ordinal))
            {
                return created;
            }

            ChangeStreams(h, created.Id, 2002, 2001);
            return created with { StreamIds = [2002, 2001] };
        };

        await h.RefreshAndRunAsync();
        Assert.Equal([103, 7005], (await h.ActiveRowsAsync()).Select(r => r.SourceChannelId));
        var wrong = Assert.Single(await h.RowsAsync(), r => r.SourceChannelId == 102);
        Assert.Equal(ProviderCopyStates.Retired, wrong.State);

        h.Dispatcharr.ChangeCreated = null;
        await h.RunForAsync(TimeSpan.FromMinutes(32));
        Assert.DoesNotContain(wrong.CopyChannelId, h.Dispatcharr.Channels);
        await h.AssertConvergedAsync();
    }

    [Fact]
    public async Task FailedHiddenRead_EndsTheRunWithoutWrites()
    {
        using var h = await CreateAsync();
        await h.SetListAsync("u1", "bluefire");
        await h.RefreshAndRunAsync();
        var rows = await h.RowsAsync();
        h.Dispatcharr.ChangedProfiles.Clear();
        h.Dispatcharr.HiddenFailure = new DispatcharrClientException("down", HttpStatusCode.BadGateway);
        h.Dispatcharr.AddSource(105, 14, (5001, 2), (5002, 4));

        await h.RunForAsync(TimeSpan.FromMinutes(80));

        Assert.Equal(rows, await h.RowsAsync());
        Assert.Empty(h.Dispatcharr.ChangedProfiles);
        Assert.Equal("sync: HTTP 502", h.Service.GetStatus(Backend.Id)!.LastError);
    }

    [Fact]
    public async Task IncompleteHiddenList_ChangesNothing_BacksOff_AndIsLoggedOnce()
    {
        using var h = await CreateAsync();
        await h.SetListAsync("u1", "bluefire");
        await h.RefreshAndRunAsync();
        var rows = await h.RowsAsync();
        var channels = h.Dispatcharr.Channels.Values.ToArray();
        await using var viewer = Register(h, rows[0].CopyChannelId, tokenKey: null);
        h.Dispatcharr.MissingFromHiddenList.UnionWith(rows.Select(r => r.CopyChannelId));

        await h.Service.StartAsync(CancellationToken.None);
        h.Service.RequestSync(Backend.Id);
        await h.Service.WaitUntilIdleAsync(Backend.Id);
        for (var run = 0; run < 3; run++)
        {
            var status = h.Service.GetStatus(Backend.Id)!;
            Assert.Equal("hidden channels: incomplete list", status.LastError);
            Assert.NotNull(status.BackoffUntilUtc);
            h.Clock.Advance(status.BackoffUntilUtc.Value - h.Clock.GetUtcNow());
            await h.Service.WaitUntilIdleAsync(Backend.Id);
        }

        Assert.Equal(rows, await h.RowsAsync());
        Assert.Equal(channels, h.Dispatcharr.Channels.Values);
        Assert.False(viewer.IsCancellationRequested);
        Assert.Single(h.Logs.Entries, e => e.StartsWith("Warning", StringComparison.Ordinal));

        h.Dispatcharr.MissingFromHiddenList.Clear();
        h.Clock.Advance(TimeSpan.FromMinutes(10));
        await h.Service.WaitUntilIdleAsync(Backend.Id);
        await h.Service.StopAsync(CancellationToken.None);
        Assert.Null(h.Service.GetStatus(Backend.Id)!.LastError);
        Assert.Equal(rows, await h.RowsAsync());
    }

    [Fact]
    public async Task CopiesChanged_IsRaisedAsSoonAsACopyIsRetired_AndAfterARunThatChangedCopies()
    {
        using var h = await CreateAsync();
        await h.SetListAsync("u1", "bluefire");
        var creations = new List<int>();
        h.Service.CopiesChanged += (_, _) => throw new InvalidOperationException("synthetic subscriber failure");
        h.Service.CopiesChanged += (_, args) =>
        {
            Assert.Equal(Backend.Id, args.BackendId);
            creations.Add(h.Dispatcharr.CreateTimes.Count);
        };

        await h.RefreshAndRunAsync();
        Assert.Equal([3], creations);
        await h.RefreshAndRunAsync();
        Assert.Equal([3], creations);

        // Retired before the replacement is made.
        ChangeStreams(h, (await h.ActiveRowsAsync())[0].CopyChannelId, 2001);
        await h.RefreshAndRunAsync();
        Assert.Equal([3, 3, 4], creations);

        // The run fails after it retired one.
        ChangeStreams(h, (await h.ActiveRowsAsync())[0].CopyChannelId, 2001);
        h.Dispatcharr.OnCreate = _ => throw new DispatcharrClientException("down", HttpStatusCode.BadGateway);
        await h.RefreshAndRunAsync();
        Assert.Equal([3, 3, 4, 4], creations);
    }

    [Fact]
    public async Task Creation_IsPacedToFiveASecond_AndReadsHiddenChannelsOnce()
    {
        using var h = await CreateAsync();
        for (var id = 201; id <= 260; id++)
        {
            h.Dispatcharr.AddSource(id, id, (id * 10, 2), ((id * 10) + 1, 4));
        }

        await h.SetListAsync("u1", "bluefire");
        await h.RefreshAndRunAsync();

        var times = h.Dispatcharr.CreateTimes;
        Assert.Equal(63, times.Count);
        Assert.All(times.Zip(times.Skip(5)), pair => Assert.True(pair.Second - pair.First >= TimeSpan.FromSeconds(1)));
        Assert.Equal(1, h.Dispatcharr.HiddenReads);
        await h.AssertConvergedAsync();
    }

    [Fact]
    public async Task ListsChangedDuringARun_AreFollowed_AndTheSmallestListGoesFirst()
    {
        using var h = await CreateAsync();
        h.Options.CreateBatchSize = 2;
        for (var id = 201; id <= 210; id++)
        {
            h.Dispatcharr.AddSource(id, id, (id * 10, 2), ((id * 10) + 1, 4));
        }

        h.Dispatcharr.AddSource(301, 301, (3011, 3), (3012, 2));
        await h.SetListAsync("u1", "bluefire");
        await h.SetListAsync("u2", "primehub");
        h.Dispatcharr.OnCreate = async _ =>
        {
            if (h.Dispatcharr.CreateTimes.Count == 3)
            {
                await h.SetListAsync("u1", "primehub");
            }
        };

        await h.RefreshAndRunAsync();

        // PrimeHub needs 103 and 301. BlueFire's first batch was under way when its last user left.
        Assert.Equal([103, 301], h.Dispatcharr.CreatedForSource.Take(2).Order());
        Assert.Equal(4, h.Dispatcharr.CreatedForSource.Count);
        Assert.Equal(ProviderList.Create(["primehub"]), Assert.Single(h.Service.GetStatus(Backend.Id)!.Lists).List);
        await h.AssertConvergedAsync();
    }

    [Fact]
    public async Task ProfileSyncBetweenEnableAndActivate_IsCorrectedInTheSameRun()
    {
        using var h = await CreateAsync();
        await h.SetListAsync("u1", "bluefire");
        h.Store.OnActivating = async channelId =>
        {
            // An admin save of another user on this list, and the first user of a new one.
            await h.Profiles.SyncMembershipAsync(Backend, Bluefire);
            await h.SetListAsync("u2", "bluefire", "xtream");
            await h.Profiles.SyncMembershipAsync(Backend, BluefireXtream);
            Assert.DoesNotContain(channelId, h.Dispatcharr.Profile(Bluefire).Channels);
        };

        await h.RefreshAndRunAsync();

        h.Store.OnActivating = null;
        await h.AssertConvergedAsync();
    }

    [Fact]
    public async Task ProfileUpdateFailure_KeepsCopiesInactive_AndTheNextRunFinishesThem()
    {
        using var h = await CreateAsync();
        await h.SetListAsync("u1", "bluefire");
        await h.SetListAsync("u2", "bluefire", "xtream");
        await h.RefreshAndRunAsync();
        var failing = h.Dispatcharr.Profiles.Single(p => p.Value == h.Dispatcharr.Profile(BluefireXtream)).Key;
        h.Dispatcharr.AddSource(105, 14, (5001, 3), (5002, 4));
        h.Dispatcharr.OnUpdateProfile = id =>
        {
            if (id == failing)
            {
                throw new DispatcharrClientException("down", HttpStatusCode.BadGateway);
            }
        };

        await h.RefreshAndRunAsync();
        Assert.DoesNotContain(await h.ActiveRowsAsync(), r => r.SourceChannelId == 105);

        h.Dispatcharr.OnUpdateProfile = null;
        await h.RefreshAndRunAsync();
        Assert.Equal(1, h.Dispatcharr.CreatedForSource.Count(id => id == 105));
        await h.AssertConvergedAsync();
    }

    [Fact]
    public async Task ProfileDeletedInDispatcharr_IsRecreated_AndReported()
    {
        using var h = await CreateAsync();
        await h.SetListAsync("u1", "bluefire");
        await h.RefreshAndRunAsync();
        var oldId = Assert.Single(h.Service.GetStatus(Backend.Id)!.Lists).ProfileId!.Value;
        var events = new List<ProviderListProfileChangedEventArgs>();
        h.Service.ListProfileChanged += (_, args) => events.Add(args);
        await h.RefreshAndRunAsync();
        Assert.Empty(events);

        h.Dispatcharr.Profiles.Remove(oldId);
        await h.RefreshAndRunAsync();

        var newId = Assert.Single(h.Service.GetStatus(Backend.Id)!.Lists).ProfileId!.Value;
        Assert.NotEqual(oldId, newId);
        Assert.Equal(new ProviderListProfileChangedEventArgs(Backend.Id, Bluefire, oldId, newId), Assert.Single(events));
        await h.AssertConvergedAsync();
    }

    [Fact]
    public async Task FailingBackend_DoesNotStopTheOthers()
    {
        using var h = await CreateAsync(Backend with { Id = "broken" }, Backend);
        await h.SetListAsync("u1", "bluefire");
        h.Refresh();

        await h.Service.StartAsync(CancellationToken.None);
        await h.Service.WaitUntilIdleAsync("broken");
        await h.Service.WaitUntilIdleAsync(Backend.Id);
        h.Service.RequestSync("broken");
        await h.Service.WaitUntilIdleAsync("broken");
        await h.Service.StopAsync(CancellationToken.None);

        Assert.Equal("sync: InvalidOperationException", h.Service.GetStatus("broken")!.LastError);
        Assert.Null(h.Service.GetStatus(Backend.Id)!.LastError);
        await h.AssertConvergedAsync();
    }

    [Fact]
    public void ChannelName_StaysUnderTheLimit_AndTheMarkerSurvives()
    {
        var name = ProviderCopyChannelName.Format(new string('x', 234) + "\U0001F3C8" + new string('y', 100), 3350, "1,2");

        Assert.True(name.Length < 255);
        Assert.DoesNotContain(name, c => char.IsSurrogate(c) && !name.Contains("\U0001F3C8", StringComparison.Ordinal));
        Assert.True(ProviderCopyChannelName.TryParseSourceChannelId(name, out var sourceId));
        Assert.Equal(3350, sourceId);
        Assert.False(ProviderCopyChannelName.TryParseSourceChannelId("News [gw 12 abcdef01] HD", out _));
        Assert.False(ProviderCopyChannelName.TryParseSourceChannelId("News [gw 99999999999 abcdef01]", out _));
        Assert.False(ProviderCopyChannelName.TryParseSourceChannelId("News [gw 0 abcdef01]", out _));
    }

    public void Dispose()
    {
        SqliteConnection.ClearAllPools();
        if (Directory.Exists(_tempDir))
        {
            try
            {
                Directory.Delete(_tempDir, recursive: true);
            }
            catch (IOException)
            {
                // Best-effort temp cleanup on Windows.
            }
        }
    }

    private async Task<Harness> CreateAsync(params DispatcharrBackendConfig[] backends)
    {
        var h = await Harness.CreateAsync(_tempDir, backends);
        h.Dispatcharr.AddSource(101, 10, (1001, 4));
        h.Dispatcharr.AddSource(102, 11, (2001, 2), (2002, 4));
        h.Dispatcharr.AddSource(103, 12, (3001, 3), (3002, 4));
        h.Dispatcharr.AddSource(104, 13, (4001, 2));
        h.Dispatcharr.AddSource(7005, 7005, (70051, 4));
        return h;
    }

    /// <summary>Runs the service until it dies after the given write; false if it finished first.</summary>
    private static async Task<bool> RunWithCrashAsync(Harness h, int crashAfter)
    {
        using var crash = new CancellationTokenSource();
        h.Writes.Arm(crashAfter, crash);
        try
        {
            await h.Service.RunBackendAsync(Backend.Id, crash.Token);
            return false;
        }
        catch (OperationCanceledException)
        {
            return true;
        }
        finally
        {
            h.Writes.Disarm();
        }
    }

    private static void ChangeStreams(Harness h, int channelId, params int[] streamIds) =>
        h.Dispatcharr.Channels[channelId] = h.Dispatcharr.Channels[channelId] with { StreamIds = streamIds };

    private static int CopyGroupId(Harness h) =>
        h.Dispatcharr.Groups.Single(g => g.Value == ProviderCopyChannelName.GroupName).Key;

    private static StreamRegistration Register(Harness h, int upstreamChannelId, string? tokenKey)
    {
        var registration = h.Streams.TryRegister(
            "viewer", 5, null, StreamTranscodeKind.None, groupId: null, groupStreamLimit: null, tokenKey).Registration!;
        h.Streams.SetResolvedChannel(registration, Backend.Id, 102, upstreamChannelId);
        return registration;
    }
}
