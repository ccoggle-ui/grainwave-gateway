// SPDX-License-Identifier: AGPL-3.0-or-later
using Grainwave.LiveGateway.Backends;
using Grainwave.LiveGateway.Dvr;
using Grainwave.LiveGateway.Providers;
using Grainwave.LiveGateway.Storage;
using static Grainwave.LiveGateway.Tests.ProviderListHarness;

namespace Grainwave.LiveGateway.Tests;

/// <summary>
/// Step 7a: a change of a user's effective list is checked first, stops exactly the affected
/// users, and converges with whatever else is going on.
/// </summary>
public sealed class ProviderListChangeCoordinatorTests
{
    private static readonly ConflictingRecordingSummary Match =
        new("main:5", "Match", 101, StartUtc.AddHours(1), RecordingStatuses.Scheduled, "Channel 101");

    [Fact]
    public async Task SetUserList_StopsTheUserAndMovesTheirAccount()
    {
        using var harness = await StartAsync();
        await harness.AddUserAsync("u1");
        await harness.AddUserAsync("bystander");
        var before = await harness.UserAsync("u1");
        var stream = harness.Streams.TryRegister("u1", 3).Registration!;
        var otherStream = harness.Streams.TryRegister("bystander", 3).Registration!;

        var result = await harness.Coordinator.SetUserListAsync(UserList("u1", Bluefire, before.UpdatedAt));

        Assert.Equal(ProviderListChangeStatus.Ok, result.Status);
        Assert.False(result.SyncPending);
        Assert.Equal(await harness.UserAsync("u1"), result.Value);
        Assert.Equal(Bluefire, result.Value!.EffectiveProviderList);
        Assert.Equal(before.RevocationEpoch + 1, result.Value.RevocationEpoch);
        Assert.True(stream.IsCancellationRequested);
        Assert.False(otherStream.IsCancellationRequested);
        Assert.Equal(("u1", "main", Bluefire), Assert.Single(harness.Recordings.Calls));
        Assert.Equal("main", Assert.Single(harness.CopySync.Requested));
        Assert.False(harness.Reconciler.WaitUntilIdleAsync().IsCompleted);
        await harness.AssertInSyncAsync();
    }

    [Fact]
    public async Task RemovingAList_AsksNoRecordingCheck()
    {
        using var harness = await StartAsync();
        await harness.AddUserAsync("u1", Bluefire);
        harness.Recordings.Results["u1"] = ProviderListRecordingCheckResult.Unavailable;

        var result = await harness.Coordinator.SetUserListAsync(UserList("u1", null));

        Assert.Equal(ProviderListChangeStatus.Ok, result.Status);
        Assert.Empty(harness.Recordings.Calls);
        await harness.AssertInSyncAsync();
    }

    [Theory]
    [InlineData(ProviderListChangeStatus.NotFound)]
    [InlineData(ProviderListChangeStatus.PreconditionFailed)]
    [InlineData(ProviderListChangeStatus.Invalid)]
    [InlineData(ProviderListChangeStatus.Conflict)]
    [InlineData(ProviderListChangeStatus.Unavailable)]
    public async Task RefusedChange_ChangesNothing(ProviderListChangeStatus expected)
    {
        using var harness = await StartAsync();
        var oldGroup = await harness.AddGroupAsync("old", Xtream);
        await harness.AddUserAsync("u1", groupId: oldGroup);
        var list = expected == ProviderListChangeStatus.Invalid ? Primehub : Bluefire;
        var newGroup = await harness.AddGroupAsync("new", list);
        harness.Recordings.Results["u1"] = expected switch
        {
            ProviderListChangeStatus.Conflict => ProviderListRecordingCheckResult.Ok([Match]),
            ProviderListChangeStatus.Unavailable => ProviderListRecordingCheckResult.Unavailable,
            _ => ProviderListRecordingCheckResult.Ok([]),
        };
        var stream = harness.Streams.TryRegister("u1", 3).Registration!;
        var userBefore = await harness.UserAsync("u1");
        var groupsBefore = await harness.Store.ListGroupsAsync();
        var auditBefore = await harness.Store.ListAuditAsync();
        var pushesBefore = harness.Accounts.Requests.Count;

        var missing = expected == ProviderListChangeStatus.NotFound;
        var ifMatch = expected == ProviderListChangeStatus.PreconditionFailed ? "stale" : null;
        var userId = missing ? "nobody" : "u1";
        var user = await harness.Coordinator.SetUserListAsync(UserList(userId, list, ifMatch));
        var group = await harness.Coordinator.SetGroupListAsync(GroupList(missing ? "nothing" : oldGroup, list, ifMatch));
        var move = await harness.Coordinator.SetUserGroupAsync(Move(userId, newGroup, ifMatch));

        Assert.Equal([expected, expected, expected], new[] { user.Status, group.Status, move.Status });
        Assert.Null(user.Value);
        Assert.Null(group.Value);
        Assert.Null(move.Value);
        ProviderListConflict[] conflicts = expected == ProviderListChangeStatus.Conflict ? [new("u1", "name-u1", Match)] : [];
        Assert.Equal(conflicts, user.Conflicts);
        Assert.Equal(conflicts, group.Conflicts);
        Assert.Equal(conflicts, move.Conflicts);
        Assert.Equal(userBefore, await harness.UserAsync("u1"));
        Assert.Equal(groupsBefore, await harness.Store.ListGroupsAsync());
        Assert.Equal(auditBefore, await harness.Store.ListAuditAsync());
        Assert.False(stream.IsCancellationRequested);
        Assert.Equal(pushesBefore, harness.Accounts.Requests.Count);
        Assert.Empty(harness.CopySync.Requested);
    }

