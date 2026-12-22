// SPDX-License-Identifier: AGPL-3.0-or-later

using System;
using System.Collections.Generic;

namespace Grainwave.Sports;

/// <summary>Classification outcome for a non-Teamarr live TV channel.</summary>
public enum SportsChannelKind
{
    None = 0,
    Team = 1,
    Network = 2,
    Matchup = 3,
    Excluded = 4,
}

/// <summary>
/// Pure name-based classification of a live TV channel.
/// </summary>
/// <param name="Kind">What kind of sports channel this is.</param>
/// <param name="Leagues">Canonical league ids from <see cref="Leagues"/> that apply, or empty.</param>
/// <param name="EspnTeamId">Matched ESPN team id within <paramref name="Leagues"/> when <see cref="SportsChannelKind.Team"/>.</param>
/// <param name="NetworkKey">Canonical network key from <see cref="SportsNetworkTable"/> when <see cref="SportsChannelKind.Network"/>.</param>
/// <param name="Label">Optional display label (e.g. affiliate + callsign for team channels, feed note for matchup channels).</param>
/// <param name="Reason">Short diagnostic reason explaining which rule decided the classification.</param>
public sealed record SportsChannelClassification(
    SportsChannelKind Kind,
    IReadOnlyList<string> Leagues,
    string? EspnTeamId,
    string? NetworkKey,
    string? Label,
    string Reason)
{
    public static SportsChannelClassification None(string reason)
        => new(SportsChannelKind.None, Array.Empty<string>(), null, null, null, reason);
}

/// <summary>
/// Explicit user or gateway override that short-circuits automatic channel classification.
/// </summary>
/// <param name="Kind">Target kind (<see cref="SportsChannelKind.Team"/>, <see cref="SportsChannelKind.Network"/>, or <see cref="SportsChannelKind.Excluded"/>).</param>
/// <param name="League">Canonical league id when <see cref="SportsChannelKind.Team"/>.</param>
/// <param name="EspnTeamId">ESPN team id when <see cref="SportsChannelKind.Team"/>.</param>
/// <param name="NetworkKey">Canonical network key when <see cref="SportsChannelKind.Network"/>.</param>
/// <param name="Label">Optional display label override.</param>
public sealed record SportsChannelOverride(
    SportsChannelKind Kind,
    string? League = null,
    string? EspnTeamId = null,
    string? NetworkKey = null,
    string? Label = null)
{
    public static SportsChannelOverride ForTeam(string league, string espnTeamId, string? label = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(league);
        ArgumentException.ThrowIfNullOrWhiteSpace(espnTeamId);
        return new(SportsChannelKind.Team, league.Trim(), espnTeamId.Trim(), null, label);
    }

    public static SportsChannelOverride ForNetwork(string networkKey, string? label = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(networkKey);
        return new(SportsChannelKind.Network, null, null, networkKey.Trim(), label);
    }

    public static SportsChannelOverride NotSports()
        => new(SportsChannelKind.Excluded);
}
