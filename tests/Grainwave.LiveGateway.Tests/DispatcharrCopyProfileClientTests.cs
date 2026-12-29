// SPDX-License-Identifier: AGPL-3.0-or-later
using System.Collections.Concurrent;
using System.Net;
using System.Text;
using System.Text.Json;
using Grainwave.LiveGateway.Configuration;
using Grainwave.LiveGateway.Provisioning;
using Microsoft.Extensions.Logging;

namespace Grainwave.LiveGateway.Tests;

/// <summary>
/// Dispatcharr client tests for step 6a building blocks: hidden channel listing/creation/deletion,
/// channel detail reads, channel group creation, channel profile CRUD and bulk membership updates,
/// recording channel rescheduling, pagination, validation, and secret redaction.
/// </summary>
public sealed class DispatcharrCopyProfileClientTests : IDisposable
{
    private const string AdminApiKey = "synthetic-copy-profile-admin-key";
    private const string SecretStreamUrl = "http://iptvuser:s3cr3tpass@provider.example:8080/live/iptvuser/s3cr3tpass/98765.ts";

    private readonly string _tempDir;
    private readonly string _adminKeyFile;
    private readonly DispatcharrBackendConfig _backend;

    public DispatcharrCopyProfileClientTests()
    {
        _tempDir = Path.Combine(
            Path.GetTempPath(),
            $"grainwave-dispatcharr-copy-tests-{Guid.NewGuid():N}");
        Directory.CreateDirectory(_tempDir);

        _adminKeyFile = Path.Combine(_tempDir, "admin.key");
        File.WriteAllText(_adminKeyFile, AdminApiKey + "\n");

        _backend = new DispatcharrBackendConfig(
            "boxd",
            "Box D",
            "http://127.0.0.1:19191",
            _adminKeyFile,
            ChannelProfileId: 1);
    }

    [Fact]
    public async Task ListRecordedChannelIds_CountsUnreadableTimesAndFailsWithoutAChannel()
    {
        var handler = new StubHttpHandler();
        handler.Enqueue(HttpStatusCode.OK, """[{"id":1,"channel":9001,"start_time":"not a time"},{"id":2,"channel":9001},{"id":3,"channel":9002}]""");
        handler.Enqueue(HttpStatusCode.OK, """[{"id":1,"channel":9001},{"id":2}]""");
        var (client, _) = CreateClient(handler);

        Assert.Equal([9001, 9002], (await client.ListRecordedChannelIdsAsync(_backend)).Order());
        await Assert.ThrowsAsync<DispatcharrClientException>(() => client.ListRecordedChannelIdsAsync(_backend));
    }

    [Fact]
    public async Task ListHiddenChannels_PagesAndParsesOrderedStreamIdsWithoutIncludeStreams()
    {
        var handler = new StubHttpHandler();
        handler.Enqueue(
            HttpStatusCode.OK,
            """
            {
              "count": 3,
              "next": "http://127.0.0.1:19191/api/channels/channels/?visibility_filter=hidden&page=2",
              "results": [
                {
                  "id": 9001,
                  "name": "ESPN [gw:201:abcd1234]",
                  "channel_group_id": 55,
                  "hidden_from_output": true,
                  "streams": [5003, 5001]
                },
                {
                  "id": 9002,
                  "name": "Orphan [gw:202:deadbeef]",
                  "channel_group_id": null,
                  "hidden_from_output": true,
                  "streams": []
                }
              ]
            }
            """);
        handler.Enqueue(
            HttpStatusCode.OK,
            """
            {
              "count": 3,
              "next": null,
              "results": [
                {
                  "id": 9003,
                  "name": "ABC [gw:203:11223344]",
                  "channel_group_id": 55,
                  "hidden_from_output": false,
                  "streams": [6001]
                }
              ]
            }
            """);

        var (client, _) = CreateClient(handler);
        var channels = await client.ListHiddenChannelsAsync(_backend);

        Assert.Equal(3, channels.Count);
        Assert.Equal(9001, channels[0].Id);
        Assert.Equal("ESPN [gw:201:abcd1234]", channels[0].Name);
        Assert.Equal(55, channels[0].ChannelGroupId);
        Assert.True(channels[0].HiddenFromOutput);
        Assert.Equal([5003, 5001], channels[0].StreamIds);

        Assert.Equal(9002, channels[1].Id);
        Assert.Null(channels[1].ChannelGroupId);
        Assert.True(channels[1].HiddenFromOutput);
        Assert.Empty(channels[1].StreamIds);

        Assert.Equal(9003, channels[2].Id);
        Assert.Equal(55, channels[2].ChannelGroupId);
        Assert.False(channels[2].HiddenFromOutput);
        Assert.Equal([6001], channels[2].StreamIds);

        Assert.Equal(2, handler.Requests.Count);
        Assert.Equal(HttpMethod.Get, handler.Requests[0].Method);
        Assert.Equal("/api/channels/channels/?visibility_filter=hidden", handler.Requests[0].PathAndQuery);
        Assert.Equal(AdminApiKey, handler.Requests[0].ApiKeyHeader);
        Assert.Equal("/api/channels/channels/?visibility_filter=hidden&page=2", handler.Requests[1].PathAndQuery);
    }

