// SPDX-License-Identifier: AGPL-3.0-or-later

using System.Collections.Concurrent;
using System.Collections.Frozen;
using System.Globalization;
using Grainwave.LiveGateway.Catalog;
using Grainwave.Sports;

namespace Grainwave.LiveGateway.Sports;

public sealed record SportsChannelClassificationCacheKey(
    string BackendId,
    string RawCatalogETag,
    long TeamCatalogRevision,
    long OverrideRevision,
    string TeamarrFingerprint = "");

public sealed record ClassifiedChannelsResult(
    IReadOnlyDictionary<string, SportsChannelClassification> Classifications,
    IReadOnlyList<ClassifiedSportsChannelDto> Detected,
    IReadOnlyList<ClassifiedSportsChannelDto> Unresolved);

public sealed record ClassifiedSportsChannelDto(
    string ChannelId,
    string Name,
    string? Group,
    string Kind,
    IReadOnlyList<string> Leagues,
    string? TeamId,
    string? TeamName,
    string? NetworkKey,
    string? Label,
    string Reason);

/// <summary>
/// Shared per-backend channel classification cache used by both the admin sports-channels route
/// and <see cref="GatewaySportsChannelLinkSource"/> so both always observe the exact same
/// classifications. Invalidated whenever the raw catalog ETag, team catalogue revision, override
/// revision, or backend's Teamarr channel set changes.
/// </summary>
public sealed class SportsChannelClassificationCache
{
    private const string LiveSportsGroupPrefix = "Live Sports";
    private const int TeamarrNumberMin = 7000;
    private const int TeamarrNumberMax = 7999;

    private readonly ConcurrentDictionary<string, CacheEntry> _entries = new(StringComparer.Ordinal);

    public static SportsChannelClassificationCacheKey BuildKey(
        string backendId,
        string rawCatalogETag,
        long teamCatalogRevision,
        long overrideRevision,
        IReadOnlySet<string> teamarrIds) =>
        new(
            backendId,
            rawCatalogETag,
            teamCatalogRevision,
            overrideRevision,
            ComputeTeamarrFingerprint(backendId, teamarrIds));

    public ClassifiedChannelsResult GetOrCompute(
        SportsChannelClassificationCacheKey key,
        ChannelCatalogSnapshot snapshot,
        SportsTeamCatalog teamCatalog,
        IReadOnlyDictionary<string, SportsChannelOverride> overrides,
        IReadOnlySet<string> teamarrIds)
    {
        ArgumentNullException.ThrowIfNull(key);
        ArgumentNullException.ThrowIfNull(snapshot);
        ArgumentNullException.ThrowIfNull(teamCatalog);
        ArgumentNullException.ThrowIfNull(overrides);
        ArgumentNullException.ThrowIfNull(teamarrIds);

        if (_entries.TryGetValue(key.BackendId, out var existing) && existing.Key == key)
        {
            return existing.Result;
        }

        var computed = ClassifySnapshot(key.BackendId, snapshot, teamCatalog, overrides, teamarrIds);
        _entries[key.BackendId] = new CacheEntry(key, computed);
        return computed;
    }

    public static HashSet<string> BuildTeamarrChannelSet(ITeamarrEventChannelSource? teamarrSource)
    {
        if (teamarrSource is null)
        {
            return [];
        }

        var events = teamarrSource.GetEventChannels();
        if (events.Count == 0)
        {
            return [];
        }

        var set = new HashSet<string>(events.Count, StringComparer.Ordinal);
        foreach (var ev in events)
        {
            set.Add(ev.ChannelId);
        }

        return set;
    }

    public static string ComputeTeamarrFingerprint(string backendId, IReadOnlySet<string> teamarrIds)
    {
        if (teamarrIds.Count == 0)
        {
            return string.Empty;
        }

        var prefix = backendId + ":";
        List<string>? relevant = null;
        foreach (var id in teamarrIds)
        {
            if (id.StartsWith(prefix, StringComparison.Ordinal))
            {
                relevant ??= [];
                relevant.Add(id);
            }
        }

        if (relevant is null)
        {
            return string.Empty;
        }

        relevant.Sort(StringComparer.Ordinal);
        return string.Join('|', relevant);
    }

    public static Dictionary<int, string> BuildGroupNameMap(ChannelCatalogSnapshot snapshot)
    {
        var map = new Dictionary<int, string>(snapshot.Groups.Count);
        foreach (var group in snapshot.Groups)
        {
            map[group.Id] = group.Name;
        }

        return map;
    }

    public static Dictionary<(string League, string EspnId), SportsTeam> BuildTeamLookup(SportsTeamCatalog catalog)
    {
        var map = new Dictionary<(string, string), SportsTeam>(catalog.Teams.Count);
        foreach (var team in catalog.Teams)
        {
            map[(team.League.ToLowerInvariant(), team.EspnId)] = team;
        }

        return map;
    }

