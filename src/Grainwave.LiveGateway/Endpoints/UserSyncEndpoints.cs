// SPDX-License-Identifier: AGPL-3.0-or-later
using System.Text.Json;
using Grainwave.LiveGateway.Auth;
using Grainwave.LiveGateway.Providers;
using Grainwave.LiveGateway.Storage;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Options;
using Microsoft.Extensions.Primitives;
using Microsoft.Net.Http.Headers;

namespace Grainwave.LiveGateway.Endpoints;

/// <summary>
/// Per-user sync endpoints for favorites, custom channel order, followed teams, and
/// reminders. Every operation is scoped to the authenticated caller's <c>silo_user_id</c>,
/// capped at 500 items (10,000 for channel order), and guarded by <c>ETag</c>/<c>If-Match</c>
/// optimistic concurrency.
/// </summary>
public static class UserSyncEndpoints
{
    private const int MaxKeyLength = 128;
    private const int MaxLeagueLength = 64;
    private const int MaxTitleLength = 256;

    public static IEndpointRouteBuilder MapUserSyncEndpoints(this IEndpointRouteBuilder endpoints)
    {
        var meSync = endpoints.MapGroup("/api/v1/me")
            .RequireAuthorization(GatewayPolicies.LiveTvUser);

        meSync.MapGet("/favorites", GetFavoritesAsync);
        meSync.MapPut("/favorites", PutFavoritesAsync);

        meSync.MapGet("/channel-order", GetChannelOrderAsync);
        meSync.MapPut("/channel-order", PutChannelOrderAsync);

        meSync.MapGet("/follows", GetFollowsAsync);
        meSync.MapPost("/follows", PostFollowAsync);
        meSync.MapDelete("/follows", DeleteFollowAsync);

        meSync.MapGet("/reminders", GetRemindersAsync);
        meSync.MapPost("/reminders", PostReminderAsync);
        meSync.MapDelete("/reminders", DeleteReminderAsync);

        return endpoints;
    }

    private static async Task<IResult> GetFavoritesAsync(
        HttpContext context,
        [FromServices] IUserStore userStore,
        [FromServices] IUserSyncStore syncStore,
        CancellationToken cancellationToken)
    {
        var user = await GatewayEndpoints.ResolveLiveTvUserAsync(context, userStore, cancellationToken);
        if (user is null)
        {
            return ForbiddenLiveTvNotEnabled();
        }

        var collection = await syncStore.GetFavoritesAsync(user.SiloUserId, cancellationToken);
        return OkSyncGet(context, collection, static c => new FavoritesResponse(c.ETag, c.Items));
    }

    private static Task<IResult> PutFavoritesAsync(
        HttpContext context,
        [FromServices] IUserStore userStore,
        [FromServices] IUserSyncStore syncStore,
        [FromServices] IProviderCatalogFilter providerCatalogFilter,
        [FromServices] IOptions<Microsoft.AspNetCore.Http.Json.JsonOptions> jsonOptions,
        CancellationToken cancellationToken) =>
        PutChannelListAsync(
            context,
            userStore,
            providerCatalogFilter,
            jsonOptions,
            SqliteStore.MaxSyncItems,
            (userId, channelIds, ifMatch, allowedIds, ct) =>
                syncStore.PutFavoritesAsync(userId, channelIds, ifMatch, allowedIds, ct),
            static c => new FavoritesResponse(c.ETag, c.Items),
            cancellationToken);

    private static async Task<IResult> GetChannelOrderAsync(
        HttpContext context,
        [FromServices] IUserStore userStore,
        [FromServices] IUserSyncStore syncStore,
        CancellationToken cancellationToken)
    {
        var user = await GatewayEndpoints.ResolveLiveTvUserAsync(context, userStore, cancellationToken);
        if (user is null)
        {
            return ForbiddenLiveTvNotEnabled();
        }

        var collection = await syncStore.GetChannelOrderAsync(user.SiloUserId, cancellationToken);
        return OkSyncGet(context, collection, static c => new ChannelOrderResponse(c.ETag, c.Items));
    }