    [Theory]
    [InlineData("missing streams", """[{"id":9001,"name":"A","channel_group_id":5,"hidden_from_output":true,"url":"http://iptvuser:s3cr3tpass@provider.example:8080/live/iptvuser/s3cr3tpass/98765.ts"}]""")]
    [InlineData("object streams", """[{"id":9001,"name":"A","channel_group_id":5,"hidden_from_output":true,"streams":[{"id":1,"url":"http://iptvuser:s3cr3tpass@provider.example:8080/live/iptvuser/s3cr3tpass/98765.ts"}]}]""")]
    [InlineData("null stream id", """[{"id":9001,"name":"A","channel_group_id":5,"hidden_from_output":true,"streams":[1,null]}]""")]
    [InlineData("zero stream id", """[{"id":9001,"name":"A","channel_group_id":5,"hidden_from_output":true,"streams":[0]}]""")]
    [InlineData("missing hidden_from_output", """[{"id":9001,"name":"A","channel_group_id":5,"streams":[1]}]""")]
    [InlineData("missing name", """[{"id":9001,"channel_group_id":5,"hidden_from_output":true,"streams":[1]}]""")]
    [InlineData("zero id", """[{"id":0,"name":"A","channel_group_id":5,"hidden_from_output":true,"streams":[1]}]""")]
    [InlineData("null row", """[null]""")]
    [InlineData("bad json with secret", """[{"id":9001,"name":"http://iptvuser:s3cr3tpass@provider.example:8080/live/iptvuser/s3cr3tpass/98765.ts""")]
    public async Task ListHiddenChannels_RejectsMalformedRowsWithoutLeakingBody(string scenario, string payload)
    {
        var handler = new StubHttpHandler();
        handler.Enqueue(HttpStatusCode.OK, payload);

        var (client, logs) = CreateClient(handler);
        var ex = await Assert.ThrowsAsync<DispatcharrClientException>(() =>
            client.ListHiddenChannelsAsync(_backend));

        AssertNoSecretLeaked(scenario, ex, logs);
    }

