// SPDX-License-Identifier: AGPL-3.0-or-later

using System.Net;
using System.Text;
using Grainwave.LiveGateway.Configuration;
using Grainwave.LiveGateway.Sports;
using Grainwave.LiveGateway.Storage;
using Grainwave.Sports;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.FileProviders;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;

namespace Grainwave.LiveGateway.Tests;

public sealed class SportsTeamCatalogTests : IDisposable
{
    private readonly string _tempDir;
    private readonly string _teamsFixtureDir;

    public SportsTeamCatalogTests()
    {
        _tempDir = Path.Combine(
            Path.GetTempPath(),
            $"grainwave-sports-teams-tests-{Guid.NewGuid():N}");
        Directory.CreateDirectory(_tempDir);
        _teamsFixtureDir = FindTeamsFixtureDirectory();
    }

    [Theory]
    [InlineData("nfl", 32)]
    [InlineData("nba", 30)]
    [InlineData("wnba", 15)]
    [InlineData("nhl", 32)]
    [InlineData("mlb", 30)]
    [InlineData("mls", 30)]
    public void Parse_FixtureLeagues_ReturnExpectedTeamCounts(string leagueId, int expectedCount)
    {
        var bytes = File.ReadAllBytes(Path.Combine(_teamsFixtureDir, $"{leagueId}.json"));
        var teams = SportsTeamParser.Parse(leagueId, bytes);

        Assert.Equal(expectedCount, teams.Count);
        Assert.All(teams, t =>
        {
            Assert.Equal(leagueId, t.League);
            Assert.False(string.IsNullOrWhiteSpace(t.EspnId));
            Assert.False(string.IsNullOrWhiteSpace(t.DisplayName));
            if (t.Color is not null)
            {
                Assert.Matches("^#[0-9a-f]{6}$", t.Color);
            }

            if (t.AltColor is not null)
            {
                Assert.Matches("^#[0-9a-f]{6}$", t.AltColor);
            }
        });

        if (leagueId == "nfl")
        {
            var cardinals = Assert.Single(teams, t => t.EspnId == "22");
            Assert.Equal("Arizona Cardinals", cardinals.DisplayName);
            Assert.Equal("Cardinals", cardinals.ShortDisplayName);
            Assert.Equal("ARI", cardinals.Abbreviation);
            Assert.Equal("Arizona", cardinals.Location);
            Assert.Equal("Cardinals", cardinals.Nickname);
            Assert.Equal("#a40227", cardinals.Color);
            Assert.Equal("#ffffff", cardinals.AltColor);
            Assert.False(string.IsNullOrWhiteSpace(cardinals.Logo));
        }
    }

    [Fact]
    public void Parse_InvalidOrMissingColors_BecomeNull()
    {
        const string json = """
            {
              "sports": [{
                "leagues": [{
                  "teams": [{
                    "team": {
                      "id": "99",
                      "displayName": "Test Team",
                      "shortDisplayName": "Test",
                      "abbreviation": "TST",
                      "location": "Test",
                      "name": "Team",
                      "color": "zzzzzz",
                      "alternateColor": "123",
                      "logos": []
                    }
                  }, {
                    "team": {
                      "id": "100",
                      "displayName": "No Color Team",
                      "shortDisplayName": "No Color",
                      "abbreviation": "NCT",
                      "location": "No",
                      "name": "Color"
                    }
                  }]
                }]
              }]
            }
            """;

        var teams = SportsTeamParser.Parse("nfl", Encoding.UTF8.GetBytes(json));
        Assert.Equal(2, teams.Count);
        Assert.Null(teams[0].Color);
        Assert.Null(teams[0].AltColor);
        Assert.Null(teams[0].Logo);
        Assert.Null(teams[1].Color);
        Assert.Null(teams[1].AltColor);
        Assert.Null(teams[1].Logo);
    }

