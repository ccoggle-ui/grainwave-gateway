// SPDX-License-Identifier: AGPL-3.0-or-later
// Ported from JellyLive (owner-authored, relicensed by the author).

using System;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;

namespace Grainwave.Sports;

/// <summary>
/// Registers the v2 sports shaping facade (<see cref="SportsService"/>).
/// </summary>
/// <remarks>
/// Kept out of <see cref="SportsServiceCollectionExtensions"/>'s body so the composition root
/// gains at most one added line.
/// </remarks>
public static class SportsFacadeServiceCollectionExtensions
{
    /// <summary>
    /// Adds <see cref="SportsService"/> as a singleton.
    /// </summary>
    /// <param name="services">The service collection.</param>
    /// <returns>The same collection, for chaining.</returns>
    public static IServiceCollection AddGrainwaveSportsFacade(this IServiceCollection services)
    {
        ArgumentNullException.ThrowIfNull(services);
        services.TryAddSingleton<SportsService>();
        return services;
    }
}
