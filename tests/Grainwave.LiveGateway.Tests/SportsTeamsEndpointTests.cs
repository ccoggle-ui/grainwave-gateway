// SPDX-License-Identifier: AGPL-3.0-or-later

using System.Collections.Concurrent;
using System.Globalization;
using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using Grainwave.LiveGateway.Auth;
using Grainwave.LiveGateway.Backends;
using Grainwave.LiveGateway.Catalog;
using Grainwave.LiveGateway.Endpoints;
using Grainwave.LiveGateway.Provisioning;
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
using Microsoft.Extensions.Logging;

namespace Grainwave.LiveGateway.Tests;

public sealed class SportsTeamsEndpointTests : IDisposable
{
    private const int PublicPort = 18996;
    private const int AdminPort = 18997;

    private const string TeamsPath = "/livetv/api/v1/sports/teams";
    private const string JazzPath = TeamsPath + "/nba/26?tz=UTC";
    private const string FollowsPath = "/livetv/api/v1/me/follows";

    private const string AdminToken = "synthetic-teams-admin-token";
    private const string AliceToken = "synthetic-teams-alice-token";
    private const string BobToken = "synthetic-teams-bob-token";

    private static readonly SiloAccount AdminAccount = new("7", "root", "admin", null);
    private static readonly SiloAccount AliceAccount = new("42", "alice", "user", null);
    private static readonly SiloAccount BobAccount = new("43", "bob", "user", null);

    // The fixture has Utah Jazz at Portland Trail Blazers (ESPN event 401910089) at 2026-12-04T03:00Z.
    private static readonly DateTimeOffset TestNow = new(2026, 12, 3, 12, 0, 0, TimeSpan.Zero);
    private const string JazzGameId = "espn:401910089";

    private static readonly SportsTeam UtahJazz = new(
        "nba", "26", "Utah Jazz", "Jazz", "UTAH", "Utah", "Jazz", "#4e008e", "#79a3dc",
        "https://a.espncdn.com/i/teamlogos/nba/500/utah.png");
    private static readonly SportsTeam PortlandTrailBlazers = new(
        "nba", "22", "Portland Trail Blazers", "Trail Blazers", "POR", "Portland", "Trail Blazers", null, null, null);

    // Shares its ESPN id with Utah Jazz.
    private static readonly SportsTeam SeattleSeahawks = new(
        "nfl", "26", "Seattle Seahawks", "Seahawks", "SEA", "Seattle", "Seahawks", null, null, null);

    private static readonly SportsTeam[] AllTeams = [UtahJazz, PortlandTrailBlazers, SeattleSeahawks];

    private readonly string _tempDir;
    private readonly string _alphaKeyFile;
    private readonly string _backendsFile;
    private readonly FakeChannelCatalog _catalog = new();
    private readonly MutableTeamCatalogProvider _teams = new(new SportsTeamCatalog(1, AllTeams));

    public SportsTeamsEndpointTests()
    {
        _tempDir = Path.Combine(
            Path.GetTempPath(),
            $"grainwave-sports-teams-endpoint-tests-{Guid.NewGuid():N}");
        Directory.CreateDirectory(_tempDir);
        _alphaKeyFile = Path.Combine(_tempDir, "alpha-admin.key");
        File.WriteAllText(_alphaKeyFile, "synthetic-alpha-admin-key-0001\n");
        _backendsFile = WriteBackendsFile(
            new DispatcharrBackendConfig("alpha", "Alpha", "http://127.0.0.1:19191", _alphaKeyFile, 1),
            new DispatcharrBackendConfig("beta", "Beta", "http://127.0.0.1:19192", _alphaKeyFile, 1));
        _catalog.SetSnapshot(BuildAlphaSnapshot("alpha-etag-1"));
        _catalog.SetSnapshot(BuildBetaSnapshot("beta-etag-1"));
    }

