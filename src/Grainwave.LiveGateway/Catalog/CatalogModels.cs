// SPDX-License-Identifier: AGPL-3.0-or-later
using System.Collections.Frozen;
using System.Collections.Immutable;
using System.Text.Json.Serialization;

namespace Grainwave.LiveGateway.Catalog;

public sealed record CatalogGroup(
    int Id,
    string Name,
    int Order,
    int ChannelCount = 0,
    bool SportsOnly = false);

public sealed record CatalogChannel(
    int Id,
    string Uuid,
    double? Number,
    string Name,
    string? TvgId,
    int? EpgDataId,
    int GroupId,
    int? LogoId,
    string? LogoUrl);

/// <summary>
/// Immutable per-backend channel and group snapshot built from Dispatcharr's service
/// account and keyed by a deterministic SHA-1 ETag.
/// </summary>
public sealed record ChannelCatalogSnapshot
{
    private readonly FrozenDictionary<int, CatalogChannel> _channelsById;

    public ChannelCatalogSnapshot(
        string backendId,
        string eTag,
        DateTimeOffset refreshedAtUtc,
        bool stale,
        IReadOnlyList<CatalogGroup> groups,
        IReadOnlyList<CatalogChannel> channels)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(backendId);
        ArgumentException.ThrowIfNullOrWhiteSpace(eTag);

        BackendId = backendId;
        ETag = eTag;
        RefreshedAtUtc = refreshedAtUtc;
        Stale = stale;
        Groups = groups is ImmutableArray<CatalogGroup> immutableGroups
            ? immutableGroups
            : [.. groups];
        Channels = channels is ImmutableArray<CatalogChannel> immutableChannels
            ? immutableChannels
            : [.. channels];
        _channelsById = Channels.ToFrozenDictionary(static ch => ch.Id);
    }

    public string BackendId { get; }

    public string ETag { get; }

    public DateTimeOffset RefreshedAtUtc { get; }

    public bool Stale { get; init; }

    public IReadOnlyList<CatalogGroup> Groups { get; }

    public IReadOnlyList<CatalogChannel> Channels { get; }

    public bool TryGetChannel(int channelId, out CatalogChannel? channel) =>
        _channelsById.TryGetValue(channelId, out channel);
}

public sealed record CatalogRefreshResult(
    bool Succeeded,
    ChannelCatalogSnapshot? Snapshot,
    string? ErrorMessage);

public sealed class ChannelCatalogSnapshotChangedEventArgs(
    string backendId,
    string eTag,
    DateTimeOffset refreshedAtUtc) : EventArgs
{
    public string BackendId { get; } = backendId;

    public string ETag { get; } = eTag;

    public DateTimeOffset RefreshedAtUtc { get; } = refreshedAtUtc;
}

public sealed record ChannelsResponse(
    string Etag,
    IReadOnlyList<ChannelGroupDto> Groups,
    IReadOnlyList<ChannelDto> Channels,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    bool Stale = false);

public sealed record ChannelGroupDto(
    int Id,
    string Name,
    int Order,
    int ChannelCount,
    bool SportsOnly = false);

public sealed record ChannelDto(
    int Id,
    double? Number,
    string Name,
    string? TvgId,
    int GroupId,
    string? LogoUrl);
