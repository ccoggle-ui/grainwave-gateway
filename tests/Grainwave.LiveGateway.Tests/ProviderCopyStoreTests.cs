// SPDX-License-Identifier: AGPL-3.0-or-later
using System.Collections.Immutable;
using Dapper;
using Grainwave.LiveGateway.Auth;
using Grainwave.LiveGateway.Backends;
using Grainwave.LiveGateway.Catalog;
using Grainwave.LiveGateway.Configuration;
using Grainwave.LiveGateway.Providers;
using Grainwave.LiveGateway.Provisioning;
using Grainwave.LiveGateway.Storage;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;

namespace Grainwave.LiveGateway.Tests;

/// <summary>
/// SQLite persistence tests for step 6a <see cref="IProviderCopyStore"/> operations and
/// verification that resolver and read-filter caches pick up copy writes immediately.
/// </summary>
public sealed class ProviderCopyStoreTests : IDisposable
{
    private static readonly DateTimeOffset BaseUtc = new(2026, 12, 28, 12, 0, 0, TimeSpan.Zero);

    private readonly string _tempDir;

    public ProviderCopyStoreTests()
    {
        _tempDir = Path.Combine(
            Path.GetTempPath(),
            $"grainwave-provider-copy-store-tests-{Guid.NewGuid():N}");
        Directory.CreateDirectory(_tempDir);
    }

    [Fact]
    public async Task UpsertRetireDeleteAndListProviderCopies_EnforceStateTransitionsAndUniqueness()
    {
        var clock = new MutableClock(BaseUtc);
        using var store = await CreateInitializedStoreAsync(clock);

        var inserted = await store.UpsertActiveProviderCopyAsync("boxd", 201, "5003,5001", 9001);
        Assert.Equal("boxd", inserted.BackendId);
        Assert.Equal(201, inserted.SourceChannelId);
        Assert.Equal("5003,5001", inserted.StreamKey);
        Assert.Equal(9001, inserted.CopyChannelId);
        Assert.Equal(ProviderCopyStates.Active, inserted.State);

        // Other backend copy must stay isolated.
        await store.UpsertActiveProviderCopyAsync("other", 201, "5003,5001", 9001);

        // Active rows cannot be deleted directly.
        Assert.False(await store.DeleteProviderCopyAsync("boxd", 9001));
        Assert.Single(await store.ListActiveProviderCopiesAsync("boxd"));

        // Retire transitions active -> retired and updates updated_at.
        clock.Advance(TimeSpan.FromMinutes(1));
        Assert.True(await store.RetireProviderCopyAsync("boxd", 9001));
        var afterRetire = Assert.Single(await store.ListProviderCopiesAsync("boxd"));
        Assert.Equal(ProviderCopyStates.Retired, afterRetire.State);
        Assert.NotEqual(inserted.UpdatedAt, afterRetire.UpdatedAt);
        Assert.Empty(await store.ListActiveProviderCopiesAsync("boxd"));

        // Retiring an already retired row is a no-op and does not change updated_at.
        clock.Advance(TimeSpan.FromMinutes(1));
        Assert.False(await store.RetireProviderCopyAsync("boxd", 9001));
        Assert.False(await store.RetireProviderCopyAsync("boxd", 9999));
        Assert.Equal(afterRetire.UpdatedAt, Assert.Single(await store.ListProviderCopiesAsync("boxd")).UpdatedAt);

        // Upsert on an existing retired key reactivates it with the new copy id and updated_at.
        clock.Advance(TimeSpan.FromMinutes(1));
        var reactivated = await store.UpsertActiveProviderCopyAsync("boxd", 201, "5003,5001", 9002);
        Assert.Equal(9002, reactivated.CopyChannelId);
        Assert.Equal(ProviderCopyStates.Active, reactivated.State);
        Assert.NotEqual(afterRetire.UpdatedAt, reactivated.UpdatedAt);

        var allBoxd = await store.ListProviderCopiesAsync("boxd");
        Assert.Single(allBoxd);
        Assert.Equal(9002, allBoxd[0].CopyChannelId);
        Assert.Equal(ProviderCopyStates.Active, allBoxd[0].State);

        // Colliding copy_channel_id with a different key violates UNIQUE(backend_id, copy_channel_id).
        await Assert.ThrowsAsync<SqliteException>(() =>
            store.UpsertActiveProviderCopyAsync("boxd", 202, "6001", 9002));

        // Retire and delete succeeds; deleting again returns false.
        Assert.True(await store.RetireProviderCopyAsync("boxd", 9002));
        Assert.True(await store.DeleteProviderCopyAsync("boxd", 9002));
        Assert.False(await store.DeleteProviderCopyAsync("boxd", 9002));
        Assert.Empty(await store.ListProviderCopiesAsync("boxd"));

        // Other backend was untouched.
        Assert.Single(await store.ListProviderCopiesAsync("other"));
    }

