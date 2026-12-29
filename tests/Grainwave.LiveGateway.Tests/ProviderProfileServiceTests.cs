// SPDX-License-Identifier: AGPL-3.0-or-later
using System.Collections.Concurrent;
using System.Collections.Immutable;
using System.Net;
using System.Net.Http.Json;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using Grainwave.LiveGateway.Auth;
using Grainwave.LiveGateway.Backends;
using Grainwave.LiveGateway.Catalog;
using Grainwave.LiveGateway.Configuration;
using Grainwave.LiveGateway.Dvr;
using Grainwave.LiveGateway.Endpoints;
using Grainwave.LiveGateway.Hosting;
using Grainwave.LiveGateway.Providers;
using Grainwave.LiveGateway.Provisioning;
using Grainwave.LiveGateway.Storage;
using Grainwave.LiveGateway.Streams;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Grainwave.LiveGateway.Tests;

/// <summary>
/// Step 6b1 tests: per-provider-list Dispatcharr channel profiles, membership diffing/batching/retry,
/// stream-index refresh fallback, safety prefix guard, concurrent creation serialization,
/// provisioner profile selection and fail-closed handling, and admin caller effective-list resolution.
/// </summary>
public sealed class ProviderProfileServiceTests : IDisposable
{
    private const string SyntheticAdminApiKey = "synthetic-provider-profile-admin-key";
    private const string AdminToken = "synthetic-provider-profile-admin-token";

    private static readonly IReadOnlyList<DispatcharrProviderConfig> DefaultProviders =
    [
        new("xtream", "Xtream Live", [2]),
        new("primehub-backup", "PrimeHub Backup", [3]),
        new("bluefire", "BlueFire", [4]),
    ];

    private readonly string _tempDir;
    private readonly string _adminKeyFile;
    private readonly DispatcharrBackendConfig _backend;
    private readonly DispatcharrBackendConfig _backendWithoutProviders;

    public ProviderProfileServiceTests()
    {
        _tempDir = Path.Combine(
            Path.GetTempPath(),
            $"grainwave-provider-profile-tests-{Guid.NewGuid():N}");
        Directory.CreateDirectory(_tempDir);

        _adminKeyFile = Path.Combine(_tempDir, "dispatcharr-admin.key");
        File.WriteAllText(_adminKeyFile, SyntheticAdminApiKey + "\n");

        _backend = new DispatcharrBackendConfig(
            "boxd",
            "Box D",
            "http://127.0.0.1:19191",
            _adminKeyFile,
            ChannelProfileId: 1,
            Providers: DefaultProviders);

        _backendWithoutProviders = new DispatcharrBackendConfig(
            "plain",
            "Plain Backend",
            "http://127.0.0.1:19192",
            _adminKeyFile,
            ChannelProfileId: 1,
            Providers: null);
    }

    [Fact]
    public async Task EnsureProfile_FormatsNameByOrder_ReusesExactOrdinalMatch_AndPicksLowestDuplicateId()
    {
        var list = ProviderList.Create(["bluefire", "xtream"]);
        var expectedName = "Grainwave providers: bluefire > xtream";
        Assert.Equal(expectedName, ProviderProfileService.FormatProfileName(list));

        var snapshot = CreateSnapshot(
            _backend.Id,
            Entry(101, 10, (1001, 4)));

        var client = new FakeDispatcharrClient();
        client.SeedProfile(1, "MainGuide", [101]);
        client.SeedProfile(5, "Grainwave providers: xtream > bluefire", [101]);
        client.SeedProfile(6, "Grainwave providers: Bluefire > xtream", [101]);
        client.SeedProfile(12, expectedName, [101]);
        client.SeedProfile(8, expectedName, [101]);

        var (service, logs) = CreateService(client, new FakeStreamIndex(snapshot), new FakeCopyStore());

        var profileId = await service.EnsureProfileAsync(_backend, list);

        Assert.Equal(8, profileId);
        Assert.Equal(0, client.CreateProfileCalls);
        Assert.Empty(client.MembershipCalls);
        Assert.Contains(logs.Entries, line =>
            line.Contains("2 Dispatcharr profiles", StringComparison.Ordinal)
            && line.Contains("8", StringComparison.Ordinal));
    }

    [Fact]
    public async Task EnsureProfile_WhenCreateFailsBecauseNameNowExists_ListsAgainOnceAndReuses()
    {
        var list = ProviderList.Create(["bluefire"]);
        var snapshot = CreateSnapshot(_backend.Id, Entry(101, 10, (1001, 4)));

        var client = new FakeDispatcharrClient();
        client.OnCreateProfile = (_, name) =>
        {
            // Simulate another actor creating the profile between list and create.
            client.SeedProfile(19, name, []);
            throw new DispatcharrClientException("already exists", HttpStatusCode.BadRequest);
        };

        var (service, _) = CreateService(client, new FakeStreamIndex(snapshot), new FakeCopyStore());

        var result = await service.SyncMembershipAsync(_backend, list);

        Assert.Equal(19, result.ProfileId);
        Assert.False(result.Created);
        Assert.Equal(1, result.Added);
        Assert.Equal(0, result.Removed);
        Assert.Equal(2, client.ListProfilesCalls);
        Assert.Equal(1, client.CreateProfileCalls);
        Assert.Equal([101], client.GetProfileChannels(19));

        // If the second list still does not find the profile, the original exception propagates.
        var failingClient = new FakeDispatcharrClient
        {
            OnCreateProfile = (_, _) => throw new DispatcharrClientException("bad request", HttpStatusCode.Conflict),
        };
        var (failingService, _) = CreateService(failingClient, new FakeStreamIndex(snapshot), new FakeCopyStore());

        var ex = await Assert.ThrowsAsync<DispatcharrClientException>(() =>
            failingService.EnsureProfileAsync(_backend, list));
        Assert.Equal(HttpStatusCode.Conflict, ex.StatusCode);
        Assert.Equal(2, failingClient.ListProfilesCalls);
    }

    [Fact]
    public async Task EnsureProfile_FillsMembershipBeforeReturning_AndThrowsWhenSyncFails()
    {
        var list = ProviderList.Create(["bluefire"]);
        var snapshot = CreateSnapshot(
            _backend.Id,
            Entry(101, 10, (1001, 4)),
            Entry(102, 11, (1002, 4)));

        var events = new List<string>();
        var client = new FakeDispatcharrClient
        {
            OnAfterCreateProfile = (_, profile) => events.Add($"create:{profile.Id}"),
            OnBeforeUpdateMembership = (_, profileId, enableIds, disableIds) =>
            {
                events.Add($"update:{profileId}:+{enableIds.Count}:-{disableIds.Count}");
                return null;
            },
        };

        var (service, _) = CreateService(client, new FakeStreamIndex(snapshot), new FakeCopyStore());

        var profileId = await service.EnsureProfileAsync(_backend, list);

        Assert.Equal(["create:100", "update:100:+2:-0"], events);
        Assert.Equal([101, 102], client.GetProfileChannels(profileId));

        // If membership update fails after creation, EnsureProfileAsync throws instead of returning an unfilled profile.
        var failingClient = new FakeDispatcharrClient
        {
            OnBeforeUpdateMembership = (_, _, _, _) =>
                throw new DispatcharrClientException("server error", HttpStatusCode.InternalServerError),
        };
        var (failingService, _) = CreateService(failingClient, new FakeStreamIndex(snapshot), new FakeCopyStore());

        await Assert.ThrowsAsync<DispatcharrClientException>(() =>
            failingService.EnsureProfileAsync(_backend, list));
    }

