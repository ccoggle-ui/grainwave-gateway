// SPDX-License-Identifier: AGPL-3.0-or-later
using System.Net;
using System.Net.Http.Json;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using Dapper;
using Grainwave.LiveGateway.Auth;
using Grainwave.LiveGateway.Configuration;
using Grainwave.LiveGateway.Endpoints;
using Grainwave.LiveGateway.Hosting;
using Grainwave.LiveGateway.Logging;
using Grainwave.LiveGateway.Provisioning;
using Grainwave.LiveGateway.Storage;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Grainwave.LiveGateway.Tests;

/// <summary>
/// Task 14 Dispatcharr client and per-user provisioning contract: least-privilege
/// user creation, target-user API key generation + JWT fallback, idempotent re-runs
/// with zero POSTs, disable (revoke + explicit null xc_password, no is_active),
/// re-enable credential rotation, non-grainwave protection, streamed EPG grid parsing,
/// secret redaction, and real loopback HTTP round-trip with Task 13 storage/admin API.
/// </summary>
public sealed partial class DispatcharrProvisionerTests : IDisposable
{
    private const string SyntheticAdminApiKey = "synthetic-dispatcharr-admin-api-key-0001";
    private const string AdminToken = "synthetic-silo-admin-token";
    private const string AliceToken = "synthetic-silo-alice-token";

    private readonly string _tempDir;
    private readonly string _adminKeyFile;
    private readonly DispatcharrBackendConfig _backend;

    public DispatcharrProvisionerTests()
    {
        _tempDir = Path.Combine(
            Path.GetTempPath(),
            $"grainwave-dispatcharr-tests-{Guid.NewGuid():N}");
        Directory.CreateDirectory(_tempDir);
        _adminKeyFile = Path.Combine(_tempDir, "dispatcharr-admin.key");
        File.WriteAllText(_adminKeyFile, SyntheticAdminApiKey + "\n");
        _backend = new DispatcharrBackendConfig(
            "main",
            "Primary Dispatcharr",
            "http://127.0.0.1:19191",
            _adminKeyFile,
            ChannelProfileId: 1);
    }

    [Fact]
    public async Task EnsureUser_CreatesLeastPrivilegeUserAndGeneratesTargetApiKey()
    {
        var handler = new FixtureStubHandler();
        handler.EnqueueJson(HttpMethod.Get, "/api/accounts/users/", "users-empty.json");
        handler.EnqueueJson(HttpMethod.Post, "/api/accounts/users/", "user-created.json", HttpStatusCode.Created);
        handler.EnqueueJson(HttpMethod.Post, "/api/accounts/api-keys/generate/", "api-key-generated.json", HttpStatusCode.Created);

        var (provisioner, _) = CreateProvisioner(handler);
        var result = await provisioner.EnsureUserAsync(
            new DispatcharrEnsureUserRequest("42", "alice", StreamLimit: 3, null, null, HasExistingCredentials: false),
            _backend);

        Assert.Equal(101, result.DispatcharrUserId);
        Assert.Equal("grainwave_42", result.DispatcharrUsername);
        Assert.Equal("synthetic-generated-api-key-1", result.ApiKey);
        Assert.NotNull(result.XcPassword);
        Assert.Matches(XcPasswordRegex(), result.XcPassword);

        Assert.Equal(3, handler.Requests.Count);
        foreach (var req in handler.Requests)
        {
            Assert.Equal(SyntheticAdminApiKey, req.ApiKeyHeader);
        }

        var createReq = handler.Requests[1];
        Assert.Equal(HttpMethod.Post, createReq.Method);
        Assert.Equal("/api/accounts/users/", createReq.Path);
        using (var doc = JsonDocument.Parse(createReq.Body!))
        {
            var root = doc.RootElement;
            Assert.Equal("grainwave_42", root.GetProperty("username").GetString());
            Assert.Equal(32, root.GetProperty("password").GetString()!.Length);
            Assert.Equal(1, root.GetProperty("user_level").GetInt32());
            Assert.Equal(3, root.GetProperty("stream_limit").GetInt32());
            var profiles = root.GetProperty("channel_profiles").EnumerateArray().Select(e => e.GetInt32()).ToArray();
            Assert.Equal([1], profiles);

            var custom = root.GetProperty("custom_properties");
            Assert.Matches(XcPasswordRegex(), custom.GetProperty("xc_password").GetString()!);
            Assert.Equal("none", custom.GetProperty("dvr_access").GetString());
        }

        var keyReq = handler.Requests[2];
        Assert.Equal(HttpMethod.Post, keyReq.Method);
        Assert.Equal("/api/accounts/api-keys/generate/", keyReq.Path);
        using (var doc = JsonDocument.Parse(keyReq.Body!))
        {
            Assert.Equal(101, doc.RootElement.GetProperty("user_id").GetInt32());
        }
    }

    [Fact]
    public async Task EnsureUser_WhenAlreadyExistsWithoutLocalCredentials_PatchesInsteadOfCreatePost()
    {
        var handler = new FixtureStubHandler();
        handler.EnqueueJson(HttpMethod.Get, "/api/accounts/users/", "users-existing-grainwave.json");
        handler.EnqueueJson(HttpMethod.Patch, "/api/accounts/users/101/", "user-patched-reenabled.json");
        handler.EnqueueJson(HttpMethod.Post, "/api/accounts/api-keys/generate/", "api-key-rotated.json", HttpStatusCode.Created);

        var (provisioner, _) = CreateProvisioner(handler);
        var result = await provisioner.EnsureUserAsync(
            new DispatcharrEnsureUserRequest("42", "alice", StreamLimit: 4, null, null, HasExistingCredentials: false),
            _backend);

        Assert.Equal(101, result.DispatcharrUserId);
        Assert.Equal("grainwave_42", result.DispatcharrUsername);
        Assert.Equal("synthetic-rotated-api-key-2", result.ApiKey);
        Assert.NotNull(result.XcPassword);
        Assert.Matches(XcPasswordRegex(), result.XcPassword);

        Assert.DoesNotContain(handler.Requests, r => r.Method == HttpMethod.Post && r.Path == "/api/accounts/users/");
        Assert.Contains(handler.Requests, r => r.Method == HttpMethod.Patch && r.Path == "/api/accounts/users/101/");
    }

    [Fact]
    public async Task EnsureUser_WhenAlreadyEnabledWithExistingCredentials_MakesZeroPostRequests()
    {
        var handler = new FixtureStubHandler();
        handler.EnqueueJson(HttpMethod.Get, "/api/accounts/users/", "users-existing-grainwave.json");
        handler.EnqueueJson(HttpMethod.Get, "/api/accounts/users/", "users-existing-grainwave.json");
        handler.EnqueueJson(HttpMethod.Patch, "/api/accounts/users/101/", "user-patched-reenabled.json");

        var (provisioner, _) = CreateProvisioner(handler);

        // Exact idempotent repeat: zero POST and zero PATCH requests.
        var unchanged = await provisioner.EnsureUserAsync(
            new DispatcharrEnsureUserRequest("42", "alice", StreamLimit: 3, 101, "grainwave_42", HasExistingCredentials: true),
            _backend);

        Assert.Equal(101, unchanged.DispatcharrUserId);
        Assert.Equal("grainwave_42", unchanged.DispatcharrUsername);
        Assert.Null(unchanged.ApiKey);
        Assert.Null(unchanged.XcPassword);
        Assert.DoesNotContain(handler.Requests, r => r.Method == HttpMethod.Post);
        Assert.DoesNotContain(handler.Requests, r => r.Method == HttpMethod.Patch);

        // Changed stream_limit updates via PATCH only, still zero POST requests.
        var limitChanged = await provisioner.EnsureUserAsync(
            new DispatcharrEnsureUserRequest("42", "alice", StreamLimit: 5, 101, "grainwave_42", HasExistingCredentials: true),
            _backend);

        Assert.Null(limitChanged.ApiKey);
        Assert.Null(limitChanged.XcPassword);
        Assert.DoesNotContain(handler.Requests, r => r.Method == HttpMethod.Post);
        Assert.Single(handler.Requests, r => r.Method == HttpMethod.Patch && r.Path == "/api/accounts/users/101/");
    }

    [Theory]
    [InlineData("""[]""")]
    [InlineData("""[{"id":101,"username":"grainwave_42","user_level":0,"channel_profiles":[7],"stream_limit":3,"api_key":null,"custom_properties":{}}]""")]
    public async Task EnsureUser_KeepingCredentials_WritesNothingWhenTheAccountOrItsCredentialsAreGone(string users)
    {
        var handler = new FixtureStubHandler();
        handler.EnqueueRaw(HttpMethod.Get, "/api/accounts/users/", users);
        var (provisioner, _) = CreateProvisioner(handler);

        var ex = await Assert.ThrowsAsync<ProvisionerUnavailableException>(() => provisioner.EnsureUserAsync(
            new DispatcharrEnsureUserRequest("42", "alice", 3, 101, "grainwave_42", HasExistingCredentials: true, KeepCredentials: true),
            _backend));

        Assert.False(ex.RemoteWriteAttempted);
        Assert.Equal(HttpMethod.Get, Assert.Single(handler.Requests).Method);
    }

    [Fact]
    public async Task EnsureUser_When400OnBadXcPassword_ThrowsProvisionerUnavailableWithoutLeakingSecrets()
    {
        var handler = new FixtureStubHandler();
        handler.EnqueueJson(HttpMethod.Get, "/api/accounts/users/", "users-empty.json");
        handler.EnqueueJson(HttpMethod.Post, "/api/accounts/users/", "error-bad-xc-password.json", HttpStatusCode.BadRequest);

        var (provisioner, logSink) = CreateProvisioner(handler);

        var ex = await Assert.ThrowsAsync<ProvisionerUnavailableException>(() =>
            provisioner.EnsureUserAsync(
                new DispatcharrEnsureUserRequest("42", "alice", StreamLimit: 2, null, null, HasExistingCredentials: false),
                _backend));

        var clientEx = Assert.IsType<DispatcharrClientException>(ex.InnerException);
        Assert.Equal(HttpStatusCode.BadRequest, clientEx.StatusCode);

        var createBody = handler.Requests[1].Body!;
        using var createdDoc = JsonDocument.Parse(createBody);
        var sentPassword = createdDoc.RootElement.GetProperty("password").GetString()!;
        var sentXcPassword = createdDoc.RootElement.GetProperty("custom_properties").GetProperty("xc_password").GetString()!;

        var allText = ex.ToString() + "\n" + string.Join('\n', logSink.Entries);
        Assert.DoesNotContain(SyntheticAdminApiKey, allText, StringComparison.Ordinal);
        Assert.DoesNotContain(sentPassword, allText, StringComparison.Ordinal);
        Assert.DoesNotContain(sentXcPassword, allText, StringComparison.Ordinal);
        Assert.DoesNotContain("XC password may only contain", allText, StringComparison.Ordinal);
    }

    [Fact]
    public async Task EnsureUser_WhenTargetUserApiKeyGenerateRejected_FallsBackToJwtLogin()
    {
        var handler = new FixtureStubHandler();
        handler.EnqueueJson(HttpMethod.Get, "/api/accounts/users/", "users-empty.json");
        handler.EnqueueJson(HttpMethod.Post, "/api/accounts/users/", "user-created.json", HttpStatusCode.Created);
        handler.EnqueueRaw(
            HttpMethod.Post,
            "/api/accounts/api-keys/generate/",
            """{"detail":"Not allowed to create keys for other users."}""",
            HttpStatusCode.Forbidden);
        handler.EnqueueRaw(
            HttpMethod.Post,
            "/api/accounts/token/",
            """{"access":"synthetic-user-jwt","refresh":"synthetic-user-refresh"}""",
            HttpStatusCode.OK);
        handler.EnqueueJson(HttpMethod.Post, "/api/accounts/api-keys/generate/", "api-key-generated.json", HttpStatusCode.Created);

        var (provisioner, logSink) = CreateProvisioner(handler);
        var result = await provisioner.EnsureUserAsync(
            new DispatcharrEnsureUserRequest("42", "alice", StreamLimit: 3, null, null, HasExistingCredentials: false),
            _backend);

        Assert.Equal("synthetic-generated-api-key-1", result.ApiKey);

        var tokenReq = handler.Requests[3];
        Assert.Equal(HttpMethod.Post, tokenReq.Method);
        Assert.Equal("/api/accounts/token/", tokenReq.Path);
        Assert.Null(tokenReq.ApiKeyHeader);

        var jwtKeyReq = handler.Requests[4];
        Assert.Equal("/api/accounts/api-keys/generate/", jwtKeyReq.Path);
        Assert.Equal("Bearer synthetic-user-jwt", jwtKeyReq.AuthorizationHeader);
        Assert.Null(jwtKeyReq.ApiKeyHeader);

        var logs = string.Join('\n', logSink.Entries);
        Assert.DoesNotContain("synthetic-user-jwt", logs, StringComparison.Ordinal);
        Assert.DoesNotContain("synthetic-generated-api-key-1", logs, StringComparison.Ordinal);
        Assert.DoesNotContain(SyntheticAdminApiKey, logs, StringComparison.Ordinal);
    }

    [Fact]
    public async Task DisableAndReenable_RevokesKeyClearsXcPasswordWithoutIsActiveAndRotatesBoth()
    {
        var handler = new FixtureStubHandler();
        handler.EnqueueJson(HttpMethod.Get, "/api/accounts/users/", "users-existing-grainwave.json");
        handler.EnqueueJson(HttpMethod.Post, "/api/accounts/api-keys/revoke/", "api-key-revoked.json");
        handler.EnqueueJson(HttpMethod.Patch, "/api/accounts/users/101/", "user-patched-disabled.json");
        handler.EnqueueJson(HttpMethod.Get, "/api/accounts/users/", "users-existing-grainwave.json");
        handler.EnqueueJson(HttpMethod.Patch, "/api/accounts/users/101/", "user-patched-reenabled.json");
        handler.EnqueueJson(HttpMethod.Post, "/api/accounts/api-keys/generate/", "api-key-rotated.json", HttpStatusCode.Created);

        var (provisioner, _) = CreateProvisioner(handler);

        await provisioner.DisableUserAsync(
            new DispatcharrDisableUserRequest("42", 101, "grainwave_42"),
            _backend);

        Assert.Equal(HttpMethod.Get, handler.Requests[0].Method);

        var revokeReq = handler.Requests[1];
        Assert.Equal(HttpMethod.Post, revokeReq.Method);
        Assert.Equal("/api/accounts/api-keys/revoke/", revokeReq.Path);
        using (var doc = JsonDocument.Parse(revokeReq.Body!))
        {
            Assert.Equal(101, doc.RootElement.GetProperty("user_id").GetInt32());
        }

        var patchDisableReq = handler.Requests[2];
        Assert.Equal(HttpMethod.Patch, patchDisableReq.Method);
        Assert.Equal("/api/accounts/users/101/", patchDisableReq.Path);
        using (var doc = JsonDocument.Parse(patchDisableReq.Body!))
        {
            var root = doc.RootElement;
            Assert.False(root.TryGetProperty("is_active", out _));
            var custom = root.GetProperty("custom_properties");
            Assert.True(custom.TryGetProperty("xc_password", out var xcProp));
            Assert.Equal(JsonValueKind.Null, xcProp.ValueKind);
            Assert.Equal("none", custom.GetProperty("dvr_access").GetString());
        }

        // Re-enable rotates both xc_password and api_key without a create POST.
        var reenabled = await provisioner.EnsureUserAsync(
            new DispatcharrEnsureUserRequest("42", "alice", StreamLimit: 4, 101, "grainwave_42", HasExistingCredentials: false),
            _backend);

        Assert.Equal("synthetic-rotated-api-key-2", reenabled.ApiKey);
        Assert.NotNull(reenabled.XcPassword);
        Assert.Matches(XcPasswordRegex(), reenabled.XcPassword);
        Assert.DoesNotContain(handler.Requests, r => r.Method == HttpMethod.Post && r.Path == "/api/accounts/users/");

        var patchReenableReq = handler.Requests[4];
        using (var doc = JsonDocument.Parse(patchReenableReq.Body!))
        {
            var custom = doc.RootElement.GetProperty("custom_properties");
            Assert.Equal(reenabled.XcPassword, custom.GetProperty("xc_password").GetString());
            Assert.Equal("none", custom.GetProperty("dvr_access").GetString());
            Assert.Equal(4, doc.RootElement.GetProperty("stream_limit").GetInt32());
            Assert.Equal(1, doc.RootElement.GetProperty("user_level").GetInt32());
        }
    }

    [Fact]
    public async Task Provisioner_NeverGrantsAdminAndNeverMutatesNonGrainwaveUsers()
    {
        var handler = new FixtureStubHandler();
        handler.EnqueueJson(HttpMethod.Get, "/api/accounts/users/", "users-empty.json");
        handler.EnqueueJson(HttpMethod.Get, "/api/accounts/users/7/", "users-non-grainwave.json", extractFirstArrayItem: true);
        handler.EnqueueRaw(
            HttpMethod.Get,
            "/api/accounts/users/",
            """[{"id":99,"username":"grainwave_42","user_level":10,"is_staff":true,"is_superuser":true,"channel_profiles":[1],"stream_limit":1}]""");

        var (provisioner, _) = CreateProvisioner(handler);

        // Refuses stored non-grainwave username on EnsureUser.
        await Assert.ThrowsAsync<ProvisionerUnavailableException>(() =>
            provisioner.EnsureUserAsync(
                new DispatcharrEnsureUserRequest("42", "alice", 2, 7, "alice", HasExistingCredentials: true),
                _backend));

        // Refuses stored non-grainwave username on DisableUser.
        await Assert.ThrowsAsync<ProvisionerUnavailableException>(() =>
            provisioner.DisableUserAsync(
                new DispatcharrDisableUserRequest("42", 7, "alice"),
                _backend));

        Assert.Empty(handler.Requests);

        // When stored username is null on DisableUser, looks up user and refuses non-grainwave account without mutating.
        await Assert.ThrowsAsync<ProvisionerUnavailableException>(() =>
            provisioner.DisableUserAsync(
                new DispatcharrDisableUserRequest("42", 7, null),
                _backend));

        Assert.Equal(2, handler.Requests.Count);
        Assert.All(handler.Requests, r => Assert.Equal(HttpMethod.Get, r.Method));

        // Refuses privileged remote account even if prefixed grainwave_.
        await Assert.ThrowsAsync<ProvisionerUnavailableException>(() =>
            provisioner.EnsureUserAsync(
                new DispatcharrEnsureUserRequest("42", "alice", 2, 99, "grainwave_42", HasExistingCredentials: false),
                _backend));

        Assert.DoesNotContain(handler.Requests, r => r.Method is { } m && (m == HttpMethod.Post || m == HttpMethod.Patch));
    }

    [Fact]
    public async Task DisableUser_WithoutKnownId_ResolvesByUsernameOwnershipSafelyAndFailsClosedOnUncertainty()
    {
        var handler = new FixtureStubHandler();
        // 1. Absent user -> idempotent return without POST/PATCH.
        handler.EnqueueJson(HttpMethod.Get, "/api/accounts/users/", "users-empty.json");
        // 2. Privileged grainwave_42 -> fail closed without POST/PATCH.
        handler.EnqueueRaw(
            HttpMethod.Get,
            "/api/accounts/users/",
            """[{"id":99,"username":"grainwave_42","user_level":10,"is_staff":true,"is_superuser":false,"channel_profiles":[1],"stream_limit":1}]""");
        // 3. Duplicate matching grainwave_42 rows -> fail closed on ambiguity without POST/PATCH.
        handler.EnqueueRaw(
            HttpMethod.Get,
            "/api/accounts/users/",
            """[{"id":101,"username":"grainwave_42","user_level":1,"is_staff":false,"is_superuser":false},{"id":102,"username":"grainwave_42","user_level":1,"is_staff":false,"is_superuser":false}]""");
        // 4. Valid non-admin grainwave_42 -> revokes API key and clears xc_password.
        handler.EnqueueJson(HttpMethod.Get, "/api/accounts/users/", "users-existing-grainwave.json");
        handler.EnqueueJson(HttpMethod.Post, "/api/accounts/api-keys/revoke/", "api-key-revoked.json");
        handler.EnqueueJson(HttpMethod.Patch, "/api/accounts/users/101/", "user-patched-disabled.json");

        var (provisioner, _) = CreateProvisioner(handler);

        // 1. Absent -> idempotent success.
        await provisioner.DisableUserAsync(
            new DispatcharrDisableUserRequest("42", null, "grainwave_42"),
            _backend);
        Assert.DoesNotContain(handler.Requests, r => r.Method is { } m && (m == HttpMethod.Post || m == HttpMethod.Patch));

        // 2. Privileged -> throws.
        await Assert.ThrowsAsync<ProvisionerUnavailableException>(() =>
            provisioner.DisableUserAsync(
                new DispatcharrDisableUserRequest("42", null, "grainwave_42"),
                _backend));
        Assert.DoesNotContain(handler.Requests, r => r.Method is { } m && (m == HttpMethod.Post || m == HttpMethod.Patch));

        // 3. Duplicate -> throws.
        await Assert.ThrowsAsync<ProvisionerUnavailableException>(() =>
            provisioner.DisableUserAsync(
                new DispatcharrDisableUserRequest("42", null, "grainwave_42"),
                _backend));
        Assert.DoesNotContain(handler.Requests, r => r.Method is { } m && (m == HttpMethod.Post || m == HttpMethod.Patch));

        // 4. Valid -> revokes + patches id 101.
        await provisioner.DisableUserAsync(
            new DispatcharrDisableUserRequest("42", null, "grainwave_42"),
            _backend);
        Assert.Contains(handler.Requests, r => r.Method == HttpMethod.Post && r.Path == "/api/accounts/api-keys/revoke/");
        Assert.Contains(handler.Requests, r => r.Method == HttpMethod.Patch && r.Path == "/api/accounts/users/101/");
    }

