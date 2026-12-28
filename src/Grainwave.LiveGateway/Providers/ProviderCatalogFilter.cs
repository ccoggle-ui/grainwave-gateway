// SPDX-License-Identifier: AGPL-3.0-or-later
using System.Buffers;
using System.Buffers.Binary;
using System.Collections.Concurrent;
using System.Collections.Immutable;
using System.Security.Cryptography;
using System.Text;
using Grainwave.LiveGateway.Auth;
using Grainwave.LiveGateway.Backends;
using Grainwave.LiveGateway.Catalog;

namespace Grainwave.LiveGateway.Providers;

/// <summary>
/// Result of applying a user's effective provider list to a catalog snapshot (or resolving
/// the user's allowed source channel set without a catalog snapshot).
/// </summary>
public sealed record ProviderCatalogFilterResult(
    bool IsAvailable,
    ChannelCatalogSnapshot? Snapshot,
    IReadOnlySet<int>? AllowedSourceChannelIds,
    string? AllowedSetHash)
{
    public static ProviderCatalogFilterResult Unavailable { get; } =
        new(IsAvailable: false, Snapshot: null, AllowedSourceChannelIds: null, AllowedSetHash: null);

    public static ProviderCatalogFilterResult Unfiltered(ChannelCatalogSnapshot? snapshot) =>
        new(IsAvailable: true, Snapshot: snapshot, AllowedSourceChannelIds: null, AllowedSetHash: null);

    public static ProviderCatalogFilterResult Filtered(
        ChannelCatalogSnapshot? snapshot,
        IReadOnlySet<int> allowedSourceChannelIds,
        string allowedSetHash) =>
        new(IsAvailable: true, Snapshot: snapshot, AllowedSourceChannelIds: allowedSourceChannelIds, AllowedSetHash: allowedSetHash);
}

/// <summary>
/// Filters catalog snapshots (after <see cref="IChannelLayoutProjection"/> where projected)
/// against a user's effective provider list while leaving users without a list untouched.
/// </summary>
public interface IProviderCatalogFilter
{
    Task<ProviderCatalogFilterResult> FilterAsync(
        LiveTvUser user,
        ChannelCatalogSnapshot? snapshot,
        CancellationToken cancellationToken = default);

    Task<ProviderCatalogFilterResult> GetAllowedSetAsync(
        LiveTvUser user,
        CancellationToken cancellationToken = default);
}

/// <summary>
/// Shared per-user provider filter for viewer read endpoints and sync writes, with bounded
/// caching of filtered snapshots and deterministic allowed-set hashes.
/// </summary>
public sealed class ProviderCatalogFilter : IProviderCatalogFilter
{
    private const int MaxCachedSnapshots = 256;

    private readonly IProviderChannelResolver? _resolver;
    private readonly ConcurrentDictionary<FilteredSnapshotCacheKey, CachedFilteredSnapshot> _snapshotCache = new();
    private readonly ConcurrentDictionary<AllowedHashCacheKey, CachedAllowedHash> _allowedHashCache = new();

    public ProviderCatalogFilter(IProviderChannelResolver? resolver = null)
    {
        _resolver = resolver;
    }

    public Task<ProviderCatalogFilterResult> GetAllowedSetAsync(
        LiveTvUser user,
        CancellationToken cancellationToken = default) =>
        FilterAsync(user, snapshot: null, cancellationToken);

