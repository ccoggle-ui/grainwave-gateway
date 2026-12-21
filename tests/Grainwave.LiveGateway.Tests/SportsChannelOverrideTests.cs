// SPDX-License-Identifier: AGPL-3.0-or-later
using System.Collections.Concurrent;
using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text.Json;
using Grainwave.LiveGateway.Auth;
using Grainwave.LiveGateway.Catalog;
using Grainwave.LiveGateway.Configuration;
using Grainwave.LiveGateway.Endpoints;
using Grainwave.LiveGateway.Sports;
using Grainwave.LiveGateway.Storage;
using Grainwave.Sports;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;

namespace Grainwave.LiveGateway.Tests;

public sealed class SportsChannelOverrideTests : IDisposable
{
    private const int AdminPort = 18997;
    private const int PublicPort = 18996;
    private const string AdminToken = "synthetic-sports-override-admin-token";
    private const string UserToken = "synthetic-sports-override-user-token";

    private static readonly SiloAccount AdminAccount = new("7", "root", "admin", null);
    private static readonly SiloAccount AliceAccount = new("42", "alice", "user", null);

    private static readonly SportsTeam Seahawks = new(
        "nfl", "26", "Seattle Seahawks", "Seahawks", "SEA", "Seattle", "Seahawks", null, null, null);
    private static readonly SportsTeam Packers = new(
        "nfl", "9", "Green Bay Packers", "Packers", "GB", "Green Bay", "Packers", null, null, null);

    private readonly string _tempDir;
    private readonly string _backendsFile;

    public SportsChannelOverrideTests()
    {
        _tempDir = Path.Combine(
            Path.GetTempPath(),
            $"grainwave-sports-overrides-tests-{Guid.NewGuid():N}");
        Directory.CreateDirectory(_tempDir);
        _backendsFile = Path.Combine(_tempDir, "backends.json");
        File.WriteAllText(
            _backendsFile,
            """
            [
              {
                "id": "main",
                "name": "Primary Dispatcharr",
                "baseUrl": "http://127.0.0.1:19191",
                "adminApiKeyFile": "/secrets/synthetic-admin-key",
                "channelProfileId": 1
              },
              {
                "id": "backup",
                "name": "Backup Dispatcharr",
                "baseUrl": "http://127.0.0.1:19192",
                "adminApiKeyFile": "/secrets/synthetic-admin-key",
                "channelProfileId": 1
              }
            ]
            """);
    }

    [Fact]
    public async Task Store_RoundTripsOverridesAndAdvancesRevision()
    {
        var dbPath = Path.Combine(_tempDir, "overrides.db");
        var keyPath = Path.Combine(_tempDir, "data.key");
        using var protector = CreateProtector(keyPath);
        using var sqlite = new SqliteStore(dbPath, protector, TimeProvider.System);
        await sqlite.InitializeAsync();

        var store = new SportsChannelOverrideStore(sqlite, NullLogger<SportsChannelOverrideStore>.Instance);
        await store.LoadAllAsync();

        var initial = store.GetSnapshot("main");
        Assert.Equal(0L, initial.Revision);
        Assert.Empty(initial.Overrides);

        var entries = new[]
        {
            new SportsChannelOverrideEntry("main:101", "FOX Seahawks", "team", "nfl", "26", null, "FOX (KCPQ)"),
            new SportsChannelOverrideEntry("main:102", "ESPN HD", "network", null, null, "espn", null),
            new SportsChannelOverrideEntry("main:103", "News 24", "excluded"),
        };

        var write1 = await store.ReplaceDocumentAsync(
            "main",
            entries,
            IfMatchCondition.Exact("0"),
            actor: "root",
            reportedActor: "ui");

        Assert.False(write1.PreconditionFailed);
        Assert.Equal(1L, write1.Document.Revision);
        Assert.Equal(3, write1.Document.Overrides.Count);

        var snap1 = store.GetSnapshot("main");
        Assert.Equal(1L, snap1.Revision);
        Assert.Equal(SportsChannelKind.Team, snap1.Overrides["main:101"].Kind);
        Assert.Equal("26", snap1.Overrides["main:101"].EspnTeamId);
        Assert.Equal(SportsChannelKind.Network, snap1.Overrides["main:102"].Kind);
        Assert.Equal("espn", snap1.Overrides["main:102"].NetworkKey);
        Assert.Equal(SportsChannelKind.Excluded, snap1.Overrides["main:103"].Kind);

        var stale = await store.ReplaceDocumentAsync(
            "main",
            [],
            IfMatchCondition.Exact("0"),
            actor: "root");
        Assert.True(stale.PreconditionFailed);
        Assert.Equal(1L, stale.Document.Revision);

        var reloaded = new SportsChannelOverrideStore(sqlite, NullLogger<SportsChannelOverrideStore>.Instance);
        await reloaded.LoadAllAsync();
        var (rev, map) = reloaded.GetSnapshot("main");
        Assert.Equal(1L, rev);
        Assert.Equal(3, map.Count);

        var audit = await sqlite.ListAuditAsync(10);
        Assert.Contains(audit, a => a.Action == "sports_channels.update" && a.Actor == "root" && a.ReportedActor == "ui");
    }

