// SPDX-License-Identifier: AGPL-3.0-or-later
using Microsoft.Extensions.DependencyInjection.Extensions;

namespace Grainwave.LiveGateway.Dvr;

/// <summary>
/// Registers DVR options, signed <c>rec</c> token codec, DVR service, the audio
/// transcoder, and the non-redirecting recording relay HTTP client.
/// </summary>
public static class GatewayDvrServiceCollectionExtensions
{
    public static IServiceCollection AddGatewayDvr(this IServiceCollection services)
    {
        services.AddOptions<DvrOptions>()
            .Configure<IConfiguration>(static (options, configuration) =>
            {
                var ffmpegPath = configuration["GRAINWAVE_FFMPEG_PATH"];
                if (!string.IsNullOrWhiteSpace(ffmpegPath))
                {
                    options.FfmpegPath = ffmpegPath.Trim();
                }
            });
        services.TryAddSingleton<RecordingTokenCodec>();
        services.TryAddSingleton<DvrService>();
        services.TryAddSingleton<IProviderListRecordingCheck>(provider => provider.GetRequiredService<DvrService>());
        services.TryAddSingleton<ProviderRecordingReconcileService>();
        services.AddHostedService(provider => provider.GetRequiredService<ProviderRecordingReconcileService>());
        services.TryAddSingleton<RecordingRelay>();
        services.TryAddSingleton<IRecordingAudioTranscoder, FfmpegRecordingAudioTranscoder>();

        services.AddHttpClient(RecordingRelay.HttpClientName)
            .RemoveAllLoggers()
            .ConfigurePrimaryHttpMessageHandler(() => new SocketsHttpHandler
            {
                AllowAutoRedirect = false,
            });

        return services;
    }
}
