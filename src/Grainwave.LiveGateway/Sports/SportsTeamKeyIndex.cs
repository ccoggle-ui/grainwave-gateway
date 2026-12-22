// SPDX-License-Identifier: AGPL-3.0-or-later

using Grainwave.LiveGateway.Storage;
using Grainwave.Sports;

namespace Grainwave.LiveGateway.Sports;

/// <summary>
/// Resolves the team keys clients follow with to catalogue teams, always within one league because
/// ESPN reuses team ids across leagues.
/// </summary>
/// <remarks>
/// A key is an ESPN team id (<c>"26"</c>) or a slug made from a team's name (<c>"utah-jazz"</c>),
/// short name or abbreviation. A name shared by several teams in the league resolves to none of them.
/// </remarks>
public sealed class SportsTeamKeyIndex
{
    private readonly HashSet<(string League, string EspnId)> _ids = [];

    // Most specific form first. A null id marks a form that several teams share.
    private readonly Dictionary<(string League, string Form), string?>[] _forms = [new(), new(), new()];

    /// <summary>
    /// Initializes a new instance of the <see cref="SportsTeamKeyIndex"/> class.
    /// </summary>
    /// <param name="teams">The catalogue teams keys may resolve to.</param>
    public SportsTeamKeyIndex(IEnumerable<SportsTeam> teams)
    {
        ArgumentNullException.ThrowIfNull(teams);

        foreach (var team in teams)
        {
            var league = NormalizeLeague(team.League);
            _ids.Add((league, team.EspnId));
            AddForm(_forms[0], league, team.DisplayName, team.EspnId);
            AddForm(_forms[1], league, team.ShortDisplayName, team.EspnId);
            AddForm(_forms[2], league, team.Abbreviation, team.EspnId);
        }
    }

    /// <summary>
    /// Finds the ESPN id of the team <paramref name="teamKey"/> means in <paramref name="league"/>.
    /// </summary>
    /// <returns>The ESPN team id, or <see langword="null"/> when no single team matches.</returns>
    public string? ResolveEspnId(string league, string teamKey)
    {
        var normalizedLeague = NormalizeLeague(league);
        var key = teamKey.Trim();
        if (key.All(char.IsAsciiDigit))
        {
            return _ids.Contains((normalizedLeague, key)) ? key : null;
        }

        var form = SportDetector.Fold(key);
        foreach (var forms in _forms)
        {
            if (forms.TryGetValue((normalizedLeague, form), out var espnId))
            {
                return espnId;
            }
        }

        return null;
    }

    /// <summary>
    /// Returns the one form of <paramref name="follow"/> that every key for the same team shares, or
    /// <paramref name="follow"/> itself when it names no catalogue team.
    /// </summary>
    public UserFollow Canonicalize(UserFollow follow) =>
        ResolveEspnId(follow.League, follow.TeamKey) is { } espnId
            ? new UserFollow(espnId, NormalizeLeague(follow.League))
            : follow;

    private static void AddForm(
        Dictionary<(string League, string Form), string?> forms,
        string league,
        string name,
        string espnId)
    {
        var form = SportDetector.Fold(name);
        if (form.Length > 0 && !forms.TryAdd((league, form), espnId))
        {
            forms[(league, form)] = null;
        }
    }

    private static string NormalizeLeague(string league) => league.Trim().ToLowerInvariant();
}
