// SPDX-License-Identifier: AGPL-3.0-or-later
namespace Grainwave.LiveGateway.Catalog;

/// <summary>
/// Validates and normalizes <see cref="ChannelGroupLayoutDocument"/> instances prior to persistence.
/// </summary>
public static class ChannelGroupLayoutValidator
{
    public sealed record ValidationResult(
        ChannelGroupLayoutDocument? Document,
        IReadOnlyList<string> Errors)
    {
        public bool IsValid => Errors.Count == 0 && Document is not null;
    }

    public static ValidationResult ValidateAndNormalize(
        ChannelGroupLayoutDocument? document,
        IReadOnlySet<int>? knownRawGroupIds = null,
        IReadOnlySet<int>? preservedPositiveTargets = null)
    {
        if (document is null)
        {
            return new ValidationResult(null, ["Layout document is required."]);
        }

        var errors = new List<string>();
        var rawGroups = document.Groups ?? [];
        var rawMergedGroups = document.MergedGroups ?? [];
        var rawNameRules = document.NameRules ?? [];

        var usedPositions = new HashSet<int>();
        var mergedIds = new HashSet<int>();
        var normalizedMergedGroups = new List<MergedChannelGroup>(rawMergedGroups.Count);

        for (var i = 0; i < rawMergedGroups.Count; i++)
        {
            var merged = rawMergedGroups[i];
            if (merged is null)
            {
                errors.Add($"mergedGroups[{i}] cannot be null.");
                continue;
            }

            if (merged.Id is int id)
            {
                if (id >= 0)
                {
                    errors.Add($"mergedGroups[{i}].id must be negative when specified (got {id}).");
                }
                else if (!mergedIds.Add(id))
                {
                    errors.Add($"Duplicate merged group id {id}.");
                }
            }

            var trimmedName = merged.Name?.Trim();
            if (string.IsNullOrEmpty(trimmedName))
            {
                errors.Add($"mergedGroups[{i}].name must be non-empty.");
                trimmedName = string.Empty;
            }

            if (merged.Position is int pos)
            {
                if (pos < 0)
                {
                    errors.Add($"mergedGroups[{i}].position must be non-negative (got {pos}).");
                }
                else if (!usedPositions.Add(pos))
                {
                    errors.Add($"Duplicate position {pos}.");
                }
            }

            normalizedMergedGroups.Add(new MergedChannelGroup(
                merged.Id,
                trimmedName,
                merged.Position,
                merged.SportsOnly));
        }

        var seenGroupIds = new HashSet<int>();
        var mergeTargetByGroupId = new Dictionary<int, int>();
        var normalizedGroups = new List<ChannelGroupOverride>(rawGroups.Count);

        for (var i = 0; i < rawGroups.Count; i++)
        {
            var group = rawGroups[i];
            if (group is null)
            {
                errors.Add($"groups[{i}] cannot be null.");
                continue;
            }

            if (group.GroupId <= 0)
            {
                errors.Add($"groups[{i}].groupId must be positive (got {group.GroupId}).");
            }
            else if (!seenGroupIds.Add(group.GroupId))
            {
                errors.Add($"Duplicate group override for groupId {group.GroupId}.");
            }

            string? trimmedDisplayName = null;
            if (group.DisplayName is not null)
            {
                trimmedDisplayName = group.DisplayName.Trim();
                if (trimmedDisplayName.Length == 0)
                {
                    errors.Add($"groups[{i}].displayName must be non-empty when specified.");
                }
            }

            if (group.Position is int pos)
            {
                if (pos < 0)
                {
                    errors.Add($"groups[{i}].position must be non-negative (got {pos}).");
                }
                else if (!usedPositions.Add(pos))
                {
                    errors.Add($"Duplicate position {pos}.");
                }
            }

            if (group.MergeTargetId is int target)
            {
                if (target == 0)
                {
                    errors.Add($"groups[{i}].mergeTargetId cannot be 0.");
                }
                else if (target == group.GroupId)
                {
                    errors.Add($"Group {group.GroupId} cannot merge into itself.");
                }
                else if (target < 0)
                {
                    if (!mergedIds.Contains(target))
                    {
                        errors.Add($"groups[{i}].mergeTargetId references unknown merged group {target}.");
                    }
                }
                else if (!IsKnownPositiveTarget(target, knownRawGroupIds, preservedPositiveTargets))
                {
                    errors.Add($"groups[{i}].mergeTargetId references unknown group {target}.");
                }

                if (group.GroupId > 0 && target != 0)
                {
                    mergeTargetByGroupId[group.GroupId] = target;
                }
            }

            normalizedGroups.Add(new ChannelGroupOverride(
                group.GroupId,
                trimmedDisplayName,
                group.Position,
                group.MergeTargetId,
                group.SportsOnly));
        }

        // Detect cycles and merge chains across Dispatcharr group overrides.
        foreach (var (sourceId, targetId) in mergeTargetByGroupId)
        {
            if (targetId <= 0 || targetId == sourceId)
            {
                continue;
            }

            if (!mergeTargetByGroupId.ContainsKey(targetId))
            {
                continue;
            }

            var visited = new HashSet<int> { sourceId };
            var cursor = targetId;
            var isCycle = false;

            while (cursor > 0 && mergeTargetByGroupId.TryGetValue(cursor, out var next))
            {
                if (!visited.Add(cursor))
                {
                    isCycle = true;
                    break;
                }

                if (next == sourceId)
                {
                    isCycle = true;
                    break;
                }

                cursor = next;
            }

            if (isCycle)
            {
                errors.Add($"Merge cycle detected involving group {sourceId}.");
            }
            else
            {
                errors.Add(
                    $"Merge chain detected: group {sourceId} merges into group {targetId}, which is itself merged.");
            }
        }

        var normalizedNameRules = new List<ChannelGroupNameRule>(rawNameRules.Count);
        for (var i = 0; i < rawNameRules.Count; i++)
        {
            var rule = rawNameRules[i];
            if (rule is null)
            {
                errors.Add($"nameRules[{i}] cannot be null.");
                continue;
            }

            string normalizedMatch;
            if (string.Equals(rule.Match, ChannelGroupNameRuleMatchTypes.Prefix, StringComparison.OrdinalIgnoreCase))
            {
                normalizedMatch = ChannelGroupNameRuleMatchTypes.Prefix;
            }
            else if (string.Equals(rule.Match, ChannelGroupNameRuleMatchTypes.Exact, StringComparison.OrdinalIgnoreCase))
            {
                normalizedMatch = ChannelGroupNameRuleMatchTypes.Exact;
            }
            else
            {
                errors.Add($"nameRules[{i}].match must be 'prefix' or 'exact'.");
                normalizedMatch = rule.Match ?? string.Empty;
            }

            // Preserve intentional trailing/leading characters (e.g. "Live Sports | "),
            // while rejecting null, empty, or whitespace-only patterns.
            if (string.IsNullOrWhiteSpace(rule.Pattern))
            {
                errors.Add($"nameRules[{i}].pattern must be non-empty.");
            }

            var target = rule.MergeTargetId;
            if (target == 0)
            {
                errors.Add($"nameRules[{i}].mergeTargetId cannot be 0.");
            }
            else if (target < 0)
            {
                if (!mergedIds.Contains(target))
                {
                    errors.Add($"nameRules[{i}].mergeTargetId references unknown merged group {target}.");
                }
            }
            else
            {
                if (!IsKnownPositiveTarget(target, knownRawGroupIds, preservedPositiveTargets))
                {
                    errors.Add($"nameRules[{i}].mergeTargetId references unknown group {target}.");
                }

                if (mergeTargetByGroupId.ContainsKey(target))
                {
                    errors.Add(
                        $"Merge chain detected: nameRules[{i}] targets group {target}, which is itself merged.");
                }
            }

            normalizedNameRules.Add(new ChannelGroupNameRule(
                normalizedMatch,
                rule.Pattern ?? string.Empty,
                rule.MergeTargetId));
        }

        if (errors.Count > 0)
        {
            return new ValidationResult(null, errors);
        }

        return new ValidationResult(
            new ChannelGroupLayoutDocument(normalizedGroups, normalizedMergedGroups, normalizedNameRules),
            []);
    }

    private static bool IsKnownPositiveTarget(
        int targetId,
        IReadOnlySet<int>? knownRawGroupIds,
        IReadOnlySet<int>? preservedPositiveTargets)
    {
        if (knownRawGroupIds is null)
        {
            return true;
        }

        return knownRawGroupIds.Contains(targetId)
            || (preservedPositiveTargets is not null && preservedPositiveTargets.Contains(targetId));
    }
}
