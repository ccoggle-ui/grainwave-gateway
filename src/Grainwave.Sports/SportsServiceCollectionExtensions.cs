// SPDX-License-Identifier: AGPL-3.0-or-later
// Ported from W-Live TV (owner-authored)

using System;
using System.Net.Http;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Logging;

namespace Grainwave.Sports;

/// <summary>
/// Registers the gateway's sports services: the injected <see cref="SportsOptions"/>,
/// the named ESPN <see cref="HttpClient"/>, and the schedule service.
/// </summary>
public static class SportsServiceCollectionExtensions
{
    /// <summary>
    /// Adds the sports settings, ESPN client and <see cref="LeagueScheduleService"/> as singletons.
    /// </summary>
    /// <param name="services">The service collection.</param>
    /// <param name="configure">Optional callback that sets the sports options.</param>
    /// <returns>The same collection, for chaining.</returns>
    public static IServiceCollection AddGrainwaveSports(
        this IServiceCollection services,
        Action<SportsOptions>? configure = null)
    {
        ArgumentNullException.ThrowIfNull(services);

        var options = new SportsOptions();
        configure?.Invoke(options);

        services.TryAddSingleton(options);
        services.AddHttpClient(EspnHttpClient.Name, EspnHttpClient.Configure);
        services.TryAddSingleton(serviceProvider => new LeagueScheduleService(
            serviceProvider.GetRequiredService<IHttpClientFactory>(),
            serviceProvider.GetRequiredService<ILogger<LeagueScheduleService>>(),
            scoreboardBaseUrl: null,
            timeProvider: serviceProvider.GetService(typeof(TimeProvider)) as TimeProvider,
            optionsProvider: () => serviceProvider.GetRequiredService<SportsOptions>()));
        services.TryAddSingleton<ScheduleCatalog>();
        services.AddGrainwaveSportsLive();
        services.AddGrainwaveSportsFacade();

        return services;
    }
}
