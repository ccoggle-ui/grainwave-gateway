// SPDX-License-Identifier: AGPL-3.0-or-later
using System.Collections.Concurrent;
using System.Collections.Frozen;
using System.Collections.Immutable;
using System.Globalization;
using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using Grainwave.LiveGateway.Auth;
using Grainwave.LiveGateway.Backends;
using Grainwave.LiveGateway.Catalog;
using Grainwave.LiveGateway.Configuration;
using Grainwave.LiveGateway.Dvr;
using Grainwave.LiveGateway.Guide;
using Grainwave.LiveGateway.Logging;
using Grainwave.LiveGateway.Providers;
using Grainwave.LiveGateway.Provisioning;
using Grainwave.LiveGateway.Storage;
using Grainwave.LiveGateway.Streams;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Logging;

namespace Grainwave.LiveGateway.Tests;

/// <summary>
/// Task 59 gateway DVR contract: per-user ownership isolation (404 for others),
/// 50-recording cap and own-overlap 409, signed short-lived kind <c>rec</c> tokens
/// isolated from stream tokens and invalidated by epoch bump, admin-key-only backend
/// calls, Range passthrough + bounds validation, HLS playlist rewriting with SSRF guard,
/// server-side 302 handling without leaking backend Location/host/API key, unbuffered
/// client-abort cancellation, and <c>/rec/{token}</c> log redaction.
/// </summary>
public sealed partial class DvrEndpointTests : IDisposable
{
    private const int PublicPort = 18996;
    private const int AdminPort = 18997;

    private const string AdminToken = "synthetic-admin-token";
    private const string AliceToken = "synthetic-alice-token";
    private const string BobToken = "synthetic-bob-token";
    private const string BackendAdminKey = "synthetic-alpha-admin-key-98765";
    private const string BackendHost = "127.0.0.1:19191";
    private const string BackendBaseUrl = $"http://{BackendHost}";

    private static readonly SiloAccount AdminAccount = new("7", "root", "admin", null);
    private static readonly SiloAccount AliceAccount = new("42", "alice", "user", null);
    private static readonly SiloAccount BobAccount = new("43", "bob", "user", null);

    private readonly string _tempDir = CreateTempDir();
    private readonly string _alphaKeyFile;
    private readonly string _signingKeyFile;
    private readonly string _backendsFile;

    public DvrEndpointTests()
    {
        _alphaKeyFile = Path.Combine(_tempDir, "alpha-admin.key");
        File.WriteAllText(_alphaKeyFile, BackendAdminKey + "\n");
        _signingKeyFile = Path.Combine(_tempDir, "stream-signing.key");
        _backendsFile = WriteBackendsFile(
            new DispatcharrBackendConfig("alpha", "Alpha", BackendBaseUrl, _alphaKeyFile, 1));
    }

    [Fact]
    public async Task PerUserOwnership_UserBCannotListDeleteOrPlayUserAsRecording()
    {
        var clock = new MutableTimeProvider(new DateTimeOffset(2026, 12, 3, 12, 0, 0, TimeSpan.Zero));
        var backend = new FakeDispatcharrDvrServer();
        var catalog = CreateCatalog("alpha", 101);
        var guide = CreateGuide("alpha", 101, new GuideProgramme(
            "prog-1",
            clock.GetUtcNow().AddHours(1),
            clock.GetUtcNow().AddHours(2),
            "Championship Game",
            "Finals",
            "Live coverage",
            ["Sports"],
            IsLive: true));

        using var factory = CreateFactory(backend.HandleAsync, clock, catalog, guide);
        await EnableUserAsync(factory, "42", "alice", "alpha");
        await EnableUserAsync(factory, "43", "bob", "alpha");

        using var alice = CreateClientForPort(factory, PublicPort, AliceToken);
        using var bob = CreateClientForPort(factory, PublicPort, BobToken);

        // Info advertises dvr capability.
        using (var infoRes = await alice.GetAsync("/livetv/api/v1/info"))
        {
            Assert.Equal(HttpStatusCode.OK, infoRes.StatusCode);
            using var infoDoc = JsonDocument.Parse(await infoRes.Content.ReadAsStringAsync());
            var features = infoDoc.RootElement.GetProperty("features").EnumerateArray().Select(e => e.GetString()).ToList();
            Assert.Contains("dvr", features);
        }

        // Alice creates a recording via programmeId.
        string aliceRecId;
        using (var createRes = await alice.PostAsJsonAsync(
                   "/livetv/api/v1/recordings",
                   new { channelId = 101, programmeId = "prog-1" }))
        {
            Assert.Equal(HttpStatusCode.Created, createRes.StatusCode);
            using var doc = JsonDocument.Parse(await createRes.Content.ReadAsStringAsync());
            aliceRecId = doc.RootElement.GetProperty("id").GetString()!;
            Assert.Equal(101, doc.RootElement.GetProperty("channelId").GetInt32());
            Assert.Equal("Championship Game", doc.RootElement.GetProperty("title").GetString());
            Assert.Equal("scheduled", doc.RootElement.GetProperty("status").GetString());
        }

        // All backend requests used the backend admin API key, never a user key.
        Assert.NotEmpty(backend.ObservedRequests);
        Assert.All(backend.ObservedRequests, req =>
        {
            Assert.Equal(BackendAdminKey, req.ApiKey);
            Assert.Null(req.Authorization);
        });

        // Alice sees her recording.
        using (var listAlice = await alice.GetAsync("/livetv/api/v1/recordings"))
        {
            Assert.Equal(HttpStatusCode.OK, listAlice.StatusCode);
            using var doc = JsonDocument.Parse(await listAlice.Content.ReadAsStringAsync());
            var items = doc.RootElement.GetProperty("recordings");
            Assert.Equal(1, items.GetArrayLength());
            Assert.Equal(aliceRecId, items[0].GetProperty("id").GetString());
        }

        // Bob cannot list, delete, or play Alice's recording (404, never 403).
        using (var listBob = await bob.GetAsync("/livetv/api/v1/recordings"))
        {
            Assert.Equal(HttpStatusCode.OK, listBob.StatusCode);
            using var doc = JsonDocument.Parse(await listBob.Content.ReadAsStringAsync());
            Assert.Equal(0, doc.RootElement.GetProperty("recordings").GetArrayLength());
        }

        using (var delBob = await bob.DeleteAsync($"/livetv/api/v1/recordings/{Uri.EscapeDataString(aliceRecId)}"))
        {
            Assert.Equal(HttpStatusCode.NotFound, delBob.StatusCode);
        }

        using (var playBob = await bob.PostAsync($"/livetv/api/v1/recordings/{Uri.EscapeDataString(aliceRecId)}/play", content: null))
        {
            Assert.Equal(HttpStatusCode.NotFound, playBob.StatusCode);
        }

        // Alice deletes her own recording -> 204, and her list is now empty.
        using (var delAlice = await alice.DeleteAsync($"/livetv/api/v1/recordings/{Uri.EscapeDataString(aliceRecId)}"))
        {
            Assert.Equal(HttpStatusCode.NoContent, delAlice.StatusCode);
        }

        using (var listAfter = await alice.GetAsync("/livetv/api/v1/recordings"))
        {
            Assert.Equal(HttpStatusCode.OK, listAfter.StatusCode);
            using var doc = JsonDocument.Parse(await listAfter.Content.ReadAsStringAsync());
            Assert.Equal(0, doc.RootElement.GetProperty("recordings").GetArrayLength());
        }
    }

    [Fact]
    public async Task CreateRecording_ExceedingPerUserCap_Returns409_WhileOtherUserCanStillCreate()
    {
        var clock = new MutableTimeProvider(new DateTimeOffset(2026, 12, 3, 12, 0, 0, TimeSpan.Zero));
        var backend = new FakeDispatcharrDvrServer();
        var catalog = CreateCatalog("alpha", 101);

        using var factory = CreateFactory(backend.HandleAsync, clock, catalog);
        await EnableUserAsync(factory, "42", "alice", "alpha");
        await EnableUserAsync(factory, "43", "bob", "alpha");

        using var alice = CreateClientForPort(factory, PublicPort, AliceToken);
        using var bob = CreateClientForPort(factory, PublicPort, BobToken);

        // Seed 50 non-overlapping recordings for Alice (mix of completed and scheduled).
        var baseTime = clock.GetUtcNow().AddHours(1);
        for (var i = 0; i < DvrOptions.DefaultMaxRecordingsPerUser; i++)
        {
            var start = baseTime.AddHours(i * 2);
            var end = start.AddHours(1);
            using var res = await alice.PostAsJsonAsync(
                "/livetv/api/v1/recordings",
                new
                {
                    channelId = 101,
                    start = start.ToString("O", CultureInfo.InvariantCulture),
                    end = end.ToString("O", CultureInfo.InvariantCulture),
                    title = $"Show {i}",
                });
            Assert.Equal(HttpStatusCode.Created, res.StatusCode);
        }

        // 51st recording for Alice -> 409 Conflict (recording_limit_reached).
        var overStart = baseTime.AddHours(200);
        using (var capped = await alice.PostAsJsonAsync(
                   "/livetv/api/v1/recordings",
                   new
                   {
                       channelId = 101,
                       start = overStart.ToString("O", CultureInfo.InvariantCulture),
                       end = overStart.AddHours(1).ToString("O", CultureInfo.InvariantCulture),
                   }))
        {
            Assert.Equal(HttpStatusCode.Conflict, capped.StatusCode);
            using var doc = JsonDocument.Parse(await capped.Content.ReadAsStringAsync());
            Assert.Equal(GatewayProblemCodes.RecordingLimitReached, doc.RootElement.GetProperty("code").GetString());
        }

        // Bob is unaffected by Alice's cap.
        using (var bobRes = await bob.PostAsJsonAsync(
                   "/livetv/api/v1/recordings",
                   new
                   {
                       channelId = 101,
                       start = overStart.ToString("O", CultureInfo.InvariantCulture),
                       end = overStart.AddHours(1).ToString("O", CultureInfo.InvariantCulture),
                   }))
        {
            Assert.Equal(HttpStatusCode.Created, bobRes.StatusCode);
        }
    }