    [Fact]
    public async Task UnchangedEffectiveList_DisturbsNobody()
    {
        using var harness = await StartAsync();
        var groupA = await harness.AddGroupAsync("a", Bluefire);
        var groupB = await harness.AddGroupAsync("b", Bluefire);
        await harness.AddUserAsync("u1", groupId: groupA);
        await harness.AddUserAsync("own", Xtream, groupA);
        var stream = harness.Streams.TryRegister("u1", 3).Registration!;
        var ownStream = harness.Streams.TryRegister("own", 3).Registration!;
        var epoch = (await harness.UserAsync("u1")).RevocationEpoch;
        var ownEpoch = (await harness.UserAsync("own")).RevocationEpoch;

        Assert.Equal(ProviderListChangeStatus.Ok, (await harness.Coordinator.SetUserGroupAsync(Move("u1", groupB))).Status);
        Assert.Equal(ProviderListChangeStatus.Ok, (await harness.Coordinator.SetUserListAsync(UserList("u1", Bluefire))).Status);
        Assert.Equal(ProviderListChangeStatus.Ok, (await harness.Coordinator.SetUserGroupAsync(Move("u1", null))).Status);
        Assert.Equal(ProviderListChangeStatus.Ok, (await harness.Coordinator.SetGroupListAsync(GroupList(groupA, null))).Status);

        Assert.Null((await harness.UserAsync("u1")).GroupId);
        Assert.Equal(epoch, (await harness.UserAsync("u1")).RevocationEpoch);
        Assert.Equal(ownEpoch, (await harness.UserAsync("own")).RevocationEpoch);
        Assert.False(stream.IsCancellationRequested);
        Assert.False(ownStream.IsCancellationRequested);
        Assert.Empty(harness.Recordings.Calls);
        Assert.Empty(harness.Accounts.Requests);
        Assert.Empty(harness.CopySync.Requested);
    }

