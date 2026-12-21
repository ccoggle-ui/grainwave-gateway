// SPDX-License-Identifier: AGPL-3.0-or-later

using System.Collections.Concurrent;
using System.Globalization;
using System.Text;
using System.Text.Json;
using Grainwave.LiveGateway.Auth;
using Grainwave.LiveGateway.Backends;
using Grainwave.LiveGateway.Catalog;
using Grainwave.LiveGateway.Sports;
using Grainwave.LiveGateway.Storage;
using Grainwave.Sports;
using Microsoft.AspNetCore.Mvc;

namespace Grainwave.LiveGateway.Endpoints;

/// <summary>
/// Admin routes for per-backend sports channel overrides.
/// Mapped under the <c>/admin/api</c> group so they inherit <c>SiloAdmin</c>, CSRF validation,
/// and the admin listener gate.
/// </summary>
public static class AdminSportsEndpoints
{
    private const string LiveSportsGroupPrefix = "Live Sports";
    private const int TeamarrNumberMin = 7000;
    private const int TeamarrNumberMax = 7999;
    private const int MaxActorHeaderLength = 128;
    private const int MaxChannelNameLength = 512;
    private const int MaxLabelLength = 200;

    public static RouteGroupBuilder MapAdminSportsEndpoints(this RouteGroupBuilder adminGroup)
    {
        adminGroup.MapGet("/backends/{id}/sports-channels", GetSportsChannelsAsync);
        adminGroup.MapPut("/backends/{id}/sports-channels", PutSportsChannelsAsync);
        return adminGroup;
    }

    private static async Task<IResult> GetSportsChannelsAsync(
        string id,
        HttpContext httpContext,
        [FromServices] IBackendRegistry backends,
        [FromServices] IChannelCatalog channels,
        [FromServices] ISportsTeamCatalogProvider teamCatalogProvider,
        [FromServices] SportsChannelOverrideStore overrideStore,
        [FromServices] SportsChannelClassificationCache classificationCache,
        CancellationToken cancellationToken)
    {
        var backend = backends.Find(id);
        if (backend is null)
        {
            return GatewayProblem.Result(
                StatusCodes.Status404NotFound,
                GatewayProblemCodes.UnknownBackend);
        }

        var snapshot = await channels.GetSnapshotAsync(backend.Id, cancellationToken);
        if (snapshot is null)
        {
            return GatewayProblem.Result(
                StatusCodes.Status503ServiceUnavailable,
                GatewayProblemCodes.CatalogUnavailable);
        }

        var teamCatalog = teamCatalogProvider.Current;
        var overrideDocument = await overrideStore.GetDocumentAsync(backend.Id, cancellationToken);
        var overrideMap = overrideStore.GetSnapshot(backend.Id).Overrides;
        var teamarrIds = BuildTeamarrChannelSet(httpContext.RequestServices.GetService<ITeamarrEventChannelSource>());

        var key = new SportsChannelClassificationCacheKey(
            backend.Id,
            snapshot.ETag,
            teamCatalog.Revision,
            overrideDocument.Revision);

        var classified = classificationCache.GetOrCompute(
            key,
            () => ClassifySnapshot(backend.Id, snapshot, teamCatalog, overrideMap, teamarrIds));

        var teams = teamCatalog.Teams
            .OrderBy(static t => t.League, StringComparer.OrdinalIgnoreCase)
            .ThenBy(static t => t.DisplayName, StringComparer.OrdinalIgnoreCase)
            .Select(static t => new SportsTeamOptionDto(t.League, t.EspnId, t.DisplayName))
            .ToList();

        var networks = SportsNetworkTable.All
            .OrderBy(static n => n.DisplayName, StringComparer.OrdinalIgnoreCase)
            .Select(static n => new SportsNetworkOptionDto(n.Key, n.DisplayName))
            .ToList();

        var overrides = BuildOverrideDtos(backend.Id, snapshot, overrideDocument.Overrides);

        httpContext.Response.Headers.ETag = FormatETag(overrideDocument.Revision);
        httpContext.Response.Headers.CacheControl = "no-store";

        return Results.Ok(new AdminSportsChannelsResponse(
            overrideDocument.Revision,
            overrides,
            classified.Detected,
            classified.Unresolved,
            teams,
            networks));
    }