    [Fact]
    public async Task GetChannelDetails_UsesEffectiveFieldsWithFallbackAndReturnsNullOn404()
    {
        var handler = new StubHttpHandler();
        handler.Enqueue(
            HttpStatusCode.OK,
            """
            {
              "id": 201,
              "name": "Raw Name",
              "effective_name": "Effective ESPN",
              "logo_id": 10,
              "effective_logo_id": 20,
              "stream_profile_id": 3,
              "effective_stream_profile_id": 7,
              "hidden_from_output": true,
              "streams": [5002, 5001]
            }
            """);
        handler.Enqueue(
            HttpStatusCode.OK,
            """
            {
              "id": 202,
              "name": "Fallback Name",
              "logo_id": 11,
              "stream_profile_id": 4,
              "streams": [6001]
            }
            """);
        handler.Enqueue(HttpStatusCode.NotFound, """{"detail":"Not found."}""");

        var (client, _) = CreateClient(handler);

        var effective = await client.GetChannelDetailsAsync(_backend, 201);
        Assert.NotNull(effective);
        Assert.Equal(201, effective.Id);
        Assert.Equal("Effective ESPN", effective.EffectiveName);
        Assert.Equal(20, effective.EffectiveLogoId);
        Assert.Equal(7, effective.EffectiveStreamProfileId);
        Assert.Equal([5002, 5001], effective.StreamIds);
        Assert.True(effective.HiddenFromOutput);

        var fallback = await client.GetChannelDetailsAsync(_backend, 202);
        Assert.NotNull(fallback);
        Assert.Equal(202, fallback.Id);
        Assert.Equal("Fallback Name", fallback.EffectiveName);
        Assert.Equal(11, fallback.EffectiveLogoId);
        Assert.Equal(4, fallback.EffectiveStreamProfileId);
        Assert.Equal([6001], fallback.StreamIds);
        Assert.Null(fallback.HiddenFromOutput);

        var missing = await client.GetChannelDetailsAsync(_backend, 404);
        Assert.Null(missing);

        Assert.Equal("/api/channels/channels/201/", handler.Requests[0].PathAndQuery);
        Assert.Equal("/api/channels/channels/202/", handler.Requests[1].PathAndQuery);
        Assert.Equal("/api/channels/channels/404/", handler.Requests[2].PathAndQuery);
        Assert.All(handler.Requests, r => Assert.Equal(AdminApiKey, r.ApiKeyHeader));
    }

    [Theory]
    [InlineData("mismatched id", HttpStatusCode.OK, """{"id":999,"name":"X","streams":[1],"url":"http://iptvuser:s3cr3tpass@provider.example:8080/live/iptvuser/s3cr3tpass/98765.ts"}""")]
    [InlineData("malformed json with secret", HttpStatusCode.OK, """{"id":201,"name":"http://iptvuser:s3cr3tpass@provider.example:8080/live/iptvuser/s3cr3tpass/98765.ts""")]
    [InlineData("http 500 with secret", HttpStatusCode.InternalServerError, """{"detail":"http://iptvuser:s3cr3tpass@provider.example:8080/live/iptvuser/s3cr3tpass/98765.ts"}""")]
    public async Task GetChannelDetails_NeverLeaksResponseBody(
        string scenario,
        HttpStatusCode statusCode,
        string payload)
    {
        var handler = new StubHttpHandler();
        handler.Enqueue(statusCode, payload);

        var (client, logs) = CreateClient(handler);
        var ex = await Assert.ThrowsAsync<DispatcharrClientException>(() =>
            client.GetChannelDetailsAsync(_backend, 201));

        AssertNoSecretLeaked(scenario, ex, logs);
    }