    [Fact]
    public async Task SyncMembership_ComputesSourcesAndActiveCopies_AndSendsDiffOnlyDisablesFirst()
    {
        var list = ProviderList.Create(["bluefire"]);
        var snapshot = CreateSnapshot(
            _backend.Id,
            Entry(101, 10, (1001, 4)),                      // resolves to source 101
            Entry(102, 11, (2001, 2), (2002, 4)),           // requires copy (2002) -> active copy 9102
            Entry(103, 12, (3001, 2), (3002, 4)),           // requires copy (3002) -> no copy yet -> denied
            Entry(104, 13, (4001, 2)),                      // disallowed only -> denied
            Entry(7005, 7005, (70051, 4)));                 // Teamarr -> requires copy (70051) -> active copy 9705

        var copies = new FakeCopyStore(
            new ProviderCopyRecord(_backend.Id, 102, "2002", 9102, ProviderCopyStates.Active, "2026-12-28T00:00:00Z"),
            new ProviderCopyRecord(_backend.Id, 7005, "70051", 9705, ProviderCopyStates.Active, "2026-12-28T00:00:00Z"),
            new ProviderCopyRecord(_backend.Id, 103, "3002", 9999, ProviderCopyStates.Retired, "2026-12-28T00:00:00Z"));

        var client = new FakeDispatcharrClient();
        client.SeedProfile(25, "Grainwave providers: bluefire", [101, 102, 104, 9999]);

        var (service, _) = CreateService(client, new FakeStreamIndex(snapshot), copies);

        var result = await service.SyncMembershipAsync(_backend, list);

        Assert.Equal(25, result.ProfileId);
        Assert.False(result.Created);
        Assert.Equal(2, result.Added);
        Assert.Equal(3, result.Removed);

        Assert.Equal(2, client.MembershipCalls.Count);
        // First call: disables only (101 kept untouched).
        Assert.Empty(client.MembershipCalls[0].EnableIds);
        Assert.Equal([102, 104, 9999], client.MembershipCalls[0].DisableIds);
        // Second call: enables only.
        Assert.Equal([9102, 9705], client.MembershipCalls[1].EnableIds);
        Assert.Empty(client.MembershipCalls[1].DisableIds);

        Assert.Equal([101, 9102, 9705], client.GetProfileChannels(25));

        // Second sync with no diff makes zero membership calls.
        var second = await service.SyncMembershipAsync(_backend, list);
        Assert.Equal(0, second.Added);
        Assert.Equal(0, second.Removed);
        Assert.Equal(2, client.MembershipCalls.Count);
    }

    [Fact]
    public async Task SyncMembership_BatchesAtMost500PerCall_DisablesBeforeEnables()
    {
        var list = ProviderList.Create(["bluefire"]);
        var channels = new Dictionary<int, ChannelStreamsEntry>(1100);
        for (var id = 10001; id <= 11100; id++)
        {
            channels[id] = Entry(id, id, (id * 10, 4));
        }

        var snapshot = ChannelStreamIndexSnapshot.Create(
            _backend.Id,
            version: 1,
            DateTimeOffset.UtcNow,
            channels);

        var existingDisabledIds = Enumerable.Range(1, 1050).ToArray();
        var client = new FakeDispatcharrClient();
        client.SeedProfile(30, "Grainwave providers: bluefire", existingDisabledIds);

        var (service, _) = CreateService(client, new FakeStreamIndex(snapshot), new FakeCopyStore());

        var result = await service.SyncMembershipAsync(_backend, list);

        Assert.Equal(30, result.ProfileId);
        Assert.False(result.Created);
        Assert.Equal(1100, result.Added);
        Assert.Equal(1050, result.Removed);

        Assert.Equal(6, client.MembershipCalls.Count);
        // First 3 batches are disables: 500, 500, 50.
        Assert.Equal([500, 500, 50], client.MembershipCalls.Take(3).Select(c => c.DisableIds.Count).ToArray());
        Assert.All(client.MembershipCalls.Take(3), c => Assert.Empty(c.EnableIds));
        // Next 3 batches are enables: 500, 500, 100.
        Assert.Equal([500, 500, 100], client.MembershipCalls.Skip(3).Select(c => c.EnableIds.Count).ToArray());
        Assert.All(client.MembershipCalls.Skip(3), c => Assert.Empty(c.DisableIds));
    }

    [Fact]
    public async Task SyncMembership_RetriesOnInvalidChannels_AndThrowsAfter5Retries()
    {
        var list = ProviderList.Create(["bluefire"]);
        var snapshot = CreateSnapshot(
            _backend.Id,
            Entry(101, 1, (1001, 4)),
            Entry(102, 2, (1002, 4)),
            Entry(103, 3, (1003, 4)),
            Entry(104, 4, (1004, 4)),
            Entry(105, 5, (1005, 4)));

        var attempt = 0;
        var client = new FakeDispatcharrClient
        {
            OnBeforeUpdateMembership = (_, _, enableIds, _) =>
            {
                attempt++;
                if (attempt == 1)
                {
                    return DispatcharrProfileMembershipUpdateResult.WithInvalidChannels([102]);
                }

                if (attempt == 2)
                {
                    return DispatcharrProfileMembershipUpdateResult.WithInvalidChannels([104]);
                }

                return null;
            },
        };

        var (service, _) = CreateService(client, new FakeStreamIndex(snapshot), new FakeCopyStore());

        var result = await service.SyncMembershipAsync(_backend, list);

        Assert.True(result.Created);
        Assert.Equal(3, result.Added);
        Assert.Equal(3, client.MembershipCalls.Count);
        Assert.Equal([101, 102, 103, 104, 105], client.MembershipCalls[0].EnableIds);
        Assert.Equal([101, 103, 104, 105], client.MembershipCalls[1].EnableIds);
        Assert.Equal([101, 103, 105], client.MembershipCalls[2].EnableIds);
        Assert.Equal([101, 103, 105], client.GetProfileChannels(result.ProfileId));

        // Exhaust 5 retries (initial attempt + 5 retries = 6 calls) -> throws.
        var manyEntries = Enumerable.Range(201, 10)
            .Select(id => Entry(id, id, (id * 10, 4)))
            .ToArray();
        var bigSnapshot = CreateSnapshot(_backend.Id, manyEntries);

        var stubbornClient = new FakeDispatcharrClient
        {
            OnBeforeUpdateMembership = (_, _, enableIds, _) =>
                DispatcharrProfileMembershipUpdateResult.WithInvalidChannels([enableIds[0]]),
        };
        var (stubbornService, _) = CreateService(stubbornClient, new FakeStreamIndex(bigSnapshot), new FakeCopyStore());

        await Assert.ThrowsAsync<ProviderProfileUnavailableException>(() =>
            stubbornService.SyncMembershipAsync(_backend, list));

        Assert.Equal(6, stubbornClient.MembershipCalls.Count);
    }

