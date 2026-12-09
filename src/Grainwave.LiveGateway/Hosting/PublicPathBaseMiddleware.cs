// SPDX-License-Identifier: AGPL-3.0-or-later
using Grainwave.LiveGateway.Configuration;
using Microsoft.AspNetCore.Http.Features;
using Microsoft.Extensions.Options;

namespace Grainwave.LiveGateway.Hosting;

/// <summary>
/// Routes each request according to the listener it arrived on:
/// <list type="bullet">
/// <item>public listener: the request must start with <see cref="GatewayOptions.PathBase"/>,
/// which is stripped so endpoints are mapped without the prefix; anything else is 404;</item>
/// <item>admin listener: only <c>/admin</c> is reachable, and the path base is never applied.</item>
/// </list>
/// The <c>/admin</c> prefix is also refused on the public listener, so an admin route
/// mapped later cannot be reached through the tunnel.
/// </summary>
public sealed class PublicPathBaseMiddleware
{
    private readonly RequestDelegate _next;
    private readonly IOptions<GatewayOptions> _options;

    public PublicPathBaseMiddleware(RequestDelegate next, IOptions<GatewayOptions> options)
    {
        _next = next;
        _options = options;
    }

    public Task InvokeAsync(HttpContext context)
    {
        var options = _options.Value;
        var adminPrefix = new PathString(GatewayPaths.AdminPrefix);

        if (options.IsAdminPort(context.Connection.LocalPort))
        {
            return context.Request.Path.StartsWithSegments(adminPrefix)
                ? _next(context)
                : NotFoundAsync(context);
        }

        var pathBase = new PathString(options.PathBase);
        if (!context.Request.Path.StartsWithSegments(pathBase, out var remaining)
            || remaining.StartsWithSegments(adminPrefix))
        {
            return NotFoundAsync(context);
        }

        context.Request.PathBase = pathBase;
        context.Request.Path = remaining;

        // Relay responses must reach the client as they are produced, not when a buffer
        // fills. This is a no-op for Kestrel's streaming response body and matters for
        // the in-memory TestServer that the tests use.
        context.Features.Get<IHttpResponseBodyFeature>()?.DisableBuffering();

        return _next(context);
    }

    private static Task NotFoundAsync(HttpContext context)
    {
        context.Response.StatusCode = StatusCodes.Status404NotFound;
        return Task.CompletedTask;
    }
}
