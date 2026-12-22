// SPDX-License-Identifier: AGPL-3.0-or-later

using System.Collections.Concurrent;
using System.Globalization;
using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;
using Grainwave.LiveGateway.Auth;
using Grainwave.LiveGateway.Backends;
using Grainwave.LiveGateway.Catalog;
using Grainwave.LiveGateway.Endpoints;
using Grainwave.LiveGateway.Provisioning;
using Grainwave.LiveGateway.Sports;
using Grainwave.Sports;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Logging;

namespace Grainwave.LiveGateway.Tests;

public sealed class SportsChannelLinkingWiringTests : IDisposable
{
    private const int PublicPort = 18996;
    private const int AdminPort = 18997;

    private const string AdminToken = "synthetic-link-admin-token";
    private const string AliceToken = "synthetic-link-alice-token";
    private const string BobToken = "synthetic-link-bob-token";

    private static readonly SiloAccount AdminAccount = new("7", "root", "admin", null);
    private static readonly SiloAccount AliceAccount = new("42", "alice", "user", null);
    private static readonly SiloAccount BobAccount = new("43", "bob", "user", null);

    // 2026-12-03T12:00Z puts the fixture's Utah Jazz at Portland Trail Blazers (2026-12-04T03:00Z,
    // ESPN event 401910089) comfortably inside GameIndex.WindowAhead (24 h).
    private static readonly DateTimeOffset TestNow = new(2026, 12, 3, 12, 0, 0, TimeSpan.Zero);
    private const string JazzGameId = "espn:401910089";
    private const string ScheduleDate = "2026-12-04";

    private static readonly SportsTeam UtahJazz = new(
        "nba", "26", "Utah Jazz", "Jazz", "UTAH", "Utah", "Jazz", null, null, null);
    private static readonly SportsTeam PortlandTrailBlazers = new(
        "nba", "22", "Portland Trail Blazers", "Trail Blazers", "POR", "Portland", "Trail Blazers", null, null, null);

    private readonly string _tempDir;
    private readonly string _alphaKeyFile;
    private readonly string _backendsFile;

    public SportsChannelLinkingWiringTests()
    {
        _tempDir = Path.Combine(
            Path.GetTempPath(),
            $"grainwave-sports-link-wiring-tests-{Guid.NewGuid():N}");
        Directory.CreateDirectory(_tempDir);
        _alphaKeyFile = Path.Combine(_tempDir, "alpha-admin.key");
        File.WriteAllText(_alphaKeyFile, "synthetic-alpha-admin-key-0001\n");
        _backendsFile = WriteBackendsFile(
            new DispatcharrBackendConfig("alpha", "Alpha", "http://127.0.0.1:19191", _alphaKeyFile, 1),
            new DispatcharrBackendConfig("beta", "Beta", "http://127.0.0.1:19192", _alphaKeyFile, 1));
    }