    public async Task<ProviderCatalogFilterResult> FilterAsync(
        LiveTvUser user,
        ChannelCatalogSnapshot? snapshot,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(user);

        var effectiveList = user.EffectiveProviderList;
        if (effectiveList is null)
        {
            return ProviderCatalogFilterResult.Unfiltered(snapshot);
        }

        if (_resolver is null)
        {
            return ProviderCatalogFilterResult.Unavailable;
        }

        var allowed = await _resolver.GetAllowedSourceChannelsAsync(
            user.BackendId,
            effectiveList,
            cancellationToken);
        if (!allowed.IndexAvailable)
        {
            return ProviderCatalogFilterResult.Unavailable;
        }

        var allowedSetHash = GetOrComputeAllowedSetHash(user.BackendId, effectiveList, allowed);
        if (snapshot is null)
        {
            return ProviderCatalogFilterResult.Filtered(
                snapshot: null,
                allowed.SourceChannelIds,
                allowedSetHash);
        }

        var cacheKey = new FilteredSnapshotCacheKey(snapshot.BackendId, snapshot.ETag, effectiveList);
        if (_snapshotCache.TryGetValue(cacheKey, out var cached)
            && ReferenceEquals(cached.AllowedIds, allowed.SourceChannelIds)
            && cached.SnapshotVersion == allowed.SnapshotVersion
            && string.Equals(cached.CopiesVersion, allowed.CopiesVersion, StringComparison.Ordinal))
        {
            if (cached.Snapshot.Stale == snapshot.Stale
                && cached.Snapshot.RefreshedAtUtc == snapshot.RefreshedAtUtc)
            {
                return ProviderCatalogFilterResult.Filtered(
                    cached.Snapshot,
                    allowed.SourceChannelIds,
                    cached.AllowedSetHash);
            }

            var refreshed = new ChannelCatalogSnapshot(
                cached.Snapshot.BackendId,
                cached.Snapshot.ETag,
                snapshot.RefreshedAtUtc,
                snapshot.Stale,
                cached.Snapshot.Groups,
                cached.Snapshot.Channels);
            _snapshotCache[cacheKey] = new CachedFilteredSnapshot(
                allowed.SourceChannelIds,
                allowed.SnapshotVersion,
                allowed.CopiesVersion,
                cached.AllowedSetHash,
                refreshed);
            return ProviderCatalogFilterResult.Filtered(
                refreshed,
                allowed.SourceChannelIds,
                cached.AllowedSetHash);
        }

        var filteredSnapshot = FilterSnapshot(snapshot, allowed.SourceChannelIds, allowedSetHash);
        if (_snapshotCache.Count >= MaxCachedSnapshots && !_snapshotCache.ContainsKey(cacheKey))
        {
            _snapshotCache.Clear();
        }

        _snapshotCache[cacheKey] = new CachedFilteredSnapshot(
            allowed.SourceChannelIds,
            allowed.SnapshotVersion,
            allowed.CopiesVersion,
            allowedSetHash,
            filteredSnapshot);

        return ProviderCatalogFilterResult.Filtered(
            filteredSnapshot,
            allowed.SourceChannelIds,
            allowedSetHash);
    }

    internal static ChannelCatalogSnapshot FilterSnapshot(
        ChannelCatalogSnapshot baseSnapshot,
        IReadOnlySet<int> allowedIds,
        string allowedSetHash)
    {
        var filteredChannelsBuilder = ImmutableArray.CreateBuilder<CatalogChannel>(
            Math.Min(baseSnapshot.Channels.Count, allowedIds.Count));
        var countsByGroup = new Dictionary<int, int>(baseSnapshot.Groups.Count);

        foreach (var channel in baseSnapshot.Channels)
        {
            if (!allowedIds.Contains(channel.Id))
            {
                continue;
            }

            filteredChannelsBuilder.Add(channel);
            if (channel.GroupId != 0)
            {
                countsByGroup[channel.GroupId] = countsByGroup.GetValueOrDefault(channel.GroupId) + 1;
            }
        }

        var filteredGroupsBuilder = ImmutableArray.CreateBuilder<CatalogGroup>(countsByGroup.Count);
        var nextOrder = 0;
        foreach (var group in baseSnapshot.Groups)
        {
            if (!countsByGroup.TryGetValue(group.Id, out var count) || count <= 0)
            {
                continue;
            }

            filteredGroupsBuilder.Add(group with
            {
                Order = nextOrder++,
                ChannelCount = count,
            });
        }

        return new ChannelCatalogSnapshot(
            baseSnapshot.BackendId,
            ComputeFilteredETag(baseSnapshot.ETag, allowedSetHash),
            baseSnapshot.RefreshedAtUtc,
            baseSnapshot.Stale,
            filteredGroupsBuilder.ToImmutable(),
            filteredChannelsBuilder.ToImmutable());
    }

