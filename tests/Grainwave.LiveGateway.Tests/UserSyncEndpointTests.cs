// SPDX-License-Identifier: AGPL-3.0-or-later
using System.Globalization;
using System.Net;
using System.Net.Http.Json;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using Grainwave.LiveGateway.Auth;
using Grainwave.LiveGateway.Backends;
using Grainwave.LiveGateway.Catalog;
using Grainwave.LiveGateway.Configuration;
using Grainwave.LiveGateway.Endpoints;
using Grainwave.LiveGateway.Guide;
using Grainwave.LiveGateway.Hosting;
using Grainwave.LiveGateway.Provisioning;
using Grainwave.LiveGateway.Storage;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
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
/// Task 18 per-user sync endpoint contract: authenticated, caller-scoped favorites,
/// channel-order, follows, and reminders sync capped at 500 items with atomic SQLite
/// transactions, row-order preservation, ETag/If-Match optimistic concurrency (412 on
/// stale preconditions), boundary validation, cross-user isolation, and real loopback HTTP.
/// </summary>
public sealed class UserSyncEndpointTests : IDisposable
{
    private const int PublicPort = 18996;
    private const int AdminPort = 18997;

    private const string AdminToken = "synthetic-admin-token";
    private const string AliceToken = "synthetic-alice-token";
    private const string BobToken = "synthetic-bob-token";
    private const string CharlieToken = "synthetic-charlie-token";
    private const string ImpersonatedToken = "synthetic-impersonated-token";

    private static readonly SiloAccount AdminAccount = new("7", "root", "admin", null);
    private static readonly SiloAccount AliceAccount = new("42", "alice", "user", null);
    private static readonly SiloAccount BobAccount = new("43", "bob", "user", null);
    private static readonly SiloAccount CharlieAccount = new("44", "charlie", "user", null);
    private static readonly SiloAccount ImpersonatedAccount = new(
        "42",
        "alice",
        "user",
        new SiloImpersonation("7", "root"));

    private readonly string _tempDir = CreateTempDir();
    private readonly string _alphaKeyFile;
    private readonly string _backendsFile;

    public UserSyncEndpointTests()
    {
        _alphaKeyFile = Path.Combine(_tempDir, "alpha-admin.key");
        File.WriteAllText(_alphaKeyFile, "synthetic-alpha-admin-key-0001\n");
        _backendsFile = WriteBackendsFile(
            new DispatcharrBackendConfig("alpha", "Alpha", "http://127.0.0.1:19191", _alphaKeyFile, 1));
    }

    [Fact]
    public async Task Favorites_And_ChannelOrder_GetPutRoundTrip_PreservesOrdering_AndEnforcesETagAndIfMatch()
    {
        using var factory = CreateFactory();
        await EnableUserAsync(factory, "42", "alice", "alpha");
        using var client = CreateClientForPort(factory, PublicPort, AliceToken);

        using (var infoRes = await client.GetAsync("/livetv/api/v1/info"))
        {
            Assert.Equal(HttpStatusCode.OK, infoRes.StatusCode);
            using var infoDoc = JsonDocument.Parse(await infoRes.Content.ReadAsStringAsync());
            var features = infoDoc.RootElement.GetProperty("features").EnumerateArray().Select(e => e.GetString()).ToList();
            Assert.Contains("sync", features);
        }

        // Initial GET returns empty ordered list and strong ETag.
        string favEtag0;
        using (var get0 = await client.GetAsync("/livetv/api/v1/me/favorites"))
        {
            Assert.Equal(HttpStatusCode.OK, get0.StatusCode);
            favEtag0 = AssertQuotedStrongETag(get0);
            using var doc = JsonDocument.Parse(await get0.Content.ReadAsStringAsync());
            Assert.Equal(favEtag0, doc.RootElement.GetProperty("etag").GetString());
            Assert.Empty(doc.RootElement.GetProperty("channelIds").EnumerateArray());
        }

        // If-None-Match matches -> 304 Not Modified.
        using (var notModifiedReq = new HttpRequestMessage(HttpMethod.Get, "/livetv/api/v1/me/favorites"))
        {
            notModifiedReq.Headers.TryAddWithoutValidation("If-None-Match", $"\"{favEtag0}\"");
            using var notModifiedRes = await client.SendAsync(notModifiedReq);
            Assert.Equal(HttpStatusCode.NotModified, notModifiedRes.StatusCode);
        }

        // PUT with matching If-Match preserves exact non-numeric/custom order.
        string favEtag1;
        using (var put1 = new HttpRequestMessage(HttpMethod.Put, "/livetv/api/v1/me/favorites"))
        {
            put1.Headers.TryAddWithoutValidation("If-Match", $"\"{favEtag0}\"");
            put1.Content = JsonContent.Create(new { channelIds = new[] { "20", "10", "30" } });
            using var put1Res = await client.SendAsync(put1);
            Assert.Equal(HttpStatusCode.OK, put1Res.StatusCode);
            favEtag1 = AssertQuotedStrongETag(put1Res);
            Assert.NotEqual(favEtag0, favEtag1);

            using var doc = JsonDocument.Parse(await put1Res.Content.ReadAsStringAsync());
            Assert.Equal(favEtag1, doc.RootElement.GetProperty("etag").GetString());
            Assert.Equal(["20", "10", "30"], ReadStringArray(doc.RootElement, "channelIds"));
        }

        // Stale, wrong, weak, or empty If-Match -> 412 Precondition Failed, state unchanged.
        foreach (var badIfMatch in new[] { $"\"{favEtag0}\"", "\"nonexistent\"", $"W/\"{favEtag1}\"", "\"\"", " " })
        {
            using var staleReq = new HttpRequestMessage(HttpMethod.Put, "/livetv/api/v1/me/favorites");
            staleReq.Headers.TryAddWithoutValidation("If-Match", badIfMatch);
            staleReq.Content = JsonContent.Create(new { channelIds = new[] { "99" } });
            using var staleRes = await client.SendAsync(staleReq);
            Assert.Equal(HttpStatusCode.PreconditionFailed, staleRes.StatusCode);
            Assert.Equal(GatewayProblemCodes.PreconditionFailed, await ReadProblemCodeAsync(staleRes));
        }

        // Channel-order has independent ETag and row ordering.
        string orderEtag0;
        using (var orderGet0 = await client.GetAsync("/livetv/api/v1/me/channel-order"))
        {
            Assert.Equal(HttpStatusCode.OK, orderGet0.StatusCode);
            orderEtag0 = AssertQuotedStrongETag(orderGet0);
            using var doc = JsonDocument.Parse(await orderGet0.Content.ReadAsStringAsync());
            Assert.Empty(doc.RootElement.GetProperty("channelIds").EnumerateArray());
        }

        string orderEtag1;
        using (var orderPut1 = new HttpRequestMessage(HttpMethod.Put, "/livetv/api/v1/me/channel-order"))
        {
            orderPut1.Headers.TryAddWithoutValidation("If-Match", $"\"{orderEtag0}\"");
            orderPut1.Content = JsonContent.Create(new { channelIds = new[] { "300", "100", "200" } });
            using var orderPut1Res = await client.SendAsync(orderPut1);
            Assert.Equal(HttpStatusCode.OK, orderPut1Res.StatusCode);
            orderEtag1 = AssertQuotedStrongETag(orderPut1Res);
            using var doc = JsonDocument.Parse(await orderPut1Res.Content.ReadAsStringAsync());
            Assert.Equal(["300", "100", "200"], ReadStringArray(doc.RootElement, "channelIds"));
        }

        // Reorder favorites using unquoted If-Match (supported) and verify both lists stay independent.
        string favEtag2;
        using (var put2 = new HttpRequestMessage(HttpMethod.Put, "/livetv/api/v1/me/favorites"))
        {
            put2.Headers.TryAddWithoutValidation("If-Match", favEtag1);
            put2.Content = JsonContent.Create(new { channelIds = new[] { "30", "10", "20" } });
            using var put2Res = await client.SendAsync(put2);
            Assert.Equal(HttpStatusCode.OK, put2Res.StatusCode);
            favEtag2 = AssertQuotedStrongETag(put2Res);
            Assert.NotEqual(favEtag1, favEtag2);
        }

        using (var getAfter = await client.GetAsync("/livetv/api/v1/me/favorites"))
        {
            Assert.Equal(HttpStatusCode.OK, getAfter.StatusCode);
            Assert.Equal(favEtag2, AssertQuotedStrongETag(getAfter));
            using var doc = JsonDocument.Parse(await getAfter.Content.ReadAsStringAsync());
            Assert.Equal(["30", "10", "20"], ReadStringArray(doc.RootElement, "channelIds"));
        }

        using (var orderGet1 = await client.GetAsync("/livetv/api/v1/me/channel-order"))
        {
            Assert.Equal(HttpStatusCode.OK, orderGet1.StatusCode);
            Assert.Equal(orderEtag1, AssertQuotedStrongETag(orderGet1));
            using var doc = JsonDocument.Parse(await orderGet1.Content.ReadAsStringAsync());
            Assert.Equal(["300", "100", "200"], ReadStringArray(doc.RootElement, "channelIds"));
        }

        // Clear favorites via If-Match: *.
        using (var clearReq = new HttpRequestMessage(HttpMethod.Put, "/livetv/api/v1/me/favorites"))
        {
            clearReq.Headers.TryAddWithoutValidation("If-Match", "*");
            clearReq.Content = JsonContent.Create(new { channelIds = Array.Empty<string>() });
            using var clearRes = await client.SendAsync(clearReq);
            Assert.Equal(HttpStatusCode.OK, clearRes.StatusCode);
            using var doc = JsonDocument.Parse(await clearRes.Content.ReadAsStringAsync());
            Assert.Empty(doc.RootElement.GetProperty("channelIds").EnumerateArray());
        }
    }

