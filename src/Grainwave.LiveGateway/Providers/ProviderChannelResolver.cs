// SPDX-License-Identifier: AGPL-3.0-or-later
using System.Collections.Frozen;
using System.Collections.Immutable;
using Grainwave.LiveGateway.Backends;
using Grainwave.LiveGateway.Provisioning;

namespace Grainwave.LiveGateway.Providers;

/// <summary>
/// Pure channel resolver implementing Design 5: filters and orders a channel's streams
/// against a backend's configured providers and a user's effective provider list.
/// </summary>
public static class ProviderChannelResolver
{
    public const int TeamarrChannelNumberMin = 7000;
    public const int TeamarrChannelNumberMax = 7999;

    public static bool IsTeamarrChannelNumber(double? channelNumber) =>
        channelNumber is >= TeamarrChannelNumberMin and < TeamarrChannelNumberMax + 1;

    /// <summary>
    /// Reports whether <paramref name="channel"/> contains any stream whose M3U account is
    /// not allowed by <paramref name="effectiveList"/> on <paramref name="backendProviders"/>.
    /// Reordering streams or adding another allowed stream returns <see langword="false"/>.
    /// </summary>
    public static bool HasDisallowedStream(
        ProviderList effectiveList,
        IReadOnlyList<DispatcharrProviderConfig>? backendProviders,
        ChannelStreamsEntry channel)
    {
        ArgumentNullException.ThrowIfNull(effectiveList);
        ArgumentNullException.ThrowIfNull(channel);

        if (!TryBuildAccountPriorityMap(backendProviders, effectiveList, out var accountPriority))
        {
            return true;
        }

        return HasDisallowedStream(channel, accountPriority);
    }

    internal static bool HasDisallowedStream(
        ChannelStreamsEntry channel,
        IReadOnlyDictionary<int, int> accountPriority)
    {
        var streams = channel.Streams;
        if (streams.IsDefaultOrEmpty)
        {
            return false;
        }

        for (var i = 0; i < streams.Length; i++)
        {
            var accountId = streams[i].M3uAccountId;
            if (accountId is null || !accountPriority.ContainsKey(accountId.Value))
            {
                return true;
            }
        }

        return false;
    }

    /// <summary>
    /// Resolves one channel against a stream-index snapshot.
    /// Returns <see cref="ProviderChannelResolution.TemporarilyUnavailable"/> when a limited
    /// list cannot be evaluated because <paramref name="snapshot"/> is unavailable.
    /// </summary>
    public static ProviderChannelResolution Resolve(
        ProviderList? effectiveList,
        IReadOnlyList<DispatcharrProviderConfig>? backendProviders,
        ChannelStreamIndexSnapshot? snapshot,
        int sourceChannelId,
        ProviderCopyIndex? activeCopies = null)
    {
        if (effectiveList is null)
        {
            return ProviderChannelResolution.Source(sourceChannelId);
        }

        if (!TryBuildAccountPriorityMap(backendProviders, effectiveList, out var accountPriority))
        {
            return ProviderChannelResolution.Denied;
        }

        if (snapshot is null)
        {
            return ProviderChannelResolution.TemporarilyUnavailable;
        }

        if (!snapshot.Channels.TryGetValue(sourceChannelId, out var channel))
        {
            return ProviderChannelResolution.Denied;
        }

        return ResolveEvaluated(
            EvaluateChannel(channel, accountPriority),
            sourceChannelId,
            activeCopies ?? ProviderCopyIndex.Empty);
    }

    /// <summary>
    /// Resolves one channel directly from its stream entry (for example from a fresh
    /// single-channel read). A null <paramref name="channel"/> means the channel does not exist
    /// and resolves to <see cref="ProviderChannelResolution.Denied"/>.
    /// </summary>
    public static ProviderChannelResolution Resolve(
        ProviderList? effectiveList,
        IReadOnlyList<DispatcharrProviderConfig>? backendProviders,
        ChannelStreamsEntry? channel,
        int sourceChannelId,
        ProviderCopyIndex? activeCopies = null)
    {
        if (effectiveList is null)
        {
            return ProviderChannelResolution.Source(sourceChannelId);
        }

        if (!TryBuildAccountPriorityMap(backendProviders, effectiveList, out var accountPriority))
        {
            return ProviderChannelResolution.Denied;
        }

        if (channel is null)
        {
            return ProviderChannelResolution.Denied;
        }

        return ResolveEvaluated(
            EvaluateChannel(channel, accountPriority),
            sourceChannelId,
            activeCopies ?? ProviderCopyIndex.Empty);
    }