    private static Task<IResult> PutChannelOrderAsync(
        HttpContext context,
        [FromServices] IUserStore userStore,
        [FromServices] IUserSyncStore syncStore,
        [FromServices] IProviderCatalogFilter providerCatalogFilter,
        [FromServices] IOptions<Microsoft.AspNetCore.Http.Json.JsonOptions> jsonOptions,
        CancellationToken cancellationToken) =>
        PutChannelListAsync(
            context,
            userStore,
            providerCatalogFilter,
            jsonOptions,
            SqliteStore.MaxChannelOrderItems,
            (userId, channelIds, ifMatch, allowedIds, ct) =>
                syncStore.PutChannelOrderAsync(userId, channelIds, ifMatch, allowedIds, ct),
            static c => new ChannelOrderResponse(c.ETag, c.Items),
            cancellationToken);

    private static async Task<IResult> PutChannelListAsync<TResponse>(
        HttpContext context,
        IUserStore userStore,
        IProviderCatalogFilter providerCatalogFilter,
        IOptions<Microsoft.AspNetCore.Http.Json.JsonOptions> jsonOptions,
        int maxItems,
        Func<string, IReadOnlyList<string>, IfMatchCondition, IReadOnlySet<int>?, CancellationToken, Task<UserSyncMutationResult<string>>> mutate,
        Func<UserSyncCollection<string>, TResponse> map,
        CancellationToken cancellationToken)
    {
        var user = await GatewayEndpoints.ResolveLiveTvUserAsync(context, userStore, cancellationToken);
        if (user is null)
        {
            return ForbiddenLiveTvNotEnabled();
        }

        var (parsed, body) = await TryReadJsonBodyAsync<SyncChannelIdsRequest>(
            context.Request,
            jsonOptions.Value.SerializerOptions,
            cancellationToken);
        if (!parsed || !TryValidateChannelIds(body, maxItems, out var channelIds))
        {
            return InvalidRequest();
        }

        IReadOnlySet<int>? allowedChannelIds = null;
        if (user.EffectiveProviderList is not null)
        {
            var allowed = await providerCatalogFilter.GetAllowedSetAsync(user, cancellationToken);
            if (!allowed.IsAvailable)
            {
                return GatewayProblem.Result(
                    StatusCodes.Status503ServiceUnavailable,
                    GatewayProblemCodes.CatalogUnavailable);
            }

            allowedChannelIds = allowed.AllowedSourceChannelIds;
        }

        var ifMatch = ParseIfMatch(context.Request.Headers[HeaderNames.IfMatch]);
        var result = await mutate(user.SiloUserId, channelIds, ifMatch, allowedChannelIds, cancellationToken);
        return MapMutationResult(context, result, map);
    }

    private static async Task<IResult> GetFollowsAsync(
        HttpContext context,
        [FromServices] IUserStore userStore,
        [FromServices] IUserSyncStore syncStore,
        CancellationToken cancellationToken)
    {
        var user = await GatewayEndpoints.ResolveLiveTvUserAsync(context, userStore, cancellationToken);
        if (user is null)
        {
            return ForbiddenLiveTvNotEnabled();
        }

        var collection = await syncStore.GetFollowsCollectionAsync(user.SiloUserId, cancellationToken);
        return OkSyncGet(context, collection, MapFollowsResponse);
    }

    private static async Task<IResult> PostFollowAsync(
        HttpContext context,
        [FromServices] IUserStore userStore,
        [FromServices] IUserSyncStore syncStore,
        [FromServices] IOptions<Microsoft.AspNetCore.Http.Json.JsonOptions> jsonOptions,
        CancellationToken cancellationToken)
    {
        var user = await GatewayEndpoints.ResolveLiveTvUserAsync(context, userStore, cancellationToken);
        if (user is null)
        {
            return ForbiddenLiveTvNotEnabled();
        }

        var (parsed, body) = await TryReadJsonBodyAsync<FollowRequest>(
            context.Request,
            jsonOptions.Value.SerializerOptions,
            cancellationToken);
        if (!parsed || !TryValidateFollow(body, out var follow))
        {
            return InvalidRequest();
        }

        var ifMatch = ParseIfMatch(context.Request.Headers[HeaderNames.IfMatch]);
        var result = await syncStore.UpsertFollowAsync(user.SiloUserId, follow, ifMatch, cancellationToken);
        return MapMutationResult(context, result, MapFollowsResponse);
    }

