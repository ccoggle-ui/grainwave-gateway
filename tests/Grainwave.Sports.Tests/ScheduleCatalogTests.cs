// SPDX-License-Identifier: AGPL-3.0-or-later
// Ported from JellyLive (owner-authored, relicensed by the author).
//
// Source file: Jellyfin.Plugin.WLiveTv.Tests\Sports\ScheduleCatalogTests.cs
// Omitted Jellyfin-only test:
//   - V1WindowThresholds_IntegratedNearOutsideEspnGames_DoNotDropOrShiftRealProgrammes
//     (asserts exclusively on Jellyfin v1 GameIndex.Current and GameIndex.Build thresholds,
//     which have no counterpart in Grainwave.Sports; DispatcharrGameIndex arrives in todo 28).
// Integrated tests that originally constructed Jellyfin GameIndex / ChannelIndex / SliceLibraryProxy
// / UserChannelView are driven through FakeGameChannelSource : IGameChannelSource and channel-id
// visibility sets/maps without weakening any catalog assertions.
// Added tests:
//   - CorruptAliasFile_IsRenamedToBad_AndStartsEmptyStore
//   - AddGrainwaveSports_RegistersScheduleCatalogAsSingleton

using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using Grainwave.Sports;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;
using Xunit.Abstractions;

namespace Grainwave.Sports.Tests;

public sealed class ScheduleCatalogTests : IDisposable
{
    private static readonly string FixturesDir = FindFixturesDir();
    private readonly string _tempDir;
    private readonly ITestOutputHelper _output;

