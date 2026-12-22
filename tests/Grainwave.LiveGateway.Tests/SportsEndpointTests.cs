// SPDX-License-Identifier: AGPL-3.0-or-later
using System.Diagnostics;
using System.Globalization;
using System.Net;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using Grainwave.LiveGateway.Auth;
using Grainwave.LiveGateway.Backends;
using Grainwave.LiveGateway.Catalog;
using Grainwave.LiveGateway.Provisioning;
using Grainwave.LiveGateway.Sports;
using Grainwave.Sports;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace Grainwave.LiveGateway.Tests;

/// <summary>
/// Task 29 sports API contract: the v2 schedule shape, per-backend channel visibility, the
/// priority-league ordering, the follows integration, the fourteen-day calendar cap, the
/// thirty-second per-backend schedule cache, the 404 for an unknown game id and the
/// development-only fixture mode.
/// </summary>
public sealed class SportsEndpointTests : IDisposable
{
    private const int PublicPort = 18996;
    private const int AdminPort = 18997;

    private const string AdminToken = "synthetic-admin-token";
    private const string AliceToken = "synthetic-alice-token";
    private const string BobToken = "synthetic-bob-token";

    private const string ScheduleDate = "2026-12-03";
    private const string FixtureTimeZone = "UTC";

    private static readonly SiloAccount AdminAccount = new("7", "root", "admin", null);
    private static readonly SiloAccount AliceAccount = new("42", "alice", "user", null);
    private static readonly SiloAccount BobAccount = new("43", "bob", "user", null);

    /// <summary>The instant the task 27 capture was taken; the fixture windows are built around it.</summary>
    private static readonly DateTimeOffset FixtureNow = new(2026, 12, 3, 1, 31, 43, TimeSpan.Zero);

    private readonly string _tempDir = CreateTempDir();
    private readonly string _alphaKeyFile;
    private readonly string _backendsFile;

    public SportsEndpointTests()
    {
        _alphaKeyFile = Path.Combine(_tempDir, "alpha-admin.key");
        File.WriteAllText(_alphaKeyFile, "synthetic-alpha-admin-key-0001\n");
        _backendsFile = WriteBackendsFile(
            new DispatcharrBackendConfig("alpha", "Alpha", "http://127.0.0.1:19191", _alphaKeyFile, 1),
            new DispatcharrBackendConfig("beta", "Beta", "http://127.0.0.1:19192", _alphaKeyFile, 1));
    }