    internal static string ComputeAllowedSetHash(IReadOnlySet<int> allowedIds)
    {
        var count = allowedIds.Count;
        if (count == 0)
        {
            return EmptyAllowedSetHash;
        }

        var rented = ArrayPool<int>.Shared.Rent(count);
        try
        {
            var index = 0;
            foreach (var id in allowedIds)
            {
                rented[index++] = id;
            }

            Array.Sort(rented, 0, index);

            using var hasher = IncrementalHash.CreateHash(HashAlgorithmName.SHA1);
            WriteLengthPrefixedString(hasher, "allowed-channels-v1");
            WriteInt32(hasher, index);

            Span<byte> buf = stackalloc byte[sizeof(int)];
            for (var i = 0; i < index; i++)
            {
                BinaryPrimitives.WriteInt32LittleEndian(buf, rented[i]);
                hasher.AppendData(buf);
            }

            Span<byte> digest = stackalloc byte[SHA1.HashSizeInBytes];
            hasher.GetHashAndReset(digest);
            return Convert.ToHexStringLower(digest);
        }
        finally
        {
            ArrayPool<int>.Shared.Return(rented);
        }
    }

    internal static string ComputeFilteredETag(string baseETag, string allowedSetHash)
    {
        using var hasher = IncrementalHash.CreateHash(HashAlgorithmName.SHA1);
        WriteLengthPrefixedString(hasher, "provider-catalog-v1");
        WriteLengthPrefixedString(hasher, baseETag);
        WriteLengthPrefixedString(hasher, allowedSetHash);

        Span<byte> digest = stackalloc byte[SHA1.HashSizeInBytes];
        hasher.GetHashAndReset(digest);
        return Convert.ToHexStringLower(digest);
    }

    private string GetOrComputeAllowedSetHash(
        string backendId,
        ProviderList list,
        AllowedSourceChannels allowed)
    {
        var key = new AllowedHashCacheKey(backendId, list);
        if (_allowedHashCache.TryGetValue(key, out var cached)
            && ReferenceEquals(cached.AllowedIds, allowed.SourceChannelIds)
            && cached.SnapshotVersion == allowed.SnapshotVersion
            && string.Equals(cached.CopiesVersion, allowed.CopiesVersion, StringComparison.Ordinal))
        {
            return cached.Hash;
        }

        var hash = ComputeAllowedSetHash(allowed.SourceChannelIds);
        if (_allowedHashCache.Count >= MaxCachedSnapshots && !_allowedHashCache.ContainsKey(key))
        {
            _allowedHashCache.Clear();
        }

        _allowedHashCache[key] = new CachedAllowedHash(
            allowed.SourceChannelIds,
            allowed.SnapshotVersion,
            allowed.CopiesVersion,
            hash);
        return hash;
    }

    private static string ComputeEmptyAllowedSetHash()
    {
        using var hasher = IncrementalHash.CreateHash(HashAlgorithmName.SHA1);
        WriteLengthPrefixedString(hasher, "allowed-channels-v1");
        WriteInt32(hasher, 0);
        Span<byte> digest = stackalloc byte[SHA1.HashSizeInBytes];
        hasher.GetHashAndReset(digest);
        return Convert.ToHexStringLower(digest);
    }

    private static readonly string EmptyAllowedSetHash = ComputeEmptyAllowedSetHash();

    private static void WriteInt32(IncrementalHash hasher, int value)
    {
        Span<byte> buf = stackalloc byte[sizeof(int)];
        BinaryPrimitives.WriteInt32LittleEndian(buf, value);
        hasher.AppendData(buf);
    }

    private static void WriteLengthPrefixedString(IncrementalHash hasher, string value)
    {
        var byteCount = Encoding.UTF8.GetByteCount(value);
        WriteInt32(hasher, byteCount);
        if (byteCount == 0)
        {
            return;
        }

        if (byteCount <= 256)
        {
            Span<byte> buf = stackalloc byte[byteCount];
            Encoding.UTF8.GetBytes(value, buf);
            hasher.AppendData(buf);
        }
        else
        {
            hasher.AppendData(Encoding.UTF8.GetBytes(value));
        }
    }

    private readonly record struct FilteredSnapshotCacheKey(
        string BackendId,
        string BaseETag,
        ProviderList List);

    private sealed record CachedFilteredSnapshot(
        IReadOnlySet<int> AllowedIds,
        long SnapshotVersion,
        string CopiesVersion,
        string AllowedSetHash,
        ChannelCatalogSnapshot Snapshot);

    private readonly record struct AllowedHashCacheKey(
        string BackendId,
        ProviderList List);

    private sealed record CachedAllowedHash(
        IReadOnlySet<int> AllowedIds,
        long SnapshotVersion,
        string CopiesVersion,
        string Hash);
}
