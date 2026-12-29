// SPDX-License-Identifier: AGPL-3.0-or-later
using Microsoft.Extensions.DependencyInjection.Extensions;

namespace Grainwave.LiveGateway.Providers;

/// <summary>
/// Registers the per-backend channel stream index hosted service and provider channel resolver.
/// </summary>
public static class GatewayProvidersServiceCollectionExtensions
{
    public static IServiceCollection AddGatewayProviders(this IServiceCollection services)
    {
        services.AddOptions<ChannelStreamIndexOptions>();
        services.TryAddSingleton<ChannelStreamIndex>();
        services.TryAddSingleton<IChannelStreamIndex>(provider => provider.GetRequiredService<ChannelStreamIndex>());
        services.AddHostedService(provider => provider.GetRequiredService<ChannelStreamIndex>());
        services.TryAddSingleton<IProviderChannelResolver, ProviderChannelResolverService>();
        services.TryAddSingleton<IProviderCatalogFilter, ProviderCatalogFilter>();
        services.TryAddSingleton<IProviderProfileService, ProviderProfileService>();
        services.TryAddSingleton<ProviderStreamSweepService>();
        services.AddHostedService(provider => provider.GetRequiredService<ProviderStreamSweepService>());
        return services;
    }
}
