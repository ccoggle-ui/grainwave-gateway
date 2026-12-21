// SPDX-License-Identifier: AGPL-3.0-or-later

using System.Collections.Generic;

namespace Grainwave.Sports;

/// <summary>
/// One team from the ESPN team catalogue (<c>/apis/site/v2/sports/{sport}/{league}/teams</c>).
/// Filled by the gateway's catalogue service and read by the channel classifier.
/// </summary>
/// <param name="League">League id from <see cref="Leagues"/>, for example <c>nfl</c>.</param>
/// <param name="EspnId">ESPN team id, unique within the league.</param>
/// <param name="DisplayName">Full name, for example "Arizona Cardinals".</param>
/// <param name="ShortDisplayName">Short name, for example "Cardinals".</param>
/// <param name="Abbreviation">For example "ARI".</param>
/// <param name="Location">For example "Arizona".</param>
/// <param name="Nickname">ESPN <c>name</c>, for example "Cardinals".</param>
/// <param name="Color">Primary colour as <c>#RRGGBB</c>, or null.</param>
/// <param name="AltColor">Alternate colour as <c>#RRGGBB</c>, or null.</param>
/// <param name="Logo">Logo URL as ESPN sends it, or null.</param>
public sealed record SportsTeam(
    string League,
    string EspnId,
    string DisplayName,
    string ShortDisplayName,
    string Abbreviation,
    string Location,
    string Nickname,
    string? Color,
    string? AltColor,
    string? Logo);

/// <summary>The team catalogue at one revision.</summary>
/// <param name="Revision">Changes whenever any team changes; empty catalogue uses 0.</param>
/// <param name="Teams">All teams across the catalogue leagues.</param>
public sealed record SportsTeamCatalog(long Revision, IReadOnlyList<SportsTeam> Teams)
{
    public static SportsTeamCatalog Empty { get; } = new(0, []);
}
