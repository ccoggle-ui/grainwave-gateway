// SPDX-License-Identifier: AGPL-3.0-or-later
using Microsoft.AspNetCore.Http;

namespace Grainwave.LiveGateway.Auth;

/// <summary>Machine-readable authentication and authorization failure codes.</summary>
public static class SiloAuthFailureCodes
{
    /// <summary>No usable credential was presented.</summary>
    public const string AuthenticationRequired = "authentication_required";

    /// <summary>A credential was presented and Silo rejected it.</summary>
    public const string InvalidCredential = "invalid_credential";

    /// <summary>Silo reported that an administrator is impersonating the caller.</summary>
    public const string ImpersonationNotAllowed = "impersonation_not_allowed";

    /// <summary>Silo could not be reached, timed out, or answered a server error.</summary>
    public const string SiloUnavailable = "silo_unavailable";

    /// <summary>The account is authenticated but has no enabled Live TV allowlist row.</summary>
    public const string LiveTvNotEnabled = "livetv_not_enabled";

    /// <summary>The configured Dispatcharr backend could not be reached or is not configured during auto-enable.</summary>
    public const string BackendUnavailable = GatewayProblemCodes.BackendUnavailable;

    /// <summary>The admin policy requires the server-wide admin role on the admin listener.</summary>
    public const string AdminRequired = "admin_required";

    /// <summary>Too many failed authentication responses from one client address.</summary>
    public const string RateLimited = "rate_limited";

    /// <summary>Generic authorization failure.</summary>
    public const string PermissionDenied = "permission_denied";
}

/// <summary>
/// Carries the failure code from the authentication/authorization decision to the
/// challenge or forbid writer, so the response names why it failed without leaking
/// the token.
/// </summary>
public static class SiloAuthFailure
{
    private const string ItemKey = "grainwave.silo-auth.failure";

    public static void Set(HttpContext context, string code) => context.Items[ItemKey] = code;

    public static string? Get(HttpContext context) =>
        context.Items.TryGetValue(ItemKey, out var value) ? value as string : null;
}
