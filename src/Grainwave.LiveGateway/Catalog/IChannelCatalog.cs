// SPDX-License-Identifier: AGPL-3.0-or-later
namespace Grainwave.LiveGateway.Catalog;

public interface IChannelCatalog
{
    ChannelCatalogSnapshot? GetSnapshot(string backendId);

    Task<ChannelCatalogSnapshot?> GetSnapshotAsync(
        string backendId,
        CancellationToken cancellationToken = default);

    Task<CatalogRefreshResult> RefreshBackendAsync(
        string backendId,
        CancellationToken cancellationToken = default);
}
