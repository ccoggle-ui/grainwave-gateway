// SPDX-License-Identifier: AGPL-3.0-or-later
// Ported from JellyLive (owner-authored, relicensed by the author).

using System;
using System.Collections.Generic;

namespace Grainwave.Sports;

/// <summary>
/// A channel the game index can match games on: its identity, tuning metadata and
/// position in the backend snapshot.
/// </summary>
/// <param name="ChannelId">
/// Opaque, globally unique channel id. The gateway encodes the backend and the
/// Dispatcharr channel id in it (<c>"{backendId}:{channelId}"</c>) so one index can
/// cover several backends; <see cref="GameIndex"/> never parses it.
/// </param>
/// <param name="Number">Channel number string, used for ordering and display.</param>
/// <param name="Name">Channel display name.</param>
/// <param name="Group">Channel group (tuner <c>group-title</c>) or category label.</param>
/// <param name="TvgId">EPG id the guide keys this channel by, when known.</param>
/// <param name="LogoUrl">Optional channel logo URL.</param>
/// <param name="Index">0-based position in the backend snapshot.</param>
public sealed record GameGuideChannel(
    string ChannelId,
    string Number,
    string Name,
    string? Group = null,
    string? TvgId = null,
    string? LogoUrl = null,
    int Index = 0);

/// <summary>
/// A guide programme relevant to the game index, as the backend's EPG reports it.
/// </summary>
/// <param name="ChannelId">The channel it airs on.</param>
/// <param name="Title">The programme title.</param>
/// <param name="SubTitle">The episode or sub-title, often where the matchup lives.</param>
/// <param name="Description">The description, used only to identify a competition.</param>
/// <param name="StartUtc">When it starts (UTC).</param>
/// <param name="EndUtc">When it ends (UTC).</param>
/// <param name="Categories">Guide categories, when the EPG supplies them.</param>
/// <param name="IsLive">Whether the guide marks it live.</param>
public sealed record GameGuideProgramme(
    string ChannelId,
    string Title,
    string? SubTitle,
    string? Description,
    DateTimeOffset StartUtc,
    DateTimeOffset EndUtc,
    IReadOnlyList<string>? Categories = null,
    bool IsLive = false);

/// <summary>
/// Supplies the channels and guide programmes the game index matches against,
/// decoupling <see cref="GameIndex"/> from the gateway's catalog and guide caches.
/// </summary>
public interface IGameGuideSource
{
    /// <summary>
    /// Returns every channel the index may list, across all configured backends.
    /// </summary>
    /// <returns>The channels, empty when no backend snapshot is ready yet.</returns>
    IReadOnlyList<GameGuideChannel> GetChannels();

    /// <summary>
    /// Returns the guide programmes overlapping [<paramref name="fromUtc"/>, <paramref name="toUtc"/>].
    /// </summary>
    /// <param name="fromUtc">Inclusive window start (UTC).</param>
    /// <param name="toUtc">Exclusive window end (UTC).</param>
    /// <returns>The programmes; anything outside the window is ignored by the caller.</returns>
    IReadOnlyList<GameGuideProgramme> GetProgrammes(DateTimeOffset fromUtc, DateTimeOffset toUtc);
}
