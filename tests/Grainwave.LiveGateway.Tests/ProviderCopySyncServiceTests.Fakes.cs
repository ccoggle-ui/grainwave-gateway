// SPDX-License-Identifier: AGPL-3.0-or-later
using System.Collections.Concurrent;
using System.Collections.Immutable;
using System.Net;
using Grainwave.LiveGateway.Backends;
using Grainwave.LiveGateway.Configuration;
using Grainwave.LiveGateway.Providers;
using Grainwave.LiveGateway.Provisioning;
using Grainwave.LiveGateway.Storage;
using Grainwave.LiveGateway.Streams;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;

namespace Grainwave.LiveGateway.Tests;

public sealed partial class ProviderCopySyncServiceTests
{
    /// <summary>One gateway with its own database, clock and Dispatcharr; the service can be restarted.</summary>
    private sealed class Harness : IDisposable
    {
        private readonly SqliteStore _sqlite;

        private Harness(SqliteStore sqlite, SyncClock clock, DispatcharrBackendConfig[] backends)
        {
            _sqlite = sqlite;
            Clock = clock;
            Backends = backends;
            Dispatcharr = new FakeDispatcharr(clock, Writes);
            Store = new RecordingStore(sqlite, Writes);
            Index = new FakeStreamIndex();
            Profiles = new ProviderProfileService(Dispatcharr, Index, Store, NullLogger<ProviderProfileService>.Instance);
            Service = CreateService();
        }

        public SyncClock Clock { get; }
        public DispatcharrBackendConfig[] Backends { get; }
        public WriteLog Writes { get; } = new();
        public FakeDispatcharr Dispatcharr { get; }
        public RecordingStore Store { get; }
        public FakeStreamIndex Index { get; }
        public ProviderProfileService Profiles { get; private set; }
        public ProviderCopySyncOptions Options { get; } = new();
        public ActiveStreamRegistry Streams { get; } = new(maxStreams: 10);
        public ListLogger Logs { get; } = new();
        public ProviderCopySyncService Service { get; private set; }

