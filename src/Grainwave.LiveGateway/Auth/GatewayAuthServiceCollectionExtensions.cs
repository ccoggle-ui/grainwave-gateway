// SPDX-License-Identifier: AGPL-3.0-or-later
using System.Net.Http.Headers;
using Grainwave.LiveGateway.Configuration;
using Grainwave.LiveGateway.Provisioning;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Authorization;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Options;

namespace Grainwave.LiveGateway.Auth;

/// <summary>Registers online Silo authentication, the gateway policies and the limiter.</summary>
public static class GatewayAuthServiceCollectionExtensions
{
    public static IServiceCollection AddGatewayAuthentication(this IServiceCollection services)
    {
        services.AddMemoryCache();
        services.TryAddSingleton(TimeProvider.System);
        services.AddSingleton<AuthTokenCache>();
        services.AddSingleton<FailedAuthLimiter>();

        // Fail closed until task 13 registers the SQLite-backed store.
        services.TryAddSingleton<IUserStore, EmptyUserStore>();
        services.TryAddSingleton<IAutoEnableService, NoOpAutoEnableService>();

        services.AddHttpClient<ISiloAccountApi, SiloAccountApi>((provider, client) =>
        {
            var options = provider.GetRequiredService<IOptions<GatewayOptions>>().Value;
            if (!options.TryGetSiloBaseUri(out var baseUri) || baseUri is null)
            {
                throw new InvalidOperationException(
                    "GRAINWAVE_SILO_BASE_URL is not an absolute http(s) URL.");
            }

            client.BaseAddress = new Uri(baseUri.ToString().TrimEnd('/') + "/");
            client.Timeout = SiloAuthDefaults.SiloTimeout;
        });

        services.AddAuthentication(SiloAuthDefaults.Scheme)
            .AddScheme<AuthenticationSchemeOptions, SiloAuthHandler>(
                SiloAuthDefaults.Scheme,
                configureOptions: null);

        services.AddAuthorization(GatewayPolicies.Add);

        services.AddSingleton<IAuthorizationHandler, LiveTvUserAuthorizationHandler>();
        services.AddSingleton<IAuthorizationHandler, SiloAdminAuthorizationHandler>();

        return services;
    }
}
