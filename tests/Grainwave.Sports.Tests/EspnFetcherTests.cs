// SPDX-License-Identifier: AGPL-3.0-or-later
// Ported from W-Live TV (owner-authored)
//
// Source file: Jellyfin.Plugin.WLiveTv.Tests\Sports\EspnFetcherTests.cs
// All source tests are ported. Http500WithNoPriorCache_GameIndexBuildStillCompletesWithGuideGames
// was deferred in todo 23 and returned here in todo 28, retargeted to the new game index types
// (GameSourceChannel/GameProgramme became GameGuideChannel/GameGuideProgramme).
// PluginConfiguration became the injected SportsOptions and configProvider became
// optionsProvider.

using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Grainwave.Sports;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace Grainwave.Sports.Tests;

public sealed class EspnFetcherTests
{
    private const string ValidSingleGameJson = """
        {
          "events": [
            {
              "id": "401999001",
              "date": "2026-11-29T18:00Z",
              "shortName": "BUF @ KC",
              "status": {
                "type": {
                  "state": "pre",
                  "name": "STATUS_SCHEDULED",
                  "shortDetail": "11/29 - 1:00 PM EST"
                }
              },
              "competitions": [
                {
                  "competitors": [
                    {
                      "homeAway": "away",
                      "team": { "id": "2", "abbreviation": "BUF", "displayName": "Buffalo Bills" }
                    },
                    {
                      "homeAway": "home",
                      "team": { "id": "12", "abbreviation": "KC", "displayName": "Kansas City Chiefs" }
                    }
                  ]
                }
              ]
            }
          ]
        }
        """;

    private const string ValidEmptyJson = """{"events":[]}""";

    [Fact]
    public async Task PriorityWindow_IssuesAtMost54Requests_UsesSingleDayUrlsWithOdds_AndDoesNotWaitOnBackfill()
    {
        var clock = new FakeTimeProvider(new DateTimeOffset(2026, 11, 29, 15, 0, 0, TimeSpan.Zero));
        var handler = new FakeHttpHandler(_ => JsonResponse(ValidEmptyJson));
        var config = new SportsOptions { ScheduleDays = 7 };
        using var service = CreateService(handler, clock, config);

        var result = await service.FetchPriorityWindowAsync(cancellationToken: CancellationToken.None);

        Assert.False(result.PriorityTimedOut);
        Assert.Equal("on", result.Health.EnrichmentStatus);
        Assert.Equal(54, result.Days.Count);
        Assert.Equal(54, handler.RequestUrls.Count);
        Assert.All(result.Days, d => Assert.Equal(EspnFetchStatus.OkEmpty, d.Status));

        // Priority dates only: yesterday (20261128), today (20261129), tomorrow (20261130).
        var expectedDates = new HashSet<string> { "20261128", "20261129", "20261130" };
        foreach (var url in handler.RequestUrls)
        {
            Assert.Contains("enable=odds", url, StringComparison.Ordinal);
            var datesParam = ExtractQueryParam(url, "dates");
            Assert.NotNull(datesParam);
            Assert.DoesNotContain("-", datesParam!, StringComparison.Ordinal);
            Assert.Contains(datesParam!, expectedDates);
        }
    }

    [Fact]
    public async Task PriorityWindow_AllRequestsStalled_ReturnsAt15sDeadlineWithMissing_AndLateResponseFiresOnDaysRefreshed()
    {
        var clock = new FakeTimeProvider(new DateTimeOffset(2026, 11, 29, 15, 0, 0, TimeSpan.Zero));
        var releaseStalled = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var batch1Entered = new CountdownEvent(8);
        var batch2Entered = new CountdownEvent(8);
        var batch3Entered = new CountdownEvent(8);
        var enteredTotal = 0;

        var handler = new FakeHttpHandler(async (_, ct) =>
        {
            var index = Interlocked.Increment(ref enteredTotal);
            if (index <= 8)
            {
                batch1Entered.Signal();
            }
            else if (index <= 16)
            {
                batch2Entered.Signal();
            }
            else if (index <= 24)
            {
                batch3Entered.Signal();
            }

            await releaseStalled.Task.WaitAsync(ct).ConfigureAwait(false);
            return JsonResponse(ValidSingleGameJson);
        });

        using var service = CreateService(handler, clock);
        var refreshedDays = new ConcurrentBag<EspnDayResult>();
        var lateBatchDone = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        service.OnDaysRefreshed += days =>
        {
            foreach (var d in days)
            {
                refreshedDays.Add(d);
            }

            if (refreshedDays.Count >= 38)
            {
                lateBatchDone.TrySetResult();
            }
        };

        var priorityTask = service.FetchPriorityWindowAsync(cancellationToken: CancellationToken.None);

        Assert.True(batch1Entered.Wait(TimeSpan.FromSeconds(5)));

        // Advance past Batch 1 (6s) and wait for Batch 2; then advance past Batch 2 (12s) and wait for Batch 3.
        clock.Advance(TimeSpan.FromSeconds(6));
        Assert.True(batch2Entered.Wait(TimeSpan.FromSeconds(5)));
        clock.Advance(TimeSpan.FromSeconds(6));
        Assert.True(batch3Entered.Wait(TimeSpan.FromSeconds(5)));
        clock.Advance(TimeSpan.FromSeconds(3));

        var windowResult = await priorityTask.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.True(windowResult.PriorityTimedOut);
        Assert.Equal("degraded", windowResult.Health.EnrichmentStatus);
        Assert.Equal(54, windowResult.Days.Count);
        Assert.All(windowResult.Days, d => Assert.Equal(EspnFetchStatus.Missing, d.Status));
        Assert.Empty(refreshedDays);

        // Unblock stalled requests after the 15s priority cutoff; remaining in-flight/queued requests complete and notify.
        releaseStalled.SetResult();
        await lateBatchDone.Task.WaitAsync(TimeSpan.FromSeconds(5));
        await service.WaitForBackgroundTasksAsync().WaitAsync(TimeSpan.FromSeconds(5));

        Assert.NotEmpty(refreshedDays);
        Assert.All(refreshedDays, d => Assert.Equal(EspnFetchStatus.Ok, d.Status));

        // Verify late-completed day is now served from cache with 0 new HTTP requests.
        var callsBeforeCacheCheck = handler.RequestCount;
        var sampleDay = refreshedDays.First();
        var cached = await service.FetchLeagueDayAsync(sampleDay.League, sampleDay.Date, cancellationToken: CancellationToken.None);
        Assert.Contains(cached, r => r.Group == sampleDay.Group && r.Status == EspnFetchStatus.Ok);
        Assert.Equal(callsBeforeCacheCheck, handler.RequestCount);
    }

