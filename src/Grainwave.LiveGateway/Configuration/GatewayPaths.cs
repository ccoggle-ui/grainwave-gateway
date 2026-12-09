// SPDX-License-Identifier: AGPL-3.0-or-later
namespace Grainwave.LiveGateway.Configuration;

/// <summary>Route prefixes shared by the listener gate and the admin endpoints.</summary>
public static class GatewayPaths
{
    /// <summary>Admin page and admin API prefix; served on the admin listener only.</summary>
    public const string AdminPrefix = "/admin";
}
