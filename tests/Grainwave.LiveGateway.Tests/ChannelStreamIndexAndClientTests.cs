// SPDX-License-Identifier: AGPL-3.0-or-later
using System.Collections.Concurrent;
using System.Net;
using System.Text;
using Dapper;
using Grainwave.LiveGateway.Backends;
using Grainwave.LiveGateway.Configuration;
using Grainwave.LiveGateway.Providers;
using Grainwave.LiveGateway.Provisioning;
using Grainwave.LiveGateway.Storage;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;

namespace Grainwave.LiveGateway.Tests;

/// <summary>
/// Step 2 Dispatcharr stream client parsing and secret redaction, SQLite provider copy and
/// active-list queries, ChannelStreamIndex refresh/idle/stale/expiry lifecycle, and DI wiring.
/// </summary>
public sealed class ChannelStreamIndexAndClientTests : IDisposable
{
    private const string AdminApiKey = "synthetic-provider-test-admin-key";
    private const string SecretStreamUrl = "http://iptvuser:s3cr3tpass@provider.example:8080/live/iptvuser/s3cr3tpass/98765.ts";
    private static readonly DateTimeOffset BaseUtc = new(2026, 12, 28, 12, 0, 0, TimeSpan.Zero);

    private static readonly IReadOnlyList<DispatcharrProviderConfig> BoxdProviders =
    [
        new("xtream", "Xtream Live", [2]),
        new("primehub-backup", "PrimeHub Backup", [3]),
        new("bluefire", "BlueFire", [4]),
    ];

    private readonly string _tempDir;
    private readonly string _adminKeyFile;
    private readonly DispatcharrBackendConfig _boxdBackend;
    private readonly DispatcharrBackendConfig _noProvidersBackend;

    public ChannelStreamIndexAndClientTests()
    {
        _tempDir = Path.Combine(
            Path.GetTempPath(),
            $"grainwave-provider-index-tests-{Guid.NewGuid():N}");
        Directory.CreateDirectory(_tempDir);

        _adminKeyFile = Path.Combine(_tempDir, "admin.key");
        File.WriteAllText(_adminKeyFile, AdminApiKey + "\n");

        _boxdBackend = new DispatcharrBackendConfig(
            "boxd",
            "Box D",
            "http://127.0.0.1:19191",
            _adminKeyFile,
            ChannelProfileId: 1,
            Providers: BoxdProviders);

        _noProvidersBackend = new DispatcharrBackendConfig(
            "pinkjelly",
            "PinkJelly",
            "http://127.0.0.1:19192",
            _adminKeyFile,
            ChannelProfileId: 1,
            Providers: null);
    }

    [Fact]
    public async Task DispatcharrClient_GetChannelsWithStreams_ParsesPlainArrayAndPaginatedOrder()
    {
        var handler = new StubHttpHandler();
        handler.Enqueue(
            HttpStatusCode.OK,
            $$"""
            [
              {
                "id": 201,
                "channel_number": 206.0,
                "effective_channel_number": 206.5,
                "name": "ESPN",
                "streams": [
                  {"id": 5001, "m3u_account": 4, "url": "{{SecretStreamUrl}}"},
                  {"id": 5002, "m3u_account": null, "url": "{{SecretStreamUrl}}"},
                  {"id": 5003, "m3u_account": 2, "url": "{{SecretStreamUrl}}"}
                ]
              },
              {
                "id": 202,
                "channel_number": 7001,
                "streams": []
              }
            ]
            """);

        var (client, _) = CreateClient(handler);
        var channels = await client.GetChannelsWithStreamsAsync(_boxdBackend, profileId: 1);

        Assert.Equal(2, channels.Count);
        Assert.Equal(201, channels[0].Id);
        Assert.Equal(206.5, channels[0].EffectiveChannelNumber);
        Assert.Equal(
            [
                new DispatcharrChannelStream(5001, 4),
                new DispatcharrChannelStream(5002, null),
                new DispatcharrChannelStream(5003, 2),
            ],
            channels[0].Streams);

        Assert.Equal(202, channels[1].Id);
        Assert.Equal(7001.0, channels[1].EffectiveChannelNumber);
        Assert.Empty(channels[1].Streams);

        var req = Assert.Single(handler.Requests);
        Assert.Equal(HttpMethod.Get, req.Method);
        Assert.Equal("/api/channels/channels/?channel_profile_id=1&include_streams=true", req.PathAndQuery);
        Assert.Equal(AdminApiKey, req.ApiKeyHeader);
    }

