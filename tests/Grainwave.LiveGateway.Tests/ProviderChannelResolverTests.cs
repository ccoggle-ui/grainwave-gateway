// SPDX-License-Identifier: AGPL-3.0-or-later
using System.Collections.Immutable;
using System.Net;
using Grainwave.LiveGateway.Backends;
using Grainwave.LiveGateway.Providers;
using Grainwave.LiveGateway.Provisioning;
using Grainwave.LiveGateway.Storage;
using Microsoft.Extensions.Logging.Abstractions;

namespace Grainwave.LiveGateway.Tests;

/// <summary>
/// Step 2 provider channel resolver tests: Design 5 rule table, the owner's three ordered
/// provider lists, Teamarr 7xxx copy enforcement, fresh single-channel read denial/unavailability
/// semantics, allowed-source caching, and wanted-copy generation for step 6.
/// </summary>
public sealed class ProviderChannelResolverTests
{
    private static readonly DateTimeOffset BaseUtc = new(2026, 12, 28, 12, 0, 0, TimeSpan.Zero);

    private static readonly IReadOnlyList<DispatcharrProviderConfig> OwnerProviders =
    [
        new("xtream", "Xtream Live", [2]),
        new("primehub-backup", "PrimeHub Backup", [3]),
        new("bluefire", "BlueFire", [4]),
    ];

    public static IEnumerable<object?[]> ResolverRuleCases()
    {
        var singleP1 = Channel(100, 10, (1001, 2));
        var multiP1P2 = Channel(101, 11, (1011, 2), (1012, 3));
        var p1WithNull = Channel(102, 12, (1021, 2), (1022, null));
        var p1WithUnlisted = Channel(103, 13, (1031, 2), (1032, 1));
        var onlyNullAndUnlisted = Channel(104, 14, (1041, null), (1042, 1));
        var emptyStreams = Channel(105, 15);
        var p1TwoStreams = Channel(106, 16, (1061, 2), (1062, 2));
        var nullNumber = Channel(107, null, (1071, 2));
        var teamarrSingleP1 = Channel(108, 7005, (1081, 2));

        var snapshot = Snapshot(
            version: 1,
            singleP1,
            multiP1P2,
            p1WithNull,
            p1WithUnlisted,
            onlyNullAndUnlisted,
            emptyStreams,
            p1TwoStreams,
            nullNumber,
            teamarrSingleP1);

        var copies = ProviderCopyIndex.Create(
        [
            ActiveCopy(101, "1012,1011", copyChannelId: 9101),
            ActiveCopy(102, "1021", copyChannelId: 9102),
            ActiveCopy(108, "1081", copyChannelId: 9108),
            RetiredCopy(103, "1031", copyChannelId: 9103),
            ActiveCopy(103, "9999", copyChannelId: 9199),
        ]);

        // (name, list, providers, snapshot, channelId, copies, expectedStatus, expectedUpstreamId, expectedUsesCopy, expectedStreamKey)
        yield return ["null list uses source even without providers or snapshot", null, null, null, 100, null, ProviderResolutionStatus.Allowed, 100, false, null];
        yield return ["null list uses source on 7xxx channel", null, OwnerProviders, snapshot, 108, null, ProviderResolutionStatus.Allowed, 108, false, null];
        yield return ["deny-all list is denied", ProviderList.DenyAll, OwnerProviders, snapshot, 100, copies, ProviderResolutionStatus.Denied, null, false, null];
        yield return ["backend without providers is denied", List("xtream"), null, snapshot, 100, copies, ProviderResolutionStatus.Denied, null, false, null];
        yield return ["backend with empty providers is denied", List("xtream"), Array.Empty<DispatcharrProviderConfig>(), snapshot, 100, copies, ProviderResolutionStatus.Denied, null, false, null];
        yield return ["list naming only unknown providers is denied", List("unknown-a", "unknown-b"), OwnerProviders, snapshot, 100, copies, ProviderResolutionStatus.Denied, null, false, null];
        yield return ["unknown ids ignored when list also names known provider", List("unknown-a", "xtream", "unknown-b"), OwnerProviders, snapshot, 100, copies, ProviderResolutionStatus.Allowed, 100, false, null];
        yield return ["unavailable snapshot is temporarily unavailable", List("xtream"), OwnerProviders, null, 100, copies, ProviderResolutionStatus.TemporarilyUnavailable, null, false, null];
        yield return ["unknown channel id is denied", List("xtream"), OwnerProviders, snapshot, 999, copies, ProviderResolutionStatus.Denied, null, false, null];
        yield return ["channel with zero streams is denied", List("xtream"), OwnerProviders, snapshot, 105, copies, ProviderResolutionStatus.Denied, null, false, null];
        yield return ["channel with only null or unlisted accounts is denied", List("xtream", "primehub-backup", "bluefire"), OwnerProviders, snapshot, 104, copies, ProviderResolutionStatus.Denied, null, false, null];
        yield return ["channel matching source order resolves to source", List("xtream", "primehub-backup"), OwnerProviders, snapshot, 101, copies, ProviderResolutionStatus.Allowed, 101, false, null];
        yield return ["multiple streams from same provider keep source order and resolve to source", List("xtream"), OwnerProviders, snapshot, 106, copies, ProviderResolutionStatus.Allowed, 106, false, null];
        yield return ["null channel number is not 7xxx and resolves to source", List("xtream"), OwnerProviders, snapshot, 107, copies, ProviderResolutionStatus.Allowed, 107, false, null];
        yield return ["reordered streams resolve to matching active copy", List("primehub-backup", "xtream"), OwnerProviders, snapshot, 101, copies, ProviderResolutionStatus.Allowed, 9101, true, "1012,1011"];
        yield return ["reordered streams without copy are denied", List("primehub-backup", "xtream"), OwnerProviders, snapshot, 101, ProviderCopyIndex.Empty, ProviderResolutionStatus.Denied, null, false, null];
        yield return ["null account dropped requires copy and resolves when active", List("xtream"), OwnerProviders, snapshot, 102, copies, ProviderResolutionStatus.Allowed, 9102, true, "1021"];
        yield return ["unlisted account dropped ignores retired or wrong-key copy", List("xtream"), OwnerProviders, snapshot, 103, copies, ProviderResolutionStatus.Denied, null, false, null];
        yield return ["7xxx channel resolves to active copy even when streams match source", List("xtream"), OwnerProviders, snapshot, 108, copies, ProviderResolutionStatus.Allowed, 9108, true, "1081"];
        yield return ["7xxx channel denied when active copy is absent", List("xtream"), OwnerProviders, snapshot, 108, ProviderCopyIndex.Empty, ProviderResolutionStatus.Denied, null, false, null];
    }

