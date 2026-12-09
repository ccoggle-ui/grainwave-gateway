// SPDX-License-Identifier: AGPL-3.0-or-later
// Ported from W-Live TV (owner-authored)

using System;
using System.Linq;
using System.Net.Http;
using System.Net.Http.Headers;

namespace Grainwave.Sports;

/// <summary>
/// The named <see cref="HttpClient"/> the ESPN fetcher resolves from <see cref="IHttpClientFactory"/>.
/// </summary>
public static class EspnHttpClient
{
    /// <summary>The client name registered for ESPN requests.</summary>
    public const string Name = "espn";

    /// <summary>The client's total request timeout, including response body reads.</summary>
    public static readonly TimeSpan Timeout = TimeSpan.FromSeconds(8);

    /// <summary>The user-agent product name ESPN sees for gateway traffic.</summary>
    public const string UserAgentProduct = "Grainwave-LiveGateway";

    /// <summary>
    /// Configures the named client's 8 s timeout and <c>Grainwave-LiveGateway/&lt;ver&gt;</c> user agent.
    /// </summary>
    /// <param name="client">The named client built by <see cref="IHttpClientFactory"/>.</param>
    public static void Configure(HttpClient client)
    {
        ArgumentNullException.ThrowIfNull(client);

        client.Timeout = Timeout;
        client.DefaultRequestHeaders.UserAgent.Clear();
        client.DefaultRequestHeaders.UserAgent.Add(new ProductInfoHeaderValue(UserAgentProduct, Version));
    }

    /// <summary>
    /// Gets the gateway assembly version reported in the user agent, e.g. <c>0.1.0</c>.
    /// </summary>
    public static string Version { get; } = ResolveVersion();

    private static string ResolveVersion()
    {
        var version = typeof(EspnHttpClient).Assembly.GetName().Version;
        if (version is null || version.Major == 0 && version.Minor == 0 && version.Build <= 0)
        {
            return "0.0.0";
        }

        return string.Join('.', new[] { version.Major, version.Minor, Math.Max(version.Build, 0) }.Select(part => part.ToString(System.Globalization.CultureInfo.InvariantCulture)));
    }
}