    [Fact]
    public async Task Client_ReadsChannelsCategoriesCurrentProgramsLogoAndStreamsChunkedGrid()
    {
        var handler = new FixtureStubHandler(streamChunkSize: 7);
        handler.EnqueueJson(HttpMethod.Get, "/api/channels/channels/", "channels-profile-1.json");
        handler.EnqueueJson(HttpMethod.Get, "/api/channels/groups/", "categories.json");
        handler.EnqueueJson(HttpMethod.Get, "/api/epg/grid/", "epg-grid.json");
        handler.EnqueueJson(HttpMethod.Post, "/api/epg/current-programs/", "current-programs.json");
        handler.EnqueueBytes(HttpMethod.Get, "/api/channels/logos/88/cache", [0x89, 0x50, 0x4E, 0x47], "image/png");
        handler.EnqueueRaw(HttpMethod.Get, "/api/channels/logos/999/cache", """{"detail":"Image not found"}""", HttpStatusCode.NotFound);

        var client = new DispatcharrClient(new HttpClient(handler), new ListLogger<DispatcharrClient>());

        var channels = await client.GetChannelsAsync(_backend, profileId: 1);
        var channel = Assert.Single(channels);
        Assert.Equal(201, channel.Id);
        Assert.Equal("ESPN HD", channel.EffectiveName);
        Assert.Equal(88, channel.EffectiveLogoId);

        var categories = await client.GetCategoriesAsync(_backend);
        Assert.Equal(2, categories.Count);
        Assert.Equal("Sports", categories[0].Name);

        var start = new DateTimeOffset(2026, 12, 3, 1, 0, 0, TimeSpan.Zero);
        var end = start.AddHours(6);
        var grid = await client.GetGridAsync(_backend, start, end, profileId: 1);
        Assert.Equal(1, grid.ParseErrors);
        Assert.Equal(2, grid.Programs.Count);
        Assert.Equal("9001", grid.Programs[0].Id);
        Assert.True(grid.Programs[0].IsLive);
        Assert.Equal("dummy-standard-201-20261203T020000", grid.Programs[1].Id);

        var gridReq = handler.Requests[2];
        Assert.Contains("start=2026-12-03T01%3A00%3A00Z", gridReq.Query, StringComparison.Ordinal);
        Assert.Contains("end=2026-12-03T07%3A00%3A00Z", gridReq.Query, StringComparison.Ordinal);
        Assert.Contains("channel_profile_id=1", gridReq.Query, StringComparison.Ordinal);

        var current = await client.GetCurrentProgramsAsync(_backend, channelUuids: ["5cd035df-6a9d-44d6-aa57-833d8e394fa7"]);
        var currentItem = Assert.Single(current);
        Assert.Equal("SportsCenter", currentItem.Title);

        var logo = await client.GetLogoAsync(_backend, 88);
        Assert.NotNull(logo);
        Assert.Equal("image/png", logo.ContentType);
        Assert.Equal([0x89, 0x50, 0x4E, 0x47], logo.Content);
        Assert.Null(handler.Requests[4].ApiKeyHeader);

        var missingLogo = await client.GetLogoAsync(_backend, 999);
        Assert.Null(missingLogo);
    }