    [Fact]
    public async Task SetGroupList_TouchesOnlyMembersWithoutAnOwnList()
    {
        using var harness = await StartAsync();
        var groupId = await harness.AddGroupAsync("limited");
        await harness.AddUserAsync("a", groupId: groupId);
        await harness.AddUserAsync("b", groupId: groupId, backendId: "other");
        await harness.AddUserAsync("own", Bluefire, groupId);
        await harness.AddUserAsync("outside");
        await harness.AddUserAsync("disabled", groupId: groupId, backendId: "plain");
        await harness.Store.DisableUserAsync(new DisableUserCommand("disabled", null, null, null, "admin"));
        var streams = new[] { "a", "b", "own", "outside" }
            .ToDictionary(id => id, id => harness.Streams.TryRegister(id, 3).Registration!);

        // Known on "main" but not on the backend of b.
        Assert.Equal(
            ProviderListChangeStatus.Invalid,
            (await harness.Coordinator.SetGroupListAsync(GroupList(groupId, Bluefire))).Status);

        harness.Recordings.Results["a"] = ProviderListRecordingCheckResult.Ok([Match]);
        harness.Recordings.Results["b"] = ProviderListRecordingCheckResult.Ok([Match with { Id = "other:6" }]);
        var refused = await harness.Coordinator.SetGroupListAsync(GroupList(groupId, Xtream));
        Assert.Equal(["a:main:5", "b:other:6"], refused.Conflicts.Select(c => $"{c.SiloUserId}:{c.Recording.Id}").Order());
        Assert.All(streams.Values, stream => Assert.False(stream.IsCancellationRequested));

        harness.Recordings.Results.Clear();
        harness.Recordings.Calls.Clear();
        var result = await harness.Coordinator.SetGroupListAsync(GroupList(groupId, Xtream));

        Assert.Equal(ProviderListChangeStatus.Ok, result.Status);
        Assert.False(result.SyncPending);
        Assert.Equal(Xtream, result.Value!.ProviderList);
        Assert.Equal(["a", "b"], streams.Where(s => s.Value.IsCancellationRequested).Select(s => s.Key).Order());
        Assert.Equal(["a", "b"], harness.Recordings.Calls.Select(call => call.UserId).Order());
        Assert.Equal(["a", "b"], harness.Accounts.Requests.Select(request => request.SiloUserId).Order());
        Assert.Equal(["main", "other"], harness.CopySync.Requested.Order());
    }

    [Fact]
    public async Task ListForNobody_MustBeKnownOnOneBackend()
    {
        using var harness = await StartAsync();
        var groupId = await harness.AddGroupAsync("empty");
        var known = ProviderList.Create(["primehub", "xtream"]);
        var spreadOverTwo = ProviderList.Create(["primehub", "bluefire"]);

        Assert.Equal(ProviderListChangeStatus.Invalid, (await harness.Coordinator.SetGroupListAsync(GroupList(groupId, spreadOverTwo))).Status);
        Assert.Equal(ProviderListChangeStatus.Invalid, (await harness.Coordinator.SetGroupListAsync(GroupList(groupId, ProviderList.DenyAll))).Status);
        Assert.Equal(ProviderListChangeStatus.Ok, (await harness.Coordinator.SetGroupListAsync(GroupList(groupId, known))).Status);

        // A backend without providers cannot enforce any list, and neither can a user go there by group.
        await harness.AddUserAsync("plain", backendId: "plain");
        Assert.Equal(ProviderListChangeStatus.Invalid, (await harness.Coordinator.SetUserListAsync(UserList("plain", Xtream))).Status);
        Assert.Equal(ProviderListChangeStatus.Invalid, (await harness.Coordinator.SetUserGroupAsync(Move("plain", groupId))).Status);
        Assert.Empty(harness.Accounts.Requests);
    }

    [Fact]
    public async Task SetUserGroup_WithAnotherList_IsTreatedLikeAListChange()
    {
        using var harness = await StartAsync();
        var groupId = await harness.AddGroupAsync("limited", Bluefire);
        await harness.AddUserAsync("u1");
        var stream = harness.Streams.TryRegister("u1", 3).Registration!;
        var epoch = (await harness.UserAsync("u1")).RevocationEpoch;

        var result = await harness.Coordinator.SetUserGroupAsync(Move("u1", groupId));

        Assert.Equal(ProviderListChangeStatus.Ok, result.Status);
        Assert.Equal(await harness.UserAsync("u1"), result.Value);
        Assert.Equal(epoch + 1, result.Value!.RevocationEpoch);
        Assert.True(stream.IsCancellationRequested);
        Assert.Equal(("u1", "main", Bluefire), Assert.Single(harness.Recordings.Calls));
        await harness.AssertInSyncAsync();
        await Assert.ThrowsAsync<StoreGroupNotFoundException>(() => harness.Coordinator.SetUserGroupAsync(Move("u1", "nothing")));
    }