    private static async Task<IResult> DeleteFollowAsync(
        HttpContext context,
        [FromServices] IUserStore userStore,
        [FromServices] IUserSyncStore syncStore,
        [FromServices] IOptions<Microsoft.AspNetCore.Http.Json.JsonOptions> jsonOptions,
        CancellationToken cancellationToken)
    {
        var user = await GatewayEndpoints.ResolveLiveTvUserAsync(context, userStore, cancellationToken);
        if (user is null)
        {
            return ForbiddenLiveTvNotEnabled();
        }

        FollowRequest? body;
        var hasTeamKeyQuery = context.Request.Query.TryGetValue("teamKey", out var qTeamKey);
        var hasLeagueQuery = context.Request.Query.TryGetValue("league", out var qLeague);
        if (hasTeamKeyQuery || hasLeagueQuery)
        {
            body = new FollowRequest(qTeamKey.ToString(), qLeague.ToString());
        }
        else
        {
            var (parsed, jsonBody) = await TryReadJsonBodyAsync<FollowRequest>(
                context.Request,
                jsonOptions.Value.SerializerOptions,
                cancellationToken);
            if (!parsed)
            {
                return InvalidRequest();
            }

            body = jsonBody;
        }

        if (!TryValidateFollow(body, out var follow))
        {
            return InvalidRequest();
        }

        var ifMatch = ParseIfMatch(context.Request.Headers[HeaderNames.IfMatch]);
        var result = await syncStore.DeleteFollowAsync(
            user.SiloUserId,
            follow.TeamKey,
            follow.League,
            ifMatch,
            cancellationToken);
        return MapMutationResult(context, result, MapFollowsResponse);
    }

    private static async Task<IResult> GetRemindersAsync(
        HttpContext context,
        [FromServices] IUserStore userStore,
        [FromServices] IUserSyncStore syncStore,
        CancellationToken cancellationToken)
    {
        var user = await GatewayEndpoints.ResolveLiveTvUserAsync(context, userStore, cancellationToken);
        if (user is null)
        {
            return ForbiddenLiveTvNotEnabled();
        }

        var collection = await syncStore.GetRemindersAsync(user.SiloUserId, cancellationToken);
        return OkSyncGet(context, collection, MapRemindersResponse);
    }

    private static async Task<IResult> PostReminderAsync(
        HttpContext context,
        [FromServices] IUserStore userStore,
        [FromServices] IUserSyncStore syncStore,
        [FromServices] IOptions<Microsoft.AspNetCore.Http.Json.JsonOptions> jsonOptions,
        CancellationToken cancellationToken)
    {
        var user = await GatewayEndpoints.ResolveLiveTvUserAsync(context, userStore, cancellationToken);
        if (user is null)
        {
            return ForbiddenLiveTvNotEnabled();
        }

        var (parsed, body) = await TryReadJsonBodyAsync<ReminderRequest>(
            context.Request,
            jsonOptions.Value.SerializerOptions,
            cancellationToken);
        if (!parsed || !TryValidateReminder(body, out var reminder))
        {
            return InvalidRequest();
        }

        var ifMatch = ParseIfMatch(context.Request.Headers[HeaderNames.IfMatch]);
        var result = await syncStore.UpsertReminderAsync(user.SiloUserId, reminder, ifMatch, cancellationToken);
        return MapMutationResult(context, result, MapRemindersResponse);
    }

    private static async Task<IResult> DeleteReminderAsync(
        HttpContext context,
        [FromServices] IUserStore userStore,
        [FromServices] IUserSyncStore syncStore,
        [FromServices] IOptions<Microsoft.AspNetCore.Http.Json.JsonOptions> jsonOptions,
        CancellationToken cancellationToken)
    {
        var user = await GatewayEndpoints.ResolveLiveTvUserAsync(context, userStore, cancellationToken);
        if (user is null)
        {
            return ForbiddenLiveTvNotEnabled();
        }

        DeleteReminderRequest? body;
        var hasKindQuery = context.Request.Query.TryGetValue("kind", out var qKind);
        var hasRefIdQuery = context.Request.Query.TryGetValue("refId", out var qRefId);
        if (hasKindQuery || hasRefIdQuery)
        {
            body = new DeleteReminderRequest(qKind.ToString(), qRefId.ToString());
        }
        else
        {
            var (parsed, jsonBody) = await TryReadJsonBodyAsync<DeleteReminderRequest>(
                context.Request,
                jsonOptions.Value.SerializerOptions,
                cancellationToken);
            if (!parsed)
            {
                return InvalidRequest();
            }

            body = jsonBody;
        }

        if (body is null
            || !TryNormalizeReminderKind(body.Kind, out var kind)
            || !TryNormalizeText(body.RefId, MaxKeyLength, out var refId))
        {
            return InvalidRequest();
        }

        var ifMatch = ParseIfMatch(context.Request.Headers[HeaderNames.IfMatch]);
        var result = await syncStore.DeleteReminderAsync(
            user.SiloUserId,
            kind,
            refId,
            ifMatch,
            cancellationToken);
        return MapMutationResult(context, result, MapRemindersResponse);
    }

