// SPDX-License-Identifier: AGPL-3.0-or-later
using System.Collections.Immutable;
using System.Net;
using System.Net.Http;
using System.Text;
using Grainwave.LiveGateway.Backends;
using Grainwave.LiveGateway.Catalog;
using Grainwave.LiveGateway.Configuration;
using Grainwave.LiveGateway.Guide;
using Grainwave.LiveGateway.Provisioning;
using Grainwave.LiveGateway.Sports;
using Grainwave.Sports;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace Grainwave.LiveGateway.Tests;

/// <summary>
/// Task 28 sports adapters: the backend-prefixed channel id, the catalog/guide to
/// <see cref="IGameGuideSource"/> mapping, the Teamarr managed-channel mapping (read-only endpoint,
/// ESPN provider gate, unreachable-keeps-previous-snapshot) and the one-call
/// <c>AddGatewaySports</c> registration.
/// </summary>
public sealed class SportsAdaptersTests
{
    private static readonly DateTimeOffset Now = new(2026, 12, 3, 1, 31, 0, TimeSpan.Zero);

    [Fact]
    public void SportsChannelId_RoundTripsAndRejectsMalformedValues()
    {
        var encoded = SportsChannelId.Encode("alpha", 16793);

        Assert.Equal("alpha:16793", encoded);
        Assert.True(SportsChannelId.TryDecode(encoded, out var backendId, out var channelId));
        Assert.Equal("alpha", backendId);
        Assert.Equal(16793, channelId);

        Assert.False(SportsChannelId.TryDecode(null, out _, out _));
        Assert.False(SportsChannelId.TryDecode(string.Empty, out _, out _));
        Assert.False(SportsChannelId.TryDecode("no-separator", out _, out _));
        Assert.False(SportsChannelId.TryDecode(":12", out _, out _));
        Assert.False(SportsChannelId.TryDecode("alpha:", out _, out _));
        Assert.False(SportsChannelId.TryDecode("alpha:notanumber", out _, out _));
    }

    [Fact]
    public void GuideSource_MapsCatalogChannelsAndGuideProgrammesWithBackendPrefixedIds()
    {
        var backends = CreateRegistry(("alpha", "Alpha"), ("beta", "Beta"));
        var catalog = new FakeChannelCatalog();
        catalog.Snapshots["alpha"] = CreateSnapshot(
            "alpha",
            [new CatalogGroup(183, "USA SPORTS", 1), new CatalogGroup(9, "Live Sports | NHL", 2)],
            [
                new Grainwave.LiveGateway.Catalog.CatalogChannel(488, "uuid-488", 488, "[USA] ESPN", "espn.us", 1, 183, 7, "/livetv/api/v1/logos/alpha/7"),
                new Grainwave.LiveGateway.Catalog.CatalogChannel(16793, "uuid-16793", 7139, "NCAAM | STAN/TA&M", "teamarr-event-401920811", 2, 9, null, null),
            ]);
        catalog.Snapshots["beta"] = null;

        var guide = new FakeGuideIndex();
        guide.Windows["alpha"] =
        [
            new ChannelGuideProgrammes(
                488,
                [
                    new GuideProgramme(
                        "p-1",
                        Now.AddHours(1),
                        Now.AddHours(4),
                        "College Basketball",
                        "Stanford Cardinal at Texas A&M Aggies",
                        "Stanford (6-2) at Texas A&M (7-1)",
                        ["Sports"],
                        false),
                ]),
        ];

        var source = new DispatcharrGameGuideSource(backends, catalog, guide);

        var channels = source.GetChannels();
        Assert.Equal(2, channels.Count);
        Assert.Equal("alpha:488", channels[0].ChannelId);
        Assert.Equal("488", channels[0].Number);
        Assert.Equal("[USA] ESPN", channels[0].Name);
        Assert.Equal("USA SPORTS", channels[0].Group);
        Assert.Equal("espn.us", channels[0].TvgId);
        Assert.Equal("/livetv/api/v1/logos/alpha/7", channels[0].LogoUrl);
        Assert.Equal("alpha:16793", channels[1].ChannelId);
        Assert.Equal("7139", channels[1].Number);
        Assert.Equal("Live Sports | NHL", channels[1].Group);

        var programmes = source.GetProgrammes(Now, Now.AddHours(24));
        var programme = Assert.Single(programmes);
        Assert.Equal("alpha:488", programme.ChannelId);
        Assert.Equal("College Basketball", programme.Title);
        Assert.Equal("Stanford Cardinal at Texas A&M Aggies", programme.SubTitle);
        Assert.Equal(new[] { "Sports" }, programme.Categories!);
        Assert.Equal(Now.AddHours(1), programme.StartUtc);
    }