    [Fact]
    public async Task InsertRetiredProviderCopy_ReportsWhichConflictPreventedInsert()
    {
        var clock = new MutableClock(BaseUtc);
        using var store = await CreateInitializedStoreAsync(clock);

        Assert.Equal(
            InsertRetiredProviderCopyResult.Inserted,
            await store.InsertRetiredProviderCopyAsync("boxd", 101, "10,11", 9101));

        // Same key and same copy id on another backend is allowed.
        Assert.Equal(
            InsertRetiredProviderCopyResult.Inserted,
            await store.InsertRetiredProviderCopyAsync("other", 101, "10,11", 9101));

        // Both key and copy id already recorded on the same row.
        Assert.Equal(
            InsertRetiredProviderCopyResult.KeyAndCopyIdAlreadyRecorded,
            await store.InsertRetiredProviderCopyAsync("boxd", 101, "10,11", 9101));

        // Only key already recorded (different copy id).
        Assert.Equal(
            InsertRetiredProviderCopyResult.KeyAlreadyRecorded,
            await store.InsertRetiredProviderCopyAsync("boxd", 101, "10,11", 9102));

        // Only copy id already recorded (different key).
        Assert.Equal(
            InsertRetiredProviderCopyResult.CopyIdAlreadyRecorded,
            await store.InsertRetiredProviderCopyAsync("boxd", 102, "20", 9101));

        // Add a second active row, then collide key from row 1 with copy id from row 2.
        await store.UpsertActiveProviderCopyAsync("boxd", 102, "20", 9102);
        Assert.Equal(
            InsertRetiredProviderCopyResult.KeyAndCopyIdAlreadyRecorded,
            await store.InsertRetiredProviderCopyAsync("boxd", 101, "10,11", 9102));

        // ListProviderCopies returns both active and retired rows in deterministic order.
        var all = await store.ListProviderCopiesAsync("boxd");
        Assert.Equal(2, all.Count);
        Assert.Equal((101, 9101, ProviderCopyStates.Retired), (all[0].SourceChannelId, all[0].CopyChannelId, all[0].State));
        Assert.Equal((102, 9102, ProviderCopyStates.Active), (all[1].SourceChannelId, all[1].CopyChannelId, all[1].State));
    }

    [Fact]
    public async Task RekeyRetiredProviderCopy_ChangesOnlyAFreeKeyOfARetiredRow()
    {
        var clock = new MutableClock(BaseUtc);
        using var store = await CreateInitializedStoreAsync(clock);
        await store.UpsertActiveProviderCopyAsync("boxd", 101, "10", 9101);
        await store.InsertRetiredProviderCopyAsync("boxd", 101, "10,11", 9102);
        await store.InsertRetiredProviderCopyAsync("boxd", 102, "20", 9103);
        clock.Advance(TimeSpan.FromMinutes(1));

        Assert.False(await store.RekeyRetiredProviderCopyAsync("boxd", 9101, "12"));
        Assert.False(await store.RekeyRetiredProviderCopyAsync("boxd", 9102, "10"));
        Assert.False(await store.RekeyRetiredProviderCopyAsync("other", 9102, "12"));

        // The same key on another source does not get in the way.
        Assert.True(await store.RekeyRetiredProviderCopyAsync("boxd", 9102, "20"));
        var row = Assert.Single(await store.ListProviderCopiesAsync("boxd"), r => r.CopyChannelId == 9102);
        Assert.Equal((101, "20", ProviderCopyStates.Retired), (row.SourceChannelId, row.StreamKey, row.State));
        Assert.Equal(BaseUtc, DateTimeOffset.Parse(row.UpdatedAt, System.Globalization.CultureInfo.InvariantCulture));
    }

