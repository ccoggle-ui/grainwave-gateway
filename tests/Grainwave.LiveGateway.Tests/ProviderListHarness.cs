// SPDX-License-Identifier: AGPL-3.0-or-later
using System.Collections.Concurrent;
using Dapper;
using Grainwave.LiveGateway.Backends;
using Grainwave.LiveGateway.Configuration;
using Grainwave.LiveGateway.Dvr;
using Grainwave.LiveGateway.Endpoints;
using Grainwave.LiveGateway.Providers;
using Grainwave.LiveGateway.Provisioning;
using Grainwave.LiveGateway.Storage;
using Grainwave.LiveGateway.Streams;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;

namespace Grainwave.LiveGateway.Tests;

/// <summary>
/// One gateway with a real store, locks and stream registry, against accounts that remember the
/// list they were last moved to. Shared by the user sync and list change tests.
/// </summary>
internal sealed class ProviderListHarness : IDisposable
{
    public static readonly DateTimeOffset StartUtc = new(2026, 12, 28, 12, 0, 0, TimeSpan.Zero);

    public static readonly ProviderList Bluefire = ProviderList.Create(["bluefire"]);
    public static readonly ProviderList Xtream = ProviderList.Create(["xtream"]);
    public static readonly ProviderList Primehub = ProviderList.Create(["primehub"]);

    private readonly string _dataDir;
    private readonly ServiceProvider _services;

    private ProviderListHarness(string dataDir, SqliteStore store, ManualClock clock)
    {
        _dataDir = dataDir;
        Store = store;
        Clock = clock;
        _services = new ServiceCollection().AddSingleton<IProviderListRecordingCheck>(Recordings).BuildServiceProvider();
        Service = CreateService();
        Reconciler = new ProviderRecordingReconcileService(
            new IdleStreamIndex(), CopySync, _services, Clock, NullLogger<ProviderRecordingReconcileService>.Instance);
        Coordinator = CreateCoordinator();
    }

    public SqliteStore Store { get; }
    public ManualClock Clock { get; }
    public FakeBackends Backends { get; } = new();
    public FakeAccounts Accounts { get; } = new();
    public FakeCopySync CopySync { get; } = new();
    public FakeRecordingCheck Recordings { get; } = new();
    public UserAdminLockProvider Locks { get; } = new();
    public ActiveStreamRegistry Streams { get; } = new(maxStreams: 100);
    public ProviderUserSyncService Service { get; private set; }
    public ProviderRecordingReconcileService Reconciler { get; }
    public ProviderListChangeCoordinator Coordinator { get; private set; }

    public static async Task<ProviderListHarness> CreateAsync()
    {
        var dataDir = Path.Combine(Path.GetTempPath(), $"grainwave-provider-list-tests-{Guid.NewGuid():N}");
        Directory.CreateDirectory(dataDir);
        var clock = new ManualClock(StartUtc);
        var protector = new SecretProtector(new DataKeyProvider(
            Options.Create(new GatewayOptions { DataDir = dataDir })));
        var store = new SqliteStore(Path.Combine(dataDir, "grainwave.db"), protector, clock);
        await store.InitializeAsync();
        return new ProviderListHarness(dataDir, store, clock);
    }

    /// <summary>A user as the admin API leaves them: enabled, with credentials, on the profile of <paramref name="list"/>.</summary>
    public async Task AddUserAsync(string id, ProviderList? list = null, string? groupId = null, string backendId = "main")
    {
        await Store.UpsertEnabledUserAsync(new UpsertEnabledUserCommand(
            id, $"name-{id}", backendId, 3, 100, $"grainwave_{id}", "api-key", "xc-password", "admin",
            UpdateGroupId: groupId is not null, GroupId: groupId));
        if (list is not null)
        {
            await Store.SetUserProviderListAsync(new SetUserProviderListCommand(id, list, "admin"));
        }

        var user = await UserAsync(id);
        await Store.SetSyncedProviderListAsync(id, backendId, user.EffectiveProviderList);
        Accounts.Lists[id] = user.EffectiveProviderList;
    }

    public async Task<string> AddGroupAsync(string name, ProviderList? list = null)
    {
        var group = await Store.CreateGroupAsync(new CreateStreamGroupCommand(name, 5, "admin"));
        if (list is not null)
        {
            await Store.SetGroupProviderListAsync(new SetGroupProviderListCommand(group.Id, list, "admin"));
        }

        return group.Id;
    }

