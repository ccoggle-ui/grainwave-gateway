// SPDX-License-Identifier: AGPL-3.0-or-later
using System.Net;
using System.Net.Http.Json;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using Dapper;
using Grainwave.LiveGateway.Auth;
using Grainwave.LiveGateway.Backends;
using Grainwave.LiveGateway.Configuration;
using Grainwave.LiveGateway.Endpoints;
using Grainwave.LiveGateway.Hosting;
using Grainwave.LiveGateway.Provisioning;
using Grainwave.LiveGateway.Storage;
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
/// Task 13 Admin API and isolation contract: admin endpoints live only on the admin
/// listener under SiloAdmin, enable/disable invokes provisioning and bumps revocation
/// epoch, unknown IDs auto-fill usernames from /me, tampered secrets answer 500
/// secret_unreadable, and public port access answers 404.
/// </summary>
public sealed class AdminApiTests : IDisposable
{
    private const int AdminPort = 18997;
    private const int PublicPort = 18996;
    private const string AdminToken = "synthetic-admin-token";
    private const string UserToken = "synthetic-user-token";
    private const string NewcomerToken = "synthetic-newcomer-token";
    private const string ImpersonatedAdminToken = "synthetic-impersonated-admin-token";

    private static readonly SiloAccount AdminAccount = new("7", "root", "admin", null);
    private static readonly SiloAccount AliceAccount = new("42", "alice", "user", null);
    private static readonly SiloAccount NewcomerAccount = new("99", "newcomer", "user", null);
    private static readonly SiloAccount ImpersonatedAdmin = new(
        "7",
        "root",
        "admin",
        new SiloImpersonation("1", "superadmin"));

    private readonly string _tempDir;
    private readonly string _backendsFile;