    [Fact]
    public async Task Follows_GetPostDeleteRoundTrip_PreservesInsertionOrder_EnforcesETag_AndBacksIUserFollows()
    {
        using var factory = CreateFactory();
        await EnableUserAsync(factory, "42", "alice", "alpha");
        using var client = CreateClientForPort(factory, PublicPort, AliceToken);

        string etag0;
        using (var get0 = await client.GetAsync("/livetv/api/v1/me/follows"))
        {
            Assert.Equal(HttpStatusCode.OK, get0.StatusCode);
            etag0 = AssertQuotedStrongETag(get0);
            using var doc = JsonDocument.Parse(await get0.Content.ReadAsStringAsync());
            Assert.Empty(doc.RootElement.GetProperty("follows").EnumerateArray());
        }

        string etag1;
        using (var post1 = new HttpRequestMessage(HttpMethod.Post, "/livetv/api/v1/me/follows"))
        {
            post1.Headers.TryAddWithoutValidation("If-Match", $"\"{etag0}\"");
            post1.Content = JsonContent.Create(new { teamKey = "utah-jazz", league = "nba" });
            using var res = await client.SendAsync(post1);
            Assert.Equal(HttpStatusCode.OK, res.StatusCode);
            etag1 = AssertQuotedStrongETag(res);
            Assert.NotEqual(etag0, etag1);
        }

        string etag2;
        using (var post2 = new HttpRequestMessage(HttpMethod.Post, "/livetv/api/v1/me/follows"))
        {
            post2.Headers.TryAddWithoutValidation("If-Match", $"\"{etag1}\"");
            post2.Content = JsonContent.Create(new { teamKey = "utah-utes", league = "college-football" });
            using var res = await client.SendAsync(post2);
            Assert.Equal(HttpStatusCode.OK, res.StatusCode);
            etag2 = AssertQuotedStrongETag(res);
            using var doc = JsonDocument.Parse(await res.Content.ReadAsStringAsync());
            var follows = doc.RootElement.GetProperty("follows").EnumerateArray().ToList();
            Assert.Equal(2, follows.Count);
            Assert.Equal("utah-jazz", follows[0].GetProperty("teamKey").GetString());
            Assert.Equal("nba", follows[0].GetProperty("league").GetString());
            Assert.Equal("utah-utes", follows[1].GetProperty("teamKey").GetString());
            Assert.Equal("college-football", follows[1].GetProperty("league").GetString());
        }

        // Idempotent re-POST preserves order and ETag.
        using (var postDup = new HttpRequestMessage(HttpMethod.Post, "/livetv/api/v1/me/follows"))
        {
            postDup.Headers.TryAddWithoutValidation("If-Match", $"\"{etag2}\"");
            postDup.Content = JsonContent.Create(new { teamKey = "utah-jazz", league = "nba" });
            using var res = await client.SendAsync(postDup);
            Assert.Equal(HttpStatusCode.OK, res.StatusCode);
            Assert.Equal(etag2, AssertQuotedStrongETag(res));
        }

        // Task 29 compatibility: IUserFollows reads the exact stored follows for caller silo_user_id.
        var userFollows = factory.Services.GetRequiredService<IUserFollows>();
        var storedFollows = await userFollows.GetFollowsAsync("42");
        Assert.Equal(
            [
                new UserFollow("utah-jazz", "nba"),
                new UserFollow("utah-utes", "college-football"),
            ],
            storedFollows);

        // If-None-Match -> 304.
        using (var get304 = new HttpRequestMessage(HttpMethod.Get, "/livetv/api/v1/me/follows"))
        {
            get304.Headers.TryAddWithoutValidation("If-None-Match", $"\"{etag2}\"");
            using var res = await client.SendAsync(get304);
            Assert.Equal(HttpStatusCode.NotModified, res.StatusCode);
        }

        // Stale If-Match on POST and DELETE -> 412.
        using (var stalePost = new HttpRequestMessage(HttpMethod.Post, "/livetv/api/v1/me/follows"))
        {
            stalePost.Headers.TryAddWithoutValidation("If-Match", $"\"{etag0}\"");
            stalePost.Content = JsonContent.Create(new { teamKey = "las-vegas-raiders", league = "nfl" });
            using var res = await client.SendAsync(stalePost);
            Assert.Equal(HttpStatusCode.PreconditionFailed, res.StatusCode);
        }

        using (var staleDel = new HttpRequestMessage(
                   HttpMethod.Delete,
                   "/livetv/api/v1/me/follows?teamKey=utah-jazz&league=nba"))
        {
            staleDel.Headers.TryAddWithoutValidation("If-Match", $"\"{etag1}\"");
            using var res = await client.SendAsync(staleDel);
            Assert.Equal(HttpStatusCode.PreconditionFailed, res.StatusCode);
        }

        // DELETE via query parameters.
        string etag3;
        using (var del1 = new HttpRequestMessage(
                   HttpMethod.Delete,
                   "/livetv/api/v1/me/follows?teamKey=utah-jazz&league=nba"))
        {
            del1.Headers.TryAddWithoutValidation("If-Match", $"\"{etag2}\"");
            using var res = await client.SendAsync(del1);
            Assert.Equal(HttpStatusCode.OK, res.StatusCode);
            etag3 = AssertQuotedStrongETag(res);
            using var doc = JsonDocument.Parse(await res.Content.ReadAsStringAsync());
            var follows = doc.RootElement.GetProperty("follows").EnumerateArray().ToList();
            Assert.Single(follows);
            Assert.Equal("utah-utes", follows[0].GetProperty("teamKey").GetString());
        }

        // DELETE of missing follow with stale ETag -> 412 (precondition checked first); with current ETag -> 404.
        using (var staleDelMissing = new HttpRequestMessage(
                   HttpMethod.Delete,
                   "/livetv/api/v1/me/follows?teamKey=utah-jazz&league=nba"))
        {
            staleDelMissing.Headers.TryAddWithoutValidation("If-Match", $"\"{etag2}\"");
            using var res = await client.SendAsync(staleDelMissing);
            Assert.Equal(HttpStatusCode.PreconditionFailed, res.StatusCode);
        }

        using (var delMissing = new HttpRequestMessage(
                   HttpMethod.Delete,
                   "/livetv/api/v1/me/follows?teamKey=utah-jazz&league=nba"))
        {
            delMissing.Headers.TryAddWithoutValidation("If-Match", $"\"{etag3}\"");
            using var res = await client.SendAsync(delMissing);
            Assert.Equal(HttpStatusCode.NotFound, res.StatusCode);
            Assert.Equal(GatewayProblemCodes.NotFound, await ReadProblemCodeAsync(res));
        }

        // DELETE via JSON body.
        using (var del2 = new HttpRequestMessage(HttpMethod.Delete, "/livetv/api/v1/me/follows"))
        {
            del2.Headers.TryAddWithoutValidation("If-Match", $"\"{etag3}\"");
            del2.Content = JsonContent.Create(new { teamKey = "utah-utes", league = "college-football" });
            using var res = await client.SendAsync(del2);
            Assert.Equal(HttpStatusCode.OK, res.StatusCode);
            using var doc = JsonDocument.Parse(await res.Content.ReadAsStringAsync());
            Assert.Empty(doc.RootElement.GetProperty("follows").EnumerateArray());
        }
    }