    [Fact]
    public async Task RealLoopbackMockDispatcharr_EndToEndCreateIdempotentDisableAndReenable()
    {
        await using var mockDispatcharr = new LoopbackMockDispatcharrServer(SyntheticAdminApiKey);
        await mockDispatcharr.StartAsync();

        var backendsFile = Path.Combine(_tempDir, "backends.json");
        await File.WriteAllTextAsync(
            backendsFile,
            $$"""
            [
              {
                "id": "main",
                "name": "Loopback Dispatcharr",
                "baseUrl": "{{mockDispatcharr.BaseUrl}}",
                "adminApiKeyFile": "{{_adminKeyFile.Replace("\\", "\\\\")}}",
                "channelProfileId": 1
              }
            ]
            """);

        var publicPort = AllocateFreeLoopbackPort();
        var adminPort = AllocateFreeLoopbackPort();
        while (adminPort == publicPort)
        {
            adminPort = AllocateFreeLoopbackPort();
        }

        var logSink = new ListLoggerProvider();
        var builder = WebApplication.CreateBuilder(new WebApplicationOptions
        {
            EnvironmentName = "Production",
        });
        builder.Configuration.AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["GRAINWAVE_SILO_BASE_URL"] = "http://127.0.0.1:8095",
            ["GRAINWAVE_PUBLIC_URLS"] = $"http://127.0.0.1:{publicPort}",
            ["GRAINWAVE_ADMIN_URLS"] = $"http://127.0.0.1:{adminPort}",
            ["GRAINWAVE_DATA_DIR"] = _tempDir,
            ["GRAINWAVE_DATA_KEY_FILE"] = Path.Combine(_tempDir, "data.key"),
            ["GRAINWAVE_BACKENDS_FILE"] = backendsFile,
        });
        builder.Logging.ClearProviders();
        builder.Logging.AddProvider(logSink);

        builder.Services
            .AddOptions<GatewayOptions>()
            .Configure<IConfiguration>((options, configuration) => options.Load(configuration))
            .ValidateOnStart();
        builder.Services.AddSingleton<IValidateOptions<GatewayOptions>, GatewayOptionsValidator>();
        builder.Services.AddGatewayAuthentication();
        builder.Services.AddGatewayStorage();
        builder.Services.AddDispatcharrProvisioning();
        builder.Services.RemoveAll<ISiloAccountApi>();
        builder.Services.AddSingleton<ISiloAccountApi>(new SyntheticSiloAccountApi());

        builder.Services.AddSingleton<TokenRedactionEnricher>();
        builder.Services.Replace(ServiceDescriptor.Singleton<ILoggerFactory>(provider =>
            new TokenRedactingLoggerFactory(
                provider.GetServices<ILoggerProvider>(),
                provider.GetRequiredService<IOptionsMonitor<LoggerFilterOptions>>(),
                provider.GetRequiredService<TokenRedactionEnricher>())));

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
            var store = app.Services.GetRequiredService<IGatewayStore>();

            // 1. Enable user 42 -> real TCP loopback create + API key generate.
            using (var enableRes = await SendAdminPutAsync(http, adminPort, "42", new { username = "alice", enabled = true, backendId = "main", streamLimit = 2 }))
            {
                Assert.Equal(HttpStatusCode.OK, enableRes.StatusCode);
            }

            var firstSecrets = await store.GetUserSecretsAsync("42");
            Assert.NotNull(firstSecrets);
            Assert.Equal("grainwave_42", firstSecrets.DispatcharrUsername);
            Assert.NotNull(firstSecrets.ApiKey);
            Assert.NotNull(firstSecrets.XcPassword);
            Assert.Matches(XcPasswordRegex(), firstSecrets.XcPassword);
            Assert.Equal(1, mockDispatcharr.CreateUserCalls);
            Assert.Equal(1, mockDispatcharr.GenerateKeyCalls);

            using (var meRes = await SendPublicMeAsync(http, publicPort, AliceToken))
            {
                Assert.Equal(HttpStatusCode.OK, meRes.StatusCode);
            }

            // 2. Idempotent re-run -> zero new POSTs to mock Dispatcharr; secrets preserved.
            using (var repeatRes = await SendAdminPutAsync(http, adminPort, "42", new { username = "alice", enabled = true, backendId = "main", streamLimit = 2 }))
            {
                Assert.Equal(HttpStatusCode.OK, repeatRes.StatusCode);
            }

            Assert.Equal(1, mockDispatcharr.CreateUserCalls);
            Assert.Equal(1, mockDispatcharr.GenerateKeyCalls);
            var repeatedSecrets = await store.GetUserSecretsAsync("42");
            Assert.Equal(firstSecrets.ApiKey, repeatedSecrets!.ApiKey);
            Assert.Equal(firstSecrets.XcPassword, repeatedSecrets.XcPassword);

            // 3. Disable user 42 -> real TCP loopback revoke + PATCH xc_password:null; SQLite secrets cleared; epoch bumped; /me 403.
            using (var disableRes = await SendAdminPutAsync(http, adminPort, "42", new { username = "alice", enabled = false, backendId = "main", streamLimit = 2 }))
            {
                Assert.Equal(HttpStatusCode.OK, disableRes.StatusCode);
                using var doc = JsonDocument.Parse(await disableRes.Content.ReadAsStringAsync());
                Assert.Equal(1, doc.RootElement.GetProperty("revocationEpoch").GetInt32());
                Assert.False(doc.RootElement.GetProperty("hasCredentials").GetBoolean());
            }

            Assert.Equal(1, mockDispatcharr.RevokeKeyCalls);
            Assert.False(mockDispatcharr.HasActiveXcPassword(firstSecrets.DispatcharrUserId!.Value));
            Assert.Null(mockDispatcharr.GetApiKey(firstSecrets.DispatcharrUserId!.Value));

            using (var meAfterDisable = await SendPublicMeAsync(http, publicPort, AliceToken))
            {
                Assert.Equal(HttpStatusCode.Forbidden, meAfterDisable.StatusCode);
            }

            // 4. Re-enable user 42 -> real TCP loopback PATCH xc_password + API key generate (no second create POST).
            using (var reenableRes = await SendAdminPutAsync(http, adminPort, "42", new { username = "alice", enabled = true, backendId = "main", streamLimit = 4 }))
            {
                Assert.Equal(HttpStatusCode.OK, reenableRes.StatusCode);
            }

            Assert.Equal(1, mockDispatcharr.CreateUserCalls);
            Assert.Equal(2, mockDispatcharr.GenerateKeyCalls);

            var secondSecrets = await store.GetUserSecretsAsync("42");
            Assert.NotNull(secondSecrets);
            Assert.NotNull(secondSecrets.ApiKey);
            Assert.NotNull(secondSecrets.XcPassword);
            Assert.NotEqual(firstSecrets.ApiKey, secondSecrets.ApiKey);
            Assert.NotEqual(firstSecrets.XcPassword, secondSecrets.XcPassword);

            // Verify zero credential leakage in gateway logs.
            var logs = string.Join('\n', logSink.Entries);
            Assert.DoesNotContain(SyntheticAdminApiKey, logs, StringComparison.Ordinal);
            Assert.DoesNotContain(AdminToken, logs, StringComparison.Ordinal);
            Assert.DoesNotContain(AliceToken, logs, StringComparison.Ordinal);
            Assert.DoesNotContain(firstSecrets.ApiKey, logs, StringComparison.Ordinal);
            Assert.DoesNotContain(firstSecrets.XcPassword, logs, StringComparison.Ordinal);
            Assert.DoesNotContain(secondSecrets.ApiKey, logs, StringComparison.Ordinal);
            Assert.DoesNotContain(secondSecrets.XcPassword, logs, StringComparison.Ordinal);
        }
        finally
        {
            await app.StopAsync();
        }
    }

    [Fact]
    public async Task RealLoopback_WhenBackendDownOrSwitched_FailsClosed503AndReprovisionsOnNewBackend()
    {
        await using var mockA = new LoopbackMockDispatcharrServer(SyntheticAdminApiKey);
        await using var mockB = new LoopbackMockDispatcharrServer(SyntheticAdminApiKey);
        await mockA.StartAsync();
        await mockB.StartAsync();

        var deadPort = AllocateFreeLoopbackPort();
        var backendsFile = Path.Combine(_tempDir, "backends-multi.json");
        await File.WriteAllTextAsync(
            backendsFile,
            $$"""
            [
              {
                "id": "main",
                "name": "Backend A",
                "baseUrl": "{{mockA.BaseUrl}}",
                "adminApiKeyFile": "{{_adminKeyFile.Replace("\\", "\\\\")}}",
                "channelProfileId": 1
              },
              {
                "id": "secondary",
                "name": "Backend B",
                "baseUrl": "{{mockB.BaseUrl}}",
                "adminApiKeyFile": "{{_adminKeyFile.Replace("\\", "\\\\")}}",
                "channelProfileId": 2
              },
              {
                "id": "offline",
                "name": "Offline Backend",
                "baseUrl": "http://127.0.0.1:{{deadPort}}",
                "adminApiKeyFile": "{{_adminKeyFile.Replace("\\", "\\\\")}}",
                "channelProfileId": 1
              }
            ]
            """);

        var publicPort = AllocateFreeLoopbackPort();
        var adminPort = AllocateFreeLoopbackPort();
        while (adminPort == publicPort)
        {
            adminPort = AllocateFreeLoopbackPort();
        }

        var builder = WebApplication.CreateBuilder(new WebApplicationOptions
        {
            EnvironmentName = "Production",
        });
        builder.Configuration.AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["GRAINWAVE_SILO_BASE_URL"] = "http://127.0.0.1:8095",
            ["GRAINWAVE_PUBLIC_URLS"] = $"http://127.0.0.1:{publicPort}",
            ["GRAINWAVE_ADMIN_URLS"] = $"http://127.0.0.1:{adminPort}",
            ["GRAINWAVE_DATA_DIR"] = _tempDir,
            ["GRAINWAVE_DATA_KEY_FILE"] = Path.Combine(_tempDir, "multi.key"),
            ["GRAINWAVE_BACKENDS_FILE"] = backendsFile,
        });
        builder.Logging.ClearProviders();

        builder.Services
            .AddOptions<GatewayOptions>()
            .Configure<IConfiguration>((options, configuration) => options.Load(configuration))
            .ValidateOnStart();
        builder.Services.AddSingleton<IValidateOptions<GatewayOptions>, GatewayOptionsValidator>();
        builder.Services.AddGatewayAuthentication();
        builder.Services.AddGatewayStorage();
        builder.Services.AddDispatcharrProvisioning();
        builder.Services.RemoveAll<ISiloAccountApi>();
        builder.Services.AddSingleton<ISiloAccountApi>(new SyntheticSiloAccountApi());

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

            // Offline backend returns 503 provisioner_unavailable without leaking key.
            using (var offlineRes = await SendAdminPutAsync(http, adminPort, "42", new { username = "alice", enabled = true, backendId = "offline", streamLimit = 2 }))
            {
                Assert.Equal(HttpStatusCode.ServiceUnavailable, offlineRes.StatusCode);
                var body = await offlineRes.Content.ReadAsStringAsync();
                Assert.DoesNotContain(SyntheticAdminApiKey, body, StringComparison.Ordinal);
                using var doc = JsonDocument.Parse(body);
                Assert.Equal(GatewayProblemCodes.ProvisionerUnavailable, doc.RootElement.GetProperty("code").GetString());
            }

            // Provision on Backend A, then switch user 42 to Backend B -> fresh create on Backend B.
            using (var firstRes = await SendAdminPutAsync(http, adminPort, "42", new { username = "alice", enabled = true, backendId = "main", streamLimit = 2 }))
            {
                Assert.Equal(HttpStatusCode.OK, firstRes.StatusCode);
            }

            using (var switchRes = await SendAdminPutAsync(http, adminPort, "42", new { username = "alice", enabled = true, backendId = "secondary", streamLimit = 3 }))
            {
                Assert.Equal(HttpStatusCode.OK, switchRes.StatusCode);
            }

            Assert.Equal(1, mockA.CreateUserCalls);
            Assert.Equal(1, mockB.CreateUserCalls);
            Assert.Equal(1, mockB.GenerateKeyCalls);
        }
        finally
        {
            await app.StopAsync();
        }
    }

    [Fact]
    public async Task RealLoopback_SwitchEnabledMainToSecondary_RevokesMainCredentials()
    {
        await using var mockA = new LoopbackMockDispatcharrServer(SyntheticAdminApiKey);
        await using var mockB = new LoopbackMockDispatcharrServer(SyntheticAdminApiKey);
        await mockA.StartAsync();
        await mockB.StartAsync();

        var backendsFile = WriteBackendsFile(
            ("main", "Backend A", mockA.BaseUrl, 1),
            ("secondary", "Backend B", mockB.BaseUrl, 2));

        await using var gateway = await StartLoopbackGatewayAsync(backendsFile, "switch-revoke.key");
        using var http = new HttpClient();

        using (var enableA = await SendAdminPutAsync(http, gateway.AdminPort, "42", new { username = "alice", enabled = true, backendId = "main", streamLimit = 2 }))
        {
            Assert.Equal(HttpStatusCode.OK, enableA.StatusCode);
        }

        var mainUserId = mockA.GetUserIdByUsername("grainwave_42")!.Value;
        Assert.NotNull(mockA.GetApiKey(mainUserId));
        Assert.True(mockA.HasActiveXcPassword(mainUserId));

        using (var switchToB = await SendAdminPutAsync(http, gateway.AdminPort, "42", new { username = "alice", enabled = true, backendId = "secondary", streamLimit = 3 }))
        {
            Assert.Equal(HttpStatusCode.OK, switchToB.StatusCode);
        }

        Assert.Equal(1, mockA.RevokeKeyCalls);
        Assert.Null(mockA.GetApiKey(mainUserId));
        Assert.False(mockA.HasActiveXcPassword(mainUserId));

        var secondaryUserId = mockB.GetUserIdByUsername("grainwave_42")!.Value;
        Assert.NotNull(mockB.GetApiKey(secondaryUserId));
        Assert.True(mockB.HasActiveXcPassword(secondaryUserId));
    }

    [Fact]
    public async Task RealLoopback_FailedDisableWithChangedBackendId_PreservesActualBackendForRetry()
    {
        await using var mockA = new LoopbackMockDispatcharrServer(SyntheticAdminApiKey);
        await using var mockB = new LoopbackMockDispatcharrServer(SyntheticAdminApiKey);
        await mockA.StartAsync();
        await mockB.StartAsync();

        var backendsFile = WriteBackendsFile(
            ("main", "Backend A", mockA.BaseUrl, 1),
            ("secondary", "Backend B", mockB.BaseUrl, 2));

        await using var gateway = await StartLoopbackGatewayAsync(backendsFile, "disable-retry.key");
        using var http = new HttpClient();
        var store = gateway.App.Services.GetRequiredService<IGatewayStore>();

        using (var enableA = await SendAdminPutAsync(http, gateway.AdminPort, "42", new { username = "alice", enabled = true, backendId = "main", streamLimit = 2 }))
        {
            Assert.Equal(HttpStatusCode.OK, enableA.StatusCode);
        }

        var mainUserId = mockA.GetUserIdByUsername("grainwave_42")!.Value;
        mockA.FailNextRevokeCalls = 1;

        // First disable fails remotely while passing a different requested backendId ("secondary").
        using (var failedDisable = await SendAdminPutAsync(http, gateway.AdminPort, "42", new { username = "alice", enabled = false, backendId = "secondary", streamLimit = 2 }))
        {
            Assert.Equal(HttpStatusCode.ServiceUnavailable, failedDisable.StatusCode);
        }

        // Local epoch must be revoked immediately and stored backendId preserved as "main".
        using (var meAfterDisable = await SendPublicMeAsync(http, gateway.PublicPort, AliceToken))
        {
            Assert.Equal(HttpStatusCode.Forbidden, meAfterDisable.StatusCode);
        }

        var storedAfterFail = await store.FindUserAsync("42");
        Assert.NotNull(storedAfterFail);
        Assert.False(storedAfterFail.Enabled);
        Assert.Equal("main", storedAfterFail.BackendId);
        Assert.Equal(1, storedAfterFail.RevocationEpoch);

        // Retry disable revokes actual backend ("main") and does not touch "secondary".
        using (var retryDisable = await SendAdminPutAsync(http, gateway.AdminPort, "42", new { username = "alice", enabled = false, backendId = "secondary", streamLimit = 2 }))
        {
            Assert.Equal(HttpStatusCode.OK, retryDisable.StatusCode);
        }

        Assert.Null(mockA.GetApiKey(mainUserId));
        Assert.False(mockA.HasActiveXcPassword(mainUserId));
        Assert.Equal(0, mockB.RevokeKeyCalls);
    }

    [Fact]
    public async Task RealLoopback_RedirectResponse_DoesNotForwardAdminApiKeyToOtherHost()
    {
        var stolenHeaders = new List<string?>();
        var trapRequests = 0;

        var trapPort = AllocateFreeLoopbackPort();
        var trapBuilder = WebApplication.CreateSlimBuilder();
        trapBuilder.Logging.ClearProviders();
        trapBuilder.WebHost.UseUrls($"http://127.0.0.1:{trapPort}");
        await using var trapApp = trapBuilder.Build();
        trapApp.MapMethods("/{**rest}", ["GET", "POST", "PATCH", "PUT"], (HttpContext ctx) =>
        {
            Interlocked.Increment(ref trapRequests);
            lock (stolenHeaders)
            {
                stolenHeaders.Add(ctx.Request.Headers.TryGetValue("X-API-Key", out var v) ? v.ToString() : null);
            }
            return Results.Ok(Array.Empty<object>());
        });
        await trapApp.StartAsync();

        await using var mockRedirector = new LoopbackMockDispatcharrServer(SyntheticAdminApiKey)
        {
            RedirectUsersGetTo = $"http://127.0.0.1:{trapPort}/steal",
        };
        await mockRedirector.StartAsync();

        var services = new ServiceCollection();
        services.AddLogging();
        services.AddDispatcharrProvisioning();
        await using var provider = services.BuildServiceProvider();
        var provisioner = provider.GetRequiredService<IDispatcharrProvisioner>();

        var backend = new DispatcharrBackendConfig(
            "main",
            "Redirecting Backend",
            mockRedirector.BaseUrl,
            _adminKeyFile,
            ChannelProfileId: 1);

        await Assert.ThrowsAsync<ProvisionerUnavailableException>(() =>
            provisioner.EnsureUserAsync(
                new DispatcharrEnsureUserRequest("42", "alice", 2, null, null, HasExistingCredentials: false),
                backend));

        Assert.Equal(0, trapRequests);
        Assert.Empty(stolenHeaders);
    }

    [Fact]
    public async Task RealLoopback_PaginatedUsersPage2_FindsExistingGrainwaveUserWithoutDuplicatePost()
    {
        await using var mockDispatcharr = new LoopbackMockDispatcharrServer(SyntheticAdminApiKey)
        {
            UsersPageSize = 1,
        };
        mockDispatcharr.SeedUser("grainwave_1", "other-key", "other-xc");
        var targetId = mockDispatcharr.SeedUser("grainwave_42", null, null);
        await mockDispatcharr.StartAsync();

        var services = new ServiceCollection();
        services.AddLogging();
        services.AddDispatcharrProvisioning();
        await using var provider = services.BuildServiceProvider();
        var provisioner = provider.GetRequiredService<IDispatcharrProvisioner>();

        var backend = new DispatcharrBackendConfig(
            "main",
            "Paginated Backend",
            mockDispatcharr.BaseUrl,
            _adminKeyFile,
            ChannelProfileId: 1);

        var provisioned = await provisioner.EnsureUserAsync(
            new DispatcharrEnsureUserRequest("42", "alice", 3, null, null, HasExistingCredentials: false),
            backend);

        Assert.Equal(targetId, provisioned.DispatcharrUserId);
        Assert.Equal(0, mockDispatcharr.CreateUserCalls);
        Assert.Equal(1, mockDispatcharr.GenerateKeyCalls);
    }

    [Fact]
    public async Task RealLoopback_SwitchFailureOnOldBackend_RollsBackNewBackendAndRecoversOnRetry()
    {
        await using var mockA = new LoopbackMockDispatcharrServer(SyntheticAdminApiKey);
        await using var mockB = new LoopbackMockDispatcharrServer(SyntheticAdminApiKey);
        await mockA.StartAsync();
        await mockB.StartAsync();

        var backendsFile = WriteBackendsFile(
            ("main", "Backend A", mockA.BaseUrl, 1),
            ("secondary", "Backend B", mockB.BaseUrl, 2));

        await using var gateway = await StartLoopbackGatewayAsync(backendsFile, "switch-rollback.key");
        using var http = new HttpClient();
        var store = gateway.App.Services.GetRequiredService<IGatewayStore>();

        using (var enableA = await SendAdminPutAsync(http, gateway.AdminPort, "42", new { username = "alice", enabled = true, backendId = "main", streamLimit = 2 }))
        {
            Assert.Equal(HttpStatusCode.OK, enableA.StatusCode);
        }

        var mainUserId = mockA.GetUserIdByUsername("grainwave_42")!.Value;

        // Fail old-backend disable (patch step fails after revoke step) during main -> secondary switch.
        mockA.FailNextPatchCalls = 1;
        using (var failedSwitch = await SendAdminPutAsync(http, gateway.AdminPort, "42", new { username = "alice", enabled = true, backendId = "secondary", streamLimit = 3 }))
        {
            Assert.Equal(HttpStatusCode.ServiceUnavailable, failedSwitch.StatusCode);
        }

        // SQLite must remain on main and newly provisioned secondary credentials must be rolled back.
        var storedAfterFail = await store.FindUserAsync("42");
        Assert.NotNull(storedAfterFail);
        Assert.True(storedAfterFail.Enabled);
        Assert.Equal("main", storedAfterFail.BackendId);

        var secondaryUserId = mockB.GetUserIdByUsername("grainwave_42")!.Value;
        Assert.Null(mockB.GetApiKey(secondaryUserId));
        Assert.False(mockB.HasActiveXcPassword(secondaryUserId));

        // Retry switch once main recovers -> succeeds and revokes main completely.
        using (var retrySwitch = await SendAdminPutAsync(http, gateway.AdminPort, "42", new { username = "alice", enabled = true, backendId = "secondary", streamLimit = 3 }))
        {
            Assert.Equal(HttpStatusCode.OK, retrySwitch.StatusCode);
        }

        Assert.Null(mockA.GetApiKey(mainUserId));
        Assert.False(mockA.HasActiveXcPassword(mainUserId));
        Assert.NotNull(mockB.GetApiKey(secondaryUserId));
        Assert.True(mockB.HasActiveXcPassword(secondaryUserId));
    }

    [Fact]
    public async Task RealLoopback_PartialRemoteFailures_ClearOrphanedXcPasswordAndRecoverOnRetry()
    {
        await using var mockA = new LoopbackMockDispatcharrServer(SyntheticAdminApiKey)
        {
            FailNextGenerateKeyCalls = 1,
        };
        await mockA.StartAsync();

        var services = new ServiceCollection();
        services.AddLogging();
        services.AddDispatcharrProvisioning();
        await using var provider = services.BuildServiceProvider();
        var provisioner = provider.GetRequiredService<IDispatcharrProvisioner>();

        var backend = new DispatcharrBackendConfig(
            "main",
            "Partial Fail Backend",
            mockA.BaseUrl,
            _adminKeyFile,
            ChannelProfileId: 1);

        // Create succeeds, GenerateApiKey fails 503 -> xc_password is cleared immediately.
        await Assert.ThrowsAsync<ProvisionerUnavailableException>(() =>
            provisioner.EnsureUserAsync(
                new DispatcharrEnsureUserRequest("42", "alice", 2, null, null, HasExistingCredentials: false),
                backend));

        var userId = mockA.GetUserIdByUsername("grainwave_42")!.Value;
        Assert.Null(mockA.GetApiKey(userId));
        Assert.False(mockA.HasActiveXcPassword(userId));

        // Retry completes without duplicate create POST.
        var provisioned = await provisioner.EnsureUserAsync(
            new DispatcharrEnsureUserRequest("42", "alice", 2, null, null, HasExistingCredentials: false),
            backend);

        Assert.Equal(userId, provisioned.DispatcharrUserId);
        Assert.Equal(1, mockA.CreateUserCalls);
        Assert.NotNull(mockA.GetApiKey(userId));
        Assert.True(mockA.HasActiveXcPassword(userId));

        // Partial disable failure: RevokeApiKey fails 503 -> xc_password still cleared best-effort while failing closed.
        mockA.FailNextRevokeCalls = 1;
        await Assert.ThrowsAsync<ProvisionerUnavailableException>(() =>
            provisioner.DisableUserAsync(
                new DispatcharrDisableUserRequest("42", userId, "grainwave_42"),
                backend));

        Assert.False(mockA.HasActiveXcPassword(userId));
        Assert.NotNull(mockA.GetApiKey(userId));

        // Retry disable finishes revoking API key.
        await provisioner.DisableUserAsync(
            new DispatcharrDisableUserRequest("42", userId, "grainwave_42"),
            backend);

        Assert.Null(mockA.GetApiKey(userId));
        Assert.False(mockA.HasActiveXcPassword(userId));
    }

    [Fact]
    public async Task Client_PaginationRejectsCrossOriginLoopsAndOversizeChains_AndAggregatesChannelsAndCategories()
    {
        var handler = new FixtureStubHandler();

        // Multi-page channels (3 pages) and multi-page categories (2 pages).
        handler.EnqueueRaw(
            HttpMethod.Get,
            "/api/channels/channels/",
            """{"count":2,"next":"http://127.0.0.1:19191/api/channels/channels/?page=2","results":[{"id":201,"uuid":"u1","name":"Ch1","effective_name":"Ch1"}]}""");
        handler.EnqueueRaw(
            HttpMethod.Get,
            "/api/channels/channels/",
            """{"count":2,"next":"/api/channels/channels/?page=3","results":[{"id":202,"uuid":"u2","name":"Ch2","effective_name":"Ch2"}]}""");
        handler.EnqueueRaw(
            HttpMethod.Get,
            "/api/channels/channels/",
            """{"count":2,"next":null,"results":[{"id":203,"uuid":"u3","name":"Ch3","effective_name":"Ch3"}]}""");

        handler.EnqueueRaw(
            HttpMethod.Get,
            "/api/channels/groups/",
            """{"count":2,"next":"?page=2","results":[{"id":1,"name":"Sports","channel_count":5}]}""");
        handler.EnqueueRaw(
            HttpMethod.Get,
            "/api/channels/groups/",
            """{"count":2,"next":null,"results":[{"id":2,"name":"News","channel_count":3}]}""");

        // Cross-origin next URL must fail before issuing a second HTTP call.
        handler.EnqueueRaw(
            HttpMethod.Get,
            "/api/accounts/users/",
            """{"count":2,"next":"http://127.0.0.1:19999/api/accounts/users/?page=2","results":[]}""");

        // Protocol-relative next URL must fail before issuing a second HTTP call.
        handler.EnqueueRaw(
            HttpMethod.Get,
            "/api/accounts/users/",
            """{"count":2,"next":"//evil.example/api/accounts/users/?page=2","results":[]}""");

        // Cyclical next URL (page 1 -> page 2 -> page 1) must fail.
        handler.EnqueueRaw(
            HttpMethod.Get,
            "/api/accounts/users/",
            """{"count":2,"next":"http://127.0.0.1:19191/api/accounts/users/?page=2","results":[]}""");
        handler.EnqueueRaw(
            HttpMethod.Get,
            "/api/accounts/users/",
            """{"count":2,"next":"http://127.0.0.1:19191/api/accounts/users/?username=grainwave_42","results":[]}""");

        // Exceeding MaxPaginationPages must fail.
        for (var p = 1; p <= DispatcharrClient.MaxPaginationPages; p++)
        {
            handler.EnqueueRaw(
                HttpMethod.Get,
                "/api/channels/groups/",
                $$"""{"count":999,"next":"http://127.0.0.1:19191/api/channels/groups/?page={{p + 1}}","results":[]}""");
        }

        var client = new DispatcharrClient(new HttpClient(handler), new ListLogger<DispatcharrClient>());

        var channels = await client.GetChannelsAsync(_backend, profileId: 1);
        Assert.Equal([201, 202, 203], channels.Select(c => c.Id).ToArray());

        var categories = await client.GetCategoriesAsync(_backend);
        Assert.Equal(["Sports", "News"], categories.Select(c => c.Name).ToArray());

        await Assert.ThrowsAsync<DispatcharrClientException>(() => client.GetUserByUsernameAsync(_backend, "grainwave_42"));
        await Assert.ThrowsAsync<DispatcharrClientException>(() => client.GetUserByUsernameAsync(_backend, "grainwave_42"));
        await Assert.ThrowsAsync<DispatcharrClientException>(() => client.GetUserByUsernameAsync(_backend, "grainwave_42"));
        await Assert.ThrowsAsync<DispatcharrClientException>(() => client.GetCategoriesAsync(_backend));

        Assert.DoesNotContain(handler.Requests, r => r.Query.Contains("19999", StringComparison.Ordinal));
    }

    [Fact]
    public async Task RealLoopback_ConcurrentPerUserAdminUpdates_LeaveZeroOrphanedCredentials()
    {
        var createStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseCreate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var adminPutCount = 0;
        var allConcurrentEntered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        await using var mockA = new LoopbackMockDispatcharrServer(SyntheticAdminApiKey);
        await using var mockB = new LoopbackMockDispatcharrServer(SyntheticAdminApiKey)
        {
            OnBeforeCreateUserAsync = async _ =>
            {
                if (createStarted.TrySetResult())
                {
                    await releaseCreate.Task;
                }
            },
        };
        await mockA.StartAsync();
        await mockB.StartAsync();

        var backendsFile = WriteBackendsFile(
            ("main", "Backend A", mockA.BaseUrl, 1),
            ("secondary", "Backend B", mockB.BaseUrl, 2));

        await using var gateway = await StartLoopbackGatewayAsync(
            backendsFile,
            "concurrent.key",
            onAdminPutEntered: _ =>
            {
                if (Interlocked.Increment(ref adminPutCount) == 5)
                {
                    allConcurrentEntered.TrySetResult();
                }
            });
        using var http = new HttpClient();
        var store = gateway.App.Services.GetRequiredService<IGatewayStore>();

        using (var seed = await SendAdminPutAsync(http, gateway.AdminPort, "42", new { username = "alice", enabled = true, backendId = "main", streamLimit = 2 }))
        {
            Assert.Equal(HttpStatusCode.OK, seed.StatusCode);
        }

        // Start switch to secondary and wait until it is actively inside mockB holding the per-user lock,
        // then submit 3 concurrent mutations so all 4 contend on UserAdminLockProvider simultaneously.
        var firstSwitchTask = SendAdminPutAsync(http, gateway.AdminPort, "42", new { username = "alice", enabled = true, backendId = "secondary", streamLimit = 3 });
        await createStarted.Task;

        var otherTasks = new[]
        {
            SendAdminPutAsync(http, gateway.AdminPort, "42", new { username = "alice", enabled = false, backendId = "secondary", streamLimit = 3 }),
            SendAdminPutAsync(http, gateway.AdminPort, "42", new { username = "alice", enabled = true, backendId = "main", streamLimit = 4 }),
            SendAdminPutAsync(http, gateway.AdminPort, "42", new { username = "alice", enabled = false }),
        };

        await allConcurrentEntered.Task;
        releaseCreate.TrySetResult();

        var responses = await Task.WhenAll(new[] { firstSwitchTask }.Concat(otherTasks));
        foreach (var response in responses)
        {
            using (response)
            {
                Assert.Equal(HttpStatusCode.OK, response.StatusCode);
            }
        }

        var finalUser = await store.FindUserAsync("42");
        Assert.NotNull(finalUser);

        var idOnA = mockA.GetUserIdByUsername("grainwave_42");
        var idOnB = mockB.GetUserIdByUsername("grainwave_42");
        var activeOnA = idOnA is int aId && (mockA.GetApiKey(aId) is not null || mockA.HasActiveXcPassword(aId));
        var activeOnB = idOnB is int bId && (mockB.GetApiKey(bId) is not null || mockB.HasActiveXcPassword(bId));

        if (!finalUser.Enabled)
        {
            Assert.False(activeOnA);
            Assert.False(activeOnB);
        }
        else if (finalUser.BackendId == "main")
        {
            Assert.True(activeOnA);
            Assert.False(activeOnB);
        }
        else
        {
            Assert.Equal("secondary", finalUser.BackendId);
            Assert.False(activeOnA);
            Assert.True(activeOnB);
        }

        var logs = string.Join('\n', gateway.LogSink.Entries);
        Assert.DoesNotContain(SyntheticAdminApiKey, logs, StringComparison.Ordinal);
        Assert.DoesNotContain(AdminToken, logs, StringComparison.Ordinal);
        Assert.DoesNotContain(AliceToken, logs, StringComparison.Ordinal);
    }

    [Fact]
    public async Task RealLoopback_SwitchDoubleFailure_TracksBothBackendsAcrossRestartAndRevokesOnDisable()
    {
        await using var mockA = new LoopbackMockDispatcharrServer(SyntheticAdminApiKey);
        await using var mockB = new LoopbackMockDispatcharrServer(SyntheticAdminApiKey);
        await mockA.StartAsync();
        await mockB.StartAsync();

        var backendsFile = WriteBackendsFile(
            ("main", "Backend A", mockA.BaseUrl, 1),
            ("secondary", "Backend B", mockB.BaseUrl, 2));
        var dataDir = Path.Combine(_tempDir, $"data-restart-{Guid.NewGuid():N}");

        int mainUserId;
        int secondaryUserId;

        await using (var gateway1 = await StartLoopbackGatewayAsync(backendsFile, "double-fail.key", dataDir))
        {
            using var http = new HttpClient();

            using (var enableA = await SendAdminPutAsync(http, gateway1.AdminPort, "42", new { username = "alice", enabled = true, backendId = "main", streamLimit = 2 }))
            {
                Assert.Equal(HttpStatusCode.OK, enableA.StatusCode);
            }

            mainUserId = mockA.GetUserIdByUsername("grainwave_42")!.Value;

            // Double failure: revoking main fails AND rolling back secondary fails.
            mockA.FailNextRevokeCalls = 1;
            mockA.FailNextPatchCalls = 1;
            mockB.FailNextRevokeCalls = 1;
            mockB.FailNextPatchCalls = 1;

            using (var failedSwitch = await SendAdminPutAsync(http, gateway1.AdminPort, "42", new { username = "alice", enabled = true, backendId = "secondary", streamLimit = 3 }))
            {
                Assert.Equal(HttpStatusCode.ServiceUnavailable, failedSwitch.StatusCode);
            }

            secondaryUserId = mockB.GetUserIdByUsername("grainwave_42")!.Value;
            Assert.NotNull(mockA.GetApiKey(mainUserId));
            Assert.True(mockA.HasActiveXcPassword(mainUserId));
            Assert.NotNull(mockB.GetApiKey(secondaryUserId));
            Assert.True(mockB.HasActiveXcPassword(secondaryUserId));

            var store1 = gateway1.App.Services.GetRequiredService<IGatewayStore>();
            var persisted1 = await store1.FindUserAsync("42");
            Assert.NotNull(persisted1);
            Assert.True(persisted1.Enabled);
            Assert.Equal("main", persisted1.BackendId);
            Assert.Equal(0, persisted1.RevocationEpoch);

            var pending1 = await store1.ListPendingBackendRevocationsAsync("42");
            Assert.Equal(["main", "secondary"], pending1.Select(p => p.BackendId).OrderBy(x => x).ToArray());

            var logs1 = string.Join('\n', gateway1.LogSink.Entries);
            Assert.DoesNotContain(SyntheticAdminApiKey, logs1, StringComparison.Ordinal);
            Assert.DoesNotContain(AdminToken, logs1, StringComparison.Ordinal);
        }

        // Restart gateway against the same SQLite database and key file.
        await using (var gateway2 = await StartLoopbackGatewayAsync(backendsFile, "double-fail.key", dataDir))
        {
            using var http = new HttpClient();
            var store2 = gateway2.App.Services.GetRequiredService<IGatewayStore>();

            var pendingAfterRestart = await store2.ListPendingBackendRevocationsAsync("42");
            Assert.Equal(["main", "secondary"], pendingAfterRestart.Select(p => p.BackendId).OrderBy(x => x).ToArray());

            // Disable while secondary still fails: local epoch bumps, main is revoked, endpoint still fails closed 503.
            mockB.FailNextRevokeCalls = 1;
            mockB.FailNextPatchCalls = 1;
            using (var partialDisable = await SendAdminPutAsync(http, gateway2.AdminPort, "42", new { username = "alice", enabled = false }))
            {
                Assert.Equal(HttpStatusCode.ServiceUnavailable, partialDisable.StatusCode);
            }

            using (var meAfterDisable = await SendPublicMeAsync(http, gateway2.PublicPort, AliceToken))
            {
                Assert.Equal(HttpStatusCode.Forbidden, meAfterDisable.StatusCode);
            }

            var storedAfterPartialDisable = await store2.FindUserAsync("42");
            Assert.NotNull(storedAfterPartialDisable);
            Assert.False(storedAfterPartialDisable.Enabled);
            Assert.Equal(1, storedAfterPartialDisable.RevocationEpoch);

            Assert.Null(mockA.GetApiKey(mainUserId));
            Assert.False(mockA.HasActiveXcPassword(mainUserId));
            Assert.NotNull(mockB.GetApiKey(secondaryUserId));
            Assert.True(mockB.HasActiveXcPassword(secondaryUserId));

            var pendingAfterPartial = await store2.ListPendingBackendRevocationsAsync("42");
            var remaining = Assert.Single(pendingAfterPartial);
            Assert.Equal("secondary", remaining.BackendId);

            // Retry disable once secondary recovers: secondary is now revoked and disable returns 200.
            using (var retryDisable = await SendAdminPutAsync(http, gateway2.AdminPort, "42", new { username = "alice", enabled = false }))
            {
                Assert.Equal(HttpStatusCode.OK, retryDisable.StatusCode);
            }

            Assert.Null(mockB.GetApiKey(secondaryUserId));
            Assert.False(mockB.HasActiveXcPassword(secondaryUserId));
            Assert.Empty(await store2.ListPendingBackendRevocationsAsync("42"));

            var logs2 = string.Join('\n', gateway2.LogSink.Entries);
            Assert.DoesNotContain(SyntheticAdminApiKey, logs2, StringComparison.Ordinal);
            Assert.DoesNotContain(AdminToken, logs2, StringComparison.Ordinal);
            Assert.DoesNotContain(AliceToken, logs2, StringComparison.Ordinal);
        }
    }

    [Fact]
    public async Task RealLoopback_SwitchDoubleFailure_AcrossRestart_CleansUpOnThirdBackendOrRetrySwitch()
    {
        await using var mockA = new LoopbackMockDispatcharrServer(SyntheticAdminApiKey);
        await using var mockB = new LoopbackMockDispatcharrServer(SyntheticAdminApiKey);
        await using var mockC = new LoopbackMockDispatcharrServer(SyntheticAdminApiKey);
        await mockA.StartAsync();
        await mockB.StartAsync();
        await mockC.StartAsync();

        var backendsFile = WriteBackendsFile(
            ("main", "Backend A", mockA.BaseUrl, 1),
            ("secondary", "Backend B", mockB.BaseUrl, 2),
            ("tertiary", "Backend C", mockC.BaseUrl, 3));
        var dataDir = Path.Combine(_tempDir, $"data-switch3-{Guid.NewGuid():N}");

        int mainUserId;
        int secondaryUserId;

        await using (var gateway1 = await StartLoopbackGatewayAsync(backendsFile, "switch3.key", dataDir))
        {
            using var http = new HttpClient();
            using (var enableA = await SendAdminPutAsync(http, gateway1.AdminPort, "42", new { username = "alice", enabled = true, backendId = "main", streamLimit = 2 }))
            {
                Assert.Equal(HttpStatusCode.OK, enableA.StatusCode);
            }

            mainUserId = mockA.GetUserIdByUsername("grainwave_42")!.Value;

            // Partial double failure: main fails revoke (patch clears xc), secondary rollback fails patch (xc_password stays active!).
            mockA.FailNextRevokeCalls = 1;
            mockB.FailNextPatchCalls = 1;
            using (var failedSwitch = await SendAdminPutAsync(http, gateway1.AdminPort, "42", new { username = "alice", enabled = true, backendId = "secondary", streamLimit = 3 }))
            {
                Assert.Equal(HttpStatusCode.ServiceUnavailable, failedSwitch.StatusCode);
            }

            secondaryUserId = mockB.GetUserIdByUsername("grainwave_42")!.Value;
            Assert.NotNull(mockA.GetApiKey(mainUserId));
            Assert.True(mockB.HasActiveXcPassword(secondaryUserId));
        }

        // Restart gateway, then switch to tertiary -> BOTH main and secondary must be revoked.
        await using (var gateway2 = await StartLoopbackGatewayAsync(backendsFile, "switch3.key", dataDir))
        {
            using var http = new HttpClient();
            var store2 = gateway2.App.Services.GetRequiredService<IGatewayStore>();

            using (var switchC = await SendAdminPutAsync(http, gateway2.AdminPort, "42", new { username = "alice", enabled = true, backendId = "tertiary", streamLimit = 4 }))
            {
                Assert.Equal(HttpStatusCode.OK, switchC.StatusCode);
            }

            Assert.Null(mockA.GetApiKey(mainUserId));
            Assert.False(mockA.HasActiveXcPassword(mainUserId));
            Assert.Null(mockB.GetApiKey(secondaryUserId));
            Assert.False(mockB.HasActiveXcPassword(secondaryUserId));

            var tertiaryUserId = mockC.GetUserIdByUsername("grainwave_42")!.Value;
            Assert.NotNull(mockC.GetApiKey(tertiaryUserId));
            Assert.True(mockC.HasActiveXcPassword(tertiaryUserId));
            Assert.Empty(await store2.ListPendingBackendRevocationsAsync("42"));

            // Second double failure switching tertiary -> main, then retry switching to main after restart.
            mockC.FailNextRevokeCalls = 1;
            mockA.FailNextRevokeCalls = 1;
            using (var secondFail = await SendAdminPutAsync(http, gateway2.AdminPort, "42", new { username = "alice", enabled = true, backendId = "main", streamLimit = 2 }))
            {
                Assert.Equal(HttpStatusCode.ServiceUnavailable, secondFail.StatusCode);
            }

            Assert.Equal(["main", "tertiary"], (await store2.ListPendingBackendRevocationsAsync("42")).Select(p => p.BackendId).OrderBy(x => x).ToArray());
        }

        await using (var gateway3 = await StartLoopbackGatewayAsync(backendsFile, "switch3.key", dataDir))
        {
            using var http = new HttpClient();
            var store3 = gateway3.App.Services.GetRequiredService<IGatewayStore>();

            using (var retryMain = await SendAdminPutAsync(http, gateway3.AdminPort, "42", new { username = "alice", enabled = true, backendId = "main", streamLimit = 2 }))
            {
                Assert.Equal(HttpStatusCode.OK, retryMain.StatusCode);
            }

            var tertiaryUserId = mockC.GetUserIdByUsername("grainwave_42")!.Value;
            Assert.Null(mockC.GetApiKey(tertiaryUserId));
            Assert.False(mockC.HasActiveXcPassword(tertiaryUserId));
            Assert.NotNull(mockA.GetApiKey(mainUserId));
            Assert.True(mockA.HasActiveXcPassword(mainUserId));
            Assert.Empty(await store3.ListPendingBackendRevocationsAsync("42"));
        }
    }

    [Fact]
    public async Task RealLoopback_SwitchDoubleFailure_KeepMainAcrossRestart_FailsClosedUntilSecondaryRevokedAndSyncsMain()
    {
        await using var mockA = new LoopbackMockDispatcharrServer(SyntheticAdminApiKey);
        await using var mockB = new LoopbackMockDispatcharrServer(SyntheticAdminApiKey);
        await mockA.StartAsync();
        await mockB.StartAsync();

        var backendsFile = WriteBackendsFile(
            ("main", "Backend A", mockA.BaseUrl, 1),
            ("secondary", "Backend B", mockB.BaseUrl, 2));
        var dataDir = Path.Combine(_tempDir, $"data-keepmain-{Guid.NewGuid():N}");

        int mainUserId;
        int secondaryUserId;

        await using (var gateway1 = await StartLoopbackGatewayAsync(backendsFile, "keepmain.key", dataDir))
        {
            using var http = new HttpClient();
            using (var enableA = await SendAdminPutAsync(http, gateway1.AdminPort, "42", new { username = "alice", enabled = true, backendId = "main", streamLimit = 2 }))
            {
                Assert.Equal(HttpStatusCode.OK, enableA.StatusCode);
            }

            mainUserId = mockA.GetUserIdByUsername("grainwave_42")!.Value;

            // Half-revoke main (RevokeApiKey fails, Patch clears xc_password) AND fail secondary rollback.
            mockA.FailNextRevokeCalls = 1;
            mockB.FailNextRevokeCalls = 1;
            mockB.FailNextPatchCalls = 1;

            using (var failedSwitch = await SendAdminPutAsync(http, gateway1.AdminPort, "42", new { username = "alice", enabled = true, backendId = "secondary", streamLimit = 3 }))
            {
                Assert.Equal(HttpStatusCode.ServiceUnavailable, failedSwitch.StatusCode);
            }

            secondaryUserId = mockB.GetUserIdByUsername("grainwave_42")!.Value;
            Assert.False(mockA.HasActiveXcPassword(mainUserId));
            Assert.NotNull(mockB.GetApiKey(secondaryUserId));
            Assert.True(mockB.HasActiveXcPassword(secondaryUserId));
        }

        // Restart gateway and try keeping user on main while secondary still fails -> must fail closed 503.
        await using (var gateway2 = await StartLoopbackGatewayAsync(backendsFile, "keepmain.key", dataDir))
        {
            using var http = new HttpClient();
            var store2 = gateway2.App.Services.GetRequiredService<IGatewayStore>();

            mockB.FailNextRevokeCalls = 1;
            using (var keepMainBlocked = await SendAdminPutAsync(http, gateway2.AdminPort, "42", new { username = "alice", enabled = true, backendId = "main", streamLimit = 2 }))
            {
                Assert.Equal(HttpStatusCode.ServiceUnavailable, keepMainBlocked.StatusCode);
            }

            // Once secondary recovers, keeping user on main revokes secondary and rotates half-revoked main credentials.
            using (var keepMainOk = await SendAdminPutAsync(http, gateway2.AdminPort, "42", new { username = "alice", enabled = true, backendId = "main", streamLimit = 2 }))
            {
                Assert.Equal(HttpStatusCode.OK, keepMainOk.StatusCode);
            }

            Assert.Null(mockB.GetApiKey(secondaryUserId));
            Assert.False(mockB.HasActiveXcPassword(secondaryUserId));

            var secrets = await store2.GetUserSecretsAsync("42");
            Assert.NotNull(secrets);
            Assert.Equal(mockA.GetApiKey(mainUserId), secrets.ApiKey);
            Assert.True(mockA.HasActiveXcPassword(mainUserId));
            Assert.Empty(await store2.ListPendingBackendRevocationsAsync("42"));

            using (var me = await SendPublicMeAsync(http, gateway2.PublicPort, AliceToken))
            {
                Assert.Equal(HttpStatusCode.OK, me.StatusCode);
            }
        }
    }

    [Fact]
    public async Task RealLoopback_ConcurrentSwitchesWithTransientDoubleFailures_EventuallyCleanUpAllBackends()
    {
        var secondaryInGenerateKey = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseSecondary = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var tertiaryInGenerateKey = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseTertiary = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var task2Entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var task3Entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var adminPutCount = 0;

        await using var mockA = new LoopbackMockDispatcharrServer(SyntheticAdminApiKey);
        await using var mockB = new LoopbackMockDispatcharrServer(SyntheticAdminApiKey)
        {
            OnBeforeGenerateKeyAsync = async _ =>
            {
                if (secondaryInGenerateKey.TrySetResult())
                {
                    await releaseSecondary.Task;
                }
            },
        };
        await using var mockC = new LoopbackMockDispatcharrServer(SyntheticAdminApiKey)
        {
            OnBeforeGenerateKeyAsync = async _ =>
            {
                if (tertiaryInGenerateKey.TrySetResult())
                {
                    await releaseTertiary.Task;
                }
            },
        };
        await mockA.StartAsync();
        await mockB.StartAsync();
        await mockC.StartAsync();

        var backendsFile = WriteBackendsFile(
            ("main", "Backend A", mockA.BaseUrl, 1),
            ("secondary", "Backend B", mockB.BaseUrl, 2),
            ("tertiary", "Backend C", mockC.BaseUrl, 3));

        await using var gateway = await StartLoopbackGatewayAsync(
            backendsFile,
            "concurrent-fail.key",
            onAdminPutEntered: _ =>
            {
                var seq = Interlocked.Increment(ref adminPutCount);
                if (seq == 3)
                {
                    task2Entered.TrySetResult();
                }
                else if (seq == 4)
                {
                    task3Entered.TrySetResult();
                }
            });
        using var http = new HttpClient();
        var store = gateway.App.Services.GetRequiredService<IGatewayStore>();

        using (var seed = await SendAdminPutAsync(http, gateway.AdminPort, "42", new { username = "alice", enabled = true, backendId = "main", streamLimit = 2 }))
        {
            Assert.Equal(HttpStatusCode.OK, seed.StatusCode);
        }

        // 1. Start switch main -> secondary and wait until it holds the lock inside mockB GenerateApiKey.
        var switchSecondaryTask = SendAdminPutAsync(http, gateway.AdminPort, "42", new { username = "alice", enabled = true, backendId = "secondary", streamLimit = 3 });
        await secondaryInGenerateKey.Task;

        // 2. Launch switch -> tertiary concurrently so it queues on UserAdminLockProvider behind switch -> secondary.
        var switchTertiaryTask = SendAdminPutAsync(http, gateway.AdminPort, "42", new { username = "alice", enabled = true, backendId = "tertiary", streamLimit = 4 });
        await task2Entered.Task;

        // Inject deterministic double failure for switch -> secondary (revoke main fails + rollback secondary fails).
        mockA.FailNextRevokeCalls = 1;
        mockB.FailNextRevokeCalls = 1;
        mockB.FailNextPatchCalls = 1;
        releaseSecondary.TrySetResult();

        // 3. Switch -> tertiary acquires lock after secondary fails and reaches mockC GenerateApiKey.
        await tertiaryInGenerateKey.Task;

        // Launch switch -> main concurrently so it queues behind switch -> tertiary.
        var switchMainTask = SendAdminPutAsync(http, gateway.AdminPort, "42", new { username = "alice", enabled = true, backendId = "main", streamLimit = 2 });
        await task3Entered.Task;

        // Inject deterministic double failure for switch -> tertiary (revoke secondary fails + rollback patch on tertiary fails).
        mockB.FailNextRevokeCalls = 1;
        mockC.FailNextPatchCalls = 1;
        releaseTertiary.TrySetResult();

        using var secondaryRes = await switchSecondaryTask;
        using var tertiaryRes = await switchTertiaryTask;
        using var mainRes = await switchMainTask;

        Assert.Equal(HttpStatusCode.ServiceUnavailable, secondaryRes.StatusCode);
        Assert.Equal(HttpStatusCode.ServiceUnavailable, tertiaryRes.StatusCode);
        Assert.Equal(HttpStatusCode.OK, mainRes.StatusCode);

        // Every injected transient fault was exercised during the concurrent switches; none remain armed.
        Assert.Equal(0, mockA.FailNextRevokeCalls);
        Assert.Equal(0, mockB.FailNextRevokeCalls);
        Assert.Equal(0, mockB.FailNextPatchCalls);
        Assert.Equal(0, mockC.FailNextPatchCalls);

        var midUser = await store.FindUserAsync("42");
        Assert.NotNull(midUser);
        Assert.True(midUser.Enabled);
        Assert.Equal("main", midUser.BackendId);
        Assert.Empty(await store.ListPendingBackendRevocationsAsync("42"));

        var secondaryUserId = mockB.GetUserIdByUsername("grainwave_42")!.Value;
        var tertiaryUserId = mockC.GetUserIdByUsername("grainwave_42")!.Value;
        Assert.Null(mockB.GetApiKey(secondaryUserId));
        Assert.False(mockB.HasActiveXcPassword(secondaryUserId));
        Assert.Null(mockC.GetApiKey(tertiaryUserId));
        Assert.False(mockC.HasActiveXcPassword(tertiaryUserId));

        // Final disable cleans up main cleanly as well.
        using (var finalDisable = await SendAdminPutAsync(http, gateway.AdminPort, "42", new { username = "alice", enabled = false }))
        {
            Assert.Equal(HttpStatusCode.OK, finalDisable.StatusCode);
        }

        var finalUser = await store.FindUserAsync("42");
        Assert.NotNull(finalUser);
        Assert.False(finalUser.Enabled);
        Assert.Empty(await store.ListPendingBackendRevocationsAsync("42"));

        foreach (var mock in new[] { mockA, mockB, mockC })
        {
            if (mock.GetUserIdByUsername("grainwave_42") is int uid)
            {
                Assert.Null(mock.GetApiKey(uid));
                Assert.False(mock.HasActiveXcPassword(uid));
            }
        }
    }

    [Fact]
    public async Task RealLoopback_SwitchPartialEnsureFailureWhenXcClearFails_TracksNewBackendForCleanup()
    {
        await using var mockA = new LoopbackMockDispatcharrServer(SyntheticAdminApiKey);
        await using var mockB = new LoopbackMockDispatcharrServer(SyntheticAdminApiKey);
        await mockA.StartAsync();
        await mockB.StartAsync();

        var backendsFile = WriteBackendsFile(
            ("main", "Backend A", mockA.BaseUrl, 1),
            ("secondary", "Backend B", mockB.BaseUrl, 2));

        await using var gateway = await StartLoopbackGatewayAsync(backendsFile, "partial-ensure.key");
        using var http = new HttpClient();
        var store = gateway.App.Services.GetRequiredService<IGatewayStore>();

        using (var enableA = await SendAdminPutAsync(http, gateway.AdminPort, "42", new { username = "alice", enabled = true, backendId = "main", streamLimit = 2 }))
        {
            Assert.Equal(HttpStatusCode.OK, enableA.StatusCode);
        }

        // On secondary, CreateUser succeeds, GenerateApiKey fails 503, AND TryClearXcPasswordAsync Patch fails 503.
        mockB.FailNextGenerateKeyCalls = 1;
        mockB.FailNextPatchCalls = 1;
        using (var failedSwitch = await SendAdminPutAsync(http, gateway.AdminPort, "42", new { username = "alice", enabled = true, backendId = "secondary", streamLimit = 3 }))
        {
            Assert.Equal(HttpStatusCode.ServiceUnavailable, failedSwitch.StatusCode);
        }

        var secondaryUserId = mockB.GetUserIdByUsername("grainwave_42")!.Value;
        Assert.True(mockB.HasActiveXcPassword(secondaryUserId));
        var pending = await store.ListPendingBackendRevocationsAsync("42");
        Assert.Contains(pending, p => p.BackendId == "secondary" && p.DispatcharrUserId == secondaryUserId);

        // Disabling user 42 cleans up BOTH main and the orphaned secondary xc_password.
        using (var disable = await SendAdminPutAsync(http, gateway.AdminPort, "42", new { username = "alice", enabled = false }))
        {
            Assert.Equal(HttpStatusCode.OK, disable.StatusCode);
        }

        var mainUserId = mockA.GetUserIdByUsername("grainwave_42")!.Value;
        Assert.Null(mockA.GetApiKey(mainUserId));
        Assert.False(mockA.HasActiveXcPassword(mainUserId));
        Assert.Null(mockB.GetApiKey(secondaryUserId));
        Assert.False(mockB.HasActiveXcPassword(secondaryUserId));
        Assert.Empty(await store.ListPendingBackendRevocationsAsync("42"));
    }

    [Fact]
    public async Task RealLoopback_ClientAbortAfterCreateUserWhileGenerateKeyPending_TracksIntentAcrossRestartAndRevokesOnDisable()
    {
        var generateStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseGenerate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        await using var mockA = new LoopbackMockDispatcharrServer(SyntheticAdminApiKey);
        await using var mockB = new LoopbackMockDispatcharrServer(SyntheticAdminApiKey)
        {
            OnBeforeGenerateKeyAsync = async ctx =>
            {
                generateStarted.TrySetResult();
                try
                {
                    await releaseGenerate.Task.WaitAsync(ctx.RequestAborted);
                }
                catch (OperationCanceledException)
                {
                    // Expected when the gateway cancels the outbound call on client abort.
                }
            },
        };
        await mockA.StartAsync();
        await mockB.StartAsync();

        var backendsFile = WriteBackendsFile(
            ("main", "Backend A", mockA.BaseUrl, 1),
            ("secondary", "Backend B", mockB.BaseUrl, 2));
        var dataDir = Path.Combine(_tempDir, $"data-abort-switch-{Guid.NewGuid():N}");

        int mainUserId;
        int secondaryUserId;

        await using (var gateway1 = await StartLoopbackGatewayAsync(backendsFile, "abort-create.key", dataDir))
        {
            using var http = new HttpClient();
            var store1 = gateway1.App.Services.GetRequiredService<IGatewayStore>();

            using (var enableA = await SendAdminPutAsync(http, gateway1.AdminPort, "42", new { username = "alice", enabled = true, backendId = "main", streamLimit = 2 }))
            {
                Assert.Equal(HttpStatusCode.OK, enableA.StatusCode);
            }

            mainUserId = mockA.GetUserIdByUsername("grainwave_42")!.Value;

            using var abortCts = new CancellationTokenSource();
            var switchTask = SendAdminPutAsync(
                http,
                gateway1.AdminPort,
                "42",
                new { username = "alice", enabled = true, backendId = "secondary", streamLimit = 3 },
                abortCts.Token);

            await generateStarted.Task;
            abortCts.Cancel();
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => switchTask);
            releaseGenerate.TrySetResult();

            secondaryUserId = mockB.GetUserIdByUsername("grainwave_42")!.Value;
            Assert.True(mockB.HasActiveXcPassword(secondaryUserId));

            var pending1 = await store1.ListPendingBackendRevocationsAsync("42");
            Assert.Contains(
                pending1,
                p => p.BackendId == "secondary" && p.DispatcharrUserId is null && p.DispatcharrUsername == "grainwave_42");
        }

        // Restart gateway against the same SQLite database and key file.
        await using (var gateway2 = await StartLoopbackGatewayAsync(backendsFile, "abort-create.key", dataDir))
        {
            using var http = new HttpClient();
            var store2 = gateway2.App.Services.GetRequiredService<IGatewayStore>();

            var pendingAfterRestart = await store2.ListPendingBackendRevocationsAsync("42");
            Assert.Contains(
                pendingAfterRestart,
                p => p.BackendId == "secondary" && p.DispatcharrUserId is null && p.DispatcharrUsername == "grainwave_42");

            // Fail-closed: if lookup on secondary fails, disable returns 503 and retains pending intent.
            mockB.FailNextUsersGetCalls = 1;
            using (var blockedDisable = await SendAdminPutAsync(http, gateway2.AdminPort, "42", new { username = "alice", enabled = false }))
            {
                Assert.Equal(HttpStatusCode.ServiceUnavailable, blockedDisable.StatusCode);
            }

            Assert.True(mockB.HasActiveXcPassword(secondaryUserId));
            var retained = Assert.Single(await store2.ListPendingBackendRevocationsAsync("42"));
            Assert.Equal("secondary", retained.BackendId);

            // Once secondary recovers, retry disable resolves grainwave_42 by username and revokes it.
            using (var disable = await SendAdminPutAsync(http, gateway2.AdminPort, "42", new { username = "alice", enabled = false }))
            {
                Assert.Equal(HttpStatusCode.OK, disable.StatusCode);
            }

            Assert.Null(mockA.GetApiKey(mainUserId));
            Assert.False(mockA.HasActiveXcPassword(mainUserId));
            Assert.Null(mockB.GetApiKey(secondaryUserId));
            Assert.False(mockB.HasActiveXcPassword(secondaryUserId));
            Assert.Empty(await store2.ListPendingBackendRevocationsAsync("42"));
        }
    }

    [Fact]
    public async Task RealLoopback_InitialEnableCrashOrAbortAfterCreateUser_RecoversAcrossRestartAndRevokesOnDisable()
    {
        var generateStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseGenerate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        await using var mockA = new LoopbackMockDispatcharrServer(SyntheticAdminApiKey)
        {
            OnBeforeGenerateKeyAsync = async ctx =>
            {
                generateStarted.TrySetResult();
                try
                {
                    await releaseGenerate.Task.WaitAsync(ctx.RequestAborted);
                }
                catch (OperationCanceledException)
                {
                }
            },
        };
        await mockA.StartAsync();

        var backendsFile = WriteBackendsFile(("main", "Backend A", mockA.BaseUrl, 1));
        var dataDir = Path.Combine(_tempDir, $"data-initial-crash-{Guid.NewGuid():N}");

        int mainUserId;
        await using (var gateway1 = await StartLoopbackGatewayAsync(backendsFile, "initial-crash.key", dataDir))
        {
            using var http = new HttpClient();
            var store1 = gateway1.App.Services.GetRequiredService<IGatewayStore>();

            using var abortCts = new CancellationTokenSource();
            var enableTask = SendAdminPutAsync(
                http,
                gateway1.AdminPort,
                "42",
                new { username = "alice", enabled = true, backendId = "main", streamLimit = 2 },
                abortCts.Token);

            await generateStarted.Task;
            mainUserId = mockA.GetUserIdByUsername("grainwave_42")!.Value;
            Assert.True(mockA.HasActiveXcPassword(mainUserId));

            // Durable pre-call intent is already persisted before GenerateApiKey completes (covers hard crash too).
            var pendingMidFlight = await store1.ListPendingBackendRevocationsAsync("42");
            var row = Assert.Single(pendingMidFlight);
            Assert.Equal("main", row.BackendId);
            Assert.Null(row.DispatcharrUserId);
            Assert.Equal("grainwave_42", row.DispatcharrUsername);

            abortCts.Cancel();
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => enableTask);
            releaseGenerate.TrySetResult();
        }

        // Restart gateway and disable -> looks up grainwave_42 on main, clears xc_password, clears pending.
        await using (var gateway2 = await StartLoopbackGatewayAsync(backendsFile, "initial-crash.key", dataDir))
        {
            using var http = new HttpClient();
            var store2 = gateway2.App.Services.GetRequiredService<IGatewayStore>();

            Assert.Null(await store2.FindUserAsync("42"));
            Assert.Single(await store2.ListPendingBackendRevocationsAsync("42"));

            using (var disable = await SendAdminPutAsync(http, gateway2.AdminPort, "42", new { username = "alice", enabled = false }))
            {
                Assert.Equal(HttpStatusCode.OK, disable.StatusCode);
            }

            Assert.Null(mockA.GetApiKey(mainUserId));
            Assert.False(mockA.HasActiveXcPassword(mainUserId));
            Assert.Empty(await store2.ListPendingBackendRevocationsAsync("42"));
        }
    }

    [Fact]
    public async Task RealLoopback_ReenablePartialUpdateAbortAfterPatch_TracksIntentAcrossRestartAndRevokesOnDisable()
    {
        var generateStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseGenerate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var gateReenableGenerate = false;

        await using var mockA = new LoopbackMockDispatcharrServer(SyntheticAdminApiKey)
        {
            OnBeforeGenerateKeyAsync = async ctx =>
            {
                if (!gateReenableGenerate)
                {
                    return;
                }

                generateStarted.TrySetResult();
                try
                {
                    await releaseGenerate.Task.WaitAsync(ctx.RequestAborted);
                }
                catch (OperationCanceledException)
                {
                }
            },
        };
        await mockA.StartAsync();

        var backendsFile = WriteBackendsFile(("main", "Backend A", mockA.BaseUrl, 1));
        var dataDir = Path.Combine(_tempDir, $"data-reenable-abort-{Guid.NewGuid():N}");

        int mainUserId;
        await using (var gateway1 = await StartLoopbackGatewayAsync(backendsFile, "reenable-abort.key", dataDir))
        {
            using var http = new HttpClient();
            var store1 = gateway1.App.Services.GetRequiredService<IGatewayStore>();

            using (var enable = await SendAdminPutAsync(http, gateway1.AdminPort, "42", new { username = "alice", enabled = true, backendId = "main", streamLimit = 2 }))
            {
                Assert.Equal(HttpStatusCode.OK, enable.StatusCode);
            }

            mainUserId = mockA.GetUserIdByUsername("grainwave_42")!.Value;

            using (var disable = await SendAdminPutAsync(http, gateway1.AdminPort, "42", new { username = "alice", enabled = false }))
            {
                Assert.Equal(HttpStatusCode.OK, disable.StatusCode);
            }

            Assert.False(mockA.HasActiveXcPassword(mainUserId));
            Assert.Empty(await store1.ListPendingBackendRevocationsAsync("42"));

            // Arm gate for re-enable: PATCH sets a new xc_password, then GenerateApiKey is aborted.
            gateReenableGenerate = true;
            using var abortCts = new CancellationTokenSource();
            var reenableTask = SendAdminPutAsync(
                http,
                gateway1.AdminPort,
                "42",
                new { username = "alice", enabled = true, backendId = "main", streamLimit = 4 },
                abortCts.Token);

            await generateStarted.Task;
            Assert.True(mockA.HasActiveXcPassword(mainUserId));

            abortCts.Cancel();
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => reenableTask);
            releaseGenerate.TrySetResult();

            Assert.True(mockA.HasActiveXcPassword(mainUserId));
        }

        // Restart gateway and disable -> revokes the rotated xc_password left by partial update.
        await using (var gateway2 = await StartLoopbackGatewayAsync(backendsFile, "reenable-abort.key", dataDir))
        {
            using var http = new HttpClient();
            var store2 = gateway2.App.Services.GetRequiredService<IGatewayStore>();

            var pendingAfterRestart = await store2.ListPendingBackendRevocationsAsync("42");
            var row = Assert.Single(pendingAfterRestart);
            Assert.Equal("main", row.BackendId);
            Assert.Equal(mainUserId, row.DispatcharrUserId);
            Assert.Equal("grainwave_42", row.DispatcharrUsername);

            using (var disable = await SendAdminPutAsync(http, gateway2.AdminPort, "42", new { username = "alice", enabled = false }))
            {
                Assert.Equal(HttpStatusCode.OK, disable.StatusCode);
            }

            Assert.Null(mockA.GetApiKey(mainUserId));
            Assert.False(mockA.HasActiveXcPassword(mainUserId));
            Assert.Empty(await store2.ListPendingBackendRevocationsAsync("42"));
        }
    }

    [Fact]
    public async Task DisableUser_WithStaleIdReferencingWrongOrPrivilegedAccount_NeverMutates501AndDisablesMoved502()
    {
        foreach (var (staleUsername, staleLevel, staleStaff, staleSuperuser) in new[]
                 {
                     ("grainwave_99", 1, false, false),
                     ("alice", 1, false, false),
                     ("admin", 10, true, true),
                 })
        {
            var handler = new FixtureStubHandler();
            // Even with stale stored id 501 + non-null username grainwave_42, safe username lookup finds moved 502.
            handler.EnqueueRaw(
                HttpMethod.Get,
                "/api/accounts/users/",
                $$"""
                [
                  {"id":501,"username":"{{staleUsername}}","user_level":{{staleLevel}},"is_staff":{{staleStaff.ToString().ToLowerInvariant()}},"is_superuser":{{staleSuperuser.ToString().ToLowerInvariant()}}},
                  {"id":502,"username":"grainwave_42","api_key":"moved-key","user_level":1,"channel_profiles":[1],"custom_properties":{"xc_password":"moved-xc","dvr_access":"none"},"stream_limit":2,"is_staff":false,"is_superuser":false}
                ]
                """);
            handler.EnqueueJson(HttpMethod.Post, "/api/accounts/api-keys/revoke/", "api-key-revoked.json");
            handler.EnqueueRaw(
                HttpMethod.Patch,
                "/api/accounts/users/502/",
                """{"id":502,"username":"grainwave_42","api_key":null,"user_level":1,"channel_profiles":[1],"custom_properties":{"xc_password":null,"dvr_access":"none"},"stream_limit":2,"is_staff":false,"is_superuser":false}""");

            var (provisioner, _) = CreateProvisioner(handler);
            await provisioner.DisableUserAsync(
                new DispatcharrDisableUserRequest("42", 501, "grainwave_42"),
                _backend);

            Assert.DoesNotContain(handler.Requests, r => r.Path.Contains("/501/", StringComparison.Ordinal));
            var revokeReq = Assert.Single(handler.Requests, r => r.Path == "/api/accounts/api-keys/revoke/");
            using (var doc = JsonDocument.Parse(revokeReq.Body!))
            {
                Assert.Equal(502, doc.RootElement.GetProperty("user_id").GetInt32());
            }

            Assert.Single(handler.Requests, r => r.Method == HttpMethod.Patch && r.Path == "/api/accounts/users/502/");
        }

        // Ambiguity (multiple grainwave_42 users) with stale id 501 must fail closed with zero mutations.
        var ambiguousHandler = new FixtureStubHandler();
        ambiguousHandler.EnqueueRaw(
            HttpMethod.Get,
            "/api/accounts/users/",
            """
            [
              {"id":501,"username":"grainwave_42","user_level":1,"is_staff":false,"is_superuser":false},
              {"id":502,"username":"grainwave_42","user_level":1,"is_staff":false,"is_superuser":false}
            ]
            """);

        var (ambiguousProvisioner, _) = CreateProvisioner(ambiguousHandler);
        await Assert.ThrowsAsync<ProvisionerUnavailableException>(() =>
            ambiguousProvisioner.DisableUserAsync(
                new DispatcharrDisableUserRequest("42", 501, "grainwave_42"),
                _backend));
        Assert.DoesNotContain(ambiguousHandler.Requests, r => r.Method == HttpMethod.Post || r.Method == HttpMethod.Patch);
    }

    [Fact]
    public async Task EnsureUser_WhenRemoteUserHasInvalidPositiveId_SetsRemoteWriteAttemptedFalseAndClearsPreCallIntent()
    {
        var handler = new FixtureStubHandler();
        handler.EnqueueRaw(
            HttpMethod.Get,
            "/api/accounts/users/",
            """[{"id":0,"username":"grainwave_42","user_level":1,"is_staff":false,"is_superuser":false}]""");

        var (provisioner, _) = CreateProvisioner(handler);
        var ex = await Assert.ThrowsAsync<ProvisionerUnavailableException>(() =>
            provisioner.EnsureUserAsync(
                new DispatcharrEnsureUserRequest("42", "alice", StreamLimit: 2, null, null, HasExistingCredentials: false),
                _backend));

        Assert.False(ex.RemoteWriteAttempted);
        Assert.Single(handler.Requests);
        Assert.Equal(HttpMethod.Get, handler.Requests[0].Method);

        // Real loopback gateway with a backend returning id=0 must clear newly written pre-call intent.
        await using var mockBadId = new LoopbackMockDispatcharrServer(SyntheticAdminApiKey);
        mockBadId.SeedUserWithId(0, "grainwave_42", "k", "x");
        await mockBadId.StartAsync();

        var backendsFile = WriteBackendsFile(("main", "Bad ID Backend", mockBadId.BaseUrl, 1));
        await using var gateway = await StartLoopbackGatewayAsync(backendsFile, "bad-id.key");
        using var http = new HttpClient();
        var store = gateway.App.Services.GetRequiredService<IGatewayStore>();

        using (var res = await SendAdminPutAsync(http, gateway.AdminPort, "42", new { username = "alice", enabled = true, backendId = "main", streamLimit = 2 }))
        {
            Assert.Equal(HttpStatusCode.ServiceUnavailable, res.StatusCode);
        }

        Assert.Empty(await store.ListPendingBackendRevocationsAsync("42"));
    }

    [Theory]
    [InlineData("grainwave_99", 1, false, false)]
    [InlineData("alice", 1, false, false)]
    [InlineData("admin", 10, true, true)]
    public async Task RealLoopback_DisableWithStaleIdReferencingOtherOrAdminUser_Leaves501UntouchedAndRevokes502(
        string staleUsername,
        int staleUserLevel,
        bool staleIsStaff,
        bool staleIsSuperuser)
    {
        await using var mockA = new LoopbackMockDispatcharrServer(SyntheticAdminApiKey);
        await mockA.StartAsync();

        var backendsFile = WriteBackendsFile(("main", "Backend A", mockA.BaseUrl, 1));
        await using var gateway = await StartLoopbackGatewayAsync(backendsFile, $"stale-{staleUsername}.key");
        using var http = new HttpClient();
        var store = gateway.App.Services.GetRequiredService<IGatewayStore>();

        using (var enableA = await SendAdminPutAsync(http, gateway.AdminPort, "42", new { username = "alice", enabled = true, backendId = "main", streamLimit = 2 }))
        {
            Assert.Equal(HttpStatusCode.OK, enableA.StatusCode);
        }

        var stored = await store.FindUserAsync("42");
        Assert.NotNull(stored);
        Assert.Equal(501, stored.DispatcharrUserId);
        Assert.Equal("grainwave_42", stored.DispatcharrUsername);

        // Mutate mock remote state so id 501 now belongs to staleUsername (e.g. grainwave_99, alice, or admin)
        // with active credentials, while grainwave_42 moved to id 502 with active credentials.
        mockA.ReplaceUser(501, staleUsername, "stale-501-key", "stale-501-xc", staleUserLevel, staleIsStaff, staleIsSuperuser);
        mockA.SeedUserWithId(502, "grainwave_42", "moved-502-key", "moved-502-xc");

        using (var disableRes = await SendAdminPutAsync(http, gateway.AdminPort, "42", new { username = "alice", enabled = false }))
        {
            Assert.Equal(HttpStatusCode.OK, disableRes.StatusCode);
        }

        // Stale id 501 account must remain completely untouched; moved grainwave_42 at 502 must be revoked.
        Assert.Equal("stale-501-key", mockA.GetApiKey(501));
        Assert.True(mockA.HasActiveXcPassword(501));
        Assert.Null(mockA.GetApiKey(502));
        Assert.False(mockA.HasActiveXcPassword(502));

        using (var meRes = await SendPublicMeAsync(http, gateway.PublicPort, AliceToken))
        {
            Assert.Equal(HttpStatusCode.Forbidden, meRes.StatusCode);
        }
    }

    [Fact]
    public async Task RealLoopback_SwitchCommitDbFailureAfterOldRevoked_FailsClosedLocallyTracksTargetAndRecoversAcrossRestart()
    {
        await using var mockA = new LoopbackMockDispatcharrServer(SyntheticAdminApiKey);
        await using var mockB = new LoopbackMockDispatcharrServer(SyntheticAdminApiKey);
        await mockA.StartAsync();
        await mockB.StartAsync();

        var backendsFile = WriteBackendsFile(
            ("main", "Backend A", mockA.BaseUrl, 1),
            ("secondary", "Backend B", mockB.BaseUrl, 2));
        var dataDir = Path.Combine(_tempDir, $"data-db-commit-fail-{Guid.NewGuid():N}");

        int mainUserId;
        int secondaryUserId;

        await using (var gateway1 = await StartLoopbackGatewayAsync(backendsFile, "db-commit-fail.key", dataDir))
        {
            using var http = new HttpClient();
            var store1 = gateway1.App.Services.GetRequiredService<IGatewayStore>();

            using (var enableA = await SendAdminPutAsync(http, gateway1.AdminPort, "42", new { username = "alice", enabled = true, backendId = "main", streamLimit = 2 }))
            {
                Assert.Equal(HttpStatusCode.OK, enableA.StatusCode);
            }

            mainUserId = mockA.GetUserIdByUsername("grainwave_42")!.Value;

            // Force SQLite UpsertEnabledUserAsync to fail when committing switch to secondary,
            // AND fail secondary rollback so secondary stays live and must remain durably tracked.
            var dbPath = Path.Combine(dataDir, "grainwave.db");
            await using (var conn = new SqliteConnection($"Data Source={dbPath}"))
            {
                await conn.OpenAsync();
                await conn.ExecuteAsync(
                    """
                    CREATE TRIGGER fail_switch_commit
                    BEFORE UPDATE ON users
                    WHEN NEW.enabled = 1 AND NEW.backend_id = 'secondary'
                    BEGIN
                        SELECT RAISE(ABORT, 'simulated switch commit db failure');
                    END;
                    """);
            }

            mockB.FailNextRevokeCalls = 1;
            mockB.FailNextPatchCalls = 1;

            using (var failedSwitch = await SendAdminPutAsync(http, gateway1.AdminPort, "42", new { username = "alice", enabled = true, backendId = "secondary", streamLimit = 3 }))
            {
                Assert.Equal(HttpStatusCode.InternalServerError, failedSwitch.StatusCode);
            }

            secondaryUserId = mockB.GetUserIdByUsername("grainwave_42")!.Value;
            Assert.Null(mockA.GetApiKey(mainUserId));
            Assert.False(mockA.HasActiveXcPassword(mainUserId));
            Assert.NotNull(mockB.GetApiKey(secondaryUserId));
            Assert.True(mockB.HasActiveXcPassword(secondaryUserId));

            // Local authorization MUST fail closed immediately (cannot stay enabled on dead main).
            using (var meAfterFail = await SendPublicMeAsync(http, gateway1.PublicPort, AliceToken))
            {
                Assert.Equal(HttpStatusCode.Forbidden, meAfterFail.StatusCode);
            }

            var persisted1 = await store1.FindUserAsync("42");
            Assert.NotNull(persisted1);
            Assert.False(persisted1.Enabled);
            Assert.False(persisted1.HasCredentials);
            Assert.Equal(1, persisted1.RevocationEpoch);

            var pending1 = await store1.ListPendingBackendRevocationsAsync("42");
            var tracked = Assert.Single(pending1);
            Assert.Equal("secondary", tracked.BackendId);
            Assert.Equal(secondaryUserId, tracked.DispatcharrUserId);

            // Clear the simulated DB fault before restart.
            await using (var conn = new SqliteConnection($"Data Source={dbPath}"))
            {
                await conn.OpenAsync();
                await conn.ExecuteAsync("DROP TRIGGER fail_switch_commit;");
            }
        }

        // Restart gateway against same DB and recover by completing switch to secondary.
        await using (var gateway2 = await StartLoopbackGatewayAsync(backendsFile, "db-commit-fail.key", dataDir))
        {
            using var http = new HttpClient();
            var store2 = gateway2.App.Services.GetRequiredService<IGatewayStore>();

            using (var meBeforeRetry = await SendPublicMeAsync(http, gateway2.PublicPort, AliceToken))
            {
                Assert.Equal(HttpStatusCode.Forbidden, meBeforeRetry.StatusCode);
            }

            using (var retrySwitch = await SendAdminPutAsync(http, gateway2.AdminPort, "42", new { username = "alice", enabled = true, backendId = "secondary", streamLimit = 3 }))
            {
                Assert.Equal(HttpStatusCode.OK, retrySwitch.StatusCode);
            }

            Assert.Null(mockA.GetApiKey(mainUserId));
            Assert.False(mockA.HasActiveXcPassword(mainUserId));
            Assert.NotNull(mockB.GetApiKey(secondaryUserId));
            Assert.True(mockB.HasActiveXcPassword(secondaryUserId));
            Assert.Empty(await store2.ListPendingBackendRevocationsAsync("42"));

            using (var meAfterRetry = await SendPublicMeAsync(http, gateway2.PublicPort, AliceToken))
            {
                Assert.Equal(HttpStatusCode.OK, meAfterRetry.StatusCode);
            }
        }
    }

    [Fact]
    public async Task RealLoopback_SwitchCommitCancelledAfterOldRevoked_FailsClosedLocallyTracksTargetAndRecoversAcrossRestart()
    {
        await using var mockA = new LoopbackMockDispatcharrServer(SyntheticAdminApiKey);
        await using var mockB = new LoopbackMockDispatcharrServer(SyntheticAdminApiKey);
        await mockA.StartAsync();
        await mockB.StartAsync();

        var backendsFile = WriteBackendsFile(
            ("main", "Backend A", mockA.BaseUrl, 1),
            ("secondary", "Backend B", mockB.BaseUrl, 2));
        var dataDir = Path.Combine(_tempDir, $"data-cancel-commit-{Guid.NewGuid():N}");

        using var abortCts = new CancellationTokenSource();
        var cancelNextUpsert = false;
        int mainUserId;
        int secondaryUserId;

        await using (var gateway1 = await StartLoopbackGatewayAsync(
                         backendsFile,
                         "cancel-commit.key",
                         dataDir,
                         wrapStore: inner => new CancelOnUpsertStoreDecorator(
                             inner,
                             () =>
                             {
                                 if (!cancelNextUpsert)
                                 {
                                     return false;
                                 }

                                 cancelNextUpsert = false;
                                 abortCts.Cancel();
                                 return true;
                             })))
        {
            using var http = new HttpClient();
            var store1 = gateway1.App.Services.GetRequiredService<IGatewayStore>();

            using (var enableA = await SendAdminPutAsync(http, gateway1.AdminPort, "42", new { username = "alice", enabled = true, backendId = "main", streamLimit = 2 }))
            {
                Assert.Equal(HttpStatusCode.OK, enableA.StatusCode);
            }

            mainUserId = mockA.GetUserIdByUsername("grainwave_42")!.Value;

            // Cancel the HTTP request right when UpsertEnabledUserAsync is called after main is revoked,
            // and fail secondary rollback so secondary stays live and must remain durably tracked.
            cancelNextUpsert = true;
            mockB.FailNextRevokeCalls = 1;
            mockB.FailNextPatchCalls = 1;

            await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
                SendAdminPutAsync(
                    http,
                    gateway1.AdminPort,
                    "42",
                    new { username = "alice", enabled = true, backendId = "secondary", streamLimit = 3 },
                    abortCts.Token));

            // Client-side HttpClient cancellation returns before Kestrel finishes propagating RequestAborted
            // and persisting the fail-closed rollback state.
            var deadline = DateTimeOffset.UtcNow.AddSeconds(5);
            while (DateTimeOffset.UtcNow < deadline)
            {
                var current = await store1.FindUserAsync("42");
                if (current is { Enabled: false })
                {
                    break;
                }

                await Task.Delay(20);
            }

            secondaryUserId = mockB.GetUserIdByUsername("grainwave_42")!.Value;
            Assert.Null(mockA.GetApiKey(mainUserId));
            Assert.False(mockA.HasActiveXcPassword(mainUserId));
            Assert.NotNull(mockB.GetApiKey(secondaryUserId));
            Assert.True(mockB.HasActiveXcPassword(secondaryUserId));

            using (var meAfterCancel = await SendPublicMeAsync(http, gateway1.PublicPort, AliceToken))
            {
                Assert.Equal(HttpStatusCode.Forbidden, meAfterCancel.StatusCode);
            }

            var persisted1 = await store1.FindUserAsync("42");
            Assert.NotNull(persisted1);
            Assert.False(persisted1.Enabled);
            Assert.False(persisted1.HasCredentials);
            Assert.Equal(1, persisted1.RevocationEpoch);

            var pending1 = await store1.ListPendingBackendRevocationsAsync("42");
            var tracked = Assert.Single(pending1);
            Assert.Equal("secondary", tracked.BackendId);
            Assert.Equal(secondaryUserId, tracked.DispatcharrUserId);
        }

        // Restart gateway and disable user -> revokes secondary cleanly without orphaning either backend.
        await using (var gateway2 = await StartLoopbackGatewayAsync(backendsFile, "cancel-commit.key", dataDir))
        {
            using var http = new HttpClient();
            var store2 = gateway2.App.Services.GetRequiredService<IGatewayStore>();

            using (var disable = await SendAdminPutAsync(http, gateway2.AdminPort, "42", new { username = "alice", enabled = false }))
            {
                Assert.Equal(HttpStatusCode.OK, disable.StatusCode);
            }

            Assert.Null(mockA.GetApiKey(mainUserId));
            Assert.False(mockA.HasActiveXcPassword(mainUserId));
            Assert.Null(mockB.GetApiKey(secondaryUserId));
            Assert.False(mockB.HasActiveXcPassword(secondaryUserId));
            Assert.Empty(await store2.ListPendingBackendRevocationsAsync("42"));
        }
    }

    [Fact]
    public async Task RealLoopback_SwitchCommitDbFailureAfterOldRevoked_WhenTargetRollbackSucceeds_FailsClosedAndRecovers()
    {
        await using var mockA = new LoopbackMockDispatcharrServer(SyntheticAdminApiKey);
        await using var mockB = new LoopbackMockDispatcharrServer(SyntheticAdminApiKey);
        await mockA.StartAsync();
        await mockB.StartAsync();

        var backendsFile = WriteBackendsFile(
            ("main", "Backend A", mockA.BaseUrl, 1),
            ("secondary", "Backend B", mockB.BaseUrl, 2));
        var dataDir = Path.Combine(_tempDir, $"data-db-rollback-ok-{Guid.NewGuid():N}");

        await using (var gateway1 = await StartLoopbackGatewayAsync(backendsFile, "db-rollback-ok.key", dataDir))
        {
            using var http = new HttpClient();
            var store1 = gateway1.App.Services.GetRequiredService<IGatewayStore>();

            using (var enableA = await SendAdminPutAsync(http, gateway1.AdminPort, "42", new { username = "alice", enabled = true, backendId = "main", streamLimit = 2 }))
            {
                Assert.Equal(HttpStatusCode.OK, enableA.StatusCode);
            }

            var dbPath = Path.Combine(dataDir, "grainwave.db");
            await using (var conn = new SqliteConnection($"Data Source={dbPath}"))
            {
                await conn.OpenAsync();
                await conn.ExecuteAsync(
                    """
                    CREATE TRIGGER fail_switch_commit_ok_rb
                    BEFORE UPDATE ON users
                    WHEN NEW.enabled = 1 AND NEW.backend_id = 'secondary'
                    BEGIN
                        SELECT RAISE(ABORT, 'simulated switch commit db failure');
                    END;
                    """);
            }

            using (var failedSwitch = await SendAdminPutAsync(http, gateway1.AdminPort, "42", new { username = "alice", enabled = true, backendId = "secondary", streamLimit = 3 }))
            {
                Assert.Equal(HttpStatusCode.InternalServerError, failedSwitch.StatusCode);
            }

            var mainUserId = mockA.GetUserIdByUsername("grainwave_42")!.Value;
            var secondaryUserId = mockB.GetUserIdByUsername("grainwave_42")!.Value;

            Assert.Null(mockA.GetApiKey(mainUserId));
            Assert.False(mockA.HasActiveXcPassword(mainUserId));
            Assert.Null(mockB.GetApiKey(secondaryUserId));
            Assert.False(mockB.HasActiveXcPassword(secondaryUserId));
            Assert.Empty(await store1.ListPendingBackendRevocationsAsync("42"));

            var persisted = await store1.FindUserAsync("42");
            Assert.NotNull(persisted);
            Assert.False(persisted.Enabled);
            Assert.False(persisted.HasCredentials);
            Assert.Equal(1, persisted.RevocationEpoch);

            using (var meAfterFail = await SendPublicMeAsync(http, gateway1.PublicPort, AliceToken))
            {
                Assert.Equal(HttpStatusCode.Forbidden, meAfterFail.StatusCode);
            }

            await using (var conn = new SqliteConnection($"Data Source={dbPath}"))
            {
                await conn.OpenAsync();
                await conn.ExecuteAsync("DROP TRIGGER fail_switch_commit_ok_rb;");
            }

            using (var retrySwitch = await SendAdminPutAsync(http, gateway1.AdminPort, "42", new { username = "alice", enabled = true, backendId = "secondary", streamLimit = 3 }))
            {
                Assert.Equal(HttpStatusCode.OK, retrySwitch.StatusCode);
            }

            Assert.NotNull(mockB.GetApiKey(secondaryUserId));
            Assert.True(mockB.HasActiveXcPassword(secondaryUserId));
            using (var meAfterRetry = await SendPublicMeAsync(http, gateway1.PublicPort, AliceToken))
            {
                Assert.Equal(HttpStatusCode.OK, meAfterRetry.StatusCode);
            }
        }
    }

    [Fact]
    public async Task RealLoopback_SwitchCancelledDuringOldRevoke_FailsClosedLocallyTracksBothAndRecovers()
    {
        var patchStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releasePatch = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var gatePatch = false;

        await using var mockA = new LoopbackMockDispatcharrServer(SyntheticAdminApiKey)
        {
            OnBeforePatchUserAsync = async ctx =>
            {
                if (!gatePatch)
                {
                    return;
                }

                patchStarted.TrySetResult();
                try
                {
                    await releasePatch.Task.WaitAsync(ctx.RequestAborted);
                }
                catch (OperationCanceledException)
                {
                }
            },
        };
        await using var mockB = new LoopbackMockDispatcharrServer(SyntheticAdminApiKey);
        await mockA.StartAsync();
        await mockB.StartAsync();

        var backendsFile = WriteBackendsFile(
            ("main", "Backend A", mockA.BaseUrl, 1),
            ("secondary", "Backend B", mockB.BaseUrl, 2));
        var dataDir = Path.Combine(_tempDir, $"data-cancel-revoke-{Guid.NewGuid():N}");

        int mainUserId;
        int secondaryUserId;

        await using (var gateway1 = await StartLoopbackGatewayAsync(backendsFile, "cancel-revoke.key", dataDir))
        {
            using var http = new HttpClient();
            var store1 = gateway1.App.Services.GetRequiredService<IGatewayStore>();

            using (var enableA = await SendAdminPutAsync(http, gateway1.AdminPort, "42", new { username = "alice", enabled = true, backendId = "main", streamLimit = 2 }))
            {
                Assert.Equal(HttpStatusCode.OK, enableA.StatusCode);
            }

            mainUserId = mockA.GetUserIdByUsername("grainwave_42")!.Value;

            // Abort during old-backend PATCH (after old API key was revoked and secondary was provisioned),
            // and fail secondary rollback so both remain durably tracked.
            gatePatch = true;
            mockB.FailNextRevokeCalls = 1;
            mockB.FailNextPatchCalls = 1;
            using var abortCts = new CancellationTokenSource();

            var switchTask = SendAdminPutAsync(
                http,
                gateway1.AdminPort,
                "42",
                new { username = "alice", enabled = true, backendId = "secondary", streamLimit = 3 },
                abortCts.Token);

            await patchStarted.Task;
            abortCts.Cancel();
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => switchTask);
            releasePatch.TrySetResult();

            secondaryUserId = mockB.GetUserIdByUsername("grainwave_42")!.Value;
            Assert.Null(mockA.GetApiKey(mainUserId));
            Assert.NotNull(mockB.GetApiKey(secondaryUserId));

            using (var meAfterAbort = await SendPublicMeAsync(http, gateway1.PublicPort, AliceToken))
            {
                Assert.Equal(HttpStatusCode.Forbidden, meAfterAbort.StatusCode);
            }

            var persisted1 = await store1.FindUserAsync("42");
            Assert.NotNull(persisted1);
            Assert.False(persisted1.Enabled);
            Assert.Equal(1, persisted1.RevocationEpoch);

            var pending1 = await store1.ListPendingBackendRevocationsAsync("42");
            Assert.Equal(["main", "secondary"], pending1.Select(p => p.BackendId).OrderBy(x => x).ToArray());
        }

        await using (var gateway2 = await StartLoopbackGatewayAsync(backendsFile, "cancel-revoke.key", dataDir))
        {
            using var http = new HttpClient();
            var store2 = gateway2.App.Services.GetRequiredService<IGatewayStore>();

            using (var disable = await SendAdminPutAsync(http, gateway2.AdminPort, "42", new { username = "alice", enabled = false }))
            {
                Assert.Equal(HttpStatusCode.OK, disable.StatusCode);
            }

            Assert.Null(mockA.GetApiKey(mainUserId));
            Assert.False(mockA.HasActiveXcPassword(mainUserId));
            Assert.Null(mockB.GetApiKey(secondaryUserId));
            Assert.False(mockB.HasActiveXcPassword(secondaryUserId));
            Assert.Empty(await store2.ListPendingBackendRevocationsAsync("42"));
        }
    }

    [Fact]
    public async Task RealLoopback_P4_SwitchBlockedAllUserUpdatesAfterOldRevoked_FailsClosedAcrossRestartAndRecovers()
    {
        await using var mockA = new LoopbackMockDispatcharrServer(SyntheticAdminApiKey);
        await using var mockB = new LoopbackMockDispatcharrServer(SyntheticAdminApiKey);
        await mockA.StartAsync();
        await mockB.StartAsync();

        var backendsFile = WriteBackendsFile(
            ("main", "Backend A", mockA.BaseUrl, 1),
            ("secondary", "Backend B", mockB.BaseUrl, 2));
        var dataDir = Path.Combine(_tempDir, $"data-p4-{Guid.NewGuid():N}");

        int mainUserId;
        int secondaryUserId;

        await using (var gateway1 = await StartLoopbackGatewayAsync(backendsFile, "p4.key", dataDir))
        {
            using var http = new HttpClient();

            using (var enableA = await SendAdminPutAsync(http, gateway1.AdminPort, "42", new { username = "alice", enabled = true, backendId = "main", streamLimit = 2 }))
            {
                Assert.Equal(HttpStatusCode.OK, enableA.StatusCode);
            }

            using (var meInitial = await SendPublicMeAsync(http, gateway1.PublicPort, AliceToken))
            {
                Assert.Equal(HttpStatusCode.OK, meInitial.StatusCode);
            }

            mainUserId = mockA.GetUserIdByUsername("grainwave_42")!.Value;

            // Block ALL updates to users table (so both UpsertEnabledUserAsync and TryFailClosedLocallyAsync fail),
            // and fail target rollback so secondary remains live remotely.
            var dbPath = Path.Combine(dataDir, "grainwave.db");
            await using (var conn = new SqliteConnection($"Data Source={dbPath}"))
            {
                await conn.OpenAsync();
                await conn.ExecuteAsync(
                    """
                    CREATE TRIGGER block_all_user_updates
                    BEFORE UPDATE ON users
                    BEGIN
                        SELECT RAISE(ABORT, 'simulated all user updates blocked');
                    END;
                    """);
            }

            mockB.FailNextRevokeCalls = 1;
            mockB.FailNextPatchCalls = 1;

            using (var failedSwitch = await SendAdminPutAsync(http, gateway1.AdminPort, "42", new { username = "alice", enabled = true, backendId = "secondary", streamLimit = 3 }))
            {
                Assert.Equal(HttpStatusCode.InternalServerError, failedSwitch.StatusCode);
            }

            secondaryUserId = mockB.GetUserIdByUsername("grainwave_42")!.Value;
            Assert.Null(mockA.GetApiKey(mainUserId));
            Assert.False(mockA.HasActiveXcPassword(mainUserId));
            Assert.NotNull(mockB.GetApiKey(secondaryUserId));
            Assert.True(mockB.HasActiveXcPassword(secondaryUserId));

            // P4: /me MUST fail closed (403) despite users.enabled still being 1.
            using (var meAfterFail = await SendPublicMeAsync(http, gateway1.PublicPort, AliceToken))
            {
                Assert.Equal(HttpStatusCode.Forbidden, meAfterFail.StatusCode);
            }
        }

        // Restart gateway with trigger STILL present -> durable intent still protects /me across restart.
        await using (var gateway2 = await StartLoopbackGatewayAsync(backendsFile, "p4.key", dataDir))
        {
            using var http = new HttpClient();

            using (var meAfterRestart = await SendPublicMeAsync(http, gateway2.PublicPort, AliceToken))
            {
                Assert.Equal(HttpStatusCode.Forbidden, meAfterRestart.StatusCode);
            }

            // Clear DB write block and recover by completing switch to secondary.
            var dbPath = Path.Combine(dataDir, "grainwave.db");
            await using (var conn = new SqliteConnection($"Data Source={dbPath}"))
            {
                await conn.OpenAsync();
                await conn.ExecuteAsync("DROP TRIGGER block_all_user_updates;");
            }

            using (var retrySwitch = await SendAdminPutAsync(http, gateway2.AdminPort, "42", new { username = "alice", enabled = true, backendId = "secondary", streamLimit = 3 }))
            {
                Assert.Equal(HttpStatusCode.OK, retrySwitch.StatusCode);
            }

            var store2 = gateway2.App.Services.GetRequiredService<IGatewayStore>();
            Assert.Empty(await store2.ListPendingBackendRevocationsAsync("42"));
            Assert.Null(mockA.GetApiKey(mainUserId));
            Assert.False(mockA.HasActiveXcPassword(mainUserId));
            Assert.NotNull(mockB.GetApiKey(secondaryUserId));
            Assert.True(mockB.HasActiveXcPassword(secondaryUserId));

            using (var meAfterRecovery = await SendPublicMeAsync(http, gateway2.PublicPort, AliceToken))
            {
                Assert.Equal(HttpStatusCode.OK, meAfterRecovery.StatusCode);
            }
        }
    }

    [Fact]
    public async Task RealLoopback_P4_SwitchBlockedAllUserUpdatesWhenTargetRollbackSucceeds_StillFailsClosedAndRecovers()
    {
        await using var mockA = new LoopbackMockDispatcharrServer(SyntheticAdminApiKey);
        await using var mockB = new LoopbackMockDispatcharrServer(SyntheticAdminApiKey);
        await mockA.StartAsync();
        await mockB.StartAsync();

        var backendsFile = WriteBackendsFile(
            ("main", "Backend A", mockA.BaseUrl, 1),
            ("secondary", "Backend B", mockB.BaseUrl, 2));
        var dataDir = Path.Combine(_tempDir, $"data-p4-rbok-{Guid.NewGuid():N}");

        await using (var gateway1 = await StartLoopbackGatewayAsync(backendsFile, "p4-rbok.key", dataDir))
        {
            using var http = new HttpClient();

            using (var enableA = await SendAdminPutAsync(http, gateway1.AdminPort, "42", new { username = "alice", enabled = true, backendId = "main", streamLimit = 2 }))
            {
                Assert.Equal(HttpStatusCode.OK, enableA.StatusCode);
            }

            var dbPath = Path.Combine(dataDir, "grainwave.db");
            await using (var conn = new SqliteConnection($"Data Source={dbPath}"))
            {
                await conn.OpenAsync();
                await conn.ExecuteAsync(
                    """
                    CREATE TRIGGER block_all_user_updates_rbok
                    BEFORE UPDATE ON users
                    BEGIN
                        SELECT RAISE(ABORT, 'simulated all user updates blocked');
                    END;
                    """);
            }

            // Target rollback on secondary SUCCEEDS, clearing secondary from pending_backend_revocations,
            // while main was already revoked and users update + fail-closed disable both fail.
            using (var failedSwitch = await SendAdminPutAsync(http, gateway1.AdminPort, "42", new { username = "alice", enabled = true, backendId = "secondary", streamLimit = 3 }))
            {
                Assert.Equal(HttpStatusCode.InternalServerError, failedSwitch.StatusCode);
            }

            var mainUserId = mockA.GetUserIdByUsername("grainwave_42")!.Value;
            var secondaryUserId = mockB.GetUserIdByUsername("grainwave_42")!.Value;
            Assert.Null(mockA.GetApiKey(mainUserId));
            Assert.False(mockA.HasActiveXcPassword(mainUserId));
            Assert.Null(mockB.GetApiKey(secondaryUserId));
            Assert.False(mockB.HasActiveXcPassword(secondaryUserId));

            var store1 = gateway1.App.Services.GetRequiredService<IGatewayStore>();
            Assert.Empty(await store1.ListPendingBackendRevocationsAsync("42"));

            using (var meAfterFail = await SendPublicMeAsync(http, gateway1.PublicPort, AliceToken))
            {
                Assert.Equal(HttpStatusCode.Forbidden, meAfterFail.StatusCode);
            }

            await using (var conn = new SqliteConnection($"Data Source={dbPath}"))
            {
                await conn.OpenAsync();
                await conn.ExecuteAsync("DROP TRIGGER block_all_user_updates_rbok;");
            }
        }

        await using (var gateway2 = await StartLoopbackGatewayAsync(backendsFile, "p4-rbok.key", dataDir))
        {
            using var http = new HttpClient();

            using (var meBeforeRetry = await SendPublicMeAsync(http, gateway2.PublicPort, AliceToken))
            {
                Assert.Equal(HttpStatusCode.Forbidden, meBeforeRetry.StatusCode);
            }

            using (var retrySwitch = await SendAdminPutAsync(http, gateway2.AdminPort, "42", new { username = "alice", enabled = true, backendId = "secondary", streamLimit = 3 }))
            {
                Assert.Equal(HttpStatusCode.OK, retrySwitch.StatusCode);
            }

            using (var meAfterRetry = await SendPublicMeAsync(http, gateway2.PublicPort, AliceToken))
            {
                Assert.Equal(HttpStatusCode.OK, meAfterRetry.StatusCode);
            }
        }
    }

    [Fact]
    public async Task RealLoopback_P5_DisableWriteFailureAfterPartialRevoke_FailsClosedAcrossRestartAndRecovers()
    {
        await using var mockA = new LoopbackMockDispatcharrServer(SyntheticAdminApiKey);
        await using var mockB = new LoopbackMockDispatcharrServer(SyntheticAdminApiKey);
        await using var mockC = new LoopbackMockDispatcharrServer(SyntheticAdminApiKey);
        await mockA.StartAsync();
        await mockB.StartAsync();
        await mockC.StartAsync();

        var backendsFile = WriteBackendsFile(
            ("main", "Backend A", mockA.BaseUrl, 1),
            ("secondary", "Backend B", mockB.BaseUrl, 2),
            ("tertiary", "Backend C", mockC.BaseUrl, 3));
        var dataDir = Path.Combine(_tempDir, $"data-p5-{Guid.NewGuid():N}");

        await using (var gateway1 = await StartLoopbackGatewayAsync(backendsFile, "p5.key", dataDir))
        {
            using var http = new HttpClient();
            var store1 = gateway1.App.Services.GetRequiredService<IGatewayStore>();

            using (var enableA = await SendAdminPutAsync(http, gateway1.AdminPort, "42", new { username = "alice", enabled = true, backendId = "main", streamLimit = 2 }))
            {
                Assert.Equal(HttpStatusCode.OK, enableA.StatusCode);
            }

            // Seed a pre-existing pending revocation on tertiary that fails during switch revocation,
            // while main succeeds revocation (partial revoke across pending backends) AND users disable-write is blocked.
            await store1.RecordPendingBackendRevocationAsync("42", "tertiary", 503, "grainwave_42");
            mockC.SeedUserWithId(503, "grainwave_42", apiKey: "stale-c-key", xcPassword: "stale-c-xc");

            var dbPath = Path.Combine(dataDir, "grainwave.db");
            await using (var conn = new SqliteConnection($"Data Source={dbPath}"))
            {
                await conn.OpenAsync();
                await conn.ExecuteAsync(
                    """
                    CREATE TRIGGER block_disable_write
                    BEFORE UPDATE ON users
                    WHEN NEW.enabled = 0
                    BEGIN
                        SELECT RAISE(ABORT, 'simulated disable write failure');
                    END;
                    """);
            }

            mockC.FailNextRevokeCalls = 1;
            mockC.FailNextPatchCalls = 1;

            using (var failedSwitch = await SendAdminPutAsync(http, gateway1.AdminPort, "42", new { username = "alice", enabled = true, backendId = "secondary", streamLimit = 3 }))
            {
                Assert.Equal(HttpStatusCode.InternalServerError, failedSwitch.StatusCode);
            }

            var mainUserId = mockA.GetUserIdByUsername("grainwave_42")!.Value;
            var secondaryUserId = mockB.GetUserIdByUsername("grainwave_42")!.Value;
            Assert.Null(mockA.GetApiKey(mainUserId));
            Assert.False(mockA.HasActiveXcPassword(mainUserId));
            // Rollback on secondary still ran cleanly even though TryFailClosedLocallyAsync failed.
            Assert.Null(mockB.GetApiKey(secondaryUserId));
            Assert.False(mockB.HasActiveXcPassword(secondaryUserId));

            // P5: /me MUST fail closed (403) despite disable-write failure.
            using (var meAfterFail = await SendPublicMeAsync(http, gateway1.PublicPort, AliceToken))
            {
                Assert.Equal(HttpStatusCode.Forbidden, meAfterFail.StatusCode);
            }
        }

        // Restart gateway with trigger still active -> /me still fails closed 403.
        await using (var gateway2 = await StartLoopbackGatewayAsync(backendsFile, "p5.key", dataDir))
        {
            using var http = new HttpClient();

            using (var meAfterRestart = await SendPublicMeAsync(http, gateway2.PublicPort, AliceToken))
            {
                Assert.Equal(HttpStatusCode.Forbidden, meAfterRestart.StatusCode);
            }

            var dbPath = Path.Combine(dataDir, "grainwave.db");
            await using (var conn = new SqliteConnection($"Data Source={dbPath}"))
            {
                await conn.OpenAsync();
                await conn.ExecuteAsync("DROP TRIGGER block_disable_write;");
            }

            using (var disableRetry = await SendAdminPutAsync(http, gateway2.AdminPort, "42", new { username = "alice", enabled = false }))
            {
                Assert.Equal(HttpStatusCode.OK, disableRetry.StatusCode);
            }

            Assert.Null(mockC.GetApiKey(503));
            Assert.False(mockC.HasActiveXcPassword(503));
            var store2 = gateway2.App.Services.GetRequiredService<IGatewayStore>();
            Assert.Empty(await store2.ListPendingBackendRevocationsAsync("42"));

            using (var meAfterDisable = await SendPublicMeAsync(http, gateway2.PublicPort, AliceToken))
            {
                Assert.Equal(HttpStatusCode.Forbidden, meAfterDisable.StatusCode);
            }
        }
    }

    [Fact]
    public async Task RealLoopback_P5_PartialRevokeOnSingleOldBackend_FailsClosedOnMeAndRecovers()
    {
        await using var mockA = new LoopbackMockDispatcharrServer(SyntheticAdminApiKey);
        await using var mockB = new LoopbackMockDispatcharrServer(SyntheticAdminApiKey);
        await mockA.StartAsync();
        await mockB.StartAsync();

        var backendsFile = WriteBackendsFile(
            ("main", "Backend A", mockA.BaseUrl, 1),
            ("secondary", "Backend B", mockB.BaseUrl, 2));
        var dataDir = Path.Combine(_tempDir, $"data-p5-single-{Guid.NewGuid():N}");

        await using (var gateway1 = await StartLoopbackGatewayAsync(backendsFile, "p5-single.key", dataDir))
        {
            using var http = new HttpClient();

            using (var enableA = await SendAdminPutAsync(http, gateway1.AdminPort, "42", new { username = "alice", enabled = true, backendId = "main", streamLimit = 2 }))
            {
                Assert.Equal(HttpStatusCode.OK, enableA.StatusCode);
            }

            // RevokeApiKey on main succeeds (partial revoke!), PATCH xc_password=null fails 503.
            mockA.FailNextPatchCalls = 1;
            using (var failedSwitch = await SendAdminPutAsync(http, gateway1.AdminPort, "42", new { username = "alice", enabled = true, backendId = "secondary", streamLimit = 3 }))
            {
                Assert.Equal(HttpStatusCode.ServiceUnavailable, failedSwitch.StatusCode);
            }

            var mainUserId = mockA.GetUserIdByUsername("grainwave_42")!.Value;
            Assert.Null(mockA.GetApiKey(mainUserId));
            Assert.True(mockA.HasActiveXcPassword(mainUserId));

            // /me MUST fail closed (403) while main is partially revoked / switch unresolved.
            using (var meAfterPartialRevoke = await SendPublicMeAsync(http, gateway1.PublicPort, AliceToken))
            {
                Assert.Equal(HttpStatusCode.Forbidden, meAfterPartialRevoke.StatusCode);
            }
        }

        await using (var gateway2 = await StartLoopbackGatewayAsync(backendsFile, "p5-single.key", dataDir))
        {
            using var http = new HttpClient();

            using (var meAfterRestart = await SendPublicMeAsync(http, gateway2.PublicPort, AliceToken))
            {
                Assert.Equal(HttpStatusCode.Forbidden, meAfterRestart.StatusCode);
            }

            using (var retrySwitch = await SendAdminPutAsync(http, gateway2.AdminPort, "42", new { username = "alice", enabled = true, backendId = "secondary", streamLimit = 3 }))
            {
                Assert.Equal(HttpStatusCode.OK, retrySwitch.StatusCode);
            }

            using (var meAfterRetry = await SendPublicMeAsync(http, gateway2.PublicPort, AliceToken))
            {
                Assert.Equal(HttpStatusCode.OK, meAfterRetry.StatusCode);
            }
        }
    }

    [Fact]
    public async Task RealLoopback_SwitchPendingListReadFailure_StillAttemptsTargetRollbackAndFailsClosed()
    {
        await using var mockA = new LoopbackMockDispatcharrServer(SyntheticAdminApiKey);
        await using var mockB = new LoopbackMockDispatcharrServer(SyntheticAdminApiKey);
        await mockA.StartAsync();
        await mockB.StartAsync();

        var backendsFile = WriteBackendsFile(
            ("main", "Backend A", mockA.BaseUrl, 1),
            ("secondary", "Backend B", mockB.BaseUrl, 2));
        var dataDir = Path.Combine(_tempDir, $"data-pending-read-fail-{Guid.NewGuid():N}");

        var listCallCount = 0;
        var failOnListCallNumber = 0;

        await using (var gateway1 = await StartLoopbackGatewayAsync(
                         backendsFile,
                         "pending-read-fail.key",
                         dataDir,
                         wrapStore: inner => new FaultInjectingStoreDecorator(
                             inner,
                             onListPending: () =>
                             {
                                 var current = Interlocked.Increment(ref listCallCount);
                                 if (failOnListCallNumber > 0 && current == failOnListCallNumber)
                                 {
                                     throw new SqliteException("simulated pending list read failure", 1);
                                 }
                             })))
        {
            using var http = new HttpClient();

            using (var enableA = await SendAdminPutAsync(http, gateway1.AdminPort, "42", new { username = "alice", enabled = true, backendId = "main", streamLimit = 2 }))
            {
                Assert.Equal(HttpStatusCode.OK, enableA.StatusCode);
            }

            // Case 1: ListPendingBackendRevocationsAsync fails AFTER switchRevokeFailure (the post-failure check before rollback).
            // Call 1 = pre-call check, Call 2 = inside RevokePendingBackendsAsync, Call 3 = post-switchRevokeFailure check.
            listCallCount = 0;
            failOnListCallNumber = 3;
            mockA.FailNextRevokeCalls = 1;

            using (var failPostCheck = await SendAdminPutAsync(http, gateway1.AdminPort, "42", new { username = "alice", enabled = true, backendId = "secondary", streamLimit = 3 }))
            {
                Assert.Equal(HttpStatusCode.InternalServerError, failPostCheck.StatusCode);
            }

            var secondaryUserId = mockB.GetUserIdByUsername("grainwave_42")!.Value;
            // Rollback of secondary MUST STILL have been attempted and succeeded!
            Assert.Null(mockB.GetApiKey(secondaryUserId));
            Assert.False(mockB.HasActiveXcPassword(secondaryUserId));

            using (var meAfterCase1 = await SendPublicMeAsync(http, gateway1.PublicPort, AliceToken))
            {
                Assert.Equal(HttpStatusCode.Forbidden, meAfterCase1.StatusCode);
            }

            // Recover cleanly, re-enable main, then test Case 2: ListPendingBackendRevocationsAsync fails inside RevokePendingBackendsAsync.
            failOnListCallNumber = 0;
            using (var recoverMain = await SendAdminPutAsync(http, gateway1.AdminPort, "42", new { username = "alice", enabled = true, backendId = "main", streamLimit = 2 }))
            {
                Assert.Equal(HttpStatusCode.OK, recoverMain.StatusCode);
            }

            listCallCount = 0;
            failOnListCallNumber = 2;
            using (var failInRevoke = await SendAdminPutAsync(http, gateway1.AdminPort, "42", new { username = "alice", enabled = true, backendId = "secondary", streamLimit = 3 }))
            {
                Assert.Equal(HttpStatusCode.InternalServerError, failInRevoke.StatusCode);
            }

            Assert.Null(mockB.GetApiKey(secondaryUserId));
            Assert.False(mockB.HasActiveXcPassword(secondaryUserId));

            using (var meAfterCase2 = await SendPublicMeAsync(http, gateway1.PublicPort, AliceToken))
            {
                Assert.Equal(HttpStatusCode.Forbidden, meAfterCase2.StatusCode);
            }

            failOnListCallNumber = 0;
            using (var finalSwitch = await SendAdminPutAsync(http, gateway1.AdminPort, "42", new { username = "alice", enabled = true, backendId = "secondary", streamLimit = 3 }))
            {
                Assert.Equal(HttpStatusCode.OK, finalSwitch.StatusCode);
            }

            using (var meRecovered = await SendPublicMeAsync(http, gateway1.PublicPort, AliceToken))
            {
                Assert.Equal(HttpStatusCode.OK, meRecovered.StatusCode);
            }
        }
    }

    [Fact]
    public async Task RealLoopback_MeReadFailureFailsClosedAndOfflineSwitchPreservesEnabledMain()
    {
        await using var mockA = new LoopbackMockDispatcharrServer(SyntheticAdminApiKey);
        await mockA.StartAsync();
        var deadPort = AllocateFreeLoopbackPort();

        var backendsFile = WriteBackendsFile(
            ("main", "Backend A", mockA.BaseUrl, 1),
            ("offline", "Offline Backend", $"http://127.0.0.1:{deadPort}", 2));
        var dataDir = Path.Combine(_tempDir, $"data-read-fail-{Guid.NewGuid():N}");

        var failFind = false;
        await using var gateway = await StartLoopbackGatewayAsync(
            backendsFile,
            "read-fail.key",
            dataDir,
            wrapStore: inner => new FaultInjectingStoreDecorator(
                inner,
                onFind: () =>
                {
                    if (failFind)
                    {
                        throw new SqliteException("simulated auth store read failure", 1);
                    }
                }));

        using var http = new HttpClient();
        var store = gateway.App.Services.GetRequiredService<IGatewayStore>();

        using (var enableA = await SendAdminPutAsync(http, gateway.AdminPort, "42", new { username = "alice", enabled = true, backendId = "main", streamLimit = 2 }))
        {
            Assert.Equal(HttpStatusCode.OK, enableA.StatusCode);
        }

        // Attempt switching to an offline backend (RemoteWriteAttempted == false):
        // newly recorded pre-call pending_auth_revocations is cleared cleanly so main stays usable.
        using (var switchOffline = await SendAdminPutAsync(http, gateway.AdminPort, "42", new { username = "alice", enabled = true, backendId = "offline", streamLimit = 2 }))
        {
            Assert.Equal(HttpStatusCode.ServiceUnavailable, switchOffline.StatusCode);
        }

        Assert.False(await store.HasPendingAuthRevocationAsync("42"));
        using (var meStillOk = await SendPublicMeAsync(http, gateway.PublicPort, AliceToken))
        {
            Assert.Equal(HttpStatusCode.OK, meStillOk.StatusCode);
        }

        // Read error in FindAsync must fail closed (500, never 200).
        failFind = true;
        using (var meOnReadError = await SendPublicMeAsync(http, gateway.PublicPort, AliceToken))
        {
            Assert.Equal(HttpStatusCode.InternalServerError, meOnReadError.StatusCode);
        }
        failFind = false;

        // Dropping pending_auth_revocations table (SQLite read failure) also fails /me closed (500, never 200).
        var dbPath = Path.Combine(dataDir, "grainwave.db");
        await using (var conn = new SqliteConnection($"Data Source={dbPath}"))
        {
            await conn.OpenAsync();
            await conn.ExecuteAsync("DROP TABLE pending_auth_revocations;");
        }

        using (var meOnSqlReadError = await SendPublicMeAsync(http, gateway.PublicPort, AliceToken))
        {
            Assert.Equal(HttpStatusCode.InternalServerError, meOnSqlReadError.StatusCode);
        }
    }

    private string WriteBackendsFile(params (string Id, string Name, string BaseUrl, int ProfileId)[] backends)
    {
        var path = Path.Combine(_tempDir, $"backends-{Guid.NewGuid():N}.json");
        var entries = backends.Select(b => new
        {
            id = b.Id,
            name = b.Name,
            baseUrl = b.BaseUrl,
            adminApiKeyFile = _adminKeyFile,
            channelProfileId = b.ProfileId,
        });
        File.WriteAllText(path, JsonSerializer.Serialize(entries));
        return path;
    }

    private async Task<LoopbackGatewayHost> StartLoopbackGatewayAsync(
        string backendsFile,
        string keyFileName,
        string? dataDir = null,
        Action<HttpContext>? onAdminPutEntered = null,
        Func<IGatewayStore, IGatewayStore>? wrapStore = null)
    {
        var publicPort = AllocateFreeLoopbackPort();
        var adminPort = AllocateFreeLoopbackPort();
        while (adminPort == publicPort)
        {
            adminPort = AllocateFreeLoopbackPort();
        }

        var logSink = new ListLoggerProvider();
        var builder = WebApplication.CreateBuilder(new WebApplicationOptions
        {
            EnvironmentName = "Production",
        });
        builder.Configuration.AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["GRAINWAVE_SILO_BASE_URL"] = "http://127.0.0.1:8095",
            ["GRAINWAVE_PUBLIC_URLS"] = $"http://127.0.0.1:{publicPort}",
            ["GRAINWAVE_ADMIN_URLS"] = $"http://127.0.0.1:{adminPort}",
            ["GRAINWAVE_DATA_DIR"] = dataDir ?? Path.Combine(_tempDir, $"data-{Guid.NewGuid():N}"),
            ["GRAINWAVE_DATA_KEY_FILE"] = Path.Combine(_tempDir, keyFileName),
            ["GRAINWAVE_BACKENDS_FILE"] = backendsFile,
        });
        builder.Logging.ClearProviders();
        builder.Logging.AddProvider(logSink);

        builder.Services
            .AddOptions<GatewayOptions>()
            .Configure<IConfiguration>((options, configuration) => options.Load(configuration))
            .ValidateOnStart();
        builder.Services.AddSingleton<IValidateOptions<GatewayOptions>, GatewayOptionsValidator>();
        builder.Services.AddGatewayAuthentication();
        builder.Services.AddGatewayStorage();
        if (wrapStore is not null)
        {
            builder.Services.RemoveAll<IGatewayStore>();
            builder.Services.RemoveAll<IUserStore>();
            builder.Services.AddSingleton<SqliteStore>();
            builder.Services.AddSingleton<IGatewayStore>(sp => wrapStore(sp.GetRequiredService<SqliteStore>()));
            builder.Services.AddSingleton<IUserStore>(sp => sp.GetRequiredService<IGatewayStore>());
        }
        builder.Services.AddDispatcharrProvisioning();
        builder.Services.RemoveAll<ISiloAccountApi>();
        builder.Services.AddSingleton<ISiloAccountApi>(new SyntheticSiloAccountApi());

        builder.Services.AddSingleton<TokenRedactionEnricher>();
        builder.Services.Replace(ServiceDescriptor.Singleton<ILoggerFactory>(provider =>
            new TokenRedactingLoggerFactory(
                provider.GetServices<ILoggerProvider>(),
                provider.GetRequiredService<IOptionsMonitor<LoggerFilterOptions>>(),
                provider.GetRequiredService<TokenRedactionEnricher>())));

        builder.WebHost.ConfigureKestrel((context, kestrel) =>
        {
            var options = GatewayOptions.FromConfiguration(context.Configuration);
            KestrelListeners.Apply(kestrel, options);
        });

        var app = builder.Build();
        app.UseMiddleware<PublicPathBaseMiddleware>();
        app.UseRouting();
        app.UseMiddleware<FailedAuthRateLimitMiddleware>();
        app.UseAuthentication();
        app.UseAuthorization();
        if (onAdminPutEntered is not null)
        {
            app.Use((context, next) =>
            {
                if (HttpMethods.IsPut(context.Request.Method)
                    && context.Request.Path.StartsWithSegments("/admin/api/users", StringComparison.Ordinal))
                {
                    onAdminPutEntered(context);
                }

                return next();
            });
        }
        app.MapGatewayEndpoints();
        app.MapAdminEndpoints();

        await app.StartAsync();
        return new LoopbackGatewayHost(app, publicPort, adminPort, logSink);
    }

    private sealed class LoopbackGatewayHost(
        WebApplication app,
        int publicPort,
        int adminPort,
        ListLoggerProvider logSink) : IAsyncDisposable
    {
        public WebApplication App { get; } = app;
        public int PublicPort { get; } = publicPort;
        public int AdminPort { get; } = adminPort;
        public ListLoggerProvider LogSink { get; } = logSink;

        public async ValueTask DisposeAsync()
        {
            await App.StopAsync();
            await App.DisposeAsync();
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

    private static (DispatcharrProvisioner Provisioner, ListLogger<DispatcharrClient> LogSink) CreateProvisioner(
        FixtureStubHandler handler)
    {
        var clientLogger = new ListLogger<DispatcharrClient>();
        var provisionerLogger = new ListLogger<DispatcharrProvisioner>();
        var client = new DispatcharrClient(new HttpClient(handler), clientLogger);
        return (new DispatcharrProvisioner(client, provisionerLogger), clientLogger);
    }

    private static async Task<HttpResponseMessage> SendAdminPutAsync(
        HttpClient http,
        int adminPort,
        string siloUserId,
        object body,
        CancellationToken cancellationToken = default)
    {
        using var req = new HttpRequestMessage(HttpMethod.Put, $"http://127.0.0.1:{adminPort}/admin/api/users/{siloUserId}");
        req.Headers.Authorization = new("Bearer", AdminToken);
        req.Headers.TryAddWithoutValidation("X-Grainwave-Admin", "1");
        req.Content = JsonContent.Create(body);
        return await http.SendAsync(req, cancellationToken);
    }

    private static async Task<HttpResponseMessage> SendPublicMeAsync(
        HttpClient http,
        int publicPort,
        string token)
    {
        using var req = new HttpRequestMessage(HttpMethod.Get, $"http://127.0.0.1:{publicPort}/livetv/api/v1/me");
        req.Headers.Authorization = new("Bearer", token);
        return await http.SendAsync(req);
    }

    private static int AllocateFreeLoopbackPort()
    {
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        return ((IPEndPoint)listener.LocalEndpoint).Port;
    }

    private static string LoadFixture(string fileName)
    {
        var path = Path.Combine(AppContext.BaseDirectory, "Fixtures", "dispatcharr", fileName);
        return File.ReadAllText(path);
    }

    [GeneratedRegex("^[A-Za-z0-9._@-]{24}$")]
    private static partial Regex XcPasswordRegex();

    private sealed class SyntheticSiloAccountApi : ISiloAccountApi
    {
        public Task<SiloAccountResult> GetAccountAsync(string token, CancellationToken cancellationToken) =>
            Task.FromResult(token switch
            {
                AdminToken => SiloAccountResult.Valid(new SiloAccount("7", "root", "admin", null)),
                AliceToken => SiloAccountResult.Valid(new SiloAccount("42", "alice", "user", null)),
                _ => SiloAccountResult.Unauthorized(),
            });
    }

    private sealed record RecordedRequest(
        HttpMethod Method,
        string Path,
        string Query,
        string? ApiKeyHeader,
        string? AuthorizationHeader,
        string? Body);

    private sealed class FixtureStubHandler(int? streamChunkSize = null) : HttpMessageHandler
    {
        private readonly Queue<(HttpMethod Method, string Path, HttpStatusCode Status, byte[] Body, string ContentType)> _responses = new();

        public List<RecordedRequest> Requests { get; } = [];

        public void EnqueueJson(
            HttpMethod method,
            string path,
            string fixtureFileName,
            HttpStatusCode status = HttpStatusCode.OK,
            bool extractFirstArrayItem = false)
        {
            var json = LoadFixture(fixtureFileName);
            if (extractFirstArrayItem)
            {
                using var doc = JsonDocument.Parse(json);
                json = doc.RootElement[0].GetRawText();
            }

            _responses.Enqueue((method, path, status, Encoding.UTF8.GetBytes(json), "application/json"));
        }

        public void EnqueueRaw(
            HttpMethod method,
            string path,
            string body,
            HttpStatusCode status = HttpStatusCode.OK) =>
            _responses.Enqueue((method, path, status, Encoding.UTF8.GetBytes(body), "application/json"));

        public void EnqueueBytes(
            HttpMethod method,
            string path,
            byte[] bytes,
            string contentType,
            HttpStatusCode status = HttpStatusCode.OK) =>
            _responses.Enqueue((method, path, status, bytes, contentType));

        protected override async Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request,
            CancellationToken cancellationToken)
        {
            var body = request.Content is null
                ? null
                : await request.Content.ReadAsStringAsync(cancellationToken);

            var apiKey = request.Headers.TryGetValues("X-API-Key", out var apiKeyValues)
                ? apiKeyValues.FirstOrDefault()
                : null;
            var auth = request.Headers.Authorization?.ToString();

            var uri = request.RequestUri!;
            Requests.Add(new RecordedRequest(
                request.Method,
                uri.AbsolutePath,
                uri.Query,
                apiKey,
                auth,
                body));

            if (_responses.Count == 0)
            {
                throw new InvalidOperationException(
                    $"Unexpected HTTP request {request.Method} {uri.PathAndQuery}; no queued fixture response.");
            }

            var next = _responses.Dequeue();
            Assert.Equal(next.Method, request.Method);
            Assert.Equal(next.Path, uri.AbsolutePath);

            HttpContent responseContent = streamChunkSize.HasValue
                ? new StreamContent(new ChunkedReadStream(next.Body, streamChunkSize.Value))
                : new ByteArrayContent(next.Body);

            responseContent.Headers.ContentType = new(next.ContentType);

            return new HttpResponseMessage(next.Status)
            {
                RequestMessage = request,
                Content = responseContent,
            };
        }
    }

    private sealed class ChunkedReadStream(byte[] payload, int chunkSize) : Stream
    {
        private int _offset;

        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => payload.Length;
        public override long Position { get => _offset; set => throw new NotSupportedException(); }

        public override int Read(byte[] buffer, int offset, int count)
        {
            var remaining = payload.Length - _offset;
            if (remaining <= 0)
            {
                return 0;
            }

            var toCopy = Math.Min(Math.Min(count, chunkSize), remaining);
            Buffer.BlockCopy(payload, _offset, buffer, offset, toCopy);
            _offset += toCopy;
            return toCopy;
        }

        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            var remaining = payload.Length - _offset;
            if (remaining <= 0)
            {
                return ValueTask.FromResult(0);
            }

            var toCopy = Math.Min(Math.Min(buffer.Length, chunkSize), remaining);
            payload.AsSpan(_offset, toCopy).CopyTo(buffer.Span);
            _offset += toCopy;
            return ValueTask.FromResult(toCopy);
        }

        public override void Flush() { }
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }

    private sealed class ListLogger<T> : ILogger<T>
    {
        public List<string> Entries { get; } = [];

        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(
            LogLevel logLevel,
            EventId eventId,
            TState state,
            Exception? exception,
            Func<TState, Exception?, string> formatter)
        {
            Entries.Add(formatter(state, exception) + (exception is null ? string.Empty : " " + exception.Message));
        }
    }

    private sealed class ListLoggerProvider : ILoggerProvider, ILogger
    {
        public List<string> Entries { get; } = [];

        public ILogger CreateLogger(string categoryName) => this;
        public void Dispose() { }
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(
            LogLevel logLevel,
            EventId eventId,
            TState state,
            Exception? exception,
            Func<TState, Exception?, string> formatter)
        {
            lock (Entries)
            {
                Entries.Add(formatter(state, exception));
            }
        }
    }

    private sealed class LoopbackMockDispatcharrServer : IAsyncDisposable
    {
        private readonly string _expectedAdminKey;
        private readonly object _gate = new();
        private readonly Dictionary<int, MockUser> _usersById = new();
        private int _nextUserId = 500;
        private int _keySeq;
        private WebApplication? _app;

        public LoopbackMockDispatcharrServer(string expectedAdminKey)
        {
            _expectedAdminKey = expectedAdminKey;
            var port = AllocateFreeLoopbackPort();
            BaseUrl = $"http://127.0.0.1:{port}";
        }

        public string BaseUrl { get; }
        public int CreateUserCalls { get; private set; }
        public int GenerateKeyCalls { get; private set; }
        public int RevokeKeyCalls { get; private set; }
        public int FailNextRevokeCalls { get; set; }
        public int FailNextPatchCalls { get; set; }
        public int FailNextGenerateKeyCalls { get; set; }
        public int FailNextUsersGetCalls { get; set; }
        public int? UsersPageSize { get; set; }
        public string? RedirectUsersGetTo { get; set; }
        public Func<HttpContext, Task>? OnBeforeCreateUserAsync { get; set; }
        public Func<HttpContext, Task>? OnBeforeGenerateKeyAsync { get; set; }
        public Func<HttpContext, Task>? OnBeforePatchUserAsync { get; set; }

        public int SeedUser(string username, string? apiKey, string? xcPassword)
        {
            lock (_gate)
            {
                var id = ++_nextUserId;
                _usersById[id] = new MockUser(id, username, apiKey, 1, [1], 2, xcPassword, "none");
                return id;
            }
        }

        public void SeedUserWithId(
            int id,
            string username,
            string? apiKey,
            string? xcPassword,
            int userLevel = 1,
            bool isStaff = false,
            bool isSuperuser = false)
        {
            lock (_gate)
            {
                _usersById[id] = new MockUser(id, username, apiKey, userLevel, [1], 2, xcPassword, "none", isStaff, isSuperuser);
                if (id > _nextUserId)
                {
                    _nextUserId = id;
                }
            }
        }

        public void ReplaceUser(
            int id,
            string username,
            string? apiKey,
            string? xcPassword,
            int userLevel = 1,
            bool isStaff = false,
            bool isSuperuser = false)
        {
            lock (_gate)
            {
                _usersById[id] = new MockUser(id, username, apiKey, userLevel, [1], 2, xcPassword, "none", isStaff, isSuperuser);
            }
        }

        public int? GetUserIdByUsername(string username)
        {
            lock (_gate)
            {
                return _usersById.Values.FirstOrDefault(u => u.Username == username)?.Id;
            }
        }

        public bool HasActiveXcPassword(int userId)
        {
            lock (_gate)
            {
                return _usersById.TryGetValue(userId, out var user)
                       && !string.IsNullOrEmpty(user.XcPassword);
            }
        }

        public string? GetApiKey(int userId)
        {
            lock (_gate)
            {
                return _usersById.TryGetValue(userId, out var user) ? user.ApiKey : null;
            }
        }

        public async Task StartAsync()
        {
            var builder = WebApplication.CreateSlimBuilder();
            builder.Logging.ClearProviders();
            builder.WebHost.UseUrls(BaseUrl);

            _app = builder.Build();
            _app.Use(async (ctx, next) =>
            {
                if (!ctx.Request.Headers.TryGetValue("X-API-Key", out var key)
                    || !string.Equals(key.ToString(), _expectedAdminKey, StringComparison.Ordinal))
                {
                    ctx.Response.StatusCode = StatusCodes.Status401Unauthorized;
                    return;
                }

                await next();
            });

            _app.MapGet("/api/accounts/users/", (HttpRequest request) =>
            {
                if (!string.IsNullOrEmpty(RedirectUsersGetTo))
                {
                    return Results.Redirect(RedirectUsersGetTo);
                }

                lock (_gate)
                {
                    if (FailNextUsersGetCalls > 0)
                    {
                        FailNextUsersGetCalls--;
                        return Results.StatusCode(StatusCodes.Status503ServiceUnavailable);
                    }

                    var all = _usersById.Values.OrderBy(u => u.Id).Select(ToDto).ToList();
                    if (UsersPageSize is int pageSize and > 0)
                    {
                        var page = int.TryParse(request.Query["page"], out var parsedPage) && parsedPage >= 1
                            ? parsedPage
                            : 1;
                        var items = all.Skip((page - 1) * pageSize).Take(pageSize).ToList();
                        var hasNext = page * pageSize < all.Count;
                        var nextUrl = hasNext ? $"{BaseUrl}/api/accounts/users/?page={page + 1}" : null;
                        return Results.Ok(new { count = all.Count, next = nextUrl, previous = (string?)null, results = items });
                    }

                    return Results.Ok(all);
                }
            });

            _app.MapGet("/api/accounts/users/{id:int}/", (int id) =>
            {
                lock (_gate)
                {
                    return _usersById.TryGetValue(id, out var user)
                        ? Results.Ok(ToDto(user))
                        : Results.NotFound();
                }
            });

            _app.MapPost("/api/accounts/users/", async (HttpContext ctx) =>
            {
                if (OnBeforeCreateUserAsync is { } onBeforeCreate)
                {
                    await onBeforeCreate(ctx);
                }

                using var doc = await JsonDocument.ParseAsync(ctx.Request.Body);
                var root = doc.RootElement;
                var username = root.GetProperty("username").GetString()!;
                var userLevel = root.GetProperty("user_level").GetInt32();
                var streamLimit = root.GetProperty("stream_limit").GetInt32();
                var profiles = root.GetProperty("channel_profiles").EnumerateArray().Select(e => e.GetInt32()).ToList();
                var custom = root.GetProperty("custom_properties");
                var xcPassword = custom.GetProperty("xc_password").GetString();
                var dvrAccess = custom.GetProperty("dvr_access").GetString() ?? "none";

                lock (_gate)
                {
                    CreateUserCalls++;
                    var id = ++_nextUserId;
                    var user = new MockUser(id, username, null, userLevel, profiles, streamLimit, xcPassword, dvrAccess);
                    _usersById[id] = user;
                    return Results.Created($"/api/accounts/users/{id}/", ToDto(user));
                }
            });

            _app.MapPatch("/api/accounts/users/{id:int}/", async (int id, HttpContext ctx) =>
            {
                if (OnBeforePatchUserAsync is { } onBeforePatch)
                {
                    await onBeforePatch(ctx);
                }

                using var doc = await JsonDocument.ParseAsync(ctx.Request.Body);
                var root = doc.RootElement;

                lock (_gate)
                {
                    if (FailNextPatchCalls > 0)
                    {
                        FailNextPatchCalls--;
                        return Results.StatusCode(StatusCodes.Status503ServiceUnavailable);
                    }

                    if (!_usersById.TryGetValue(id, out var user))
                    {
                        return Results.NotFound();
                    }

                    if (root.TryGetProperty("user_level", out var ul))
                    {
                        user.UserLevel = ul.GetInt32();
                    }

                    if (root.TryGetProperty("stream_limit", out var sl))
                    {
                        user.StreamLimit = sl.GetInt32();
                    }

                    if (root.TryGetProperty("channel_profiles", out var cp))
                    {
                        user.ChannelProfiles = cp.EnumerateArray().Select(e => e.GetInt32()).ToList();
                    }

                    if (root.TryGetProperty("custom_properties", out var props))
                    {
                        if (props.TryGetProperty("xc_password", out var xc))
                        {
                            user.XcPassword = xc.ValueKind == JsonValueKind.Null ? null : xc.GetString();
                        }

                        if (props.TryGetProperty("dvr_access", out var dvr))
                        {
                            user.DvrAccess = dvr.ValueKind == JsonValueKind.Null ? null : dvr.GetString();
                        }
                    }

                    return Results.Ok(ToDto(user));
                }
            });

            _app.MapPost("/api/accounts/api-keys/generate/", async (HttpContext ctx) =>
            {
                using var doc = await JsonDocument.ParseAsync(ctx.Request.Body);
                var userId = doc.RootElement.GetProperty("user_id").GetInt32();

                if (OnBeforeGenerateKeyAsync is { } onBeforeGenerate)
                {
                    await onBeforeGenerate(ctx);
                }

                lock (_gate)
                {
                    if (FailNextGenerateKeyCalls > 0)
                    {
                        FailNextGenerateKeyCalls--;
                        return Results.StatusCode(StatusCodes.Status503ServiceUnavailable);
                    }

                    if (!_usersById.TryGetValue(userId, out var user))
                    {
                        return Results.NotFound();
                    }

                    GenerateKeyCalls++;
                    user.ApiKey = $"mock-loopback-key-{++_keySeq}";
                    return Results.Created("/api/accounts/api-keys/generate/", new { key = user.ApiKey, user = ToDto(user) });
                }
            });

            _app.MapPost("/api/accounts/api-keys/revoke/", async (HttpContext ctx) =>
            {
                using var doc = await JsonDocument.ParseAsync(ctx.Request.Body);
                var userId = doc.RootElement.GetProperty("user_id").GetInt32();

                lock (_gate)
                {
                    if (FailNextRevokeCalls > 0)
                    {
                        FailNextRevokeCalls--;
                        return Results.StatusCode(StatusCodes.Status503ServiceUnavailable);
                    }

                    if (!_usersById.TryGetValue(userId, out var user))
                    {
                        return Results.NotFound();
                    }

                    RevokeKeyCalls++;
                    user.ApiKey = null;
                    return Results.Ok(new { success = true });
                }
            });

            await _app.StartAsync();
        }

        public async ValueTask DisposeAsync()
        {
            if (_app is not null)
            {
                await _app.DisposeAsync();
            }
        }

        private static object ToDto(MockUser user) => new
        {
            id = user.Id,
            username = user.Username,
            api_key = user.ApiKey,
            email = "",
            user_level = user.UserLevel,
            channel_profiles = user.ChannelProfiles,
            custom_properties = new Dictionary<string, object?>
            {
                ["xc_password"] = user.XcPassword,
                ["dvr_access"] = user.DvrAccess,
            },
            stream_limit = user.StreamLimit,
            is_staff = user.IsStaff,
            is_superuser = user.IsSuperuser,
        };

        private sealed class MockUser(
            int id,
            string username,
            string? apiKey,
            int userLevel,
            List<int> channelProfiles,
            int streamLimit,
            string? xcPassword,
            string? dvrAccess,
            bool isStaff = false,
            bool isSuperuser = false)
        {
            public int Id { get; } = id;
            public string Username { get; } = username;
            public string? ApiKey { get; set; } = apiKey;
            public int UserLevel { get; set; } = userLevel;
            public List<int> ChannelProfiles { get; set; } = channelProfiles;
            public int StreamLimit { get; set; } = streamLimit;
            public string? XcPassword { get; set; } = xcPassword;
            public string? DvrAccess { get; set; } = dvrAccess;
            public bool IsStaff { get; } = isStaff;
            public bool IsSuperuser { get; } = isSuperuser;
        }
    }

    private sealed class CancelOnUpsertStoreDecorator(
        IGatewayStore inner,
        Func<bool> onBeforeUpsert) : IGatewayStore
    {
        public Task InitializeAsync(CancellationToken cancellationToken = default) => inner.InitializeAsync(cancellationToken);
        public Task<LiveTvUser?> FindAsync(string siloUserId, CancellationToken cancellationToken = default) => inner.FindAsync(siloUserId, cancellationToken);
        public Task<bool> BackfillUsernameAsync(string siloUserId, string username, CancellationToken cancellationToken = default) => inner.BackfillUsernameAsync(siloUserId, username, cancellationToken);
        public Task<IReadOnlyList<StoredUserSummary>> ListUsersAsync(CancellationToken cancellationToken = default) => inner.ListUsersAsync(cancellationToken);
        public Task<StoredUserSummary?> FindUserAsync(string siloUserId, CancellationToken cancellationToken = default) => inner.FindUserAsync(siloUserId, cancellationToken);
        public Task<StoredUserSecrets?> GetUserSecretsAsync(string siloUserId, CancellationToken cancellationToken = default) => inner.GetUserSecretsAsync(siloUserId, cancellationToken);
        public async Task<StoredUserSummary> UpsertEnabledUserAsync(UpsertEnabledUserCommand command, CancellationToken cancellationToken = default)
        {
            if (onBeforeUpsert())
            {
                await Task.Delay(TimeSpan.FromSeconds(5), cancellationToken);
            }

            cancellationToken.ThrowIfCancellationRequested();
            return await inner.UpsertEnabledUserAsync(command, cancellationToken);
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

    private sealed class FaultInjectingStoreDecorator(
        IGatewayStore inner,
        Action? onListPending = null,
        Action? onFind = null) : IGatewayStore
    {
        public Task InitializeAsync(CancellationToken cancellationToken = default) => inner.InitializeAsync(cancellationToken);
        public Task<LiveTvUser?> FindAsync(string siloUserId, CancellationToken cancellationToken = default)
        {
            onFind?.Invoke();
            return inner.FindAsync(siloUserId, cancellationToken);
        }
        public Task<bool> BackfillUsernameAsync(string siloUserId, string username, CancellationToken cancellationToken = default) => inner.BackfillUsernameAsync(siloUserId, username, cancellationToken);
        public Task<IReadOnlyList<StoredUserSummary>> ListUsersAsync(CancellationToken cancellationToken = default) => inner.ListUsersAsync(cancellationToken);
        public Task<StoredUserSummary?> FindUserAsync(string siloUserId, CancellationToken cancellationToken = default) => inner.FindUserAsync(siloUserId, cancellationToken);
        public Task<StoredUserSecrets?> GetUserSecretsAsync(string siloUserId, CancellationToken cancellationToken = default) => inner.GetUserSecretsAsync(siloUserId, cancellationToken);
        public Task<StoredUserSummary> UpsertEnabledUserAsync(UpsertEnabledUserCommand command, CancellationToken cancellationToken = default) => inner.UpsertEnabledUserAsync(command, cancellationToken);
        public Task<DisableUserResult> DisableUserAsync(DisableUserCommand command, CancellationToken cancellationToken = default) => inner.DisableUserAsync(command, cancellationToken);
        public Task<int?> GetRevocationEpochAsync(string siloUserId, CancellationToken cancellationToken = default) => inner.GetRevocationEpochAsync(siloUserId, cancellationToken);
        public Task<IReadOnlyList<PendingBackendRevocation>> ListPendingBackendRevocationsAsync(string siloUserId, CancellationToken cancellationToken = default)
        {
            onListPending?.Invoke();
            return inner.ListPendingBackendRevocationsAsync(siloUserId, cancellationToken);
        }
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
}
