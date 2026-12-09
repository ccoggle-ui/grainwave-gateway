// SPDX-License-Identifier: AGPL-3.0-or-later
using System.Net;

namespace Grainwave.LiveGateway.Configuration;

/// <summary>
/// One Kestrel listener parsed from a <c>GRAINWAVE_*_URLS</c> entry. Only plain HTTP is
/// accepted: TLS terminates at the Cloudflare tunnel or the self-hoster's proxy.
/// </summary>
public sealed record ListenerEndpoint(IPAddress Address, int Port, string Url)
{
    public static bool TryParse(string? value, out ListenerEndpoint? endpoint, out string? error)
    {
        endpoint = null;
        error = null;

        if (string.IsNullOrWhiteSpace(value))
        {
            error = "the value is empty.";
            return false;
        }

        var trimmed = value.Trim();
        if (!Uri.TryCreate(trimmed, UriKind.Absolute, out var uri))
        {
            error = $"'{trimmed}' is not an absolute URL.";
            return false;
        }

        if (uri.Scheme != Uri.UriSchemeHttp)
        {
            error = $"'{trimmed}' must use http; TLS terminates at the reverse proxy.";
            return false;
        }

        if (uri.AbsolutePath != "/" || uri.Query.Length > 0 || uri.Fragment.Length > 0)
        {
            error = $"'{trimmed}' must be a scheme, host and port only.";
            return false;
        }

        var host = uri.Host.Trim('[', ']');
        IPAddress address;
        switch (host)
        {
            case "localhost":
                address = IPAddress.Loopback;
                break;
            case "*":
            case "+":
                address = IPAddress.Any;
                break;
            default:
                if (!IPAddress.TryParse(host, out var parsed))
                {
                    error = $"'{uri.Host}' must be an IP literal (0.0.0.0, 127.0.0.1, ::1) or localhost.";
                    return false;
                }

                address = parsed;
                break;
        }

        endpoint = new ListenerEndpoint(address, uri.Port, trimmed);
        return true;
    }
}
