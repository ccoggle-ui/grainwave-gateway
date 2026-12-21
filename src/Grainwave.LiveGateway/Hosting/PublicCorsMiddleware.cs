// SPDX-License-Identifier: AGPL-3.0-or-later
using Grainwave.LiveGateway.Configuration;
using Microsoft.Extensions.Options;
using Microsoft.Extensions.Primitives;

namespace Grainwave.LiveGateway.Hosting;

/// <summary>
/// Mirrors Silo's cross-origin contract on the public listener only, before failed-auth
/// metering, authorization and endpoints. Every public response carries an uncredentialed
/// wildcard origin so a browser page reads the answer, refusals included; preflights are
/// answered here and never reach the limiter or downstream handlers. Admin listeners emit
/// no CORS headers at all.
/// </summary>
public sealed class PublicCorsMiddleware
{
    public const string AllowMethods = "GET, HEAD, POST, PUT, PATCH, DELETE";

    // The wildcard covers every response header on current engines; the names keep the
    // ones clients read visible on engines that predate it.
    public const string ExposeHeaders =
        "*, Accept-Ranges, Content-Disposition, Content-Encoding, Content-Length, Content-Range, ETag, Last-Modified, Location, Retry-After, X-Request-ID";

    // Chromium caps a preflight cache entry at two hours.
    public const string MaxAge = "7200";

    // Where a request came from. The gateway honors these from trusted proxies, so a page
    // in a visitor's browser must never be allowed to send one.
    private static readonly HashSet<string> ForwardingHeaders = new(StringComparer.OrdinalIgnoreCase)
    {
        "forwarded",
        "x-forwarded-for",
        "x-forwarded-host",
        "x-forwarded-proto",
        "x-real-ip",
        "x-silo-ingress-token",
        "x-silo-ingress-peer",
    };

    private readonly RequestDelegate _next;
    private readonly IOptions<GatewayOptions> _options;

    public PublicCorsMiddleware(RequestDelegate next, IOptions<GatewayOptions> options)
    {
        _next = next;
        _options = options;
    }

    public Task InvokeAsync(HttpContext context)
    {
        if (_options.Value.IsAdminPort(context.Connection.LocalPort))
        {
            return _next(context);
        }

        var headers = context.Response.Headers;
        headers.AccessControlAllowOrigin = "*";

        if (IsPreflight(context.Request))
        {
            headers["Access-Control-Allow-Methods"] = AllowMethods;
            var granted = GrantableHeaders(
                context.Request.Headers["Access-Control-Request-Headers"].ToString());
            if (granted.Length > 0)
            {
                headers["Access-Control-Allow-Headers"] = granted;
            }

            headers["Access-Control-Max-Age"] = MaxAge;
            AppendVary(headers, "Access-Control-Request-Method", "Access-Control-Request-Headers");
            context.Response.StatusCode = StatusCodes.Status204NoContent;
            return Task.CompletedTask;
        }

        headers["Access-Control-Expose-Headers"] = ExposeHeaders;
        return _next(context);
    }

    // A CORS preflight is an OPTIONS carrying both Origin and Access-Control-Request-Method.
    private static bool IsPreflight(HttpRequest request) =>
        HttpMethods.IsOptions(request.Method)
        && HasNonEmptyValue(request.Headers["Origin"])
        && HasNonEmptyValue(request.Headers["Access-Control-Request-Method"]);

    private static bool HasNonEmptyValue(StringValues values) =>
        values.Any(static value => !string.IsNullOrWhiteSpace(value));

    // The requested header list without forwarding headers. A browser refuses the request
    // when a name it asked for is missing. A header named "*" is never granted either: an
    // uncredentialed request reads that grant as a wildcard, which would let the forwarding
    // headers back in. Every granted name must be an RFC 9110 token so a malformed entry is
    // dropped instead of reflected into the response.
    private static string GrantableHeaders(string requested)
    {
        var granted = new List<string>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var raw in requested.Split(','))
        {
            var name = raw.Trim();
            if (name.Length == 0
                || name == "*"
                || ForwardingHeaders.Contains(name)
                || !IsToken(name)
                || !seen.Add(name))
            {
                continue;
            }

            granted.Add(name);
        }

        return string.Join(", ", granted);
    }

    // RFC 9110 token = 1*tchar; ASCII letters and digits plus "!#$%&'*+-.^_`|~".
    private static bool IsToken(string value)
    {
        if (value.Length == 0)
        {
            return false;
        }

        foreach (var c in value)
        {
            if (!IsTokenChar(c))
            {
                return false;
            }
        }

        return true;
    }

    private static bool IsTokenChar(char c) =>
        char.IsAsciiLetterOrDigit(c)
        || c is '!' or '#' or '$' or '%' or '&' or '\'' or '*' or '+' or '-'
            or '.' or '^' or '_' or '`' or '|' or '~';

    private static void AppendVary(IHeaderDictionary headers, params string[] values)
    {
        var existing = new List<string>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var headerValue in headers.Vary)
        {
            if (string.IsNullOrWhiteSpace(headerValue))
            {
                continue;
            }

            foreach (var part in headerValue.Split(
                         ',',
                         StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
            {
                if (seen.Add(part))
                {
                    existing.Add(part);
                }
            }
        }

        foreach (var value in values)
        {
            if (seen.Add(value))
            {
                existing.Add(value);
            }
        }

        headers.Vary = string.Join(", ", existing);
    }
}