    [Fact]
    public async Task CreateHiddenChannel_SendsExplicitNullNumberEmptyProfilesAndNoEpgFields()
    {
        var handler = new StubHttpHandler();
        handler.Enqueue(
            HttpStatusCode.Created,
            """
            {
              "id": 9100,
              "name": "ESPN [gw:201:abcd1234]",
              "channel_group_id": 55,
              "hidden_from_output": true,
              "streams": [5003, 5001]
            }
            """);
        handler.Enqueue(
            HttpStatusCode.Created,
            """
            {
              "id": 9101,
              "name": "NoLogo [gw:202:11223344]",
              "channel_group_id": 55,
              "hidden_from_output": true,
              "streams": [6001]
            }
            """);

        var (client, _) = CreateClient(handler);

        var created = await client.CreateHiddenChannelAsync(
            _backend,
            new DispatcharrCreateHiddenChannelRequest(
                Name: "ESPN [gw:201:abcd1234]",
                LogoId: 20,
                StreamProfileId: 7,
                ChannelGroupId: 55,
                StreamIds: [5003, 5001]));

        Assert.Equal(9100, created.Id);
        Assert.Equal("ESPN [gw:201:abcd1234]", created.Name);
        Assert.Equal(55, created.ChannelGroupId);
        Assert.True(created.HiddenFromOutput);
        Assert.Equal([5003, 5001], created.StreamIds);

        var req1 = handler.Requests[0];
        Assert.Equal(HttpMethod.Post, req1.Method);
        Assert.Equal("/api/channels/channels/", req1.PathAndQuery);
        Assert.Equal(AdminApiKey, req1.ApiKeyHeader);
        using (var doc = JsonDocument.Parse(req1.Body!))
        {
            var root = doc.RootElement;
            Assert.Equal("ESPN [gw:201:abcd1234]", root.GetProperty("name").GetString());
            Assert.Equal(20, root.GetProperty("logo_id").GetInt32());
            Assert.Equal(7, root.GetProperty("stream_profile_id").GetInt32());
            Assert.Equal(55, root.GetProperty("channel_group_id").GetInt32());
            Assert.Equal([5003, 5001], root.GetProperty("streams").EnumerateArray().Select(e => e.GetInt32()).ToArray());
            Assert.True(root.TryGetProperty("channel_number", out var numberProp));
            Assert.Equal(JsonValueKind.Null, numberProp.ValueKind);
            Assert.True(root.GetProperty("hidden_from_output").GetBoolean());
            Assert.True(root.TryGetProperty("channel_profile_ids", out var profilesProp));
            Assert.Equal(JsonValueKind.Array, profilesProp.ValueKind);
            Assert.Empty(profilesProp.EnumerateArray());
            Assert.False(root.TryGetProperty("tvg_id", out _));
            Assert.False(root.TryGetProperty("epg_data_id", out _));
        }

        await client.CreateHiddenChannelAsync(
            _backend,
            new DispatcharrCreateHiddenChannelRequest(
                Name: "NoLogo [gw:202:11223344]",
                LogoId: null,
                StreamProfileId: null,
                ChannelGroupId: 55,
                StreamIds: [6001]));

        using (var doc = JsonDocument.Parse(handler.Requests[1].Body!))
        {
            var root = doc.RootElement;
            Assert.Equal(JsonValueKind.Null, root.GetProperty("logo_id").ValueKind);
            Assert.Equal(JsonValueKind.Null, root.GetProperty("stream_profile_id").ValueKind);
            Assert.Equal(JsonValueKind.Null, root.GetProperty("channel_number").ValueKind);
            Assert.Empty(root.GetProperty("channel_profile_ids").EnumerateArray());
        }
    }

    [Fact]
    public async Task CreateHiddenChannel_ValidatesInputsWithoutSendingRequests()
    {
        var handler = new StubHttpHandler();
        var (client, _) = CreateClient(handler);

        await Assert.ThrowsAsync<ArgumentException>(() =>
            client.CreateHiddenChannelAsync(_backend, new DispatcharrCreateHiddenChannelRequest("A", null, null, 1, [])));
        await Assert.ThrowsAsync<ArgumentOutOfRangeException>(() =>
            client.CreateHiddenChannelAsync(_backend, new DispatcharrCreateHiddenChannelRequest("A", null, null, 0, [1])));
        await Assert.ThrowsAsync<ArgumentOutOfRangeException>(() =>
            client.CreateHiddenChannelAsync(_backend, new DispatcharrCreateHiddenChannelRequest("A", null, null, 1, [0])));
        await Assert.ThrowsAsync<ArgumentOutOfRangeException>(() =>
            client.CreateHiddenChannelAsync(_backend, new DispatcharrCreateHiddenChannelRequest("A", 0, null, 1, [1])));
        await Assert.ThrowsAsync<ArgumentOutOfRangeException>(() =>
            client.CreateHiddenChannelAsync(_backend, new DispatcharrCreateHiddenChannelRequest("A", null, 0, 1, [1])));
        await Assert.ThrowsAsync<ArgumentException>(() =>
            client.CreateHiddenChannelAsync(_backend, new DispatcharrCreateHiddenChannelRequest(" ", null, null, 1, [1])));

        Assert.Empty(handler.Requests);
    }

    [Fact]
    public async Task CreateHiddenChannel_ErrorResponseNeverLeaksBody()
    {
        var handler = new StubHttpHandler();
        handler.Enqueue(
            HttpStatusCode.BadRequest,
            $$"""{"detail":"failed {{SecretStreamUrl}}"}""");

        var (client, logs) = CreateClient(handler);
        var ex = await Assert.ThrowsAsync<DispatcharrClientException>(() =>
            client.CreateHiddenChannelAsync(
                _backend,
                new DispatcharrCreateHiddenChannelRequest("A", null, null, 1, [10])));

        Assert.Equal(HttpStatusCode.BadRequest, ex.StatusCode);
        AssertNoSecretLeaked("create hidden channel 400", ex, logs);
    }