    [Fact]
    public async Task Schedule_ReturnsTheV2Shape_WithTheCallersBackendChannelsOnly()
    {
        using var factory = CreateFactory();
        await EnableUserAsync(factory, "42", "alice", "alpha");
        await EnableUserAsync(factory, "43", "bob", "beta");
        await WarmAsync(factory);

        using var aliceClient = CreateClientForPort(factory, PublicPort, AliceToken);
        using var bobClient = CreateClientForPort(factory, PublicPort, BobToken);

        using var response = await aliceClient.GetAsync(ScheduleUrl());
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal("application/json", response.Content.Headers.ContentType?.MediaType);
        using var document = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        var root = document.RootElement;

        Assert.Equal(2, root.GetProperty("v").GetInt32());
        var token = root.GetProperty("token").GetString();
        Assert.NotNull(token);
        Assert.Equal(32, token!.Length);
        Assert.Equal(FixtureNow, root.GetProperty("now").GetDateTimeOffset());
        Assert.Equal(FixtureTimeZone, root.GetProperty("tz").GetString());
        Assert.False(string.IsNullOrWhiteSpace(root.GetProperty("enrichment").GetString()));

        var sports = root.GetProperty("sports").EnumerateArray().ToList();
        Assert.NotEmpty(sports);
        foreach (var sport in sports)
        {
            Assert.False(string.IsNullOrWhiteSpace(sport.GetProperty("id").GetString()));
            Assert.False(string.IsNullOrWhiteSpace(sport.GetProperty("name").GetString()));
            Assert.NotEmpty(sport.GetProperty("leagues").EnumerateArray());
        }

        var games = root.GetProperty("games").EnumerateArray().ToList();
        Assert.NotEmpty(games);
        foreach (var game in games)
        {
            Assert.False(string.IsNullOrWhiteSpace(game.GetProperty("id").GetString()));
            Assert.False(string.IsNullOrWhiteSpace(game.GetProperty("league").GetString()));
            Assert.False(string.IsNullOrWhiteSpace(game.GetProperty("leagueName").GetString()));
            Assert.False(string.IsNullOrWhiteSpace(game.GetProperty("title").GetString()));
            Assert.False(string.IsNullOrWhiteSpace(game.GetProperty("kind").GetString()));
            Assert.False(string.IsNullOrWhiteSpace(game.GetProperty("state").GetString()));
            Assert.False(string.IsNullOrWhiteSpace(game.GetProperty("availability").GetString()));
            Assert.Equal(ScheduleDate, game.GetProperty("day").GetString());
            Assert.True(game.TryGetProperty("channelCount", out _));
            Assert.True(game.TryGetProperty("followed", out _));
            Assert.True(game.TryGetProperty("onNow", out _));
            Assert.True(game.TryGetProperty("startUtc", out _));
        }

        var gameWithChannels = games.FirstOrDefault(game => game.GetProperty("channelCount").GetInt32() > 0);
        Assert.True(gameWithChannels.ValueKind == JsonValueKind.Object, "the fixture must match at least one game to a channel");
        var gameId = gameWithChannels.GetProperty("id").GetString();

        using var aliceDetail = await aliceClient.GetAsync($"/livetv/api/v1/sports/games/{Uri.EscapeDataString(gameId!)}?tz={FixtureTimeZone}");
        Assert.Equal(HttpStatusCode.OK, aliceDetail.StatusCode);
        using var aliceDocument = JsonDocument.Parse(await aliceDetail.Content.ReadAsStringAsync());
        var aliceChannels = aliceDocument.RootElement.GetProperty("channels").EnumerateArray().ToList();
        Assert.NotEmpty(aliceChannels);
        Assert.All(aliceChannels, channel => Assert.StartsWith("alpha:", channel.GetProperty("id").GetString(), StringComparison.Ordinal));
        Assert.Equal(gameId, aliceDocument.RootElement.GetProperty("game").GetProperty("id").GetString());

        using var bobDetail = await bobClient.GetAsync($"/livetv/api/v1/sports/games/{Uri.EscapeDataString(gameId!)}?tz={FixtureTimeZone}");
        Assert.Equal(HttpStatusCode.OK, bobDetail.StatusCode);
        using var bobDocument = JsonDocument.Parse(await bobDetail.Content.ReadAsStringAsync());
        var bobChannels = bobDocument.RootElement.GetProperty("channels").EnumerateArray().ToList();
        Assert.NotEmpty(bobChannels);
        Assert.All(bobChannels, channel => Assert.StartsWith("beta:", channel.GetProperty("id").GetString(), StringComparison.Ordinal));

        // Same channels, different backends: the numbers line up, the ids never cross over.
        Assert.Equal(
            aliceChannels.Select(channel => channel.GetProperty("num").GetString()),
            bobChannels.Select(channel => channel.GetProperty("num").GetString()));
    }