    public ScheduleCatalogTests(ITestOutputHelper output)
    {
        _output = output;
        _tempDir = Path.Combine(Path.GetTempPath(), "grainwave-catalog-" + Guid.NewGuid().ToString("N"));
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
    public void EspnOnlyGame_HasEmptyChannels_AndGameFiveDaysOutIsBeyondHorizonPending()
    {
        var clock = new FakeTimeProvider(new DateTimeOffset(2026, 11, 29, 15, 0, 0, TimeSpan.Zero));
        var now = clock.GetUtcNow().UtcDateTime;
        using var leagueService = CreateLeagueService(clock, _ => JsonResponse("""{"events":[]}"""));
        using var catalog = new ScheduleCatalog(leagueService, NullLogger<ScheduleCatalog>.Instance, _tempDir, clock);

        var espn2Nba = File.ReadAllBytes(Path.Combine(FixturesDir, "espn2-nba-20261130.json"));
        var nbaGames = LeagueScheduleService.ParseScoreboard(Leagues.Resolve(new[] { "nba" }).Single(), espn2Nba);
        Assert.NotEmpty(nbaGames);

        var dayTodayGame = nbaGames[0] with { StartUtc = now.AddHours(6) };
        var dayTwoOutGame = nbaGames[0] with { EventId = "999002", StartUtc = now.AddHours(36) };
        var dayFiveOutGame = new ScheduledGame(
            "nfl",
            "KC @ BUF",
            now.AddDays(5),
            new[] { "kansas city chiefs", "chiefs" },
            new[] { "buffalo bills", "bills" },
            "999005",
            new ScheduledTeam("12", "Kansas City Chiefs", "KC"),
            new ScheduledTeam("2", "Buffalo Bills", "BUF"),
            State: "pre",
            Detail: "Sun 1:00 PM");

        var chId = Guid.NewGuid().ToString("N");
        var beyondHorizonGame = new ChannelGame(
            string.Empty,
            "nfl",
            "NFL: Kansas City Chiefs at Buffalo Bills",
            new DateTimeOffset(now.AddDays(5), TimeSpan.Zero),
            new DateTimeOffset(now.AddDays(5).AddHours(3), TimeSpan.Zero),
            "Kansas City Chiefs",
            "Buffalo Bills",
            new[]
            {
                new ChannelGameChannel(
                    chId,
                    "488",
                    "[USA] ESPN",
                    "linear",
                    "NFL: Kansas City Chiefs at Buffalo Bills",
                    new DateTimeOffset(now.AddDays(5), TimeSpan.Zero),
                    new DateTimeOffset(now.AddDays(5).AddHours(3), TimeSpan.Zero),
                    Group: "USA SPORTS"),
            });

        var todayEt = new DateOnly(2026, 11, 29);
        var window = new EspnWindowResult(
            new[]
            {
                new EspnDayResult(Leagues.Resolve(new[] { "nba" }).Single(), string.Empty, todayEt, EspnFetchStatus.Ok, new[] { dayTodayGame }, now),
                new EspnDayResult(Leagues.Resolve(new[] { "nba" }).Single(), string.Empty, todayEt.AddDays(1), EspnFetchStatus.Ok, new[] { dayTwoOutGame }, now),
                new EspnDayResult(Leagues.Resolve(new[] { "nfl" }).Single(), string.Empty, todayEt.AddDays(5), EspnFetchStatus.Ok, new[] { dayFiveOutGame }, now),
            },
            PriorityTimedOut: false,
            leagueService.GetHealth());

        var snapshot = catalog.PublishBuild(
            new[] { beyondHorizonGame },
            window,
            now,
            guideGeneration: 1,
            sourceToken: "tok1",
            scheduleDays: 7);

        Assert.Equal(GameIndex.WindowAheadHours, snapshot.ChannelMatchHorizonHours);

        var espnOnlyToday = Assert.Single(snapshot.Games, g => g.Id == "espn:" + dayTodayGame.EventId);
        Assert.Empty(espnOnlyToday.Channels);
        Assert.Null(espnOnlyToday.EndUtc);
        Assert.Equal("basketball", espnOnlyToday.Sport);
        Assert.Equal("matchup", espnOnlyToday.Kind);
        Assert.Equal("none", catalog.GetAvailability(espnOnlyToday, 0, now));

        var twoDaysOut = Assert.Single(snapshot.Games, g => g.Id == "espn:999002");
        Assert.Empty(twoDaysOut.Channels);
        Assert.Equal("pending", catalog.GetAvailability(twoDaysOut, 0, now));

        var fiveDaysOut = Assert.Single(snapshot.Games, g => g.Id == "espn:999005");
        Assert.Empty(fiveDaysOut.Channels);
        Assert.Equal("pending", catalog.GetAvailability(fiveDaysOut, 0, now));
    }

    [Fact]
    public void SameEventIdFromTitleAndChannelName_IsDeduplicatedNotAmbiguous()
    {
        var clock = new FakeTimeProvider(new DateTimeOffset(2026, 11, 27, 15, 0, 0, TimeSpan.Zero));
        var now = clock.GetUtcNow().UtcDateTime;
        using var leagueService = CreateLeagueService(clock, _ => JsonResponse("""{"events":[]}"""));
        using var catalog = new ScheduleCatalog(leagueService, NullLogger<ScheduleCatalog>.Instance, _tempDir, clock);

        var nhlLeague = Leagues.Resolve(new[] { "nhl" }).Single();
        var nhlGames = LeagueScheduleService.ParseScoreboard(nhlLeague, File.ReadAllBytes(Path.Combine(FixturesDir, "espn-nhl-20261127.json")));
        var torBos = Assert.Single(nhlGames, g => g.EventId == "401892795");

        var chId = Guid.NewGuid().ToString("N");
        var start = new DateTimeOffset(torBos.StartUtc, TimeSpan.Zero);
        var end = start.AddHours(3);
        var channelGame = new ChannelGame(
            string.Empty,
            "nhl",
            "Toronto Maple Leafs at Boston Bruins",
            start,
            end,
            "Toronto Maple Leafs",
            "Boston Bruins",
            new[]
            {
                new ChannelGameChannel(chId, "7010", "NHL | TOR/BOS", "teamarr", "Toronto Maple Leafs at Boston Bruins", start, end, Group: "Live Sports | NHL"),
            });

        var window = new EspnWindowResult(
            new[] { new EspnDayResult(nhlLeague, string.Empty, new DateOnly(2026, 11, 27), EspnFetchStatus.Ok, new[] { torBos }, now) },
            false,
            leagueService.GetHealth());

        var snapshot = catalog.PublishBuild(new[] { channelGame }, window, now);

        var matched = Assert.Single(snapshot.Games, g => g.Id == "espn:401892795");
        var matchedCh = Assert.Single(matched.Channels);
        Assert.Equal("teamarr", matchedCh.Source);
        Assert.Equal(torBos.StartUtc, matchedCh.AirStartUtc);
        Assert.Equal(torBos.StartUtc.AddHours(3), matchedCh.AirEndUtc);
        Assert.DoesNotContain(snapshot.Games, g => g.Id.StartsWith("t:", StringComparison.Ordinal));
    }

    [Fact]
    public void TeamarrChannelWithTwoFutureGames30HoursApart_YieldsTwoMatchedGames()
    {
        var clock = new FakeTimeProvider(new DateTimeOffset(2026, 11, 27, 12, 0, 0, TimeSpan.Zero));
        var now = clock.GetUtcNow().UtcDateTime;
        using var leagueService = CreateLeagueService(clock, _ => JsonResponse("""{"events":[]}"""));
        using var catalog = new ScheduleCatalog(leagueService, NullLogger<ScheduleCatalog>.Instance, _tempDir, clock);

        var nhl = Leagues.Resolve(new[] { "nhl" }).Single();
        var g1 = new ScheduledGame(
            "nhl",
            "TOR @ BOS",
            now.AddHours(4),
            new[] { "toronto maple leafs", "maple leafs", "tor" },
            new[] { "boston bruins", "bruins", "bos" },
            "71001",
            new ScheduledTeam("21", "Toronto Maple Leafs", "TOR"),
            new ScheduledTeam("1", "Boston Bruins", "BOS"),
            State: "pre");
        var g2 = new ScheduledGame(
            "nhl",
            "NYR @ CHI",
            now.AddHours(34),
            new[] { "new york rangers", "rangers", "nyr" },
            new[] { "chicago blackhawks", "blackhawks", "chi" },
            "71002",
            new ScheduledTeam("13", "New York Rangers", "NYR"),
            new ScheduledTeam("4", "Chicago Blackhawks", "CHI"),
            State: "pre");

        var chId = Guid.NewGuid().ToString("N");
        var channelGames = new[]
        {
            new ChannelGame(
                string.Empty,
                "nhl",
                "Toronto Maple Leafs at Boston Bruins",
                new DateTimeOffset(g1.StartUtc, TimeSpan.Zero),
                new DateTimeOffset(g1.StartUtc.AddHours(3), TimeSpan.Zero),
                "Toronto Maple Leafs",
                "Boston Bruins",
                new[]
                {
                    new ChannelGameChannel(chId, "7010", "NHL | Event 01", "teamarr", "Toronto Maple Leafs at Boston Bruins", new DateTimeOffset(g1.StartUtc, TimeSpan.Zero), new DateTimeOffset(g1.StartUtc.AddHours(3), TimeSpan.Zero), Group: "Live Sports | NHL"),
                }),
            new ChannelGame(
                string.Empty,
                "nhl",
                "New York Rangers at Chicago Blackhawks",
                new DateTimeOffset(g2.StartUtc, TimeSpan.Zero),
                new DateTimeOffset(g2.StartUtc.AddHours(3), TimeSpan.Zero),
                "New York Rangers",
                "Chicago Blackhawks",
                new[]
                {
                    new ChannelGameChannel(chId, "7010", "NHL | Event 01", "teamarr", "New York Rangers at Chicago Blackhawks", new DateTimeOffset(g2.StartUtc, TimeSpan.Zero), new DateTimeOffset(g2.StartUtc.AddHours(3), TimeSpan.Zero), Group: "Live Sports | NHL"),
                }),
        };

        var todayEt = new DateOnly(2026, 11, 27);
        var window = new EspnWindowResult(
            new[]
            {
                new EspnDayResult(nhl, string.Empty, todayEt, EspnFetchStatus.Ok, new[] { g1 }, now),
                new EspnDayResult(nhl, string.Empty, todayEt.AddDays(1), EspnFetchStatus.Ok, new[] { g2 }, now),
            },
            false,
            leagueService.GetHealth());

        var snapshot = catalog.PublishBuild(channelGames, window, now, scheduleDays: 7, channelMatchHorizonHours: 72);

        Assert.Equal(2, snapshot.Games.Count);
        var m1 = Assert.Single(snapshot.Games, g => g.Id == "espn:71001");
        var m2 = Assert.Single(snapshot.Games, g => g.Id == "espn:71002");
        Assert.Equal(g1.StartUtc, Assert.Single(m1.Channels).AirStartUtc);
        Assert.Equal(g2.StartUtc, Assert.Single(m2.Channels).AirStartUtc);
    }

    [Fact]
    public void DoubleheaderThreeHoursApartWithProgrammeInBetween_RemainsUnmatched()
    {
        var clock = new FakeTimeProvider(new DateTimeOffset(2026, 11, 27, 10, 0, 0, TimeSpan.Zero));
        var now = clock.GetUtcNow().UtcDateTime;
        using var leagueService = CreateLeagueService(clock, _ => JsonResponse("""{"events":[]}"""));
        using var catalog = new ScheduleCatalog(leagueService, NullLogger<ScheduleCatalog>.Instance, _tempDir, clock);

        var mlb = Leagues.Resolve(new[] { "mlb" }).Single();
        var game1Start = new DateTime(2026, 11, 27, 13, 0, 0, DateTimeKind.Utc);
        var game2Start = new DateTime(2026, 11, 27, 16, 0, 0, DateTimeKind.Utc);

        var game1 = new ScheduledGame(
            "mlb",
            "NYY @ BOS G1",
            game1Start,
            new[] { "new york yankees", "yankees", "nyy" },
            new[] { "boston red sox", "red sox", "bos" },
            "88001",
            new ScheduledTeam("10", "New York Yankees", "NYY"),
            new ScheduledTeam("2", "Boston Red Sox", "BOS"),
            State: "pre");
        var game2 = new ScheduledGame(
            "mlb",
            "NYY @ BOS G2",
            game2Start,
            new[] { "new york yankees", "yankees", "nyy" },
            new[] { "boston red sox", "red sox", "bos" },
            "88002",
            new ScheduledTeam("10", "New York Yankees", "NYY"),
            new ScheduledTeam("2", "Boston Red Sox", "BOS"),
            State: "pre");

        // Starts at 14:30Z -> exactly 90m from both 13:00Z and 16:00Z (delta diff = 0 < 60m)
        var betweenStart = new DateTimeOffset(2026, 11, 27, 14, 30, 0, TimeSpan.Zero);
        var betweenEnd = new DateTimeOffset(2026, 11, 27, 17, 30, 0, TimeSpan.Zero);
        var betweenGame = new ChannelGame(
            string.Empty,
            "mlb",
            "MLB: New York Yankees at Boston Red Sox",
            betweenStart,
            betweenEnd,
            "New York Yankees",
            "Boston Red Sox",
            new[]
            {
                new ChannelGameChannel(Guid.NewGuid().ToString("N"), "488", "[USA] ESPN", "linear", "MLB: New York Yankees at Boston Red Sox", betweenStart, betweenEnd, Group: "USA SPORTS"),
            });

        var window = new EspnWindowResult(
            new[] { new EspnDayResult(mlb, string.Empty, new DateOnly(2026, 11, 27), EspnFetchStatus.Ok, new[] { game1, game2 }, now) },
            false,
            leagueService.GetHealth());

        var snapshot = catalog.PublishBuild(new[] { betweenGame }, window, now);

        var espn1 = Assert.Single(snapshot.Games, g => g.Id == "espn:88001");
        var espn2 = Assert.Single(snapshot.Games, g => g.Id == "espn:88002");
        Assert.Empty(espn1.Channels);
        Assert.Empty(espn2.Channels);

        var unmatched = Assert.Single(snapshot.Games, g => g.Id.StartsWith("t:", StringComparison.Ordinal));
        Assert.Single(unmatched.Channels);
        Assert.Equal("unknown", unmatched.State);
    }

    [Fact]
    public void F1TeamarrChannel_ProducesSportOtherKindEvent()
    {
        var clock = new FakeTimeProvider(new DateTimeOffset(2026, 11, 29, 15, 0, 0, TimeSpan.Zero));
        var now = clock.GetUtcNow().UtcDateTime;
        using var leagueService = CreateLeagueService(clock, _ => JsonResponse("""{"events":[]}"""));
        using var catalog = new ScheduleCatalog(leagueService, NullLogger<ScheduleCatalog>.Instance, _tempDir, clock);

        var start = new DateTimeOffset(now.AddHours(2), TimeSpan.Zero);
        var end = new DateTimeOffset(now.AddHours(4), TimeSpan.Zero);
        var f1Game = new ChannelGame(
            string.Empty,
            "f1",
            "Formula 1: Las Vegas Grand Prix - Race",
            start,
            end,
            Channels: new[]
            {
                new ChannelGameChannel(Guid.NewGuid().ToString("N"), "7050", "F1 | Las Vegas GP", "teamarr", "Formula 1: Las Vegas Grand Prix - Race", start, end, Group: "Live Sports | F1"),
            },
            LeagueName: "F1",
            Sport: "other");

        var emptyWindow = new EspnWindowResult(Array.Empty<EspnDayResult>(), false, leagueService.GetHealth());
        var snapshot = catalog.PublishBuild(new[] { f1Game }, emptyWindow, now);

        var f1 = Assert.Single(snapshot.Games);
        Assert.StartsWith("t:", f1.Id, StringComparison.Ordinal);
        Assert.Equal("other", f1.Sport);
        Assert.Equal("f1", f1.League);
        Assert.Equal("F1", f1.LeagueName);
        Assert.Equal("event", f1.Kind);
        Assert.Equal("Formula 1: Las Vegas Grand Prix - Race", f1.Title);
        Assert.Null(f1.Away);
        Assert.Null(f1.Home);
        Assert.Single(f1.Channels);
    }

    [Fact]
    public async Task PriorityDeadlineWithAllEspnStalled_PublishesGuideBackedCatalogWithin15sFakeClock()
    {
        var start = new DateTimeOffset(2026, 11, 29, 15, 0, 0, TimeSpan.Zero);
        var clock = new FakeTimeProvider(start);
        var now = clock.GetUtcNow().UtcDateTime;
        var allRequestsStarted = new CountdownEvent(8); // EspnFetchCoordinator.MaxConcurrentRequests = 8

        var handler = new FakeHttpHandler(async (_, ct) =>
        {
            allRequestsStarted.Signal();
            await Task.Delay(Timeout.InfiniteTimeSpan, clock, ct).ConfigureAwait(false);
            return JsonResponse("""{"events":[]}""");
        });

        var options = new SportsOptions { ScheduleDays = 1, EnableEspnEnrichment = true, DataDirectory = _tempDir };
        var source = new FakeGameChannelSource(new[]
        {
            new ChannelGame(
                string.Empty,
                "nhl",
                "Toronto Maple Leafs at Boston Bruins",
                new DateTimeOffset(now.AddHours(2), TimeSpan.Zero),
                new DateTimeOffset(now.AddHours(5), TimeSpan.Zero),
                "Toronto Maple Leafs",
                "Boston Bruins",
                new[]
                {
                    new ChannelGameChannel(Guid.NewGuid().ToString("N"), "7010", "NHL | TOR/BOS", "teamarr", "Toronto Maple Leafs at Boston Bruins", new DateTimeOffset(now.AddHours(2), TimeSpan.Zero), new DateTimeOffset(now.AddHours(5), TimeSpan.Zero), Group: "Live Sports | NHL"),
                }),
            new ChannelGame(
                string.Empty,
                "f1",
                "Formula 1 Qualifying",
                new DateTimeOffset(now.AddHours(3), TimeSpan.Zero),
                new DateTimeOffset(now.AddHours(4), TimeSpan.Zero),
                Channels: new[]
                {
                    new ChannelGameChannel(Guid.NewGuid().ToString("N"), "7050", "F1 | Qualifying", "teamarr", "Formula 1 Qualifying", new DateTimeOffset(now.AddHours(3), TimeSpan.Zero), new DateTimeOffset(now.AddHours(4), TimeSpan.Zero), Group: "Live Sports | F1"),
                },
                LeagueName: "F1",
                Sport: "other"),
        });

        using var leagueService = CreateLeagueService(clock, handler, () => options);
        using var catalog = new ScheduleCatalog(leagueService, NullLogger<ScheduleCatalog>.Instance, _tempDir, clock, () => options, source);

        var buildTask = catalog.BuildAsync(now, scheduleDays: 1, cancellationToken: CancellationToken.None);
        Assert.True(allRequestsStarted.Wait(TimeSpan.FromSeconds(5)));

        // Advance fake clock by the 15 s priority budget deadline.
        clock.Advance(LeagueScheduleService.DefaultPriorityDeadline);
        await buildTask.WaitAsync(TimeSpan.FromSeconds(5));

        Assert.NotNull(catalog.Current);
        Assert.Equal("degraded", catalog.Current!.EnrichmentStatus);
        Assert.Equal(2, catalog.Current.Games.Count);
        Assert.Contains(catalog.Current.Games, g => g.Id.StartsWith("t:", StringComparison.Ordinal) && g.League == "nhl" && g.Kind == "matchup");
        Assert.Contains(catalog.Current.Games, g => g.Id.StartsWith("t:", StringComparison.Ordinal) && g.Sport == "other" && g.Kind == "event");
        Assert.Equal(1, source.CallCount);
    }

    [Fact]
    public async Task BackfillPending_PublishesPriorityThenMergesLateDayWithoutGuideRebuildOrPrewarm()
    {
        var start = new DateTimeOffset(2026, 11, 29, 15, 0, 0, TimeSpan.Zero); // ET 2026-11-29
        var clock = new FakeTimeProvider(start);
        var backfillDayGate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var nbaBytes = File.ReadAllBytes(Path.Combine(FixturesDir, "espn2-nba-20261130.json"));
        var nbaGames = LeagueScheduleService.ParseScoreboard(Leagues.Resolve(new[] { "nba" }).Single(), nbaBytes);
        var targetNba = nbaGames[0];
        var airStart = new DateTime(2026, 12, 1, 20, 0, 0, DateTimeKind.Utc);
        var backfillJson = BuildSingleGameScoreboardJson(targetNba.EventId!, airStart, targetNba.Away!, targetNba.Home!);

        var handler = new FakeHttpHandler(async (req, ct) =>
        {
            var url = req.RequestUri!.ToString();
            if (url.Contains("dates=20261201", StringComparison.Ordinal) && url.Contains("/basketball/nba/", StringComparison.Ordinal))
            {
                await backfillDayGate.Task.WaitAsync(ct).ConfigureAwait(false);
                return JsonResponse(backfillJson);
            }

            if (url.Contains("dates=20261201", StringComparison.Ordinal)
                || url.Contains("dates=20261202", StringComparison.Ordinal)
                || url.Contains("dates=20261203", StringComparison.Ordinal)
                || url.Contains("dates=20261204", StringComparison.Ordinal)
                || url.Contains("dates=20261205", StringComparison.Ordinal))
            {
                await backfillDayGate.Task.WaitAsync(ct).ConfigureAwait(false);
                return JsonResponse("""{"events":[]}""");
            }

            return JsonResponse("""{"events":[]}""");
        });

        var options = new SportsOptions { ScheduleDays = 7, EnableEspnEnrichment = true, DataDirectory = _tempDir };
        var source = new FakeGameChannelSource(new[]
        {
            new ChannelGame(
                string.Empty,
                "nba",
                $"{targetNba.Away!.Name} at {targetNba.Home!.Name}",
                new DateTimeOffset(airStart, TimeSpan.Zero),
                new DateTimeOffset(airStart.AddHours(3), TimeSpan.Zero),
                targetNba.Away.Name,
                targetNba.Home.Name,
                new[]
                {
                    new ChannelGameChannel(
                        Guid.NewGuid().ToString("N"),
                        "7012",
                        $"NBA | {targetNba.Away.Abbreviation}/{targetNba.Home.Abbreviation}",
                        "teamarr",
                        $"{targetNba.Away.Name} at {targetNba.Home.Name}",
                        new DateTimeOffset(airStart, TimeSpan.Zero),
                        new DateTimeOffset(airStart.AddHours(3), TimeSpan.Zero),
                        Group: "Live Sports | NBA"),
                }),
        });

        using var leagueService = CreateLeagueService(clock, handler, () => options);
        using var catalog = new ScheduleCatalog(leagueService, NullLogger<ScheduleCatalog>.Instance, _tempDir, clock, () => options, source);

        // Catalog must publish immediately with backfill still pending.
        await catalog.BuildAsync(clock.GetUtcNow().UtcDateTime, scheduleDays: 7, channelMatchHorizonHours: 72, cancellationToken: CancellationToken.None);
        Assert.Equal(1, source.CallCount);
        var initialSnapshot = catalog.Current!;
        Assert.NotNull(initialSnapshot);
        var initialGame = Assert.Single(initialSnapshot.Games);
        Assert.StartsWith("t:", initialGame.Id, StringComparison.Ordinal);

        var updatedTcs = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        catalog.Updated += () =>
        {
            if (catalog.Current?.Games.Any(g => g.Id == "espn:" + targetNba.EventId) == true)
            {
                updatedTcs.TrySetResult();
            }
        };

        // Release day+2 backfill with a fresh response per HTTP request.
        backfillDayGate.SetResult();

        await updatedTcs.Task.WaitAsync(TimeSpan.FromSeconds(5));

        var merged = Assert.Single(catalog.Current!.Games, g => g.Id == "espn:" + targetNba.EventId);
        Assert.Single(merged.Channels);
        Assert.Contains(initialGame.Id, merged.Aliases);
        Assert.Equal(merged.Id, catalog.Resolve(initialGame.Id)?.Id);

        // No channel source re-query fired on backfill merge.
        Assert.Equal(1, source.CallCount);

        catalog.Dispose();
        await leagueService.WaitForBackgroundTasksAsync().WaitAsync(TimeSpan.FromSeconds(5));
    }

    [Fact]
    public void AliasStore_PersistsToDisk_ExpiresAt48h_CapsAt2000_AndHandlesMalformedJson()
    {
        var clock = new FakeTimeProvider(new DateTimeOffset(2026, 11, 29, 15, 0, 0, TimeSpan.Zero));
        var now = clock.GetUtcNow().UtcDateTime;
        using var leagueService = CreateLeagueService(clock, _ => JsonResponse("""{"events":[]}"""));

        // 1. Merge t: -> espn: and verify persistence without raw ESPN payload/logos.
        string provisionalId;
        var nhl = Leagues.Resolve(new[] { "nhl" }).Single();
        var nhlGame = new ScheduledGame(
            "nhl",
            "TOR @ BOS",
            now.AddHours(4),
            new[] { "toronto maple leafs", "tor" },
            new[] { "boston bruins", "bos" },
            "901234",
            new ScheduledTeam("21", "Toronto Maple Leafs", "TOR", Logo: "https://a.espncdn.com/combiner/i?img=/i/teamlogos/nhl/500/tor.png&w=64&h=64"),
            new ScheduledTeam("1", "Boston Bruins", "BOS"));
        var airStart = new DateTimeOffset(nhlGame.StartUtc, TimeSpan.Zero);
        var airEnd = airStart.AddHours(3);
        var channelGame = new ChannelGame(
            string.Empty,
            "nhl",
            "Toronto Maple Leafs at Boston Bruins",
            airStart,
            airEnd,
            "Toronto Maple Leafs",
            "Boston Bruins",
            new[]
            {
                new ChannelGameChannel(Guid.NewGuid().ToString("N"), "7010", "NHL | TOR/BOS", "teamarr", "Toronto Maple Leafs at Boston Bruins", airStart, airEnd, Group: "Live Sports | NHL"),
            });

        using (var catalog = new ScheduleCatalog(leagueService, NullLogger<ScheduleCatalog>.Instance, _tempDir, clock))
        {
            var empty = new EspnWindowResult(Array.Empty<EspnDayResult>(), false, leagueService.GetHealth());
            var s1 = catalog.PublishBuild(new[] { channelGame }, empty, now);
            provisionalId = Assert.Single(s1.Games).Id;
            Assert.StartsWith("t:", provisionalId, StringComparison.Ordinal);

            var dayEt = DateOnly.FromDateTime(nhlGame.StartUtc.AddHours(-5));
            Assert.True(catalog.ApplyDaysRefreshed(new[]
            {
                new EspnDayResult(nhl, string.Empty, dayEt, EspnFetchStatus.Ok, new[] { nhlGame }, now),
            }));

            Assert.Equal("espn:901234", catalog.Resolve(provisionalId)?.Id);
        }

        var aliasFilePath = Path.Combine(_tempDir, SportsAliasStore.FileName);
        Assert.True(File.Exists(aliasFilePath));
        var persistedText = File.ReadAllText(aliasFilePath);
        Assert.Contains(provisionalId, persistedText, StringComparison.Ordinal);
        Assert.Contains("espn:901234", persistedText, StringComparison.Ordinal);
        Assert.DoesNotContain("espncdn.com", persistedText, StringComparison.Ordinal);

        // 2. Reload from disk before 48h -> resolves; after 48h -> expires.
        using (var reloaded = new ScheduleCatalog(leagueService, NullLogger<ScheduleCatalog>.Instance, _tempDir, clock))
        {
            Assert.Equal("espn:901234", reloaded.ResolveId(provisionalId));
            clock.Advance(TimeSpan.FromHours(48));
            Assert.Equal(provisionalId, reloaded.ResolveId(provisionalId));
            Assert.Equal(0, reloaded.AliasCount);
        }

        // 3. Enforce max 2000 entries (evicting oldest).
        var store = new SportsAliasStore(_tempDir, clock, NullLogger.Instance);
        var batch = new List<(string Alias, string Target)>(2050);
        for (var i = 0; i < 2050; i++)
        {
            batch.Add(($"t:{i:x12}", $"espn:{100000 + i}"));
        }

        // Insert first 100 earlier, then remaining 1950 1 minute later so oldest are deterministic.
        store.RecordBatchAndSnapshotByTarget(batch.Take(100), clock.GetUtcNow().UtcDateTime);
        clock.Advance(TimeSpan.FromMinutes(1));
        store.RecordBatchAndSnapshotByTarget(batch.Skip(100), clock.GetUtcNow().UtcDateTime);

        Assert.Equal(SportsAliasStore.MaxEntries, store.Count);
        Assert.Equal($"t:{0:x12}", store.ResolveId($"t:{0:x12}")); // oldest evicted
        Assert.Equal("espn:102049", store.ResolveId($"t:{2049:x12}")); // newest retained

        // 4. Malformed JSON on disk is renamed .bad and starts an empty store without throwing.
        File.WriteAllText(aliasFilePath, "{ this is not valid json !!!");
        using var recovered = new ScheduleCatalog(leagueService, NullLogger<ScheduleCatalog>.Instance, _tempDir, clock);
        Assert.Equal(0, recovered.AliasCount);
        Assert.False(File.Exists(aliasFilePath));
        Assert.True(File.Exists(aliasFilePath + ".bad"));
    }

    [Fact]
    public void CorruptAliasFile_IsRenamedToBad_AndStartsEmptyStore()
    {
        var clock = new FakeTimeProvider(new DateTimeOffset(2026, 11, 29, 15, 0, 0, TimeSpan.Zero));
        var aliasFilePath = Path.Combine(_tempDir, SportsAliasStore.FileName);
        var badPath = aliasFilePath + ".bad";

        // Malformed JSON -> moved to .bad, empty store starts, and new records persist cleanly.
        File.WriteAllText(aliasFilePath, "{\"entries\": [corrupt");
        var store = new SportsAliasStore(_tempDir, clock, NullLogger.Instance);
        Assert.Equal(0, store.Count);
        Assert.False(File.Exists(aliasFilePath));
        Assert.True(File.Exists(badPath));
        Assert.Equal("{\"entries\": [corrupt", File.ReadAllText(badPath));

        store.Record("t:abc123", "espn:555666");
        Assert.Equal(1, store.Count);
        Assert.Equal("espn:555666", store.ResolveId("t:abc123"));
        Assert.True(File.Exists(aliasFilePath));

        // Null-entries JSON payload -> also treated as corrupt and overwrites prior .bad cleanly.
        File.WriteAllText(aliasFilePath, "null");
        var storeFromNull = new SportsAliasStore(_tempDir, clock, NullLogger.Instance);
        Assert.Equal(0, storeFromNull.Count);
        Assert.False(File.Exists(aliasFilePath));
        Assert.True(File.Exists(badPath));
        Assert.Equal("null", File.ReadAllText(badPath));
    }

    [Fact]
    public async Task EspnAllLeaguesMissing_CatalogStillContainsChannelMatchedGamesAndOtherEvents()
    {
        var clock = new FakeTimeProvider(new DateTimeOffset(2026, 11, 29, 15, 0, 0, TimeSpan.Zero));
        var now = clock.GetUtcNow().UtcDateTime;
        var options = new SportsOptions { ScheduleDays = 2, EnableEspnEnrichment = true, DataDirectory = _tempDir };
        var source = new FakeGameChannelSource(new[]
        {
            new ChannelGame(
                string.Empty,
                "nba",
                "NBA: Boston Celtics at Miami Heat",
                new DateTimeOffset(now.AddHours(2), TimeSpan.Zero),
                new DateTimeOffset(now.AddHours(5), TimeSpan.Zero),
                "Boston Celtics",
                "Miami Heat",
                new[]
                {
                    new ChannelGameChannel(Guid.NewGuid().ToString("N"), "488", "[USA] ESPN", "linear", "NBA: Boston Celtics at Miami Heat", new DateTimeOffset(now.AddHours(2), TimeSpan.Zero), new DateTimeOffset(now.AddHours(5), TimeSpan.Zero), Group: "USA SPORTS"),
                }),
            new ChannelGame(
                string.Empty,
                "f1",
                "Formula 1: Abu Dhabi GP",
                new DateTimeOffset(now.AddHours(4), TimeSpan.Zero),
                new DateTimeOffset(now.AddHours(6), TimeSpan.Zero),
                Channels: new[]
                {
                    new ChannelGameChannel(Guid.NewGuid().ToString("N"), "7050", "F1 | Grand Prix", "teamarr", "Formula 1: Abu Dhabi GP", new DateTimeOffset(now.AddHours(4), TimeSpan.Zero), new DateTimeOffset(now.AddHours(6), TimeSpan.Zero), Group: "Live Sports | F1"),
                },
                LeagueName: "F1",
                Sport: "other"),
        });

        using var leagueService = CreateLeagueService(clock, _ => new HttpResponseMessage(HttpStatusCode.InternalServerError), () => options);
        using var catalog = new ScheduleCatalog(leagueService, NullLogger<ScheduleCatalog>.Instance, _tempDir, clock, () => options, source);

        await catalog.BuildAsync(now, scheduleDays: 2, cancellationToken: CancellationToken.None);

        Assert.NotNull(catalog.Current);
        Assert.Equal("degraded", catalog.Current!.EnrichmentStatus);
        Assert.Equal(2, catalog.Current.Games.Count);
        Assert.Contains(catalog.Current.Games, g => g.Id.StartsWith("t:", StringComparison.Ordinal) && g.League == "nba" && g.Kind == "matchup");
        Assert.Contains(catalog.Current.Games, g => g.Id.StartsWith("t:", StringComparison.Ordinal) && g.Sport == "other" && g.Kind == "event");
    }

    [Fact]
    public async Task NonAmbiguousNearGame_LiveScoresInPlace_AndCanceledRebuild()
    {
        var clock = new FakeTimeProvider(new DateTimeOffset(2026, 11, 27, 12, 0, 0, TimeSpan.Zero));
        var now = clock.GetUtcNow().UtcDateTime;
        using var leagueService = CreateLeagueService(clock, _ => JsonResponse("""{"events":[]}"""));
        using var catalog = new ScheduleCatalog(leagueService, NullLogger<ScheduleCatalog>.Instance, _tempDir, clock);

        var mlb = Leagues.Resolve(new[] { "mlb" }).Single();
        var game1Start = new DateTime(2026, 11, 27, 13, 0, 0, DateTimeKind.Utc);
        var game2Start = new DateTime(2026, 11, 27, 14, 30, 0, DateTimeKind.Utc);
        var g1 = new ScheduledGame(
            "mlb",
            "NYY @ BOS G1",
            game1Start,
            new[] { "new york yankees", "yankees" },
            new[] { "boston red sox", "red sox" },
            "88010",
            new ScheduledTeam("10", "New York Yankees", "NYY"),
            new ScheduledTeam("2", "Boston Red Sox", "BOS"),
            State: "pre");
        var g2 = new ScheduledGame(
            "mlb",
            "NYY @ BOS G2",
            game2Start,
            new[] { "new york yankees", "yankees" },
            new[] { "boston red sox", "red sox" },
            "88011",
            new ScheduledTeam("10", "New York Yankees", "NYY"),
            new ScheduledTeam("2", "Boston Red Sox", "BOS"),
            State: "pre");

        // Programme at 13:10Z -> delta1 = 10m, delta2 = 80m -> diff = 70m >= 60m -> unambiguously matches g1.
        var progStart = new DateTimeOffset(2026, 11, 27, 13, 10, 0, TimeSpan.Zero);
        var progEnd = new DateTimeOffset(2026, 11, 27, 16, 0, 0, TimeSpan.Zero);
        var channelGame = new ChannelGame(
            string.Empty,
            "mlb",
            "MLB: New York Yankees at Boston Red Sox",
            progStart,
            progEnd,
            "New York Yankees",
            "Boston Red Sox",
            new[]
            {
                new ChannelGameChannel(Guid.NewGuid().ToString("N"), "488", "[USA] ESPN", "linear", "MLB: New York Yankees at Boston Red Sox", progStart, progEnd, Group: "USA SPORTS"),
            });
        var window = new EspnWindowResult(
            new[] { new EspnDayResult(mlb, string.Empty, new DateOnly(2026, 11, 27), EspnFetchStatus.Ok, new[] { g1, g2 }, now) },
            false,
            leagueService.GetHealth());

        var s1 = catalog.PublishBuild(new[] { channelGame }, window, now);
        var matchedG1 = Assert.Single(s1.Games, g => g.Id == "espn:88010");
        Assert.Single(matchedG1.Channels);

        // ApplyLiveScores updates state/scores in place and increments generation.
        var liveUpdate = g1 with
        {
            State = "in",
            Detail = "Top 4th",
            Away = g1.Away! with { Score = "3" },
            Home = g1.Home! with { Score = "1" },
        };
        Assert.True(catalog.ApplyLiveScores(new[] { liveUpdate }, now.AddMinutes(90)));
        Assert.True(catalog.Generation > s1.Generation);
        var updatedG1 = catalog.Resolve("espn:88010")!;
        Assert.Equal("in", updatedG1.State);
        Assert.Equal("Top 4th", updatedG1.Detail);
        Assert.Equal("3", updatedG1.Away?.Score);
        Assert.Equal("1", updatedG1.Home?.Score);

        // Canceled BuildAsync throws OperationCanceledException without altering catalog.
        using var cts = new CancellationTokenSource();
        cts.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => catalog.BuildAsync(now, cancellationToken: cts.Token));
        Assert.Equal(updatedG1.Id, catalog.Resolve("espn:88010")?.Id);
    }