    [Fact]
    public async Task Backfill_FetchesDayPlus2ToDayPlus6Asynchronously_AndFiresOnDaysRefreshed()
    {
        var clock = new FakeTimeProvider(new DateTimeOffset(2026, 11, 29, 15, 0, 0, TimeSpan.Zero));
        var handler = new FakeHttpHandler(_ => JsonResponse(ValidEmptyJson));
        var config = new SportsOptions { ScheduleDays = 7 };
        var nfl = Leagues.All.Single(l => l.Id == "nfl");
        using var service = CreateService(handler, clock, config);

        var refreshed = new List<EspnDayResult>();
        service.OnDaysRefreshed += days => refreshed.AddRange(days);

        var backfill = await service.RunBackfillAsync(new[] { nfl }, scheduleDays: 7);

        Assert.Equal(5, backfill.Count);
        Assert.Equal(5, refreshed.Count);
        Assert.Equal(
            new[]
            {
                new DateOnly(2026, 12, 1),
                new DateOnly(2026, 12, 2),
                new DateOnly(2026, 12, 3),
                new DateOnly(2026, 12, 4),
                new DateOnly(2026, 12, 5),
            },
            backfill.Select(d => d.Date).ToArray());
    }

    [Fact]
    public async Task OverallCancellationToken_CancelsRequestQueuedInBucket_WithZeroHttpCalls()
    {
        var clock = new FakeTimeProvider(new DateTimeOffset(2026, 11, 29, 15, 0, 0, TimeSpan.Zero));
        var handler = new FakeHttpHandler(_ => JsonResponse(ValidEmptyJson));
        using var service = CreateService(handler, clock);

        // Exhaust all 60 initial tokens and queue 10 requests ahead (t=1s..10s) so the bucket is blocked past 4s.
        for (var i = 0; i < 60; i++)
        {
            var drain = await service.SendBudgetedGetAsync("nfl", $"/drain/{i}", CancellationToken.None);
            Assert.True(drain.IsSuccess);
        }

        var aheadFillers = Enumerable.Range(0, 10)
            .Select(i => service.SendBudgetedGetAsync("nfl", $"/ahead/{i}", CancellationToken.None))
            .ToArray();

        Assert.Equal(60, handler.RequestCount);

        using var overallCts = new CancellationTokenSource(TimeSpan.FromSeconds(4), clock);
        var queuedTask = service.SendBudgetedGetAsync("nfl", "/apis/site/v2/sports/football/nfl/summary?event=999", overallCts.Token);

        Assert.False(queuedTask.IsCompleted);
        Assert.Equal(60, handler.RequestCount);

        // Advance fake clock to 4s overall deadline while still blocked in the bucket queue.
        clock.Advance(TimeSpan.FromSeconds(4));
        await Assert.ThrowsAnyAsync<OperationCanceledException>(async () => await queuedTask.WaitAsync(TimeSpan.FromSeconds(5)));

        // Advance well past refill time and wait for the 10 queued fillers to drain; canceled waiter never sent HTTP.
        clock.Advance(TimeSpan.FromSeconds(60));
        await Task.WhenAll(aheadFillers).WaitAsync(TimeSpan.FromSeconds(5));
        var probe = await service.SendBudgetedGetAsync("nfl", "/probe", CancellationToken.None).WaitAsync(TimeSpan.FromSeconds(5));
        Assert.True(probe.IsSuccess);
        Assert.Equal(71, handler.RequestCount);
        Assert.DoesNotContain(handler.RequestUrls, u => u.Contains("event=999", StringComparison.Ordinal));
    }

    [Fact]
    public async Task SixSecondTransportDeadline_StartsAfter20sBucketWait_AndStillTimesOut6sAfterAcquisition()
    {
        var clock = new FakeTimeProvider(new DateTimeOffset(2026, 11, 29, 15, 0, 0, TimeSpan.Zero));
        var targetEntered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var timeoutTargetEntered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        var handler = new FakeHttpHandler(async (req, ct) =>
        {
            var uri = req.RequestUri!.ToString();
            if (uri.Contains("target-ok", StringComparison.Ordinal))
            {
                var delay = Task.Delay(TimeSpan.FromSeconds(3), clock, ct);
                targetEntered.TrySetResult();
                await delay.ConfigureAwait(false);
                return JsonResponse(ValidSingleGameJson);
            }

            if (uri.Contains("target-timeout", StringComparison.Ordinal))
            {
                var delay = Task.Delay(TimeSpan.FromSeconds(10), clock, ct);
                timeoutTargetEntered.TrySetResult();
                await delay.ConfigureAwait(false);
                return JsonResponse(ValidSingleGameJson);
            }

            return JsonResponse(ValidEmptyJson);
        });

        using var service = CreateService(handler, clock);

        // 60 calls consume initial burst; 19 more queue for t=1s..19s so #80 waits 20s in the bucket.
        for (var i = 0; i < 60; i++)
        {
            await service.SendBudgetedGetAsync("nfl", $"/drain/{i}", CancellationToken.None);
        }

        var queuedFillers = new List<Task<EspnRawResponse>>(19);
        for (var i = 0; i < 19; i++)
        {
            queuedFillers.Add(service.SendBudgetedGetAsync("nfl", $"/queue/{i}", CancellationToken.None));
        }

        var targetOkTask = service.SendBudgetedGetAsync("nfl", "/target-ok", CancellationToken.None);

        // Advance 20s so target-ok acquires its bucket slot at t=20s (after a 20s queue wait).
        clock.Advance(TimeSpan.FromSeconds(20));
        await Task.WhenAll(queuedFillers).WaitAsync(TimeSpan.FromSeconds(5));
        await targetEntered.Task.WaitAsync(TimeSpan.FromSeconds(5));

        // 3s after acquisition (t=23s total) succeeds because 6s deadline began at t=20s, not t=0.
        clock.Advance(TimeSpan.FromSeconds(3));
        var okResponse = await targetOkTask.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.True(okResponse.IsSuccess);

        // Now verify the 6s post-acquisition deadline DOES fire 6s after acquisition.
        clock.Advance(TimeSpan.FromSeconds(1)); // refill 1 token
        var targetTimeoutTask = service.SendBudgetedGetAsync("nfl", "/target-timeout", CancellationToken.None);
        await timeoutTargetEntered.Task.WaitAsync(TimeSpan.FromSeconds(5));

        clock.Advance(TimeSpan.FromSeconds(6));
        var timeoutResponse = await targetTimeoutTask.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.False(timeoutResponse.IsSuccess);
        Assert.Equal(EspnMissingReason.Timeout, timeoutResponse.FailureReason);
    }