    [Fact]
    public async Task Schedule_PutsPriorityLeaguesFirst_AndMarksTheCallersFollowedTeam()
    {
        using var factory = CreateFactory();
        await EnableUserAsync(factory, "42", "alice", "alpha");
        await WarmAsync(factory);

        using var client = CreateClientForPort(factory, PublicPort, AliceToken);

        JsonElement firstGame;
        using (var initial = await client.GetAsync(ScheduleUrl()))
        {
            Assert.Equal(HttpStatusCode.OK, initial.StatusCode);
            using var document = JsonDocument.Parse(await initial.Content.ReadAsStringAsync());
            var games = document.RootElement.GetProperty("games").EnumerateArray().ToList();

            // GRAINWAVE_SPORTS_PRIORITY_LEAGUES is nba,nfl in this factory.
            var ranks = games
                .Select(game => game.GetProperty("league").GetString() switch
                {
                    "nba" => 0,
                    "nfl" => 1,
                    _ => int.MaxValue,
                })
                .ToList();
            Assert.Contains(games, game => game.GetProperty("league").GetString() == "nba");
            Assert.Equal(ranks.OrderBy(rank => rank), ranks);

            firstGame = games.First(game => game.GetProperty("channelCount").GetInt32() > 0).Clone();
        }

        var followedLeague = firstGame.GetProperty("league").GetString()!;
        var followedTeam = firstGame.GetProperty("home").GetProperty("name").GetString()!;
        Assert.False(firstGame.GetProperty("followed").GetBoolean());

        using (var followResponse = await client.PostAsJsonAsync(
            "/livetv/api/v1/me/follows",
            new { teamKey = followedTeam.ToLowerInvariant().Replace(' ', '-'), league = followedLeague }))
        {
            Assert.Equal(HttpStatusCode.OK, followResponse.StatusCode);
        }

        using var refreshed = await client.GetAsync(ScheduleUrl());
        Assert.Equal(HttpStatusCode.OK, refreshed.StatusCode);
        using var refreshedDocument = JsonDocument.Parse(await refreshed.Content.ReadAsStringAsync());
        var followedGame = refreshedDocument.RootElement
            .GetProperty("games")
            .EnumerateArray()
            .Single(game => game.GetProperty("id").GetString() == firstGame.GetProperty("id").GetString());
        Assert.True(followedGame.GetProperty("followed").GetBoolean());
    }

    [Fact]
    public async Task Schedule_IsCachedForThirtySeconds_AndAnswersWellUnderOneHundredMilliseconds()
    {
        using var factory = CreateFactory();
        await EnableUserAsync(factory, "42", "alice", "alpha");
        await WarmAsync(factory);

        using var client = CreateClientForPort(factory, PublicPort, AliceToken);

        using var warm = await client.GetAsync(ScheduleUrl());
        Assert.Equal(HttpStatusCode.OK, warm.StatusCode);
        Assert.NotNull(warm.Headers.CacheControl);
        Assert.True(warm.Headers.CacheControl!.Private);
        Assert.Equal(SportsScheduleResponseCache.Ttl, warm.Headers.CacheControl.MaxAge);
        var firstToken = (await warm.Content.ReadAsStringAsync()) is var body
            ? JsonDocument.Parse(body).RootElement.GetProperty("token").GetString()
            : null;

        var samples = new List<double>(20);
        for (var i = 0; i < 20; i++)
        {
            var stopwatch = Stopwatch.StartNew();
            using var response = await client.GetAsync(ScheduleUrl());
            stopwatch.Stop();
            Assert.Equal(HttpStatusCode.OK, response.StatusCode);
            samples.Add(stopwatch.Elapsed.TotalMilliseconds);
        }

        samples.Sort();
        var median = samples[samples.Count / 2];
        Assert.True(median < 100.0, $"median schedule latency was {median:F2} ms");

        using var cached = await client.GetAsync(ScheduleUrl());
        using var cachedDocument = JsonDocument.Parse(await cached.Content.ReadAsStringAsync());
        Assert.Equal(firstToken, cachedDocument.RootElement.GetProperty("token").GetString());
    }