    [Fact]
    public void IndependentAirWindows_PerUserAvailabilityAndNoHiddenChannelLeaks_AndStaleBuildGuard()
    {
        var clock = new FakeTimeProvider(new DateTimeOffset(2026, 11, 27, 18, 30, 0, TimeSpan.Zero));
        var now = clock.GetUtcNow().UtcDateTime;
        using var leagueService = CreateLeagueService(clock, _ => JsonResponse("""{"events":[]}"""));
        using var catalog = new ScheduleCatalog(leagueService, NullLogger<ScheduleCatalog>.Instance, _tempDir, clock);

        var hiddenChId = Guid.NewGuid().ToString("N");
        var visibleChId = Guid.NewGuid().ToString("N");

        var fullView = new Dictionary<string, int>(StringComparer.Ordinal)
        {
            [hiddenChId] = 0,
            [visibleChId] = 1,
        };
        var restrictedView = new Dictionary<string, int>(StringComparer.Ordinal)
        {
            [visibleChId] = 0,
        };

        var nhl = Leagues.Resolve(new[] { "nhl" }).Single();
        var espnGame = new ScheduledGame(
            "nhl",
            "TOR @ BOS",
            now.AddMinutes(-30),
            new[] { "toronto maple leafs", "tor" },
            new[] { "boston bruins", "bos" },
            "555001",
            new ScheduledTeam("21", "Toronto Maple Leafs", "TOR"),
            new ScheduledTeam("1", "Boston Bruins", "BOS"),
            State: "in",
            Detail: "2nd 10:00");

        // Hidden channel is airing now (18:00..21:00); visible channel airs a delayed replay later (19:00..22:00).
        var channelGame = new ChannelGame(
            string.Empty,
            "nhl",
            "Toronto Maple Leafs at Boston Bruins",
            new DateTimeOffset(now.AddMinutes(-30), TimeSpan.Zero),
            new DateTimeOffset(now.AddHours(3.5), TimeSpan.Zero),
            "Toronto Maple Leafs",
            "Boston Bruins",
            new[]
            {
                new ChannelGameChannel(hiddenChId, "10", "Hidden Sports", "linear", "Toronto Maple Leafs at Boston Bruins", new DateTimeOffset(now.AddMinutes(-30), TimeSpan.Zero), new DateTimeOffset(now.AddHours(2.5), TimeSpan.Zero), Group: "Sports", Index: 0),
                new ChannelGameChannel(visibleChId, "20", "Visible Sports", "linear", "Toronto Maple Leafs at Boston Bruins", new DateTimeOffset(now.AddMinutes(30), TimeSpan.Zero), new DateTimeOffset(now.AddHours(3.5), TimeSpan.Zero), Group: "Sports", Index: 1),
            });

        var window = new EspnWindowResult(
            new[] { new EspnDayResult(nhl, string.Empty, new DateOnly(2026, 11, 27), EspnFetchStatus.Ok, new[] { espnGame }, now) },
            false,
            leagueService.GetHealth());

        var s1 = catalog.PublishBuild(new[] { channelGame }, window, now, guideGeneration: 2, buildSequence: 10);
        var game = Assert.Single(s1.Games, g => g.Id == "espn:555001");
        Assert.Equal(2, game.Channels.Count);

        Assert.Equal(2, ScheduleCatalog.CountVisibleChannels(game, fullView, now, out var fullOnNow));
        Assert.True(fullOnNow);

        Assert.Equal(1, ScheduleCatalog.CountVisibleChannels(game, restrictedView, now, out var restrictedOnNow));
        Assert.False(restrictedOnNow); // hidden channel airing now is NOT leaked
        Assert.Equal("available", catalog.GetAvailability(game, 1, now));
        var visibleForRestricted = ScheduleCatalog.GetVisibleChannels(game, restrictedView);
        Assert.Single(visibleForRestricted);
        Assert.Equal(0, visibleForRestricted[0].Idx); // remapped to restricted view

        // Also check IReadOnlySet<string> overloads.
        var restrictedSet = new HashSet<string>(StringComparer.Ordinal) { visibleChId };
        Assert.Equal(1, ScheduleCatalog.CountVisibleChannels(game, restrictedSet, now, out var restrictedSetOnNow));
        Assert.False(restrictedSetOnNow);
        Assert.Single(ScheduleCatalog.GetVisibleChannels(game, restrictedSet));

        // Obsolete build sequence cannot overwrite active snapshot.
        var obsolete = catalog.PublishBuild(Array.Empty<ChannelGame>(), new EspnWindowResult(Array.Empty<EspnDayResult>(), false, leagueService.GetHealth()), now.AddMinutes(-10), guideGeneration: 1, buildSequence: 5);
        Assert.Equal(s1.Generation, obsolete.Generation);
        Assert.Single(catalog.Current!.Games);

        // Dispose unsubscribes OnDaysRefreshed and ignores late callbacks.
        var genBeforeDispose = catalog.Generation;
        catalog.Dispose();
        Assert.False(catalog.ApplyDaysRefreshed(new[]
        {
            new EspnDayResult(nhl, string.Empty, new DateOnly(2026, 11, 27), EspnFetchStatus.Ok, new[] { espnGame }, now.AddMinutes(5)),
        }));
        Assert.Equal(genBeforeDispose, catalog.Generation);
    }