    /// <summary>Changes a list in the database only, as if the gateway stopped right after the commit.</summary>
    public Task StoreListAsync(string id, ProviderList? list) =>
        Store.SetUserProviderListAsync(new SetUserProviderListCommand(id, list, "admin"));

    public async Task<StoredUserSummary> UserAsync(string id) =>
        await Store.FindUserAsync(id) ?? throw new InvalidOperationException($"No user {id}.");

    public async Task ExecuteAsync(string sql)
    {
        await using var connection = new SqliteConnection($"Data Source={Store.DatabasePath}");
        await connection.OpenAsync();
        await connection.ExecuteAsync(sql);
    }

    public Task StartAsync() => Service.StartAsync(CancellationToken.None);

    public async Task IdleAsync(string backendId = "main") =>
        await Service.WaitUntilIdleAsync(backendId).WaitAsync(TimeSpan.FromSeconds(20));

    public async Task TickAsync(TimeSpan by)
    {
        Clock.Advance(by);
        await IdleAsync();
    }

    public async Task RestartAsync()
    {
        await Service.StopAsync(CancellationToken.None);
        Service.Dispose();
        Service = CreateService();
        Coordinator = CreateCoordinator();
        await StartAsync();
        await IdleAsync();
    }

    public async Task AssertInSyncAsync()
    {
        foreach (var user in await Store.ListUsersAsync())
        {
            Assert.False(user.SyncPending);
            Assert.Equal(user.EffectiveProviderList, Accounts.Lists[user.SiloUserId]);
        }
    }

    public void Dispose()
    {
        Service.StopAsync(CancellationToken.None).GetAwaiter().GetResult();
        Service.Dispose();
        Reconciler.Dispose();
        Streams.Dispose();
        _services.Dispose();
        Store.Dispose();
        SqliteConnection.ClearAllPools();
        try
        {
            Directory.Delete(_dataDir, recursive: true);
        }
        catch (IOException)
        {
            // Best-effort temp cleanup on Windows.
        }
    }

    private ProviderUserSyncService CreateService() =>
        new(Backends, Store, Store, Store, Accounts, CopySync, Locks, Clock, NullLogger<ProviderUserSyncService>.Instance);

    private ProviderListChangeCoordinator CreateCoordinator() =>
        new(Store, Backends, Locks, CopySync, Service, Reconciler, Streams, _services);

    internal sealed class FakeBackends : IBackendRegistry
    {
        private static readonly DispatcharrBackendConfig[] All =
        [
            new("main", "Main", "http://127.0.0.1:19191", "unused.key", ChannelProfileId: 1, Providers:
            [
                new("xtream", "Xtream Live", [2]),
                new("bluefire", "BlueFire", [4]),
            ]),
            new("other", "Other", "http://127.0.0.1:19192", "unused.key", ChannelProfileId: 1, Providers:
            [
                new("xtream", "Xtream Live", [2]),
                new("primehub", "PrimeHub", [3]),
            ]),
            new("plain", "Plain", "http://127.0.0.1:19193", "unused.key", ChannelProfileId: 1),
        ];

        public IReadOnlyList<DispatcharrBackendConfig> GetAll() => All;

        public DispatcharrBackendConfig? Find(string backendId) => All.FirstOrDefault(b => b.Id == backendId);
    }

    /// <summary>The Dispatcharr accounts, and the provisioner in front of them.</summary>
    internal sealed class FakeAccounts : IDispatcharrProvisioner
    {
        public ConcurrentDictionary<string, ProviderList?> Lists { get; } = new();
        public ConcurrentQueue<DispatcharrEnsureUserRequest> Requests { get; } = new();
        public ConcurrentDictionary<string, bool> Failing { get; } = new();
        public Func<string, Task>? BeforePush { get; set; }
        public Action<string>? AfterPush { get; set; }
        public bool Down { get; set; }

        public int RequestsFor(string id) => Requests.Count(request => request.SiloUserId == id);

        public async Task<DispatcharrProvisionedAccount> EnsureUserAsync(
            DispatcharrEnsureUserRequest user,
            DispatcharrBackendConfig backend,
            CancellationToken cancellationToken = default)
        {
            Requests.Enqueue(user);
            if (Down || Failing.ContainsKey(user.SiloUserId))
            {
                throw new ProvisionerUnavailableException("synthetic failure", remoteWriteAttempted: false);
            }

            if (BeforePush is { } before)
            {
                await before(user.SiloUserId);
            }

            Lists[user.SiloUserId] = user.EffectiveProviderList;
            AfterPush?.Invoke(user.SiloUserId);
            return new DispatcharrProvisionedAccount(100, $"grainwave_{user.SiloUserId}", ApiKey: null, XcPassword: null);
        }