    [Fact]
    public async Task Live_ReturnsTheDemandDrivenScoreShape()
    {
        using var factory = CreateFactory();
        await EnableUserAsync(factory, "42", "alice", "alpha");
        await WarmAsync(factory);

        using var client = CreateClientForPort(factory, PublicPort, AliceToken);
        using var response = await client.GetAsync($"/livetv/api/v1/sports/live?tz={FixtureTimeZone}");

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        using var document = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        Assert.Equal(32, document.RootElement.GetProperty("token").GetString()!.Length);
        Assert.Equal(FixtureNow, document.RootElement.GetProperty("now").GetDateTimeOffset());
        Assert.Equal(JsonValueKind.Array, document.RootElement.GetProperty("games").ValueKind);
        foreach (var game in document.RootElement.GetProperty("games").EnumerateArray())
        {
            Assert.False(string.IsNullOrWhiteSpace(game.GetProperty("id").GetString()));
            Assert.False(string.IsNullOrWhiteSpace(game.GetProperty("state").GetString()));
        }
    }

    [Fact]
    public async Task Calendar_CountsTheCallersGamesPerDay_AndCapsTheWindowAtFourteenDays()
    {
        using var factory = CreateFactory();
        await EnableUserAsync(factory, "42", "alice", "alpha");
        await WarmAsync(factory);

        using var client = CreateClientForPort(factory, PublicPort, AliceToken);

        using (var ok = await client.GetAsync($"/livetv/api/v1/sports/calendar?from=2026-12-02&to=2026-12-04&tz={FixtureTimeZone}"))
        {
            Assert.Equal(HttpStatusCode.OK, ok.StatusCode);
            using var document = JsonDocument.Parse(await ok.Content.ReadAsStringAsync());
            var root = document.RootElement;
            Assert.Equal("2026-12-02", root.GetProperty("from").GetString());
            Assert.Equal("2026-12-04", root.GetProperty("to").GetString());
            Assert.Equal(FixtureTimeZone, root.GetProperty("tz").GetString());
            var days = root.GetProperty("days").EnumerateArray().ToList();
            Assert.Equal(3, days.Count);
            Assert.Equal("2026-12-02", days[0].GetProperty("date").GetString());
            Assert.Equal("2026-12-04", days[2].GetProperty("date").GetString());
            Assert.True(days.Sum(day => day.GetProperty("games").GetInt32()) > 0);

            foreach (var day in days)
            {
                var date = day.GetProperty("date").GetString();
                using var schedule = JsonDocument.Parse(await client.GetStringAsync(
                    $"/livetv/api/v1/sports/schedule?date={date}&tz={FixtureTimeZone}"));
                Assert.Equal(schedule.RootElement.GetProperty("games").GetArrayLength(), day.GetProperty("games").GetInt32());
            }
        }

        using (var tooLong = await client.GetAsync("/livetv/api/v1/sports/calendar?from=2026-12-01&to=2026-12-15"))
        {
            Assert.Equal(HttpStatusCode.BadRequest, tooLong.StatusCode);
            Assert.Equal(GatewayProblemCodes.InvalidRequest, await ReadProblemCodeAsync(tooLong));
        }

        using (var fourteen = await client.GetAsync("/livetv/api/v1/sports/calendar?from=2026-12-01&to=2026-12-14"))
        {
            Assert.Equal(HttpStatusCode.OK, fourteen.StatusCode);
        }

        using (var inverted = await client.GetAsync("/livetv/api/v1/sports/calendar?from=2026-12-04&to=2026-12-02"))
        {
            Assert.Equal(HttpStatusCode.BadRequest, inverted.StatusCode);
        }
    }