    [Theory]
    [MemberData(nameof(ResolverRuleCases))]
    public void Resolve_FollowsDesign5RuleTable(
        string scenario,
        ProviderList? effectiveList,
        IReadOnlyList<DispatcharrProviderConfig>? providers,
        ChannelStreamIndexSnapshot? snapshot,
        int sourceChannelId,
        ProviderCopyIndex? copies,
        ProviderResolutionStatus expectedStatus,
        int? expectedUpstreamId,
        bool expectedUsesCopy,
        string? expectedStreamKey)
    {
        var result = ProviderChannelResolver.Resolve(
            effectiveList,
            providers,
            snapshot,
            sourceChannelId,
            copies);

        Assert.True(
            result.Status == expectedStatus
            && result.UpstreamChannelId == expectedUpstreamId
            && result.UsesCopy == expectedUsesCopy
            && string.Equals(result.StreamKey, expectedStreamKey, StringComparison.Ordinal),
            $"Scenario '{scenario}' failed: got {result}");

        Assert.Equal(expectedStatus == ProviderResolutionStatus.Allowed, result.IsAllowed);
        Assert.Equal(expectedStatus == ProviderResolutionStatus.TemporarilyUnavailable, result.IsTemporarilyUnavailable);
    }

    [Fact]
    public void OwnersThreeLists_ResolveOrderFallbackAndExclusionAsDesigned()
    {
        // Channels representing every provider combination:
        // 10: shared across all 3 in order [P1, P2, P3]
        // 11: shared across all 3 in mixed order with multi-streams per provider [P1a, P3a, P2, P1b, P3b]
        // 12: P1 + custom account 1 (account 1 must always be excluded by any explicit list)
        // 13: P1 only (fallback-only channel for Group 3 [P3, P1])
        // 14: P2 only (must be denied for Group 3, source for Group 2)
        // 15: P3 only
        // 16: P1 + P2 (Group 3 falls back to P1 via copy, excluding P2)
        // 17: Teamarr 7010 with P3 only (always needs a copy under any explicit list)
        var snapshot = Snapshot(
            version: 1,
            Channel(10, 200, (101, 2), (102, 3), (103, 4)),
            Channel(11, 201, (111, 2), (113, 4), (112, 3), (114, 2), (115, 4)),
            Channel(12, 202, (121, 2), (129, 1)),
            Channel(13, 203, (131, 2)),
            Channel(14, 204, (141, 3)),
            Channel(15, 205, (151, 4)),
            Channel(16, 206, (161, 2), (162, 3)),
            Channel(17, 7010, (171, 4)));

        // Group 1: all three providers [P1, P2, P3]
        var group1 = List("xtream", "primehub-backup", "bluefire");
        var group1Wanted = ProviderChannelResolver.GetWantedCopies(OwnerProviders, group1, snapshot);
        Assert.Equal(
            [
                (11, "111,114,112,113,115"),
                (12, "121"),
                (17, "171"),
            ],
            group1Wanted.Select(static w => (w.SourceChannelId, w.StreamKey)).ToArray());

        var group1Copies = ProviderCopyIndex.Create(
        [
            ActiveCopy(11, "111,114,112,113,115", 8111),
            ActiveCopy(12, "121", 8112),
            ActiveCopy(17, "171", 8117),
        ]);

        // Channel 10 already matches [P1, P2, P3] order -> source directly.
        Assert.Equal(ProviderChannelResolution.Source(10), ProviderChannelResolver.Resolve(group1, OwnerProviders, snapshot, 10, group1Copies));
        // Channel 12 drops account 1 (custom) -> copy.
        Assert.Equal(ProviderChannelResolution.Copy(8112, "121"), ProviderChannelResolver.Resolve(group1, OwnerProviders, snapshot, 12, group1Copies));
        // Channel 11 reorders to P1(source order), P2, P3(source order) -> copy.
        Assert.Equal(ProviderChannelResolution.Copy(8111, "111,114,112,113,115"), ProviderChannelResolver.Resolve(group1, OwnerProviders, snapshot, 11, group1Copies));
        // Channel 17 is 7xxx -> copy.
        Assert.Equal(ProviderChannelResolution.Copy(8117, "171"), ProviderChannelResolver.Resolve(group1, OwnerProviders, snapshot, 17, group1Copies));

        // Group 2: provider 2 only [primehub-backup]
        var group2 = List("primehub-backup");
        var group2Wanted = ProviderChannelResolver.GetWantedCopies(OwnerProviders, group2, snapshot);
        Assert.Equal(
            [
                (10, "102"),
                (11, "112"),
                (16, "162"),
            ],
            group2Wanted.Select(static w => (w.SourceChannelId, w.StreamKey)).ToArray());

        var group2Copies = ProviderCopyIndex.Create(
        [
            ActiveCopy(10, "102", 8210),
            ActiveCopy(11, "112", 8211),
            ActiveCopy(16, "162", 8216),
        ]);

        Assert.Equal(ProviderChannelResolution.Source(14), ProviderChannelResolver.Resolve(group2, OwnerProviders, snapshot, 14, group2Copies));
        Assert.Equal(ProviderChannelResolution.Copy(8210, "102"), ProviderChannelResolver.Resolve(group2, OwnerProviders, snapshot, 10, group2Copies));
        Assert.Equal(ProviderChannelResolution.Denied, ProviderChannelResolver.Resolve(group2, OwnerProviders, snapshot, 13, group2Copies));
        Assert.Equal(ProviderChannelResolution.Denied, ProviderChannelResolver.Resolve(group2, OwnerProviders, snapshot, 15, group2Copies));
        Assert.Equal(ProviderChannelResolution.Denied, ProviderChannelResolver.Resolve(group2, OwnerProviders, snapshot, 17, group2Copies));

        // Group 3: provider 3 first, then provider 1 as fallback, never provider 2
        var group3 = List("bluefire", "xtream");
        var group3Wanted = ProviderChannelResolver.GetWantedCopies(OwnerProviders, group3, snapshot);
        Assert.Equal(
            [
                (10, "103,101"),
                (11, "113,115,111,114"),
                (12, "121"),
                (16, "161"),
                (17, "171"),
            ],
            group3Wanted.Select(static w => (w.SourceChannelId, w.StreamKey)).ToArray());

        // Provider 2 stream ids (102, 112, 141, 162) must never appear anywhere in Group 3's wanted copies.
        int[] provider2StreamIds = [102, 112, 141, 162];
        foreach (var wanted in group3Wanted)
        {
            Assert.DoesNotContain(wanted.OrderedStreamIds, id => provider2StreamIds.Contains(id));
        }

        var group3Copies = ProviderCopyIndex.Create(
        [
            ActiveCopy(10, "103,101", 8310),
            ActiveCopy(11, "113,115,111,114", 8311),
            ActiveCopy(12, "121", 8312),
            ActiveCopy(16, "161", 8316),
            ActiveCopy(17, "171", 8317),
        ]);

        // Provider 3 first then provider 1, preserving source order within each provider.
        Assert.Equal(ProviderChannelResolution.Copy(8310, "103,101"), ProviderChannelResolver.Resolve(group3, OwnerProviders, snapshot, 10, group3Copies));
        Assert.Equal(ProviderChannelResolution.Copy(8311, "113,115,111,114"), ProviderChannelResolver.Resolve(group3, OwnerProviders, snapshot, 11, group3Copies));
        // Fallback-only channel (only provider 1) resolves straight to source; provider 1 + provider 2 uses copy without provider 2.
        Assert.Equal(ProviderChannelResolution.Source(13), ProviderChannelResolver.Resolve(group3, OwnerProviders, snapshot, 13, group3Copies));
        Assert.Equal(ProviderChannelResolution.Copy(8316, "161"), ProviderChannelResolver.Resolve(group3, OwnerProviders, snapshot, 16, group3Copies));
        // Provider 3 only (non-7xxx) resolves straight to source.
        Assert.Equal(ProviderChannelResolution.Source(15), ProviderChannelResolver.Resolve(group3, OwnerProviders, snapshot, 15, group3Copies));
        // Provider 2 only is always Denied.
        Assert.Equal(ProviderChannelResolution.Denied, ProviderChannelResolver.Resolve(group3, OwnerProviders, snapshot, 14, group3Copies));
    }