    [Fact]
    public async Task CreateRecording_OverlappingOwnScheduledRecording_Returns409_WhileOtherUserSucceeds()
    {
        var clock = new MutableTimeProvider(new DateTimeOffset(2026, 12, 3, 12, 0, 0, TimeSpan.Zero));
        var backend = new FakeDispatcharrDvrServer();
        var catalog = CreateCatalog("alpha", 101, 102);

        using var factory = CreateFactory(backend.HandleAsync, clock, catalog);
        await EnableUserAsync(factory, "42", "alice", "alpha");
        await EnableUserAsync(factory, "43", "bob", "alpha");

        using var alice = CreateClientForPort(factory, PublicPort, AliceToken);
        using var bob = CreateClientForPort(factory, PublicPort, BobToken);

        var t0 = clock.GetUtcNow().AddHours(1);
        using (var first = await alice.PostAsJsonAsync(
                   "/livetv/api/v1/recordings",
                   new
                   {
                       channelId = 101,
                       start = t0.ToString("O", CultureInfo.InvariantCulture),
                       end = t0.AddHours(1).ToString("O", CultureInfo.InvariantCulture),
                   }))
        {
            Assert.Equal(HttpStatusCode.Created, first.StatusCode);
        }

        // Overlapping window for Alice -> 409 Conflict (recording_conflict).
        using (var overlap = await alice.PostAsJsonAsync(
                   "/livetv/api/v1/recordings",
                   new
                   {
                       channelId = 102,
                       start = t0.AddMinutes(30).ToString("O", CultureInfo.InvariantCulture),
                       end = t0.AddMinutes(90).ToString("O", CultureInfo.InvariantCulture),
                   }))
        {
            Assert.Equal(HttpStatusCode.Conflict, overlap.StatusCode);
            using var doc = JsonDocument.Parse(await overlap.Content.ReadAsStringAsync());
            Assert.Equal(GatewayProblemCodes.RecordingConflict, doc.RootElement.GetProperty("code").GetString());
        }

        // Back-to-back (end == start) is NOT an overlap -> 201.
        using (var adjacent = await alice.PostAsJsonAsync(
                   "/livetv/api/v1/recordings",
                   new
                   {
                       channelId = 101,
                       start = t0.AddHours(1).ToString("O", CultureInfo.InvariantCulture),
                       end = t0.AddHours(2).ToString("O", CultureInfo.InvariantCulture),
                   }))
        {
            Assert.Equal(HttpStatusCode.Created, adjacent.StatusCode);
        }

        // Same overlapping window for Bob -> 201 (conflicts are per-user only).
        using (var bobOverlap = await bob.PostAsJsonAsync(
                   "/livetv/api/v1/recordings",
                   new
                   {
                       channelId = 101,
                       start = t0.AddMinutes(30).ToString("O", CultureInfo.InvariantCulture),
                       end = t0.AddMinutes(90).ToString("O", CultureInfo.InvariantCulture),
                   }))
        {
            Assert.Equal(HttpStatusCode.Created, bobOverlap.StatusCode);
        }
    }

    [Fact]
    public async Task PlayToken_CrossKindRejected_ExpiredAndTamperedRejected_AndEpochBumpInvalidates()
    {
        var clock = new MutableTimeProvider(new DateTimeOffset(2026, 12, 3, 12, 0, 0, TimeSpan.Zero));
        var backend = new FakeDispatcharrDvrServer();
        var catalog = CreateCatalog("alpha", 101);

        using var factory = CreateFactory(backend.HandleAsync, clock, catalog);
        await EnableUserAsync(factory, "42", "alice", "alpha");

        using var alice = CreateClientForPort(factory, PublicPort, AliceToken);
        using var anon = CreateClientForPort(factory, PublicPort, token: null);

        var recId = await CreateRecordingAsync(alice, 101, clock.GetUtcNow().AddHours(1), clock.GetUtcNow().AddHours(2));
        backend.SetFileBytes(1, Encoding.ASCII.GetBytes("0123456789abcdefghij"));

        // Issue rec token.
        string recToken;
        using (var playRes = await alice.PostAsync($"/livetv/api/v1/recordings/{Uri.EscapeDataString(recId)}/play", content: null))
        {
            Assert.Equal(HttpStatusCode.OK, playRes.StatusCode);
            using var doc = JsonDocument.Parse(await playRes.Content.ReadAsStringAsync());
            recToken = doc.RootElement.GetProperty("token").GetString()!;
            var expiresAt = doc.RootElement.GetProperty("expiresAt").GetDateTimeOffset();
            Assert.Equal(clock.GetUtcNow().AddSeconds(RecordingTokenCodec.LifetimeSeconds), expiresAt);
        }

        // Issue a live stream token.
        string streamToken;
        using (var streamRes = await alice.PostAsync("/livetv/api/v1/streams/101", content: null))
        {
            Assert.Equal(HttpStatusCode.OK, streamRes.StatusCode);
            using var doc = JsonDocument.Parse(await streamRes.Content.ReadAsStringAsync());
            var streamUrl = doc.RootElement.GetProperty("url").GetString()!;
            streamToken = streamUrl[(streamUrl.LastIndexOf('/') + 1)..^3];
        }

        // Cross-kind isolation: stream token cannot access /rec, rec token cannot access /stream.
        using (var r1 = await anon.GetAsync($"/livetv/rec/{streamToken}"))
        {
            Assert.Equal(HttpStatusCode.Unauthorized, r1.StatusCode);
        }
        using (var r2 = await anon.GetAsync($"/livetv/rec/{streamToken}/index.m3u8"))
        {
            Assert.Equal(HttpStatusCode.Unauthorized, r2.StatusCode);
        }
        using (var r3 = await anon.GetAsync($"/livetv/rec/{streamToken}/seg/seg0.ts"))
        {
            Assert.Equal(HttpStatusCode.Unauthorized, r3.StatusCode);
        }
        using (var r4 = await anon.GetAsync($"/livetv/stream/{recToken}.ts"))
        {
            Assert.Equal(HttpStatusCode.Unauthorized, r4.StatusCode);
        }

        // Tampered token -> 401.
        var tampered = recToken[..^2] + (recToken[^2] == 'A' ? "BB" : "AA");
        using (var tamperedRes = await anon.GetAsync($"/livetv/rec/{tampered}"))
        {
            Assert.Equal(HttpStatusCode.Unauthorized, tamperedRes.StatusCode);
        }

        // Valid rec token works right now.
        using (var okRes = await anon.GetAsync($"/livetv/rec/{recToken}"))
        {
            Assert.Equal(HttpStatusCode.OK, okRes.StatusCode);
        }

        // Admin disables Alice (bumping revocation_epoch) -> outstanding rec token is immediately rejected (401).
        await DisableUserAsync(factory, "42", "alice", "alpha");
        using (var revokedFile = await anon.GetAsync($"/livetv/rec/{recToken}"))
        {
            Assert.Equal(HttpStatusCode.Unauthorized, revokedFile.StatusCode);
        }
        using (var revokedHls = await anon.GetAsync($"/livetv/rec/{recToken}/index.m3u8"))
        {
            Assert.Equal(HttpStatusCode.Unauthorized, revokedHls.StatusCode);
        }
        using (var revokedSeg = await anon.GetAsync($"/livetv/rec/{recToken}/seg/seg0.ts"))
        {
            Assert.Equal(HttpStatusCode.Unauthorized, revokedSeg.StatusCode);
        }

        // Re-enable Alice, mint a new token, advance clock past expiry -> 401.
        await EnableUserAsync(factory, "42", "alice", "alpha");
        string freshToken;
        using (var play2 = await alice.PostAsync($"/livetv/api/v1/recordings/{Uri.EscapeDataString(recId)}/play", content: null))
        {
            Assert.Equal(HttpStatusCode.OK, play2.StatusCode);
            using var doc = JsonDocument.Parse(await play2.Content.ReadAsStringAsync());
            freshToken = doc.RootElement.GetProperty("token").GetString()!;
        }

        clock.Advance(TimeSpan.FromSeconds(RecordingTokenCodec.LifetimeSeconds + 1));
        using (var expiredRes = await anon.GetAsync($"/livetv/rec/{freshToken}"))
        {
            Assert.Equal(HttpStatusCode.Unauthorized, expiredRes.StatusCode);
        }
    }

