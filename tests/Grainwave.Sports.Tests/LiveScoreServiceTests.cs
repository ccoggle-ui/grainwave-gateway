// SPDX-License-Identifier: AGPL-3.0-or-later
// Ported from JellyLive (owner-authored, relicensed by the author).
//
// Omitted from the source suite: TenLiveRefreshes_NeverTriggerGameIndexRebuildOrGuideQueries.
// It drives the Jellyfin GameIndex/ChannelIndex/ILibraryManager stack (Engine/Sports/GameIndex.cs),
// which the gateway replaces with the Dispatcharr game index (todo 28); it never exercised
// LiveScoreService's own behaviour, only that the refresh path leaves the index untouched.
//
// Retargets: PluginConfiguration became SportsOptions (configProvider -> optionsProvider), and the
// guide-side fakes (GameSourceChannel/GameProgramme) became the ChannelGame records that the ported
// ScheduleCatalog accepts. Every assertion is unchanged.

using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace Grainwave.Sports.Tests;

public sealed class LiveScoreServiceTests : IDisposable
{
    private readonly string _tempDir;

    public LiveScoreServiceTests()
    {
        _tempDir = Path.Combine(Path.GetTempPath(), "grainwave-live-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_tempDir);
    }

    public void Dispose()
    {
        if (Directory.Exists(_tempDir))
        {
            Directory.Delete(_tempDir, recursive: true);
        }
    }

    [Fact]
    public async Task NoWatchWindow_IssuesZeroEspnRequestsAcrossTwoMinutes_AndStopsAfterTwoMinutesOfInactivity()
    {
        var clock = new FakeTimeProvider(new DateTimeOffset(2026, 11, 29, 18, 0, 0, TimeSpan.Zero));
        var now = clock.GetUtcNow().UtcDateTime;
        var handler = new FakeHttpHandler(_ => JsonResponse(BuildScoreboardJson("401001", now, "in", "Q2 8:00", "14", "10")));
        using var leagueService = CreateLeagueService(clock, handler);
        using var catalog = new ScheduleCatalog(leagueService, NullLogger<ScheduleCatalog>.Instance, _tempDir, clock);

        var nba = Leagues.Resolve(new[] { "nba" }).Single();
        var liveGame = MakeScheduledGame("nba", "401001", "LAL @ BOS", now.AddHours(-1), "in", "Q2 8:00", "14", "10");
        PublishSingleDayCatalog(catalog, leagueService, nba, new DateOnly(2026, 11, 29), new[] { liveGame }, now);

        using var liveService = new LiveScoreService(catalog, leagueService, NullLogger<LiveScoreService>.Instance, clock);
        await liveService.StartAsync(CancellationToken.None);

        // No Live calls for 2+ minutes -> 0 ESPN requests.
        clock.Advance(TimeSpan.FromMinutes(2));
        await liveService.WaitForPendingRefreshAsync().WaitAsync(TimeSpan.FromSeconds(5));
        clock.Advance(TimeSpan.FromSeconds(30));
        await liveService.WaitForPendingRefreshAsync().WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal(0, handler.RequestCount);
        Assert.False(liveService.IsDemandActive);

        // One Live call activates demand for < 2 min: ticks at +30s, +60s, +90s refresh (3 fetches);
        // at +120s (2 min elapsed) demand expires -> +120s and +150s issue 0 requests.
        var initial = liveService.GetLiveState();
        Assert.NotNull(initial);
        Assert.True(liveService.IsDemandActive);
        Assert.Equal(0, handler.RequestCount);

        clock.Advance(TimeSpan.FromSeconds(30));
        await liveService.WaitForPendingRefreshAsync().WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal(1, handler.RequestCount);

        clock.Advance(TimeSpan.FromSeconds(30));
        await liveService.WaitForPendingRefreshAsync().WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal(2, handler.RequestCount);

        clock.Advance(TimeSpan.FromSeconds(30));
        await liveService.WaitForPendingRefreshAsync().WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal(3, handler.RequestCount);

        // Non-demand read does not extend demand window.
        _ = liveService.GetLiveState(recordDemand: false);

        clock.Advance(TimeSpan.FromSeconds(30)); // 120s since last demand -> inactive
        await liveService.WaitForPendingRefreshAsync().WaitAsync(TimeSpan.FromSeconds(5));
        Assert.False(liveService.IsDemandActive);
        Assert.Equal(3, handler.RequestCount);

        clock.Advance(TimeSpan.FromMinutes(2));
        await liveService.WaitForPendingRefreshAsync().WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal(3, handler.RequestCount);

        await liveService.StopAsync(CancellationToken.None);
    }

    [Fact]
    public async Task ActiveDemand_SingleRefreshPerLeaguePer30s_Bypasses10MinTtl_AndAvoidsOverlappingPasses()
    {
        var clock = new FakeTimeProvider(new DateTimeOffset(2026, 11, 29, 18, 0, 0, TimeSpan.Zero));
        var now = clock.GetUtcNow().UtcDateTime;
        var awayScore = "20";
        var homeScore = "18";
        var detail = "Q1 3:00";

        var handler = new FakeHttpHandler((_, _) =>
            Task.FromResult(JsonResponse(BuildScoreboardJson(
                "402001",
                now,
                "in",
                Volatile.Read(ref detail),
                Volatile.Read(ref awayScore),
                Volatile.Read(ref homeScore)))));

        using var leagueService = CreateLeagueService(clock, handler);
        using var catalog = new ScheduleCatalog(leagueService, NullLogger<ScheduleCatalog>.Instance, _tempDir, clock);

        var nba = Leagues.Resolve(new[] { "nba" }).Single();
        // Two live NBA games on the same Eastern day -> must deduplicate to 1 NBA request per tick.
        var g1 = MakeScheduledGame("nba", "402001", "LAL @ BOS", now.AddHours(-1), "in", "Q1 5:00", "10", "12");
        var g2 = MakeScheduledGame("nba", "402002", "MIA @ NYK", now.AddMinutes(-30), "in", "Q1 8:00", "6", "4");
        PublishSingleDayCatalog(catalog, leagueService, nba, new DateOnly(2026, 11, 29), new[] { g1, g2 }, now);

        using var liveService = new LiveScoreService(catalog, leagueService, NullLogger<LiveScoreService>.Instance, clock);
        await liveService.StartAsync(CancellationToken.None);

        // Multiple Live calls inside the first 30s interval produce identical ETags and 0 fetches before tick.
        var s1 = liveService.GetLiveState()!;
        clock.Advance(TimeSpan.FromSeconds(10));
        var s2 = liveService.GetLiveState()!;
        clock.Advance(TimeSpan.FromSeconds(10));
        var s3 = liveService.GetLiveState()!;
        Assert.Equal(s1.Token, s2.Token);
        Assert.Equal(s1.Token, s3.Token);
        Assert.Equal(0, handler.RequestCount);

        // Advance to t=30s -> exactly 1 fetch for NBA.
        clock.Advance(TimeSpan.FromSeconds(10));
        await liveService.WaitForPendingRefreshAsync().WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal(1, handler.RequestCount);

        var afterTick1 = liveService.GetLiveState()!;
        Assert.NotEqual(s1.Token, afterTick1.Token);
        var updatedG1 = Assert.Single(afterTick1.Games, g => g.Id == "espn:402001");
        Assert.Equal("20", updatedG1.AwayScore);
        Assert.Equal("18", updatedG1.HomeScore);
        Assert.Equal("Q1 3:00", updatedG1.Detail);

        // Same scores on next read -> identical ETag (304).
        clock.Advance(TimeSpan.FromSeconds(5)); // t=35s
        var repeatRead = liveService.GetLiveState()!;
        Assert.Equal(afterTick1.Token, repeatRead.Token);
        var tick1CompletedUtc = liveService.LastRefreshCompletedUtc;
        Assert.Equal(now.AddSeconds(30), liveService.LastRefreshStartUtc);
        Assert.Equal(now.AddSeconds(30), tick1CompletedUtc);

        // Advance to t=59.5s, drain the full 60/min bucket, and queue 35 interactive blockers ahead of tick 2 (t=60s).
        // Offsetting bucket refills to .5s boundaries prevents tick-2/tick-3 timer collisions at whole seconds,
        // and stepping 1s per filler keeps tick 2 queued until t=95.5s without hitting the 6s HTTP timeout.
        clock.Advance(TimeSpan.FromSeconds(24.5)); // t=59.5s
        for (var i = 0; i < 60; i++)
        {
            var drain = await leagueService.SendBudgetedGetAsync("mlb", $"/drain/{i}", CancellationToken.None);
            Assert.True(drain.IsSuccess);
        }

        var aheadFillers = Enumerable.Range(0, 35)
            .Select(i => leagueService.SendBudgetedGetAsync("mlb", $"/ahead/{i}", CancellationToken.None))
            .ToArray();
        Assert.All(aheadFillers, f => Assert.False(f.IsCompleted));

        // Tick 2 at t=60.0s (within 10-min TTL!) bypasses fresh cache via forceFresh: true and queues behind all 35 fillers.
        Volatile.Write(ref awayScore, "24");
        Volatile.Write(ref detail, "Q1 1:15");
        clock.Advance(TimeSpan.FromSeconds(0.5)); // t=60.0s

        var tick2PendingTask = liveService.WaitForPendingRefreshAsync();
        Assert.False(tick2PendingTask.IsCompleted);
        Assert.Equal(now.AddSeconds(60), liveService.LastRefreshStartUtc);
        Assert.Equal(tick1CompletedUtc, liveService.LastRefreshCompletedUtc);
        Assert.Equal(1, handler.RequestUrls.Count(u => u.Contains("/basketball/nba/", StringComparison.Ordinal)));

        // Advance to t=60.5s (filler 0) and then 1s per filler up to t=89.5s (fillers 1..29).
        clock.Advance(TimeSpan.FromSeconds(0.5)); // t=60.5s
        Assert.True((await aheadFillers[0].WaitAsync(TimeSpan.FromSeconds(5))).IsSuccess);
        for (var i = 1; i <= 29; i++)
        {
            clock.Advance(TimeSpan.FromSeconds(1));
            Assert.True((await aheadFillers[i].WaitAsync(TimeSpan.FromSeconds(5))).IsSuccess);
        }

        Assert.False(tick2PendingTask.IsCompleted);
        Assert.Same(tick2PendingTask, liveService.WaitForPendingRefreshAsync());
        Assert.Equal(1, handler.RequestUrls.Count(u => u.Contains("/basketball/nba/", StringComparison.Ordinal)));

        // Keep demand alive and step into tick 3 (t=90.0s): tick 3 must NOT start an overlapping pass
        // (nor update LastRefreshStartUtc, replace WaitForPendingRefreshAsync, or queue a deferred NBA call).
        _ = liveService.GetLiveState();
        clock.Advance(TimeSpan.FromSeconds(0.5)); // t=90.0s (tick 3 fires while fillers 30..34 remain ahead of tick 2)
        Assert.False(tick2PendingTask.IsCompleted);
        Assert.Same(tick2PendingTask, liveService.WaitForPendingRefreshAsync());
        Assert.Equal(now.AddSeconds(60), liveService.LastRefreshStartUtc);
        Assert.Equal(tick1CompletedUtc, liveService.LastRefreshCompletedUtc);
        Assert.Equal(1, handler.RequestUrls.Count(u => u.Contains("/basketball/nba/", StringComparison.Ordinal)));

        // Release remaining fillers 30..34 (t=90.5s..t=94.5s); tick 2 is still queued until t=95.5s.
        clock.Advance(TimeSpan.FromSeconds(0.5)); // t=90.5s
        Assert.True((await aheadFillers[30].WaitAsync(TimeSpan.FromSeconds(5))).IsSuccess);
        for (var i = 31; i <= 34; i++)
        {
            clock.Advance(TimeSpan.FromSeconds(1));
            Assert.True((await aheadFillers[i].WaitAsync(TimeSpan.FromSeconds(5))).IsSuccess);
        }

        Assert.False(tick2PendingTask.IsCompleted);
        Assert.Equal(1, handler.RequestUrls.Count(u => u.Contains("/basketball/nba/", StringComparison.Ordinal)));

        // Release tick 2 at t=95.5s and await its exact completion.
        clock.Advance(TimeSpan.FromSeconds(1)); // t=95.5s
        await tick2PendingTask.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal(now.AddSeconds(60), liveService.LastRefreshStartUtc);
        Assert.Equal(now.AddSeconds(95.5), liveService.LastRefreshCompletedUtc);
        Assert.Equal(2, handler.RequestUrls.Count(u => u.Contains("/basketball/nba/", StringComparison.Ordinal)));
        Assert.Equal(1 + 60 + 35 + 1, handler.RequestCount);

        var afterTick2 = liveService.GetLiveState()!;
        Assert.NotEqual(afterTick1.Token, afterTick2.Token);
        Assert.Equal("24", Assert.Single(afterTick2.Games, g => g.Id == "espn:402001").AwayScore);
        Assert.Equal("Q1 1:15", Assert.Single(afterTick2.Games, g => g.Id == "espn:402001").Detail);

        // Distinguish "no second pass started" from "no HTTP budget": at t=96.5s the next refilled token
        // is immediately available to a new request without advancing the clock further (no phantom
        // tick-3 request was queued ahead of it), and advancing up to t=119.0s drains nothing further.
        clock.Advance(TimeSpan.FromSeconds(1)); // t=96.5s
        var probeRes = await leagueService
            .SendBudgetedGetAsync("mlb", "/budget-probe", CancellationToken.None)
            .WaitAsync(TimeSpan.FromSeconds(5));
        Assert.True(probeRes.IsSuccess);
        Assert.Equal(1 + 60 + 35 + 1 + 1, handler.RequestCount);

        clock.Advance(TimeSpan.FromSeconds(22.5)); // t=119.0s (just before tick 4 at t=120.0s)
        Assert.True(liveService.WaitForPendingRefreshAsync().IsCompleted);
        Assert.Equal(now.AddSeconds(60), liveService.LastRefreshStartUtc);
        Assert.Equal(now.AddSeconds(95.5), liveService.LastRefreshCompletedUtc);
        Assert.Equal(2, handler.RequestUrls.Count(u => u.Contains("/basketball/nba/", StringComparison.Ordinal)));
        Assert.Equal(1 + 60 + 35 + 1 + 1, handler.RequestCount);

        // Post-release progress: tick 4 at t=120s runs cleanly and refreshes live state again.
        Volatile.Write(ref awayScore, "28");
        Volatile.Write(ref detail, "Q1 0:30");
        clock.Advance(TimeSpan.FromSeconds(1)); // t=120s
        await liveService.WaitForPendingRefreshAsync().WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal(now.AddSeconds(120), liveService.LastRefreshStartUtc);
        Assert.Equal(now.AddSeconds(120), liveService.LastRefreshCompletedUtc);
        Assert.Equal(3, handler.RequestUrls.Count(u => u.Contains("/basketball/nba/", StringComparison.Ordinal)));

        var afterTick4 = liveService.GetLiveState()!;
        Assert.NotEqual(afterTick2.Token, afterTick4.Token);
        Assert.Equal("28", Assert.Single(afterTick4.Games, g => g.Id == "espn:402001").AwayScore);
        Assert.Equal("Q1 0:30", Assert.Single(afterTick4.Games, g => g.Id == "espn:402001").Detail);

        await liveService.StopAsync(CancellationToken.None);
    }

    [Fact]
    public async Task EligibleFiltering_RespectsInProgressAnd15MinBounds_ExcludesSyntheticOtherDisabled_AndUsesGameEasternDate()
    {
        // 2026-11-30 05:30Z = 2026-11-30 00:30 EST; a late-night NBA game starting 03:30Z (Nov 29 22:30 EST)
        // belongs to scoreboard date 20261129, not 20261130.
        var clock = new FakeTimeProvider(new DateTimeOffset(2026, 11, 30, 5, 30, 0, TimeSpan.Zero));
        var now = clock.GetUtcNow().UtcDateTime;
        var config = new SportsOptions
        {
            EnableEspnEnrichment = true,
            EspnDisabledLeagues = new List<string> { "mlb" },
        };

        var handler = new FakeHttpHandler(req =>
        {
            var url = req.RequestUri!.ToString();
            if (url.Contains("/basketball/nba/", StringComparison.Ordinal))
            {
                return JsonResponse(BuildScoreboardJson("403001", now.AddHours(-2), "post", "Final", "112", "105", awayWinner: true, homeWinner: false));
            }

            return JsonResponse("""{"events":[]}""");
        });

        using var leagueService = CreateLeagueService(clock, handler, config);
        using var catalog = new ScheduleCatalog(leagueService, NullLogger<ScheduleCatalog>.Instance, _tempDir, clock, () => config);

        var nba = Leagues.Resolve(new[] { "nba" }).Single();
        var nhl = Leagues.Resolve(new[] { "nhl" }).Single();
        var nfl = Leagues.Resolve(new[] { "nfl" }).Single();
        var mlb = Leagues.Resolve(new[] { "mlb" }).Single();

        // 1. Eligible "in" NBA game (cross-midnight Nov 29 ET) -> fetches nba 20261129.
        var nbaIn = MakeScheduledGame("nba", "403001", "LAL @ LAC", now.AddHours(-2), "in", "Q4 0:45", "108", "105");
        // 2. Eligible "pre" NHL game starting in 10 min -> fetches nhl 20261130.
        var nhlSoon = MakeScheduledGame("nhl", "403002", "TOR @ VAN", now.AddMinutes(10), "pre", "12:40 AM EST", null, null);
        // 3. Too-far "pre" NFL game starting in 30 min -> NOT eligible (no nfl fetch).
        var nflLater = MakeScheduledGame("nfl", "403003", "KC @ DEN", now.AddMinutes(30), "pre", "1:00 AM EST", null, null);
        // 4. Yesterday "post" NFL game (no EndUtc, not observed live) -> NOT eligible.
        var nflYesterdayPost = MakeScheduledGame("nfl", "403004", "BUF @ MIA", now.AddHours(-24), "post", "Final", "27", "20", true, false);
        // 5. Postponed/canceled NFL games starting in 5 min -> NOT eligible.
        var nflPostponed = MakeScheduledGame("nfl", "403005", "NYJ @ NE", now.AddMinutes(5), "postponed", "Postponed", null, null);
        var nflCanceled = MakeScheduledGame("nfl", "403006", "CLE @ BAL", now.AddMinutes(5), "canceled", "Canceled", null, null);
        // 6. Disabled league ("mlb") starting in 5 min -> tuple present if matched, but 0 ESPN fetches for mlb.
        var mlbDisabled = MakeScheduledGame("mlb", "403007", "NYY @ BOS", now.AddMinutes(5), "pre", "Soon", null, null);

        var nhlRecentlyEnded = MakeScheduledGame("nhl", "403008", "EDM @ CGY", now.AddHours(-3), "post", "Final", "4", "2", true, false);
        var channelGames = new[]
        {
            // Synthetic t: NFL game starting in 5 min (unmatched to ESPN) -> must NOT trigger nfl ESPN refresh.
            MakeChannelGame("t:nfl-synthetic", "nfl", "Dallas Cowboys at Philadelphia Eagles", "Dallas Cowboys", "Philadelphia Eagles", "701", "NFL | Event 01", now.AddMinutes(5), now.AddHours(3)),
            // "Other" sport F1 event starting in 5 min -> must NOT trigger any ESPN refresh.
            MakeChannelGame("t:f1-synthetic", "f1", "Las Vegas Grand Prix", null, null, "702", "F1 | Grand Prix", now.AddMinutes(5), now.AddHours(2)),
            // Matched NHL game whose guide EndUtc was 10 min ago -> eligible via ended-within-15m.
            MakeChannelGame("t:nhl-synthetic", "nhl", "EDM at CGY", "EDM", "CGY", "703", "NHL | EDM/CGY", now.AddHours(-3), now.AddMinutes(-10)),
        };

        var window = new EspnWindowResult(
            new[]
            {
                new EspnDayResult(nba, string.Empty, new DateOnly(2026, 11, 29), EspnFetchStatus.Ok, new[] { nbaIn }, now),
                new EspnDayResult(nhl, string.Empty, new DateOnly(2026, 11, 30), EspnFetchStatus.Ok, new[] { nhlSoon, nhlRecentlyEnded }, now),
                new EspnDayResult(nfl, string.Empty, new DateOnly(2026, 11, 30), EspnFetchStatus.Ok, new[] { nflLater, nflPostponed, nflCanceled }, now),
                new EspnDayResult(nfl, string.Empty, new DateOnly(2026, 11, 29), EspnFetchStatus.Ok, new[] { nflYesterdayPost }, now),
                new EspnDayResult(mlb, string.Empty, new DateOnly(2026, 11, 30), EspnFetchStatus.Ok, new[] { mlbDisabled }, now),
            },
            PriorityTimedOut: false,
            leagueService.GetHealth());

        using var liveService = new LiveScoreService(catalog, leagueService, NullLogger<LiveScoreService>.Instance, clock, () => config);
        // Before catalog build -> null.
        Assert.Null(liveService.GetLiveState());

        catalog.PublishBuild(channelGames, window, now);
        await liveService.StartAsync(CancellationToken.None);

        var initial = liveService.GetLiveState()!;
        var initialIds = initial.Games.Select(g => g.Id).ToHashSet(StringComparer.Ordinal);
        Assert.Contains("espn:403001", initialIds); // in
        Assert.Contains("espn:403002", initialIds); // pre +10m
        Assert.Contains("espn:403008", initialIds); // post EndUtc -10m
        Assert.DoesNotContain("espn:403003", initialIds); // pre +30m
        Assert.DoesNotContain("espn:403004", initialIds); // old post
        Assert.DoesNotContain("espn:403005", initialIds); // postponed
        Assert.DoesNotContain("espn:403006", initialIds); // canceled

        clock.Advance(TimeSpan.FromSeconds(30));
        await liveService.WaitForPendingRefreshAsync().WaitAsync(TimeSpan.FromSeconds(5));

        // Only nba (20261129) and nhl (20261129 for recently ended + 20261130 for starting soon) were fetched;
        // nfl (synthetic t: / postponed / canceled / +30m / yesterday), mlb (disabled), and F1 (other) had 0 fetches.
        Assert.Equal(3, handler.RequestCount);
        Assert.Contains(handler.RequestUrls, u => u.Contains("/basketball/nba/scoreboard?dates=20261129", StringComparison.Ordinal));
        Assert.Contains(handler.RequestUrls, u => u.Contains("/hockey/nhl/scoreboard?dates=20261129", StringComparison.Ordinal));
        Assert.Contains(handler.RequestUrls, u => u.Contains("/hockey/nhl/scoreboard?dates=20261130", StringComparison.Ordinal));
        Assert.DoesNotContain(handler.RequestUrls, u => u.Contains("/football/nfl/", StringComparison.Ordinal));
        Assert.DoesNotContain(handler.RequestUrls, u => u.Contains("/baseball/mlb/", StringComparison.Ordinal));

        // espn:403001 transitioned from "in" to "post" (with EndUtc == null) at t=30s -> stays in Live for 15 min with winners!
        var afterFinal = liveService.GetLiveState()!;
        var finalTuple = Assert.Single(afterFinal.Games, g => g.Id == "espn:403001");
        Assert.Equal("post", finalTuple.State);
        Assert.Equal("112", finalTuple.AwayScore);
        Assert.Equal("105", finalTuple.HomeScore);
        Assert.True(finalTuple.AwayWinner);
        Assert.False(finalTuple.HomeWinner);

        // Advance 16 minutes -> both espn:403001 (observed ended 16m ago) and espn:403008 (EndUtc 26m ago) drop out!
        clock.Advance(TimeSpan.FromMinutes(16));
        var afterWindow = liveService.GetLiveState()!;
        Assert.DoesNotContain(afterWindow.Games, g => g.Id == "espn:403001");
        Assert.DoesNotContain(afterWindow.Games, g => g.Id == "espn:403008");

        // Disable ESPN globally -> subsequent tick issues 0 HTTP calls.
        config.EnableEspnEnrichment = false;
        var countBeforeDisable = handler.RequestCount;
        clock.Advance(TimeSpan.FromSeconds(30));
        await liveService.WaitForPendingRefreshAsync().WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal(countBeforeDisable, handler.RequestCount);

        await liveService.StopAsync(CancellationToken.None);
    }

    [Fact]
    public async Task RateLimit429_PreservesLastGoodLiveStates_AndHonoursRetryAfter()
    {
        var clock = new FakeTimeProvider(new DateTimeOffset(2026, 11, 29, 18, 0, 0, TimeSpan.Zero));
        var now = clock.GetUtcNow().UtcDateTime;
        var phase = 0;

        var handler = new FakeHttpHandler(_ =>
        {
            if (phase == 0)
            {
                return JsonResponse(BuildScoreboardJson("404001", now.AddHours(-1), "in", "Q2 5:00", "10", "7"));
            }

            if (phase == 1)
            {
                var resp = new HttpResponseMessage(HttpStatusCode.TooManyRequests);
                resp.Headers.RetryAfter = new RetryConditionHeaderValue(TimeSpan.FromSeconds(45));
                return resp;
            }

            return JsonResponse(BuildScoreboardJson("404001", now.AddHours(-1), "in", "Q2 1:20", "17", "7"));
        });

        using var leagueService = CreateLeagueService(clock, handler);
        using var catalog = new ScheduleCatalog(leagueService, NullLogger<ScheduleCatalog>.Instance, _tempDir, clock);

        var nfl = Leagues.Resolve(new[] { "nfl" }).Single();
        var initialGame = MakeScheduledGame("nfl", "404001", "BUF @ KC", now.AddHours(-1), "in", "Q1 0:00", "3", "7");
        PublishSingleDayCatalog(catalog, leagueService, nfl, new DateOnly(2026, 11, 29), new[] { initialGame }, now);

        using var liveService = new LiveScoreService(catalog, leagueService, NullLogger<LiveScoreService>.Instance, clock);
        await liveService.StartAsync(CancellationToken.None);

        _ = liveService.GetLiveState();

        // t=30s: good live score arrives (10-7).
        clock.Advance(TimeSpan.FromSeconds(30));
        await liveService.WaitForPendingRefreshAsync().WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal(1, handler.RequestCount);
        var goodSnap = liveService.GetLiveState()!;
        var goodGame = Assert.Single(goodSnap.Games);
        Assert.Equal("10", goodGame.AwayScore);
        Assert.Equal("7", goodGame.HomeScore);
        Assert.Equal("Q2 5:00", goodGame.Detail);

        // t=60s: 429 with Retry-After: 45s (suspended until t=105s) -> last good state (10-7) and ETag preserved.
        phase = 1;
        clock.Advance(TimeSpan.FromSeconds(30));
        await liveService.WaitForPendingRefreshAsync().WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal(2, handler.RequestCount);
        var during429Snap = liveService.GetLiveState()!;
        Assert.Equal(goodSnap.Token, during429Snap.Token);
        Assert.Equal("10", Assert.Single(during429Snap.Games).AwayScore);

        // t=90s: still within Retry-After (90s < 105s) -> 0 HTTP requests, state still preserved.
        phase = 2;
        clock.Advance(TimeSpan.FromSeconds(30));
        await liveService.WaitForPendingRefreshAsync().WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal(2, handler.RequestCount);
        Assert.Equal("10", Assert.Single(liveService.GetLiveState()!.Games).AwayScore);

        // t=120s: Retry-After expired (120s >= 105s) -> 1 HTTP request fetches updated score (17-7).
        clock.Advance(TimeSpan.FromSeconds(30));
        await liveService.WaitForPendingRefreshAsync().WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal(3, handler.RequestCount);
        var recoveredSnap = liveService.GetLiveState()!;
        Assert.NotEqual(goodSnap.Token, recoveredSnap.Token);
        var recoveredGame = Assert.Single(recoveredSnap.Games);
        Assert.Equal("17", recoveredGame.AwayScore);
        Assert.Equal("Q2 1:20", recoveredGame.Detail);

        await liveService.StopAsync(CancellationToken.None);
    }

    [Fact]
    public async Task StopAndDispose_CancelInFlightRefreshCleanly_AndPreventFurtherFetches()
    {
        var clock = new FakeTimeProvider(new DateTimeOffset(2026, 11, 29, 18, 0, 0, TimeSpan.Zero));
        var now = clock.GetUtcNow().UtcDateTime;
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var canceledObserved = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        var handler = new FakeHttpHandler(async (_, ct) =>
        {
            entered.TrySetResult();
            try
            {
                await Task.Delay(Timeout.InfiniteTimeSpan, ct).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                canceledObserved.TrySetResult();
                throw;
            }

            return JsonResponse("""{"events":[]}""");
        });

        using var leagueService = CreateLeagueService(clock, handler);
        using var catalog = new ScheduleCatalog(leagueService, NullLogger<ScheduleCatalog>.Instance, _tempDir, clock);

        var nba = Leagues.Resolve(new[] { "nba" }).Single();
        var liveGame = MakeScheduledGame("nba", "406001", "LAL @ BOS", now.AddHours(-1), "in", "Q2 4:00", "40", "42");
        PublishSingleDayCatalog(catalog, leagueService, nba, new DateOnly(2026, 11, 29), new[] { liveGame }, now);

        var liveService = new LiveScoreService(catalog, leagueService, NullLogger<LiveScoreService>.Instance, clock);
        await liveService.StartAsync(CancellationToken.None);
        _ = liveService.GetLiveState();

        clock.Advance(TimeSpan.FromSeconds(30));
        await entered.Task.WaitAsync(TimeSpan.FromSeconds(5));

        await liveService.StopAsync(CancellationToken.None).WaitAsync(TimeSpan.FromSeconds(5));
        await canceledObserved.Task.WaitAsync(TimeSpan.FromSeconds(5));
        await liveService.WaitForPendingRefreshAsync().WaitAsync(TimeSpan.FromSeconds(5));

        // Timer stopped -> advancing clock issues 0 new requests.
        var countAtStop = handler.RequestCount;
        clock.Advance(TimeSpan.FromMinutes(1));
        Assert.Equal(countAtStop, handler.RequestCount);

        liveService.Dispose();
        liveService.Dispose();
        Assert.Throws<ObjectDisposedException>(() => liveService.GetLiveState());
    }

    private static void PublishSingleDayCatalog(
        ScheduleCatalog catalog,
        LeagueScheduleService leagueService,
        League league,
        DateOnly date,
        IReadOnlyList<ScheduledGame> games,
        DateTime nowUtc)
    {
        var window = new EspnWindowResult(
            new[] { new EspnDayResult(league, string.Empty, date, EspnFetchStatus.Ok, games, nowUtc) },
            PriorityTimedOut: false,
            leagueService.GetHealth());
        catalog.PublishBuild(Array.Empty<ChannelGame>(), window, nowUtc);
    }

    private static ChannelGame MakeChannelGame(
        string id,
        string league,
        string title,
        string? awayTeam,
        string? homeTeam,
        string number,
        string channelName,
        DateTime airStartUtc,
        DateTime airEndUtc)
        => new(
            Id: id,
            League: league,
            Title: title,
            StartUtc: airStartUtc,
            EndUtc: airEndUtc,
            AwayTeam: awayTeam,
            HomeTeam: homeTeam,
            Channels: new[]
            {
                new ChannelGameChannel(
                    ChannelId: id + "-channel",
                    Number: number,
                    Name: channelName,
                    Source: "linear",
                    Title: title,
                    AirStartUtc: airStartUtc,
                    AirEndUtc: airEndUtc,
                    Group: "Live Sports"),
            });

    private static ScheduledGame MakeScheduledGame(
        string leagueId,
        string eventId,
        string label,
        DateTime startUtc,
        string state,
        string? detail,
        string? awayScore,
        string? homeScore,
        bool? awayWinner = null,
        bool? homeWinner = null)
    {
        var parts = label.Split(" @ ", StringSplitOptions.TrimEntries);
        var awayAbbr = parts.Length > 0 ? parts[0] : "AWY";
        var homeAbbr = parts.Length > 1 ? parts[1] : "HME";
        return new ScheduledGame(
            leagueId,
            label,
            startUtc,
            new[] { awayAbbr.ToLowerInvariant() },
            new[] { homeAbbr.ToLowerInvariant() },
            eventId,
            new ScheduledTeam("10", awayAbbr + " Team", awayAbbr, Score: awayScore, Winner: awayWinner),
            new ScheduledTeam("20", homeAbbr + " Team", homeAbbr, Score: homeScore, Winner: homeWinner),
            State: state,
            Detail: detail);
    }

    private static string BuildScoreboardJson(
        string eventId,
        DateTime startUtc,
        string state,
        string detail,
        string awayScore,
        string homeScore,
        bool? awayWinner = null,
        bool? homeWinner = null)
    {
        var awayWinnerProp = awayWinner.HasValue ? $", \"winner\": {(awayWinner.Value ? "true" : "false")}" : string.Empty;
        var homeWinnerProp = homeWinner.HasValue ? $", \"winner\": {(homeWinner.Value ? "true" : "false")}" : string.Empty;
        return $$"""
            {
              "events": [
                {
                  "id": "{{eventId}}",
                  "date": "{{startUtc:yyyy-MM-ddTHH:mm:ssZ}}",
                  "shortName": "AWY @ HME",
                  "status": {
                    "type": {
                      "state": "{{state}}",
                      "shortDetail": "{{detail}}"
                    }
                  },
                  "competitions": [
                    {
                      "competitors": [
                        {
                          "homeAway": "away",
                          "score": "{{awayScore}}"{{awayWinnerProp}},
                          "team": { "id": "10", "abbreviation": "AWY", "displayName": "AWY Team" }
                        },
                        {
                          "homeAway": "home",
                          "score": "{{homeScore}}"{{homeWinnerProp}},
                          "team": { "id": "20", "abbreviation": "HME", "displayName": "HME Team" }
                        }
                      ]
                    }
                  ]
                }
              ]
            }
            """;
    }

    private static LeagueScheduleService CreateLeagueService(
        FakeTimeProvider clock,
        FakeHttpHandler handler,
        SportsOptions? options = null)
    {
        var effective = options ?? new SportsOptions();
        return new LeagueScheduleService(
            new HandlerHttpClientFactory(handler),
            NullLogger<LeagueScheduleService>.Instance,
            scoreboardBaseUrl: "https://espn.test",
            timeProvider: clock,
            optionsProvider: () => effective);
    }

    private static HttpResponseMessage JsonResponse(string json)
        => new(HttpStatusCode.OK)
        {
            Content = new StringContent(json, Encoding.UTF8, "application/json"),
        };

    private sealed class HandlerHttpClientFactory : IHttpClientFactory
    {
        private readonly FakeHttpHandler _handler;

        public HandlerHttpClientFactory(FakeHttpHandler handler)
        {
            _handler = handler;
        }

        public HttpClient CreateClient(string name) => new(_handler, disposeHandler: false);
    }

    private sealed class FakeHttpHandler : HttpMessageHandler
    {
        private readonly Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> _responder;
        private int _requestCount;

        public FakeHttpHandler(Func<HttpRequestMessage, HttpResponseMessage> syncResponder)
            : this((req, _) => Task.FromResult(syncResponder(req)))
        {
        }

        public FakeHttpHandler(Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> asyncResponder)
        {
            _responder = asyncResponder;
        }

        public int RequestCount => Volatile.Read(ref _requestCount);

        public ConcurrentQueue<string> RequestUrls { get; } = new();

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Interlocked.Increment(ref _requestCount);
            if (request.RequestUri is not null)
            {
                RequestUrls.Enqueue(request.RequestUri.ToString());
            }

            return _responder(request, cancellationToken);
        }
    }