    [Fact]
    public async Task TwoBackends_NeverSeeEachOthersTeamChannels()
    {
        using var factory = await StartAsync();
        using var alice = CreateClientForPort(factory, PublicPort, AliceToken);
        using var bob = CreateClientForPort(factory, PublicPort, BobToken);

        using var aliceTeams = await GetJsonAsync(alice, TeamsPath);
        Assert.Equal(1, FindTeam(aliceTeams, "nba", "26").GetProperty("channelCount").GetInt32());
        Assert.Equal(0, FindTeam(aliceTeams, "nba", "22").GetProperty("channelCount").GetInt32());

        using var bobTeams = await GetJsonAsync(bob, TeamsPath);
        Assert.Equal(0, FindTeam(bobTeams, "nba", "26").GetProperty("channelCount").GetInt32());
        Assert.Equal(1, FindTeam(bobTeams, "nba", "22").GetProperty("channelCount").GetInt32());

        using var aliceJazz = await GetJsonAsync(alice, JazzPath);
        var channel = Assert.Single(aliceJazz.RootElement.GetProperty("channels").EnumerateArray());
        Assert.Equal("alpha:501", channel.GetProperty("id").GetString());

        using var bobJazz = await GetJsonAsync(bob, JazzPath);
        Assert.Empty(bobJazz.RootElement.GetProperty("channels").EnumerateArray());
        var bobGame = Assert.Single(bobJazz.RootElement.GetProperty("games").EnumerateArray());
        Assert.Equal(JazzGameId, bobGame.GetProperty("id").GetString());
        Assert.DoesNotContain("alpha:", bobJazz.RootElement.GetRawText(), StringComparison.Ordinal);
    }

    [Fact]
    public async Task Responses_CarryTeamChannelAndGameFields()
    {
        using var factory = await StartAsync();
        using var alice = CreateClientForPort(factory, PublicPort, AliceToken);

        using var list = await GetJsonAsync(alice, TeamsPath);
        Assert.Equal(
            SportsTeamCatalogService.CatalogLeagues.Select(static league => league.Id),
            list.RootElement.GetProperty("leagues").EnumerateArray().Select(static l => l.GetProperty("id").GetString()));
        const string expectedTeam =
            """{"id":"26","league":"nba","name":"Utah Jazz","shortName":"Jazz","abbr":"UTAH","location":"Utah","logo":"https://a.espncdn.com/combiner/i?img=/i/teamlogos/nba/500/utah.png&w=64&h=64","logoLarge":"https://a.espncdn.com/combiner/i?img=/i/teamlogos/nba/500/utah.png&w=160&h=160","logoDark":"https://a.espncdn.com/combiner/i?img=/i/teamlogos/nba/500-dark/utah.png&w=160&h=160","color":"#4e008e","altColor":"#79a3dc","followed":false,"channelCount":1}""";
        AssertJsonEqual(expectedTeam, FindTeam(list, "nba", "26"));

        using var detail = await GetJsonAsync(alice, JazzPath);
        AssertJsonEqual(expectedTeam, detail.RootElement.GetProperty("team"));
        AssertJsonEqual(
            """[{"id":"alpha:501","num":"501","name":"NBA: Utah Jazz (KJZZ)","label":"(KJZZ)","logo":"/livetv/api/v1/logos/alpha/7"}]""",
            detail.RootElement.GetProperty("channels"));

        // The game is the one the schedule route sends.
        using var schedule = await GetJsonAsync(alice, "/livetv/api/v1/sports/schedule?days=8&tz=UTC");
        var scheduled = schedule.RootElement.GetProperty("games").EnumerateArray()
            .Single(static game => game.GetProperty("id").GetString() == JazzGameId);
        AssertJsonEqual(
            scheduled.GetRawText(),
            Assert.Single(detail.RootElement.GetProperty("games").EnumerateArray()));
    }

    [Fact]
    public async Task TeamWithoutChannelsOrGames_ReturnsEmptyLists_AndUnknownTeamsReturn404()
    {
        using var factory = await StartAsync();
        using var alice = CreateClientForPort(factory, PublicPort, AliceToken);

        using var seahawks = await GetJsonAsync(alice, $"{TeamsPath}/nfl/26");
        Assert.Equal("Seattle Seahawks", seahawks.RootElement.GetProperty("team").GetProperty("name").GetString());
        Assert.Empty(seahawks.RootElement.GetProperty("channels").EnumerateArray());

        foreach (var path in new[] { "/nba/9999", "/nfl/22", "/cricket/26" })
        {
            using var response = await alice.GetAsync(TeamsPath + path);
            Assert.Equal(HttpStatusCode.NotFound, response.StatusCode);
        }

        using var badZone = await alice.GetAsync($"{TeamsPath}/nba/26?tz=Not/AZone");
        Assert.Equal(HttpStatusCode.BadRequest, badZone.StatusCode);
    }