    [Fact]
    public void BoxBFixture_ColdCatalogBuild_CompletesAndPreservesExpectedMatches()
    {
        var fixtureFile = Directory.GetFiles(FixturesDir, "sports-*.json").OrderBy(f => f, StringComparer.Ordinal).Last();
        var options = new JsonSerializerOptions { PropertyNameCaseInsensitive = true };
        var fixture = JsonSerializer.Deserialize<SportsFixture>(File.ReadAllText(fixtureFile), options)!;

        var channels = fixture.Channels
            .OrderBy(c => decimal.TryParse(c.Num, out var n) ? n : decimal.MaxValue)
            .ThenBy(c => c.Name, StringComparer.OrdinalIgnoreCase)
            .Select((c, i) => new FixtureSourceChannel(c.Id!, i, c.Num, c.Name, c.Group))
            .ToList();
        var channelGames = BuildChannelGamesFromFixture(
            channels,
            fixture.Programmes,
            fixture.CapturedUtc - TimeSpan.FromHours(6),
            fixture.CapturedUtc + TimeSpan.FromHours(72));

        var dayResults = new List<EspnDayResult>();
        foreach (var file in Directory.GetFiles(FixturesDir, "espn-*.json"))
        {
            var m = Regex.Match(Path.GetFileName(file), @"^espn-(?<league>.+)-(?<date>\d{8})(?:-g(?<grp>\d+))?\.json$");
            if (!m.Success)
            {
                continue;
            }

            var league = Leagues.All.FirstOrDefault(l => l.Id == m.Groups["league"].Value);
            if (league is null)
            {
                continue;
            }

            var date = DateOnly.ParseExact(m.Groups["date"].Value, "yyyyMMdd", CultureInfo.InvariantCulture);
            var parsed = LeagueScheduleService.ParseScoreboard(league, File.ReadAllBytes(file));
            dayResults.Add(new EspnDayResult(league, m.Groups["grp"].Value, date, parsed.Count > 0 ? EspnFetchStatus.Ok : EspnFetchStatus.OkEmpty, parsed, fixture.CapturedUtc));
        }

        var clock = new FakeTimeProvider(new DateTimeOffset(fixture.CapturedUtc));
        using var leagueService = CreateLeagueService(clock, _ => JsonResponse("""{"events":[]}"""));
        using var catalog = new ScheduleCatalog(leagueService, NullLogger<ScheduleCatalog>.Instance, _tempDir, clock);

        var sw = Stopwatch.StartNew();
        var catalogSnap = catalog.PublishBuild(
            channelGames,
            new EspnWindowResult(dayResults, false, leagueService.GetHealth()),
            fixture.CapturedUtc,
            guideGeneration: 1,
            sourceToken: "sample-fixture",
            scheduleDays: 7,
            channelMatchHorizonHours: 72);
        sw.Stop();

        _output.WriteLine($"Local fixture cold ScheduleCatalog build: {sw.ElapsedMilliseconds} ms, catalogGames={catalogSnap.Games.Count}, channels={channels.Count}, programmes={fixture.Programmes.Count}");

        Assert.NotEmpty(catalogSnap.Games);
        Assert.Contains(catalogSnap.Games, g => g.Id == "espn:401856759" && g.Channels.Count >= 50);
        Assert.Contains(catalogSnap.Games, g => g.Id.StartsWith("espn:", StringComparison.Ordinal) && g.Channels.Count == 0);
    }