    [Fact]
    public async Task Reminders_GetPostDeleteRoundTrip_SortsByStartUtc_Upserts_AndEnforcesETag()
    {
        using var factory = CreateFactory();
        await EnableUserAsync(factory, "42", "alice", "alpha");
        using var client = CreateClientForPort(factory, PublicPort, AliceToken);

        string etag0;
        using (var get0 = await client.GetAsync("/livetv/api/v1/me/reminders"))
        {
            Assert.Equal(HttpStatusCode.OK, get0.StatusCode);
            etag0 = AssertQuotedStrongETag(get0);
        }

        // Insert later game reminder (20:00-05:00 == 2026-12-04T01:00:00Z).
        string etag1;
        using (var postGame = new HttpRequestMessage(HttpMethod.Post, "/livetv/api/v1/me/reminders"))
        {
            postGame.Headers.TryAddWithoutValidation("If-Match", $"\"{etag0}\"");
            postGame.Content = JsonContent.Create(new
            {
                kind = "game",
                refId = "espn:401910061",
                channelId = "7001",
                startUtc = "2026-12-03T20:00:00-05:00",
                title = "Jazz at Lakers",
            });
            using var res = await client.SendAsync(postGame);
            Assert.Equal(HttpStatusCode.OK, res.StatusCode);
            etag1 = AssertQuotedStrongETag(res);
        }

        // Insert earlier programme reminder (2026-12-03T22:00:00Z) -> sorts ahead of 01:00Z.
        string etag2;
        using (var postProg = new HttpRequestMessage(HttpMethod.Post, "/livetv/api/v1/me/reminders"))
        {
            postProg.Headers.TryAddWithoutValidation("If-Match", $"\"{etag1}\"");
            postProg.Content = JsonContent.Create(new
            {
                kind = "Programme",
                refId = "prog-99",
                channelId = "10",
                startUtc = "2026-12-03T22:00:00Z",
                title = "SportsCenter",
            });
            using var res = await client.SendAsync(postProg);
            Assert.Equal(HttpStatusCode.OK, res.StatusCode);
            etag2 = AssertQuotedStrongETag(res);

            using var doc = JsonDocument.Parse(await res.Content.ReadAsStringAsync());
            var reminders = doc.RootElement.GetProperty("reminders").EnumerateArray().ToList();
            Assert.Equal(2, reminders.Count);
            Assert.Equal("programme", reminders[0].GetProperty("kind").GetString());
            Assert.Equal("prog-99", reminders[0].GetProperty("refId").GetString());
            Assert.Equal("game", reminders[1].GetProperty("kind").GetString());
            Assert.Equal("espn:401910061", reminders[1].GetProperty("refId").GetString());
            Assert.Equal(
                DateTimeOffset.Parse("2026-12-04T01:00:00Z", CultureInfo.InvariantCulture),
                reminders[1].GetProperty("startUtc").GetDateTimeOffset());
        }

        // Upsert existing reminder updates fields in place and advances ETag.
        string etag3;
        using (var upsert = new HttpRequestMessage(HttpMethod.Post, "/livetv/api/v1/me/reminders"))
        {
            upsert.Headers.TryAddWithoutValidation("If-Match", $"\"{etag2}\"");
            upsert.Content = JsonContent.Create(new
            {
                kind = "game",
                refId = "espn:401910061",
                channelId = "7002",
                startUtc = "2026-12-04T01:30:00Z",
                title = "Jazz at Lakers (Updated)",
            });
            using var res = await client.SendAsync(upsert);
            Assert.Equal(HttpStatusCode.OK, res.StatusCode);
            etag3 = AssertQuotedStrongETag(res);
            Assert.NotEqual(etag2, etag3);

            using var doc = JsonDocument.Parse(await res.Content.ReadAsStringAsync());
            var reminders = doc.RootElement.GetProperty("reminders").EnumerateArray().ToList();
            Assert.Equal(2, reminders.Count);
            Assert.Equal("7002", reminders[1].GetProperty("channelId").GetString());
            Assert.Equal("Jazz at Lakers (Updated)", reminders[1].GetProperty("title").GetString());
        }

        // Stale If-Match -> 412.
        using (var stale = new HttpRequestMessage(HttpMethod.Post, "/livetv/api/v1/me/reminders"))
        {
            stale.Headers.TryAddWithoutValidation("If-Match", $"\"{etag2}\"");
            stale.Content = JsonContent.Create(new
            {
                kind = "game",
                refId = "espn:999",
                channelId = "7003",
                startUtc = "2026-12-04T02:00:00Z",
                title = "Other",
            });
            using var res = await client.SendAsync(stale);
            Assert.Equal(HttpStatusCode.PreconditionFailed, res.StatusCode);
        }

        // If-None-Match -> 304.
        using (var get304 = new HttpRequestMessage(HttpMethod.Get, "/livetv/api/v1/me/reminders"))
        {
            get304.Headers.TryAddWithoutValidation("If-None-Match", $"\"{etag3}\"");
            using var res = await client.SendAsync(get304);
            Assert.Equal(HttpStatusCode.NotModified, res.StatusCode);
        }

        // DELETE via query string and via JSON body.
        string etag4;
        using (var delQuery = new HttpRequestMessage(
                   HttpMethod.Delete,
                   "/livetv/api/v1/me/reminders?kind=programme&refId=prog-99"))
        {
            delQuery.Headers.TryAddWithoutValidation("If-Match", $"\"{etag3}\"");
            using var res = await client.SendAsync(delQuery);
            Assert.Equal(HttpStatusCode.OK, res.StatusCode);
            etag4 = AssertQuotedStrongETag(res);
            using var doc = JsonDocument.Parse(await res.Content.ReadAsStringAsync());
            Assert.Single(doc.RootElement.GetProperty("reminders").EnumerateArray());
        }

        using (var delBody = new HttpRequestMessage(HttpMethod.Delete, "/livetv/api/v1/me/reminders"))
        {
            delBody.Headers.TryAddWithoutValidation("If-Match", $"\"{etag4}\"");
            delBody.Content = JsonContent.Create(new { kind = "game", refId = "espn:401910061" });
            using var res = await client.SendAsync(delBody);
            Assert.Equal(HttpStatusCode.OK, res.StatusCode);
            using var doc = JsonDocument.Parse(await res.Content.ReadAsStringAsync());
            Assert.Empty(doc.RootElement.GetProperty("reminders").EnumerateArray());
        }

        using (var delMissing = await client.DeleteAsync("/livetv/api/v1/me/reminders?kind=game&refId=espn:401910061"))
        {
            Assert.Equal(HttpStatusCode.NotFound, delMissing.StatusCode);
            Assert.Equal(GatewayProblemCodes.NotFound, await ReadProblemCodeAsync(delMissing));
        }
    }