    [Fact]
    public async Task BeforeTheCatalogueIsLoaded_BothRoutesAnswerLikeTheScheduleRoute()
    {
        _teams.Current = new SportsTeamCatalog(0, []);
        using var factory = CreateFactory(_catalog, _teams);
        await EnableUserAsync(factory, "42", "alice", "alpha");
        using var alice = CreateClientForPort(factory, PublicPort, AliceToken);

        foreach (var path in new[] { TeamsPath, JazzPath })
        {
            using var response = await alice.GetAsync(path);
            Assert.Equal(HttpStatusCode.ServiceUnavailable, response.StatusCode);
            using var problem = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
            Assert.Equal(GatewayProblemCodes.SportsNotReady, problem.RootElement.GetProperty("code").GetString());
        }
    }

    [Theory]
    [InlineData(TeamsPath)]
    [InlineData(JazzPath)]
    public async Task ETag_Returns304_AndChangesWithFollowsOverridesCatalogueAndChannels(string path)
    {
        using var factory = await StartAsync();
        using var alice = CreateClientForPort(factory, PublicPort, AliceToken);
        using var admin = CreateClientForPort(factory, AdminPort, AdminToken);

        var etags = new List<string> { await GetETagAsync(alice, path) };
        await AssertNotModifiedAsync(alice, path, etags[^1]);

        async Task AssertChangedAsync()
        {
            var next = await GetETagAsync(alice, path);
            Assert.DoesNotContain(next, etags);
            etags.Add(next);
            await AssertNotModifiedAsync(alice, path, next);
        }

        await FollowAsync(alice, "22", "nba");
        await AssertChangedAsync();

        using (var put = new HttpRequestMessage(HttpMethod.Put, "/admin/api/backends/alpha/sports-channels"))
        {
            put.Headers.IfMatch.Add(new EntityTagHeaderValue("\"0\""));
            put.Content = JsonContent.Create(new { overrides = new[] { new { channelId = "alpha:501", kind = "excluded" } } });
            using var putResponse = await admin.SendAsync(put);
            Assert.Equal(HttpStatusCode.OK, putResponse.StatusCode);
        }

        await AssertChangedAsync();
        using (var teams = await GetJsonAsync(alice, TeamsPath))
        {
            Assert.Equal(0, FindTeam(teams, "nba", "26").GetProperty("channelCount").GetInt32());
        }

        _teams.Current = new SportsTeamCatalog(2, AllTeams);
        await AssertChangedAsync();

        _catalog.SetSnapshot(BuildAlphaSnapshot("alpha-etag-2"));
        await AssertChangedAsync();
    }

    [Fact]
    public async Task TeamDetailETag_ChangesWithTimeZoneAndScheduleBuild()
    {
        using var factory = await StartAsync();
        using var alice = CreateClientForPort(factory, PublicPort, AliceToken);

        var utc = await GetETagAsync(alice, JazzPath);
        Assert.NotEqual(utc, await GetETagAsync(alice, $"{TeamsPath}/nba/26?tz=America/Denver"));

        await RebuildSportsAsync(factory);
        Assert.NotEqual(utc, await GetETagAsync(alice, JazzPath));
    }

    [Theory]
    [InlineData("utah-jazz", "26")]
    [InlineData("26", "utah-jazz")]
    public async Task FollowAndUnfollow_TreatSlugAndIdAsTheSameTeam(string followKey, string unfollowKey)
    {
        using var factory = await StartAsync();
        await SeedStoredTeamsAsync(factory);
        using var alice = CreateClientForPort(factory, PublicPort, AliceToken);
        using var bob = CreateClientForPort(factory, PublicPort, BobToken);

        await FollowAsync(alice, "26", "nfl");
        await FollowAsync(alice, followKey, "nba");
        using (var both = await FollowAsync(alice, unfollowKey, "nba"))
        {
            Assert.Equal([("26", "nfl"), ("26", "nba")], ReadFollows(both));
        }

        using (var teams = await GetJsonAsync(alice, TeamsPath))
        {
            Assert.True(FindTeam(teams, "nba", "26").GetProperty("followed").GetBoolean());
            Assert.False(FindTeam(teams, "nba", "22").GetProperty("followed").GetBoolean());
        }

        using (var bobJazz = await GetJsonAsync(bob, JazzPath))
        {
            Assert.False(bobJazz.RootElement.GetProperty("team").GetProperty("followed").GetBoolean());
        }

        using var delete = await alice.DeleteAsync($"{FollowsPath}?teamKey={unfollowKey}&league=nba");
        Assert.Equal(HttpStatusCode.OK, delete.StatusCode);
        using var left = JsonDocument.Parse(await delete.Content.ReadAsStringAsync());
        Assert.Equal([("26", "nfl")], ReadFollows(left));

        using var jazz = await GetJsonAsync(alice, JazzPath);
        Assert.False(jazz.RootElement.GetProperty("team").GetProperty("followed").GetBoolean());
    }