    [Theory]
    [InlineData(7000.0, true)]
    [InlineData(7000.5, true)]
    [InlineData(7500.0, true)]
    [InlineData(7999.0, true)]
    [InlineData(7999.9, true)]
    [InlineData(6999.0, false)]
    [InlineData(6999.9, false)]
    [InlineData(8000.0, false)]
    [InlineData(null, false)]
    public void TeamarrRange7xxx_NeverResolvesToSourceForLimitedList(double? channelNumber, bool expectCopyRequired)
    {
        var list = List("xtream");
        var snapshot = Snapshot(1, Channel(500, channelNumber, (5001, 2)));

        var withoutCopy = ProviderChannelResolver.Resolve(list, OwnerProviders, snapshot, 500, ProviderCopyIndex.Empty);
        var wanted = ProviderChannelResolver.GetWantedCopies(OwnerProviders, list, snapshot);
        var withCopy = ProviderChannelResolver.Resolve(
            list,
            OwnerProviders,
            snapshot,
            500,
            ProviderCopyIndex.Create([ActiveCopy(500, "5001", 9500)]));

        if (expectCopyRequired)
        {
            Assert.Equal(ProviderChannelResolution.DeniedUntilCopied, withoutCopy);
            Assert.Equal(ProviderChannelResolution.Copy(9500, "5001"), withCopy);
            var item = Assert.Single(wanted);
            Assert.Equal(500, item.SourceChannelId);
            Assert.Equal("5001", item.StreamKey);
            Assert.Equal<int>([5001], item.OrderedStreamIds);
        }
        else
        {
            Assert.Equal(ProviderChannelResolution.Source(500), withoutCopy);
            Assert.Equal(ProviderChannelResolution.Source(500), withCopy);
            Assert.Empty(wanted);
        }

        // Unrestricted (null) list always resolves directly to source even on 7xxx.
        Assert.Equal(
            ProviderChannelResolution.Source(500),
            ProviderChannelResolver.Resolve(null, OwnerProviders, snapshot, 500, ProviderCopyIndex.Empty));
    }