    /// <summary>
    /// Mirrors <c>GameIndex.IsTeamarr</c> (internal to <c>Grainwave.Sports</c>): Teamarr metadata,
    /// <c>teamarr-event-</c> EPG id prefix, <c>Live Sports</c> group prefix, or channel 7000-7999.
    /// </summary>
    public static bool IsTeamarrChannel(
        Grainwave.LiveGateway.Catalog.CatalogChannel channel,
        string? groupName,
        string encodedChannelId,
        IReadOnlySet<string> teamarrIds)
    {
        if (teamarrIds.Contains(encodedChannelId))
        {
            return true;
        }

        var tvgId = channel.TvgId?.Trim();
        if (!string.IsNullOrEmpty(tvgId)
            && tvgId.StartsWith(GameIndex.TeamarrEventTvgIdPrefix, StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        var group = groupName?.Trim();
        if (!string.IsNullOrEmpty(group)
            && group.StartsWith(LiveSportsGroupPrefix, StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        var numberText = channel.Number?.ToString("0.###", CultureInfo.InvariantCulture);
        return int.TryParse(numberText, NumberStyles.Integer, CultureInfo.InvariantCulture, out var number)
            && number is >= TeamarrNumberMin and <= TeamarrNumberMax;
    }

    private static ClassifiedChannelsResult ClassifySnapshot(
        string backendId,
        ChannelCatalogSnapshot snapshot,
        SportsTeamCatalog teamCatalog,
        IReadOnlyDictionary<string, SportsChannelOverride> overrides,
        IReadOnlySet<string> teamarrIds)
    {
        var groupsById = BuildGroupNameMap(snapshot);
        var teamsByKey = BuildTeamLookup(teamCatalog);

        var classifications = new Dictionary<string, SportsChannelClassification>(StringComparer.Ordinal);
        var detected = new List<ClassifiedSportsChannelDto>();
        var unresolved = new List<ClassifiedSportsChannelDto>();

        foreach (var channel in snapshot.Channels)
        {
            var encodedId = SportsChannelId.Encode(backendId, channel.Id);
            var groupName = groupsById.GetValueOrDefault(channel.GroupId);

            if (IsTeamarrChannel(channel, groupName, encodedId, teamarrIds))
            {
                detected.Add(new ClassifiedSportsChannelDto(
                    encodedId,
                    channel.Name,
                    groupName,
                    "teamarr",
                    [],
                    null,
                    null,
                    null,
                    null,
                    "teamarr"));
                continue;
            }

            overrides.TryGetValue(encodedId, out var channelOverride);
            var result = SportsChannelClassifier.Classify(channel.Name, groupName, teamCatalog, channelOverride);

            if (result.Kind != SportsChannelKind.None)
            {
                classifications[encodedId] = result;

                string? teamName = null;
                if (result.Kind == SportsChannelKind.Team
                    && result.EspnTeamId is not null
                    && result.Leagues.Count > 0
                    && teamsByKey.TryGetValue((result.Leagues[0].ToLowerInvariant(), result.EspnTeamId), out var matchedTeam))
                {
                    teamName = matchedTeam.DisplayName;
                }

                detected.Add(new ClassifiedSportsChannelDto(
                    encodedId,
                    channel.Name,
                    groupName,
                    FormatKind(result.Kind),
                    result.Leagues,
                    result.EspnTeamId,
                    teamName,
                    result.NetworkKey,
                    result.Label,
                    result.Reason));
            }
            else if (!string.Equals(result.Reason, "placeholder", StringComparison.Ordinal))
            {
                var context = LeagueTokens.ResolveContext(channel.Name, groupName);
                if (context is { Leagues.Count: > 0 })
                {
                    unresolved.Add(new ClassifiedSportsChannelDto(
                        encodedId,
                        channel.Name,
                        groupName,
                        "none",
                        context.Leagues,
                        null,
                        null,
                        null,
                        null,
                        result.Reason));
                }
            }
        }

        var frozenClassifications = classifications.Count == 0
            ? FrozenDictionary<string, SportsChannelClassification>.Empty
            : classifications.ToFrozenDictionary(StringComparer.Ordinal);

        return new ClassifiedChannelsResult(frozenClassifications, detected, unresolved);
    }

    private static string FormatKind(SportsChannelKind kind) => kind switch
    {
        SportsChannelKind.Team => "team",
        SportsChannelKind.Network => "network",
        SportsChannelKind.Matchup => "matchup",
        SportsChannelKind.Excluded => "excluded",
        _ => "none",
    };

    private sealed record CacheEntry(
        SportsChannelClassificationCacheKey Key,
        ClassifiedChannelsResult Result);
}
