// SPDX-License-Identifier: AGPL-3.0-or-later
using System.Collections.Concurrent;
using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Dapper;
using Grainwave.LiveGateway.Auth;
using Grainwave.LiveGateway.Backends;
using Grainwave.LiveGateway.Endpoints;
using Grainwave.LiveGateway.Providers;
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

namespace Grainwave.LiveGateway.Tests;

public sealed class AutoEnableTests : IDisposable
{
    private const int AdminPort = 18995;
    private const int PublicPort = 18994;
    private const string MePath = "/livetv/api/v1/me";

    private const string AdminToken = "auto-enable-admin-token";
    private const string User50Token = "auto-enable-user-50-token";
    private const string User100Token = "auto-enable-user-100-token";
    private const string User101Token = "auto-enable-user-101-token";
    private const string User102Token = "auto-enable-user-102-token";
    private const string NonNumericToken = "auto-enable-non-numeric-token";

    private static readonly SiloAccount AdminAccount = new("7", "root", "admin", null);
    private static readonly SiloAccount User50 = new("50", "fifty", "user", null);
    private static readonly SiloAccount User100 = new("100", "hundred", "user", null);
    private static readonly SiloAccount User101 = new("101", "newbie", "user", null);
    private static readonly SiloAccount User102 = new("102", "racer", "user", null);
    private static readonly SiloAccount NonNumericUser = new("svc-bot", "bot", "user", null);

    private readonly string _tempDir;
    private readonly string _backendsFile;