        public Task DisableUserAsync(
            DispatcharrDisableUserRequest user,
            DispatcharrBackendConfig backend,
            CancellationToken cancellationToken = default) => throw new NotSupportedException();
    }

    internal sealed class FakeCopySync : IProviderCopySync
    {
        public event EventHandler<ProviderListProfileChangedEventArgs>? ListProfileChanged;
        public event EventHandler<ProviderCopiesChangedEventArgs>? CopiesChanged { add { } remove { } }

        public ConcurrentQueue<string> Requested { get; } = new();

        public void RaiseProfileChanged(ProviderList list) =>
            ListProfileChanged?.Invoke(this, new ProviderListProfileChangedEventArgs("main", list, 7, 8));

        public void RequestSync(string backendId) => Requested.Enqueue(backendId);

        public ProviderCopySyncStatus? GetStatus(string backendId) => null;
    }

    internal sealed class FakeRecordingCheck : IProviderListRecordingCheck
    {
        public ConcurrentQueue<(string UserId, string BackendId, ProviderList? List)> Calls { get; } = new();
        public ConcurrentDictionary<string, ProviderListRecordingCheckResult> Results { get; } = new();

        public Task<ProviderListRecordingCheckResult> FindConflictingRecordingsForProviderListAsync(
            string siloUserId,
            string backendId,
            ProviderList? proposedEffectiveList,
            CancellationToken cancellationToken = default)
        {
            Calls.Enqueue((siloUserId, backendId, proposedEffectiveList));
            return Task.FromResult(Results.GetValueOrDefault(siloUserId, ProviderListRecordingCheckResult.Ok([])));
        }
    }

    private sealed class IdleStreamIndex : IChannelStreamIndex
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

        public ChannelStreamIndexSnapshot? GetSnapshot(string backendId) => null;

        public Task<ChannelStreamIndexSnapshot?> GetSnapshotAsync(string backendId, CancellationToken cancellationToken = default) =>
            Task.FromResult<ChannelStreamIndexSnapshot?>(null);

        public Task<ChannelStreamIndexRefreshResult> RefreshBackendAsync(string backendId, CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();
    }

    /// <summary>Time stands still until <see cref="Advance"/>, which fires the timers that became due.</summary>
    internal sealed class ManualClock(DateTimeOffset start) : TimeProvider
    {
        private readonly object _gate = new();
        private readonly List<ManualTimer> _timers = [];
        private DateTimeOffset _now = start;

        public int TimerCount
        {
            get
            {
                lock (_gate)
                {
                    return _timers.Count;
                }
            }
        }

        public override DateTimeOffset GetUtcNow()
        {
            lock (_gate)
            {
                return _now;
            }
        }

        public void Advance(TimeSpan by)
        {
            ManualTimer[] due;
            lock (_gate)
            {
                _now += by;
                due = [.. _timers.Where(timer => timer.DueAt <= _now)];
                foreach (var timer in due)
                {
                    timer.DueAt = timer.Period > TimeSpan.Zero ? _now + timer.Period : DateTimeOffset.MaxValue;
                }
            }

            foreach (var timer in due)
            {
                timer.Callback(timer.State);
            }
        }

        public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period)
        {
            lock (_gate)
            {
                var timer = new ManualTimer(this, callback, state, period) { DueAt = _now + dueTime };
                _timers.Add(timer);
                return timer;
            }
        }

        private sealed class ManualTimer(ManualClock owner, TimerCallback callback, object? state, TimeSpan period) : ITimer
        {
            public TimerCallback Callback => callback;
            public object? State => state;
            public TimeSpan Period => period;
            public DateTimeOffset DueAt { get; set; }

            public bool Change(TimeSpan dueTime, TimeSpan newPeriod) => throw new NotSupportedException();

            public void Dispose()
            {
                lock (owner._gate)
                {
                    owner._timers.Remove(this);
                }
            }

            public ValueTask DisposeAsync()
            {
                Dispose();
                return ValueTask.CompletedTask;
            }
        }
    }
}
