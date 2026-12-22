// SPDX-License-Identifier: AGPL-3.0-or-later
// Ported from JellyLive (owner-authored, relicensed by the author).

using System;
using System.Collections.Generic;

namespace Grainwave.Sports;

/// <summary>
/// A channel carrying a game from <see cref="IGameChannelSource"/>, preserving its airing window.
/// </summary>
/// <param name="ChannelId">Gateway or provider channel identifier.</param>
/// <param name="Number">Channel number string for ordering and display.</param>
/// <param name="Name">Channel display name.</param>
/// <param name="Source">Match source (<c>"teamarr"</c>, <c>"linear"</c>, <c>"event"</c>, <c>"broadcast"</c>, or <c>"team"</c>).</param>
/// <param name="Title">Programme title on this channel.</param>
/// <param name="AirStartUtc">Programme airing start (UTC).</param>
/// <param name="AirEndUtc">Programme airing end (UTC).</param>
/// <param name="LogoUrl">Optional channel logo URL.</param>
/// <param name="Group">Optional channel group or category label.</param>
/// <param name="Index">Optional 0-based channel index.</param>
/// <param name="Confirmed">Whether the channel link is confirmed (<c>teamarr</c>, <c>linear</c>, or date-matched <c>event</c>).</param>
/// <param name="Label">Optional channel display label (e.g. affiliate + callsign or feed note).</param>
/// <param name="TeamId">Optional ESPN team id for <c>"team"</c> links.</param>
public sealed record ChannelGameChannel(
    string ChannelId,
    string Number,
    string Name,
    string Source,
    string Title,
    DateTimeOffset AirStartUtc,
    DateTimeOffset AirEndUtc,
    string? LogoUrl = null,
    string? Group = null,
    int Index = 0,
    bool Confirmed = true,
    string? Label = null,
    string? TeamId = null);

/// <summary>
/// Minimal channel-matched game or event record produced by <see cref="IGameChannelSource"/>
/// and consumed by <see cref="ScheduleCatalog"/>.
/// </summary>
/// <param name="Id">Canonical <c>espn:&lt;eventId&gt;</c> if known, provisional <c>t:&lt;hash&gt;</c>, or empty when unmatched.</param>
/// <param name="League">League id (e.g. <c>"nhl"</c>, <c>"f1"</c>, <c>"other"</c>).</param>
/// <param name="Title">Display title for the game or event.</param>
/// <param name="StartUtc">Scheduled or programme start time (UTC).</param>
/// <param name="EndUtc">Programme end time (UTC), if known.</param>
/// <param name="AwayTeam">Away team display name when the event is a two-team matchup.</param>
/// <param name="HomeTeam">Home team display name when the event is a two-team matchup.</param>
/// <param name="Channels">Matched channels carrying this game.</param>
/// <param name="LeagueName">Optional league display name override; defaults via <see cref="Leagues.DisplayName"/>.</param>
/// <param name="Sport">Optional sport id override; defaults via <see cref="Leagues.SportOf"/>.</param>
/// <param name="IsAmbiguous">Whether upstream ESPN matching was ambiguous.</param>
public sealed record ChannelGame(
    string Id,
    string League,
    string Title,
    DateTimeOffset StartUtc,
    DateTimeOffset? EndUtc,
    string? AwayTeam = null,
    string? HomeTeam = null,
    IReadOnlyList<ChannelGameChannel>? Channels = null,
    string? LeagueName = null,
    string? Sport = null,
    bool IsAmbiguous = false);
