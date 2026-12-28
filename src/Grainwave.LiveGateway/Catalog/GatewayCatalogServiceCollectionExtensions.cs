// SPDX-License-Identifier: AGPL-3.0-or-later
using Grainwave.LiveGateway.Providers;
using Microsoft.Extensions.DependencyInjection.Extensions;

namespace Grainwave.LiveGateway.Catalog;

/// <summary>
/// Registers the shared per-backend channel catalog hosted service and bounded disk logo cache.
/// </summary>
public static class GatewayCatalogServiceCollectionExtensions
{
    public static IServiceCollection AddGatewayCatalog(this IServiceCollection services)
    {
        services.AddOptions<ChannelCatalogOptions>();
        services.TryAddSingleton<ChannelCatalog>();
        services.TryAddSingleton<IChannelCatalog>(provider => provider.GetRequiredService<ChannelCatalog>());
        services.AddHostedService(provider => provider.GetRequiredService<ChannelCatalog>());
        services.TryAddSingleton<IChannelGroupLayoutService, ChannelGroupLayoutService>();
        services.TryAddSingleton<IChannelLayoutProjection, ChannelLayoutProjection>();
        services.TryAddSingleton<IProviderCatalogFilter, ProviderCatalogFilter>();
        services.TryAddSingleton<ILogoCache, LogoCache>();
        return services;
    }
}