    [Fact]
    public async Task DispatcharrClient_GetChannelWithStreams_ParsesChannelAndReturnsNullOn404()
    {
        var handler = new StubHttpHandler();
        handler.Enqueue(
            HttpStatusCode.OK,
            $$"""
            {
              "id": 42,
              "channel_number": 10.0,
              "streams": [
                {"id": 901, "m3u_account": 3, "url": "{{SecretStreamUrl}}"},
                {"id": 902, "m3u_account": 2, "url": "{{SecretStreamUrl}}"}
              ]
            }
            """);
        handler.Enqueue(HttpStatusCode.NotFound, """{"detail":"Not found."}""");

        var (client, _) = CreateClient(handler);

        var channel = await client.GetChannelWithStreamsAsync(_boxdBackend, 42);
        Assert.NotNull(channel);
        Assert.Equal(42, channel.Id);
        Assert.Equal(10.0, channel.EffectiveChannelNumber);
        Assert.Equal(
            [
                new DispatcharrChannelStream(901, 3),
                new DispatcharrChannelStream(902, 2),
            ],
            channel.Streams);

        var missing = await client.GetChannelWithStreamsAsync(_boxdBackend, 404);
        Assert.Null(missing);

        Assert.Equal("/api/channels/channels/42/?include_streams=true", handler.Requests[0].PathAndQuery);
        Assert.Equal("/api/channels/channels/404/?include_streams=true", handler.Requests[1].PathAndQuery);
    }

    [Theory]
    [InlineData("integer streams", """{"id":42,"channel_number":10,"streams":[101,102],"url":"http://iptvuser:s3cr3tpass@provider.example:8080/live/iptvuser/s3cr3tpass/98765.ts"}""")]
    [InlineData("missing streams property", """{"id":42,"channel_number":10,"url":"http://iptvuser:s3cr3tpass@provider.example:8080/live/iptvuser/s3cr3tpass/98765.ts"}""")]
    [InlineData("null streams property", """{"id":42,"channel_number":10,"streams":null,"url":"http://iptvuser:s3cr3tpass@provider.example:8080/live/iptvuser/s3cr3tpass/98765.ts"}""")]
    [InlineData("null stream element", """{"id":42,"streams":[null],"url":"http://iptvuser:s3cr3tpass@provider.example:8080/live/iptvuser/s3cr3tpass/98765.ts"}""")]
    [InlineData("stream missing id", """{"id":42,"streams":[{"m3u_account":2,"url":"http://iptvuser:s3cr3tpass@provider.example:8080/live/iptvuser/s3cr3tpass/98765.ts"}]}""")]
    [InlineData("wrong channel id", """{"id":99,"streams":[{"id":1,"m3u_account":2,"url":"http://iptvuser:s3cr3tpass@provider.example:8080/live/iptvuser/s3cr3tpass/98765.ts"}]}""")]
    [InlineData("malformed json containing url", """{"id":42,"streams":[{"id":"http://iptvuser:s3cr3tpass@provider.example:8080/live/iptvuser/s3cr3tpass/98765.ts"}]}""")]
    [InlineData("truncated json near url", """{"id":42,"streams":[{"id":1,"url":"http://iptvuser:s3cr3tpass@provider.example:8080/live/iptvuser/s3cr3tpass/98765.ts""")]
    public async Task DispatcharrClient_GetChannelWithStreams_RejectsBadStreamPayloadsWithoutLeakingUrls(
        string scenario,
        string payload)
    {
        var handler = new StubHttpHandler();
        handler.Enqueue(HttpStatusCode.OK, payload);

        var (client, logs) = CreateClient(handler);

        var ex = await Assert.ThrowsAsync<DispatcharrClientException>(() =>
            client.GetChannelWithStreamsAsync(_boxdBackend, 42));

        AssertNoSecretLeaked(scenario, ex, logs);
    }

