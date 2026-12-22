// SPDX-License-Identifier: AGPL-3.0-or-later
using System.Collections.Concurrent;
using System.Net;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using Grainwave.LiveGateway.Auth;
using Grainwave.LiveGateway.Backends;
using Grainwave.LiveGateway.Catalog;
using Grainwave.LiveGateway.Configuration;
using Grainwave.LiveGateway.Dvr;
using Grainwave.LiveGateway.Hosting;
using Grainwave.LiveGateway.Provisioning;
using Grainwave.LiveGateway.Streams;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Grainwave.LiveGateway.Tests;

/// <summary>
/// Task G1 public-listener CORS contract: wildcard origin on every public response,
/// preflight echoed before failed-auth metering, forwarding headers never preflight
/// grantable, HLS keeps a single origin value, and admin listener emits no CORS headers.
/// </summary>
public sealed class CorsTests : IDisposable
{
    private const int PublicPort = 18996;
    private const int AdminPort = 18997;

    private const string AdminToken = "synthetic-admin-token";
    private const string AliceToken = "synthetic-alice-token";

    private static readonly SiloAccount AdminAccount = new("7", "root", "admin", null);
    private static readonly SiloAccount AliceAccount = new("42", "alice", "user", null);

    private readonly string _tempDir = CreateTempDir();
    private readonly string _adminKeyFile;
    private readonly string _signingKeyFile;
    private readonly string _backendsFile;

    public CorsTests()
    {
        _adminKeyFile = Path.Combine(_tempDir, "alpha-admin.key");
        File.WriteAllText(_adminKeyFile, "synthetic-alpha-admin-key-0001\n");
        _signingKeyFile = Path.Combine(_tempDir, "stream-signing.key");
        _backendsFile = Path.Combine(_tempDir, "backends.json");
        File.WriteAllText(
            _backendsFile,
            JsonSerializer.Serialize(new[]
            {
                new DispatcharrBackendConfig("alpha", "Alpha", "http://127.0.0.1:19191", _adminKeyFile, 1),
            }));
    }

    [Fact]
    public async Task PublicPreflight_EchoesAllowMethodsGrantsSafeHeadersAndFiltersForwardingHeaders()
    {
        using var factory = CreateFactory();
        using var client = CreateClientForPort(factory, PublicPort, token: null);

        using var request = new HttpRequestMessage(HttpMethod.Options, "/livetv/api/v1/streams/1");
        request.Headers.TryAddWithoutValidation("Origin", "http://192.168.0.17:8095");
        request.Headers.TryAddWithoutValidation("Access-Control-Request-Method", "DELETE");
        request.Headers.TryAddWithoutValidation(
            "Access-Control-Request-Headers",
            "Authorization, X-Silo-Token, x-silo-token, Forwarded, X-Forwarded-For, X-Forwarded-Host, " +
            "X-Forwarded-Proto, X-Real-IP, X-Silo-Ingress-Token, X-Silo-Ingress-Peer, *");

        using var response = await client.SendAsync(request);
        Assert.Equal(HttpStatusCode.NoContent, response.StatusCode);
        AssertWildcardOrigin(response);
        Assert.Equal(
            PublicCorsMiddleware.AllowMethods,
            Assert.Single(GetValues(response, "Access-Control-Allow-Methods")));
        Assert.Contains("DELETE", Assert.Single(GetValues(response, "Access-Control-Allow-Methods")), StringComparison.Ordinal);
        Assert.Equal(
            "Authorization, X-Silo-Token",
            Assert.Single(GetValues(response, "Access-Control-Allow-Headers")));
        Assert.Equal("7200", Assert.Single(GetValues(response, "Access-Control-Max-Age")));

        var vary = string.Join(", ", GetValues(response, "Vary"));
        Assert.Contains("Access-Control-Request-Method", vary, StringComparison.Ordinal);
        Assert.Contains("Access-Control-Request-Headers", vary, StringComparison.Ordinal);

        var allowHeaders = string.Join(", ", GetValues(response, "Access-Control-Allow-Headers"));
        foreach (var forwardingHeader in new[]
                 {
                     "forwarded",
                     "x-forwarded-for",
                     "x-forwarded-host",
                     "x-forwarded-proto",
                     "x-real-ip",
                     "x-silo-ingress-token",
                     "x-silo-ingress-peer",
                     "*",
                 })
        {
            Assert.DoesNotContain(forwardingHeader, allowHeaders, StringComparison.OrdinalIgnoreCase);
        }

        // A preflight under /hls is answered the same way and omits Allow-Headers when
        // nothing grantable was requested.
        using var hlsPreflight = new HttpRequestMessage(HttpMethod.Options, "/livetv/hls/tok/index.m3u8");
        hlsPreflight.Headers.TryAddWithoutValidation("Origin", "http://192.168.0.17:8095");
        hlsPreflight.Headers.TryAddWithoutValidation("Access-Control-Request-Method", "GET");
        using var hlsResponse = await client.SendAsync(hlsPreflight);
        Assert.Equal(HttpStatusCode.NoContent, hlsResponse.StatusCode);
        AssertWildcardOrigin(hlsResponse);
        Assert.False(hlsResponse.Headers.Contains("Access-Control-Allow-Headers"));
    }