        public static async Task<Harness> CreateAsync(string tempDir, params DispatcharrBackendConfig[] backends)
        {
            var clock = new SyncClock(BaseUtc);
            var dataDir = Path.Combine(tempDir, Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(dataDir);
            var protector = new SecretProtector(new DataKeyProvider(
                Microsoft.Extensions.Options.Options.Create(new GatewayOptions { DataDir = dataDir })));
            var sqlite = new SqliteStore(Path.Combine(dataDir, "grainwave.db"), protector, clock);
            await sqlite.InitializeAsync();
            return new Harness(sqlite, clock, backends.Length == 0 ? [Backend] : backends);
        }

        public void Restart()
        {
            Profiles = new ProviderProfileService(Dispatcharr, Index, Store, NullLogger<ProviderProfileService>.Instance);
            Service = CreateService();
        }

        public async Task SetListAsync(string userId, params string[] providers)
        {
            if (await _sqlite.FindUserAsync(userId) is null)
            {
                await _sqlite.UpsertEnabledUserAsync(new UpsertEnabledUserCommand(
                    userId, $"user-{userId}", Backend.Id, 2, 100, $"grainwave_{userId}", "api-key", "xc-password", "admin"));
            }

            await _sqlite.SetUserProviderListAsync(new SetUserProviderListCommand(
                userId,
                providers.Length == 0 ? null : ProviderList.Create(providers),
                "admin"));
        }

        /// <summary>What a successful index refresh leaves behind.</summary>
        public void Refresh(bool stale = false) => Index.Set(Dispatcharr.ToSnapshot(stale));

        public async Task RefreshAndRunAsync()
        {
            Refresh();
            await Service.RunBackendAsync(Backend.Id);
        }

        /// <summary>Refreshes and runs every two minutes, as the index does while a list is in use.</summary>
        public async Task RunForAsync(TimeSpan duration)
        {
            for (var elapsed = TimeSpan.Zero; elapsed < duration; elapsed += TimeSpan.FromMinutes(2))
            {
                Clock.Advance(TimeSpan.FromMinutes(2));
                await RefreshAndRunAsync();
            }
        }

        public async Task<ProviderCopyRecord[]> RowsAsync() =>
            [.. await _sqlite.ListProviderCopiesAsync(Backend.Id)];

        public async Task<ProviderCopyRecord[]> ActiveRowsAsync() =>
            [.. await _sqlite.ListActiveProviderCopiesAsync(Backend.Id)];

        /// <summary>
        /// No user may be sent to a copy that is not exactly what its key says or that the
        /// profile of a list wanting it does not hold.
        /// </summary>
        public async Task AssertActiveCopiesArePlayableAsync()
        {
            var lists = await _sqlite.ListEffectiveProviderListsAsync(Backend.Id);
            foreach (var row in await ActiveRowsAsync())
            {
                Assert.Equal(row.StreamKey, ProviderStreamKey.Format(Dispatcharr.Channels[row.CopyChannelId].StreamIds));
                foreach (var list in lists)
                {
                    if (ProviderChannelResolver.GetWantedCopies(Backend.Providers, list, Index.GetSnapshot(Backend.Id))
                        .Any(w => w.SourceChannelId == row.SourceChannelId && w.StreamKey == row.StreamKey))
                    {
                        Assert.Contains(row.CopyChannelId, Dispatcharr.Profile(list).Channels);
                    }
                }
            }
        }

        /// <summary>Every wanted copy exists once, and each list's profile holds exactly what the resolver returns.</summary>
        public async Task AssertConvergedAsync()
        {
            await AssertActiveCopiesArePlayableAsync();
            var active = await ActiveRowsAsync();
            var snapshot = Index.GetSnapshot(Backend.Id);
            foreach (var list in await _sqlite.ListEffectiveProviderListsAsync(Backend.Id))
            {
                var wanted = ProviderChannelResolver.GetWantedCopies(Backend.Providers, list, snapshot);
                Assert.All(wanted, w => Assert.Single(
                    active,
                    row => row.SourceChannelId == w.SourceChannelId && row.StreamKey == w.StreamKey));
                Assert.Equal(
                    ProviderChannelResolver.GetAllowedUpstreamChannelIds(
                        Backend.Providers, list, snapshot, ProviderCopyIndex.Create(active)).Order(),
                    Dispatcharr.Profile(list).Channels.Order());
            }

            // Every copy channel is tracked.
            Assert.Equal(
                Dispatcharr.CopyChannels.Select(c => c.Id).Order(),
                (await RowsAsync()).Select(r => r.CopyChannelId).Order());
        }

        public void Dispose()
        {
            Service.Dispose();
            _sqlite.Dispose();
        }

        private ProviderCopySyncService CreateService() =>
            new(
                new StubBackendRegistry(Backends),
                Index,
                Dispatcharr,
                Store,
                Profiles,
                Microsoft.Extensions.Options.Options.Create(Options),
                Clock,
                Logs,
                Streams);
    }

    /// <summary>
    /// Counts remote and local writes together. Once armed, the process "dies" right after the
    /// given write: it has happened, but nothing else does.
    /// </summary>
    private sealed class WriteLog
    {
        private int _remaining;
        private CancellationTokenSource? _crash;

        public void Arm(int crashAfter, CancellationTokenSource crash) => (_remaining, _crash) = (crashAfter, crash);

        public void Disarm() => _crash = null;

        public void Written()
        {
            if (_crash is { } crash && --_remaining == 0)
            {
                crash.Cancel();
                crash.Token.ThrowIfCancellationRequested();
            }
        }
    }

    private sealed class RecordingStore(SqliteStore inner, WriteLog writes) : IProviderCopyStore
    {
        /// <summary>Runs before a copy becomes active.</summary>
        public Func<int, Task>? OnActivating { get; set; }

        public async Task<ProviderCopyRecord> UpsertActiveProviderCopyAsync(string backendId, int sourceChannelId, string streamKey, int copyChannelId, CancellationToken cancellationToken = default)
        {
            if (OnActivating is { } hook)
            {
                await hook(copyChannelId);
            }

            var row = await inner.UpsertActiveProviderCopyAsync(backendId, sourceChannelId, streamKey, copyChannelId, cancellationToken);
            writes.Written();
            return row;
        }

        public async Task<InsertRetiredProviderCopyResult> InsertRetiredProviderCopyAsync(string backendId, int sourceChannelId, string streamKey, int copyChannelId, CancellationToken cancellationToken = default)
        {
            var result = await inner.InsertRetiredProviderCopyAsync(backendId, sourceChannelId, streamKey, copyChannelId, cancellationToken);
            writes.Written();
            return result;
        }

        public async Task<bool> RetireProviderCopyAsync(string backendId, int copyChannelId, CancellationToken cancellationToken = default)
        {
            var result = await inner.RetireProviderCopyAsync(backendId, copyChannelId, cancellationToken);
            writes.Written();
            return result;
        }

