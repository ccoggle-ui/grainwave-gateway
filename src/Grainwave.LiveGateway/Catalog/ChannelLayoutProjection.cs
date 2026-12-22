// SPDX-License-Identifier: AGPL-3.0-or-later
using System.Buffers.Binary;
using System.Collections.Concurrent;
using System.Collections.Immutable;
using System.Security.Cryptography;
using System.Text;

namespace Grainwave.LiveGateway.Catalog;

/// <summary>
/// Projects a raw <see cref="ChannelCatalogSnapshot"/> using the per-backend channel group layout
/// (renames, explicit ordering, merged synthetic groups, name rules, and <c>sportsOnly</c> flags)
/// and caches projected snapshots by <c>(backend, raw snapshot ETag, layout revision)</c>.
/// </summary>
public sealed class ChannelLayoutProjection : IChannelLayoutProjection
{
    private readonly IChannelGroupLayoutStore? _layoutStore;
    private readonly ConcurrentDictionary<string, CachedProjection> _cache = new(StringComparer.Ordinal);

    public ChannelLayoutProjection(IChannelGroupLayoutStore? layoutStore = null)
    {
        _layoutStore = layoutStore;
    }

    public ChannelCatalogSnapshot Project(ChannelCatalogSnapshot raw)
    {
        ArgumentNullException.ThrowIfNull(raw);

        if (_layoutStore is null)
        {
            return raw;
        }

        var layout = _layoutStore.GetLayoutSnapshot(raw.BackendId);
        if (_cache.TryGetValue(raw.BackendId, out var cached)
            && cached.LayoutRevision == layout.Revision
            && string.Equals(cached.RawETag, raw.ETag, StringComparison.Ordinal))
        {
            if (cached.Snapshot.Stale == raw.Stale
                && cached.Snapshot.RefreshedAtUtc == raw.RefreshedAtUtc)
            {
                return cached.Snapshot;
            }

            var refreshed = new ChannelCatalogSnapshot(
                cached.Snapshot.BackendId,
                cached.Snapshot.ETag,
                raw.RefreshedAtUtc,
                raw.Stale,
                cached.Snapshot.Groups,
                cached.Snapshot.Channels);
            _cache[raw.BackendId] = new CachedProjection(raw.ETag, layout.Revision, refreshed);
            return refreshed;
        }

        var projected = ProjectCore(raw, layout.Document, layout.Revision);
        _cache[raw.BackendId] = new CachedProjection(raw.ETag, layout.Revision, projected);
        return projected;
    }

    internal static string ComputeProjectedETag(string rawETag, long layoutRevision)
    {
        if (layoutRevision == 0)
        {
            return rawETag;
        }

        using var hasher = IncrementalHash.CreateHash(HashAlgorithmName.SHA1);
        WriteLengthPrefixedString(hasher, "channel-layout-v1");
        WriteLengthPrefixedString(hasher, rawETag);

        Span<byte> revBuf = stackalloc byte[sizeof(long)];
        BinaryPrimitives.WriteInt64LittleEndian(revBuf, layoutRevision);
        hasher.AppendData(revBuf);

        Span<byte> digest = stackalloc byte[SHA1.HashSizeInBytes];
        hasher.GetHashAndReset(digest);
        return Convert.ToHexStringLower(digest);
    }