    private static async Task<IResult> PutSportsChannelsAsync(
        string id,
        HttpContext httpContext,
        [FromServices] IBackendRegistry backends,
        [FromServices] IChannelCatalog channels,
        [FromServices] ISportsTeamCatalogProvider teamCatalogProvider,
        [FromServices] SportsChannelOverrideStore overrideStore,
        [FromServices] SportsScheduleResponseCache scheduleCache,
        [FromServices] ISportsRebuildTrigger rebuildTrigger,
        CancellationToken cancellationToken)
    {
        var backend = backends.Find(id);
        if (backend is null)
        {
            return GatewayProblem.Result(
                StatusCodes.Status404NotFound,
                GatewayProblemCodes.UnknownBackend);
        }

        var ifMatchError = AdminConcurrency.RequireIfMatch(httpContext, out var ifMatch);
        if (ifMatchError is not null)
        {
            return ifMatchError;
        }

        PutSportsChannelsRequest? request;
        try
        {
            request = await httpContext.Request.ReadFromJsonAsync<PutSportsChannelsRequest>(
                cancellationToken);
        }
        catch (Exception ex) when (ex is JsonException or NotSupportedException)
        {
            return ValidationProblem(["Request body must be valid JSON."]);
        }

        if (request?.Overrides is null)
        {
            return ValidationProblem(["Request body must include an 'overrides' array."]);
        }

        var snapshot = await channels.GetSnapshotAsync(backend.Id, cancellationToken);
        if (snapshot is null)
        {
            return GatewayProblem.Result(
                StatusCodes.Status503ServiceUnavailable,
                GatewayProblemCodes.CatalogUnavailable);
        }

        var teamCatalog = teamCatalogProvider.Current;
        var teamarrIds = BuildTeamarrChannelSet(httpContext.RequestServices.GetService<ITeamarrEventChannelSource>());
        var (validated, errors) = ValidateOverrides(backend.Id, snapshot, teamCatalog, teamarrIds, request.Overrides);
        if (errors.Count > 0)
        {
            return ValidationProblem(errors);
        }

        var actor = ResolveActor(httpContext);
        var reportedActor = ReadReportedActor(httpContext.Request);

        var writeResult = await overrideStore.ReplaceDocumentAsync(
            backend.Id,
            validated,
            ifMatch,
            actor,
            reportedActor,
            cancellationToken);

        if (writeResult.PreconditionFailed)
        {
            httpContext.Response.Headers.ETag = FormatETag(writeResult.Document.Revision);
            return GatewayProblem.Result(
                StatusCodes.Status412PreconditionFailed,
                GatewayProblemCodes.PreconditionFailed);
        }

        scheduleCache.Clear();
        rebuildTrigger.RequestRebuild();

        var responseOverrides = BuildOverrideDtos(backend.Id, snapshot, writeResult.Document.Overrides);
        httpContext.Response.Headers.ETag = FormatETag(writeResult.Document.Revision);
        httpContext.Response.Headers.CacheControl = "no-store";

        return Results.Ok(new PutSportsChannelsResponse(
            writeResult.Document.Revision,
            responseOverrides));
    }