        public async Task<bool> RekeyRetiredProviderCopyAsync(string backendId, int copyChannelId, string newStreamKey, CancellationToken cancellationToken = default)
        {
            var result = await inner.RekeyRetiredProviderCopyAsync(backendId, copyChannelId, newStreamKey, cancellationToken);
            writes.Written();
            return result;
        }

        public async Task<bool> DeleteProviderCopyAsync(string backendId, int copyChannelId, CancellationToken cancellationToken = default)
        {
            var result = await inner.DeleteProviderCopyAsync(backendId, copyChannelId, cancellationToken);
            writes.Written();
            return result;
        }

        public Task<IReadOnlyList<ProviderCopyRecord>> ListActiveProviderCopiesAsync(string backendId, CancellationToken cancellationToken = default) =>
            inner.ListActiveProviderCopiesAsync(backendId, cancellationToken);

        public Task<IReadOnlyList<ProviderCopyRecord>> ListProviderCopiesAsync(string backendId, CancellationToken cancellationToken = default) =>
            backendId == "broken"
                ? throw new InvalidOperationException("synthetic store failure")
                : inner.ListProviderCopiesAsync(backendId, cancellationToken);

        public Task<IReadOnlyList<ProviderList>> ListEffectiveProviderListsAsync(string backendId, CancellationToken cancellationToken = default) =>
            inner.ListEffectiveProviderListsAsync(backendId, cancellationToken);

        public Task<bool> HasEnabledUserWithProviderListAsync(string backendId, CancellationToken cancellationToken = default) =>
            inner.HasEnabledUserWithProviderListAsync(backendId, cancellationToken);
    }

    private sealed record FakeChannel(int Id, string Name, int? GroupId, bool Hidden, int[] StreamIds, int? LogoId = null, int? StreamProfileId = null);

    private sealed record FakeSource(double Number, (int StreamId, int AccountId)[] Streams);

    private sealed record FakeProfile(string Name, HashSet<int> Channels);

    /// <summary>
    /// Dispatcharr's behaviour as far as the sync can see it: unknown streams are a 400, unknown
    /// channels make a bulk update report them, and deleting a channel takes its profile
    /// memberships and recordings with it.
    /// </summary>
    private sealed class FakeDispatcharr(SyncClock clock, WriteLog writes) : IDispatcharrClient
    {
        private int _nextId = 9001;

        public Dictionary<int, FakeSource> Sources { get; } = [];
        public Dictionary<int, FakeChannel> Channels { get; } = [];
        public Dictionary<int, string> Groups { get; } = new() { [1] = "Sports" };
        public Dictionary<int, FakeProfile> Profiles { get; } = new() { [1] = new("MainGuide", [101, 102]) };
        public List<DispatcharrRecording> Recordings { get; } = [];
        public HashSet<int> DeletedStreams { get; } = [];

        public int Calls { get; private set; }
        public int HiddenReads { get; private set; }
        public int RecordingReads { get; private set; }
        public List<DateTimeOffset> CreateTimes { get; } = [];
        public List<int> CreatedForSource { get; } = [];
        public List<int> DeletedChannels { get; } = [];
        public HashSet<int> ChangedProfiles { get; } = [];

        public Func<DispatcharrCreateHiddenChannelRequest, Task>? OnCreate { get; set; }
        public Func<DispatcharrHiddenChannel, DispatcharrHiddenChannel>? ChangeCreated { get; set; }
        public Action? OnListProfiles { get; set; }
        public Action<int>? OnUpdateProfile { get; set; }
        public Exception? RecordingsFailure { get; set; }
        public Exception? HiddenFailure { get; set; }

        /// <summary>Hidden channels that the list of hidden channels leaves out.</summary>
        public HashSet<int> MissingFromHiddenList { get; } = [];

        public IReadOnlyList<FakeChannel> CopyChannels =>
            Channels.Values.Where(c => c.Name.Contains(" [gw ", StringComparison.Ordinal)).ToArray();

        public FakeProfile Profile(ProviderList list) =>
            Profiles.Values.Single(p => p.Name == ProviderProfileService.FormatProfileName(list));

        public ChannelStreamIndexSnapshot ToSnapshot(bool stale = false) =>
            ChannelStreamIndexSnapshot.Create(
                Backend.Id,
                version: 1,
                clock.GetUtcNow(),
                Sources.ToDictionary(
                    source => source.Key,
                    source => new ChannelStreamsEntry(
                        source.Key,
                        source.Value.Number,
                        source.Value.Streams.Select(s => new ChannelStreamRef(s.StreamId, s.AccountId)).ToImmutableArray())),
                stale);