    [Fact]
    public async Task TwoBackends_NeverSeeEachOthersTeamChannelLinks()
    {
        var catalog = new FakeChannelCatalog();
        catalog.SetSnapshot(BuildAlphaSnapshot("alpha-etag-1"));
        catalog.SetSnapshot(BuildBetaSnapshot("beta-etag-1"));
        var teams = new StaticTeamCatalogProvider(new SportsTeamCatalog(1, [UtahJazz, PortlandTrailBlazers]));

        using var factory = CreateFactory(catalog, teams);
        await EnableUserAsync(factory, "42", "alice", "alpha");
        await EnableUserAsync(factory, "43", "bob", "beta");
        await RebuildSportsAsync(factory);

        using var alice = CreateClientForPort(factory, PublicPort, AliceToken);
        using var bob = CreateClientForPort(factory, PublicPort, BobToken);

        using var aliceDetail = await alice.GetAsync($"/livetv/api/v1/sports/games/{JazzGameId}?tz=UTC");
        Assert.Equal(HttpStatusCode.OK, aliceDetail.StatusCode);
        using var aliceDoc = JsonDocument.Parse(await aliceDetail.Content.ReadAsStringAsync());
        var aliceChannels = aliceDoc.RootElement.GetProperty("channels").EnumerateArray().ToList();
        var jazzTeamChannel = Assert.Single(aliceChannels, c => c.GetProperty("id").GetString() == "alpha:501");
        Assert.Equal("team", jazzTeamChannel.GetProperty("source").GetString());
        Assert.False(jazzTeamChannel.GetProperty("confirmed").GetBoolean());
        Assert.Equal("26", jazzTeamChannel.GetProperty("teamId").GetString());
        Assert.Equal(0, aliceChannels[0].GetProperty("idx").GetInt32());
        Assert.Equal(
            aliceChannels.Count(c => c.GetProperty("confirmed").GetBoolean()),
            aliceDoc.RootElement.GetProperty("game").GetProperty("confirmedChannelCount").GetInt32());

        using var bobDetail = await bob.GetAsync($"/livetv/api/v1/sports/games/{JazzGameId}?tz=UTC");
        Assert.Equal(HttpStatusCode.OK, bobDetail.StatusCode);
        using var bobDoc = JsonDocument.Parse(await bobDetail.Content.ReadAsStringAsync());
        var bobChannels = bobDoc.RootElement.GetProperty("channels").EnumerateArray().ToList();
        Assert.DoesNotContain(bobChannels, c => (c.GetProperty("id").GetString() ?? "").StartsWith("alpha:", StringComparison.Ordinal));
        Assert.Empty(bobChannels);
        Assert.Equal(0, bobDoc.RootElement.GetProperty("game").GetProperty("confirmedChannelCount").GetInt32());
    }

    [Fact]
    public async Task LinkSource_ReturnsSameClassificationAsAdminGet_AndCachesWhenUnchanged()
    {
        var catalog = new FakeChannelCatalog();
        catalog.SetSnapshot(BuildAlphaSnapshot("alpha-etag-1"));
        catalog.SetSnapshot(BuildBetaSnapshot("beta-etag-1"));
        var teams = new StaticTeamCatalogProvider(new SportsTeamCatalog(1, [UtahJazz, PortlandTrailBlazers]));

        using var factory = CreateFactory(catalog, teams);
        using var admin = CreateClientForPort(factory, AdminPort, AdminToken);

        using var response = await admin.GetAsync("/admin/api/backends/alpha/sports-channels");
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        using var doc = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        var adminDetected = doc.RootElement.GetProperty("detected").EnumerateArray().ToList();

        var linkSource = factory.Services.GetRequiredService<ISportsChannelLinkSource>();
        var first = linkSource.GetClassifications();
        var second = linkSource.GetClassifications();
        Assert.Same(first, second);

        // Teamarr channel is shown in admin detected list with kind=teamarr, but skipped from link source.
        Assert.Contains(adminDetected, d => d.GetProperty("channelId").GetString() == "alpha:7001" && d.GetProperty("kind").GetString() == "teamarr");
        Assert.DoesNotContain("alpha:7001", first.Keys);

        foreach (var item in adminDetected)
        {
            var id = item.GetProperty("channelId").GetString()!;
            var kind = item.GetProperty("kind").GetString()!;
            if (kind == "teamarr")
            {
                continue;
            }

            Assert.True(first.TryGetValue(id, out var linked), $"Expected link source classification for {id}");
            Assert.Equal(kind, FormatKind(linked!.Kind));
            Assert.Equal(
                item.GetProperty("teamId").ValueKind == JsonValueKind.Null ? null : item.GetProperty("teamId").GetString(),
                linked.EspnTeamId);
            Assert.Equal(
                item.GetProperty("networkKey").ValueKind == JsonValueKind.Null ? null : item.GetProperty("networkKey").GetString(),
                linked.NetworkKey);
            Assert.Equal(
                item.GetProperty("label").ValueKind == JsonValueKind.Null ? null : item.GetProperty("label").GetString(),
                linked.Label);
            Assert.Equal(
                item.GetProperty("leagues").EnumerateArray().Select(l => l.GetString()!).ToList(),
                linked.Leagues);
        }
    }

