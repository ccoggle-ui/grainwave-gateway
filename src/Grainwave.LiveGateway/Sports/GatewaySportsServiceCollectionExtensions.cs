// SPDX-License-Identifier: AGPL-3.0-or-later

using Grainwave.LiveGateway.Backends;
using Grainwave.LiveGateway.Catalog;
using Grainwave.LiveGateway.Configuration;
using Grainwave.LiveGateway.Guide;
using Grainwave.Sports;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Grainwave.LiveGateway.Sports;

/// <summary>
/// Registers the sports game index over the gateway's channel catalog, guide cache and the
/// optional Teamarr integration.
/// </summary>
public static class GatewaySportsServiceCollectionExtensions
{
    /// <summary>
    /// Adds the sports services: the shared sports options and ESPN client, the Dispatcharr-backed
    /// guide source, the game index and its five-minute rebuild, and the optional Teamarr source.
    /// </summary>
    /// <param name="services">The service collection.</param>
    /// <returns>The same collection, for chaining.</returns>
    public static IServiceCollection AddGatewaySports(this IServiceCollection services)
    {
        ArgumentNullException.ThrowIfNull(services);

        services.AddGrainwaveSports();

        services.TryAddSingleton<IGameGuideSource, DispatcharrGameGuideSource>();

        services.AddHttpClient(TeamarrEventChannelSource.HttpClientName, (provider, client) =>
        {
            // Teamarr is optional: without GRAINWAVE_TEAMARR_URL the client has no base address and
            // the source stays unused.
            var options = provider.GetRequiredService<IOptions<GatewayOptions>>().Value;
            if (Uri.TryCreate(options.TeamarrUrl, UriKind.Absolute, out var uri)
                && (uri.Scheme == Uri.UriSchemeHttp || uri.Scheme == Uri.UriSchemeHttps))
            {
                var baseAddress = uri.AbsoluteUri.TrimEnd('/') + "/";
                client.BaseAddress = new Uri(baseAddress, UriKind.Absolute);
            }

            client.Timeout = TimeSpan.FromSeconds(5);
        });
        // One long-lived client keeps one cached snapshot; it is created from the named client so
        // GRAINWAVE_TEAMARR_URL still decides the base address.
        services.TryAddSingleton(provider => new TeamarrEventChannelSource(
            provider.GetRequiredService<IHttpClientFactory>().CreateClient(TeamarrEventChannelSource.HttpClientName),
            provider.GetRequiredService<IBackendRegistry>(),
            provider.GetRequiredService<IChannelCatalog>(),
            provider.GetRequiredService<ILogger<TeamarrEventChannelSource>>()));
        services.TryAddSingleton<ITeamarrEventChannelSource>(provider =>
            provider.GetRequiredService<TeamarrEventChannelSource>());

        services.TryAddSingleton<SportsChannelClassificationCache>();
        services.TryAddSingleton<GatewaySportsChannelLinkSource>();
        services.TryAddSingleton<ISportsChannelLinkSource>(provider =>
            provider.GetRequiredService<GatewaySportsChannelLinkSource>());

        services.TryAddSingleton(provider => new GameIndex(
            provider.GetRequiredService<LeagueScheduleService>(),
            provider.GetRequiredService<IGameGuideSource>(),
            provider.GetService<ITeamarrEventChannelSource>(),
            provider.GetRequiredService<ILogger<GameIndex>>(),
            provider.GetService<TimeProvider>(),
            () => provider.GetRequiredService<SportsOptions>(),
            provider.GetRequiredService<ISportsChannelLinkSource>()));
        services.TryAddSingleton<IGameChannelSource>(provider => provider.GetRequiredService<GameIndex>());

        services.TryAddSingleton(TimeProvider.System);
        services.TryAddSingleton<SportsTeamCatalogService>(provider => new SportsTeamCatalogService(
            provider.GetRequiredService<Storage.ISportsTeamStore>(),
            provider.GetRequiredService<LeagueScheduleService>(),
            provider.GetService<SportsFixtureMode>() ?? SportsFixtureMode.Disabled,
            provider.GetRequiredService<TimeProvider>(),
            provider.GetRequiredService<ILogger<SportsTeamCatalogService>>()));
        services.TryAddSingleton<ISportsTeamCatalogProvider>(provider =>
            provider.GetRequiredService<SportsTeamCatalogService>());
        services.AddHostedService<SportsTeamCatalogHostedService>();

        services.TryAddSingleton<SportsChannelOverrideStore>();
        services.TryAddSingleton<ISportsChannelOverrideStore>(provider =>
            provider.GetRequiredService<SportsChannelOverrideStore>());
        services.AddHostedService<SportsChannelOverrideLoaderHostedService>();

        services.TryAddSingleton(provider => new GameIndexHostedService(
            provider.GetRequiredService<GameIndex>(),
            provider.GetRequiredService<ILogger<GameIndexHostedService>>(),
            provider.GetService<TeamarrEventChannelSource>(),
            provider.GetService<IGuideIndex>(),
            provider.GetService<IChannelCatalog>(),
            provider.GetService<ISportsTeamCatalogProvider>(),
            provider.GetService<TimeProvider>(),
            provider.GetService<SportsChannelOverrideStore>()));
        services.AddHostedService(provider => provider.GetRequiredService<GameIndexHostedService>());
        services.TryAddSingleton<ISportsRebuildTrigger>(provider =>
            provider.GetRequiredService<GameIndexHostedService>());

        return services;
    }
}