    private static (List<SportsChannelOverrideEntry> Entries, List<string> Errors) ValidateOverrides(
        string backendId,
        ChannelCatalogSnapshot snapshot,
        SportsTeamCatalog teamCatalog,
        IReadOnlySet<string> teamarrIds,
        IReadOnlyList<SportsChannelOverrideInputDto> inputs)
    {
        var groupsById = BuildGroupNameMap(snapshot);
        var teamsByKey = BuildTeamLookup(teamCatalog);
        var seenChannelIds = new HashSet<string>(StringComparer.Ordinal);
        var entries = new List<SportsChannelOverrideEntry>(inputs.Count);
        var errors = new List<string>();

        for (var i = 0; i < inputs.Count; i++)
        {
            var input = inputs[i];
            if (input is null)
            {
                errors.Add($"overrides[{i}]: entry cannot be null.");
                continue;
            }

            var channelId = input.ChannelId?.Trim() ?? string.Empty;
            if (string.IsNullOrEmpty(channelId))
            {
                errors.Add($"overrides[{i}].channelId: required.");
                continue;
            }

            if (!SportsChannelId.TryDecode(channelId, out var decodedBackendId, out var rawChannelId))
            {
                errors.Add($"overrides[{i}].channelId: '{channelId}' is not a valid encoded sports channel id.");
                continue;
            }

            if (!string.Equals(decodedBackendId, backendId, StringComparison.Ordinal))
            {
                errors.Add($"overrides[{i}].channelId: '{channelId}' belongs to backend '{decodedBackendId}', not '{backendId}'.");
                continue;
            }

            if (!seenChannelIds.Add(channelId))
            {
                errors.Add($"overrides[{i}].channelId: duplicate entry for '{channelId}'.");
                continue;
            }

            if (!snapshot.TryGetChannel(rawChannelId, out var rawChannel) || rawChannel is null)
            {
                errors.Add($"overrides[{i}].channelId: channel '{channelId}' does not exist in backend '{backendId}'.");
                continue;
            }

            var groupName = groupsById.GetValueOrDefault(rawChannel.GroupId);
            if (IsTeamarrChannel(rawChannel, groupName, channelId, teamarrIds))
            {
                errors.Add($"overrides[{i}].channelId: Teamarr channel '{channelId}' cannot be overridden.");
                continue;
            }

            var channelName = string.IsNullOrWhiteSpace(input.ChannelName)
                ? rawChannel.Name
                : input.ChannelName.Trim();
            if (channelName.Length > MaxChannelNameLength || channelName.Any(char.IsControl))
            {
                errors.Add($"overrides[{i}].channelName: must be at most {MaxChannelNameLength} characters with no control characters.");
                continue;
            }

            var label = string.IsNullOrWhiteSpace(input.Label) ? null : input.Label.Trim();
            if (label is not null && (label.Length > MaxLabelLength || label.Any(char.IsControl)))
            {
                errors.Add($"overrides[{i}].label: must be at most {MaxLabelLength} characters with no control characters.");
                continue;
            }

            var kind = input.Kind?.Trim().ToLowerInvariant() ?? string.Empty;
            switch (kind)
            {
                case SportsChannelOverrideKinds.Team:
                {
                    var league = input.League?.Trim().ToLowerInvariant() ?? string.Empty;
                    var teamId = input.TeamId?.Trim() ?? string.Empty;
                    if (string.IsNullOrEmpty(league) || string.IsNullOrEmpty(teamId))
                    {
                        errors.Add($"overrides[{i}]: team override requires both 'league' and 'teamId'.");
                        continue;
                    }

                    if (!string.IsNullOrWhiteSpace(input.NetworkKey))
                    {
                        errors.Add($"overrides[{i}].networkKey: must be omitted for team overrides.");
                        continue;
                    }

                    if (!teamsByKey.TryGetValue((league, teamId), out var team))
                    {
                        errors.Add($"overrides[{i}]: unknown team '{league}:{teamId}' in current team catalogue.");
                        continue;
                    }

                    entries.Add(new SportsChannelOverrideEntry(
                        channelId,
                        channelName,
                        SportsChannelOverrideKinds.Team,
                        team.League,
                        team.EspnId,
                        null,
                        label));
                    break;
                }

                case SportsChannelOverrideKinds.Network:
                {
                    var networkKey = input.NetworkKey?.Trim() ?? string.Empty;
                    if (string.IsNullOrEmpty(networkKey))
                    {
                        errors.Add($"overrides[{i}].networkKey: required for network overrides.");
                        continue;
                    }

                    if (!string.IsNullOrWhiteSpace(input.League) || !string.IsNullOrWhiteSpace(input.TeamId))
                    {
                        errors.Add($"overrides[{i}]: league and teamId must be omitted for network overrides.");
                        continue;
                    }

                    if (!SportsNetworkTable.TryGetByKey(networkKey, out var network))
                    {
                        errors.Add($"overrides[{i}].networkKey: unknown network '{networkKey}'.");
                        continue;
                    }

                    entries.Add(new SportsChannelOverrideEntry(
                        channelId,
                        channelName,
                        SportsChannelOverrideKinds.Network,
                        null,
                        null,
                        network.Key,
                        label));
                    break;
                }

                case SportsChannelOverrideKinds.Excluded:
                {
                    if (!string.IsNullOrWhiteSpace(input.League)
                        || !string.IsNullOrWhiteSpace(input.TeamId)
                        || !string.IsNullOrWhiteSpace(input.NetworkKey))
                    {
                        errors.Add($"overrides[{i}]: league, teamId, and networkKey must be omitted for excluded overrides.");
                        continue;
                    }

                    entries.Add(new SportsChannelOverrideEntry(
                        channelId,
                        channelName,
                        SportsChannelOverrideKinds.Excluded,
                        null,
                        null,
                        null,
                        null));
                    break;
                }

                default:
                    errors.Add($"overrides[{i}].kind: must be 'team', 'network', or 'excluded'.");
                    break;
            }
        }

        return (entries, errors);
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

        return new ClassifiedChannelsResult(detected, unresolved);
    }