    [Theory]
    [InlineData("profile HTTP 500 with url in body", HttpStatusCode.InternalServerError, """{"error":"failed fetching http://iptvuser:s3cr3tpass@provider.example:8080/live/iptvuser/s3cr3tpass/98765.ts"}""")]
    [InlineData("profile integer streams", HttpStatusCode.OK, """[{"id":1,"streams":[10,20],"url":"http://iptvuser:s3cr3tpass@provider.example:8080/live/iptvuser/s3cr3tpass/98765.ts"}]""")]
    [InlineData("profile malformed json with url", HttpStatusCode.OK, """[{"id":1,"streams":[{"id":"http://iptvuser:s3cr3tpass@provider.example:8080/live/iptvuser/s3cr3tpass/98765.ts"}]}]""")]
    public async Task DispatcharrClient_GetChannelsWithStreams_NeverLeaksUrlsInExceptionOrLogs(
        string scenario,
        HttpStatusCode statusCode,
        string payload)
    {
        var handler = new StubHttpHandler();
        handler.Enqueue(statusCode, payload);

        var (client, logs) = CreateClient(handler);

        var ex = await Assert.ThrowsAsync<DispatcharrClientException>(() =>
            client.GetChannelsWithStreamsAsync(_boxdBackend, profileId: 1));

        AssertNoSecretLeaked(scenario, ex, logs);
    }

    [Fact]
    public async Task DispatcharrClient_GetChannelWithStreams_Http500NeverLeaksUrlInExceptionOrLogs()
    {
        var handler = new StubHttpHandler();
        handler.Enqueue(
            HttpStatusCode.InternalServerError,
            $$"""{"detail":"upstream error for {{SecretStreamUrl}}"}""");

        var (client, logs) = CreateClient(handler);

        var ex = await Assert.ThrowsAsync<DispatcharrClientException>(() =>
            client.GetChannelWithStreamsAsync(_boxdBackend, 42));

        Assert.Equal(HttpStatusCode.InternalServerError, ex.StatusCode);
        AssertNoSecretLeaked("single-channel 500", ex, logs);
    }

    [Fact]
    public async Task ChannelStreamIndex_MakesNoDispatcharrCallsWhenNoEnabledListsAreInUse()
    {
        var clock = new TestTimeProvider(BaseUtc);
        using var store = await CreateInitializedStoreAsync(clock);
        var fakeClient = new FakeStreamsDispatcharrClient();

        // Enabled user without any provider list on boxd.
        await SeedUserAsync(store, "u1", "alice", "boxd", enabled: true);

        // Disabled user WITH a provider list on boxd (must not trigger Dispatcharr calls).
        await SeedUserAsync(store, "u2", "bob", "boxd", enabled: true);
        await store.SetUserProviderListAsync(new SetUserProviderListCommand(
            "u2",
            ProviderList.Create(["xtream"]),
            "admin"));
        await store.DisableUserAsync(new DisableUserCommand("u2", "bob", "boxd", 1, "admin"));

        await using var index = new ChannelStreamIndex(
            new FileBackendRegistry([_boxdBackend, _noProvidersBackend]),
            fakeClient,
            store,
            Options.Create(new ChannelStreamIndexOptions
            {
                RefreshInterval = TimeSpan.FromMinutes(2),
                MaxSnapshotAge = TimeSpan.FromMinutes(10),
                StartupWaitTimeout = TimeSpan.FromSeconds(1),
            }),
            clock,
            NullLogger<ChannelStreamIndex>.Instance);

        await index.StartAsync(CancellationToken.None);
        Assert.Equal(0, fakeClient.ProfileCalls);
        Assert.Null(index.GetSnapshot("boxd"));
        Assert.Null(index.GetSnapshot("pinkjelly"));

        // Advance several 2-minute intervals: still zero Dispatcharr calls.
        clock.Advance(TimeSpan.FromMinutes(2));
        await Task.Delay(50);
        clock.Advance(TimeSpan.FromMinutes(2));
        await Task.Delay(50);
        Assert.Equal(0, fakeClient.ProfileCalls);

        // Now give u1 a group with a provider list: next 2-minute tick fetches streams.
        var group = await store.CreateGroupAsync(new CreateStreamGroupCommand("Limited", 2, "admin"));
        await store.SetGroupProviderListAsync(new SetGroupProviderListCommand(
            group.Id,
            ProviderList.Create(["bluefire", "xtream"]),
            "admin"));
        await store.SetUserGroupAsync(new SetUserGroupCommand("u1", group.Id, "admin"));

        fakeClient.NextProfileChannels =
        [
            new DispatcharrChannelStreams(10, 100, [new DispatcharrChannelStream(101, 4)]),
        ];

        var firstFetchDone = fakeClient.WaitForNextProfileCallAsync();
        clock.Advance(TimeSpan.FromMinutes(2));
        await firstFetchDone.WaitAsync(TimeSpan.FromSeconds(5));

        var snapshot = await WaitForConditionAsync(() => index.GetSnapshot("boxd") is not null, () => index.GetSnapshot("boxd"));
        Assert.NotNull(snapshot);
        Assert.Equal(1, fakeClient.ProfileCalls);
        Assert.Equal(1, snapshot.Version);

        // Clearing the list stops periodic Dispatcharr calls again.
        await store.SetGroupProviderListAsync(new SetGroupProviderListCommand(group.Id, null, "admin"));
        clock.Advance(TimeSpan.FromMinutes(2));
        await Task.Delay(50);
        Assert.Equal(1, fakeClient.ProfileCalls);

        await index.StopAsync(CancellationToken.None);
    }