    [Fact]
    public async Task TeamarrSource_MapsEventChannelsAndKeepsThePreviousSnapshotOnFailure()
    {
        var backends = CreateRegistry(("alpha", "Alpha"), ("beta", "Beta"));
        var catalog = new FakeChannelCatalog();
        catalog.Snapshots["alpha"] = CreateSnapshot(
            "alpha",
            [],
            [
                new Grainwave.LiveGateway.Catalog.CatalogChannel(16793, "uuid-16793", 7139, "NCAAM | STAN/TA&M", "teamarr-event-401920811", 2, 0, null, null),
                new Grainwave.LiveGateway.Catalog.CatalogChannel(16794, "uuid-16794", 7140, "EPL | ARS/CHE", "teamarr-event-1", 3, 0, null, null),
                new Grainwave.LiveGateway.Catalog.CatalogChannel(5, "uuid-5", 5, "NCAAM", "ncaam.us", 4, 0, null, null),
            ]);
        catalog.Snapshots["beta"] = CreateSnapshot(
            "beta",
            [],
            [new Grainwave.LiveGateway.Catalog.CatalogChannel(16793, "uuid-beta-16793", 9001, "Other", "other.us", 5, 0, null, null)]);

        var handler = new RecordingHandler(ManagedChannelsJson);
        var client = new HttpClient(handler) { BaseAddress = new Uri("http://teamarr.test/") };
        var source = new TeamarrEventChannelSource(client, backends, catalog);

        Assert.True(source.IsConfigured);
        Assert.Empty(source.GetEventChannels());

        var events = await source.RefreshAsync();

        Assert.Equal(2, events.Count);
        Assert.Equal(new[] { "alpha:16793", "alpha:16794" }, events.Select(e => e.ChannelId));

        var stanford = events[0];
        Assert.Equal("401920811", stanford.EventId);
        Assert.Equal("mens-college-basketball", stanford.League);
        Assert.Equal("basketball", stanford.Sport);
        Assert.Equal("Texas A&M Aggies", stanford.HomeTeam);
        Assert.Equal("Stanford Cardinal", stanford.AwayTeam);
        Assert.Equal("Stanford Cardinal at Texas A&M Aggies", stanford.EventName);
        Assert.Equal("teamarr-event-401920811", stanford.TvgId);
        Assert.Equal("7139", stanford.ChannelNumber);
        Assert.NotNull(stanford.EventStartUtc);

        // A non-ESPN provider's id is not an ESPN event id, so it is not used as one.
        Assert.Null(events[1].EventId);

        // Only Teamarr's read-only managed-channels endpoint is requested, never its settings.
        Assert.NotEmpty(handler.Requests);
        Assert.All(handler.Requests, uri => Assert.Equal("http://teamarr.test/api/v1/channels/managed", uri));
        Assert.DoesNotContain(handler.Requests, uri => uri.Contains("settings", StringComparison.OrdinalIgnoreCase));

        // An unreachable Teamarr keeps the previous snapshot instead of losing every event channel.
        handler.StatusCode = HttpStatusCode.InternalServerError;
        var degraded = await source.RefreshAsync();
        Assert.Equal(2, degraded.Count);
        Assert.Equal(2, source.GetEventChannels().Count);

        handler.ThrowTransportError = true;
        var unreachable = await source.RefreshAsync();
        Assert.Equal(2, unreachable.Count);
    }