    [Fact]
    public async Task DeleteChannel_DeletesWithoutStopStreamAndReturnsFalseOn404()
    {
        var handler = new StubHttpHandler();
        handler.Enqueue(HttpStatusCode.NoContent, string.Empty);
        handler.Enqueue(HttpStatusCode.NotFound, """{"detail":"Not found."}""");
        handler.Enqueue(HttpStatusCode.InternalServerError, $$"""{"detail":"{{SecretStreamUrl}}"}""");

        var (client, logs) = CreateClient(handler);

        Assert.True(await client.DeleteChannelAsync(_backend, 9001));
        Assert.False(await client.DeleteChannelAsync(_backend, 9002));
        var ex = await Assert.ThrowsAsync<DispatcharrClientException>(() =>
            client.DeleteChannelAsync(_backend, 9003));
        Assert.Equal(HttpStatusCode.InternalServerError, ex.StatusCode);
        AssertNoSecretLeaked("delete channel 500", ex, logs);

        await Assert.ThrowsAsync<ArgumentOutOfRangeException>(() =>
            client.DeleteChannelAsync(_backend, 0));

        Assert.Equal(3, handler.Requests.Count);
        Assert.Equal(HttpMethod.Delete, handler.Requests[0].Method);
        Assert.Equal("/api/channels/channels/9001/", handler.Requests[0].PathAndQuery);
        Assert.DoesNotContain("stop_stream", handler.Requests[0].PathAndQuery, StringComparison.OrdinalIgnoreCase);
        Assert.Equal("/api/channels/channels/9002/", handler.Requests[1].PathAndQuery);
    }

    [Fact]
    public async Task ChannelGroups_GetCategoriesListsAndCreateChannelGroupPosts()
    {
        var handler = new StubHttpHandler();
        handler.Enqueue(
            HttpStatusCode.OK,
            """[{"id": 1, "name": "Sports", "channel_count": 12}]""");
        handler.Enqueue(
            HttpStatusCode.Created,
            """{"id": 55, "name": "Grainwave Provider Copies"}""");

        var (client, _) = CreateClient(handler);

        var listed = await client.GetCategoriesAsync(_backend);
        Assert.Single(listed);
        Assert.Equal(1, listed[0].Id);
        Assert.Equal("Sports", listed[0].Name);

        var created = await client.CreateChannelGroupAsync(_backend, "Grainwave Provider Copies");
        Assert.Equal(55, created.Id);
        Assert.Equal("Grainwave Provider Copies", created.Name);
        Assert.Equal(0, created.ChannelCount);

        Assert.Equal(HttpMethod.Get, handler.Requests[0].Method);
        Assert.Equal("/api/channels/groups/", handler.Requests[0].PathAndQuery);
        Assert.Equal(HttpMethod.Post, handler.Requests[1].Method);
        Assert.Equal("/api/channels/groups/", handler.Requests[1].PathAndQuery);
        using var doc = JsonDocument.Parse(handler.Requests[1].Body!);
        Assert.Equal("Grainwave Provider Copies", doc.RootElement.GetProperty("name").GetString());
    }