    private static List<SportsChannelOverrideDto> BuildOverrideDtos(
        string backendId,
        ChannelCatalogSnapshot snapshot,
        IReadOnlyList<SportsChannelOverrideEntry> entries)
    {
        var result = new List<SportsChannelOverrideDto>(entries.Count);
        foreach (var entry in entries)
        {
            var nameChanged = false;
            if (SportsChannelId.TryDecode(entry.ChannelId, out var decodedBackendId, out var rawChannelId)
                && string.Equals(decodedBackendId, backendId, StringComparison.Ordinal)
                && snapshot.TryGetChannel(rawChannelId, out var currentChannel)
                && currentChannel is not null)
            {
                nameChanged = !string.Equals(currentChannel.Name, entry.ChannelName, StringComparison.Ordinal);
            }

            result.Add(new SportsChannelOverrideDto(
                entry.ChannelId,
                entry.ChannelName,
                entry.Kind,
                entry.League,
                entry.TeamId,
                entry.NetworkKey,
                entry.Label,
                nameChanged));
        }

        return result;
    }

    private static Dictionary<int, string> BuildGroupNameMap(ChannelCatalogSnapshot snapshot)
    {
        var map = new Dictionary<int, string>(snapshot.Groups.Count);
        foreach (var group in snapshot.Groups)
        {
            map[group.Id] = group.Name;
        }

        return map;
    }

    private static Dictionary<(string League, string EspnId), SportsTeam> BuildTeamLookup(SportsTeamCatalog catalog)
    {
        var map = new Dictionary<(string, string), SportsTeam>(catalog.Teams.Count);
        foreach (var team in catalog.Teams)
        {
            map[(team.League.ToLowerInvariant(), team.EspnId)] = team;
        }

        return map;
    }

    private static HashSet<string> BuildTeamarrChannelSet(ITeamarrEventChannelSource? teamarrSource)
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

