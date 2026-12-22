// SPDX-License-Identifier: AGPL-3.0-or-later
using Grainwave.LiveGateway.Storage;

namespace Grainwave.LiveGateway.Catalog;

/// <summary>
/// Admin service combining stored per-backend channel group layouts with live raw Dispatcharr
/// groups from <see cref="IChannelCatalog"/>.
/// </summary>
public sealed class ChannelGroupLayoutService : IChannelGroupLayoutService
{
    private readonly IChannelGroupLayoutStore _store;
    private readonly IChannelCatalog _catalog;

    public ChannelGroupLayoutService(
        IChannelGroupLayoutStore store,
        IChannelCatalog catalog)
    {
        _store = store ?? throw new ArgumentNullException(nameof(store));
        _catalog = catalog ?? throw new ArgumentNullException(nameof(catalog));
    }

    public Task<StoredChannelGroupLayout> GetAsync(
        string backendId,
        CancellationToken cancellationToken = default) =>
        _store.GetLayoutAsync(backendId, cancellationToken);

    public async Task<ChannelGroupLayoutEditorState> GetEditorStateAsync(
        string backendId,
        CancellationToken cancellationToken = default)
    {
        var layout = await _store.GetLayoutAsync(backendId, cancellationToken);
        var rawSnapshot = _catalog.GetSnapshot(backendId);
        if (rawSnapshot is null)
        {
            return new ChannelGroupLayoutEditorState(
                layout,
                RawGroups: [],
                CatalogAvailable: false,
                CatalogStale: false);
        }

        return new ChannelGroupLayoutEditorState(
            layout,
            MapRawGroups(rawSnapshot),
            CatalogAvailable: true,
            CatalogStale: rawSnapshot.Stale);
    }

    public IReadOnlyList<RawChannelGroupSummary> ListLiveRawGroups(string backendId)
    {
        var rawSnapshot = _catalog.GetSnapshot(backendId);
        return rawSnapshot is null ? [] : MapRawGroups(rawSnapshot);
    }

    public Task<ChannelGroupLayoutPutResult> PutAsync(
        string backendId,
        ChannelGroupLayoutDocument document,
        long expectedRevision,
        string? actor = null,
        string? reportedActor = null,
        CancellationToken cancellationToken = default) =>
        _store.PutLayoutAsync(
            backendId,
            document,
            expectedRevision,
            GetKnownRawGroupIds(backendId),
            actor,
            reportedActor,
            cancellationToken);

    public Task<ChannelGroupLayoutPutResult> PutAsync(
        string backendId,
        ChannelGroupLayoutDocument document,
        IfMatchCondition ifMatch,
        string? actor = null,
        string? reportedActor = null,
        CancellationToken cancellationToken = default) =>
        _store.PutLayoutAsync(
            backendId,
            document,
            ifMatch,
            GetKnownRawGroupIds(backendId),
            actor,
            reportedActor,
            cancellationToken);

    private IReadOnlySet<int>? GetKnownRawGroupIds(string backendId)
    {
        var rawSnapshot = _catalog.GetSnapshot(backendId);
        if (rawSnapshot is null)
        {
            return null;
        }

        var set = new HashSet<int>(rawSnapshot.Groups.Count);
        foreach (var group in rawSnapshot.Groups)
        {
            set.Add(group.Id);
        }

        return set;
    }

    private static IReadOnlyList<RawChannelGroupSummary> MapRawGroups(ChannelCatalogSnapshot rawSnapshot)
    {
        var list = new RawChannelGroupSummary[rawSnapshot.Groups.Count];
        for (var i = 0; i < rawSnapshot.Groups.Count; i++)
        {
            var g = rawSnapshot.Groups[i];
            list[i] = new RawChannelGroupSummary(g.Id, g.Name, g.Order, g.ChannelCount);
        }

        return list;
    }
}