    [Fact]
    public async Task ChannelProfiles_ListPagesCreateEmptyAndDelete()
    {
        var handler = new StubHttpHandler();
        handler.Enqueue(
            HttpStatusCode.OK,
            """
            {
              "count": 2,
              "next": "/api/channels/profiles/?page=2",
              "results": [
                {"id": 1, "name": "MainGuide", "channels": [101, 102]}
              ]
            }
            """);
        handler.Enqueue(
            HttpStatusCode.OK,
            """
            {
              "count": 2,
              "next": null,
              "results": [
                {"id": 9, "name": "gw-list-abc", "channels": []}
              ]
            }
            """);
        handler.Enqueue(
            HttpStatusCode.Created,
            """{"id": 10, "name": "gw-list-def", "channels": []}""");
        handler.Enqueue(HttpStatusCode.NoContent, string.Empty);
        handler.Enqueue(HttpStatusCode.NotFound, """{"detail":"Not found."}""");

        var (client, _) = CreateClient(handler);

        var profiles = await client.ListChannelProfilesAsync(_backend);
        Assert.Equal(2, profiles.Count);
        Assert.Equal(1, profiles[0].Id);
        Assert.Equal("MainGuide", profiles[0].Name);
        Assert.Equal([101, 102], profiles[0].ChannelIds);
        Assert.Equal(9, profiles[1].Id);
        Assert.Equal("gw-list-abc", profiles[1].Name);
        Assert.Empty(profiles[1].ChannelIds);
        Assert.Equal("gw-list-def", (await client.CreateEmptyChannelProfileAsync(_backend, "gw-list-def")).Name);
        Assert.True(await client.DeleteChannelProfileAsync(_backend, 10));
        Assert.False(await client.DeleteChannelProfileAsync(_backend, 999));

        Assert.Equal("/api/channels/profiles/", handler.Requests[0].PathAndQuery);
        Assert.Equal("/api/channels/profiles/?page=2", handler.Requests[1].PathAndQuery);

        Assert.Equal(HttpMethod.Post, handler.Requests[2].Method);
        Assert.Equal("/api/channels/profiles/", handler.Requests[2].PathAndQuery);
        using (var doc = JsonDocument.Parse(handler.Requests[2].Body!))
        {
            Assert.Equal("gw-list-def", doc.RootElement.GetProperty("name").GetString());
            Assert.True(doc.RootElement.GetProperty("start_empty").GetBoolean());
        }

        Assert.Equal(HttpMethod.Delete, handler.Requests[3].Method);
        Assert.Equal("/api/channels/profiles/10/", handler.Requests[3].PathAndQuery);
        Assert.Equal("/api/channels/profiles/999/", handler.Requests[4].PathAndQuery);
    }

    [Fact]
    public async Task CreateEmptyChannelProfile_FailsWhenReturnedChannelsNotEmpty()
    {
        var handler = new StubHttpHandler();
        handler.Enqueue(
            HttpStatusCode.Created,
            """{"id": 12, "name": "gw-list-bad", "channels": [101, 102]}""");

        var (client, _) = CreateClient(handler);
        var ex = await Assert.ThrowsAsync<DispatcharrClientException>(() =>
            client.CreateEmptyChannelProfileAsync(_backend, "gw-list-bad"));

        Assert.Equal(HttpStatusCode.Created, ex.StatusCode);
    }

    [Fact]
    public async Task UpdateChannelProfileMembership_SendsExactBulkUpdateAndHandlesInvalidChannels400()
    {
        var handler = new StubHttpHandler();
        handler.Enqueue(HttpStatusCode.OK, """{"updated": 3}""");
        handler.Enqueue(
            HttpStatusCode.BadRequest,
            $$"""{"invalid_channels":[7001,7002],"detail":"{{SecretStreamUrl}}"}""");
        handler.Enqueue(
            HttpStatusCode.BadRequest,
            $$"""{"detail":"other bad request {{SecretStreamUrl}}"}""");
        handler.Enqueue(
            HttpStatusCode.BadRequest,
            $$"""{"invalid_channels":[],"detail":"{{SecretStreamUrl}}"}""");

        var (client, logs) = CreateClient(handler);

        var applied = await client.UpdateChannelProfileMembershipAsync(_backend, 9, [101, 102], [201]);
        Assert.True(applied.Applied);
        Assert.Empty(applied.InvalidChannels);

        var req = handler.Requests[0];
        Assert.Equal(HttpMethod.Patch, req.Method);
        Assert.Equal("/api/channels/profiles/9/channels/bulk-update/", req.PathAndQuery);
        Assert.Equal(AdminApiKey, req.ApiKeyHeader);
        using (var doc = JsonDocument.Parse(req.Body!))
        {
            var items = doc.RootElement.GetProperty("channels").EnumerateArray().ToArray();
            Assert.Equal(3, items.Length);
            Assert.Equal(101, items[0].GetProperty("channel_id").GetInt32());
            Assert.True(items[0].GetProperty("enabled").GetBoolean());
            Assert.Equal(102, items[1].GetProperty("channel_id").GetInt32());
            Assert.True(items[1].GetProperty("enabled").GetBoolean());
            Assert.Equal(201, items[2].GetProperty("channel_id").GetInt32());
            Assert.False(items[2].GetProperty("enabled").GetBoolean());
        }

        // HTTP 400 with invalid_channels returns InvalidChannels without retrying.
        var rejected = await client.UpdateChannelProfileMembershipAsync(_backend, 9, [7001, 7002], []);
        Assert.False(rejected.Applied);
        Assert.Equal([7001, 7002], rejected.InvalidChannels);
        Assert.Equal(2, handler.Requests.Count);

        // HTTP 400 without invalid_channels throws without leaking body text.
        var badReqEx = await Assert.ThrowsAsync<DispatcharrClientException>(() =>
            client.UpdateChannelProfileMembershipAsync(_backend, 9, [101], []));
        Assert.Equal(HttpStatusCode.BadRequest, badReqEx.StatusCode);
        AssertNoSecretLeaked("bulk-update 400 without invalid_channels", badReqEx, logs);

        // HTTP 400 with empty invalid_channels also throws without leaking body text.
        var emptyInvalidEx = await Assert.ThrowsAsync<DispatcharrClientException>(() =>
            client.UpdateChannelProfileMembershipAsync(_backend, 9, [101], []));
        Assert.Equal(HttpStatusCode.BadRequest, emptyInvalidEx.StatusCode);
        AssertNoSecretLeaked("bulk-update 400 empty invalid_channels", emptyInvalidEx, logs);
    }

