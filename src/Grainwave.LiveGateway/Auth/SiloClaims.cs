// SPDX-License-Identifier: AGPL-3.0-or-later
namespace Grainwave.LiveGateway.Auth;

/// <summary>
/// Claim types minted from Silo's <c>/api/v2/account/me</c>. The names follow the
/// probe's field names (<c>id</c>, <c>username</c>, <c>role</c>); the response carries
/// no profile id, so no profile claim is minted.
/// </summary>
public static class SiloClaims
{
    public const string UserId = "silo_user_id";
    public const string Username = "username";
    public const string Role = "role";

    /// <summary>Present only when Silo reported an impersonated session.</summary>
    public const string Impersonation = "silo_impersonation";

    public const string RoleAdmin = "admin";
}
