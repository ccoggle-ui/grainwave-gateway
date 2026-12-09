// SPDX-License-Identifier: AGPL-3.0-or-later
using System.Net;
using Microsoft.AspNetCore.HttpOverrides;

namespace Grainwave.LiveGateway.Hosting;

/// <summary>
/// Lets a proxy on the private network report the scheme the client used.
/// <para>
/// The public listener is reached through the Cloudflare tunnel, which hops to the gateway
/// over plain HTTP, so <c>Request.Scheme</c> is always <c>http</c> there and every absolute
/// stream URL handed to a client would be cleartext. cloudflared reports the original scheme
/// in <c>X-Forwarded-Proto</c>, and that header is the only one honoured: the tunnel preserves
/// <c>Host</c>, and trusting <c>X-Forwarded-Host</c> would let any caller inside the trusted
/// ranges point issued token URLs at a host of its choosing.
/// </para>
/// </summary>
public static class ForwardedHeadersSetup
{
    /// <summary>
    /// The private ranges cloudflared can reach the gateway from: the Docker bridge it shares
    /// with the gateway container, the host's own LAN address, and loopback.
    /// </summary>
    private static readonly System.Net.IPNetwork[] TrustedProxyNetworks =
    [
        new(IPAddress.Parse("127.0.0.0"), 8),
        new(IPAddress.Parse("10.0.0.0"), 8),
        new(IPAddress.Parse("172.16.0.0"), 12),
        new(IPAddress.Parse("192.168.0.0"), 16),
        new(IPAddress.IPv6Loopback, 128),
    ];

    public static void Configure(ForwardedHeadersOptions options)
    {
        options.ForwardedHeaders = ForwardedHeaders.XForwardedProto;

        // The defaults trust loopback only. Replace them with a still closed set: a caller
        // outside these ranges is ignored whatever it puts in the header.
        options.KnownProxies.Clear();
        options.KnownIPNetworks.Clear();
        foreach (var network in TrustedProxyNetworks)
        {
            options.KnownIPNetworks.Add(network);
        }

        // Exactly one hop: the tunnel in front of the public listener.
        options.ForwardLimit = 1;
    }
}
