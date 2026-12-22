// SPDX-License-Identifier: AGPL-3.0-or-later
namespace Grainwave.LiveGateway.Catalog;

/// <summary>
/// Raw per-backend channel catalog cache.
/// </summary>
/// <remarks>
/// <para>
/// Raw view (<see cref="GetSnapshot"/> / <see cref="GetSnapshotAsync"/>): consumed by
/// <c>GuideCache</c>, <c>DispatcharrGameGuideSource</c>, <c>TeamarrEventChannelSource</c>,
/// <c>SportsEndpoints</c>, <c>DvrService</c>, stream issuance, and <c>/api/v1/guide</c> /
/// <c>/api/v1/now</c>.
/// </para>
/// <para>
/// Viewer-facing endpoints <c>/api/v1/channels</c> and <c>/api/v1/search</c> pass the raw
/// snapshot through <see cref="IChannelLayoutProjection"/> before returning it.
/// </para>
/// </remarks>
public interface IChannelCatalog
{
    event EventHandler<ChannelCatalogSnapshotChangedEventArgs>? SnapshotChanged;

    ChannelCatalogSnapshot? GetSnapshot(string backendId);

    Task<ChannelCatalogSnapshot?> GetSnapshotAsync(
        string backendId,
        CancellationToken cancellationToken = default);

    Task<CatalogRefreshResult> RefreshBackendAsync(
        string backendId,
        CancellationToken cancellationToken = default);
}