    private sealed class FakeTimeProvider : TimeProvider
    {
        private readonly object _gate = new();
        private readonly List<FakeTimer> _timers = new();
        private DateTimeOffset _utcNow;

        public FakeTimeProvider(DateTimeOffset startUtc)
        {
            _utcNow = startUtc.ToUniversalTime();
        }

        public override DateTimeOffset GetUtcNow()
        {
            lock (_gate)
            {
                return _utcNow;
            }
        }

        public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period)
        {
            var timer = new FakeTimer(this, callback, state, dueTime, period);
            lock (_gate)
            {
                _timers.Add(timer);
            }

            return timer;
        }

        public void Advance(TimeSpan delta)
        {
            if (delta < TimeSpan.Zero)
            {
                throw new ArgumentOutOfRangeException(nameof(delta));
            }

            DateTimeOffset target;
            lock (_gate)
            {
                target = _utcNow + delta;
            }

            while (true)
            {
                FakeTimer? next = null;
                DateTimeOffset nextDue = default;
                lock (_gate)
                {
                    foreach (var timer in _timers)
                    {
                        if (!timer.Disposed && timer.DueUtc is { } due && due <= target)
                        {
                            if (next is null || due < nextDue)
                            {
                                next = timer;
                                nextDue = due;
                            }
                        }
                    }

                    if (next is null)
                    {
                        _utcNow = target;
                        break;
                    }

                    _utcNow = nextDue;
                    next.RescheduleOrStopLocked(nextDue);
                }

                next.Invoke();
            }
        }

