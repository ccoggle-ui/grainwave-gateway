// SPDX-License-Identifier: AGPL-3.0-or-later
using Microsoft.Extensions.DependencyInjection.Extensions;

namespace Grainwave.LiveGateway.Providers;

/// <summary>
/// Registers the per-backend channel stream index, provider channel resolver, list profiles, and
/// the hosted services that sweep streams and keep provider copies and users' profiles in sync.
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
        services.AddOptions<ProviderCopySyncOptions>().BindConfiguration("ProviderCopySync");
        services.TryAddSingleton<ProviderCopySyncService>();
        services.TryAddSingleton<IProviderCopySync>(provider => provider.GetRequiredService<ProviderCopySyncService>());
        services.AddHostedService(provider => provider.GetRequiredService<ProviderCopySyncService>());
        services.TryAddSingleton<ProviderUserSyncService>();
        services.TryAddSingleton<IProviderUserSync>(provider => provider.GetRequiredService<ProviderUserSyncService>());
        services.AddHostedService(provider => provider.GetRequiredService<ProviderUserSyncService>());
        services.TryAddSingleton<ProviderListChangeCoordinator>();
        return services;
    }
}
