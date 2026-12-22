// SPDX-License-Identifier: AGPL-3.0-or-later
using System.Collections.Concurrent;
using System.Globalization;
using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using Grainwave.LiveGateway.Auth;
using Grainwave.LiveGateway.Backends;
using Grainwave.LiveGateway.Catalog;
using Grainwave.LiveGateway.Dvr;
using Grainwave.LiveGateway.Provisioning;
using Grainwave.LiveGateway.Storage;
using Grainwave.LiveGateway.Streams;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;

namespace Grainwave.LiveGateway.Tests;

public sealed class StreamGroupLimitTests : IDisposable
{
    private const int PublicPort = 18996;
    private const int AdminPort = 18997;

    private const string AdminToken = "synthetic-admin-token";
    private const string AliceToken = "synthetic-alice-token";
    private const string BobToken = "synthetic-bob-token";
    private const string CarolToken = "synthetic-carol-token";

    private const string BackendAdminKey = "synthetic-alpha-admin-key-group-tests";
    private const string BackendHost = "127.0.0.1:19191";
    private const string BackendBaseUrl = $"http://{BackendHost}";

    private static readonly SiloAccount AdminAccount = new("7", "root", "admin", null);
    private static readonly SiloAccount AliceAccount = new("42", "alice", "user", null);
    private static readonly SiloAccount BobAccount = new("43", "bob", "user", null);
    private static readonly SiloAccount CarolAccount = new("44", "carol", "user", null);

    private readonly string _tempDir = CreateTempDir();
    private readonly string _alphaKeyFile;
    private readonly string _signingKeyFile;
    private readonly string _backendsFile;

    public StreamGroupLimitTests()
    {
        _alphaKeyFile = Path.Combine(_tempDir, "alpha-admin.key");
        File.WriteAllText(_alphaKeyFile, BackendAdminKey + "\n");
        _signingKeyFile = Path.Combine(_tempDir, "stream-signing.key");
        _backendsFile = WriteBackendsFile(
            new DispatcharrBackendConfig("alpha", "Alpha", BackendBaseUrl, _alphaKeyFile, 1));
    }

    [Fact]
    public async Task ActiveStreamRegistry_TwoGroupMembersRaceForLastSlot_ExactlyOneSucceedsAcrossManyIterations()
    {
        using var registry = new ActiveStreamRegistry(maxStreams: 10, maxTranscodes: 4);
        const int iterations = 250;

        for (var i = 0; i < iterations; i++)
        {
            using var barrier = new Barrier(2);
            var aliceTask = Task.Run(() =>
            {
                barrier.SignalAndWait();
                return registry.TryRegister(
                    "42",
                    userStreamLimit: 3,
                    dispatcharrRecordingId: null,
                    transcodeKind: StreamTranscodeKind.None,
                    groupId: "grp-smith",
                    groupStreamLimit: 1);
            });
            var bobTask = Task.Run(() =>
            {
                barrier.SignalAndWait();
                return registry.TryRegister(
                    "43",
                    userStreamLimit: 3,
                    dispatcharrRecordingId: null,
                    transcodeKind: StreamTranscodeKind.None,
                    groupId: "grp-smith",
                    groupStreamLimit: 1);
            });

            var results = await Task.WhenAll(aliceTask, bobTask);
            var registered = results.Where(r => r.Status == StreamRegistrationStatus.Registered).ToList();
            var rejected = results.Where(r => r.Status == StreamRegistrationStatus.GroupLimitReached).ToList();

            Assert.Single(registered);
            Assert.Single(rejected);
            Assert.Equal(1, registry.ActiveCount);
            Assert.Equal(1, registry.ActiveCountForGroup("grp-smith"));

            await registered[0].Registration!.DisposeAsync();
            Assert.Equal(0, registry.ActiveCount);
            Assert.Equal(0, registry.ActiveCountForGroup("grp-smith"));
            Assert.Equal(0, registry.TrackedGroupCount);
        }
    }

    [Fact]
    public async Task ActiveStreamRegistry_MembershipChangeMidStream_ReleasesOriginalGroupAndLeavesNewGroupUnaffected()
    {
        using var registry = new ActiveStreamRegistry(maxStreams: 10, maxTranscodes: 4);

        var first = registry.TryRegister(
            "42",
            userStreamLimit: 3,
            dispatcharrRecordingId: null,
            transcodeKind: StreamTranscodeKind.None,
            groupId: "grp-original",
            groupStreamLimit: 2);
        Assert.Equal(StreamRegistrationStatus.Registered, first.Status);
        Assert.Equal("grp-original", first.Registration!.GroupId);
        Assert.Equal(1, registry.ActiveCountForGroup("grp-original"));
        Assert.Equal(0, registry.ActiveCountForGroup("grp-new"));

        // User moves to grp-new while the first stream is still active and starts a second stream.
        var second = registry.TryRegister(
            "42",
            userStreamLimit: 3,
            dispatcharrRecordingId: null,
            transcodeKind: StreamTranscodeKind.None,
            groupId: "grp-new",
            groupStreamLimit: 2);
        Assert.Equal(StreamRegistrationStatus.Registered, second.Status);
        Assert.Equal("grp-new", second.Registration!.GroupId);
        Assert.Equal(1, registry.ActiveCountForGroup("grp-original"));
        Assert.Equal(1, registry.ActiveCountForGroup("grp-new"));
        Assert.Equal(2, registry.TrackedGroupCount);

        // Disposing the original stream frees grp-original and removes its empty entry; grp-new stays at 1.
        await first.Registration.DisposeAsync();
        await first.Registration.DisposeAsync(); // Idempotent double-dispose never goes negative.
        Assert.Equal(0, registry.ActiveCountForGroup("grp-original"));
        Assert.Equal(1, registry.ActiveCountForGroup("grp-new"));
        Assert.Equal(1, registry.TrackedGroupCount);

        await second.Registration.DisposeAsync();
        Assert.Equal(0, registry.ActiveCountForGroup("grp-new"));
        Assert.Equal(0, registry.TrackedGroupCount);
        Assert.Equal(0, registry.ActiveCount);
    }

    [Fact]
    public async Task ActiveStreamRegistry_EnforcementOrder_UserBeatsGroup_GroupBeatsGlobal_GlobalBeatsTranscode()
    {
        // 1) User limit beats group, global, and transcode.
        using (var registry = new ActiveStreamRegistry(maxStreams: 1, maxTranscodes: 0, maxAudioTranscodes: 0))
        {
            var r1 = registry.TryRegister("42", userStreamLimit: 1, null, transcodeKind: StreamTranscodeKind.None, "grp-1", groupStreamLimit: 1);
            Assert.Equal(StreamRegistrationStatus.Registered, r1.Status);

            var r2 = registry.TryRegister("42", userStreamLimit: 1, null, transcodeKind: StreamTranscodeKind.Video, "grp-1", groupStreamLimit: 1);
            Assert.Equal(StreamRegistrationStatus.UserLimitReached, r2.Status);
            await r1.Registration!.DisposeAsync();
        }

        // 2) Group limit beats global and transcode when the user still has personal headroom.
        using (var registry = new ActiveStreamRegistry(maxStreams: 1, maxTranscodes: 0, maxAudioTranscodes: 0))
        {
            var r1 = registry.TryRegister("42", userStreamLimit: 3, null, transcodeKind: StreamTranscodeKind.None, "grp-1", groupStreamLimit: 1);
            Assert.Equal(StreamRegistrationStatus.Registered, r1.Status);

            var r2 = registry.TryRegister("43", userStreamLimit: 3, null, transcodeKind: StreamTranscodeKind.Video, "grp-1", groupStreamLimit: 1);
            Assert.Equal(StreamRegistrationStatus.GroupLimitReached, r2.Status);
            await r1.Registration!.DisposeAsync();
        }

        // 3) Global limit beats transcode when both user and group have headroom.
        using (var registry = new ActiveStreamRegistry(maxStreams: 1, maxTranscodes: 0, maxAudioTranscodes: 0))
        {
            var r1 = registry.TryRegister("42", userStreamLimit: 3, null, transcodeKind: StreamTranscodeKind.None, "grp-1", groupStreamLimit: 3);
            Assert.Equal(StreamRegistrationStatus.Registered, r1.Status);

            var r2 = registry.TryRegister("43", userStreamLimit: 3, null, transcodeKind: StreamTranscodeKind.Video, "grp-1", groupStreamLimit: 3);
            Assert.Equal(StreamRegistrationStatus.GlobalLimitReached, r2.Status);
            await r1.Registration!.DisposeAsync();
        }

        // 4) Transcode limit applies once user, group, and global all allow admission.
        using (var registry = new ActiveStreamRegistry(maxStreams: 4, maxTranscodes: 1, maxAudioTranscodes: 0))
        {
            var r1 = registry.TryRegister("42", userStreamLimit: 3, null, transcodeKind: StreamTranscodeKind.Video, "grp-1", groupStreamLimit: 3);
            Assert.Equal(StreamRegistrationStatus.Registered, r1.Status);

            var r2 = registry.TryRegister("43", userStreamLimit: 3, null, transcodeKind: StreamTranscodeKind.Video, "grp-1", groupStreamLimit: 3);
            Assert.Equal(StreamRegistrationStatus.TranscodeLimitReached, r2.Status);
            await r1.Registration!.DisposeAsync();
        }
    }