    private static ChannelCatalogSnapshot ProjectCore(
        ChannelCatalogSnapshot raw,
        ChannelGroupLayoutDocument layout,
        long layoutRevision)
    {
        if (layout.IsEmpty)
        {
            if (layoutRevision == 0)
            {
                return raw;
            }

            return new ChannelCatalogSnapshot(
                raw.BackendId,
                ComputeProjectedETag(raw.ETag, layoutRevision),
                raw.RefreshedAtUtc,
                raw.Stale,
                raw.Groups,
                raw.Channels);
        }

        var rawGroupsById = new Dictionary<int, CatalogGroup>(raw.Groups.Count);
        foreach (var rawGroup in raw.Groups)
        {
            rawGroupsById[rawGroup.Id] = rawGroup;
        }

        var overridesById = new Dictionary<int, ChannelGroupOverride>(layout.Groups.Count);
        foreach (var ov in layout.Groups)
        {
            overridesById[ov.GroupId] = ov;
        }

        var protectedTargets = CollectProtectedTargets(layout);

        var mergedById = new Dictionary<int, (MergedChannelGroup Group, int DeclarationIndex)>(layout.MergedGroups.Count);
        for (var i = 0; i < layout.MergedGroups.Count; i++)
        {
            var merged = layout.MergedGroups[i];
            if (merged.Id is int id && id < 0)
            {
                mergedById[id] = (merged, i);
            }
        }

        var rawToEffectiveGroupId = new Dictionary<int, int>(raw.Groups.Count);
        var minRawOrderByEffectiveId = new Dictionary<int, int>();
        var activeMergeTargets = new HashSet<int>();

        foreach (var rawGroup in raw.Groups)
        {
            var effectiveId = ResolveEffectiveGroupId(
                rawGroup.Id,
                rawGroup.Name,
                overridesById,
                mergedById,
                protectedTargets,
                layout.NameRules);

            rawToEffectiveGroupId[rawGroup.Id] = effectiveId;
            if (effectiveId != rawGroup.Id)
            {
                activeMergeTargets.Add(effectiveId);
            }

            if (!minRawOrderByEffectiveId.TryGetValue(effectiveId, out var existingMin)
                || rawGroup.Order < existingMin)
            {
                minRawOrderByEffectiveId[effectiveId] = rawGroup.Order;
            }
        }

        var projectedChannelsBuilder = ImmutableArray.CreateBuilder<CatalogChannel>(raw.Channels.Count);
        var channelCountsByGroup = new Dictionary<int, int>();

        foreach (var channel in raw.Channels)
        {
            if (channel.GroupId == 0)
            {
                projectedChannelsBuilder.Add(channel);
                continue;
            }

            int targetGroupId;
            if (rawToEffectiveGroupId.TryGetValue(channel.GroupId, out var mappedId))
            {
                targetGroupId = mappedId;
            }
            else if (overridesById.TryGetValue(channel.GroupId, out var orphanOverride)
                && orphanOverride.MergeTargetId is int orphanTarget
                && IsValidRuntimeTarget(orphanTarget, mergedById)
                && orphanTarget != channel.GroupId)
            {
                targetGroupId = orphanTarget;
                activeMergeTargets.Add(orphanTarget);
            }
            else
            {
                targetGroupId = channel.GroupId;
            }

            projectedChannelsBuilder.Add(
                targetGroupId == channel.GroupId
                    ? channel
                    : channel with { GroupId = targetGroupId });

            channelCountsByGroup[targetGroupId] = channelCountsByGroup.GetValueOrDefault(targetGroupId) + 1;
        }

        var candidates = new List<ProjectedGroupCandidate>(channelCountsByGroup.Count);
        foreach (var (groupId, count) in channelCountsByGroup)
        {
            if (count <= 0)
            {
                continue;
            }

            if (groupId < 0)
            {
                if (!mergedById.TryGetValue(groupId, out var mergedInfo))
                {
                    continue;
                }

                candidates.Add(new ProjectedGroupCandidate(
                    Id: groupId,
                    Name: mergedInfo.Group.Name,
                    ChannelCount: count,
                    SportsOnly: mergedInfo.Group.SportsOnly,
                    Position: mergedInfo.Group.Position,
                    UnpositionedOrder: minRawOrderByEffectiveId.GetValueOrDefault(groupId, int.MaxValue),
                    IsMerged: true,
                    TieBreaker: mergedInfo.DeclarationIndex));
            }
            else
            {
                var hasRaw = rawGroupsById.TryGetValue(groupId, out var rawGroup);
                if (!hasRaw && !activeMergeTargets.Contains(groupId))
                {
                    // Preserve raw behavior for channels whose group id was never in raw.Groups.
                    continue;
                }

                overridesById.TryGetValue(groupId, out var ov);
                var displayName = ov?.DisplayName
                    ?? (hasRaw ? rawGroup!.Name : $"Group {groupId}");
                var unpositionedOrder = hasRaw
                    ? rawGroup!.Order
                    : minRawOrderByEffectiveId.GetValueOrDefault(groupId, int.MaxValue);

                candidates.Add(new ProjectedGroupCandidate(
                    Id: groupId,
                    Name: displayName,
                    ChannelCount: count,
                    SportsOnly: ov?.SportsOnly ?? false,
                    Position: ov?.Position,
                    UnpositionedOrder: unpositionedOrder,
                    IsMerged: false,
                    TieBreaker: groupId));
            }
        }

        candidates.Sort(static (left, right) =>
        {
            var leftPositioned = left.Position.HasValue;
            var rightPositioned = right.Position.HasValue;
            if (leftPositioned != rightPositioned)
            {
                return leftPositioned ? -1 : 1;
            }

            if (leftPositioned)
            {
                var posCompare = left.Position!.Value.CompareTo(right.Position!.Value);
                if (posCompare != 0)
                {
                    return posCompare;
                }
            }

            var rawOrderCompare = left.UnpositionedOrder.CompareTo(right.UnpositionedOrder);
            if (rawOrderCompare != 0)
            {
                return rawOrderCompare;
            }

            var mergedCompare = left.IsMerged.CompareTo(right.IsMerged);
            return mergedCompare != 0
                ? mergedCompare
                : left.TieBreaker.CompareTo(right.TieBreaker);
        });

        var projectedGroupsBuilder = ImmutableArray.CreateBuilder<CatalogGroup>(candidates.Count);
        for (var i = 0; i < candidates.Count; i++)
        {
            var c = candidates[i];
            projectedGroupsBuilder.Add(new CatalogGroup(
                c.Id,
                c.Name,
                Order: i,
                ChannelCount: c.ChannelCount,
                SportsOnly: c.SportsOnly));
        }

        return new ChannelCatalogSnapshot(
            raw.BackendId,
            ComputeProjectedETag(raw.ETag, layoutRevision),
            raw.RefreshedAtUtc,
            raw.Stale,
            projectedGroupsBuilder.ToImmutable(),
            projectedChannelsBuilder.ToImmutable());
    }