    /// <summary>
    /// Mirrors <c>GameIndex.IsTeamarr</c> (internal to <c>Grainwave.Sports</c>): Teamarr metadata,
    /// <c>teamarr-event-</c> EPG id prefix, <c>Live Sports</c> group prefix, or channel 7000-7999.
    /// </summary>
    private static bool IsTeamarrChannel(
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

    private static string FormatKind(SportsChannelKind kind) => kind switch
    {
        SportsChannelKind.Team => "team",
        SportsChannelKind.Network => "network",
        SportsChannelKind.Matchup => "matchup",
        SportsChannelKind.Excluded => "excluded",
        _ => "none",
    };

    private static string FormatETag(long revision) =>
        string.Create(CultureInfo.InvariantCulture, $"\"{revision}\"");

    private static string ResolveActor(HttpContext httpContext) =>
        httpContext.User.FindFirst(SiloClaims.Username)?.Value
        ?? httpContext.User.FindFirst(SiloClaims.UserId)?.Value
        ?? "admin";

    private static string? ReadReportedActor(HttpRequest request)
    {
        if (!request.Headers.TryGetValue(AdminEndpoints.AdminActorHeaderName, out var values) || values.Count == 0)
        {
            return null;
        }

        var raw = values[0];
        if (string.IsNullOrEmpty(raw))
        {
            return null;
        }

        var builder = new StringBuilder(Math.Min(raw.Length, MaxActorHeaderLength));
        foreach (var ch in raw)
        {
            if (!char.IsControl(ch))
            {
                builder.Append(ch);
            }
        }

        var trimmed = builder.ToString().Trim();
        if (trimmed.Length == 0)
        {
            return null;
        }

        return trimmed.Length > MaxActorHeaderLength
            ? trimmed[..MaxActorHeaderLength]
            : trimmed;
    }

    private static IResult ValidationProblem(IReadOnlyList<string> errors) =>
        Results.Json(
            new ValidationProblemBody(
                "urn:grainwave:problem:" + GatewayProblemCodes.InvalidRequest,
                "Invalid request",
                StatusCodes.Status400BadRequest,
                "One or more sports channel overrides are invalid.",
                GatewayProblemCodes.InvalidRequest,
                errors),
            contentType: GatewayProblem.ContentType,
            statusCode: StatusCodes.Status400BadRequest);

    private sealed record ValidationProblemBody(
        string Type,
        string Title,
        int Status,
        string Detail,
        string Code,
        IReadOnlyList<string> Errors);
}

public sealed record SportsChannelClassificationCacheKey(
    string BackendId,
    string RawCatalogETag,
    long TeamCatalogRevision,
    long OverrideRevision);

public sealed record ClassifiedChannelsResult(
    IReadOnlyList<ClassifiedSportsChannelDto> Detected,
    IReadOnlyList<ClassifiedSportsChannelDto> Unresolved);

/// <summary>
/// Keeps the latest classification result per backend, invalidated whenever the raw catalog ETag,
/// team catalogue revision, or override revision changes.
/// </summary>
public sealed class SportsChannelClassificationCache
{
    private readonly ConcurrentDictionary<string, CacheEntry> _entries = new(StringComparer.Ordinal);

    public ClassifiedChannelsResult GetOrCompute(
        SportsChannelClassificationCacheKey key,
        Func<ClassifiedChannelsResult> compute)
    {
        ArgumentNullException.ThrowIfNull(key);
        ArgumentNullException.ThrowIfNull(compute);

        if (_entries.TryGetValue(key.BackendId, out var existing) && existing.Key == key)
        {
            return existing.Result;
        }

        var computed = compute();
        _entries[key.BackendId] = new CacheEntry(key, computed);
        return computed;
    }

    private sealed record CacheEntry(
        SportsChannelClassificationCacheKey Key,
        ClassifiedChannelsResult Result);
}

public sealed record AdminSportsChannelsResponse(
    long Revision,
    IReadOnlyList<SportsChannelOverrideDto> Overrides,
    IReadOnlyList<ClassifiedSportsChannelDto> Detected,
    IReadOnlyList<ClassifiedSportsChannelDto> Unresolved,
    IReadOnlyList<SportsTeamOptionDto> Teams,
    IReadOnlyList<SportsNetworkOptionDto> Networks);

public sealed record PutSportsChannelsResponse(
    long Revision,
    IReadOnlyList<SportsChannelOverrideDto> Overrides);

public sealed record PutSportsChannelsRequest(
    IReadOnlyList<SportsChannelOverrideInputDto>? Overrides);

public sealed record SportsChannelOverrideInputDto(
    string? ChannelId,
    string? ChannelName,
    string? Kind,
    string? League,
    string? TeamId,
    string? NetworkKey,
    string? Label);

public sealed record SportsChannelOverrideDto(
    string ChannelId,
    string ChannelName,
    string Kind,
    string? League,
    string? TeamId,
    string? NetworkKey,
    string? Label,
    bool NameChanged);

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

public sealed record SportsTeamOptionDto(
    string League,
    string Id,
    string Name);

public sealed record SportsNetworkOptionDto(
    string Key,
    string Name);