    [Fact]
    public async Task PublicPreflight_IsNotMeteredByFailedAuthLimiter()
    {
        using var factory = CreateFactory();
        using var client = CreateClientForPort(factory, PublicPort, token: null);

        for (var i = 0; i < 40; i++)
        {
            using var request = new HttpRequestMessage(HttpMethod.Options, "/livetv/api/v1/me");
            request.Headers.TryAddWithoutValidation("Origin", "http://192.168.0.17:8095");
            request.Headers.TryAddWithoutValidation("Access-Control-Request-Method", "GET");
            request.Headers.TryAddWithoutValidation("Access-Control-Request-Headers", "Authorization");

            using var response = await client.SendAsync(request);
            Assert.Equal(HttpStatusCode.NoContent, response.StatusCode);
            AssertWildcardOrigin(response);
        }
    }

    [Fact]
    public async Task PublicErrorResponses_CarryWildcardOriginAndExposeHeaders()
    {
        using var factory = CreateFactory();
        using var client = CreateClientForPort(factory, PublicPort, token: null);

        using (var unauthorized = await client.GetAsync("/livetv/api/v1/me"))
        {
            Assert.Equal(HttpStatusCode.Unauthorized, unauthorized.StatusCode);
            AssertWildcardOrigin(unauthorized);
            AssertExposeHeaders(unauthorized);
        }

        // 30 failed-authentication responses exhaust the client's minute budget; the next
        // answer is the limiter's 429, which must carry the same CORS headers.
        HttpResponseMessage? rateLimited = null;
        try
        {
            for (var i = 0; i < 29; i++)
            {
                using var attempt = await client.GetAsync("/livetv/api/v1/me");
                Assert.Equal(HttpStatusCode.Unauthorized, attempt.StatusCode);
            }

            rateLimited = await client.GetAsync("/livetv/api/v1/me");
            Assert.Equal(HttpStatusCode.TooManyRequests, rateLimited.StatusCode);
            AssertWildcardOrigin(rateLimited);
            AssertExposeHeaders(rateLimited);
            Assert.Equal("application/problem+json", rateLimited.Content.Headers.ContentType?.MediaType);
        }
        finally
        {
            rateLimited?.Dispose();
        }
    }

    [Fact]
    public async Task PublicRecordingLogoAndInfoResponses_CarryWildcardOriginWithoutCredentials()
    {
        using var factory = CreateFactory();
        using var anon = CreateClientForPort(factory, PublicPort, token: null);

        using (var invalidToken = await anon.GetAsync("/livetv/rec/not-a-valid-token"))
        {
            Assert.Equal(HttpStatusCode.Unauthorized, invalidToken.StatusCode);
            AssertWildcardOrigin(invalidToken);
            AssertExposeHeaders(invalidToken);
        }

        using (var missingLogo = await anon.GetAsync("/livetv/api/v1/logos/missing/1"))
        {
            Assert.Equal(HttpStatusCode.NotFound, missingLogo.StatusCode);
            AssertWildcardOrigin(missingLogo);
        }

        using (var info = await anon.GetAsync("/livetv/api/v1/info"))
        {
            Assert.Equal(HttpStatusCode.OK, info.StatusCode);
            AssertWildcardOrigin(info);
        }

        await EnableUserAsync(factory, "42", "alice", "alpha", streamLimit: 2);
        var codec = factory.Services.GetRequiredService<RecordingTokenCodec>();
        var token = codec.Issue(new RecordingToken(
            "42",
            "alpha",
            999,
            RevocationEpoch: 0,
            ExpiresAtUnixSeconds: DateTimeOffset.UtcNow.AddMinutes(2).ToUnixTimeSeconds()));
        using (var missingRecording = await anon.GetAsync($"/livetv/rec/{token}"))
        {
            Assert.Equal(HttpStatusCode.NotFound, missingRecording.StatusCode);
            AssertWildcardOrigin(missingRecording);
            AssertExposeHeaders(missingRecording);
        }
    }