    [Fact]
    public async Task GameDetail_UnknownId_Returns404GameNotFound_AndInvalidQueriesReturn400()
    {
        using var factory = CreateFactory();
        await EnableUserAsync(factory, "42", "alice", "alpha");
        await WarmAsync(factory);

        using var client = CreateClientForPort(factory, PublicPort, AliceToken);

        using (var missing = await client.GetAsync("/livetv/api/v1/sports/games/espn:999999999"))
        {
            Assert.Equal(HttpStatusCode.NotFound, missing.StatusCode);
            Assert.Equal(GatewayProblemCodes.GameNotFound, await ReadProblemCodeAsync(missing));
        }

        foreach (var url in new[]
                 {
                     "/livetv/api/v1/sports/schedule?date=2026-13-01",
                     "/livetv/api/v1/sports/schedule?date=2026-12-03&days=9",
                     "/livetv/api/v1/sports/schedule?date=2026-12-03&league=not-a-league",
                     "/livetv/api/v1/sports/schedule?date=2026-12-03&tz=Not/AZone",
                     "/livetv/api/v1/sports/schedule?date=2026-12-03&from=2026-12-03",
                     "/livetv/api/v1/sports/games/",
                 })
        {
            using var response = await client.GetAsync(url);
            Assert.True(
                response.StatusCode is HttpStatusCode.BadRequest or HttpStatusCode.NotFound,
                $"{url} returned {(int)response.StatusCode}");
        }
    }

    [Fact]
    public async Task GameDetailAndEnrichment_TitleOnlyGameWithNoVisibleChannels_Returns404GameNotFound()
    {
        using var factory = CreateFactory();
        await EnableUserAsync(factory, "42", "alice", "alpha");
        await EnableUserAsync(factory, "43", "bob", "beta");
        await WarmAsync(factory);

        var channelCatalog = factory.Services.GetRequiredService<IChannelCatalog>();
        var alphaSnapshot = await channelCatalog.GetSnapshotAsync("alpha");
        Assert.NotNull(alphaSnapshot);
        var alphaChannel = alphaSnapshot!.Channels[0];
        var encodedAlphaChannelId = SportsChannelId.Encode("alpha", alphaChannel.Id);

        const string titleOnlyId = "t:hiddenchan001";
        var start = FixtureNow.AddHours(1);
        var end = FixtureNow.AddHours(3);
        var titleOnlyGame = new ChannelGame(
            titleOnlyId,
            "nba",
            "Secret Exhibition",
            start,
            end,
            "Team A",
            "Team B",
            [new ChannelGameChannel(encodedAlphaChannelId, "101", alphaChannel.Name, "linear", "Secret Exhibition", start, end)]);

        var leagueSchedules = factory.Services.GetRequiredService<LeagueScheduleService>();
        var scheduleCatalog = factory.Services.GetRequiredService<ScheduleCatalog>();
        scheduleCatalog.PublishBuild(
            [titleOnlyGame],
            new EspnWindowResult([], false, leagueSchedules.GetHealth()),
            FixtureNow.UtcDateTime.AddSeconds(1));

        using var aliceClient = CreateClientForPort(factory, PublicPort, AliceToken);
        using var bobClient = CreateClientForPort(factory, PublicPort, BobToken);

        using (var aliceDetail = await aliceClient.GetAsync($"/livetv/api/v1/sports/games/{titleOnlyId}?tz={FixtureTimeZone}"))
        {
            Assert.Equal(HttpStatusCode.OK, aliceDetail.StatusCode);
        }

        using (var aliceEnrichment = await aliceClient.GetAsync($"/livetv/api/v1/sports/games/{titleOnlyId}/enrichment"))
        {
            Assert.Equal(HttpStatusCode.OK, aliceEnrichment.StatusCode);
        }

        using (var bobDetail = await bobClient.GetAsync($"/livetv/api/v1/sports/games/{titleOnlyId}?tz={FixtureTimeZone}"))
        {
            Assert.Equal(HttpStatusCode.NotFound, bobDetail.StatusCode);
            Assert.Equal(GatewayProblemCodes.GameNotFound, await ReadProblemCodeAsync(bobDetail));
        }

        using (var bobEnrichment = await bobClient.GetAsync($"/livetv/api/v1/sports/games/{titleOnlyId}/enrichment"))
        {
            Assert.Equal(HttpStatusCode.NotFound, bobEnrichment.StatusCode);
            Assert.Equal(GatewayProblemCodes.GameNotFound, await ReadProblemCodeAsync(bobEnrichment));
        }
    }