    [Fact]
    public async Task ActiveStreamRegistry_EnforcementOrder_UserBeatsGroup_GroupBeatsGlobal_GlobalBeatsAudioTranscode()
    {
        // 1) User limit beats group, global, and audio transcode.
        using (var registry = new ActiveStreamRegistry(maxStreams: 1, maxTranscodes: 0, maxAudioTranscodes: 0))
        {
            var r1 = registry.TryRegister("42", userStreamLimit: 1, null, transcodeKind: StreamTranscodeKind.None, "grp-1", groupStreamLimit: 1);
            Assert.Equal(StreamRegistrationStatus.Registered, r1.Status);

            var r2 = registry.TryRegister("42", userStreamLimit: 1, null, transcodeKind: StreamTranscodeKind.Audio, "grp-1", groupStreamLimit: 1);
            Assert.Equal(StreamRegistrationStatus.UserLimitReached, r2.Status);
            await r1.Registration!.DisposeAsync();
        }

        // 2) Group limit beats global and audio transcode when the user still has personal headroom.
        using (var registry = new ActiveStreamRegistry(maxStreams: 1, maxTranscodes: 0, maxAudioTranscodes: 0))
        {
            var r1 = registry.TryRegister("42", userStreamLimit: 3, null, transcodeKind: StreamTranscodeKind.None, "grp-1", groupStreamLimit: 1);
            Assert.Equal(StreamRegistrationStatus.Registered, r1.Status);

            var r2 = registry.TryRegister("43", userStreamLimit: 3, null, transcodeKind: StreamTranscodeKind.Audio, "grp-1", groupStreamLimit: 1);
            Assert.Equal(StreamRegistrationStatus.GroupLimitReached, r2.Status);
            await r1.Registration!.DisposeAsync();
        }

        // 3) Global limit beats audio transcode when both user and group have headroom.
        using (var registry = new ActiveStreamRegistry(maxStreams: 1, maxTranscodes: 0, maxAudioTranscodes: 0))
        {
            var r1 = registry.TryRegister("42", userStreamLimit: 3, null, transcodeKind: StreamTranscodeKind.None, "grp-1", groupStreamLimit: 3);
            Assert.Equal(StreamRegistrationStatus.Registered, r1.Status);

            var r2 = registry.TryRegister("43", userStreamLimit: 3, null, transcodeKind: StreamTranscodeKind.Audio, "grp-1", groupStreamLimit: 3);
            Assert.Equal(StreamRegistrationStatus.GlobalLimitReached, r2.Status);
            await r1.Registration!.DisposeAsync();
        }

        // 4) Audio transcode limit applies once user, group, and global all allow admission,
        //    and disposing releases the audio slot without disturbing video slots.
        using (var registry = new ActiveStreamRegistry(maxStreams: 4, maxTranscodes: 1, maxAudioTranscodes: 1))
        {
            var audio1 = registry.TryRegister("42", userStreamLimit: 3, null, transcodeKind: StreamTranscodeKind.Audio, "grp-1", groupStreamLimit: 3);
            Assert.Equal(StreamRegistrationStatus.Registered, audio1.Status);

            var video1 = registry.TryRegister("43", userStreamLimit: 3, null, transcodeKind: StreamTranscodeKind.Video, "grp-1", groupStreamLimit: 3);
            Assert.Equal(StreamRegistrationStatus.Registered, video1.Status);

            var audio2 = registry.TryRegister("44", userStreamLimit: 3, null, transcodeKind: StreamTranscodeKind.Audio, "grp-1", groupStreamLimit: 3);
            Assert.Equal(StreamRegistrationStatus.AudioTranscodeLimitReached, audio2.Status);

            await audio1.Registration!.DisposeAsync();
            var audio3 = registry.TryRegister("44", userStreamLimit: 3, null, transcodeKind: StreamTranscodeKind.Audio, "grp-1", groupStreamLimit: 3);
            Assert.Equal(StreamRegistrationStatus.Registered, audio3.Status);

            var video2 = registry.TryRegister("42", userStreamLimit: 3, null, transcodeKind: StreamTranscodeKind.Video, "grp-1", groupStreamLimit: 3);
            Assert.Equal(StreamRegistrationStatus.TranscodeLimitReached, video2.Status);

            await video1.Registration!.DisposeAsync();
            await audio3.Registration!.DisposeAsync();
        }
    }

    [Fact]
    public async Task ActiveStreamRegistry_DvrSegmentGroupCap_EnforcesOrderAndRemovesEmptyGroupEntries()
    {
        using var registry = new ActiveStreamRegistry(maxStreams: 10);
        var held = new List<StreamRegistration>();

        // Group limit = 1 -> group segment cap = max(4, 1 * 4) = 4.
        // User limits = 2 -> per-user segment cap = max(4, 2 * 4) = 8.
        for (var i = 0; i < 2; i++)
        {
            var a = registry.TryRegisterDvrSegment("42", 1, perUserSegmentLimit: 8, globalSegmentLimit: 40, groupId: "grp-seg", groupSegmentLimit: 4);
            var b = registry.TryRegisterDvrSegment("43", 2, perUserSegmentLimit: 8, globalSegmentLimit: 40, groupId: "grp-seg", groupSegmentLimit: 4);
            Assert.Equal(StreamRegistrationStatus.Registered, a.Status);
            Assert.Equal(StreamRegistrationStatus.Registered, b.Status);
            held.Add(a.Registration!);
            held.Add(b.Registration!);
        }

        Assert.Equal(4, registry.ActiveSegmentCountForGroup("grp-seg"));

        // 5th concurrent segment for group hits GroupLimitReached (even if globalSegmentLimit is also 4).
        var overGroup = registry.TryRegisterDvrSegment("43", 2, perUserSegmentLimit: 8, globalSegmentLimit: 4, groupId: "grp-seg", groupSegmentLimit: 4);
        Assert.Equal(StreamRegistrationStatus.GroupLimitReached, overGroup.Status);

        // User segment cap still beats group segment cap.
        var overUser = registry.TryRegisterDvrSegment("42", 1, perUserSegmentLimit: 2, globalSegmentLimit: 4, groupId: "grp-seg", groupSegmentLimit: 4);
        Assert.Equal(StreamRegistrationStatus.UserLimitReached, overUser.Status);

        foreach (var reg in held)
        {
            await reg.DisposeAsync();
        }

        Assert.Equal(0, registry.ActiveSegmentCountForGroup("grp-seg"));
        Assert.Equal(0, registry.TrackedSegmentGroupCount);
    }

