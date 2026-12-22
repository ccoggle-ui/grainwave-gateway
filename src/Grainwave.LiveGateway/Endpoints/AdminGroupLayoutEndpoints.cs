// SPDX-License-Identifier: AGPL-3.0-or-later
using Grainwave.LiveGateway.Auth;
using Grainwave.LiveGateway.Backends;
using Grainwave.LiveGateway.Catalog;
using Microsoft.AspNetCore.Mvc;

namespace Grainwave.LiveGateway.Endpoints;

/// <summary>
/// Admin routes for per-backend channel group layout.
/// Mapped under the <c>/admin/api</c> group so they inherit <c>SiloAdmin</c>, CSRF validation,
/// and the admin listener gate.
/// </summary>
public static class AdminGroupLayoutEndpoints
{
    public static RouteGroupBuilder MapAdminGroupLayoutEndpoints(this RouteGroupBuilder adminGroup)
    {
        adminGroup.MapGet("/backends/{id}/group-layout", GetGroupLayoutAsync);
        adminGroup.MapPut("/backends/{id}/group-layout", PutGroupLayoutAsync);
        return adminGroup;
    }

    private static async Task<IResult> GetGroupLayoutAsync(
        string id,
        HttpContext httpContext,
        [FromServices] IBackendRegistry backendRegistry,
        [FromServices] IChannelGroupLayoutService layoutService,
        CancellationToken cancellationToken)
    {
        var backend = backendRegistry.Find(id);
        if (backend is null)
        {
            return GatewayProblem.Result(
                StatusCodes.Status404NotFound,
                GatewayProblemCodes.UnknownBackend);
        }

        var state = await layoutService.GetEditorStateAsync(backend.Id, cancellationToken);
        httpContext.Response.Headers.ETag = AdminEndpoints.FormatETag(state.Layout.ETag);

        return Results.Ok(ToResponse(state.Layout, state.RawGroups, state.CatalogStale));
    }

    private static async Task<IResult> PutGroupLayoutAsync(
        string id,
        ChannelGroupLayoutDocument document,
        HttpContext httpContext,
        [FromServices] IBackendRegistry backendRegistry,
        [FromServices] IChannelGroupLayoutService layoutService,
        [FromServices] IChannelCatalog catalog,
        CancellationToken cancellationToken)
    {
        var backend = backendRegistry.Find(id);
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

        var actor = AdminEndpoints.ResolveActor(httpContext);
        var reportedActor = AdminEndpoints.ReadReportedActor(httpContext.Request);

        var result = await layoutService.PutAsync(
            backend.Id,
            document,
            ifMatch,
            actor,
            reportedActor,
            cancellationToken);

        return result.Status switch
        {
            ChannelGroupLayoutPutStatus.ValidationFailed => ValidationProblem(httpContext, result.Errors ?? []),
            ChannelGroupLayoutPutStatus.Conflict => PreconditionFailed(httpContext, result.CurrentETag),
            ChannelGroupLayoutPutStatus.Succeeded when result.Layout is not null =>
                OkWithLayout(httpContext, result.Layout, layoutService, catalog, backend.Id),
            _ => throw new InvalidOperationException($"Unexpected group layout put status: {result.Status}."),
        };
    }

    private static IResult OkWithLayout(
        HttpContext httpContext,
        StoredChannelGroupLayout layout,
        IChannelGroupLayoutService layoutService,
        IChannelCatalog catalog,
        string backendId)
    {
        var rawGroups = layoutService.ListLiveRawGroups(backendId);
        var catalogStale = catalog.GetSnapshot(backendId)?.Stale ?? false;

        httpContext.Response.Headers.ETag = AdminEndpoints.FormatETag(layout.ETag);
        return Results.Ok(ToResponse(layout, rawGroups, catalogStale));
    }

    private static IResult PreconditionFailed(HttpContext httpContext, string? currentETag)
    {
        if (!string.IsNullOrWhiteSpace(currentETag))
        {
            httpContext.Response.Headers.ETag = AdminEndpoints.FormatETag(currentETag);
        }

        return GatewayProblem.Result(
            StatusCodes.Status412PreconditionFailed,
            GatewayProblemCodes.PreconditionFailed);
    }

    private static IResult ValidationProblem(HttpContext httpContext, IReadOnlyList<string> errors)
    {
        httpContext.Response.Headers.CacheControl = "no-store";
        return Results.Json(
            new AdminGroupLayoutValidationProblemBody(
                Type: $"urn:grainwave:problem:{GatewayProblemCodes.InvalidRequest}",
                Title: "Invalid request",
                Status: StatusCodes.Status400BadRequest,
                Detail: errors.Count > 0
                    ? string.Join(" ", errors)
                    : "The channel group layout document is invalid.",
                Code: GatewayProblemCodes.InvalidRequest,
                Errors: errors),
            contentType: GatewayProblem.ContentType,
            statusCode: StatusCodes.Status400BadRequest);
    }