    public AutoEnableTests()
    {
        _tempDir = Path.Combine(
            Path.GetTempPath(),
            $"grainwave-autoenable-tests-{Guid.NewGuid():N}");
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
    public async Task AutoEnable_RespectsCutoff_AndWritesAuditWithSystemActor()
    {
        var provisioner = new FakeProvisioner();
        using var factory = CreateFactory(provisioner);
        using var adminClient = CreateClientForPort(factory, AdminPort, AdminToken);
        using var user50Client = CreateClientForPort(factory, PublicPort, User50Token);
        using var user100Client = CreateClientForPort(factory, PublicPort, User100Token);
        using var user101Client = CreateClientForPort(factory, PublicPort, User101Token);

        using (var settings = await adminClient.PutAsJsonAsync(
                   "/admin/api/settings",
                   new
                   {
                       autoEnable = true,
                       defaultStreamLimit = 2,
                       defaultBackendId = "main",
                       defaultGroupId = (string?)null,
                       autoEnableAfterSiloUserId = 100,
                   }))
        {
            Assert.Equal(HttpStatusCode.OK, settings.StatusCode);
        }

        using (var below = await user50Client.GetAsync(MePath))
        {
            Assert.Equal(HttpStatusCode.Forbidden, below.StatusCode);
            Assert.Equal(SiloAuthFailureCodes.LiveTvNotEnabled, await ReadProblemCodeAsync(below));
        }

        using (var equal = await user100Client.GetAsync(MePath))
        {
            Assert.Equal(HttpStatusCode.Forbidden, equal.StatusCode);
            Assert.Equal(SiloAuthFailureCodes.LiveTvNotEnabled, await ReadProblemCodeAsync(equal));
        }

        Assert.Equal(0, provisioner.EnsureCalls);

        using (var above = await user101Client.GetAsync(MePath))
        {
            Assert.Equal(HttpStatusCode.OK, above.StatusCode);
            using var doc = JsonDocument.Parse(await above.Content.ReadAsStringAsync());
            Assert.True(doc.RootElement.GetProperty("enabled").GetBoolean());
            Assert.Equal("main", doc.RootElement.GetProperty("backendId").GetString());
            Assert.Equal(2, doc.RootElement.GetProperty("streamLimit").GetInt32());
        }

        Assert.Equal(1, provisioner.EnsureCalls);
        Assert.Equal("101", provisioner.LastEnsureRequest?.SiloUserId);
        Assert.Equal("newbie", provisioner.LastEnsureRequest?.Username);
        Assert.Equal(2, provisioner.LastEnsureRequest?.StreamLimit);
        Assert.False(provisioner.LastEnsureRequest?.HasExistingCredentials);

        var store = factory.Services.GetRequiredService<IGatewayStore>();
        var audit = await store.ListAuditAsync(10);
        var autoEnableEntry = Assert.Single(audit, e => e.Action == "user.auto_enable");
        Assert.Equal("system", autoEnableEntry.Actor);
        Assert.Equal("101", autoEnableEntry.Target);
    }

    [Fact]
    public async Task AutoEnable_LoweringCutoffTakesEffectImmediately()
    {
        var provisioner = new FakeProvisioner();
        using var factory = CreateFactory(provisioner);
        using var adminClient = CreateClientForPort(factory, AdminPort, AdminToken);
        using var user50Client = CreateClientForPort(factory, PublicPort, User50Token);

        using (var initial = await adminClient.PutAsJsonAsync(
                   "/admin/api/settings",
                   new
                   {
                       autoEnable = true,
                       defaultStreamLimit = 1,
                       defaultBackendId = "main",
                       defaultGroupId = (string?)null,
                       autoEnableAfterSiloUserId = 100,
                   }))
        {
            Assert.Equal(HttpStatusCode.OK, initial.StatusCode);
        }

        // Denied and negatively cached under cutoff 100.
        using (var blocked = await user50Client.GetAsync(MePath))
        {
            Assert.Equal(HttpStatusCode.Forbidden, blocked.StatusCode);
        }

        using (var lowered = await adminClient.PutAsJsonAsync(
                   "/admin/api/settings",
                   new
                   {
                       autoEnable = true,
                       defaultStreamLimit = 1,
                       defaultBackendId = "main",
                       defaultGroupId = (string?)null,
                       autoEnableAfterSiloUserId = 10,
                   }))
        {
            Assert.Equal(HttpStatusCode.OK, lowered.StatusCode);
        }

        using (var allowed = await user50Client.GetAsync(MePath))
        {
            Assert.Equal(HttpStatusCode.OK, allowed.StatusCode);
        }

        Assert.Equal(1, provisioner.EnsureCalls);
    }

    [Fact]
    public async Task AutoEnable_NonNumericUserId_Returns403AndUsesSettingsCache()
    {
        var settingsReads = 0;
        var provisioner = new FakeProvisioner();
        using var factory = CreateFactory(
            provisioner,
            wrapStore: inner => new SettingsSpyStore(inner, () => Interlocked.Increment(ref settingsReads)));
        using var adminClient = CreateClientForPort(factory, AdminPort, AdminToken);
        using var botClient = CreateClientForPort(factory, PublicPort, NonNumericToken);

        using (var settings = await adminClient.PutAsJsonAsync(
                   "/admin/api/settings",
                   new
                   {
                       autoEnable = true,
                       defaultStreamLimit = 1,
                       defaultBackendId = "main",
                       defaultGroupId = (string?)null,
                       autoEnableAfterSiloUserId = 0,
                   }))
        {
            Assert.Equal(HttpStatusCode.OK, settings.StatusCode);
        }

        var readsAfterSettingsPut = Volatile.Read(ref settingsReads);

        using (var first = await botClient.GetAsync(MePath))
        {
            Assert.Equal(HttpStatusCode.Forbidden, first.StatusCode);
            Assert.Equal(SiloAuthFailureCodes.LiveTvNotEnabled, await ReadProblemCodeAsync(first));
        }

        var readsAfterFirst = Volatile.Read(ref settingsReads);

        using (var second = await botClient.GetAsync(MePath))
        {
            Assert.Equal(HttpStatusCode.Forbidden, second.StatusCode);
            Assert.Equal(SiloAuthFailureCodes.LiveTvNotEnabled, await ReadProblemCodeAsync(second));
        }

        Assert.Equal(readsAfterSettingsPut + 1, readsAfterFirst);
        Assert.Equal(readsAfterFirst, Volatile.Read(ref settingsReads));
        Assert.Equal(0, provisioner.EnsureCalls);
    }

    [Fact]
    public async Task AutoEnable_NeverReenablesDisabledRow()
    {
        var provisioner = new FakeProvisioner();
        using var factory = CreateFactory(provisioner);
        using var adminClient = CreateClientForPort(factory, AdminPort, AdminToken);
        using var user101Client = CreateClientForPort(factory, PublicPort, User101Token);

        using (var createDisabled = await adminClient.PutAsJsonAsync(
                   "/admin/api/users/101",
                   new { username = "newbie", enabled = false, backendId = "main", streamLimit = 1 }))
        {
            Assert.Equal(HttpStatusCode.OK, createDisabled.StatusCode);
        }

        using (var settings = await adminClient.PutAsJsonAsync(
                   "/admin/api/settings",
                   new
                   {
                       autoEnable = true,
                       defaultStreamLimit = 3,
                       defaultBackendId = "main",
                       defaultGroupId = (string?)null,
                       autoEnableAfterSiloUserId = 0,
                   }))
        {
            Assert.Equal(HttpStatusCode.OK, settings.StatusCode);
        }

        using var me = await user101Client.GetAsync(MePath);
        Assert.Equal(HttpStatusCode.Forbidden, me.StatusCode);
        Assert.Equal(SiloAuthFailureCodes.LiveTvNotEnabled, await ReadProblemCodeAsync(me));
        Assert.Equal(0, provisioner.EnsureCalls);

        var store = factory.Services.GetRequiredService<IGatewayStore>();
        var row = await store.FindUserAsync("101");
        Assert.NotNull(row);
        Assert.False(row!.Enabled);
    }

    [Fact]
    public async Task AutoEnable_AssignsDefaultGroupAndLimitAtomically()
    {
        var provisioner = new FakeProvisioner();
        using var factory = CreateFactory(provisioner);
        using var adminClient = CreateClientForPort(factory, AdminPort, AdminToken);
        using var user101Client = CreateClientForPort(factory, PublicPort, User101Token);

        string groupId;
        using (var createGroup = await adminClient.PostAsJsonAsync(
                   "/admin/api/groups",
                   new { name = "New Users", streamLimit = 4 }))
        {
            Assert.Equal(HttpStatusCode.Created, createGroup.StatusCode);
            using var doc = JsonDocument.Parse(await createGroup.Content.ReadAsStringAsync());
            groupId = doc.RootElement.GetProperty("id").GetString()!;
        }

        using (var settings = await adminClient.PutAsJsonAsync(
                   "/admin/api/settings",
                   new
                   {
                       autoEnable = true,
                       defaultStreamLimit = 3,
                       defaultBackendId = "main",
                       defaultGroupId = groupId,
                       autoEnableAfterSiloUserId = 100,
                   }))
        {
            Assert.Equal(HttpStatusCode.OK, settings.StatusCode);
        }

        using (var me = await user101Client.GetAsync(MePath))
        {
            Assert.Equal(HttpStatusCode.OK, me.StatusCode);
        }

        var store = factory.Services.GetRequiredService<IGatewayStore>();
        var row = await store.FindUserAsync("101");
        Assert.NotNull(row);
        Assert.True(row!.Enabled);
        Assert.Equal(3, row.StreamLimit);
        Assert.Equal(groupId, row.GroupId);
        Assert.Equal("New Users", row.GroupName);
        Assert.Equal(4, row.GroupLimit);
        Assert.True(row.HasCredentials);

        var audit = await store.ListAuditAsync(10);
        Assert.Equal("user.auto_enable", audit[0].Action);
        Assert.Equal("system", audit[0].Actor);
        Assert.Equal("101", audit[0].Target);
    }

    [Fact]
    public async Task AutoEnable_WhenSettingOff_Returns403()
    {
        var provisioner = new FakeProvisioner();
        using var factory = CreateFactory(provisioner);
        using var user101Client = CreateClientForPort(factory, PublicPort, User101Token);

        using var me = await user101Client.GetAsync(MePath);
        Assert.Equal(HttpStatusCode.Forbidden, me.StatusCode);
        Assert.Equal(SiloAuthFailureCodes.LiveTvNotEnabled, await ReadProblemCodeAsync(me));
        Assert.Equal(0, provisioner.EnsureCalls);
    }

    [Fact]
    public async Task AutoEnable_DispatcharrFailure_Returns503AndLeavesNoRow()
    {
        var provisioner = new FakeProvisioner
        {
            NextEnsureException = new ProvisionerUnavailableException("Dispatcharr down"),
        };
        using var factory = CreateFactory(provisioner);
        using var adminClient = CreateClientForPort(factory, AdminPort, AdminToken);
        using var user101Client = CreateClientForPort(factory, PublicPort, User101Token);

        using (var settings = await adminClient.PutAsJsonAsync(
                   "/admin/api/settings",
                   new
                   {
                       autoEnable = true,
                       defaultStreamLimit = 2,
                       defaultBackendId = "main",
                       defaultGroupId = (string?)null,
                       autoEnableAfterSiloUserId = 0,
                   }))
        {
            Assert.Equal(HttpStatusCode.OK, settings.StatusCode);
        }

        using (var failed = await user101Client.GetAsync(MePath))
        {
            Assert.Equal(HttpStatusCode.ServiceUnavailable, failed.StatusCode);
            Assert.Equal(GatewayProblem.ContentType, failed.Content.Headers.ContentType?.MediaType);
            using var doc = JsonDocument.Parse(await failed.Content.ReadAsStringAsync());
            Assert.Equal(GatewayProblemCodes.BackendUnavailable, doc.RootElement.GetProperty("code").GetString());
            Assert.Equal("urn:grainwave:problem:backend_unavailable", doc.RootElement.GetProperty("type").GetString());
            Assert.Equal(503, doc.RootElement.GetProperty("status").GetInt32());
        }

        var store = factory.Services.GetRequiredService<IGatewayStore>();
        Assert.Null(await store.FindUserAsync("101"));

        // Retry once Dispatcharr recovers -> succeeds cleanly.
        using (var recovered = await user101Client.GetAsync(MePath))
        {
            Assert.Equal(HttpStatusCode.OK, recovered.StatusCode);
        }

        Assert.NotNull(await store.FindUserAsync("101"));
    }

    [Fact]
    public async Task AutoEnable_ProvisionerNotConfigured_Returns503AndLeavesNoRow()
    {
        using var factory = CreateFactory(new UnconfiguredDispatcharrProvisioner());
        using var adminClient = CreateClientForPort(factory, AdminPort, AdminToken);
        using var user101Client = CreateClientForPort(factory, PublicPort, User101Token);

        using (var settings = await adminClient.PutAsJsonAsync(
                   "/admin/api/settings",
                   new
                   {
                       autoEnable = true,
                       defaultStreamLimit = 2,
                       defaultBackendId = "main",
                       defaultGroupId = (string?)null,
                       autoEnableAfterSiloUserId = 0,
                   }))
        {
            Assert.Equal(HttpStatusCode.OK, settings.StatusCode);
        }

        using var failed = await user101Client.GetAsync(MePath);
        Assert.Equal(HttpStatusCode.ServiceUnavailable, failed.StatusCode);
        Assert.Equal(GatewayProblemCodes.BackendUnavailable, await ReadProblemCodeAsync(failed));

        var store = factory.Services.GetRequiredService<IGatewayStore>();
        Assert.Null(await store.FindUserAsync("101"));
        Assert.Empty(await store.ListPendingBackendRevocationsAsync("101"));
    }

    [Fact]
    public async Task AutoEnable_MissingOrUnknownDefaultBackend_Returns403WithoutProvisioning()
    {
        var provisioner = new FakeProvisioner();
        using var factory = CreateFactory(provisioner);
        using var user101Client = CreateClientForPort(factory, PublicPort, User101Token);
        var autoEnable = factory.Services.GetRequiredService<IAutoEnableService>();

        // Ensure DB is initialized by touching the store.
        var store = factory.Services.GetRequiredService<IGatewayStore>();
        await store.InitializeAsync();

        var dbPath = Path.Combine(_tempDir, "grainwave.db");
        await using (var conn = new SqliteConnection($"Data Source={dbPath}"))
        {
            await conn.OpenAsync();
            await conn.ExecuteAsync(
                """
                UPDATE gateway_settings
                SET auto_enable = 1,
                    default_backend_id = 'deleted-backend',
                    auto_enable_after_silo_user_id = 0
                WHERE id = 1;
                """);
        }
        autoEnable.InvalidateSettingsCache();

        using (var unknown = await user101Client.GetAsync(MePath))
        {
            Assert.Equal(HttpStatusCode.Forbidden, unknown.StatusCode);
            Assert.Equal(SiloAuthFailureCodes.LiveTvNotEnabled, await ReadProblemCodeAsync(unknown));
        }

        await using (var conn = new SqliteConnection($"Data Source={dbPath}"))
        {
            await conn.OpenAsync();
            await conn.ExecuteAsync(
                """
                UPDATE gateway_settings
                SET auto_enable = 1,
                    default_backend_id = NULL,
                    auto_enable_after_silo_user_id = 0
                WHERE id = 1;
                """);
        }
        autoEnable.InvalidateSettingsCache();

        using (var missing = await user101Client.GetAsync(MePath))
        {
            Assert.Equal(HttpStatusCode.Forbidden, missing.StatusCode);
            Assert.Equal(SiloAuthFailureCodes.LiveTvNotEnabled, await ReadProblemCodeAsync(missing));
        }

        Assert.Equal(0, provisioner.EnsureCalls);
        Assert.Null(await store.FindUserAsync("101"));
    }

    [Fact]
    public async Task AutoEnable_ConcurrentFirstRequests_ProvisionExactlyOnce()
    {
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var provisioner = new FakeProvisioner
        {
            OnEnsureAsync = async _ =>
            {
                entered.TrySetResult();
                await release.Task;
            },
        };

        using var factory = CreateFactory(provisioner);
        using var adminClient = CreateClientForPort(factory, AdminPort, AdminToken);
        using var client1 = CreateClientForPort(factory, PublicPort, User102Token);
        using var client2 = CreateClientForPort(factory, PublicPort, User102Token);

        using (var settings = await adminClient.PutAsJsonAsync(
                   "/admin/api/settings",
                   new
                   {
                       autoEnable = true,
                       defaultStreamLimit = 2,
                       defaultBackendId = "main",
                       defaultGroupId = (string?)null,
                       autoEnableAfterSiloUserId = 0,
                   }))
        {
            Assert.Equal(HttpStatusCode.OK, settings.StatusCode);
        }

        var firstTask = client1.GetAsync(MePath);
        await entered.Task.WaitAsync(TimeSpan.FromSeconds(5));

        var secondTask = client2.GetAsync(MePath);
        await Task.Delay(100);
        release.SetResult();

        using var first = await firstTask;
        using var second = await secondTask;

        Assert.Equal(HttpStatusCode.OK, first.StatusCode);
        Assert.Equal(HttpStatusCode.OK, second.StatusCode);
        Assert.Equal(1, provisioner.EnsureCalls);

        var store = factory.Services.GetRequiredService<IGatewayStore>();
        var row = await store.FindUserAsync("102");
        Assert.NotNull(row);
        Assert.True(row!.Enabled);

        var audit = await store.ListAuditAsync(10);
        var autoEnableEntries = audit.Where(e => e.Action == "user.auto_enable" && e.Target == "102").ToList();
        var entry = Assert.Single(autoEnableEntries);
        Assert.Equal("system", entry.Actor);
    }

    [Fact]
    public async Task AutoEnable_DrainsPendingRevocationForOtherBackend_AndReadsFromStore()
    {
        var twoBackendsFile = Path.Combine(_tempDir, "two-backends.json");
        File.WriteAllText(
            twoBackendsFile,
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

        var provisioner = new FakeProvisioner
        {
            NextDisableException = new ProvisionerUnavailableException("backup down"),
        };
        using var factory = CreateFactory(provisioner, backendsFile: twoBackendsFile);
        using var adminClient = CreateClientForPort(factory, AdminPort, AdminToken);
        using var user101Client = CreateClientForPort(factory, PublicPort, User101Token);
        using var user102Client = CreateClientForPort(factory, PublicPort, User102Token);

        using (var settings = await adminClient.PutAsJsonAsync(
                   "/admin/api/settings",
                   new
                   {
                       autoEnable = true,
                       defaultStreamLimit = 2,
                       defaultBackendId = "main",
                       defaultGroupId = (string?)null,
                       autoEnableAfterSiloUserId = 0,
                   }))
        {
            Assert.Equal(HttpStatusCode.OK, settings.StatusCode);
        }

        var store = factory.Services.GetRequiredService<IGatewayStore>();
        await store.RecordPendingBackendRevocationAsync("101", "backup", 9001, "grainwave_101");

        // While revoking the leftover backup entry fails, auto-enable returns 503 without provisioning main.
        using (var failedDrain = await user101Client.GetAsync(MePath))
        {
            Assert.Equal(HttpStatusCode.ServiceUnavailable, failedDrain.StatusCode);
            Assert.Equal(GatewayProblemCodes.BackendUnavailable, await ReadProblemCodeAsync(failedDrain));
        }

        Assert.Equal(0, provisioner.EnsureCalls);
        Assert.Single(await store.ListPendingBackendRevocationsAsync("101"));
        Assert.Null(await store.FindUserAsync("101"));

        // Once backup responds, auto-enable drains the backup entry, clears it, and both requests succeed.
        using (var firstOk = await user101Client.GetAsync(MePath))
        {
            Assert.Equal(HttpStatusCode.OK, firstOk.StatusCode);
        }

        Assert.Equal(2, provisioner.DisableCalls);
        Assert.Equal("backup", provisioner.LastDisableBackendId);
        Assert.Equal(9001, provisioner.LastDisableRequest?.DispatcharrUserId);
        Assert.Equal(1, provisioner.EnsureCalls);
        Assert.Empty(await store.ListPendingBackendRevocationsAsync("101"));

        using (var secondOk = await user101Client.GetAsync(MePath))
        {
            Assert.Equal(HttpStatusCode.OK, secondOk.StatusCode);
        }

        // If a pending revocation references an unconfigured backend that must be retained,
        // the first request reads through FindAsync and fails closed just like subsequent requests.
        await store.RecordPendingBackendRevocationAsync("102", "removed-backend", 9002, "grainwave_102");
        using (var firstUnconfigured = await user102Client.GetAsync(MePath))
        {
            Assert.Equal(HttpStatusCode.Forbidden, firstUnconfigured.StatusCode);
            Assert.Equal(SiloAuthFailureCodes.LiveTvNotEnabled, await ReadProblemCodeAsync(firstUnconfigured));
        }

        using (var secondUnconfigured = await user102Client.GetAsync(MePath))
        {
            Assert.Equal(HttpStatusCode.Forbidden, secondUnconfigured.StatusCode);
            Assert.Equal(SiloAuthFailureCodes.LiveTvNotEnabled, await ReadProblemCodeAsync(secondUnconfigured));
        }
    }

    [Fact]
    public async Task AutoEnable_ClientAbortDuringProvisioning_CompletesCommitWithoutRollback()
    {
        using var clientCts = new CancellationTokenSource();
        CancellationToken? ensureToken = null;
        CancellationToken? upsertToken = null;

        var provisioner = new FakeProvisioner
        {
            OnEnsureWithTokenAsync = (_, ct) =>
            {
                ensureToken = ct;
                // Simulate client disconnect right after remote provisioning starts.
                clientCts.Cancel();
                return Task.CompletedTask;
            },
        };

        using var factory = CreateFactory(
            provisioner,
            wrapStore: inner => new UpsertTokenSpyStore(inner, ct => upsertToken = ct));
        using var adminClient = CreateClientForPort(factory, AdminPort, AdminToken);

        using (var settings = await adminClient.PutAsJsonAsync(
                   "/admin/api/settings",
                   new
                   {
                       autoEnable = true,
                       defaultStreamLimit = 2,
                       defaultBackendId = "main",
                       defaultGroupId = (string?)null,
                       autoEnableAfterSiloUserId = 0,
                   }))
        {
            Assert.Equal(HttpStatusCode.OK, settings.StatusCode);
        }

        var autoEnable = factory.Services.GetRequiredService<IAutoEnableService>();
        var result = await autoEnable.TryAutoEnableAsync("101", "newbie", clientCts.Token);

        Assert.Equal(AutoEnableStatus.Enabled, result.Status);
        Assert.NotNull(result.User);
        Assert.True(result.User!.Enabled);
        Assert.NotNull(ensureToken);
        Assert.False(ensureToken!.Value.IsCancellationRequested);
        Assert.NotEqual(clientCts.Token, ensureToken.Value);
        Assert.NotNull(upsertToken);
        Assert.False(upsertToken!.Value.CanBeCanceled);
        Assert.Equal(0, provisioner.DisableCalls);

        var store = factory.Services.GetRequiredService<IGatewayStore>();
        var row = await store.FindUserAsync("101");
        Assert.NotNull(row);
        Assert.True(row!.Enabled);
        Assert.Empty(await store.ListPendingBackendRevocationsAsync("101"));
    }

    [Fact]
    public async Task AutoEnable_DefaultGroupDeletedMidProvision_RetriesCommitOrRollsBackWithout500()
    {
        var dbPath = Path.Combine(_tempDir, "grainwave.db");
        Action? onEnsureHook = null;
        var provisioner = new FakeProvisioner
        {
            OnEnsureAsync = _ =>
            {
                onEnsureHook?.Invoke();
                return Task.CompletedTask;
            },
        };

        using var factory = CreateFactory(provisioner);
        using var adminClient = CreateClientForPort(factory, AdminPort, AdminToken);
        using var user50Client = CreateClientForPort(factory, PublicPort, User50Token);
        using var user101Client = CreateClientForPort(factory, PublicPort, User101Token);
        using var user102Client = CreateClientForPort(factory, PublicPort, User102Token);

        // Case 1: default group deleted mid-provision while auto_enable stays on -> reload cache, retry once without re-provisioning.
        string group1Id;
        using (var createGroup = await adminClient.PostAsJsonAsync(
                   "/admin/api/groups",
                   new { name = "Temp Pool 1", streamLimit = 3 }))
        {
            Assert.Equal(HttpStatusCode.Created, createGroup.StatusCode);
            using var doc = JsonDocument.Parse(await createGroup.Content.ReadAsStringAsync());
            group1Id = doc.RootElement.GetProperty("id").GetString()!;
        }

        using (var settings = await adminClient.PutAsJsonAsync(
                   "/admin/api/settings",
                   new
                   {
                       autoEnable = true,
                       defaultStreamLimit = 2,
                       defaultBackendId = "main",
                       defaultGroupId = group1Id,
                       autoEnableAfterSiloUserId = 100,
                   }))
        {
            Assert.Equal(HttpStatusCode.OK, settings.StatusCode);
        }

        // Warm settings cache with a below-cutoff request.
        using (var warm = await user50Client.GetAsync(MePath))
        {
            Assert.Equal(HttpStatusCode.Forbidden, warm.StatusCode);
        }

        onEnsureHook = () =>
        {
            using var conn = new SqliteConnection($"Data Source={dbPath}");
            conn.Open();
            conn.Execute("UPDATE gateway_settings SET default_group_id = NULL WHERE id = 1;");
            conn.Execute("DELETE FROM stream_groups WHERE id = @Id;", new { Id = group1Id });
        };

        using (var me101 = await user101Client.GetAsync(MePath))
        {
            Assert.Equal(HttpStatusCode.OK, me101.StatusCode);
        }

        Assert.Equal(1, provisioner.EnsureCalls);
        Assert.Equal(0, provisioner.DisableCalls);
        var store = factory.Services.GetRequiredService<IGatewayStore>();
        var row101 = await store.FindUserAsync("101");
        Assert.NotNull(row101);
        Assert.True(row101!.Enabled);
        Assert.Null(row101.GroupId);

        // Case 2: default group deleted AND auto_enable turned off mid-provision -> rollback and return 403 (not 500).
        string group2Id;
        using (var createGroup2 = await adminClient.PostAsJsonAsync(
                   "/admin/api/groups",
                   new { name = "Temp Pool 2", streamLimit = 3 }))
        {
            Assert.Equal(HttpStatusCode.Created, createGroup2.StatusCode);
            using var doc = JsonDocument.Parse(await createGroup2.Content.ReadAsStringAsync());
            group2Id = doc.RootElement.GetProperty("id").GetString()!;
        }

        using (var settings2 = await adminClient.PutAsJsonAsync(
                   "/admin/api/settings",
                   new
                   {
                       autoEnable = true,
                       defaultStreamLimit = 2,
                       defaultBackendId = "main",
                       defaultGroupId = group2Id,
                       autoEnableAfterSiloUserId = 100,
                   }))
        {
            Assert.Equal(HttpStatusCode.OK, settings2.StatusCode);
        }

        // Warm settings cache again.
        using (var warm2 = await user50Client.GetAsync(MePath))
        {
            Assert.Equal(HttpStatusCode.Forbidden, warm2.StatusCode);
        }

        onEnsureHook = () =>
        {
            using var conn = new SqliteConnection($"Data Source={dbPath}");
            conn.Open();
            conn.Execute("UPDATE gateway_settings SET auto_enable = 0, default_group_id = NULL WHERE id = 1;");
            conn.Execute("DELETE FROM stream_groups WHERE id = @Id;", new { Id = group2Id });
        };

        using (var me102 = await user102Client.GetAsync(MePath))
        {
            Assert.Equal(HttpStatusCode.Forbidden, me102.StatusCode);
            Assert.Equal(SiloAuthFailureCodes.LiveTvNotEnabled, await ReadProblemCodeAsync(me102));
        }

        Assert.Equal(2, provisioner.EnsureCalls);
        Assert.Equal(1, provisioner.DisableCalls);
        Assert.Null(await store.FindUserAsync("102"));
        Assert.Empty(await store.ListPendingBackendRevocationsAsync("102"));
    }

    [Fact]
    public async Task AutoEnable_WithLimitedDefaultGroup_PassesGroupProviderListToProvisioner()
    {
        var providersBackendsFile = Path.Combine(_tempDir, "backends-with-providers.json");
        File.WriteAllText(
            providersBackendsFile,
            """
            [
              {
                "id": "main",
                "name": "Primary Dispatcharr",
                "baseUrl": "http://127.0.0.1:19191",
                "adminApiKeyFile": "/secrets/synthetic-admin-key",
                "channelProfileId": 1,
                "providers": [
                  {"id": "bluefire", "name": "BlueFire", "m3uAccountIds": [4]},
                  {"id": "xtream", "name": "Xtream Live", "m3uAccountIds": [2]}
                ]
              }
            ]
            """);

        var provisioner = new FakeProvisioner();
        using var factory = CreateFactory(provisioner, backendsFile: providersBackendsFile);
        using var adminClient = CreateClientForPort(factory, AdminPort, AdminToken);
        using var user101Client = CreateClientForPort(factory, PublicPort, User101Token);

        string groupId;
        using (var createGroup = await adminClient.PostAsJsonAsync(
                   "/admin/api/groups",
                   new { name = "BlueFire Only", streamLimit = 2 }))
        {
            Assert.Equal(HttpStatusCode.Created, createGroup.StatusCode);
            using var doc = JsonDocument.Parse(await createGroup.Content.ReadAsStringAsync());
            groupId = doc.RootElement.GetProperty("id").GetString()!;
        }

        var expectedList = ProviderList.Create(["bluefire", "xtream"]);
        var store = factory.Services.GetRequiredService<IGatewayStore>();
        await store.SetGroupProviderListAsync(new SetGroupProviderListCommand(groupId, expectedList, "admin"));

        using (var settings = await adminClient.PutAsJsonAsync(
                   "/admin/api/settings",
                   new
                   {
                       autoEnable = true,
                       defaultStreamLimit = 2,
                       defaultBackendId = "main",
                       defaultGroupId = groupId,
                       autoEnableAfterSiloUserId = 100,
                   }))
        {
            Assert.Equal(HttpStatusCode.OK, settings.StatusCode);
        }

        using (var me = await user101Client.GetAsync(MePath))
        {
            Assert.Equal(HttpStatusCode.OK, me.StatusCode);
        }

        Assert.Equal(1, provisioner.EnsureCalls);
        Assert.Equal(expectedList, provisioner.LastEnsureRequest?.EffectiveProviderList);

        var row = await store.FindUserAsync("101");
        Assert.NotNull(row);
        Assert.Equal(groupId, row!.GroupId);
        Assert.Equal(expectedList, row.EffectiveProviderList);
        Assert.False(row.SyncPending);
    }

    [Fact]
    public async Task AutoEnable_WithLimitedDefaultGroupOnBackendWithoutProviders_Fails503BeforeAnyWrite()
    {
        var provisioner = new FakeProvisioner();
        using var factory = CreateFactory(provisioner);
        using var adminClient = CreateClientForPort(factory, AdminPort, AdminToken);
        using var user101Client = CreateClientForPort(factory, PublicPort, User101Token);

        string groupId;
        using (var createGroup = await adminClient.PostAsJsonAsync(
                   "/admin/api/groups",
                   new { name = "Limited Group", streamLimit = 2 }))
        {
            Assert.Equal(HttpStatusCode.Created, createGroup.StatusCode);
            using var doc = JsonDocument.Parse(await createGroup.Content.ReadAsStringAsync());
            groupId = doc.RootElement.GetProperty("id").GetString()!;
        }

        var store = factory.Services.GetRequiredService<IGatewayStore>();
        await store.SetGroupProviderListAsync(
            new SetGroupProviderListCommand(groupId, ProviderList.Create(["bluefire"]), "admin"));

        // PUT /settings rejects a default group whose list the default backend does not know.
        using (var rejected = await adminClient.PutAsJsonAsync(
                   "/admin/api/settings",
                   new
                   {
                       autoEnable = true,
                       defaultStreamLimit = 2,
                       defaultBackendId = "main",
                       defaultGroupId = groupId,
                       autoEnableAfterSiloUserId = 100,
                   }))
        {
            Assert.Equal(HttpStatusCode.BadRequest, rejected.StatusCode);
            Assert.Equal(GatewayProblemCodes.InvalidProviders, await ReadProblemCodeAsync(rejected));
        }

        // Simulate a backend losing providers or a group gaining a list after settings were saved.
        await store.SetGroupProviderListAsync(new SetGroupProviderListCommand(groupId, null, "admin"));
        using (var settings = await adminClient.PutAsJsonAsync(
                   "/admin/api/settings",
                   new
                   {
                       autoEnable = true,
                       defaultStreamLimit = 2,
                       defaultBackendId = "main",
                       defaultGroupId = groupId,
                       autoEnableAfterSiloUserId = 100,
                   }))
        {
            Assert.Equal(HttpStatusCode.OK, settings.StatusCode);
        }

        await store.SetGroupProviderListAsync(
            new SetGroupProviderListCommand(groupId, ProviderList.Create(["bluefire"]), "admin"));

        using (var me = await user101Client.GetAsync(MePath))
        {
            Assert.Equal(HttpStatusCode.ServiceUnavailable, me.StatusCode);
            Assert.Equal(GatewayProblemCodes.BackendUnavailable, await ReadProblemCodeAsync(me));
        }

        Assert.Equal(0, provisioner.EnsureCalls);
        Assert.Null(await store.FindUserAsync("101"));
        Assert.Empty(await store.ListPendingBackendRevocationsAsync("101"));
    }

    [Fact]
    public async Task AutoEnable_WithUnknownProviderOrCorruptDefaultGroup_RejectsSettingsAndFailsClosed()
    {
        var providersBackendsFile = Path.Combine(_tempDir, "backends-two-providers.json");
        File.WriteAllText(
            providersBackendsFile,
            """
            [
              {
                "id": "main",
                "name": "Primary Dispatcharr",
                "baseUrl": "http://127.0.0.1:19191",
                "adminApiKeyFile": "/secrets/synthetic-admin-key",
                "channelProfileId": 1,
                "providers": [
                  {"id": "xtream", "name": "Xtream Live", "m3uAccountIds": [2]}
                ]
              },
              {
                "id": "other",
                "name": "Secondary Dispatcharr",
                "baseUrl": "http://127.0.0.1:19192",
                "adminApiKeyFile": "/secrets/synthetic-admin-key",
                "channelProfileId": 1,
                "providers": [
                  {"id": "bluefire", "name": "BlueFire", "m3uAccountIds": [4]}
                ]
              }
            ]
            """);

        var provisioner = new FakeProvisioner();
        using var factory = CreateFactory(provisioner, backendsFile: providersBackendsFile);
        using var adminClient = CreateClientForPort(factory, AdminPort, AdminToken);
        using var user101Client = CreateClientForPort(factory, PublicPort, User101Token);

        string groupId;
        using (var createGroup = await adminClient.PostAsJsonAsync(
                   "/admin/api/groups",
                   new { name = "BlueFire Group", streamLimit = 2 }))
        {
            Assert.Equal(HttpStatusCode.Created, createGroup.StatusCode);
            using var doc = JsonDocument.Parse(await createGroup.Content.ReadAsStringAsync());
            groupId = doc.RootElement.GetProperty("id").GetString()!;
        }

        var store = factory.Services.GetRequiredService<IGatewayStore>();
        await store.SetGroupProviderListAsync(
            new SetGroupProviderListCommand(groupId, ProviderList.Create(["bluefire"]), "admin"));

        // "main" has providers, but does not know "bluefire" -> 400 invalid_providers.
        using (var rejected = await adminClient.PutAsJsonAsync(
                   "/admin/api/settings",
                   new
                   {
                       autoEnable = true,
                       defaultStreamLimit = 2,
                       defaultBackendId = "main",
                       defaultGroupId = groupId,
                       autoEnableAfterSiloUserId = 100,
                   }))
        {
            Assert.Equal(HttpStatusCode.BadRequest, rejected.StatusCode);
            Assert.Equal(GatewayProblemCodes.InvalidProviders, await ReadProblemCodeAsync(rejected));
        }

        // Save valid settings with "xtream", then change stored group list to unknown "bluefire".
        await store.SetGroupProviderListAsync(
            new SetGroupProviderListCommand(groupId, ProviderList.Create(["xtream"]), "admin"));
        using (var ok = await adminClient.PutAsJsonAsync(
                   "/admin/api/settings",
                   new
                   {
                       autoEnable = true,
                       defaultStreamLimit = 2,
                       defaultBackendId = "main",
                       defaultGroupId = groupId,
                       autoEnableAfterSiloUserId = 100,
                   }))
        {
            Assert.Equal(HttpStatusCode.OK, ok.StatusCode);
        }

        var dbPath = Path.Combine(_tempDir, "grainwave.db");
        await using (var conn = new SqliteConnection($"Data Source={dbPath}"))
        {
            await conn.OpenAsync();
            await conn.ExecuteAsync(
                "UPDATE stream_groups SET provider_list = '[\"bluefire\"]' WHERE id = @Id;",
                new { Id = groupId });
        }

        using (var unknownFailed = await user101Client.GetAsync(MePath))
        {
            Assert.Equal(HttpStatusCode.ServiceUnavailable, unknownFailed.StatusCode);
            Assert.Equal(GatewayProblemCodes.BackendUnavailable, await ReadProblemCodeAsync(unknownFailed));
        }

        Assert.Equal(0, provisioner.EnsureCalls);
        Assert.Null(await store.FindUserAsync("101"));

        // Corrupt stored provider_list must also fail closed, never opening all providers.
        await using (var conn = new SqliteConnection($"Data Source={dbPath}"))
        {
            await conn.OpenAsync();
            await conn.ExecuteAsync(
                "UPDATE stream_groups SET provider_list = 'not-json' WHERE id = @Id;",
                new { Id = groupId });
        }

        using (var corruptFailed = await user101Client.GetAsync(MePath))
        {
            Assert.Equal(HttpStatusCode.ServiceUnavailable, corruptFailed.StatusCode);
            Assert.Equal(GatewayProblemCodes.BackendUnavailable, await ReadProblemCodeAsync(corruptFailed));
        }

        Assert.Equal(0, provisioner.EnsureCalls);
        Assert.Null(await store.FindUserAsync("101"));
    }

    [Fact]
    public async Task AutoEnable_LocksDefaultGroup_SerializesWithGroupListChange_AndRequestsProviderSyncs()
    {
        var providersBackendsFile = Path.Combine(_tempDir, "backends-lock-providers.json");
        File.WriteAllText(
            providersBackendsFile,
            """
            [
              {
                "id": "main",
                "name": "Primary Dispatcharr",
                "baseUrl": "http://127.0.0.1:19191",
                "adminApiKeyFile": "/secrets/synthetic-admin-key",
                "channelProfileId": 1,
                "providers": [
                  {"id": "bluefire", "name": "BlueFire", "m3uAccountIds": [4]},
                  {"id": "xtream", "name": "Xtream Live", "m3uAccountIds": [2]}
                ]
              }
            ]
            """);

        var provisioner = new FakeProvisioner();
        var copySync = new RecordingCopySync();
        var userSync = new RecordingUserSync();
        using var factory = CreateFactory(
            provisioner,
            backendsFile: providersBackendsFile,
            copySync: copySync,
            userSync: userSync);
        using var adminClient = CreateClientForPort(factory, AdminPort, AdminToken);

        string groupId;
        using (var createGroup = await adminClient.PostAsJsonAsync(
                   "/admin/api/groups",
                   new { name = "Lock Group", streamLimit = 3 }))
        {
            Assert.Equal(HttpStatusCode.Created, createGroup.StatusCode);
            using var doc = JsonDocument.Parse(await createGroup.Content.ReadAsStringAsync());
            groupId = doc.RootElement.GetProperty("id").GetString()!;
        }

        using (var settings = await adminClient.PutAsJsonAsync(
                   "/admin/api/settings",
                   new
                   {
                       autoEnable = true,
                       defaultStreamLimit = 2,
                       defaultBackendId = "main",
                       defaultGroupId = groupId,
                       autoEnableAfterSiloUserId = 100,
                   }))
        {
            Assert.Equal(HttpStatusCode.OK, settings.StatusCode);
        }

        var locks = factory.Services.GetRequiredService<UserAdminLockProvider>();
        var store = factory.Services.GetRequiredService<IGatewayStore>();
        var autoEnable = factory.Services.GetRequiredService<IAutoEnableService>();
        var bluefire = ProviderList.Create(["bluefire"]);

        // Hold the default group's lock (as SetGroupListAsync does) while auto-enable starts.
        Task<AutoEnableResult> autoEnableTask;
        await using (await locks.AcquireAsync([groupId], [], CancellationToken.None).AsTask().WaitAsync(TimeSpan.FromSeconds(5)))
        {
            autoEnableTask = autoEnable.TryAutoEnableAsync("101", "newbie");
            await Task.Delay(100);
            Assert.False(autoEnableTask.IsCompleted);
            Assert.Equal(0, provisioner.EnsureCalls);

            // Commit the group's new provider list before releasing the group lock.
            await store.SetGroupProviderListAsync(new SetGroupProviderListCommand(groupId, bluefire, "admin"));
        }

        var result = await autoEnableTask.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal(AutoEnableStatus.Enabled, result.Status);
        Assert.Equal(bluefire, provisioner.LastEnsureRequest?.EffectiveProviderList);

        var row = (await store.FindUserAsync("101"))!;
        Assert.Equal(groupId, row.GroupId);
        Assert.Equal(bluefire, row.EffectiveProviderList);
        Assert.Equal(bluefire, row.SyncedProviderList);
        Assert.False(row.SyncPending);
        Assert.Contains("main", copySync.RequestedBackends);
        Assert.Contains("main", userSync.RequestedBackends);
    }

    [Fact]
    public async Task AutoEnable_DefaultGroupChangedWhileWaitingForLock_RetriesAndUsesNewGroup()
    {
        var providersBackendsFile = Path.Combine(_tempDir, "backends-retry-group.json");
        File.WriteAllText(
            providersBackendsFile,
            """
            [
              {
                "id": "main",
                "name": "Primary Dispatcharr",
                "baseUrl": "http://127.0.0.1:19191",
                "adminApiKeyFile": "/secrets/synthetic-admin-key",
                "channelProfileId": 1,
                "providers": [
                  {"id": "bluefire", "name": "BlueFire", "m3uAccountIds": [4]},
                  {"id": "xtream", "name": "Xtream Live", "m3uAccountIds": [2]}
                ]
              }
            ]
            """);

        var provisioner = new FakeProvisioner();
        var copySync = new RecordingCopySync();
        var userSync = new RecordingUserSync();
        using var factory = CreateFactory(
            provisioner,
            backendsFile: providersBackendsFile,
            copySync: copySync,
            userSync: userSync);
        using var adminClient = CreateClientForPort(factory, AdminPort, AdminToken);
        var store = factory.Services.GetRequiredService<IGatewayStore>();
        var locks = factory.Services.GetRequiredService<UserAdminLockProvider>();
        var autoEnable = factory.Services.GetRequiredService<IAutoEnableService>();

        var g1 = await store.CreateGroupAsync(new CreateStreamGroupCommand("Group 1", 2, "admin"));
        var g2 = await store.CreateGroupAsync(new CreateStreamGroupCommand("Group 2", 3, "admin"));
        var xtream = ProviderList.Create(["xtream"]);
        await store.SetGroupProviderListAsync(new SetGroupProviderListCommand(g2.Id, xtream, "admin"));

        using (var initial = await adminClient.PutAsJsonAsync(
                   "/admin/api/settings",
                   new
                   {
                       autoEnable = true,
                       defaultStreamLimit = 2,
                       defaultBackendId = "main",
                       defaultGroupId = g1.Id,
                       autoEnableAfterSiloUserId = 100,
                   }))
        {
            Assert.Equal(HttpStatusCode.OK, initial.StatusCode);
        }

        Task<AutoEnableResult> autoEnableTask;
        await using (await locks.AcquireAsync([g1.Id], [], CancellationToken.None).AsTask().WaitAsync(TimeSpan.FromSeconds(5)))
        {
            autoEnableTask = autoEnable.TryAutoEnableAsync("101", "newbie");
            await Task.Delay(100);
            Assert.False(autoEnableTask.IsCompleted);

            // Switch default group from g1 to g2 while auto-enable is waiting on g1's lock.
            using var updated = await adminClient.PutAsJsonAsync(
                "/admin/api/settings",
                new
                {
                    autoEnable = true,
                    defaultStreamLimit = 2,
                    defaultBackendId = "main",
                    defaultGroupId = g2.Id,
                    autoEnableAfterSiloUserId = 100,
                }).WaitAsync(TimeSpan.FromSeconds(5));
            Assert.Equal(HttpStatusCode.OK, updated.StatusCode);
        }

        var result = await autoEnableTask.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal(AutoEnableStatus.Enabled, result.Status);
        Assert.Equal(xtream, provisioner.LastEnsureRequest?.EffectiveProviderList);

        var row = (await store.FindUserAsync("101"))!;
        Assert.Equal(g2.Id, row.GroupId);
        Assert.Equal(xtream, row.EffectiveProviderList);
        Assert.Equal(xtream, row.SyncedProviderList);
        Assert.Contains("main", copySync.RequestedBackends);
        Assert.Contains("main", userSync.RequestedBackends);
    }

    [Fact]
    public async Task PutSettings_HoldsTargetGroupLockWhileCheckingAndSaving()
    {
        var provisioner = new FakeProvisioner();
        using var factory = CreateFactory(provisioner);
        using var adminClient = CreateClientForPort(factory, AdminPort, AdminToken);
        var store = factory.Services.GetRequiredService<IGatewayStore>();
        var locks = factory.Services.GetRequiredService<UserAdminLockProvider>();

        var group = await store.CreateGroupAsync(new CreateStreamGroupCommand("Target Pool", 2, "admin"));

        Task<HttpResponseMessage> putTask;
        await using (await locks.AcquireAsync([group.Id], [], CancellationToken.None).AsTask().WaitAsync(TimeSpan.FromSeconds(5)))
        {
            putTask = adminClient.PutAsJsonAsync(
                "/admin/api/settings",
                new
                {
                    autoEnable = true,
                    defaultStreamLimit = 2,
                    defaultBackendId = "main",
                    defaultGroupId = group.Id,
                    autoEnableAfterSiloUserId = 100,
                });

            await Task.Delay(100);
            Assert.False(putTask.IsCompleted);

            // Set an incompatible provider list on the group before releasing the group lock.
            await store.SetGroupProviderListAsync(
                new SetGroupProviderListCommand(group.Id, ProviderList.Create(["bluefire"]), "admin"));
        }

        using var response = await putTask.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        Assert.Equal(GatewayProblemCodes.InvalidProviders, await ReadProblemCodeAsync(response));
        Assert.Null((await store.GetSettingsAsync()).DefaultGroupId);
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
        catch
        {
            // Best-effort cleanup of temp SQLite directory.
        }
    }

    private WebApplicationFactory<Program> CreateFactory(
        IDispatcharrProvisioner provisioner,
        Func<IGatewayStore, IGatewayStore>? wrapStore = null,
        string? backendsFile = null,
        IProviderCopySync? copySync = null,
        IProviderUserSync? userSync = null)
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
                    ["GRAINWAVE_BACKENDS_FILE"] = backendsFile ?? _backendsFile,
                }));

            builder.ConfigureTestServices(services =>
            {
                services.RemoveAll<ISiloAccountApi>();
                services.AddSingleton<ISiloAccountApi>(new SyntheticSiloAccountApi());
                services.RemoveAll<IDispatcharrProvisioner>();
                services.AddSingleton(provisioner);
                if (copySync is not null)
                {
                    services.RemoveAll<IProviderCopySync>();
                    services.AddSingleton(copySync);
                }
                if (userSync is not null)
                {
                    services.RemoveAll<IProviderUserSync>();
                    services.AddSingleton(userSync);
                }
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
                User50Token => SiloAccountResult.Valid(User50),
                User100Token => SiloAccountResult.Valid(User100),
                User101Token => SiloAccountResult.Valid(User101),
                User102Token => SiloAccountResult.Valid(User102),
                NonNumericToken => SiloAccountResult.Valid(NonNumericUser),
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

        public DispatcharrDisableUserRequest? LastDisableRequest { get; private set; }

        public string? LastDisableBackendId { get; private set; }

        public Exception? NextEnsureException { get; set; }

        public Exception? NextDisableException { get; set; }

        public Func<DispatcharrEnsureUserRequest, Task>? OnEnsureAsync { get; set; }

        public Func<DispatcharrEnsureUserRequest, CancellationToken, Task>? OnEnsureWithTokenAsync { get; set; }

        public async Task<DispatcharrProvisionedAccount> EnsureUserAsync(
            DispatcharrEnsureUserRequest user,
            DispatcharrBackendConfig backend,
            CancellationToken cancellationToken = default)
        {
            var call = Interlocked.Increment(ref _ensureCalls);
            LastEnsureRequest = user;
            if (OnEnsureAsync is { } hook)
            {
                await hook(user);
            }

            if (OnEnsureWithTokenAsync is { } tokenHook)
            {
                await tokenHook(user, cancellationToken);
            }

            if (NextEnsureException is { } ex)
            {
                NextEnsureException = null;
                throw ex;
            }

            var daUserId = user.ExistingDispatcharrUserId ?? (3000 + call);
            var daUsername = user.ExistingDispatcharrUsername ?? $"grainwave_{user.SiloUserId}";
            return new DispatcharrProvisionedAccount(
                daUserId,
                daUsername,
                $"synthetic-api-key-{call}",
                $"synthetic-xc-pass-{call}");
        }

        public Task DisableUserAsync(
            DispatcharrDisableUserRequest user,
            DispatcharrBackendConfig backend,
            CancellationToken cancellationToken = default)
        {
            Interlocked.Increment(ref _disableCalls);
            LastDisableRequest = user;
            LastDisableBackendId = backend.Id;
            if (NextDisableException is { } ex)
            {
                NextDisableException = null;
                throw ex;
            }

            return Task.CompletedTask;
        }
    }

    private sealed class UpsertTokenSpyStore(
        IGatewayStore inner,
        Action<CancellationToken> onUpsert) : IGatewayStore
    {
        public Task InitializeAsync(CancellationToken cancellationToken = default) => inner.InitializeAsync(cancellationToken);
        public Task<LiveTvUser?> FindAsync(string siloUserId, CancellationToken cancellationToken = default) => inner.FindAsync(siloUserId, cancellationToken);
        public Task<bool> BackfillUsernameAsync(string siloUserId, string username, CancellationToken cancellationToken = default) => inner.BackfillUsernameAsync(siloUserId, username, cancellationToken);
        public Task<IReadOnlyList<StoredUserSummary>> ListUsersAsync(CancellationToken cancellationToken = default) => inner.ListUsersAsync(cancellationToken);
        public Task<StoredUserSummary?> FindUserAsync(string siloUserId, CancellationToken cancellationToken = default) => inner.FindUserAsync(siloUserId, cancellationToken);
        public Task<StoredUserSecrets?> GetUserSecretsAsync(string siloUserId, CancellationToken cancellationToken = default) => inner.GetUserSecretsAsync(siloUserId, cancellationToken);
        public Task<StoredUserSummary> UpsertEnabledUserAsync(UpsertEnabledUserCommand command, CancellationToken cancellationToken = default)
        {
            onUpsert(cancellationToken);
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

    private sealed class RecordingCopySync : IProviderCopySync
    {
        public event EventHandler<ProviderListProfileChangedEventArgs>? ListProfileChanged { add { } remove { } }

        public event EventHandler<ProviderCopiesChangedEventArgs>? CopiesChanged { add { } remove { } }

        public ConcurrentQueue<string> RequestedBackends { get; } = new();

        public void RequestSync(string backendId) => RequestedBackends.Enqueue(backendId);

        public ProviderCopySyncStatus? GetStatus(string backendId) => null;
    }

    private sealed class RecordingUserSync : IProviderUserSync
    {
        public ConcurrentQueue<string> RequestedBackends { get; } = new();

        public void RequestSync(string backendId) => RequestedBackends.Enqueue(backendId);

        public Task<bool> SyncUsersAsync(
            IReadOnlyCollection<string> siloUserIds,
            TimeSpan timeout,
            CancellationToken cancellationToken = default) =>
            Task.FromResult(true);
    }

    private sealed class SettingsSpyStore(
        IGatewayStore inner,
        Action onGetSettings) : IGatewayStore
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
        public Task<GatewaySettings> GetSettingsAsync(CancellationToken cancellationToken = default)
        {
            onGetSettings();
            return inner.GetSettingsAsync(cancellationToken);
        }
        public Task<GatewaySettings> UpdateSettingsAsync(UpdateGatewaySettingsCommand command, CancellationToken cancellationToken = default) => inner.UpdateSettingsAsync(command, cancellationToken);
    }
}