    [Fact]
    public async Task ListEffectiveProviderLists_UsesExistingPrecedenceEnabledFilterAndParsing()
    {
        var clock = new MutableClock(BaseUtc);
        using var store = await CreateInitializedStoreAsync(clock);

        var groupA = await store.CreateGroupAsync(new CreateStreamGroupCommand("Group A", 2, "admin"));
        await store.SetGroupProviderListAsync(new SetGroupProviderListCommand(
            groupA.Id,
            ProviderList.Create(["bluefire", "xtream"]),
            "admin"));

        var groupB = await store.CreateGroupAsync(new CreateStreamGroupCommand("Group B", 2, "admin"));
        await store.SetGroupProviderListAsync(new SetGroupProviderListCommand(
            groupB.Id,
            ProviderList.Create(["primehub-backup"]),
            "admin"));

        // u1: enabled, inherits groupA -> [bluefire, xtream]
        await SeedUserAsync(store, "u1", "alice", "boxd", enabled: true, groupId: groupA.Id);

        // u2: enabled, in groupB, own list overrides groupB -> [xtream, bluefire] (different order!)
        // Because nobody else enabled inherits groupB, [primehub-backup] must NOT appear.
        await SeedUserAsync(store, "u2", "bob", "boxd", enabled: true, groupId: groupB.Id);
        await store.SetUserProviderListAsync(new SetUserProviderListCommand(
            "u2",
            ProviderList.Create(["xtream", "bluefire"]),
            "admin"));

        // u3: enabled, own list equals groupA's list -> deduplicates with u1.
        await SeedUserAsync(store, "u3", "carol", "boxd", enabled: true);
        await store.SetUserProviderListAsync(new SetUserProviderListCommand(
            "u3",
            ProviderList.Create(["bluefire", "xtream"]),
            "admin"));

        // u4: enabled, unrestricted (null user + null group) -> omitted.
        await SeedUserAsync(store, "u4", "dave", "boxd", enabled: true);

        // u5: disabled, in groupB -> must be ignored.
        await SeedUserAsync(store, "u5", "eve", "boxd", enabled: false, groupId: groupB.Id);

        // u6: enabled on another backend -> must be ignored for boxd.
        await SeedUserAsync(store, "u6", "frank", "other", enabled: true, groupId: groupB.Id);

        var lists = await store.ListEffectiveProviderListsAsync("boxd");
        Assert.Equal(2, lists.Count);
        Assert.Contains(ProviderList.Create(["bluefire", "xtream"]), lists);
        Assert.Contains(ProviderList.Create(["xtream", "bluefire"]), lists);
        Assert.DoesNotContain(ProviderList.Create(["primehub-backup"]), lists);

        // Corrupt user provider_list overrides valid group list and parses as DenyAll, matching FindAsync.
        await using (var conn = new SqliteConnection($"Data Source={store.DatabasePath}"))
        {
            await conn.OpenAsync();
            await conn.ExecuteAsync(
                "UPDATE users SET provider_list = 'not-valid-json' WHERE silo_user_id = 'u1';");
        }

        var withCorrupt = await store.ListEffectiveProviderListsAsync("boxd");
        Assert.Contains(ProviderList.DenyAll, withCorrupt);
        Assert.Contains(ProviderList.Create(["bluefire", "xtream"]), withCorrupt);
        Assert.Contains(ProviderList.Create(["xtream", "bluefire"]), withCorrupt);
    }

