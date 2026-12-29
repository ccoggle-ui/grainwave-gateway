// SPDX-License-Identifier: AGPL-3.0-or-later
using System.Collections.Concurrent;
using System.Collections.Immutable;
using System.Text.Json;
using Grainwave.LiveGateway.Backends;
using Grainwave.LiveGateway.Provisioning;
using Grainwave.LiveGateway.Storage;

namespace Grainwave.LiveGateway.Providers;

/// <summary>
/// Thin service around <see cref="ProviderChannelResolver"/> backed by
/// <see cref="IChannelStreamIndex"/>, <see cref="IDispatcharrClient"/>, and
/// <see cref="IProviderCopyStore"/>, with per-(snapshot version, copies version, list) caching
/// of allowed source channel sets for read endpoints.
/// </summary>
public sealed class ProviderChannelResolverService(
    IBackendRegistry backendRegistry,
    IChannelStreamIndex streamIndex,
    IDispatcharrClient dispatcharrClient,
    IProviderCopyStore copyStore,
    ILogger<ProviderChannelResolverService> logger) : IProviderChannelResolver
{
    private const int MaxCachedAllowedSets = 256;

    private readonly IBackendRegistry _backendRegistry =
        backendRegistry ?? throw new ArgumentNullException(nameof(backendRegistry));
    private readonly IChannelStreamIndex _streamIndex =
        streamIndex ?? throw new ArgumentNullException(nameof(streamIndex));
    private readonly IDispatcharrClient _dispatcharrClient =
        dispatcharrClient ?? throw new ArgumentNullException(nameof(dispatcharrClient));
    private readonly IProviderCopyStore _copyStore =
        copyStore ?? throw new ArgumentNullException(nameof(copyStore));
    private readonly ILogger<ProviderChannelResolverService> _logger =
        logger ?? throw new ArgumentNullException(nameof(logger));

    private readonly ConcurrentDictionary<AllowedSourcesCacheKey, CachedAllowedSources> _allowedCache = new();

    public async Task<ProviderChannelResolution> ResolveFromSnapshotAsync(
        string backendId,
        ProviderList? effectiveList,
        int sourceChannelId,
        CancellationToken cancellationToken = default)
    {
        if (effectiveList is null)
        {
            return ProviderChannelResolution.Source(sourceChannelId);
        }

        if (sourceChannelId <= 0)
        {
            return ProviderChannelResolution.Denied;
        }

        var backend = _backendRegistry.Find(backendId);
        if (backend is null
            || !ProviderChannelResolver.TryBuildAccountPriorityMap(
                backend.Providers,
                effectiveList,
                out var accountPriority))
        {
            return ProviderChannelResolution.Denied;
        }

        var snapshot = await _streamIndex.GetSnapshotAsync(backend.Id, cancellationToken);
        if (snapshot is null)
        {
            return ProviderChannelResolution.TemporarilyUnavailable;
        }

        if (!snapshot.Channels.TryGetValue(sourceChannelId, out var channel))
        {
            return ProviderChannelResolution.Denied;
        }

        return await ResolveChannelAsync(backend.Id, channel, sourceChannelId, accountPriority, cancellationToken);
    }

    public async Task<ProviderChannelResolution> ResolveFreshAsync(
        string backendId,
        ProviderList? effectiveList,
        int sourceChannelId,
        CancellationToken cancellationToken = default)
    {
        if (effectiveList is null)
        {
            return ProviderChannelResolution.Source(sourceChannelId);
        }

        if (sourceChannelId <= 0)
        {
            return ProviderChannelResolution.Denied;
        }

        var backend = _backendRegistry.Find(backendId);
        if (backend is null
            || !ProviderChannelResolver.TryBuildAccountPriorityMap(
                backend.Providers,
                effectiveList,
                out var accountPriority))
        {
            return ProviderChannelResolution.Denied;
        }

        DispatcharrChannelStreams? freshChannel;
        try
        {
            freshChannel = await _dispatcharrClient.GetChannelWithStreamsAsync(
                backend,
                sourceChannelId,
                cancellationToken);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex) when (ex is DispatcharrClientException or HttpRequestException or IOException or JsonException or NotSupportedException)
        {
            _logger.LogWarning(
                "Fresh channel stream read failed for backend {BackendId} channel {ChannelId}: {ErrorType}",
                backend.Id,
                sourceChannelId,
                ex.GetType().Name);
            return ProviderChannelResolution.TemporarilyUnavailable;
        }

        if (freshChannel is null)
        {
            return ProviderChannelResolution.Denied;
        }

        var streamsBuilder = ImmutableArray.CreateBuilder<ChannelStreamRef>(freshChannel.Streams.Count);
        foreach (var stream in freshChannel.Streams)
        {
            streamsBuilder.Add(new ChannelStreamRef(stream.Id, stream.M3uAccountId));
        }

        var entry = new ChannelStreamsEntry(
            freshChannel.Id,
            freshChannel.EffectiveChannelNumber,
            streamsBuilder.MoveToImmutable());

        return await ResolveChannelAsync(backend.Id, entry, sourceChannelId, accountPriority, cancellationToken);
    }

    public async Task<AllowedSourceChannels> GetAllowedSourceChannelsAsync(
        string backendId,
        ProviderList effectiveList,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(effectiveList);

        var backend = _backendRegistry.Find(backendId);
        if (backend is null
            || !ProviderChannelResolver.TryBuildAccountPriorityMap(
                backend.Providers,
                effectiveList,
                out _))
        {
            return AllowedSourceChannels.Denied;
        }

        var snapshot = await _streamIndex.GetSnapshotAsync(backend.Id, cancellationToken);
        if (snapshot is null)
        {
            return AllowedSourceChannels.Unavailable;
        }

        var copies = await _copyStore.ListActiveProviderCopiesAsync(backend.Id, cancellationToken);
        var copiesVersion = ProviderCopyIndex.ComputeVersion(copies);

        var cacheKey = new AllowedSourcesCacheKey(backend.Id, effectiveList);
        if (_allowedCache.TryGetValue(cacheKey, out var cached)
            && cached.SnapshotVersion == snapshot.Version
            && string.Equals(cached.CopiesVersion, copiesVersion, StringComparison.Ordinal))
        {
            return cached.Result;
        }

        var copyIndex = ProviderCopyIndex.Create(copies, copiesVersion);
        var allowedIds = ProviderChannelResolver.GetAllowedSourceChannelIds(
            backend.Providers,
            effectiveList,
            snapshot,
            copyIndex);

        var result = new AllowedSourceChannels(
            allowedIds,
            snapshot.Version,
            copiesVersion,
            IndexAvailable: true);

        if (_allowedCache.Count >= MaxCachedAllowedSets && !_allowedCache.ContainsKey(cacheKey))
        {
            _allowedCache.Clear();
        }

        _allowedCache[cacheKey] = new CachedAllowedSources(snapshot.Version, copiesVersion, result);
        return result;
    }

    public async Task<IReadOnlyList<WantedProviderCopy>> GetWantedCopiesAsync(
        string backendId,
        ProviderList effectiveList,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(effectiveList);

        var backend = _backendRegistry.Find(backendId);
        if (backend is null || backend.Providers is not { Count: > 0 })
        {
            return [];
        }

        var snapshot = await _streamIndex.GetSnapshotAsync(backend.Id, cancellationToken);
        if (snapshot is null)
        {
            return [];
        }

        return ProviderChannelResolver.GetWantedCopies(backend.Providers, effectiveList, snapshot);
    }

    private async Task<ProviderChannelResolution> ResolveChannelAsync(
        string backendId,
        ChannelStreamsEntry channel,
        int sourceChannelId,
        IReadOnlyDictionary<int, int> accountPriority,
        CancellationToken cancellationToken)
    {
        var evaluation = ProviderChannelResolver.EvaluateChannel(channel, accountPriority);
        if (evaluation.Kind == ProviderChannelResolver.ChannelEvaluationKind.UseSource)
        {
            return ProviderChannelResolution.Source(sourceChannelId);
        }

        if (evaluation.Kind != ProviderChannelResolver.ChannelEvaluationKind.RequiresCopy)
        {
            return ProviderChannelResolution.Denied;
        }

        var copies = await _copyStore.ListActiveProviderCopiesAsync(backendId, cancellationToken);
        return ProviderCopyIndex.TryFindActiveCopy(copies, sourceChannelId, evaluation.StreamKey!, out var copyChannelId)
            ? ProviderChannelResolution.Copy(copyChannelId, evaluation.StreamKey!)
            : ProviderChannelResolution.DeniedUntilCopied;
    }

    private readonly record struct AllowedSourcesCacheKey(
        string BackendId,
        ProviderList List);

    private sealed record CachedAllowedSources(
        long SnapshotVersion,
        string CopiesVersion,
        AllowedSourceChannels Result);
}
