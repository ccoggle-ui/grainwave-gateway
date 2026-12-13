// SPDX-License-Identifier: AGPL-3.0-or-later
using Microsoft.Extensions.DependencyInjection.Extensions;

namespace Grainwave.LiveGateway.Streams;

/// <summary>
/// Registers stream token signing/validation, active stream concurrency tracking,
/// account lookup, and the non-redirecting MPEG-TS relay HTTP client.
/// </summary>
public static class GatewayStreamsServiceCollectionExtensions
{
    public static IServiceCollection AddGatewayStreams(this IServiceCollection services)
    {
        services.TryAddSingleton<StreamSigningKeyProvider>();
        services.TryAddSingleton<StreamTokenCodec>();
        services.TryAddSingleton<IStreamAccountDirectory, GatewayStoreStreamAccountDirectory>();
        services.TryAddSingleton<ActiveStreamRegistry>();
        services.TryAddSingleton<StreamRelay>();
        services.TryAddSingleton<HlsRelay>();

        services.AddHttpClient(StreamRelay.HttpClientName)
            .ConfigurePrimaryHttpMessageHandler(() => new SocketsHttpHandler
            {
                AllowAutoRedirect = false,
            });

        return services;
    }
}