    private static AdminGroupLayoutResponse ToResponse(
        StoredChannelGroupLayout layout,
        IReadOnlyList<RawChannelGroupSummary> rawGroups,
        bool catalogStale)
    {
        var doc = layout.Document;
        var overridesById = new Dictionary<int, ChannelGroupOverride>(doc.Groups.Count);
        var explicitTargets = new HashSet<int>();
        foreach (var ov in doc.Groups)
        {
            overridesById[ov.GroupId] = ov;
            if (ov.MergeTargetId is int target && target != 0)
            {
                explicitTargets.Add(target);
            }
        }

        var mergedById = new Dictionary<int, MergedChannelGroup>(doc.MergedGroups.Count);
        foreach (var merged in doc.MergedGroups)
        {
            if (merged.Id is int id && id < 0)
            {
                mergedById[id] = merged;
            }
        }

        var rawNamesById = new Dictionary<int, string>(rawGroups.Count);
        foreach (var rawGroup in rawGroups)
        {
            rawNamesById[rawGroup.Id] = rawGroup.Name;
        }

        var liveGroups = new AdminLiveChannelGroupDto[rawGroups.Count];
        for (var i = 0; i < rawGroups.Count; i++)
        {
            var rawGroup = rawGroups[i];
            var effectiveId = ResolveEffectiveGroupId(
                rawGroup,
                overridesById,
                mergedById,
                explicitTargets,
                doc.NameRules);

            string effectiveName;
            if (effectiveId < 0 && mergedById.TryGetValue(effectiveId, out var merged))
            {
                effectiveName = merged.Name;
            }
            else if (overridesById.TryGetValue(effectiveId, out var effectiveOverride)
                && effectiveOverride.DisplayName is not null)
            {
                effectiveName = effectiveOverride.DisplayName;
            }
            else if (rawNamesById.TryGetValue(effectiveId, out var effectiveRawName))
            {
                effectiveName = effectiveRawName;
            }
            else
            {
                effectiveName = rawGroup.Name;
            }

            liveGroups[i] = new AdminLiveChannelGroupDto(
                rawGroup.Id,
                rawGroup.Name,
                rawGroup.ChannelCount,
                effectiveId,
                effectiveName);
        }

        return new AdminGroupLayoutResponse(
            layout.Revision,
            doc,
            liveGroups,
            catalogStale);
    }

    private static int ResolveEffectiveGroupId(
        RawChannelGroupSummary rawGroup,
        Dictionary<int, ChannelGroupOverride> overridesById,
        Dictionary<int, MergedChannelGroup> mergedById,
        HashSet<int> explicitTargets,
        IReadOnlyList<ChannelGroupNameRule> nameRules)
    {
        if (overridesById.TryGetValue(rawGroup.Id, out var ov)
            && ov.MergeTargetId is int explicitTarget
            && explicitTarget != rawGroup.Id
            && IsValidRuntimeTarget(explicitTarget, mergedById))
        {
            return explicitTarget;
        }

        if (explicitTargets.Contains(rawGroup.Id))
        {
            return rawGroup.Id;
        }

        for (var i = 0; i < nameRules.Count; i++)
        {
            var rule = nameRules[i];
            if (!MatchesRule(rawGroup.Name, rule))
            {
                continue;
            }

            if (rule.MergeTargetId != rawGroup.Id
                && IsValidRuntimeTarget(rule.MergeTargetId, mergedById))
            {
                return rule.MergeTargetId;
            }
        }

        return rawGroup.Id;
    }

    private static bool MatchesRule(string groupName, ChannelGroupNameRule rule)
    {
        if (string.Equals(rule.Match, ChannelGroupNameRuleMatchTypes.Exact, StringComparison.OrdinalIgnoreCase))
        {
            return string.Equals(groupName, rule.Pattern, StringComparison.OrdinalIgnoreCase);
        }

        if (string.Equals(rule.Match, ChannelGroupNameRuleMatchTypes.Prefix, StringComparison.OrdinalIgnoreCase))
        {
            return groupName.StartsWith(rule.Pattern, StringComparison.OrdinalIgnoreCase);
        }

        return false;
    }

    private static bool IsValidRuntimeTarget(
        int targetId,
        Dictionary<int, MergedChannelGroup> mergedById) =>
        targetId > 0 || (targetId < 0 && mergedById.ContainsKey(targetId));
}

public sealed record AdminLiveChannelGroupDto(
    int Id,
    string Name,
    int ChannelCount,
    int EffectiveGroupId,
    string EffectiveName);

public sealed record AdminGroupLayoutResponse(
    long Revision,
    ChannelGroupLayoutDocument Layout,
    IReadOnlyList<AdminLiveChannelGroupDto> LiveGroups,
    bool CatalogStale);

public sealed record AdminGroupLayoutValidationProblemBody(
    string Type,
    string Title,
    int Status,
    string Detail,
    string Code,
    IReadOnlyList<string> Errors);