    [Fact]
    public async Task ResolveFreshAsync_SourceGainsDisallowedStream_DeniesOnFreshRead()
    {
        var backend = CreateBackend("boxd", OwnerProviders);
        var list = List("xtream");

        // Snapshot still believes channel 42 has only provider 1 (would resolve to source).
        var snapshot = Snapshot(1, Channel(42, 206, (421, 2)));
        var fakeIndex = new StubStreamIndex { Snapshot = snapshot };
        var fakeClient = new StubDispatcharrClient
        {
            // Live Dispatcharr channel has gained a provider 2 stream.
            SingleChannelResult = new DispatcharrChannelStreams(
                42,
                206,
                [
                    new DispatcharrChannelStream(421, 2),
                    new DispatcharrChannelStream(422, 3),
                ]),
        };
        var fakeCopyStore = new StubProviderCopyStore();

        var service = new ProviderChannelResolverService(
            new FileBackendRegistry([backend]),
            fakeIndex,
            fakeClient,
            fakeCopyStore,
            NullLogger<ProviderChannelResolverService>.Instance);

        // Snapshot alone would still return source 42...
        var fromSnapshot = await service.ResolveFromSnapshotAsync("boxd", list, 42);
        Assert.Equal(ProviderChannelResolution.Source(42), fromSnapshot);

        // ...but fresh single-channel read catches the new disallowed stream and denies until copy "421" exists.
        var freshWithoutCopy = await service.ResolveFreshAsync("boxd", list, 42);
        Assert.Equal(ProviderChannelResolution.DeniedUntilCopied, freshWithoutCopy);
        Assert.False(freshWithoutCopy.IsAllowed);
        Assert.False(freshWithoutCopy.IsTemporarilyUnavailable);
        Assert.Equal(1, fakeClient.SingleChannelCalls);

        // Once the active copy for stream_key "421" exists, fresh read routes to the copy.
        fakeCopyStore.Copies = [ActiveCopy(42, "421", 9042)];
        var freshWithCopy = await service.ResolveFreshAsync("boxd", list, 42);
        Assert.Equal(ProviderChannelResolution.Copy(9042, "421"), freshWithCopy);
        Assert.Equal(2, fakeClient.SingleChannelCalls);
    }