    [Fact]
    public async Task ScheduleDays1_IntegratedBuild_V2CatalogStaysFilteredToConfiguredDates()
    {
        // 2026-11-29 18:00Z == 2026-11-29 13:00 EST. Tomorrow ET is 2026-11-30.
        var clock = new FakeTimeProvider(new DateTimeOffset(2026, 11, 29, 18, 0, 0, TimeSpan.Zero));
        var now = clock.GetUtcNow().UtcDateTime;

        var nhlTomorrowCarryStart = new DateTime(2026, 11, 30, 14, 0, 0, DateTimeKind.Utc);
        var nhlTomorrowEspnOnlyStart = new DateTime(2026, 11, 30, 20, 0, 0, DateTimeKind.Utc);
        var tor = new ScheduledTeam("21", "Toronto Maple Leafs", "TOR");
        var bos = new ScheduledTeam("1", "Boston Bruins", "BOS");
        var nyr = new ScheduledTeam("13", "New York Rangers", "NYR");
        var chi = new ScheduledTeam("4", "Chicago Blackhawks", "CHI");

        var tomorrowJson = BuildTwoGameScoreboardJson(
            "771001", nhlTomorrowCarryStart, tor, bos,
            "771002", nhlTomorrowEspnOnlyStart, nyr, chi);

        var handler = new FakeHttpHandler(req =>
        {
            var url = req.RequestUri!.ToString();
            if (url.Contains("/hockey/nhl/", StringComparison.Ordinal) && url.Contains("dates=20261130", StringComparison.Ordinal))
            {
                return JsonResponse(tomorrowJson);
            }

            return JsonResponse("""{"events":[]}""");
        });

        var options = new SportsOptions { ScheduleDays = 1, EnableEspnEnrichment = true, DataDirectory = _tempDir };
        var source = new FakeGameChannelSource(new[]
        {
            new ChannelGame(
                string.Empty,
                "nhl",
                "Toronto Maple Leafs at Boston Bruins",
                new DateTimeOffset(nhlTomorrowCarryStart, TimeSpan.Zero),
                new DateTimeOffset(nhlTomorrowCarryStart.AddHours(3), TimeSpan.Zero),
                "Toronto Maple Leafs",
                "Boston Bruins",
                new[]
                {
                    new ChannelGameChannel(Guid.NewGuid().ToString("N"), "7010", "NHL | TOR/BOS", "teamarr", "Toronto Maple Leafs at Boston Bruins", new DateTimeOffset(nhlTomorrowCarryStart, TimeSpan.Zero), new DateTimeOffset(nhlTomorrowCarryStart.AddHours(3), TimeSpan.Zero), Group: "Live Sports | NHL"),
                }),
        });

        using var leagueService = CreateLeagueService(clock, handler, () => options);
        using var catalog = new ScheduleCatalog(leagueService, NullLogger<ScheduleCatalog>.Instance, _tempDir, clock, () => options, source);

        await catalog.BuildAsync(now, scheduleDays: 1, cancellationToken: CancellationToken.None);

        // v2 ScheduleCatalog remains filtered to configured dates (yesterday 11/28 .. today 11/29 when ScheduleDays=1).
        Assert.NotNull(catalog.Current);
        Assert.Equal(new DateOnly(2026, 11, 28), catalog.Current!.MinEtDate);
        Assert.Equal(new DateOnly(2026, 11, 29), catalog.Current.MaxEtDate);
        Assert.DoesNotContain(catalog.Current.Games, g => g.Id == "espn:771001" || g.Id == "espn:771002");
        var v2Game = Assert.Single(catalog.Current.Games);
        Assert.StartsWith("t:", v2Game.Id, StringComparison.Ordinal);
    }

    [Fact]
    public async Task LiveOverlay_SurvivesUnrelatedBackfill_FullRebuild_OlderLive_OlderSameDay_AndSupersededByNewerAuthoritative()
    {
        var t0 = new DateTimeOffset(2026, 11, 29, 15, 0, 0, TimeSpan.Zero);
        var clock = new FakeTimeProvider(t0);
        var now = t0.UtcDateTime;
        var nba = Leagues.Resolve(new[] { "nba" }).Single();
        var nfl = Leagues.Resolve(new[] { "nfl" }).Single();
        var todayEt = new DateOnly(2026, 11, 29);

        var bos = new ScheduledTeam("2", "Boston Celtics", "BOS", Logo: "https://a.espncdn.com/combiner/i?img=/i/teamlogos/nba/500/bos.png&w=64&h=64", Record: "12-3");
        var mia = new ScheduledTeam("14", "Miami Heat", "MIA", Logo: "https://a.espncdn.com/combiner/i?img=/i/teamlogos/nba/500/mia.png&w=64&h=64", Record: "9-6");
        var lal = new ScheduledTeam("13", "Los Angeles Lakers", "LAL");
        var den = new ScheduledTeam("7", "Denver Nuggets", "DEN");
        var gsw = new ScheduledTeam("9", "Golden State Warriors", "GSW");
        var phx = new ScheduledTeam("21", "Phoenix Suns", "PHX");
        var kc = new ScheduledTeam("12", "Kansas City Chiefs", "KC");
        var buf = new ScheduledTeam("2", "Buffalo Bills", "BUF");

        var g1Initial = new ScheduledGame(
            "nba",
            "BOS @ MIA",
            now.AddMinutes(-15),
            new[] { "boston celtics", "bos" },
            new[] { "miami heat", "mia" },
            "500001",
            bos,
            mia,
            State: "pre",
            Detail: "Pre-Game",
            Broadcasts: new[] { new ScheduledBroadcast("national", new[] { "ESPN" }) },
            Venue: new ScheduledVenue("Kaseya Center", "Miami"),
            Odds: new ScheduledOdds("ESPN BET", "BOS -4.5", 218.5, -4.5, -185, 155));

        var gUnrelatedSameDay = new ScheduledGame(
            "nba",
            "LAL @ DEN",
            now.AddHours(3),
            new[] { "los angeles lakers", "lal" },
            new[] { "denver nuggets", "den" },
            "500002",
            lal,
            den,
            State: "pre");

        var handler = new FakeHttpHandler(req =>
        {
            var url = req.RequestUri!.ToString();
            if (url.Contains("/basketball/nba/", StringComparison.Ordinal) && url.Contains("dates=20261129", StringComparison.Ordinal))
            {
                return JsonResponse(BuildTwoGameScoreboardJson(
                    g1Initial.EventId!, g1Initial.StartUtc, bos, mia,
                    gUnrelatedSameDay.EventId!, gUnrelatedSameDay.StartUtc, lal, den,
                    includeMetadataOnFirst: true));
            }

            return JsonResponse("""{"events":[]}""");
        });

        var options = new SportsOptions { ScheduleDays = 2, EnableEspnEnrichment = true, DataDirectory = _tempDir };
        var source = new FakeGameChannelSource(new[]
        {
            new ChannelGame(
                string.Empty,
                "nba",
                "Boston Celtics at Miami Heat",
                new DateTimeOffset(g1Initial.StartUtc, TimeSpan.Zero),
                new DateTimeOffset(g1Initial.StartUtc.AddHours(3), TimeSpan.Zero),
                "Boston Celtics",
                "Miami Heat",
                new[]
                {
                    new ChannelGameChannel(Guid.NewGuid().ToString("N"), "7012", "NBA | BOS/MIA", "teamarr", "Boston Celtics at Miami Heat", new DateTimeOffset(g1Initial.StartUtc, TimeSpan.Zero), new DateTimeOffset(g1Initial.StartUtc.AddHours(3), TimeSpan.Zero), Group: "Live Sports | NBA"),
                }),
        });

        using var leagueService = CreateLeagueService(clock, handler, () => options);
        using var catalog = new ScheduleCatalog(leagueService, NullLogger<ScheduleCatalog>.Instance, _tempDir, clock, () => options, source);

        await catalog.BuildAsync(clock.GetUtcNow().UtcDateTime, scheduleDays: 2, cancellationToken: CancellationToken.None);
        Assert.Equal(1, source.CallCount);

        // 1. Apply live update at t0 + 5m (partial live payload without Broadcasts/Venue/Odds).
        var tLive = now.AddMinutes(5);
        clock.Advance(TimeSpan.FromMinutes(5));
        var liveG1 = new ScheduledGame(
            "nba",
            "BOS @ MIA",
            g1Initial.StartUtc,
            g1Initial.AwayNames,
            g1Initial.HomeNames,
            "500001",
            new ScheduledTeam("2", "Boston Celtics", "BOS", Score: "77"),
            new ScheduledTeam("14", "Miami Heat", "MIA", Score: "72"),
            State: "in",
            Detail: "Q3 4:12");
        Assert.True(catalog.ApplyLiveScores(new[] { liveG1 }, tLive));

        var liveSnap = catalog.Resolve("espn:500001")!;
        Assert.Equal("in", liveSnap.State);
        Assert.Equal("Q3 4:12", liveSnap.Detail);
        Assert.Equal("77", liveSnap.Away?.Score);
        Assert.Equal("72", liveSnap.Home?.Score);
        Assert.Equal("ESPN", liveSnap.Network);
        Assert.Equal("Kaseya Center", liveSnap.Venue?.Name);
        Assert.Equal("BOS -4.5", liveSnap.Odds?.Details);

        // 2. Older live update (t0 + 2m < tLive) is rejected and does not alter state or generation.
        var genBeforeStaleLive = catalog.Generation;
        var staleLive = liveG1 with { State = "pre", Detail = "Stale", Away = liveG1.Away! with { Score = "0" } };
        Assert.False(catalog.ApplyLiveScores(new[] { staleLive }, now.AddMinutes(2)));
        Assert.Equal(genBeforeStaleLive, catalog.Generation);
        Assert.Equal("77", catalog.Resolve("espn:500001")!.Away?.Score);

        // 3. Unrelated later backfill (day+1 NFL at t0 + 6m): live overlay survives, unrelated games intact, no channel source rebuild.
        var backfillNfl = new ScheduledGame(
            "nfl",
            "KC @ BUF",
            now.AddDays(1),
            new[] { "kansas city chiefs", "kc" },
            new[] { "buffalo bills", "buf" },
            "500901",
            kc,
            buf,
            State: "pre");
        Assert.True(catalog.ApplyDaysRefreshed(new[]
        {
            new EspnDayResult(nfl, string.Empty, todayEt.AddDays(1), EspnFetchStatus.Ok, new[] { backfillNfl }, now.AddMinutes(6)),
        }));

        var afterBackfill = catalog.Resolve("espn:500001")!;
        Assert.Equal("in", afterBackfill.State);
        Assert.Equal("77", afterBackfill.Away?.Score);
        Assert.Equal("ESPN", afterBackfill.Network);
        Assert.Equal("Kaseya Center", afterBackfill.Venue?.Name);
        Assert.NotNull(catalog.Resolve("espn:500002"));
        Assert.NotNull(catalog.Resolve("espn:500901"));
        Assert.Equal(1, source.CallCount);

        // 4. Older same-day refresh (t0 + 3m < tLive) adds a new candidate (gAdded) without overwriting live g1 or erasing gUnrelated.
        var gAdded = new ScheduledGame(
            "nba",
            "GSW @ PHX",
            now.AddHours(5),
            new[] { "golden state warriors", "gsw" },
            new[] { "phoenix suns", "phx" },
            "500003",
            gsw,
            phx,
            State: "pre");
        Assert.True(catalog.ApplyDaysRefreshed(new[]
        {
            new EspnDayResult(nba, string.Empty, todayEt, EspnFetchStatus.Ok, new[] { g1Initial, gUnrelatedSameDay, gAdded }, now.AddMinutes(3)),
        }));

        var afterOlderSameDay = catalog.Resolve("espn:500001")!;
        Assert.Equal("in", afterOlderSameDay.State);
        Assert.Equal("Q3 4:12", afterOlderSameDay.Detail);
        Assert.Equal("77", afterOlderSameDay.Away?.Score);
        Assert.NotNull(catalog.Resolve("espn:500002"));
        Assert.NotNull(catalog.Resolve("espn:500003"));

        // 5. Full rebuild hitting cached t0 ESPN scoreboard preserves live overlay (tLive > t0).
        await catalog.BuildAsync(clock.GetUtcNow().UtcDateTime, scheduleDays: 2, cancellationToken: CancellationToken.None);
        var afterFullRebuild = catalog.Resolve("espn:500001")!;
        Assert.Equal("in", afterFullRebuild.State);
        Assert.Equal("Q3 4:12", afterFullRebuild.Detail);
        Assert.Equal("77", afterFullRebuild.Away?.Score);
        Assert.Equal("72", afterFullRebuild.Home?.Score);
        Assert.Equal("ESPN", afterFullRebuild.Network);

        // 6. Newer authoritative same-day data (t0 + 10m > tLive) supersedes older live data.
        var tAuthoritative = now.AddMinutes(10);
        var g1Final = g1Initial with
        {
            State = "post",
            Detail = "Final",
            Away = bos with { Score = "108", Winner = true },
            Home = mia with { Score = "99", Winner = false },
        };
        Assert.True(catalog.ApplyDaysRefreshed(new[]
        {
            new EspnDayResult(nba, string.Empty, todayEt, EspnFetchStatus.Ok, new[] { g1Final, gUnrelatedSameDay, gAdded }, tAuthoritative),
        }));

        var afterSuperseded = catalog.Resolve("espn:500001")!;
        Assert.Equal("post", afterSuperseded.State);
        Assert.Equal("Final", afterSuperseded.Detail);
        Assert.Equal("108", afterSuperseded.Away?.Score);
        Assert.True(afterSuperseded.Away?.Winner);
        Assert.Equal("99", afterSuperseded.Home?.Score);
        Assert.Equal(tAuthoritative, catalog.Current!.EspnAsOfByLeagueDay[(nba.Id, todayEt)]);
    }

