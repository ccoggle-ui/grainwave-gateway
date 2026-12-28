// SPDX-License-Identifier: AGPL-3.0-or-later

using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Grainwave.LiveGateway.Auth;
using Grainwave.LiveGateway.Catalog;
using Grainwave.LiveGateway.Providers;
using Grainwave.LiveGateway.Sports;
using Grainwave.LiveGateway.Storage;
using Grainwave.Sports;
using Microsoft.AspNetCore.Mvc;
using SportsUserFollows = Grainwave.Sports.IUserFollows;

namespace Grainwave.LiveGateway.Endpoints;

/// <summary>
/// Viewer routes for the sports team catalogue: every catalogue league with its teams, and one team
/// with its channels and games.
/// Shares the <see cref="GatewayPolicies.LiveTvUser"/> authorization policy and the per-backend
/// channel visibility with the other <c>/api/v1/sports</c> endpoints.
/// </summary>
public static class SportsTeamsEndpoints
{
    private const int LargeLogoSize = 160;

    public static IEndpointRouteBuilder MapSportsTeamsEndpoints(this IEndpointRouteBuilder endpoints)
    {
        // As in MapSportsEndpoints: a host that composes only part of the gateway has no sports engine.
        if (endpoints.ServiceProvider.GetService<SportsService>() is null)
        {
            return endpoints;
        }

        var group = endpoints
            .MapGroup("/api/v1/sports")
            .RequireAuthorization(GatewayPolicies.LiveTvUser);

        group.MapGet("/teams", GetTeamsAsync);
        group.MapGet("/teams/{league}/{teamId}", GetTeamAsync);

        return endpoints;
    }

    private static async Task<IResult> GetTeamsAsync(
        HttpContext context,
        [FromServices] IUserStore users,
        [FromServices] IChannelCatalog channels,
        [FromServices] IProviderCatalogFilter providerCatalogFilter,
        [FromServices] ISportsTeamCatalogProvider teamCatalogProvider,
        [FromServices] ISportsChannelOverrideStore overrideStore,
        [FromServices] SportsChannelClassificationCache classificationCache,
        [FromServices] SportsUserFollows follows,
        CancellationToken cancellationToken)
    {
        var (caller, error) = await SportsEndpoints.ResolveCallerAsync(
            context,
            users,
            channels,
            providerCatalogFilter,
            cancellationToken);
        if (caller is null)
        {
            return error!;
        }

        var teamCatalog = teamCatalogProvider.Current;
        if (teamCatalog.Teams.Count == 0)
        {
            return SportsEndpoints.SportsNotReady();
        }

        var followed = await follows.GetFollowsAsync(caller.User.SiloUserId, cancellationToken);
        var followedTeams = ResolveFollowedTeams(teamCatalog, followed);
        var (key, teamChannels) = ClassifyTeamChannels(context, caller, teamCatalog, overrideStore, classificationCache);

        var leagues = SportsTeamCatalogService.CatalogLeagues
            .Select(league => new SportsTeamLeagueDto(
                league.Id,
                league.Name,
                teamCatalog.Teams
                    .Where(team => string.Equals(team.League, league.Id, StringComparison.OrdinalIgnoreCase))
                    .OrderBy(static team => team.DisplayName, StringComparer.OrdinalIgnoreCase)
                    .ThenBy(static team => team.EspnId, StringComparer.Ordinal)
                    .Select(team => ToTeamDto(team, followedTeams, teamChannels[(team.League, team.EspnId)].Count()))
                    .ToList()))
            .ToList();

        return WriteResponse(
            context,
            ComputeToken("teams-v1", caller, key, followed),
            new SportsTeamsResponse(leagues));
    }