    [Fact]
    public async Task Info_AdvertisesSportsAndFixtureMode()
    {
        using var factory = CreateFactory();
        using var client = factory.CreateClient();

        using var response = await client.GetAsync("/livetv/api/v1/info");
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        using var document = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        var features = document.RootElement.GetProperty("features").EnumerateArray()
            .Select(feature => feature.GetString())
            .ToList();

        Assert.Contains("sports", features);
        Assert.Contains(SportsFixtureMode.FeatureName, features);
    }

    [Fact]
    public void FixtureMode_IsRefusedOutsideDevelopment()
    {
        using var factory = CreateFactory(environment: "Production");

        var exception = Assert.ThrowsAny<Exception>(() => factory.CreateClient());
        var message = Flatten(exception);
        Assert.Contains(SportsFixtureMode.ConfigKey, message, StringComparison.Ordinal);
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
            // Best-effort temp cleanup.
        }
    }

    private static string ScheduleUrl()
        => $"/livetv/api/v1/sports/schedule?date={ScheduleDate}&tz={FixtureTimeZone}";

    private static async Task WarmAsync(WebApplicationFactory<Program> factory)
    {
        // The hosted services rebuild in the background, which would replace the snapshot mid-test.
        await factory.Services.GetRequiredService<GameIndexHostedService>().StopAsync(CancellationToken.None);
        await factory.Services.GetRequiredService<SportsCatalogRefresher>().StopAsync(CancellationToken.None);

        var teamCatalog = factory.Services.GetService<SportsTeamCatalogService>();
        if (teamCatalog is { IsFixtureMode: true })
        {
            await teamCatalog.Loaded;
            await teamCatalog.LoadFromFixturesAsync();
        }

        var teamarr = factory.Services.GetService<TeamarrEventChannelSource>();
        if (teamarr is not null)
        {
            await teamarr.RefreshAsync();
        }

        var gameIndex = factory.Services.GetRequiredService<GameIndex>();
        var index = await gameIndex.RebuildAsync();
        Assert.NotNull(index);
        Assert.NotEmpty(index!.Games);

        var catalog = factory.Services.GetRequiredService<ScheduleCatalog>();
        var snapshot = await catalog.BuildAsync();
        Assert.NotNull(snapshot);
        Assert.NotEmpty(snapshot!.Games);
    }

    private WebApplicationFactory<Program> CreateFactory(string environment = "Development")
    {
        return new WebApplicationFactory<Program>().WithWebHostBuilder(builder =>
        {
            builder.UseEnvironment(environment);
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
                services.RemoveAll<TimeProvider>();
                services.AddSingleton<TimeProvider>(new FixedTimeProvider(FixtureNow));
                services.AddSingleton<IStartupFilter, SimulatedListenerPortStartupFilter>();
            });
        });
    }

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
            client.DefaultRequestHeaders.Add("X-Grainwave-Admin", "1");
        }

        if (token is not null)
        {
            client.DefaultRequestHeaders.Authorization = new("Bearer", token);
        }

        return client;
    }

    private static async Task<string?> ReadProblemCodeAsync(HttpResponseMessage response)
    {
        using var document = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        return document.RootElement.TryGetProperty("code", out var code) ? code.GetString() : null;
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

        throw new DirectoryNotFoundException(
            "Could not locate the task 27 live sports fixtures (tests/Grainwave.Sports.Tests/Fixtures/live/20261203).");
    }

    private static string Flatten(Exception? exception)
    {
        var builder = new StringBuilder();
        while (exception is not null)
        {
            builder.AppendLine(exception.Message);
            exception = exception is AggregateException aggregate
                ? aggregate.InnerExceptions.FirstOrDefault()
                : exception.InnerException;
        }

        return builder.ToString();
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

    private static string CreateTempDir()
    {
        var directory = Path.Combine(Path.GetTempPath(), $"grainwave-sports-endpoint-tests-{Guid.NewGuid():N}");
        Directory.CreateDirectory(directory);
        return directory;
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