    [Fact]
    public async Task RelayFile_RangePassthrough206_ValidatesBounds_AndNeverForwardsCallerAuth()
    {
        var clock = new MutableTimeProvider(new DateTimeOffset(2026, 12, 3, 12, 0, 0, TimeSpan.Zero));
        var backend = new FakeDispatcharrDvrServer();
        var catalog = CreateCatalog("alpha", 101);

        using var factory = CreateFactory(backend.HandleAsync, clock, catalog);
        await EnableUserAsync(factory, "42", "alice", "alpha");

        using var alice = CreateClientForPort(factory, PublicPort, AliceToken);
        var recId = await CreateRecordingAsync(alice, 101, clock.GetUtcNow().AddHours(1), clock.GetUtcNow().AddHours(2));

        var fileBytes = Enumerable.Range(0, 100).Select(static i => (byte)i).ToArray();
        backend.SetFileBytes(1, fileBytes, "video/mp4");

        var play = await PlayRecordingAsync(alice, recId);
        Assert.Equal("file", play.Kind);
        Assert.EndsWith($"/rec/{play.Token}", play.Url, StringComparison.Ordinal);

        // Send Range: bytes=10-29 along with a caller Authorization header (which must NOT be forwarded).
        using var rangeReq = new HttpRequestMessage(HttpMethod.Get, $"/livetv/rec/{play.Token}");
        rangeReq.Headers.Range = new RangeHeaderValue(10, 29);
        rangeReq.Headers.Authorization = new AuthenticationHeaderValue("Bearer", "caller-secret-bearer-token");
        rangeReq.Headers.Add("X-Silo-Token", "caller-secret-silo-token");

        using (var rangeRes = await alice.SendAsync(rangeReq))
        {
            Assert.Equal(HttpStatusCode.PartialContent, rangeRes.StatusCode);
            Assert.Equal("bytes 10-29/100", rangeRes.Content.Headers.ContentRange?.ToString());
            Assert.Equal(20, rangeRes.Content.Headers.ContentLength);
            Assert.Equal("bytes", rangeRes.Headers.AcceptRanges.ToString());
            Assert.Equal("no-store", rangeRes.Headers.CacheControl?.ToString());
            Assert.Equal("no", rangeRes.Headers.GetValues("X-Accel-Buffering").Single());
            var body = await rangeRes.Content.ReadAsByteArrayAsync();
            Assert.Equal(fileBytes[10..30], body);
        }

        // Verify upstream received admin X-API-Key and NEVER caller Authorization or X-Silo-Token.
        var lastUpstream = backend.ObservedRequests.Last();
        Assert.Equal(BackendAdminKey, lastUpstream.ApiKey);
        Assert.Null(lastUpstream.Authorization);
        Assert.Null(lastUpstream.SiloToken);

        // Malformed / inverted Range -> 416 without reading outside file.
        using var badRangeReq = new HttpRequestMessage(HttpMethod.Get, $"/livetv/rec/{play.Token}");
        badRangeReq.Headers.TryAddWithoutValidation("Range", "bytes=50-20");
        using (var badRangeRes = await alice.SendAsync(badRangeReq))
        {
            Assert.Equal(HttpStatusCode.RequestedRangeNotSatisfiable, badRangeRes.StatusCode);
        }

        // Upstream returning an out-of-bounds Content-Range (Dispatcharr 0.34.1 past-EOF quirk) -> 416.
        backend.SimulateBrokenUpstreamOutOfBoundsRange = true;
        using var oobReq = new HttpRequestMessage(HttpMethod.Get, $"/livetv/rec/{play.Token}");
        oobReq.Headers.Range = new RangeHeaderValue(500, 600);
        using (var oobRes = await alice.SendAsync(oobReq))
        {
            Assert.Equal(HttpStatusCode.RequestedRangeNotSatisfiable, oobRes.StatusCode);
        }
    }

    [Fact]
    public async Task RelayHls_RewritesSegmentsToGatewayPath_StreamsSegments_AndRefusesOffOriginUrls()
    {
        var clock = new MutableTimeProvider(new DateTimeOffset(2026, 12, 3, 12, 0, 0, TimeSpan.Zero));
        var backend = new FakeDispatcharrDvrServer();
        var catalog = CreateCatalog("alpha", 101);

        using var factory = CreateFactory(backend.HandleAsync, clock, catalog);
        await EnableUserAsync(factory, "42", "alice", "alpha");

        using var alice = CreateClientForPort(factory, PublicPort, AliceToken);
        using var anon = CreateClientForPort(factory, PublicPort, token: null);

        var recId = await CreateRecordingAsync(alice, 101, clock.GetUtcNow().AddHours(1), clock.GetUtcNow().AddHours(2));
        backend.SetInProgressHls(
            1,
            $"""
            #EXTM3U
            #EXT-X-VERSION:3
            #EXT-X-TARGETDURATION:4
            #EXTINF:4.0,
            {BackendBaseUrl}/api/channels/recordings/1/hls/seg_00001.ts?token=upstream-secret
            #EXTINF:4.0,
            {BackendBaseUrl}/api/channels/recordings/1/hls/seg_00002.ts
            """,
            new Dictionary<string, byte[]>
            {
                ["seg_00001.ts"] = Encoding.ASCII.GetBytes("TS-PACKET-ONE"),
                ["seg_00002.ts"] = Encoding.ASCII.GetBytes("TS-PACKET-TWO"),
            });

        var play = await PlayRecordingAsync(alice, recId);
        Assert.Equal("hls", play.Kind);
        Assert.EndsWith($"/rec/{play.Token}/index.m3u8", play.Url, StringComparison.Ordinal);

        // Fetch rewritten playlist: no backend host, no upstream secret, gateway segment routes only.
        using (var m3u8Res = await anon.GetAsync($"/livetv/rec/{play.Token}/index.m3u8"))
        {
            Assert.Equal(HttpStatusCode.OK, m3u8Res.StatusCode);
            var text = await m3u8Res.Content.ReadAsStringAsync();
            Assert.DoesNotContain(BackendHost, text, StringComparison.OrdinalIgnoreCase);
            Assert.DoesNotContain("/api/channels/", text, StringComparison.OrdinalIgnoreCase);
            Assert.DoesNotContain("upstream-secret", text, StringComparison.OrdinalIgnoreCase);
            Assert.Contains($"/livetv/rec/{play.Token}/seg/seg_00001.ts", text, StringComparison.Ordinal);
            Assert.Contains($"/livetv/rec/{play.Token}/seg/seg_00002.ts", text, StringComparison.Ordinal);
        }

        // Stream rewritten segment through the gateway.
        using (var segRes = await anon.GetAsync($"/livetv/rec/{play.Token}/seg/seg_00001.ts"))
        {
            Assert.Equal(HttpStatusCode.OK, segRes.StatusCode);
            Assert.Equal("video/mp2t", segRes.Content.Headers.ContentType?.MediaType);
            Assert.Equal("TS-PACKET-ONE", await segRes.Content.ReadAsStringAsync());
        }

        // Path traversal / invalid segment name rejected.
        using (var badSeg = await anon.GetAsync($"/livetv/rec/{play.Token}/seg/..%2Fsecret.ts"))
        {
            Assert.True(badSeg.StatusCode is HttpStatusCode.BadRequest or HttpStatusCode.NotFound);
        }

        // SSRF guard: off-origin URL in upstream playlist -> 502 Bad Gateway.
        backend.SetInProgressHls(
            1,
            """
            #EXTM3U
            #EXT-X-VERSION:3
            #EXTINF:4.0,
            http://169.254.169.254/latest/meta-data/seg_00001.ts
            """,
            new Dictionary<string, byte[]>());

        using (var ssrfRes = await anon.GetAsync($"/livetv/rec/{play.Token}/index.m3u8"))
        {
            Assert.Equal(HttpStatusCode.BadGateway, ssrfRes.StatusCode);
            var body = await ssrfRes.Content.ReadAsStringAsync();
            Assert.DoesNotContain("169.254.169.254", body, StringComparison.Ordinal);
        }
    }

    [Fact]
    public async Task Relay_FollowsDispatcharr302ServerSide_NeverForwardsBackendLocation()
    {
        var clock = new MutableTimeProvider(new DateTimeOffset(2026, 12, 3, 12, 0, 0, TimeSpan.Zero));
        var backend = new FakeDispatcharrDvrServer();
        var catalog = CreateCatalog("alpha", 101);

        using var factory = CreateFactory(backend.HandleAsync, clock, catalog);
        await EnableUserAsync(factory, "42", "alice", "alpha");

        using var alice = CreateClientForPort(factory, PublicPort, AliceToken);
        using var anon = CreateClientForPort(factory, PublicPort, token: null);

        var recId = await CreateRecordingAsync(alice, 101, clock.GetUtcNow().AddHours(1), clock.GetUtcNow().AddHours(2));
        backend.SetInProgressHls(
            1,
            $"""
            #EXTM3U
            #EXTINF:4.0,
            {BackendBaseUrl}/api/channels/recordings/1/hls/seg_00001.ts
            """,
            new Dictionary<string, byte[]> { ["seg_00001.ts"] = Encoding.ASCII.GetBytes("TS-1") });
        backend.RedirectFileToHls = true;

        var play = await PlayRecordingAsync(alice, recId);

        // Hitting /rec/{token} when Dispatcharr 302s /file/ -> /hls/index.m3u8 returns 200 rewritten playlist, NO Location header.
        using (var res = await anon.GetAsync($"/livetv/rec/{play.Token}"))
        {
            Assert.Equal(HttpStatusCode.OK, res.StatusCode);
            Assert.Null(res.Headers.Location);
            var text = await res.Content.ReadAsStringAsync();
            Assert.DoesNotContain(BackendHost, text, StringComparison.OrdinalIgnoreCase);
            Assert.Contains($"/livetv/rec/{play.Token}/seg/seg_00001.ts", text, StringComparison.Ordinal);
        }

        // Hitting /rec/{token}/index.m3u8 when Dispatcharr 302s /hls/index.m3u8 -> /file/ returns 200 file bytes, NO Location header.
        backend.RedirectFileToHls = false;
        backend.RedirectHlsToFile = true;
        backend.SetFileBytes(1, Encoding.ASCII.GetBytes("COMPLETED-FILE-BYTES"), "video/mp4");

        using (var res = await anon.GetAsync($"/livetv/rec/{play.Token}/index.m3u8"))
        {
            Assert.Equal(HttpStatusCode.OK, res.StatusCode);
            Assert.Null(res.Headers.Location);
            Assert.Equal("COMPLETED-FILE-BYTES", await res.Content.ReadAsStringAsync());
        }

        // Off-origin 302 from Dispatcharr -> refused with 502, NO Location header leaked.
        backend.RedirectHlsToFile = false;
        backend.OffOriginRedirectUrl = "http://evil.example/steal";
        using (var evilRes = await anon.GetAsync($"/livetv/rec/{play.Token}"))
        {
            Assert.Equal(HttpStatusCode.BadGateway, evilRes.StatusCode);
            Assert.Null(evilRes.Headers.Location);
        }
    }

