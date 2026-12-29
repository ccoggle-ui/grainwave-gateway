// SPDX-License-Identifier: AGPL-3.0-or-later
using Grainwave.LiveGateway.Backends;
using Grainwave.LiveGateway.Provisioning;

namespace Grainwave.LiveGateway.Providers;

/// <summary>
/// Manages Dispatcharr channel profiles backing per-provider-list access locks.
/// Profiles are created empty, named deterministically with the <c>Grainwave providers: </c>
/// prefix, filled with only the resolver's allowed upstream channel ids, and emptied rather
/// than deleted when unused.
/// </summary>
public interface IProviderProfileService
{
    Task<int> EnsureProfileAsync(
        DispatcharrBackendConfig backend,
        ProviderList list,
        CancellationToken cancellationToken = default);

    Task<ProviderProfileSyncResult> SyncMembershipAsync(
        DispatcharrBackendConfig backend,
        ProviderList list,
        CancellationToken cancellationToken = default);

    Task<int> EmptyProfileAsync(
        DispatcharrBackendConfig backend,
        int profileId,
        CancellationToken cancellationToken = default);
}

public sealed record ProviderProfileSyncResult(
    int ProfileId,
    bool Created,
    int Added,
    int Removed);

/// <summary>
/// Thrown when a provider-list Dispatcharr profile cannot be prepared or synchronized
/// (for example because the stream index has no usable snapshot or the backend configures
/// no providers).
/// </summary>
public sealed class ProviderProfileUnavailableException(
    string message,
    Exception? innerException = null)
    : Exception(message, innerException);
