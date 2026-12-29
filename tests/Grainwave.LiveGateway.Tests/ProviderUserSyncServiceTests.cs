// SPDX-License-Identifier: AGPL-3.0-or-later
using Grainwave.LiveGateway.Backends;
using Grainwave.LiveGateway.Provisioning;
using Grainwave.LiveGateway.Storage;
using static Grainwave.LiveGateway.Tests.ProviderListHarness;

namespace Grainwave.LiveGateway.Tests;

/// <summary>
/// Step 7a: which users still have to be moved in Dispatcharr, and that they end up on their
/// effective list whatever happens in between.
/// </summary>
public sealed class ProviderUserSyncServiceTests
{
    [Fact]
    public async Task PendingUsers_AreEnabledUsersOfTheBackendWhoseSyncedListDiffers()
    {
        using var harness = await ProviderListHarness.CreateAsync();
        var store = harness.Store;
        var groupId = await harness.AddGroupAsync("limited", Bluefire);
        await harness.AddUserAsync("unlimited");
        await harness.AddUserAsync("synced", Bluefire);
        await harness.AddUserAsync("spelled-differently", Bluefire);
        await harness.ExecuteAsync("UPDATE users SET synced_provider_list = '[ \"bluefire\" ]' WHERE silo_user_id = 'spelled-differently';");
        await harness.AddUserAsync("own-list");
        await harness.StoreListAsync("own-list", Xtream);
        await harness.AddUserAsync("group-list");
        await store.SetUserGroupAsync(new SetUserGroupCommand("group-list", groupId, "admin"));
        await harness.AddUserAsync("list-removed", Bluefire);
        await harness.StoreListAsync("list-removed", null);
        await harness.AddUserAsync("unknown");
        await store.MarkUserProviderSyncUnknownAsync("unknown");
        await harness.AddUserAsync("elsewhere", backendId: "other");
        await harness.StoreListAsync("elsewhere", Xtream);
        await harness.AddUserAsync("disabled");
        await harness.StoreListAsync("disabled", Xtream);
        await store.DisableUserAsync(new DisableUserCommand("disabled", null, null, null, "admin"));
        await harness.AddUserAsync("auth-revoked");
        await harness.StoreListAsync("auth-revoked", Xtream);
        await store.RecordPendingAuthRevocationAsync("auth-revoked", "test");
        await harness.AddUserAsync("backend-revoked");
        await harness.StoreListAsync("backend-revoked", Xtream);
        await store.RecordPendingBackendRevocationAsync("backend-revoked", "main", 100, "grainwave_backend-revoked");

        // Nothing can be pushed for a list that cannot be read, whatever was pushed before.
        foreach (var (id, synced) in new[] { ("unreadable", "NULL"), ("unreadable-unknown", "'?'"), ("unreadable-synced", "'[\"xtream\"]'") })
        {
            await harness.AddUserAsync(id);
            await harness.ExecuteAsync($"UPDATE users SET provider_list = '{{bad', synced_provider_list = {synced} WHERE silo_user_id = '{id}';");
        }

        var pending = await store.ListUsersPendingProviderSyncAsync("main");

        Assert.Equal(["group-list", "list-removed", "own-list", "unknown"], pending.Select(user => user.SiloUserId));
        Assert.All(pending, user => Assert.True(user.SyncPending));
        Assert.Equal(pending[0], await harness.UserAsync("group-list"));
        Assert.Equal(
            ["auth-revoked", "backend-revoked", "elsewhere", "group-list", "list-removed", "own-list", "unknown"],
            (await store.ListUsersAsync()).Where(user => user.SyncPending).Select(user => user.SiloUserId).Order(StringComparer.Ordinal));
    }

    [Fact]
    public async Task SyncedList_IsRecordedOnlyForTheSameBackendAndLeavesTheETagAlone()
    {
        using var harness = await ProviderListHarness.CreateAsync();
        await harness.AddUserAsync("u1");
        await harness.StoreListAsync("u1", Bluefire);
        var before = await harness.UserAsync("u1");
        harness.Clock.Advance(TimeSpan.FromSeconds(1));

        Assert.False(await harness.Store.SetSyncedProviderListAsync("u1", "other", Bluefire));
        Assert.Equal(before, await harness.UserAsync("u1"));

        // An older list than the current one: still pending.
        Assert.True(await harness.Store.SetSyncedProviderListAsync("u1", "main", Xtream));
        Assert.True((await harness.UserAsync("u1")).SyncPending);

        Assert.True(await harness.Store.SetSyncedProviderListAsync("u1", "main", Bluefire));
        var after = await harness.UserAsync("u1");
        Assert.False(after.SyncPending);
        Assert.Equal(before.UpdatedAt, after.UpdatedAt);
        Assert.Equal(before.RevocationEpoch, after.RevocationEpoch);
    }

