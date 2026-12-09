// SPDX-License-Identifier: AGPL-3.0-or-later
using Microsoft.Extensions.DependencyInjection.Extensions;

namespace Grainwave.LiveGateway.Guide;

/// <summary>
/// Registers the shared per-backend windowed guide cache hosted service and read-only
/// <see cref="IGuideIndex"/> contract.
/// </summary>
public static class GatewayGuideServiceCollectionExtensions
{
    public static IServiceCollection AddGatewayGuide(this IServiceCollection services)
    {
        services.AddOptions<GuideCacheOptions>();
        services.TryAddSingleton<GuideCache>();
        services.TryAddSingleton<IGuideCache>(provider => provider.GetRequiredService<GuideCache>());
        services.TryAddSingleton<IGuideIndex>(provider => provider.GetRequiredService<GuideCache>());
        services.AddHostedService(provider => provider.GetRequiredService<GuideCache>());
        return services;
    }
}