    [Fact]
    public async Task ResolveFreshAsync_DistinguishesDeniedFromTemporarilyUnavailable_AndNullListMakesNoLookups()
    {
        var backend = CreateBackend("boxd", OwnerProviders);
        var list = List("xtream");
        var fakeIndex = new StubStreamIndex();
        var fakeClient = new StubDispatcharrClient();
        var fakeCopyStore = new StubProviderCopyStore();

        var service = new ProviderChannelResolverService(
            new FileBackendRegistry([backend]),
            fakeIndex,
            fakeClient,
            fakeCopyStore,
            NullLogger<ProviderChannelResolverService>.Instance);

        // Null list: zero Dispatcharr or store calls, returns source directly.
        var unrestricted = await service.ResolveFreshAsync("boxd", null, 42);
        Assert.Equal(ProviderChannelResolution.Source(42), unrestricted);
        Assert.Equal(0, fakeClient.SingleChannelCalls);
        Assert.Equal(0, fakeCopyStore.ListCopiesCalls);

        // 404 (null channel): Denied, NOT TemporarilyUnavailable.
        fakeClient.SingleChannelResult = null;
        var missing = await service.ResolveFreshAsync("boxd", list, 42);
        Assert.Equal(ProviderResolutionStatus.Denied, missing.Status);
        Assert.False(missing.IsAllowed);
        Assert.False(missing.IsTemporarilyUnavailable);

        // Dispatcharr failure (e.g. HTTP 500 or integer streams error): TemporarilyUnavailable, IsAllowed == false.
        fakeClient.SingleChannelException = new DispatcharrClientException("upstream failed", HttpStatusCode.BadGateway);
        var failed = await service.ResolveFreshAsync("boxd", list, 42);
        Assert.Equal(ProviderResolutionStatus.TemporarilyUnavailable, failed.Status);
        Assert.False(failed.IsAllowed);
        Assert.True(failed.IsTemporarilyUnavailable);
    }