    private static IResult OkSyncGet<TItem, TResponse>(
        HttpContext context,
        UserSyncCollection<TItem> collection,
        Func<UserSyncCollection<TItem>, TResponse> map)
    {
        context.Response.Headers.ETag = $"\"{collection.ETag}\"";
        context.Response.Headers.CacheControl = "private, no-cache";

        if (GatewayEndpoints.MatchesIfNoneMatch(context.Request.Headers.IfNoneMatch, collection.ETag))
        {
            return Results.StatusCode(StatusCodes.Status304NotModified);
        }

        return Results.Ok(map(collection));
    }

    private static IResult MapMutationResult<TItem, TResponse>(
        HttpContext context,
        UserSyncMutationResult<TItem> result,
        Func<UserSyncCollection<TItem>, TResponse> map)
    {
        switch (result.Status)
        {
            case UserSyncMutationStatus.Succeeded when result.Collection is not null:
                context.Response.Headers.ETag = $"\"{result.Collection.ETag}\"";
                context.Response.Headers.CacheControl = "private, no-cache";
                return Results.Ok(map(result.Collection));

            case UserSyncMutationStatus.PreconditionFailed:
                return GatewayProblem.Result(
                    StatusCodes.Status412PreconditionFailed,
                    GatewayProblemCodes.PreconditionFailed);

            case UserSyncMutationStatus.LimitExceeded:
                return InvalidRequest();

            case UserSyncMutationStatus.NotFound:
                return GatewayProblem.Result(
                    StatusCodes.Status404NotFound,
                    GatewayProblemCodes.NotFound);

            default:
                return InvalidRequest();
        }
    }

    private static FollowsResponse MapFollowsResponse(UserSyncCollection<UserFollow> collection) =>
        new(
            collection.ETag,
            collection.Items.Select(static f => new UserFollowDto(f.TeamKey, f.League)).ToList());

    private static RemindersResponse MapRemindersResponse(UserSyncCollection<UserReminder> collection) =>
        new(
            collection.ETag,
            collection.Items
                .Select(static r => new UserReminderDto(r.Kind, r.RefId, r.ChannelId, r.StartUtc, r.Title))
                .ToList());

    private static bool TryValidateChannelIds(
        SyncChannelIdsRequest? request,
        int maxItems,
        out IReadOnlyList<string> channelIds)
    {
        if (request?.ChannelIds is null || request.ChannelIds.Count > maxItems)
        {
            channelIds = [];
            return false;
        }

        var seen = new HashSet<string>(request.ChannelIds.Count, StringComparer.Ordinal);
        var normalized = new List<string>(request.ChannelIds.Count);
        foreach (var raw in request.ChannelIds)
        {
            if (!TryNormalizeText(raw, MaxKeyLength, out var id) || !seen.Add(id))
            {
                channelIds = [];
                return false;
            }

            normalized.Add(id);
        }

        channelIds = normalized;
        return true;
    }

    private static bool TryValidateFollow(
        FollowRequest? request,
        out UserFollow follow)
    {
        if (request is null
            || !TryNormalizeText(request.TeamKey, MaxKeyLength, out var teamKey)
            || !TryNormalizeText(request.League, MaxLeagueLength, out var league))
        {
            follow = default!;
            return false;
        }

        follow = new UserFollow(teamKey, league);
        return true;
    }

    private static bool TryValidateReminder(
        ReminderRequest? request,
        out UserReminder reminder)
    {
        if (request is null
            || !TryNormalizeReminderKind(request.Kind, out var kind)
            || !TryNormalizeText(request.RefId, MaxKeyLength, out var refId)
            || !TryNormalizeText(request.ChannelId, MaxKeyLength, out var channelId)
            || string.IsNullOrWhiteSpace(request.StartUtc)
            || !GatewayEndpoints.TryParseIsoUtc(request.StartUtc, out var startUtc)
            || !TryNormalizeText(request.Title, MaxTitleLength, out var title))
        {
            reminder = default!;
            return false;
        }

        reminder = new UserReminder(kind, refId, channelId, startUtc.ToUniversalTime(), title);
        return true;
    }