    private static async Task<IResult> GetTeamAsync(
        string league,
        string teamId,
        string? tz,
        HttpContext context,
        [FromServices] IUserStore users,
        [FromServices] IChannelCatalog channels,
        [FromServices] IProviderCatalogFilter providerCatalogFilter,
        [FromServices] ISportsTeamCatalogProvider teamCatalogProvider,
        [FromServices] ISportsChannelOverrideStore overrideStore,
        [FromServices] SportsChannelClassificationCache classificationCache,
        [FromServices] SportsUserFollows follows,
        [FromServices] ScheduleCatalog scheduleCatalog,
        [FromServices] SportsService sports,
        [FromServices] SportsCatalogRefresher refresher,
        CancellationToken cancellationToken)
    {
        if (!SportsService.TryResolveScheduleWindow(
                from: null,
                SportsService.MaxScheduleDays,
                tz,
                sports.GetUtcNow(),
                out var rangeStart,
                out var rangeEnd,
                out var timeZone,
                out var resolvedTz,
                out _))
        {
            return SportsEndpoints.InvalidRequest();
        }

        var (caller, error) = await SportsEndpoints.ResolveCallerAsync(
            context,
            users,
            channels,
            providerCatalogFilter,
            cancellationToken);
        if (caller is null)
        {
            return error!;
        }

        var teamCatalog = teamCatalogProvider.Current;
        if (teamCatalog.Teams.Count == 0)
        {
            return SportsEndpoints.SportsNotReady();
        }

        var team = teamCatalog.Teams.FirstOrDefault(candidate =>
            string.Equals(candidate.League, league.Trim(), StringComparison.OrdinalIgnoreCase)
            && string.Equals(candidate.EspnId, teamId.Trim(), StringComparison.Ordinal));
        if (team is null)
        {
            return GatewayProblem.Result(StatusCodes.Status404NotFound, GatewayProblemCodes.NotFound);
        }

        var schedule = scheduleCatalog.Current;
        if (schedule is null)
        {
            refresher.RequestBuild();
            return SportsEndpoints.SportsNotReady();
        }

        var followed = await follows.GetFollowsAsync(caller.User.SiloUserId, cancellationToken);
        var (key, teamChannels) = ClassifyTeamChannels(context, caller, teamCatalog, overrideStore, classificationCache);
        var channelDtos = teamChannels[(team.League, team.EspnId)]
            .OrderBy(static entry => entry.Channel.Number ?? double.MaxValue)
            .ThenBy(static entry => entry.Channel.Name, StringComparer.OrdinalIgnoreCase)
            .ThenBy(static entry => entry.Channel.Id)
            .Select(entry => new SportsTeamChannelDto(
                SportsChannelId.Encode(caller.User.BackendId, entry.Channel.Id),
                entry.Channel.Number?.ToString("0.###", CultureInfo.InvariantCulture) ?? string.Empty,
                entry.Channel.Name,
                entry.Label,
                entry.Channel.LogoUrl))
            .ToList();

        // Its token covers the schedule generation, the day window, the time zone and what is on now.
        var prepared = sports.PrepareTeamSchedule(
            team,
            caller.Channels.ETag,
            caller.VisibilityHash,
            caller.VisibleChannelIds,
            schedule,
            followed,
            rangeStart,
            rangeEnd,
            SportsService.MaxScheduleDays,
            timeZone,
            resolvedTz);

        return WriteResponse(
            context,
            ComputeToken("team-v1", caller, key, followed, team.League, team.EspnId, prepared.Token),
            new SportsTeamDetailResponse(
                ToTeamDto(team, ResolveFollowedTeams(teamCatalog, followed), channelDtos.Count),
                channelDtos,
                prepared.BuildPayload().Response.Games));
    }

    /// <summary>
    /// Groups the caller's channels by the team they are classified as, from the same cache as the
    /// admin sports-channels page and the game links.
    /// </summary>
    private static (SportsChannelClassificationCacheKey Key, ILookup<(string League, string EspnId), TeamChannel> Channels) ClassifyTeamChannels(
        HttpContext context,
        SportsEndpoints.SportsCaller caller,
        SportsTeamCatalog teamCatalog,
        ISportsChannelOverrideStore overrideStore,
        SportsChannelClassificationCache classificationCache)
    {
        var backendId = caller.User.BackendId;
        var overrides = overrideStore.GetSnapshot(backendId);
        var teamarrIds = SportsChannelClassificationCache.BuildTeamarrChannelSet(
            context.RequestServices.GetService<ITeamarrEventChannelSource>());
        var key = SportsChannelClassificationCache.BuildKey(
            backendId,
            caller.RawChannels.ETag,
            teamCatalog.Revision,
            overrides.Revision,
            teamarrIds);
        var classifications = classificationCache
            .GetOrCompute(key, caller.RawChannels, teamCatalog, overrides.Overrides, teamarrIds)
            .Classifications;

        var teamChannels = new List<((string League, string EspnId) Team, TeamChannel Channel)>();
        foreach (var channel in caller.Channels.Channels)
        {
            if (classifications.TryGetValue(SportsChannelId.Encode(backendId, channel.Id), out var classification)
                && classification is { Kind: SportsChannelKind.Team, EspnTeamId: { } espnId, Leagues.Count: > 0 })
            {
                teamChannels.Add((
                    (classification.Leagues[0].ToLowerInvariant(), espnId),
                    new TeamChannel(channel, classification.Label)));
            }
        }

        return (key, teamChannels.ToLookup(static entry => entry.Team, static entry => entry.Channel));
    }

