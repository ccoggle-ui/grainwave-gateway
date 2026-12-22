// SPDX-License-Identifier: AGPL-3.0-or-later
using System.Collections.Concurrent;
using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Dapper;
using Grainwave.LiveGateway.Auth;
using Grainwave.LiveGateway.Catalog;
using Grainwave.LiveGateway.Configuration;
using Grainwave.LiveGateway.Endpoints;
using Grainwave.LiveGateway.Guide;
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
using Microsoft.Extensions.Options;

namespace Grainwave.LiveGateway.Tests;

public sealed class ChannelGroupLayoutTests : IDisposable
{
    private const int AdminPort = 18991;
    private const int PublicPort = 18990;
    private const string AdminToken = "synthetic-layout-admin-token";
    private const string UserToken = "synthetic-layout-user-token";

    private static readonly SiloAccount AdminAccount = new("7", "root", "admin", null);
    private static readonly SiloAccount AliceAccount = new("42", "alice", "user", null);

    private readonly string _tempDir;
    private readonly string _backendsFile;

    public ChannelGroupLayoutTests()
    {
        _tempDir = Path.Combine(
            Path.GetTempPath(),
            $"grainwave-group-layout-tests-{Guid.NewGuid():N}");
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
    public async Task Projection_MergeTwoGroups_ProducesSingleNegativeIdSummedCountRePointsChannelsAndHidesMergedGroups()
    {
        using var harness = await CreateStoreHarnessAsync();
        var projection = new ChannelLayoutProjection(harness.Store);

        var put = await harness.Store.PutLayoutAsync(
            "main",
            new ChannelGroupLayoutDocument(
                Groups:
                [
                    new ChannelGroupOverride(10, MergeTargetId: -100),
                    new ChannelGroupOverride(11, MergeTargetId: -100),
                ],
                MergedGroups:
                [
                    new MergedChannelGroup(-100, "  Live Sports  ", Position: 0, SportsOnly: true),
                    new MergedChannelGroup(-200, "Empty Merged", Position: 1, SportsOnly: false),
                ],
                NameRules: []),
            expectedRevision: 0);

        Assert.Equal(ChannelGroupLayoutPutStatus.Succeeded, put.Status);
        var sportsMergedId = put.Layout!.Document.MergedGroups[0].Id!.Value;
        Assert.True(sportsMergedId < 0);
        Assert.Equal("Live Sports", put.Layout.Document.MergedGroups[0].Name);

        var raw = BuildSampleSnapshot(
            "raw-etag-merge",
            groups:
            [
                new CatalogGroup(10, "NFL", Order: 0, ChannelCount: 2),
                new CatalogGroup(11, "NBA", Order: 1, ChannelCount: 1),
                new CatalogGroup(20, "News", Order: 2, ChannelCount: 1),
            ],
            channels:
            [
                new CatalogChannel(101, "u101", 10.0, "NFL 1", "nfl1", 1, 10, null, null),
                new CatalogChannel(102, "u102", 11.0, "NFL 2", "nfl2", 2, 10, null, null),
                new CatalogChannel(103, "u103", 12.0, "NBA 1", "nba1", 3, 11, null, null),
                new CatalogChannel(201, "u201", 20.0, "News 1", "news1", 4, 20, null, null),
            ]);

        var projected = projection.Project(raw);

        // Merged-away groups (10, 11) and empty merged group (-2) disappear.
        Assert.Equal(2, projected.Groups.Count);
        Assert.Equal(sportsMergedId, projected.Groups[0].Id);
        Assert.Equal("Live Sports", projected.Groups[0].Name);
        Assert.Equal(0, projected.Groups[0].Order);
        Assert.Equal(3, projected.Groups[0].ChannelCount);
        Assert.True(projected.Groups[0].SportsOnly);

        Assert.Equal(20, projected.Groups[1].Id);
        Assert.Equal("News", projected.Groups[1].Name);
        Assert.Equal(1, projected.Groups[1].Order);
        Assert.Equal(1, projected.Groups[1].ChannelCount);
        Assert.False(projected.Groups[1].SportsOnly);

        // Channels of sportsOnly merged group are still delivered, re-pointed to the negative id.
        Assert.Equal(4, projected.Channels.Count);
        Assert.Equal(sportsMergedId, projected.Channels[0].GroupId);
        Assert.Equal(sportsMergedId, projected.Channels[1].GroupId);
        Assert.Equal(sportsMergedId, projected.Channels[2].GroupId);
        Assert.Equal(20, projected.Channels[3].GroupId);
    }

    [Fact]
    public async Task Projection_Rename_UpdatesDisplayNameAndTrimsWhitespace()
    {
        using var harness = await CreateStoreHarnessAsync();
        var projection = new ChannelLayoutProjection(harness.Store);

        var put = await harness.Store.PutLayoutAsync(
            "main",
            new ChannelGroupLayoutDocument(
                Groups: [new ChannelGroupOverride(15, DisplayName: "  World News  ", SportsOnly: false)],
                MergedGroups: [],
                NameRules: []),
            expectedRevision: 0);

        Assert.Equal(ChannelGroupLayoutPutStatus.Succeeded, put.Status);
        Assert.Equal("World News", put.Layout!.Document.Groups[0].DisplayName);

        var raw = BuildSampleSnapshot(
            "raw-etag-rename",
            groups: [new CatalogGroup(15, "News", Order: 0, ChannelCount: 2)],
            channels:
            [
                new CatalogChannel(1, "u1", 1.0, "CNN", null, null, 15, null, null),
                new CatalogChannel(2, "u2", 2.0, "BBC", null, null, 15, null, null),
            ]);

        var projected = projection.Project(raw);
        var group = Assert.Single(projected.Groups);
        Assert.Equal(15, group.Id);
        Assert.Equal("World News", group.Name);
        Assert.Equal(2, group.ChannelCount);
        Assert.False(group.SportsOnly);
        Assert.All(projected.Channels, static c => Assert.Equal(15, c.GroupId));
    }

    [Fact]
    public async Task Projection_Order_PositionedFirstThenRestInDispatcharrOrder()
    {
        using var harness = await CreateStoreHarnessAsync();
        var projection = new ChannelLayoutProjection(harness.Store);

        var put = await harness.Store.PutLayoutAsync(
            "main",
            new ChannelGroupLayoutDocument(
                Groups:
                [
                    new ChannelGroupOverride(40, Position: 0),
                    new ChannelGroupOverride(20, Position: 5),
                ],
                MergedGroups: [],
                NameRules: []),
            expectedRevision: 0);
        Assert.Equal(ChannelGroupLayoutPutStatus.Succeeded, put.Status);

        var raw = BuildSampleSnapshot(
            "raw-etag-order",
            groups:
            [
                new CatalogGroup(10, "Alpha", Order: 0, ChannelCount: 1),
                new CatalogGroup(20, "Beta", Order: 1, ChannelCount: 1),
                new CatalogGroup(30, "Gamma", Order: 2, ChannelCount: 1),
                new CatalogGroup(40, "Delta", Order: 3, ChannelCount: 1),
            ],
            channels:
            [
                new CatalogChannel(1, "u1", 1.0, "Ch A", null, null, 10, null, null),
                new CatalogChannel(2, "u2", 2.0, "Ch B", null, null, 20, null, null),
                new CatalogChannel(3, "u3", 3.0, "Ch G", null, null, 30, null, null),
                new CatalogChannel(4, "u4", 4.0, "Ch D", null, null, 40, null, null),
            ]);

        var projected = projection.Project(raw);
        Assert.Equal([40, 20, 10, 30], projected.Groups.Select(static g => g.Id).ToArray());
        Assert.Equal([0, 1, 2, 3], projected.Groups.Select(static g => g.Order).ToArray());
    }

    [Fact]
    public async Task Projection_NameRule_NewRawGroupJoinsMergedGroupWithoutAdminEdit()
    {
        using var harness = await CreateStoreHarnessAsync();
        var projection = new ChannelLayoutProjection(harness.Store);

        var put = await harness.Store.PutLayoutAsync(
            "main",
            new ChannelGroupLayoutDocument(
                Groups: [],
                MergedGroups:
                [
                    new MergedChannelGroup(-1, "Live Sports", Position: 0, SportsOnly: true),
                ],
                NameRules:
                [
                    new ChannelGroupNameRule(ChannelGroupNameRuleMatchTypes.Prefix, "Live Sports | ", MergeTargetId: -1),
                    new ChannelGroupNameRule(ChannelGroupNameRuleMatchTypes.Exact, "PPV Events", MergeTargetId: -1),
                ]),
            expectedRevision: 0);

        Assert.Equal(ChannelGroupLayoutPutStatus.Succeeded, put.Status);
        var mergedId = put.Layout!.Document.MergedGroups[0].Id!.Value;
        Assert.Equal("Live Sports | ", put.Layout.Document.NameRules[0].Pattern);

        // Initial catalog before NHL season starts: only NBA exists.
        var beforeNhl = BuildSampleSnapshot(
            "raw-etag-1",
            groups:
            [
                new CatalogGroup(30, "Live Sports | NBA", Order: 0, ChannelCount: 1),
                new CatalogGroup(40, "News", Order: 1, ChannelCount: 1),
            ],
            channels:
            [
                new CatalogChannel(301, "u301", 301.0, "NBA Game 1", null, null, 30, null, null),
                new CatalogChannel(401, "u401", 401.0, "News 1", null, null, 40, null, null),
            ]);

        var projectedBefore = projection.Project(beforeNhl);
        Assert.Equal(2, projectedBefore.Groups.Count);
        Assert.Equal(mergedId, projectedBefore.Groups[0].Id);
        Assert.Equal(1, projectedBefore.Groups[0].ChannelCount);

        // Season starts: Teamarr creates "Live Sports | NHL" and "PPV Events" with no admin edit.
        var afterNhl = BuildSampleSnapshot(
            "raw-etag-2",
            groups:
            [
                new CatalogGroup(30, "Live Sports | NBA", Order: 0, ChannelCount: 1),
                new CatalogGroup(31, "Live Sports | NHL", Order: 1, ChannelCount: 2),
                new CatalogGroup(32, "PPV Events", Order: 2, ChannelCount: 1),
                new CatalogGroup(40, "News", Order: 3, ChannelCount: 1),
            ],
            channels:
            [
                new CatalogChannel(301, "u301", 301.0, "NBA Game 1", null, null, 30, null, null),
                new CatalogChannel(311, "u311", 311.0, "NHL Game 1", null, null, 31, null, null),
                new CatalogChannel(312, "u312", 312.0, "NHL Game 2", null, null, 31, null, null),
                new CatalogChannel(321, "u321", 321.0, "UFC Main", null, null, 32, null, null),
                new CatalogChannel(401, "u401", 401.0, "News 1", null, null, 40, null, null),
            ]);

        var projectedAfter = projection.Project(afterNhl);
        Assert.Equal(2, projectedAfter.Groups.Count);
        Assert.Equal(mergedId, projectedAfter.Groups[0].Id);
        Assert.Equal("Live Sports", projectedAfter.Groups[0].Name);
        Assert.Equal(4, projectedAfter.Groups[0].ChannelCount);
        Assert.True(projectedAfter.Groups[0].SportsOnly);
        Assert.DoesNotContain(projectedAfter.Groups, static g => g.Id is 30 or 31 or 32);

        Assert.Equal(mergedId, projectedAfter.Channels.Single(c => c.Id == 311).GroupId);
        Assert.Equal(mergedId, projectedAfter.Channels.Single(c => c.Id == 312).GroupId);
        Assert.Equal(mergedId, projectedAfter.Channels.Single(c => c.Id == 321).GroupId);
        Assert.Equal(40, projectedAfter.Channels.Single(c => c.Id == 401).GroupId);
    }

    [Fact]
    public async Task Projection_EmptyLayout_MatchesRawOutputExactlyApartFromSportsOnlyFalse()
    {
        using var harness = await CreateStoreHarnessAsync();
        var projection = new ChannelLayoutProjection(harness.Store);

        var raw = BuildSampleSnapshot(
            "0123456789abcdef0123456789abcdef01234567",
            groups:
            [
                new CatalogGroup(12, "Sports", Order: 0, ChannelCount: 2),
                new CatalogGroup(15, "News", Order: 1, ChannelCount: 1),
            ],
            channels:
            [
                new CatalogChannel(201, "u201", 206.0, "ESPN", "espn.us", 1, 12, 88, "/api/v1/logos/main/88"),
                new CatalogChannel(202, "u202", 207.0, "FS1", "fs1.us", 2, 12, null, null),
                new CatalogChannel(203, "u203", 10.0, "CNN", "cnn.us", 3, 15, null, null),
                new CatalogChannel(204, "u204", 11.0, "Ungrouped", null, null, 0, null, null),
            ]);

        var projected = projection.Project(raw);
        Assert.Same(raw, projected);
        Assert.Equal(raw.ETag, projected.ETag);
        Assert.All(projected.Groups, static g => Assert.False(g.SportsOnly));
    }

    [Fact]
    public async Task Projection_CachesByBackendRawETagAndRevision_AndPropagatesStaleChanges()
    {
        using var harness = await CreateStoreHarnessAsync();
        var projection = new ChannelLayoutProjection(harness.Store);

        var raw = BuildSampleSnapshot(
            "aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa",
            groups: [new CatalogGroup(10, "Sports", Order: 0, ChannelCount: 1)],
            channels: [new CatalogChannel(101, "u101", 10.0, "ESPN", null, null, 10, null, null)]);

        var put1 = await harness.Store.PutLayoutAsync(
            "main",
            new ChannelGroupLayoutDocument(
                Groups: [new ChannelGroupOverride(10, DisplayName: "Athletics")],
                MergedGroups: [],
                NameRules: []),
            expectedRevision: 0);
        Assert.Equal(ChannelGroupLayoutPutStatus.Succeeded, put1.Status);

        var first = projection.Project(raw);
        var second = projection.Project(raw);
        Assert.Same(first, second);
        Assert.NotEqual(raw.ETag, first.ETag);

        // Stale flag flip preserves groups/channels while exposing Stale = true.
        var staleRaw = raw with { Stale = true };
        var staleProjected = projection.Project(staleRaw);
        Assert.True(staleProjected.Stale);
        Assert.Equal(first.ETag, staleProjected.ETag);
        Assert.Equal(first.Groups, staleProjected.Groups);

        // Layout revision change invalidates cache and changes ETag.
        var put2 = await harness.Store.PutLayoutAsync(
            "main",
            new ChannelGroupLayoutDocument(
                Groups: [new ChannelGroupOverride(10, DisplayName: "Sports & Live")],
                MergedGroups: [],
                NameRules: []),
            expectedRevision: 1);
        Assert.Equal(ChannelGroupLayoutPutStatus.Succeeded, put2.Status);

        var third = projection.Project(raw);
        Assert.NotEqual(first.ETag, third.ETag);
        Assert.Equal("Sports & Live", third.Groups[0].Name);
    }

    [Fact]
    public async Task Endpoints_ChannelsAndSearchUseLayout_LayoutChangeInvalidatesETag_AndRawSnapshotIsUnchanged()
    {
        var raw = BuildSampleSnapshot(
            "1111111111111111111111111111111111111111",
            groups:
            [
                new CatalogGroup(10, "Live Sports | NFL", Order: 0, ChannelCount: 1),
                new CatalogGroup(11, "Live Sports | NHL", Order: 1, ChannelCount: 1),
                new CatalogGroup(20, "News", Order: 2, ChannelCount: 1),
            ],
            channels:
            [
                new CatalogChannel(101, "u101", 10.0, "NFL RedZone", "nfl.rz", 1, 10, 5, "/livetv/api/v1/logos/main/5"),
                new CatalogChannel(102, "u102", 11.0, "NHL Center Ice", "nhl.ci", 2, 11, null, null),
                new CatalogChannel(201, "u201", 20.0, "Evening News", "news.1", 3, 20, null, null),
            ]);

        var catalog = new FakeChannelCatalog();
        catalog.SetSnapshot(raw);

        using var factory = CreateFactory(catalog);
        using var adminClient = CreateClientForPort(factory, AdminPort, AdminToken);
        await EnableAliceAsync(adminClient);

        using var userClient = CreateClientForPort(factory, PublicPort, UserToken);

        // 1. Empty layout: /channels matches raw output with sportsOnly:false and raw ETag.
        string initialETag;
        using (var initialRes = await userClient.GetAsync("/livetv/api/v1/channels"))
        {
            Assert.Equal(HttpStatusCode.OK, initialRes.StatusCode);
            Assert.Equal($"\"{raw.ETag}\"", initialRes.Headers.ETag?.Tag);
            using var doc = JsonDocument.Parse(await initialRes.Content.ReadAsStringAsync());
            initialETag = doc.RootElement.GetProperty("etag").GetString()!;
            Assert.Equal(raw.ETag, initialETag);

            var groups = doc.RootElement.GetProperty("groups").EnumerateArray().ToList();
            Assert.Equal(3, groups.Count);
            Assert.All(groups, static g => Assert.False(g.GetProperty("sportsOnly").GetBoolean()));
        }

        // 2. Apply layout through IChannelGroupLayoutService (5.2 contract).
        var layoutService = factory.Services.GetRequiredService<IChannelGroupLayoutService>();
        var editorBefore = await layoutService.GetEditorStateAsync("main");
        Assert.Equal(0, editorBefore.Layout.Revision);
        Assert.True(editorBefore.CatalogAvailable);
        Assert.Equal(3, editorBefore.RawGroups.Count);
        Assert.Equal([10, 11, 20], editorBefore.RawGroups.Select(static g => g.Id).ToArray());

        var putResult = await layoutService.PutAsync(
            "main",
            new ChannelGroupLayoutDocument(
                Groups: [new ChannelGroupOverride(20, DisplayName: "Headlines", Position: 1)],
                MergedGroups: [new MergedChannelGroup(-1, "Live Sports", Position: 0, SportsOnly: true)],
                NameRules: [new ChannelGroupNameRule("prefix", "Live Sports | ", MergeTargetId: -1)]),
            expectedRevision: 0);
        Assert.Equal(ChannelGroupLayoutPutStatus.Succeeded, putResult.Status);
        var mergedId = putResult.Layout!.Document.MergedGroups[0].Id!.Value;
        Assert.True(mergedId < 0);

        // 3. Old ETag in If-None-Match must now return 200 with a new ETag.
        string updatedETag;
        using (var req = new HttpRequestMessage(HttpMethod.Get, "/livetv/api/v1/channels"))
        {
            req.Headers.TryAddWithoutValidation("If-None-Match", $"\"{initialETag}\"");
            using var res = await userClient.SendAsync(req);
            Assert.Equal(HttpStatusCode.OK, res.StatusCode);

            using var doc = JsonDocument.Parse(await res.Content.ReadAsStringAsync());
            updatedETag = doc.RootElement.GetProperty("etag").GetString()!;
            Assert.NotEqual(initialETag, updatedETag);
            Assert.Equal($"\"{updatedETag}\"", res.Headers.ETag?.Tag);

            var groups = doc.RootElement.GetProperty("groups").EnumerateArray().ToList();
            Assert.Equal(2, groups.Count);
            Assert.Equal(mergedId, groups[0].GetProperty("id").GetInt32());
            Assert.Equal("Live Sports", groups[0].GetProperty("name").GetString());
            Assert.Equal(0, groups[0].GetProperty("order").GetInt32());
            Assert.Equal(2, groups[0].GetProperty("channelCount").GetInt32());
            Assert.True(groups[0].GetProperty("sportsOnly").GetBoolean());

            Assert.Equal(20, groups[1].GetProperty("id").GetInt32());
            Assert.Equal("Headlines", groups[1].GetProperty("name").GetString());
            Assert.Equal(1, groups[1].GetProperty("order").GetInt32());
            Assert.Equal(1, groups[1].GetProperty("channelCount").GetInt32());
            Assert.False(groups[1].GetProperty("sportsOnly").GetBoolean());

            var channels = doc.RootElement.GetProperty("channels").EnumerateArray().ToList();
            Assert.Equal(3, channels.Count);
            Assert.Equal(mergedId, channels.Single(c => c.GetProperty("id").GetInt32() == 101).GetProperty("groupId").GetInt32());
            Assert.Equal(mergedId, channels.Single(c => c.GetProperty("id").GetInt32() == 102).GetProperty("groupId").GetInt32());
            Assert.Equal(20, channels.Single(c => c.GetProperty("id").GetInt32() == 201).GetProperty("groupId").GetInt32());
        }

        // 4. Updated ETag honours 304 Not Modified.
        using (var req304 = new HttpRequestMessage(HttpMethod.Get, "/livetv/api/v1/channels"))
        {
            req304.Headers.TryAddWithoutValidation("If-None-Match", $"\"{updatedETag}\"");
            using var res304 = await userClient.SendAsync(req304);
            Assert.Equal(HttpStatusCode.NotModified, res304.StatusCode);
        }

        // 5. /api/v1/search returns the same projected layout group ids.
        using (var searchRes = await userClient.GetAsync("/livetv/api/v1/search?q=nhl"))
        {
            Assert.Equal(HttpStatusCode.OK, searchRes.StatusCode);
            using var doc = JsonDocument.Parse(await searchRes.Content.ReadAsStringAsync());
            var hit = Assert.Single(doc.RootElement.GetProperty("channels").EnumerateArray());
            Assert.Equal(102, hit.GetProperty("id").GetInt32());
            Assert.Equal(mergedId, hit.GetProperty("groupId").GetInt32());
        }

        // 6. Raw snapshot (what sports reads) is completely untouched by the layout.
        var rawFromCatalog = factory.Services.GetRequiredService<IChannelCatalog>().GetSnapshot("main");
        Assert.NotNull(rawFromCatalog);
        Assert.Equal(raw.ETag, rawFromCatalog.ETag);
        Assert.Equal([10, 11, 20], rawFromCatalog.Groups.Select(static g => g.Id).ToArray());
        Assert.Equal(["Live Sports | NFL", "Live Sports | NHL", "News"], rawFromCatalog.Groups.Select(static g => g.Name).ToArray());
        Assert.Equal(10, rawFromCatalog.Channels.Single(c => c.Id == 101).GroupId);
        Assert.Equal(11, rawFromCatalog.Channels.Single(c => c.Id == 102).GroupId);
        Assert.Equal(3, layoutService.ListLiveRawGroups("main").Count);
    }

    [Fact]
    public async Task Store_SyntheticId_IsStableAcrossReloadsNeverZeroAndNeverReusedAfterDeletion()
    {
        var dbPath = Path.Combine(_tempDir, "synthetic-ids.db");
        var keyPath = Path.Combine(_tempDir, "synthetic-ids.key");
        int firstId;

        using (var protector1 = CreateProtector(keyPath))
        using (var store1 = new SqliteStore(dbPath, protector1, TimeProvider.System))
        {
            await store1.InitializeAsync();

            // Allocate a brand-new merged group (id omitted -> null).
            var put1 = await store1.PutLayoutAsync(
                "main",
                new ChannelGroupLayoutDocument(
                    Groups: [],
                    MergedGroups: [new MergedChannelGroup(null, "Live Sports", Position: 0, SportsOnly: true)],
                    NameRules: []),
                expectedRevision: 0);

            Assert.Equal(ChannelGroupLayoutPutStatus.Succeeded, put1.Status);
            firstId = put1.Layout!.Document.MergedGroups[0].Id!.Value;
            Assert.Equal(-1, firstId);
            Assert.NotEqual(0, firstId);
        }

        // Reload in a brand-new SqliteStore instance on the same database.
        using (var protector2 = CreateProtector(keyPath))
        using (var store2 = new SqliteStore(dbPath, protector2, TimeProvider.System))
        {
            await store2.InitializeAsync();

            var reloaded = await store2.GetLayoutAsync("main");
            Assert.Equal(1, reloaded.Revision);
            Assert.Equal(firstId, reloaded.Document.MergedGroups[0].Id);

            // Rename existing merged group -> synthetic id stays stable (-1).
            var put2 = await store2.PutLayoutAsync(
                "main",
                new ChannelGroupLayoutDocument(
                    Groups: [],
                    MergedGroups: [new MergedChannelGroup(firstId, "All Sports", Position: 0, SportsOnly: true)],
                    NameRules: []),
                expectedRevision: 1);

            Assert.Equal(ChannelGroupLayoutPutStatus.Succeeded, put2.Status);
            Assert.Equal(firstId, put2.Layout!.Document.MergedGroups[0].Id);

            // Delete the merged group.
            var put3 = await store2.PutLayoutAsync(
                "main",
                ChannelGroupLayoutDocument.Empty,
                expectedRevision: 2);
            Assert.Equal(ChannelGroupLayoutPutStatus.Succeeded, put3.Status);

            // Create a new merged group even if caller passes draft id -1 -> must NOT reuse -1!
            var put4 = await store2.PutLayoutAsync(
                "main",
                new ChannelGroupLayoutDocument(
                    Groups: [new ChannelGroupOverride(10, MergeTargetId: -1)],
                    MergedGroups: [new MergedChannelGroup(-1, "Movies", Position: 0, SportsOnly: false)],
                    NameRules: [new ChannelGroupNameRule("prefix", "Movies | ", MergeTargetId: -1)]),
                expectedRevision: 3);

            Assert.Equal(ChannelGroupLayoutPutStatus.Succeeded, put4.Status);
            var secondId = put4.Layout!.Document.MergedGroups[0].Id!.Value;
            Assert.Equal(-2, secondId);
            Assert.NotEqual(firstId, secondId);
            Assert.NotEqual(0, secondId);
            // References in groups and nameRules were remapped to the allocated id (-2).
            Assert.Equal(secondId, put4.Layout.Document.Groups[0].MergeTargetId);
            Assert.Equal(secondId, put4.Layout.Document.NameRules[0].MergeTargetId);
        }
    }

    [Fact]
    public async Task Validation_RejectsCyclesChainsUnknownTargetsInvalidNamesPositionsAndRules()
    {
        var knownRawGroups = new HashSet<int> { 10, 20, 30 };

        // Self-cycle: 10 -> 10
        var selfCycle = ChannelGroupLayoutValidator.ValidateAndNormalize(
            new ChannelGroupLayoutDocument(
                Groups: [new ChannelGroupOverride(10, MergeTargetId: 10)],
                MergedGroups: [],
                NameRules: []),
            knownRawGroups);
        Assert.False(selfCycle.IsValid);
        Assert.Contains(selfCycle.Errors, static e => e.Contains("itself", StringComparison.OrdinalIgnoreCase));

        // 2-node cycle: 10 -> 20 -> 10
        var cycle = ChannelGroupLayoutValidator.ValidateAndNormalize(
            new ChannelGroupLayoutDocument(
                Groups:
                [
                    new ChannelGroupOverride(10, MergeTargetId: 20),
                    new ChannelGroupOverride(20, MergeTargetId: 10),
                ],
                MergedGroups: [],
                NameRules: []),
            knownRawGroups);
        Assert.False(cycle.IsValid);
        Assert.Contains(cycle.Errors, static e => e.Contains("cycle", StringComparison.OrdinalIgnoreCase));

        // Merge chain: 10 -> 20 -> -1
        var chain = ChannelGroupLayoutValidator.ValidateAndNormalize(
            new ChannelGroupLayoutDocument(
                Groups:
                [
                    new ChannelGroupOverride(10, MergeTargetId: 20),
                    new ChannelGroupOverride(20, MergeTargetId: -1),
                ],
                MergedGroups: [new MergedChannelGroup(-1, "Sports")],
                NameRules: []),
            knownRawGroups);
        Assert.False(chain.IsValid);
        Assert.Contains(chain.Errors, static e => e.Contains("chain", StringComparison.OrdinalIgnoreCase));

        // Name rule chain: rule -> 20 while 20 -> -1
        var ruleChain = ChannelGroupLayoutValidator.ValidateAndNormalize(
            new ChannelGroupLayoutDocument(
                Groups: [new ChannelGroupOverride(20, MergeTargetId: -1)],
                MergedGroups: [new MergedChannelGroup(-1, "Sports")],
                NameRules: [new ChannelGroupNameRule("prefix", "Live | ", MergeTargetId: 20)]),
            knownRawGroups);
        Assert.False(ruleChain.IsValid);
        Assert.Contains(ruleChain.Errors, static e => e.Contains("chain", StringComparison.OrdinalIgnoreCase));

        // Unknown negative target
        var unknownNegative = ChannelGroupLayoutValidator.ValidateAndNormalize(
            new ChannelGroupLayoutDocument(
                Groups: [new ChannelGroupOverride(10, MergeTargetId: -99)],
                MergedGroups: [],
                NameRules: []),
            knownRawGroups);
        Assert.False(unknownNegative.IsValid);
        Assert.Contains(unknownNegative.Errors, static e => e.Contains("unknown", StringComparison.OrdinalIgnoreCase));

        // Unknown positive target when live raw groups are known
        var unknownPositive = ChannelGroupLayoutValidator.ValidateAndNormalize(
            new ChannelGroupLayoutDocument(
                Groups: [new ChannelGroupOverride(10, MergeTargetId: 999)],
                MergedGroups: [],
                NameRules: []),
            knownRawGroups);
        Assert.False(unknownPositive.IsValid);
        Assert.Contains(unknownPositive.Errors, static e => e.Contains("unknown", StringComparison.OrdinalIgnoreCase));

        // Target 0 and non-negative merged group id (0 or positive)
        var zeroAndPositiveIds = ChannelGroupLayoutValidator.ValidateAndNormalize(
            new ChannelGroupLayoutDocument(
                Groups: [new ChannelGroupOverride(10, MergeTargetId: 0)],
                MergedGroups:
                [
                    new MergedChannelGroup(0, "Zero"),
                    new MergedChannelGroup(5, "Positive"),
                ],
                NameRules: [new ChannelGroupNameRule("exact", "X", MergeTargetId: 0)]),
            knownRawGroups);
        Assert.False(zeroAndPositiveIds.IsValid);
        Assert.True(zeroAndPositiveIds.Errors.Count >= 4);

        // Blank names, duplicate positions, negative position, invalid rule match & blank pattern
        var badFields = ChannelGroupLayoutValidator.ValidateAndNormalize(
            new ChannelGroupLayoutDocument(
                Groups:
                [
                    new ChannelGroupOverride(10, DisplayName: "   ", Position: 0),
                    new ChannelGroupOverride(20, Position: -1),
                ],
                MergedGroups:
                [
                    new MergedChannelGroup(-1, "   ", Position: 0),
                ],
                NameRules:
                [
                    new ChannelGroupNameRule("regex", "   ", MergeTargetId: -1),
                ]),
            knownRawGroups);
        Assert.False(badFields.IsValid);
        Assert.Contains(badFields.Errors, static e => e.Contains("displayName", StringComparison.OrdinalIgnoreCase));
        Assert.Contains(badFields.Errors, static e => e.Contains("Duplicate position", StringComparison.OrdinalIgnoreCase));
        Assert.Contains(badFields.Errors, static e => e.Contains("non-negative", StringComparison.OrdinalIgnoreCase));
        Assert.Contains(badFields.Errors, static e => e.Contains("mergedGroups[0].name", StringComparison.OrdinalIgnoreCase));
        Assert.Contains(badFields.Errors, static e => e.Contains("'prefix' or 'exact'", StringComparison.OrdinalIgnoreCase));
        Assert.Contains(badFields.Errors, static e => e.Contains("pattern", StringComparison.OrdinalIgnoreCase));

        // Store PutLayoutAsync surfaces ValidationFailed without bumping revision.
        using var harness = await CreateStoreHarnessAsync();
        var rejected = await harness.Store.PutLayoutAsync(
            "main",
            new ChannelGroupLayoutDocument(
                Groups: [new ChannelGroupOverride(10, MergeTargetId: -99)],
                MergedGroups: [],
                NameRules: []),
            expectedRevision: 0);
        Assert.Equal(ChannelGroupLayoutPutStatus.ValidationFailed, rejected.Status);
        Assert.NotEmpty(rejected.Errors!);
        Assert.Equal(0, (await harness.Store.GetLayoutAsync("main")).Revision);
    }

    [Fact]
    public async Task Store_RoundTripAndRevisionConflict_AndIfMatchConflict()
    {
        using var harness = await CreateStoreHarnessAsync();

        var initial = await harness.Store.GetLayoutAsync("main");
        Assert.Equal("main", initial.BackendId);
        Assert.Equal(0, initial.Revision);
        Assert.True(initial.Document.IsEmpty);
        Assert.False(string.IsNullOrWhiteSpace(initial.ETag));

        var doc1 = new ChannelGroupLayoutDocument(
            Groups: [new ChannelGroupOverride(10, DisplayName: "Sports HQ", Position: 1, SportsOnly: true)],
            MergedGroups: [new MergedChannelGroup(-1, "Live Events", Position: 0, SportsOnly: true)],
            NameRules: [new ChannelGroupNameRule("prefix", "Live | ", MergeTargetId: -1)]);

        // First save succeeds at expectedRevision 0 -> revision 1.
        var save1 = await harness.Store.PutLayoutAsync("main", doc1, expectedRevision: 0, actor: "root");
        Assert.Equal(ChannelGroupLayoutPutStatus.Succeeded, save1.Status);
        Assert.Equal(1, save1.Layout!.Revision);
        Assert.NotEqual(initial.ETag, save1.Layout.ETag);

        // Stale expectedRevision 0 conflicts and reports current revision & ETag.
        var conflictRev = await harness.Store.PutLayoutAsync("main", ChannelGroupLayoutDocument.Empty, expectedRevision: 0);
        Assert.Equal(ChannelGroupLayoutPutStatus.Conflict, conflictRev.Status);
        Assert.Equal(1, conflictRev.CurrentRevision);
        Assert.Equal(save1.Layout.ETag, conflictRev.CurrentETag);

        // Stale If-Match conflicts; current If-Match succeeds.
        var conflictEtag = await harness.Store.PutLayoutAsync(
            "main",
            ChannelGroupLayoutDocument.Empty,
            IfMatchCondition.Exact(initial.ETag));
        Assert.Equal(ChannelGroupLayoutPutStatus.Conflict, conflictEtag.Status);
        Assert.Equal(1, conflictEtag.CurrentRevision);

        var save2 = await harness.Store.PutLayoutAsync(
            "main",
            doc1,
            IfMatchCondition.Exact(save1.Layout.ETag));
        Assert.Equal(ChannelGroupLayoutPutStatus.Succeeded, save2.Status);
        Assert.Equal(2, save2.Layout!.Revision);

        var reloaded = await harness.Store.GetLayoutAsync("main");
        Assert.Equal(2, reloaded.Revision);
        Assert.Equal(save2.Layout.ETag, reloaded.ETag);
        Assert.Equal("Sports HQ", reloaded.Document.Groups[0].DisplayName);
        Assert.Equal("Live Events", reloaded.Document.MergedGroups[0].Name);
        Assert.Equal("Live | ", reloaded.Document.NameRules[0].Pattern);
    }

    [Fact]
    public async Task PutLayout_StaleRevisionOrIfMatchWithInvalidDocument_ReturnsConflictNotValidationFailed()
    {
        using var harness = await CreateStoreHarnessAsync();
        var initial = await harness.Store.GetLayoutAsync("main");

        var save1 = await harness.Store.PutLayoutAsync(
            "main",
            new ChannelGroupLayoutDocument(
                Groups: [new ChannelGroupOverride(10, DisplayName: "Sports")],
                MergedGroups: [],
                NameRules: []),
            expectedRevision: 0);
        Assert.Equal(ChannelGroupLayoutPutStatus.Succeeded, save1.Status);

        var invalidDoc = new ChannelGroupLayoutDocument(
            Groups:
            [
                new ChannelGroupOverride(10, MergeTargetId: 11),
                new ChannelGroupOverride(11, MergeTargetId: 10),
            ],
            MergedGroups: [],
            NameRules: []);

        var conflictByRev = await harness.Store.PutLayoutAsync("main", invalidDoc, expectedRevision: 0);
        Assert.Equal(ChannelGroupLayoutPutStatus.Conflict, conflictByRev.Status);
        Assert.Equal(1, conflictByRev.CurrentRevision);
        Assert.Equal(save1.Layout!.ETag, conflictByRev.CurrentETag);

        var conflictByIfMatch = await harness.Store.PutLayoutAsync(
            "main",
            invalidDoc,
            IfMatchCondition.Exact(initial.ETag));
        Assert.Equal(ChannelGroupLayoutPutStatus.Conflict, conflictByIfMatch.Status);
        Assert.Equal(1, conflictByIfMatch.CurrentRevision);
        Assert.Equal(save1.Layout.ETag, conflictByIfMatch.CurrentETag);

        // HTTP endpoint returns 412 PreconditionFailed (not 400 BadRequest) for a stale editor.
        var catalog = new FakeChannelCatalog();
        catalog.SetSnapshot(BuildSampleSnapshot(
            "3333333333333333333333333333333333333333",
            groups: [new CatalogGroup(10, "Sports", Order: 0, ChannelCount: 1)],
            channels: [new CatalogChannel(101, "u101", 10.0, "ESPN", null, null, 10, null, null)]));

        using var factory = CreateFactory(catalog);
        using var adminClient = CreateClientForPort(factory, AdminPort, AdminToken);

        string etag0;
        using (var get0 = await adminClient.GetAsync("/admin/api/backends/main/group-layout"))
        {
            etag0 = get0.Headers.ETag!.Tag;
        }

        string etag1;
        using (var put1 = new HttpRequestMessage(HttpMethod.Put, "/admin/api/backends/main/group-layout")
               {
                   Content = JsonContent.Create(new ChannelGroupLayoutDocument(
                       Groups: [new ChannelGroupOverride(10, DisplayName: "Sports HQ")],
                       MergedGroups: [],
                       NameRules: [])),
               })
        {
            put1.Headers.TryAddWithoutValidation("If-Match", etag0);
            using var res1 = await adminClient.SendAsync(put1);
            Assert.Equal(HttpStatusCode.OK, res1.StatusCode);
            etag1 = res1.Headers.ETag!.Tag;
        }

        using (var staleInvalid = new HttpRequestMessage(HttpMethod.Put, "/admin/api/backends/main/group-layout")
               {
                   Content = JsonContent.Create(invalidDoc),
               })
        {
            staleInvalid.Headers.TryAddWithoutValidation("If-Match", etag0);
            using var staleRes = await adminClient.SendAsync(staleInvalid);
            Assert.Equal(HttpStatusCode.PreconditionFailed, staleRes.StatusCode);
            Assert.Equal(etag1, staleRes.Headers.ETag?.Tag);
        }
    }

    [Fact]
    public async Task ProjectionAndAdminGet_PositiveNameRuleTarget_IsProtectedFromOtherNameRules()
    {
        var raw = BuildSampleSnapshot(
            "4444444444444444444444444444444444444444",
            groups:
            [
                new CatalogGroup(10, "Live Sports | NBA", Order: 0, ChannelCount: 1),
                new CatalogGroup(11, "Live Sports | NHL", Order: 1, ChannelCount: 1),
                new CatalogGroup(12, "Live Sports | MLB", Order: 2, ChannelCount: 1),
            ],
            channels:
            [
                new CatalogChannel(101, "u101", 10.0, "NBA 1", null, null, 10, null, null),
                new CatalogChannel(111, "u111", 11.0, "NHL 1", null, null, 11, null, null),
                new CatalogChannel(121, "u121", 12.0, "MLB 1", null, null, 12, null, null),
            ]);

        var catalog = new FakeChannelCatalog();
        catalog.SetSnapshot(raw);

        using var factory = CreateFactory(catalog);
        using var adminClient = CreateClientForPort(factory, AdminPort, AdminToken);

        string initialETag;
        using (var initialGet = await adminClient.GetAsync("/admin/api/backends/main/group-layout"))
        {
            Assert.Equal(HttpStatusCode.OK, initialGet.StatusCode);
            initialETag = initialGet.Headers.ETag!.Tag;
        }

        // Empty layout still produces the exact raw snapshot and ETag.
        var projection = factory.Services.GetRequiredService<IChannelLayoutProjection>();
        var emptyProjected = projection.Project(raw);
        Assert.Same(raw, emptyProjected);
        Assert.Equal(raw.ETag, emptyProjected.ETag);

        var doc = new ChannelGroupLayoutDocument(
            Groups: [],
            MergedGroups: [new MergedChannelGroup(-1, "Other Sports", Position: 0, SportsOnly: true)],
            NameRules:
            [
                new ChannelGroupNameRule("prefix", "Live Sports | NHL", MergeTargetId: 10),
                new ChannelGroupNameRule("prefix", "Live Sports | ", MergeTargetId: -1),
            ]);

        int mergedId;
        using (var putReq = new HttpRequestMessage(HttpMethod.Put, "/admin/api/backends/main/group-layout")
               {
                   Content = JsonContent.Create(doc),
               })
        {
            putReq.Headers.TryAddWithoutValidation("If-Match", initialETag);
            using var putRes = await adminClient.SendAsync(putReq);
            Assert.Equal(HttpStatusCode.OK, putRes.StatusCode);

            using var json = JsonDocument.Parse(await putRes.Content.ReadAsStringAsync());
            mergedId = json.RootElement.GetProperty("layout").GetProperty("mergedGroups")[0].GetProperty("id").GetInt32();
            var liveGroups = json.RootElement.GetProperty("liveGroups").EnumerateArray().ToList();
            Assert.Equal(10, liveGroups.Single(g => g.GetProperty("id").GetInt32() == 10).GetProperty("effectiveGroupId").GetInt32());
            Assert.Equal(10, liveGroups.Single(g => g.GetProperty("id").GetInt32() == 11).GetProperty("effectiveGroupId").GetInt32());
            Assert.Equal(mergedId, liveGroups.Single(g => g.GetProperty("id").GetInt32() == 12).GetProperty("effectiveGroupId").GetInt32());
        }

        var projected = projection.Project(raw);
        Assert.Equal(2, projected.Groups.Count);
        var group10 = Assert.Single(projected.Groups, static g => g.Id == 10);
        Assert.Equal(2, group10.ChannelCount);
        var otherGroup = Assert.Single(projected.Groups, g => g.Id == mergedId);
        Assert.Equal(1, otherGroup.ChannelCount);

        Assert.Equal(10, projected.Channels.Single(static c => c.Id == 101).GroupId);
        Assert.Equal(10, projected.Channels.Single(static c => c.Id == 111).GroupId);
        Assert.Equal(mergedId, projected.Channels.Single(static c => c.Id == 121).GroupId);
    }

    [Fact]
    public async Task AdminGroupLayout_EndToEnd_ConcurrencyValidationChannelsAuditAndIsolation()
    {
        var raw = BuildSampleSnapshot(
            "2222222222222222222222222222222222222222",
            groups:
            [
                new CatalogGroup(10, "Live Sports | NFL", Order: 0, ChannelCount: 1),
                new CatalogGroup(11, "Live Sports | NHL", Order: 1, ChannelCount: 1),
                new CatalogGroup(20, "News", Order: 2, ChannelCount: 1),
            ],
            channels:
            [
                new CatalogChannel(101, "u101", 10.0, "NFL RedZone", "nfl.rz", 1, 10, null, null),
                new CatalogChannel(102, "u102", 11.0, "NHL Center Ice", "nhl.ci", 2, 11, null, null),
                new CatalogChannel(201, "u201", 20.0, "Evening News", "news.1", 3, 20, null, null),
            ]);

        var catalog = new FakeChannelCatalog();
        catalog.SetSnapshot(raw);

        using var factory = CreateFactory(catalog);
        using var adminClient = CreateClientForPort(factory, AdminPort, AdminToken);
        using var publicAdminClient = CreateClientForPort(factory, PublicPort, AdminToken);
        using var unauthAdminClient = CreateClientForPort(factory, AdminPort, token: null);
        using var nonAdminClient = CreateClientForPort(factory, AdminPort, UserToken);
        using var noCsrfAdminClient = factory.CreateClient();
        noCsrfAdminClient.DefaultRequestHeaders.Add("X-Test-Local-Port", AdminPort.ToString());
        noCsrfAdminClient.DefaultRequestHeaders.Authorization = new("Bearer", AdminToken);

        await EnableAliceAsync(adminClient);
        using var viewerClient = CreateClientForPort(factory, PublicPort, UserToken);

        // Auth, CSRF, and listener isolation
        foreach (var path in new[] { "/admin/api/backends/main/group-layout" })
        {
            using var unauthGet = await unauthAdminClient.GetAsync(path);
            Assert.Equal(HttpStatusCode.Unauthorized, unauthGet.StatusCode);

            using var nonAdminGet = await nonAdminClient.GetAsync(path);
            Assert.Equal(HttpStatusCode.Forbidden, nonAdminGet.StatusCode);

            using var noCsrfGet = await noCsrfAdminClient.GetAsync(path);
            Assert.Equal(HttpStatusCode.Forbidden, noCsrfGet.StatusCode);

            using var publicGet = await publicAdminClient.GetAsync(path);
            Assert.Equal(HttpStatusCode.NotFound, publicGet.StatusCode);

            using var unauthPut = await unauthAdminClient.PutAsJsonAsync(path, ChannelGroupLayoutDocument.Empty);
            Assert.Equal(HttpStatusCode.Unauthorized, unauthPut.StatusCode);

            using var nonAdminPut = await nonAdminClient.PutAsJsonAsync(path, ChannelGroupLayoutDocument.Empty);
            Assert.Equal(HttpStatusCode.Forbidden, nonAdminPut.StatusCode);

            using var noCsrfPut = await noCsrfAdminClient.PutAsJsonAsync(path, ChannelGroupLayoutDocument.Empty);
            Assert.Equal(HttpStatusCode.Forbidden, noCsrfPut.StatusCode);

            using var publicPut = await publicAdminClient.PutAsJsonAsync(path, ChannelGroupLayoutDocument.Empty);
            Assert.Equal(HttpStatusCode.NotFound, publicPut.StatusCode);
        }

        // Unknown backend -> 404
        using (var unknownGet = await adminClient.GetAsync("/admin/api/backends/missing/group-layout"))
        {
            Assert.Equal(HttpStatusCode.NotFound, unknownGet.StatusCode);
            using var doc = JsonDocument.Parse(await unknownGet.Content.ReadAsStringAsync());
            Assert.Equal(GatewayProblemCodes.UnknownBackend, doc.RootElement.GetProperty("code").GetString());
        }

        using (var unknownPut = await adminClient.PutAsJsonAsync(
                   "/admin/api/backends/missing/group-layout",
                   ChannelGroupLayoutDocument.Empty))
        {
            Assert.Equal(HttpStatusCode.NotFound, unknownPut.StatusCode);
            using var doc = JsonDocument.Parse(await unknownPut.Content.ReadAsStringAsync());
            Assert.Equal(GatewayProblemCodes.UnknownBackend, doc.RootElement.GetProperty("code").GetString());
        }

        // Feature list advertises channels.groupLayout (and GatewayFeatures.AllWithFixtureMode includes it)
        Assert.Contains(GatewayFeatures.ChannelsGroupLayout, GatewayFeatures.AllWithFixtureMode);
        using (var infoRes = await viewerClient.GetAsync("/livetv/api/v1/info"))
        {
            Assert.Equal(HttpStatusCode.OK, infoRes.StatusCode);
            using var infoDoc = JsonDocument.Parse(await infoRes.Content.ReadAsStringAsync());
            var features = infoDoc.RootElement.GetProperty("features")
                .EnumerateArray()
                .Select(static e => e.GetString())
                .ToList();
            Assert.Contains(GatewayFeatures.ChannelsGroupLayout, features);
        }

        // Initial viewer channels ETag
        string initialChannelsETag;
        using (var channelsBefore = await viewerClient.GetAsync("/livetv/api/v1/channels"))
        {
            Assert.Equal(HttpStatusCode.OK, channelsBefore.StatusCode);
            initialChannelsETag = channelsBefore.Headers.ETag!.Tag;
        }

        // GET empty layout -> revision 0, liveGroups, quoted ETag
        string initialLayoutETag;
        using (var initialGet = await adminClient.GetAsync("/admin/api/backends/main/group-layout"))
        {
            Assert.Equal(HttpStatusCode.OK, initialGet.StatusCode);
            Assert.NotNull(initialGet.Headers.ETag);
            Assert.False(initialGet.Headers.ETag!.IsWeak);
            initialLayoutETag = initialGet.Headers.ETag.Tag;

            using var doc = JsonDocument.Parse(await initialGet.Content.ReadAsStringAsync());
            var root = doc.RootElement;
            Assert.Equal(0, root.GetProperty("revision").GetInt64());
            Assert.False(root.GetProperty("catalogStale").GetBoolean());
            Assert.Equal(0, root.GetProperty("layout").GetProperty("groups").GetArrayLength());
            Assert.Equal(0, root.GetProperty("layout").GetProperty("mergedGroups").GetArrayLength());
            Assert.Equal(0, root.GetProperty("layout").GetProperty("nameRules").GetArrayLength());

            var liveGroups = root.GetProperty("liveGroups").EnumerateArray().ToList();
            Assert.Equal(3, liveGroups.Count);
            Assert.Equal(10, liveGroups[0].GetProperty("id").GetInt32());
            Assert.Equal("Live Sports | NFL", liveGroups[0].GetProperty("name").GetString());
            Assert.Equal(1, liveGroups[0].GetProperty("channelCount").GetInt32());
            Assert.Equal(10, liveGroups[0].GetProperty("effectiveGroupId").GetInt32());
            Assert.Equal("Live Sports | NFL", liveGroups[0].GetProperty("effectiveName").GetString());
        }

        // PUT without If-Match -> 428
        using (var missingIfMatch = await adminClient.PutAsJsonAsync(
                   "/admin/api/backends/main/group-layout",
                   ChannelGroupLayoutDocument.Empty))
        {
            Assert.Equal(HttpStatusCode.PreconditionRequired, missingIfMatch.StatusCode);
            using var doc = JsonDocument.Parse(await missingIfMatch.Content.ReadAsStringAsync());
            Assert.Equal(GatewayProblemCodes.PreconditionRequired, doc.RootElement.GetProperty("code").GetString());
        }

        // PUT invalid: merge cycle -> 400 with errors
        using (var cycleReq = new HttpRequestMessage(HttpMethod.Put, "/admin/api/backends/main/group-layout")
               {
                   Content = JsonContent.Create(new ChannelGroupLayoutDocument(
                       Groups:
                       [
                           new ChannelGroupOverride(10, MergeTargetId: 11),
                           new ChannelGroupOverride(11, MergeTargetId: 10),
                       ],
                       MergedGroups: [],
                       NameRules: [])),
               })
        {
            cycleReq.Headers.TryAddWithoutValidation("If-Match", initialLayoutETag);
            using var cycleRes = await adminClient.SendAsync(cycleReq);
            Assert.Equal(HttpStatusCode.BadRequest, cycleRes.StatusCode);
            using var doc = JsonDocument.Parse(await cycleRes.Content.ReadAsStringAsync());
            Assert.Equal(GatewayProblemCodes.InvalidRequest, doc.RootElement.GetProperty("code").GetString());
            var errors = doc.RootElement.GetProperty("errors").EnumerateArray().Select(static e => e.GetString() ?? string.Empty).ToList();
            Assert.Contains(errors, static e => e.Contains("cycle", StringComparison.OrdinalIgnoreCase));
        }

        // PUT invalid: unknown target -> 400 with errors
        using (var unknownTargetReq = new HttpRequestMessage(HttpMethod.Put, "/admin/api/backends/main/group-layout")
               {
                   Content = JsonContent.Create(new ChannelGroupLayoutDocument(
                       Groups: [new ChannelGroupOverride(10, MergeTargetId: -99)],
                       MergedGroups: [],
                       NameRules: [])),
               })
        {
            unknownTargetReq.Headers.TryAddWithoutValidation("If-Match", initialLayoutETag);
            using var unknownTargetRes = await adminClient.SendAsync(unknownTargetReq);
            Assert.Equal(HttpStatusCode.BadRequest, unknownTargetRes.StatusCode);
            using var doc = JsonDocument.Parse(await unknownTargetRes.Content.ReadAsStringAsync());
            Assert.Equal(GatewayProblemCodes.InvalidRequest, doc.RootElement.GetProperty("code").GetString());
            var errors = doc.RootElement.GetProperty("errors").EnumerateArray().Select(static e => e.GetString() ?? string.Empty).ToList();
            Assert.Contains(errors, static e => e.Contains("unknown", StringComparison.OrdinalIgnoreCase));
        }

        // PUT success -> 200 with new ETag, allocated synthetic id, effective mapping
        var validLayout = new ChannelGroupLayoutDocument(
            Groups:
            [
                new ChannelGroupOverride(10, MergeTargetId: -1),
                new ChannelGroupOverride(20, DisplayName: "Headlines", Position: 1),
            ],
            MergedGroups: [new MergedChannelGroup(-1, "Live Sports", Position: 0, SportsOnly: true)],
            NameRules: [new ChannelGroupNameRule("prefix", "Live Sports | ", MergeTargetId: -1)]);

        string savedETag;
        int mergedId;
        using (var putReq = new HttpRequestMessage(HttpMethod.Put, "/admin/api/backends/main/group-layout")
               {
                   Content = JsonContent.Create(validLayout),
               })
        {
            putReq.Headers.TryAddWithoutValidation("If-Match", initialLayoutETag);
            putReq.Headers.TryAddWithoutValidation(AdminEndpoints.AdminActorHeaderName, "layout-ui-admin");
            using var putRes = await adminClient.SendAsync(putReq);
            Assert.Equal(HttpStatusCode.OK, putRes.StatusCode);
            Assert.NotNull(putRes.Headers.ETag);
            savedETag = putRes.Headers.ETag!.Tag;
            Assert.NotEqual(initialLayoutETag, savedETag);

            using var doc = JsonDocument.Parse(await putRes.Content.ReadAsStringAsync());
            var root = doc.RootElement;
            Assert.Equal(1, root.GetProperty("revision").GetInt64());
            mergedId = root.GetProperty("layout").GetProperty("mergedGroups")[0].GetProperty("id").GetInt32();
            Assert.True(mergedId < 0);

            var liveGroups = root.GetProperty("liveGroups").EnumerateArray().ToList();
            Assert.Equal(mergedId, liveGroups.Single(g => g.GetProperty("id").GetInt32() == 10).GetProperty("effectiveGroupId").GetInt32());
            Assert.Equal("Live Sports", liveGroups.Single(g => g.GetProperty("id").GetInt32() == 10).GetProperty("effectiveName").GetString());
            Assert.Equal(mergedId, liveGroups.Single(g => g.GetProperty("id").GetInt32() == 11).GetProperty("effectiveGroupId").GetInt32());
            Assert.Equal("Live Sports", liveGroups.Single(g => g.GetProperty("id").GetInt32() == 11).GetProperty("effectiveName").GetString());
            Assert.Equal(20, liveGroups.Single(g => g.GetProperty("id").GetInt32() == 20).GetProperty("effectiveGroupId").GetInt32());
            Assert.Equal("Headlines", liveGroups.Single(g => g.GetProperty("id").GetInt32() == 20).GetProperty("effectiveName").GetString());
        }

        // Viewer /livetv/api/v1/channels now exposes the merged group and a new ETag
        using (var channelsAfter = await viewerClient.GetAsync("/livetv/api/v1/channels"))
        {
            Assert.Equal(HttpStatusCode.OK, channelsAfter.StatusCode);
            Assert.NotEqual(initialChannelsETag, channelsAfter.Headers.ETag!.Tag);

            using var doc = JsonDocument.Parse(await channelsAfter.Content.ReadAsStringAsync());
            var groups = doc.RootElement.GetProperty("groups").EnumerateArray().ToList();
            Assert.Equal(2, groups.Count);
            Assert.Equal(mergedId, groups[0].GetProperty("id").GetInt32());
            Assert.Equal("Live Sports", groups[0].GetProperty("name").GetString());
            Assert.Equal(2, groups[0].GetProperty("channelCount").GetInt32());
            Assert.True(groups[0].GetProperty("sportsOnly").GetBoolean());
            Assert.Equal(20, groups[1].GetProperty("id").GetInt32());
            Assert.Equal("Headlines", groups[1].GetProperty("name").GetString());
        }

        // PUT stale If-Match -> 412 with current ETag
        using (var staleReq = new HttpRequestMessage(HttpMethod.Put, "/admin/api/backends/main/group-layout")
               {
                   Content = JsonContent.Create(ChannelGroupLayoutDocument.Empty),
               })
        {
            staleReq.Headers.TryAddWithoutValidation("If-Match", initialLayoutETag);
            using var staleRes = await adminClient.SendAsync(staleReq);
            Assert.Equal(HttpStatusCode.PreconditionFailed, staleRes.StatusCode);
            Assert.Equal(savedETag, staleRes.Headers.ETag?.Tag);
            using var doc = JsonDocument.Parse(await staleRes.Content.ReadAsStringAsync());
            Assert.Equal(GatewayProblemCodes.PreconditionFailed, doc.RootElement.GetProperty("code").GetString());
        }

        // Audit entry recorded with actor, backend id, reported actor, and summary counts
        using (var auditRes = await adminClient.GetAsync("/admin/api/audit?limit=10"))
        {
            Assert.Equal(HttpStatusCode.OK, auditRes.StatusCode);
            using var auditDoc = JsonDocument.Parse(await auditRes.Content.ReadAsStringAsync());
            var entries = auditDoc.RootElement.GetProperty("entries").EnumerateArray().ToList();
            var entry = Assert.Single(entries, static e => e.GetProperty("action").GetString() == "group_layout.update");
            Assert.Equal("root", entry.GetProperty("actor").GetString());
            Assert.Equal("layout-ui-admin", entry.GetProperty("reportedActor").GetString());
            var target = entry.GetProperty("target").GetString()!;
            Assert.Contains("main", target);
            Assert.Contains("renames=1", target);
            Assert.Contains("merges=1", target);
            Assert.Contains("rules=1", target);
        }
    }

    [Fact]
    public async Task Migrations_RunnerAppliesEarlierUnrecordedMigrationAfter008()
    {
        var dbPath = Path.Combine(_tempDir, "gap-check.db");
        var keyPath = Path.Combine(_tempDir, "gap-check.key");
        using var protector = CreateProtector(keyPath);

        // Simulate a database that already ran 001..004 and 008, while 005 is missing (same
        // gap shape as 006/007 arriving after 008).
        await using (var seed = new SqliteConnection($"Data Source={dbPath}"))
        {
            await seed.OpenAsync();
            await seed.ExecuteAsync(
                """
                CREATE TABLE schema_migrations (
                    id         TEXT PRIMARY KEY,
                    applied_at TEXT NOT NULL
                );
                """);

            foreach (var id in new[]
                     {
                         "001_initial.sql",
                         "002_pending_backend_revocations.sql",
                         "003_pending_backend_revocations_nullable_id.sql",
                         "004_pending_auth_revocations.sql",
                         "008_channel_group_layout.sql",
                     })
            {
                await seed.ExecuteAsync(ReadEmbeddedMigrationSql(id));
                await seed.ExecuteAsync(
                    "INSERT INTO schema_migrations (id, applied_at) VALUES (@Id, '2026-12-21T00:00:00Z');",
                    new { Id = id });
            }
        }

        using var store = new SqliteStore(dbPath, protector, TimeProvider.System);
        await store.InitializeAsync();

        await using var check = new SqliteConnection($"Data Source={dbPath}");
        await check.OpenAsync();
        var ids = (await check.QueryAsync<string>("SELECT id FROM schema_migrations ORDER BY id ASC;")).ToList();
        Assert.Contains("005_stream_groups.sql", ids);
        Assert.Contains("008_channel_group_layout.sql", ids);
    }

    public void Dispose()
    {
        SqliteConnection.ClearAllPools();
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

    private async Task<StoreHarness> CreateStoreHarnessAsync()
    {
        var id = Guid.NewGuid().ToString("N");
        var dbPath = Path.Combine(_tempDir, $"layout-{id}.db");
        var keyPath = Path.Combine(_tempDir, $"layout-{id}.key");
        var protector = CreateProtector(keyPath);
        var store = new SqliteStore(dbPath, protector, TimeProvider.System);
        await store.InitializeAsync();
        return new StoreHarness(protector, store);
    }

    private SecretProtector CreateProtector(string keyPath) =>
        new(new DataKeyProvider(Options.Create(new GatewayOptions
        {
            SiloBaseUrl = "http://127.0.0.1:8095",
            DataDir = _tempDir,
            DataKeyFile = keyPath,
        })));

    private static ChannelCatalogSnapshot BuildSampleSnapshot(
        string etag,
        IReadOnlyList<CatalogGroup> groups,
        IReadOnlyList<CatalogChannel> channels) =>
        new(
            backendId: "main",
            eTag: etag,
            refreshedAtUtc: new DateTimeOffset(2026, 12, 21, 12, 0, 0, TimeSpan.Zero),
            stale: false,
            groups: groups,
            channels: channels);

    private static string ReadEmbeddedMigrationSql(string migrationId)
    {
        var assembly = typeof(SqliteStore).Assembly;
        var resourceName = $"Grainwave.LiveGateway.Storage.Migrations.{migrationId}";
        using var stream = assembly.GetManifestResourceStream(resourceName)
            ?? throw new InvalidOperationException($"Missing embedded migration '{resourceName}'.");
        using var reader = new StreamReader(stream);
        return reader.ReadToEnd();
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
                services.RemoveAll<IGuideIndex>();
                services.AddSingleton<IGuideIndex>(new NullGuideIndex());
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

    private sealed class StoreHarness(SecretProtector protector, SqliteStore store) : IDisposable
    {
        public SqliteStore Store { get; } = store;

        public void Dispose()
        {
            Store.Dispose();
            protector.Dispose();
        }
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
        private readonly ConcurrentDictionary<string, ChannelCatalogSnapshot> _snapshots =
            new(StringComparer.Ordinal);

        public event EventHandler<ChannelCatalogSnapshotChangedEventArgs>? SnapshotChanged { add { } remove { } }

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

    private sealed class NullGuideIndex : IGuideIndex
    {
        public event EventHandler<GuideRefreshedEventArgs>? GuideRefreshed
        {
            add { }
            remove { }
        }

        public GuideBackendSnapshot? GetSnapshot(string backendId) => null;

        public Task<GuideBackendSnapshot?> GetSnapshotAsync(
            string backendId,
            CancellationToken cancellationToken = default) =>
            Task.FromResult<GuideBackendSnapshot?>(null);

        public IReadOnlyList<GuideProgramme> GetChannelProgrammes(
            string backendId,
            int channelId,
            DateTimeOffset start,
            DateTimeOffset end) => [];

        public IReadOnlyDictionary<int, IReadOnlyList<GuideProgramme>> QueryWindow(
            string backendId,
            DateTimeOffset start,
            DateTimeOffset end,
            IReadOnlyList<int> channelIds) => new Dictionary<int, IReadOnlyList<GuideProgramme>>();

        public IEnumerable<ChannelGuideProgrammes> EnumerateWindow(
            string backendId,
            DateTimeOffset start,
            DateTimeOffset end) => [];

        public (GuideProgramme? Current, GuideProgramme? Next) GetCurrentAndNext(
            string backendId,
            int channelId,
            DateTimeOffset asOf) => (null, null);
    }
}