    [Fact]
    public async Task DeleteGroup_IsRefusedWhileItHasMembers()
    {
        using var harness = await StartAsync();
        var groupId = await harness.AddGroupAsync("limited", Bluefire);
        await harness.AddUserAsync("u1", groupId: groupId);
        var before = await harness.UserAsync("u1");

        await Assert.ThrowsAsync<StoreGroupInUseException>(() => harness.Coordinator.DeleteGroupAsync(groupId, "admin"));
        Assert.Equal(before, await harness.UserAsync("u1"));

        await harness.Coordinator.SetUserGroupAsync(Move("u1", null));
        Assert.True(await harness.Coordinator.DeleteGroupAsync(groupId, "admin"));
        Assert.False(await harness.Coordinator.DeleteGroupAsync(groupId, "admin"));
    }

    [Fact]
    public async Task WhenDispatcharrIsDown_TheChangeHolds_AndIsReportedAsPending()
    {
        using var harness = await StartAsync();
        await harness.AddUserAsync("u1");
        var stream = harness.Streams.TryRegister("u1", 3).Registration!;
        harness.Accounts.Down = true;

        var timers = harness.Clock.TimerCount;
        var saving = harness.Coordinator.SetUserListAsync(UserList("u1", Bluefire));
        await WaitForAsync(() => harness.Clock.TimerCount > timers);
        Assert.True(stream.IsCancellationRequested);
        harness.Clock.Advance(TimeSpan.FromSeconds(10));
        var result = await saving.WaitAsync(TimeSpan.FromSeconds(20));

        Assert.Equal(ProviderListChangeStatus.Ok, result.Status);
        Assert.True(result.SyncPending);
        Assert.True(result.Value!.SyncPending);

        harness.Accounts.Down = false;
        await harness.IdleAsync();
        await harness.TickAsync(TimeSpan.FromMinutes(1));
        await harness.AssertInSyncAsync();
    }

    [Fact]
    public async Task UserWhoJoinsWhileTheGroupIsBeingLocked_IsCheckedToo()
    {
        using var harness = await StartAsync();
        var groupId = await harness.AddGroupAsync("limited");
        await harness.AddUserAsync("member", groupId: groupId);
        await harness.AddUserAsync("newcomer");
        harness.Recordings.Results["newcomer"] = ProviderListRecordingCheckResult.Ok([Match]);

        Task<ProviderListChangeResult<StreamGroupSummary>> saving;
        await using (await harness.Locks.AcquireAsync("member", CancellationToken.None))
        {
            saving = harness.Coordinator.SetGroupListAsync(GroupList(groupId, Bluefire));
            await Task.Delay(100);
            Assert.False(saving.IsCompleted);
            await harness.Store.SetUserGroupAsync(Move("newcomer", groupId));
        }

        var result = await saving.WaitAsync(TimeSpan.FromSeconds(20));
        Assert.Equal("newcomer", Assert.Single(result.Conflicts).SiloUserId);
    }

    [Fact]
    public async Task ConcurrentUserAndGroupChanges_NeitherDeadlockNorDiverge()
    {
        using var harness = await StartAsync();
        var groups = new[] { await harness.AddGroupAsync("a", Bluefire), await harness.AddGroupAsync("b") };
        string[] users = ["u1", "u2", "u3"];
        foreach (var id in users)
        {
            await harness.AddUserAsync(id, groupId: groups[0]);
        }

        ProviderList?[] lists = [Bluefire, Xtream, null];
        async Task RunAsync(Func<int, Task> change)
        {
            for (var i = 0; i < 12; i++)
            {
                await Task.Yield();
                await change(i);
            }
        }

        var work = new List<Task>();
        work.AddRange(groups.Select((id, n) => RunAsync(i => harness.Coordinator.SetGroupListAsync(GroupList(id, lists[(i + n) % 3])))));
        work.AddRange(users.Select((id, n) => RunAsync(i => harness.Coordinator.SetUserGroupAsync(Move(id, groups[(i + n) % 2])))));
        work.AddRange(users.Select((id, n) => RunAsync(i => harness.Coordinator.SetUserListAsync(UserList(id, lists[(i + n) % 3])))));
        await Task.WhenAll(work).WaitAsync(TimeSpan.FromSeconds(40));

        await harness.IdleAsync();
        await harness.AssertInSyncAsync();
        await using var free = await harness.Locks.AcquireAsync(groups, users, CancellationToken.None)
            .AsTask().WaitAsync(TimeSpan.FromSeconds(5));
    }

