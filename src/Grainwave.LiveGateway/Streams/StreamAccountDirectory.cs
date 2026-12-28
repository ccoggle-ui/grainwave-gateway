// SPDX-License-Identifier: AGPL-3.0-or-later
using Grainwave.LiveGateway.Backends;
using Grainwave.LiveGateway.Storage;

namespace Grainwave.LiveGateway.Streams;

/// <summary>
/// The account facts a relay needs: whether the user is enabled, their backend, their
/// per-user stream limit, optional stream group membership and cap, the current
/// <c>revocation_epoch</c>, the Dispatcharr XC credentials the upstream URL is built from,
/// and the effective provider list.
/// </summary>
public sealed record StreamAccount(
    string SiloUserId,
    bool Enabled,
    string BackendId,
    int StreamLimit,
    int RevocationEpoch,
    string? DispatcharrUsername,
    string? XcPassword,
    string? GroupId = null,
    int? GroupLimit = null,
    ProviderList? EffectiveProviderList = null);

/// <summary>
/// Reads <see cref="StreamAccount"/> rows. Kept separate from <c>IUserStore</c> so the
/// relay never depends on the wider allowlist contract and tests can fake it.
/// </summary>
public interface IStreamAccountDirectory
{
    Task<StreamAccount?> FindAsync(string siloUserId, CancellationToken cancellationToken = default);
}

public sealed class GatewayStoreStreamAccountDirectory(IGatewayStore store) : IStreamAccountDirectory
{
    public async Task<StreamAccount?> FindAsync(
        string siloUserId,
        CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(siloUserId))
        {
            return null;
        }

        var liveUser = await store.FindAsync(siloUserId, cancellationToken);
        var user = await store.FindUserAsync(siloUserId, cancellationToken);
        if (user is null)
        {
            return null;
        }

        // Enforce the same fail-closed authorization as IUserStore.FindAsync so
        // pending_auth_revocations and pending_backend_revocations block stream relay
        // and issuance just like bearer auth.
        var isAuthorized = user.Enabled
            && liveUser is { Enabled: true }
            && string.Equals(user.BackendId, liveUser.BackendId, StringComparison.Ordinal);
        if (!isAuthorized)
        {
            return new StreamAccount(
                user.SiloUserId,
                Enabled: false,
                user.BackendId,
                user.StreamLimit,
                user.RevocationEpoch,
                user.DispatcharrUsername,
                XcPassword: null,
                user.GroupId,
                user.GroupLimit,
                user.EffectiveProviderList);
        }

        var secrets = await store.GetUserSecretsAsync(siloUserId, cancellationToken);

        return new StreamAccount(
            user.SiloUserId,
            Enabled: true,
            user.BackendId,
            user.StreamLimit,
            user.RevocationEpoch,
            user.DispatcharrUsername ?? secrets?.DispatcharrUsername,
            secrets?.XcPassword,
            user.GroupId,
            user.GroupLimit,
            user.EffectiveProviderList);
    }
}