    [Fact]
    public async Task SyncEndpoints_Enforce500Cap_AndValidateInputBoundaries()
    {
        using var factory = CreateFactory();
        await EnableUserAsync(factory, "42", "alice", "alpha");
        using var client = CreateClientForPort(factory, PublicPort, AliceToken);

        // Favorites & channel-order: 500 allowed, 501 rejected with 400 invalid_request.
        var fiveHundred = Enumerable.Range(1, 500).Select(i => $"ch-{i}").ToArray();
        var fiveHundredOne = Enumerable.Range(1, 501).Select(i => $"ch-{i}").ToArray();

        using (var ok500 = await client.PutAsJsonAsync("/livetv/api/v1/me/favorites", new { channelIds = fiveHundred }))
        {
            Assert.Equal(HttpStatusCode.OK, ok500.StatusCode);
        }

        using (var bad501 = new HttpRequestMessage(HttpMethod.Put, "/livetv/api/v1/me/favorites"))
        {
            bad501.Headers.TryAddWithoutValidation("If-Match", "*");
            bad501.Content = JsonContent.Create(new { channelIds = fiveHundredOne });
            using var bad501Res = await client.SendAsync(bad501);
            Assert.Equal(HttpStatusCode.BadRequest, bad501Res.StatusCode);
            Assert.Equal(GatewayProblemCodes.InvalidRequest, await ReadProblemCodeAsync(bad501Res));
        }

        foreach (var path in new[] { "/livetv/api/v1/me/favorites", "/livetv/api/v1/me/channel-order" })
        {
            // Invalid payloads: null list, duplicates, whitespace, control chars, malformed JSON -> 400.
            foreach (var badJson in new[]
                     {
                         "{}",
                         """{"channelIds":null}""",
                         """{"channelIds":["10","10"]}""",
                         """{"channelIds":["10"," 10 "]}""",
                         """{"channelIds":["   "]}""",
                         """{"channelIds":["bad\nid"]}""",
                         "{not-json",
                     })
            {
                using var badReq = new HttpRequestMessage(HttpMethod.Put, path);
                badReq.Headers.TryAddWithoutValidation("If-Match", "*");
                badReq.Content = new StringContent(badJson, Encoding.UTF8, "application/json");
                using var badRes = await client.SendAsync(badReq);
                Assert.Equal(HttpStatusCode.BadRequest, badRes.StatusCode);
                Assert.Equal(GatewayProblemCodes.InvalidRequest, await ReadProblemCodeAsync(badRes));
            }
        }

        // Follows: seed 500 directly via store for fast setup, then verify idempotent POST succeeds
        // and 501st distinct POST returns 400 invalid_request.
        var syncStore = factory.Services.GetRequiredService<IUserSyncStore>();
        for (var i = 1; i <= 500; i++)
        {
            var res = await syncStore.UpsertFollowAsync(
                "42",
                new UserFollow($"team-{i}", "nba"),
                IfMatchCondition.None);
            Assert.Equal(UserSyncMutationStatus.Succeeded, res.Status);
        }

        using (var idempotentAtCap = await client.PostAsJsonAsync(
                   "/livetv/api/v1/me/follows",
                   new { teamKey = "team-1", league = "nba" }))
        {
            Assert.Equal(HttpStatusCode.OK, idempotentAtCap.StatusCode);
        }

        using (var overCapFollow = await client.PostAsJsonAsync(
                   "/livetv/api/v1/me/follows",
                   new { teamKey = "team-501", league = "nba" }))
        {
            Assert.Equal(HttpStatusCode.BadRequest, overCapFollow.StatusCode);
            Assert.Equal(GatewayProblemCodes.InvalidRequest, await ReadProblemCodeAsync(overCapFollow));
        }

        // Reminders: seed 500 directly via store, verify upsert succeeds and 501st new reminder returns 400.
        var baseTime = new DateTimeOffset(2026, 12, 3, 12, 0, 0, TimeSpan.Zero);
        for (var i = 1; i <= 500; i++)
        {
            var res = await syncStore.UpsertReminderAsync(
                "42",
                new UserReminder("programme", $"ref-{i}", "10", baseTime.AddMinutes(i), $"Show {i}"),
                IfMatchCondition.None);
            Assert.Equal(UserSyncMutationStatus.Succeeded, res.Status);
        }

        using (var upsertAtCap = await client.PostAsJsonAsync(
                   "/livetv/api/v1/me/reminders",
                   new
                   {
                       kind = "programme",
                       refId = "ref-1",
                       channelId = "11",
                       startUtc = "2026-12-03T13:00:00Z",
                       title = "Show 1 Updated",
                   }))
        {
            Assert.Equal(HttpStatusCode.OK, upsertAtCap.StatusCode);
        }

        using (var overCapReminder = await client.PostAsJsonAsync(
                   "/livetv/api/v1/me/reminders",
                   new
                   {
                       kind = "game",
                       refId = "ref-501",
                       channelId = "10",
                       startUtc = "2026-12-03T13:00:00Z",
                       title = "Game 501",
                   }))
        {
            Assert.Equal(HttpStatusCode.BadRequest, overCapReminder.StatusCode);
            Assert.Equal(GatewayProblemCodes.InvalidRequest, await ReadProblemCodeAsync(overCapReminder));
        }

        // Invalid follow & reminder payloads -> 400 invalid_request.
        using (var badFollow = await client.PostAsJsonAsync(
                   "/livetv/api/v1/me/follows",
                   new { teamKey = "", league = "nba" }))
        {
            Assert.Equal(HttpStatusCode.BadRequest, badFollow.StatusCode);
            Assert.Equal(GatewayProblemCodes.InvalidRequest, await ReadProblemCodeAsync(badFollow));
        }

        using (var badKind = await client.PostAsJsonAsync(
                   "/livetv/api/v1/me/reminders",
                   new
                   {
                       kind = "other",
                       refId = "r1",
                       channelId = "10",
                       startUtc = "2026-12-03T13:00:00Z",
                       title = "Test",
                   }))
        {
            Assert.Equal(HttpStatusCode.BadRequest, badKind.StatusCode);
            Assert.Equal(GatewayProblemCodes.InvalidRequest, await ReadProblemCodeAsync(badKind));
        }

        using (var badDate = await client.PostAsJsonAsync(
                   "/livetv/api/v1/me/reminders",
                   new
                   {
                       kind = "game",
                       refId = "r1",
                       channelId = "10",
                       startUtc = "not-a-timestamp",
                       title = "Test",
                   }))
        {
            Assert.Equal(HttpStatusCode.BadRequest, badDate.StatusCode);
            Assert.Equal(GatewayProblemCodes.InvalidRequest, await ReadProblemCodeAsync(badDate));
        }
    }

