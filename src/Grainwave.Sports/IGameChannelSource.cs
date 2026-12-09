// SPDX-License-Identifier: AGPL-3.0-or-later
// Ported from JellyLive (owner-authored, relicensed by the author).

using System;
using System.Collections.Generic;

namespace Grainwave.Sports;

/// <summary>
/// Supplies channel-matched sports games and events for a time window, decoupling
/// <see cref="ScheduleCatalog"/> from the live TV guide and tuner implementation.
/// </summary>
public interface IGameChannelSource
{
    /// <summary>
    /// Returns channel-matched games airing within [<paramref name="from"/>, <paramref name="to"/>].
    /// </summary>
    /// <param name="from">Inclusive window start (UTC).</param>
    /// <param name="to">Exclusive window end (UTC).</param>
    /// <returns>Channel-matched games in the requested window.</returns>
    IReadOnlyList<ChannelGame> GetGames(DateTimeOffset from, DateTimeOffset to);
}