    [Fact]
    public async Task Security_NoAdminKeyOrBackendHostInResponsesHeadersOrLogs_RecTokenRedacted_AndNoSeriesRules()
    {
        var clock = new MutableTimeProvider(new DateTimeOffset(2026, 12, 3, 12, 0, 0, TimeSpan.Zero));
        var backend = new FakeDispatcharrDvrServer();
        var catalog = CreateCatalog("alpha", 101);
        var loggerProvider = new CapturingLoggerProvider();

        using var factory = CreateFactory(backend.HandleAsync, clock, catalog, loggerProvider: loggerProvider);
        await EnableUserAsync(factory, "42", "alice", "alpha");

        using var alice = CreateClientForPort(factory, PublicPort, AliceToken);
        using var anon = CreateClientForPort(factory, PublicPort, token: null);

        // Series rules / recurring rules must not be exposed.
        foreach (var forbiddenRoute in new[]
                 {
                     "/livetv/api/v1/series-rules",
                     "/livetv/api/v1/recurring-rules",
                 })
        {
            using var res = await alice.GetAsync(forbiddenRoute);
            Assert.Equal(HttpStatusCode.NotFound, res.StatusCode);
        }

        using (var nestedSeries = await alice.GetAsync("/livetv/api/v1/recordings/series-rules"))
        {
            Assert.True(nestedSeries.StatusCode is HttpStatusCode.NotFound or HttpStatusCode.MethodNotAllowed);
        }

        var recId = await CreateRecordingAsync(alice, 101, clock.GetUtcNow().AddHours(1), clock.GetUtcNow().AddHours(2));
        backend.SetFileBytes(1, Encoding.ASCII.GetBytes("MEDIA-DATA"), "video/mp4");
        var play = await PlayRecordingAsync(alice, recId);

        using (var fileRes = await anon.GetAsync($"/livetv/rec/{play.Token}"))
        {
            Assert.Equal(HttpStatusCode.OK, fileRes.StatusCode);
            var headersDump = fileRes.Headers.ToString() + fileRes.Content.Headers.ToString();
            Assert.DoesNotContain(BackendAdminKey, headersDump, StringComparison.Ordinal);
            Assert.DoesNotContain(BackendHost, headersDump, StringComparison.OrdinalIgnoreCase);
        }

        // Verify TokenRedactionEnricher directly redacts /rec/{token} paths and X-API-Key headers.
        var enricher = new TokenRedactionEnricher();
        var sampleLog = $"GET /livetv/rec/{play.Token}/index.m3u8 and /livetv/rec/{play.Token}/seg/seg_00001.ts X-API-Key: {BackendAdminKey}";
        var redacted = enricher.Enrich(sampleLog);
        Assert.DoesNotContain(play.Token, redacted, StringComparison.Ordinal);
        Assert.DoesNotContain(BackendAdminKey, redacted, StringComparison.Ordinal);
        Assert.Contains("/livetv/rec/[redacted]/index.m3u8", redacted, StringComparison.Ordinal);
        Assert.Contains("/livetv/rec/[redacted]/seg/seg_00001.ts", redacted, StringComparison.Ordinal);

        // Verify no captured log contains the admin API key or raw rec token,
        // and no gateway or DVR relay log contains the backend host.
        var logs = loggerProvider.Snapshot();
        Assert.All(logs, line =>
        {
            Assert.DoesNotContain(BackendAdminKey, line, StringComparison.Ordinal);
            Assert.DoesNotContain(play.Token, line, StringComparison.Ordinal);
            if (line.Contains("Grainwave.LiveGateway", StringComparison.Ordinal)
                || line.Contains(RecordingRelay.HttpClientName, StringComparison.Ordinal))
            {
                Assert.DoesNotContain(BackendHost, line, StringComparison.OrdinalIgnoreCase);
            }
        });
    }

    [Fact]
    public async Task RelayFile_ClientAbort_CancelsUpstreamImmediately()
    {
        var clock = new MutableTimeProvider(new DateTimeOffset(2026, 12, 3, 12, 0, 0, TimeSpan.Zero));
        var backend = new FakeDispatcharrDvrServer();
        var catalog = CreateCatalog("alpha", 101);

        var upstreamCancelled = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        backend.BlockingFileStreamCancelObserver = upstreamCancelled;

        using var factory = CreateFactory(backend.HandleAsync, clock, catalog);
        await EnableUserAsync(factory, "42", "alice", "alpha");

        using var alice = CreateClientForPort(factory, PublicPort, AliceToken);
        using var anon = CreateClientForPort(factory, PublicPort, token: null);

        var recId = await CreateRecordingAsync(alice, 101, clock.GetUtcNow().AddHours(1), clock.GetUtcNow().AddHours(2));
        var play = await PlayRecordingAsync(alice, recId);

        using var clientAbort = new CancellationTokenSource();
        using (var res = await anon.GetAsync(
                   $"/livetv/rec/{play.Token}",
                   HttpCompletionOption.ResponseHeadersRead,
                   clientAbort.Token))
        {
            Assert.Equal(HttpStatusCode.OK, res.StatusCode);

            await using var stream = await res.Content.ReadAsStreamAsync(clientAbort.Token);
            var buf = new byte[1];
            var firstRead = await stream.ReadAsync(buf, clientAbort.Token);
            Assert.Equal(1, firstRead);
            clientAbort.Cancel();
        }

        await upstreamCancelled.Task.WaitAsync(TimeSpan.FromSeconds(2));
    }

    [Fact]
    public async Task RelayFile_PerUserConcurrencyLimit_Returns429AndReleasesSlotOnCompletion()
    {
        var clock = new MutableTimeProvider(new DateTimeOffset(2026, 12, 3, 12, 0, 0, TimeSpan.Zero));
        var backend = new FakeDispatcharrDvrServer();
        var catalog = CreateCatalog("alpha", 101);

        var stream1Started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseStream1 = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        backend.CustomFileStreamFactory = ct => new GatedFileStream(stream1Started, releaseStream1.Task, ct);

        using var factory = CreateFactory(backend.HandleAsync, clock, catalog);
        await EnableUserAsync(factory, "42", "alice", "alpha", streamLimit: 1);

        using var alice = CreateClientForPort(factory, PublicPort, AliceToken);
        using var anon = CreateClientForPort(factory, PublicPort, token: null);

        var recId = await CreateRecordingAsync(alice, 101, clock.GetUtcNow().AddHours(1), clock.GetUtcNow().AddHours(2));
        var play = await PlayRecordingAsync(alice, recId);

        // First file relay occupies Alice's single stream slot.
        using var res1 = await anon.GetAsync($"/livetv/rec/{play.Token}", HttpCompletionOption.ResponseHeadersRead);
        Assert.Equal(HttpStatusCode.OK, res1.StatusCode);
        await stream1Started.Task.WaitAsync(TimeSpan.FromSeconds(2));

        // Second concurrent file relay exceeds per-user limit -> 429 user_limit_reached.
        using (var res2 = await anon.GetAsync($"/livetv/rec/{play.Token}"))
        {
            Assert.Equal(HttpStatusCode.TooManyRequests, res2.StatusCode);
            using var doc = JsonDocument.Parse(await res2.Content.ReadAsStringAsync());
            Assert.Equal(StreamRelayError.UserLimitReached, doc.RootElement.GetProperty("reason").GetString());
        }

        // Complete the first transfer and drain the response so its slot is released.
        releaseStream1.TrySetResult();
        await using (var bodyStream = await res1.Content.ReadAsStreamAsync())
        {
            var buf = new byte[64];
            while (await bodyStream.ReadAsync(buf) > 0)
            {
            }
        }

        var registry = factory.Services.GetRequiredService<ActiveStreamRegistry>();
        Assert.Equal(0, registry.ActiveCountForUser("42"));

        // Now a subsequent file relay succeeds.
        backend.CustomFileStreamFactory = null;
        backend.SetFileBytes(1, Encoding.ASCII.GetBytes("NEXT-FILE"), "video/mp4");
        using var res3 = await anon.GetAsync($"/livetv/rec/{play.Token}");
        Assert.Equal(HttpStatusCode.OK, res3.StatusCode);
        Assert.Equal("NEXT-FILE", await res3.Content.ReadAsStringAsync());
    }