    [Fact]
    public async Task CheckUserEnable_ValidatesBackendSwitchReenableAndGroupChange()
    {
        using var harness = await StartAsync();
        await harness.AddUserAsync("u1", Bluefire);
        var user = await harness.UserAsync("u1");

        // Same backend, same list: no validation or recording check.
        var unchanged = await harness.Coordinator.CheckUserEnableAsync(user, "u1", "name-u1", "main", Bluefire);
        Assert.Equal(ProviderListChangeStatus.Ok, unchanged.Status);
        Assert.Empty(harness.Recordings.Calls);

        // Backend switch to a backend that does not know bluefire -> Invalid without calling recordings.
        var badSwitch = await harness.Coordinator.CheckUserEnableAsync(user, "u1", "name-u1", "other", Bluefire);
        Assert.Equal(ProviderListChangeStatus.Invalid, badSwitch.Status);
        Assert.Empty(harness.Recordings.Calls);

        // Backend switch with a list known on "other" checks recordings on "other".
        harness.Recordings.Results["u1"] = ProviderListRecordingCheckResult.Ok([Match with { Id = "other:9" }]);
        var conflictSwitch = await harness.Coordinator.CheckUserEnableAsync(user, "u1", "name-u1", "other", Xtream);
        Assert.Equal(ProviderListChangeStatus.Conflict, conflictSwitch.Status);
        Assert.Equal("other:9", Assert.Single(conflictSwitch.Conflicts).Recording.Id);
        Assert.Equal(("u1", "other", Xtream), Assert.Single(harness.Recordings.Calls));

        // Disabled user being re-enabled checks backend providers and recordings.
        await harness.Store.DisableUserAsync(new DisableUserCommand("u1", null, null, null, "admin"));
        var disabled = await harness.UserAsync("u1");
        harness.Recordings.Results["u1"] = ProviderListRecordingCheckResult.Unavailable;
        var reenableUnavailable = await harness.Coordinator.CheckUserEnableAsync(disabled, "u1", "name-u1", "main", Bluefire);
        Assert.Equal(ProviderListChangeStatus.Unavailable, reenableUnavailable.Status);

        // Clearing to null needs no check.
        harness.Recordings.Calls.Clear();
        var clear = await harness.Coordinator.CheckUserEnableAsync(user, "u1", "name-u1", "main", null);
        Assert.Equal(ProviderListChangeStatus.Ok, clear.Status);
        Assert.Empty(harness.Recordings.Calls);
    }

    [Fact]
    public async Task SetGroupList_RejectsListUnknownToDefaultAutoEnableBackend()
    {
        using var harness = await StartAsync();
        var groupId = await harness.AddGroupAsync("default-pool");
        await harness.Store.UpdateSettingsAsync(
            new UpdateGatewaySettingsCommand(true, 2, "other", groupId, 0, "admin"));

        // Bluefire is known on "main", but not on default backend "other".
        var refused = await harness.Coordinator.SetGroupListAsync(GroupList(groupId, Bluefire));
        Assert.Equal(ProviderListChangeStatus.Invalid, refused.Status);

        // Xtream is known on "other".
        var accepted = await harness.Coordinator.SetGroupListAsync(GroupList(groupId, Xtream));
        Assert.Equal(ProviderListChangeStatus.Ok, accepted.Status);
    }

    private static async Task<ProviderListHarness> StartAsync()
    {
        var harness = await ProviderListHarness.CreateAsync();
        await harness.StartAsync();
        await harness.IdleAsync();
        return harness;
    }

    private static async Task WaitForAsync(Func<bool> condition)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        while (!condition())
        {
            await Task.Delay(10, timeout.Token);
        }
    }

    private static SetUserProviderListCommand UserList(string id, ProviderList? list, string? ifMatch = null) =>
        new(id, list, "admin", ifMatch is null ? null : IfMatchCondition.Exact(ifMatch));

    private static SetGroupProviderListCommand GroupList(string id, ProviderList? list, string? ifMatch = null) =>
        new(id, list, "admin", ifMatch is null ? null : IfMatchCondition.Exact(ifMatch));

    private static SetUserGroupCommand Move(string id, string? groupId, string? ifMatch = null) =>
        new(id, groupId, "admin", ifMatch is null ? null : IfMatchCondition.Exact(ifMatch));
}