        public void AddSource(int id, double number, params (int StreamId, int AccountId)[] streams)
        {
            Sources[id] = new FakeSource(number, streams);
            Channels[id] = new FakeChannel(id, $"Channel {id}", 1, Hidden: false, [.. streams.Select(s => s.StreamId)], LogoId: id * 10, StreamProfileId: 6);
        }

        public int AddChannel(string name, int? groupId, bool hidden, params int[] streamIds)
        {
            var id = _nextId++;
            Channels[id] = new FakeChannel(id, name, groupId, hidden, streamIds);
            return id;
        }

        public void RecordOn(int channelId, string status = "completed") =>
            Recordings.Add(new DispatcharrRecording(
                Recordings.Count + 1, channelId, BaseUtc, BaseUtc.AddHours(1), null, status, null, null, null, true, false));

        public Task<IReadOnlyList<DispatcharrHiddenChannel>> ListHiddenChannelsAsync(DispatcharrBackendConfig backend, CancellationToken cancellationToken = default)
        {
            Calls++;
            HiddenReads++;
            return HiddenFailure is { } failure
                ? Task.FromException<IReadOnlyList<DispatcharrHiddenChannel>>(failure)
                : Task.FromResult<IReadOnlyList<DispatcharrHiddenChannel>>(
                    [.. Channels.Values.Where(c => c.Hidden && !MissingFromHiddenList.Contains(c.Id)).Select(ToHidden)]);
        }

        public Task<DispatcharrChannelDetails?> GetChannelDetailsAsync(DispatcharrBackendConfig backend, int channelId, CancellationToken cancellationToken = default)
        {
            Calls++;
            return Task.FromResult(Channels.TryGetValue(channelId, out var c)
                ? new DispatcharrChannelDetails(c.Id, c.Name, c.LogoId, c.StreamProfileId, c.StreamIds, c.Hidden)
                : null);
        }

        public Task<DispatcharrChannelStreams?> GetChannelWithStreamsAsync(DispatcharrBackendConfig backend, int channelId, CancellationToken cancellationToken = default)
        {
            Calls++;
            var accounts = Sources.Values.SelectMany(source => source.Streams).ToDictionary(s => s.StreamId, s => s.AccountId);
            return Task.FromResult(Channels.TryGetValue(channelId, out var c)
                ? new DispatcharrChannelStreams(
                    c.Id,
                    Sources.GetValueOrDefault(c.Id)?.Number,
                    [.. c.StreamIds.Select(id => new DispatcharrChannelStream(id, accounts[id]))])
                : null);
        }

        public async Task<DispatcharrHiddenChannel> CreateHiddenChannelAsync(DispatcharrBackendConfig backend, DispatcharrCreateHiddenChannelRequest request, CancellationToken cancellationToken = default)
        {
            Calls++;
            CreateTimes.Add(clock.GetUtcNow());
            Assert.True(ProviderCopyChannelName.TryParseSourceChannelId(request.Name, out var sourceId));
            CreatedForSource.Add(sourceId);
            if (OnCreate is { } hook)
            {
                await hook(request);
            }

            if (request.StreamIds.Any(DeletedStreams.Contains))
            {
                throw new DispatcharrClientException("rejected", HttpStatusCode.BadRequest);
            }

            Assert.Contains(request.ChannelGroupId, Groups);
            var id = _nextId++;
            Channels[id] = new FakeChannel(id, request.Name, request.ChannelGroupId, Hidden: true, [.. request.StreamIds], request.LogoId, request.StreamProfileId);
            writes.Written();
            var created = ToHidden(Channels[id]);
            return ChangeCreated?.Invoke(created) ?? created;
        }

        public Task<bool> DeleteChannelAsync(DispatcharrBackendConfig backend, int channelId, CancellationToken cancellationToken = default)
        {
            Calls++;
            var existed = Channels.Remove(channelId);
            DeletedChannels.Add(channelId);
            Recordings.RemoveAll(r => r.ChannelId == channelId);
            foreach (var profile in Profiles.Values)
            {
                profile.Channels.Remove(channelId);
            }

            writes.Written();
            return Task.FromResult(existed);
        }