    [Fact]
    public async Task ShortScheduleNoBackfill_AllPriorityMissedThenLateHealthy_PublishesRecoveredStatusPreciselyOnce()
    {
        // Case A: ScheduleDays = 2 (no backfill), ALL 54 priority requests missed at deadline, then all 54 complete healthy.
        await AssertAllMissedShortScheduleLateRecoveryAsync(scheduleDays: 2);

        // Case B: ScheduleDays = 1 (no backfill) integrated BuildAsync where the final (54th) request
        // is tomorrow ET (> MaxEtDate so ApplyDaysRefreshed skips it) and OnHealthChanged recovers catalog precisely once.
        await AssertIntegratedScheduleDays1FinalTomorrowRecoveryAsync();
    }

    [Fact]
    public void TeamColorsAndLargeLogo_ParseNormalizeMergeAndSerialize()
    {
        var json = """
        {
          "events": [
            {
              "id": "color-test",
              "date": "2026-11-29T20:00Z",
              "shortName": "ARI @ BUF",
              "competitions": [
                {
                  "competitors": [
                    {
                      "homeAway": "away",
                      "team": {
                        "id": "22",
                        "displayName": "Arizona Cardinals",
                        "shortDisplayName": "Cardinals",
                        "abbreviation": "ARI",
                        "logo": "https://a.espncdn.com/i/teamlogos/nfl/500/ari.png",
                        "color": "A40227",
                        "alternateColor": "FFFFFF"
                      }
                    },
                    {
                      "homeAway": "home",
                      "team": {
                        "id": "2",
                        "displayName": "Buffalo Bills",
                        "abbreviation": "BUF",
                        "color": "#00338d",
                        "alternateColor": "12345"
                      }
                    }
                  ]
                }
              ]
            }
          ]
        }
        """;

        var nfl = Leagues.All.Single(l => l.Id == "nfl");
        var parsed = Assert.Single(LeagueScheduleService.ParseScoreboard(nfl, Encoding.UTF8.GetBytes(json)));

        const string darkLogo = "https://a.espncdn.com/combiner/i?img=/i/teamlogos/nfl/500-dark/ari.png&w=160&h=160";
        Assert.Equal("#a40227", parsed.Away?.Color);
        Assert.Equal("#ffffff", parsed.Away?.AltColor);
        Assert.Equal("https://a.espncdn.com/combiner/i?img=/i/teamlogos/nfl/500/ari.png&w=64&h=64", parsed.Away?.Logo);
        Assert.Equal("https://a.espncdn.com/combiner/i?img=/i/teamlogos/nfl/500/ari.png&w=160&h=160", parsed.Away?.LogoLarge);

        Assert.Null(parsed.Home?.Color);
        Assert.Null(parsed.Home?.AltColor);
        Assert.Null(parsed.Home?.Logo);
        Assert.Null(parsed.Home?.LogoLarge);
        Assert.Equal("Cardinals", parsed.Away?.ShortName);
        Assert.Equal(darkLogo, parsed.Away?.LogoDark);
        Assert.Null(parsed.Home?.ShortName);
        Assert.Null(parsed.Home?.LogoDark);

        var clock = new FakeTimeProvider(new DateTimeOffset(2026, 11, 29, 18, 0, 0, TimeSpan.Zero));
        var now = clock.GetUtcNow().UtcDateTime;
        using var leagueService = CreateLeagueService(clock, _ => JsonResponse("""{"events":[]}"""));
        using var catalog = new ScheduleCatalog(leagueService, NullLogger<ScheduleCatalog>.Instance, _tempDir, clock);

        var window = new EspnWindowResult(
            new[] { new EspnDayResult(nfl, string.Empty, new DateOnly(2026, 11, 29), EspnFetchStatus.Ok, new[] { parsed }, now) },
            false,
            leagueService.GetHealth());
        catalog.PublishBuild(Array.Empty<ChannelGame>(), window, now);

        var liveUpdate = parsed with
        {
            State = "in",
            Detail = "Q1 10:00",
            Away = parsed.Away! with { Score = "7", Color = null, AltColor = null, LogoLarge = null, ShortName = null, LogoDark = null },
            Home = parsed.Home! with { Score = "3", Color = "#00338d", AltColor = null, LogoLarge = null },
        };
        Assert.True(catalog.ApplyLiveScores(new[] { liveUpdate }, now.AddMinutes(5)));

        var merged = catalog.Resolve("espn:color-test")!;
        Assert.Equal("#a40227", merged.Away?.Color);
        Assert.Equal("#ffffff", merged.Away?.AltColor);
        Assert.Equal("https://a.espncdn.com/combiner/i?img=/i/teamlogos/nfl/500/ari.png&w=160&h=160", merged.Away?.LogoLarge);
        Assert.Equal("#00338d", merged.Home?.Color);
        Assert.Null(merged.Home?.AltColor);
        Assert.Null(merged.Home?.LogoLarge);
        Assert.Equal("Cardinals", merged.Away?.ShortName);
        Assert.Equal(darkLogo, merged.Away?.LogoDark);

        var sportsService = new SportsService(() => now);
        Assert.True(SportsService.TryResolveScheduleWindow(
            from: "2026-11-29",
            days: 1,
            tz: SportsService.DefaultTimeZoneId,
            nowUtc: now,
            out var rangeStart,
            out var rangeEnd,
            out var resolvedTimeZone,
            out var resolvedTz,
            out var error));
        Assert.Null(error);

        var payload = sportsService.PrepareSchedule(
            channelToken: "0",
            visibilityHash: "0",
            visibleChannelIds: new HashSet<string>(StringComparer.Ordinal),
            catalogSnapshot: catalog.Current!,
            follows: Array.Empty<FollowedTeamDto>(),
            rangeStart: rangeStart,
            rangeEnd: rangeEnd,
            days: 1,
            timeZone: resolvedTimeZone,
            resolvedTz: resolvedTz).BuildPayload();

        using var doc = JsonDocument.Parse(payload.Utf8Bytes);
        var gameJson = doc.RootElement.GetProperty("games")[0];
        var awayJson = gameJson.GetProperty("away");
        Assert.Equal("#a40227", awayJson.GetProperty("color").GetString());
        Assert.Equal("#ffffff", awayJson.GetProperty("altColor").GetString());
        Assert.Equal("https://a.espncdn.com/combiner/i?img=/i/teamlogos/nfl/500/ari.png&w=160&h=160", awayJson.GetProperty("logoLarge").GetString());

        var homeJson = gameJson.GetProperty("home");
        Assert.Equal("#00338d", homeJson.GetProperty("color").GetString());
        Assert.False(homeJson.TryGetProperty("altColor", out _));
        Assert.False(homeJson.TryGetProperty("logoLarge", out _));
        Assert.Equal("Cardinals", awayJson.GetProperty("shortName").GetString());
        Assert.Equal(darkLogo, awayJson.GetProperty("logoDark").GetString());
        Assert.False(homeJson.TryGetProperty("shortName", out _));
        Assert.False(homeJson.TryGetProperty("logoDark", out _));
    }

    [Fact]
    public void AddGrainwaveSports_RegistersScheduleCatalogAsSingleton()
    {
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddGrainwaveSports(options => options.DataDirectory = _tempDir);

        using var provider = services.BuildServiceProvider();
        var catalog1 = provider.GetRequiredService<ScheduleCatalog>();
        var catalog2 = provider.GetRequiredService<ScheduleCatalog>();
        Assert.Same(catalog1, catalog2);
    }

    private async Task AssertAllMissedShortScheduleLateRecoveryAsync(int scheduleDays)
    {
        var clock = new FakeTimeProvider(new DateTimeOffset(2026, 11, 29, 15, 0, 0, TimeSpan.Zero));
        var now = clock.GetUtcNow().UtcDateTime;
        var allFirstWaveStarted = new CountdownEvent(8);
        var enteredCount = 0;
        var releaseFirst53 = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseFinal = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var finalEntered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var lastLeagueId = Leagues.All[^1].Id;

        var handler = new FakeHttpHandler(async (req, ct) =>
        {
            var url = req.RequestUri!.ToString();
            if (url.Contains($"/{lastLeagueId}/", StringComparison.OrdinalIgnoreCase)
                || (url.Contains(Leagues.All[^1].SportPath, StringComparison.Ordinal) && url.Contains("dates=20261130", StringComparison.Ordinal)))
            {
                if (url.Contains("dates=20261130", StringComparison.Ordinal))
                {
                    finalEntered.TrySetResult();
                    await releaseFinal.Task.WaitAsync(ct).ConfigureAwait(false);
                    return JsonResponse("""{"events":[]}""");
                }
            }

            if (Interlocked.Increment(ref enteredCount) <= 8)
            {
                allFirstWaveStarted.Signal();
            }

            await releaseFirst53.Task.WaitAsync(ct).ConfigureAwait(false);
            return JsonResponse("""{"events":[]}""");
        });

        var localDir = Path.Combine(_tempDir, $"short-allmissed-{scheduleDays}");
        Directory.CreateDirectory(localDir);
        var options = new SportsOptions { ScheduleDays = scheduleDays, EnableEspnEnrichment = true, DataDirectory = localDir };
        using var leagueService = CreateLeagueService(clock, handler, () => options);
        using var catalog = new ScheduleCatalog(leagueService, NullLogger<ScheduleCatalog>.Instance, localDir, clock, () => options);

        var channelGame = new ChannelGame(
            string.Empty,
            "f1",
            "Formula 1 Qualifying",
            new DateTimeOffset(now.AddHours(2), TimeSpan.Zero),
            new DateTimeOffset(now.AddHours(4), TimeSpan.Zero),
            Channels: new[]
            {
                new ChannelGameChannel(Guid.NewGuid().ToString("N"), "7050", "F1 | Qualifying", "teamarr", "Formula 1 Qualifying", new DateTimeOffset(now.AddHours(2), TimeSpan.Zero), new DateTimeOffset(now.AddHours(4), TimeSpan.Zero), Group: "Live Sports | F1"),
            },
            LeagueName: "F1",
            Sport: "other");

        var observedUpdates = new ConcurrentQueue<(long Generation, string Status)>();
        var first53Callbacks = 0;
        var first53Seen = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var recoveredTcs = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        leagueService.OnDaysRefreshed += _ =>
        {
            if (Interlocked.Increment(ref first53Callbacks) >= 53)
            {
                first53Seen.TrySetResult();
            }
        };

        catalog.Updated += () =>
        {
            var snap = catalog.Current;
            if (snap is not null)
            {
                observedUpdates.Enqueue((snap.Generation, snap.EnrichmentStatus));
                if (snap.EnrichmentStatus == "on")
                {
                    recoveredTcs.TrySetResult();
                }
            }
        };

        var priorityTask = leagueService.FetchPriorityWindowAsync(
            scheduleDays: scheduleDays,
            priorityDeadline: TimeSpan.FromSeconds(4),
            cancellationToken: CancellationToken.None);
        Assert.True(allFirstWaveStarted.Wait(TimeSpan.FromSeconds(5)));

        clock.Advance(TimeSpan.FromSeconds(4));
        var espnWindow = await priorityTask.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.True(espnWindow.PriorityTimedOut);
        Assert.All(espnWindow.Days, d => Assert.Equal(EspnFetchStatus.Missing, d.Status));

        catalog.PublishBuild(new[] { channelGame }, espnWindow, now, scheduleDays: scheduleDays);
        Assert.Equal("degraded", catalog.Current!.EnrichmentStatus);
        var degradedGen = catalog.Generation;

        releaseFirst53.SetResult();
        await first53Seen.Task.WaitAsync(TimeSpan.FromSeconds(5));
        await finalEntered.Task.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal("degraded", catalog.Current.EnrichmentStatus);

        releaseFinal.SetResult();
        await recoveredTcs.Task.WaitAsync(TimeSpan.FromSeconds(5));
        await leagueService.WaitForBackgroundTasksAsync().WaitAsync(TimeSpan.FromSeconds(5));

        Assert.Equal("on", catalog.Current.EnrichmentStatus);
        Assert.True(catalog.Generation > degradedGen);

        var onUpdates = observedUpdates.Where(u => u.Status == "on").ToList();
        Assert.Single(onUpdates);
        Assert.True(onUpdates[0].Generation > degradedGen);
    }