    [Fact]
    public async Task AdminPutOverride_Excluded_RemovesTeamLinkOnNextBuild()
    {
        var catalog = new FakeChannelCatalog();
        catalog.SetSnapshot(BuildAlphaSnapshot("alpha-etag-1"));
        catalog.SetSnapshot(BuildBetaSnapshot("beta-etag-1"));
        var teams = new StaticTeamCatalogProvider(new SportsTeamCatalog(1, [UtahJazz, PortlandTrailBlazers]));

        using var factory = CreateFactory(catalog, teams);
        await EnableUserAsync(factory, "42", "alice", "alpha");
        await RebuildSportsAsync(factory);

        using var alice = CreateClientForPort(factory, PublicPort, AliceToken);
        using var admin = CreateClientForPort(factory, AdminPort, AdminToken);

        using (var before = await alice.GetAsync($"/livetv/api/v1/sports/games/{JazzGameId}?tz=UTC"))
        {
            Assert.Equal(HttpStatusCode.OK, before.StatusCode);
            using var beforeDoc = JsonDocument.Parse(await before.Content.ReadAsStringAsync());
            Assert.Contains(
                beforeDoc.RootElement.GetProperty("channels").EnumerateArray(),
                c => c.GetProperty("id").GetString() == "alpha:501" && c.GetProperty("source").GetString() == "team");
        }

        using (var put = new HttpRequestMessage(HttpMethod.Put, "/admin/api/backends/alpha/sports-channels"))
        {
            put.Headers.IfMatch.Add(new EntityTagHeaderValue("\"0\""));
            put.Content = JsonContent.Create(new
            {
                overrides = new[]
                {
                    new { channelId = "alpha:501", kind = "excluded" },
                },
            });

            using var putResponse = await admin.SendAsync(put);
            Assert.Equal(HttpStatusCode.OK, putResponse.StatusCode);
        }

        var linkSource = factory.Services.GetRequiredService<ISportsChannelLinkSource>();
        Assert.Equal(SportsChannelKind.Excluded, linkSource.GetClassifications()["alpha:501"].Kind);

        await RebuildSportsAsync(factory);

        using (var after = await alice.GetAsync($"/livetv/api/v1/sports/games/{JazzGameId}?tz=UTC"))
        {
            Assert.Equal(HttpStatusCode.OK, after.StatusCode);
            using var afterDoc = JsonDocument.Parse(await after.Content.ReadAsStringAsync());
            Assert.DoesNotContain(
                afterDoc.RootElement.GetProperty("channels").EnumerateArray(),
                c => c.GetProperty("id").GetString() == "alpha:501");
        }
    }