    internal static HashSet<int> CollectProtectedTargets(ChannelGroupLayoutDocument layout)
    {
        var protectedTargets = new HashSet<int>();
        foreach (var ov in layout.Groups)
        {
            if (ov.MergeTargetId is int target && target > 0 && target != ov.GroupId)
            {
                protectedTargets.Add(target);
            }
        }

        foreach (var rule in layout.NameRules)
        {
            if (rule.MergeTargetId > 0 && IsValidNameRule(rule))
            {
                protectedTargets.Add(rule.MergeTargetId);
            }
        }

        return protectedTargets;
    }

    internal static int ResolveEffectiveGroupId<TMerged>(
        int rawGroupId,
        string rawGroupName,
        IReadOnlyDictionary<int, ChannelGroupOverride> overridesById,
        IReadOnlyDictionary<int, TMerged> mergedById,
        IReadOnlySet<int> protectedTargets,
        IReadOnlyList<ChannelGroupNameRule> nameRules)
    {
        if (overridesById.TryGetValue(rawGroupId, out var ov)
            && ov.MergeTargetId is int explicitTarget
            && explicitTarget != rawGroupId
            && IsValidRuntimeTarget(explicitTarget, mergedById))
        {
            return explicitTarget;
        }

        // Do not let a name rule merge away a group targeted by an explicit override or name rule.
        if (protectedTargets.Contains(rawGroupId))
        {
            return rawGroupId;
        }

        for (var i = 0; i < nameRules.Count; i++)
        {
            var rule = nameRules[i];
            if (!MatchesRule(rawGroupName, rule))
            {
                continue;
            }

            if (rule.MergeTargetId != rawGroupId
                && IsValidRuntimeTarget(rule.MergeTargetId, mergedById))
            {
                return rule.MergeTargetId;
            }
        }

        return rawGroupId;
    }

    private static bool IsValidNameRule(ChannelGroupNameRule rule) =>
        !string.IsNullOrWhiteSpace(rule.Pattern)
        && (string.Equals(rule.Match, ChannelGroupNameRuleMatchTypes.Exact, StringComparison.OrdinalIgnoreCase)
            || string.Equals(rule.Match, ChannelGroupNameRuleMatchTypes.Prefix, StringComparison.OrdinalIgnoreCase));

    private static bool MatchesRule(string groupName, ChannelGroupNameRule rule)
    {
        if (string.Equals(rule.Match, ChannelGroupNameRuleMatchTypes.Exact, StringComparison.OrdinalIgnoreCase))
        {
            return string.Equals(groupName, rule.Pattern, StringComparison.OrdinalIgnoreCase);
        }

        if (string.Equals(rule.Match, ChannelGroupNameRuleMatchTypes.Prefix, StringComparison.OrdinalIgnoreCase))
        {
            return groupName.StartsWith(rule.Pattern, StringComparison.OrdinalIgnoreCase);
        }

        return false;
    }

    private static bool IsValidRuntimeTarget<TMerged>(
        int targetId,
        IReadOnlyDictionary<int, TMerged> mergedById) =>
        targetId > 0 || (targetId < 0 && mergedById.ContainsKey(targetId));

    private static void WriteLengthPrefixedString(IncrementalHash hasher, string value)
    {
        var bytes = Encoding.UTF8.GetBytes(value);
        Span<byte> lenBuf = stackalloc byte[sizeof(int)];
        BinaryPrimitives.WriteInt32LittleEndian(lenBuf, bytes.Length);
        hasher.AppendData(lenBuf);
        hasher.AppendData(bytes);
    }

    private sealed record CachedProjection(
        string RawETag,
        long LayoutRevision,
        ChannelCatalogSnapshot Snapshot);

    private readonly record struct ProjectedGroupCandidate(
        int Id,
        string Name,
        int ChannelCount,
        bool SportsOnly,
        int? Position,
        int UnpositionedOrder,
        bool IsMerged,
        int TieBreaker);
}