    [Fact]
    public async Task SingleFlight_20ConcurrentCallers_IssuesOneHttpCall_AndIndependentCancelKeepsOtherCallerAlive()
    {
        var clock = new FakeTimeProvider(new DateTimeOffset(2026, 11, 29, 15, 0, 0, TimeSpan.Zero));
        var gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var handler = new FakeHttpHandler(async (_, ct) =>
        {
            entered.TrySetResult();
            await gate.Task.WaitAsync(ct).ConfigureAwait(false);
            return JsonResponse(ValidSingleGameJson);
        });

        var nfl = Leagues.All.Single(l => l.Id == "nfl");
        var date = new DateOnly(2026, 11, 29);
        using var service = CreateService(handler, clock);

        var callers = Enumerable.Range(0, 20)
            .Select(_ => service.FetchLeagueDayAsync(nfl, date, cancellationToken: CancellationToken.None))
            .ToArray();

        await entered.Task.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal(1, handler.RequestCount);

        gate.SetResult();
        var results = await Task.WhenAll(callers).WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal(1, handler.RequestCount);
        Assert.All(results, r =>
        {
            var day = Assert.Single(r);
            Assert.Equal(EspnFetchStatus.Ok, day.Status);
            Assert.Single(day.Games!);
        });

        // Second check: two callers on a new key; caller 1 cancels independently while caller 2 completes.
        var gate2 = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var entered2 = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var handler2 = new FakeHttpHandler(async (_, ct) =>
        {
            entered2.TrySetResult();
            await gate2.Task.WaitAsync(ct).ConfigureAwait(false);
            return JsonResponse(ValidSingleGameJson);
        });
        using var service2 = CreateService(handler2, clock);
        using var caller1Cts = new CancellationTokenSource();

        var caller1 = service2.FetchLeagueDayAsync(nfl, date, cancellationToken: caller1Cts.Token);
        var caller2 = service2.FetchLeagueDayAsync(nfl, date, cancellationToken: CancellationToken.None);

        await entered2.Task.WaitAsync(TimeSpan.FromSeconds(5));
        caller1Cts.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(async () => await caller1.WaitAsync(TimeSpan.FromSeconds(5)));

        gate2.SetResult();
        var caller2Res = await caller2.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal(EspnFetchStatus.Ok, Assert.Single(caller2Res).Status);
        Assert.Equal(1, handler2.RequestCount);
    }

    [Fact]
    public async Task RateLimit429And503_HonoursRetryAfterDeltaAndDate_AndSuspendsOnlyAffectedLeague()
    {
        var clock = new FakeTimeProvider(new DateTimeOffset(2026, 11, 29, 15, 0, 0, TimeSpan.Zero));
        var mode = "429-delta";
        var handler = new FakeHttpHandler(req =>
        {
            var url = req.RequestUri!.ToString();
            if (url.Contains("/nfl/", StringComparison.Ordinal) && mode == "429-delta")
            {
                var resp = new HttpResponseMessage(HttpStatusCode.TooManyRequests);
                resp.Headers.RetryAfter = new RetryConditionHeaderValue(TimeSpan.FromSeconds(30));
                return resp;
            }

            if (url.Contains("/nba/", StringComparison.Ordinal) && mode == "503-date")
            {
                var resp = new HttpResponseMessage(HttpStatusCode.ServiceUnavailable);
                resp.Headers.RetryAfter = new RetryConditionHeaderValue(clock.GetUtcNow().AddSeconds(45));
                return resp;
            }

            return JsonResponse(ValidSingleGameJson);
        });

        var nfl = Leagues.All.Single(l => l.Id == "nfl");
        var nba = Leagues.All.Single(l => l.Id == "nba");
        var today = new DateOnly(2026, 11, 29);
        var tomorrow = new DateOnly(2026, 11, 30);
        using var service = CreateService(handler, clock);

        // 1. NFL gets 429 with Retry-After: 30.
        var firstNfl = Assert.Single(await service.FetchLeagueDayAsync(nfl, today));
        Assert.Equal(EspnFetchStatus.Missing, firstNfl.Status);
        Assert.Equal(EspnMissingReason.Suspended, firstNfl.MissingReason);
        Assert.True(service.GetHealth().SuspendedLeagues.ContainsKey("nfl"));
        Assert.Equal("degraded", service.GetHealth().EnrichmentStatus);
        var countAfter429 = handler.RequestCount;

        // 2. At +29s, NFL tomorrow makes 0 HTTP calls; NBA still succeeds normally.
        clock.Advance(TimeSpan.FromSeconds(29));
        var blockedNfl = Assert.Single(await service.FetchLeagueDayAsync(nfl, tomorrow));
        Assert.Equal(EspnMissingReason.Suspended, blockedNfl.MissingReason);
        Assert.Equal(countAfter429, handler.RequestCount);

        var okNba = Assert.Single(await service.FetchLeagueDayAsync(nba, today));
        Assert.Equal(EspnFetchStatus.Ok, okNba.Status);

        // 3. At +30s total, NFL suspension expires and succeeds.
        mode = "ok";
        clock.Advance(TimeSpan.FromSeconds(1));
        Assert.False(service.GetHealth().SuspendedLeagues.ContainsKey("nfl"));
        var recoveredNfl = Assert.Single(await service.FetchLeagueDayAsync(nfl, today));
        Assert.Equal(EspnFetchStatus.Ok, recoveredNfl.Status);

        // 4. NBA 503 with HTTP-date Retry-After (+45s).
        mode = "503-date";
        var firstNba503 = Assert.Single(await service.FetchLeagueDayAsync(nba, tomorrow));
        Assert.Equal(EspnMissingReason.Suspended, firstNba503.MissingReason);
        var countAfter503 = handler.RequestCount;

        clock.Advance(TimeSpan.FromSeconds(44));
        Assert.Equal(EspnMissingReason.Suspended, Assert.Single(await service.FetchLeagueDayAsync(nba, tomorrow)).MissingReason);
        Assert.Equal(countAfter503, handler.RequestCount);

        mode = "ok";
        clock.Advance(TimeSpan.FromSeconds(1));
        Assert.Equal(EspnFetchStatus.Ok, Assert.Single(await service.FetchLeagueDayAsync(nba, tomorrow)).Status);
    }