    public AdminApiTests()
    {
        _tempDir = Path.Combine(
            Path.GetTempPath(),
            $"grainwave-admin-tests-{Guid.NewGuid():N}");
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
    public async Task AdminEndpoints_Return404OnPublicPort()
    {
        using var factory = CreateFactory(new FakeProvisioner());
        using var publicClient = CreateClientForPort(factory, PublicPort, AdminToken);

        foreach (var path in new[]
                 {
                     "/admin/api/users",
                     "/admin/api/backends",
                     "/admin/api/audit",
                     "/livetv/admin/api/users",
                 })
        {
            using var response = await publicClient.GetAsync(path);
            Assert.Equal(HttpStatusCode.NotFound, response.StatusCode);
        }

        using var putResponse = await publicClient.PutAsJsonAsync(
            "/admin/api/users/42",
            new { username = "alice", enabled = true, backendId = "main", streamLimit = 2 });
        Assert.Equal(HttpStatusCode.NotFound, putResponse.StatusCode);
    }

    [Fact]
    public async Task AdminEndpoints_RejectUnauthenticatedNonAdminAndImpersonatedRequests()
    {
        using var factory = CreateFactory(new FakeProvisioner());
        using var unauthClient = CreateClientForPort(factory, AdminPort, token: null);
        using var userClient = CreateClientForPort(factory, AdminPort, UserToken);
        using var impersonatedClient = CreateClientForPort(factory, AdminPort, ImpersonatedAdminToken);

        using var unauth = await unauthClient.GetAsync("/admin/api/users");
        Assert.Equal(HttpStatusCode.Unauthorized, unauth.StatusCode);
        Assert.Equal(SiloAuthFailureCodes.AuthenticationRequired, await ReadProblemCodeAsync(unauth));

        using var nonAdmin = await userClient.GetAsync("/admin/api/users");
        Assert.Equal(HttpStatusCode.Forbidden, nonAdmin.StatusCode);
        Assert.Equal(SiloAuthFailureCodes.AdminRequired, await ReadProblemCodeAsync(nonAdmin));

        using var impersonated = await impersonatedClient.GetAsync("/admin/api/users");
        Assert.Equal(HttpStatusCode.Forbidden, impersonated.StatusCode);
        Assert.Equal(SiloAuthFailureCodes.ImpersonationNotAllowed, await ReadProblemCodeAsync(impersonated));
    }

    [Fact]
    public async Task PutUser_EnableDisableReenableCallsProvisionerBumpsEpochAndWritesAudit()
    {
        var provisioner = new FakeProvisioner();
        using var factory = CreateFactory(provisioner);
        using var adminClient = CreateClientForPort(factory, AdminPort, AdminToken);
        using var alicePublicClient = CreateClientForPort(factory, PublicPort, UserToken);

        // Enable user 42.
        using var enableResponse = await adminClient.PutAsJsonAsync(
            "/admin/api/users/42",
            new { username = "alice", enabled = true, backendId = "main", streamLimit = 3 });
        Assert.Equal(HttpStatusCode.OK, enableResponse.StatusCode);
        Assert.Equal(1, provisioner.EnsureCalls);

        using (var doc = JsonDocument.Parse(await enableResponse.Content.ReadAsStringAsync()))
        {
            var root = doc.RootElement;
            Assert.Equal("42", root.GetProperty("siloUserId").GetString());
            Assert.Equal("alice", root.GetProperty("username").GetString());
            Assert.True(root.GetProperty("enabled").GetBoolean());
            Assert.Equal("main", root.GetProperty("backendId").GetString());
            Assert.Equal(3, root.GetProperty("streamLimit").GetInt32());
            Assert.Equal(0, root.GetProperty("revocationEpoch").GetInt32());
            Assert.True(root.GetProperty("hasCredentials").GetBoolean());
            Assert.False(root.TryGetProperty("apiKey", out _));
            Assert.False(root.TryGetProperty("xcPassword", out _));
        }

        // User 42 can now access /livetv/api/v1/me on the public port.
        using (var me = await alicePublicClient.GetAsync("/livetv/api/v1/me"))
        {
            Assert.Equal(HttpStatusCode.OK, me.StatusCode);
        }

        // Disable user 42 -> bumps revocationEpoch 0 -> 1 and calls DisableUserAsync.
        using var disableResponse = await adminClient.PutAsJsonAsync(
            "/admin/api/users/42",
            new { username = "alice", enabled = false, backendId = "main", streamLimit = 3 });
        Assert.Equal(HttpStatusCode.OK, disableResponse.StatusCode);
        Assert.Equal(1, provisioner.DisableCalls);

        using (var doc = JsonDocument.Parse(await disableResponse.Content.ReadAsStringAsync()))
        {
            var root = doc.RootElement;
            Assert.False(root.GetProperty("enabled").GetBoolean());
            Assert.False(root.GetProperty("hasCredentials").GetBoolean());
            Assert.Equal(1, root.GetProperty("revocationEpoch").GetInt32());
        }

        // Public /me immediately refuses disabled user.
        using (var meAfterDisable = await alicePublicClient.GetAsync("/livetv/api/v1/me"))
        {
            Assert.Equal(HttpStatusCode.Forbidden, meAfterDisable.StatusCode);
            Assert.Equal(SiloAuthFailureCodes.LiveTvNotEnabled, await ReadProblemCodeAsync(meAfterDisable));
        }

        // Re-enable keeps epoch 1 and provisions fresh credentials.
        using var reenableResponse = await adminClient.PutAsJsonAsync(
            "/admin/api/users/42",
            new { username = "alice", enabled = true, backendId = "main", streamLimit = 4 });
        Assert.Equal(HttpStatusCode.OK, reenableResponse.StatusCode);
        Assert.Equal(2, provisioner.EnsureCalls);
        Assert.False(provisioner.LastEnsureRequest!.HasExistingCredentials);

        // Second disable bumps epoch 1 -> 2.
        using var secondDisable = await adminClient.PutAsJsonAsync(
            "/admin/api/users/42",
            new { enabled = false });
        Assert.Equal(HttpStatusCode.OK, secondDisable.StatusCode);
        using (var doc = JsonDocument.Parse(await secondDisable.Content.ReadAsStringAsync()))
        {
            Assert.Equal(2, doc.RootElement.GetProperty("revocationEpoch").GetInt32());
        }

        // Audit log records all 4 transitions newest-first.
        using var auditResponse = await adminClient.GetAsync("/admin/api/audit?limit=10");
        Assert.Equal(HttpStatusCode.OK, auditResponse.StatusCode);
        using var auditDoc = JsonDocument.Parse(await auditResponse.Content.ReadAsStringAsync());
        var entries = auditDoc.RootElement.GetProperty("entries");
        Assert.Equal(4, entries.GetArrayLength());
        Assert.Equal("user.disable", entries[0].GetProperty("action").GetString());
        Assert.Equal("user.enable", entries[1].GetProperty("action").GetString());
        Assert.Equal("user.disable", entries[2].GetProperty("action").GetString());
        Assert.Equal("user.enable", entries[3].GetProperty("action").GetString());
    }

    [Fact]
    public async Task PutUser_AcceptsUnknownIdWithBlankUsernameAndBackfillsFromMe()
    {
        using var factory = CreateFactory(new FakeProvisioner());
        using var adminClient = CreateClientForPort(factory, AdminPort, AdminToken);
        using var newcomerPublicClient = CreateClientForPort(factory, PublicPort, NewcomerToken);

        using var put = await adminClient.PutAsJsonAsync(
            "/admin/api/users/99",
            new { username = "", enabled = true, backendId = "main", streamLimit = 2 });
        Assert.Equal(HttpStatusCode.OK, put.StatusCode);

        using var me = await newcomerPublicClient.GetAsync("/livetv/api/v1/me");
        Assert.Equal(HttpStatusCode.OK, me.StatusCode);

        using var users = await adminClient.GetAsync("/admin/api/users");
        Assert.Equal(HttpStatusCode.OK, users.StatusCode);
        using var doc = JsonDocument.Parse(await users.Content.ReadAsStringAsync());
        var row = Assert.Single(doc.RootElement.GetProperty("users").EnumerateArray());
        Assert.Equal("99", row.GetProperty("siloUserId").GetString());
        Assert.Equal("newcomer", row.GetProperty("username").GetString());
    }

    [Fact]
    public async Task PutUser_WithTamperedCiphertext_Returns500SecretUnreadable()
    {
        using var factory = CreateFactory(new FakeProvisioner());
        using var adminClient = CreateClientForPort(factory, AdminPort, AdminToken);

        using var enable = await adminClient.PutAsJsonAsync(
            "/admin/api/users/42",
            new { username = "alice", enabled = true, backendId = "main", streamLimit = 2 });
        Assert.Equal(HttpStatusCode.OK, enable.StatusCode);

        var dbPath = Path.Combine(_tempDir, "grainwave.db");
        await using (var conn = new SqliteConnection($"Data Source={dbPath}"))
        {
            await conn.OpenAsync();
            var cipher = await conn.ExecuteScalarAsync<byte[]>(
                "SELECT api_key_enc FROM users WHERE silo_user_id = '42';");
            Assert.NotNull(cipher);
            cipher[^1] ^= 0xFF;
            await conn.ExecuteAsync(
                "UPDATE users SET api_key_enc = @Cipher WHERE silo_user_id = '42';",
                new { Cipher = cipher });
        }

        using var update = await adminClient.PutAsJsonAsync(
            "/admin/api/users/42",
            new { username = "alice", enabled = true, backendId = "main", streamLimit = 3 });

        Assert.Equal(HttpStatusCode.InternalServerError, update.StatusCode);
        Assert.Equal("application/problem+json", update.Content.Headers.ContentType?.MediaType);
        Assert.Equal(GatewayProblemCodes.SecretUnreadable, await ReadProblemCodeAsync(update));
    }

    [Fact]
    public async Task BackendsAndValidation_EnforceContractWithoutLeakingSecrets()
    {
        using var factory = CreateFactory(new FakeProvisioner());
        using var adminClient = CreateClientForPort(factory, AdminPort, AdminToken);

        var tracker = factory.Services.GetRequiredService<IBackendStatusTracker>();
        tracker.RecordCatalogSuccess("main", DateTimeOffset.UtcNow.AddSeconds(-30));
        tracker.RecordGuideFailure("main", parseErrors: 4);

        using var backendsResponse = await adminClient.GetAsync("/admin/api/backends");
        Assert.Equal(HttpStatusCode.OK, backendsResponse.StatusCode);
        var body = await backendsResponse.Content.ReadAsStringAsync();
        Assert.DoesNotContain("adminApiKeyFile", body, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("synthetic-admin-key", body, StringComparison.OrdinalIgnoreCase);

        using var doc = JsonDocument.Parse(body);
        var backend = Assert.Single(doc.RootElement.GetProperty("backends").EnumerateArray());
        Assert.Equal("main", backend.GetProperty("id").GetString());
        Assert.Equal("Primary Dispatcharr", backend.GetProperty("name").GetString());
        Assert.Equal(1, backend.GetProperty("channelProfileId").GetInt32());
        Assert.False(backend.GetProperty("catalogStale").GetBoolean());
        Assert.True(backend.GetProperty("guideStale").GetBoolean());
        Assert.Equal(4, backend.GetProperty("guideParseErrors").GetInt32());
        Assert.True(backend.GetProperty("catalogAgeSeconds").GetDouble() >= 29.0);
        Assert.Equal(JsonValueKind.Null, backend.GetProperty("guideAgeSeconds").ValueKind);

        using var badBackend = await adminClient.PutAsJsonAsync(
            "/admin/api/users/42",
            new { username = "alice", enabled = true, backendId = "does-not-exist", streamLimit = 2 });
        Assert.Equal(HttpStatusCode.BadRequest, badBackend.StatusCode);
        Assert.Equal(GatewayProblemCodes.UnknownBackend, await ReadProblemCodeAsync(badBackend));

        using var badLimit = await adminClient.PutAsJsonAsync(
            "/admin/api/users/42",
            new { username = "alice", enabled = true, backendId = "main", streamLimit = 0 });
        Assert.Equal(HttpStatusCode.BadRequest, badLimit.StatusCode);
        Assert.Equal(GatewayProblemCodes.InvalidRequest, await ReadProblemCodeAsync(badLimit));

        using var badAuditLimit = await adminClient.GetAsync("/admin/api/audit?limit=0");
        Assert.Equal(HttpStatusCode.BadRequest, badAuditLimit.StatusCode);
        Assert.Equal(GatewayProblemCodes.InvalidRequest, await ReadProblemCodeAsync(badAuditLimit));
    }

    [Fact]
    public async Task RealLoopbackKestrelListeners_EnforceAdminIsolationAndFullRoundTrip()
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

            // Public port rejects /admin/api/users over real TCP even with admin token.
            using (var req = new HttpRequestMessage(HttpMethod.Get, $"http://127.0.0.1:{realPublicPort}/admin/api/users"))
            {
                req.Headers.Authorization = new("Bearer", AdminToken);
                using var res = await http.SendAsync(req);
                Assert.Equal(HttpStatusCode.NotFound, res.StatusCode);
            }

            // Admin port rejects unauthenticated and non-admin requests over real TCP.
            using (var unauth = await http.GetAsync($"http://127.0.0.1:{realAdminPort}/admin/api/users"))
            {
                Assert.Equal(HttpStatusCode.Unauthorized, unauth.StatusCode);
            }

            using (var nonAdminReq = new HttpRequestMessage(HttpMethod.Get, $"http://127.0.0.1:{realAdminPort}/admin/api/users"))
            {
                nonAdminReq.Headers.Authorization = new("Bearer", UserToken);
                using var nonAdminRes = await http.SendAsync(nonAdminReq);
                Assert.Equal(HttpStatusCode.Forbidden, nonAdminRes.StatusCode);
            }

            // Admin enables user 42 over real loopback HTTP.
            using (var putReq = new HttpRequestMessage(HttpMethod.Put, $"http://127.0.0.1:{realAdminPort}/admin/api/users/42"))
            {
                putReq.Headers.Authorization = new("Bearer", AdminToken);
                putReq.Headers.TryAddWithoutValidation(
                    AdminEndpoints.AdminCsrfHeaderName,
                    AdminEndpoints.AdminCsrfHeaderValue);
                putReq.Content = new StringContent(
                    """{"username":"alice","enabled":true,"backendId":"main","streamLimit":2}""",
                    Encoding.UTF8,
                    "application/json");
                using var putRes = await http.SendAsync(putReq);
                Assert.Equal(HttpStatusCode.OK, putRes.StatusCode);
            }

            // Enabled user calls /livetv/api/v1/me on real public TCP port.
            using (var meReq = new HttpRequestMessage(HttpMethod.Get, $"http://127.0.0.1:{realPublicPort}/livetv/api/v1/me"))
            {
                meReq.Headers.Authorization = new("Bearer", UserToken);
                using var meRes = await http.SendAsync(meReq);
                Assert.Equal(HttpStatusCode.OK, meRes.StatusCode);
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

    [Fact]
    public async Task PutUser_LimitOnlyEdit_DoesNotCancelActiveStreamOrWritePendingRevocationsOrBumpEpoch()
    {
        var provisioner = new FakeProvisioner();
        var revocationWrites = 0;
        using var factory = CreateFactory(
            provisioner,
            wrapStore: inner => new RevocationSpyStore(inner, () => Interlocked.Increment(ref revocationWrites)));
        using var adminClient = CreateClientForPort(factory, AdminPort, AdminToken);

        using var enableResponse = await adminClient.PutAsJsonAsync(
            "/admin/api/users/42",
            new { username = "alice", enabled = true, backendId = "main", streamLimit = 2 });
        Assert.Equal(HttpStatusCode.OK, enableResponse.StatusCode);

        var streams = factory.Services.GetRequiredService<ActiveStreamRegistry>();
        var registration = streams.TryRegister("42", userStreamLimit: 2);
        Assert.Equal(StreamRegistrationStatus.Registered, registration.Status);
        await using var activeStream = registration.Registration!;

        Interlocked.Exchange(ref revocationWrites, 0);

        using var updateResponse = await adminClient.PutAsJsonAsync(
            "/admin/api/users/42",
            new { username = "alice", enabled = true, backendId = "main", streamLimit = 4 });
        Assert.Equal(HttpStatusCode.OK, updateResponse.StatusCode);

        using var doc = JsonDocument.Parse(await updateResponse.Content.ReadAsStringAsync());
        var root = doc.RootElement;
        var updatedAt = root.GetProperty("updatedAt").GetString();
        Assert.False(string.IsNullOrEmpty(updatedAt));
        Assert.Equal($"\"{updatedAt}\"", updateResponse.Headers.ETag?.ToString());
        Assert.Equal(4, root.GetProperty("streamLimit").GetInt32());
        Assert.Equal(0, root.GetProperty("revocationEpoch").GetInt32());
        Assert.True(root.GetProperty("hasCredentials").GetBoolean());
        Assert.False(root.GetProperty("syncPending").GetBoolean());

        Assert.Equal(1, streams.ActiveCountForUser("42"));
        Assert.False(activeStream.IsCancellationRequested);
        Assert.Equal(0, Volatile.Read(ref revocationWrites));
        Assert.True(provisioner.LastEnsureRequest!.HasExistingCredentials);
        Assert.Equal(4, provisioner.LastEnsureRequest.StreamLimit);

        var store = factory.Services.GetRequiredService<IGatewayStore>();
        Assert.False(await store.HasPendingAuthRevocationAsync("42"));
        Assert.Empty(await store.ListPendingBackendRevocationsAsync("42"));
    }

    [Fact]
    public async Task PutUser_IfMatch_MismatchReturns412_MatchingAndAbsentSucceed()
    {
        var provisioner = new FakeProvisioner();
        using var factory = CreateFactory(provisioner);
        using var adminClient = CreateClientForPort(factory, AdminPort, AdminToken);

        using var enableResponse = await adminClient.PutAsJsonAsync(
            "/admin/api/users/42",
            new { username = "alice", enabled = true, backendId = "main", streamLimit = 2 });
        Assert.Equal(HttpStatusCode.OK, enableResponse.StatusCode);

        string initialUpdatedAt;
        using (var doc = JsonDocument.Parse(await enableResponse.Content.ReadAsStringAsync()))
        {
            initialUpdatedAt = doc.RootElement.GetProperty("updatedAt").GetString()!;
        }

        Assert.Equal($"\"{initialUpdatedAt}\"", enableResponse.Headers.ETag?.ToString());

        using (var usersResponse = await adminClient.GetAsync("/admin/api/users"))
        {
            Assert.Equal(HttpStatusCode.OK, usersResponse.StatusCode);
            Assert.NotNull(usersResponse.Headers.ETag);
            using var usersDoc = JsonDocument.Parse(await usersResponse.Content.ReadAsStringAsync());
            var row = Assert.Single(usersDoc.RootElement.GetProperty("users").EnumerateArray());
            Assert.Equal(initialUpdatedAt, row.GetProperty("updatedAt").GetString());
        }

        // Mismatched strong ETag -> 412, row unchanged.
        using (var mismatch = await SendPutWithIfMatchAsync(
                   adminClient,
                   "/admin/api/users/42",
                   new { username = "alice", enabled = true, backendId = "main", streamLimit = 5 },
                   "\"2000-01-01T00:00:00.0000000+00:00\""))
        {
            Assert.Equal(HttpStatusCode.PreconditionFailed, mismatch.StatusCode);
            Assert.Equal(GatewayProblemCodes.PreconditionFailed, await ReadProblemCodeAsync(mismatch));
        }

        // Weak ETag -> 412 (RFC 9110 strong comparison).
        using (var weak = await SendPutWithIfMatchAsync(
                   adminClient,
                   "/admin/api/users/42",
                   new { username = "alice", enabled = true, backendId = "main", streamLimit = 5 },
                   $"W/\"{initialUpdatedAt}\""))
        {
            Assert.Equal(HttpStatusCode.PreconditionFailed, weak.StatusCode);
            Assert.Equal(GatewayProblemCodes.PreconditionFailed, await ReadProblemCodeAsync(weak));
        }

        // Mismatched If-Match on disable -> 412, user stays enabled.
        using (var badDisable = await SendPutWithIfMatchAsync(
                   adminClient,
                   "/admin/api/users/42",
                   new { username = "alice", enabled = false },
                   "\"2000-01-01T00:00:00.0000000+00:00\""))
        {
            Assert.Equal(HttpStatusCode.PreconditionFailed, badDisable.StatusCode);
            Assert.Equal(GatewayProblemCodes.PreconditionFailed, await ReadProblemCodeAsync(badDisable));
        }

        // Non-existent row with If-Match (specific or *) -> 412.
        using (var missingSpecific = await SendPutWithIfMatchAsync(
                   adminClient,
                   "/admin/api/users/99",
                   new { username = "newcomer", enabled = true, backendId = "main", streamLimit = 2 },
                   "\"2000-01-01T00:00:00.0000000+00:00\""))
        {
            Assert.Equal(HttpStatusCode.PreconditionFailed, missingSpecific.StatusCode);
            Assert.Equal(GatewayProblemCodes.PreconditionFailed, await ReadProblemCodeAsync(missingSpecific));
        }

        using (var missingAny = await SendPutWithIfMatchAsync(
                   adminClient,
                   "/admin/api/users/99",
                   new { username = "newcomer", enabled = true, backendId = "main", streamLimit = 2 },
                   "*"))
        {
            Assert.Equal(HttpStatusCode.PreconditionFailed, missingAny.StatusCode);
            Assert.Equal(GatewayProblemCodes.PreconditionFailed, await ReadProblemCodeAsync(missingAny));
        }

        var store = factory.Services.GetRequiredService<IGatewayStore>();
        var unchanged = await store.FindUserAsync("42");
        Assert.NotNull(unchanged);
        Assert.True(unchanged.Enabled);
        Assert.Equal(2, unchanged.StreamLimit);
        Assert.Equal(initialUpdatedAt, unchanged.UpdatedAt);
        Assert.Null(await store.FindUserAsync("99"));

        // Matching quoted ETag -> 200 OK and new updatedAt/ETag.
        string secondUpdatedAt;
        using (var matchedQuoted = await SendPutWithIfMatchAsync(
                   adminClient,
                   "/admin/api/users/42",
                   new { username = "alice", enabled = true, backendId = "main", streamLimit = 3 },
                   $"\"{initialUpdatedAt}\""))
        {
            Assert.Equal(HttpStatusCode.OK, matchedQuoted.StatusCode);
            using var doc = JsonDocument.Parse(await matchedQuoted.Content.ReadAsStringAsync());
            secondUpdatedAt = doc.RootElement.GetProperty("updatedAt").GetString()!;
            Assert.Equal(3, doc.RootElement.GetProperty("streamLimit").GetInt32());
            Assert.Equal($"\"{secondUpdatedAt}\"", matchedQuoted.Headers.ETag?.ToString());
        }

        // Stale ETag -> 412.
        using (var stale = await SendPutWithIfMatchAsync(
                   adminClient,
                   "/admin/api/users/42",
                   new { username = "alice", enabled = true, backendId = "main", streamLimit = 6 },
                   $"\"{initialUpdatedAt}\""))
        {
            Assert.Equal(HttpStatusCode.PreconditionFailed, stale.StatusCode);
            Assert.Equal(GatewayProblemCodes.PreconditionFailed, await ReadProblemCodeAsync(stale));
        }

        // Matching unquoted updatedAt -> 200 OK.
        using (var matchedUnquoted = await SendPutWithIfMatchAsync(
                   adminClient,
                   "/admin/api/users/42",
                   new { username = "alice", enabled = true, backendId = "main", streamLimit = 4 },
                   secondUpdatedAt))
        {
            Assert.Equal(HttpStatusCode.OK, matchedUnquoted.StatusCode);
            using var doc = JsonDocument.Parse(await matchedUnquoted.Content.ReadAsStringAsync());
            Assert.Equal(4, doc.RootElement.GetProperty("streamLimit").GetInt32());
        }

        // Absent If-Match -> 200 OK.
        using (var absent = await adminClient.PutAsJsonAsync(
                   "/admin/api/users/42",
                   new { username = "alice", enabled = true, backendId = "main", streamLimit = 5 }))
        {
            Assert.Equal(HttpStatusCode.OK, absent.StatusCode);
            using var doc = JsonDocument.Parse(await absent.Content.ReadAsStringAsync());
            Assert.Equal(5, doc.RootElement.GetProperty("streamLimit").GetInt32());
        }
    }

    [Fact]
    public async Task PutUser_MetadataOnly_WhenCredentialRotationWriteFails_FailsClosedCancelsStreamsAndRollsBack()
    {
        var provisioner = new FakeProvisioner
        {
            RotateOnExistingCredentials = true,
        };
        CancellationToken? rotationUpsertToken = null;
        var failRotationWrite = false;
        using var factory = CreateFactory(
            provisioner,
            wrapStore: inner => new UpsertInterceptStore(
                inner,
                (command, ct) =>
                {
                    if (failRotationWrite && !command.MetadataOnly && (command.ApiKey is not null || command.XcPassword is not null))
                    {
                        rotationUpsertToken = ct;
                        throw new SqliteException("simulated write failure", 1);
                    }
                }));
        using var adminClient = CreateClientForPort(factory, AdminPort, AdminToken);
        using var alicePublicClient = CreateClientForPort(factory, PublicPort, UserToken);

        using var enableResponse = await adminClient.PutAsJsonAsync(
            "/admin/api/users/42",
            new { username = "alice", enabled = true, backendId = "main", streamLimit = 2 });
        Assert.Equal(HttpStatusCode.OK, enableResponse.StatusCode);

        var streams = factory.Services.GetRequiredService<ActiveStreamRegistry>();
        var registration = streams.TryRegister("42", userStreamLimit: 2);
        Assert.Equal(StreamRegistrationStatus.Registered, registration.Status);
        await using var activeStream = registration.Registration!;

        failRotationWrite = true;
        using var updateResponse = await adminClient.PutAsJsonAsync(
            "/admin/api/users/42",
            new { username = "alice", enabled = true, backendId = "main", streamLimit = 4 });
        Assert.Equal(HttpStatusCode.InternalServerError, updateResponse.StatusCode);

        Assert.NotNull(rotationUpsertToken);
        Assert.False(rotationUpsertToken!.Value.CanBeCanceled);
        Assert.True(activeStream.IsCancellationRequested);
        Assert.Equal(1, provisioner.DisableCalls);

        var store = factory.Services.GetRequiredService<IGatewayStore>();
        var row = await store.FindUserAsync("42");
        Assert.NotNull(row);
        Assert.False(row!.Enabled);
        Assert.False(row.HasCredentials);
        Assert.Equal(4, row.StreamLimit);

        using var meAfter = await alicePublicClient.GetAsync("/livetv/api/v1/me");
        Assert.Equal(HttpStatusCode.Forbidden, meAfter.StatusCode);
    }

    [Fact]
    public async Task PutUser_IfMatch_SurvivesUsernameBackfillFromMe()
    {
        using var factory = CreateFactory(new FakeProvisioner());
        using var adminClient = CreateClientForPort(factory, AdminPort, AdminToken);
        using var newcomerPublicClient = CreateClientForPort(factory, PublicPort, NewcomerToken);

        using var put = await adminClient.PutAsJsonAsync(
            "/admin/api/users/99",
            new { username = "", enabled = true, backendId = "main", streamLimit = 2 });
        Assert.Equal(HttpStatusCode.OK, put.StatusCode);
        var originalETag = put.Headers.ETag!.ToString();

        string originalUpdatedAt;
        using (var doc = JsonDocument.Parse(await put.Content.ReadAsStringAsync()))
        {
            originalUpdatedAt = doc.RootElement.GetProperty("updatedAt").GetString()!;
        }

        // Backfilling username from /me must not bump updated_at.
        using (var me = await newcomerPublicClient.GetAsync("/livetv/api/v1/me"))
        {
            Assert.Equal(HttpStatusCode.OK, me.StatusCode);
        }

        var store = factory.Services.GetRequiredService<IGatewayStore>();
        var afterBackfill = await store.FindUserAsync("99");
        Assert.NotNull(afterBackfill);
        Assert.Equal("newcomer", afterBackfill!.Username);
        Assert.Equal(originalUpdatedAt, afterBackfill.UpdatedAt);

        // Concurrent admin PUT using the pre-backfill If-Match ETag still succeeds.
        using var update = await SendPutWithIfMatchAsync(
            adminClient,
            "/admin/api/users/99",
            new { enabled = true, backendId = "main", streamLimit = 4 },
            originalETag);
        Assert.Equal(HttpStatusCode.OK, update.StatusCode);

        var afterUpdate = await store.FindUserAsync("99");
        Assert.NotNull(afterUpdate);
        Assert.True(afterUpdate!.Enabled);
        Assert.Equal(4, afterUpdate.StreamLimit);
        Assert.Equal("newcomer", afterUpdate.Username);
    }

    [Fact]
    public async Task PutUser_IfMatch_TimestampDriftAfterCredentialRotation_DoesNotDisableUser()
    {
        var dbPath = Path.Combine(_tempDir, "grainwave.db");
        var driftTimestamp = false;
        var provisioner = new FakeProvisioner
        {
            RotateOnExistingCredentials = true,
            OnEnsure = _ =>
            {
                if (!driftTimestamp)
                {
                    return;
                }

                // Simulate an out-of-lock updated_at bump (e.g. pre-fix BackfillUsernameAsync)
                // after the initial If-Match check passed and Dispatcharr rotated credentials.
                using var conn = new SqliteConnection($"Data Source={dbPath}");
                conn.Open();
                conn.Execute(
                    "UPDATE users SET updated_at = '2099-01-01T00:00:00.0000000+00:00' WHERE silo_user_id = '42';");
            },
        };

        using var factory = CreateFactory(provisioner);
        using var adminClient = CreateClientForPort(factory, AdminPort, AdminToken);
        using var alicePublicClient = CreateClientForPort(factory, PublicPort, UserToken);

        using var enableResponse = await adminClient.PutAsJsonAsync(
            "/admin/api/users/42",
            new { username = "alice", enabled = true, backendId = "main", streamLimit = 2 });
        Assert.Equal(HttpStatusCode.OK, enableResponse.StatusCode);
        var originalETag = enableResponse.Headers.ETag!.ToString();

        // Force the non-metadata-only PUT path (final UpsertEnabledUserAsync enforces If-Match).
        var store = factory.Services.GetRequiredService<IGatewayStore>();
        await store.RecordPendingAuthRevocationAsync("42", "test_force_full_path");

        driftTimestamp = true;
        using var update = await SendPutWithIfMatchAsync(
            adminClient,
            "/admin/api/users/42",
            new { username = "alice", enabled = true, backendId = "main", streamLimit = 4 },
            originalETag);
        Assert.Equal(HttpStatusCode.OK, update.StatusCode);

        Assert.Equal(0, provisioner.DisableCalls);
        var updated = await store.FindUserAsync("42");
        Assert.NotNull(updated);
        Assert.True(updated!.Enabled);
        Assert.True(updated.HasCredentials);
        Assert.Equal(4, updated.StreamLimit);
        Assert.False(await store.HasPendingAuthRevocationAsync("42"));
        Assert.Empty(await store.ListPendingBackendRevocationsAsync("42"));

        using var me = await alicePublicClient.GetAsync("/livetv/api/v1/me");
        Assert.Equal(HttpStatusCode.OK, me.StatusCode);
    }

    [Fact]
    public async Task PutUser_LimitOnlyEdit_WhenProvisionerFails_KeepsRowChangeAndReportsSyncPending()
    {
        var provisioner = new FakeProvisioner();
        using var factory = CreateFactory(provisioner);
        using var adminClient = CreateClientForPort(factory, AdminPort, AdminToken);
        using var alicePublicClient = CreateClientForPort(factory, PublicPort, UserToken);

        using var enableResponse = await adminClient.PutAsJsonAsync(
            "/admin/api/users/42",
            new { username = "alice", enabled = true, backendId = "main", streamLimit = 2 });
        Assert.Equal(HttpStatusCode.OK, enableResponse.StatusCode);

        var streams = factory.Services.GetRequiredService<ActiveStreamRegistry>();
        var registration = streams.TryRegister("42", userStreamLimit: 2);
        Assert.Equal(StreamRegistrationStatus.Registered, registration.Status);
        await using var activeStream = registration.Registration!;

        provisioner.NextEnsureException = new ProvisionerUnavailableException("dispatcharr unreachable");

        using var updateResponse = await adminClient.PutAsJsonAsync(
            "/admin/api/users/42",
            new { username = "alice", enabled = true, backendId = "main", streamLimit = 5 });
        Assert.Equal(HttpStatusCode.OK, updateResponse.StatusCode);

        using var doc = JsonDocument.Parse(await updateResponse.Content.ReadAsStringAsync());
        var root = doc.RootElement;
        var updatedAt = root.GetProperty("updatedAt").GetString();
        Assert.False(string.IsNullOrEmpty(updatedAt));
        Assert.Equal($"\"{updatedAt}\"", updateResponse.Headers.ETag?.ToString());
        Assert.True(root.GetProperty("enabled").GetBoolean());
        Assert.Equal(5, root.GetProperty("streamLimit").GetInt32());
        Assert.Equal(0, root.GetProperty("revocationEpoch").GetInt32());
        Assert.True(root.GetProperty("syncPending").GetBoolean());

        Assert.Equal(1, streams.ActiveCountForUser("42"));
        Assert.False(activeStream.IsCancellationRequested);

        var store = factory.Services.GetRequiredService<IGatewayStore>();
        Assert.False(await store.HasPendingAuthRevocationAsync("42"));
        Assert.Empty(await store.ListPendingBackendRevocationsAsync("42"));
        Assert.Equal(5, (await store.FindUserAsync("42"))!.StreamLimit);

        // User must remain authorized (not failed closed) during/after metadata sync drift.
        using var meResponse = await alicePublicClient.GetAsync("/livetv/api/v1/me");
        Assert.Equal(HttpStatusCode.OK, meResponse.StatusCode);
    }

    [Fact]
    public async Task Groups_CrudAndDeleteConstraints_EnforcedByForeignKeys()
    {
        using var factory = CreateFactory(new FakeProvisioner());
        using var adminClient = CreateClientForPort(factory, AdminPort, AdminToken);

        // Create group -> 201 Created.
        using var createResponse = await adminClient.PostAsJsonAsync(
            "/admin/api/groups",
            new { name = "  Smith household  ", streamLimit = 2 });
        Assert.Equal(HttpStatusCode.Created, createResponse.StatusCode);
        using var createDoc = JsonDocument.Parse(await createResponse.Content.ReadAsStringAsync());
        var groupId = createDoc.RootElement.GetProperty("id").GetString()!;
        Assert.False(string.IsNullOrWhiteSpace(groupId));
        Assert.Equal("Smith household", createDoc.RootElement.GetProperty("name").GetString());
        Assert.Equal(2, createDoc.RootElement.GetProperty("streamLimit").GetInt32());
        Assert.Equal(0, createDoc.RootElement.GetProperty("memberCount").GetInt32());
        Assert.Equal(0, createDoc.RootElement.GetProperty("enabledMemberCount").GetInt32());
        Assert.Equal($"/admin/api/groups/{groupId}", createResponse.Headers.Location?.ToString());

        // Duplicate name (case-insensitive) -> 409 group_name_taken.
        using var dupResponse = await adminClient.PostAsJsonAsync(
            "/admin/api/groups",
            new { name = "smith household", streamLimit = 3 });
        Assert.Equal(HttpStatusCode.Conflict, dupResponse.StatusCode);
        Assert.Equal(GatewayProblemCodes.GroupNameTaken, await ReadProblemCodeAsync(dupResponse));

        // Update missing group -> 404 group_not_found.
        using var updateMissing = await adminClient.PutAsJsonAsync(
            "/admin/api/groups/does-not-exist",
            new { name = "Other", streamLimit = 2 });
        Assert.Equal(HttpStatusCode.NotFound, updateMissing.StatusCode);
        Assert.Equal(GatewayProblemCodes.GroupNotFound, await ReadProblemCodeAsync(updateMissing));

        // Assign user 42 to the group.
        using var enableResponse = await adminClient.PutAsJsonAsync(
            "/admin/api/users/42",
            new { username = "alice", enabled = true, backendId = "main", streamLimit = 4, groupId });
        Assert.Equal(HttpStatusCode.OK, enableResponse.StatusCode);

        // Non-empty group delete -> 409 group_has_members.
        using var deleteWithMember = await adminClient.DeleteAsync($"/admin/api/groups/{groupId}");
        Assert.Equal(HttpStatusCode.Conflict, deleteWithMember.StatusCode);
        Assert.Equal(GatewayProblemCodes.GroupHasMembers, await ReadProblemCodeAsync(deleteWithMember));

        // Remove user from group, then set as default group in settings -> still 409 group_has_members.
        using var clearGroup = await adminClient.PutAsJsonAsync(
            "/admin/api/users/42/group",
            new { groupId = (string?)null });
        Assert.Equal(HttpStatusCode.OK, clearGroup.StatusCode);

        using var setDefault = await adminClient.PutAsJsonAsync(
            "/admin/api/settings",
            new
            {
                autoEnable = false,
                defaultStreamLimit = 1,
                defaultBackendId = "main",
                defaultGroupId = groupId,
                autoEnableAfterSiloUserId = 0,
            });
        Assert.Equal(HttpStatusCode.OK, setDefault.StatusCode);

        using var deleteDefaultGroup = await adminClient.DeleteAsync($"/admin/api/groups/{groupId}");
        Assert.Equal(HttpStatusCode.Conflict, deleteDefaultGroup.StatusCode);
        Assert.Equal(GatewayProblemCodes.GroupHasMembers, await ReadProblemCodeAsync(deleteDefaultGroup));

        // Clear default group -> delete succeeds with 204.
        using var clearDefault = await adminClient.PutAsJsonAsync(
            "/admin/api/settings",
            new
            {
                autoEnable = false,
                defaultStreamLimit = 1,
                defaultBackendId = "main",
                defaultGroupId = (string?)null,
                autoEnableAfterSiloUserId = 0,
            });
        Assert.Equal(HttpStatusCode.OK, clearDefault.StatusCode);

        using var deleteEmpty = await adminClient.DeleteAsync($"/admin/api/groups/{groupId}");
        Assert.Equal(HttpStatusCode.NoContent, deleteEmpty.StatusCode);

        // Deleting again -> 404 group_not_found.
        using var deleteAgain = await adminClient.DeleteAsync($"/admin/api/groups/{groupId}");
        Assert.Equal(HttpStatusCode.NotFound, deleteAgain.StatusCode);
        Assert.Equal(GatewayProblemCodes.GroupNotFound, await ReadProblemCodeAsync(deleteAgain));
    }

    [Fact]
    public async Task PutUser_TriStateGroupId_AndEffectiveStreamLimit()
    {
        var provisioner = new FakeProvisioner();
        using var factory = CreateFactory(provisioner);
        using var adminClient = CreateClientForPort(factory, AdminPort, AdminToken);

        using var createGroup = await adminClient.PostAsJsonAsync(
            "/admin/api/groups",
            new { name = "Household A", streamLimit = 2 });
        Assert.Equal(HttpStatusCode.Created, createGroup.StatusCode);
        using var groupDoc = JsonDocument.Parse(await createGroup.Content.ReadAsStringAsync());
        var groupId = groupDoc.RootElement.GetProperty("id").GetString()!;

        // Bad group on enable -> 400 group_not_found without provisioning user.
        using var badGroup = await adminClient.PutAsJsonAsync(
            "/admin/api/users/42",
            new { username = "alice", enabled = true, backendId = "main", streamLimit = 4, groupId = "missing-group" });
        Assert.Equal(HttpStatusCode.BadRequest, badGroup.StatusCode);
        Assert.Equal(GatewayProblemCodes.GroupNotFound, await ReadProblemCodeAsync(badGroup));
        Assert.Equal(0, provisioner.EnsureCalls);

        // Enable + assign group atomically in one PUT.
        using var enableWithGroup = await adminClient.PutAsJsonAsync(
            "/admin/api/users/42",
            new { username = "alice", enabled = true, backendId = "main", streamLimit = 4, groupId });
        Assert.Equal(HttpStatusCode.OK, enableWithGroup.StatusCode);
        Assert.Equal(1, provisioner.EnsureCalls);
        using (var doc = JsonDocument.Parse(await enableWithGroup.Content.ReadAsStringAsync()))
        {
            Assert.Equal(groupId, doc.RootElement.GetProperty("groupId").GetString());
            Assert.Equal("Household A", doc.RootElement.GetProperty("groupName").GetString());
            Assert.Equal(2, doc.RootElement.GetProperty("groupStreamLimit").GetInt32());
            Assert.Equal(2, doc.RootElement.GetProperty("effectiveStreamLimit").GetInt32());
        }

        // Absent groupId keeps existing group.
        using var absentKeep = await adminClient.PutAsJsonAsync(
            "/admin/api/users/42",
            new { username = "alice", enabled = true, backendId = "main", streamLimit = 5 });
        Assert.Equal(HttpStatusCode.OK, absentKeep.StatusCode);
        using (var doc = JsonDocument.Parse(await absentKeep.Content.ReadAsStringAsync()))
        {
            Assert.Equal(groupId, doc.RootElement.GetProperty("groupId").GetString());
            Assert.Equal(2, doc.RootElement.GetProperty("effectiveStreamLimit").GetInt32());
        }

        // GET /users exposes groupName, groupStreamLimit, and effectiveStreamLimit = min(user, group).
        using var listResponse = await adminClient.GetAsync("/admin/api/users");
        Assert.Equal(HttpStatusCode.OK, listResponse.StatusCode);
        using (var doc = JsonDocument.Parse(await listResponse.Content.ReadAsStringAsync()))
        {
            var user = doc.RootElement.GetProperty("users")[0];
            Assert.Equal(groupId, user.GetProperty("groupId").GetString());
            Assert.Equal("Household A", user.GetProperty("groupName").GetString());
            Assert.Equal(2, user.GetProperty("groupStreamLimit").GetInt32());
            Assert.Equal(2, user.GetProperty("effectiveStreamLimit").GetInt32());
        }

        // Explicit null groupId clears group without calling Dispatcharr (groupId-only metadata change).
        var callsBeforeClear = provisioner.EnsureCalls;
        using var clearNull = await adminClient.PutAsync(
            "/admin/api/users/42",
            new StringContent(
                """{"username":"alice","enabled":true,"backendId":"main","streamLimit":5,"groupId":null}""",
                Encoding.UTF8,
                "application/json"));
        Assert.Equal(HttpStatusCode.OK, clearNull.StatusCode);
        Assert.Equal(callsBeforeClear, provisioner.EnsureCalls);
        using (var doc = JsonDocument.Parse(await clearNull.Content.ReadAsStringAsync()))
        {
            Assert.Equal(JsonValueKind.Null, doc.RootElement.GetProperty("groupId").ValueKind);
            Assert.Equal(JsonValueKind.Null, doc.RootElement.GetProperty("groupName").ValueKind);
            Assert.Equal(JsonValueKind.Null, doc.RootElement.GetProperty("groupStreamLimit").ValueKind);
            Assert.Equal(5, doc.RootElement.GetProperty("effectiveStreamLimit").GetInt32());
        }
    }

    [Fact]
    public async Task PutUserGroup_DoesNotBumpEpochCallDispatcharrOrCancelStreams_AndHonorsIfMatch()
    {
        var provisioner = new FakeProvisioner();
        using var factory = CreateFactory(provisioner);
        using var adminClient = CreateClientForPort(factory, AdminPort, AdminToken);

        // Missing user -> 404.
        using var missingUser = await adminClient.PutAsJsonAsync(
            "/admin/api/users/999/group",
            new { groupId = (string?)null });
        Assert.Equal(HttpStatusCode.NotFound, missingUser.StatusCode);

        using var createGroup = await adminClient.PostAsJsonAsync(
            "/admin/api/groups",
            new { name = "Pool", streamLimit = 3 });
        Assert.Equal(HttpStatusCode.Created, createGroup.StatusCode);
        using var groupDoc = JsonDocument.Parse(await createGroup.Content.ReadAsStringAsync());
        var groupId = groupDoc.RootElement.GetProperty("id").GetString()!;

        using var enableResponse = await adminClient.PutAsJsonAsync(
            "/admin/api/users/42",
            new { username = "alice", enabled = true, backendId = "main", streamLimit = 2 });
        Assert.Equal(HttpStatusCode.OK, enableResponse.StatusCode);
        var originalETag = enableResponse.Headers.ETag!.ToString();

        var streams = factory.Services.GetRequiredService<ActiveStreamRegistry>();
        var registration = streams.TryRegister("42", userStreamLimit: 2);
        Assert.Equal(StreamRegistrationStatus.Registered, registration.Status);
        await using var activeStream = registration.Registration!;

        var ensureCallsBefore = provisioner.EnsureCalls;
        var disableCallsBefore = provisioner.DisableCalls;

        // Stale If-Match -> 412.
        using var staleResponse = await SendPutWithIfMatchAsync(
            adminClient,
            "/admin/api/users/42/group",
            new { groupId },
            "\"2020-01-01T00:00:00.0000000+00:00\"");
        Assert.Equal(HttpStatusCode.PreconditionFailed, staleResponse.StatusCode);
        Assert.Equal(GatewayProblemCodes.PreconditionFailed, await ReadProblemCodeAsync(staleResponse));

        // Matching If-Match with X-Grainwave-Actor -> 200 OK, no Dispatcharr call, no epoch bump, no stream cancel.
        using var request = new HttpRequestMessage(HttpMethod.Put, "/admin/api/users/42/group")
        {
            Content = JsonContent.Create(new { groupId }),
        };
        request.Headers.TryAddWithoutValidation("If-Match", originalETag);
        request.Headers.TryAddWithoutValidation(AdminEndpoints.AdminActorHeaderName, "  plugin\u0007-admin  ");
        using var setResponse = await adminClient.SendAsync(request);
        Assert.Equal(HttpStatusCode.OK, setResponse.StatusCode);
        Assert.NotEqual(originalETag, setResponse.Headers.ETag?.ToString());

        using var doc = JsonDocument.Parse(await setResponse.Content.ReadAsStringAsync());
        Assert.Equal(groupId, doc.RootElement.GetProperty("groupId").GetString());
        Assert.Equal(0, doc.RootElement.GetProperty("revocationEpoch").GetInt32());
        Assert.Equal(2, doc.RootElement.GetProperty("effectiveStreamLimit").GetInt32());

        Assert.Equal(ensureCallsBefore, provisioner.EnsureCalls);
        Assert.Equal(disableCallsBefore, provisioner.DisableCalls);
        Assert.Equal(1, streams.ActiveCountForUser("42"));
        Assert.False(activeStream.IsCancellationRequested);

        // Verify sanitized actor header was stored in audit row.
        using var auditResponse = await adminClient.GetAsync("/admin/api/audit?limit=5");
        Assert.Equal(HttpStatusCode.OK, auditResponse.StatusCode);
        using var auditDoc = JsonDocument.Parse(await auditResponse.Content.ReadAsStringAsync());
        var latest = auditDoc.RootElement.GetProperty("entries")[0];
        Assert.Equal("user.group_set", latest.GetProperty("action").GetString());
        Assert.Equal("plugin-admin", latest.GetProperty("reportedActor").GetString());
    }

    [Fact]
    public async Task Settings_ValidationAndPersistence()
    {
        using var factory = CreateFactory(new FakeProvisioner());
        using var adminClient = CreateClientForPort(factory, AdminPort, AdminToken);

        // Initial defaults.
        using var getInitial = await adminClient.GetAsync("/admin/api/settings");
        Assert.Equal(HttpStatusCode.OK, getInitial.StatusCode);
        using (var doc = JsonDocument.Parse(await getInitial.Content.ReadAsStringAsync()))
        {
            Assert.False(doc.RootElement.GetProperty("autoEnable").GetBoolean());
            Assert.Equal(1, doc.RootElement.GetProperty("defaultStreamLimit").GetInt32());
            Assert.Equal(0, doc.RootElement.GetProperty("autoEnableAfterSiloUserId").GetInt64());
        }

        // Bad backend -> 400 unknown_backend.
        using var badBackend = await adminClient.PutAsJsonAsync(
            "/admin/api/settings",
            new { autoEnable = false, defaultStreamLimit = 1, defaultBackendId = "nope", defaultGroupId = (string?)null, autoEnableAfterSiloUserId = 0 });
        Assert.Equal(HttpStatusCode.BadRequest, badBackend.StatusCode);
        Assert.Equal(GatewayProblemCodes.UnknownBackend, await ReadProblemCodeAsync(badBackend));

        // autoEnable without backend -> 400 invalid_request.
        using var autoEnableNoBackend = await adminClient.PutAsJsonAsync(
            "/admin/api/settings",
            new { autoEnable = true, defaultStreamLimit = 1, defaultBackendId = (string?)null, defaultGroupId = (string?)null, autoEnableAfterSiloUserId = 0 });
        Assert.Equal(HttpStatusCode.BadRequest, autoEnableNoBackend.StatusCode);
        Assert.Equal(GatewayProblemCodes.InvalidRequest, await ReadProblemCodeAsync(autoEnableNoBackend));

        // Bad group -> 400 group_not_found.
        using var badGroup = await adminClient.PutAsJsonAsync(
            "/admin/api/settings",
            new { autoEnable = false, defaultStreamLimit = 1, defaultBackendId = "main", defaultGroupId = "missing", autoEnableAfterSiloUserId = 0 });
        Assert.Equal(HttpStatusCode.BadRequest, badGroup.StatusCode);
        Assert.Equal(GatewayProblemCodes.GroupNotFound, await ReadProblemCodeAsync(badGroup));

        // Limit out of range -> 400 invalid_request.
        using var badLimitLow = await adminClient.PutAsJsonAsync(
            "/admin/api/settings",
            new { autoEnable = false, defaultStreamLimit = 0, defaultBackendId = "main", defaultGroupId = (string?)null, autoEnableAfterSiloUserId = 0 });
        Assert.Equal(HttpStatusCode.BadRequest, badLimitLow.StatusCode);
        Assert.Equal(GatewayProblemCodes.InvalidRequest, await ReadProblemCodeAsync(badLimitLow));

        using var badLimitHigh = await adminClient.PutAsJsonAsync(
            "/admin/api/settings",
            new { autoEnable = false, defaultStreamLimit = 65, defaultBackendId = "main", defaultGroupId = (string?)null, autoEnableAfterSiloUserId = 0 });
        Assert.Equal(HttpStatusCode.BadRequest, badLimitHigh.StatusCode);
        Assert.Equal(GatewayProblemCodes.InvalidRequest, await ReadProblemCodeAsync(badLimitHigh));

        // Negative cutoff -> 400 invalid_request.
        using var badCutoff = await adminClient.PutAsJsonAsync(
            "/admin/api/settings",
            new { autoEnable = false, defaultStreamLimit = 1, defaultBackendId = "main", defaultGroupId = (string?)null, autoEnableAfterSiloUserId = -1 });
        Assert.Equal(HttpStatusCode.BadRequest, badCutoff.StatusCode);
        Assert.Equal(GatewayProblemCodes.InvalidRequest, await ReadProblemCodeAsync(badCutoff));

        // Valid save round-trips with updatedAt.
        using var createGroup = await adminClient.PostAsJsonAsync(
            "/admin/api/groups",
            new { name = "Default Pool", streamLimit = 4 });
        using var groupDoc = JsonDocument.Parse(await createGroup.Content.ReadAsStringAsync());
        var groupId = groupDoc.RootElement.GetProperty("id").GetString()!;

        using var saveOk = await adminClient.PutAsJsonAsync(
            "/admin/api/settings",
            new { autoEnable = true, defaultStreamLimit = 2, defaultBackendId = "main", defaultGroupId = groupId, autoEnableAfterSiloUserId = 10 });
        Assert.Equal(HttpStatusCode.OK, saveOk.StatusCode);
        using var savedDoc = JsonDocument.Parse(await saveOk.Content.ReadAsStringAsync());
        Assert.True(savedDoc.RootElement.GetProperty("autoEnable").GetBoolean());
        Assert.Equal(2, savedDoc.RootElement.GetProperty("defaultStreamLimit").GetInt32());
        Assert.Equal("main", savedDoc.RootElement.GetProperty("defaultBackendId").GetString());
        Assert.Equal(groupId, savedDoc.RootElement.GetProperty("defaultGroupId").GetString());
        Assert.Equal(10, savedDoc.RootElement.GetProperty("autoEnableAfterSiloUserId").GetInt64());
        Assert.False(string.IsNullOrWhiteSpace(savedDoc.RootElement.GetProperty("updatedAt").GetString()));
    }

    [Fact]
    public async Task PutUser_RecordsTheListGivenToDispatcharr_AndKeepsTheUserPendingWhenThatFails()
    {
        File.WriteAllText(
            _backendsFile,
            """
            [
              {
                "id": "main",
                "name": "Primary Dispatcharr",
                "baseUrl": "http://127.0.0.1:19191",
                "adminApiKeyFile": "/secrets/synthetic-admin-key",
                "channelProfileId": 1,
                "providers": [{"id": "bluefire", "name": "BlueFire", "m3uAccountIds": [4]}]
              }
            ]
            """);
        var provisioner = new FakeProvisioner();
        using var factory = CreateFactory(provisioner);
        using var admin = CreateClientForPort(factory, AdminPort, AdminToken);
        var store = factory.Services.GetRequiredService<IGatewayStore>();
        var bluefire = ProviderList.Create(["bluefire"]);

        async Task<StoredUserSummary> PutAsync(int streamLimit)
        {
            using var response = await admin.PutAsJsonAsync(
                "/admin/api/users/42",
                new { username = "alice", enabled = true, backendId = "main", streamLimit });
            Assert.Equal(HttpStatusCode.OK, response.StatusCode);
            return (await store.FindUserAsync("42"))!;
        }

        Assert.False((await PutAsync(1)).SyncPending);

        await store.SetUserProviderListAsync(new SetUserProviderListCommand("42", bluefire, "admin"));
        provisioner.PersistentEnsureException = new ProvisionerUnavailableException("synthetic");
        Assert.True((await PutAsync(2)).SyncPending);
        provisioner.PersistentEnsureException = null;

        var synced = await PutAsync(3);
        Assert.Equal(bluefire, provisioner.LastEnsureRequest?.EffectiveProviderList);
        Assert.Equal(bluefire, synced.SyncedProviderList);

        // Nothing new to push: a failure leaves the recorded list.
        provisioner.NextEnsureException = new ProvisionerUnavailableException("synthetic");
        Assert.Equal(bluefire, (await PutAsync(4)).SyncedProviderList);

        // New credentials are stored together with the list the account was created on.
        await store.SetUserProviderListAsync(new SetUserProviderListCommand("42", null, "admin"));
        provisioner.RotateOnExistingCredentials = true;
        var rotated = await PutAsync(5);
        Assert.Null(rotated.SyncedProviderList);
        Assert.False(rotated.SyncPending);
    }

    private WebApplicationFactory<Program> CreateFactory(
        IDispatcharrProvisioner provisioner,
        Func<IGatewayStore, IGatewayStore>? wrapStore = null)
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
                services.AddSingleton(provisioner);
                if (wrapStore is not null)
                {
                    services.RemoveAll<IGatewayStore>();
                    services.RemoveAll<IUserStore>();
                    services.AddSingleton<IGatewayStore>(sp => wrapStore(sp.GetRequiredService<SqliteStore>()));
                    services.AddSingleton<IUserStore>(sp => sp.GetRequiredService<IGatewayStore>());
                }
                services.AddSingleton<IStartupFilter, SimulatedListenerPortStartupFilter>();
            });
        });
    }

    private static Task<HttpResponseMessage> SendPutWithIfMatchAsync(
        HttpClient client,
        string path,
        object body,
        string ifMatch)
    {
        var request = new HttpRequestMessage(HttpMethod.Put, path)
        {
            Content = JsonContent.Create(body),
        };
        request.Headers.TryAddWithoutValidation("If-Match", ifMatch);
        return client.SendAsync(request);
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
                UserToken => SiloAccountResult.Valid(AliceAccount),
                NewcomerToken => SiloAccountResult.Valid(NewcomerAccount),
                ImpersonatedAdminToken => SiloAccountResult.Valid(ImpersonatedAdmin),
                _ => SiloAccountResult.Unauthorized(),
            };

            return Task.FromResult(result);
        }
    }

    private sealed class FakeProvisioner : IDispatcharrProvisioner
    {
        private int _ensureCalls;
        private int _disableCalls;

        public int EnsureCalls => Volatile.Read(ref _ensureCalls);

        public int DisableCalls => Volatile.Read(ref _disableCalls);

        public DispatcharrEnsureUserRequest? LastEnsureRequest { get; private set; }

        public Exception? NextEnsureException { get; set; }

        public Exception? PersistentEnsureException { get; set; }

        public bool RotateOnExistingCredentials { get; set; }

        public Action<DispatcharrEnsureUserRequest>? OnEnsure { get; set; }

        public Task<DispatcharrProvisionedAccount> EnsureUserAsync(
            DispatcharrEnsureUserRequest user,
            DispatcharrBackendConfig backend,
            CancellationToken cancellationToken = default)
        {
            var call = Interlocked.Increment(ref _ensureCalls);
            LastEnsureRequest = user;
            OnEnsure?.Invoke(user);
            if (PersistentEnsureException is { } persistentEx)
            {
                return Task.FromException<DispatcharrProvisionedAccount>(persistentEx);
            }

            if (NextEnsureException is { } ex)
            {
                NextEnsureException = null;
                return Task.FromException<DispatcharrProvisionedAccount>(ex);
            }

            var daUserId = user.ExistingDispatcharrUserId ?? (2000 + call);
            var daUsername = user.ExistingDispatcharrUsername ?? $"grainwave_{user.SiloUserId}";
            if (user.HasExistingCredentials && !RotateOnExistingCredentials)
            {
                return Task.FromResult(new DispatcharrProvisionedAccount(
                    daUserId,
                    daUsername,
                    ApiKey: null,
                    XcPassword: null));
            }

            return Task.FromResult(new DispatcharrProvisionedAccount(
                daUserId,
                daUsername,
                $"synthetic-api-key-{call}",
                $"synthetic-xc-pass-{call}"));
        }

        public Task DisableUserAsync(
            DispatcharrDisableUserRequest user,
            DispatcharrBackendConfig backend,
            CancellationToken cancellationToken = default)
        {
            Interlocked.Increment(ref _disableCalls);
            return Task.CompletedTask;
        }
    }

    private sealed class UpsertInterceptStore(
        IGatewayStore inner,
        Action<UpsertEnabledUserCommand, CancellationToken> onUpsert) : IGatewayStore
    {
        public Task InitializeAsync(CancellationToken cancellationToken = default) => inner.InitializeAsync(cancellationToken);
        public Task<LiveTvUser?> FindAsync(string siloUserId, CancellationToken cancellationToken = default) => inner.FindAsync(siloUserId, cancellationToken);
        public Task<bool> BackfillUsernameAsync(string siloUserId, string username, CancellationToken cancellationToken = default) => inner.BackfillUsernameAsync(siloUserId, username, cancellationToken);
        public Task<IReadOnlyList<StoredUserSummary>> ListUsersAsync(CancellationToken cancellationToken = default) => inner.ListUsersAsync(cancellationToken);
        public Task<StoredUserSummary?> FindUserAsync(string siloUserId, CancellationToken cancellationToken = default) => inner.FindUserAsync(siloUserId, cancellationToken);
        public Task<StoredUserSecrets?> GetUserSecretsAsync(string siloUserId, CancellationToken cancellationToken = default) => inner.GetUserSecretsAsync(siloUserId, cancellationToken);
        public Task<StoredUserSummary> UpsertEnabledUserAsync(UpsertEnabledUserCommand command, CancellationToken cancellationToken = default)
        {
            onUpsert(command, cancellationToken);
            return inner.UpsertEnabledUserAsync(command, cancellationToken);
        }
        public Task<DisableUserResult> DisableUserAsync(DisableUserCommand command, CancellationToken cancellationToken = default) => inner.DisableUserAsync(command, cancellationToken);
        public Task<int?> GetRevocationEpochAsync(string siloUserId, CancellationToken cancellationToken = default) => inner.GetRevocationEpochAsync(siloUserId, cancellationToken);
        public Task<IReadOnlyList<PendingBackendRevocation>> ListPendingBackendRevocationsAsync(string siloUserId, CancellationToken cancellationToken = default) => inner.ListPendingBackendRevocationsAsync(siloUserId, cancellationToken);
        public Task RecordPendingBackendRevocationAsync(string siloUserId, string backendId, int? dispatcharrUserId, string? dispatcharrUsername, CancellationToken cancellationToken = default) => inner.RecordPendingBackendRevocationAsync(siloUserId, backendId, dispatcharrUserId, dispatcharrUsername, cancellationToken);
        public Task ClearPendingBackendRevocationAsync(string siloUserId, string backendId, CancellationToken cancellationToken = default) => inner.ClearPendingBackendRevocationAsync(siloUserId, backendId, cancellationToken);
        public Task<bool> HasPendingAuthRevocationAsync(string siloUserId, CancellationToken cancellationToken = default) => inner.HasPendingAuthRevocationAsync(siloUserId, cancellationToken);
        public Task RecordPendingAuthRevocationAsync(string siloUserId, string reason, CancellationToken cancellationToken = default) => inner.RecordPendingAuthRevocationAsync(siloUserId, reason, cancellationToken);
        public Task ClearPendingAuthRevocationAsync(string siloUserId, CancellationToken cancellationToken = default) => inner.ClearPendingAuthRevocationAsync(siloUserId, cancellationToken);
        public Task RecordAuditAsync(string actor, string action, string target, CancellationToken cancellationToken = default) => inner.RecordAuditAsync(actor, action, target, cancellationToken);
        public Task RecordAuditAsync(string actor, string action, string target, string? reportedActor, CancellationToken cancellationToken = default) => inner.RecordAuditAsync(actor, action, target, reportedActor, cancellationToken);
        public Task<IReadOnlyList<AuditEntry>> ListAuditAsync(int limit = 100, CancellationToken cancellationToken = default) => inner.ListAuditAsync(limit, cancellationToken);
        public Task<StoredUserSummary?> SetUserGroupAsync(SetUserGroupCommand command, CancellationToken cancellationToken = default) => inner.SetUserGroupAsync(command, cancellationToken);
        public Task<SetUserProviderListResult?> SetUserProviderListAsync(SetUserProviderListCommand command, CancellationToken cancellationToken = default) => inner.SetUserProviderListAsync(command, cancellationToken);
        public Task<SetGroupProviderListResult?> SetGroupProviderListAsync(SetGroupProviderListCommand command, CancellationToken cancellationToken = default) => inner.SetGroupProviderListAsync(command, cancellationToken);
        public Task<IReadOnlyList<StreamGroupSummary>> ListGroupsAsync(CancellationToken cancellationToken = default) => inner.ListGroupsAsync(cancellationToken);
        public Task<StreamGroupSummary?> FindGroupAsync(string groupId, CancellationToken cancellationToken = default) => inner.FindGroupAsync(groupId, cancellationToken);
        public Task<StreamGroupSummary> CreateGroupAsync(CreateStreamGroupCommand command, CancellationToken cancellationToken = default) => inner.CreateGroupAsync(command, cancellationToken);
        public Task<StreamGroupSummary?> UpdateGroupAsync(UpdateStreamGroupCommand command, CancellationToken cancellationToken = default) => inner.UpdateGroupAsync(command, cancellationToken);
        public Task<bool> DeleteGroupAsync(string groupId, string actor, string? reportedActor = null, CancellationToken cancellationToken = default) => inner.DeleteGroupAsync(groupId, actor, reportedActor, cancellationToken);
        public Task<GatewaySettings> GetSettingsAsync(CancellationToken cancellationToken = default) => inner.GetSettingsAsync(cancellationToken);
        public Task<GatewaySettings> UpdateSettingsAsync(UpdateGatewaySettingsCommand command, CancellationToken cancellationToken = default) => inner.UpdateSettingsAsync(command, cancellationToken);
    }

    private sealed class RevocationSpyStore(
        IGatewayStore inner,
        Action onRevocationWrite) : IGatewayStore
    {
        public Task InitializeAsync(CancellationToken cancellationToken = default) => inner.InitializeAsync(cancellationToken);
        public Task<LiveTvUser?> FindAsync(string siloUserId, CancellationToken cancellationToken = default) => inner.FindAsync(siloUserId, cancellationToken);
        public Task<bool> BackfillUsernameAsync(string siloUserId, string username, CancellationToken cancellationToken = default) => inner.BackfillUsernameAsync(siloUserId, username, cancellationToken);
        public Task<IReadOnlyList<StoredUserSummary>> ListUsersAsync(CancellationToken cancellationToken = default) => inner.ListUsersAsync(cancellationToken);
        public Task<StoredUserSummary?> FindUserAsync(string siloUserId, CancellationToken cancellationToken = default) => inner.FindUserAsync(siloUserId, cancellationToken);
        public Task<StoredUserSecrets?> GetUserSecretsAsync(string siloUserId, CancellationToken cancellationToken = default) => inner.GetUserSecretsAsync(siloUserId, cancellationToken);
        public Task<StoredUserSummary> UpsertEnabledUserAsync(UpsertEnabledUserCommand command, CancellationToken cancellationToken = default) => inner.UpsertEnabledUserAsync(command, cancellationToken);
        public Task<DisableUserResult> DisableUserAsync(DisableUserCommand command, CancellationToken cancellationToken = default) => inner.DisableUserAsync(command, cancellationToken);
        public Task<int?> GetRevocationEpochAsync(string siloUserId, CancellationToken cancellationToken = default) => inner.GetRevocationEpochAsync(siloUserId, cancellationToken);
        public Task<IReadOnlyList<PendingBackendRevocation>> ListPendingBackendRevocationsAsync(string siloUserId, CancellationToken cancellationToken = default) => inner.ListPendingBackendRevocationsAsync(siloUserId, cancellationToken);
        public Task RecordPendingBackendRevocationAsync(string siloUserId, string backendId, int? dispatcharrUserId, string? dispatcharrUsername, CancellationToken cancellationToken = default)
        {
            onRevocationWrite();
            return inner.RecordPendingBackendRevocationAsync(siloUserId, backendId, dispatcharrUserId, dispatcharrUsername, cancellationToken);
        }
        public Task ClearPendingBackendRevocationAsync(string siloUserId, string backendId, CancellationToken cancellationToken = default) => inner.ClearPendingBackendRevocationAsync(siloUserId, backendId, cancellationToken);
        public Task<bool> HasPendingAuthRevocationAsync(string siloUserId, CancellationToken cancellationToken = default) => inner.HasPendingAuthRevocationAsync(siloUserId, cancellationToken);
        public Task RecordPendingAuthRevocationAsync(string siloUserId, string reason, CancellationToken cancellationToken = default)
        {
            onRevocationWrite();
            return inner.RecordPendingAuthRevocationAsync(siloUserId, reason, cancellationToken);
        }
        public Task ClearPendingAuthRevocationAsync(string siloUserId, CancellationToken cancellationToken = default) => inner.ClearPendingAuthRevocationAsync(siloUserId, cancellationToken);
        public Task RecordAuditAsync(string actor, string action, string target, CancellationToken cancellationToken = default) => inner.RecordAuditAsync(actor, action, target, cancellationToken);
        public Task RecordAuditAsync(string actor, string action, string target, string? reportedActor, CancellationToken cancellationToken = default) => inner.RecordAuditAsync(actor, action, target, reportedActor, cancellationToken);
        public Task<IReadOnlyList<AuditEntry>> ListAuditAsync(int limit = 100, CancellationToken cancellationToken = default) => inner.ListAuditAsync(limit, cancellationToken);
        public Task<StoredUserSummary?> SetUserGroupAsync(SetUserGroupCommand command, CancellationToken cancellationToken = default) => inner.SetUserGroupAsync(command, cancellationToken);
        public Task<SetUserProviderListResult?> SetUserProviderListAsync(SetUserProviderListCommand command, CancellationToken cancellationToken = default) => inner.SetUserProviderListAsync(command, cancellationToken);
        public Task<SetGroupProviderListResult?> SetGroupProviderListAsync(SetGroupProviderListCommand command, CancellationToken cancellationToken = default) => inner.SetGroupProviderListAsync(command, cancellationToken);
        public Task<IReadOnlyList<StreamGroupSummary>> ListGroupsAsync(CancellationToken cancellationToken = default) => inner.ListGroupsAsync(cancellationToken);
        public Task<StreamGroupSummary?> FindGroupAsync(string groupId, CancellationToken cancellationToken = default) => inner.FindGroupAsync(groupId, cancellationToken);
        public Task<StreamGroupSummary> CreateGroupAsync(CreateStreamGroupCommand command, CancellationToken cancellationToken = default) => inner.CreateGroupAsync(command, cancellationToken);
        public Task<StreamGroupSummary?> UpdateGroupAsync(UpdateStreamGroupCommand command, CancellationToken cancellationToken = default) => inner.UpdateGroupAsync(command, cancellationToken);
        public Task<bool> DeleteGroupAsync(string groupId, string actor, string? reportedActor = null, CancellationToken cancellationToken = default) => inner.DeleteGroupAsync(groupId, actor, reportedActor, cancellationToken);
        public Task<GatewaySettings> GetSettingsAsync(CancellationToken cancellationToken = default) => inner.GetSettingsAsync(cancellationToken);
        public Task<GatewaySettings> UpdateSettingsAsync(UpdateGatewaySettingsCommand command, CancellationToken cancellationToken = default) => inner.UpdateSettingsAsync(command, cancellationToken);
    }
}
