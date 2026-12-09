// SPDX-License-Identifier: AGPL-3.0-or-later
using System.Net;
using System.Net.Http.Json;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using Grainwave.LiveGateway.Auth;
using Grainwave.LiveGateway.Backends;
using Grainwave.LiveGateway.Configuration;
using Grainwave.LiveGateway.Endpoints;
using Grainwave.LiveGateway.Hosting;
using Grainwave.LiveGateway.Provisioning;
using Grainwave.LiveGateway.Storage;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Grainwave.LiveGateway.Tests;

/// <summary>
/// Task 20 admin web page and CSRF contract: <c>GET /admin</c> is served only on the
/// admin listener (404 on public), self-contained with no remote assets, and all
/// <c>/admin/api/*</c> routes require <c>X-Grainwave-Admin: 1</c> and a same-host
/// <c>Origin</c> when <c>Origin</c> is present.
/// </summary>
public sealed class AdminPageTests : IDisposable
{
    private const int AdminPort = 18997;
    private const int PublicPort = 18996;
    private const string AdminToken = "synthetic-admin-token";

    private static readonly SiloAccount AdminAccount = new("7", "root", "admin", null);

    private readonly string _tempDir;
    private readonly string _backendsFile;

    public AdminPageTests()
    {
        _tempDir = Path.Combine(
            Path.GetTempPath(),
            $"grainwave-admin-page-tests-{Guid.NewGuid():N}");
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
    public async Task AdminPage_IsServedOnAdminPortOnly_AndReturns404OnPublicPort()
    {
        using var factory = CreateFactory();
        using var adminClient = CreateClientForPort(factory, AdminPort, token: null);
        using var publicClient = CreateClientForPort(factory, PublicPort, AdminToken);

        foreach (var path in new[] { "/admin", "/admin/", "/admin/index.html" })
        {
            using var response = await adminClient.GetAsync(path);
            Assert.Equal(HttpStatusCode.OK, response.StatusCode);
            Assert.Equal("text/html", response.Content.Headers.ContentType?.MediaType);
            Assert.Contains("no-store", response.Headers.CacheControl?.ToString() ?? string.Empty, StringComparison.OrdinalIgnoreCase);

            var html = await response.Content.ReadAsStringAsync();
            Assert.Contains("Grainwave Live Gateway Admin", html, StringComparison.Ordinal);
            Assert.Contains("sessionStorage", html, StringComparison.Ordinal);
            Assert.Contains("X-Grainwave-Admin", html, StringComparison.Ordinal);
            Assert.Contains("/admin/api/users", html, StringComparison.Ordinal);
            Assert.Contains("/admin/api/backends", html, StringComparison.Ordinal);
            Assert.Contains("/admin/api/audit", html, StringComparison.Ordinal);
            Assert.DoesNotContain("http://", html, StringComparison.OrdinalIgnoreCase);
            Assert.DoesNotContain("https://", html, StringComparison.OrdinalIgnoreCase);
            Assert.DoesNotContain("innerHTML", html, StringComparison.Ordinal);
        }

        foreach (var publicPath in new[]
                 {
                     "/admin",
                     "/admin/",
                     "/admin/index.html",
                     "/livetv/admin",
                     "/livetv/admin/index.html",
                 })
        {
            using var response = await publicClient.GetAsync(publicPath);
            Assert.Equal(HttpStatusCode.NotFound, response.StatusCode);
        }
    }

    [Fact]
    public async Task AdminApi_RejectsMissingOrWrongCsrfHeaderWith403()
    {
        using var factory = CreateFactory();
        using var adminWithoutHeader = CreateClientForPort(factory, AdminPort, AdminToken);

        using (var getUsers = await adminWithoutHeader.GetAsync("/admin/api/users"))
        {
            Assert.Equal(HttpStatusCode.Forbidden, getUsers.StatusCode);
            Assert.Equal(GatewayProblemCodes.CsrfRejected, await ReadProblemCodeAsync(getUsers));
        }

        using (var putUser = await adminWithoutHeader.PutAsJsonAsync(
                   "/admin/api/users/42",
                   new { username = "alice", enabled = true, backendId = "main", streamLimit = 2 }))
        {
            Assert.Equal(HttpStatusCode.Forbidden, putUser.StatusCode);
            Assert.Equal(GatewayProblemCodes.CsrfRejected, await ReadProblemCodeAsync(putUser));
        }

        using (var postRefresh = await adminWithoutHeader.PostAsync(
                   "/admin/api/backends/main/refresh",
                   content: null))
        {
            Assert.Equal(HttpStatusCode.Forbidden, postRefresh.StatusCode);
            Assert.Equal(GatewayProblemCodes.CsrfRejected, await ReadProblemCodeAsync(postRefresh));
        }

        using (var wrongHeaderReq = new HttpRequestMessage(HttpMethod.Put, "/admin/api/users/42"))
        {
            wrongHeaderReq.Headers.TryAddWithoutValidation(AdminEndpoints.AdminCsrfHeaderName, "0");
            wrongHeaderReq.Content = JsonContent.Create(
                new { username = "alice", enabled = true, backendId = "main", streamLimit = 2 });
            using var wrongHeaderRes = await adminWithoutHeader.SendAsync(wrongHeaderReq);
            Assert.Equal(HttpStatusCode.Forbidden, wrongHeaderRes.StatusCode);
            Assert.Equal(GatewayProblemCodes.CsrfRejected, await ReadProblemCodeAsync(wrongHeaderRes));
        }

        // Verify the rejected PUT did not create user 42.
        using (var checkReq = new HttpRequestMessage(HttpMethod.Get, "/admin/api/users"))
        {
            checkReq.Headers.TryAddWithoutValidation(
                AdminEndpoints.AdminCsrfHeaderName,
                AdminEndpoints.AdminCsrfHeaderValue);
            using var checkRes = await adminWithoutHeader.SendAsync(checkReq);
            Assert.Equal(HttpStatusCode.OK, checkRes.StatusCode);
            using var doc = JsonDocument.Parse(await checkRes.Content.ReadAsStringAsync());
            Assert.Empty(doc.RootElement.GetProperty("users").EnumerateArray());
        }
    }

    [Fact]
    public async Task AdminApi_RejectsForeignOrInvalidOriginWith403_AndAllowsSameOrigin()
    {
        using var factory = CreateFactory();
        using var adminClient = CreateClientForPort(factory, AdminPort, AdminToken);
        adminClient.DefaultRequestHeaders.Add(
            AdminEndpoints.AdminCsrfHeaderName,
            AdminEndpoints.AdminCsrfHeaderValue);

        foreach (var badOrigin in new[]
                 {
                     "https://evil.example",
                     "http://evil.example",
                     "http://localhost:18996",
                     "https://localhost",
                     "null",
                     "not-a-uri",
                 })
        {
            using var req = new HttpRequestMessage(HttpMethod.Put, "/admin/api/users/42");
            req.Headers.TryAddWithoutValidation("Origin", badOrigin);
            req.Content = JsonContent.Create(
                new { username = "alice", enabled = true, backendId = "main", streamLimit = 2 });

            using var res = await adminClient.SendAsync(req);
            Assert.Equal(HttpStatusCode.Forbidden, res.StatusCode);
            Assert.Equal(GatewayProblemCodes.CsrfRejected, await ReadProblemCodeAsync(res));
        }

        using (var sameOriginReq = new HttpRequestMessage(HttpMethod.Put, "/admin/api/users/42"))
        {
            sameOriginReq.Headers.TryAddWithoutValidation("Origin", "http://localhost");
            sameOriginReq.Content = JsonContent.Create(
                new { username = "alice", enabled = true, backendId = "main", streamLimit = 2 });

            using var res = await adminClient.SendAsync(sameOriginReq);
            Assert.Equal(HttpStatusCode.OK, res.StatusCode);
        }
    }

    [Fact]
    public async Task RealLoopbackKestrelListeners_EnforceAdminPageIsolationAndCsrfOrigin()
    {
        var realPublicPort = AllocateFreeLoopbackPort();
        var realAdminPort = AllocateFreeLoopbackPort();
        while (realAdminPort == realPublicPort)
        {
            realAdminPort = AllocateFreeLoopbackPort();
        }

        var builder = WebApplication.CreateBuilder(new WebApplicationOptions
        {
            EnvironmentName = "Production",
        });
        builder.Configuration.AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["GRAINWAVE_SILO_BASE_URL"] = "http://127.0.0.1:8095",
            ["GRAINWAVE_PUBLIC_URLS"] = $"http://127.0.0.1:{realPublicPort}",
            ["GRAINWAVE_ADMIN_URLS"] = $"http://127.0.0.1:{realAdminPort}",
            ["GRAINWAVE_DATA_DIR"] = _tempDir,
            ["GRAINWAVE_DATA_KEY_FILE"] = Path.Combine(_tempDir, "loopback.key"),
            ["GRAINWAVE_BACKENDS_FILE"] = _backendsFile,
        });
        builder.Logging.ClearProviders();