    [Fact]
    public async Task ChannelStreamIndex_FailureKeepsStaleSnapshotUpTo10Minutes_ThenDeniesLimitedWhileNullListWorks()
    {
        var clock = new TestTimeProvider(BaseUtc);
        using var store = await CreateInitializedStoreAsync(clock);
        await SeedUserAsync(store, "u1", "alice", "boxd", enabled: true);
        await store.SetUserProviderListAsync(new SetUserProviderListCommand(
            "u1",
            ProviderList.Create(["xtream"]),
            "admin"));

        var fakeClient = new FakeStreamsDispatcharrClient
        {
            NextProfileChannels =
            [
                new DispatcharrChannelStreams(10, 100, [new DispatcharrChannelStream(101, 2)]),
            ],
        };

        var registry = new FileBackendRegistry([_boxdBackend]);
        await using var index = new ChannelStreamIndex(
            registry,
            fakeClient,
            store,
            Options.Create(new ChannelStreamIndexOptions
            {
                RefreshInterval = TimeSpan.Zero, // manual/on-demand refresh for deterministic timing
                MaxSnapshotAge = TimeSpan.FromMinutes(10),
                StartupWaitTimeout = TimeSpan.FromSeconds(1),
            }),
            clock,
            NullLogger<ChannelStreamIndex>.Instance);

        var changedEvents = new List<ChannelStreamIndexChangedEventArgs>();
        index.SnapshotChanged += (_, args) => changedEvents.Add(args);

        var resolver = new ProviderChannelResolverService(
            registry,
            index,
            fakeClient,
            store,
            NullLogger<ProviderChannelResolverService>.Instance);

        // Initial startup refresh succeeds at T=0.
        await index.StartAsync(CancellationToken.None);
        var snap1 = index.GetSnapshot("boxd");
        Assert.NotNull(snap1);
        Assert.False(snap1.Stale);
        Assert.Equal(1, snap1.Version);
        Assert.Single(changedEvents);

        // Unchanged refresh at T=2m advances RefreshedAtUtc without bumping Version or firing SnapshotChanged.
        clock.Advance(TimeSpan.FromMinutes(2));
        var unchangedRefresh = await index.RefreshBackendAsync("boxd");
        Assert.True(unchangedRefresh.Succeeded);
        Assert.Equal(1, unchangedRefresh.Snapshot!.Version);
        Assert.Equal(BaseUtc.AddMinutes(2), unchangedRefresh.Snapshot.RefreshedAtUtc);
        Assert.Single(changedEvents);

        // Failure at T=4m keeps old snapshot marked Stale (age is 2m <= 10m).
        clock.Advance(TimeSpan.FromMinutes(2));
        fakeClient.ProfileException = new DispatcharrClientException("dispatcharr down", HttpStatusCode.ServiceUnavailable);
        var failedRefresh = await index.RefreshBackendAsync("boxd");
        Assert.False(failedRefresh.Succeeded);
        Assert.NotNull(failedRefresh.Snapshot);
        Assert.True(failedRefresh.Snapshot.Stale);

        // At T=12m (age = 10m exactly, not older than 10m): stale snapshot still usable.
        clock.Advance(TimeSpan.FromMinutes(8));
        var atBoundary = index.GetSnapshot("boxd");
        Assert.NotNull(atBoundary);
        Assert.True(atBoundary.Stale);
        Assert.Equal(
            ProviderChannelResolution.Source(10),
            await resolver.ResolveFromSnapshotAsync("boxd", ProviderList.Create(["xtream"]), 10));

        // At T=12m01s (age > 10m): treated as unavailable; limited user denied/unavailable, null list still works!
        clock.Advance(TimeSpan.FromSeconds(1));
        Assert.Null(index.GetSnapshot("boxd"));

        var limitedResolution = await resolver.ResolveFromSnapshotAsync("boxd", ProviderList.Create(["xtream"]), 10);
        Assert.False(limitedResolution.IsAllowed);
        Assert.True(limitedResolution.IsTemporarilyUnavailable);

        var limitedAllowed = await resolver.GetAllowedSourceChannelsAsync("boxd", ProviderList.Create(["xtream"]));
        Assert.False(limitedAllowed.IndexAvailable);
        Assert.Empty(limitedAllowed.SourceChannelIds);

        var unrestrictedResolution = await resolver.ResolveFromSnapshotAsync("boxd", null, 10);
        Assert.Equal(ProviderChannelResolution.Source(10), unrestrictedResolution);

        // Recovery after outage bumps version and fires SnapshotChanged even if content matches.
        fakeClient.ProfileException = null;
        var recovered = await index.RefreshBackendAsync("boxd");
        Assert.True(recovered.Succeeded);
        Assert.NotNull(recovered.Snapshot);
        Assert.False(recovered.Snapshot.Stale);
        Assert.Equal(2, recovered.Snapshot.Version);
        Assert.Equal(2, changedEvents.Count);

        await index.StopAsync(CancellationToken.None);
    }