    [Fact]
    public async Task ResolverAndCatalogFilterCaches_PickUpActiveCopyWritesImmediately()
    {
        var clock = new MutableClock(BaseUtc);
        using var store = await CreateInitializedStoreAsync(clock);

        var backend = new DispatcharrBackendConfig(
            "boxd",
            "Box D",
            "http://127.0.0.1:19191",
            Path.Combine(_tempDir, "unused.key"),
            ChannelProfileId: 1,
            Providers:
            [
                new("xtream", "Xtream Live", [2]),
                new("bluefire", "BlueFire", [4]),
            ]);

        // Channel 201 has streams from both providers, so ["bluefire"] requires a copy with stream_key "5001".
        var snapshot = ChannelStreamIndexSnapshot.Create(
            "boxd",
            version: 1,
            refreshedAtUtc: BaseUtc,
            new Dictionary<int, ChannelStreamsEntry>
            {
                [201] = new(201, 206, [new(5001, 4), new(5002, 2)]),
            });

        var catalogSnapshot = new ChannelCatalogSnapshot(
            "boxd",
            "base-etag",
            BaseUtc,
            stale: false,
            [new CatalogGroup(1, "Sports", 0, 1)],
            [new CatalogChannel(201, "ch-201", 206, "ESPN", null, null, 1, null, null)]);

        var resolver = new ProviderChannelResolverService(
            new StubBackendRegistry(backend),
            new StubStreamIndex(snapshot),
            new StubDispatcharrClient(),
            store,
            NullLogger<ProviderChannelResolverService>.Instance);
        var filter = new ProviderCatalogFilter(resolver);

        var list = ProviderList.Create(["bluefire"]);
        var user = new LiveTvUser("u1", "alice", true, "boxd", 2, EffectiveProviderList: list);

        // Before copy exists: denied and filtered out.
        Assert.False((await resolver.ResolveFromSnapshotAsync("boxd", list, 201)).IsAllowed);
        var beforeFilter = await filter.FilterAsync(user, catalogSnapshot);
        Assert.Empty(beforeFilter.Snapshot!.Channels);

        // Inserting a retired leftover does not make the channel available or change the filtered ETag.
        await store.InsertRetiredProviderCopyAsync("boxd", 201, "5001", 9000);
        var withRetired = await filter.FilterAsync(user, catalogSnapshot);
        Assert.Empty(withRetired.Snapshot!.Channels);
        Assert.Equal(beforeFilter.Snapshot.ETag, withRetired.Snapshot.ETag);

        // Upserting an active copy is picked up immediately by resolver and catalog filter caches.
        await store.UpsertActiveProviderCopyAsync("boxd", 201, "5001", 9001);
        var resolvedAfterUpsert = await resolver.ResolveFromSnapshotAsync("boxd", list, 201);
        Assert.Equal(ProviderChannelResolution.Copy(9001, "5001"), resolvedAfterUpsert);

        var afterUpsert = await filter.FilterAsync(user, catalogSnapshot);
        Assert.Single(afterUpsert.Snapshot!.Channels);
        Assert.NotEqual(beforeFilter.Snapshot.ETag, afterUpsert.Snapshot.ETag);

        // Retiring the active copy invalidates the cache immediately on the next call.
        Assert.True(await store.RetireProviderCopyAsync("boxd", 9001));
        Assert.False((await resolver.ResolveFromSnapshotAsync("boxd", list, 201)).IsAllowed);
        var afterRetire = await filter.FilterAsync(user, catalogSnapshot);
        Assert.Empty(afterRetire.Snapshot!.Channels);
        Assert.Equal(beforeFilter.Snapshot.ETag, afterRetire.Snapshot.ETag);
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

    private async Task<SqliteStore> CreateInitializedStoreAsync(TimeProvider clock)
    {
        var dataDir = Path.Combine(_tempDir, $"db-{Guid.NewGuid():N}");
        Directory.CreateDirectory(dataDir);
        var opts = Options.Create(new GatewayOptions { DataDir = dataDir });
        var keyProvider = new DataKeyProvider(opts);
        var protector = new SecretProtector(keyProvider);
        var store = new SqliteStore(Path.Combine(dataDir, "grainwave.db"), protector, clock);
        await store.InitializeAsync();
        return store;
    }

    private static async Task SeedUserAsync(
        SqliteStore store,
        string siloUserId,
        string username,
        string backendId,
        bool enabled,
        string? groupId = null)
    {
        await store.UpsertEnabledUserAsync(new UpsertEnabledUserCommand(
            siloUserId,
            username,
            backendId,
            StreamLimit: 2,
            DispatcharrUserId: 100,
            DispatcharrUsername: $"grainwave_{siloUserId}",
            ApiKey: "api-key",
            XcPassword: "xc-password",
            Actor: "admin",
            UpdateGroupId: groupId is not null,
            GroupId: groupId));

        if (!enabled)
        {
            await store.DisableUserAsync(new DisableUserCommand(siloUserId, username, backendId, 2, "admin"));
        }
    }

    private sealed class MutableClock(DateTimeOffset initial) : TimeProvider
    {
        private DateTimeOffset _now = initial;

        public override DateTimeOffset GetUtcNow() => _now;

        public void Advance(TimeSpan delta) => _now = _now.Add(delta);
    }

    private sealed class StubBackendRegistry(params DispatcharrBackendConfig[] backends) : IBackendRegistry
    {
        public IReadOnlyList<DispatcharrBackendConfig> GetAll() => backends;

        public DispatcharrBackendConfig? Find(string backendId) =>
            backends.FirstOrDefault(b => string.Equals(b.Id, backendId, StringComparison.Ordinal));
    }

    private sealed class StubStreamIndex(ChannelStreamIndexSnapshot snapshot) : IChannelStreamIndex
    {
        public event EventHandler<ChannelStreamIndexChangedEventArgs>? SnapshotChanged
        {
            add { }
            remove { }
        }

        public event EventHandler<ChannelStreamIndexRefreshCompletedEventArgs>? RefreshCompleted
        {
            add { }
            remove { }
        }

        public ChannelStreamIndexSnapshot? GetSnapshot(string backendId) => snapshot;

        public Task<ChannelStreamIndexSnapshot?> GetSnapshotAsync(string backendId, CancellationToken cancellationToken = default) =>
            Task.FromResult<ChannelStreamIndexSnapshot?>(snapshot);

        public Task<ChannelStreamIndexRefreshResult> RefreshBackendAsync(string backendId, CancellationToken cancellationToken = default) =>
            Task.FromResult(new ChannelStreamIndexRefreshResult(true, snapshot, null));
    }

    private sealed class StubDispatcharrClient : IDispatcharrClient
    {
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
}