        private void RemoveTimer(FakeTimer timer)
        {
            lock (_gate)
            {
                _timers.Remove(timer);
            }
        }

        private sealed class FakeTimer : ITimer
        {
            private readonly FakeTimeProvider _owner;
            private readonly TimerCallback _callback;
            private readonly object? _state;
            private TimeSpan _period;

            public FakeTimer(FakeTimeProvider owner, TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period)
            {
                _owner = owner;
                _callback = callback;
                _state = state;
                ApplyScheduleLocked(owner._utcNow, dueTime, period);
            }

            public DateTimeOffset? DueUtc { get; private set; }

            public bool Disposed { get; private set; }

            public bool Change(TimeSpan dueTime, TimeSpan period)
            {
                lock (_owner._gate)
                {
                    if (Disposed)
                    {
                        return false;
                    }

                    ApplyScheduleLocked(_owner._utcNow, dueTime, period);
                    return true;
                }
            }

            public void RescheduleOrStopLocked(DateTimeOffset firedAt)
            {
                if (_period == Timeout.InfiniteTimeSpan || _period <= TimeSpan.Zero)
                {
                    DueUtc = null;
                }
                else
                {
                    DueUtc = firedAt + _period;
                }
            }

            public void Invoke() => _callback(_state);

            public void Dispose()
            {
                lock (_owner._gate)
                {
                    if (Disposed)
                    {
                        return;
                    }

                    Disposed = true;
                    DueUtc = null;
                }

                _owner.RemoveTimer(this);
            }

            public ValueTask DisposeAsync()
            {
                Dispose();
                return ValueTask.CompletedTask;
            }

            private void ApplyScheduleLocked(DateTimeOffset now, TimeSpan dueTime, TimeSpan period)
            {
                _period = period;
                if (dueTime == Timeout.InfiniteTimeSpan)
                {
                    DueUtc = null;
                }
                else if (dueTime <= TimeSpan.Zero)
                {
                    DueUtc = now;
                }
                else
                {
                    DueUtc = now + dueTime;
                }
            }
        }
    }
}