    [Fact]
    public async Task SyncEndpoints_IsolateUsers_AndEnforceAuthAndListenerBoundaries()
    {
        using var factory = CreateFactory();
        await EnableUserAsync(factory, "42", "alice", "alpha");
        await EnableUserAsync(factory, "43", "bob", "alpha");

        using var aliceClient = CreateClientForPort(factory, PublicPort, AliceToken);
        using var bobClient = CreateClientForPort(factory, PublicPort, BobToken);

        // Alice populates all 4 sync resources (including spoofed siloUserId field that must be ignored).
        using (var favRes = await aliceClient.PutAsJsonAsync(
                   "/livetv/api/v1/me/favorites",
                   new { siloUserId = "43", channelIds = new[] { "10", "20" } }))
        {
            Assert.Equal(HttpStatusCode.OK, favRes.StatusCode);
        }

        using (var orderRes = await aliceClient.PutAsJsonAsync(
                   "/livetv/api/v1/me/channel-order",
                   new { siloUserId = "43", channelIds = new[] { "20", "10" } }))
        {
            Assert.Equal(HttpStatusCode.OK, orderRes.StatusCode);
        }

        using (var followRes = await aliceClient.PostAsJsonAsync(
                   "/livetv/api/v1/me/follows",
                   new { siloUserId = "43", teamKey = "utah-jazz", league = "nba" }))
        {
            Assert.Equal(HttpStatusCode.OK, followRes.StatusCode);
        }

        using (var remRes = await aliceClient.PostAsJsonAsync(
                   "/livetv/api/v1/me/reminders",
                   new
                   {
                       siloUserId = "43",
                       kind = "game",
                       refId = "espn:123",
                       channelId = "10",
                       startUtc = "2026-12-03T19:00:00Z",
                       title = "Alice Game",
                   }))
        {
            Assert.Equal(HttpStatusCode.OK, remRes.StatusCode);
        }

        // Bob reads empty collections on all 4 endpoints.
        foreach (var (path, prop) in new[]
                 {
                     ("/livetv/api/v1/me/favorites", "channelIds"),
                     ("/livetv/api/v1/me/channel-order", "channelIds"),
                     ("/livetv/api/v1/me/follows", "follows"),
                     ("/livetv/api/v1/me/reminders", "reminders"),
                 })
        {
            using var res = await bobClient.GetAsync(path);
            Assert.Equal(HttpStatusCode.OK, res.StatusCode);
            using var doc = JsonDocument.Parse(await res.Content.ReadAsStringAsync());
            Assert.Empty(doc.RootElement.GetProperty(prop).EnumerateArray());
        }

        // Bob cannot delete Alice's follow or reminder.
        using (var bobDelFollow = await bobClient.DeleteAsync("/livetv/api/v1/me/follows?teamKey=utah-jazz&league=nba"))
        {
            Assert.Equal(HttpStatusCode.NotFound, bobDelFollow.StatusCode);
        }

        using (var bobDelRem = await bobClient.DeleteAsync("/livetv/api/v1/me/reminders?kind=game&refId=espn:123"))
        {
            Assert.Equal(HttpStatusCode.NotFound, bobDelRem.StatusCode);
        }

        // Bob writing his own favorites and follows leaves Alice's rows untouched.
        using (var bobPut = await bobClient.PutAsJsonAsync(
                   "/livetv/api/v1/me/favorites",
                   new { channelIds = new[] { "999" } }))
        {
            Assert.Equal(HttpStatusCode.OK, bobPut.StatusCode);
        }

        using (var aliceFav = await aliceClient.GetAsync("/livetv/api/v1/me/favorites"))
        {
            using var doc = JsonDocument.Parse(await aliceFav.Content.ReadAsStringAsync());
            Assert.Equal(["10", "20"], ReadStringArray(doc.RootElement, "channelIds"));
        }

        using (var aliceFollows = await aliceClient.GetAsync("/livetv/api/v1/me/follows"))
        {
            using var doc = JsonDocument.Parse(await aliceFollows.Content.ReadAsStringAsync());
            Assert.Single(doc.RootElement.GetProperty("follows").EnumerateArray());
        }

        using (var aliceReminders = await aliceClient.GetAsync("/livetv/api/v1/me/reminders"))
        {
            using var doc = JsonDocument.Parse(await aliceReminders.Content.ReadAsStringAsync());
            Assert.Single(doc.RootElement.GetProperty("reminders").EnumerateArray());
        }

        // Auth and listener boundaries.
        using var unauthClient = CreateClientForPort(factory, PublicPort, token: null);
        using (var unauthRes = await unauthClient.GetAsync("/livetv/api/v1/me/favorites"))
        {
            Assert.Equal(HttpStatusCode.Unauthorized, unauthRes.StatusCode);
        }

        using var badTokenClient = CreateClientForPort(factory, PublicPort, token: "bad-token");
        using (var badTokenRes = await badTokenClient.GetAsync("/livetv/api/v1/me/favorites"))
        {
            Assert.Equal(HttpStatusCode.Unauthorized, badTokenRes.StatusCode);
        }

        using var impersonatedClient = CreateClientForPort(factory, PublicPort, ImpersonatedToken);
        using (var impRes = await impersonatedClient.GetAsync("/livetv/api/v1/me/favorites"))
        {
            Assert.Equal(HttpStatusCode.Forbidden, impRes.StatusCode);
            Assert.Equal(SiloAuthFailureCodes.ImpersonationNotAllowed, await ReadProblemCodeAsync(impRes));
        }

        using var charlieClient = CreateClientForPort(factory, PublicPort, CharlieToken);
        using (var charlieRes = await charlieClient.GetAsync("/livetv/api/v1/me/favorites"))
        {
            Assert.Equal(HttpStatusCode.Forbidden, charlieRes.StatusCode);
            Assert.Equal(SiloAuthFailureCodes.LiveTvNotEnabled, await ReadProblemCodeAsync(charlieRes));
        }

        using var adminPortClient = CreateClientForPort(factory, AdminPort, AliceToken);
        using (var adminPortRes = await adminPortClient.GetAsync("/livetv/api/v1/me/favorites"))
        {
            Assert.Equal(HttpStatusCode.NotFound, adminPortRes.StatusCode);
        }
    }