    private async Task AssertIntegratedScheduleDays1FinalTomorrowRecoveryAsync()
    {
        var clock = new FakeTimeProvider(new DateTimeOffset(2026, 11, 29, 15, 0, 0, TimeSpan.Zero));
        var now = clock.GetUtcNow().UtcDateTime;
        var releaseFinal = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var finalEntered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var finalSportPath = Leagues.All[^1].SportPath;

        using var nonFinalTimeoutDisposed = new SemaphoreSlim(0);
        var handler = new FakeHttpHandler(async (req, ct) =>
        {
            var url = req.RequestUri!.ToString();
            if (url.Contains(finalSportPath, StringComparison.Ordinal) && url.Contains("dates=20261130", StringComparison.Ordinal))
            {
                finalEntered.TrySetResult();
                await releaseFinal.Task.WaitAsync(ct).ConfigureAwait(false);
                return JsonResponse("""{"events":[]}""");
            }

            return JsonResponse("""{"events":[]}""");
        });

        var localDir = Path.Combine(_tempDir, "short-integrated-days1");
        Directory.CreateDirectory(localDir);
        var options = new SportsOptions { ScheduleDays = 1, EnableEspnEnrichment = true, DataDirectory = localDir };
        var source = new FakeGameChannelSource(new[]
        {
            new ChannelGame(
                string.Empty,
                "f1",
                "Formula 1 Qualifying",
                new DateTimeOffset(now.AddHours(2), TimeSpan.Zero),
                new DateTimeOffset(now.AddHours(4), TimeSpan.Zero),
                Channels: new[]
                {
                    new ChannelGameChannel(Guid.NewGuid().ToString("N"), "7050", "F1 | Qualifying", "teamarr", "Formula 1 Qualifying", new DateTimeOffset(now.AddHours(2), TimeSpan.Zero), new DateTimeOffset(now.AddHours(4), TimeSpan.Zero), Group: "Live Sports | F1"),
                },
                LeagueName: "F1",
                Sport: "other"),
        });

        using var leagueService = CreateLeagueService(clock, handler, () => options);
        using var catalog = new ScheduleCatalog(leagueService, NullLogger<ScheduleCatalog>.Instance, localDir, clock, () => options, source);

        // Drain the 60 initial tokens so priority requests trickle out 1/s and stay queued past 15s,
        // with the final (54th) request being Leagues.All[^1] tomorrow ET (2026-11-30 > MaxEtDate).
        for (var i = 0; i < 60; i++)
        {
            var drain = await leagueService.SendBudgetedGetAsync("nfl", $"/drain/{i}", CancellationToken.None);
            Assert.True(drain.IsSuccess);
        }

        // Signal each priority request only when its 6s requestTimeoutCts FakeTimer is disposed without firing,
        // proving ReadAsByteArrayAsync and timeout disposal finished before advancing the clock again.
        clock.SetOnTimerDisposed((dueTime, fired) =>
        {
            if (dueTime == TimeSpan.FromSeconds(6) && !fired)
            {
                nonFinalTimeoutDisposed.Release();
            }
        });

        var observedUpdates = new ConcurrentQueue<(long Generation, string Status)>();
        var allConfiguredDaysLoadedTcs = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var recoveredTcs = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var expectedLeagueDays = Leagues.All.Select(l => l.Id).Distinct(StringComparer.Ordinal).Count() * 2; // yesterday + today

        catalog.Updated += () =>
        {
            var snap = catalog.Current;
            if (snap is not null)
            {
                observedUpdates.Enqueue((snap.Generation, snap.EnrichmentStatus));
                if (snap.EspnAsOfByLeagueDay.Count >= expectedLeagueDays)
                {
                    allConfiguredDaysLoadedTcs.TrySetResult();
                }

                if (snap.EnrichmentStatus == "on")
                {
                    recoveredTcs.TrySetResult();
                }
            }
        };

        var buildTask = catalog.BuildAsync(now, scheduleDays: 1, cancellationToken: CancellationToken.None);

        // Advance 1s per token-bucket refill and await each request's 6s timeout disposal (post-body-read)
        // so FakeTimeProvider never skips past an active request's 6s transport timeout.
        for (var i = 1; i < (int)LeagueScheduleService.DefaultPriorityDeadline.TotalSeconds; i++)
        {
            clock.Advance(TimeSpan.FromSeconds(1));
            await nonFinalTimeoutDisposed.WaitAsync(TimeSpan.FromSeconds(5));
        }

        // The 15th second triggers both the 15th token refill and the 15s priority deadline.
        clock.Advance(TimeSpan.FromSeconds(1));
        await buildTask.WaitAsync(TimeSpan.FromSeconds(5));
        await nonFinalTimeoutDisposed.WaitAsync(TimeSpan.FromSeconds(5));

        Assert.NotNull(catalog.Current);
        Assert.Equal("degraded", catalog.Current!.EnrichmentStatus);
        var degradedGen = catalog.Generation;

        // Advance 1s per remaining non-final request (16..53), then 1s for the 54th (tomorrow ET).
        for (var i = 16; i <= 53; i++)
        {
            clock.Advance(TimeSpan.FromSeconds(1));
            await nonFinalTimeoutDisposed.WaitAsync(TimeSpan.FromSeconds(5));
        }

        clock.SetOnTimerDisposed(null);
        clock.Advance(TimeSpan.FromSeconds(1));
        await allConfiguredDaysLoadedTcs.Task.WaitAsync(TimeSpan.FromSeconds(5));
        await finalEntered.Task.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal("degraded", catalog.Current.EnrichmentStatus);

        // Release the 54th (tomorrow ET, filtered out by ScheduleDays=1 ApplyDaysRefreshed):
        // OnHealthChanged transitions catalog to "on" precisely once and bumps generation.
        releaseFinal.SetResult();
        await recoveredTcs.Task.WaitAsync(TimeSpan.FromSeconds(5));
        await leagueService.WaitForBackgroundTasksAsync().WaitAsync(TimeSpan.FromSeconds(5));

        Assert.Equal("on", catalog.Current.EnrichmentStatus);
        Assert.True(catalog.Generation > degradedGen);

        var onUpdates = observedUpdates.Where(u => u.Status == "on").ToList();
        Assert.Single(onUpdates);
        Assert.True(onUpdates[0].Generation > degradedGen);
    }

    private static IReadOnlyList<ChannelGame> BuildChannelGamesFromFixture(
        IReadOnlyList<FixtureSourceChannel> channels,
        IReadOnlyList<FixtureProgramme> programmes,
        DateTime windowStartUtc,
        DateTime windowEndUtc)
    {
        var channelById = channels.ToDictionary(c => c.Id, StringComparer.OrdinalIgnoreCase);
        var result = new List<ChannelGame>();

        foreach (var p in programmes)
        {
            if (string.IsNullOrWhiteSpace(p.ChannelId)
                || (string.IsNullOrWhiteSpace(p.Name) && string.IsNullOrWhiteSpace(p.EpisodeTitle))
                || p.StartUtc >= windowEndUtc
                || p.EndUtc < windowStartUtc
                || p.EndUtc <= p.StartUtc)
            {
                continue;
            }

            if (!channelById.TryGetValue(p.ChannelId, out var ch))
            {
                continue;
            }

            var isTeamarr = ch.Group.StartsWith("Live Sports", StringComparison.OrdinalIgnoreCase)
                || (int.TryParse(ch.Num, NumberStyles.Integer, CultureInfo.InvariantCulture, out var num) && num is >= 7000 and <= 7999);

            if (isTeamarr)
            {
                if (SportPlaceholders.IsPlaceholderChannel(ch.Name) || p.IsSports == false || IsPlaceholderProgramme(p))
                {
                    continue;
                }

                var title = FirstNonEmptyNotPlaceholder(p.EpisodeTitle, p.Name, ch.Name);
                if (title.Length == 0)
                {
                    continue;
                }

                var suffix = GroupSuffix(ch.Group);
                var league = Leagues.FromGroupSuffix(suffix);
                var leagueId = league?.Id ?? (suffix is not null ? Slug(suffix) : "other");
                var airStart = new DateTimeOffset(p.StartUtc, TimeSpan.Zero);
                var airEnd = new DateTimeOffset(p.EndUtc, TimeSpan.Zero);

                result.Add(new ChannelGame(
                    string.Empty,
                    leagueId,
                    title,
                    airStart,
                    airEnd,
                    Channels: new[]
                    {
                        new ChannelGameChannel(ch.Id, ch.Num, ch.Name, "teamarr", title, airStart, airEnd, Group: ch.Group, Index: ch.Index),
                    },
                    LeagueName: Leagues.DisplayName(suffix ?? leagueId),
                    Sport: Leagues.SportOf(leagueId)));
            }
            else
            {
                if (IsPlaceholderProgramme(p))
                {
                    continue;
                }

                var isCandidate = MayContainMatchupSeparator(p.EpisodeTitle)
                    || MayContainMatchupSeparator(p.Name)
                    || TryParseLinearTitle(p, out _, out _);
                if (!isCandidate)
                {
                    continue;
                }

                var matched = TryParseLinearTitle(p, out var parsedTitle, out var competition);
                var title = matched ? parsedTitle : (!string.IsNullOrWhiteSpace(p.EpisodeTitle) ? p.EpisodeTitle.Trim() : p.Name.Trim());
                var leagueId = competition is not null
                    ? (Leagues.FromCompetitionKey(competition)?.Id ?? competition)
                    : "other";
                var airStart = new DateTimeOffset(p.StartUtc, TimeSpan.Zero);
                var airEnd = new DateTimeOffset(p.EndUtc, TimeSpan.Zero);

                result.Add(new ChannelGame(
                    string.Empty,
                    leagueId,
                    title,
                    airStart,
                    airEnd,
                    Channels: new[]
                    {
                        new ChannelGameChannel(ch.Id, ch.Num, ch.Name, "linear", title, airStart, airEnd, Group: ch.Group, Index: ch.Index),
                    }));
            }
        }

        return result;
    }