    [Fact]
    public async Task MarkListUnknown_CoversOwnAndInheritedListsOfThatBackendOnly()
    {
        using var harness = await ProviderListHarness.CreateAsync();
        var groupId = await harness.AddGroupAsync("limited", Xtream);
        await harness.AddUserAsync("own", Xtream);
        await harness.AddUserAsync("inherited", groupId: groupId);
        await harness.AddUserAsync("overridden", Bluefire, groupId);
        await harness.AddUserAsync("unlimited");
        await harness.AddUserAsync("elsewhere", Xtream, backendId: "other");

        Assert.Equal(2, await harness.Store.MarkProviderListSyncUnknownAsync("main", Xtream));

        Assert.Equal(
            ["inherited", "own"],
            (await harness.Store.ListUsersAsync()).Where(user => user.SyncPending).Select(user => user.SiloUserId).Order(StringComparer.Ordinal));
    }

    [Fact]
    public async Task StoringAnAccount_RecordsTheListItWasGiven_AndMetadataDoesNot()
    {
        using var harness = await ProviderListHarness.CreateAsync();
        await harness.AddUserAsync("u1");
        await harness.StoreListAsync("u1", Bluefire);
        var command = new UpsertEnabledUserCommand(
            "u1", null, "main", 4, 100, "grainwave_u1", null, null, "admin", MetadataOnly: true, SyncedProviderList: Bluefire);

        Assert.True((await harness.Store.UpsertEnabledUserAsync(command)).SyncPending);
        Assert.False((await harness.Store.UpsertEnabledUserAsync(command with { MetadataOnly = false })).SyncPending);
        Assert.True((await harness.Store.UpsertEnabledUserAsync(command with { MetadataOnly = false, SyncedProviderList = null })).SyncPending);
    }

    [Fact]
    public async Task Startup_MovesPendingUsersWithTheirOwnLimitAndCredentials()
    {
        using var harness = await ProviderListHarness.CreateAsync();
        await harness.AddUserAsync("u1");
        await harness.StoreListAsync("u1", Bluefire);
        await harness.AddUserAsync("unlimited");

        await harness.StartAsync();
        await harness.IdleAsync();

        await harness.AssertInSyncAsync();
        Assert.Equal(
            new DispatcharrEnsureUserRequest(
                "u1", "name-u1", 3, 100, "grainwave_u1", HasExistingCredentials: true, Bluefire, KeepCredentials: true),
            Assert.Single(harness.Accounts.Requests));
    }

    [Fact]
    public async Task WithoutLists_DispatcharrIsNeverCalled()
    {
        using var harness = await ProviderListHarness.CreateAsync();
        await harness.AddGroupAsync("plain");
        await harness.AddUserAsync("u1");
        await harness.AddUserAsync("u2", backendId: "plain");

        await harness.StartAsync();
        await harness.IdleAsync();
        await harness.TickAsync(TimeSpan.FromMinutes(1));
        harness.Service.RequestSync("main");
        harness.Service.RequestSync("not-configured");
        Assert.True(await harness.Service.SyncUsersAsync(["u1", "u2", "nobody"], TimeSpan.FromSeconds(10)));
        await harness.IdleAsync();

        Assert.Empty(harness.Accounts.Requests);
    }

    [Fact]
    public async Task FailingUser_IsHeldBackLongerEachTime_AndDoesNotBlockOthers()
    {
        using var harness = await ProviderListHarness.CreateAsync();
        await harness.AddUserAsync("a-broken");
        await harness.StoreListAsync("a-broken", Bluefire);
        await harness.AddUserAsync("b-fine");
        await harness.StoreListAsync("b-fine", Bluefire);
        harness.Accounts.Failing["a-broken"] = true;

        await harness.StartAsync();
        await harness.IdleAsync();
        Assert.Equal(Bluefire, harness.Accounts.Lists["b-fine"]);
        Assert.Equal(1, harness.Accounts.RequestsFor("a-broken"));

        // Tried again after 1, 2, 5, 10 and 10 minutes.
        var attempts = new List<int>();
        for (var minute = 1; minute <= 28; minute++)
        {
            var before = harness.Accounts.RequestsFor("a-broken");
            await harness.TickAsync(TimeSpan.FromMinutes(1));
            if (harness.Accounts.RequestsFor("a-broken") > before)
            {
                attempts.Add(minute);
            }
        }

        Assert.Equal([1, 3, 8, 18, 28], attempts);
        Assert.Equal(1, harness.Accounts.RequestsFor("b-fine"));
        Assert.True((await harness.UserAsync("a-broken")).SyncPending);

        // An admin who saves again does not have to wait for that.
        harness.Accounts.Failing.Clear();
        Assert.True(await harness.Service.SyncUsersAsync(["a-broken"], TimeSpan.FromSeconds(10)));
        await harness.AssertInSyncAsync();
    }

