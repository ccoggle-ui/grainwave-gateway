// SPDX-License-Identifier: AGPL-3.0-or-later

using System;
using System.Collections.Generic;

namespace Grainwave.Sports;

/// <summary>
/// Supplies per-channel <see cref="SportsChannelClassification"/> entries keyed by encoded
/// <see cref="GameGuideChannel.ChannelId"/>, decoupling <see cref="GameIndex"/> from the gateway's
/// channel catalog, team catalog, and override store.
/// </summary>
public interface ISportsChannelLinkSource
{
    /// <summary>
    /// Returns the current classification snapshot keyed by encoded channel id.
    /// Implementations serve an in-memory snapshot and never block on network or database I/O.
    /// Channels absent from the dictionary are treated as <see cref="SportsChannelKind.None"/>.
    /// </summary>
    IReadOnlyDictionary<string, SportsChannelClassification> GetClassifications();
}

/// <summary>
/// Shared source constants, ranking tiers, real-window checks, and <c>onNow</c> rules
/// across <see cref="GameIndex"/>, <see cref="ScheduleCatalog"/>, and <see cref="SportsService"/>.
/// </summary>
internal static class SportsChannelLinks
{
    /// <summary>How long before its start a game's own programme counts as on now.</summary>
    public static readonly TimeSpan PreGameLead = TimeSpan.FromMinutes(30);

    public const string TeamarrSource = "teamarr";
    public const string LinearSource = "linear";
    public const string EventSource = "event";
    public const string BroadcastSource = "broadcast";
    public const string TeamSource = "team";

    /// <summary>
    /// Synthetic air-window length assigned to <c>event</c>, <c>broadcast</c>, and <c>team</c>
    /// channel links (matches <c>LiveScoreService.DelayedMaxDuration</c>).
    /// Never used to derive game end times or <c>espnChannelMap</c> entries.
    /// </summary>
    public static readonly TimeSpan SyntheticAirDuration = TimeSpan.FromHours(4);

    /// <summary>
    /// Returns <see langword="true"/> only for sources carrying real guide/Teamarr air windows
    /// (<c>teamarr</c> and <c>linear</c>).
    /// </summary>
    public static bool HasRealAirWindow(string? source)
        => string.Equals(source, TeamarrSource, StringComparison.OrdinalIgnoreCase)
            || string.Equals(source, LinearSource, StringComparison.OrdinalIgnoreCase);

    /// <summary>
    /// Returns the 0-based precedence tier for a channel link source:
    /// <c>teamarr</c> (0) &lt; <c>linear</c> (1) &lt; confirmed <c>event</c> (2)
    /// &lt; unconfirmed <c>event</c> (3) &lt; <c>broadcast</c> (4) &lt; <c>team</c> (5).
    /// </summary>
    public static int GetSourceRank(string? source, bool confirmed)
    {
        if (string.Equals(source, TeamarrSource, StringComparison.OrdinalIgnoreCase))
        {
            return 0;
        }

        if (string.Equals(source, LinearSource, StringComparison.OrdinalIgnoreCase))
        {
            return 1;
        }

        if (string.Equals(source, EventSource, StringComparison.OrdinalIgnoreCase))
        {
            return confirmed ? 2 : 3;
        }

        if (string.Equals(source, BroadcastSource, StringComparison.OrdinalIgnoreCase))
        {
            return 4;
        }

        if (string.Equals(source, TeamSource, StringComparison.OrdinalIgnoreCase))
        {
            return 5;
        }

        return 6;
    }

    /// <summary>
    /// Computes whether <paramref name="channel"/> is airing the game right now:
    /// <c>teamarr</c> and <c>linear</c> use their air window; <c>event</c>, <c>broadcast</c>,
    /// and <c>team</c> are on now exclusively while ESPN's game state is <c>"in"</c>
    /// (<c>"delayed"</c> is not <c>"in"</c>). A <c>teamarr</c> game channel fills the hours before its game
    /// with a placeholder that names it, so it is not on now while the game is still <see cref="PreGameLead"/>
    /// away, and shows one again after the final whistle; a linear network's own guide window still counts.
    /// </summary>
    public static bool IsChannelOnNow(CatalogChannel channel, string? gameState, DateTime gameStartUtc, DateTime normalizedNowUtc)
    {
        if (HasRealAirWindow(channel.Source))
        {
            if (IsBeforePreGame(channel.Source, gameState, gameStartUtc, normalizedNowUtc))
            {
                return false;
            }

            if (IsGameChannelAfterFinal(channel.Source, gameState))
            {
                return false;
            }

            if (channel.AirStartUtc == default || channel.AirEndUtc == default)
            {
                return false;
            }

            var airStart = EnsureUtc(channel.AirStartUtc);
            var airEnd = EnsureUtc(channel.AirEndUtc);
            return airStart <= normalizedNowUtc && normalizedNowUtc < airEnd;
        }

        return string.Equals(gameState, "in", StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>Whether this is a game channel whose game ESPN lists as not started and still <see cref="PreGameLead"/> or more away.</summary>
    public static bool IsBeforePreGame(string? source, string? gameState, DateTime gameStartUtc, DateTime normalizedNowUtc)
        => string.Equals(source, TeamarrSource, StringComparison.OrdinalIgnoreCase)
            && string.Equals(gameState, "pre", StringComparison.OrdinalIgnoreCase)
            && EnsureUtc(gameStartUtc) - normalizedNowUtc >= PreGameLead;

    /// <summary>Whether this is a game channel whose game ESPN lists as final, so it shows a placeholder again.</summary>
    public static bool IsGameChannelAfterFinal(string? source, string? gameState)
        => string.Equals(source, TeamarrSource, StringComparison.OrdinalIgnoreCase)
            && string.Equals(gameState, "post", StringComparison.OrdinalIgnoreCase);

    private static DateTime EnsureUtc(DateTime value) => value.Kind switch
    {
        DateTimeKind.Utc => value,
        DateTimeKind.Local => value.ToUniversalTime(),
        _ => DateTime.SpecifyKind(value, DateTimeKind.Utc),
    };
}
