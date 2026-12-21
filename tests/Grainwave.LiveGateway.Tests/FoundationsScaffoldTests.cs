// SPDX-License-Identifier: AGPL-3.0-or-later
using System.Collections.Concurrent;
using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Grainwave.LiveGateway.Auth;
using Grainwave.LiveGateway.Catalog;
using Grainwave.LiveGateway.Endpoints;
using Grainwave.LiveGateway.Provisioning;
using Grainwave.LiveGateway.Storage;
using Grainwave.LiveGateway.Streams;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Net.Http.Headers;

namespace Grainwave.LiveGateway.Tests;

public sealed class FoundationsScaffoldTests : IDisposable
{
    private const int AdminPort = 18995;
    private const int PublicPort = 18994;
    private const string AdminToken = "synthetic-scaffold-admin-token";
    private const string UserToken = "synthetic-scaffold-user-token";

    private static readonly SiloAccount AdminAccount = new("7", "root", "admin", null);
    private static readonly SiloAccount AliceAccount = new("42", "alice", "user", null);

    private readonly string _tempDir;
    private readonly string _backendsFile;

    public FoundationsScaffoldTests()
    {
        _tempDir = Path.Combine(
            Path.GetTempPath(),
            $"grainwave-scaffold-tests-{Guid.NewGuid():N}");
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
              }
            ]
            """);
    }

    [Fact]
    public async Task Channels_MatchesRawSnapshotThroughIdentityProjection()
    {
        var raw = new ChannelCatalogSnapshot(
            backendId: "main",
            eTag: "raw-etag-123",
            refreshedAtUtc: DateTimeOffset.UnixEpoch,
            stale: false,
            groups:
            [
                new CatalogGroup(10, "Sports", Order: 1, ChannelCount: 1),
                new CatalogGroup(20, "News", Order: 2, ChannelCount: 1),
            ],
            channels:
            [
                new CatalogChannel(101, "uuid-101", 2.0, "Sports HD", "sports.hd", 1, 10, 5, "/api/v1/logos/main/5"),
                new CatalogChannel(102, "uuid-102", 4.0, "News 24", "news.24", 2, 20, null, null),
            ]);

        var catalog = new FakeChannelCatalog();
        catalog.SetSnapshot(raw);

        using var factory = CreateFactory(catalog);
        using var adminClient = CreateClientForPort(factory, AdminPort, AdminToken);
        await EnableAliceAsync(adminClient);

        using var userClient = CreateClientForPort(factory, PublicPort, UserToken);
        using var response = await userClient.GetAsync("/livetv/api/v1/channels");

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal($"\"{raw.ETag}\"", response.Headers.ETag?.Tag);

        using var doc = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        var root = doc.RootElement;
        Assert.Equal(raw.ETag, root.GetProperty("etag").GetString());
        Assert.False(root.TryGetProperty("stale", out _));

        var groups = root.GetProperty("groups");
        Assert.Equal(raw.Groups.Count, groups.GetArrayLength());
        for (var i = 0; i < raw.Groups.Count; i++)
        {
            Assert.Equal(raw.Groups[i].Id, groups[i].GetProperty("id").GetInt32());
            Assert.Equal(raw.Groups[i].Name, groups[i].GetProperty("name").GetString());
            Assert.Equal(raw.Groups[i].Order, groups[i].GetProperty("order").GetInt32());
            Assert.Equal(raw.Groups[i].ChannelCount, groups[i].GetProperty("channelCount").GetInt32());
        }

        var channels = root.GetProperty("channels");
        Assert.Equal(raw.Channels.Count, channels.GetArrayLength());
        for (var i = 0; i < raw.Channels.Count; i++)
        {
            Assert.Equal(raw.Channels[i].Id, channels[i].GetProperty("id").GetInt32());
            Assert.Equal(raw.Channels[i].Name, channels[i].GetProperty("name").GetString());
            Assert.Equal(raw.Channels[i].GroupId, channels[i].GetProperty("groupId").GetInt32());
            Assert.Equal(raw.Channels[i].TvgId, channels[i].GetProperty("tvgId").GetString());
            Assert.Equal(raw.Channels[i].LogoUrl, channels[i].GetProperty("logoUrl").GetString());
        }
    }

    [Fact]
    public async Task RequireIfMatch_Returns428WhenMissingOrBlank()
    {
        foreach (var headerValue in new string?[] { null, "", "   " })
        {
            var context = CreateHttpContextWithIfMatch(headerValue);
            var error = AdminConcurrency.RequireIfMatch(context, out var condition);

            Assert.NotNull(error);
            Assert.False(condition.IsRequired);

            await error!.ExecuteAsync(context);
            Assert.Equal(StatusCodes.Status428PreconditionRequired, context.Response.StatusCode);

            context.Response.Body.Position = 0;
            using var doc = await JsonDocument.ParseAsync(context.Response.Body);
            Assert.Equal(GatewayProblemCodes.PreconditionRequired, doc.RootElement.GetProperty("code").GetString());
        }
    }

    [Fact]
    public void RequireIfMatch_ParsesStrongWildcardAndWeakTags()
    {
        var strongContext = CreateHttpContextWithIfMatch("\"abc123\"");
        Assert.Null(AdminConcurrency.RequireIfMatch(strongContext, out var strong));
        Assert.True(strong.IsRequired);
        Assert.True(strong.Matches("abc123"));
        Assert.False(strong.Matches("other"));

        var wildcardContext = CreateHttpContextWithIfMatch("*");
        Assert.Null(AdminConcurrency.RequireIfMatch(wildcardContext, out var wildcard));
        Assert.True(wildcard.IsRequired);
        Assert.True(wildcard.IsAny);
        Assert.True(wildcard.Matches("anything"));

        var weakContext = CreateHttpContextWithIfMatch("W/\"abc123\"");
        Assert.Null(AdminConcurrency.RequireIfMatch(weakContext, out var weak));
        Assert.True(weak.IsRequired);
        Assert.False(weak.Matches("abc123"));
    }

    [Fact]
    public async Task AdminActiveStreams_ReturnsCountAndIsProtected()
    {
        using var factory = CreateFactory(new FakeChannelCatalog());
        using var adminClient = CreateClientForPort(factory, AdminPort, AdminToken);
        using var publicAdminClient = CreateClientForPort(factory, PublicPort, AdminToken);
        using var unauthClient = CreateClientForPort(factory, AdminPort, token: null);
        using var userClient = CreateClientForPort(factory, AdminPort, UserToken);

        using (var initial = await adminClient.GetAsync("/admin/api/streams/active"))
        {
            Assert.Equal(HttpStatusCode.OK, initial.StatusCode);
            using var doc = JsonDocument.Parse(await initial.Content.ReadAsStringAsync());
            Assert.Equal(0, doc.RootElement.GetProperty("active").GetInt32());
        }

        var registry = factory.Services.GetRequiredService<ActiveStreamRegistry>();
        var registration = registry.TryRegister("42", userStreamLimit: 2);
        Assert.Equal(StreamRegistrationStatus.Registered, registration.Status);

        try
        {
            using var active = await adminClient.GetAsync("/admin/api/streams/active");
            Assert.Equal(HttpStatusCode.OK, active.StatusCode);
            using var doc = JsonDocument.Parse(await active.Content.ReadAsStringAsync());
            Assert.Equal(1, doc.RootElement.GetProperty("active").GetInt32());
        }
        finally
        {
            await registration.Registration!.DisposeAsync();
        }

        using var onPublic = await publicAdminClient.GetAsync("/admin/api/streams/active");
        Assert.Equal(HttpStatusCode.NotFound, onPublic.StatusCode);

        using var unauth = await unauthClient.GetAsync("/admin/api/streams/active");
        Assert.Equal(HttpStatusCode.Unauthorized, unauth.StatusCode);

        using var nonAdmin = await userClient.GetAsync("/admin/api/streams/active");
        Assert.Equal(HttpStatusCode.Forbidden, nonAdmin.StatusCode);
    }

    [Fact]
    public async Task StubRoutes_Return404AndRespectAuthAndListenerIsolation()
    {
        using var factory = CreateFactory(new FakeChannelCatalog());
        using var adminClient = CreateClientForPort(factory, AdminPort, AdminToken);
        using var publicAdminClient = CreateClientForPort(factory, PublicPort, AdminToken);
        using var unauthAdminClient = CreateClientForPort(factory, AdminPort, token: null);
        using var nonAdminClient = CreateClientForPort(factory, AdminPort, UserToken);

        await EnableAliceAsync(adminClient);

        foreach (var path in new[]
                 {
                     "/admin/api/backends/main/group-layout",
                 })
        {
            using var adminGet = await adminClient.GetAsync(path);
            Assert.Equal(HttpStatusCode.NotFound, adminGet.StatusCode);

            using var adminPut = await adminClient.PutAsJsonAsync(path, new { });
            Assert.Equal(HttpStatusCode.NotFound, adminPut.StatusCode);

            using var publicGet = await publicAdminClient.GetAsync(path);
            Assert.Equal(HttpStatusCode.NotFound, publicGet.StatusCode);

            using var unauthGet = await unauthAdminClient.GetAsync(path);
            Assert.Equal(HttpStatusCode.Unauthorized, unauthGet.StatusCode);

            using var nonAdminGet = await nonAdminClient.GetAsync(path);
            Assert.Equal(HttpStatusCode.Forbidden, nonAdminGet.StatusCode);
        }

        // sports-channels is now implemented (no longer a 404 stub; returns 503 with no catalog snapshot).
        using (var sportsGet = await adminClient.GetAsync("/admin/api/backends/main/sports-channels"))
        {
            Assert.NotEqual(HttpStatusCode.NotFound, sportsGet.StatusCode);
            Assert.Equal(HttpStatusCode.ServiceUnavailable, sportsGet.StatusCode);
        }

        using (var sportsPublic = await publicAdminClient.GetAsync("/admin/api/backends/main/sports-channels"))
        {
            Assert.Equal(HttpStatusCode.NotFound, sportsPublic.StatusCode);
        }

        using (var sportsUnauth = await unauthAdminClient.GetAsync("/admin/api/backends/main/sports-channels"))
        {
            Assert.Equal(HttpStatusCode.Unauthorized, sportsUnauth.StatusCode);
        }

        using (var sportsNonAdmin = await nonAdminClient.GetAsync("/admin/api/backends/main/sports-channels"))
        {
            Assert.Equal(HttpStatusCode.Forbidden, sportsNonAdmin.StatusCode);
        }

        using var viewerClient = CreateClientForPort(factory, PublicPort, UserToken);
        using var unauthViewerClient = CreateClientForPort(factory, PublicPort, token: null);

        foreach (var path in new[]
                 {
                     "/livetv/api/v1/sports/teams",
                     "/livetv/api/v1/sports/teams/nfl/sea",
                 })
        {
            using var viewerGet = await viewerClient.GetAsync(path);
            Assert.Equal(HttpStatusCode.NotFound, viewerGet.StatusCode);

            using var unauthViewerGet = await unauthViewerClient.GetAsync(path);
            Assert.Equal(HttpStatusCode.Unauthorized, unauthViewerGet.StatusCode);
        }
    }

    [Fact]
    public async Task Info_DoesNotAdvertiseReservedTrackFeatures()
    {
        using var factory = CreateFactory(new FakeChannelCatalog());
        using var client = CreateClientForPort(factory, PublicPort, token: null);

        using var response = await client.GetAsync("/livetv/api/v1/info");
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);

        using var doc = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        var features = doc.RootElement
            .GetProperty("features")
            .EnumerateArray()
            .Select(static element => element.GetString())
            .ToHashSet(StringComparer.Ordinal);

        Assert.DoesNotContain(GatewayFeatures.SportsTeamChannels, features);
        Assert.DoesNotContain(GatewayFeatures.SportsTeams, features);
        Assert.DoesNotContain(GatewayFeatures.ChannelsGroupLayout, features);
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

    private WebApplicationFactory<Program> CreateFactory(IChannelCatalog catalog) =>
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
                services.RemoveAll<IDispatcharrProvisioner>();
                services.AddSingleton<IDispatcharrProvisioner>(new FakeProvisioner());
                services.RemoveAll<IChannelCatalog>();
                services.AddSingleton(catalog);
                services.AddSingleton<IStartupFilter, SimulatedListenerPortStartupFilter>();
            });
        });

    private static async Task EnableAliceAsync(HttpClient adminClient)
    {
        using var response = await adminClient.PutAsJsonAsync(
            "/admin/api/users/42",
            new { username = "alice", enabled = true, backendId = "main", streamLimit = 2 });
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
    }

    private static HttpClient CreateClientForPort(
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

    private static DefaultHttpContext CreateHttpContextWithIfMatch(string? ifMatch)
    {
        var context = new DefaultHttpContext
        {
            RequestServices = new ServiceCollection().BuildServiceProvider(),
        };
        context.Response.Body = new MemoryStream();
        if (ifMatch is not null)
        {
            context.Request.Headers[HeaderNames.IfMatch] = ifMatch;
        }

        return context;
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

    private sealed class FakeProvisioner : IDispatcharrProvisioner
    {
        public Task<DispatcharrProvisionedAccount> EnsureUserAsync(
            DispatcharrEnsureUserRequest user,
            DispatcharrBackendConfig backend,
            CancellationToken cancellationToken = default) =>
            Task.FromResult(new DispatcharrProvisionedAccount(
                user.ExistingDispatcharrUserId ?? 2001,
                user.ExistingDispatcharrUsername ?? $"grainwave_{user.SiloUserId}",
                "synthetic-api-key",
                "synthetic-xc-pass"));

        public Task DisableUserAsync(
            DispatcharrDisableUserRequest user,
            DispatcharrBackendConfig backend,
            CancellationToken cancellationToken = default) =>
            Task.CompletedTask;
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