    [Fact]
    public async Task GetAllowedSourceChannelsAsync_CachesPerSnapshotVersionCopiesVersionAndList()
    {
        var backend = CreateBackend("boxd", OwnerProviders);
        var snapshotV1 = Snapshot(
            version: 1,
            Channel(10, 100, (101, 2)),
            Channel(20, 200, (201, 2), (202, 3)),
            Channel(30, 300, (301, 4)));

        var fakeIndex = new StubStreamIndex { Snapshot = snapshotV1 };
        var fakeClient = new StubDispatcharrClient();
        var fakeCopyStore = new StubProviderCopyStore();

        var service = new ProviderChannelResolverService(
            new FileBackendRegistry([backend]),
            fakeIndex,
            fakeClient,
            fakeCopyStore,
            NullLogger<ProviderChannelResolverService>.Instance);

        var listA = List("xtream");
        var listB = List("bluefire", "xtream");
        var listBReversed = List("xtream", "bluefire");

        // Initial compute for listA: only channel 10 resolves (channel 20 lacks copy "201").
        var first = await service.GetAllowedSourceChannelsAsync("boxd", listA);
        Assert.True(first.IndexAvailable);
        Assert.Equal(1, first.SnapshotVersion);
        Assert.Equal([10], first.SourceChannelIds.Order().ToArray());

        // Same snapshot version, copies version, and list -> exact cached instance returned.
        var cachedHit = await service.GetAllowedSourceChannelsAsync("boxd", List("xtream"));
        Assert.Same(first, cachedHit);
        Assert.Same(first.SourceChannelIds, cachedHit.SourceChannelIds);

        // Adding an active copy changes copiesVersion -> cache invalidated, channel 20 now allowed.
        fakeCopyStore.Copies = [ActiveCopy(20, "201", 9020)];
        var afterCopyAdded = await service.GetAllowedSourceChannelsAsync("boxd", listA);
        Assert.NotSame(first, afterCopyAdded);
        Assert.NotEqual(first.CopiesVersion, afterCopyAdded.CopiesVersion);
        Assert.Equal([10, 20], afterCopyAdded.SourceChannelIds.Order().ToArray());

        // Different list orders have distinct cache entries.
        var forListB = await service.GetAllowedSourceChannelsAsync("boxd", listB);
        var forListBReversed = await service.GetAllowedSourceChannelsAsync("boxd", listBReversed);
        Assert.Equal([10, 20, 30], forListB.SourceChannelIds.Order().ToArray());
        Assert.Equal([10, 20, 30], forListBReversed.SourceChannelIds.Order().ToArray());
        Assert.NotSame(forListB, forListBReversed);

        // New snapshot version invalidates cache.
        fakeIndex.Snapshot = Snapshot(
            version: 2,
            Channel(10, 100, (101, 2)),
            Channel(20, 200, (201, 2), (202, 3)),
            Channel(30, 300, (301, 4)),
            Channel(40, 400, (401, 2)));
        var afterSnapshotBump = await service.GetAllowedSourceChannelsAsync("boxd", listA);
        Assert.Equal(2, afterSnapshotBump.SnapshotVersion);
        Assert.Equal([10, 20, 40], afterSnapshotBump.SourceChannelIds.Order().ToArray());

        // Wanted copies expose channel 20 for listA on v2.
        var wanted = await service.GetWantedCopiesAsync("boxd", listA);
        var wantedItem = Assert.Single(wanted);
        Assert.Equal(20, wantedItem.SourceChannelId);
        Assert.Equal("201", wantedItem.StreamKey);
        Assert.Equal<int>([201], wantedItem.OrderedStreamIds);

        // Unavailable snapshot returns empty set with IndexAvailable == false.
        fakeIndex.Snapshot = null;
        var unavailable = await service.GetAllowedSourceChannelsAsync("boxd", listA);
        Assert.False(unavailable.IndexAvailable);
        Assert.Empty(unavailable.SourceChannelIds);
    }