    [Fact]
    public async Task GetSportsChannels_ReturnsExpectedShapeWithDetectedUnresolvedAndPickers()
    {
        var catalog = new FakeChannelCatalog();
        catalog.SetSnapshot(BuildSampleSnapshot("main", "etag-1", "FOX Seahawks (KCPQ)"));
        var teams = new FakeTeamCatalogProvider(new SportsTeamCatalog(3, [Seahawks, Packers]));
        var rebuild = new RecordingRebuildTrigger();

        using var factory = CreateFactory(catalog, teams, rebuild);
        using var admin = CreateClient(factory, AdminPort, AdminToken);

        using var response = await admin.GetAsync("/admin/api/backends/main/sports-channels");
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal("\"0\"", response.Headers.ETag?.Tag);

        using var doc = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        var root = doc.RootElement;
        Assert.Equal(0L, root.GetProperty("revision").GetInt64());
        Assert.Equal(0, root.GetProperty("overrides").GetArrayLength());

        var detected = root.GetProperty("detected").EnumerateArray().ToList();
        var teamHit = Assert.Single(detected, e => e.GetProperty("channelId").GetString() == "main:101");
        Assert.Equal("team", teamHit.GetProperty("kind").GetString());
        Assert.Equal("26", teamHit.GetProperty("teamId").GetString());
        Assert.Equal("Seattle Seahawks", teamHit.GetProperty("teamName").GetString());

        var netHit = Assert.Single(detected, e => e.GetProperty("channelId").GetString() == "main:102");
        Assert.Equal("network", netHit.GetProperty("kind").GetString());
        Assert.Equal("espn", netHit.GetProperty("networkKey").GetString());

        var teamarrHit = Assert.Single(detected, e => e.GetProperty("channelId").GetString() == "main:104");
        Assert.Equal("teamarr", teamarrHit.GetProperty("kind").GetString());

        var unresolved = root.GetProperty("unresolved").EnumerateArray().ToList();
        var unresolvedHit = Assert.Single(unresolved);
        Assert.Equal("main:103", unresolvedHit.GetProperty("channelId").GetString());
        Assert.Equal("none", unresolvedHit.GetProperty("kind").GetString());

        Assert.Equal(2, root.GetProperty("teams").GetArrayLength());
        Assert.True(root.GetProperty("networks").GetArrayLength() > 0);
    }

