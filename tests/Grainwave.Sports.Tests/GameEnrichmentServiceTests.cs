// SPDX-License-Identifier: AGPL-3.0-or-later
// Ported from JellyLive (owner-authored, relicensed by the author).
//
// All source cases are ported unchanged; only the Jellyfin config type was replaced by SportsOptions,
// and FindFixturesDir resolves the fixture folder copied into the test output instead of walking
// into the plugin's source tree.

using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace Grainwave.Sports.Tests;

public sealed class GameEnrichmentServiceTests
{
    private static readonly string FixturesDir = FindFixturesDir();

    private const string EmptyPickcenterWithFallbackOddsJson = """
        {
          "injuries": [],
          "pickcenter": [],
          "odds": [
            {
              "provider": { "name": "DraftKings" },
              "details": "COV +135",
              "overUnder": 2.5,
              "pointSpread": { "home": { "close": { "line": "-0.5" } } },
              "moneyline": {
                "away": { "close": { "odds": "+200" } },
                "home": { "close": { "odds": "+135" } }
              }
            }
          ]
        }
        """;

    private const string MeaningfulPickcenterOverOddsJson = """
        {
          "pickcenter": [
            {
              "provider": { "name": "ESPN BET" },
              "details": "KC -3.5",
              "overUnder": 47.5,
              "spread": -3.5,
              "awayTeamOdds": { "moneyLine": 150 },
              "homeTeamOdds": { "moneyLine": -180 }
            }
          ],
          "odds": [
            {
              "provider": { "name": "FallbackBook" },
              "details": "KC -4.0",
              "overUnder": 48.0,
              "spread": -4.0
            }
          ]
        }
        """;

    [Fact]
    public async Task CapturedNbaSummaryFixture_NormalizesInjuriesWithReturnDateAndPickcenterOdds()
    {
        var clock = new FakeTimeProvider(new DateTimeOffset(2026, 11, 30, 22, 0, 0, TimeSpan.Zero));
        var fixtureBytes = File.ReadAllBytes(Path.Combine(FixturesDir, "espn2-summary-nba-401910061.json"));
        var handler = new FakeHttpHandler(_ => new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new ByteArrayContent(fixtureBytes)
            {
                Headers = { ContentType = new MediaTypeHeaderValue("application/json") },
            },
        });

        using var scheduleService = CreateScheduleService(handler, clock);
        var service = new GameEnrichmentService(scheduleService, NullLogger<GameEnrichmentService>.Instance, clock);
        var game = MakeCatalogGame("espn:401910061", "nba", state: "post");

        var result = await service.GetEnrichmentAsync(game);

        Assert.Equal(1, handler.RequestCount);
        Assert.Equal(
            "https://espn.test/apis/site/v2/sports/basketball/nba/summary?event=401910061",
            Assert.Single(handler.RequestUrls));

        Assert.Equal(GameEnrichmentService.StateOk, result.Injuries.State);
        Assert.Equal(clock.GetUtcNow().UtcDateTime, result.Injuries.AsOfUtc);
        Assert.Equal(2, result.Injuries.Teams.Count);

        var hornets = result.Injuries.Teams[0];
        Assert.Equal("30", hornets.EspnId);
        Assert.Equal("Charlotte Hornets", hornets.Name);
        var schroder = hornets.Entries[0];
        Assert.Equal("Dennis Schroder", schroder.Name);
        Assert.Equal("G", schroder.Position);
        Assert.Equal("Out", schroder.Status);
        Assert.Equal("Hamstring", schroder.Type);
        Assert.Equal("Strain", schroder.Detail);
        Assert.Equal("2026-12-12", schroder.ReturnDate);

        var wizards = result.Injuries.Teams[1];
        Assert.Equal("27", wizards.EspnId);
        Assert.Equal("Washington Wizards", wizards.Name);
        Assert.Contains(wizards.Entries, e => e.Name == "Tristan Vukcevic" && e.Detail == "Pinched Nerve" && e.ReturnDate == "2026-12-03");