    /// <summary>
    /// Computes the set of all source channel ids allowed by <paramref name="effectiveList"/>
    /// against one stream-index snapshot and active copy index.
    /// </summary>
    public static FrozenSet<int> GetAllowedSourceChannelIds(
        IReadOnlyList<DispatcharrProviderConfig>? backendProviders,
        ProviderList effectiveList,
        ChannelStreamIndexSnapshot? snapshot,
        ProviderCopyIndex? activeCopies = null)
    {
        ArgumentNullException.ThrowIfNull(effectiveList);

        if (snapshot is null
            || !TryBuildAccountPriorityMap(backendProviders, effectiveList, out var accountPriority))
        {
            return FrozenSet<int>.Empty;
        }

        var copies = activeCopies ?? ProviderCopyIndex.Empty;
        HashSet<int>? allowed = null;

        foreach (var (sourceChannelId, channel) in snapshot.Channels)
        {
            var resolution = ResolveEvaluated(EvaluateChannel(channel, accountPriority), sourceChannelId, copies);
            if (resolution.IsAllowed)
            {
                allowed ??= [];
                allowed.Add(sourceChannelId);
            }
        }

        return allowed is null ? FrozenSet<int>.Empty : allowed.ToFrozenSet();
    }

    /// <summary>
    /// Computes the set of all Dispatcharr upstream channel ids (sources that resolve to
    /// themselves plus active copy channel ids) allowed by <paramref name="effectiveList"/>
    /// against one stream-index snapshot and active copy index.
    /// </summary>
    public static FrozenSet<int> GetAllowedUpstreamChannelIds(
        IReadOnlyList<DispatcharrProviderConfig>? backendProviders,
        ProviderList effectiveList,
        ChannelStreamIndexSnapshot? snapshot,
        ProviderCopyIndex? activeCopies = null)
    {
        ArgumentNullException.ThrowIfNull(effectiveList);

        if (snapshot is null
            || !TryBuildAccountPriorityMap(backendProviders, effectiveList, out var accountPriority))
        {
            return FrozenSet<int>.Empty;
        }

        var copies = activeCopies ?? ProviderCopyIndex.Empty;
        HashSet<int>? allowed = null;

        foreach (var (sourceChannelId, channel) in snapshot.Channels)
        {
            var resolution = ResolveEvaluated(EvaluateChannel(channel, accountPriority), sourceChannelId, copies);
            if (resolution.IsAllowed && resolution.UpstreamChannelId is int upstreamChannelId)
            {
                allowed ??= [];
                allowed.Add(upstreamChannelId);
            }
        }

        return allowed is null ? FrozenSet<int>.Empty : allowed.ToFrozenSet();
    }

    /// <summary>
    /// Computes the copies required for <paramref name="effectiveList"/> across one snapshot:
    /// every channel that has at least one allowed stream and cannot resolve directly to the
    /// source (because streams were filtered/reordered or the channel is 7000-7999).
    /// </summary>
    public static IReadOnlyList<WantedProviderCopy> GetWantedCopies(
        IReadOnlyList<DispatcharrProviderConfig>? backendProviders,
        ProviderList? effectiveList,
        ChannelStreamIndexSnapshot? snapshot)
    {
        if (effectiveList is null
            || snapshot is null
            || !TryBuildAccountPriorityMap(backendProviders, effectiveList, out var accountPriority))
        {
            return [];
        }

        var wanted = new List<WantedProviderCopy>();
        foreach (var (sourceChannelId, channel) in snapshot.Channels)
        {
            var evaluation = EvaluateChannel(channel, accountPriority);
            if (evaluation.Kind == ChannelEvaluationKind.RequiresCopy)
            {
                wanted.Add(new WantedProviderCopy(
                    sourceChannelId,
                    evaluation.StreamKey!,
                    evaluation.OrderedStreamIds));
            }
        }

        wanted.Sort(static (left, right) => left.SourceChannelId.CompareTo(right.SourceChannelId));
        return wanted;
    }