    private static HashSet<(string League, string EspnId)> ResolveFollowedTeams(
        SportsTeamCatalog teamCatalog,
        IReadOnlyList<FollowedTeamDto> followed)
    {
        var teamKeys = new SportsTeamKeyIndex(teamCatalog.Teams);
        var teams = new HashSet<(string, string)>();
        foreach (var follow in followed)
        {
            var teamKey = follow.EspnId.Length > 0 ? follow.EspnId : follow.Name;
            if (teamKeys.ResolveEspnId(follow.League, teamKey) is { } espnId)
            {
                teams.Add((follow.League.Trim().ToLowerInvariant(), espnId));
            }
        }

        return teams;
    }

    private static SportsTeamDto ToTeamDto(
        SportsTeam team,
        IReadOnlySet<(string League, string EspnId)> followedTeams,
        int channelCount) =>
        new(
            team.EspnId,
            team.League,
            team.DisplayName,
            team.ShortDisplayName,
            team.Abbreviation,
            team.Location,
            LeagueScheduleService.ToBoundedLogoUrl(team.Logo),
            LeagueScheduleService.ToBoundedLogoUrl(team.Logo, LargeLogoSize),
            LeagueScheduleService.ToDarkLogoUrl(team.Logo),
            team.Color,
            team.AltColor,
            followedTeams.Contains((team.League, team.EspnId)),
            channelCount);

    private static string ComputeToken(
        string kind,
        SportsEndpoints.SportsCaller caller,
        SportsChannelClassificationCacheKey key,
        IReadOnlyList<FollowedTeamDto> followed,
        params string[] extra)
    {
        var parts = new List<string>(7 + extra.Length + followed.Count + 1)
        {
            kind,
            key.BackendId,
            key.RawCatalogETag,
            caller.VisibilityHash,
            key.TeamCatalogRevision.ToString(CultureInfo.InvariantCulture),
            key.OverrideRevision.ToString(CultureInfo.InvariantCulture),
            key.TeamarrFingerprint,
        };
        parts.AddRange(extra);
        foreach (var f in followed
            .Select(static f => $"{f.League}:{f.EspnId}:{f.Name}".ToLowerInvariant())
            .Order(StringComparer.Ordinal))
        {
            parts.Add(f);
        }

        if (caller.AllowedSetHash is not null)
        {
            parts.Add(caller.Channels.ETag);
        }

        using var hasher = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        Span<byte> length = stackalloc byte[4];
        foreach (var part in parts)
        {
            var bytes = Encoding.UTF8.GetBytes(part);
            BitConverter.TryWriteBytes(length, bytes.Length);
            hasher.AppendData(length);
            hasher.AppendData(bytes);
        }

        return Convert.ToHexStringLower(hasher.GetHashAndReset())[..32];
    }

    private static IResult WriteResponse<T>(HttpContext context, string token, T response)
    {
        var utf8 = JsonSerializer.SerializeToUtf8Bytes(response);
        return SportsEndpoints.WritePayload(
            context,
            new CachedSportsPayload(token, utf8, SportsEndpoints.CompressGzip(utf8)),
            maxAgeSeconds: null);
    }

    private sealed record TeamChannel(Grainwave.LiveGateway.Catalog.CatalogChannel Channel, string? Label);
}
