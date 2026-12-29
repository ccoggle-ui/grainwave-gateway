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

    /// <summary>
    /// Enables copies that are not active yet in the list's profile, so that a copy is handed
    /// out only once Dispatcharr accepts it there. Never disables anything. A
    /// <see cref="SyncMembershipAsync"/> that runs before the copies become active takes them
    /// out again, so the caller synchronizes the list once more after activating them.
    /// </summary>
    Task<ProviderProfileEnableResult> EnableCopiesAsync(
        DispatcharrBackendConfig backend,
        ProviderList list,
        IReadOnlyCollection<int> copyChannelIds,
        CancellationToken cancellationToken = default) =>
        throw new NotSupportedException("Enabling copies is not implemented by this service.");

    /// <summary>
    /// Empties a profile only if <paramref name="isUnused"/>, asked while the profile's lock is
    /// held, still returns true.
    /// </summary>
    Task<int> EmptyProfileIfUnusedAsync(
        DispatcharrBackendConfig backend,
        int profileId,
        Func<CancellationToken, Task<bool>> isUnused,
        CancellationToken cancellationToken = default) =>
        throw new NotSupportedException("Emptying unused profiles is not implemented by this service.");
}

/// <summary>
/// <paramref name="EnabledChannelIds"/> are the requested copies that are now in the profile;
/// ids Dispatcharr no longer knows are left out.
/// </summary>
public sealed record ProviderProfileEnableResult(
    int ProfileId,
    bool Created,
    IReadOnlySet<int> EnabledChannelIds);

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