    [Fact]
    public async Task TimeoutAndHttp500_ReturnStaleWithOriginalAge_IncludingStaleEmpty_AndNegativeCache2Min()
    {
        var t0 = new DateTimeOffset(2026, 11, 29, 15, 0, 0, TimeSpan.Zero);
        var clock = new FakeTimeProvider(t0);
        var behavior = "ok";
        var timeoutEntered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        var handler = new FakeHttpHandler(async (_, ct) =>
        {
            if (behavior == "timeout")
            {
                var delay = Task.Delay(TimeSpan.FromSeconds(20), clock, ct);
                timeoutEntered.TrySetResult();
                await delay.ConfigureAwait(false);
                return JsonResponse(ValidSingleGameJson);
            }

            if (behavior == "500")
            {
                return new HttpResponseMessage(HttpStatusCode.InternalServerError);
            }

            if (behavior == "empty")
            {
                return JsonResponse(ValidEmptyJson);
            }

            return JsonResponse(ValidSingleGameJson);
        });

        var nfl = Leagues.All.Single(l => l.Id == "nfl");
        var nba = Leagues.All.Single(l => l.Id == "nba");
        var nhl = Leagues.All.Single(l => l.Id == "nhl");
        var today = new DateOnly(2026, 11, 29);
        using var service = CreateService(handler, clock);

        // Seed NFL (games) and NBA (valid empty) at t0.
        var nflOk = Assert.Single(await service.FetchLeagueDayAsync(nfl, today));
        Assert.Equal(EspnFetchStatus.Ok, nflOk.Status);
        Assert.Equal(t0.UtcDateTime, nflOk.AsOfUtc);

        behavior = "empty";
        var nbaEmpty = Assert.Single(await service.FetchLeagueDayAsync(nba, today));
        Assert.Equal(EspnFetchStatus.OkEmpty, nbaEmpty.Status);
        Assert.Equal(t0.UtcDateTime, nbaEmpty.AsOfUtc);

        // Advance past 10m TTL -> NFL times out -> returns Stale with original games & t0 AsOfUtc.
        clock.Advance(TimeSpan.FromMinutes(11));
        behavior = "timeout";
        var nflStaleTask = service.FetchLeagueDayAsync(nfl, today);
        await timeoutEntered.Task.WaitAsync(TimeSpan.FromSeconds(5));
        clock.Advance(TimeSpan.FromSeconds(6));
        var nflStale = Assert.Single(await nflStaleTask.WaitAsync(TimeSpan.FromSeconds(5)));
        Assert.Equal(EspnFetchStatus.Stale, nflStale.Status);
        Assert.Single(nflStale.Games!);
        Assert.Equal(t0.UtcDateTime, nflStale.AsOfUtc);

        // NBA returns 500 -> stale historical successful empty (NOT Missing!).
        behavior = "500";
        var nbaStale = Assert.Single(await service.FetchLeagueDayAsync(nba, today));
        Assert.Equal(EspnFetchStatus.Stale, nbaStale.Status);
        Assert.Empty(nbaStale.Games!);
        Assert.Equal(t0.UtcDateTime, nbaStale.AsOfUtc);

        // NHL has no prior cache -> 500 yields Missing and negative-caches for 2 min.
        var nhlMissing = Assert.Single(await service.FetchLeagueDayAsync(nhl, today));
        Assert.Equal(EspnFetchStatus.Missing, nhlMissing.Status);
        var countAtNegativeCache = handler.RequestCount;

        clock.Advance(TimeSpan.FromMinutes(1));
        var nhlNegativeCached = Assert.Single(await service.FetchLeagueDayAsync(nhl, today));
        Assert.Equal(EspnFetchStatus.Missing, nhlNegativeCached.Status);
        Assert.Equal(EspnMissingReason.NegativeCached, nhlNegativeCached.MissingReason);
        Assert.Equal(countAtNegativeCache, handler.RequestCount);

        // After 2 min negative cache expires, retries HTTP.
        behavior = "ok";
        clock.Advance(TimeSpan.FromMinutes(1).Add(TimeSpan.FromSeconds(1)));
        var nhlRecovered = Assert.Single(await service.FetchLeagueDayAsync(nhl, today));
        Assert.Equal(EspnFetchStatus.Ok, nhlRecovered.Status);
        Assert.Equal(countAtNegativeCache + 1, handler.RequestCount);
    }

    [Theory]
    [InlineData("[]")]
    [InlineData("null")]
    [InlineData("{}")]
    [InlineData("""{"events":null}""")]
    [InlineData("""{"events":{}}""")]
    [InlineData("{broken")]
    public async Task InvalidSchemaResponses_YieldMissingAndDoNotCountAsOkEmpty(string body)
    {
        var clock = new FakeTimeProvider(new DateTimeOffset(2026, 11, 29, 15, 0, 0, TimeSpan.Zero));
        var handler = new FakeHttpHandler(_ => JsonResponse(body));
        var nfl = Leagues.All.Single(l => l.Id == "nfl");
        using var service = CreateService(handler, clock);

        var res = Assert.Single(await service.FetchLeagueDayAsync(nfl, new DateOnly(2026, 11, 29)));

        Assert.Equal(EspnFetchStatus.Missing, res.Status);
        Assert.Equal(EspnMissingReason.InvalidSchema, res.MissingReason);
        Assert.Null(res.Games);
        Assert.NotNull(service.GetHealth().LastErrorUtc);
        Assert.Null(service.GetHealth().LastSuccessUtc);
        Assert.Equal("degraded", service.GetHealth().EnrichmentStatus);
    }

    [Fact]
    public async Task LruCache_NeverExceeds400Entries_AndEvictsLeastRecentlyUsed()
    {
        var clock = new FakeTimeProvider(new DateTimeOffset(2026, 11, 29, 15, 0, 0, TimeSpan.Zero));
        var handler = new FakeHttpHandler(_ => JsonResponse(ValidEmptyJson));
        var nfl = Leagues.All.Single(l => l.Id == "nfl");
        using var service = CreateService(handler, clock);

        var baseDate = new DateOnly(2026, 12, 5); // further day -> 6h TTL
        for (var i = 0; i < 450; i++)
        {
            // Advance 1s per call so the 60/min bucket refills naturally as we go beyond 60.
            if (i >= 60)
            {
                clock.Advance(TimeSpan.FromSeconds(1));
            }

            // Touch day 0 right before it would fall out at i == 400 so day 0 stays MRU and day 1 is evicted.
            if (i == 399)
            {
                var touched = Assert.Single(await service.FetchLeagueDayAsync(nfl, baseDate));
                Assert.Equal(EspnFetchStatus.OkEmpty, touched.Status);
            }

            await service.FetchLeagueDayAsync(nfl, baseDate.AddDays(i));
            Assert.True(service.CacheEntryCount <= LeagueScheduleService.MaxScoreboardCacheEntries);
        }

        Assert.Equal(LeagueScheduleService.MaxScoreboardCacheEntries, service.CacheEntryCount);

        // Day 0 was touched at i==399 so it is still cached (0 HTTP calls); Day 1 was evicted (1 HTTP call).
        var countBefore = handler.RequestCount;
        Assert.Equal(EspnFetchStatus.OkEmpty, Assert.Single(await service.FetchLeagueDayAsync(nfl, baseDate)).Status);
        Assert.Equal(countBefore, handler.RequestCount);

        clock.Advance(TimeSpan.FromSeconds(1));
        Assert.Equal(EspnFetchStatus.OkEmpty, Assert.Single(await service.FetchLeagueDayAsync(nfl, baseDate.AddDays(1))).Status);
        Assert.Equal(countBefore + 1, handler.RequestCount);
    }

    [Fact]
    public async Task DisabledEnrichmentAndDisabledLeagues_MakeZeroHttpCalls()
    {
        var clock = new FakeTimeProvider(new DateTimeOffset(2026, 11, 29, 15, 0, 0, TimeSpan.Zero));
        var handler = new FakeHttpHandler(_ => JsonResponse(ValidSingleGameJson));
        var config = new SportsOptions
        {
            EnableEspnEnrichment = false,
            EspnDisabledLeagues = new List<string> { "nfl" },
        };
        var nfl = Leagues.All.Single(l => l.Id == "nfl");
        var nba = Leagues.All.Single(l => l.Id == "nba");
        var today = new DateOnly(2026, 11, 29);

        using var service = CreateService(handler, clock, config);

        // Global disable -> zero HTTP calls, EnrichmentStatus = "off".
        var priorityDisabled = await service.FetchPriorityWindowAsync();
        Assert.Equal("off", priorityDisabled.Health.EnrichmentStatus);
        Assert.All(priorityDisabled.Days, d =>
        {
            Assert.Equal(EspnFetchStatus.Missing, d.Status);
            Assert.Equal(EspnMissingReason.Disabled, d.MissingReason);
        });
        Assert.Equal(0, handler.RequestCount);

        // Re-enable globally while NFL remains in EspnDisabledLeagues -> NFL 0 calls, NBA succeeds.
        config.EnableEspnEnrichment = true;
        var nflDisabled = Assert.Single(await service.FetchLeagueDayAsync(nfl, today));
        Assert.Equal(EspnFetchStatus.Missing, nflDisabled.Status);
        Assert.Equal(EspnMissingReason.Disabled, nflDisabled.MissingReason);
        Assert.Equal(0, handler.RequestCount);

        var nbaOk = Assert.Single(await service.FetchLeagueDayAsync(nba, today));
        Assert.Equal(EspnFetchStatus.Ok, nbaOk.Status);
        Assert.Equal(1, handler.RequestCount);
    }