    [Fact]
    public async Task SyncMembership_RefreshesMissingOrEmptySnapshot_AndChangesNothingWhenUnavailable()
    {
        var list = ProviderList.Create(["bluefire"]);
        var populated = CreateSnapshot(_backend.Id, Entry(101, 10, (1001, 4)));
        var emptySnapshot = ChannelStreamIndexSnapshot.Create(
            _backend.Id,
            version: 1,
            DateTimeOffset.UtcNow,
            new Dictionary<int, ChannelStreamsEntry>());

        // 1. Missing snapshot -> requests one refresh -> succeeds.
        var client1 = new FakeDispatcharrClient();
        var index1 = new FakeStreamIndex(initialSnapshot: null, refreshedSnapshot: populated);
        var (service1, _) = CreateService(client1, index1, new FakeCopyStore());

        var synced = await service1.SyncMembershipAsync(_backend, list);
        Assert.Equal(1, index1.RefreshCalls);
        Assert.True(synced.Created);
        Assert.Equal(1, synced.Added);

        // 2. Missing snapshot and refresh still returns null -> throws and makes zero Dispatcharr calls.
        var client2 = new FakeDispatcharrClient();
        var index2 = new FakeStreamIndex(initialSnapshot: null, refreshedSnapshot: null);
        var (service2, _) = CreateService(client2, index2, new FakeCopyStore());

        await Assert.ThrowsAsync<ProviderProfileUnavailableException>(() =>
            service2.EnsureProfileAsync(_backend, list));
        Assert.Equal(1, index2.RefreshCalls);
        Assert.Equal(0, client2.ListProfilesCalls);
        Assert.Equal(0, client2.CreateProfileCalls);
        Assert.Empty(client2.MembershipCalls);

        // 3. Empty snapshot counts as unavailable -> refreshes once, still empty -> throws and changes nothing.
        var client3 = new FakeDispatcharrClient();
        var index3 = new FakeStreamIndex(initialSnapshot: emptySnapshot, refreshedSnapshot: emptySnapshot);
        var (service3, _) = CreateService(client3, index3, new FakeCopyStore());

        await Assert.ThrowsAsync<ProviderProfileUnavailableException>(() =>
            service3.EnsureProfileAsync(_backend, list));
        Assert.Equal(1, index3.RefreshCalls);
        Assert.Equal(0, client3.ListProfilesCalls);
        Assert.Equal(0, client3.CreateProfileCalls);
        Assert.Empty(client3.MembershipCalls);

        // 4. Non-empty snapshot with empty desired set IS legitimate.
        var onlyXtreamSnapshot = CreateSnapshot(_backend.Id, Entry(201, 10, (2001, 2)));
        var client4 = new FakeDispatcharrClient();
        client4.SeedProfile(40, "Grainwave providers: bluefire", [201]);
        var (service4, _) = CreateService(client4, new FakeStreamIndex(onlyXtreamSnapshot), new FakeCopyStore());

        var emptied = await service4.SyncMembershipAsync(_backend, list);
        Assert.Equal(40, emptied.ProfileId);
        Assert.Equal(0, emptied.Added);
        Assert.Equal(1, emptied.Removed);
        Assert.Empty(client4.GetProfileChannels(40));

        // 5. Backend without providers or DenyAll list -> throws before any Dispatcharr call.
        var client5 = new FakeDispatcharrClient();
        var (service5, _) = CreateService(client5, new FakeStreamIndex(populated), new FakeCopyStore());
        await Assert.ThrowsAsync<ProviderProfileUnavailableException>(() =>
            service5.EnsureProfileAsync(_backendWithoutProviders, list));
        await Assert.ThrowsAsync<ProviderProfileUnavailableException>(() =>
            service5.EnsureProfileAsync(_backend, ProviderList.DenyAll));
        Assert.Equal(0, client5.ListProfilesCalls);
        Assert.Equal(0, client5.CreateProfileCalls);
    }