    [Fact]
    public async Task UpdateChannelProfileMembership_NoOpOnEmptyAndThrowsOnOverlap()
    {
        var handler = new StubHttpHandler();
        var (client, _) = CreateClient(handler);

        var noop = await client.UpdateChannelProfileMembershipAsync(_backend, 9, [], []);
        Assert.True(noop.Applied);
        Assert.Empty(noop.InvalidChannels);

        await Assert.ThrowsAsync<ArgumentException>(() =>
            client.UpdateChannelProfileMembershipAsync(_backend, 9, [10, 20], [20, 30]));
        await Assert.ThrowsAsync<ArgumentOutOfRangeException>(() =>
            client.UpdateChannelProfileMembershipAsync(_backend, 0, [10], []));
        await Assert.ThrowsAsync<ArgumentOutOfRangeException>(() =>
            client.UpdateChannelProfileMembershipAsync(_backend, 9, [0], []));
        await Assert.ThrowsAsync<ArgumentOutOfRangeException>(() =>
            client.UpdateChannelProfileMembershipAsync(_backend, 9, [], [-1]));

        Assert.Empty(handler.Requests);
    }

    [Fact]
    public async Task UpdateRecordingChannel_PatchesChannelAndBothTimesWithoutCustomProperties()
    {
        var handler = new StubHttpHandler();
        handler.Enqueue(
            HttpStatusCode.OK,
            """
            {
              "id": 77,
              "channel": 9001,
              "start_time": "2026-12-28T18:00:00Z",
              "end_time": "2026-12-28T19:30:00Z",
              "custom_properties": {"status": "scheduled"}
            }
            """);
        handler.Enqueue(
            HttpStatusCode.OK,
            """
            {
              "id": 77,
              "channel": 9001,
              "start_time": "2026-12-28T18:05:00Z",
              "end_time": "2026-12-28T19:35:00Z",
              "custom_properties": {"status": "scheduled"}
            }
            """);

        var (client, _) = CreateClient(handler);
        var start = new DateTimeOffset(2026, 12, 28, 18, 0, 0, TimeSpan.Zero);
        var end = new DateTimeOffset(2026, 12, 28, 19, 30, 0, TimeSpan.Zero);

        var moved = await client.UpdateRecordingChannelAsync(_backend, 77, 9001, start, end);
        Assert.Equal(77, moved.Id);
        Assert.Equal(9001, moved.ChannelId);
        Assert.Equal(start, moved.StartTime);
        Assert.Equal(end, moved.EndTime);

        var moveReq = handler.Requests[0];
        Assert.Equal(HttpMethod.Patch, moveReq.Method);
        Assert.Equal("/api/channels/recordings/77/", moveReq.PathAndQuery);
        using (var doc = JsonDocument.Parse(moveReq.Body!))
        {
            var root = doc.RootElement;
            Assert.Equal(9001, root.GetProperty("channel").GetInt32());
            Assert.Equal("2026-12-28T18:00:00Z", root.GetProperty("start_time").GetString());
            Assert.Equal("2026-12-28T19:30:00Z", root.GetProperty("end_time").GetString());
            Assert.False(root.TryGetProperty("custom_properties", out _));
        }

        // Verify shared UpdateRecordingTimesAsync still omits channel and custom_properties.
        await client.UpdateRecordingTimesAsync(_backend, 77, start.AddMinutes(5), end.AddMinutes(5));
        using (var doc = JsonDocument.Parse(handler.Requests[1].Body!))
        {
            var root = doc.RootElement;
            Assert.False(root.TryGetProperty("channel", out _));
            Assert.False(root.TryGetProperty("custom_properties", out _));
            Assert.Equal("2026-12-28T18:05:00Z", root.GetProperty("start_time").GetString());
            Assert.Equal("2026-12-28T19:35:00Z", root.GetProperty("end_time").GetString());
        }

        await Assert.ThrowsAsync<ArgumentOutOfRangeException>(() =>
            client.UpdateRecordingChannelAsync(_backend, 77, 0, start, end));
        await Assert.ThrowsAsync<ArgumentException>(() =>
            client.UpdateRecordingChannelAsync(_backend, 77, 9001, end, start));
    }

