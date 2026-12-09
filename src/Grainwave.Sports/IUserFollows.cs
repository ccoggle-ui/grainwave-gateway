// SPDX-License-Identifier: AGPL-3.0-or-later
// Ported from JellyLive (owner-authored, relicensed by the author).

using System.Collections.Generic;
using System.Text.Json.Serialization;
using System.Threading;
using System.Threading.Tasks;

namespace Grainwave.Sports;

/// <summary>
/// Followed team entry used to mark games as followed and personalize schedule views.
/// </summary>
/// <param name="League">League identifier (for example, <c>"nfl"</c> or <c>"nba"</c>).</param>
/// <param name="EspnId">Optional ESPN team identifier.</param>
/// <param name="Name">Optional team display name, abbreviation, or team key.</param>
public sealed record FollowedTeamDto(
    [property: JsonPropertyName("league")] string League,
    [property: JsonPropertyName("espnId")] string EspnId,
    [property: JsonPropertyName("name")] string Name);

/// <summary>
/// Supplies per-user followed teams for <see cref="SportsService"/>, decoupling
/// sports response shaping from the gateway persistence store.
/// </summary>
public interface IUserFollows
{
    /// <summary>
    /// Returns the followed teams for <paramref name="userId"/>.
    /// </summary>
    /// <param name="userId">Caller's Silo user identifier.</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <returns>The user's followed teams (empty if none).</returns>
    Task<IReadOnlyList<FollowedTeamDto>> GetFollowsAsync(
        string userId,
        CancellationToken cancellationToken = default);
}
