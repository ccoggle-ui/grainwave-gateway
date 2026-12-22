// SPDX-License-Identifier: AGPL-3.0-or-later

using System.Collections.Frozen;
using Grainwave.LiveGateway.Backends;
using Grainwave.LiveGateway.Catalog;
using Grainwave.Sports;

namespace Grainwave.LiveGateway.Sports;

/// <summary>
/// Merges per-backend raw-catalog classifications from <see cref="SportsChannelClassificationCache"/>
/// into one <see cref="ISportsChannelLinkSource"/> snapshot keyed by encoded sports channel id.
/// Reuses the cached merged dictionary whenever every backend's cache key is unchanged.
/// </summary>
public sealed class GatewaySportsChannelLinkSource : ISportsChannelLinkSource
{
    private readonly IBackendRegistry _backends;
    private readonly IChannelCatalog _catalog;
    private readonly ISportsTeamCatalogProvider _teamCatalogProvider;
    private readonly ISportsChannelOverrideStore _overrideStore;
    private readonly SportsChannelClassificationCache _classificationCache;
    private readonly ITeamarrEventChannelSource? _teamarrSource;
    private readonly object _mergeLock = new();

    private SportsChannelClassificationCacheKey[] _cachedKeys = [];
    private IReadOnlyDictionary<string, SportsChannelClassification> _cachedMerged =
        FrozenDictionary<string, SportsChannelClassification>.Empty;

    public GatewaySportsChannelLinkSource(
        IBackendRegistry backends,
        IChannelCatalog catalog,
        ISportsTeamCatalogProvider teamCatalogProvider,
        ISportsChannelOverrideStore overrideStore,
        SportsChannelClassificationCache classificationCache,
        ITeamarrEventChannelSource? teamarrSource = null)
    {
        ArgumentNullException.ThrowIfNull(backends);
        ArgumentNullException.ThrowIfNull(catalog);
        ArgumentNullException.ThrowIfNull(teamCatalogProvider);
        ArgumentNullException.ThrowIfNull(overrideStore);
        ArgumentNullException.ThrowIfNull(classificationCache);

        _backends = backends;
        _catalog = catalog;
        _teamCatalogProvider = teamCatalogProvider;
        _overrideStore = overrideStore;
        _classificationCache = classificationCache;
        _teamarrSource = teamarrSource;
    }

    /// <inheritdoc />
    public IReadOnlyDictionary<string, SportsChannelClassification> GetClassifications()
    {
        var backends = _backends.GetAll();
        var teamCatalog = _teamCatalogProvider.Current;
        var teamarrIds = SportsChannelClassificationCache.BuildTeamarrChannelSet(_teamarrSource);

        var entries = new List<BackendInput>(backends.Count);
        foreach (var backend in backends)
        {
            var snapshot = _catalog.GetSnapshot(backend.Id);
            if (snapshot is null)
            {
                continue;
            }

            var overrideSnapshot = _overrideStore.GetSnapshot(backend.Id);
            var key = SportsChannelClassificationCache.BuildKey(
                backend.Id,
                snapshot.ETag,
                teamCatalog.Revision,
                overrideSnapshot.Revision,
                teamarrIds);

            entries.Add(new BackendInput(key, snapshot, overrideSnapshot));
        }

        lock (_mergeLock)
        {
            if (KeysMatch(_cachedKeys, entries))
            {
                return _cachedMerged;
            }

            if (entries.Count == 0)
            {
                _cachedKeys = [];
                _cachedMerged = FrozenDictionary<string, SportsChannelClassification>.Empty;
                return _cachedMerged;
            }

            var perBackendResults = new List<ClassifiedChannelsResult>(entries.Count);
            var totalCount = 0;
            var nextKeys = new SportsChannelClassificationCacheKey[entries.Count];

            for (var i = 0; i < entries.Count; i++)
            {
                var entry = entries[i];
                nextKeys[i] = entry.Key;
                var result = _classificationCache.GetOrCompute(
                    entry.Key,
                    entry.Snapshot,
                    teamCatalog,
                    entry.OverrideSnapshot.Overrides,
                    teamarrIds);
                perBackendResults.Add(result);
                totalCount += result.Classifications.Count;
            }

            var merged = new Dictionary<string, SportsChannelClassification>(totalCount, StringComparer.Ordinal);
            for (var i = 0; i < perBackendResults.Count; i++)
            {
                var backendId = nextKeys[i].BackendId;
                foreach (var (channelId, classification) in perBackendResults[i].Classifications)
                {
                    if (!merged.TryAdd(channelId, classification))
                    {
                        throw new InvalidOperationException(
                            $"Duplicate encoded sports channel id '{channelId}' encountered while merging backend '{backendId}'.");
                    }
                }
            }

            _cachedKeys = nextKeys;
            _cachedMerged = merged.Count == 0
                ? FrozenDictionary<string, SportsChannelClassification>.Empty
                : merged.ToFrozenDictionary(StringComparer.Ordinal);
            return _cachedMerged;
        }
    }

    private static bool KeysMatch(
        SportsChannelClassificationCacheKey[] cachedKeys,
        List<BackendInput> current)
    {
        if (cachedKeys.Length != current.Count)
        {
            return false;
        }

        for (var i = 0; i < cachedKeys.Length; i++)
        {
            if (cachedKeys[i] != current[i].Key)
            {
                return false;
            }
        }

        return true;
    }

    private readonly record struct BackendInput(
        SportsChannelClassificationCacheKey Key,
        ChannelCatalogSnapshot Snapshot,
        SportsChannelOverrideSnapshot OverrideSnapshot);
}