    private static bool IsPlaceholderProgramme(FixtureProgramme p)
    {
        var namePlaceholder = string.IsNullOrWhiteSpace(p.Name) || SportPlaceholders.IsPlaceholderChannel(p.Name);
        var episodePlaceholder = string.IsNullOrWhiteSpace(p.EpisodeTitle) || SportPlaceholders.IsPlaceholderChannel(p.EpisodeTitle);
        return namePlaceholder && episodePlaceholder;
    }

    private static string FirstNonEmptyNotPlaceholder(params string?[] values)
        => values.FirstOrDefault(v => !string.IsNullOrWhiteSpace(v) && !SportPlaceholders.IsPlaceholderChannel(v))?.Trim() ?? string.Empty;

    private static string? GroupSuffix(string group)
    {
        var cleaned = (group ?? string.Empty).Trim();
        if (cleaned.Length == 0)
        {
            return null;
        }

        if (cleaned.StartsWith("Live Sports", StringComparison.OrdinalIgnoreCase))
        {
            var bar = cleaned.IndexOf('|');
            return bar >= 0 ? Clean(cleaned[(bar + 1)..]) : null;
        }

        return Clean(cleaned);
    }

    private static string? Clean(string? value)
    {
        var cleaned = (value ?? string.Empty).Trim();
        return cleaned.Length == 0 ? null : cleaned;
    }

    private static string Slug(string text)
        => Regex.Replace(text.Trim().ToLowerInvariant(), @"[^a-z0-9]+", "-").Trim('-');

    private static bool MayContainMatchupSeparator(string? text)
    {
        if (string.IsNullOrWhiteSpace(text))
        {
            return false;
        }

        var normalized = GameMatcher.Normalize(text);
        if (normalized.Length == 0)
        {
            return false;
        }

        var padded = " " + normalized + " ";
        return padded.Contains(" vs ", StringComparison.Ordinal)
            || padded.Contains(" v ", StringComparison.Ordinal)
            || padded.Contains(" at ", StringComparison.Ordinal)
            || padded.Contains(" @ ", StringComparison.Ordinal);
    }

    private static bool TryParseLinearTitle(FixtureProgramme programme, out string matchedTitle, out string? competition)
    {
        var overviewHead = programme.Overview is { Length: > 120 }
            ? programme.Overview[..120]
            : programme.Overview;

        foreach (var text in new[] { programme.EpisodeTitle, programme.Name })
        {
            if (string.IsNullOrWhiteSpace(text))
            {
                continue;
            }

            var parsed = SportMatching.Parse(text);
            if (!parsed.IsMatch)
            {
                continue;
            }

            competition = parsed.Competition
                ?? SportMatching.CompetitionOf(programme.EpisodeTitle)
                ?? SportMatching.CompetitionOf(programme.Name)
                ?? SportMatching.CompetitionOf(overviewHead);
            if (competition is null)
            {
                continue;
            }

            matchedTitle = text;
            return true;
        }

        matchedTitle = string.Empty;
        competition = null;
        return false;
    }

    private static LeagueScheduleService CreateLeagueService(
        TimeProvider clock,
        Func<HttpRequestMessage, HttpResponseMessage> syncResponder,
        Func<SportsOptions>? optionsProvider = null)
        => CreateLeagueService(clock, new FakeHttpHandler(syncResponder), optionsProvider);

    private static LeagueScheduleService CreateLeagueService(
        TimeProvider clock,
        FakeHttpHandler handler,
        Func<SportsOptions>? optionsProvider = null)
        => new(
            new HandlerHttpClientFactory(handler),
            NullLogger<LeagueScheduleService>.Instance,
            scoreboardBaseUrl: "http://espn.test",
            timeProvider: clock,
            optionsProvider: optionsProvider ?? (() => new SportsOptions()));

    private static HttpResponseMessage JsonResponse(string json)
        => new(HttpStatusCode.OK)
        {
            Content = new StringContent(json, Encoding.UTF8, "application/json")
        };

    private static string BuildSingleGameScoreboardJson(string eventId, DateTime startUtc, ScheduledTeam away, ScheduledTeam home)
        => JsonSerializer.Serialize(new
        {
            events = new[]
            {
                new
                {
                    id = eventId,
                    date = startUtc.ToUniversalTime().ToString("yyyy-MM-ddTHH:mmZ", CultureInfo.InvariantCulture),
                    shortName = $"{away.Abbreviation} @ {home.Abbreviation}",
                    status = new { type = new { state = "pre", shortDetail = "Upcoming" } },
                    competitions = new[]
                    {
                        new
                        {
                            competitors = new[]
                            {
                                new { homeAway = "away", team = new { id = away.EspnId ?? "1", displayName = away.Name, abbreviation = away.Abbreviation } },
                                new { homeAway = "home", team = new { id = home.EspnId ?? "2", displayName = home.Name, abbreviation = home.Abbreviation } },
                            }
                        }
                    }
                }
            }
        });

    private static string BuildTwoGameScoreboardJson(
        string eventId1,
        DateTime startUtc1,
        ScheduledTeam away1,
        ScheduledTeam home1,
        string eventId2,
        DateTime startUtc2,
        ScheduledTeam away2,
        ScheduledTeam home2,
        bool includeMetadataOnFirst = false)
        => JsonSerializer.Serialize(new
        {
            events = new object[]
            {
                new
                {
                    id = eventId1,
                    date = startUtc1.ToUniversalTime().ToString("yyyy-MM-ddTHH:mmZ", CultureInfo.InvariantCulture),
                    shortName = $"{away1.Abbreviation} @ {home1.Abbreviation}",
                    status = new { type = new { state = "pre", shortDetail = "Pre-Game" } },
                    competitions = new object[]
                    {
                        includeMetadataOnFirst
                            ? new
                            {
                                competitors = new[]
                                {
                                    new { homeAway = "away", team = new { id = away1.EspnId ?? "1", displayName = away1.Name, abbreviation = away1.Abbreviation } },
                                    new { homeAway = "home", team = new { id = home1.EspnId ?? "2", displayName = home1.Name, abbreviation = home1.Abbreviation } },
                                },
                                broadcasts = new[] { new { market = "national", names = new[] { "ESPN" } } },
                                venue = new { fullName = "Kaseya Center", address = new { city = "Miami" } },
                                odds = new[] { new { provider = new { name = "ESPN BET" }, details = $"{away1.Abbreviation} -4.5", overUnder = 218.5, spread = -4.5 } },
                            }
                            : new
                            {
                                competitors = new[]
                                {
                                    new { homeAway = "away", team = new { id = away1.EspnId ?? "1", displayName = away1.Name, abbreviation = away1.Abbreviation } },
                                    new { homeAway = "home", team = new { id = home1.EspnId ?? "2", displayName = home1.Name, abbreviation = home1.Abbreviation } },
                                }
                            }
                    }
                },
                new
                {
                    id = eventId2,
                    date = startUtc2.ToUniversalTime().ToString("yyyy-MM-ddTHH:mmZ", CultureInfo.InvariantCulture),
                    shortName = $"{away2.Abbreviation} @ {home2.Abbreviation}",
                    status = new { type = new { state = "pre", shortDetail = "Pre-Game" } },
                    competitions = new[]
                    {
                        new
                        {
                            competitors = new[]
                            {
                                new { homeAway = "away", team = new { id = away2.EspnId ?? "3", displayName = away2.Name, abbreviation = away2.Abbreviation } },
                                new { homeAway = "home", team = new { id = home2.EspnId ?? "4", displayName = home2.Name, abbreviation = home2.Abbreviation } },
                            }
                        }
                    }
                }
            }
        });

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

        throw new DirectoryNotFoundException("Could not find Fixtures directory above " + AppContext.BaseDirectory);
    }

    private sealed class FakeGameChannelSource : IGameChannelSource
    {
        private readonly IReadOnlyList<ChannelGame> _games;
        private int _callCount;

        public FakeGameChannelSource(IReadOnlyList<ChannelGame> games) => _games = games;

        public int CallCount => Volatile.Read(ref _callCount);

        public IReadOnlyList<ChannelGame> GetGames(DateTimeOffset from, DateTimeOffset to)
        {
            Interlocked.Increment(ref _callCount);
            return _games
                .Where(g => g.StartUtc < to && (g.EndUtc ?? g.StartUtc) >= from)
                .ToList();
        }
    }

    private sealed record SportsFixture(
        DateTime CapturedUtc,
        IReadOnlyList<FixtureChannel> Channels,
        IReadOnlyList<FixtureProgramme> Programmes);

    private sealed record FixtureChannel(string? Id, string Num, string Name, string Group);

    private sealed record FixtureSourceChannel(string Id, int Index, string Num, string Name, string Group);

    private sealed record FixtureProgramme(
        string ChannelId,
        string Name,
        string? EpisodeTitle,
        string? Overview,
        DateTime StartUtc,
        DateTime EndUtc,
        bool? IsSports);

    private sealed class HandlerHttpClientFactory : IHttpClientFactory
    {
        private readonly FakeHttpHandler _handler;

        public HandlerHttpClientFactory(FakeHttpHandler handler) => _handler = handler;

        public HttpClient CreateClient(string name) => new(_handler, disposeHandler: false);
    }

    private sealed class FakeHttpHandler : HttpMessageHandler
    {
        private readonly Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> _responder;

        public FakeHttpHandler(Func<HttpRequestMessage, HttpResponseMessage> syncResponder)
            : this((req, _) => Task.FromResult(syncResponder(req)))
        {
        }

        public FakeHttpHandler(Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> asyncResponder)
        {
            _responder = asyncResponder;
        }

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            return _responder(request, cancellationToken);
        }
    }

    private sealed class FakeTimeProvider : TimeProvider
    {
        private readonly object _gate = new();
        private readonly List<FakeTimer> _timers = new();
        private DateTimeOffset _utcNow;
        private Action<TimeSpan, bool>? _onTimerDisposed;

        public FakeTimeProvider(DateTimeOffset startUtc)
        {
            _utcNow = startUtc.ToUniversalTime();
        }

        public void SetOnTimerDisposed(Action<TimeSpan, bool>? callback)
        {
            lock (_gate)
            {
                _onTimerDisposed = callback;
            }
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
            lock (_gate)
            {
                var timer = new FakeTimer(this, callback, state, _utcNow, dueTime, period);
                _timers.Add(timer);
                return timer;
            }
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
            private readonly TimeSpan _initialDueTime;
            private TimeSpan _period;
            private bool _fired;

            public FakeTimer(FakeTimeProvider owner, TimerCallback callback, object? state, DateTimeOffset now, TimeSpan dueTime, TimeSpan period)
            {
                _owner = owner;
                _callback = callback;
                _state = state;
                _initialDueTime = dueTime;
                ApplyScheduleLocked(now, dueTime, period);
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
                _fired = true;
                DueUtc = _period == Timeout.InfiniteTimeSpan || _period <= TimeSpan.Zero
                    ? null
                    : firedAt + _period;
            }

            public void Invoke() => _callback(_state);

            public void Dispose()
            {
                Action<TimeSpan, bool>? onDisposed;
                bool fired;
                lock (_owner._gate)
                {
                    if (Disposed)
                    {
                        return;
                    }

                    Disposed = true;
                    DueUtc = null;
                    fired = _fired;
                    onDisposed = _owner._onTimerDisposed;
                }

                _owner.RemoveTimer(this);
                onDisposed?.Invoke(_initialDueTime, fired);
            }

            public ValueTask DisposeAsync()
            {
                Dispose();
                return ValueTask.CompletedTask;
            }

            private void ApplyScheduleLocked(DateTimeOffset now, TimeSpan dueTime, TimeSpan period)
            {
                _period = period;
                _fired = false;
                DueUtc = dueTime == Timeout.InfiniteTimeSpan
                    ? null
                    : dueTime <= TimeSpan.Zero ? now : now + dueTime;
            }
        }
    }
}
