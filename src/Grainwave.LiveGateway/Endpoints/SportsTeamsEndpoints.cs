// SPDX-License-Identifier: AGPL-3.0-or-later
using Grainwave.LiveGateway.Auth;

namespace Grainwave.LiveGateway.Endpoints;

/// <summary>
/// Viewer stub routes for the sports team catalogue.
/// Shares the <see cref="GatewayPolicies.LiveTvUser"/> authorization policy with the other
/// <c>/api/v1/sports</c> endpoints.
/// </summary>
public static class SportsTeamsEndpoints
{
    public static IEndpointRouteBuilder MapSportsTeamsEndpoints(this IEndpointRouteBuilder endpoints)
    {
        var group = endpoints
            .MapGroup("/api/v1/sports")
            .RequireAuthorization(GatewayPolicies.LiveTvUser);

        group.MapGet("/teams", static () => Results.NotFound());
        group.MapGet("/teams/{league}/{teamId}", static (string league, string teamId) => Results.NotFound());

        return endpoints;
    }
}