    [Fact]
    public async Task SqliteStore_ReadsOnlyActiveProviderCopiesForBackend_AndChecksEnabledProviderLists()
    {
        var clock = new TestTimeProvider(BaseUtc);
        using var store = await CreateInitializedStoreAsync(clock);

        await using (var conn = new SqliteConnection($"Data Source={store.DatabasePath}"))
        {
            await conn.OpenAsync();
            await conn.ExecuteAsync(
                """
                INSERT INTO provider_copies (backend_id, source_channel_id, stream_key, copy_channel_id, state, updated_at)
                VALUES
                    ('boxd', 20, '202,201', 9020, 'active',  '2026-12-28T12:00:00Z'),
                    ('boxd', 10, '101',     9010, 'active',  '2026-12-28T12:00:00Z'),
                    ('boxd', 30, '301',     9030, 'retired', '2026-12-28T12:00:00Z'),
                    ('other', 10, '101',    8010, 'active',  '2026-12-28T12:00:00Z');
                """);
        }

        var boxdCopies = await store.ListActiveProviderCopiesAsync("boxd");
        Assert.Equal(2, boxdCopies.Count);
        Assert.Equal(10, boxdCopies[0].SourceChannelId);
        Assert.Equal("101", boxdCopies[0].StreamKey);
        Assert.Equal(9010, boxdCopies[0].CopyChannelId);
        Assert.Equal(20, boxdCopies[1].SourceChannelId);
        Assert.Equal("202,201", boxdCopies[1].StreamKey);
        Assert.Equal(9020, boxdCopies[1].CopyChannelId);

        Assert.False(await store.HasEnabledUserWithProviderListAsync("boxd"));

        // Enabled user on another backend does not count for boxd.
        await SeedUserAsync(store, "u-other", "other", "other", enabled: true);
        await store.SetUserProviderListAsync(new SetUserProviderListCommand(
            "u-other",
            ProviderList.Create(["xtream"]),
            "admin"));
        Assert.False(await store.HasEnabledUserWithProviderListAsync("boxd"));
        Assert.True(await store.HasEnabledUserWithProviderListAsync("other"));

        // Enabled user on boxd inheriting a group list counts.
        var group = await store.CreateGroupAsync(new CreateStreamGroupCommand("G3", 2, "admin"));
        await store.SetGroupProviderListAsync(new SetGroupProviderListCommand(
            group.Id,
            ProviderList.Create(["bluefire", "xtream"]),
            "admin"));
        await SeedUserAsync(store, "u-boxd", "alice", "boxd", enabled: true, groupId: group.Id);
        Assert.True(await store.HasEnabledUserWithProviderListAsync("boxd"));
    }