    [Fact]
    public async Task PerDayTtl_UsesEasternTimeBoundaries_AndForceFreshBypassesTtl()
    {
        // 2026-11-30 03:00 UTC == 2026-11-29 22:00 EST (ET today is Nov 29, NOT Nov 30!).
        var clock = new FakeTimeProvider(new DateTimeOffset(2026, 11, 30, 3, 0, 0, TimeSpan.Zero));
        var handler = new FakeHttpHandler(_ => JsonResponse(ValidSingleGameJson));
        var nfl = Leagues.All.Single(l => l.Id == "nfl");
        using var service = CreateService(handler, clock);

        var etYesterday = new DateOnly(2026, 11, 28);
        var etToday = new DateOnly(2026, 11, 29);
        var etTomorrow = new DateOnly(2026, 11, 30);
        var etFurther = new DateOnly(2026, 12, 1);

        await service.FetchLeagueDayAsync(nfl, etYesterday);
        await service.FetchLeagueDayAsync(nfl, etToday);
        await service.FetchLeagueDayAsync(nfl, etTomorrow);
        await service.FetchLeagueDayAsync(nfl, etFurther);
        Assert.Equal(4, handler.RequestCount);

        // At +9m: all 4 are fresh.
        clock.Advance(TimeSpan.FromMinutes(9));
        await service.FetchLeagueDayAsync(nfl, etYesterday);
        await service.FetchLeagueDayAsync(nfl, etToday);
        await service.FetchLeagueDayAsync(nfl, etTomorrow);
        await service.FetchLeagueDayAsync(nfl, etFurther);
        Assert.Equal(4, handler.RequestCount);

        // At +10m: yesterday & today expire (10m TTL), while tomorrow (30m) and further (6h) remain cached.
        clock.Advance(TimeSpan.FromMinutes(1));
        await service.FetchLeagueDayAsync(nfl, etYesterday);
        await service.FetchLeagueDayAsync(nfl, etToday);
        await service.FetchLeagueDayAsync(nfl, etTomorrow);
        await service.FetchLeagueDayAsync(nfl, etFurther);
        Assert.Equal(6, handler.RequestCount);

        // forceFresh bypasses cached TTL immediately (Task 8 live refresh contract).
        await service.FetchLeagueDayAsync(nfl, etFurther, forceFresh: true);
        Assert.Equal(7, handler.RequestCount);

        // At +30m total: tomorrow expires (30m TTL); further remains cached until 6h.
        clock.Advance(TimeSpan.FromMinutes(20));
        await service.FetchLeagueDayAsync(nfl, etTomorrow);
        await service.FetchLeagueDayAsync(nfl, etFurther);
        Assert.Equal(8, handler.RequestCount);
    }

    [Fact]
    public async Task Http500WithNoPriorCache_GameIndexBuildStillCompletesWithGuideGames()
    {
        var now = new DateTimeOffset(2026, 11, 29, 18, 0, 0, TimeSpan.Zero);
        var clock = new FakeTimeProvider(now);
        var handler = new FakeHttpHandler(_ => new HttpResponseMessage(HttpStatusCode.InternalServerError));
        using var service = CreateService(handler, clock);

        var gamesFromEspn = await service.GetGamesAsync(
            Leagues.Resolve(new[] { "nfl" }),
            now.UtcDateTime.AddHours(-6),
            now.UtcDateTime.AddHours(24),
            CancellationToken.None,
            failIfAnyMissing: false);

        Assert.NotNull(gamesFromEspn);
        Assert.Empty(gamesFromEspn!);

        // The game index still produces Teamarr/linear games when ESPN returns 500 across the board.
        var channel = new GameGuideChannel("ch-1", "7001", "NFL | BUF/KC", "Live Sports | NFL", "teamarr-event-1", null, 0);
        var programme = new GameGuideProgramme(
            "ch-1",
            "NFL | BUF/KC",
            null,
            null,
            now.AddHours(1),
            now.AddHours(4));

        var snapshot = GameIndex.Build([channel], [programme], [], gamesFromEspn!, now);

        var indexed = Assert.Single(snapshot.Games);
        Assert.Equal("nfl", indexed.League);
        Assert.Equal("BUF", indexed.AwayTeam);
        Assert.Equal("KC", indexed.HomeTeam);
    }

    [Fact]
    public async Task RateLimit429WithoutHeader_DefaultsTo60sSuspension_AndServesStaleWhenCached()
    {
        var t0 = new DateTimeOffset(2026, 11, 29, 15, 0, 0, TimeSpan.Zero);
        var clock = new FakeTimeProvider(t0);
        var return429 = false;
        var handler = new FakeHttpHandler(_ => return429
            ? new HttpResponseMessage(HttpStatusCode.TooManyRequests)
            : JsonResponse(ValidSingleGameJson));

        var nfl = Leagues.All.Single(l => l.Id == "nfl");
        var today = new DateOnly(2026, 11, 29);
        using var service = CreateService(handler, clock);

        Assert.Equal(EspnFetchStatus.Ok, Assert.Single(await service.FetchLeagueDayAsync(nfl, today)).Status);

        clock.Advance(TimeSpan.FromMinutes(11));
        return429 = true;
        var staleOn429 = Assert.Single(await service.FetchLeagueDayAsync(nfl, today));
        Assert.Equal(EspnFetchStatus.Stale, staleOn429.Status);
        Assert.Equal(EspnMissingReason.Suspended, staleOn429.MissingReason);
        Assert.Equal(t0.UtcDateTime, staleOn429.AsOfUtc);
        var countAt429 = handler.RequestCount;

        // Default 60s suspension holds at 59s, clears at 60s.
        clock.Advance(TimeSpan.FromSeconds(59));
        Assert.Equal(EspnMissingReason.Suspended, Assert.Single(await service.FetchLeagueDayAsync(nfl, today)).MissingReason);
        Assert.Equal(countAt429, handler.RequestCount);

        return429 = false;
        clock.Advance(TimeSpan.FromSeconds(1));
        var recovered = Assert.Single(await service.FetchLeagueDayAsync(nfl, today));
        Assert.Equal(EspnFetchStatus.Ok, recovered.Status);
        Assert.Equal(countAt429 + 1, handler.RequestCount);
    }