    [Fact]
    public async Task Store_RoundTripAndRevisionBumpsOnlyOnContentChange()
    {
        using var store = CreateStore("teams-store.db");
        await store.InitializeAsync();

        var empty = await store.GetSportsTeamCatalogAsync();
        Assert.Equal(0, empty.Revision);
        Assert.Empty(empty.Teams);

        var t0 = new DateTimeOffset(2026, 12, 21, 12, 0, 0, TimeSpan.Zero);
        var nfl = LoadFixtureTeams("nfl", t0);

        var first = await store.ReplaceLeagueTeamsAsync("nfl", nfl);
        Assert.True(first.Changed);
        Assert.Equal(1, first.Revision);

        var loaded = await store.GetSportsTeamCatalogAsync();
        Assert.Equal(1, loaded.Revision);
        Assert.Equal(32, loaded.Teams.Count);
        var cardinals = Assert.Single(loaded.Teams, t => t.League == "nfl" && t.EspnId == "22");
        Assert.Equal("#a40227", cardinals.Color);
        Assert.Equal(t0, cardinals.FetchedAt);

        // Same content with newer fetched_at updates timestamp without bumping revision.
        var t1 = t0.AddHours(25);
        var sameContentNewerTime = nfl.Select(t => t with { FetchedAt = t1 }).ToList();
        var second = await store.ReplaceLeagueTeamsAsync("nfl", sameContentNewerTime);
        Assert.False(second.Changed);
        Assert.Equal(1, second.Revision);

        var afterUnchanged = await store.GetSportsTeamCatalogAsync();
        Assert.Equal(1, afterUnchanged.Revision);
        Assert.Equal(t1, Assert.Single(afterUnchanged.Teams, t => t.EspnId == "22").FetchedAt);

        // Changing one team's color bumps revision.
        var modified = sameContentNewerTime
            .Select(t => t.EspnId == "22" ? t with { Color = "#97233f" } : t)
            .ToList();
        var third = await store.ReplaceLeagueTeamsAsync("nfl", modified);
        Assert.True(third.Changed);
        Assert.Equal(2, third.Revision);

        // Replacing another league keeps NFL rows intact.
        var nba = LoadFixtureTeams("nba", t1);
        var fourth = await store.ReplaceLeagueTeamsAsync("nba", nba);
        Assert.True(fourth.Changed);
        Assert.Equal(3, fourth.Revision);

        var finalCatalog = await store.GetSportsTeamCatalogAsync();
        Assert.Equal(62, finalCatalog.Teams.Count);
        Assert.Equal("#97233f", Assert.Single(finalCatalog.Teams, t => t.League == "nfl" && t.EspnId == "22").Color);
        Assert.Equal(30, finalCatalog.Teams.Count(t => t.League == "nba"));
    }