    [Fact]
    public void DependencyInjection_RegistersProviderIndexResolverAndCopyStore()
    {
        var backendsFile = Path.Combine(_tempDir, "backends.json");
        File.WriteAllText(
            backendsFile,
            $$"""
            [
              {
                "id": "boxd",
                "name": "Box D",
                "baseUrl": "http://127.0.0.1:19191",
                "adminApiKeyFile": "{{_adminKeyFile.Replace("\\", "\\\\")}}",
                "channelProfileId": 1,
                "providers": [
                  {"id": "xtream", "name": "Xtream Live", "m3uAccountIds": [2]}
                ]
              }
            ]
            """);

        var services = new ServiceCollection();
        services.AddLogging();
        services.AddSingleton<IConfiguration>(new ConfigurationBuilder().Build());
        services.Configure<GatewayOptions>(opts =>
        {
            opts.DataDir = Path.Combine(_tempDir, "di-data");
            opts.BackendsFile = backendsFile;
        });
        services.AddGatewayStorage();
        services.AddDispatcharrProvisioning();
        services.AddGatewayProviders();

        using var provider = services.BuildServiceProvider();
        var copyStore = provider.GetRequiredService<IProviderCopyStore>();
        var streamIndex = provider.GetRequiredService<IChannelStreamIndex>();
        var resolver = provider.GetRequiredService<IProviderChannelResolver>();
        var hostedServices = provider.GetServices<IHostedService>().ToList();

        Assert.IsType<SqliteStore>(copyStore);
        Assert.IsType<ChannelStreamIndex>(streamIndex);
        Assert.IsType<ProviderChannelResolverService>(resolver);
        Assert.Contains(hostedServices, hs => ReferenceEquals(hs, streamIndex));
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

    private static (DispatcharrClient Client, ListLogger<DispatcharrClient> Logs) CreateClient(StubHttpHandler handler)
    {
        var httpClient = new HttpClient(handler);
        var logs = new ListLogger<DispatcharrClient>();
        return (new DispatcharrClient(httpClient, logs), logs);
    }

    private static void AssertNoSecretLeaked(string scenario, Exception ex, ListLogger<DispatcharrClient> logs)
    {
        var combined = ex.ToString() + "\n" + string.Join('\n', logs.Entries);
        Assert.True(
            !combined.Contains(SecretStreamUrl, StringComparison.OrdinalIgnoreCase)
            && !combined.Contains("s3cr3tpass", StringComparison.OrdinalIgnoreCase)
            && !combined.Contains("provider.example", StringComparison.OrdinalIgnoreCase)
            && !combined.Contains(AdminApiKey, StringComparison.Ordinal),
            $"Secret leaked in scenario '{scenario}': {combined}");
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

    private static async Task<T> WaitForConditionAsync<T>(Func<bool> predicate, Func<T> read)
    {
        var deadline = DateTime.UtcNow.AddSeconds(5);
        while (!predicate() && DateTime.UtcNow < deadline)
        {
            await Task.Delay(10);
        }

        return read();
    }

    private sealed class StubHttpHandler : HttpMessageHandler
    {
        private readonly Queue<(HttpStatusCode Status, string Body)> _responses = new();

        public List<CapturedRequest> Requests { get; } = [];

        public void Enqueue(HttpStatusCode status, string body) =>
            _responses.Enqueue((status, body));

        protected override Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request,
            CancellationToken cancellationToken)
        {
            string? apiKey = null;
            if (request.Headers.TryGetValues("X-API-Key", out var values))
            {
                apiKey = values.FirstOrDefault();
            }

            Requests.Add(new CapturedRequest(
                request.Method,
                request.RequestUri!.PathAndQuery,
                apiKey));

            var (status, body) = _responses.Dequeue();
            var response = new HttpResponseMessage(status)
            {
                RequestMessage = request,
                Content = new StringContent(body, Encoding.UTF8, "application/json"),
            };
            return Task.FromResult(response);
        }

        public sealed record CapturedRequest(HttpMethod Method, string PathAndQuery, string? ApiKeyHeader);
    }

    private sealed class FakeStreamsDispatcharrClient : IDispatcharrClient
    {
        private readonly Lock _signalLock = new();
        private TaskCompletionSource<bool>? _nextProfileCallTcs;

        public IReadOnlyList<DispatcharrChannelStreams> NextProfileChannels { get; set; } = [];

        public Exception? ProfileException { get; set; }

        public int ProfileCalls => Volatile.Read(ref _profileCalls);
        private int _profileCalls;

        public Task WaitForNextProfileCallAsync()
        {
            lock (_signalLock)
            {
                _nextProfileCallTcs = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
                return _nextProfileCallTcs.Task;
            }
        }

        public Task<IReadOnlyList<DispatcharrChannelStreams>> GetChannelsWithStreamsAsync(
            DispatcharrBackendConfig backend,
            int profileId,
            CancellationToken cancellationToken = default)
        {
            Interlocked.Increment(ref _profileCalls);
            TaskCompletionSource<bool>? toSignal;
            lock (_signalLock)
            {
                toSignal = _nextProfileCallTcs;
                _nextProfileCallTcs = null;
            }

            try
            {
                if (ProfileException is not null)
                {
                    throw ProfileException;
                }

                return Task.FromResult(NextProfileChannels);
            }
            finally
            {
                toSignal?.TrySetResult(true);
            }
        }

        public Task<DispatcharrChannelStreams?> GetChannelWithStreamsAsync(
            DispatcharrBackendConfig backend,
            int channelId,
            CancellationToken cancellationToken = default) =>
            Task.FromResult<DispatcharrChannelStreams?>(null);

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
            Entries.Enqueue(formatter(state, exception) + (exception is null ? string.Empty : "\n" + exception));
        }
    }