    public void Dispose()
    {
        if (Directory.Exists(_tempDir))
        {
            try
            {
                Directory.Delete(_tempDir, recursive: true);
            }
            catch (IOException)
            {
                // Best-effort temp cleanup on Windows.
            }
        }
    }

    private static (DispatcharrClient Client, ListLogger<DispatcharrClient> Logs) CreateClient(StubHttpHandler handler)
    {
        var httpClient = new HttpClient(handler);
        var logs = new ListLogger<DispatcharrClient>();
        return (new DispatcharrClient(httpClient, logs), logs);
    }

    private static void AssertNoSecretLeaked(string scenario, Exception ex, ListLogger<DispatcharrClient> logs)
    {
        var combined = ex.ToString() + "\n" + string.Join('\n', logs.Entries);
        Assert.True(
            !combined.Contains(SecretStreamUrl, StringComparison.OrdinalIgnoreCase)
            && !combined.Contains("s3cr3tpass", StringComparison.OrdinalIgnoreCase)
            && !combined.Contains("provider.example", StringComparison.OrdinalIgnoreCase)
            && !combined.Contains(AdminApiKey, StringComparison.Ordinal),
            $"Secret leaked in scenario '{scenario}': {combined}");
    }

    private sealed class StubHttpHandler : HttpMessageHandler
    {
        private readonly Queue<(HttpStatusCode Status, string Body)> _responses = new();

        public List<CapturedRequest> Requests { get; } = [];

        public void Enqueue(HttpStatusCode status, string body) =>
            _responses.Enqueue((status, body));

        protected override async Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request,
            CancellationToken cancellationToken)
        {
            string? apiKey = null;
            if (request.Headers.TryGetValues("X-API-Key", out var values))
            {
                apiKey = values.FirstOrDefault();
            }

            var bodyText = request.Content is null
                ? null
                : await request.Content.ReadAsStringAsync(cancellationToken);

            Requests.Add(new CapturedRequest(
                request.Method,
                request.RequestUri!.PathAndQuery,
                apiKey,
                bodyText));

            var (status, responseBody) = _responses.Dequeue();
            return new HttpResponseMessage(status)
            {
                RequestMessage = request,
                Content = new StringContent(responseBody, Encoding.UTF8, "application/json"),
            };
        }

        public sealed record CapturedRequest(
            HttpMethod Method,
            string PathAndQuery,
            string? ApiKeyHeader,
            string? Body);
    }

    private sealed class ListLogger<T> : ILogger<T>
    {
        public ConcurrentQueue<string> Entries { get; } = new();

        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(
            LogLevel logLevel,
            EventId eventId,
            TState state,
            Exception? exception,
            Func<TState, Exception?, string> formatter)
        {
            Entries.Enqueue(formatter(state, exception) + (exception is null ? string.Empty : "\n" + exception));
        }
    }
}