    [Fact]
    public async Task SyncEndpoints_ConcurrentIfMatchWrites_AreAtomic_AndAllowOnlyOneWinner()
    {
        using var factory = CreateFactory();
        await EnableUserAsync(factory, "42", "alice", "alpha");
        using var client = CreateClientForPort(factory, PublicPort, AliceToken);

        string seedEtag;
        using (var seed = await client.PutAsJsonAsync("/livetv/api/v1/me/favorites", new { channelIds = new[] { "1" } }))
        {
            Assert.Equal(HttpStatusCode.OK, seed.StatusCode);
            seedEtag = AssertQuotedStrongETag(seed);
        }

        const int racers = 8;
        var gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var tasks = Enumerable.Range(1, racers).Select(async i =>
        {
            await gate.Task;
            using var req = new HttpRequestMessage(HttpMethod.Put, "/livetv/api/v1/me/favorites");
            req.Headers.TryAddWithoutValidation("If-Match", $"\"{seedEtag}\"");
            req.Content = JsonContent.Create(new { channelIds = new[] { $"winner-{i}" } });
            using var res = await client.SendAsync(req);
            var body = await res.Content.ReadAsStringAsync();
            return (res.StatusCode, body);
        }).ToArray();

        gate.SetResult();
        var outcomes = await Task.WhenAll(tasks);

        var winners = outcomes.Where(o => o.StatusCode == HttpStatusCode.OK).ToList();
        var conflicts = outcomes.Where(o => o.StatusCode == HttpStatusCode.PreconditionFailed).ToList();
        Assert.Single(winners);
        Assert.Equal(racers - 1, conflicts.Count);

        using var winnerDoc = JsonDocument.Parse(winners[0].body);
        var winningIds = ReadStringArray(winnerDoc.RootElement, "channelIds");

        using var finalGet = await client.GetAsync("/livetv/api/v1/me/favorites");
        Assert.Equal(HttpStatusCode.OK, finalGet.StatusCode);
        using var finalDoc = JsonDocument.Parse(await finalGet.Content.ReadAsStringAsync());
        Assert.Equal(winningIds, ReadStringArray(finalDoc.RootElement, "channelIds"));
    }

    [Fact]
    public async Task RealLoopbackHttp_ExercisesUserSyncRoundTrip_CrossUserIsolation_AndStaleIfMatch()
    {
        var siloPort = AllocateFreeLoopbackPort();
        var publicPort = AllocateFreeLoopbackPort();
        var adminPort = AllocateFreeLoopbackPort();

        var siloBuilder = WebApplication.CreateSlimBuilder();
        siloBuilder.WebHost.UseKestrel(kestrel => kestrel.Listen(IPAddress.Loopback, siloPort));
        await using var mockSilo = siloBuilder.Build();
        mockSilo.MapGet("/api/v2/account/me", (HttpContext ctx) =>
        {
            var auth = ctx.Request.Headers.Authorization.ToString();
            var token = auth.StartsWith("Bearer ", StringComparison.OrdinalIgnoreCase)
                ? auth["Bearer ".Length..].Trim()
                : null;
            return token switch
            {
                AdminToken => Results.Ok(new { id = "7", username = "root", role = "admin" }),
                AliceToken => Results.Ok(new { id = "42", username = "alice", role = "user" }),
                BobToken => Results.Ok(new { id = "43", username = "bob", role = "user" }),
                _ => Results.Unauthorized(),
            };
        });

        await mockSilo.StartAsync();
        try
        {
            var gatewayBuilder = WebApplication.CreateBuilder();
            gatewayBuilder.Configuration.AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["GRAINWAVE_SILO_BASE_URL"] = $"http://127.0.0.1:{siloPort}",
                ["GRAINWAVE_PUBLIC_URLS"] = $"http://127.0.0.1:{publicPort}",
                ["GRAINWAVE_ADMIN_URLS"] = $"http://127.0.0.1:{adminPort}",
                ["GRAINWAVE_DATA_DIR"] = _tempDir,
                ["GRAINWAVE_DATA_KEY_FILE"] = Path.Combine(_tempDir, "loopback-data.key"),
                ["GRAINWAVE_BACKENDS_FILE"] = _backendsFile,
            });

            gatewayBuilder.Services
                .AddOptions<GatewayOptions>()
                .Configure<IConfiguration>((options, configuration) => options.Load(configuration))
                .ValidateOnStart();
            gatewayBuilder.Services.AddSingleton<IValidateOptions<GatewayOptions>, GatewayOptionsValidator>();
            gatewayBuilder.Services.AddGatewayAuthentication();
            gatewayBuilder.Services.AddGatewayStorage();
            gatewayBuilder.Services.AddDispatcharrProvisioning();
            gatewayBuilder.Services.AddGatewayCatalog();
            gatewayBuilder.Services.AddGatewayGuide();

            // Replace provisioner & DispatcharrClient only so background loops do not touch external hosts.
            gatewayBuilder.Services.RemoveAll<IDispatcharrProvisioner>();
            gatewayBuilder.Services.AddSingleton<IDispatcharrProvisioner>(new FakeProvisioner());
            gatewayBuilder.Services.RemoveAll<IDispatcharrClient>();
            gatewayBuilder.Services.AddSingleton<IDispatcharrClient>(provider =>
                new DispatcharrClient(
                    new HttpClient(new EmptyDispatcharrHandler()),
                    provider.GetRequiredService<ILogger<DispatcharrClient>>()));

