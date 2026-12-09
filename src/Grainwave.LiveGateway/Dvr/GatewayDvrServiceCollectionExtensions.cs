// SPDX-License-Identifier: AGPL-3.0-or-later
using Microsoft.Extensions.DependencyInjection.Extensions;

namespace Grainwave.LiveGateway.Dvr;

/// <summary>
/// Registers DVR options, signed <c>rec</c> token codec, DVR service, and the
/// non-redirecting recording relay HTTP client.
/// </summary>
public static class GatewayDvrServiceCollectionExtensions
{
    public static IServiceCollection AddGatewayDvr(this IServiceCollection services)
    {
        services.AddOptions<DvrOptions>();
        services.TryAddSingleton<RecordingTokenCodec>();
        services.TryAddSingleton<DvrService>();
        services.TryAddSingleton<RecordingRelay>();

        services.AddHttpClient(RecordingRelay.HttpClientName)
            .RemoveAllLoggers()
            .ConfigurePrimaryHttpMessageHandler(() => new SocketsHttpHandler
            {
                AllowAutoRedirect = false,
            });

        return services;
    }
}
