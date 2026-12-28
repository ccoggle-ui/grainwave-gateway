// SPDX-License-Identifier: AGPL-3.0-or-later
using Grainwave.LiveGateway.Backends;

namespace Grainwave.LiveGateway.Providers;

/// <summary>
/// Resolves Dispatcharr upstream channel ids and allowed source channel sets against a
/// user's effective provider list.
/// </summary>
public interface IProviderChannelResolver
{
    Task<ProviderChannelResolution> ResolveFromSnapshotAsync(
        string backendId,
        ProviderList? effectiveList,
        int sourceChannelId,
        CancellationToken cancellationToken = default);

    Task<ProviderChannelResolution> ResolveFreshAsync(
        string backendId,
        ProviderList? effectiveList,
        int sourceChannelId,
        CancellationToken cancellationToken = default);

    Task<AllowedSourceChannels> GetAllowedSourceChannelsAsync(
        string backendId,
        ProviderList effectiveList,
        CancellationToken cancellationToken = default);

    Task<IReadOnlyList<WantedProviderCopy>> GetWantedCopiesAsync(
        string backendId,
        ProviderList effectiveList,
        CancellationToken cancellationToken = default);
}
