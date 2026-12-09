// SPDX-License-Identifier: AGPL-3.0-or-later

using System.Globalization;
using Grainwave.Sports;
using StoreUserFollows = Grainwave.LiveGateway.Storage.IUserFollows;

namespace Grainwave.LiveGateway.Sports;

/// <summary>
/// Adapts the SQLite store's per-user follows to the sports layer's <see cref="IUserFollows"/>,
/// so <see cref="SportsService"/> marks the caller's teams as followed without the store taking
/// a dependency on the sports engine.
/// </summary>
/// <remarks>
/// A stored follow is a <c>(teamKey, league)</c> pair. The sports layer matches a followed team on
/// the ESPN team id when both sides have one, otherwise on the team name or abbreviation, so the
/// adapter derives those from the key: an all-digit key is an ESPN team id, and any other key is
/// shown as a name with its separators folded to spaces (<c>"utah-jazz"</c> becomes
/// <c>"utah jazz"</c>, which matches <c>"Utah Jazz"</c> case-insensitively).
/// </remarks>
public sealed class SportsUserFollowsAdapter : IUserFollows
{
    private readonly StoreUserFollows _store;

    /// <summary>
    /// Initializes a new instance of the <see cref="SportsUserFollowsAdapter"/> class.
    /// </summary>
    /// <param name="store">The store that owns the <c>follows</c> table.</param>
    public SportsUserFollowsAdapter(StoreUserFollows store)
    {
        ArgumentNullException.ThrowIfNull(store);
        _store = store;
    }

    /// <inheritdoc />
    public async Task<IReadOnlyList<FollowedTeamDto>> GetFollowsAsync(
        string userId,
        CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(userId))
        {
            return Array.Empty<FollowedTeamDto>();
        }

        var follows = await _store.GetFollowsAsync(userId, cancellationToken).ConfigureAwait(false);
        if (follows.Count == 0)
        {
            return Array.Empty<FollowedTeamDto>();
        }

        var mapped = new List<FollowedTeamDto>(follows.Count);
        foreach (var follow in follows)
        {
            var teamKey = follow.TeamKey?.Trim();
            var league = follow.League?.Trim();
            if (string.IsNullOrEmpty(teamKey) || string.IsNullOrEmpty(league))
            {
                continue;
            }

            mapped.Add(new FollowedTeamDto(
                league,
                IsEspnTeamId(teamKey) ? teamKey : string.Empty,
                IsEspnTeamId(teamKey) ? string.Empty : ToTeamName(teamKey)));
        }

        return mapped;
    }

    private static bool IsEspnTeamId(string value)
        => value.All(static c => c is >= '0' and <= '9')
            && int.TryParse(value, NumberStyles.None, CultureInfo.InvariantCulture, out _);

    private static string ToTeamName(string teamKey)
        => teamKey.Replace('-', ' ').Replace('_', ' ').Replace('.', ' ').Trim();
}