    private static bool TryNormalizeReminderKind(string? raw, out string kind)
    {
        if (!TryNormalizeText(raw, 32, out var normalized))
        {
            kind = string.Empty;
            return false;
        }

        var lower = normalized.ToLowerInvariant();
        if (lower is not ("programme" or "game"))
        {
            kind = string.Empty;
            return false;
        }

        kind = lower;
        return true;
    }

    private static bool TryNormalizeText(string? raw, int maxLength, out string normalized)
    {
        if (string.IsNullOrWhiteSpace(raw))
        {
            normalized = string.Empty;
            return false;
        }

        var trimmed = raw.Trim();
        if (trimmed.Length == 0 || trimmed.Length > maxLength || trimmed.Any(char.IsControl))
        {
            normalized = string.Empty;
            return false;
        }

        normalized = trimmed;
        return true;
    }

    internal static IfMatchCondition ParseIfMatch(StringValues headerValues)
    {
        if (headerValues.Count == 0)
        {
            return IfMatchCondition.None;
        }

        var tags = new List<string>();
        foreach (var rawHeader in headerValues)
        {
            if (string.IsNullOrWhiteSpace(rawHeader))
            {
                continue;
            }

            foreach (var rawTag in rawHeader.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
            {
                if (rawTag == "*")
                {
                    return IfMatchCondition.Any;
                }

                // RFC 9110 section 13.1.1: If-Match uses strong comparison; weak ETags never match.
                if (rawTag.StartsWith("W/", StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }

                var tag = rawTag;
                if (tag.Length >= 2 && tag[0] == '"' && tag[^1] == '"')
                {
                    tag = tag[1..^1];
                }
                else if (tag.Contains('"', StringComparison.Ordinal))
                {
                    continue;
                }

                if (tag.Length > 0)
                {
                    tags.Add(tag);
                }
            }
        }

        return IfMatchCondition.FromStrongTags(tags);
    }

    private static async Task<(bool Parsed, T? Body)> TryReadJsonBodyAsync<T>(
        HttpRequest request,
        JsonSerializerOptions serializerOptions,
        CancellationToken cancellationToken)
    {
        if (request.ContentLength == 0)
        {
            return (false, default);
        }

        try
        {
            var value = await JsonSerializer.DeserializeAsync<T>(request.Body, serializerOptions, cancellationToken);
            return value is null ? (false, default) : (true, value);
        }
        catch (Exception ex) when (ex is JsonException or NotSupportedException or InvalidOperationException)
        {
            return (false, default);
        }
    }

    private static IResult ForbiddenLiveTvNotEnabled() =>
        GatewayProblem.Result(StatusCodes.Status403Forbidden, SiloAuthFailureCodes.LiveTvNotEnabled);

    private static IResult InvalidRequest() =>
        GatewayProblem.Result(StatusCodes.Status400BadRequest, GatewayProblemCodes.InvalidRequest);
}

public sealed record SyncChannelIdsRequest(IReadOnlyList<string?>? ChannelIds);

public sealed record FavoritesResponse(
    string Etag,
    IReadOnlyList<string> ChannelIds);

public sealed record ChannelOrderResponse(
    string Etag,
    IReadOnlyList<string> ChannelIds);

public sealed record FollowRequest(
    string? TeamKey,
    string? League);

public sealed record UserFollowDto(
    string TeamKey,
    string League);

public sealed record FollowsResponse(
    string Etag,
    IReadOnlyList<UserFollowDto> Follows);

public sealed record ReminderRequest(
    string? Kind,
    string? RefId,
    string? ChannelId,
    string? StartUtc,
    string? Title);

public sealed record DeleteReminderRequest(
    string? Kind,
    string? RefId);

public sealed record UserReminderDto(
    string Kind,
    string RefId,
    string ChannelId,
    DateTimeOffset StartUtc,
    string Title);

public sealed record RemindersResponse(
    string Etag,
    IReadOnlyList<UserReminderDto> Reminders);
