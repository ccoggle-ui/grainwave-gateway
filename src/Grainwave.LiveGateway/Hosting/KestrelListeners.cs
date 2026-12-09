// SPDX-License-Identifier: AGPL-3.0-or-later
using Grainwave.LiveGateway.Configuration;
using Microsoft.AspNetCore.Server.Kestrel.Core;
using Microsoft.Extensions.Options;

namespace Grainwave.LiveGateway.Hosting;

/// <summary>Binds the public and admin listeners and applies the relay-friendly limits.</summary>
public static class KestrelListeners
{
    public static void Apply(KestrelServerOptions kestrel, GatewayOptions options)
    {
        var validation = new GatewayOptionsValidator().Validate(name: null, options);
        if (validation.Failed)
        {
            throw new OptionsValidationException(
                nameof(GatewayOptions),
                typeof(GatewayOptions),
                validation.Failures);
        }

        kestrel.AddServerHeader = false;
        kestrel.AllowSynchronousIO = false;

        // Kestrel streams responses as they are written; removing the minimum response
        // data rate stops a slow tunnel consumer from throttling or aborting a live relay.
        kestrel.Limits.MinResponseDataRate = null;

        foreach (var url in options.PublicUrls)
        {
            Listen(kestrel, url);
        }

        foreach (var url in options.AdminUrls)
        {
            Listen(kestrel, url);
        }
    }

    private static void Listen(KestrelServerOptions kestrel, string url)
    {
        if (!ListenerEndpoint.TryParse(url, out var endpoint, out var error) || endpoint is null)
        {
            throw new InvalidOperationException(error ?? $"Invalid listener URL '{url}'.");
        }

        kestrel.Listen(endpoint.Address, endpoint.Port, listen => listen.Protocols = HttpProtocols.Http1);
    }
}