    [Fact]
    public async Task PublicHlsResponse_HasSingleWildcardOriginHeader()
    {
        var catalog = new FakeChannelCatalog();
        catalog.SetSnapshot(BuildSnapshot("alpha", 101));
        var upstream = new StubUpstreamHandler((request, _) =>
        {
            var path = request.RequestUri!.AbsolutePath;
            if (path.StartsWith("/live/", StringComparison.Ordinal) && path.EndsWith("/101.m3u8", StringComparison.Ordinal))
            {
                var redirect = new HttpResponseMessage(HttpStatusCode.Found);
                redirect.Headers.Location = new Uri("/proxy/hls/up-token_1/index.m3u8", UriKind.Relative);
                return Task.FromResult(redirect);
            }

            if (path == "/proxy/hls/up-token_1/index.m3u8")
            {
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent(
                        "#EXTM3U\n#EXT-X-VERSION:3\n#EXTINF:2.0,\n7.ts\n",
                        Encoding.UTF8,
                        "application/vnd.apple.mpegurl"),
                });
            }

            if (path == "/proxy/hls/up-token_1/7.ts")
            {
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new ByteArrayContent(new byte[] { 0x47, 0x40, 0x00, 0x10 }),
                });
            }

            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.NotFound));
        });

        using var factory = CreateFactory(catalog: catalog, upstreamHandler: upstream);
        await EnableUserAsync(factory, "42", "alice", "alpha", streamLimit: 2);
        using var alice = CreateClientForPort(factory, PublicPort, AliceToken);
        using var anon = CreateClientForPort(factory, PublicPort, token: null);

        using var issued = await alice.PostAsync("/livetv/api/v1/streams/101?format=hls", content: null);
        Assert.Equal(HttpStatusCode.OK, issued.StatusCode);
        using var doc = JsonDocument.Parse(await issued.Content.ReadAsStringAsync());
        var sessionPath = new Uri(doc.RootElement.GetProperty("url").GetString()!).AbsolutePath;

        using var playlist = await anon.GetAsync(sessionPath);
        Assert.Equal(HttpStatusCode.OK, playlist.StatusCode);
        AssertWildcardOrigin(playlist);
        Assert.Equal(
            "*",
            Assert.Single(GetValues(playlist, "Access-Control-Allow-Origin")));
        AssertExposeHeaders(playlist);
    }

    [Fact]
    public async Task AdminListener_EmitsNoCorsHeadersForGetAndPreflight()
    {
        using var factory = CreateFactory();
        using var admin = CreateClientForPort(factory, AdminPort, AdminToken);

        using (var get = await admin.GetAsync("/admin/api/users"))
        {
            AssertNoCorsHeaders(get);
        }

        using var request = new HttpRequestMessage(HttpMethod.Options, "/admin/api/users");
        request.Headers.TryAddWithoutValidation("Origin", "http://192.168.0.17:8095");
        request.Headers.TryAddWithoutValidation("Access-Control-Request-Method", "DELETE");
        request.Headers.TryAddWithoutValidation("Access-Control-Request-Headers", "Authorization");
        using var preflight = await admin.SendAsync(request);
        AssertNoCorsHeaders(preflight);
    }

    [Fact]
    public async Task PublicPreflight_StripsMalformedAndNonTokenRequestedHeaders()
    {
        using var factory = CreateFactory();
        using var client = CreateClientForPort(factory, PublicPort, token: null);

        using var request = new HttpRequestMessage(HttpMethod.Options, "/livetv/api/v1/me");
        request.Headers.TryAddWithoutValidation("Origin", "http://192.168.0.17:8095");
        request.Headers.TryAddWithoutValidation("Access-Control-Request-Method", "GET");
        request.Headers.TryAddWithoutValidation(
            "Access-Control-Request-Headers",
            "Authorization, bad name, x:y, evil\u00e9, obs\u0080text, \"quoted\", tab\there, Good-Header, X_Allowed");

        using var response = await client.SendAsync(request);
        Assert.Equal(HttpStatusCode.NoContent, response.StatusCode);
        AssertWildcardOrigin(response);
        Assert.Equal(
            "Authorization, Good-Header, X_Allowed",
            Assert.Single(GetValues(response, "Access-Control-Allow-Headers")));
    }

    [Fact]
    public async Task PublicOptions_NonPreflightsFallThroughWithWildcardOriginAndExposeHeaders()
    {
        using var factory = CreateFactory();
        using var client = CreateClientForPort(factory, PublicPort, token: null);

        var cases = new (string? Origin, string? RequestMethod)[]
        {
            ("   ", "GET"),
            ("http://192.168.0.17:8095", " \t "),
            (null, "GET"),
            ("http://192.168.0.17:8095", null),
        };

        foreach (var (origin, requestMethod) in cases)
        {
            using var request = new HttpRequestMessage(HttpMethod.Options, "/livetv/api/v1/me");
            if (origin is not null)
            {
                request.Headers.TryAddWithoutValidation("Origin", origin);
            }

            if (requestMethod is not null)
            {
                request.Headers.TryAddWithoutValidation("Access-Control-Request-Method", requestMethod);
            }

            using var response = await client.SendAsync(request);
            Assert.NotEqual(HttpStatusCode.NoContent, response.StatusCode);
            AssertWildcardOrigin(response);
            AssertExposeHeaders(response);
            Assert.False(response.Headers.Contains("Access-Control-Allow-Methods"));
        }

        using var multipleEmptyOrigin = new HttpRequestMessage(HttpMethod.Options, "/livetv/api/v1/me");
        multipleEmptyOrigin.Headers.TryAddWithoutValidation("Origin", new[] { " ", "   " });
        multipleEmptyOrigin.Headers.TryAddWithoutValidation("Access-Control-Request-Method", "GET");

        using var multipleEmptyResponse = await client.SendAsync(multipleEmptyOrigin);
        Assert.NotEqual(HttpStatusCode.NoContent, multipleEmptyResponse.StatusCode);
        AssertWildcardOrigin(multipleEmptyResponse);
        AssertExposeHeaders(multipleEmptyResponse);
        Assert.False(multipleEmptyResponse.Headers.Contains("Access-Control-Allow-Methods"));
    }

    [Fact]
    public async Task AdminListener_EmitsNoCorsHeadersForMutationsAndErrors()
    {
        using var factory = CreateFactory();
        using var admin = CreateClientForPort(factory, AdminPort, AdminToken);

        using (var post = await admin.PostAsJsonAsync(
                   "/admin/api/groups",
                   new { name = "cors-group", streamLimit = 1 }))
        {
            Assert.Equal(HttpStatusCode.Created, post.StatusCode);
            AssertNoCorsHeaders(post);
        }

        using (var put = await admin.PutAsJsonAsync(
                   "/admin/api/settings",
                   new
                   {
                       autoEnable = false,
                       defaultStreamLimit = 1,
                       defaultBackendId = (string?)null,
                       defaultGroupId = (string?)null,
                       autoEnableAfterSiloUserId = 0L,
                   }))
        {
            Assert.Equal(HttpStatusCode.OK, put.StatusCode);
            AssertNoCorsHeaders(put);
        }

        using (var delete = await admin.DeleteAsync("/admin/api/groups/missing-group"))
        {
            Assert.Equal(HttpStatusCode.NotFound, delete.StatusCode);
            AssertNoCorsHeaders(delete);
        }

        using var anon = CreateClientForPort(factory, AdminPort, token: null);
        using (var unauthorized = await anon.GetAsync("/admin/api/users"))
        {
            Assert.Equal(HttpStatusCode.Unauthorized, unauthorized.StatusCode);
            AssertNoCorsHeaders(unauthorized);
        }

        using var alice = CreateClientForPort(factory, AdminPort, AliceToken);
        using (var forbidden = await alice.GetAsync("/admin/api/users"))
        {
            Assert.Equal(HttpStatusCode.Forbidden, forbidden.StatusCode);
            AssertNoCorsHeaders(forbidden);
        }

        using (var notFound = await admin.GetAsync("/admin/api/does-not-exist"))
        {
            Assert.Equal(HttpStatusCode.NotFound, notFound.StatusCode);
            AssertNoCorsHeaders(notFound);
        }
    }

    [Fact]
    public async Task PublicUnmatchedPaths_EmitCorsHeadersOnlyInsidePathBase()
    {
        using var factory = CreateFactory();
        using var client = CreateClientForPort(factory, PublicPort, token: null);

        using (var inPathBase = await client.GetAsync("/livetv/nope"))
        {
            Assert.Equal(HttpStatusCode.NotFound, inPathBase.StatusCode);
            AssertWildcardOrigin(inPathBase);
            AssertExposeHeaders(inPathBase);
        }

        foreach (var path in new[] { "/nope", "/livetv/admin/users" })
        {
            using var rejected = await client.GetAsync(path);
            Assert.Equal(HttpStatusCode.NotFound, rejected.StatusCode);
            AssertNoCorsHeaders(rejected);
        }
    }

    [Fact]
    public async Task PublicCorsMiddleware_AppendVaryMergesWithExistingVaryWithoutDuplicates()
    {
        var middleware = new PublicCorsMiddleware(
            _ => Task.CompletedTask,
            Options.Create(new GatewayOptions
            {
                AdminUrls = [$"http://127.0.0.1:{AdminPort}"],
            }));
        var context = new DefaultHttpContext();
        context.Connection.LocalPort = PublicPort;
        context.Request.Method = HttpMethods.Options;
        context.Request.Headers["Origin"] = "http://192.168.0.17:8095";
        context.Request.Headers["Access-Control-Request-Method"] = "GET";
        context.Response.Headers.Vary = "Accept-Encoding";

        await middleware.InvokeAsync(context);

        Assert.Equal(StatusCodes.Status204NoContent, context.Response.StatusCode);
        Assert.Equal(1, context.Response.Headers.Vary.Count);
        var vary = context.Response.Headers.Vary.ToString();
        Assert.Equal(
            "Accept-Encoding, Access-Control-Request-Method, Access-Control-Request-Headers",
            vary);
        var parts = vary.Split(
            ',',
            StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        Assert.Equal(parts.Length, parts.Distinct(StringComparer.OrdinalIgnoreCase).Count());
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

    private WebApplicationFactory<Program> CreateFactory(
        IChannelCatalog? catalog = null,
        HttpMessageHandler? upstreamHandler = null)
    {
        return new WebApplicationFactory<Program>().WithWebHostBuilder(builder =>
        {
            builder.ConfigureLogging(logging => logging.ClearProviders());

            builder.ConfigureAppConfiguration((_, configuration) =>
                configuration.AddInMemoryCollection(new Dictionary<string, string?>
                {
                    ["GRAINWAVE_SILO_BASE_URL"] = "http://127.0.0.1:8095",
                    ["GRAINWAVE_PUBLIC_URLS"] = $"http://127.0.0.1:{PublicPort}",
                    ["GRAINWAVE_ADMIN_URLS"] = $"http://127.0.0.1:{AdminPort}",
                    ["GRAINWAVE_DATA_DIR"] = Path.Combine(_tempDir, $"data-{Guid.NewGuid():N}"),
                    ["GRAINWAVE_DATA_KEY_FILE"] = Path.Combine(_tempDir, $"{Guid.NewGuid():N}.key"),
                    ["GRAINWAVE_SIGNING_KEY_FILE"] = _signingKeyFile,
                    ["GRAINWAVE_BACKENDS_FILE"] = _backendsFile,
                }));

            builder.ConfigureTestServices(services =>
            {
                services.RemoveAll<ISiloAccountApi>();
                services.AddSingleton<ISiloAccountApi>(new FakeSiloAccountApi());
                services.RemoveAll<IDispatcharrProvisioner>();
                services.AddSingleton<IDispatcharrProvisioner>(new FakeProvisioner());
                services.AddSingleton<IStartupFilter, SimulatedListenerPortStartupFilter>();

                if (catalog is not null)
                {
                    services.RemoveAll<IChannelCatalog>();
                    services.AddSingleton(catalog);
                }

                if (upstreamHandler is not null)
                {
                    services.AddHttpClient(StreamRelay.HttpClientName)
                        .ConfigurePrimaryHttpMessageHandler(() => upstreamHandler);
                }
            });
        });
    }

    private static HttpClient CreateClientForPort(
        WebApplicationFactory<Program> factory,
        int port,
        string? token)
    {
        var client = factory.CreateClient(new WebApplicationFactoryClientOptions
        {
            AllowAutoRedirect = false,
        });
        client.DefaultRequestHeaders.TryAddWithoutValidation("X-Test-Local-Port", port.ToString());
        if (port == AdminPort)
        {
            client.DefaultRequestHeaders.TryAddWithoutValidation("X-Grainwave-Admin", "1");
        }

        if (token is not null)
        {
            client.DefaultRequestHeaders.TryAddWithoutValidation("Authorization", $"Bearer {token}");
        }

        return client;
    }

    private static async Task EnableUserAsync(
        WebApplicationFactory<Program> factory,
        string siloUserId,
        string username,
        string backendId,
        int streamLimit)
    {
        using var admin = CreateClientForPort(factory, AdminPort, AdminToken);
        using var response = await admin.PutAsJsonAsync(
            $"/admin/api/users/{siloUserId}",
            new { username, enabled = true, backendId, streamLimit });
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
    }

    private static ChannelCatalogSnapshot BuildSnapshot(string backendId, params int[] channelIds) =>
        new(
            backendId,
            "etag-1",
            DateTimeOffset.UtcNow,
            stale: false,
            [new CatalogGroup(1, "Sports", 1)],
            channelIds.Select((id, idx) => new CatalogChannel(
                id,
                $"uuid-{id}",
                idx + 1,
                $"Channel {id}",
                $"ch-{id}",
                null,
                1,
                null,
                null)).ToList());

    private static IEnumerable<string> GetValues(HttpResponseMessage response, string name)
    {
        Assert.True(response.Headers.TryGetValues(name, out var values));
        return values;
    }

    private static void AssertWildcardOrigin(HttpResponseMessage response)
    {
        Assert.True(response.Headers.TryGetValues("Access-Control-Allow-Origin", out var origins));
        Assert.Equal("*", Assert.Single(origins));
        Assert.False(response.Headers.Contains("Access-Control-Allow-Credentials"));
    }

    private static void AssertExposeHeaders(HttpResponseMessage response)
    {
        Assert.Equal(
            PublicCorsMiddleware.ExposeHeaders,
            Assert.Single(GetValues(response, "Access-Control-Expose-Headers")));
        var exposed = Assert.Single(GetValues(response, "Access-Control-Expose-Headers"));
        Assert.Contains("Retry-After", exposed, StringComparison.Ordinal);
    }

    private static void AssertNoCorsHeaders(HttpResponseMessage response)
    {
        foreach (var header in response.Headers)
        {
            Assert.False(
                header.Key.StartsWith("Access-Control-", StringComparison.OrdinalIgnoreCase),
                $"Unexpected CORS header on admin listener: {header.Key}");
        }
    }

    private static string CreateTempDir()
    {
        var path = Path.Combine(Path.GetTempPath(), $"gw-cors-tests-{Guid.NewGuid():N}");
        Directory.CreateDirectory(path);
        return path;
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

    private sealed class FakeSiloAccountApi : ISiloAccountApi
    {
        public Task<SiloAccountResult> GetAccountAsync(string token, CancellationToken cancellationToken) =>
            Task.FromResult(token switch
            {
                AdminToken => SiloAccountResult.Valid(AdminAccount),
                AliceToken => SiloAccountResult.Valid(AliceAccount),
                _ => SiloAccountResult.Unauthorized(),
            });
    }

    private sealed class FakeProvisioner : IDispatcharrProvisioner
    {
        public Task<DispatcharrProvisionedAccount> EnsureUserAsync(
            DispatcharrEnsureUserRequest user,
            DispatcharrBackendConfig backend,
            CancellationToken cancellationToken = default)
        {
            var uid = int.TryParse(user.SiloUserId, out var parsed) ? parsed + 100 : 199;
            return Task.FromResult(new DispatcharrProvisionedAccount(
                uid,
                $"gw-{user.SiloUserId}",
                $"api-key-{user.SiloUserId}",
                $"xc-secret-{user.SiloUserId}"));
        }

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

        public Task<ChannelCatalogSnapshot?> GetSnapshotAsync(string backendId, CancellationToken cancellationToken = default) =>
            Task.FromResult(GetSnapshot(backendId));

        public Task<CatalogRefreshResult> RefreshBackendAsync(string backendId, CancellationToken cancellationToken = default) =>
            Task.FromResult(new CatalogRefreshResult(false, GetSnapshot(backendId), null));
    }

    private sealed class StubUpstreamHandler(
        Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> responder) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request,
            CancellationToken cancellationToken) =>
            responder(request, cancellationToken);
    }
}