    [Fact]
    public async Task RelayFile_DisablingUser_CancelsActiveTransferPromptly()
    {
        var clock = new MutableTimeProvider(new DateTimeOffset(2026, 12, 3, 12, 0, 0, TimeSpan.Zero));
        var backend = new FakeDispatcharrDvrServer();
        var catalog = CreateCatalog("alpha", 101);

        var upstreamCancelled = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        backend.BlockingFileStreamCancelObserver = upstreamCancelled;

        using var factory = CreateFactory(backend.HandleAsync, clock, catalog);
        await EnableUserAsync(factory, "42", "alice", "alpha");

        using var alice = CreateClientForPort(factory, PublicPort, AliceToken);
        using var anon = CreateClientForPort(factory, PublicPort, token: null);

        var recId = await CreateRecordingAsync(alice, 101, clock.GetUtcNow().AddHours(1), clock.GetUtcNow().AddHours(2));
        var play = await PlayRecordingAsync(alice, recId);

        using var res = await anon.GetAsync($"/livetv/rec/{play.Token}", HttpCompletionOption.ResponseHeadersRead);
        Assert.Equal(HttpStatusCode.OK, res.StatusCode);

        await using var stream = await res.Content.ReadAsStreamAsync();
        var buf = new byte[1];
        var firstRead = await stream.ReadAsync(buf);
        Assert.Equal(1, firstRead);

        await DisableUserAsync(factory, "42", "alice", "alpha");
        await upstreamCancelled.Task.WaitAsync(TimeSpan.FromSeconds(2));
    }

    [Fact]
    public async Task RelayFile_DeletingRecording_CancelsActiveTransferPromptly()
    {
        var clock = new MutableTimeProvider(new DateTimeOffset(2026, 12, 3, 12, 0, 0, TimeSpan.Zero));
        var backend = new FakeDispatcharrDvrServer();
        var catalog = CreateCatalog("alpha", 101);

        var upstreamCancelled = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        backend.BlockingFileStreamCancelObserver = upstreamCancelled;

        using var factory = CreateFactory(backend.HandleAsync, clock, catalog);
        await EnableUserAsync(factory, "42", "alice", "alpha");

        using var alice = CreateClientForPort(factory, PublicPort, AliceToken);
        using var anon = CreateClientForPort(factory, PublicPort, token: null);

        var recId = await CreateRecordingAsync(alice, 101, clock.GetUtcNow().AddHours(1), clock.GetUtcNow().AddHours(2));
        var play = await PlayRecordingAsync(alice, recId);

        using var res = await anon.GetAsync($"/livetv/rec/{play.Token}", HttpCompletionOption.ResponseHeadersRead);
        Assert.Equal(HttpStatusCode.OK, res.StatusCode);

        await using var stream = await res.Content.ReadAsStreamAsync();
        var buf = new byte[1];
        var firstRead = await stream.ReadAsync(buf);
        Assert.Equal(1, firstRead);

        using var delRes = await alice.DeleteAsync($"/livetv/api/v1/recordings/{Uri.EscapeDataString(recId)}");
        Assert.Equal(HttpStatusCode.NoContent, delRes.StatusCode);

        await upstreamCancelled.Task.WaitAsync(TimeSpan.FromSeconds(2));
    }