    [Fact]
    public async Task TsRelay_GroupLimitReached_Returns429AndConcurrentMembershipRecheckPreventsOvershoot()
    {
        var catalog = CreateCatalog("alpha", 101);
        var streamStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseStream = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var upstreamCalls = 0;

        var upstream = new StubUpstreamHandler((_, ct) =>
        {
            Interlocked.Increment(ref upstreamCalls);
            streamStarted.TrySetResult();
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StreamContent(new WaitThenEndStream(releaseStream.Task, ct)),
            });
        });

        StallingStreamAccountDirectory? stallingDirectory = null;
        using var factory = CreateFactory(
            catalog: catalog,
            streamUpstream: upstream,
            maxStreams: 6,
            wrapAccountDirectory: inner => stallingDirectory = new StallingStreamAccountDirectory(inner));

        await EnableUserAsync(factory, "42", "alice", "alpha", streamLimit: 2);
        await EnableUserAsync(factory, "43", "bob", "alpha", streamLimit: 2);
        await EnableUserAsync(factory, "44", "carol", "alpha", streamLimit: 2);

        var store = factory.Services.GetRequiredService<IGatewayStore>();
        var group = await store.CreateGroupAsync(new CreateStreamGroupCommand("Smith Household", StreamLimit: 1, "root"));
        await store.SetUserGroupAsync(new SetUserGroupCommand("42", group.Id, "root"));
        await store.SetUserGroupAsync(new SetUserGroupCommand("43", group.Id, "root"));

        using var alice = CreateClientForPort(factory, PublicPort, AliceToken);
        using var bob = CreateClientForPort(factory, PublicPort, BobToken);
        using var carol = CreateClientForPort(factory, PublicPort, CarolToken);
        using var anon = CreateClientForPort(factory, PublicPort, token: null);

        var aliceUrl = await IssueStreamUrlAsync(alice, 101);
        var bobUrl = await IssueStreamUrlAsync(bob, 101);
        var carolUrl = await IssueStreamUrlAsync(carol, 101);

        // Alice takes the household's single group slot.
        using var aliceRes = await anon.GetAsync(new Uri(aliceUrl).PathAndQuery, HttpCompletionOption.ResponseHeadersRead);
        Assert.Equal(HttpStatusCode.OK, aliceRes.StatusCode);
        await streamStarted.Task.WaitAsync(TimeSpan.FromSeconds(5));

        // Bob (same group, user limit 2) gets 429 group_limit_reached.
        using (var bobRes = await anon.GetAsync(new Uri(bobUrl).PathAndQuery))
        {
            Assert.Equal(HttpStatusCode.TooManyRequests, bobRes.StatusCode);
            Assert.Equal(StreamRelayError.GroupLimitReached, await ReadReasonAsync(bobRes));
        }

        // Concurrent membership change race: Carol is initially ungrouped, stalls after first FindAsync,
        // is placed into the already-full Smith Household group, then resumes -> post-registration recheck
        // detects the membership change, re-evaluates under the group, and returns 429 group_limit_reached.
        stallingDirectory!.Arm("44");
        var carolTask = anon.GetAsync(new Uri(carolUrl).PathAndQuery, HttpCompletionOption.ResponseHeadersRead);
        await stallingDirectory.ReadObserved.Task.WaitAsync(TimeSpan.FromSeconds(5));

        await store.SetUserGroupAsync(new SetUserGroupCommand("44", group.Id, "root"));
        stallingDirectory.ReleaseStall();

        using (var carolRes = await carolTask.WaitAsync(TimeSpan.FromSeconds(5)))
        {
            Assert.Equal(HttpStatusCode.TooManyRequests, carolRes.StatusCode);
            Assert.Equal(StreamRelayError.GroupLimitReached, await ReadReasonAsync(carolRes));
        }

        Assert.Equal(1, upstreamCalls);

        // Release Alice's stream -> slot is freed and Bob can now stream.
        releaseStream.TrySetResult();
        await DrainAsync(aliceRes);

        var registry = factory.Services.GetRequiredService<ActiveStreamRegistry>();
        Assert.Equal(0, registry.ActiveCountForGroup(group.Id));

        using var bobSuccess = await anon.GetAsync(new Uri(bobUrl).PathAndQuery);
        Assert.Equal(HttpStatusCode.OK, bobSuccess.StatusCode);
    }

    [Fact]
    public async Task HlsRelay_GroupLimitReached_Returns429AndFreesSlotWhenSessionEnds()
    {
        var catalog = CreateCatalog("alpha", 101);
        var upstream = new StubUpstreamHandler((req, _) =>
        {
            var path = req.RequestUri!.AbsolutePath;
            if (path.StartsWith("/live/", StringComparison.Ordinal) && path.EndsWith("/101.m3u8", StringComparison.Ordinal))
            {
                var redirect = new HttpResponseMessage(HttpStatusCode.Found);
                redirect.Headers.Location = new Uri("/proxy/hls/up-hls-1/index.m3u8", UriKind.Relative);
                return Task.FromResult(redirect);
            }

            if (path == "/proxy/hls/up-hls-1/index.m3u8")
            {
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent("#EXTM3U\n#EXT-X-VERSION:3\n#EXTINF:2.0,\n1.ts\n", Encoding.UTF8, "application/vnd.apple.mpegurl"),
                });
            }

            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.NotFound));
        });

        using var factory = CreateFactory(catalog: catalog, streamUpstream: upstream, maxStreams: 6);
        await EnableUserAsync(factory, "42", "alice", "alpha", streamLimit: 2);
        await EnableUserAsync(factory, "43", "bob", "alpha", streamLimit: 2);

        var store = factory.Services.GetRequiredService<IGatewayStore>();
        var group = await store.CreateGroupAsync(new CreateStreamGroupCommand("HLS Group", StreamLimit: 1, "root"));
        await store.SetUserGroupAsync(new SetUserGroupCommand("42", group.Id, "root"));
        await store.SetUserGroupAsync(new SetUserGroupCommand("43", group.Id, "root"));

        using var alice = CreateClientForPort(factory, PublicPort, AliceToken);
        using var bob = CreateClientForPort(factory, PublicPort, BobToken);
        using var anon = CreateClientForPort(factory, PublicPort, token: null);

        var aliceHlsUrl = await IssueStreamUrlAsync(alice, 101, format: "hls");
        var bobHlsUrl = await IssueStreamUrlAsync(bob, 101, format: "hls");
        var alicePath = new Uri(aliceHlsUrl).AbsolutePath;
        var bobPath = new Uri(bobHlsUrl).AbsolutePath;

        using (var aliceRes = await anon.GetAsync(alicePath))
        {
            Assert.Equal(HttpStatusCode.OK, aliceRes.StatusCode);
        }

        using (var bobRes = await anon.GetAsync(bobPath))
        {
            Assert.Equal(HttpStatusCode.TooManyRequests, bobRes.StatusCode);
            Assert.Equal(StreamRelayError.GroupLimitReached, await ReadReasonAsync(bobRes));
        }

        // End Alice's HLS session -> Bob can now open HLS.
        using (var delRes = await anon.DeleteAsync(alicePath))
        {
            Assert.Equal(HttpStatusCode.NoContent, delRes.StatusCode);
        }

        using (var bobRetry = await anon.GetAsync(bobPath))
        {
            Assert.Equal(HttpStatusCode.OK, bobRetry.StatusCode);
        }
    }

    [Fact]
    public async Task DvrFileAndHls_GroupLimitReached_IdleSweepRelease_AndCountedRedirectToFile()
    {
        var clock = new MutableTimeProvider(new DateTimeOffset(2026, 12, 3, 12, 0, 0, TimeSpan.Zero));
        var backend = new FakeDvrBackend();
        var catalog = CreateCatalog("alpha", 101);

        using var factory = CreateFactory(
            clock: clock,
            catalog: catalog,
            dvrUpstream: new StubUpstreamHandler(backend.HandleAsync),
            maxStreams: 6);

        await EnableUserAsync(factory, "42", "alice", "alpha", streamLimit: 2);
        await EnableUserAsync(factory, "43", "bob", "alpha", streamLimit: 2);

        var store = factory.Services.GetRequiredService<IGatewayStore>();
        var group = await store.CreateGroupAsync(new CreateStreamGroupCommand("DVR Household", StreamLimit: 1, "root"));
        await store.SetUserGroupAsync(new SetUserGroupCommand("42", group.Id, "root"));
        await store.SetUserGroupAsync(new SetUserGroupCommand("43", group.Id, "root"));

        using var alice = CreateClientForPort(factory, PublicPort, AliceToken);
        using var bob = CreateClientForPort(factory, PublicPort, BobToken);
        using var anon = CreateClientForPort(factory, PublicPort, token: null);

        var aliceRecId = await CreateRecordingAsync(alice, 101, clock.GetUtcNow().AddHours(1), clock.GetUtcNow().AddHours(2));
        var bobRecId = await CreateRecordingAsync(bob, 101, clock.GetUtcNow().AddHours(1), clock.GetUtcNow().AddHours(2));

        // --- 1) DVR File group limit enforcement ---
        var fileStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseFile = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        backend.SetFileBytes(1, Encoding.ASCII.GetBytes("ALICE-FILE"));
        backend.SetFileBytes(2, Encoding.ASCII.GetBytes("BOB-FILE"));
        backend.GatedFileIds[1] = (fileStarted, releaseFile.Task);

        var aliceFilePlay = await PlayRecordingAsync(alice, aliceRecId);
        var bobFilePlay = await PlayRecordingAsync(bob, bobRecId);

        using (var aliceFileRes = await anon.GetAsync($"/livetv/rec/{aliceFilePlay.Token}", HttpCompletionOption.ResponseHeadersRead))
        {
            Assert.Equal(HttpStatusCode.OK, aliceFileRes.StatusCode);
            await fileStarted.Task.WaitAsync(TimeSpan.FromSeconds(5));

            using (var bobFileRes = await anon.GetAsync($"/livetv/rec/{bobFilePlay.Token}"))
            {
                Assert.Equal(HttpStatusCode.TooManyRequests, bobFileRes.StatusCode);
                Assert.Equal(StreamRelayError.GroupLimitReached, await ReadReasonAsync(bobFileRes));
            }

            releaseFile.TrySetResult();
            await DrainAsync(aliceFileRes);
        }

        backend.GatedFileIds.Clear();
        var registry = factory.Services.GetRequiredService<ActiveStreamRegistry>();
        var recordingRelay = factory.Services.GetRequiredService<RecordingRelay>();
        Assert.Equal(0, registry.ActiveCountForGroup(group.Id));

        // --- 2) DVR HLS session counts against user and group limits, stays alive on segment fetch, and frees on idle sweep ---
        backend.SetInProgressHls(
            1,
            """
            #EXTM3U
            #EXT-X-VERSION:3
            #EXTINF:4.0,
            seg_00001.ts
            """,
            new Dictionary<string, byte[]> { ["seg_00001.ts"] = Encoding.ASCII.GetBytes("SEG-1") });
        backend.SetInProgressHls(
            2,
            """
            #EXTM3U
            #EXT-X-VERSION:3
            #EXTINF:4.0,
            seg_00001.ts
            """,
            new Dictionary<string, byte[]> { ["seg_00001.ts"] = Encoding.ASCII.GetBytes("SEG-2") });

        var aliceHlsPlay = await PlayRecordingAsync(alice, aliceRecId);
        var bobHlsPlay = await PlayRecordingAsync(bob, bobRecId);

        // First playlist request opens the DVR HLS session and consumes 1 slot for Alice + group.
        using (var m3u8 = await anon.GetAsync($"/livetv/rec/{aliceHlsPlay.Token}/index.m3u8"))
        {
            Assert.Equal(HttpStatusCode.OK, m3u8.StatusCode);
        }

        Assert.Equal(1, registry.ActiveCount);
        Assert.Equal(1, registry.ActiveCountForUser("42"));
        Assert.Equal(1, registry.ActiveCountForGroup(group.Id));
        Assert.Equal(1, recordingRelay.HlsSessionCount);

        // Re-polling the same DVR HLS playlist reuses the existing session (still 1 slot).
        using (var m3u8Again = await anon.GetAsync($"/livetv/rec/{aliceHlsPlay.Token}/index.m3u8"))
        {
            Assert.Equal(HttpStatusCode.OK, m3u8Again.StatusCode);
        }

        Assert.Equal(1, registry.ActiveCount);
        Assert.Equal(1, registry.ActiveCountForGroup(group.Id));

        // Bob (same group) is blocked with 429 group_limit_reached on DVR HLS.
        using (var bobHlsBlocked = await anon.GetAsync($"/livetv/rec/{bobHlsPlay.Token}/index.m3u8"))
        {
            Assert.Equal(HttpStatusCode.TooManyRequests, bobHlsBlocked.StatusCode);
            Assert.Equal(StreamRelayError.GroupLimitReached, await ReadReasonAsync(bobHlsBlocked));
        }

        // Segment fetch refreshes session activity so a sweep after 30s + 30s does not expire it prematurely.
        clock.Advance(TimeSpan.FromSeconds(30));
        recordingRelay.Sweep();
        Assert.Equal(1, registry.ActiveCountForGroup(group.Id));

        using (var seg = await anon.GetAsync($"/livetv/rec/{aliceHlsPlay.Token}/seg/seg_00001.ts"))
        {
            Assert.Equal(HttpStatusCode.OK, seg.StatusCode);
        }

        clock.Advance(TimeSpan.FromSeconds(30));
        recordingRelay.Sweep();
        Assert.Equal(1, registry.ActiveCountForGroup(group.Id));

        // Advancing past HlsIdleSeconds with no activity frees the slot on sweep.
        clock.Advance(TimeSpan.FromSeconds(RecordingRelay.HlsIdleSeconds + 1));
        recordingRelay.Sweep();
        Assert.Equal(0, registry.ActiveCount);
        Assert.Equal(0, registry.ActiveCountForUser("42"));
        Assert.Equal(0, registry.ActiveCountForGroup(group.Id));
        Assert.Equal(0, recordingRelay.HlsSessionCount);

        // --- 3) DVR HLS -> /file/ 302 redirect is counted and released immediately when the file transfer finishes ---
        backend.RedirectHlsToFileIds.Add(1);
        backend.SetFileBytes(1, Encoding.ASCII.GetBytes("REDIRECTED-FILE-BODY"));

        // Mint fresh tokens (previous ones still valid or re-issue after clock advance).
        var aliceFresh = await PlayRecordingAsync(alice, aliceRecId);
        var bobFresh = await PlayRecordingAsync(bob, bobRecId);

        // Hold Bob's DVR HLS session so group slot is full.
        using (var bobHls = await anon.GetAsync($"/livetv/rec/{bobFresh.Token}/index.m3u8"))
        {
            Assert.Equal(HttpStatusCode.OK, bobHls.StatusCode);
        }

        // Alice hitting /rec/{token}/index.m3u8 (which would 302 to /file/) gets 429 group_limit_reached, never uncounted file bytes.
        using (var aliceRedirectBlocked = await anon.GetAsync($"/livetv/rec/{aliceFresh.Token}/index.m3u8"))
        {
            Assert.Equal(HttpStatusCode.TooManyRequests, aliceRedirectBlocked.StatusCode);
            Assert.Equal(StreamRelayError.GroupLimitReached, await ReadReasonAsync(aliceRedirectBlocked));
        }

        // Idle-sweep Bob's HLS session -> Alice's /hls -> /file/ redirect succeeds and immediately frees the slot on completion.
        clock.Advance(TimeSpan.FromSeconds(RecordingRelay.HlsIdleSeconds + 1));
        recordingRelay.Sweep();
        Assert.Equal(0, registry.ActiveCountForGroup(group.Id));

        using (var aliceRedirectOk = await anon.GetAsync($"/livetv/rec/{aliceFresh.Token}/index.m3u8"))
        {
            Assert.Equal(HttpStatusCode.OK, aliceRedirectOk.StatusCode);
            Assert.Null(aliceRedirectOk.Headers.Location);
            Assert.Equal("REDIRECTED-FILE-BODY", await aliceRedirectOk.Content.ReadAsStringAsync());
        }

        Assert.Equal(0, registry.ActiveCount);
        Assert.Equal(0, registry.ActiveCountForGroup(group.Id));
        Assert.Equal(0, recordingRelay.HlsSessionCount);

        // --- 4) DVR HLS also respects the user's own stream limit ---
        var aliceRec2Id = await CreateRecordingAsync(alice, 101, clock.GetUtcNow().AddHours(3), clock.GetUtcNow().AddHours(4));
        backend.RedirectHlsToFileIds.Clear();
        backend.SetInProgressHls(1, "#EXTM3U\n#EXTINF:4.0,\nseg_00001.ts\n", new Dictionary<string, byte[]>());
        backend.SetInProgressHls(3, "#EXTM3U\n#EXTINF:4.0,\nseg_00001.ts\n", new Dictionary<string, byte[]>());

        // Set Alice to user limit 1, ungrouped.
        await store.SetUserGroupAsync(new SetUserGroupCommand("42", null, "root"));
        await EnableUserAsync(factory, "42", "alice", "alpha", streamLimit: 1);

        var alicePlayA = await PlayRecordingAsync(alice, aliceRecId);
        var alicePlayB = await PlayRecordingAsync(alice, aliceRec2Id);

        using (var firstHls = await anon.GetAsync($"/livetv/rec/{alicePlayA.Token}/index.m3u8"))
        {
            Assert.Equal(HttpStatusCode.OK, firstHls.StatusCode);
        }

        using (var secondHls = await anon.GetAsync($"/livetv/rec/{alicePlayB.Token}/index.m3u8"))
        {
            Assert.Equal(HttpStatusCode.TooManyRequests, secondHls.StatusCode);
            Assert.Equal(StreamRelayError.UserLimitReached, await ReadReasonAsync(secondHls));
        }

        clock.Advance(TimeSpan.FromSeconds(RecordingRelay.HlsIdleSeconds + 1));
        recordingRelay.Sweep();
        Assert.Equal(0, registry.ActiveCountForUser("42"));
    }

    [Fact]
    public async Task DvrSegmentEndpoint_EnforcesGroupSegmentCapOfMax4OrGroupLimitTimes4()
    {
        var clock = new MutableTimeProvider(new DateTimeOffset(2026, 12, 3, 12, 0, 0, TimeSpan.Zero));
        var backend = new FakeDvrBackend();
        var catalog = CreateCatalog("alpha", 101);

        var releaseSegments = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var startedCount = 0;
        var allFourStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        backend.GatedSegmentStreamFactory = ct =>
        {
            var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            _ = started.Task.ContinueWith(_ =>
            {
                if (Interlocked.Increment(ref startedCount) == 4)
                {
                    allFourStarted.TrySetResult();
                }
            }, TaskScheduler.Default);
            return new GatedStream(started, releaseSegments.Task, ct);
        };

        using var factory = CreateFactory(
            clock: clock,
            catalog: catalog,
            dvrUpstream: new StubUpstreamHandler(backend.HandleAsync),
            maxStreams: 10);

        // User limits = 2 (per-user segment cap = 8), group limit = 1 (group segment cap = max(4, 1*4) = 4).
        await EnableUserAsync(factory, "42", "alice", "alpha", streamLimit: 2);
        await EnableUserAsync(factory, "43", "bob", "alpha", streamLimit: 2);

        var store = factory.Services.GetRequiredService<IGatewayStore>();
        var group = await store.CreateGroupAsync(new CreateStreamGroupCommand("Seg Group", StreamLimit: 1, "root"));
        await store.SetUserGroupAsync(new SetUserGroupCommand("42", group.Id, "root"));
        await store.SetUserGroupAsync(new SetUserGroupCommand("43", group.Id, "root"));

        using var alice = CreateClientForPort(factory, PublicPort, AliceToken);
        using var bob = CreateClientForPort(factory, PublicPort, BobToken);
        using var anon = CreateClientForPort(factory, PublicPort, token: null);

        var aliceRecId = await CreateRecordingAsync(alice, 101, clock.GetUtcNow().AddHours(1), clock.GetUtcNow().AddHours(2));
        var bobRecId = await CreateRecordingAsync(bob, 101, clock.GetUtcNow().AddHours(1), clock.GetUtcNow().AddHours(2));
        backend.SetInProgressHls(1, "#EXTM3U\n#EXTINF:4.0,\nseg_1.ts\n", new Dictionary<string, byte[]>());
        backend.SetInProgressHls(2, "#EXTM3U\n#EXTINF:4.0,\nseg_1.ts\n", new Dictionary<string, byte[]>());

        var alicePlay = await PlayRecordingAsync(alice, aliceRecId);
        var bobPlay = await PlayRecordingAsync(bob, bobRecId);

        var registry = factory.Services.GetRequiredService<ActiveStreamRegistry>();
        var recordingRelay = factory.Services.GetRequiredService<RecordingRelay>();

        // Open 4 concurrent segment transfers on Alice's recording token -> lazily acquires
        // 1 counted DVR HLS session (filling the group's 1 stream slot) and reaches the
        // group segment cap of 4 (while Alice's personal segment cap is 8).
        var openResponses = new List<HttpResponseMessage>();
        try
        {
            openResponses.Add(await anon.GetAsync($"/livetv/rec/{alicePlay.Token}/seg/seg_1.ts", HttpCompletionOption.ResponseHeadersRead));
            openResponses.Add(await anon.GetAsync($"/livetv/rec/{alicePlay.Token}/seg/seg_2.ts", HttpCompletionOption.ResponseHeadersRead));
            openResponses.Add(await anon.GetAsync($"/livetv/rec/{alicePlay.Token}/seg/seg_3.ts", HttpCompletionOption.ResponseHeadersRead));
            openResponses.Add(await anon.GetAsync($"/livetv/rec/{alicePlay.Token}/seg/seg_4.ts", HttpCompletionOption.ResponseHeadersRead));

            Assert.All(openResponses, res => Assert.Equal(HttpStatusCode.OK, res.StatusCode));
            await allFourStarted.Task.WaitAsync(TimeSpan.FromSeconds(5));

            Assert.Equal(1, registry.ActiveCountForGroup(group.Id));
            Assert.Equal(1, recordingRelay.HlsSessionCount);

            // Bob (same group, limit 1) fetching /seg/ directly without an active session -> 429 group_limit_reached.
            using (var bobDirect = await anon.GetAsync($"/livetv/rec/{bobPlay.Token}/seg/seg_1.ts"))
            {
                Assert.Equal(HttpStatusCode.TooManyRequests, bobDirect.StatusCode);
                Assert.Equal(StreamRelayError.GroupLimitReached, await ReadReasonAsync(bobDirect));
            }

            // 5th concurrent segment for Alice on her active session -> 429 group_limit_reached (group cap 4 < user cap 8).
            using (var fifth = await anon.GetAsync($"/livetv/rec/{alicePlay.Token}/seg/seg_5.ts"))
            {
                Assert.Equal(HttpStatusCode.TooManyRequests, fifth.StatusCode);
                Assert.Equal(StreamRelayError.GroupLimitReached, await ReadReasonAsync(fifth));
            }
        }
        finally
        {
            releaseSegments.TrySetResult();
            foreach (var res in openResponses)
            {
                await DrainAsync(res);
                res.Dispose();
            }
        }

        Assert.Equal(0, registry.ActiveSegmentCountForGroup(group.Id));
        Assert.Equal(0, registry.TrackedSegmentGroupCount);

        clock.Advance(TimeSpan.FromSeconds(RecordingRelay.HlsIdleSeconds + 1));
        recordingRelay.Sweep();
        Assert.Equal(0, registry.ActiveCount);
        Assert.Equal(0, recordingRelay.HlsSessionCount);
    }

    [Fact]
    public async Task Me_ReturnsMinOfUserAndGroupLimitAndFixedGroupStreamLimit()
    {
        using var factory = CreateFactory();
        await EnableUserAsync(factory, "42", "alice", "alpha", streamLimit: 4);
        await EnableUserAsync(factory, "43", "bob", "alpha", streamLimit: 2);
        await EnableUserAsync(factory, "44", "carol", "alpha", streamLimit: 3);

        var store = factory.Services.GetRequiredService<IGatewayStore>();
        var smallGroup = await store.CreateGroupAsync(new CreateStreamGroupCommand("Small Group", StreamLimit: 2, "root"));
        var largeGroup = await store.CreateGroupAsync(new CreateStreamGroupCommand("Large Group", StreamLimit: 5, "root"));

        await store.SetUserGroupAsync(new SetUserGroupCommand("42", smallGroup.Id, "root"));
        await store.SetUserGroupAsync(new SetUserGroupCommand("43", largeGroup.Id, "root"));

        using var alice = CreateClientForPort(factory, PublicPort, AliceToken);
        using var bob = CreateClientForPort(factory, PublicPort, BobToken);
        using var carol = CreateClientForPort(factory, PublicPort, CarolToken);

        // Alice: user=4, group=2 -> streamLimit=2, groupStreamLimit=2.
        using (var res = await alice.GetAsync("/livetv/api/v1/me"))
        {
            Assert.Equal(HttpStatusCode.OK, res.StatusCode);
            using var doc = JsonDocument.Parse(await res.Content.ReadAsStringAsync());
            var root = doc.RootElement;
            Assert.True(root.GetProperty("enabled").GetBoolean());
            Assert.Equal("alpha", root.GetProperty("backendId").GetString());
            Assert.Equal(2, root.GetProperty("streamLimit").GetInt32());
            Assert.Equal(2, root.GetProperty("groupStreamLimit").GetInt32());
            Assert.Equal(JsonValueKind.Array, root.GetProperty("features").ValueKind);
        }

        // Bob: user=2, group=5 -> streamLimit=2, groupStreamLimit=5.
        using (var res = await bob.GetAsync("/livetv/api/v1/me"))
        {
            Assert.Equal(HttpStatusCode.OK, res.StatusCode);
            using var doc = JsonDocument.Parse(await res.Content.ReadAsStringAsync());
            var root = doc.RootElement;
            Assert.Equal(2, root.GetProperty("streamLimit").GetInt32());
            Assert.Equal(5, root.GetProperty("groupStreamLimit").GetInt32());
        }

        // Carol: ungrouped, user=3 -> streamLimit=3, groupStreamLimit=null.
        using (var res = await carol.GetAsync("/livetv/api/v1/me"))
        {
            Assert.Equal(HttpStatusCode.OK, res.StatusCode);
            using var doc = JsonDocument.Parse(await res.Content.ReadAsStringAsync());
            var root = doc.RootElement;
            Assert.Equal(3, root.GetProperty("streamLimit").GetInt32());
            Assert.Equal(JsonValueKind.Null, root.GetProperty("groupStreamLimit").ValueKind);
        }
    }

    [Fact]
    public async Task HlsRelay_RecheckThrowsDuringSessionCreation_DisposesRegistrationWithoutLeakingSlot()
    {
        var catalog = CreateCatalog("alpha", 101);
        var upstream = new StubUpstreamHandler((req, _) =>
        {
            var path = req.RequestUri!.AbsolutePath;
            if (path.StartsWith("/live/", StringComparison.Ordinal) && path.EndsWith("/101.m3u8", StringComparison.Ordinal))
            {
                var redirect = new HttpResponseMessage(HttpStatusCode.Found);
                redirect.Headers.Location = new Uri("/proxy/hls/up-hls-throw/index.m3u8", UriKind.Relative);
                return Task.FromResult(redirect);
            }

            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent("#EXTM3U\n#EXTINF:2.0,\n1.ts\n", Encoding.UTF8, "application/vnd.apple.mpegurl"),
            });
        });

        FaultingStreamAccountDirectory? faultingDirectory = null;
        using var factory = CreateFactory(
            catalog: catalog,
            streamUpstream: upstream,
            maxStreams: 4,
            wrapAccountDirectory: inner => faultingDirectory = new FaultingStreamAccountDirectory(inner));

        await EnableUserAsync(factory, "42", "alice", "alpha", streamLimit: 1);
        var store = factory.Services.GetRequiredService<IGatewayStore>();
        var group = await store.CreateGroupAsync(new CreateStreamGroupCommand("HLS Fault Group", StreamLimit: 1, "root"));
        await store.SetUserGroupAsync(new SetUserGroupCommand("42", group.Id, "root"));

        using var alice = CreateClientForPort(factory, PublicPort, AliceToken);
        using var anon = CreateClientForPort(factory, PublicPort, token: null);

        var hlsUrl = await IssueStreamUrlAsync(alice, 101, format: "hls");
        var hlsPath = new Uri(hlsUrl).AbsolutePath;

        // Call #1 is GatewayEndpoints.RelayHlsPlaylistAsync; call #2 is the post-registration recheck inside HlsRelay.
        faultingDirectory!.ArmThrowOnCall("42", throwOnCallNumber: 2, () => new InvalidOperationException("Simulated SQLite failure"));
        using (var failedRes = await anon.GetAsync(hlsPath))
        {
            Assert.Equal(HttpStatusCode.InternalServerError, failedRes.StatusCode);
        }

        var registry = factory.Services.GetRequiredService<ActiveStreamRegistry>();
        Assert.Equal(0, registry.ActiveCount);
        Assert.Equal(0, registry.ActiveCountForUser("42"));
        Assert.Equal(0, registry.ActiveCountForGroup(group.Id));
        Assert.Equal(0, registry.TrackedGroupCount);

        // A subsequent request succeeds once the transient store failure clears.
        using var okRes = await anon.GetAsync(hlsPath);
        Assert.Equal(HttpStatusCode.OK, okRes.StatusCode);
    }

    [Fact]
    public async Task DvrEndpoints_RecheckThrowsDuringStreamAndSegmentAcquire_DisposesRegistrationWithoutLeakingSlot()
    {
        var clock = new MutableTimeProvider(new DateTimeOffset(2026, 12, 3, 12, 0, 0, TimeSpan.Zero));
        var backend = new FakeDvrBackend();
        var catalog = CreateCatalog("alpha", 101);

        FaultingStreamAccountDirectory? faultingDirectory = null;
        using var factory = CreateFactory(
            clock: clock,
            catalog: catalog,
            dvrUpstream: new StubUpstreamHandler(backend.HandleAsync),
            maxStreams: 4,
            wrapAccountDirectory: inner => faultingDirectory = new FaultingStreamAccountDirectory(inner));

        await EnableUserAsync(factory, "42", "alice", "alpha", streamLimit: 1);
        var store = factory.Services.GetRequiredService<IGatewayStore>();
        var group = await store.CreateGroupAsync(new CreateStreamGroupCommand("DVR Fault Group", StreamLimit: 1, "root"));
        await store.SetUserGroupAsync(new SetUserGroupCommand("42", group.Id, "root"));

        using var alice = CreateClientForPort(factory, PublicPort, AliceToken);
        using var anon = CreateClientForPort(factory, PublicPort, token: null);

        var recId = await CreateRecordingAsync(alice, 101, clock.GetUtcNow().AddHours(1), clock.GetUtcNow().AddHours(2));
        backend.SetInProgressHls(
            1,
            "#EXTM3U\n#EXT-X-VERSION:3\n#EXTINF:4.0,\nseg_00001.ts\n",
            new Dictionary<string, byte[]> { ["seg_00001.ts"] = Encoding.ASCII.GetBytes("SEG-1") });

        var play = await PlayRecordingAsync(alice, recId);
        var registry = factory.Services.GetRequiredService<ActiveStreamRegistry>();
        var recordingRelay = factory.Services.GetRequiredService<RecordingRelay>();

        // 1) Failure during TryAcquireRecordingStreamAsync post-registration recheck (call #2) must not leak a stream slot.
        faultingDirectory!.ArmThrowOnCall("42", throwOnCallNumber: 2, () => new InvalidOperationException("Simulated stream recheck failure"));
        using (var failedStreamRes = await anon.GetAsync($"/livetv/rec/{play.Token}/index.m3u8"))
        {
            Assert.Equal(HttpStatusCode.InternalServerError, failedStreamRes.StatusCode);
        }

        Assert.Equal(0, registry.ActiveCount);
        Assert.Equal(0, registry.ActiveCountForUser("42"));
        Assert.Equal(0, registry.ActiveCountForGroup(group.Id));
        Assert.Equal(0, registry.TrackedGroupCount);

        // Open the DVR HLS session cleanly so segment fetch exercises TryAcquireRecordingSegmentAsync directly.
        using (var m3u8 = await anon.GetAsync($"/livetv/rec/{play.Token}/index.m3u8"))
        {
            Assert.Equal(HttpStatusCode.OK, m3u8.StatusCode);
        }

        Assert.Equal(1, registry.ActiveCountForGroup(group.Id));

        // 2) Failure during TryAcquireRecordingSegmentAsync post-registration recheck (call #2) must not leak a segment slot.
        faultingDirectory.ArmThrowOnCall("42", throwOnCallNumber: 2, () => new InvalidOperationException("Simulated segment recheck failure"));
        using (var failedSegRes = await anon.GetAsync($"/livetv/rec/{play.Token}/seg/seg_00001.ts"))
        {
            Assert.Equal(HttpStatusCode.InternalServerError, failedSegRes.StatusCode);
        }

        Assert.Equal(0, registry.ActiveSegmentCountForGroup(group.Id));
        Assert.Equal(0, registry.TrackedSegmentGroupCount);

        // Clean up the HLS session.
        clock.Advance(TimeSpan.FromSeconds(RecordingRelay.HlsIdleSeconds + 1));
        recordingRelay.Sweep();
        Assert.Equal(0, registry.ActiveCount);
    }

    [Fact]
    public async Task RecordingRelay_CancelUserDuringPlaylistSessionCreation_DoesNotThrowObjectDisposedOrLeak()
    {
        var clock = new MutableTimeProvider(new DateTimeOffset(2026, 12, 3, 12, 0, 0, TimeSpan.Zero));
        var backendConfig = new DispatcharrBackendConfig("alpha", "Alpha", BackendBaseUrl, _alphaKeyFile, 1);
        var backendRegistry = new FileBackendRegistry([backendConfig]);
        using var registry = new ActiveStreamRegistry(maxStreams: 4);

        var httpHandler = new StubUpstreamHandler((req, ct) =>
        {
            ct.ThrowIfCancellationRequested();
            if (req.RequestUri!.AbsolutePath.EndsWith("/file/", StringComparison.Ordinal))
            {
                var redirect = new HttpResponseMessage(HttpStatusCode.Found);
                redirect.Headers.Location = new Uri($"{BackendBaseUrl}/api/channels/recordings/1/hls/index.m3u8");
                return Task.FromResult(redirect);
            }

            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent("#EXTM3U\n#EXT-X-VERSION:3\n#EXTINF:4.0,\nseg_00001.ts\n", Encoding.UTF8, "application/x-mpegURL"),
            });
        });

        using var relay = new RecordingRelay(
            new StubHttpClientFactory(httpHandler),
            backendRegistry,
            Options.Create(new DvrOptions()),
            NullLogger<RecordingRelay>.Instance,
            clock);

        var token = new RecordingToken("42", "alpha", 1, 0, clock.GetUtcNow().AddMinutes(5).ToUnixTimeSeconds());

        // 1) RelayPlaylistAsync when CancelUser fires right after TryRegister returns:
        // must never throw ObjectDisposedException, never leave a dead entry in _hlsSessions, and never leak a slot.
        var context = new DefaultHttpContext();
        context.Response.Body = new MemoryStream();

        await relay.RelayPlaylistAsync(
            context,
            token,
            "raw-token-cancel-race",
            _ =>
            {
                var regResult = registry.TryRegister("42", userStreamLimit: 2, dispatcharrRecordingId: 1);
                Assert.Equal(StreamRegistrationStatus.Registered, regResult.Status);
                registry.CancelUser("42");
                return Task.FromResult<(StreamRegistration?, IResult?)>((regResult.Registration, null));
            },
            CancellationToken.None);

        Assert.NotEqual(StatusCodes.Status500InternalServerError, context.Response.StatusCode);
        Assert.Equal(0, registry.ActiveCount);
        Assert.Equal(0, relay.HlsSessionCount);

        // 2) Concurrent CancelUser race during TryAdoptHlsSessionAsync (/file -> /hls promotion):
        // must never leave a dead session entry or leak a registration slot.
        for (var i = 0; i < 60; i++)
        {
            var regResult = registry.TryRegister("42", userStreamLimit: 2, dispatcharrRecordingId: 1);
            Assert.Equal(StreamRegistrationStatus.Registered, regResult.Status);
            var reg = regResult.Registration!;

            var rawToken = $"raw-adopt-{i}";
            var writeCompleted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var fileContext = new DefaultHttpContext();
            fileContext.Response.Body = new SignalingMemoryStream(writeCompleted);

            var cancelTask = Task.Run(async () =>
            {
                await writeCompleted.Task;
                registry.CancelUser("42");
            });

            var promoted = false;
            try
            {
                promoted = await relay.RelayFileAsync(fileContext, token, rawToken, reg, reg.CancellationToken);
            }
            catch (OperationCanceledException)
            {
            }
            finally
            {
                if (!promoted)
                {
                    await reg.DisposeAsync();
                }
            }

            await cancelTask;
            Assert.Equal(0, registry.ActiveCount);
            Assert.Equal(0, relay.HlsSessionCount);
        }
    }

    [Fact]
    public async Task RecordingRelay_ConcurrentPlaylistOnNewSession_RequestAFailsAfterRequestBSucceeds_KeepsSessionAndSlot()
    {
        var clock = new MutableTimeProvider(new DateTimeOffset(2026, 12, 3, 12, 0, 0, TimeSpan.Zero));
        var backend = new FakeDvrBackend();
        var catalog = CreateCatalog("alpha", 101);

        var requestAEnteredUpstream = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseRequestA = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var playlistCalls = 0;

        backend.CustomPlaylistHandler = async (_, ct) =>
        {
            var call = Interlocked.Increment(ref playlistCalls);
            if (call == 1)
            {
                requestAEnteredUpstream.TrySetResult();
                await releaseRequestA.Task.WaitAsync(ct);
                return new HttpResponseMessage(HttpStatusCode.BadGateway);
            }

            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent("#EXTM3U\n#EXT-X-VERSION:3\n#EXTINF:4.0,\nseg_00001.ts\n", Encoding.UTF8, "application/x-mpegURL"),
            };
        };

        using var factory = CreateFactory(
            clock: clock,
            catalog: catalog,
            dvrUpstream: new StubUpstreamHandler(backend.HandleAsync),
            maxStreams: 6);

        await EnableUserAsync(factory, "42", "alice", "alpha", streamLimit: 2);
        await EnableUserAsync(factory, "43", "bob", "alpha", streamLimit: 2);

        var store = factory.Services.GetRequiredService<IGatewayStore>();
        var group = await store.CreateGroupAsync(new CreateStreamGroupCommand("Concurrent HLS Group", StreamLimit: 1, "root"));
        await store.SetUserGroupAsync(new SetUserGroupCommand("42", group.Id, "root"));
        await store.SetUserGroupAsync(new SetUserGroupCommand("43", group.Id, "root"));

        using var alice = CreateClientForPort(factory, PublicPort, AliceToken);
        using var bob = CreateClientForPort(factory, PublicPort, BobToken);
        using var anon = CreateClientForPort(factory, PublicPort, token: null);

        var aliceRecId = await CreateRecordingAsync(alice, 101, clock.GetUtcNow().AddHours(1), clock.GetUtcNow().AddHours(2));
        var bobRecId = await CreateRecordingAsync(bob, 101, clock.GetUtcNow().AddHours(1), clock.GetUtcNow().AddHours(2));
        backend.SetInProgressHls(1, "#EXTM3U\n#EXTINF:4.0,\nseg_00001.ts\n", new Dictionary<string, byte[]>());
        backend.SetInProgressHls(2, "#EXTM3U\n#EXTINF:4.0,\nseg_00001.ts\n", new Dictionary<string, byte[]>());

        var alicePlay = await PlayRecordingAsync(alice, aliceRecId);
        var bobPlay = await PlayRecordingAsync(bob, bobRecId);

        // Request A creates and publishes the brand-new session, then stalls upstream.
        var requestATask = anon.GetAsync($"/livetv/rec/{alicePlay.Token}/index.m3u8");
        await requestAEnteredUpstream.Task.WaitAsync(TimeSpan.FromSeconds(5));

        // Request B joins the same session and serves 200 OK.
        using (var responseB = await anon.GetAsync($"/livetv/rec/{alicePlay.Token}/index.m3u8"))
        {
            Assert.Equal(HttpStatusCode.OK, responseB.StatusCode);
        }

        // Request A now fails (502); because B already served the session, A must NOT roll it back.
        releaseRequestA.TrySetResult();
        using (var responseA = await requestATask.WaitAsync(TimeSpan.FromSeconds(5)))
        {
            Assert.Equal(HttpStatusCode.BadGateway, responseA.StatusCode);
        }

        var registry = factory.Services.GetRequiredService<ActiveStreamRegistry>();
        var recordingRelay = factory.Services.GetRequiredService<RecordingRelay>();
        Assert.Equal(1, recordingRelay.HlsSessionCount);
        Assert.Equal(1, registry.ActiveCount);
        Assert.Equal(1, registry.ActiveCountForUser("42"));
        Assert.Equal(1, registry.ActiveCountForGroup(group.Id));

        // Group slot is still held for Alice's live playback, so Bob is blocked with 429 group_limit_reached.
        using (var bobBlocked = await anon.GetAsync($"/livetv/rec/{bobPlay.Token}/index.m3u8"))
        {
            Assert.Equal(HttpStatusCode.TooManyRequests, bobBlocked.StatusCode);
            Assert.Equal(StreamRelayError.GroupLimitReached, await ReadReasonAsync(bobBlocked));
        }

        // Idle sweep cleanly frees the slot.
        clock.Advance(TimeSpan.FromSeconds(RecordingRelay.HlsIdleSeconds + 1));
        recordingRelay.Sweep();
        Assert.Equal(0, registry.ActiveCount);
        Assert.Equal(0, recordingRelay.HlsSessionCount);
    }

    [Fact]
    public async Task RecordingRelay_ConcurrentHlsToFileRedirect_LoserExitsHlsSessionBeforeAcquiringFileSlot()
    {
        var clock = new MutableTimeProvider(new DateTimeOffset(2026, 12, 3, 12, 0, 0, TimeSpan.Zero));
        var backend = new FakeDvrBackend();
        var catalog = CreateCatalog("alpha", 101);

        var requestAEntered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var requestBEntered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseA = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseB = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var playlistCalls = 0;

        backend.CustomPlaylistHandler = async (id, ct) =>
        {
            var call = Interlocked.Increment(ref playlistCalls);
            if (call == 1)
            {
                requestAEntered.TrySetResult();
                await releaseA.Task.WaitAsync(ct);
            }
            else if (call == 2)
            {
                requestBEntered.TrySetResult();
                await releaseB.Task.WaitAsync(ct);
            }

            var redirect = new HttpResponseMessage(HttpStatusCode.Found);
            redirect.Headers.Location = new Uri($"{BackendBaseUrl}/api/channels/recordings/{id}/file/");
            return redirect;
        };

        using var factory = CreateFactory(
            clock: clock,
            catalog: catalog,
            dvrUpstream: new StubUpstreamHandler(backend.HandleAsync),
            maxStreams: 6);

        // Alice has streamLimit = 1: if loser B still holds a ref on the HLS session after winner A finishes,
        // B's acquireFileRegistration will double-charge and fail with 429 user_limit_reached.
        await EnableUserAsync(factory, "42", "alice", "alpha", streamLimit: 1);

        using var alice = CreateClientForPort(factory, PublicPort, AliceToken);
        using var anon = CreateClientForPort(factory, PublicPort, token: null);

        var aliceRecId = await CreateRecordingAsync(alice, 101, clock.GetUtcNow().AddHours(1), clock.GetUtcNow().AddHours(2));
        backend.SetFileBytes(1, Encoding.ASCII.GetBytes("REDIRECTED-CONCURRENT-FILE"));
        var play = await PlayRecordingAsync(alice, aliceRecId);

        // Both A and B enter the same HLS session before either receives the 302 -> /file/ redirect.
        var taskA = anon.GetAsync($"/livetv/rec/{play.Token}/index.m3u8");
        await requestAEntered.Task.WaitAsync(TimeSpan.FromSeconds(5));

        var taskB = anon.GetAsync($"/livetv/rec/{play.Token}/index.m3u8");
        await requestBEntered.Task.WaitAsync(TimeSpan.FromSeconds(5));

        // Let winner A claim the HLS session for /file/ and complete completely.
        releaseA.TrySetResult();
        using (var resA = await taskA.WaitAsync(TimeSpan.FromSeconds(5)))
        {
            Assert.Equal(HttpStatusCode.OK, resA.StatusCode);
            Assert.Equal("REDIRECTED-CONCURRENT-FILE", await resA.Content.ReadAsStringAsync());
        }

        // Now release loser B: B must exit the HLS session (freeing A's detached slot) before acquiring its own file slot.
        releaseB.TrySetResult();
        using (var resB = await taskB.WaitAsync(TimeSpan.FromSeconds(5)))
        {
            Assert.Equal(HttpStatusCode.OK, resB.StatusCode);
            Assert.Equal("REDIRECTED-CONCURRENT-FILE", await resB.Content.ReadAsStringAsync());
        }

        var registry = factory.Services.GetRequiredService<ActiveStreamRegistry>();
        var recordingRelay = factory.Services.GetRequiredService<RecordingRelay>();
        Assert.Equal(0, registry.ActiveCount);
        Assert.Equal(0, registry.ActiveCountForUser("42"));
        Assert.Equal(0, recordingRelay.HlsSessionCount);
    }

    [Fact]
    public async Task DvrSegmentEndpoint_NoActiveSessionOrAfterIdleSweep_LazilyAcquiresCountedHlsSessionAndEnforcesLimits()
    {
        var clock = new MutableTimeProvider(new DateTimeOffset(2026, 12, 3, 12, 0, 0, TimeSpan.Zero));
        var backend = new FakeDvrBackend();
        var catalog = CreateCatalog("alpha", 101);

        using var factory = CreateFactory(
            clock: clock,
            catalog: catalog,
            dvrUpstream: new StubUpstreamHandler(backend.HandleAsync),
            maxStreams: 6);

        await EnableUserAsync(factory, "42", "alice", "alpha", streamLimit: 2);
        await EnableUserAsync(factory, "43", "bob", "alpha", streamLimit: 2);

        var store = factory.Services.GetRequiredService<IGatewayStore>();
        var group = await store.CreateGroupAsync(new CreateStreamGroupCommand("Strict Seg Group", StreamLimit: 1, "root"));
        await store.SetUserGroupAsync(new SetUserGroupCommand("42", group.Id, "root"));
        await store.SetUserGroupAsync(new SetUserGroupCommand("43", group.Id, "root"));

        using var alice = CreateClientForPort(factory, PublicPort, AliceToken);
        using var bob = CreateClientForPort(factory, PublicPort, BobToken);
        using var anon = CreateClientForPort(factory, PublicPort, token: null);

        var aliceRecId = await CreateRecordingAsync(alice, 101, clock.GetUtcNow().AddHours(1), clock.GetUtcNow().AddHours(2));
        var bobRecId = await CreateRecordingAsync(bob, 101, clock.GetUtcNow().AddHours(1), clock.GetUtcNow().AddHours(2));
        backend.SetInProgressHls(
            1,
            "#EXTM3U\n#EXT-X-VERSION:3\n#EXTINF:4.0,\nseg_00001.ts\n",
            new Dictionary<string, byte[]> { ["seg_00001.ts"] = Encoding.ASCII.GetBytes("ALICE-SEG") });
        backend.SetInProgressHls(
            2,
            "#EXTM3U\n#EXT-X-VERSION:3\n#EXTINF:4.0,\nseg_00001.ts\n",
            new Dictionary<string, byte[]> { ["seg_00001.ts"] = Encoding.ASCII.GetBytes("BOB-SEG") });

        var alicePlay = await PlayRecordingAsync(alice, aliceRecId);
        var bobPlay = await PlayRecordingAsync(bob, bobRecId);
        var registry = factory.Services.GetRequiredService<ActiveStreamRegistry>();
        var recordingRelay = factory.Services.GetRequiredService<RecordingRelay>();

        // Open Alice's playlist, then pause past the 45s idle sweep so the session is evicted.
        using (var m3u8 = await anon.GetAsync($"/livetv/rec/{alicePlay.Token}/index.m3u8"))
        {
            Assert.Equal(HttpStatusCode.OK, m3u8.StatusCode);
        }

        clock.Advance(TimeSpan.FromSeconds(RecordingRelay.HlsIdleSeconds + 1));
        recordingRelay.Sweep();
        Assert.Equal(0, registry.ActiveCount);
        Assert.Equal(0, recordingRelay.HlsSessionCount);

        // Alice resumes by fetching /seg/ directly -> lazily recreates the counted HLS session (1 slot).
        using (var seg = await anon.GetAsync($"/livetv/rec/{alicePlay.Token}/seg/seg_00001.ts"))
        {
            Assert.Equal(HttpStatusCode.OK, seg.StatusCode);
            Assert.Equal("ALICE-SEG", await seg.Content.ReadAsStringAsync());
        }

        Assert.Equal(1, registry.ActiveCount);
        Assert.Equal(1, registry.ActiveCountForUser("42"));
        Assert.Equal(1, registry.ActiveCountForGroup(group.Id));
        Assert.Equal(1, recordingRelay.HlsSessionCount);

        // While Alice's lazily recreated session holds the group slot, Bob fetching /seg/ directly gets 429 group_limit_reached.
        using (var bobBlocked = await anon.GetAsync($"/livetv/rec/{bobPlay.Token}/seg/seg_00001.ts"))
        {
            Assert.Equal(HttpStatusCode.TooManyRequests, bobBlocked.StatusCode);
            Assert.Equal(StreamRelayError.GroupLimitReached, await ReadReasonAsync(bobBlocked));
        }

        // Sweep Alice's session -> Bob fetching a missing segment (404) rolls back the unserved session without leaking a slot.
        clock.Advance(TimeSpan.FromSeconds(RecordingRelay.HlsIdleSeconds + 1));
        recordingRelay.Sweep();
        Assert.Equal(0, registry.ActiveCount);

        using (var bobMissing = await anon.GetAsync($"/livetv/rec/{bobPlay.Token}/seg/missing.ts"))
        {
            Assert.Equal(HttpStatusCode.NotFound, bobMissing.StatusCode);
        }

        Assert.Equal(0, registry.ActiveCount);
        Assert.Equal(0, recordingRelay.HlsSessionCount);

        // Bob fetching a valid segment directly now succeeds and takes the group slot.
        using (var bobOk = await anon.GetAsync($"/livetv/rec/{bobPlay.Token}/seg/seg_00001.ts"))
        {
            Assert.Equal(HttpStatusCode.OK, bobOk.StatusCode);
            Assert.Equal("BOB-SEG", await bobOk.Content.ReadAsStringAsync());
        }

        Assert.Equal(1, registry.ActiveCountForGroup(group.Id));
        Assert.Equal(1, recordingRelay.HlsSessionCount);
    }

    public void Dispose()
    {
        Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
        if (Directory.Exists(_tempDir))
        {
            Directory.Delete(_tempDir, recursive: true);
        }
    }

    private WebApplicationFactory<Program> CreateFactory(
        TimeProvider? clock = null,
        IChannelCatalog? catalog = null,
        HttpMessageHandler? streamUpstream = null,
        HttpMessageHandler? dvrUpstream = null,
        int maxStreams = 6,
        int maxTranscodes = 2,
        Func<IStreamAccountDirectory, IStreamAccountDirectory>? wrapAccountDirectory = null)
    {
        var testDataDir = Path.Combine(_tempDir, $"data-{Guid.NewGuid():N}");
        Directory.CreateDirectory(testDataDir);
        var dataKeyFile = Path.Combine(_tempDir, $"{Guid.NewGuid():N}.key");

        return new WebApplicationFactory<Program>().WithWebHostBuilder(builder =>
        {
            builder.ConfigureLogging(logging => logging.ClearProviders());

            builder.ConfigureAppConfiguration((_, config) =>
            {
                config.AddInMemoryCollection(new Dictionary<string, string?>
                {
                    ["GRAINWAVE_SILO_BASE_URL"] = "http://127.0.0.1:8095",
                    ["GRAINWAVE_DATA_DIR"] = testDataDir,
                    ["GRAINWAVE_DATA_KEY_FILE"] = dataKeyFile,
                    ["GRAINWAVE_SIGNING_KEY_FILE"] = _signingKeyFile,
                    ["GRAINWAVE_BACKENDS_FILE"] = _backendsFile,
                    ["GRAINWAVE_PUBLIC_URLS"] = $"http://127.0.0.1:{PublicPort}",
                    ["GRAINWAVE_ADMIN_URLS"] = $"http://127.0.0.1:{AdminPort}",
                    ["GRAINWAVE_MAX_STREAMS"] = maxStreams.ToString(CultureInfo.InvariantCulture),
                    ["GRAINWAVE_MAX_TRANSCODES"] = maxTranscodes.ToString(CultureInfo.InvariantCulture),
                });
            });

            builder.ConfigureServices(services =>
            {
                services.Insert(0, ServiceDescriptor.Singleton<IStartupFilter, TestLocalPortStartupFilter>());
                services.Replace(ServiceDescriptor.Singleton<ISiloAccountApi>(new FakeSiloAccountApi()));
                services.Replace(ServiceDescriptor.Singleton<IDispatcharrProvisioner>(new FakeProvisioner()));

                if (clock is not null)
                {
                    services.Replace(ServiceDescriptor.Singleton(clock));
                }

                if (catalog is not null)
                {
                    services.Replace(ServiceDescriptor.Singleton(catalog));
                }

                if (wrapAccountDirectory is not null)
                {
                    services.Replace(ServiceDescriptor.Singleton<IStreamAccountDirectory>(sp =>
                        wrapAccountDirectory(new GatewayStoreStreamAccountDirectory(
                            sp.GetRequiredService<IGatewayStore>()))));
                }

                if (streamUpstream is not null)
                {
                    services.AddHttpClient(StreamRelay.HttpClientName)
                        .ConfigurePrimaryHttpMessageHandler(() => streamUpstream);
                }

                if (dvrUpstream is not null)
                {
                    services.AddHttpClient<IDispatcharrClient, DispatcharrClient>()
                        .ConfigurePrimaryHttpMessageHandler(() => dvrUpstream);
                    services.AddHttpClient(RecordingRelay.HttpClientName)
                        .ConfigurePrimaryHttpMessageHandler(() => dvrUpstream);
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
        client.DefaultRequestHeaders.Add("X-Test-Local-Port", port.ToString(CultureInfo.InvariantCulture));
        if (port == AdminPort)
        {
            client.DefaultRequestHeaders.TryAddWithoutValidation("X-Grainwave-Admin", "1");
        }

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
        int streamLimit)
    {
        using var admin = CreateClientForPort(factory, AdminPort, AdminToken);
        using var response = await admin.PutAsJsonAsync(
            $"/admin/api/users/{siloUserId}",
            new { username, enabled = true, backendId, streamLimit });
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
    }

    private static async Task<string> IssueStreamUrlAsync(HttpClient client, int channelId, string? format = null)
    {
        var path = format is null
            ? $"/livetv/api/v1/streams/{channelId}"
            : $"/livetv/api/v1/streams/{channelId}?format={format}";
        using var response = await client.PostAsync(path, content: null);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        using var doc = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        return doc.RootElement.GetProperty("url").GetString()!;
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
                title = "Group Test Recording",
            });
        Assert.Equal(HttpStatusCode.Created, res.StatusCode);
        using var doc = JsonDocument.Parse(await res.Content.ReadAsStringAsync());
        return doc.RootElement.GetProperty("id").GetString()!;
    }

    private static async Task<RecordingPlayResponse> PlayRecordingAsync(HttpClient client, string recordingId)
    {
        using var res = await client.PostAsync(
            $"/livetv/api/v1/recordings/{Uri.EscapeDataString(recordingId)}/play",
            content: null);
        Assert.Equal(HttpStatusCode.OK, res.StatusCode);
        var dto = await res.Content.ReadFromJsonAsync<RecordingPlayResponse>();
        Assert.NotNull(dto);
        return dto;
    }

    private static async Task<string?> ReadReasonAsync(HttpResponseMessage response)
    {
        using var doc = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        return doc.RootElement.GetProperty("reason").GetString();
    }

    private static async Task DrainAsync(HttpResponseMessage response)
    {
        await using var stream = await response.Content.ReadAsStreamAsync();
        var buffer = new byte[4096];
        while (await stream.ReadAsync(buffer) > 0)
        {
        }
    }

    private static FakeChannelCatalog CreateCatalog(string backendId, params int[] channelIds)
    {
        var catalog = new FakeChannelCatalog();
        catalog.SetSnapshot(new ChannelCatalogSnapshot(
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
                null)).ToList()));
        return catalog;
    }

    private string WriteBackendsFile(params DispatcharrBackendConfig[] backends)
    {
        var path = Path.Combine(_tempDir, "backends.json");
        File.WriteAllText(path, JsonSerializer.Serialize(backends));
        return path;
    }

    private static string CreateTempDir()
    {
        var path = Path.Combine(Path.GetTempPath(), $"gw-group-tests-{Guid.NewGuid():N}");
        Directory.CreateDirectory(path);
        return path;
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
                CarolToken => SiloAccountResult.Valid(CarolAccount),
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

        public ChannelCatalogSnapshot? GetSnapshot(string backendId) =>
            _snapshots.TryGetValue(backendId, out var s) ? s : null;

        public Task<ChannelCatalogSnapshot?> GetSnapshotAsync(string backendId, CancellationToken cancellationToken = default) =>
            Task.FromResult(GetSnapshot(backendId));

        public Task<CatalogRefreshResult> RefreshBackendAsync(string backendId, CancellationToken cancellationToken = default) =>
            Task.FromResult(new CatalogRefreshResult(false, GetSnapshot(backendId), null));
    }

    private sealed class StubUpstreamHandler(
        Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> responder) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            responder(request, cancellationToken);
    }

    private sealed class WaitThenEndStream(Task releaseTask, CancellationToken upstreamCt) : Stream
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
            await releaseTask.WaitAsync(linked.Token);
            return 0;
        }

        public override void Flush() { }
        public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }

    private sealed class GatedStream(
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

    private sealed class StallingStreamAccountDirectory(IStreamAccountDirectory inner) : IStreamAccountDirectory
    {
        private string? _armedUserId;
        private TaskCompletionSource _release = NewGate();

        public TaskCompletionSource ReadObserved { get; private set; } = NewGate();

        public void Arm(string siloUserId)
        {
            ReadObserved = NewGate();
            _release = NewGate();
            Volatile.Write(ref _armedUserId, siloUserId);
        }

        public void ReleaseStall() => _release.TrySetResult();

        public async Task<StreamAccount?> FindAsync(
            string siloUserId,
            CancellationToken cancellationToken = default)
        {
            var account = await inner.FindAsync(siloUserId, cancellationToken);
            if (string.Equals(Interlocked.CompareExchange(ref _armedUserId, null, siloUserId), siloUserId, StringComparison.Ordinal))
            {
                ReadObserved.TrySetResult();
                await _release.Task.WaitAsync(cancellationToken);
            }

            return account;
        }

        private static TaskCompletionSource NewGate() =>
            new(TaskCreationOptions.RunContinuationsAsynchronously);
    }

    private sealed class FaultingStreamAccountDirectory(IStreamAccountDirectory inner) : IStreamAccountDirectory
    {
        private readonly object _gate = new();
        private string? _targetUserId;
        private int _throwOnCallNumber;
        private int _observedCalls;
        private Func<Exception>? _exceptionFactory;

        public void ArmThrowOnCall(string siloUserId, int throwOnCallNumber, Func<Exception> exceptionFactory)
        {
            lock (_gate)
            {
                _targetUserId = siloUserId;
                _throwOnCallNumber = throwOnCallNumber;
                _observedCalls = 0;
                _exceptionFactory = exceptionFactory;
            }
        }

        public Task<StreamAccount?> FindAsync(
            string siloUserId,
            CancellationToken cancellationToken = default)
        {
            Func<Exception>? toThrow = null;
            lock (_gate)
            {
                if (string.Equals(_targetUserId, siloUserId, StringComparison.Ordinal))
                {
                    _observedCalls++;
                    if (_observedCalls == _throwOnCallNumber)
                    {
                        toThrow = _exceptionFactory;
                        _targetUserId = null;
                        _exceptionFactory = null;
                    }
                }
            }

            if (toThrow is not null)
            {
                throw toThrow();
            }

            return inner.FindAsync(siloUserId, cancellationToken);
        }
    }

    private sealed class StubHttpClientFactory(HttpMessageHandler handler) : IHttpClientFactory
    {
        public HttpClient CreateClient(string name) => new(handler, disposeHandler: false);
    }

    private sealed class SignalingMemoryStream(TaskCompletionSource writeCompleted) : MemoryStream
    {
        public override async ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken cancellationToken = default)
        {
            await base.WriteAsync(buffer, cancellationToken);
            writeCompleted.TrySetResult();
        }
    }

    private sealed class FakeDvrBackend
    {
        private readonly object _gate = new();
        private readonly Dictionary<int, StoredRec> _recordings = new();
        private readonly Dictionary<int, byte[]> _files = new();
        private readonly Dictionary<int, (string Playlist, Dictionary<string, byte[]> Segments)> _hls = new();
        private int _nextId = 1;

        public Dictionary<int, (TaskCompletionSource Started, Task Release)> GatedFileIds { get; } = new();
        public HashSet<int> RedirectHlsToFileIds { get; } = new();
        public Func<CancellationToken, Stream>? GatedSegmentStreamFactory { get; set; }
        public Func<int, CancellationToken, Task<HttpResponseMessage>>? CustomPlaylistHandler { get; set; }

        public void SetFileBytes(int id, byte[] bytes)
        {
            lock (_gate)
            {
                _files[id] = bytes;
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
            if (!string.Equals(apiKey, BackendAdminKey, StringComparison.Ordinal))
            {
                return new HttpResponseMessage(HttpStatusCode.Forbidden);
            }

            var path = request.RequestUri!.AbsolutePath;
            if (path == "/api/channels/recordings/" && request.Method == HttpMethod.Get)
            {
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

                StoredRec created;
                lock (_gate)
                {
                    var id = _nextId++;
                    created = new StoredRec(id, channel, start, end, "scheduled", HasFile: false, IsHls: false);
                    _recordings[id] = created;
                }

                return JsonResponse(HttpStatusCode.Created, SerializeRecording(created));
            }

            if (path.StartsWith("/api/channels/recordings/", StringComparison.Ordinal))
            {
                var parts = path["/api/channels/recordings/".Length..].Split('/', StringSplitOptions.RemoveEmptyEntries);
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

                    if (parts.Length == 2 && parts[1] == "file" && request.Method == HttpMethod.Get)
                    {
                        if (GatedFileIds.TryGetValue(id, out var gate))
                        {
                            var gatedResp = new HttpResponseMessage(HttpStatusCode.OK)
                            {
                                Content = new StreamContent(new GatedStream(gate.Started, gate.Release, cancellationToken)),
                            };
                            gatedResp.Content.Headers.ContentType = new MediaTypeHeaderValue("video/mp4");
                            return gatedResp;
                        }

                        byte[]? fileBytes;
                        lock (_gate)
                        {
                            _files.TryGetValue(id, out fileBytes);
                        }

                        if (fileBytes is null)
                        {
                            return new HttpResponseMessage(HttpStatusCode.NotFound);
                        }

                        var ok = new HttpResponseMessage(HttpStatusCode.OK)
                        {
                            Content = new ByteArrayContent(fileBytes),
                        };
                        ok.Content.Headers.ContentType = new MediaTypeHeaderValue("video/mp4");
                        return ok;
                    }

                    if (parts.Length == 3 && parts[1] == "hls" && request.Method == HttpMethod.Get)
                    {
                        var segPath = parts[2];
                        if (segPath == "index.m3u8" && CustomPlaylistHandler is not null)
                        {
                            return await CustomPlaylistHandler(id, cancellationToken);
                        }

                        if (segPath == "index.m3u8" && RedirectHlsToFileIds.Contains(id))
                        {
                            var redirect = new HttpResponseMessage(HttpStatusCode.Found);
                            redirect.Headers.Location = new Uri($"{BackendBaseUrl}/api/channels/recordings/{id}/file/");
                            return redirect;
                        }

                        if (segPath != "index.m3u8" && GatedSegmentStreamFactory is not null)
                        {
                            var segResp = new HttpResponseMessage(HttpStatusCode.OK)
                            {
                                Content = new StreamContent(GatedSegmentStreamFactory(cancellationToken)),
                            };
                            segResp.Content.Headers.ContentType = new MediaTypeHeaderValue("video/mp2t");
                            return segResp;
                        }

                        (string Playlist, Dictionary<string, byte[]> Segments) hlsEntry;
                        lock (_gate)
                        {
                            if (!_hls.TryGetValue(id, out hlsEntry))
                            {
                                return new HttpResponseMessage(HttpStatusCode.NotFound);
                            }
                        }

                        if (segPath == "index.m3u8")
                        {
                            return new HttpResponseMessage(HttpStatusCode.OK)
                            {
                                Content = new StringContent(hlsEntry.Playlist, Encoding.UTF8, "application/x-mpegURL"),
                            };
                        }

                        if (hlsEntry.Segments.TryGetValue(segPath, out var bytes))
                        {
                            var resp = new HttpResponseMessage(HttpStatusCode.OK)
                            {
                                Content = new ByteArrayContent(bytes),
                            };
                            resp.Content.Headers.ContentType = new MediaTypeHeaderValue("video/mp2t");
                            return resp;
                        }
                    }
                }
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
                file_path = rec.HasFile ? $"/data/recordings/rec_{rec.Id}.mp4" : null,
                _hls_dir = rec.IsHls ? $"/data/recordings/hls_{rec.Id}" : null,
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
            bool HasFile,
            bool IsHls);
    }
}