        Assert.Equal(GameEnrichmentService.StateOk, result.Odds.State);
        Assert.Equal(clock.GetUtcNow().UtcDateTime, result.Odds.AsOfUtc);
        Assert.NotNull(result.Odds.Line);
        Assert.Equal("Draft Kings", result.Odds.Line!.Provider);
        Assert.Equal("CHA -3.5", result.Odds.Line.Details);
        Assert.Equal(213.5, result.Odds.Line.OverUnder);
        Assert.Equal(-3.5, result.Odds.Line.Spread);
        Assert.Equal(130, result.Odds.Line.AwayMoneyline);
        Assert.Equal(-154, result.Odds.Line.HomeMoneyline);
    }

    [Fact]
    public void Parser_PrefersMeaningfulPickcenter_FallsBackToOdds_AndRejectsNonFiniteNumbers()
    {
        var fetched = new DateTime(2026, 11, 30, 22, 0, 0, DateTimeKind.Utc);

        // Meaningful pickcenter[0] wins over odds[0]; absent injuries -> unavailable (not ok).
        Assert.True(GameEnrichmentService.TryParseSummary(
            Encoding.UTF8.GetBytes(MeaningfulPickcenterOverOddsJson),
            fetched,
            out var pickWins));
        Assert.Equal(GameEnrichmentService.StateUnavailable, pickWins.Injuries.State);
        Assert.Null(pickWins.Injuries.AsOfUtc);
        Assert.Empty(pickWins.Injuries.Teams);
        Assert.Equal(GameEnrichmentService.StateOk, pickWins.Odds.State);
        Assert.Equal("ESPN BET", pickWins.Odds.Line!.Provider);
        Assert.Equal(47.5, pickWins.Odds.Line.OverUnder);
        Assert.Equal(-3.5, pickWins.Odds.Line.Spread);
        Assert.Equal(150, pickWins.Odds.Line.AwayMoneyline);
        Assert.Equal(-180, pickWins.Odds.Line.HomeMoneyline);

        // Empty pickcenter[] + populated odds[0] -> ok from odds[0]; explicit empty injuries[] -> ok empty.
        Assert.True(GameEnrichmentService.TryParseSummary(
            Encoding.UTF8.GetBytes(EmptyPickcenterWithFallbackOddsJson),
            fetched,
            out var fallbackWins));
        Assert.Equal(GameEnrichmentService.StateOk, fallbackWins.Injuries.State);
        Assert.Equal(fetched, fallbackWins.Injuries.AsOfUtc);
        Assert.Empty(fallbackWins.Injuries.Teams);
        Assert.Equal(GameEnrichmentService.StateOk, fallbackWins.Odds.State);
        Assert.Equal("DraftKings", fallbackWins.Odds.Line!.Provider);
        Assert.Equal(-0.5, fallbackWins.Odds.Line.Spread);
        Assert.Equal(200, fallbackWins.Odds.Line.AwayMoneyline);
        Assert.Equal(135, fallbackWins.Odds.Line.HomeMoneyline);

        // Both pickcenter[] and odds[] empty -> odds.State == unavailable, Line == null.
        const string bothEmptyJson = """{ "pickcenter": [], "odds": [] }""";
        Assert.True(GameEnrichmentService.TryParseSummary(Encoding.UTF8.GetBytes(bothEmptyJson), fetched, out var bothEmpty));
        Assert.Equal(GameEnrichmentService.StateUnavailable, bothEmpty.Odds.State);
        Assert.Null(bothEmpty.Odds.Line);

        // Team-level empty injury report + status fallback from type.description/name.
        const string teamEmptyAndFallbackStatusJson = """
            {
              "injuries": [
                { "team": { "id": "2", "displayName": "Buffalo Bills" }, "injuries": [] },
                {
                  "team": { "id": "12", "displayName": "Kansas City Chiefs" },
                  "injuries": [
                    {
                      "athlete": { "displayName": "Player One", "position": { "abbreviation": "WR" } },
                      "type": { "name": "INJURY_STATUS_DOUBTFUL", "description": "Doubtful" },
                      "details": { "type": "Ankle", "detail": "Sprain" }
                    }
                  ]
                }
              ]
            }
            """;
        Assert.True(GameEnrichmentService.TryParseSummary(Encoding.UTF8.GetBytes(teamEmptyAndFallbackStatusJson), fetched, out var teamInjuries));
        Assert.Equal(GameEnrichmentService.StateOk, teamInjuries.Injuries.State);
        Assert.Equal(2, teamInjuries.Injuries.Teams.Count);
        Assert.Empty(teamInjuries.Injuries.Teams[0].Entries);
        var p1 = Assert.Single(teamInjuries.Injuries.Teams[1].Entries);
        Assert.Equal("Doubtful", p1.Status);
        Assert.Equal("Ankle", p1.Type);
        Assert.Equal("Sprain", p1.Detail);
        Assert.Null(p1.ReturnDate);

        // Non-meaningful pickcenter[0] (provider only, no finite fields) falls back to odds[0].
        const string nonFinitePickcenterJson = """
            {
              "pickcenter": [
                { "provider": { "name": "EmptyBook" }, "overUnder": "NaN", "spread": 1e309 }
              ],
              "odds": [
                { "provider": { "name": "ValidBook" }, "details": "BUF -2.5", "spread": -2.5 }
              ]
            }
            """;
        Assert.True(GameEnrichmentService.TryParseSummary(Encoding.UTF8.GetBytes(nonFinitePickcenterJson), fetched, out var nonFinite));
        Assert.Equal(GameEnrichmentService.StateOk, nonFinite.Odds.State);
        Assert.Equal("ValidBook", nonFinite.Odds.Line!.Provider);
        Assert.Equal(-2.5, nonFinite.Odds.Line.Spread);
        var serialized = JsonSerializer.Serialize(nonFinite.Odds.Line);
        Assert.Contains("\"Spread\":-2.5", serialized, StringComparison.Ordinal);

        // Non-object root rejected cleanly without throwing.
        Assert.False(GameEnrichmentService.TryParseSummary(Encoding.UTF8.GetBytes("[]"), fetched, out var invalidRoot));
        Assert.Equal(GameEnrichmentService.StateUnavailable, invalidRoot.Injuries.State);
        Assert.Equal(GameEnrichmentService.StateUnavailable, invalidRoot.Odds.State);
    }

    [Fact]
    public async Task InvalidOrNonEspnOrDisabledGames_MakeZeroHttpCalls()
    {
        var clock = new FakeTimeProvider(new DateTimeOffset(2026, 11, 30, 22, 0, 0, TimeSpan.Zero));
        var handler = new FakeHttpHandler(_ => JsonResponse(EmptyPickcenterWithFallbackOddsJson));
        var config = new SportsOptions
        {
            EnableEspnEnrichment = true,
            EspnDisabledLeagues = new List<string> { "nhl" },
        };

        using var scheduleService = CreateScheduleService(handler, clock, config);
        var service = new GameEnrichmentService(scheduleService, NullLogger<GameEnrichmentService>.Instance, clock, () => config);

        var nonEspn = MakeCatalogGame("t:2d0c0f3da847", "nfl");
        var otherSport = MakeCatalogGame("espn:401873094", "f1", sport: "other", kind: "event");
        var pathInjection = MakeCatalogGame("espn:401873094/../other", "nfl");
        var queryInjection = MakeCatalogGame("espn:401873094&evil=1", "nfl");
        var emptyEspn = MakeCatalogGame("espn:", "nfl");
        var untrustedLeague = MakeCatalogGame("espn:401873094", "evil/league");
        var disabledLeague = MakeCatalogGame("espn:401892825", "nhl");

        foreach (var invalid in new[] { nonEspn, otherSport, pathInjection, queryInjection, emptyEspn, untrustedLeague })
        {
            var res = await service.GetEnrichmentAsync(invalid);
            Assert.Equal(GameEnrichmentService.StateUnavailable, res.Injuries.State);
            Assert.Equal(GameEnrichmentService.StateUnavailable, res.Odds.State);
        }

        var disabledRes = await service.GetEnrichmentAsync(disabledLeague);
        Assert.Equal(GameEnrichmentService.StateDisabled, disabledRes.Injuries.State);
        Assert.Equal(GameEnrichmentService.StateDisabled, disabledRes.Odds.State);
        Assert.Equal(0, handler.RequestCount);

        // Cache an enabled NBA game, then disable globally -> disabled takes immediate precedence with 0 extra HTTP.
        var nbaGame = MakeCatalogGame("espn:401910061", "nba");
        var okRes = await service.GetEnrichmentAsync(nbaGame);
        Assert.Equal(GameEnrichmentService.StateOk, okRes.Odds.State);
        Assert.Equal(1, handler.RequestCount);

        config.EnableEspnEnrichment = false;
        var globalDisabledRes = await service.GetEnrichmentAsync(nbaGame);
        Assert.Equal(GameEnrichmentService.StateDisabled, globalDisabledRes.Injuries.State);
        Assert.Equal(GameEnrichmentService.StateDisabled, globalDisabledRes.Odds.State);
        Assert.Equal(1, handler.RequestCount);
    }

    [Fact]
    public async Task FourSecondDeadline_WhenBlockedInTransport_ReturnsUnavailableAt4sAndCancelsHttp()
    {
        var clock = new FakeTimeProvider(new DateTimeOffset(2026, 11, 30, 22, 0, 0, TimeSpan.Zero));
        var handlerEntered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var handlerCanceled = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        var handler = new FakeHttpHandler(async (_, ct) =>
        {
            using var reg = ct.Register(() => handlerCanceled.TrySetResult());
            var delay = Task.Delay(TimeSpan.FromSeconds(10), clock, ct);
            handlerEntered.TrySetResult();
            await delay.ConfigureAwait(false);
            return JsonResponse(MeaningfulPickcenterOverOddsJson);
        });

        using var scheduleService = CreateScheduleService(handler, clock);
        var service = new GameEnrichmentService(scheduleService, NullLogger<GameEnrichmentService>.Instance, clock);
        var game = MakeCatalogGame("espn:401873094", "nfl", state: "in");

        var task = service.GetEnrichmentAsync(game);
        await handlerEntered.Task.WaitAsync(TimeSpan.FromSeconds(5));

        clock.Advance(TimeSpan.FromMilliseconds(3900));
        Assert.False(task.IsCompleted);

        clock.Advance(TimeSpan.FromMilliseconds(100));
        var result = await task.WaitAsync(TimeSpan.FromSeconds(5));
        await handlerCanceled.Task.WaitAsync(TimeSpan.FromSeconds(5));

        Assert.Equal(GameEnrichmentService.StateUnavailable, result.Injuries.State);
        Assert.Equal(GameEnrichmentService.StateUnavailable, result.Odds.State);
        Assert.Equal(0, service.CacheEntryCount);

        // Request arrival anchored 1.5s earlier leaves 2.5s budget -> times out at 2.5s without duplicate 4s timer.
        var anchoredArrival = clock.GetUtcNow();
        clock.Advance(TimeSpan.FromSeconds(1.5));
        handlerEntered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        handlerCanceled = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        var anchoredTask = service.GetEnrichmentAsync(
            MakeCatalogGame("espn:401873095", "nfl", state: "in"),
            CancellationToken.None,
            anchoredArrival);
        await handlerEntered.Task.WaitAsync(TimeSpan.FromSeconds(5));

        clock.Advance(TimeSpan.FromSeconds(2.4));
        Assert.False(anchoredTask.IsCompleted);

        clock.Advance(TimeSpan.FromSeconds(0.1));
        var anchoredResult = await anchoredTask.WaitAsync(TimeSpan.FromSeconds(5));
        await handlerCanceled.Task.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal(GameEnrichmentService.StateUnavailable, anchoredResult.Odds.State);
    }

    [Fact]
    public async Task FourSecondDeadline_WhenBlockedInTokenBucket_ReturnsUnavailableAndNeverSendsHttp()
    {
        var clock = new FakeTimeProvider(new DateTimeOffset(2026, 11, 30, 22, 0, 0, TimeSpan.Zero));
        var handler = new FakeHttpHandler(_ => JsonResponse(MeaningfulPickcenterOverOddsJson));

        using var scheduleService = CreateScheduleService(handler, clock);
        var service = new GameEnrichmentService(scheduleService, NullLogger<GameEnrichmentService>.Instance, clock);

        for (var i = 0; i < 60; i++)
        {
            var drain = await scheduleService.SendBudgetedGetAsync("nfl", $"/drain/{i}", CancellationToken.None);
            Assert.True(drain.IsSuccess);
        }

        var aheadFillers = Enumerable.Range(0, 10)
            .Select(i => scheduleService.SendBudgetedGetAsync("nfl", $"/ahead/{i}", CancellationToken.None))
            .ToArray();

        Assert.Equal(60, handler.RequestCount);

        var game = MakeCatalogGame("espn:401873094", "nfl");
        var enrichmentTask = service.GetEnrichmentAsync(game);

        Assert.False(enrichmentTask.IsCompleted);
        Assert.Equal(60, handler.RequestCount);

        clock.Advance(TimeSpan.FromSeconds(4));
        var result = await enrichmentTask.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal(GameEnrichmentService.StateUnavailable, result.Injuries.State);
        Assert.Equal(GameEnrichmentService.StateUnavailable, result.Odds.State);

        // Drain the bucket refills for the 10 ahead fillers; the timed-out enrichment never touched HTTP.
        clock.Advance(TimeSpan.FromSeconds(30));
        await Task.WhenAll(aheadFillers).WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal(70, handler.RequestCount);
        Assert.DoesNotContain(handler.RequestUrls, u => u.Contains("summary?event=401873094", StringComparison.Ordinal));
    }

    [Fact]
    public async Task CallerCancellation_PreCanceledOrInBucket_ThrowsAndPerformsNoHttpWork()
    {
        var clock = new FakeTimeProvider(new DateTimeOffset(2026, 11, 30, 22, 0, 0, TimeSpan.Zero));
        var handler = new FakeHttpHandler(_ => JsonResponse(MeaningfulPickcenterOverOddsJson));
        using var scheduleService = CreateScheduleService(handler, clock);
        var service = new GameEnrichmentService(scheduleService, NullLogger<GameEnrichmentService>.Instance, clock);
        var game = MakeCatalogGame("espn:401873094", "nfl");

        using var preCanceledCts = new CancellationTokenSource();
        preCanceledCts.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => service.GetEnrichmentAsync(game, preCanceledCts.Token));
        Assert.Equal(0, handler.RequestCount);

        for (var i = 0; i < 60; i++)
        {
            await scheduleService.SendBudgetedGetAsync("nfl", $"/drain/{i}", CancellationToken.None);
        }

        var aheadFillers = Enumerable.Range(0, 6)
            .Select(i => scheduleService.SendBudgetedGetAsync("nfl", $"/ahead/{i}", CancellationToken.None))
            .ToArray();

        using var callerCts = new CancellationTokenSource();
        var task = service.GetEnrichmentAsync(game, callerCts.Token);
        callerCts.Cancel();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => task.WaitAsync(TimeSpan.FromSeconds(5)));

        clock.Advance(TimeSpan.FromSeconds(30));
        await Task.WhenAll(aheadFillers).WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal(66, handler.RequestCount);
        Assert.DoesNotContain(handler.RequestUrls, u => u.Contains("summary?event=401873094", StringComparison.Ordinal));
    }

    [Fact]
    public async Task CacheReuseAndStaleness_Respects60sLiveTtlAnd15mOtherTtl_AndCapsLruAt200()
    {
        var clock = new FakeTimeProvider(new DateTimeOffset(2026, 11, 30, 22, 0, 0, TimeSpan.Zero));
        var handler = new FakeHttpHandler(_ => JsonResponse(MeaningfulPickcenterOverOddsJson));
        using var scheduleService = CreateScheduleService(handler, clock);
        var service = new GameEnrichmentService(scheduleService, NullLogger<GameEnrichmentService>.Instance, clock);

        // Live game ("in"): 60s TTL.
        var liveGame = MakeCatalogGame("espn:1001", "nfl", state: "in");
        var r1 = await service.GetEnrichmentAsync(liveGame);
        Assert.Equal(1, handler.RequestCount);

        clock.Advance(TimeSpan.FromSeconds(59));
        var r2 = await service.GetEnrichmentAsync(liveGame);
        Assert.Equal(1, handler.RequestCount);
        Assert.Equal(r1.Odds.AsOfUtc, r2.Odds.AsOfUtc);

        clock.Advance(TimeSpan.FromSeconds(1));
        var r3 = await service.GetEnrichmentAsync(liveGame);
        Assert.Equal(2, handler.RequestCount);
        Assert.Equal(clock.GetUtcNow().UtcDateTime, r3.Odds.AsOfUtc);

        // Non-live game ("pre"): 15m TTL.
        var preGame = MakeCatalogGame("espn:1002", "nba", state: "pre");
        await service.GetEnrichmentAsync(preGame);
        Assert.Equal(3, handler.RequestCount);

        clock.Advance(TimeSpan.FromMinutes(14));
        await service.GetEnrichmentAsync(preGame);
        Assert.Equal(3, handler.RequestCount);

        clock.Advance(TimeSpan.FromMinutes(1));
        await service.GetEnrichmentAsync(preGame);
        Assert.Equal(4, handler.RequestCount);

        // Bounded LRU 200: fill 200 distinct entries, touch entry #1, insert #201 -> #1 kept, #2 evicted.
        var beforeLru = handler.RequestCount;
        var cacheClock = new FakeTimeProvider(new DateTimeOffset(2026, 11, 30, 22, 0, 0, TimeSpan.Zero));
        var lruHandler = new FakeHttpHandler(_ => JsonResponse(MeaningfulPickcenterOverOddsJson));
        using var lruSchedule = CreateScheduleService(lruHandler, cacheClock);
        var lruService = new GameEnrichmentService(lruSchedule, NullLogger<GameEnrichmentService>.Instance, cacheClock);

        for (var i = 1; i <= 200; i++)
        {
            if (i % 50 == 0)
            {
                cacheClock.Advance(TimeSpan.FromSeconds(60));
            }

            await lruService.GetEnrichmentAsync(MakeCatalogGame($"espn:{2000 + i}", "nfl", state: "pre"));
        }

        Assert.Equal(200, lruService.CacheEntryCount);
        Assert.Equal(200, lruHandler.RequestCount);

        // Touch 2001 (cache hit) so 2002 becomes LRU, then insert 2201.
        await lruService.GetEnrichmentAsync(MakeCatalogGame("espn:2001", "nfl", state: "pre"));
        Assert.Equal(200, lruHandler.RequestCount);

        await lruService.GetEnrichmentAsync(MakeCatalogGame("espn:2201", "nfl", state: "pre"));
        Assert.Equal(200, lruService.CacheEntryCount);
        Assert.Equal(201, lruHandler.RequestCount);

        // 2001 is still cached (0 new HTTP); 2002 was evicted (triggers new HTTP).
        await lruService.GetEnrichmentAsync(MakeCatalogGame("espn:2001", "nfl", state: "pre"));
        Assert.Equal(201, lruHandler.RequestCount);

        await lruService.GetEnrichmentAsync(MakeCatalogGame("espn:2002", "nfl", state: "pre"));
        Assert.Equal(202, lruHandler.RequestCount);
        Assert.Equal(4, beforeLru);
    }

    [Fact]
    public async Task ConcurrentCallers_DeduplicateSingleFlight_AndNegativeCacheAndRetryAfterWorkCleanly()
    {
        var clock = new FakeTimeProvider(new DateTimeOffset(2026, 11, 30, 22, 0, 0, TimeSpan.Zero));
        var mode = 0; // 0=ok (gated), 1=500, 2=429
        var gateEntered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var gateRelease = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        var handler = new FakeHttpHandler(async (_, ct) =>
        {
            if (mode == 0)
            {
                gateEntered.TrySetResult();
                await gateRelease.Task.WaitAsync(ct).ConfigureAwait(false);
                return JsonResponse(MeaningfulPickcenterOverOddsJson);
            }

            if (mode == 1)
            {
                return new HttpResponseMessage(HttpStatusCode.InternalServerError);
            }

            var tooMany = new HttpResponseMessage(HttpStatusCode.TooManyRequests);
            tooMany.Headers.RetryAfter = new RetryConditionHeaderValue(TimeSpan.FromSeconds(30));
            return tooMany;
        });

        using var scheduleService = CreateScheduleService(handler, clock);
        var service = new GameEnrichmentService(scheduleService, NullLogger<GameEnrichmentService>.Instance, clock);
        var game = MakeCatalogGame("espn:5001", "nfl", state: "in");

        var concurrent = Enumerable.Range(0, 10).Select(_ => service.GetEnrichmentAsync(game)).ToArray();
        await gateEntered.Task.WaitAsync(TimeSpan.FromSeconds(5));
        gateRelease.SetResult();

        var results = await Task.WhenAll(concurrent).WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal(1, handler.RequestCount);
        Assert.All(results, r => Assert.Equal(GameEnrichmentService.StateOk, r.Odds.State));

        // 500 error after TTL expires -> negative cached for 2 minutes (0 extra HTTP during window, retries after).
        clock.Advance(TimeSpan.FromSeconds(61));
        mode = 1;
        var err1 = await service.GetEnrichmentAsync(game);
        Assert.Equal(GameEnrichmentService.StateUnavailable, err1.Odds.State);
        Assert.Equal(2, handler.RequestCount);

        clock.Advance(TimeSpan.FromSeconds(60));
        var errNegativeCached = await service.GetEnrichmentAsync(game);
        Assert.Equal(GameEnrichmentService.StateUnavailable, errNegativeCached.Odds.State);
        Assert.Equal(2, handler.RequestCount);

        clock.Advance(TimeSpan.FromSeconds(61));
        gateEntered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        gateRelease = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        gateRelease.SetResult();
        mode = 0;
        var recovered = await service.GetEnrichmentAsync(game);
        Assert.Equal(GameEnrichmentService.StateOk, recovered.Odds.State);
        Assert.Equal(3, handler.RequestCount);

        // 429 Retry-After: 30s -> respects coordinator suspension and recovers at 31s (not blocked by 2m negative cache).
        var game429 = MakeCatalogGame("espn:5002", "nba", state: "pre");
        mode = 2;
        var limited = await service.GetEnrichmentAsync(game429);
        Assert.Equal(GameEnrichmentService.StateUnavailable, limited.Odds.State);
        Assert.Equal(4, handler.RequestCount);

        clock.Advance(TimeSpan.FromSeconds(15));
        var stillSuspended = await service.GetEnrichmentAsync(game429);
        Assert.Equal(GameEnrichmentService.StateUnavailable, stillSuspended.Odds.State);
        Assert.Equal(4, handler.RequestCount);

        clock.Advance(TimeSpan.FromSeconds(16));
        mode = 0;
        var recovered429 = await service.GetEnrichmentAsync(game429);
        Assert.Equal(GameEnrichmentService.StateOk, recovered429.Odds.State);
        Assert.Equal(5, handler.RequestCount);
    }

    private static CatalogGame MakeCatalogGame(
        string id,
        string league,
        string sport = "football",
        string kind = "matchup",
        string state = "pre")
        => new(
            Id: id,
            Aliases: Array.Empty<string>(),
            Sport: sport,
            League: league,
            LeagueName: Leagues.DisplayName(league),
            Kind: kind,
            Title: "Away @ Home",
            Away: new CatalogTeam("1", "Away", "AWY"),
            Home: new CatalogTeam("2", "Home", "HOM"),
            StartUtc: new DateTime(2026, 11, 30, 22, 0, 0, DateTimeKind.Utc),
            EndUtc: null,
            State: state,
            Detail: null,
            Network: null,
            Broadcasts: Array.Empty<ScheduledBroadcast>(),
            Venue: null,
            Odds: null,
            OddsAsOfUtc: null,
            Channels: Array.Empty<CatalogChannel>());

    private static LeagueScheduleService CreateScheduleService(
        FakeHttpHandler handler,
        TimeProvider timeProvider,
        SportsOptions? options = null)
    {
        var effectiveConfig = options ?? new SportsOptions();
        return new LeagueScheduleService(
            new HandlerHttpClientFactory(handler),
            NullLogger<LeagueScheduleService>.Instance,
            scoreboardBaseUrl: "https://espn.test",
            timeProvider: timeProvider,
            optionsProvider: () => effectiveConfig);
    }

    private static HttpResponseMessage JsonResponse(string json)
        => new(HttpStatusCode.OK)
        {
            Content = new StringContent(json, Encoding.UTF8, "application/json"),
        };

    private static string FindFixturesDir()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null)
        {
            var candidate = Path.Combine(dir.FullName, "Fixtures");
            if (Directory.Exists(candidate))
            {
                return candidate;
            }

            dir = dir.Parent;
        }

        throw new DirectoryNotFoundException("Could not locate Fixtures directory.");
    }

    private sealed class HandlerHttpClientFactory : IHttpClientFactory
    {
        private readonly FakeHttpHandler _handler;

        public HandlerHttpClientFactory(FakeHttpHandler handler) => _handler = handler;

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

        public FakeTimeProvider(DateTimeOffset startUtc) => _utcNow = startUtc.ToUniversalTime();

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
                DueUtc = _period == Timeout.InfiniteTimeSpan || _period <= TimeSpan.Zero
                    ? null
                    : firedAt + _period;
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