    [Fact]
    public async Task RelayHls_TagUriRewriting_RewritesSupportedRelativeTags_AndRejectsUnsafeTags()
    {
        var clock = new MutableTimeProvider(new DateTimeOffset(2026, 12, 3, 12, 0, 0, TimeSpan.Zero));
        var backend = new FakeDispatcharrDvrServer();
        var catalog = CreateCatalog("alpha", 101);

        using var factory = CreateFactory(backend.HandleAsync, clock, catalog);
        await EnableUserAsync(factory, "42", "alice", "alpha");

        using var alice = CreateClientForPort(factory, PublicPort, AliceToken);
        using var anon = CreateClientForPort(factory, PublicPort, token: null);

        var recId = await CreateRecordingAsync(alice, 101, clock.GetUtcNow().AddHours(1), clock.GetUtcNow().AddHours(2));
        var play = await PlayRecordingAsync(alice, recId);

        backend.SetInProgressHls(
            1,
            """
            #EXTM3U
            #EXT-X-VERSION:7
            #EXT-X-TARGETDURATION:4
            #EXT-X-MAP:URI="init.mp4"
            #EXT-X-KEY:METHOD=AES-128,URI="key.bin",IV=0x00000000000000000000000000000001
            #EXTINF:4.0,
            seg_00001.ts
            """,
            new Dictionary<string, byte[]>
            {
                ["init.mp4"] = Encoding.ASCII.GetBytes("INIT-MP4"),
                ["key.bin"] = Encoding.ASCII.GetBytes("AES-KEY-16-BYTES"),
                ["seg_00001.ts"] = Encoding.ASCII.GetBytes("TS-1"),
            });

        using (var m3u8Res = await anon.GetAsync($"/livetv/rec/{play.Token}/index.m3u8"))
        {
            Assert.Equal(HttpStatusCode.OK, m3u8Res.StatusCode);
            var text = await m3u8Res.Content.ReadAsStringAsync();
            Assert.Contains($"#EXT-X-MAP:URI=\"/livetv/rec/{play.Token}/seg/init.mp4\"", text, StringComparison.Ordinal);
            Assert.Contains($"#EXT-X-KEY:METHOD=AES-128,URI=\"/livetv/rec/{play.Token}/seg/key.bin\",IV=0x00000000000000000000000000000001", text, StringComparison.Ordinal);
            Assert.Contains($"/livetv/rec/{play.Token}/seg/seg_00001.ts", text, StringComparison.Ordinal);
        }

        using (var initRes = await anon.GetAsync($"/livetv/rec/{play.Token}/seg/init.mp4"))
        {
            Assert.Equal(HttpStatusCode.OK, initRes.StatusCode);
            Assert.Equal("video/mp4", initRes.Content.Headers.ContentType?.MediaType);
            Assert.Equal("INIT-MP4", await initRes.Content.ReadAsStringAsync());
        }

        using (var keyRes = await anon.GetAsync($"/livetv/rec/{play.Token}/seg/key.bin"))
        {
            Assert.Equal(HttpStatusCode.OK, keyRes.StatusCode);
            Assert.Equal("application/octet-stream", keyRes.Content.Headers.ContentType?.MediaType);
            Assert.Equal("AES-KEY-16-BYTES", await keyRes.Content.ReadAsStringAsync());
        }

        string[] unsafePlaylists =
        [
            """
            #EXTM3U
            #EXT-X-KEY:METHOD=AES-128,URI="https://evil.example/key.bin"
            #EXTINF:4.0,
            seg_00001.ts
            """,
            """
            #EXTM3U
            #EXT-X-MAP:URI="/api/channels/recordings/1/hls/init.mp4"
            #EXTINF:4.0,
            seg_00001.ts
            """,
            """
            #EXTM3U
            #EXT-X-KEY:METHOD=AES-128,URI="../other/key.bin"
            #EXTINF:4.0,
            seg_00001.ts
            """,
            """
            #EXTM3U
            #EXT-X-MEDIA:TYPE=AUDIO,GROUP-ID="a",NAME="en",URI="audio.m3u8"
            #EXTINF:4.0,
            seg_00001.ts
            """,
        ];

        foreach (var unsafePlaylist in unsafePlaylists)
        {
            backend.SetInProgressHls(1, unsafePlaylist, new Dictionary<string, byte[]>());
            using var badRes = await anon.GetAsync($"/livetv/rec/{play.Token}/index.m3u8");
            Assert.Equal(HttpStatusCode.BadGateway, badRes.StatusCode);
        }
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
            // Best-effort temp cleanup.
        }
    }

    private WebApplicationFactory<Program> CreateFactory(
        Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> upstreamResponder,
        TimeProvider clock,
        IChannelCatalog catalog,
        IGuideIndex? guide = null,
        CapturingLoggerProvider? loggerProvider = null,
        IRecordingAudioTranscoder? transcoder = null,
        int? maxAudioTranscodes = null,
        IProviderChannelResolver? providerResolver = null) =>
        new WebApplicationFactory<Program>().WithWebHostBuilder(builder =>
        {
            builder.ConfigureAppConfiguration((_, config) =>
            {
                config.AddInMemoryCollection(new Dictionary<string, string?>
                {
                    ["GRAINWAVE_SILO_BASE_URL"] = "http://127.0.0.1:8095",
                    ["GRAINWAVE_PUBLIC_URLS"] = $"http://127.0.0.1:{PublicPort}",
                    ["GRAINWAVE_ADMIN_URLS"] = $"http://127.0.0.1:{AdminPort}",
                    ["GRAINWAVE_DATA_DIR"] = _tempDir,
                    ["GRAINWAVE_BACKENDS_FILE"] = _backendsFile,
                    ["GRAINWAVE_SIGNING_KEY_FILE"] = _signingKeyFile,
                    ["GRAINWAVE_MAX_AUDIO_TRANSCODES"] = maxAudioTranscodes?.ToString(CultureInfo.InvariantCulture),
                });
            });

            builder.ConfigureServices(services =>
            {
                services.Insert(0, ServiceDescriptor.Singleton<IStartupFilter, TestLocalPortStartupFilter>());
                services.Replace(ServiceDescriptor.Singleton(clock));
                services.Replace(ServiceDescriptor.Singleton<ISiloAccountApi>(new FakeSiloAccountApi()));
                services.Replace(ServiceDescriptor.Singleton<IDispatcharrProvisioner>(new FakeProvisioner()));
                services.Replace(ServiceDescriptor.Singleton(catalog));
                if (guide is not null)
                {
                    services.Replace(ServiceDescriptor.Singleton(guide));
                }

                if (providerResolver is not null)
                {
                    services.Replace(ServiceDescriptor.Singleton(providerResolver));
                }

                services.AddHttpClient<IDispatcharrClient, DispatcharrClient>()
                    .ConfigurePrimaryHttpMessageHandler(() => new StubUpstreamHandler(upstreamResponder));
                services.AddHttpClient(RecordingRelay.HttpClientName)
                    .ConfigurePrimaryHttpMessageHandler(() => new StubUpstreamHandler(upstreamResponder));

                if (transcoder is not null)
                {
                    services.Replace(ServiceDescriptor.Singleton(transcoder));
                }

                if (loggerProvider is not null)
                {
                    services.AddSingleton<ILoggerProvider>(loggerProvider);
                }
            });
        });

    private static HttpClient CreateClientForPort(WebApplicationFactory<Program> factory, int port, string? token)
    {
        var client = factory.CreateClient(new WebApplicationFactoryClientOptions
        {
            AllowAutoRedirect = false,
        });
        client.DefaultRequestHeaders.Add("X-Test-Local-Port", port.ToString(CultureInfo.InvariantCulture));
        if (!string.IsNullOrEmpty(token))
        {
            client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", token);
        }

        return client;
    }

    private static async Task EnableUserAsync(
        WebApplicationFactory<Program> factory,
        string siloUserId,
        string username,
        string backendId,
        int streamLimit = 2)
    {
        using var admin = CreateClientForPort(factory, AdminPort, AdminToken);
        using var req = new HttpRequestMessage(HttpMethod.Put, $"/admin/api/users/{siloUserId}")
        {
            Content = JsonContent.Create(new { username, enabled = true, backendId, streamLimit }),
        };
        req.Headers.Add("X-Grainwave-Admin", "1");
        using var res = await admin.SendAsync(req);
        Assert.Equal(HttpStatusCode.OK, res.StatusCode);
    }

    private static async Task DisableUserAsync(
        WebApplicationFactory<Program> factory,
        string siloUserId,
        string username,
        string backendId)
    {
        using var admin = CreateClientForPort(factory, AdminPort, AdminToken);
        using var req = new HttpRequestMessage(HttpMethod.Put, $"/admin/api/users/{siloUserId}")
        {
            Content = JsonContent.Create(new { username, enabled = false, backendId, streamLimit = 2 }),
        };
        req.Headers.Add("X-Grainwave-Admin", "1");
        using var res = await admin.SendAsync(req);
        Assert.Equal(HttpStatusCode.OK, res.StatusCode);
    }

    private static async Task<string> CreateRecordingAsync(
        HttpClient client,
        int channelId,
        DateTimeOffset start,
        DateTimeOffset end)
    {
        using var res = await client.PostAsJsonAsync(
            "/livetv/api/v1/recordings",
            new
            {
                channelId,
                start = start.ToString("O", CultureInfo.InvariantCulture),
                end = end.ToString("O", CultureInfo.InvariantCulture),
                title = "Test Recording",
            });
        Assert.Equal(HttpStatusCode.Created, res.StatusCode);
        using var doc = JsonDocument.Parse(await res.Content.ReadAsStringAsync());
        return doc.RootElement.GetProperty("id").GetString()!;
    }

    private static async Task<RecordingPlayResponse> PlayRecordingAsync(HttpClient client, string recordingId)
    {
        using var res = await client.PostAsync($"/livetv/api/v1/recordings/{Uri.EscapeDataString(recordingId)}/play", content: null);
        Assert.Equal(HttpStatusCode.OK, res.StatusCode);
        var dto = await res.Content.ReadFromJsonAsync<RecordingPlayResponse>();
        Assert.NotNull(dto);
        return dto;
    }

    private static FakeChannelCatalog CreateCatalog(string backendId, params int[] channelIds)
    {
        var channels = channelIds
            .Select(id => new CatalogChannel(
                id,
                $"uuid-{id}",
                id,
                $"Channel {id}",
                $"tvg-{id}",
                id,
                1,
                id,
                $"/livetv/api/v1/logos/{backendId}/{id}"))
            .ToArray();
        var catalog = new FakeChannelCatalog();
        catalog.SetSnapshot(new ChannelCatalogSnapshot(
            backendId,
            "etag-1",
            DateTimeOffset.UtcNow,
            stale: false,
            [new CatalogGroup(1, "All", 0)],
            channels));
        return catalog;
    }

    private static FakeGuideIndex CreateGuide(string backendId, int channelId, params GuideProgramme[] programmes)
    {
        var prefixMax = new long[programmes.Length];
        long runningMax = 0;
        for (var i = 0; i < programmes.Length; i++)
        {
            runningMax = Math.Max(runningMax, programmes[i].End.UtcTicks);
            prefixMax[i] = runningMax;
        }

        var tracks = new Dictionary<int, ChannelGuideTrack>
        {
            [channelId] = new ChannelGuideTrack(programmes, prefixMax),
        }.ToFrozenDictionary();

        var now = DateTimeOffset.UtcNow;
        var snapshot = new GuideBackendSnapshot(
            backendId,
            "guide-etag-1",
            now,
            now.AddHours(-2),
            now.AddHours(48),
            stale: false,
            parseErrors: 0,
            estimatedMemoryBytes: 1024,
            descriptionsTruncated: false,
            truncatedDescriptionCount: 0,
            [channelId],
            programmes.Length,
            tracks);
        return new FakeGuideIndex(snapshot);
    }

    private string WriteBackendsFile(params DispatcharrBackendConfig[] backends)
    {
        var path = Path.Combine(_tempDir, "backends.json");
        var payload = backends.Select(b => new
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
        var path = Path.Combine(Path.GetTempPath(), $"gw-dvr-tests-{Guid.NewGuid():N}");
        Directory.CreateDirectory(path);
        return path;
    }

    private sealed record ObservedUpstreamRequest(
        string Method,
        string Path,
        string? ApiKey,
        string? Authorization,
        string? SiloToken);

    private sealed class FakeDispatcharrDvrServer
    {
        private readonly object _gate = new();
        private readonly Dictionary<int, StoredRec> _recordings = new();
        private readonly Dictionary<int, (byte[] Bytes, string ContentType)> _files = new();
        private readonly Dictionary<int, (string Playlist, Dictionary<string, byte[]> Segments)> _hls = new();
        private int _nextId = 1;

        public ConcurrentQueue<ObservedUpstreamRequest> ObservedRequests { get; } = new();
        public ConcurrentQueue<(int RecordingId, string RawBody)> ObservedPatchBodies { get; } = new();
        public bool RedirectFileToHls { get; set; }
        public bool RedirectHlsToFile { get; set; }
        public string? OffOriginRedirectUrl { get; set; }
        public bool SimulateBrokenUpstreamOutOfBoundsRange { get; set; }
        public HttpStatusCode? FailListWithStatus { get; set; }
        public HttpStatusCode? FailPatchWithStatus { get; set; }
        public HttpStatusCode? FailStopWithStatus { get; set; }
        public Func<DateTimeOffset>? StoppedAtClock { get; set; }
        public TaskCompletionSource? BlockingFileStreamCancelObserver { get; set; }
        public Func<CancellationToken, Stream>? CustomFileStreamFactory { get; set; }

        public int SeedRecording(
            int channelId,
            DateTimeOffset start,
            DateTimeOffset end,
            string status = "scheduled",
            string? title = null,
            bool hasFile = false,
            bool isHls = false,
            string? stoppedAtRaw = null)
        {
            lock (_gate)
            {
                var id = _nextId++;
                _recordings[id] = new StoredRec(id, channelId, start, end, status, title, hasFile, isHls, stoppedAtRaw);
                return id;
            }
        }

        public void SetRecordingState(
            int id,
            string status,
            bool hasFile = false,
            bool isHls = false,
            string? stoppedAtRaw = null)
        {
            lock (_gate)
            {
                if (_recordings.TryGetValue(id, out var rec))
                {
                    _recordings[id] = rec with
                    {
                        Status = status,
                        HasFile = hasFile,
                        IsHls = isHls,
                        StoppedAtRaw = stoppedAtRaw,
                    };
                }
            }
        }

        public (DateTimeOffset Start, DateTimeOffset End, string Status)? TryGetStored(int id)
        {
            lock (_gate)
            {
                return _recordings.TryGetValue(id, out var rec)
                    ? (rec.Start, rec.End, rec.Status)
                    : null;
            }
        }

        public int? TryGetStoredChannel(int id)
        {
            lock (_gate)
            {
                return _recordings.TryGetValue(id, out var rec)
                    ? rec.ChannelId
                    : null;
            }
        }

        public void SetFileBytes(int id, byte[] bytes, string contentType = "video/mp4")
        {
            lock (_gate)
            {
                _files[id] = (bytes, contentType);
                if (_recordings.TryGetValue(id, out var rec))
                {
                    _recordings[id] = rec with { Status = "completed", HasFile = true, IsHls = false };
                }
            }
        }

        public void SetInProgressHls(int id, string playlist, Dictionary<string, byte[]> segments)
        {
            lock (_gate)
            {
                _hls[id] = (playlist, segments);
                if (_recordings.TryGetValue(id, out var rec))
                {
                    _recordings[id] = rec with { Status = "recording", HasFile = false, IsHls = true };
                }
            }
        }

        public async Task<HttpResponseMessage> HandleAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var apiKey = request.Headers.TryGetValues("X-API-Key", out var k) ? k.FirstOrDefault() : null;
            var auth = request.Headers.Authorization?.ToString();
            var silo = request.Headers.TryGetValues("X-Silo-Token", out var s) ? s.FirstOrDefault() : null;
            var path = request.RequestUri!.AbsolutePath;
            ObservedRequests.Enqueue(new ObservedUpstreamRequest(request.Method.Method, path, apiKey, auth, silo));

            if (!string.Equals(apiKey, BackendAdminKey, StringComparison.Ordinal))
            {
                return new HttpResponseMessage(HttpStatusCode.Forbidden);
            }

            if (path == "/api/channels/recordings/" && request.Method == HttpMethod.Get)
            {
                if (FailListWithStatus is { } failList)
                {
                    return new HttpResponseMessage(failList);
                }

                List<object> list;
                lock (_gate)
                {
                    list = _recordings.Values.Select(SerializeRecording).ToList();
                }

                return JsonResponse(HttpStatusCode.OK, list);
            }

            if (path == "/api/channels/recordings/" && request.Method == HttpMethod.Post)
            {
                var body = await request.Content!.ReadAsStringAsync(cancellationToken);
                using var doc = JsonDocument.Parse(body);
                var root = doc.RootElement;
                var channel = root.GetProperty("channel").GetInt32();
                var start = DateTimeOffset.Parse(root.GetProperty("start_time").GetString()!, CultureInfo.InvariantCulture);
                var end = DateTimeOffset.Parse(root.GetProperty("end_time").GetString()!, CultureInfo.InvariantCulture);

                string? title = null;
                if (root.TryGetProperty("custom_properties", out var cp)
                    && cp.ValueKind == JsonValueKind.Object
                    && cp.TryGetProperty("program", out var prog)
                    && prog.ValueKind == JsonValueKind.Object
                    && prog.TryGetProperty("title", out var titleEl))
                {
                    title = titleEl.GetString();
                }

                StoredRec created;
                lock (_gate)
                {
                    var id = _nextId++;
                    created = new StoredRec(id, channel, start, end, "scheduled", title, HasFile: false, IsHls: false);
                    _recordings[id] = created;
                }

                return JsonResponse(HttpStatusCode.Created, SerializeRecording(created));
            }

            // /api/channels/recordings/{id}/...
            if (path.StartsWith("/api/channels/recordings/", StringComparison.Ordinal))
            {
                var rest = path["/api/channels/recordings/".Length..];
                var parts = rest.Split('/', StringSplitOptions.RemoveEmptyEntries);
                if (parts.Length >= 1 && int.TryParse(parts[0], NumberStyles.None, CultureInfo.InvariantCulture, out var id))
                {
                    if (parts.Length == 1 && request.Method == HttpMethod.Get)
                    {
                        lock (_gate)
                        {
                            return _recordings.TryGetValue(id, out var rec)
                                ? JsonResponse(HttpStatusCode.OK, SerializeRecording(rec))
                                : new HttpResponseMessage(HttpStatusCode.NotFound);
                        }
                    }

                    if (parts.Length == 1 && request.Method == HttpMethod.Patch)
                    {
                        var body = request.Content is null
                            ? string.Empty
                            : await request.Content.ReadAsStringAsync(cancellationToken);
                        ObservedPatchBodies.Enqueue((id, body));

                        if (FailPatchWithStatus is { } failStatus)
                        {
                            return new HttpResponseMessage(failStatus);
                        }

                        using var doc = JsonDocument.Parse(body);
                        var root = doc.RootElement;
                        // Mirror Dispatcharr's RecordingSerializer.validate: missing start_time fails.
                        if (!root.TryGetProperty("start_time", out var startEl)
                            || !root.TryGetProperty("end_time", out var endEl))
                        {
                            return new HttpResponseMessage(HttpStatusCode.InternalServerError);
                        }

                        var newStart = DateTimeOffset.Parse(startEl.GetString()!, CultureInfo.InvariantCulture);
                        var newEnd = DateTimeOffset.Parse(endEl.GetString()!, CultureInfo.InvariantCulture);

                        lock (_gate)
                        {
                            if (!_recordings.TryGetValue(id, out var rec))
                            {
                                return new HttpResponseMessage(HttpStatusCode.NotFound);
                            }

                            var updated = rec with { Start = newStart, End = newEnd };
                            _recordings[id] = updated;
                            return JsonResponse(HttpStatusCode.OK, SerializeRecording(updated));
                        }
                    }

                    if (parts.Length == 1 && request.Method == HttpMethod.Delete)
                    {
                        lock (_gate)
                        {
                            return _recordings.Remove(id)
                                ? new HttpResponseMessage(HttpStatusCode.NoContent)
                                : new HttpResponseMessage(HttpStatusCode.NotFound);
                        }
                    }

                    if (parts.Length == 2 && parts[1] == "stop" && request.Method == HttpMethod.Post)
                    {
                        if (FailStopWithStatus is { } failStop)
                        {
                            return new HttpResponseMessage(failStop);
                        }

                        lock (_gate)
                        {
                            if (!_recordings.TryGetValue(id, out var rec))
                            {
                                return new HttpResponseMessage(HttpStatusCode.NotFound);
                            }

                            if (rec.Status is "completed" or "interrupted" or "failed")
                            {
                                return JsonResponse(
                                    HttpStatusCode.Conflict,
                                    new { success = false, error = $"Recording is already {rec.Status}" });
                            }

                            var stoppedAt = (StoppedAtClock?.Invoke() ?? DateTimeOffset.UtcNow).ToUniversalTime();
                            // Mirror Python's str(timezone.now()), e.g. "2026-12-26 07:00:00.123456+00:00".
                            var stoppedAtRaw = stoppedAt.ToString("yyyy-MM-dd HH:mm:ss.ffffff+00:00", CultureInfo.InvariantCulture);
                            _recordings[id] = rec with
                            {
                                Status = "stopped",
                                StoppedAtRaw = stoppedAtRaw,
                            };
                            return JsonResponse(HttpStatusCode.OK, new { success = true, status = "stopped" });
                        }
                    }

                    if (parts.Length == 2 && parts[1] == "file" && request.Method == HttpMethod.Get)
                    {
                        return HandleFile(id, request, cancellationToken);
                    }

                    if (parts.Length == 3 && parts[1] == "hls" && request.Method == HttpMethod.Get)
                    {
                        return HandleHls(id, parts[2]);
                    }
                }
            }

            return new HttpResponseMessage(HttpStatusCode.NotFound);
        }

        private HttpResponseMessage HandleFile(int id, HttpRequestMessage request, CancellationToken cancellationToken)
        {
            if (!string.IsNullOrEmpty(OffOriginRedirectUrl))
            {
                var redirect = new HttpResponseMessage(HttpStatusCode.Found);
                redirect.Headers.Location = new Uri(OffOriginRedirectUrl);
                return redirect;
            }

            if (RedirectFileToHls)
            {
                var redirect = new HttpResponseMessage(HttpStatusCode.Found);
                redirect.Headers.Location = new Uri($"{BackendBaseUrl}/api/channels/recordings/{id}/hls/index.m3u8");
                return redirect;
            }

            if (CustomFileStreamFactory is not null)
            {
                var customResp = new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StreamContent(CustomFileStreamFactory(cancellationToken)),
                };
                customResp.Content.Headers.ContentType = new MediaTypeHeaderValue("video/mp4");
                return customResp;
            }

            if (BlockingFileStreamCancelObserver is not null)
            {
                var streamResp = new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StreamContent(new BlockingStream(cancellationToken, BlockingFileStreamCancelObserver)),
                };
                streamResp.Content.Headers.ContentType = new MediaTypeHeaderValue("video/mp4");
                return streamResp;
            }

            (byte[] Bytes, string ContentType) file;
            lock (_gate)
            {
                if (!_files.TryGetValue(id, out file))
                {
                    return new HttpResponseMessage(HttpStatusCode.NotFound);
                }
            }

            if (request.Headers.TryGetValues("Range", out var ranges))
            {
                var rangeHeader = ranges.FirstOrDefault() ?? string.Empty;
                if (SimulateBrokenUpstreamOutOfBoundsRange)
                {
                    var broken = new HttpResponseMessage(HttpStatusCode.PartialContent)
                    {
                        Content = new ByteArrayContent([]),
                    };
                    broken.Content.Headers.ContentType = new MediaTypeHeaderValue(file.ContentType);
                    broken.Content.Headers.TryAddWithoutValidation("Content-Range", $"bytes 500-99/{file.Bytes.Length}");
                    return broken;
                }

                var spec = rangeHeader["bytes=".Length..].Split('-', 2);
                var start = int.Parse(spec[0], CultureInfo.InvariantCulture);
                var end = string.IsNullOrEmpty(spec[1]) ? file.Bytes.Length - 1 : int.Parse(spec[1], CultureInfo.InvariantCulture);
                var slice = file.Bytes[start..(end + 1)];
                var partial = new HttpResponseMessage(HttpStatusCode.PartialContent)
                {
                    Content = new ByteArrayContent(slice),
                };
                partial.Content.Headers.ContentType = new MediaTypeHeaderValue(file.ContentType);
                partial.Content.Headers.ContentRange = new ContentRangeHeaderValue(start, end, file.Bytes.Length);
                partial.Headers.AcceptRanges.Add("bytes");
                return partial;
            }

            var ok = new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new ByteArrayContent(file.Bytes),
            };
            ok.Content.Headers.ContentType = new MediaTypeHeaderValue(file.ContentType);
            ok.Headers.AcceptRanges.Add("bytes");
            return ok;
        }

        private HttpResponseMessage HandleHls(int id, string segPath)
        {
            if (RedirectHlsToFile && segPath.EndsWith(".m3u8", StringComparison.OrdinalIgnoreCase))
            {
                var redirect = new HttpResponseMessage(HttpStatusCode.Found);
                redirect.Headers.Location = new Uri($"{BackendBaseUrl}/api/channels/recordings/{id}/file/");
                return redirect;
            }

            (string Playlist, Dictionary<string, byte[]> Segments) entry;
            lock (_gate)
            {
                if (!_hls.TryGetValue(id, out entry))
                {
                    return new HttpResponseMessage(HttpStatusCode.NotFound);
                }
            }

            if (segPath == "index.m3u8")
            {
                return new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent(entry.Playlist, Encoding.UTF8, "application/x-mpegURL"),
                };
            }

            if (entry.Segments.TryGetValue(segPath, out var bytes))
            {
                var resp = new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new ByteArrayContent(bytes),
                };
                resp.Content.Headers.ContentType = new MediaTypeHeaderValue("video/mp2t");
                return resp;
            }

            return new HttpResponseMessage(HttpStatusCode.NotFound);
        }

        private static object SerializeRecording(StoredRec rec) => new
        {
            id = rec.Id,
            channel = rec.ChannelId,
            start_time = rec.Start.UtcDateTime.ToString("yyyy-MM-ddTHH:mm:ssZ", CultureInfo.InvariantCulture),
            end_time = rec.End.UtcDateTime.ToString("yyyy-MM-ddTHH:mm:ssZ", CultureInfo.InvariantCulture),
            task_id = $"task-{rec.Id}",
            custom_properties = new
            {
                status = rec.Status,
                stopped_at = rec.StoppedAtRaw,
                file_path = rec.HasFile ? $"/data/recordings/rec_{rec.Id}.mp4" : null,
                _hls_dir = rec.IsHls ? $"/data/recordings/hls_{rec.Id}" : null,
                file_url = rec.IsHls
                    ? $"{BackendBaseUrl}/api/channels/recordings/{rec.Id}/hls/index.m3u8"
                    : rec.HasFile
                        ? $"{BackendBaseUrl}/api/channels/recordings/{rec.Id}/file/"
                        : null,
                program = rec.Title is null ? null : new { title = rec.Title },
            },
        };

        private static HttpResponseMessage JsonResponse(HttpStatusCode status, object payload) =>
            new(status)
            {
                Content = new StringContent(JsonSerializer.Serialize(payload), Encoding.UTF8, "application/json"),
            };

        private sealed record StoredRec(
            int Id,
            int ChannelId,
            DateTimeOffset Start,
            DateTimeOffset End,
            string Status,
            string? Title,
            bool HasFile,
            bool IsHls,
            string? StoppedAtRaw = null);
    }

    private sealed class TestLocalPortStartupFilter : IStartupFilter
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

    private sealed class MutableTimeProvider(DateTimeOffset initialUtc) : TimeProvider
    {
        private DateTimeOffset _utcNow = initialUtc;
        public override DateTimeOffset GetUtcNow() => _utcNow;
        public void Advance(TimeSpan delta) => _utcNow += delta;
    }

    private sealed class FakeSiloAccountApi : ISiloAccountApi
    {
        public Task<SiloAccountResult> GetAccountAsync(string token, CancellationToken cancellationToken) =>
            Task.FromResult(token switch
            {
                AdminToken => SiloAccountResult.Valid(AdminAccount),
                AliceToken => SiloAccountResult.Valid(AliceAccount),
                BobToken => SiloAccountResult.Valid(BobAccount),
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
                $"grainwave_{user.SiloUserId}",
                $"user-api-key-{user.SiloUserId}",
                $"xc-pass-{user.SiloUserId}"));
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
        private readonly ConcurrentDictionary<string, ChannelCatalogSnapshot> _snapshots = new(StringComparer.Ordinal);
        public void SetSnapshot(ChannelCatalogSnapshot snapshot) => _snapshots[snapshot.BackendId] = snapshot;
        public ChannelCatalogSnapshot? GetSnapshot(string backendId) => _snapshots.TryGetValue(backendId, out var s) ? s : null;
        public Task<ChannelCatalogSnapshot?> GetSnapshotAsync(string backendId, CancellationToken cancellationToken = default) => Task.FromResult(GetSnapshot(backendId));
        public Task<CatalogRefreshResult> RefreshBackendAsync(string backendId, CancellationToken cancellationToken = default) => Task.FromResult(new CatalogRefreshResult(false, GetSnapshot(backendId), null));
    }

    private sealed class FakeGuideIndex(GuideBackendSnapshot snapshot) : IGuideIndex
    {
        public event EventHandler<GuideRefreshedEventArgs>? GuideRefreshed { add { } remove { } }
        public GuideBackendSnapshot? GetSnapshot(string backendId) => string.Equals(backendId, snapshot.BackendId, StringComparison.Ordinal) ? snapshot : null;
        public Task<GuideBackendSnapshot?> GetSnapshotAsync(string backendId, CancellationToken cancellationToken = default) => Task.FromResult(GetSnapshot(backendId));
        public IReadOnlyList<GuideProgramme> GetChannelProgrammes(string backendId, int channelId, DateTimeOffset start, DateTimeOffset end) =>
            GetSnapshot(backendId)?.GetChannelProgrammes(channelId, start, end) ?? [];
        public IReadOnlyDictionary<int, IReadOnlyList<GuideProgramme>> QueryWindow(string backendId, DateTimeOffset start, DateTimeOffset end, IReadOnlyList<int> channelIds) =>
            GetSnapshot(backendId)?.QueryWindow(start, end, channelIds) ?? new Dictionary<int, IReadOnlyList<GuideProgramme>>();
        public IEnumerable<ChannelGuideProgrammes> EnumerateWindow(string backendId, DateTimeOffset start, DateTimeOffset end) =>
            GetSnapshot(backendId)?.EnumerateWindow(start, end) ?? [];
        public (GuideProgramme? Current, GuideProgramme? Next) GetCurrentAndNext(string backendId, int channelId, DateTimeOffset asOf) =>
            GetSnapshot(backendId)?.GetCurrentAndNext(channelId, asOf) ?? (null, null);
    }

    private sealed class StubUpstreamHandler(Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> responder)
        : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            responder(request, cancellationToken);
    }

    private sealed class BlockingStream(CancellationToken upstreamCt, TaskCompletionSource observedCancel) : Stream
    {
        private bool _sentFirst;

        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }

        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            if (!_sentFirst)
            {
                _sentFirst = true;
                buffer.Span[0] = 0x47;
                return 1;
            }

            using var linked = CancellationTokenSource.CreateLinkedTokenSource(upstreamCt, cancellationToken);
            try
            {
                await Task.Delay(Timeout.InfiniteTimeSpan, linked.Token);
            }
            catch (OperationCanceledException)
            {
                observedCancel.TrySetResult();
            }

            return 0;
        }

        protected override void Dispose(bool disposing)
        {
            observedCancel.TrySetResult();
            base.Dispose(disposing);
        }

        public override void Flush() { }
        public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }

    private sealed class GatedFileStream(
        TaskCompletionSource started,
        Task releaseTask,
        CancellationToken upstreamCt) : Stream
    {
        private bool _sentFirst;

        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }

        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            if (!_sentFirst)
            {
                _sentFirst = true;
                started.TrySetResult();
                buffer.Span[0] = 0x47;
                return 1;
            }

            using var linked = CancellationTokenSource.CreateLinkedTokenSource(upstreamCt, cancellationToken);
            await releaseTask.WaitAsync(linked.Token);
            return 0;
        }

        public override void Flush() { }
        public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }

    private sealed class CapturingLoggerProvider : ILoggerProvider
    {
        private readonly ConcurrentQueue<string> _messages = new();
        public ILogger CreateLogger(string categoryName) => new CapturingLogger(categoryName, _messages);
        public IReadOnlyList<string> Snapshot() => _messages.ToArray();
        public void Dispose() { }

        private sealed class CapturingLogger(string category, ConcurrentQueue<string> messages) : ILogger
        {
            public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
            public bool IsEnabled(LogLevel logLevel) => true;

            public void Log<TState>(
                LogLevel logLevel,
                EventId eventId,
                TState state,
                Exception? exception,
                Func<TState, Exception?, string> formatter)
            {
                messages.Enqueue($"{logLevel}:{category}:{formatter(state, exception)}");
            }
        }
    }
}
