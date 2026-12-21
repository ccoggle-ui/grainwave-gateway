// SPDX-License-Identifier: AGPL-3.0-or-later
namespace Grainwave.LiveGateway.Endpoints;

/// <summary>
/// Admin stub routes for per-backend sports channel overrides.
/// Mapped under the <c>/admin/api</c> group so they inherit <c>SiloAdmin</c>, CSRF validation,
/// and the admin listener gate.
/// </summary>
public static class AdminSportsEndpoints
{
    public static RouteGroupBuilder MapAdminSportsEndpoints(this RouteGroupBuilder adminGroup)
    {
        adminGroup.MapGet("/backends/{id}/sports-channels", static (string id) => Results.NotFound());
        adminGroup.MapPut("/backends/{id}/sports-channels", static (string id) => Results.NotFound());
        return adminGroup;
    }
}