    [Fact]
    public async Task EmptyProfile_DisablesAllMembers_RefusesNonPrefixedProfiles_AndNeverDeletes()
    {
        var client = new FakeDispatcharrClient();
        client.SeedProfile(1, "MainGuide", [101, 102]);
        client.SeedProfile(2, "grainwave providers: bluefire", [101]); // wrong case
        client.SeedProfile(77, "Grainwave providers: bluefire", Enumerable.Range(1, 600).ToArray());

        var (service, _) = CreateService(client, new FakeStreamIndex(null), new FakeCopyStore());

        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            service.EmptyProfileAsync(_backend, 1));
        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            service.EmptyProfileAsync(_backend, 2));

        Assert.Equal([101, 102], client.GetProfileChannels(1));
        Assert.Equal([101], client.GetProfileChannels(2));
        Assert.Empty(client.MembershipCalls);

        var removed = await service.EmptyProfileAsync(_backend, 77);
        Assert.Equal(600, removed);
        Assert.Empty(client.GetProfileChannels(77));
        Assert.Equal(2, client.MembershipCalls.Count);
        Assert.Equal([500, 100], client.MembershipCalls.Select(c => c.DisableIds.Count).ToArray());
        Assert.Equal(0, client.DeleteProfileCalls);
    }

    [Fact]
    public async Task EnsureProfile_ConcurrentCallersForSameBackendAndList_CreateExactlyOneProfile()
    {
        var list = ProviderList.Create(["bluefire", "xtream"]);
        var snapshot = CreateSnapshot(_backend.Id, Entry(101, 10, (1001, 4)));

        var createEntered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseCreate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var client = new FakeDispatcharrClient
        {
            OnBeforeCreateProfileAsync = async (_, _) =>
            {
                createEntered.TrySetResult();
                await releaseCreate.Task;
            },
        };

        var (service, _) = CreateService(client, new FakeStreamIndex(snapshot), new FakeCopyStore());

        var tasks = Enumerable.Range(0, 5)
            .Select(_ => service.EnsureProfileAsync(_backend, list))
            .ToArray();

        await createEntered.Task.WaitAsync(TimeSpan.FromSeconds(5));
        releaseCreate.SetResult();

        var ids = await Task.WhenAll(tasks);

        Assert.All(ids, id => Assert.Equal(ids[0], id));
        Assert.Equal(1, client.CreateProfileCalls);
        Assert.Single(client.MembershipCalls);
        Assert.Equal([101], client.GetProfileChannels(ids[0]));
    }

    [Fact]
    public async Task Provisioner_WithProviderList_CreateMetadataSyncAndReenableUseListProfile()
    {
        var list = ProviderList.Create(["bluefire"]);
        var profiles = new StubProviderProfileService { NextProfileId = 42 };
        var client = new FakeUserDispatcharrClient();
        var provisioner = new DispatcharrProvisioner(client, new ListLogger<DispatcharrProvisioner>(), profiles);

        // 1. Create uses profile 42 (not backend.ChannelProfileId = 1).
        var created = await provisioner.EnsureUserAsync(
            new DispatcharrEnsureUserRequest("42", "alice", StreamLimit: 2, null, null, HasExistingCredentials: false, EffectiveProviderList: list),
            _backend);

        Assert.Equal(1, profiles.EnsureCalls);
        Assert.Equal(list, profiles.LastList);
        Assert.Single(client.CreatedUsers);
        Assert.Equal([42], client.CreatedUsers[0].ChannelProfiles);
        Assert.Equal([42], client.GetUser("grainwave_42")!.ChannelProfiles);

        // 2. Idempotent repeat when already on profile 42 -> zero PATCH calls.
        var unchanged = await provisioner.EnsureUserAsync(
            new DispatcharrEnsureUserRequest("42", "alice", StreamLimit: 2, created.DispatcharrUserId, created.DispatcharrUsername, HasExistingCredentials: true, EffectiveProviderList: list),
            _backend);

        Assert.Null(unchanged.ApiKey);
        Assert.Empty(client.UpdatedUsers);

        // 3. Metadata sync when remote user is still on profile 1 -> PATCH moves to profile 42.
        client.SetUserProfiles("grainwave_42", [1]);
        var synced = await provisioner.EnsureUserAsync(
            new DispatcharrEnsureUserRequest("42", "alice", StreamLimit: 2, created.DispatcharrUserId, created.DispatcharrUsername, HasExistingCredentials: true, EffectiveProviderList: list),
            _backend);

        Assert.Null(synced.ApiKey);
        Assert.Single(client.UpdatedUsers);
        Assert.Equal([42], client.UpdatedUsers[0].ChannelProfiles);
        Assert.Equal([42], client.GetUser("grainwave_42")!.ChannelProfiles);

        // 4. Re-enable (HasExistingCredentials: false) -> PATCH sets profile 42 and rotates credentials.
        client.SetUserProfiles("grainwave_42", [1]);
        var reenabled = await provisioner.EnsureUserAsync(
            new DispatcharrEnsureUserRequest("42", "alice", StreamLimit: 3, created.DispatcharrUserId, created.DispatcharrUsername, HasExistingCredentials: false, EffectiveProviderList: list),
            _backend);

        Assert.NotNull(reenabled.ApiKey);
        Assert.NotNull(reenabled.XcPassword);
        Assert.Equal(2, client.UpdatedUsers.Count);
        Assert.Equal([42], client.UpdatedUsers[1].ChannelProfiles);
        Assert.Equal([42], client.GetUser("grainwave_42")!.ChannelProfiles);
    }

    [Fact]
    public async Task Provisioner_WhenProfilePreparationFails_FailsBeforeAnyUserWriteAndNeverFallsBack()
    {
        var list = ProviderList.Create(["bluefire"]);
        var client = new FakeUserDispatcharrClient();

        // 1. Profile service unavailable -> ProvisionerUnavailableException(RemoteWriteAttempted = false), zero user writes.
        var failingProfiles = new StubProviderProfileService
        {
            NextException = new ProviderProfileUnavailableException("snapshot unavailable"),
        };
        var provisioner = new DispatcharrProvisioner(client, new ListLogger<DispatcharrProvisioner>(), failingProfiles);

        var ex1 = await Assert.ThrowsAsync<ProvisionerUnavailableException>(() =>
            provisioner.EnsureUserAsync(
                new DispatcharrEnsureUserRequest("42", "alice", 2, null, null, HasExistingCredentials: false, EffectiveProviderList: list),
                _backend));

        Assert.False(ex1.RemoteWriteAttempted);
        Assert.Empty(client.CreatedUsers);
        Assert.Empty(client.UpdatedUsers);
        Assert.Equal(0, client.GetUserCalls);

        // 2. Backend without providers -> fails before any write and never touches profile service or users.
        var okProfiles = new StubProviderProfileService { NextProfileId = 42 };
        var provisioner2 = new DispatcharrProvisioner(client, new ListLogger<DispatcharrProvisioner>(), okProfiles);

        var ex2 = await Assert.ThrowsAsync<ProvisionerUnavailableException>(() =>
            provisioner2.EnsureUserAsync(
                new DispatcharrEnsureUserRequest("42", "alice", 2, null, null, HasExistingCredentials: false, EffectiveProviderList: list),
                _backendWithoutProviders));

        Assert.False(ex2.RemoteWriteAttempted);
        Assert.Equal(0, okProfiles.EnsureCalls);
        Assert.Empty(client.CreatedUsers);
        Assert.Empty(client.UpdatedUsers);

        // 3. No profile service registered -> fails closed before any write.
        var provisionerNoProfiles = new DispatcharrProvisioner(client, new ListLogger<DispatcharrProvisioner>(), providerProfiles: null);

        var ex3 = await Assert.ThrowsAsync<ProvisionerUnavailableException>(() =>
            provisionerNoProfiles.EnsureUserAsync(
                new DispatcharrEnsureUserRequest("42", "alice", 2, null, null, HasExistingCredentials: false, EffectiveProviderList: list),
                _backend));

        Assert.False(ex3.RemoteWriteAttempted);
        Assert.Empty(client.CreatedUsers);
    }

    [Fact]
    public async Task Provisioner_WithoutProviderList_SendsIdenticalRequestsWithZeroProfileCalls()
    {
        var profiles = new StubProviderProfileService
        {
            NextException = new InvalidOperationException("Must not be called when list is null."),
        };
        var client = new FakeUserDispatcharrClient();
        var provisioner = new DispatcharrProvisioner(client, new ListLogger<DispatcharrProvisioner>(), profiles);

        var created = await provisioner.EnsureUserAsync(
            new DispatcharrEnsureUserRequest("42", "alice", StreamLimit: 2, null, null, HasExistingCredentials: false),
            _backend);

        Assert.Equal(0, profiles.EnsureCalls);
        Assert.Single(client.CreatedUsers);
        Assert.Equal([_backend.ChannelProfileId], client.CreatedUsers[0].ChannelProfiles);

        await provisioner.EnsureUserAsync(
            new DispatcharrEnsureUserRequest("42", "alice", StreamLimit: 3, created.DispatcharrUserId, created.DispatcharrUsername, HasExistingCredentials: true),
            _backend);

        Assert.Equal(0, profiles.EnsureCalls);
        Assert.Single(client.UpdatedUsers);
        Assert.Equal([_backend.ChannelProfileId], client.UpdatedUsers[0].ChannelProfiles);
    }

    [Fact]
    public async Task AdminPutUser_LoopbackEndToEnd_UsesTargetGroupOrOwnList_AndRejectsBackendWithoutProviders()
    {
        await using var mockDispatcharr = new LoopbackProfileMockDispatcharrServer(SyntheticAdminApiKey);
        await mockDispatcharr.StartAsync();

        await using var plainDispatcharr = new LoopbackProfileMockDispatcharrServer(SyntheticAdminApiKey);
        await plainDispatcharr.StartAsync();

        var backendsFile = Path.Combine(_tempDir, "backends.json");
        await File.WriteAllTextAsync(
            backendsFile,
            $$"""
            [
              {
                "id": "boxd",
                "name": "Box D",
                "baseUrl": "{{mockDispatcharr.BaseUrl}}",
                "adminApiKeyFile": "{{_adminKeyFile.Replace("\\", "\\\\")}}",
                "channelProfileId": 1,
                "providers": [
                  {"id": "xtream", "name": "Xtream Live", "m3uAccountIds": [2]},
                  {"id": "bluefire", "name": "BlueFire", "m3uAccountIds": [4]}
                ]
              },
              {
                "id": "plain",
                "name": "Plain",
                "baseUrl": "{{plainDispatcharr.BaseUrl}}",
                "adminApiKeyFile": "{{_adminKeyFile.Replace("\\", "\\\\")}}",
                "channelProfileId": 1
              }
            ]
            """);

        var publicPort = AllocateFreeLoopbackPort();
        var adminPort = AllocateFreeLoopbackPort();
        while (adminPort == publicPort)
        {
            adminPort = AllocateFreeLoopbackPort();
        }

        var builder = WebApplication.CreateBuilder(new WebApplicationOptions
        {
            EnvironmentName = "Production",
        });
        builder.Configuration.AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["GRAINWAVE_SILO_BASE_URL"] = "http://127.0.0.1:8095",
            ["GRAINWAVE_PUBLIC_URLS"] = $"http://127.0.0.1:{publicPort}",
            ["GRAINWAVE_ADMIN_URLS"] = $"http://127.0.0.1:{adminPort}",
            ["GRAINWAVE_DATA_DIR"] = _tempDir,
            ["GRAINWAVE_DATA_KEY_FILE"] = Path.Combine(_tempDir, "loopback.key"),
            ["GRAINWAVE_BACKENDS_FILE"] = backendsFile,
        });
        builder.Logging.ClearProviders();

        builder.Services
            .AddOptions<GatewayOptions>()
            .Configure<IConfiguration>((options, configuration) => options.Load(configuration))
            .ValidateOnStart();
        builder.Services.AddSingleton<IValidateOptions<GatewayOptions>, GatewayOptionsValidator>();
        builder.Services.AddGatewayAuthentication();
        builder.Services.AddGatewayStorage();
        builder.Services.AddDispatcharrProvisioning();
        builder.Services.AddGatewayCatalog();
        builder.Services.AddGatewayProviders();
        builder.Services.AddGatewayStreams();
        builder.Services.AddSingleton<IProviderListRecordingCheck>(new ProviderListHarness.FakeRecordingCheck());
        builder.Services.AddGatewayDvr();
        builder.Services.RemoveAll<ISiloAccountApi>();
        builder.Services.AddSingleton<ISiloAccountApi>(new SyntheticSiloAccountApi());

        builder.WebHost.ConfigureKestrel((context, kestrel) =>
        {
            var options = GatewayOptions.FromConfiguration(context.Configuration);
            KestrelListeners.Apply(kestrel, options);
        });

        await using var app = builder.Build();
        app.UseMiddleware<PublicPathBaseMiddleware>();
        app.UseRouting();
        app.UseMiddleware<FailedAuthRateLimitMiddleware>();
        app.UseAuthentication();
        app.UseAuthorization();
        app.MapGatewayEndpoints();
        app.MapAdminEndpoints();

        await app.StartAsync();
        try
        {
            var store = app.Services.GetRequiredService<IGatewayStore>();
            var groupA = await store.CreateGroupAsync(new CreateStreamGroupCommand("Xtream Group", 2, "admin"));
            var groupB = await store.CreateGroupAsync(new CreateStreamGroupCommand("BlueFire Group", 2, "admin"));
            await store.SetGroupProviderListAsync(new SetGroupProviderListCommand(groupA.Id, ProviderList.Create(["xtream"]), "admin"));
            await store.SetGroupProviderListAsync(new SetGroupProviderListCommand(groupB.Id, ProviderList.Create(["bluefire"]), "admin"));

            using var http = new HttpClient();

            // 1. Enable user 42 into groupA -> triggers stream index refresh, creates "Grainwave providers: xtream", assigns user to it.
            using (var res = await SendAdminPutAsync(http, adminPort, "42", new { username = "alice", enabled = true, backendId = "boxd", streamLimit = 2, groupId = groupA.Id }))
            {
                Assert.Equal(HttpStatusCode.OK, res.StatusCode);
            }

            var xtreamProfile = mockDispatcharr.FindProfileByName("Grainwave providers: xtream");
            Assert.NotNull(xtreamProfile);
            Assert.Equal([101], xtreamProfile!.ChannelIds);
            Assert.Equal([xtreamProfile.Id], mockDispatcharr.GetUserProfiles("grainwave_42")!);

            // 2. Change group to groupB in the same PUT -> uses TARGET groupB's list, not stored groupA's list.
            using (var res = await SendAdminPutAsync(http, adminPort, "42", new { username = "alice", enabled = true, backendId = "boxd", streamLimit = 2, groupId = groupB.Id }))
            {
                Assert.Equal(HttpStatusCode.OK, res.StatusCode);
            }

            var bluefireProfile = mockDispatcharr.FindProfileByName("Grainwave providers: bluefire");
            Assert.NotNull(bluefireProfile);
            Assert.Equal([102], bluefireProfile!.ChannelIds);
            Assert.Equal([bluefireProfile.Id], mockDispatcharr.GetUserProfiles("grainwave_42")!);

            // 3. Set user's own list -> own list wins over groupB on subsequent PUT.
            await store.SetUserProviderListAsync(new SetUserProviderListCommand("42", ProviderList.Create(["bluefire", "xtream"]), "admin"));
            using (var res = await SendAdminPutAsync(http, adminPort, "42", new { username = "alice", enabled = true, backendId = "boxd", streamLimit = 3, groupId = groupB.Id }))
            {
                Assert.Equal(HttpStatusCode.OK, res.StatusCode);
            }

            var bothProfile = mockDispatcharr.FindProfileByName("Grainwave providers: bluefire > xtream");
            Assert.NotNull(bothProfile);
            Assert.Equal([101, 102], bothProfile!.ChannelIds);
            Assert.Equal([bothProfile.Id], mockDispatcharr.GetUserProfiles("grainwave_42")!);

            // 4. Attempting to switch limited user to backend without providers -> 400 before any write to SQLite or plain backend.
            using (var res = await SendAdminPutAsync(http, adminPort, "42", new { username = "alice", enabled = true, backendId = "plain", streamLimit = 3 }))
            {
                Assert.Equal(HttpStatusCode.BadRequest, res.StatusCode);
            }

            Assert.Equal(0, plainDispatcharr.CreateUserCalls);
            Assert.Equal(0, plainDispatcharr.CreateProfileCalls);
            var stored = await store.FindUserAsync("42");
            Assert.Equal("boxd", stored!.BackendId);
        }
        finally
        {
            await app.StopAsync();
        }
    }

    public void Dispose()
    {
        if (Directory.Exists(_tempDir))
        {
            try
            {
                Directory.Delete(_tempDir, recursive: true);
            }
            catch (IOException)
            {
                // Best-effort cleanup.
            }
        }
    }

    private static (ProviderProfileService Service, ListLogger<ProviderProfileService> Logs) CreateService(
        IDispatcharrClient client,
        IChannelStreamIndex streamIndex,
        IProviderCopyStore copyStore)
    {
        var logs = new ListLogger<ProviderProfileService>();
        return (new ProviderProfileService(client, streamIndex, copyStore, logs), logs);
    }

    private static ChannelStreamIndexSnapshot CreateSnapshot(
        string backendId,
        params ChannelStreamsEntry[] entries)
    {
        var map = entries.ToDictionary(e => e.ChannelId);
        return ChannelStreamIndexSnapshot.Create(backendId, version: 1, DateTimeOffset.UtcNow, map);
    }

    private static ChannelStreamsEntry Entry(
        int channelId,
        double? channelNumber,
        params (int StreamId, int? AccountId)[] streams) =>
        new(
            channelId,
            channelNumber,
            streams.Select(s => new ChannelStreamRef(s.StreamId, s.AccountId)).ToImmutableArray());

    private static async Task<HttpResponseMessage> SendAdminPutAsync(
        HttpClient http,
        int adminPort,
        string siloUserId,
        object body)
    {
        using var req = new HttpRequestMessage(HttpMethod.Put, $"http://127.0.0.1:{adminPort}/admin/api/users/{siloUserId}");
        req.Headers.Authorization = new("Bearer", AdminToken);
        req.Headers.TryAddWithoutValidation(AdminEndpoints.AdminCsrfHeaderName, AdminEndpoints.AdminCsrfHeaderValue);
        req.Content = JsonContent.Create(body);
        return await http.SendAsync(req);
    }

    private static int AllocateFreeLoopbackPort()
    {
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        return ((IPEndPoint)listener.LocalEndpoint).Port;
    }

    private sealed class SyntheticSiloAccountApi : ISiloAccountApi
    {
        public Task<SiloAccountResult> GetAccountAsync(string token, CancellationToken cancellationToken) =>
            Task.FromResult(token == AdminToken
                ? SiloAccountResult.Valid(new SiloAccount("7", "root", "admin", null))
                : SiloAccountResult.Unauthorized());
    }

    private sealed class FakeStreamIndex(
        ChannelStreamIndexSnapshot? initialSnapshot,
        ChannelStreamIndexSnapshot? refreshedSnapshot = null) : IChannelStreamIndex
    {
        private ChannelStreamIndexSnapshot? _current = initialSnapshot;

        public int RefreshCalls { get; private set; }

        public event EventHandler<ChannelStreamIndexChangedEventArgs>? SnapshotChanged { add { } remove { } }
        public event EventHandler<ChannelStreamIndexRefreshCompletedEventArgs>? RefreshCompleted { add { } remove { } }

        public ChannelStreamIndexSnapshot? GetSnapshot(string backendId) => _current;

        public Task<ChannelStreamIndexSnapshot?> GetSnapshotAsync(string backendId, CancellationToken cancellationToken = default) =>
            Task.FromResult(_current);

        public Task<ChannelStreamIndexRefreshResult> RefreshBackendAsync(string backendId, CancellationToken cancellationToken = default)
        {
            RefreshCalls++;
            _current = refreshedSnapshot;
            return Task.FromResult(new ChannelStreamIndexRefreshResult(
                Succeeded: refreshedSnapshot is not null,
                Snapshot: refreshedSnapshot,
                ErrorMessage: refreshedSnapshot is null ? "refresh failed" : null));
        }
    }

    private sealed class FakeCopyStore(params ProviderCopyRecord[] records) : IProviderCopyStore
    {
        private readonly IReadOnlyList<ProviderCopyRecord> _records = records;

        public Task<IReadOnlyList<ProviderCopyRecord>> ListActiveProviderCopiesAsync(
            string backendId,
            CancellationToken cancellationToken = default)
        {
            var active = _records
                .Where(r => string.Equals(r.BackendId, backendId, StringComparison.Ordinal)
                    && string.Equals(r.State, ProviderCopyStates.Active, StringComparison.Ordinal))
                .ToList();
            return Task.FromResult<IReadOnlyList<ProviderCopyRecord>>(active);
        }

        public Task<bool> HasEnabledUserWithProviderListAsync(
            string backendId,
            CancellationToken cancellationToken = default) =>
            Task.FromResult(true);
    }

    private sealed record MembershipCall(int ProfileId, IReadOnlyList<int> EnableIds, IReadOnlyList<int> DisableIds);

    private sealed class FakeDispatcharrClient : IDispatcharrClient
    {
        private readonly object _gate = new();
        private readonly Dictionary<int, (string Name, HashSet<int> Channels)> _profiles = new();
        private int _nextProfileId = 100;

        public int ListProfilesCalls { get; private set; }
        public int CreateProfileCalls { get; private set; }
        public int DeleteProfileCalls { get; private set; }
        public List<MembershipCall> MembershipCalls { get; } = [];

        public Func<DispatcharrBackendConfig, string, DispatcharrChannelProfile?>? OnCreateProfile { get; set; }
        public Func<DispatcharrBackendConfig, string, Task>? OnBeforeCreateProfileAsync { get; set; }
        public Action<DispatcharrBackendConfig, DispatcharrChannelProfile>? OnAfterCreateProfile { get; set; }
        public Func<DispatcharrBackendConfig, int, IReadOnlyList<int>, IReadOnlyList<int>, DispatcharrProfileMembershipUpdateResult?>? OnBeforeUpdateMembership { get; set; }

        public void SeedProfile(int id, string name, IEnumerable<int> channelIds)
        {
            lock (_gate)
            {
                _profiles[id] = (name, new HashSet<int>(channelIds));
            }
        }

        public int[] GetProfileChannels(int id)
        {
            lock (_gate)
            {
                return _profiles[id].Channels.OrderBy(x => x).ToArray();
            }
        }

        public Task<IReadOnlyList<DispatcharrChannelProfile>> ListChannelProfilesAsync(
            DispatcharrBackendConfig backend,
            CancellationToken cancellationToken = default)
        {
            lock (_gate)
            {
                ListProfilesCalls++;
                var list = _profiles
                    .OrderBy(kv => kv.Key)
                    .Select(kv => new DispatcharrChannelProfile(kv.Key, kv.Value.Name, kv.Value.Channels.OrderBy(x => x).ToArray()))
                    .ToList();
                return Task.FromResult<IReadOnlyList<DispatcharrChannelProfile>>(list);
            }
        }

        public async Task<DispatcharrChannelProfile> CreateEmptyChannelProfileAsync(
            DispatcharrBackendConfig backend,
            string name,
            CancellationToken cancellationToken = default)
        {
            if (OnBeforeCreateProfileAsync is { } hookAsync)
            {
                await hookAsync(backend, name);
            }

            DispatcharrChannelProfile created;
            lock (_gate)
            {
                CreateProfileCalls++;
                if (OnCreateProfile is { } hook && hook(backend, name) is { } custom)
                {
                    return custom;
                }

                var id = _nextProfileId++;
                _profiles[id] = (name, []);
                created = new DispatcharrChannelProfile(id, name, []);
            }

            OnAfterCreateProfile?.Invoke(backend, created);
            return created;
        }

        public Task<bool> DeleteChannelProfileAsync(
            DispatcharrBackendConfig backend,
            int profileId,
            CancellationToken cancellationToken = default)
        {
            DeleteProfileCalls++;
            throw new InvalidOperationException("DeleteChannelProfileAsync must never be called by ProviderProfileService.");
        }

        public Task<DispatcharrProfileMembershipUpdateResult> UpdateChannelProfileMembershipAsync(
            DispatcharrBackendConfig backend,
            int profileId,
            IReadOnlyList<int> enableIds,
            IReadOnlyList<int> disableIds,
            CancellationToken cancellationToken = default)
        {
            lock (_gate)
            {
                MembershipCalls.Add(new MembershipCall(profileId, enableIds.ToArray(), disableIds.ToArray()));
                if (OnBeforeUpdateMembership is { } hook)
                {
                    var overrideResult = hook(backend, profileId, enableIds, disableIds);
                    if (overrideResult is not null)
                    {
                        return Task.FromResult(overrideResult);
                    }
                }

                var (_, channels) = _profiles[profileId];
                foreach (var id in disableIds)
                {
                    channels.Remove(id);
                }

                foreach (var id in enableIds)
                {
                    channels.Add(id);
                }

                return Task.FromResult(DispatcharrProfileMembershipUpdateResult.Success);
            }
        }

        public Task<DispatcharrUser?> GetUserByUsernameAsync(DispatcharrBackendConfig backend, string username, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task<DispatcharrUser?> GetUserByIdAsync(DispatcharrBackendConfig backend, int userId, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task<DispatcharrUser> CreateUserAsync(DispatcharrBackendConfig backend, DispatcharrCreateUserRequest request, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task<DispatcharrUser> UpdateUserAsync(DispatcharrBackendConfig backend, int userId, DispatcharrUpdateUserRequest request, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task<string> GenerateApiKeyAsync(DispatcharrBackendConfig backend, int userId, string? fallbackUsername = null, string? fallbackPassword = null, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task RevokeApiKeyAsync(DispatcharrBackendConfig backend, int userId, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task<IReadOnlyList<DispatcharrChannel>> GetChannelsAsync(DispatcharrBackendConfig backend, int profileId, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task<IReadOnlyList<DispatcharrCategory>> GetCategoriesAsync(DispatcharrBackendConfig backend, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task<DispatcharrGridResult> GetGridAsync(DispatcharrBackendConfig backend, DateTimeOffset start, DateTimeOffset end, int profileId, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task<IReadOnlyList<DispatcharrCurrentProgram>> GetCurrentProgramsAsync(DispatcharrBackendConfig backend, IReadOnlyList<string>? channelUuids = null, IReadOnlyList<int>? epgDataIds = null, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task<DispatcharrLogoResult?> GetLogoAsync(DispatcharrBackendConfig backend, int logoId, CancellationToken cancellationToken = default) => throw new NotSupportedException();
    }

    private sealed class StubProviderProfileService : IProviderProfileService
    {
        public int NextProfileId { get; set; } = 42;
        public Exception? NextException { get; set; }
        public int EnsureCalls { get; private set; }
        public ProviderList? LastList { get; private set; }

        public Task<int> EnsureProfileAsync(
            DispatcharrBackendConfig backend,
            ProviderList list,
            CancellationToken cancellationToken = default)
        {
            EnsureCalls++;
            LastList = list;
            if (NextException is { } ex)
            {
                return Task.FromException<int>(ex);
            }

            return Task.FromResult(NextProfileId);
        }

        public Task<ProviderProfileSyncResult> SyncMembershipAsync(
            DispatcharrBackendConfig backend,
            ProviderList list,
            CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();

        public Task<int> EmptyProfileAsync(
            DispatcharrBackendConfig backend,
            int profileId,
            CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();
    }

    private sealed class FakeUserDispatcharrClient : IDispatcharrClient
    {
        private readonly Dictionary<string, DispatcharrUser> _users = new(StringComparer.Ordinal);
        private int _nextId = 100;
        private int _keySeq;

        public int GetUserCalls { get; private set; }
        public List<DispatcharrCreateUserRequest> CreatedUsers { get; } = [];
        public List<DispatcharrUpdateUserRequest> UpdatedUsers { get; } = [];

        public DispatcharrUser? GetUser(string username) =>
            _users.TryGetValue(username, out var user) ? user : null;

        public void SetUserProfiles(string username, IReadOnlyList<int> profiles)
        {
            var current = _users[username];
            _users[username] = current with { ChannelProfiles = profiles.ToArray() };
        }

        public Task<DispatcharrUser?> GetUserByUsernameAsync(DispatcharrBackendConfig backend, string username, CancellationToken cancellationToken = default)
        {
            GetUserCalls++;
            return Task.FromResult(GetUser(username));
        }

        public Task<DispatcharrUser?> GetUserByIdAsync(DispatcharrBackendConfig backend, int userId, CancellationToken cancellationToken = default) =>
            Task.FromResult(_users.Values.FirstOrDefault(u => u.Id == userId));

        public Task<DispatcharrUser> CreateUserAsync(DispatcharrBackendConfig backend, DispatcharrCreateUserRequest request, CancellationToken cancellationToken = default)
        {
            CreatedUsers.Add(request);
            var id = ++_nextId;
            var user = new DispatcharrUser(
                id,
                request.Username,
                ApiKey: null,
                Email: "",
                request.UserLevel,
                request.ChannelProfiles.ToArray(),
                new DispatcharrUserCustomProperties(request.XcPassword, request.DvrAccess),
                request.StreamLimit,
                IsStaff: false,
                IsSuperuser: false);
            _users[request.Username] = user;
            return Task.FromResult(user);
        }

        public Task<DispatcharrUser> UpdateUserAsync(DispatcharrBackendConfig backend, int userId, DispatcharrUpdateUserRequest request, CancellationToken cancellationToken = default)
        {
            UpdatedUsers.Add(request);
            var existing = _users.Values.Single(u => u.Id == userId);
            var xc = existing.CustomProperties?.XcPassword;
            var dvr = existing.CustomProperties?.DvrAccess;
            if (request.CustomProperties is { } props)
            {
                if (props.TryGetValue("xc_password", out var xcVal))
                {
                    xc = xcVal as string;
                }

                if (props.TryGetValue("dvr_access", out var dvrVal))
                {
                    dvr = dvrVal as string;
                }
            }

            var updated = existing with
            {
                UserLevel = request.UserLevel ?? existing.UserLevel,
                ChannelProfiles = request.ChannelProfiles?.ToArray() ?? existing.ChannelProfiles,
                StreamLimit = request.StreamLimit ?? existing.StreamLimit,
                CustomProperties = new DispatcharrUserCustomProperties(xc, dvr),
            };
            _users[existing.Username] = updated;
            return Task.FromResult(updated);
        }

        public Task<string> GenerateApiKeyAsync(DispatcharrBackendConfig backend, int userId, string? fallbackUsername = null, string? fallbackPassword = null, CancellationToken cancellationToken = default)
        {
            var existing = _users.Values.Single(u => u.Id == userId);
            var key = $"synthetic-key-{++_keySeq}";
            _users[existing.Username] = existing with { ApiKey = key };
            return Task.FromResult(key);
        }

        public Task RevokeApiKeyAsync(DispatcharrBackendConfig backend, int userId, CancellationToken cancellationToken = default) => Task.CompletedTask;
        public Task<IReadOnlyList<DispatcharrChannel>> GetChannelsAsync(DispatcharrBackendConfig backend, int profileId, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task<IReadOnlyList<DispatcharrCategory>> GetCategoriesAsync(DispatcharrBackendConfig backend, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task<DispatcharrGridResult> GetGridAsync(DispatcharrBackendConfig backend, DateTimeOffset start, DateTimeOffset end, int profileId, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task<IReadOnlyList<DispatcharrCurrentProgram>> GetCurrentProgramsAsync(DispatcharrBackendConfig backend, IReadOnlyList<string>? channelUuids = null, IReadOnlyList<int>? epgDataIds = null, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task<DispatcharrLogoResult?> GetLogoAsync(DispatcharrBackendConfig backend, int logoId, CancellationToken cancellationToken = default) => throw new NotSupportedException();
    }

    private sealed class ListLogger<T> : ILogger<T>
    {
        public ConcurrentQueue<string> Entries { get; } = new();
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(
            LogLevel logLevel,
            EventId eventId,
            TState state,
            Exception? exception,
            Func<TState, Exception?, string> formatter)
        {
            Entries.Enqueue(formatter(state, exception) + (exception is null ? string.Empty : " " + exception.Message));
        }
    }

    private sealed class LoopbackProfileMockDispatcharrServer : IAsyncDisposable
    {
        private readonly string _expectedAdminKey;
        private readonly object _gate = new();
        private readonly Dictionary<int, MockUser> _users = new();
        private readonly Dictionary<int, MockProfile> _profiles = new();
        private int _nextUserId = 500;
        private int _nextProfileId = 10;
        private int _keySeq;
        private WebApplication? _app;

        public LoopbackProfileMockDispatcharrServer(string expectedAdminKey)
        {
            _expectedAdminKey = expectedAdminKey;
            var port = AllocateFreeLoopbackPort();
            BaseUrl = $"http://127.0.0.1:{port}";
            _profiles[1] = new MockProfile(1, "MainGuide", [101, 102]);
        }

        public string BaseUrl { get; }
        public int CreateUserCalls { get; private set; }
        public int CreateProfileCalls { get; private set; }

        public DispatcharrChannelProfile? FindProfileByName(string name)
        {
            lock (_gate)
            {
                var found = _profiles.Values.FirstOrDefault(p => string.Equals(p.Name, name, StringComparison.Ordinal));
                return found is null ? null : new DispatcharrChannelProfile(found.Id, found.Name, found.ChannelIds.OrderBy(x => x).ToArray());
            }
        }

        public int[]? GetUserProfiles(string username)
        {
            lock (_gate)
            {
                return _users.Values.FirstOrDefault(u => u.Username == username)?.ChannelProfiles.ToArray();
            }
        }

        public async Task StartAsync()
        {
            var builder = WebApplication.CreateSlimBuilder();
            builder.Logging.ClearProviders();
            builder.WebHost.UseUrls(BaseUrl);

            _app = builder.Build();
            _app.Use(async (ctx, next) =>
            {
                if (!ctx.Request.Headers.TryGetValue("X-API-Key", out var key)
                    || !string.Equals(key.ToString(), _expectedAdminKey, StringComparison.Ordinal))
                {
                    ctx.Response.StatusCode = StatusCodes.Status401Unauthorized;
                    return;
                }

                await next();
            });

            _app.MapGet("/api/channels/channels/", () =>
            {
                return Results.Ok(new object[]
                {
                    new { id = 101, channel_number = 10.0, effective_channel_number = 10.0, streams = new object[] { new { id = 1001, m3u_account = 2 } } },
                    new { id = 102, channel_number = 11.0, effective_channel_number = 11.0, streams = new object[] { new { id = 1002, m3u_account = 4 } } },
                });
            });

            _app.MapGet("/api/channels/profiles/", () =>
            {
                lock (_gate)
                {
                    var items = _profiles.Values
                        .OrderBy(p => p.Id)
                        .Select(p => new { id = p.Id, name = p.Name, channels = p.ChannelIds.OrderBy(x => x).ToArray() })
                        .ToList();
                    return Results.Ok(items);
                }
            });

            _app.MapPost("/api/channels/profiles/", async (HttpContext ctx) =>
            {
                using var doc = await JsonDocument.ParseAsync(ctx.Request.Body);
                var name = doc.RootElement.GetProperty("name").GetString()!;
                var startEmpty = doc.RootElement.TryGetProperty("start_empty", out var se) && se.GetBoolean();

                lock (_gate)
                {
                    CreateProfileCalls++;
                    var id = ++_nextProfileId;
                    var channels = startEmpty ? new HashSet<int>() : new HashSet<int>([101, 102]);
                    var profile = new MockProfile(id, name, channels);
                    _profiles[id] = profile;
                    return Results.Created(
                        $"/api/channels/profiles/{id}/",
                        new { id = profile.Id, name = profile.Name, channels = profile.ChannelIds.ToArray() });
                }
            });

            _app.MapPatch("/api/channels/profiles/{id:int}/channels/bulk-update/", async (int id, HttpContext ctx) =>
            {
                using var doc = await JsonDocument.ParseAsync(ctx.Request.Body);
                var items = doc.RootElement.GetProperty("channels").EnumerateArray();

                lock (_gate)
                {
                    if (!_profiles.TryGetValue(id, out var profile))
                    {
                        return Results.NotFound();
                    }

                    foreach (var item in items)
                    {
                        var chId = item.GetProperty("channel_id").GetInt32();
                        var enabled = item.GetProperty("enabled").GetBoolean();
                        if (enabled)
                        {
                            profile.ChannelIds.Add(chId);
                        }
                        else
                        {
                            profile.ChannelIds.Remove(chId);
                        }
                    }

                    return Results.Ok(new { updated = true });
                }
            });

            _app.MapGet("/api/accounts/users/", () =>
            {
                lock (_gate)
                {
                    return Results.Ok(_users.Values.OrderBy(u => u.Id).Select(ToDto).ToList());
                }
            });

            _app.MapPost("/api/accounts/users/", async (HttpContext ctx) =>
            {
                using var doc = await JsonDocument.ParseAsync(ctx.Request.Body);
                var root = doc.RootElement;
                var username = root.GetProperty("username").GetString()!;
                var userLevel = root.GetProperty("user_level").GetInt32();
                var streamLimit = root.GetProperty("stream_limit").GetInt32();
                var profiles = root.GetProperty("channel_profiles").EnumerateArray().Select(e => e.GetInt32()).ToList();
                var custom = root.GetProperty("custom_properties");
                var xcPassword = custom.GetProperty("xc_password").GetString();
                var dvrAccess = custom.GetProperty("dvr_access").GetString() ?? "none";

                lock (_gate)
                {
                    CreateUserCalls++;
                    var id = ++_nextUserId;
                    var user = new MockUser(id, username, null, userLevel, profiles, streamLimit, xcPassword, dvrAccess);
                    _users[id] = user;
                    return Results.Created($"/api/accounts/users/{id}/", ToDto(user));
                }
            });

            _app.MapPatch("/api/accounts/users/{id:int}/", async (int id, HttpContext ctx) =>
            {
                using var doc = await JsonDocument.ParseAsync(ctx.Request.Body);
                var root = doc.RootElement;

                lock (_gate)
                {
                    if (!_users.TryGetValue(id, out var user))
                    {
                        return Results.NotFound();
                    }

                    if (root.TryGetProperty("user_level", out var ul))
                    {
                        user.UserLevel = ul.GetInt32();
                    }

                    if (root.TryGetProperty("stream_limit", out var sl))
                    {
                        user.StreamLimit = sl.GetInt32();
                    }

                    if (root.TryGetProperty("channel_profiles", out var cp))
                    {
                        user.ChannelProfiles = cp.EnumerateArray().Select(e => e.GetInt32()).ToList();
                    }

                    if (root.TryGetProperty("custom_properties", out var props))
                    {
                        if (props.TryGetProperty("xc_password", out var xc))
                        {
                            user.XcPassword = xc.ValueKind == JsonValueKind.Null ? null : xc.GetString();
                        }

                        if (props.TryGetProperty("dvr_access", out var dvr))
                        {
                            user.DvrAccess = dvr.ValueKind == JsonValueKind.Null ? null : dvr.GetString();
                        }
                    }

                    return Results.Ok(ToDto(user));
                }
            });

            _app.MapPost("/api/accounts/api-keys/generate/", async (HttpContext ctx) =>
            {
                using var doc = await JsonDocument.ParseAsync(ctx.Request.Body);
                var userId = doc.RootElement.GetProperty("user_id").GetInt32();

                lock (_gate)
                {
                    if (!_users.TryGetValue(userId, out var user))
                    {
                        return Results.NotFound();
                    }

                    user.ApiKey = $"mock-profile-key-{++_keySeq}";
                    return Results.Created("/api/accounts/api-keys/generate/", new { key = user.ApiKey, user = ToDto(user) });
                }
            });

            await _app.StartAsync();
        }

        public async ValueTask DisposeAsync()
        {
            if (_app is not null)
            {
                await _app.DisposeAsync();
            }
        }

        private static object ToDto(MockUser user) => new
        {
            id = user.Id,
            username = user.Username,
            api_key = user.ApiKey,
            email = "",
            user_level = user.UserLevel,
            channel_profiles = user.ChannelProfiles,
            custom_properties = new Dictionary<string, object?>
            {
                ["xc_password"] = user.XcPassword,
                ["dvr_access"] = user.DvrAccess,
            },
            stream_limit = user.StreamLimit,
            is_staff = false,
            is_superuser = false,
        };

        private sealed class MockProfile(int id, string name, HashSet<int> channelIds)
        {
            public int Id { get; } = id;
            public string Name { get; } = name;
            public HashSet<int> ChannelIds { get; } = channelIds;
        }

        private sealed class MockUser(
            int id,
            string username,
            string? apiKey,
            int userLevel,
            List<int> channelProfiles,
            int streamLimit,
            string? xcPassword,
            string? dvrAccess)
        {
            public int Id { get; } = id;
            public string Username { get; } = username;
            public string? ApiKey { get; set; } = apiKey;
            public int UserLevel { get; set; } = userLevel;
            public List<int> ChannelProfiles { get; set; } = channelProfiles;
            public int StreamLimit { get; set; } = streamLimit;
            public string? XcPassword { get; set; } = xcPassword;
            public string? DvrAccess { get; set; } = dvrAccess;
        }
    }
}