    [Fact]
    public void AddGatewaySports_RegistersTheGameIndexOverTheCatalogAndGuide()
    {
        var services = new ServiceCollection();
        services.AddSingleton<IConfiguration>(new ConfigurationBuilder().Build());
        services.AddLogging();
        services.AddOptions<GatewayOptions>();
        services.AddSingleton<IBackendRegistry>(CreateRegistry(("alpha", "Alpha")));
        services.AddSingleton<IChannelCatalog>(new FakeChannelCatalog());
        services.AddSingleton<IGuideIndex>(new FakeGuideIndex());
        services.AddSingleton<Grainwave.LiveGateway.Storage.ISportsTeamStore>(new UnusedSportsTeamStore());
        services.AddSingleton<Grainwave.LiveGateway.Storage.ISportsChannelOverridePersistence>(
            new UnusedSportsChannelOverridePersistence());

        services.AddGatewaySports();

        using var provider = services.BuildServiceProvider();
        var gameIndex = provider.GetRequiredService<GameIndex>();
        Assert.Same(gameIndex, provider.GetRequiredService<IGameChannelSource>());
        Assert.NotNull(provider.GetRequiredService<IGameGuideSource>());
        Assert.NotNull(provider.GetRequiredService<ITeamarrEventChannelSource>());
        var hostedGameIndex = Assert.Single(provider.GetServices<IHostedService>().OfType<GameIndexHostedService>());
        Assert.Same(provider.GetRequiredService<GameIndexHostedService>(), hostedGameIndex);
    }

