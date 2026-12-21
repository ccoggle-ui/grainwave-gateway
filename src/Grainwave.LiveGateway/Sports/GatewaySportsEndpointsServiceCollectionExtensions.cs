// SPDX-License-Identifier: AGPL-3.0-or-later

using Grainwave.LiveGateway.Backends;
using Grainwave.LiveGateway.Catalog;
using Grainwave.LiveGateway.Configuration;
using Grainwave.LiveGateway.Guide;
using Grainwave.Sports;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Grainwave.LiveGateway.Sports;

/// <summary>
/// Registers what the sports endpoints need on top of <c>AddGatewaySports</c>: the store-backed
/// follows adapter, the short-lived schedule cache, the catalog refresher and the
/// development-only captured-fixture sources.
/// </summary>
/// <remarks>
/// Everything here reads the final configuration from the container instead of the builder, so a
/// test host that supplies its settings through <c>ConfigureAppConfiguration</c> is seen exactly
/// as a deployed container would be.
/// </remarks>
public static class GatewaySportsEndpointsServiceCollectionExtensions
{
    /// <summary>
    /// Adds the sports endpoint dependencies, including the fixture-mode switch.
    /// </summary>
    /// <param name="services">The service collection.</param>
    /// <returns>The same collection, for chaining.</returns>
    public static IServiceCollection AddGatewaySportsEndpoints(this IServiceCollection services)
    {
        ArgumentNullException.ThrowIfNull(services);

        // The alias store follows GRAINWAVE_DATA_DIR, which is only final inside the container.
        services.RemoveAll<SportsOptions>();
        services.AddSingleton(provider =>
        {
            var gateway = provider.GetRequiredService<IOptions<GatewayOptions>>().Value;
            return new SportsOptions { DataDirectory = gateway.DataDir };
        });

        services.TryAddSingleton(provider => SportsFixtureMode.Resolve(
            provider.GetRequiredService<IConfiguration>(),
            provider.GetRequiredService<IHostEnvironment>()));
        // Forces the fixture flag to be validated while the host starts, not on first request.
        services.AddHostedService<SportsFixtureGuard>();

        services.TryAddSingleton<SportsUserFollowsAdapter>();
        services.TryAddSingleton<IUserFollows>(provider =>
            provider.GetRequiredService<SportsUserFollowsAdapter>());
        services.TryAddSingleton<SportsScheduleResponseCache>();
        services.TryAddSingleton(provider => new SportsCatalogRefresher(
            provider.GetRequiredService<GameIndex>(),
            provider.GetRequiredService<ScheduleCatalog>(),
            provider.GetRequiredService<ILogger<SportsCatalogRefresher>>(),
            provider.GetService<GameIndexHostedService>(),
            provider.GetService<TimeProvider>()));
        services.AddHostedService(provider => provider.GetRequiredService<SportsCatalogRefresher>());

        // The channel catalog and the game guide source are the two inputs fixture mode replaces.
        services.Replace(ServiceDescriptor.Singleton<IChannelCatalog>(provider =>
        {
            var mode = provider.GetRequiredService<SportsFixtureMode>();
            return mode.Enabled
                ? new FixtureChannelCatalog(
                    mode,
                    provider.GetRequiredService<IBackendRegistry>(),
                    provider.GetRequiredService<TimeProvider>(),
                    provider.GetService<ILogger<FixtureChannelCatalog>>())
                : provider.GetRequiredService<ChannelCatalog>();
        }));
        services.Replace(ServiceDescriptor.Singleton<IGameGuideSource>(provider =>
        {
            var mode = provider.GetRequiredService<SportsFixtureMode>();
            return mode.Enabled
                ? new FixtureGameGuideSource(
                    mode,
                    provider.GetRequiredService<IBackendRegistry>(),
                    provider.GetService<ILogger<FixtureGameGuideSource>>())
                : new DispatcharrGameGuideSource(
                    provider.GetRequiredService<IBackendRegistry>(),
                    provider.GetRequiredService<IChannelCatalog>(),
                    provider.GetRequiredService<IGuideIndex>());
        }));

        services
            .AddHttpClient(EspnHttpClient.Name)
            .ConfigurePrimaryHttpMessageHandler(provider =>
                provider.GetRequiredService<SportsFixtureMode>() is { Enabled: true } mode
                    ? new EspnFixtureHandler(mode)
                    : new SocketsHttpHandler());
        services
            .AddHttpClient(TeamarrEventChannelSource.HttpClientName, (provider, client) =>
            {
                if (provider.GetRequiredService<SportsFixtureMode>().Enabled)
                {
                    client.BaseAddress = new Uri(TeamarrFixtureHandler.BaseAddress, UriKind.Absolute);
                }
            })
            .ConfigurePrimaryHttpMessageHandler(provider =>
                provider.GetRequiredService<SportsFixtureMode>() is { Enabled: true } mode
                    ? new TeamarrFixtureHandler(mode)
                    : new SocketsHttpHandler());

        return services;
    }

    /// <summary>
    /// Validates the fixture switch while the host starts, so a production process can never
    /// serve captured data.
    /// </summary>
    private sealed class SportsFixtureGuard : IHostedService
    {
        public SportsFixtureGuard(SportsFixtureMode mode)
        {
            ArgumentNullException.ThrowIfNull(mode);
        }

        public Task StartAsync(CancellationToken cancellationToken) => Task.CompletedTask;

        public Task StopAsync(CancellationToken cancellationToken) => Task.CompletedTask;
    }
}
