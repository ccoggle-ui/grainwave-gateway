// SPDX-License-Identifier: AGPL-3.0-or-later
// Ported from JellyLive (owner-authored, relicensed by the author).

using System;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Logging;

namespace Grainwave.Sports;

/// <summary>
/// Registers the live sports services: demand-driven score refresh and per-game enrichment.
/// </summary>
/// <remarks>
/// Kept out of <see cref="SportsServiceCollectionExtensions"/>'s body so the composition root
/// gains exactly one call while other work edits that file.
/// </remarks>
public static class SportsLiveServiceCollectionExtensions
{
    /// <summary>
    /// Adds <see cref="GameEnrichmentService"/> and <see cref="LiveScoreService"/> as singletons.
    /// </summary>
    /// <param name="services">The service collection.</param>
    /// <returns>The same collection, for chaining.</returns>
    public static IServiceCollection AddGrainwaveSportsLive(this IServiceCollection services)
    {
        ArgumentNullException.ThrowIfNull(services);

        services.TryAddSingleton(serviceProvider => new GameEnrichmentService(
            serviceProvider.GetRequiredService<LeagueScheduleService>(),
            serviceProvider.GetRequiredService<ILogger<GameEnrichmentService>>(),
            timeProvider: serviceProvider.GetService(typeof(TimeProvider)) as TimeProvider,
            optionsProvider: () => serviceProvider.GetRequiredService<SportsOptions>()));
        services.TryAddSingleton(serviceProvider => new LiveScoreService(
            serviceProvider.GetRequiredService<ScheduleCatalog>(),
            serviceProvider.GetRequiredService<LeagueScheduleService>(),
            serviceProvider.GetRequiredService<ILogger<LiveScoreService>>(),
            timeProvider: serviceProvider.GetService(typeof(TimeProvider)) as TimeProvider,
            optionsProvider: () => serviceProvider.GetRequiredService<SportsOptions>()));
        services.AddHostedService(serviceProvider => serviceProvider.GetRequiredService<LiveScoreService>());

        return services;
    }
}
