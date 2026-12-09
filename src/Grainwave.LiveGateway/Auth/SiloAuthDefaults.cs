// SPDX-License-Identifier: AGPL-3.0-or-later
namespace Grainwave.LiveGateway.Auth;

/// <summary>
/// Authentication constants shared by the handler, the policies and the tests. The
/// gateway never trusts a request Host header for privilege: the listener port is the
/// only listener identity.
/// </summary>
public static class SiloAuthDefaults
{
    /// <summary>Authentication scheme used for every Silo-validated request.</summary>
    public const string Scheme = "Silo";

    /// <summary>Standard credential header, read as <c>Bearer &lt;token&gt;</c>.</summary>
    public const string AuthorizationHeader = "Authorization";

    /// <summary>
    /// Alternate credential header for clients that cannot set the Authorization
    /// header. A token in the query string is never accepted.
    /// </summary>
    public const string TokenHeader = "X-Silo-Token";

    public const string BearerPrefix = "Bearer ";

    /// <summary>Silo endpoint that resolves a bearer to its login account.</summary>
    public const string AccountPath = "api/v2/account/me";

    /// <summary>Hard cap on the online validation call so a hung Silo fails closed.</summary>
    public static readonly TimeSpan SiloTimeout = TimeSpan.FromSeconds(3);

    /// <summary>How long a validated account is reused without asking Silo again.</summary>
    public static readonly TimeSpan SuccessCacheDuration = TimeSpan.FromSeconds(60);

    /// <summary>How long a rejection (401/403/impersonation) is remembered.</summary>
    public static readonly TimeSpan FailureCacheDuration = TimeSpan.FromSeconds(10);

    /// <summary>Failed authentication responses allowed per client IP per minute.</summary>
    public const int MaxFailedAuthPerMinute = 30;

    /// <summary>Item key the authorization handlers use to publish the allowlist row.</summary>
    public static readonly object LiveTvUserItemKey = typeof(LiveTvUser);
}