        public Task<IReadOnlyList<DispatcharrCategory>> GetCategoriesAsync(DispatcharrBackendConfig backend, CancellationToken cancellationToken = default)
        {
            Calls++;
            return Task.FromResult<IReadOnlyList<DispatcharrCategory>>(
                [.. Groups.Select(g => new DispatcharrCategory(g.Key, g.Value, 0))]);
        }

        public Task<DispatcharrCategory> CreateChannelGroupAsync(DispatcharrBackendConfig backend, string name, CancellationToken cancellationToken = default)
        {
            Calls++;
            Assert.DoesNotContain(name, Groups.Values);
            var id = Groups.Keys.Max() + 1;
            Groups[id] = name;
            writes.Written();
            return Task.FromResult(new DispatcharrCategory(id, name, 0));
        }

        public Task<IReadOnlyList<DispatcharrChannelProfile>> ListChannelProfilesAsync(DispatcharrBackendConfig backend, CancellationToken cancellationToken = default)
        {
            Calls++;
            OnListProfiles?.Invoke();
            return Task.FromResult<IReadOnlyList<DispatcharrChannelProfile>>(
                [.. Profiles.Select(p => new DispatcharrChannelProfile(p.Key, p.Value.Name, [.. p.Value.Channels]))]);
        }

        public Task<DispatcharrChannelProfile> CreateEmptyChannelProfileAsync(DispatcharrBackendConfig backend, string name, CancellationToken cancellationToken = default)
        {
            Calls++;
            var id = _nextId++;
            Profiles[id] = new FakeProfile(name, []);
            writes.Written();
            return Task.FromResult(new DispatcharrChannelProfile(id, name, []));
        }

        public Task<bool> DeleteChannelProfileAsync(DispatcharrBackendConfig backend, int profileId, CancellationToken cancellationToken = default) =>
            throw new InvalidOperationException("Profiles must never be deleted.");

        public Task<DispatcharrProfileMembershipUpdateResult> UpdateChannelProfileMembershipAsync(DispatcharrBackendConfig backend, int profileId, IReadOnlyList<int> enableIds, IReadOnlyList<int> disableIds, CancellationToken cancellationToken = default)
        {
            Calls++;
            OnUpdateProfile?.Invoke(profileId);
            var unknown = enableIds.Concat(disableIds).Where(id => !Channels.ContainsKey(id)).ToArray();
            if (unknown.Length > 0)
            {
                return Task.FromResult(DispatcharrProfileMembershipUpdateResult.WithInvalidChannels(unknown));
            }

            ChangedProfiles.Add(profileId);
            Profiles[profileId].Channels.UnionWith(enableIds);
            Profiles[profileId].Channels.ExceptWith(disableIds);
            writes.Written();
            return Task.FromResult(DispatcharrProfileMembershipUpdateResult.Success);
        }

        public Task<IReadOnlyList<DispatcharrRecording>> ListRecordingsAsync(DispatcharrBackendConfig backend, CancellationToken cancellationToken = default)
        {
            Calls++;
            RecordingReads++;
            return RecordingsFailure is { } failure
                ? Task.FromException<IReadOnlyList<DispatcharrRecording>>(failure)
                : Task.FromResult<IReadOnlyList<DispatcharrRecording>>([.. Recordings]);
        }

        public Task<DispatcharrRecording?> GetRecordingAsync(DispatcharrBackendConfig backend, int recordingId, CancellationToken cancellationToken = default) =>
            Task.FromResult(Recordings.Find(r => r.Id == recordingId));

        public Task<DispatcharrRecording> UpdateRecordingChannelAsync(DispatcharrBackendConfig backend, int recordingId, int channelId, DateTimeOffset startTime, DateTimeOffset endTime, CancellationToken cancellationToken = default)
        {
            Assert.Contains(channelId, Channels);
            var index = Recordings.FindIndex(r => r.Id == recordingId);
            return Task.FromResult(Recordings[index] = Recordings[index] with { ChannelId = channelId, StartTime = startTime, EndTime = endTime });
        }

        private static DispatcharrHiddenChannel ToHidden(FakeChannel c) =>
            new(c.Id, c.Name, c.GroupId, c.Hidden, c.StreamIds);

