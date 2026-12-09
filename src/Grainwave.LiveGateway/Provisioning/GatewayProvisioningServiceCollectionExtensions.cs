// SPDX-License-Identifier: AGPL-3.0-or-later
using System.Net.Http.Headers;
using Microsoft.Extensions.DependencyInjection.Extensions;

namespace Grainwave.LiveGateway.Provisioning;

/// <summary>
/// Registers the typed Dispatcharr HTTP client and replaces the fail-closed placeholder
/// provisioner with <see cref="DispatcharrProvisioner"/>.
/// </summary>
public static class GatewayProvisioningServiceCollectionExtensions
{
    private static readonly TimeSpan DispatcharrRequestTimeout = TimeSpan.FromSeconds(15);

    public static IServiceCollection AddDispatcharrProvisioning(this IServiceCollection services)
    {
        services.AddHttpClient<IDispatcharrClient, DispatcharrClient>(client =>
        {
            client.Timeout = DispatcharrRequestTimeout;
            client.DefaultRequestHeaders.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
        })
        .ConfigurePrimaryHttpMessageHandler(DispatcharrClient.CreatePrimaryHandler);

        services.Replace(ServiceDescriptor.Singleton<IDispatcharrProvisioner, DispatcharrProvisioner>());
        return services;
    }
}