            gatewayBuilder.WebHost.ConfigureKestrel((context, kestrel) =>
            {
                var options = GatewayOptions.FromConfiguration(context.Configuration);
                KestrelListeners.Apply(kestrel, options);
            });

            await using var gateway = gatewayBuilder.Build();
            gateway.UseMiddleware<PublicPathBaseMiddleware>();
            gateway.UseRouting();
            gateway.UseMiddleware<FailedAuthRateLimitMiddleware>();
            gateway.UseAuthentication();
            gateway.UseAuthorization();
            gateway.MapGatewayEndpoints();
            gateway.MapAdminEndpoints();

            await gateway.StartAsync();
            try
            {
                using var http = new HttpClient();

                foreach (var (uid, username) in new[] { ("42", "alice"), ("43", "bob") })
                {
                    using var putUser = new HttpRequestMessage(
                        HttpMethod.Put,
                        $"http://127.0.0.1:{adminPort}/admin/api/users/{uid}");
                    putUser.Headers.Authorization = new("Bearer", AdminToken);
                    putUser.Headers.TryAddWithoutValidation("X-Grainwave-Admin", "1");
                    putUser.Content = JsonContent.Create(new
                    {
                        username,
                        enabled = true,
                        backendId = "alpha",
                        streamLimit = 2,
                    });
                    using var putRes = await http.SendAsync(putUser);
                    Assert.Equal(HttpStatusCode.OK, putRes.StatusCode);
                }

                // 1. Real TCP favorites GET -> PUT (If-Match) -> 304 -> stale If-Match 412.
                string favEtag0;
                using (var req = new HttpRequestMessage(HttpMethod.Get, $"http://127.0.0.1:{publicPort}/livetv/api/v1/me/favorites"))
                {
                    req.Headers.Authorization = new("Bearer", AliceToken);
                    using var res = await http.SendAsync(req);
                    Assert.Equal(HttpStatusCode.OK, res.StatusCode);
                    favEtag0 = AssertQuotedStrongETag(res);
                }

                string favEtag1;
                using (var req = new HttpRequestMessage(HttpMethod.Put, $"http://127.0.0.1:{publicPort}/livetv/api/v1/me/favorites"))
                {
                    req.Headers.Authorization = new("Bearer", AliceToken);
                    req.Headers.TryAddWithoutValidation("If-Match", $"\"{favEtag0}\"");
                    req.Content = JsonContent.Create(new { channelIds = new[] { "201", "101" } });
                    using var res = await http.SendAsync(req);
                    Assert.Equal(HttpStatusCode.OK, res.StatusCode);
                    favEtag1 = AssertQuotedStrongETag(res);
                    using var doc = JsonDocument.Parse(await res.Content.ReadAsStringAsync());
                    Assert.Equal(["201", "101"], ReadStringArray(doc.RootElement, "channelIds"));
                }

                using (var req304 = new HttpRequestMessage(HttpMethod.Get, $"http://127.0.0.1:{publicPort}/livetv/api/v1/me/favorites"))
                {
                    req304.Headers.Authorization = new("Bearer", AliceToken);
                    req304.Headers.TryAddWithoutValidation("If-None-Match", $"\"{favEtag1}\"");
                    using var res = await http.SendAsync(req304);
                    Assert.Equal(HttpStatusCode.NotModified, res.StatusCode);
                }

                using (var req412 = new HttpRequestMessage(HttpMethod.Put, $"http://127.0.0.1:{publicPort}/livetv/api/v1/me/favorites"))
                {
                    req412.Headers.Authorization = new("Bearer", AliceToken);
                    req412.Headers.TryAddWithoutValidation("If-Match", $"\"{favEtag0}\"");
                    req412.Content = JsonContent.Create(new { channelIds = new[] { "999" } });
                    using var res = await http.SendAsync(req412);
                    Assert.Equal(HttpStatusCode.PreconditionFailed, res.StatusCode);
                    Assert.Equal(GatewayProblemCodes.PreconditionFailed, await ReadProblemCodeAsync(res));
                }

                // 2. Real TCP channel-order PUT + GET round-trip.
                using (var req = new HttpRequestMessage(HttpMethod.Put, $"http://127.0.0.1:{publicPort}/livetv/api/v1/me/channel-order"))
                {
                    req.Headers.Authorization = new("Bearer", AliceToken);
                    req.Content = JsonContent.Create(new { channelIds = new[] { "50", "40" } });
                    using var res = await http.SendAsync(req);
                    Assert.Equal(HttpStatusCode.OK, res.StatusCode);
                }

                // 3. Real TCP follows & reminders round-trip + cross-user isolation + stale 412.
                string followEtag0;
                using (var req = new HttpRequestMessage(HttpMethod.Get, $"http://127.0.0.1:{publicPort}/livetv/api/v1/me/follows"))
                {
                    req.Headers.Authorization = new("Bearer", AliceToken);
                    using var res = await http.SendAsync(req);
                    Assert.Equal(HttpStatusCode.OK, res.StatusCode);
                    followEtag0 = AssertQuotedStrongETag(res);
                }

                string followEtag1;
                using (var req = new HttpRequestMessage(HttpMethod.Post, $"http://127.0.0.1:{publicPort}/livetv/api/v1/me/follows"))
                {
                    req.Headers.Authorization = new("Bearer", AliceToken);
                    req.Headers.TryAddWithoutValidation("If-Match", $"\"{followEtag0}\"");
                    req.Content = JsonContent.Create(new { teamKey = "utah-jazz", league = "nba" });
                    using var res = await http.SendAsync(req);
                    Assert.Equal(HttpStatusCode.OK, res.StatusCode);
                    followEtag1 = AssertQuotedStrongETag(res);
                }

                using (var reqRem = new HttpRequestMessage(HttpMethod.Post, $"http://127.0.0.1:{publicPort}/livetv/api/v1/me/reminders"))
                {
                    reqRem.Headers.Authorization = new("Bearer", AliceToken);
                    reqRem.Content = JsonContent.Create(new
                    {
                        kind = "game",
                        refId = "espn:401",
                        channelId = "7001",
                        startUtc = "2026-12-03T23:00:00Z",
                        title = "Jazz Game",
                    });
                    using var res = await http.SendAsync(reqRem);
                    Assert.Equal(HttpStatusCode.OK, res.StatusCode);
                }

                // Bob cannot read or delete Alice's state over real TCP.
                using (var bobFav = new HttpRequestMessage(HttpMethod.Get, $"http://127.0.0.1:{publicPort}/livetv/api/v1/me/favorites"))
                {
                    bobFav.Headers.Authorization = new("Bearer", BobToken);
                    using var res = await http.SendAsync(bobFav);
                    Assert.Equal(HttpStatusCode.OK, res.StatusCode);
                    using var doc = JsonDocument.Parse(await res.Content.ReadAsStringAsync());
                    Assert.Empty(doc.RootElement.GetProperty("channelIds").EnumerateArray());
                }

                using (var bobDel = new HttpRequestMessage(
                           HttpMethod.Delete,
                           $"http://127.0.0.1:{publicPort}/livetv/api/v1/me/follows?teamKey=utah-jazz&league=nba"))
                {
                    bobDel.Headers.Authorization = new("Bearer", BobToken);
                    using var res = await http.SendAsync(bobDel);
                    Assert.Equal(HttpStatusCode.NotFound, res.StatusCode);
                }

                // Alice deletes her follow using matching ETag -> 200 OK.
                using (var aliceDel = new HttpRequestMessage(
                           HttpMethod.Delete,
                           $"http://127.0.0.1:{publicPort}/livetv/api/v1/me/follows?teamKey=utah-jazz&league=nba"))
                {
                    aliceDel.Headers.Authorization = new("Bearer", AliceToken);
                    aliceDel.Headers.TryAddWithoutValidation("If-Match", $"\"{followEtag1}\"");
                    using var res = await http.SendAsync(aliceDel);
                    Assert.Equal(HttpStatusCode.OK, res.StatusCode);
                    using var doc = JsonDocument.Parse(await res.Content.ReadAsStringAsync());
                    Assert.Empty(doc.RootElement.GetProperty("follows").EnumerateArray());
                }

                // Admin port rejects /livetv/api/v1/me/favorites with 404.
                using (var adminPortReq = new HttpRequestMessage(
                           HttpMethod.Get,
                           $"http://127.0.0.1:{adminPort}/livetv/api/v1/me/favorites"))
                {
                    adminPortReq.Headers.Authorization = new("Bearer", AliceToken);
                    using var res = await http.SendAsync(adminPortReq);
                    Assert.Equal(HttpStatusCode.NotFound, res.StatusCode);
                }
            }
            finally
            {
                await gateway.StopAsync();
            }
        }
        finally
        {
            await mockSilo.StopAsync();
        }
    }

    [Fact]
    public async Task ChannelOrder_AcceptsLargeLineups_RejectsOverLimit_AndFavoritesStayCappedAt500()
    {
        using var factory = CreateFactory();
        await EnableUserAsync(factory, "42", "alice", "alpha");
        using var client = CreateClientForPort(factory, PublicPort, AliceToken);

        var twoThousandFiveHundred = Enumerable.Range(1, 2500).Select(i => $"ch-{i}").ToArray();
        using (var putBig = new HttpRequestMessage(HttpMethod.Put, "/livetv/api/v1/me/channel-order"))
        {
            putBig.Headers.TryAddWithoutValidation("If-Match", "*");
            putBig.Content = JsonContent.Create(new { channelIds = twoThousandFiveHundred });
            using var res = await client.SendAsync(putBig);
            Assert.Equal(HttpStatusCode.OK, res.StatusCode);
        }

        using (var getBig = await client.GetAsync("/livetv/api/v1/me/channel-order"))
        {
            Assert.Equal(HttpStatusCode.OK, getBig.StatusCode);
            using var doc = JsonDocument.Parse(await getBig.Content.ReadAsStringAsync());
            Assert.Equal(twoThousandFiveHundred, ReadStringArray(doc.RootElement, "channelIds"));
        }

        var tenThousandOne = Enumerable.Range(1, 10001).Select(i => $"ch-{i}").ToArray();
        using (var badBig = new HttpRequestMessage(HttpMethod.Put, "/livetv/api/v1/me/channel-order"))
        {
            badBig.Headers.TryAddWithoutValidation("If-Match", "*");
            badBig.Content = JsonContent.Create(new { channelIds = tenThousandOne });
            using var res = await client.SendAsync(badBig);
            Assert.Equal(HttpStatusCode.BadRequest, res.StatusCode);
            Assert.Equal(GatewayProblemCodes.InvalidRequest, await ReadProblemCodeAsync(res));
        }

        var fiveHundredOne = Enumerable.Range(1, 501).Select(i => $"fav-{i}").ToArray();
        using (var badFav = new HttpRequestMessage(HttpMethod.Put, "/livetv/api/v1/me/favorites"))
        {
            badFav.Headers.TryAddWithoutValidation("If-Match", "*");
            badFav.Content = JsonContent.Create(new { channelIds = fiveHundredOne });
            using var res = await client.SendAsync(badFav);
            Assert.Equal(HttpStatusCode.BadRequest, res.StatusCode);
            Assert.Equal(GatewayProblemCodes.InvalidRequest, await ReadProblemCodeAsync(res));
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
                services.RemoveAll<IDispatcharrClient>();
                services.AddSingleton<IDispatcharrClient>(provider =>
                    new DispatcharrClient(
                        new HttpClient(new EmptyDispatcharrHandler()),
                        provider.GetRequiredService<ILogger<DispatcharrClient>>()));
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
        using var res = await adminClient.PutAsJsonAsync(
            $"/admin/api/users/{siloUserId}",
            new { username, enabled = true, backendId, streamLimit = 2 });
        Assert.Equal(HttpStatusCode.OK, res.StatusCode);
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

    private static string AssertQuotedStrongETag(HttpResponseMessage response)
    {
        Assert.NotNull(response.Headers.ETag);
        Assert.False(response.Headers.ETag!.IsWeak);
        var tag = response.Headers.ETag.Tag;
        Assert.StartsWith("\"", tag);
        Assert.EndsWith("\"", tag);
        Assert.True(tag.Length > 2);
        return tag[1..^1];
    }

    private static string[] ReadStringArray(JsonElement root, string propertyName) =>
        root.GetProperty(propertyName)
            .EnumerateArray()
            .Select(static e => e.GetString() ?? string.Empty)
            .ToArray();

    private static async Task<string?> ReadProblemCodeAsync(HttpResponseMessage response)
    {
        using var document = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        return document.RootElement.TryGetProperty("code", out var code) ? code.GetString() : null;
    }

    private string WriteBackendsFile(params DispatcharrBackendConfig[] backends)
    {
        var path = Path.Combine(_tempDir, $"backends-{Guid.NewGuid():N}.json");
        var payload = backends.Select(static b => new
        {
            id = b.Id,
            name = b.Name,
            baseUrl = b.BaseUrl,
            adminApiKeyFile = b.AdminApiKeyFile,
            channelProfileId = b.ChannelProfileId,
        });
        File.WriteAllText(path, JsonSerializer.Serialize(payload));
        return path;
    }

    private static string CreateTempDir()
    {
        var dir = Path.Combine(
            Path.GetTempPath(),
            $"grainwave-usersync-tests-{Guid.NewGuid():N}");
        Directory.CreateDirectory(dir);
        return dir;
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
        public Task<SiloAccountResult> GetAccountAsync(string token, CancellationToken cancellationToken)
        {
            var result = token switch
            {
                AdminToken => SiloAccountResult.Valid(AdminAccount),
                AliceToken => SiloAccountResult.Valid(AliceAccount),
                BobToken => SiloAccountResult.Valid(BobAccount),
                CharlieToken => SiloAccountResult.Valid(CharlieAccount),
                ImpersonatedToken => SiloAccountResult.Valid(ImpersonatedAccount),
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
