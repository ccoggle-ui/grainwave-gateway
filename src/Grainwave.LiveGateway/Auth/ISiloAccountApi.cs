// SPDX-License-Identifier: AGPL-3.0-or-later
namespace Grainwave.LiveGateway.Auth;

/// <summary>
/// Online Silo account lookup. The implementation is a typed <see cref="HttpClient"/>;
/// there is deliberately no offline JWT validation and no access to Silo's signing
/// secret, so a revoked session stops working as soon as the cache entry expires.
/// </summary>
public interface ISiloAccountApi
{
    Task<SiloAccountResult> GetAccountAsync(string token, CancellationToken cancellationToken);
}