    [Fact]
    public async Task Refresh_EspnFailureForOneLeague_KeepsStoredRowsAndUpdatesOthers()
    {
        using var store = CreateStore("teams-stale.db");
        await store.InitializeAsync();

        var oldTime = new DateTimeOffset(2026, 12, 19, 12, 0, 0, TimeSpan.Zero);
        var seededNfl = LoadFixtureTeams("nfl", oldTime)
            .Select(t => t.EspnId == "22" ? t with { DisplayName = "Arizona Cardinals Seeded" } : t)
            .ToList();
        await store.ReplaceLeagueTeamsAsync("nfl", seededNfl);

        var handler = new StubHttpMessageHandler(request =>
        {
            var path = request.RequestUri?.AbsolutePath ?? string.Empty;
            if (path.Contains("/football/nfl/", StringComparison.Ordinal))
            {
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.InternalServerError));
            }

            if (path.Contains("/basketball/nba/", StringComparison.Ordinal))
            {
                return Task.FromResult(JsonResponse(File.ReadAllBytes(Path.Combine(_teamsFixtureDir, "nba.json"))));
            }

            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.NotFound));
        });

        using var schedule = new LeagueScheduleService(
            new StubHttpClientFactory(handler),
            NullLogger<LeagueScheduleService>.Instance,
            scoreboardBaseUrl: "http://espn.test");

        using var service = new SportsTeamCatalogService(
            store,
            schedule,
            SportsFixtureMode.Disabled,
            TimeProvider.System,
            NullLogger<SportsTeamCatalogService>.Instance);

        var changedCount = 0;
        service.Changed += (_, _) => Interlocked.Increment(ref changedCount);

        await service.LoadFromStoreAsync();
        Assert.Equal(1, changedCount);
        Assert.Equal(32, service.Current.Teams.Count);

        var targets = Leagues.Resolve(["nfl", "nba"]);
        await service.RefreshFromEspnAsync(targets);

        Assert.Equal(2, changedCount);
        Assert.Equal(2, service.Current.Revision);
        Assert.Equal(32, service.Current.Teams.Count(t => t.League == "nfl"));
        Assert.Equal(30, service.Current.Teams.Count(t => t.League == "nba"));

        // NFL kept its stored row on failure.
        var cardinals = Assert.Single(service.Current.Teams, t => t.League == "nfl" && t.EspnId == "22");
        Assert.Equal("Arizona Cardinals Seeded", cardinals.DisplayName);
    }

    [Fact]
    public async Task FixtureMode_LoadsFromFixturesWithoutNetwork()
    {
        using var store = CreateStore("teams-fixture.db");
        await store.InitializeAsync();

        var requestCount = 0;
        var handler = new StubHttpMessageHandler(_ =>
        {
            Interlocked.Increment(ref requestCount);
            throw new InvalidOperationException("Network must not be called in fixture mode.");
        });

        var config = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                [SportsFixtureMode.ConfigKey] = _teamsFixtureDir,
            })
            .Build();
        var fixtureMode = SportsFixtureMode.Resolve(config, new StubHostEnvironment(SportsFixtureMode.AllowedEnvironment));

        using var schedule = new LeagueScheduleService(
            new StubHttpClientFactory(handler),
            NullLogger<LeagueScheduleService>.Instance,
            scoreboardBaseUrl: "http://espn.test");

        using var service = new SportsTeamCatalogService(
            store,
            schedule,
            fixtureMode,
            TimeProvider.System,
            NullLogger<SportsTeamCatalogService>.Instance);

        using var hosted = new SportsTeamCatalogHostedService(
            service,
            TimeProvider.System,
            NullLogger<SportsTeamCatalogHostedService>.Instance);

        await hosted.StartAsync(CancellationToken.None);
        await service.Loaded.WaitAsync(TimeSpan.FromSeconds(5));
        await hosted.ExecuteTask!.WaitAsync(TimeSpan.FromSeconds(5));
        await hosted.StopAsync(CancellationToken.None);

        Assert.Equal(0, requestCount);
        Assert.Equal(169, service.Current.Teams.Count);
        Assert.Equal(6, service.Current.Revision);
        Assert.Equal("#a40227", Assert.Single(service.Current.Teams, t => t.League == "nfl" && t.EspnId == "22").Color);
    }

    [Fact]
    public async Task Loaded_CompletesAfterSqliteReadEvenWhenEspnIsUnreachable()
    {
        using var store = CreateStore("teams-loaded.db");
        await store.InitializeAsync();

        var oldTime = new DateTimeOffset(2026, 12, 19, 12, 0, 0, TimeSpan.Zero);
        await store.ReplaceLeagueTeamsAsync("nfl", LoadFixtureTeams("nfl", oldTime));

        var unblockEspn = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var handler = new StubHttpMessageHandler(async request =>
        {
            await unblockEspn.Task;
            throw new HttpRequestException("ESPN unreachable");
        });

        using var schedule = new LeagueScheduleService(
            new StubHttpClientFactory(handler),
            NullLogger<LeagueScheduleService>.Instance,
            scoreboardBaseUrl: "http://espn.test");

        using var service = new SportsTeamCatalogService(
            store,
            schedule,
            SportsFixtureMode.Disabled,
            TimeProvider.System,
            NullLogger<SportsTeamCatalogService>.Instance);

        using var hosted = new SportsTeamCatalogHostedService(
            service,
            TimeProvider.System,
            NullLogger<SportsTeamCatalogHostedService>.Instance);

        await hosted.StartAsync(CancellationToken.None);
        try
        {
            // Loaded completes immediately after SQLite read while ESPN is still blocked.
            await service.Loaded.WaitAsync(TimeSpan.FromSeconds(5));
            Assert.Equal(32, service.Current.Teams.Count);
            Assert.Equal(1, service.Current.Revision);
        }
        finally
        {
            unblockEspn.TrySetResult();
            await hosted.StopAsync(CancellationToken.None);
        }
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
                // Best-effort temp cleanup.
            }
        }
    }

    private SqliteStore CreateStore(string dbName)
    {
        var keyPath = Path.Combine(_tempDir, $"{dbName}.key");
        var protector = new SecretProtector(new DataKeyProvider(Options.Create(new GatewayOptions
        {
            SiloBaseUrl = "http://127.0.0.1:8095",
            DataDir = _tempDir,
            DataKeyFile = keyPath,
        })));
        return new SqliteStore(Path.Combine(_tempDir, dbName), protector, TimeProvider.System);
    }

    private IReadOnlyList<StoredSportsTeam> LoadFixtureTeams(string leagueId, DateTimeOffset fetchedAt)
    {
        var bytes = File.ReadAllBytes(Path.Combine(_teamsFixtureDir, $"{leagueId}.json"));
        return SportsTeamParser.Parse(leagueId, bytes)
            .Select(t => new StoredSportsTeam(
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
                fetchedAt))
            .ToList();
    }

    private static string FindTeamsFixtureDirectory()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null)
        {
            var candidate = Path.Combine(
                dir.FullName,
                "tests",
                "Grainwave.Sports.Tests",
                "Fixtures",
                "teams",
                "20261221");
            if (Directory.Exists(candidate))
            {
                return candidate;
            }

            dir = dir.Parent;
        }

        throw new DirectoryNotFoundException("Could not locate tests/Grainwave.Sports.Tests/Fixtures/teams/20261221.");
    }

    private static HttpResponseMessage JsonResponse(byte[] bytes) => new(HttpStatusCode.OK)
    {
        Content = new ByteArrayContent(bytes)
        {
            Headers = { { "Content-Type", "application/json" } },
        },
    };

    private sealed class StubHttpClientFactory(HttpMessageHandler handler) : IHttpClientFactory
    {
        public HttpClient CreateClient(string name) => new(handler, disposeHandler: false);
    }

    private sealed class StubHttpMessageHandler(
        Func<HttpRequestMessage, Task<HttpResponseMessage>> responder) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request,
            CancellationToken cancellationToken)
            => responder(request);
    }

    private sealed class StubHostEnvironment(string environmentName) : IHostEnvironment
    {
        public string EnvironmentName { get; set; } = environmentName;
        public string ApplicationName { get; set; } = "Grainwave.LiveGateway.Tests";
        public string ContentRootPath { get; set; } = Directory.GetCurrentDirectory();
        public IFileProvider ContentRootFileProvider { get; set; } = new NullFileProvider();
    }
}