    internal sealed class UnusedSportsChannelOverridePersistence
        : Grainwave.LiveGateway.Storage.ISportsChannelOverridePersistence
    {
        public Task<IReadOnlyList<Grainwave.LiveGateway.Storage.StoredSportsChannelOverrideDocument>>
            ListSportsChannelOverrideDocumentsAsync(CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();

        public Task<Grainwave.LiveGateway.Storage.StoredSportsChannelOverrideDocument?>
            GetSportsChannelOverrideDocumentAsync(string backendId, CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();

        public Task<Grainwave.LiveGateway.Storage.ReplaceSportsChannelOverridesResult>
            ReplaceSportsChannelOverridesAsync(
                Grainwave.LiveGateway.Storage.ReplaceSportsChannelOverridesCommand command,
                CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();
    }

    private sealed class UnusedSportsTeamStore : Grainwave.LiveGateway.Storage.ISportsTeamStore
    {
        public Task<Grainwave.LiveGateway.Storage.StoredSportsTeamCatalog> GetSportsTeamCatalogAsync(
            CancellationToken cancellationToken = default) => throw new NotSupportedException();

        public Task<Grainwave.LiveGateway.Storage.ReplaceLeagueTeamsResult> ReplaceLeagueTeamsAsync(
            string league,
            IReadOnlyList<Grainwave.LiveGateway.Storage.StoredSportsTeam> teams,
            CancellationToken cancellationToken = default) => throw new NotSupportedException();

        public Task<int> MigrateFollowKeysAsync(CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();
    }

    private const string ManagedChannelsJson = """
        {
          "total": 4,
          "channels": [
            {
              "channel_type": "event",
              "event_id": "401920811",
              "event_provider": "espn",
              "tvg_id": "teamarr-event-401920811",
              "channel_name": "NCAAM | STAN/TA&M",
              "channel_number": "7139",
              "dispatcharr_channel_id": 16793,
              "home_team": "Texas A&M Aggies",
              "away_team": "Stanford Cardinal",
              "event_name": "Stanford Cardinal at Texas A&M Aggies",
              "league": "mens-college-basketball",
              "sport": "basketball",
              "event_date": "2026-12-03T02:15:00-07:00"
            },
            {
              "channel_type": "event",
              "event_id": "1",
              "event_provider": "other",
              "tvg_id": "teamarr-event-1",
              "channel_name": "EPL | ARS/CHE",
              "channel_number": "7140",
              "dispatcharr_channel_id": "16794",
              "event_name": "Arsenal at Chelsea",
              "league": "eng.1",
              "event_date": "2026-12-03T20:00:00Z"
            },
            {
              "channel_type": "team",
              "event_id": null,
              "event_provider": null,
              "tvg_id": "ncaam.us",
              "channel_name": "NCAAM",
              "channel_number": "5",
              "dispatcharr_channel_id": 5
            },
            {
              "channel_type": "event",
              "event_id": "999",
              "event_provider": "espn",
              "tvg_id": "teamarr-event-999",
              "channel_name": "NHL | XXX/YYY",
              "channel_number": "7150",
              "dispatcharr_channel_id": 12345
            }
          ]
        }
        """;

    private static IBackendRegistry CreateRegistry(params (string Id, string Name)[] backends)
        => new FileBackendRegistry(backends.Select(b => new DispatcharrBackendConfig(
            b.Id,
            b.Name,
            "http://127.0.0.1:1",
            $"/tmp/{b.Id}.key",
            1)));

    private static ChannelCatalogSnapshot CreateSnapshot(
        string backendId,
        IReadOnlyList<CatalogGroup> groups,
        IReadOnlyList<Grainwave.LiveGateway.Catalog.CatalogChannel> channels)
        => new(backendId, $"etag-{backendId}", Now, false, groups, channels);

    private sealed class FakeChannelCatalog : IChannelCatalog
    {
        public event EventHandler<ChannelCatalogSnapshotChangedEventArgs>? SnapshotChanged { add { } remove { } }

        public Dictionary<string, ChannelCatalogSnapshot?> Snapshots { get; } = new(StringComparer.Ordinal);

        public ChannelCatalogSnapshot? GetSnapshot(string backendId)
            => Snapshots.TryGetValue(backendId, out var snapshot) ? snapshot : null;

        public Task<ChannelCatalogSnapshot?> GetSnapshotAsync(string backendId, CancellationToken cancellationToken = default)
            => Task.FromResult(GetSnapshot(backendId));

        public Task<CatalogRefreshResult> RefreshBackendAsync(string backendId, CancellationToken cancellationToken = default)
            => Task.FromResult(new CatalogRefreshResult(false, null, "not used by the sports adapters"));
    }

    private sealed class FakeGuideIndex : IGuideIndex
    {
        public Dictionary<string, IReadOnlyList<ChannelGuideProgrammes>> Windows { get; } = new(StringComparer.Ordinal);

        public event EventHandler<GuideRefreshedEventArgs>? GuideRefreshed;

        public GuideBackendSnapshot? GetSnapshot(string backendId) => null;

        public Task<GuideBackendSnapshot?> GetSnapshotAsync(string backendId, CancellationToken cancellationToken = default)
            => Task.FromResult<GuideBackendSnapshot?>(null);

        public IReadOnlyList<GuideProgramme> GetChannelProgrammes(
            string backendId,
            int channelId,
            DateTimeOffset start,
            DateTimeOffset end)
            => EnumerateWindow(backendId, start, end)
                .Where(c => c.ChannelId == channelId)
                .SelectMany(c => c.Programmes)
                .ToList();

        public IReadOnlyDictionary<int, IReadOnlyList<GuideProgramme>> QueryWindow(
            string backendId,
            DateTimeOffset start,
            DateTimeOffset end,
            IReadOnlyList<int> channelIds)
            => EnumerateWindow(backendId, start, end).ToDictionary(c => c.ChannelId, c => c.Programmes);

        public IEnumerable<ChannelGuideProgrammes> EnumerateWindow(
            string backendId,
            DateTimeOffset start,
            DateTimeOffset end)
            => Windows.TryGetValue(backendId, out var window) ? window : [];

        public (GuideProgramme? Current, GuideProgramme? Next) GetCurrentAndNext(
            string backendId,
            int channelId,
            DateTimeOffset asOf)
            => (null, null);

        public void RaiseRefreshed() => GuideRefreshed?.Invoke(this, new GuideRefreshedEventArgs("alpha", "etag", Now));
    }

    private sealed class RecordingHandler : HttpMessageHandler
    {
        private readonly string _json;

        public RecordingHandler(string json) => _json = json;

        public List<string> Requests { get; } = new();

        public HttpStatusCode StatusCode { get; set; } = HttpStatusCode.OK;

        public bool ThrowTransportError { get; set; }

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Requests.Add(request.RequestUri!.ToString());

            if (ThrowTransportError)
            {
                throw new HttpRequestException("Teamarr is unreachable");
            }

            return Task.FromResult(new HttpResponseMessage(StatusCode)
            {
                Content = new StringContent(_json, Encoding.UTF8, "application/json"),
            });
        }
    }
}
