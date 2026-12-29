// SPDX-License-Identifier: AGPL-3.0-or-later
using System.Collections.Concurrent;
using System.Net;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using Dapper;
using Grainwave.LiveGateway.Auth;
using Grainwave.LiveGateway.Backends;
using Grainwave.LiveGateway.Dvr;
using Grainwave.LiveGateway.Endpoints;
using Grainwave.LiveGateway.Providers;
using Grainwave.LiveGateway.Provisioning;
using Grainwave.LiveGateway.Storage;
using Grainwave.LiveGateway.Streams;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;

namespace Grainwave.LiveGateway.Tests;

/// <summary>
/// Step 7b admin HTTP API contract for provider lists: response shapes, ETag round-trips,
/// coordinator-backed user/group/delete mutations, PutUser validation and post-commit sync,
/// problem codes, audit logging, and unchanged behavior without lists.
/// </summary>
public sealed class AdminApiProviderListTests : IDisposable
{
    private const int AdminPort = 18987;
    private const int PublicPort = 18986;
    private const string AdminToken = "provider-admin-token";

    private static readonly SiloAccount AdminAccount = new("7", "root", "admin", null);
    private static readonly DateTimeOffset RecordingStart = new(2026, 12, 28, 13, 0, 0, TimeSpan.Zero);
    private static readonly ConflictingRecordingSummary SampleConflict =
        new("main:5", "Big Game", 101, RecordingStart, RecordingStatuses.Scheduled, "Sports HD");

    private readonly string _tempDir;
    private readonly string _backendsFile;