    [Fact]
    public void HasDisallowedStream_FlagsDisallowedUnattributedOrCustomStreams_AllowsReorderAndExtraAllowed()
    {
        var bluefireAndXtream = List("bluefire", "xtream");

        // All streams allowed in list order.
        Assert.False(ProviderChannelResolver.HasDisallowedStream(
            bluefireAndXtream,
            OwnerProviders,
            Channel(10, 100, (101, 4))));

        // Reordered or gained another allowed stream -> still safe.
        Assert.False(ProviderChannelResolver.HasDisallowedStream(
            bluefireAndXtream,
            OwnerProviders,
            Channel(10, 100, (102, 2), (101, 4))));

        // Gained a stream from a provider not on the list -> disallowed.
        Assert.True(ProviderChannelResolver.HasDisallowedStream(
            bluefireAndXtream,
            OwnerProviders,
            Channel(10, 100, (101, 4), (103, 3))));

        // Gained an unattributed (null) or custom (account 1) stream -> disallowed.
        Assert.True(ProviderChannelResolver.HasDisallowedStream(
            List("xtream", "primehub-backup", "bluefire"),
            OwnerProviders,
            Channel(10, 100, (101, 4), (104, null))));
        Assert.True(ProviderChannelResolver.HasDisallowedStream(
            List("xtream", "primehub-backup", "bluefire"),
            OwnerProviders,
            Channel(10, 100, (101, 4), (105, 1))));

        // DenyAll or backend without providers -> fail closed.
        Assert.True(ProviderChannelResolver.HasDisallowedStream(
            ProviderList.DenyAll,
            OwnerProviders,
            Channel(10, 100, (101, 4))));
        Assert.True(ProviderChannelResolver.HasDisallowedStream(
            bluefireAndXtream,
            backendProviders: null,
            Channel(10, 100, (101, 4))));
    }

    private static ProviderList List(params string[] ids) => ProviderList.Create(ids);

    private static ChannelStreamsEntry Channel(int id, double? number, params (int StreamId, int? AccountId)[] streams) =>
        new(
            id,
            number,
            streams.Select(static s => new ChannelStreamRef(s.StreamId, s.AccountId)).ToImmutableArray());

    private static ChannelStreamIndexSnapshot Snapshot(long version, params ChannelStreamsEntry[] channels) =>
        ChannelStreamIndexSnapshot.Create(
            "boxd",
            version,
            BaseUtc,
            channels.ToDictionary(static c => c.ChannelId));

    private static ProviderCopyRecord ActiveCopy(int sourceChannelId, string streamKey, int copyChannelId) =>
        new("boxd", sourceChannelId, streamKey, copyChannelId, ProviderCopyStates.Active, BaseUtc.ToString("O"));

    private static ProviderCopyRecord RetiredCopy(int sourceChannelId, string streamKey, int copyChannelId) =>
        new("boxd", sourceChannelId, streamKey, copyChannelId, ProviderCopyStates.Retired, BaseUtc.ToString("O"));

