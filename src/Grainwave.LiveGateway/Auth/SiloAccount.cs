// SPDX-License-Identifier: AGPL-3.0-or-later
namespace Grainwave.LiveGateway.Auth;

/// <summary>
/// A Silo login account as returned by <c>GET /api/v2/account/me</c>. The response
/// records <c>id</c>, <c>username</c>, <c>role</c> and an optional <c>impersonation</c>
/// object; there is no profile id on this response.
/// </summary>
public sealed record SiloAccount(
    string Id,
    string Username,
    string Role,
    SiloImpersonation? Impersonation);

/// <summary>Present only while an administrator is acting as the account.</summary>
public sealed record SiloImpersonation(string? ImpersonatorUserId, string? ImpersonatorUsername);

public enum SiloAccountStatus
{
    /// <summary>Silo accepted the token and described the account.</summary>
    Valid,

    /// <summary>Silo rejected the token (401 or 403).</summary>
    Unauthorized,

    /// <summary>Silo answered a server error, timed out, or was unreachable.</summary>
    Unavailable,
}

/// <summary>The outcome of one online token validation.</summary>
public sealed record SiloAccountResult(SiloAccountStatus Status, SiloAccount? Account)
{
    public static SiloAccountResult Valid(SiloAccount account) =>
        new(SiloAccountStatus.Valid, account);

    public static SiloAccountResult Unauthorized() =>
        new(SiloAccountStatus.Unauthorized, null);

    public static SiloAccountResult Unavailable() =>
        new(SiloAccountStatus.Unavailable, null);
}