    private sealed class TestTimeProvider(DateTimeOffset start) : TimeProvider
    {
        private readonly Lock _lock = new();
        private readonly List<TestTimer> _timers = [];
        private DateTimeOffset _now = start;

        public override DateTimeOffset GetUtcNow()
        {
            lock (_lock)
            {
                return _now;
            }
        }

        public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period)
        {
            var timer = new TestTimer(this, callback, state, dueTime, period);
            lock (_lock)
            {
                _timers.Add(timer);
            }

            return timer;
        }

        public void Advance(TimeSpan by)
        {
            List<(TimerCallback Callback, object? State)> toFire = [];
            lock (_lock)
            {
                _now = _now.Add(by);
                foreach (var timer in _timers)
                {
                    timer.CollectDue(_now, toFire);
                }
            }

            foreach (var (callback, state) in toFire)
            {
                callback(state);
            }
        }

        internal void Remove(TestTimer timer)
        {
            lock (_lock)
            {
                _timers.Remove(timer);
            }
        }

        internal sealed class TestTimer : ITimer
        {
            private readonly TestTimeProvider _owner;
            private readonly TimerCallback _callback;
            private readonly object? _state;
            private DateTimeOffset? _nextFire;
            private TimeSpan _period;
            private bool _disposed;

            public TestTimer(
                TestTimeProvider owner,
                TimerCallback callback,
                object? state,
                TimeSpan dueTime,
                TimeSpan period)
            {
                _owner = owner;
                _callback = callback;
                _state = state;
                Apply(dueTime, period, owner.GetUtcNow());
            }

            public bool Change(TimeSpan dueTime, TimeSpan period)
            {
                lock (_owner._lock)
                {
                    if (_disposed)
                    {
                        return false;
                    }

                    Apply(dueTime, period, _owner._now);
                    return true;
                }
            }

            public void CollectDue(DateTimeOffset now, List<(TimerCallback, object?)> toFire)
            {
                if (_disposed || _nextFire is null || now < _nextFire.Value)
                {
                    return;
                }

                toFire.Add((_callback, _state));
                if (_period > TimeSpan.Zero && _period != Timeout.InfiniteTimeSpan)
                {
                    _nextFire = _nextFire.Value.Add(_period);
                }
                else
                {
                    _nextFire = null;
                }
            }

            public void Dispose()
            {
                _disposed = true;
                _nextFire = null;
                _owner.Remove(this);
            }

            public ValueTask DisposeAsync()
            {
                Dispose();
                return ValueTask.CompletedTask;
            }

            private void Apply(TimeSpan dueTime, TimeSpan period, DateTimeOffset now)
            {
                _period = period;
                _nextFire = dueTime == Timeout.InfiniteTimeSpan
                    ? null
                    : now.Add(dueTime);
            }
        }
    }
}