    [Fact]
    public async Task CorruptedGzipAndHttpRequestException_HandledSafelyAsMissingWithoutCrashing()
    {
        var clock = new FakeTimeProvider(new DateTimeOffset(2026, 11, 29, 15, 0, 0, TimeSpan.Zero));
        var throwTransport = false;
        var handler = new FakeHttpHandler(_ =>
        {
            if (throwTransport)
            {
                throw new HttpRequestException("Simulated network failure");
            }

            // Valid gzip magic header (0x1f 0x8b) + invalid stored-block NLEN check -> InvalidDataException.
            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new ByteArrayContent(new byte[] { 0x1f, 0x8b, 0x08, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x01, 0x00, 0x00, 0x00 }),
            };
        });

        var nfl = Leagues.All.Single(l => l.Id == "nfl");
        var nba = Leagues.All.Single(l => l.Id == "nba");
        var today = new DateOnly(2026, 11, 29);
        using var service = CreateService(handler, clock);

        var corruptRes = Assert.Single(await service.FetchLeagueDayAsync(nfl, today));
        Assert.Equal(EspnFetchStatus.Missing, corruptRes.Status);
        Assert.Equal(EspnMissingReason.HttpError, corruptRes.MissingReason);

        throwTransport = true;
        var netErrRes = Assert.Single(await service.FetchLeagueDayAsync(nba, today));
        Assert.Equal(EspnFetchStatus.Missing, netErrRes.Status);
        Assert.Equal(EspnMissingReason.HttpError, netErrRes.MissingReason);
    }

    [Fact]
    public async Task Task9SharedTransport_RunSingleFlightWithOverallCancellation_CancelsBucketWaitWithoutHttp()
    {
        var clock = new FakeTimeProvider(new DateTimeOffset(2026, 11, 29, 15, 0, 0, TimeSpan.Zero));
        var handler = new FakeHttpHandler(_ => JsonResponse("""{"injuries":[]}"""));
        using var service = CreateService(handler, clock);

        for (var i = 0; i < 60; i++)
        {
            await service.SendBudgetedGetAsync("nfl", $"/drain/{i}", CancellationToken.None);
        }

        // Queue 10 requests ahead so tokens aren't free for summary until t=11s (> 4s overall deadline).
        var aheadFillers = Enumerable.Range(0, 10)
            .Select(i => service.SendBudgetedGetAsync("nfl", $"/ahead/{i}", CancellationToken.None))
            .ToArray();

        using var overall4s = new CancellationTokenSource(TimeSpan.FromSeconds(4), clock);
        var caller1Task = service.RunSingleFlightAsync(
            "summary|401999001",
            ct => service.SendBudgetedGetAsync("nfl", "/apis/site/v2/sports/football/nfl/summary?event=401999001", ct),
            overall4s.Token);

        clock.Advance(TimeSpan.FromSeconds(4));
        await Assert.ThrowsAnyAsync<OperationCanceledException>(async () => await caller1Task.WaitAsync(TimeSpan.FromSeconds(5)));

        // Drain the 10 queued fillers + send a probe to verify the canceled single-flight never hit HTTP.
        clock.Advance(TimeSpan.FromSeconds(15));
        await Task.WhenAll(aheadFillers).WaitAsync(TimeSpan.FromSeconds(5));
        var probe = await service.SendBudgetedGetAsync("nfl", "/probe", CancellationToken.None).WaitAsync(TimeSpan.FromSeconds(5));
        Assert.True(probe.IsSuccess);
        Assert.DoesNotContain(handler.RequestUrls, u => u.Contains("summary?event=401999001", StringComparison.Ordinal));
    }

    [Fact]
    public async Task RunBackfillAsync_SupersededWhileBlockedThenDisposed_CancelsWithoutDisposingInUseCts()
    {
        var clock = new FakeTimeProvider(new DateTimeOffset(2026, 11, 29, 15, 0, 0, TimeSpan.Zero));
        var run1Entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var run2Entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var neverRelease = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        var handler = new FakeHttpHandler(async (req, ct) =>
        {
            var url = req.RequestUri!.ToString();
            if (url.Contains("/nfl/", StringComparison.Ordinal))
            {
                run1Entered.TrySetResult();
                await neverRelease.Task.WaitAsync(ct).ConfigureAwait(false);
            }
            else if (url.Contains("/nba/", StringComparison.Ordinal))
            {
                run2Entered.TrySetResult();
                await neverRelease.Task.WaitAsync(ct).ConfigureAwait(false);
            }

            return JsonResponse(ValidEmptyJson);
        });

        var nfl = Leagues.All.Single(l => l.Id == "nfl");
        var nba = Leagues.All.Single(l => l.Id == "nba");
        using var service = CreateService(handler, clock, new SportsOptions { ScheduleDays = 7 });

        var run1 = service.RunBackfillAsync(new[] { nfl }, scheduleDays: 7);
        await run1Entered.Task.WaitAsync(TimeSpan.FromSeconds(5));

        var run2 = service.RunBackfillAsync(new[] { nba }, scheduleDays: 7);
        var run1Results = await run1.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Empty(run1Results);

        await run2Entered.Task.WaitAsync(TimeSpan.FromSeconds(5));

        service.Dispose();
        var run2Results = await run2.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Empty(run2Results);

        await Assert.ThrowsAsync<ObjectDisposedException>(
            () => service.RunBackfillAsync(new[] { nba }, scheduleDays: 7));
    }

    [Fact]
    public async Task Dispose_WithActiveAndQueuedTransports_CancelsAndReleasesWithoutObjectDisposedException()
    {
        var clock = new FakeTimeProvider(new DateTimeOffset(2026, 11, 29, 15, 0, 0, TimeSpan.Zero));
        var uninterruptibleEntered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var interruptibleEntered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseUninterruptible = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var neverSet = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        var handler = new FakeHttpHandler(async (req, ct) =>
        {
            var url = req.RequestUri!.ToString();
            if (url.Contains("/active-uninterruptible", StringComparison.Ordinal))
            {
                uninterruptibleEntered.TrySetResult();
                await releaseUninterruptible.Task.ConfigureAwait(false);
                return JsonResponse(ValidSingleGameJson);
            }

            if (url.Contains("/active-interruptible", StringComparison.Ordinal))
            {
                interruptibleEntered.TrySetResult();
                await neverSet.Task.WaitAsync(ct).ConfigureAwait(false);
            }

            return JsonResponse(ValidEmptyJson);
        });

        var service = CreateService(handler, clock);

        // Drain 58 of the 60 initial tokens so the two active probes consume tokens 59 and 60,
        // leaving 0 tokens so the queued probe waits in the token bucket.
        for (var i = 0; i < 58; i++)
        {
            var drain = await service.SendBudgetedGetAsync("nfl", $"/drain/{i}", CancellationToken.None);
            Assert.True(drain.IsSuccess);
        }

        var uninterruptibleTask = service.SendBudgetedGetAsync("nfl", "/active-uninterruptible", CancellationToken.None);
        var interruptibleTask = service.SendBudgetedGetAsync("nfl", "/active-interruptible", CancellationToken.None);

        await uninterruptibleEntered.Task.WaitAsync(TimeSpan.FromSeconds(5));
        await interruptibleEntered.Task.WaitAsync(TimeSpan.FromSeconds(5));

        var queuedTask = service.SendBudgetedGetAsync("nfl", "/queued-in-bucket", CancellationToken.None);
        Assert.False(queuedTask.IsCompleted);

        // Dispose while both active transports hold _concurrencySemaphore and queuedTask waits in _tokenBucket.
        service.Dispose();

        await Assert.ThrowsAsync<ObjectDisposedException>(
            () => service.SendBudgetedGetAsync("nfl", "/after-dispose", CancellationToken.None));

        var interruptibleEx = await Assert.ThrowsAnyAsync<OperationCanceledException>(
            () => interruptibleTask.WaitAsync(TimeSpan.FromSeconds(5)));
        Assert.IsNotType<ObjectDisposedException>(interruptibleEx);

        var queuedEx = await Assert.ThrowsAnyAsync<OperationCanceledException>(
            () => queuedTask.WaitAsync(TimeSpan.FromSeconds(5)));
        Assert.IsNotType<ObjectDisposedException>(queuedEx);
        Assert.DoesNotContain(handler.RequestUrls, u => u.Contains("queued-in-bucket", StringComparison.Ordinal));

        // Now complete the active transport AFTER Dispose() returned; semaphore Release() must not throw ObjectDisposedException.
        releaseUninterruptible.SetResult();
        var activeResponse = await uninterruptibleTask.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.True(activeResponse.IsSuccess);
    }

    [Fact]
    public async Task TokenBucket_ControlledClock_CancelAndCompletionBoundaries_DoNotDeadlockOrLeakTokens()
    {
        var clock = new FakeTimeProvider(new DateTimeOffset(2026, 11, 29, 15, 0, 0, TimeSpan.Zero));
        var handler = new FakeHttpHandler(_ => JsonResponse(ValidEmptyJson));
        using var service = CreateService(handler, clock);

        for (var i = 0; i < 60; i++)
        {
            Assert.True((await service.SendBudgetedGetAsync("nfl", $"/drain/{i}", CancellationToken.None)).IsSuccess);
        }

        // 1. Cancellation timer registered before bucket timer at the exact same 1s boundary:
        //    canceled waiter releases no token, so the next queued waiter receives the 1s token.
        using var ctsFirst = new CancellationTokenSource(TimeSpan.FromSeconds(1), clock);
        var cancelFirstTask = service.SendBudgetedGetAsync("nfl", "/cancel-first", ctsFirst.Token);
        var keepNextTask = service.SendBudgetedGetAsync("nfl", "/keep-next", CancellationToken.None);

        clock.Advance(TimeSpan.FromSeconds(1));
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => cancelFirstTask.WaitAsync(TimeSpan.FromSeconds(5)));
        var keepNextRes = await keepNextTask.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.True(keepNextRes.IsSuccess);

        // 2. Reentrant cancellation callback that acquires the bucket again:
        //    registration disposal / cancel handoff must never hold the bucket gate.
        using var ctsReentrant = new CancellationTokenSource();
        Task<EspnRawResponse>? reentrantEnqueueTask = null;
        using var reentrantProbeReg = ctsReentrant.Token.Register(() =>
        {
            reentrantEnqueueTask = service.SendBudgetedGetAsync("nfl", "/reentrant-after-cancel", CancellationToken.None);
        });

        var canceledTargetTask = service.SendBudgetedGetAsync("nfl", "/canceled-target", ctsReentrant.Token);
        ctsReentrant.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => canceledTargetTask.WaitAsync(TimeSpan.FromSeconds(5)));
        Assert.NotNull(reentrantEnqueueTask);

        clock.Advance(TimeSpan.FromSeconds(1));
        var reentrantRes = await reentrantEnqueueTask!.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.True(reentrantRes.IsSuccess);

        // 3. Waiter completes on timer tick, disposing its registration before ctsLater is canceled.
        using var ctsLater = new CancellationTokenSource();
        var winnerTask = service.SendBudgetedGetAsync("nfl", "/winner", ctsLater.Token);
        clock.Advance(TimeSpan.FromSeconds(1));
        Assert.True((await winnerTask.WaitAsync(TimeSpan.FromSeconds(5))).IsSuccess);
        ctsLater.Cancel();
    }

    [Fact]
    public async Task PriorityWindow_WithScheduleDays1_StillCoversTomorrowEtWithin54Budget()
    {
        // 2026-11-29 18:00Z == 2026-11-29 13:00 EST -> tomorrow ET is 2026-11-30.
        var clock = new FakeTimeProvider(new DateTimeOffset(2026, 11, 29, 18, 0, 0, TimeSpan.Zero));
        var handler = new FakeHttpHandler(_ => JsonResponse(ValidEmptyJson));
        var config = new SportsOptions { ScheduleDays = 1 };
        using var service = CreateService(handler, clock, config);

        var result = await service.FetchPriorityWindowAsync(scheduleDays: 1, cancellationToken: CancellationToken.None);

        Assert.False(result.PriorityTimedOut);
        Assert.Equal("on", result.Health.EnrichmentStatus);
        Assert.Equal(54, result.Days.Count);
        Assert.Equal(54, handler.RequestUrls.Count);
        Assert.Contains(result.Days, d => d.Date == new DateOnly(2026, 11, 28));
        Assert.Contains(result.Days, d => d.Date == new DateOnly(2026, 11, 29));
        Assert.Contains(result.Days, d => d.Date == new DateOnly(2026, 11, 30));
    }

    [Fact]
    public async Task PriorityTimeout_LateHealthyFinalResult_ClearsDegradedBeforeFinalCallbackAndEmitsOnHealthChanged()
    {
        var clock = new FakeTimeProvider(new DateTimeOffset(2026, 11, 29, 15, 0, 0, TimeSpan.Zero));
        var firstBatchEntered = new CountdownEvent(8);
        var enteredCount = 0;
        var releaseAllExceptFinal = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseFinal = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var finalEntered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        var handler = new FakeHttpHandler(async (req, ct) =>
        {
            var url = req.RequestUri!.ToString();
            if (url.Contains("/baseball/mlb/", StringComparison.Ordinal) && url.Contains("dates=20261130", StringComparison.Ordinal))
            {
                finalEntered.TrySetResult();
                await releaseFinal.Task.WaitAsync(ct).ConfigureAwait(false);
                return JsonResponse(ValidSingleGameJson);
            }

            if (Interlocked.Increment(ref enteredCount) <= 8)
            {
                firstBatchEntered.Signal();
            }

            await releaseAllExceptFinal.Task.WaitAsync(ct).ConfigureAwait(false);
            return JsonResponse(ValidEmptyJson);
        });

        using var service = CreateService(handler, clock, new SportsOptions { ScheduleDays = 1 });
        var callbackCount = 0;
        var healthAtEachCallback = new ConcurrentQueue<string>();
        var first53Done = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var healthTransitions = new ConcurrentQueue<EspnHealthSnapshot>();
        var healthChangedTcs = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        service.OnDaysRefreshed += _ =>
        {
            healthAtEachCallback.Enqueue(service.GetHealth().EnrichmentStatus);
            if (Interlocked.Increment(ref callbackCount) >= 53)
            {
                first53Done.TrySetResult();
            }
        };

        service.OnHealthChanged += h =>
        {
            // Confirm subscriber can call GetHealth() without lock inversion / deadlock.
            _ = service.GetHealth();
            healthTransitions.Enqueue(h);
            healthChangedTcs.TrySetResult();
        };

        var priorityTask = service.FetchPriorityWindowAsync(
            scheduleDays: 1,
            priorityDeadline: TimeSpan.FromSeconds(4),
            cancellationToken: CancellationToken.None);
        Assert.True(firstBatchEntered.Wait(TimeSpan.FromSeconds(5)));

        clock.Advance(TimeSpan.FromSeconds(4));
        var window = await priorityTask.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.True(window.PriorityTimedOut);
        Assert.Equal("degraded", window.Health.EnrichmentStatus);
        Assert.All(window.Days, d => Assert.Equal(EspnFetchStatus.Missing, d.Status));

        // Release 53 requests; the 54th (MLB tomorrow) stays pending, so health must stay degraded.
        releaseAllExceptFinal.SetResult();
        await first53Done.Task.WaitAsync(TimeSpan.FromSeconds(5));
        await finalEntered.Task.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal("degraded", service.GetHealth().EnrichmentStatus);
        Assert.Empty(healthTransitions);

        // Release the final 54th request: final OnDaysRefreshed already observes "on", and OnHealthChanged fires once.
        releaseFinal.SetResult();
        await healthChangedTcs.Task.WaitAsync(TimeSpan.FromSeconds(5));
        await service.WaitForBackgroundTasksAsync().WaitAsync(TimeSpan.FromSeconds(5));

        var statuses = healthAtEachCallback.ToArray();
        Assert.Equal(54, statuses.Length);
        Assert.All(statuses.Take(53), s => Assert.Equal("degraded", s));
        Assert.Equal("on", statuses[53]);
        var transitioned = Assert.Single(healthTransitions);
        Assert.Equal("on", transitioned.EnrichmentStatus);
        Assert.False(transitioned.IsDegraded);
    }

    [Fact]
    public async Task PriorityTimeout_StaleBatchAndDispose_DoNotClearNewBatchOrEmitStaleCallbacks()
    {
        var clock = new FakeTimeProvider(new DateTimeOffset(2026, 11, 29, 15, 0, 0, TimeSpan.Zero));
        var nfl = Leagues.All.Single(l => l.Id == "nfl");
        var nba = Leagues.All.Single(l => l.Id == "nba");
        var batch1Entered = new CountdownEvent(3);
        var releaseBatch1 = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var batchMode = 1;

        var handler = new FakeHttpHandler(async (_, ct) =>
        {
            if (Volatile.Read(ref batchMode) == 1)
            {
                batch1Entered.Signal();
                await releaseBatch1.Task.WaitAsync(ct).ConfigureAwait(false);
                return JsonResponse(ValidEmptyJson);
            }

            return new HttpResponseMessage(HttpStatusCode.InternalServerError);
        });

        using var service = CreateService(handler, clock);
        var staleCallbacks = 0;
        var staleHealthTransitions = 0;
        service.OnDaysRefreshed += _ => Interlocked.Increment(ref staleCallbacks);
        service.OnHealthChanged += _ => Interlocked.Increment(ref staleHealthTransitions);

        var batch1Task = service.FetchPriorityWindowAsync(
            new[] { nfl },
            scheduleDays: 1,
            priorityDeadline: TimeSpan.FromSeconds(4),
            cancellationToken: CancellationToken.None);
        Assert.True(batch1Entered.Wait(TimeSpan.FromSeconds(5)));
        clock.Advance(TimeSpan.FromSeconds(4));
        var batch1Result = await batch1Task.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.True(batch1Result.PriorityTimedOut);

        // Start Batch 2 on a distinct league so it does not coalesce onto still-pending Batch 1 single-flight keys,
        // failing with HTTP 500 -> Batch 2 is now active and degraded.
        Volatile.Write(ref batchMode, 2);
        var batch2Result = await service.FetchPriorityWindowAsync(new[] { nba }, scheduleDays: 1, cancellationToken: CancellationToken.None);
        Assert.Equal("degraded", batch2Result.Health.EnrichmentStatus);

        // Unblock Batch 1 after Batch 2 superseded it: Batch 1 must not clear degraded or emit stale callbacks.
        releaseBatch1.SetResult();
        await service.WaitForBackgroundTasksAsync().WaitAsync(TimeSpan.FromSeconds(5));

        Assert.Equal(0, Volatile.Read(ref staleCallbacks));
        Assert.Equal(0, Volatile.Read(ref staleHealthTransitions));
        Assert.Equal("degraded", service.GetHealth().EnrichmentStatus);

        // Shutdown guard: disposing service while a priority batch is pending suppresses late callbacks.
        var releaseBatch3 = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var batch3Entered = new CountdownEvent(3);
        var handler3 = new FakeHttpHandler(async (_, ct) =>
        {
            batch3Entered.Signal();
            await releaseBatch3.Task.WaitAsync(ct).ConfigureAwait(false);
            return JsonResponse(ValidEmptyJson);
        });
        var service3 = CreateService(handler3, clock);
        var afterDisposeCallbacks = 0;
        service3.OnDaysRefreshed += _ => Interlocked.Increment(ref afterDisposeCallbacks);
        service3.OnHealthChanged += _ => Interlocked.Increment(ref afterDisposeCallbacks);

        var batch3Task = service3.FetchPriorityWindowAsync(
            new[] { nfl },
            scheduleDays: 1,
            priorityDeadline: TimeSpan.FromSeconds(4),
            cancellationToken: CancellationToken.None);
        Assert.True(batch3Entered.Wait(TimeSpan.FromSeconds(5)));
        clock.Advance(TimeSpan.FromSeconds(4));
        var batch3Result = await batch3Task.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.True(batch3Result.PriorityTimedOut);

        service3.Dispose();
        releaseBatch3.TrySetResult();
        await service3.WaitForBackgroundTasksAsync().WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal(0, Volatile.Read(ref afterDisposeCallbacks));
    }

    private static LeagueScheduleService CreateService(
        FakeHttpHandler handler,
        TimeProvider timeProvider,
        SportsOptions? config = null)
    {
        var factory = new HandlerHttpClientFactory(handler);
        var effectiveConfig = config ?? new SportsOptions();
        return new LeagueScheduleService(
            factory,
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

    private static string? ExtractQueryParam(string url, string name)
    {
        var query = new Uri(url).Query.TrimStart('?').Split('&', StringSplitOptions.RemoveEmptyEntries);
        foreach (var pair in query)
        {
            var idx = pair.IndexOf('=', StringComparison.Ordinal);
            if (idx > 0 && string.Equals(pair[..idx], name, StringComparison.Ordinal))
            {
                return Uri.UnescapeDataString(pair[(idx + 1)..]);
            }
        }

        return null;
    }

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

    /// <summary>
    /// Minimal deterministic <see cref="TimeProvider"/> that fires registered timers in chronological order
    /// as time advances via <see cref="Advance"/>.
    /// </summary>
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