    internal static bool TryBuildAccountPriorityMap(
        IReadOnlyList<DispatcharrProviderConfig>? backendProviders,
        ProviderList effectiveList,
        out Dictionary<int, int> accountPriority)
    {
        accountPriority = [];
        if (effectiveList.AllowsNothing || backendProviders is null || backendProviders.Count == 0)
        {
            return false;
        }

        var providersById = new Dictionary<string, DispatcharrProviderConfig>(
            backendProviders.Count,
            StringComparer.Ordinal);
        foreach (var provider in backendProviders)
        {
            providersById[provider.Id] = provider;
        }

        for (var listPosition = 0; listPosition < effectiveList.Ids.Count; listPosition++)
        {
            var providerId = effectiveList.Ids[listPosition];
            if (!providersById.TryGetValue(providerId, out var provider))
            {
                // Unknown ids in a list that also names known providers are ignored.
                continue;
            }

            foreach (var accountId in provider.M3uAccountIds)
            {
                accountPriority.TryAdd(accountId, listPosition);
            }
        }

        return accountPriority.Count > 0;
    }

    internal static ChannelEvaluation EvaluateChannel(
        ChannelStreamsEntry channel,
        IReadOnlyDictionary<int, int> accountPriority)
    {
        var sourceStreams = channel.Streams;
        if (sourceStreams.IsDefaultOrEmpty)
        {
            return ChannelEvaluation.NoAllowedStreams;
        }

        List<AllowedStreamCandidate>? allowed = null;
        for (var sourceIndex = 0; sourceIndex < sourceStreams.Length; sourceIndex++)
        {
            var stream = sourceStreams[sourceIndex];
            if (stream.M3uAccountId is int accountId
                && accountPriority.TryGetValue(accountId, out var listPosition))
            {
                allowed ??= new List<AllowedStreamCandidate>(sourceStreams.Length);
                allowed.Add(new AllowedStreamCandidate(stream.StreamId, listPosition, sourceIndex));
            }
        }

        if (allowed is null || allowed.Count == 0)
        {
            return ChannelEvaluation.NoAllowedStreams;
        }

        if (allowed.Count > 1)
        {
            allowed.Sort(static (left, right) =>
            {
                var posCompare = left.ListPosition.CompareTo(right.ListPosition);
                return posCompare != 0 ? posCompare : left.SourceIndex.CompareTo(right.SourceIndex);
            });
        }

        var matchesSourceOrder = allowed.Count == sourceStreams.Length;
        if (matchesSourceOrder)
        {
            for (var i = 0; i < allowed.Count; i++)
            {
                if (allowed[i].StreamId != sourceStreams[i].StreamId)
                {
                    matchesSourceOrder = false;
                    break;
                }
            }
        }

        if (matchesSourceOrder && !IsTeamarrChannelNumber(channel.ChannelNumber))
        {
            return ChannelEvaluation.UseSource;
        }

        var orderedIdsBuilder = ImmutableArray.CreateBuilder<int>(allowed.Count);
        for (var i = 0; i < allowed.Count; i++)
        {
            orderedIdsBuilder.Add(allowed[i].StreamId);
        }

        var orderedIds = orderedIdsBuilder.MoveToImmutable();
        var streamKey = ProviderStreamKey.Format(orderedIds.AsSpan());
        return ChannelEvaluation.Copy(streamKey, orderedIds);
    }

    private static ProviderChannelResolution ResolveEvaluated(
        ChannelEvaluation evaluation,
        int sourceChannelId,
        ProviderCopyIndex activeCopies) =>
        evaluation.Kind switch
        {
            ChannelEvaluationKind.UseSource => ProviderChannelResolution.Source(sourceChannelId),
            ChannelEvaluationKind.RequiresCopy =>
                activeCopies.TryGetCopyChannelId(sourceChannelId, evaluation.StreamKey!, out var copyChannelId)
                    ? ProviderChannelResolution.Copy(copyChannelId, evaluation.StreamKey!)
                    : ProviderChannelResolution.DeniedUntilCopied,
            _ => ProviderChannelResolution.Denied,
        };

    internal enum ChannelEvaluationKind
    {
        NoAllowedStreams,
        UseSource,
        RequiresCopy,
    }

    internal readonly record struct ChannelEvaluation(
        ChannelEvaluationKind Kind,
        string? StreamKey,
        ImmutableArray<int> OrderedStreamIds)
    {
        public static ChannelEvaluation NoAllowedStreams =>
            new(ChannelEvaluationKind.NoAllowedStreams, null, ImmutableArray<int>.Empty);

        public static ChannelEvaluation UseSource =>
            new(ChannelEvaluationKind.UseSource, null, ImmutableArray<int>.Empty);

        public static ChannelEvaluation Copy(string streamKey, ImmutableArray<int> orderedStreamIds) =>
            new(ChannelEvaluationKind.RequiresCopy, streamKey, orderedStreamIds);
    }

    private readonly record struct AllowedStreamCandidate(
        int StreamId,
        int ListPosition,
        int SourceIndex);
}