    [Fact]
    public async Task PutSportsChannels_EnforcesPreconditionsValidationSideEffectsAndNameChanged()
    {
        var catalog = new FakeChannelCatalog();
        catalog.SetSnapshot(BuildSampleSnapshot("main", "etag-1", "FOX Seahawks (KCPQ)"));
        catalog.SetSnapshot(BuildSampleSnapshot("backup", "etag-b1", "FOX Seahawks (KCPQ)"));
        var teams = new FakeTeamCatalogProvider(new SportsTeamCatalog(3, [Seahawks, Packers]));
        var rebuild = new RecordingRebuildTrigger();

        using var factory = CreateFactory(catalog, teams, rebuild);
        using var admin = CreateClient(factory, AdminPort, AdminToken);

        // 428 when If-Match is missing
        using (var missingIfMatch = await admin.PutAsJsonAsync(
                   "/admin/api/backends/main/sports-channels",
                   new { overrides = Array.Empty<object>() }))
        {
            Assert.Equal(HttpStatusCode.PreconditionRequired, missingIfMatch.StatusCode);
        }

        // 400 validation failures: unknown team, unknown network, foreign backend channel, Teamarr channel
        using (var badReq = new HttpRequestMessage(HttpMethod.Put, "/admin/api/backends/main/sports-channels"))
        {
            badReq.Headers.IfMatch.Add(new EntityTagHeaderValue("\"0\""));
            badReq.Content = JsonContent.Create(new
            {
                overrides = new object[]
                {
                    new { channelId = "main:103", kind = "team", league = "nfl", teamId = "9999" },
                    new { channelId = "main:101", kind = "network", networkKey = "not-a-network" },
                    new { channelId = "backup:101", kind = "excluded" },
                    new { channelId = "main:104", kind = "excluded" },
                },
            });

            using var badResp = await admin.SendAsync(badReq);
            Assert.Equal(HttpStatusCode.BadRequest, badResp.StatusCode);
            using var badDoc = JsonDocument.Parse(await badResp.Content.ReadAsStringAsync());
            Assert.Equal(4, badDoc.RootElement.GetProperty("errors").GetArrayLength());
        }

        // Seed the schedule cache so we can verify PUT clears it
        var scheduleCache = factory.Services.GetRequiredService<SportsScheduleResponseCache>();
        scheduleCache.Set("test-key", new CachedSportsPayload("tok", [1, 2, 3], [1, 2, 3]));
        Assert.Equal(1, scheduleCache.Count);

        // 200 valid PUT
        using (var putReq = new HttpRequestMessage(HttpMethod.Put, "/admin/api/backends/main/sports-channels"))
        {
            putReq.Headers.IfMatch.Add(new EntityTagHeaderValue("\"0\""));
            putReq.Content = JsonContent.Create(new
            {
                overrides = new object[]
                {
                    new
                    {
                        channelId = "main:103",
                        kind = "team",
                        league = "nfl",
                        teamId = "9",
                        label = "Override Packers",
                    },
                },
            });

            using var putResp = await admin.SendAsync(putReq);
            Assert.Equal(HttpStatusCode.OK, putResp.StatusCode);
            Assert.Equal("\"1\"", putResp.Headers.ETag?.Tag);
        }

        Assert.Equal(0, scheduleCache.Count);
        Assert.Equal(1, rebuild.Count);

        // 412 stale If-Match returns current ETag
        using (var staleReq = new HttpRequestMessage(HttpMethod.Put, "/admin/api/backends/main/sports-channels"))
        {
            staleReq.Headers.IfMatch.Add(new EntityTagHeaderValue("\"0\""));
            staleReq.Content = JsonContent.Create(new { overrides = Array.Empty<object>() });

            using var staleResp = await admin.SendAsync(staleReq);
            Assert.Equal(HttpStatusCode.PreconditionFailed, staleResp.StatusCode);
            Assert.Equal("\"1\"", staleResp.Headers.ETag?.Tag);
        }

        // nameChanged becomes true when channel 103 is recreated with a different name
        catalog.SetSnapshot(BuildSampleSnapshot(
            "main",
            "etag-2",
            "FOX Seahawks (KCPQ)",
            unresolvedName: "Recreated Channel Name"));

        using var afterGet = await admin.GetAsync("/admin/api/backends/main/sports-channels");
        Assert.Equal(HttpStatusCode.OK, afterGet.StatusCode);
        Assert.Equal("\"1\"", afterGet.Headers.ETag?.Tag);

        using var afterDoc = JsonDocument.Parse(await afterGet.Content.ReadAsStringAsync());
        var savedOverride = Assert.Single(afterDoc.RootElement.GetProperty("overrides").EnumerateArray());
        Assert.True(savedOverride.GetProperty("nameChanged").GetBoolean());

        var detected103 = Assert.Single(
            afterDoc.RootElement.GetProperty("detected").EnumerateArray(),
            e => e.GetProperty("channelId").GetString() == "main:103");
        Assert.Equal("team", detected103.GetProperty("kind").GetString());
        Assert.Equal("Green Bay Packers", detected103.GetProperty("teamName").GetString());
        Assert.Equal("override: team", detected103.GetProperty("reason").GetString());
    }

