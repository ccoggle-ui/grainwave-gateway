// SPDX-License-Identifier: AGPL-3.0-or-later

using System.Globalization;
using Grainwave.LiveGateway.Backends;
using Grainwave.LiveGateway.Catalog;
using Grainwave.LiveGateway.Guide;
using Grainwave.Sports;

namespace Grainwave.LiveGateway.Sports;

/// <summary>
/// Adapts the shared per-backend <see cref="IChannelCatalog"/> and <see cref="IGuideIndex"/>
/// caches to the sports layer's <see cref="IGameGuideSource"/>, so the game index never calls
/// Dispatcharr itself.
/// </summary>
public sealed class DispatcharrGameGuideSource : IGameGuideSource
{
    private readonly IBackendRegistry _backends;
    private readonly IChannelCatalog _catalog;
    private readonly IGuideIndex _guide;

    /// <summary>
    /// Initializes a new instance of the <see cref="DispatcharrGameGuideSource"/> class.
    /// </summary>
    /// <param name="backends">The configured backends.</param>
    /// <param name="catalog">The shared channel catalog cache.</param>
    /// <param name="guide">The shared windowed guide cache.</param>
    public DispatcharrGameGuideSource(
        IBackendRegistry backends,
        IChannelCatalog catalog,
        IGuideIndex guide)
    {
        ArgumentNullException.ThrowIfNull(backends);
        ArgumentNullException.ThrowIfNull(catalog);
        ArgumentNullException.ThrowIfNull(guide);

        _backends = backends;
        _catalog = catalog;
        _guide = guide;
    }

    /// <inheritdoc />
    public IReadOnlyList<GameGuideChannel> GetChannels()
    {
        var channels = new List<GameGuideChannel>();
        foreach (var backend in _backends.GetAll())
        {
            var snapshot = _catalog.GetSnapshot(backend.Id);
            if (snapshot is null)
            {
                continue;
            }

            var groupsById = new Dictionary<int, string>(snapshot.Groups.Count);
            foreach (var group in snapshot.Groups)
            {
                groupsById[group.Id] = group.Name;
            }

            for (var index = 0; index < snapshot.Channels.Count; index++)
            {
                var channel = snapshot.Channels[index];
                channels.Add(new GameGuideChannel(
                    SportsChannelId.Encode(backend.Id, channel.Id),
                    FormatNumber(channel.Number),
                    channel.Name,
                    groupsById.TryGetValue(channel.GroupId, out var groupName) ? groupName : null,
                    channel.TvgId,
                    channel.LogoUrl,
                    index));
            }
        }

        return channels;
    }

    /// <inheritdoc />
    public IReadOnlyList<GameGuideProgramme> GetProgrammes(DateTimeOffset fromUtc, DateTimeOffset toUtc)
    {
        if (toUtc <= fromUtc)
        {
            return Array.Empty<GameGuideProgramme>();
        }

        var programmes = new List<GameGuideProgramme>();
        foreach (var backend in _backends.GetAll())
        {
            foreach (var channel in _guide.EnumerateWindow(backend.Id, fromUtc, toUtc))
            {
                var channelId = SportsChannelId.Encode(backend.Id, channel.ChannelId);
                foreach (var programme in channel.Programmes)
                {
                    programmes.Add(new GameGuideProgramme(
                        channelId,
                        programme.Title,
                        programme.SubTitle,
                        programme.Description,
                        programme.Start,
                        programme.End,
                        programme.Category.IsDefaultOrEmpty ? null : programme.Category,
                        programme.IsLive));
                }
            }
        }

        return programmes;
    }

    private static string FormatNumber(double? number)
        => number?.ToString("0.###", CultureInfo.InvariantCulture) ?? string.Empty;
}