    public AdminApiProviderListTests()
    {
        _tempDir = Path.Combine(
            Path.GetTempPath(),
            $"grainwave-admin-provider-tests-{Guid.NewGuid():N}");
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
                "channelProfileId": 1,
                "providers": [
                  {"id": "xtream", "name": "Xtream Live", "m3uAccountIds": [2]},
                  {"id": "bluefire", "name": "BlueFire", "m3uAccountIds": [4]}
                ]
              },
              {
                "id": "other",
                "name": "Secondary Dispatcharr",
                "baseUrl": "http://127.0.0.1:19192",
                "adminApiKeyFile": "/secrets/synthetic-admin-key",
                "channelProfileId": 1,
                "providers": [
                  {"id": "xtream", "name": "Xtream Live", "m3uAccountIds": [2]},
                  {"id": "primehub", "name": "PrimeHub", "m3uAccountIds": [3]}
                ]
              },
              {
                "id": "plain",
                "name": "Plain Dispatcharr",
                "baseUrl": "http://127.0.0.1:19193",
                "adminApiKeyFile": "/secrets/synthetic-admin-key",
                "channelProfileId": 1
              }
            ]
            """);
    }

    [Fact]
    public async Task BackendsUsersAndGroups_ExposeExactProviderFields_AndUnreadableListsAreEmptyArrays()
    {
        var provisioner = new FakeProvisioner();
        var recordings = new FakeRecordingCheck();
        using var factory = CreateFactory(provisioner, recordings);
        using var admin = CreateAdminClient(factory);

        // GET /backends: configured providers and [] on provider-less backend.
        using (var backendsRes = await admin.GetAsync("/admin/api/backends"))
        {
            Assert.Equal(HttpStatusCode.OK, backendsRes.StatusCode);
            using var doc = JsonDocument.Parse(await backendsRes.Content.ReadAsStringAsync());
            var backends = doc.RootElement.GetProperty("backends").EnumerateArray().ToDictionary(
                static b => b.GetProperty("id").GetString()!,
                static b => b);

            var mainProviders = backends["main"].GetProperty("providers");
            Assert.Equal(JsonValueKind.Array, mainProviders.ValueKind);
            Assert.Equal(2, mainProviders.GetArrayLength());
            Assert.Equal("xtream", mainProviders[0].GetProperty("id").GetString());
            Assert.Equal("Xtream Live", mainProviders[0].GetProperty("name").GetString());
            Assert.Equal("bluefire", mainProviders[1].GetProperty("id").GetString());
            Assert.Equal("BlueFire", mainProviders[1].GetProperty("name").GetString());

            var plainProviders = backends["plain"].GetProperty("providers");
            Assert.Equal(JsonValueKind.Array, plainProviders.ValueKind);
            Assert.Equal(0, plainProviders.GetArrayLength());
        }

        // POST /groups and PUT /groups/{id}: providers is null and ETag is quoted updatedAt.
        string groupId;
        string groupETag;
        using (var createGroup = await admin.PostAsJsonAsync(
                   "/admin/api/groups",
                   new { name = "Household", streamLimit = 3 }))
        {
            Assert.Equal(HttpStatusCode.Created, createGroup.StatusCode);
            using var doc = JsonDocument.Parse(await createGroup.Content.ReadAsStringAsync());
            var root = doc.RootElement;
            groupId = root.GetProperty("id").GetString()!;
            Assert.Equal(JsonValueKind.Null, root.GetProperty("providers").ValueKind);
            groupETag = $"\"{root.GetProperty("updatedAt").GetString()}\"";
            Assert.Equal(groupETag, createGroup.Headers.ETag?.ToString());
        }

        using (var updateGroup = await admin.PutAsJsonAsync(
                   $"/admin/api/groups/{groupId}",
                   new { name = "Household Renamed", streamLimit = 4 }))
        {
            Assert.Equal(HttpStatusCode.OK, updateGroup.StatusCode);
            using var doc = JsonDocument.Parse(await updateGroup.Content.ReadAsStringAsync());
            Assert.Equal(JsonValueKind.Null, doc.RootElement.GetProperty("providers").ValueKind);
            groupETag = $"\"{doc.RootElement.GetProperty("updatedAt").GetString()}\"";
            Assert.Equal(groupETag, updateGroup.Headers.ETag?.ToString());
        }

        // Enable Alice (inherits) and Bob (own list), both in group.
        using (var enableAlice = await admin.PutAsJsonAsync(
                   "/admin/api/users/42",
                   new { username = "alice", enabled = true, backendId = "main", streamLimit = 2, groupId }))
        {
            Assert.Equal(HttpStatusCode.OK, enableAlice.StatusCode);
            using var doc = JsonDocument.Parse(await enableAlice.Content.ReadAsStringAsync());
            Assert.Equal(JsonValueKind.Null, doc.RootElement.GetProperty("providers").ValueKind);
            Assert.Equal(JsonValueKind.Null, doc.RootElement.GetProperty("effectiveProviders").ValueKind);
            Assert.Equal("default", doc.RootElement.GetProperty("providerSource").GetString());
            Assert.False(doc.RootElement.GetProperty("syncPending").GetBoolean());
        }

        string bobETag;
        using (var enableBob = await admin.PutAsJsonAsync(
                   "/admin/api/users/43",
                   new { username = "bob", enabled = true, backendId = "main", streamLimit = 2, groupId }))
        {
            Assert.Equal(HttpStatusCode.OK, enableBob.StatusCode);
            bobETag = enableBob.Headers.ETag!.ToString();
        }

        // Set group list ["bluefire", "xtream"] -> Alice inherits it.
        using (var setGroupList = await SendPutWithIfMatchAsync(
                   admin,
                   $"/admin/api/groups/{groupId}/providers",
                   new { providers = new[] { "bluefire", "xtream" } },
                   groupETag))
        {
            Assert.Equal(HttpStatusCode.OK, setGroupList.StatusCode);
            using var doc = JsonDocument.Parse(await setGroupList.Content.ReadAsStringAsync());
            Assert.Equal(["bluefire", "xtream"], ReadStringArray(doc.RootElement.GetProperty("providers")));
            groupETag = setGroupList.Headers.ETag!.ToString();
            Assert.Equal($"\"{doc.RootElement.GetProperty("updatedAt").GetString()}\"", groupETag);
        }

        // Group change bumped Bob's updatedAt too, so the pre-group-change ETag is now stale (412).
        using (var staleBob = await SendPutWithIfMatchAsync(
                   admin,
                   "/admin/api/users/43/providers",
                   new { providers = new[] { "xtream" } },
                   bobETag))
        {
            Assert.Equal(HttpStatusCode.PreconditionFailed, staleBob.StatusCode);
            Assert.Equal(GatewayProblemCodes.PreconditionFailed, await ReadProblemCodeAsync(staleBob));
        }

        // Reload Bob's current ETag from GET /users, then set Bob's own list ["xtream"] -> wins over group.
        using (var usersRes = await admin.GetAsync("/admin/api/users"))
        {
            Assert.Equal(HttpStatusCode.OK, usersRes.StatusCode);
            using var doc = JsonDocument.Parse(await usersRes.Content.ReadAsStringAsync());
            var bobRow = doc.RootElement.GetProperty("users").EnumerateArray()
                .Single(static u => u.GetProperty("siloUserId").GetString() == "43");
            bobETag = $"\"{bobRow.GetProperty("updatedAt").GetString()}\"";
        }

        using (var setBobList = await SendPutWithIfMatchAsync(
                   admin,
                   "/admin/api/users/43/providers",
                   new { providers = new[] { "xtream" } },
                   bobETag))
        {
            Assert.Equal(HttpStatusCode.OK, setBobList.StatusCode);
            using var doc = JsonDocument.Parse(await setBobList.Content.ReadAsStringAsync());
            Assert.Equal(["xtream"], ReadStringArray(doc.RootElement.GetProperty("providers")));
            Assert.Equal(["xtream"], ReadStringArray(doc.RootElement.GetProperty("effectiveProviders")));
            Assert.Equal("user", doc.RootElement.GetProperty("providerSource").GetString());
        }

        // GET /users confirms Alice inherits group and Bob overrides.
        using (var usersRes = await admin.GetAsync("/admin/api/users"))
        {
            Assert.Equal(HttpStatusCode.OK, usersRes.StatusCode);
            using var doc = JsonDocument.Parse(await usersRes.Content.ReadAsStringAsync());
            var byId = doc.RootElement.GetProperty("users").EnumerateArray().ToDictionary(
                static u => u.GetProperty("siloUserId").GetString()!,
                static u => u);

            var alice = byId["42"];
            Assert.Equal(JsonValueKind.Null, alice.GetProperty("providers").ValueKind);
            Assert.Equal(["bluefire", "xtream"], ReadStringArray(alice.GetProperty("effectiveProviders")));
            Assert.Equal("group", alice.GetProperty("providerSource").GetString());

            var bob = byId["43"];
            Assert.Equal(["xtream"], ReadStringArray(bob.GetProperty("providers")));
            Assert.Equal(["xtream"], ReadStringArray(bob.GetProperty("effectiveProviders")));
            Assert.Equal("user", bob.GetProperty("providerSource").GetString());
        }

        // Unreadable stored lists in SQLite must show as [] (never null).
        var dbPath = Path.Combine(_tempDir, "grainwave.db");
        await using (var conn = new SqliteConnection($"Data Source={dbPath}"))
        {
            await conn.OpenAsync();
            await conn.ExecuteAsync(
                "UPDATE stream_groups SET provider_list = '[]' WHERE id = @Id;",
                new { Id = groupId });
            await conn.ExecuteAsync(
                "UPDATE users SET provider_list = 'not-json' WHERE silo_user_id = '43';");
        }

        using (var groupsRes = await admin.GetAsync("/admin/api/groups"))
        {
            Assert.Equal(HttpStatusCode.OK, groupsRes.StatusCode);
            using var doc = JsonDocument.Parse(await groupsRes.Content.ReadAsStringAsync());
            var group = Assert.Single(doc.RootElement.GetProperty("groups").EnumerateArray());
            Assert.Equal(JsonValueKind.Array, group.GetProperty("providers").ValueKind);
            Assert.Empty(ReadStringArray(group.GetProperty("providers")));
        }

        using (var usersRes = await admin.GetAsync("/admin/api/users"))
        {
            Assert.Equal(HttpStatusCode.OK, usersRes.StatusCode);
            using var doc = JsonDocument.Parse(await usersRes.Content.ReadAsStringAsync());
            var byId = doc.RootElement.GetProperty("users").EnumerateArray().ToDictionary(
                static u => u.GetProperty("siloUserId").GetString()!,
                static u => u);

            var alice = byId["42"];
            Assert.Equal(JsonValueKind.Null, alice.GetProperty("providers").ValueKind);
            Assert.Equal(JsonValueKind.Array, alice.GetProperty("effectiveProviders").ValueKind);
            Assert.Empty(ReadStringArray(alice.GetProperty("effectiveProviders")));
            Assert.Equal("group", alice.GetProperty("providerSource").GetString());

            var bob = byId["43"];
            Assert.Equal(JsonValueKind.Array, bob.GetProperty("providers").ValueKind);
            Assert.Empty(ReadStringArray(bob.GetProperty("providers")));
            Assert.Equal(JsonValueKind.Array, bob.GetProperty("effectiveProviders").ValueKind);
            Assert.Empty(ReadStringArray(bob.GetProperty("effectiveProviders")));
            Assert.Equal("user", bob.GetProperty("providerSource").GetString());
        }

        // Unknown stored provider id is returned as stored so the editor can drop it.
        await using (var conn = new SqliteConnection($"Data Source={dbPath}"))
        {
            await conn.OpenAsync();
            await conn.ExecuteAsync(
                "UPDATE users SET provider_list = '[\"removed-provider\"]' WHERE silo_user_id = '43';");
        }

        using (var usersRes = await admin.GetAsync("/admin/api/users"))
        {
            Assert.Equal(HttpStatusCode.OK, usersRes.StatusCode);
            using var doc = JsonDocument.Parse(await usersRes.Content.ReadAsStringAsync());
            var bob = doc.RootElement.GetProperty("users").EnumerateArray()
                .Single(static u => u.GetProperty("siloUserId").GetString() == "43");
            Assert.Equal(["removed-provider"], ReadStringArray(bob.GetProperty("providers")));
            Assert.Equal(["removed-provider"], ReadStringArray(bob.GetProperty("effectiveProviders")));
            Assert.Equal("user", bob.GetProperty("providerSource").GetString());
        }
    }

    [Fact]
    public async Task PutUserProviders_RoundTrip_ETag_Audit_AndSyncPending()
    {
        var provisioner = new FakeProvisioner();
        var recordings = new FakeRecordingCheck();
        using var factory = CreateFactory(provisioner, recordings);
        using var admin = CreateAdminClient(factory);

        string userETag;
        using (var enable = await admin.PutAsJsonAsync(
                   "/admin/api/users/42",
                   new { username = "alice", enabled = true, backendId = "main", streamLimit = 2 }))
        {
            Assert.Equal(HttpStatusCode.OK, enable.StatusCode);
            userETag = enable.Headers.ETag!.ToString();
        }

        var streams = factory.Services.GetRequiredService<ActiveStreamRegistry>();
        await using var activeStream = streams.TryRegister("42", 2).Registration!;

        // Set user list with matching ETag and X-Grainwave-Actor.
        using (var setReq = new HttpRequestMessage(HttpMethod.Put, "/admin/api/users/42/providers")
               {
                   Content = JsonContent.Create(new { providers = new[] { "bluefire", "xtream" } }),
               })
        {
            setReq.Headers.TryAddWithoutValidation("If-Match", userETag);
            setReq.Headers.TryAddWithoutValidation(AdminEndpoints.AdminActorHeaderName, "plugin-alice");
            using var setRes = await admin.SendAsync(setReq);
            Assert.Equal(HttpStatusCode.OK, setRes.StatusCode);
            var newETag = setRes.Headers.ETag!.ToString();
            Assert.NotEqual(userETag, newETag);

            using var doc = JsonDocument.Parse(await setRes.Content.ReadAsStringAsync());
            var root = doc.RootElement;
            Assert.Equal(["bluefire", "xtream"], ReadStringArray(root.GetProperty("providers")));
            Assert.Equal(["bluefire", "xtream"], ReadStringArray(root.GetProperty("effectiveProviders")));
            Assert.Equal("user", root.GetProperty("providerSource").GetString());
            Assert.Equal(1, root.GetProperty("revocationEpoch").GetInt32());
            Assert.False(root.GetProperty("syncPending").GetBoolean());
            Assert.Equal($"\"{root.GetProperty("updatedAt").GetString()}\"", newETag);
            userETag = newETag;
        }

        Assert.True(activeStream.IsCancellationRequested);

        // Audit records user.provider_list_set with actor and reportedActor.
        using (var auditRes = await admin.GetAsync("/admin/api/audit?limit=5"))
        {
            Assert.Equal(HttpStatusCode.OK, auditRes.StatusCode);
            using var doc = JsonDocument.Parse(await auditRes.Content.ReadAsStringAsync());
            var latest = doc.RootElement.GetProperty("entries")[0];
            Assert.Equal("user.provider_list_set", latest.GetProperty("action").GetString());
            Assert.Equal("root", latest.GetProperty("actor").GetString());
            Assert.Equal("plugin-alice", latest.GetProperty("reportedActor").GetString());
            Assert.Equal("42", latest.GetProperty("target").GetString());
        }

        // Clear user list with {"providers": null} using updated ETag.
        using (var clearRes = await SendPutWithIfMatchAsync(
                   admin,
                   "/admin/api/users/42/providers",
                   new { providers = (string[]?)null },
                   userETag))
        {
            Assert.Equal(HttpStatusCode.OK, clearRes.StatusCode);
            using var doc = JsonDocument.Parse(await clearRes.Content.ReadAsStringAsync());
            Assert.Equal(JsonValueKind.Null, doc.RootElement.GetProperty("providers").ValueKind);
            Assert.Equal(JsonValueKind.Null, doc.RootElement.GetProperty("effectiveProviders").ValueKind);
            Assert.Equal("default", doc.RootElement.GetProperty("providerSource").GetString());
            Assert.Equal(2, doc.RootElement.GetProperty("revocationEpoch").GetInt32());
            Assert.False(doc.RootElement.GetProperty("syncPending").GetBoolean());
        }

        // GET /users surfaces syncPending: true when synced_provider_list lags effective list.
        var syncStore = factory.Services.GetRequiredService<IUserProviderSyncStore>();
        string etagBeforePending;
        using (var usersBefore = await admin.GetAsync("/admin/api/users"))
        {
            etagBeforePending = usersBefore.Headers.ETag!.ToString();
        }

        await syncStore.MarkUserProviderSyncUnknownAsync("42");

        using (var usersAfter = await admin.GetAsync("/admin/api/users"))
        {
            Assert.Equal(HttpStatusCode.OK, usersAfter.StatusCode);
            Assert.NotEqual(etagBeforePending, usersAfter.Headers.ETag!.ToString());
            using var doc = JsonDocument.Parse(await usersAfter.Content.ReadAsStringAsync());
            var user = Assert.Single(doc.RootElement.GetProperty("users").EnumerateArray());
            Assert.True(user.GetProperty("syncPending").GetBoolean());
        }
    }

    [Fact]
    public async Task PutGroupProviders_AffectsOnlyInheritingMembers_AndWritesAudit()
    {
        var provisioner = new FakeProvisioner();
        var recordings = new FakeRecordingCheck();
        using var factory = CreateFactory(provisioner, recordings);
        using var admin = CreateAdminClient(factory);

        string groupId;
        string groupETag;
        using (var createGroup = await admin.PostAsJsonAsync(
                   "/admin/api/groups",
                   new { name = "Family", streamLimit = 4 }))
        {
            Assert.Equal(HttpStatusCode.Created, createGroup.StatusCode);
            using var doc = JsonDocument.Parse(await createGroup.Content.ReadAsStringAsync());
            groupId = doc.RootElement.GetProperty("id").GetString()!;
            groupETag = createGroup.Headers.ETag!.ToString();
        }

        using (var res = await admin.PutAsJsonAsync(
                   "/admin/api/users/42",
                   new { username = "alice", enabled = true, backendId = "main", streamLimit = 2, groupId }))
        {
            Assert.Equal(HttpStatusCode.OK, res.StatusCode);
        }

        string bobETag;
        using (var res = await admin.PutAsJsonAsync(
                   "/admin/api/users/43",
                   new { username = "bob", enabled = true, backendId = "main", streamLimit = 2, groupId }))
        {
            Assert.Equal(HttpStatusCode.OK, res.StatusCode);
            bobETag = res.Headers.ETag!.ToString();
        }

        using (var setBob = await SendPutWithIfMatchAsync(
                   admin,
                   "/admin/api/users/43/providers",
                   new { providers = new[] { "bluefire" } },
                   bobETag))
        {
            Assert.Equal(HttpStatusCode.OK, setBob.StatusCode);
        }

        var streams = factory.Services.GetRequiredService<ActiveStreamRegistry>();
        await using var aliceStream = streams.TryRegister("42", 2).Registration!;
        await using var bobStream = streams.TryRegister("43", 2).Registration!;

        using (var req = new HttpRequestMessage(HttpMethod.Put, $"/admin/api/groups/{groupId}/providers")
               {
                   Content = JsonContent.Create(new { providers = new[] { "xtream" } }),
               })
        {
            req.Headers.TryAddWithoutValidation("If-Match", groupETag);
            req.Headers.TryAddWithoutValidation(AdminEndpoints.AdminActorHeaderName, "plugin-family");
            using var res = await admin.SendAsync(req);
            Assert.Equal(HttpStatusCode.OK, res.StatusCode);
            var updatedETag = res.Headers.ETag!.ToString();
            Assert.NotEqual(groupETag, updatedETag);
            using var doc = JsonDocument.Parse(await res.Content.ReadAsStringAsync());
            Assert.Equal(["xtream"], ReadStringArray(doc.RootElement.GetProperty("providers")));
            Assert.Equal($"\"{doc.RootElement.GetProperty("updatedAt").GetString()}\"", updatedETag);
        }

        Assert.True(aliceStream.IsCancellationRequested);
        Assert.False(bobStream.IsCancellationRequested);

        var store = factory.Services.GetRequiredService<IGatewayStore>();
        var alice = (await store.FindUserAsync("42"))!;
        var bob = (await store.FindUserAsync("43"))!;
        Assert.Equal(1, alice.RevocationEpoch);
        Assert.Equal(ProviderList.Create(["xtream"]), alice.EffectiveProviderList);
        Assert.Equal(1, bob.RevocationEpoch); // unchanged from Bob's own list set
        Assert.Equal(ProviderList.Create(["bluefire"]), bob.EffectiveProviderList);

        using var auditRes = await admin.GetAsync("/admin/api/audit?limit=5");
        using var auditDoc = JsonDocument.Parse(await auditRes.Content.ReadAsStringAsync());
        var latest = auditDoc.RootElement.GetProperty("entries")[0];
        Assert.Equal("group.provider_list_set", latest.GetProperty("action").GetString());
        Assert.Equal("root", latest.GetProperty("actor").GetString());
        Assert.Equal("plugin-family", latest.GetProperty("reportedActor").GetString());
        Assert.Equal(groupId, latest.GetProperty("target").GetString());
    }

    [Fact]
    public async Task PutProviders_ErrorsReturnContractCodes_AndChangeNothing()
    {
        var provisioner = new FakeProvisioner();
        var recordings = new FakeRecordingCheck();
        using var factory = CreateFactory(provisioner, recordings);
        using var admin = CreateAdminClient(factory);

        string groupId;
        string groupETag;
        using (var createGroup = await admin.PostAsJsonAsync(
                   "/admin/api/groups",
                   new { name = "Pool", streamLimit = 3 }))
        {
            using var doc = JsonDocument.Parse(await createGroup.Content.ReadAsStringAsync());
            groupId = doc.RootElement.GetProperty("id").GetString()!;
            groupETag = createGroup.Headers.ETag!.ToString();
        }

        string aliceETag;
        using (var enableAlice = await admin.PutAsJsonAsync(
                   "/admin/api/users/42",
                   new { username = "alice", enabled = true, backendId = "main", streamLimit = 2, groupId }))
        {
            aliceETag = enableAlice.Headers.ETag!.ToString();
        }

        string plainETag;
        using (var enablePlain = await admin.PutAsJsonAsync(
                   "/admin/api/users/44",
                   new { username = "plain-user", enabled = true, backendId = "plain", streamLimit = 2 }))
        {
            plainETag = enablePlain.Headers.ETag!.ToString();
        }

        var store = factory.Services.GetRequiredService<IGatewayStore>();
        var streams = factory.Services.GetRequiredService<ActiveStreamRegistry>();
        await using var aliceStream = streams.TryRegister("42", 2).Registration!;
        var aliceBefore = await store.FindUserAsync("42");
        var groupBefore = await store.FindGroupAsync(groupId);
        var auditCountBefore = (await store.ListAuditAsync(50)).Count;

        // Missing If-Match -> 428 precondition_required.
        foreach (var path in new[] { "/admin/api/users/42/providers", $"/admin/api/groups/{groupId}/providers" })
        {
            using var noIfMatch = await admin.PutAsJsonAsync(path, new { providers = new[] { "bluefire" } });
            Assert.Equal(HttpStatusCode.PreconditionRequired, noIfMatch.StatusCode);
            Assert.Equal(GatewayProblemCodes.PreconditionRequired, await ReadProblemCodeAsync(noIfMatch));
        }

        // Stale or weak If-Match -> 412 precondition_failed.
        foreach (var (path, tag) in new[]
                 {
                     ("/admin/api/users/42/providers", "\"stale\""),
                     ("/admin/api/users/42/providers", $"W/{aliceETag}"),
                     ($"/admin/api/groups/{groupId}/providers", "\"stale\""),
                     ($"/admin/api/groups/{groupId}/providers", $"W/{groupETag}"),
                 })
        {
            using var stale = await SendPutWithIfMatchAsync(admin, path, new { providers = new[] { "bluefire" } }, tag);
            Assert.Equal(HttpStatusCode.PreconditionFailed, stale.StatusCode);
            Assert.Equal(GatewayProblemCodes.PreconditionFailed, await ReadProblemCodeAsync(stale));
        }

        // Malformed JSON -> 400 invalid_request.
        foreach (var (path, tag) in new[]
                 {
                     ("/admin/api/users/42/providers", aliceETag),
                     ($"/admin/api/groups/{groupId}/providers", groupETag),
                 })
        {
            using var malformed = await SendRawPutWithIfMatchAsync(admin, path, "{bad-json", tag);
            Assert.Equal(HttpStatusCode.BadRequest, malformed.StatusCode);
            Assert.Equal(GatewayProblemCodes.InvalidRequest, await ReadProblemCodeAsync(malformed));
        }

        // Missing key, wrong type, empty array, duplicate, blank, unknown id -> 400 invalid_providers.
        string[] invalidBodies =
        [
            "{}",
            "null",
            "[]",
            """{"providers":"bluefire"}""",
            """{"providers":123}""",
            """{"providers":[]}""",
            """{"providers":[123]}""",
            """{"providers":[null]}""",
            """{"providers":[""]}""",
            """{"providers":[" bluefire "]}""",
            """{"providers":["bluefire","bluefire"]}""",
            """{"providers":["does-not-exist"]}""",
        ];

        foreach (var rawBody in invalidBodies)
        {
            using var badUser = await SendRawPutWithIfMatchAsync(admin, "/admin/api/users/42/providers", rawBody, aliceETag);
            Assert.Equal(HttpStatusCode.BadRequest, badUser.StatusCode);
            Assert.Equal(GatewayProblemCodes.InvalidProviders, await ReadProblemCodeAsync(badUser));

            using var badGroup = await SendRawPutWithIfMatchAsync(admin, $"/admin/api/groups/{groupId}/providers", rawBody, groupETag);
            Assert.Equal(HttpStatusCode.BadRequest, badGroup.StatusCode);
            Assert.Equal(GatewayProblemCodes.InvalidProviders, await ReadProblemCodeAsync(badGroup));
        }

        // Provider-less backend -> 400 invalid_providers (never invalid_request).
        using (var plainList = await SendPutWithIfMatchAsync(
                   admin,
                   "/admin/api/users/44/providers",
                   new { providers = new[] { "xtream" } },
                   plainETag))
        {
            Assert.Equal(HttpStatusCode.BadRequest, plainList.StatusCode);
            Assert.Equal(GatewayProblemCodes.InvalidProviders, await ReadProblemCodeAsync(plainList));
        }

        // Not found -> 404 with existing codes (not_found for user, group_not_found for group).
        using (var missingUser = await SendPutWithIfMatchAsync(
                   admin,
                   "/admin/api/users/999/providers",
                   new { providers = new[] { "bluefire" } },
                   "*"))
        {
            Assert.Equal(HttpStatusCode.NotFound, missingUser.StatusCode);
            Assert.Equal(GatewayProblemCodes.NotFound, await ReadProblemCodeAsync(missingUser));
        }

        using (var missingGroup = await SendPutWithIfMatchAsync(
                   admin,
                   "/admin/api/groups/missing-group/providers",
                   new { providers = new[] { "bluefire" } },
                   "*"))
        {
            Assert.Equal(HttpStatusCode.NotFound, missingGroup.StatusCode);
            Assert.Equal(GatewayProblemCodes.GroupNotFound, await ReadProblemCodeAsync(missingGroup));
        }

        // 409 recordings_conflict with exact recordings shape on both user and group routes.
        recordings.Results["42"] = ProviderListRecordingCheckResult.Ok([SampleConflict]);
        foreach (var (path, tag) in new[]
                 {
                     ("/admin/api/users/42/providers", aliceETag),
                     ($"/admin/api/groups/{groupId}/providers", groupETag),
                 })
        {
            using var conflict = await SendPutWithIfMatchAsync(
                admin,
                path,
                new { providers = new[] { "bluefire" } },
                tag);
            Assert.Equal(HttpStatusCode.Conflict, conflict.StatusCode);
            Assert.Equal(GatewayProblem.ContentType, conflict.Content.Headers.ContentType?.MediaType);

            using var doc = JsonDocument.Parse(await conflict.Content.ReadAsStringAsync());
            var root = doc.RootElement;
            Assert.Equal(GatewayProblemCodes.RecordingsConflict, root.GetProperty("code").GetString());
            Assert.Equal("urn:grainwave:problem:recordings_conflict", root.GetProperty("type").GetString());
            Assert.Equal(409, root.GetProperty("status").GetInt32());

            var rec = Assert.Single(root.GetProperty("recordings").EnumerateArray());
            Assert.Equal("main:5", rec.GetProperty("id").GetString());
            Assert.Equal("42", rec.GetProperty("userId").GetString());
            Assert.Equal("alice", rec.GetProperty("username").GetString());
            Assert.Equal("Big Game", rec.GetProperty("title").GetString());
            Assert.Equal("Sports HD", rec.GetProperty("channelName").GetString());
            Assert.Equal(RecordingStart, rec.GetProperty("startTime").GetDateTimeOffset());
            Assert.Equal(RecordingStatuses.Scheduled, rec.GetProperty("state").GetString());
        }

        // 503 backend_unavailable when recordings cannot be checked.
        recordings.Results["42"] = ProviderListRecordingCheckResult.Unavailable;
        foreach (var (path, tag) in new[]
                 {
                     ("/admin/api/users/42/providers", aliceETag),
                     ($"/admin/api/groups/{groupId}/providers", groupETag),
                 })
        {
            using var unavailable = await SendPutWithIfMatchAsync(
                admin,
                path,
                new { providers = new[] { "bluefire" } },
                tag);
            Assert.Equal(HttpStatusCode.ServiceUnavailable, unavailable.StatusCode);
            Assert.Equal(GatewayProblemCodes.BackendUnavailable, await ReadProblemCodeAsync(unavailable));
        }

        // Nothing changed on any non-200.
        Assert.Equal(aliceBefore, await store.FindUserAsync("42"));
        Assert.Equal(groupBefore, await store.FindGroupAsync(groupId));
        Assert.Equal(auditCountBefore, (await store.ListAuditAsync(50)).Count);
        Assert.False(aliceStream.IsCancellationRequested);
    }

    [Fact]
    public async Task PutUserGroup_UsesCoordinator_AndLeavesNoListBehaviorUnchanged()
    {
        var provisioner = new FakeProvisioner();
        var recordings = new FakeRecordingCheck();
        using var factory = CreateFactory(provisioner, recordings);
        using var admin = CreateAdminClient(factory);

        string limitedGroupId;
        string plainGroupId;
        using (var g1 = await admin.PostAsJsonAsync("/admin/api/groups", new { name = "BlueFire Only", streamLimit = 3 }))
        {
            using var doc = JsonDocument.Parse(await g1.Content.ReadAsStringAsync());
            limitedGroupId = doc.RootElement.GetProperty("id").GetString()!;
            using var set = await SendPutWithIfMatchAsync(
                admin,
                $"/admin/api/groups/{limitedGroupId}/providers",
                new { providers = new[] { "bluefire" } },
                g1.Headers.ETag!.ToString());
            Assert.Equal(HttpStatusCode.OK, set.StatusCode);
        }

        using (var g2 = await admin.PostAsJsonAsync("/admin/api/groups", new { name = "Unrestricted", streamLimit = 3 }))
        {
            using var doc = JsonDocument.Parse(await g2.Content.ReadAsStringAsync());
            plainGroupId = doc.RootElement.GetProperty("id").GetString()!;
        }

        using (var res = await admin.PutAsJsonAsync(
                   "/admin/api/users/42",
                   new { username = "alice", enabled = true, backendId = "main", streamLimit = 2 }))
        {
            Assert.Equal(HttpStatusCode.OK, res.StatusCode);
        }

        using (var res = await admin.PutAsJsonAsync(
                   "/admin/api/users/44",
                   new { username = "plain-user", enabled = true, backendId = "plain", streamLimit = 2 }))
        {
            Assert.Equal(HttpStatusCode.OK, res.StatusCode);
        }

        var streams = factory.Services.GetRequiredService<ActiveStreamRegistry>();
        await using var aliceStream = streams.TryRegister("42", 2).Registration!;
        var ensureCallsBefore = provisioner.EnsureCalls;

        // No-list group move: no stream cancel, no epoch bump, no recording check, no Dispatcharr call.
        using (var moveNoList = await admin.PutAsJsonAsync(
                   "/admin/api/users/42/group",
                   new { groupId = plainGroupId }))
        {
            Assert.Equal(HttpStatusCode.OK, moveNoList.StatusCode);
            using var doc = JsonDocument.Parse(await moveNoList.Content.ReadAsStringAsync());
            Assert.Equal(0, doc.RootElement.GetProperty("revocationEpoch").GetInt32());
            Assert.Equal("default", doc.RootElement.GetProperty("providerSource").GetString());
        }

        Assert.False(aliceStream.IsCancellationRequested);
        Assert.Equal(ensureCallsBefore, provisioner.EnsureCalls);
        Assert.Empty(recordings.Calls);

        // Moving user on provider-less backend to limited group -> 400 invalid_providers.
        using (var invalidMove = await admin.PutAsJsonAsync(
                   "/admin/api/users/44/group",
                   new { groupId = limitedGroupId }))
        {
            Assert.Equal(HttpStatusCode.BadRequest, invalidMove.StatusCode);
            Assert.Equal(GatewayProblemCodes.InvalidProviders, await ReadProblemCodeAsync(invalidMove));
        }

        // Moving user with conflicting recording to limited group -> 409 recordings_conflict.
        recordings.Results["42"] = ProviderListRecordingCheckResult.Ok([SampleConflict]);
        using (var conflictMove = await admin.PutAsJsonAsync(
                   "/admin/api/users/42/group",
                   new { groupId = limitedGroupId }))
        {
            Assert.Equal(HttpStatusCode.Conflict, conflictMove.StatusCode);
            Assert.Equal(GatewayProblemCodes.RecordingsConflict, await ReadProblemCodeAsync(conflictMove));
        }

        Assert.False(aliceStream.IsCancellationRequested);

        // Clear conflict -> move to limited group succeeds, bumps epoch, cancels stream.
        recordings.Results.Clear();
        using (var okMove = await admin.PutAsJsonAsync(
                   "/admin/api/users/42/group",
                   new { groupId = limitedGroupId }))
        {
            Assert.Equal(HttpStatusCode.OK, okMove.StatusCode);
            using var doc = JsonDocument.Parse(await okMove.Content.ReadAsStringAsync());
            Assert.Equal(1, doc.RootElement.GetProperty("revocationEpoch").GetInt32());
            Assert.Equal(["bluefire"], ReadStringArray(doc.RootElement.GetProperty("effectiveProviders")));
            Assert.Equal("group", doc.RootElement.GetProperty("providerSource").GetString());
        }

        Assert.True(aliceStream.IsCancellationRequested);
    }

    [Fact]
    public async Task PutUser_ValidatesGroupBackendAndReenableChanges_BeforeAnyProvisioningOrRevocation()
    {
        var provisioner = new FakeProvisioner();
        var recordings = new FakeRecordingCheck();
        using var factory = CreateFactory(provisioner, recordings);
        using var admin = CreateAdminClient(factory);

        string bluefireGroupId;
        string xtreamGroupId;
        using (var g1 = await admin.PostAsJsonAsync("/admin/api/groups", new { name = "BlueFire", streamLimit = 3 }))
        {
            using var doc = JsonDocument.Parse(await g1.Content.ReadAsStringAsync());
            bluefireGroupId = doc.RootElement.GetProperty("id").GetString()!;
            using var set = await SendPutWithIfMatchAsync(
                admin,
                $"/admin/api/groups/{bluefireGroupId}/providers",
                new { providers = new[] { "bluefire" } },
                g1.Headers.ETag!.ToString());
            Assert.Equal(HttpStatusCode.OK, set.StatusCode);
        }

        using (var g2 = await admin.PostAsJsonAsync("/admin/api/groups", new { name = "Xtream", streamLimit = 3 }))
        {
            using var doc = JsonDocument.Parse(await g2.Content.ReadAsStringAsync());
            xtreamGroupId = doc.RootElement.GetProperty("id").GetString()!;
            using var set = await SendPutWithIfMatchAsync(
                admin,
                $"/admin/api/groups/{xtreamGroupId}/providers",
                new { providers = new[] { "xtream" } },
                g2.Headers.ETag!.ToString());
            Assert.Equal(HttpStatusCode.OK, set.StatusCode);
        }

        // New user into limited group on provider-less backend -> 400 invalid_providers, no provisioner call.
        using (var badPlain = await admin.PutAsJsonAsync(
                   "/admin/api/users/50",
                   new { username = "newbie", enabled = true, backendId = "plain", streamLimit = 2, groupId = bluefireGroupId }))
        {
            Assert.Equal(HttpStatusCode.BadRequest, badPlain.StatusCode);
            Assert.Equal(GatewayProblemCodes.InvalidProviders, await ReadProblemCodeAsync(badPlain));
        }

        // New user into group whose provider "other" does not know -> 400 invalid_providers, no provisioner call.
        using (var badOther = await admin.PutAsJsonAsync(
                   "/admin/api/users/50",
                   new { username = "newbie", enabled = true, backendId = "other", streamLimit = 2, groupId = bluefireGroupId }))
        {
            Assert.Equal(HttpStatusCode.BadRequest, badOther.StatusCode);
            Assert.Equal(GatewayProblemCodes.InvalidProviders, await ReadProblemCodeAsync(badOther));
        }

        Assert.Equal(0, provisioner.EnsureCalls);

        // Enable Alice on "main" with no group, then move her to BlueFire group via PUT /users/42.
        using (var enableAlice = await admin.PutAsJsonAsync(
                   "/admin/api/users/42",
                   new { username = "alice", enabled = true, backendId = "main", streamLimit = 2 }))
        {
            Assert.Equal(HttpStatusCode.OK, enableAlice.StatusCode);
        }

        var streams = factory.Services.GetRequiredService<ActiveStreamRegistry>();
        await using var stream1 = streams.TryRegister("42", 2).Registration!;

        // Conflicting recording on same-backend group change via PUT /users/42 -> 409, nothing changed.
        recordings.Results["42"] = ProviderListRecordingCheckResult.Ok([SampleConflict]);
        using (var conflictGroup = await admin.PutAsJsonAsync(
                   "/admin/api/users/42",
                   new { username = "alice", enabled = true, backendId = "main", streamLimit = 2, groupId = bluefireGroupId }))
        {
            Assert.Equal(HttpStatusCode.Conflict, conflictGroup.StatusCode);
            Assert.Equal(GatewayProblemCodes.RecordingsConflict, await ReadProblemCodeAsync(conflictGroup));
        }

        Assert.False(stream1.IsCancellationRequested);

        // Clear conflict -> same-backend group change via PUT /users/42 succeeds, bumps epoch, cancels stream.
        recordings.Results.Clear();
        using (var okGroup = await admin.PutAsJsonAsync(
                   "/admin/api/users/42",
                   new { username = "alice", enabled = true, backendId = "main", streamLimit = 2, groupId = bluefireGroupId }))
        {
            Assert.Equal(HttpStatusCode.OK, okGroup.StatusCode);
            using var doc = JsonDocument.Parse(await okGroup.Content.ReadAsStringAsync());
            Assert.Equal(1, doc.RootElement.GetProperty("revocationEpoch").GetInt32());
            Assert.Equal(["bluefire"], ReadStringArray(doc.RootElement.GetProperty("effectiveProviders")));
            Assert.Equal("group", doc.RootElement.GetProperty("providerSource").GetString());
        }

        Assert.True(stream1.IsCancellationRequested);

        // Backend switch to "other" while keeping BlueFire group (not on "other") -> 400 invalid_providers,
        // before any provisioning or revocation.
        var ensureBeforeSwitch = provisioner.EnsureCalls;
        var disableBeforeSwitch = provisioner.DisableCalls;
        await using var stream2 = streams.TryRegister("42", 2).Registration!;

        using (var badSwitch = await admin.PutAsJsonAsync(
                   "/admin/api/users/42",
                   new { username = "alice", enabled = true, backendId = "other", streamLimit = 2 }))
        {
            Assert.Equal(HttpStatusCode.BadRequest, badSwitch.StatusCode);
            Assert.Equal(GatewayProblemCodes.InvalidProviders, await ReadProblemCodeAsync(badSwitch));
        }

        Assert.Equal(ensureBeforeSwitch, provisioner.EnsureCalls);
        Assert.Equal(disableBeforeSwitch, provisioner.DisableCalls);
        Assert.False(stream2.IsCancellationRequested);

        // Backend switch to "other" with Xtream group when recording conflicts -> 409, no provisioning/revocation.
        recordings.Results["42"] = ProviderListRecordingCheckResult.Ok([SampleConflict with { Id = "other:9" }]);
        using (var conflictSwitch = await admin.PutAsJsonAsync(
                   "/admin/api/users/42",
                   new { username = "alice", enabled = true, backendId = "other", streamLimit = 2, groupId = xtreamGroupId }))
        {
            Assert.Equal(HttpStatusCode.Conflict, conflictSwitch.StatusCode);
            Assert.Equal(GatewayProblemCodes.RecordingsConflict, await ReadProblemCodeAsync(conflictSwitch));
        }

        Assert.Equal(ensureBeforeSwitch, provisioner.EnsureCalls);
        Assert.Equal(disableBeforeSwitch, provisioner.DisableCalls);
        Assert.False(stream2.IsCancellationRequested);

        // Clear conflict -> backend switch to "other" with Xtream group succeeds, bumps epoch, cancels stream, revokes "main".
        recordings.Results.Clear();
        using (var okSwitch = await admin.PutAsJsonAsync(
                   "/admin/api/users/42",
                   new { username = "alice", enabled = true, backendId = "other", streamLimit = 2, groupId = xtreamGroupId }))
        {
            Assert.Equal(HttpStatusCode.OK, okSwitch.StatusCode);
            using var doc = JsonDocument.Parse(await okSwitch.Content.ReadAsStringAsync());
            Assert.Equal("other", doc.RootElement.GetProperty("backendId").GetString());
            Assert.Equal(2, doc.RootElement.GetProperty("revocationEpoch").GetInt32());
            Assert.Equal(["xtream"], ReadStringArray(doc.RootElement.GetProperty("effectiveProviders")));
            Assert.False(doc.RootElement.GetProperty("syncPending").GetBoolean());
        }

        Assert.True(stream2.IsCancellationRequested);
        Assert.Equal(ensureBeforeSwitch + 1, provisioner.EnsureCalls);
        Assert.Equal(disableBeforeSwitch + 1, provisioner.DisableCalls);

        // Disable Alice, then try re-enabling on "plain" while still in Xtream group -> 400 invalid_providers, no ensure call.
        using (var disable = await admin.PutAsJsonAsync(
                   "/admin/api/users/42",
                   new { enabled = false }))
        {
            Assert.Equal(HttpStatusCode.OK, disable.StatusCode);
        }

        var ensureBeforeReenable = provisioner.EnsureCalls;
        using (var badReenable = await admin.PutAsJsonAsync(
                   "/admin/api/users/42",
                   new { username = "alice", enabled = true, backendId = "plain", streamLimit = 2 }))
        {
            Assert.Equal(HttpStatusCode.BadRequest, badReenable.StatusCode);
            Assert.Equal(GatewayProblemCodes.InvalidProviders, await ReadProblemCodeAsync(badReenable));
        }

        Assert.Equal(ensureBeforeReenable, provisioner.EnsureCalls);
    }

    [Fact]
    public async Task DeleteGroup_UsesCoordinator_AndDeletesEmptyGroupWithProviderList()
    {
        var provisioner = new FakeProvisioner();
        var recordings = new FakeRecordingCheck();
        using var factory = CreateFactory(provisioner, recordings);
        using var admin = CreateAdminClient(factory);

        string groupId;
        using (var create = await admin.PostAsJsonAsync("/admin/api/groups", new { name = "Temp", streamLimit = 2 }))
        {
            using var doc = JsonDocument.Parse(await create.Content.ReadAsStringAsync());
            groupId = doc.RootElement.GetProperty("id").GetString()!;
            using var set = await SendPutWithIfMatchAsync(
                admin,
                $"/admin/api/groups/{groupId}/providers",
                new { providers = new[] { "bluefire" } },
                create.Headers.ETag!.ToString());
            Assert.Equal(HttpStatusCode.OK, set.StatusCode);
        }

        using (var del = await admin.DeleteAsync($"/admin/api/groups/{groupId}"))
        {
            Assert.Equal(HttpStatusCode.NoContent, del.StatusCode);
        }

        using (var delAgain = await admin.DeleteAsync($"/admin/api/groups/{groupId}"))
        {
            Assert.Equal(HttpStatusCode.NotFound, delAgain.StatusCode);
            Assert.Equal(GatewayProblemCodes.GroupNotFound, await ReadProblemCodeAsync(delAgain));
        }
    }

    [Fact]
    public async Task PutUser_MetadataOnlyWithProviderListAndLimitChange_DefersSyncToBackgroundAndWaitsUpTo4Seconds()
    {
        var clock = new MutableTimeProvider(ProviderListHarness.StartUtc);
        var provisioner = new FakeProvisioner();
        var recordings = new FakeRecordingCheck();
        using var factory = CreateFactory(provisioner, recordings, clock);
        using var admin = CreateAdminClient(factory);

        string bluefireGroupId;
        using (var create = await admin.PostAsJsonAsync("/admin/api/groups", new { name = "BlueFire", streamLimit = 4 }))
        {
            using var doc = JsonDocument.Parse(await create.Content.ReadAsStringAsync());
            bluefireGroupId = doc.RootElement.GetProperty("id").GetString()!;
            using var set = await SendPutWithIfMatchAsync(
                admin,
                $"/admin/api/groups/{bluefireGroupId}/providers",
                new { providers = new[] { "bluefire" } },
                create.Headers.ETag!.ToString());
            Assert.Equal(HttpStatusCode.OK, set.StatusCode);
        }

        using (var enable = await admin.PutAsJsonAsync(
                   "/admin/api/users/42",
                   new { username = "alice", enabled = true, backendId = "main", streamLimit = 2 }))
        {
            Assert.Equal(HttpStatusCode.OK, enable.StatusCode);
        }

        var streams = factory.Services.GetRequiredService<ActiveStreamRegistry>();
        await using var activeStream = streams.TryRegister("42", 2).Registration!;

        var syncEntered = new TaskCompletionSource<DispatcharrEnsureUserRequest>(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseSync = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        provisioner.OnEnsureWithTokenAsync = async (req, ct) =>
        {
            syncEntered.TrySetResult(req);
            await releaseSync.Task.WaitAsync(ct);
        };

        // Change BOTH group (provider list) AND streamLimit in one metadata-only PUT.
        // The request must not push the list synchronously under the user lock; it must commit,
        // cancel streams, and wait up to 4 s for the background user sync after releasing the lock.
        var syncDeadline = clock.GetUtcNow() + TimeSpan.FromSeconds(4);
        var putTask = admin.PutAsJsonAsync(
            "/admin/api/users/42",
            new { username = "alice", enabled = true, backendId = "main", streamLimit = 4, groupId = bluefireGroupId });

        var backgroundReq = await syncEntered.Task.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.True(backgroundReq.KeepCredentials);
        Assert.Equal(4, backgroundReq.StreamLimit);
        Assert.Equal(ProviderList.Create(["bluefire"]), backgroundReq.EffectiveProviderList);

        // Wait for WaitForUserSyncAsync to arm its 4-second deadline timer, then advance past it.
        var waitUntil = DateTimeOffset.UtcNow.AddSeconds(5);
        while (!clock.HasTimerAt(syncDeadline) && DateTimeOffset.UtcNow < waitUntil)
        {
            await Task.Delay(10);
        }

        Assert.True(clock.HasTimerAt(syncDeadline));
        clock.Advance(TimeSpan.FromSeconds(4));

        using var response = await putTask.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        using (var doc = JsonDocument.Parse(await response.Content.ReadAsStringAsync()))
        {
            Assert.Equal(4, doc.RootElement.GetProperty("streamLimit").GetInt32());
            Assert.Equal(1, doc.RootElement.GetProperty("revocationEpoch").GetInt32());
            Assert.Equal(["bluefire"], ReadStringArray(doc.RootElement.GetProperty("effectiveProviders")));
            Assert.True(doc.RootElement.GetProperty("syncPending").GetBoolean());
        }

        Assert.True(activeStream.IsCancellationRequested);

        // Once the background sync finishes, syncPending clears.
        releaseSync.TrySetResult();
        var userSync = factory.Services.GetRequiredService<ProviderUserSyncService>();
        await userSync.WaitUntilIdleAsync("main", CancellationToken.None).WaitAsync(TimeSpan.FromSeconds(5));
        var store = factory.Services.GetRequiredService<IGatewayStore>();
        var syncedUser = (await store.FindUserAsync("42"))!;
        Assert.False(syncedUser.SyncPending);
        Assert.Equal(ProviderList.Create(["bluefire"]), syncedUser.SyncedProviderList);
    }

    [Fact]
    public async Task PutUser_EnableAndBackendSwitch_DecoupledFromRequestAborted_TimesOutCleanlyAndRecoversOnRetry()
    {
        var clock = new MutableTimeProvider(ProviderListHarness.StartUtc);
        var provisioner = new FakeProvisioner();
        var recordings = new FakeRecordingCheck();
        using var factory = CreateFactory(provisioner, recordings, clock);
        using var admin = CreateAdminClient(factory);
        var store = factory.Services.GetRequiredService<IGatewayStore>();

        // Part 1: Client abort during enable does NOT cancel EnsureUserAsync or leave pending revocations.
        using var abortCts = new CancellationTokenSource();
        var ensureEntered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseEnsure = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        CancellationToken observedToken = default;

        provisioner.OnEnsureWithTokenAsync = async (_, ct) =>
        {
            observedToken = ct;
            ensureEntered.TrySetResult();
            await releaseEnsure.Task.WaitAsync(ct);
        };

        var enableTask = admin.PutAsJsonAsync(
            "/admin/api/users/42",
            new { username = "alice", enabled = true, backendId = "main", streamLimit = 2 },
            abortCts.Token);

        await ensureEntered.Task.WaitAsync(TimeSpan.FromSeconds(5));
        abortCts.Cancel();
        // Give RequestAborted cancellation a chance to propagate, verify EnsureUserAsync's
        // token stayed uncancelled, then let the decoupled provisioning finish and commit.
        await Task.Delay(50);
        Assert.False(observedToken.IsCancellationRequested);
        releaseEnsure.TrySetResult();

        try
        {
            using var _ = await enableTask.WaitAsync(TimeSpan.FromSeconds(5));
        }
        catch (OperationCanceledException)
        {
            // Expected when TestServer observes the aborted client token.
        }

        var aliceAfterAbort = await store.FindUserAsync("42");
        Assert.NotNull(aliceAfterAbort);
        Assert.True(aliceAfterAbort!.Enabled);
        Assert.Equal("main", aliceAfterAbort.BackendId);
        Assert.False(await store.HasPendingAuthRevocationAsync("42"));
        Assert.Empty(await store.ListPendingBackendRevocationsAsync("42"));

        // Part 2: Bounded provisioning timeout on backend switch returns 503 provisioner_unavailable,
        // cancels active streams, and leaves the user recoverable by saving again.
        var streams = factory.Services.GetRequiredService<ActiveStreamRegistry>();
        await using var activeStream = streams.TryRegister("42", 2).Registration!;

        var switchEntered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        provisioner.OnEnsureWithTokenAsync = async (_, ct) =>
        {
            switchEntered.TrySetResult();
            await Task.Delay(Timeout.InfiniteTimeSpan, ct);
        };

        var switchTask = admin.PutAsJsonAsync(
            "/admin/api/users/42",
            new { username = "alice", enabled = true, backendId = "other", streamLimit = 2 });

        await switchEntered.Task.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.True(activeStream.IsCancellationRequested);

        clock.Advance(AdminEndpoints.ProvisioningTimeout);

        using (var timedOut = await switchTask.WaitAsync(TimeSpan.FromSeconds(5)))
        {
            Assert.Equal(HttpStatusCode.ServiceUnavailable, timedOut.StatusCode);
            Assert.Equal(GatewayProblemCodes.ProvisionerUnavailable, await ReadProblemCodeAsync(timedOut));
        }

        // Saving again once Dispatcharr recovers completes the backend switch and clears pending revocations.
        provisioner.OnEnsureWithTokenAsync = null;
        using (var retry = await admin.PutAsJsonAsync(
                   "/admin/api/users/42",
                   new { username = "alice", enabled = true, backendId = "other", streamLimit = 2 })
                   .WaitAsync(TimeSpan.FromSeconds(5)))
        {
            Assert.Equal(HttpStatusCode.OK, retry.StatusCode);
            using var doc = JsonDocument.Parse(await retry.Content.ReadAsStringAsync());
            Assert.Equal("other", doc.RootElement.GetProperty("backendId").GetString());
            Assert.True(doc.RootElement.GetProperty("enabled").GetBoolean());
        }

        Assert.False(await store.HasPendingAuthRevocationAsync("42"));
        Assert.Empty(await store.ListPendingBackendRevocationsAsync("42"));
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
        IDispatcharrProvisioner provisioner,
        IProviderListRecordingCheck recordingCheck,
        TimeProvider? clock = null)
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
                if (clock is not null)
                {
                    services.RemoveAll<TimeProvider>();
                    services.AddSingleton(clock);
                    services.Configure<ChannelStreamIndexOptions>(opts =>
                    {
                        opts.RefreshInterval = TimeSpan.Zero;
                        opts.StartupWaitTimeout = TimeSpan.Zero;
                    });
                }
                services.RemoveAll<ISiloAccountApi>();
                services.AddSingleton<ISiloAccountApi>(new SyntheticSiloAccountApi());
                services.RemoveAll<IDispatcharrProvisioner>();
                services.AddSingleton(provisioner);
                services.RemoveAll<IProviderListRecordingCheck>();
                services.AddSingleton(recordingCheck);
                services.AddSingleton<IStartupFilter, SimulatedListenerPortStartupFilter>();
            });
        });
    }

    private static HttpClient CreateAdminClient(WebApplicationFactory<Program> factory)
    {
        var client = factory.CreateClient();
        client.DefaultRequestHeaders.Add("X-Test-Local-Port", AdminPort.ToString());
        client.DefaultRequestHeaders.Add(
            AdminEndpoints.AdminCsrfHeaderName,
            AdminEndpoints.AdminCsrfHeaderValue);
        client.DefaultRequestHeaders.Authorization = new("Bearer", AdminToken);
        return client;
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

    private static Task<HttpResponseMessage> SendRawPutWithIfMatchAsync(
        HttpClient client,
        string path,
        string rawJson,
        string ifMatch)
    {
        var request = new HttpRequestMessage(HttpMethod.Put, path)
        {
            Content = new StringContent(rawJson, Encoding.UTF8, "application/json"),
        };
        request.Headers.TryAddWithoutValidation("If-Match", ifMatch);
        return client.SendAsync(request);
    }

    private static string[] ReadStringArray(JsonElement element) =>
        element.EnumerateArray().Select(static item => item.GetString()!).ToArray();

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
        public Task<SiloAccountResult> GetAccountAsync(string token, CancellationToken cancellationToken) =>
            Task.FromResult(token == AdminToken
                ? SiloAccountResult.Valid(AdminAccount)
                : SiloAccountResult.Unauthorized());
    }

    private sealed class FakeProvisioner : IDispatcharrProvisioner
    {
        private int _ensureCalls;
        private int _disableCalls;

        public int EnsureCalls => Volatile.Read(ref _ensureCalls);

        public int DisableCalls => Volatile.Read(ref _disableCalls);

        public Func<DispatcharrEnsureUserRequest, CancellationToken, Task>? OnEnsureWithTokenAsync { get; set; }

        public async Task<DispatcharrProvisionedAccount> EnsureUserAsync(
            DispatcharrEnsureUserRequest user,
            DispatcharrBackendConfig backend,
            CancellationToken cancellationToken = default)
        {
            var call = Interlocked.Increment(ref _ensureCalls);
            if (OnEnsureWithTokenAsync is { } hook)
            {
                await hook(user, cancellationToken);
            }

            var daUserId = user.ExistingDispatcharrUserId ?? (2000 + call);
            var daUsername = user.ExistingDispatcharrUsername ?? $"grainwave_{user.SiloUserId}";
            if (user.HasExistingCredentials)
            {
                return new DispatcharrProvisionedAccount(daUserId, daUsername, null, null);
            }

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
            return Task.CompletedTask;
        }
    }

    private sealed class FakeRecordingCheck : IProviderListRecordingCheck
    {
        public ConcurrentQueue<(string UserId, string BackendId, ProviderList? List)> Calls { get; } = new();
        public ConcurrentDictionary<string, ProviderListRecordingCheckResult> Results { get; } = new();

        public Task<ProviderListRecordingCheckResult> FindConflictingRecordingsForProviderListAsync(
            string siloUserId,
            string backendId,
            ProviderList? proposedEffectiveList,
            CancellationToken cancellationToken = default)
        {
            Calls.Enqueue((siloUserId, backendId, proposedEffectiveList));
            return Task.FromResult(Results.GetValueOrDefault(siloUserId, ProviderListRecordingCheckResult.Ok([])));
        }
    }

    private sealed class MutableTimeProvider(DateTimeOffset startUtc) : TimeProvider
    {
        private readonly object _gate = new();
        private DateTimeOffset _now = startUtc;
        private readonly List<FakeTimer> _timers = [];

        public override DateTimeOffset GetUtcNow()
        {
            lock (_gate)
            {
                return _now;
            }
        }

        public bool HasTimerAt(DateTimeOffset when)
        {
            lock (_gate)
            {
                return _timers.Any(t => !t.Disposed && t.NextDue == when);
            }
        }

        public void Advance(TimeSpan delta)
        {
            List<(TimerCallback Callback, object? State)> due = [];
            lock (_gate)
            {
                _now += delta;
                foreach (var timer in _timers.ToArray())
                {
                    if (timer.Disposed || timer.NextDue is null || timer.NextDue > _now)
                    {
                        continue;
                    }

                    due.Add((timer.Callback, timer.State));
                    timer.NextDue = timer.Period == Timeout.InfiniteTimeSpan || timer.Period <= TimeSpan.Zero
                        ? null
                        : _now + timer.Period;
                }
            }

            foreach (var (callback, state) in due)
            {
                callback(state);
            }
        }

        public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period)
        {
            var timer = new FakeTimer(this, callback, state);
            timer.Change(dueTime, period);
            lock (_gate)
            {
                _timers.Add(timer);
            }

            return timer;
        }

        private sealed class FakeTimer(MutableTimeProvider owner, TimerCallback callback, object? state) : ITimer
        {
            public TimerCallback Callback { get; } = callback;
            public object? State { get; } = state;
            public DateTimeOffset? NextDue;
            public TimeSpan Period;
            public bool Disposed;

            public bool Change(TimeSpan dueTime, TimeSpan period)
            {
                lock (owner._gate)
                {
                    if (Disposed)
                    {
                        return false;
                    }

                    Period = period;
                    NextDue = dueTime == Timeout.InfiniteTimeSpan ? null : owner._now + dueTime;
                    return true;
                }
            }

            public void Dispose()
            {
                lock (owner._gate)
                {
                    Disposed = true;
                    NextDue = null;
                    owner._timers.Remove(this);
                }
            }

            public ValueTask DisposeAsync()
            {
                Dispose();
                return ValueTask.CompletedTask;
            }
        }
    }
}
