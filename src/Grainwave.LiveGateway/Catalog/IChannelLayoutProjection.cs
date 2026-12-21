// SPDX-License-Identifier: AGPL-3.0-or-later
namespace Grainwave.LiveGateway.Catalog;

/// <summary>
/// Projects a raw <see cref="ChannelCatalogSnapshot"/> into the viewer-facing layout.
/// </summary>
/// <remarks>
/// <para>
/// Projected view (<see cref="Project"/>): consumed by viewer-facing catalog endpoints
/// <c>/api/v1/channels</c> and <c>/api/v1/search</c>.
/// </para>
/// <para>
/// Raw view (<see cref="IChannelCatalog.GetSnapshot"/> / <see cref="IChannelCatalog.GetSnapshotAsync"/>):
/// consumed by <c>GuideCache</c>, <c>DispatcharrGameGuideSource</c>,
/// <c>TeamarrEventChannelSource</c>, <c>SportsEndpoints</c>, <c>DvrService</c>, stream issuance,
/// and <c>/api/v1/guide</c> / <c>/api/v1/now</c>.
/// </para>
/// </remarks>
public interface IChannelLayoutProjection
{
    ChannelCatalogSnapshot Project(ChannelCatalogSnapshot raw);
}

/// <summary>
/// No-op projection used until channel group layout rules are implemented; returns the raw
/// snapshot unchanged.
/// </summary>
public sealed class IdentityChannelLayoutProjection : IChannelLayoutProjection
{
    /// <inheritdoc />
    public ChannelCatalogSnapshot Project(ChannelCatalogSnapshot raw)
    {
        ArgumentNullException.ThrowIfNull(raw);
        return raw;
    }
}