    private static DispatcharrBackendConfig CreateBackend(string id, IReadOnlyList<DispatcharrProviderConfig>? providers) =>
        new(id, id, "http://127.0.0.1:19191", "dummy.key", ChannelProfileId: 1, Providers: providers);

    private sealed class StubStreamIndex : IChannelStreamIndex
    {
        public ChannelStreamIndexSnapshot? Snapshot { get; set; }

        public event EventHandler<ChannelStreamIndexChangedEventArgs>? SnapshotChanged
        {
            add { }
            remove { }
        }

        public event EventHandler<ChannelStreamIndexRefreshCompletedEventArgs>? RefreshCompleted
        {
            add { }
            remove { }
        }

        public ChannelStreamIndexSnapshot? GetSnapshot(string backendId) => Snapshot;

        public Task<ChannelStreamIndexSnapshot?> GetSnapshotAsync(
            string backendId,
            CancellationToken cancellationToken = default) =>
            Task.FromResult(Snapshot);

        public Task<ChannelStreamIndexRefreshResult> RefreshBackendAsync(
            string backendId,
            CancellationToken cancellationToken = default) =>
            Task.FromResult(new ChannelStreamIndexRefreshResult(Snapshot is not null, Snapshot, null));
    }

    private sealed class StubProviderCopyStore : IProviderCopyStore
    {
        public IReadOnlyList<ProviderCopyRecord> Copies { get; set; } = [];

        public bool HasEnabledUsers { get; set; }

        public int ListCopiesCalls { get; private set; }

        public Task<IReadOnlyList<ProviderCopyRecord>> ListActiveProviderCopiesAsync(
            string backendId,
            CancellationToken cancellationToken = default)
        {
            ListCopiesCalls++;
            return Task.FromResult(Copies);
        }

        public Task<bool> HasEnabledUserWithProviderListAsync(
            string backendId,
            CancellationToken cancellationToken = default) =>
            Task.FromResult(HasEnabledUsers);
    }

    private sealed class StubDispatcharrClient : IDispatcharrClient
    {
        public DispatcharrChannelStreams? SingleChannelResult { get; set; }

        public Exception? SingleChannelException { get; set; }

        public int SingleChannelCalls { get; private set; }

        public Task<DispatcharrChannelStreams?> GetChannelWithStreamsAsync(
            DispatcharrBackendConfig backend,
            int channelId,
            CancellationToken cancellationToken = default)
        {
            SingleChannelCalls++;
            if (SingleChannelException is not null)
            {
                throw SingleChannelException;
            }

            return Task.FromResult(SingleChannelResult);
        }

        public Task<DispatcharrUser?> GetUserByUsernameAsync(DispatcharrBackendConfig backend, string username, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task<DispatcharrUser?> GetUserByIdAsync(DispatcharrBackendConfig backend, int userId, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task<DispatcharrUser> CreateUserAsync(DispatcharrBackendConfig backend, DispatcharrCreateUserRequest request, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task<DispatcharrUser> UpdateUserAsync(DispatcharrBackendConfig backend, int userId, DispatcharrUpdateUserRequest request, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task<string> GenerateApiKeyAsync(DispatcharrBackendConfig backend, int userId, string? fallbackUsername = null, string? fallbackPassword = null, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task RevokeApiKeyAsync(DispatcharrBackendConfig backend, int userId, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task<IReadOnlyList<DispatcharrChannel>> GetChannelsAsync(DispatcharrBackendConfig backend, int profileId, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task<IReadOnlyList<DispatcharrCategory>> GetCategoriesAsync(DispatcharrBackendConfig backend, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task<DispatcharrGridResult> GetGridAsync(DispatcharrBackendConfig backend, DateTimeOffset start, DateTimeOffset end, int profileId, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task<IReadOnlyList<DispatcharrCurrentProgram>> GetCurrentProgramsAsync(DispatcharrBackendConfig backend, IReadOnlyList<string>? channelUuids = null, IReadOnlyList<int>? epgDataIds = null, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task<DispatcharrLogoResult?> GetLogoAsync(DispatcharrBackendConfig backend, int logoId, CancellationToken cancellationToken = default) => throw new NotSupportedException();
    }
}