    [Fact]
    public async Task CurrentApp_FollowsThenUnfollowsATeamItReadFromTheSchedule()
    {
        using var factory = await StartAsync();
        await SeedStoredTeamsAsync(factory);
        using var alice = CreateClientForPort(factory, PublicPort, AliceToken);

        // The app keys a follow by the game's espnId, and decides between follow and unfollow by
        // looking for that exact key in the follows it read.
        string teamKey;
        using (var schedule = await GetJsonAsync(alice, "/livetv/api/v1/sports/schedule?days=8&tz=UTC"))
        {
            teamKey = schedule.RootElement.GetProperty("games").EnumerateArray()
                .Single(static game => game.GetProperty("id").GetString() == JazzGameId)
                .GetProperty("away").GetProperty("espnId").GetString()!;
        }

        var etag = await GetETagAsync(alice, FollowsPath);
        using (var post = new HttpRequestMessage(HttpMethod.Post, FollowsPath))
        {
            post.Headers.TryAddWithoutValidation("If-Match", etag);
            post.Content = new StringContent(
                $$"""{"teamKey":"{{teamKey}}","league":"nba"}""",
                Encoding.UTF8,
                "application/json");
            using var response = await alice.SendAsync(post);
            Assert.Equal(HttpStatusCode.OK, response.StatusCode);
            using var body = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
            Assert.Equal([(teamKey, "nba")], ReadFollows(body));
            etag = response.Headers.ETag!.ToString();
        }

        using var delete = new HttpRequestMessage(HttpMethod.Delete, $"{FollowsPath}?teamKey={teamKey}&league=nba");
        delete.Headers.TryAddWithoutValidation("If-Match", etag);
        using var deleted = await alice.SendAsync(delete);
        Assert.Equal(HttpStatusCode.OK, deleted.StatusCode);
        using var empty = JsonDocument.Parse(await deleted.Content.ReadAsStringAsync());
        Assert.Empty(ReadFollows(empty));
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

    private async Task<WebApplicationFactory<Program>> StartAsync()
    {
        var factory = CreateFactory(_catalog, _teams);

        // A background build between two requests would change the team ETag.
        await factory.Services.GetRequiredService<GameIndexHostedService>().StopAsync(CancellationToken.None);
        await factory.Services.GetRequiredService<SportsCatalogRefresher>().StopAsync(CancellationToken.None);

        await EnableUserAsync(factory, "42", "alice", "alpha");
        await EnableUserAsync(factory, "43", "bob", "beta");
        await RebuildSportsAsync(factory);
        return factory;
    }

    private static async Task SeedStoredTeamsAsync(WebApplicationFactory<Program> factory)
    {
        var store = factory.Services.GetRequiredService<ISportsTeamStore>();
        foreach (var league in AllTeams.GroupBy(static team => team.League))
        {
            await store.ReplaceLeagueTeamsAsync(
                league.Key,
                league.Select(static t => new StoredSportsTeam(
                    t.League,
                    t.EspnId,
                    t.DisplayName,
                    t.ShortDisplayName,
                    t.Abbreviation,
                    t.Location,
                    t.Nickname,
                    t.Color,
                    t.AltColor,
                    t.Logo,
                    TestNow)).ToList());
        }
    }

    private static async Task<JsonDocument> GetJsonAsync(HttpClient client, string path)
    {
        using var response = await client.GetAsync(path);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        return JsonDocument.Parse(await response.Content.ReadAsStringAsync());
    }

    private static async Task<string> GetETagAsync(HttpClient client, string path)
    {
        using var response = await client.GetAsync(path);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.True(response.Headers.CacheControl!.Private);
        Assert.True(response.Headers.CacheControl.NoCache);
        return response.Headers.ETag!.ToString();
    }

    private static async Task AssertNotModifiedAsync(HttpClient client, string path, string etag)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, path);
        request.Headers.TryAddWithoutValidation("If-None-Match", etag);
        using var response = await client.SendAsync(request);
        Assert.Equal(HttpStatusCode.NotModified, response.StatusCode);
        Assert.Equal(etag, response.Headers.ETag!.ToString());
    }

    private static async Task<JsonDocument> FollowAsync(HttpClient client, string teamKey, string league)
    {
        using var response = await client.PostAsJsonAsync(FollowsPath, new { teamKey, league });
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        return JsonDocument.Parse(await response.Content.ReadAsStringAsync());
    }

    private static List<(string, string)> ReadFollows(JsonDocument document) =>
        document.RootElement.GetProperty("follows").EnumerateArray()
            .Select(static f => (f.GetProperty("teamKey").GetString()!, f.GetProperty("league").GetString()!))
            .ToList();

    private static JsonElement FindTeam(JsonDocument document, string league, string id) =>
        document.RootElement.GetProperty("leagues").EnumerateArray()
            .Single(l => l.GetProperty("id").GetString() == league)
            .GetProperty("teams").EnumerateArray()
            .Single(t => t.GetProperty("id").GetString() == id);

    private static void AssertJsonEqual(string expected, JsonElement actual)
    {
        using var document = JsonDocument.Parse(expected);
        Assert.True(
            JsonElement.DeepEquals(document.RootElement, actual),
            $"Expected: {expected}\nActual:   {actual.GetRawText()}");
    }

    private static ChannelCatalogSnapshot BuildAlphaSnapshot(string etag) =>
        new(
            "alpha",
            etag,
            TestNow,
            stale: false,
            groups: [new CatalogGroup(10, "NBA", Order: 1, ChannelCount: 2)],
            channels:
            [
                new(501, "uuid-501", 501.0, "NBA: Utah Jazz (KJZZ)", "utah-jazz.nba", 1, 10, 7, "/livetv/api/v1/logos/alpha/7"),
                new(502, "uuid-502", 502.0, "ESPN HD", "espn.us", 2, 10, null, null),
            ]);

    private static ChannelCatalogSnapshot BuildBetaSnapshot(string etag) =>
        new(
            "beta",
            etag,
            TestNow,
            stale: false,
            groups: [new CatalogGroup(30, "NBA", Order: 1, ChannelCount: 1)],
            channels: [new(601, "uuid-601", 601.0, "NBA: Portland Trail Blazers", "portland-trail-blazers.nba", 1, 30, null, null)]);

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
                services.AddSingleton<IGameGuideSource>(new CatalogGuideSource(catalog));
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

    private sealed class CatalogGuideSource(FakeChannelCatalog catalog) : IGameGuideSource
    {
        public IReadOnlyList<GameGuideChannel> GetChannels() =>
            new[] { "alpha", "beta" }
                .Select(catalog.GetSnapshot)
                .OfType<ChannelCatalogSnapshot>()
                .SelectMany(static snapshot => snapshot.Channels.Select(channel => new GameGuideChannel(
                    SportsChannelId.Encode(snapshot.BackendId, channel.Id),
                    channel.Number?.ToString("0.###", CultureInfo.InvariantCulture) ?? string.Empty,
                    channel.Name,
                    snapshot.Groups.First(group => group.Id == channel.GroupId).Name,
                    channel.TvgId)))
                .ToList();

        public IReadOnlyList<GameGuideProgramme> GetProgrammes(DateTimeOffset from, DateTimeOffset to) => [];
    }

    private sealed class EmptyTeamarrEventChannelSource : ITeamarrEventChannelSource
    {
        public IReadOnlyList<TeamarrEventChannel> GetEventChannels() => [];
    }

    private sealed class MutableTeamCatalogProvider(SportsTeamCatalog catalog) : ISportsTeamCatalogProvider
    {
        public SportsTeamCatalog Current { get; set; } = catalog;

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
