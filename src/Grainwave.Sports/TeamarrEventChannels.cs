// SPDX-License-Identifier: AGPL-3.0-or-later
// Ported from JellyLive (owner-authored, relicensed by the author).

using System;
using System.Collections.Generic;

namespace Grainwave.Sports;

/// <summary>
/// A Teamarr-managed event channel: the Dispatcharr channel Teamarr created for one
/// scheduled event, with the event metadata Teamarr reports for it.
/// </summary>
/// <param name="ChannelId">
/// The channel id the event points at, in the same encoding as
/// <see cref="GameGuideChannel.ChannelId"/>, so it joins the guide channels.
/// </param>
/// <param name="EventId">The provider's event id (an ESPN event id for ESPN events).</param>
/// <param name="League">The league label or league id Teamarr reports.</param>
/// <param name="Sport">The sport Teamarr reports, when any.</param>
/// <param name="HomeTeam">The home team display name.</param>
/// <param name="AwayTeam">The away team display name.</param>
/// <param name="EventName">The event display name, e.g. "A at B".</param>
/// <param name="EventStartUtc">The scheduled event start (UTC), when known.</param>
/// <param name="TvgId">The channel's <c>teamarr-event-&lt;id&gt;</c> EPG id.</param>
/// <param name="ChannelNumber">The channel number Teamarr assigned.</param>
public sealed record TeamarrEventChannel(
    string ChannelId,
    string? EventId = null,
    string? League = null,
    string? Sport = null,
    string? HomeTeam = null,
    string? AwayTeam = null,
    string? EventName = null,
    DateTimeOffset? EventStartUtc = null,
    string? TvgId = null,
    string? ChannelNumber = null);

/// <summary>
/// Supplies Teamarr's managed event channels, decoupling <see cref="GameIndex"/> from
/// the optional Teamarr integration.
/// </summary>
/// <remarks>
/// Implementations must read only Teamarr's read-only channel endpoints. Teamarr's
/// Dispatcharr settings endpoint exposes the Dispatcharr admin key and must never be called.
/// </remarks>
public interface ITeamarrEventChannelSource
{
    /// <summary>
    /// Returns the current event channels. Implementations serve a cached snapshot and
    /// never block on the network in a way that can stall a game index build.
    /// </summary>
    /// <returns>The event channels; empty when Teamarr is not configured or unreachable.</returns>
    IReadOnlyList<TeamarrEventChannel> GetEventChannels();
}