    [Fact]
    public async Task LegacyClient_DecodesScheduleAndGameDetail_WithOldFieldSet_AndPreservesOrdering()
    {
        var catalog = new FakeChannelCatalog();
        catalog.SetSnapshot(BuildAlphaSnapshot("alpha-etag-1", includeTeamarrJazzEvent: true));
        catalog.SetSnapshot(BuildBetaSnapshot("beta-etag-1"));
        var teams = new StaticTeamCatalogProvider(new SportsTeamCatalog(1, [UtahJazz, PortlandTrailBlazers]));

        using var factory = CreateFactory(catalog, teams);
        await EnableUserAsync(factory, "42", "alice", "alpha");
        await RebuildSportsAsync(factory);

        using var alice = CreateClientForPort(factory, PublicPort, AliceToken);

        using var scheduleResponse = await alice.GetAsync($"/livetv/api/v1/sports/schedule?date={ScheduleDate}&tz=UTC");
        Assert.Equal(HttpStatusCode.OK, scheduleResponse.StatusCode);
        var scheduleJson = await scheduleResponse.Content.ReadAsStringAsync();

        var legacySchedule = JsonSerializer.Deserialize<LegacyScheduleResponse>(scheduleJson);
        Assert.NotNull(legacySchedule);
        Assert.NotEmpty(legacySchedule!.Games);
        Assert.Contains(legacySchedule.Games, g => g.Id == JazzGameId);

        using (var rawSchedule = JsonDocument.Parse(scheduleJson))
        {
            var rawJazzGame = rawSchedule.RootElement.GetProperty("games").EnumerateArray()
                .Single(g => g.GetProperty("id").GetString() == JazzGameId);
            Assert.Equal(1, rawJazzGame.GetProperty("confirmedChannelCount").GetInt32());
        }

        using var detailResponse = await alice.GetAsync($"/livetv/api/v1/sports/games/{JazzGameId}?tz=UTC");
        Assert.Equal(HttpStatusCode.OK, detailResponse.StatusCode);
        var detailJson = await detailResponse.Content.ReadAsStringAsync();

        var legacyDetail = JsonSerializer.Deserialize<LegacyGameDetailResponse>(detailJson);
        Assert.NotNull(legacyDetail);
        Assert.True(legacyDetail!.Channels.Count >= 2, "Expected both Teamarr and team channels for the Jazz game.");

        for (var i = 0; i < legacyDetail.Channels.Count; i++)
        {
            var ch = legacyDetail.Channels[i];
            Assert.Equal(i, ch.Idx);
            Assert.Matches(new Regex(@"^alpha:\d+$"), ch.Id);
        }

        // Teamarr channel must appear before non-Teamarr links.
        Assert.Equal("teamarr", legacyDetail.Channels[0].Source);
        Assert.Contains(legacyDetail.Channels, c => c.Source == "team");
        var firstNonTeamarr = legacyDetail.Channels
            .Select((c, i) => (c, i))
            .First(x => x.c.Source != "teamarr").i;
        Assert.All(legacyDetail.Channels.Skip(firstNonTeamarr), c => Assert.NotEqual("teamarr", c.Source));

        // Verify new fields reach the wire JSON as well.
        using (var rawDetail = JsonDocument.Parse(detailJson))
        {
            var rawChannels = rawDetail.RootElement.GetProperty("channels").EnumerateArray().ToList();
            var rawTeamarr = rawChannels.First(c => c.GetProperty("source").GetString() == "teamarr");
            Assert.True(rawTeamarr.GetProperty("confirmed").GetBoolean());

            var rawTeam = rawChannels.First(c => c.GetProperty("source").GetString() == "team");
            Assert.False(rawTeam.GetProperty("confirmed").GetBoolean());
            Assert.Equal("26", rawTeam.GetProperty("teamId").GetString());
        }
    }

    [Fact]
    public void GatewayFeatures_ContainsSportsTeamChannels_InAllAndFixtureMode()
    {
        Assert.Contains(GatewayFeatures.SportsTeamChannels, GatewayFeatures.All);
        Assert.Contains(GatewayFeatures.SportsTeamChannels, GatewayFeatures.AllWithFixtureMode);
        Assert.Contains(GatewayFeatures.SportsTeams, GatewayFeatures.All);
        Assert.Contains(GatewayFeatures.SportsTeams, GatewayFeatures.AllWithFixtureMode);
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
    }

    private static ChannelCatalogSnapshot BuildAlphaSnapshot(string etag, bool includeTeamarrJazzEvent = false)
    {
        var groups = new List<CatalogGroup>
        {
            new(10, "NBA", Order: 1, ChannelCount: 2),
            new(20, "Live Sports | NBA", Order: 2, ChannelCount: 1),
        };

        var channels = new List<Grainwave.LiveGateway.Catalog.CatalogChannel>
        {
            new(501, "uuid-501", 501.0, "NBA: Utah Jazz", "utah-jazz.nba", 1, 10, null, null),
            new(502, "uuid-502", 502.0, "ESPN HD", "espn.us", 2, 10, null, null),
        };

        if (includeTeamarrJazzEvent)
        {
            channels.Add(new(
                7001,
                "uuid-7001",
                7001.0,
                "NBA: Utah Jazz @ Portland Trail Blazers",
                "teamarr-event-401910089",
                3,
                20,
                null,
                null));
        }
        else
        {
            channels.Add(new(
                7001,
                "uuid-7001",
                7001.0,
                "NBA: Placeholder Event",
                "teamarr-event-999999999",
                3,
                20,
                null,
                null));
        }

        return new ChannelCatalogSnapshot("alpha", etag, TestNow, stale: false, groups, channels);
    }

    private static ChannelCatalogSnapshot BuildBetaSnapshot(string etag) =>
        new(
            "beta",
            etag,
            TestNow,
            stale: false,
            groups: [new CatalogGroup(30, "News", Order: 1, ChannelCount: 1)],
            channels: [new Grainwave.LiveGateway.Catalog.CatalogChannel(601, "uuid-601", 601.0, "Local News 24", "news24", 1, 30, null, null)]);