    [Fact]
    public async Task WhenDispatcharrIsDown_ARunStopsEarly_AndEveryoneIsMovedLater()
    {
        using var harness = await ProviderListHarness.CreateAsync();
        for (var i = 0; i < 8; i++)
        {
            await harness.AddUserAsync($"u{i}");
            await harness.StoreListAsync($"u{i}", Bluefire);
        }

        harness.Accounts.Down = true;
        await harness.StartAsync();
        await harness.IdleAsync();
        Assert.Equal(3, harness.Accounts.Requests.Count);

        harness.Accounts.Down = false;
        await harness.TickAsync(TimeSpan.FromMinutes(1));
        await harness.AssertInSyncAsync();
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task StoppedBetweenPushAndRecord_ConvergesAfterRestart(bool listChangedBackMeanwhile)
    {
        using var harness = await ProviderListHarness.CreateAsync();
        await harness.AddUserAsync("u1");
        await harness.StoreListAsync("u1", Bluefire);
        harness.Accounts.AfterPush = _ => throw new OperationCanceledException("synthetic stop");
        await harness.StartAsync();
        await harness.IdleAsync();
        Assert.Equal(Bluefire, harness.Accounts.Lists["u1"]);
        Assert.True((await harness.UserAsync("u1")).SyncPending);

        // Dispatcharr has the list although nobody knows. Going back must not look like nothing to do.
        harness.Accounts.AfterPush = null;
        if (listChangedBackMeanwhile)
        {
            await harness.StoreListAsync("u1", null);
        }

        await harness.RestartAsync();
        await harness.AssertInSyncAsync();
    }

    [Fact]
    public async Task ListChangedDuringThePush_IsPushedNext()
    {
        using var harness = await ProviderListHarness.CreateAsync();
        var groupId = await harness.AddGroupAsync("limited", Bluefire);
        await harness.AddUserAsync("u1");
        await harness.Store.SetUserGroupAsync(new SetUserGroupCommand("u1", groupId, "admin"));
        harness.Accounts.BeforePush = async _ =>
        {
            harness.Accounts.BeforePush = null;
            await harness.Store.SetGroupProviderListAsync(new SetGroupProviderListCommand(groupId, Xtream, "admin"));
        };

        await harness.StartAsync();
        await harness.IdleAsync();

        Assert.Equal([Bluefire, Xtream], harness.Accounts.Requests.Select(request => request.EffectiveProviderList));
        await harness.AssertInSyncAsync();
    }

    [Fact]
    public async Task ReplacedProfile_MovesItsUsersAgain()
    {
        using var harness = await ProviderListHarness.CreateAsync();
        await harness.AddUserAsync("u1", Bluefire);
        await harness.AddUserAsync("u2", Xtream);
        await harness.StartAsync();
        await harness.IdleAsync();
        var checkedAtStart = harness.Accounts.Requests.Count;
        Assert.Equal(2, checkedAtStart);

        harness.CopySync.RaiseProfileChanged(Bluefire);
        await harness.IdleAsync();

        Assert.Equal("u1", Assert.Single(harness.Accounts.Requests.Skip(checkedAtStart)).SiloUserId);
        await harness.AssertInSyncAsync();
        await harness.TickAsync(TimeSpan.FromMinutes(1));
        Assert.Equal(checkedAtStart + 1, harness.Accounts.Requests.Count);
    }

    [Fact]
    public async Task UsersWhoCannotOrMustNotBeMoved_AreLeftAlone()
    {
        using var harness = await ProviderListHarness.CreateAsync();
        await harness.AddUserAsync("unreadable");
        await harness.ExecuteAsync("UPDATE users SET provider_list = '{bad' WHERE silo_user_id = 'unreadable';");
        await harness.AddUserAsync("revoked");
        await harness.StoreListAsync("revoked", Bluefire);
        await harness.Store.RecordPendingAuthRevocationAsync("revoked", "test");

        // Revoked while the run waits for the lock another request holds.
        await harness.AddUserAsync("revoked-late");
        await harness.StoreListAsync("revoked-late", Bluefire);
        await using (await harness.Locks.AcquireAsync("revoked-late", CancellationToken.None))
        {
            await harness.StartAsync();
            harness.Service.RequestSync("main");
            await Task.Delay(100);
            await harness.Store.RecordPendingBackendRevocationAsync("revoked-late", "main", 100, "grainwave_revoked-late");
        }

        await harness.IdleAsync();
        await harness.TickAsync(TimeSpan.FromMinutes(1));

        Assert.Empty(harness.Accounts.Requests);
    }

    [Fact]
    public async Task SyncUsers_GivesUpAtTheTimeout_AndTheWorkGoesOn()
    {
        using var harness = await ProviderListHarness.CreateAsync();
        await harness.AddUserAsync("u1");
        await harness.StartAsync();
        await harness.IdleAsync();
        await harness.StoreListAsync("u1", Bluefire);
        var release = new TaskCompletionSource();
        harness.Accounts.BeforePush = _ => release.Task;

        var timers = harness.Clock.TimerCount;
        var waiting = harness.Service.SyncUsersAsync(["u1"], TimeSpan.FromSeconds(10));
        Assert.Equal(timers + 1, harness.Clock.TimerCount);
        harness.Clock.Advance(TimeSpan.FromSeconds(9));
        await Task.Delay(50);
        Assert.False(waiting.IsCompleted);
        harness.Clock.Advance(TimeSpan.FromSeconds(1));
        Assert.False(await waiting.WaitAsync(TimeSpan.FromSeconds(20)));

        release.SetResult();
        await harness.IdleAsync();
        await harness.AssertInSyncAsync();
    }
}