        public Task<DispatcharrUser?> GetUserByUsernameAsync(DispatcharrBackendConfig backend, string username, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task<DispatcharrUser?> GetUserByIdAsync(DispatcharrBackendConfig backend, int userId, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task<DispatcharrUser> CreateUserAsync(DispatcharrBackendConfig backend, DispatcharrCreateUserRequest request, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task<DispatcharrUser> UpdateUserAsync(DispatcharrBackendConfig backend, int userId, DispatcharrUpdateUserRequest request, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task<string> GenerateApiKeyAsync(DispatcharrBackendConfig backend, int userId, string? fallbackUsername = null, string? fallbackPassword = null, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task RevokeApiKeyAsync(DispatcharrBackendConfig backend, int userId, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task<IReadOnlyList<DispatcharrChannel>> GetChannelsAsync(DispatcharrBackendConfig backend, int profileId, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task<DispatcharrGridResult> GetGridAsync(DispatcharrBackendConfig backend, DateTimeOffset start, DateTimeOffset end, int profileId, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task<IReadOnlyList<DispatcharrCurrentProgram>> GetCurrentProgramsAsync(DispatcharrBackendConfig backend, IReadOnlyList<string>? channelUuids = null, IReadOnlyList<int>? epgDataIds = null, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task<DispatcharrLogoResult?> GetLogoAsync(DispatcharrBackendConfig backend, int logoId, CancellationToken cancellationToken = default) => throw new NotSupportedException();
    }

    private sealed class FakeStreamIndex : IChannelStreamIndex
    {
        private ChannelStreamIndexSnapshot? _snapshot;

        public event EventHandler<ChannelStreamIndexChangedEventArgs>? SnapshotChanged { add { } remove { } }
        public event EventHandler<ChannelStreamIndexRefreshCompletedEventArgs>? RefreshCompleted;

        public void Set(ChannelStreamIndexSnapshot? snapshot) => _snapshot = snapshot;

        public void RaiseRefreshCompleted(bool succeeded) =>
            RefreshCompleted?.Invoke(this, new(Backend.Id, succeeded, 1, BaseUtc));

        public ChannelStreamIndexSnapshot? GetSnapshot(string backendId) =>
            backendId == Backend.Id ? _snapshot : null;

        public Task<ChannelStreamIndexSnapshot?> GetSnapshotAsync(string backendId, CancellationToken cancellationToken = default) =>
            Task.FromResult(GetSnapshot(backendId));

        public Task<ChannelStreamIndexRefreshResult> RefreshBackendAsync(string backendId, CancellationToken cancellationToken = default) =>
            Task.FromResult(new ChannelStreamIndexRefreshResult(false, GetSnapshot(backendId), "not available"));
    }

    private sealed class StubBackendRegistry(DispatcharrBackendConfig[] backends) : IBackendRegistry
    {
        public IReadOnlyList<DispatcharrBackendConfig> GetAll() => backends;

        public DispatcharrBackendConfig? Find(string backendId) =>
            backends.FirstOrDefault(b => string.Equals(b.Id, backendId, StringComparison.Ordinal));
    }

    /// <summary>
    /// A clock that waits for nobody: a one-shot timer of up to a second (the pacing delay) moves
    /// it forward and fires at once. Longer and periodic timers fire on <see cref="Advance"/>.
    /// </summary>
    private sealed class SyncClock(DateTimeOffset start) : TimeProvider
    {
        private readonly object _gate = new();
        private readonly List<SyncTimer> _timers = [];
        private DateTimeOffset _now = start;

        public override DateTimeOffset GetUtcNow()
        {
            lock (_gate)
            {
                return _now;
            }
        }

        public void Advance(TimeSpan by)
        {
            SyncTimer[] due;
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
                var timer = new SyncTimer(this, callback, state, period);
                if (period == Timeout.InfiniteTimeSpan && dueTime >= TimeSpan.Zero && dueTime <= TimeSpan.FromSeconds(1))
                {
                    _now += dueTime;
                    ThreadPool.QueueUserWorkItem(_ => callback(state));
                }
                else
                {
                    timer.DueAt = _now + dueTime;
                    _timers.Add(timer);
                }

                return timer;
            }
        }

        private sealed class SyncTimer(SyncClock owner, TimerCallback callback, object? state, TimeSpan period) : ITimer
        {
            public TimerCallback Callback => callback;
            public object? State => state;
            public TimeSpan Period => period;
            public DateTimeOffset DueAt { get; set; } = DateTimeOffset.MaxValue;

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

    private sealed class ListLogger : ILogger<ProviderCopySyncService>
    {
        public ConcurrentQueue<string> Entries { get; } = new();
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter) =>
            Entries.Enqueue($"{logLevel}: {formatter(state, exception)}");
    }
}