    private static async Task RebuildSportsAsync(WebApplicationFactory<Program> factory)
    {
        var gameIndex = factory.Services.GetRequiredService<GameIndex>();
        var index = await gameIndex.RebuildAsync();
        Assert.NotNull(index);

        var scheduleCatalog = factory.Services.GetRequiredService<ScheduleCatalog>();
        var snapshot = await scheduleCatalog.BuildAsync();
        Assert.NotNull(snapshot);
    }

    private WebApplicationFactory<Program> CreateFactory(
        FakeChannelCatalog catalog,
        ISportsTeamCatalogProvider teamCatalogProvider) =>
        new WebApplicationFactory<Program>().WithWebHostBuilder(builder =>
        {
            builder.UseEnvironment("Development");
            builder.ConfigureAppConfiguration((_, configuration) =>
                configuration.AddInMemoryCollection(new Dictionary<string, string?>
                {
                    ["GRAINWAVE_SILO_BASE_URL"] = "http://127.0.0.1:8095",
                    ["GRAINWAVE_PUBLIC_URLS"] = $"http://127.0.0.1:{PublicPort}",
                    ["GRAINWAVE_ADMIN_URLS"] = $"http://127.0.0.1:{AdminPort}",
                    ["GRAINWAVE_DATA_DIR"] = _tempDir,
                    ["GRAINWAVE_DATA_KEY_FILE"] = Path.Combine(_tempDir, "data.key"),
                    ["GRAINWAVE_BACKENDS_FILE"] = _backendsFile,
                    [SportsFixtureMode.ConfigKey] = FixtureDirectory(),
                    ["GRAINWAVE_SPORTS_PRIORITY_LEAGUES"] = "nba,nfl",
                }));

            builder.ConfigureTestServices(services =>
            {
                services.RemoveAll<ISiloAccountApi>();
                services.AddSingleton<ISiloAccountApi>(new SyntheticSiloAccountApi());
                services.RemoveAll<IDispatcharrProvisioner>();
                services.AddSingleton<IDispatcharrProvisioner>(new FakeProvisioner());
                services.RemoveAll<IDispatcharrClient>();
                services.AddSingleton<IDispatcharrClient>(provider =>
                    new DispatcharrClient(
                        new HttpClient(new EmptyDispatcharrHandler()),
                        provider.GetRequiredService<ILogger<DispatcharrClient>>()));
                services.RemoveAll<IChannelCatalog>();
                services.AddSingleton<IChannelCatalog>(catalog);
                services.RemoveAll<ISportsTeamCatalogProvider>();
                services.AddSingleton(teamCatalogProvider);
                services.RemoveAll<IGameGuideSource>();
                services.AddSingleton<IGameGuideSource>(new CatalogBackedGuideSource(catalog, new DispatcharrBackendConfig[]
                {
                    new("alpha", "Alpha", "http://127.0.0.1:19191", _alphaKeyFile, 1),
                    new("beta", "Beta", "http://127.0.0.1:19192", _alphaKeyFile, 1),
                }));
                services.RemoveAll<ITeamarrEventChannelSource>();
                services.AddSingleton<ITeamarrEventChannelSource>(new EmptyTeamarrEventChannelSource());
                services.RemoveAll<TimeProvider>();
                services.AddSingleton<TimeProvider>(new FixedTimeProvider(TestNow));
                services.AddSingleton<IStartupFilter, SimulatedListenerPortStartupFilter>();
            });
        });

    private static async Task EnableUserAsync(
        WebApplicationFactory<Program> factory,
        string siloUserId,
        string username,
        string backendId)
    {
        using var adminClient = CreateClientForPort(factory, AdminPort, AdminToken);
        using var response = await adminClient.PutAsJsonAsync(
            $"/admin/api/users/{siloUserId}",
            new { username, enabled = true, backendId, streamLimit = 2 });
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
    }