    [Fact]
    public async Task SportsChannels_RespectsAuthAndListenerIsolation()
    {
        var catalog = new FakeChannelCatalog();
        catalog.SetSnapshot(BuildSampleSnapshot("main", "etag-1", "FOX Seahawks (KCPQ)"));
        var teams = new FakeTeamCatalogProvider(new SportsTeamCatalog(1, [Seahawks]));
        var rebuild = new RecordingRebuildTrigger();

        using var factory = CreateFactory(catalog, teams, rebuild);
        using var publicClient = CreateClient(factory, PublicPort, AdminToken);
        using var unauthClient = CreateClient(factory, AdminPort, token: null);
        using var userClient = CreateClient(factory, AdminPort, UserToken);

        Assert.Equal(HttpStatusCode.NotFound, (await publicClient.GetAsync("/admin/api/backends/main/sports-channels")).StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, (await unauthClient.GetAsync("/admin/api/backends/main/sports-channels")).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await userClient.GetAsync("/admin/api/backends/main/sports-channels")).StatusCode);

        Assert.Equal(HttpStatusCode.NotFound, (await publicClient.PutAsJsonAsync("/admin/api/backends/main/sports-channels", new { overrides = Array.Empty<object>() })).StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, (await unauthClient.PutAsJsonAsync("/admin/api/backends/main/sports-channels", new { overrides = Array.Empty<object>() })).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await userClient.PutAsJsonAsync("/admin/api/backends/main/sports-channels", new { overrides = Array.Empty<object>() })).StatusCode);
    }

    [Fact]
    public void ScheduleCacheKey_IncludesSnapshotGeneration()
    {
        var day = new DateOnly(2026, 12, 21);
        var key1 = SportsEndpoints.BuildScheduleCacheKey("main", "hash", 1L, [], day, day, "America/New_York", null);
        var key2 = SportsEndpoints.BuildScheduleCacheKey("main", "hash", 2L, [], day, day, "America/New_York", null);
        Assert.NotEqual(key1, key2);
    }

    public void Dispose()
    {
        try
        {
            if (Directory.Exists(_tempDir))
            {
                Directory.Delete(_tempDir, recursive: true);
            }
        }
        catch (IOException)
        {
        }
        catch (UnauthorizedAccessException)
        {
        }
    }

    private static ChannelCatalogSnapshot BuildSampleSnapshot(
        string backendId,
        string eTag,
        string teamChannelName,
        string unresolvedName = "Mystery Broadcast") =>
        new(
            backendId,
            eTag,
            DateTimeOffset.UnixEpoch,
            stale: false,
            groups:
            [
                new CatalogGroup(10, "NFL Teams", Order: 1, ChannelCount: 2),
                new CatalogGroup(20, "Sports", Order: 2, ChannelCount: 1),
                new CatalogGroup(30, "Live Sports", Order: 3, ChannelCount: 1),
            ],
            channels:
            [
                new Grainwave.LiveGateway.Catalog.CatalogChannel(101, "uuid-101", 10.0, teamChannelName, "sea.tvg", 1, 10, null, null),
                new Grainwave.LiveGateway.Catalog.CatalogChannel(102, "uuid-102", 20.0, "ESPN HD", "espn.tvg", 2, 20, null, null),
                new Grainwave.LiveGateway.Catalog.CatalogChannel(103, "uuid-103", 30.0, unresolvedName, "mys.tvg", 3, 10, null, null),
                new Grainwave.LiveGateway.Catalog.CatalogChannel(104, "uuid-104", 7001.0, "Teamarr Event 1", "teamarr-event-1", 4, 30, null, null),
            ]);

    private WebApplicationFactory<Program> CreateFactory(
        IChannelCatalog catalog,
        ISportsTeamCatalogProvider teams,
        ISportsRebuildTrigger rebuild) =>
        new WebApplicationFactory<Program>().WithWebHostBuilder(builder =>
        {
            builder.ConfigureAppConfiguration((_, configuration) =>
                configuration.AddInMemoryCollection(new Dictionary<string, string?>
                {
                    ["GRAINWAVE_SILO_BASE_URL"] = "http://127.0.0.1:8095",
                    ["GRAINWAVE_PUBLIC_URLS"] = $"http://127.0.0.1:{PublicPort}",
                    ["GRAINWAVE_ADMIN_URLS"] = $"http://127.0.0.1:{AdminPort}",
                    ["GRAINWAVE_DATA_DIR"] = _tempDir,
                    ["GRAINWAVE_DATA_KEY_FILE"] = Path.Combine(_tempDir, "data.key"),
                    ["GRAINWAVE_BACKENDS_FILE"] = _backendsFile,
                }));

            builder.ConfigureTestServices(services =>
            {
                services.RemoveAll<ISiloAccountApi>();
                services.AddSingleton<ISiloAccountApi>(new SyntheticSiloAccountApi());
                services.RemoveAll<IChannelCatalog>();
                services.AddSingleton(catalog);
                services.RemoveAll<ISportsTeamCatalogProvider>();
                services.AddSingleton(teams);
                services.RemoveAll<ISportsRebuildTrigger>();
                services.AddSingleton(rebuild);
                services.AddSingleton<IStartupFilter, SimulatedListenerPortStartupFilter>();
            });
        });

    private static HttpClient CreateClient(
        WebApplicationFactory<Program> factory,
        int localPort,
        string? token)
    {
        var client = factory.CreateClient();
        client.DefaultRequestHeaders.Add("X-Test-Local-Port", localPort.ToString());
        if (localPort == AdminPort)
        {
            client.DefaultRequestHeaders.Add(
                AdminEndpoints.AdminCsrfHeaderName,
                AdminEndpoints.AdminCsrfHeaderValue);
        }

        if (token is not null)
        {
            client.DefaultRequestHeaders.Authorization = new("Bearer", token);
        }

        return client;
    }

    private SecretProtector CreateProtector(string keyPath) =>
        new(new DataKeyProvider(Options.Create(new GatewayOptions
        {
            SiloBaseUrl = "http://127.0.0.1:8095",
            DataDir = _tempDir,
            DataKeyFile = keyPath,
        })));

    private sealed class RecordingRebuildTrigger : ISportsRebuildTrigger
    {
        public int Count { get; private set; }

        public void RequestRebuild() => Count++;
    }

    private sealed class FakeTeamCatalogProvider(SportsTeamCatalog current) : ISportsTeamCatalogProvider
    {
        public SportsTeamCatalog Current { get; } = current;

        public event EventHandler? Changed
        {
            add { }
            remove { }
        }

        public Task Loaded => Task.CompletedTask;
    }

    private sealed class SimulatedListenerPortStartupFilter : IStartupFilter
    {
        public Action<IApplicationBuilder> Configure(Action<IApplicationBuilder> next) =>
            app =>
            {
                app.Use(async (context, forward) =>
                {
                    if (context.Request.Headers.TryGetValue("X-Test-Local-Port", out var header)
                        && int.TryParse(header.ToString(), out var port))
                    {
                        context.Connection.LocalPort = port;
                    }

                    await forward();
                });

                next(app);
            };
    }

    private sealed class SyntheticSiloAccountApi : ISiloAccountApi
    {
        public Task<SiloAccountResult> GetAccountAsync(
            string token,
            CancellationToken cancellationToken)
        {
            var result = token switch
            {
                AdminToken => SiloAccountResult.Valid(AdminAccount),
                UserToken => SiloAccountResult.Valid(AliceAccount),
                _ => SiloAccountResult.Unauthorized(),
            };

            return Task.FromResult(result);
        }
    }

    private sealed class FakeChannelCatalog : IChannelCatalog
    {
        public event EventHandler<ChannelCatalogSnapshotChangedEventArgs>? SnapshotChanged { add { } remove { } }

        private readonly ConcurrentDictionary<string, ChannelCatalogSnapshot> _snapshots =
            new(StringComparer.Ordinal);

        public void SetSnapshot(ChannelCatalogSnapshot snapshot) =>
            _snapshots[snapshot.BackendId] = snapshot;

        public ChannelCatalogSnapshot? GetSnapshot(string backendId) =>
            _snapshots.TryGetValue(backendId, out var snapshot) ? snapshot : null;

        public Task<ChannelCatalogSnapshot?> GetSnapshotAsync(
            string backendId,
            CancellationToken cancellationToken = default) =>
            Task.FromResult(GetSnapshot(backendId));

        public Task<CatalogRefreshResult> RefreshBackendAsync(
            string backendId,
            CancellationToken cancellationToken = default) =>
            Task.FromResult(new CatalogRefreshResult(
                Succeeded: GetSnapshot(backendId) is not null,
                Snapshot: GetSnapshot(backendId),
                ErrorMessage: null));
    }
}