        builder.Services
            .AddOptions<GatewayOptions>()
            .Configure<IConfiguration>((options, configuration) => options.Load(configuration))
            .ValidateOnStart();
        builder.Services.AddSingleton<IValidateOptions<GatewayOptions>, GatewayOptionsValidator>();
        builder.Services.AddGatewayAuthentication();
        builder.Services.AddGatewayStorage();
        builder.Services.RemoveAll<ISiloAccountApi>();
        builder.Services.AddSingleton<ISiloAccountApi>(new SyntheticSiloAccountApi());
        builder.Services.RemoveAll<IDispatcharrProvisioner>();
        builder.Services.AddSingleton<IDispatcharrProvisioner>(new FakeProvisioner());

        builder.WebHost.ConfigureKestrel((context, kestrel) =>
        {
            var options = GatewayOptions.FromConfiguration(context.Configuration);
            KestrelListeners.Apply(kestrel, options);
        });

        await using var app = builder.Build();
        app.UseMiddleware<PublicPathBaseMiddleware>();
        app.UseRouting();
        app.UseMiddleware<FailedAuthRateLimitMiddleware>();
        app.UseAuthentication();
        app.UseAuthorization();
        app.MapGatewayEndpoints();
        app.MapAdminEndpoints();

        await app.StartAsync();
        try
        {
            using var http = new HttpClient();

            using (var adminPageRes = await http.GetAsync($"http://127.0.0.1:{realAdminPort}/admin"))
            {
                Assert.Equal(HttpStatusCode.OK, adminPageRes.StatusCode);
                Assert.Equal("text/html", adminPageRes.Content.Headers.ContentType?.MediaType);
            }

            using (var publicAdminRes = await http.GetAsync($"http://127.0.0.1:{realPublicPort}/admin"))
            {
                Assert.Equal(HttpStatusCode.NotFound, publicAdminRes.StatusCode);
            }

            using (var publicPrefixedRes = await http.GetAsync($"http://127.0.0.1:{realPublicPort}/livetv/admin"))
            {
                Assert.Equal(HttpStatusCode.NotFound, publicPrefixedRes.StatusCode);
            }

            using (var missingCsrfReq = new HttpRequestMessage(
                       HttpMethod.Put,
                       $"http://127.0.0.1:{realAdminPort}/admin/api/users/42"))
            {
                missingCsrfReq.Headers.Authorization = new("Bearer", AdminToken);
                missingCsrfReq.Content = new StringContent(
                    """{"username":"alice","enabled":true,"backendId":"main","streamLimit":2}""",
                    Encoding.UTF8,
                    "application/json");
                using var res = await http.SendAsync(missingCsrfReq);
                Assert.Equal(HttpStatusCode.Forbidden, res.StatusCode);
            }

            using (var crossPortOriginReq = new HttpRequestMessage(
                       HttpMethod.Put,
                       $"http://127.0.0.1:{realAdminPort}/admin/api/users/42"))
            {
                crossPortOriginReq.Headers.Authorization = new("Bearer", AdminToken);
                crossPortOriginReq.Headers.TryAddWithoutValidation(
                    AdminEndpoints.AdminCsrfHeaderName,
                    AdminEndpoints.AdminCsrfHeaderValue);
                crossPortOriginReq.Headers.TryAddWithoutValidation(
                    "Origin",
                    $"http://127.0.0.1:{realPublicPort}");
                crossPortOriginReq.Content = new StringContent(
                    """{"username":"alice","enabled":true,"backendId":"main","streamLimit":2}""",
                    Encoding.UTF8,
                    "application/json");
                using var res = await http.SendAsync(crossPortOriginReq);
                Assert.Equal(HttpStatusCode.Forbidden, res.StatusCode);
            }

            using (var sameOriginReq = new HttpRequestMessage(
                       HttpMethod.Put,
                       $"http://127.0.0.1:{realAdminPort}/admin/api/users/42"))
            {
                sameOriginReq.Headers.Authorization = new("Bearer", AdminToken);
                sameOriginReq.Headers.TryAddWithoutValidation(
                    AdminEndpoints.AdminCsrfHeaderName,
                    AdminEndpoints.AdminCsrfHeaderValue);
                sameOriginReq.Headers.TryAddWithoutValidation(
                    "Origin",
                    $"http://127.0.0.1:{realAdminPort}");
                sameOriginReq.Content = new StringContent(
                    """{"username":"alice","enabled":true,"backendId":"main","streamLimit":2}""",
                    Encoding.UTF8,
                    "application/json");
                using var res = await http.SendAsync(sameOriginReq);
                Assert.Equal(HttpStatusCode.OK, res.StatusCode);
            }
        }
        finally
        {
            await app.StopAsync();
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

    private WebApplicationFactory<Program> CreateFactory()
    {
        return new WebApplicationFactory<Program>().WithWebHostBuilder(builder =>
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
                services.AddSingleton<IStartupFilter, SimulatedListenerPortStartupFilter>();
            });
        });
    }

    private static HttpClient CreateClientForPort(
        WebApplicationFactory<Program> factory,
        int localPort,
        string? token)
    {
        var client = factory.CreateClient();
        client.DefaultRequestHeaders.Add("X-Test-Local-Port", localPort.ToString());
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

    private static int AllocateFreeLoopbackPort()
    {
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        return ((IPEndPoint)listener.LocalEndpoint).Port;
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
                _ => SiloAccountResult.Unauthorized(),
            };

            return Task.FromResult(result);
        }
    }

    private sealed class FakeProvisioner : IDispatcharrProvisioner
    {
        private int _ensureCalls;

        public Task<DispatcharrProvisionedAccount> EnsureUserAsync(
            DispatcharrEnsureUserRequest user,
            DispatcharrBackendConfig backend,
            CancellationToken cancellationToken = default)
        {
            var call = Interlocked.Increment(ref _ensureCalls);
            return Task.FromResult(new DispatcharrProvisionedAccount(
                2000 + call,
                $"grainwave_{user.SiloUserId}",
                $"synthetic-api-key-{call}",
                $"synthetic-xc-pass-{call}"));
        }

        public Task DisableUserAsync(
            DispatcharrDisableUserRequest user,
            DispatcharrBackendConfig backend,
            CancellationToken cancellationToken = default) => Task.CompletedTask;
    }
}