    private static HttpClient CreateClientForPort(
        WebApplicationFactory<Program> factory,
        int localPort,
        string? token)
    {
        var client = factory.CreateClient();
        client.DefaultRequestHeaders.Add("X-Test-Local-Port", localPort.ToString(CultureInfo.InvariantCulture));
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

    private static string FormatKind(SportsChannelKind kind) => kind switch
    {
        SportsChannelKind.Team => "team",
        SportsChannelKind.Network => "network",
        SportsChannelKind.Matchup => "matchup",
        SportsChannelKind.Excluded => "excluded",
        _ => "none",
    };

    private static string FixtureDirectory()
    {
        var directory = new DirectoryInfo(AppContext.BaseDirectory);
        while (directory is not null)
        {
            var candidate = Path.Combine(
                directory.FullName,
                "tests",
                "Grainwave.Sports.Tests",
                "Fixtures",
                "live",
                "20261203");
            if (Directory.Exists(candidate))
            {
                return candidate;
            }

            directory = directory.Parent;
        }

        throw new DirectoryNotFoundException("Could not locate live sports fixtures.");
    }

    private string WriteBackendsFile(params DispatcharrBackendConfig[] backends)
    {
        var path = Path.Combine(_tempDir, $"backends-{Guid.NewGuid():N}.json");
        var payload = backends.Select(static backend => new
        {
            id = backend.Id,
            name = backend.Name,
            baseUrl = backend.BaseUrl,
            adminApiKeyFile = backend.AdminApiKeyFile,
            channelProfileId = backend.ChannelProfileId,
        });
        File.WriteAllText(path, JsonSerializer.Serialize(payload));
        return path;
    }

    // Legacy wire-contract DTOs (strictly OLD field set — no confirmed/label/teamId/confirmedChannelCount).
    private sealed record LegacyScheduleResponse(
        [property: JsonPropertyName("v")] int Version,
        [property: JsonPropertyName("token")] string Token,
        [property: JsonPropertyName("games")] IReadOnlyList<LegacyScheduleGame> Games);

    private sealed record LegacyScheduleGame(
        [property: JsonPropertyName("id")] string Id,
        [property: JsonPropertyName("league")] string League,
        [property: JsonPropertyName("title")] string Title,
        [property: JsonPropertyName("channelCount")] int ChannelCount,
        [property: JsonPropertyName("onNow")] bool OnNow,
        [property: JsonPropertyName("availability")] string Availability);

    private sealed record LegacyGameDetailResponse(
        [property: JsonPropertyName("game")] LegacyScheduleGame Game,
        [property: JsonPropertyName("channels")] IReadOnlyList<LegacyDetailChannel> Channels);

    private sealed record LegacyDetailChannel(
        [property: JsonPropertyName("idx")] int Idx,
        [property: JsonPropertyName("id")] string Id,
        [property: JsonPropertyName("num")] string Num,
        [property: JsonPropertyName("name")] string Name,
        [property: JsonPropertyName("source")] string Source,
        [property: JsonPropertyName("title")] string Title,
        [property: JsonPropertyName("airStartUtc")] DateTime? AirStartUtc,
        [property: JsonPropertyName("airEndUtc")] DateTime? AirEndUtc,
        [property: JsonPropertyName("onNow")] bool OnNow);

    private sealed class CatalogBackedGuideSource(
        FakeChannelCatalog catalog,
        IReadOnlyList<DispatcharrBackendConfig> backends) : IGameGuideSource
    {
        public IReadOnlyList<GameGuideChannel> GetChannels()
        {
            var list = new List<GameGuideChannel>();
            foreach (var backend in backends)
            {
                var snap = catalog.GetSnapshot(backend.Id);
                if (snap is null)
                {
                    continue;
                }

                var groups = snap.Groups.ToDictionary(g => g.Id, g => g.Name);
                foreach (var ch in snap.Channels)
                {
                    list.Add(new GameGuideChannel(
                        SportsChannelId.Encode(backend.Id, ch.Id),
                        ch.Number?.ToString("0.###", CultureInfo.InvariantCulture) ?? string.Empty,
                        ch.Name,
                        groups.GetValueOrDefault(ch.GroupId),
                        ch.TvgId));
                }
            }

            return list;
        }

        public IReadOnlyList<GameGuideProgramme> GetProgrammes(DateTimeOffset from, DateTimeOffset to)
        {
            var list = new List<GameGuideProgramme>();
            foreach (var backend in backends)
            {
                var snap = catalog.GetSnapshot(backend.Id);
                if (snap is null)
                {
                    continue;
                }

                foreach (var ch in snap.Channels)
                {
                    if (ch.Id == 7001 && ch.TvgId == "teamarr-event-401910089")
                    {
                        list.Add(new GameGuideProgramme(
                            SportsChannelId.Encode(backend.Id, ch.Id),
                            "NBA",
                            "Utah Jazz at Portland Trail Blazers",
                            null,
                            new DateTimeOffset(2026, 12, 4, 3, 0, 0, TimeSpan.Zero),
                            new DateTimeOffset(2026, 12, 4, 6, 0, 0, TimeSpan.Zero),
                            ["Sports"]));
                    }
                }
            }

            return list;
        }
    }

    private sealed class EmptyTeamarrEventChannelSource : ITeamarrEventChannelSource
    {
        public IReadOnlyList<TeamarrEventChannel> GetEventChannels() => [];
    }

    private sealed class StaticTeamCatalogProvider(SportsTeamCatalog catalog) : ISportsTeamCatalogProvider
    {
        public SportsTeamCatalog Current => catalog;

        public Task Loaded => Task.CompletedTask;

        public event EventHandler? Changed
        {
            add { }
            remove { }
        }
    }

    private sealed class FakeChannelCatalog : IChannelCatalog
    {
        private readonly ConcurrentDictionary<string, ChannelCatalogSnapshot> _snapshots = new(StringComparer.Ordinal);

        public event EventHandler<ChannelCatalogSnapshotChangedEventArgs>? SnapshotChanged;

        public void SetSnapshot(ChannelCatalogSnapshot snapshot)
        {
            _snapshots[snapshot.BackendId] = snapshot;
            SnapshotChanged?.Invoke(this, new ChannelCatalogSnapshotChangedEventArgs(snapshot.BackendId, snapshot.ETag, snapshot.RefreshedAtUtc));
        }

        public ChannelCatalogSnapshot? GetSnapshot(string backendId) =>
            _snapshots.GetValueOrDefault(backendId);

        public Task<ChannelCatalogSnapshot?> GetSnapshotAsync(string backendId, CancellationToken cancellationToken = default) =>
            Task.FromResult(_snapshots.GetValueOrDefault(backendId));

        public Task<CatalogRefreshResult> RefreshBackendAsync(string backendId, CancellationToken cancellationToken = default) =>
            Task.FromResult(new CatalogRefreshResult(
                Succeeded: _snapshots.ContainsKey(backendId),
                Snapshot: _snapshots.GetValueOrDefault(backendId),
                ErrorMessage: null));
    }

    private sealed class FixedTimeProvider(DateTimeOffset now) : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => now;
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
        public Task<SiloAccountResult> GetAccountAsync(string token, CancellationToken cancellationToken)
        {
            var result = token switch
            {
                AdminToken => SiloAccountResult.Valid(AdminAccount),
                AliceToken => SiloAccountResult.Valid(AliceAccount),
                BobToken => SiloAccountResult.Valid(BobAccount),
                _ => SiloAccountResult.Unauthorized(),
            };

            return Task.FromResult(result);
        }
    }

    private sealed class FakeProvisioner : IDispatcharrProvisioner
    {
        private int _calls;

        public Task<DispatcharrProvisionedAccount> EnsureUserAsync(
            DispatcharrEnsureUserRequest user,
            DispatcharrBackendConfig backend,
            CancellationToken cancellationToken = default)
        {
            var call = Interlocked.Increment(ref _calls);
            return Task.FromResult(new DispatcharrProvisionedAccount(
                2000 + call,
                $"grainwave_{user.SiloUserId}",
                $"synthetic-api-key-{call}",
                $"synthetic-xc-pass-{call}"));
        }

        public Task DisableUserAsync(
            DispatcharrDisableUserRequest user,
            DispatcharrBackendConfig backend,
            CancellationToken cancellationToken = default) =>
            Task.CompletedTask;
    }

    private sealed class EmptyDispatcharrHandler : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request,
            CancellationToken cancellationToken)
        {
            var path = request.RequestUri?.AbsolutePath;
            var json = path == "/api/epg/grid/" ? """{"data":[]}""" : "[]";
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(json, Encoding.UTF8, "application/json"),
            });
        }
    }
}
