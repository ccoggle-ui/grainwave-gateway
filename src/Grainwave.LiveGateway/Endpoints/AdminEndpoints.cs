// SPDX-License-Identifier: AGPL-3.0-or-later
using System.Buffers.Binary;
using System.Collections.Concurrent;
using System.Runtime.ExceptionServices;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using Grainwave.LiveGateway.Auth;
using Grainwave.LiveGateway.Backends;
using Grainwave.LiveGateway.Catalog;
using Grainwave.LiveGateway.Configuration;
using Grainwave.LiveGateway.Providers;
using Grainwave.LiveGateway.Provisioning;
using Grainwave.LiveGateway.Storage;
using Grainwave.LiveGateway.Streams;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Options;
using Microsoft.Extensions.Primitives;
using Microsoft.Net.Http.Headers;

namespace Grainwave.LiveGateway.Endpoints;

/// <summary>
/// LAN-only admin page and admin API mapped under <c>/admin</c> and <c>/admin/api</c>.
/// </summary>
public static class AdminEndpoints
{
    public const string AdminCsrfHeaderName = "X-Grainwave-Admin";
    public const string AdminCsrfHeaderValue = "1";
    public const string AdminActorHeaderName = "X-Grainwave-Actor";

    private const int DefaultAuditLimit = 100;
    private const int MaxAuditLimit = 1000;
    private const int MaxUserIdLength = 128;
    private const int MaxGroupIdLength = 128;
    private const int MaxGroupNameLength = 100;
    private const int MaxActorHeaderLength = 128;

    internal static readonly TimeSpan ProvisioningTimeout = AutoEnableService.ProvisioningTimeout;

    public static IEndpointRouteBuilder MapAdminEndpoints(this IEndpointRouteBuilder endpoints)
    {
        endpoints.MapGet(GatewayPaths.AdminPrefix, GetAdminPageAsync).AllowAnonymous();
        endpoints.MapGet($"{GatewayPaths.AdminPrefix}/index.html", GetAdminPageAsync).AllowAnonymous();

        var adminApi = endpoints.MapGroup($"{GatewayPaths.AdminPrefix}/api")
            .RequireAuthorization(GatewayPolicies.SiloAdmin)
            .AddEndpointFilter(ValidateAdminCsrfAsync)
            .AddEndpointFilter(CatchCryptographicFailuresAsync)
            .AddEndpointFilter(CatchStoreConstraintFailuresAsync);

        adminApi.MapGet("/users", GetUsersAsync);
        adminApi.MapPut("/users/{siloUserId}", PutUserAsync);
        adminApi.MapPut("/users/{siloUserId}/group", PutUserGroupAsync);
        adminApi.MapPut("/users/{siloUserId}/providers", PutUserProvidersAsync);
        adminApi.MapGet("/groups", GetGroupsAsync);
        adminApi.MapPost("/groups", PostGroupAsync);
        adminApi.MapPut("/groups/{groupId}", PutGroupAsync);
        adminApi.MapPut("/groups/{groupId}/providers", PutGroupProvidersAsync);
        adminApi.MapDelete("/groups/{groupId}", DeleteGroupAsync);
        adminApi.MapGet("/settings", GetSettingsAsync);
        adminApi.MapPut("/settings", PutSettingsAsync);
        adminApi.MapGet("/backends", GetBackendsAsync);
        adminApi.MapPost("/backends/{backendId}/refresh", RefreshBackendCatalogAsync);
        adminApi.MapGet("/streams/active", GetActiveStreams);
        adminApi.MapGet("/audit", GetAuditAsync);
        adminApi.MapAdminSportsEndpoints();
        adminApi.MapAdminGroupLayoutEndpoints();

        return endpoints;
    }

    private static IResult GetActiveStreams([FromServices] ActiveStreamRegistry activeStreams) =>
        Results.Ok(new ActiveStreamsResponse(activeStreams.ActiveCount));

    private static IResult GetAdminPageAsync(
        HttpContext httpContext,
        IOptions<GatewayOptions> options,
        IWebHostEnvironment environment)
    {
        if (!options.Value.IsAdminPort(httpContext.Connection.LocalPort))
        {
            return Results.NotFound();
        }

        var pagePath = ResolveAdminPagePath(environment);
        if (pagePath is null)
        {
            return Results.NotFound();
        }

        httpContext.Response.Headers.CacheControl = "no-store";
        httpContext.Response.Headers["X-Content-Type-Options"] = "nosniff";
        httpContext.Response.Headers["Referrer-Policy"] = "no-referrer";
        return Results.File(pagePath, "text/html; charset=utf-8");
    }

    private static string? ResolveAdminPagePath(IWebHostEnvironment environment)
    {
        string?[] candidates =
        [
            string.IsNullOrWhiteSpace(environment.WebRootPath)
                ? null
                : Path.Combine(environment.WebRootPath, "admin", "index.html"),
            Path.Combine(environment.ContentRootPath, "wwwroot", "admin", "index.html"),
            Path.Combine(AppContext.BaseDirectory, "wwwroot", "admin", "index.html"),
        ];

        foreach (var candidate in candidates)
        {
            if (candidate is null)
            {
                continue;
            }

            var fullPath = Path.GetFullPath(candidate);
            if (File.Exists(fullPath))
            {
                return fullPath;
            }
        }

        return null;
    }

    private static ValueTask<object?> ValidateAdminCsrfAsync(
        EndpointFilterInvocationContext context,
        EndpointFilterDelegate next)
    {
        var request = context.HttpContext.Request;
        if (!request.Headers.TryGetValue(AdminCsrfHeaderName, out var csrfValues)
            || csrfValues.Count != 1
            || !string.Equals(csrfValues[0]?.Trim(), AdminCsrfHeaderValue, StringComparison.Ordinal))
        {
            return ValueTask.FromResult<object?>(
                GatewayProblem.Result(StatusCodes.Status403Forbidden, GatewayProblemCodes.CsrfRejected));
        }

        if (request.Headers.TryGetValue("Origin", out var originValues)
            && (originValues.Count != 1 || !IsSameOrigin(originValues[0], request)))
        {
            return ValueTask.FromResult<object?>(
                GatewayProblem.Result(StatusCodes.Status403Forbidden, GatewayProblemCodes.CsrfRejected));
        }

        return next(context);
    }

    private static bool IsSameOrigin(string? rawOrigin, HttpRequest request)
    {
        if (string.IsNullOrWhiteSpace(rawOrigin)
            || !Uri.TryCreate(rawOrigin.Trim(), UriKind.Absolute, out var originUri))
        {
            return false;
        }

        if ((originUri.Scheme != Uri.UriSchemeHttp && originUri.Scheme != Uri.UriSchemeHttps)
            || !string.IsNullOrEmpty(originUri.UserInfo)
            || string.IsNullOrEmpty(originUri.Host)
            || originUri.AbsolutePath != "/"
            || originUri.Query.Length > 0
            || originUri.Fragment.Length > 0)
        {
            return false;
        }

        if (!request.Host.HasValue || string.IsNullOrEmpty(request.Host.Host))
        {
            return false;
        }

        if (!string.Equals(originUri.Scheme, request.Scheme, StringComparison.OrdinalIgnoreCase)
            || !string.Equals(originUri.Host, request.Host.Host, StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        var requestPort = request.Host.Port
            ?? (string.Equals(request.Scheme, Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase) ? 443 : 80);
        return originUri.Port == requestPort;
    }

    private static async ValueTask<object?> CatchCryptographicFailuresAsync(
        EndpointFilterInvocationContext context,
        EndpointFilterDelegate next)
    {
        try
        {
            return await next(context);
        }
        catch (CryptographicException exception)
        {
            var logger = context.HttpContext.RequestServices
                .GetRequiredService<ILoggerFactory>()
                .CreateLogger("Grainwave.LiveGateway.AdminEndpoints");
            logger.LogError(
                exception,
                "Failed to decrypt or authenticate a stored credential on {Path}",
                context.HttpContext.Request.Path.Value);

            return GatewayProblem.Result(
                StatusCodes.Status500InternalServerError,
                GatewayProblemCodes.SecretUnreadable);
        }
    }

    private static async ValueTask<object?> CatchStoreConstraintFailuresAsync(
        EndpointFilterInvocationContext context,
        EndpointFilterDelegate next)
    {
        try
        {
            return await next(context);
        }
        catch (StoreGroupInUseException)
        {
            return GatewayProblem.Result(
                StatusCodes.Status409Conflict,
                GatewayProblemCodes.GroupHasMembers);
        }
        catch (StoreGroupNameTakenException)
        {
            return GatewayProblem.Result(
                StatusCodes.Status409Conflict,
                GatewayProblemCodes.GroupNameTaken);
        }
        catch (StoreGroupNotFoundException)
        {
            return GatewayProblem.Result(
                StatusCodes.Status400BadRequest,
                GatewayProblemCodes.GroupNotFound);
        }
        catch (StoreForeignKeyViolationException)
        {
            return GatewayProblem.Result(
                StatusCodes.Status409Conflict,
                GatewayProblemCodes.Conflict);
        }
        catch (StorePreconditionFailedException)
        {
            return GatewayProblem.Result(
                StatusCodes.Status412PreconditionFailed,
                GatewayProblemCodes.PreconditionFailed);
        }
    }

    private static async Task<IResult> GetUsersAsync(
        HttpContext httpContext,
        IGatewayStore store,
        CancellationToken cancellationToken)
    {
        var users = await store.ListUsersAsync(cancellationToken);
        httpContext.Response.Headers.ETag = FormatETag(ComputeUsersETag(users));
        return Results.Ok(new AdminUsersResponse(users.Select(static user => ToResponse(user)).ToList()));
    }

    private static async Task<IResult> PutUserAsync(
        string siloUserId,
        UpsertAdminUserRequest request,
        HttpContext httpContext,
        IGatewayStore store,
        IUserProviderSyncStore syncStore,
        IBackendRegistry backendRegistry,
        IDispatcharrProvisioner provisioner,
        UserAdminLockProvider userLocks,
        CancellationToken cancellationToken)
    {
        var normalizedId = siloUserId?.Trim() ?? string.Empty;
        if (!IsValidSiloUserId(normalizedId))
        {
            return GatewayProblem.Result(
                StatusCodes.Status400BadRequest,
                GatewayProblemCodes.InvalidRequest);
        }

        if (request.StreamLimit is < 1 or > GatewayOptionsValidator.MaxAllowedStreams)
        {
            return GatewayProblem.Result(
                StatusCodes.Status400BadRequest,
                GatewayProblemCodes.InvalidRequest);
        }

        string? normalizedGroupId = null;
        if (request.HasGroupId && request.GroupId is not null)
        {
            normalizedGroupId = request.GroupId.Trim();
            if (!IsValidGroupId(normalizedGroupId))
            {
                return GatewayProblem.Result(
                    StatusCodes.Status400BadRequest,
                    GatewayProblemCodes.InvalidRequest);
            }
        }

        var ifMatch = ParseIfMatch(httpContext.Request.Headers[HeaderNames.IfMatch]);
        var reportedActor = ReadReportedActor(httpContext.Request);
        var coordinator = httpContext.RequestServices.GetService<ProviderListChangeCoordinator>();

        var pendingSync = new PendingUserSyncBox();
        IResult? result;
        await using (normalizedGroupId is not null
            ? await userLocks.AcquireAsync([normalizedGroupId], [normalizedId], cancellationToken)
            : await userLocks.AcquireAsync(normalizedId, cancellationToken))
        {
            result = await PutUserLockedAsync(
                normalizedId,
                normalizedGroupId,
                request,
                ifMatch,
                reportedActor,
                pendingSync,
                httpContext,
                store,
                syncStore,
                backendRegistry,
                provisioner,
                coordinator,
                cancellationToken);
        }

        if (result is not null)
        {
            return result;
        }

        var syncedUser = coordinator is not null
            ? await coordinator.WaitForUserSyncAsync(pendingSync.User!, cancellationToken)
            : pendingSync.User!;
        httpContext.Response.Headers.ETag = FormatETag(syncedUser.UpdatedAt);
        return Results.Ok(ToResponse(syncedUser));
    }

    private sealed class PendingUserSyncBox
    {
        public StoredUserSummary? User { get; set; }
    }

    private static async Task<IResult?> PutUserLockedAsync(
        string normalizedId,
        string? normalizedGroupId,
        UpsertAdminUserRequest request,
        IfMatchCondition ifMatch,
        string? reportedActor,
        PendingUserSyncBox pendingSync,
        HttpContext httpContext,
        IGatewayStore store,
        IUserProviderSyncStore syncStore,
        IBackendRegistry backendRegistry,
        IDispatcharrProvisioner provisioner,
        ProviderListChangeCoordinator? coordinator,
        CancellationToken cancellationToken)
    {
        var actor = httpContext.User.FindFirst(SiloClaims.Username)?.Value
            ?? httpContext.User.FindFirst(SiloClaims.UserId)?.Value
            ?? "admin";

        var logger = httpContext.RequestServices
            .GetRequiredService<ILoggerFactory>()
            .CreateLogger("Grainwave.LiveGateway.AdminEndpoints");
        var activeStreams = httpContext.RequestServices.GetService<ActiveStreamRegistry>();

        var existing = await store.FindUserAsync(normalizedId, cancellationToken);
        if (ifMatch.IsRequired && !ifMatch.MatchesExisting(existing?.UpdatedAt))
        {
            return GatewayProblem.Result(
                StatusCodes.Status412PreconditionFailed,
                GatewayProblemCodes.PreconditionFailed);
        }

        StreamGroupSummary? targetGroup = null;
        if (request.HasGroupId && normalizedGroupId is not null)
        {
            targetGroup = await store.FindGroupAsync(normalizedGroupId, cancellationToken);
            if (targetGroup is null)
            {
                return GatewayProblem.Result(
                    StatusCodes.Status400BadRequest,
                    GatewayProblemCodes.GroupNotFound);
            }
        }

        if (request.Enabled)
        {
            var backendId = !string.IsNullOrWhiteSpace(request.BackendId)
                ? request.BackendId.Trim()
                : existing?.BackendId ?? string.Empty;

            var backend = backendRegistry.Find(backendId);
            if (backend is null)
            {
                return GatewayProblem.Result(
                    StatusCodes.Status400BadRequest,
                    GatewayProblemCodes.UnknownBackend);
            }

            var targetGroupProviderList = request.HasGroupId
                ? targetGroup?.ProviderList
                : existing?.GroupProviderList;
            var effectiveProviderList = ProviderList.ResolveEffective(
                existing?.ProviderList,
                targetGroupProviderList);

            var providerListChanged = existing is not null
                && !Equals(effectiveProviderList, existing.EffectiveProviderList);

            var isBackendSwitch = existing is not null
                && !string.IsNullOrWhiteSpace(existing.BackendId)
                && !string.Equals(existing.BackendId, backend.Id, StringComparison.Ordinal);
            var isEnabling = existing is null or { Enabled: false };
            var effectiveUsername = !string.IsNullOrWhiteSpace(request.Username)
                ? request.Username.Trim()
                : existing?.Username ?? string.Empty;

            if (coordinator is not null)
            {
                var (checkStatus, conflicts) = await coordinator.CheckUserEnableAsync(
                    existing,
                    normalizedId,
                    effectiveUsername,
                    backend.Id,
                    effectiveProviderList,
                    cancellationToken);
                if (checkStatus != ProviderListChangeStatus.Ok)
                {
                    return MapProviderListFailure(httpContext, checkStatus, conflicts, GatewayProblemCodes.NotFound);
                }
            }
            else if (effectiveProviderList is not null
                && (isEnabling || isBackendSwitch || providerListChanged)
                && !ProviderListChangeCoordinator.HasProviders(backend, effectiveProviderList))
            {
                return GatewayProblem.Result(
                    StatusCodes.Status400BadRequest,
                    GatewayProblemCodes.InvalidProviders);
            }

            var pushesOtherList = existing is not null
                && !isBackendSwitch
                && !Equals(existing.SyncedProviderList, effectiveProviderList);

            var hasExistingCredentials = false;
            int? existingDispatcharrUserId = null;
            string? existingDispatcharrUsername = null;
            if (existing is not null)
            {
                // Verify stored ciphertext is intact and decryptable before deciding whether
                // existing Dispatcharr credentials can be kept or need provisioning.
                var secrets = await store.GetUserSecretsAsync(normalizedId, cancellationToken);
                if (!isBackendSwitch)
                {
                    hasExistingCredentials = secrets?.ApiKey is not null && secrets.XcPassword is not null;
                    existingDispatcharrUserId = existing.DispatcharrUserId;
                    existingDispatcharrUsername = existing.DispatcharrUsername;
                }
            }

            var effectiveStreamLimit = request.StreamLimit ?? existing?.StreamLimit ?? 1;

            var canRecordPreCallIntent = DispatcharrProvisioner.TryBuildGrainwaveUsername(
                normalizedId,
                out var deterministicUsername)
                && (existingDispatcharrUsername is null
                    || string.Equals(existingDispatcharrUsername, deterministicUsername, StringComparison.Ordinal));

            if (!isBackendSwitch)
            {
                if (existing is { Enabled: true }
                    && hasExistingCredentials
                    && existingDispatcharrUserId is int existingDaUserId
                    && !string.IsNullOrWhiteSpace(existingDispatcharrUsername)
                    && canRecordPreCallIntent)
                {
                    var priorPendingBeforeMetadata = await store.ListPendingBackendRevocationsAsync(normalizedId, cancellationToken);
                    var hadPriorPendingAuthBeforeMetadata = await store.HasPendingAuthRevocationAsync(normalizedId, cancellationToken);
                    if (priorPendingBeforeMetadata.Count == 0 && !hadPriorPendingAuthBeforeMetadata)
                    {
                        StoredUserSummary metadataUpdated;
                        try
                        {
                            cancellationToken.ThrowIfCancellationRequested();
                            metadataUpdated = await store.UpsertEnabledUserAsync(
                                new UpsertEnabledUserCommand(
                                    normalizedId,
                                    request.Username,
                                    backend.Id,
                                    effectiveStreamLimit,
                                    existingDaUserId,
                                    existingDispatcharrUsername,
                                    ApiKey: null,
                                    XcPassword: null,
                                    actor,
                                    IfMatch: ifMatch,
                                    MetadataOnly: true,
                                    UpdateGroupId: request.HasGroupId,
                                    GroupId: normalizedGroupId,
                                    ReportedActor: reportedActor),
                                providerListChanged ? CancellationToken.None : cancellationToken);
                        }
                        catch (StorePreconditionFailedException)
                        {
                            return GatewayProblem.Result(
                                StatusCodes.Status412PreconditionFailed,
                                GatewayProblemCodes.PreconditionFailed);
                        }

                        var streamLimitChanged = effectiveStreamLimit != existing.StreamLimit;
                        var usernameChanged = !string.IsNullOrWhiteSpace(request.Username)
                            && !string.Equals(request.Username.Trim(), existing.Username, StringComparison.Ordinal);

                        if (providerListChanged)
                        {
                            if (coordinator is not null)
                            {
                                if (!metadataUpdated.SyncPending && (streamLimitChanged || usernameChanged))
                                {
                                    await syncStore.MarkUserProviderSyncUnknownAsync(normalizedId, CancellationToken.None);
                                    metadataUpdated = metadataUpdated with { SyncedProviderList = ProviderList.DenyAll };
                                }

                                coordinator.ApplyUserUpdate(metadataUpdated, cancelStreams: true, listInvolved: true);
                                if (metadataUpdated.SyncPending)
                                {
                                    pendingSync.User = metadataUpdated;
                                    return null;
                                }
                            }
                            else
                            {
                                activeStreams?.CancelUser(normalizedId);
                            }

                            httpContext.Response.Headers.ETag = FormatETag(metadataUpdated.UpdatedAt);
                            return Results.Ok(ToResponse(metadataUpdated));
                        }

                        if (!streamLimitChanged && !usernameChanged)
                        {
                            httpContext.Response.Headers.ETag = FormatETag(metadataUpdated.UpdatedAt);
                            return Results.Ok(ToResponse(metadataUpdated));
                        }

                        if (pushesOtherList)
                        {
                            await syncStore.MarkUserProviderSyncUnknownAsync(normalizedId, cancellationToken);
                        }

                        var syncPending = false;
                        try
                        {
                            var metadataProvisioned = await provisioner.EnsureUserAsync(
                                new DispatcharrEnsureUserRequest(
                                    normalizedId,
                                    effectiveUsername,
                                    effectiveStreamLimit,
                                    existingDaUserId,
                                    existingDispatcharrUsername,
                                    HasExistingCredentials: true,
                                    EffectiveProviderList: effectiveProviderList),
                                backend,
                                cancellationToken);

                            if (metadataProvisioned.ApiKey is not null || metadataProvisioned.XcPassword is not null)
                            {
                                try
                                {
                                    await store.RecordPendingBackendRevocationAsync(
                                        normalizedId,
                                        backend.Id,
                                        metadataProvisioned.DispatcharrUserId,
                                        metadataProvisioned.DispatcharrUsername,
                                        CancellationToken.None);

                                    metadataUpdated = await store.UpsertEnabledUserAsync(
                                        new UpsertEnabledUserCommand(
                                            normalizedId,
                                            request.Username,
                                            backend.Id,
                                            effectiveStreamLimit,
                                            metadataProvisioned.DispatcharrUserId,
                                            metadataProvisioned.DispatcharrUsername,
                                            metadataProvisioned.ApiKey,
                                            metadataProvisioned.XcPassword,
                                            actor,
                                            UpdateGroupId: request.HasGroupId,
                                            GroupId: normalizedGroupId,
                                            ReportedActor: reportedActor,
                                            SyncedProviderList: effectiveProviderList),
                                        CancellationToken.None);
                                }
                                catch
                                {
                                    activeStreams?.CancelUser(normalizedId);
                                    await TryFailClosedLocallyAsync(
                                        store,
                                        activeStreams,
                                        logger,
                                        normalizedId,
                                        request.Username,
                                        metadataUpdated,
                                        actor,
                                        skipPendingRevocation: true);
                                    await TryRollbackProvisionedUserAsync(
                                        store,
                                        provisioner,
                                        logger,
                                        normalizedId,
                                        metadataProvisioned,
                                        backend);
                                    throw;
                                }
                            }
                            else
                            {
                                await syncStore.SetSyncedProviderListAsync(
                                    normalizedId,
                                    backend.Id,
                                    effectiveProviderList,
                                    CancellationToken.None);
                                metadataUpdated = metadataUpdated with { SyncedProviderList = effectiveProviderList };
                            }
                        }
                        catch (Exception ex) when (ex is ProvisionerNotConfiguredException or ProvisionerUnavailableException)
                        {
                            syncPending = true;
                            if (pushesOtherList)
                            {
                                metadataUpdated = metadataUpdated with { SyncedProviderList = ProviderList.DenyAll };
                                coordinator?.ApplyUserUpdate(metadataUpdated, cancelStreams: false, listInvolved: true);
                            }

                            logger.LogWarning(
                                "Updated metadata for user {SiloUserId} on backend {BackendId}, but Dispatcharr metadata sync failed ({ErrorType}); keeping row change with syncPending=true",
                                normalizedId,
                                backend.Id,
                                ex.GetType().Name);
                        }

                        httpContext.Response.Headers.ETag = FormatETag(metadataUpdated.UpdatedAt);
                        return Results.Ok(ToResponse(metadataUpdated, syncPending));
                    }
                }
            }

            // Once committed to remote provisioning, decouple from RequestAborted with a
            // bounded timeout linked only to host shutdown so client aborts cannot leave
            // orphaned pending revocations or a half-applied update.
            cancellationToken.ThrowIfCancellationRequested();
            var applicationStopping = httpContext.RequestServices
                .GetService<IHostApplicationLifetime>()?.ApplicationStopping
                ?? CancellationToken.None;
            var clock = httpContext.RequestServices.GetService<TimeProvider>() ?? TimeProvider.System;
            using var timeoutCts = new CancellationTokenSource(ProvisioningTimeout, clock);
            using var provisioningCts = CancellationTokenSource.CreateLinkedTokenSource(
                applicationStopping,
                timeoutCts.Token);
            var provisioningToken = provisioningCts.Token;

            if (!isBackendSwitch)
            {
                // Drain any pending revocations left on other backends before touching the current backend.
                var preRevokeFailure = await RevokePendingBackendsAsync(
                    normalizedId,
                    excludeBackendId: backend.Id,
                    store,
                    backendRegistry,
                    provisioner,
                    logger,
                    provisioningToken,
                    treatCancellationAsUnavailable: true);
                if (preRevokeFailure is not null)
                {
                    return preRevokeFailure;
                }
            }

            var hadPriorPendingForTarget = false;
            if (canRecordPreCallIntent)
            {
                var priorPending = await store.ListPendingBackendRevocationsAsync(normalizedId, CancellationToken.None);
                hadPriorPendingForTarget = priorPending.Any(p => string.Equals(p.BackendId, backend.Id, StringComparison.Ordinal));

                // Persist durable pre-call intent before any remote provisioning side effect
                // so client cancellation or process crash can still discover and revoke credentials.
                await store.RecordPendingBackendRevocationAsync(
                    normalizedId,
                    backend.Id,
                    existingDispatcharrUserId,
                    deterministicUsername,
                    CancellationToken.None);
            }

            var shouldRecordPendingAuth = existing is not null && (existing.Enabled || existing.HasCredentials);
            var hadPriorPendingAuth = false;
            if (shouldRecordPendingAuth)
            {
                hadPriorPendingAuth = await store.HasPendingAuthRevocationAsync(normalizedId, CancellationToken.None);
                // Persist durable fail-closed authorization intent before any remote mutation
                // so a subsequent users-table write failure or switch rollback failure cannot
                // leave a locally authorized user across requests or restarts.
                await store.RecordPendingAuthRevocationAsync(
                    normalizedId,
                    isBackendSwitch ? "backend_switch" : "user_update",
                    CancellationToken.None);
            }

            if (canRecordPreCallIntent || shouldRecordPendingAuth)
            {
                activeStreams?.CancelUser(normalizedId);
            }

            if (pushesOtherList)
            {
                await syncStore.MarkUserProviderSyncUnknownAsync(normalizedId, CancellationToken.None);
            }

            DispatcharrProvisionedAccount provisioned;
            try
            {
                provisioned = await provisioner.EnsureUserAsync(
                    new DispatcharrEnsureUserRequest(
                        normalizedId,
                        effectiveUsername,
                        effectiveStreamLimit,
                        existingDispatcharrUserId,
                        existingDispatcharrUsername,
                        hasExistingCredentials,
                        EffectiveProviderList: effectiveProviderList),
                    backend,
                    provisioningToken);
            }
            catch (ProvisionerNotConfiguredException)
            {
                if (canRecordPreCallIntent && !hadPriorPendingForTarget)
                {
                    await store.ClearPendingBackendRevocationAsync(
                        normalizedId,
                        backend.Id,
                        CancellationToken.None);
                }

                if (shouldRecordPendingAuth && !hadPriorPendingAuth)
                {
                    await store.ClearPendingAuthRevocationAsync(
                        normalizedId,
                        CancellationToken.None);
                }

                return GatewayProblem.Result(
                    StatusCodes.Status503ServiceUnavailable,
                    GatewayProblemCodes.ProvisionerNotConfigured);
            }
            catch (ProvisionerUnavailableException ex)
            {
                if (!ex.RemoteWriteAttempted)
                {
                    if (canRecordPreCallIntent && !hadPriorPendingForTarget)
                    {
                        await store.ClearPendingBackendRevocationAsync(
                            normalizedId,
                            backend.Id,
                            CancellationToken.None);
                    }

                    if (shouldRecordPendingAuth && !hadPriorPendingAuth)
                    {
                        await store.ClearPendingAuthRevocationAsync(
                            normalizedId,
                            CancellationToken.None);
                    }
                }
                else if (ex.PartialDispatcharrUserId is int partialDispatcharrUserId)
                {
                    await store.RecordPendingBackendRevocationAsync(
                        normalizedId,
                        backend.Id,
                        partialDispatcharrUserId,
                        ex.PartialDispatcharrUsername ?? deterministicUsername,
                        CancellationToken.None);
                    activeStreams?.CancelUser(normalizedId);
                }

                return GatewayProblem.Result(
                    StatusCodes.Status503ServiceUnavailable,
                    GatewayProblemCodes.ProvisionerUnavailable);
            }
            catch (OperationCanceledException)
            {
                // Keep pre-call pending revocations because remote writes may have started
                // before timeout or host shutdown; saving again drains them and recovers.
                activeStreams?.CancelUser(normalizedId);
                logger.LogWarning(
                    "Provisioning timed out or was canceled for user {SiloUserId} on backend {BackendId}; returning 503 with pending revocation records retained",
                    normalizedId,
                    backend.Id);
                return GatewayProblem.Result(
                    StatusCodes.Status503ServiceUnavailable,
                    GatewayProblemCodes.ProvisionerUnavailable);
            }

            var newlyProvisionedOrRotated = isBackendSwitch
                || !hasExistingCredentials
                || provisioned.ApiKey is not null
                || provisioned.XcPassword is not null;

            try
            {
                if (newlyProvisionedOrRotated)
                {
                    // Record target credentials write-ahead so a crash or double failure cannot orphan them.
                    await store.RecordPendingBackendRevocationAsync(
                        normalizedId,
                        backend.Id,
                        provisioned.DispatcharrUserId,
                        provisioned.DispatcharrUsername,
                        CancellationToken.None);
                }

                if (isBackendSwitch)
                {
                    var previousDispatcharrUsername = existing!.DispatcharrUsername
                        ?? (canRecordPreCallIntent ? deterministicUsername : null);
                    if (!string.IsNullOrWhiteSpace(existing.BackendId)
                        && (existing.DispatcharrUserId is not null || previousDispatcharrUsername is not null))
                    {
                        await store.RecordPendingBackendRevocationAsync(
                            normalizedId,
                            existing.BackendId,
                            existing.DispatcharrUserId,
                            previousDispatcharrUsername,
                            CancellationToken.None);
                    }

                    var switchRevokeFailure = await RevokePendingBackendsAsync(
                        normalizedId,
                        excludeBackendId: backend.Id,
                        store,
                        backendRegistry,
                        provisioner,
                        logger,
                        provisioningToken,
                        treatCancellationAsUnavailable: true);

                    if (switchRevokeFailure is not null)
                    {
                        Exception? pendingReadError = null;
                        var shouldFailClosedLocally = false;

                        if (existing.Enabled || existing.HasCredentials)
                        {
                            try
                            {
                                var remainingPending = await store.ListPendingBackendRevocationsAsync(
                                    normalizedId,
                                    CancellationToken.None);
                                shouldFailClosedLocally = !remainingPending.Any(
                                    p => string.Equals(p.BackendId, existing.BackendId, StringComparison.Ordinal));
                            }
                            catch (Exception ex)
                            {
                                pendingReadError = ex;
                                logger.LogError(
                                    ex,
                                    "Failed to read pending backend revocations for user {SiloUserId} after switch revocation failure",
                                    normalizedId);
                                shouldFailClosedLocally = true;
                            }
                        }

                        Exception? failClosedError = null;
                        if (shouldFailClosedLocally)
                        {
                            failClosedError = await TryFailClosedLocallyAsync(
                                store,
                                activeStreams,
                                logger,
                                normalizedId,
                                request.Username,
                                existing,
                                actor,
                                skipPendingRevocation: true);
                        }

                        await TryRollbackProvisionedUserAsync(
                            store,
                            provisioner,
                            logger,
                            normalizedId,
                            provisioned,
                            backend);

                        if (pendingReadError is not null)
                        {
                            ExceptionDispatchInfo.Throw(pendingReadError);
                        }

                        if (failClosedError is not null)
                        {
                            ExceptionDispatchInfo.Throw(failClosedError);
                        }

                        return switchRevokeFailure;
                    }
                }
            }
            catch
            {
                if (existing is not null
                    && (existing.Enabled || existing.HasCredentials)
                    && (isBackendSwitch || newlyProvisionedOrRotated))
                {
                    await TryFailClosedLocallyAsync(
                        store,
                        activeStreams,
                        logger,
                        normalizedId,
                        request.Username,
                        existing,
                        actor,
                        skipPendingRevocation: isBackendSwitch);
                }

                if (newlyProvisionedOrRotated)
                {
                    await TryRollbackProvisionedUserAsync(
                        store,
                        provisioner,
                        logger,
                        normalizedId,
                        provisioned,
                        backend);
                }

                throw;
            }

            var upsertCommand = new UpsertEnabledUserCommand(
                normalizedId,
                request.Username,
                backend.Id,
                effectiveStreamLimit,
                provisioned.DispatcharrUserId,
                provisioned.DispatcharrUsername,
                provisioned.ApiKey,
                provisioned.XcPassword,
                actor,
                IfMatch: ifMatch,
                UpdateGroupId: request.HasGroupId,
                GroupId: normalizedGroupId,
                ReportedActor: reportedActor,
                SyncedProviderList: effectiveProviderList);

            StoredUserSummary updated;
            try
            {
                updated = await store.UpsertEnabledUserAsync(upsertCommand, CancellationToken.None);
            }
            catch (StorePreconditionFailedException)
            {
                var current = existing is null
                    ? null
                    : await store.FindUserAsync(normalizedId, CancellationToken.None);

                if (existing is not null && IsEquivalentExceptTimestampAndBackfill(existing, current))
                {
                    if (isBackendSwitch || newlyProvisionedOrRotated)
                    {
                        logger.LogWarning(
                            "Stored row for user {SiloUserId} changed only in timestamp or username backfill during PUT after remote provisioning; completing commit without disabling user",
                            normalizedId);
                        try
                        {
                            updated = await store.UpsertEnabledUserAsync(
                                upsertCommand with { IfMatch = IfMatchCondition.None },
                                CancellationToken.None);
                        }
                        catch
                        {
                            if (existing.Enabled || existing.HasCredentials)
                            {
                                await TryFailClosedLocallyAsync(
                                    store,
                                    activeStreams,
                                    logger,
                                    normalizedId,
                                    request.Username,
                                    existing,
                                    actor,
                                    skipPendingRevocation: isBackendSwitch);
                            }

                            await TryRollbackProvisionedUserAsync(
                                store,
                                provisioner,
                                logger,
                                normalizedId,
                                provisioned,
                                backend);
                            throw;
                        }

                        var driftListInvolved = existing.EffectiveProviderList is not null
                            || updated.EffectiveProviderList is not null;
                        var driftCancelStreams = isBackendSwitch || providerListChanged;
                        if (coordinator is not null)
                        {
                            coordinator.ApplyUserUpdate(
                                updated,
                                cancelStreams: driftCancelStreams,
                                previousBackendId: existing.BackendId,
                                listInvolved: driftListInvolved);
                        }
                        else if (driftCancelStreams)
                        {
                            activeStreams?.CancelUser(normalizedId);
                        }

                        httpContext.Response.Headers.ETag = FormatETag(updated.UpdatedAt);
                        return Results.Ok(ToResponse(updated));
                    }

                    if (canRecordPreCallIntent && !hadPriorPendingForTarget)
                    {
                        await store.ClearPendingBackendRevocationAsync(
                            normalizedId,
                            backend.Id,
                            CancellationToken.None);
                    }

                    if (shouldRecordPendingAuth && !hadPriorPendingAuth)
                    {
                        await store.ClearPendingAuthRevocationAsync(
                            normalizedId,
                            CancellationToken.None);
                    }

                    return GatewayProblem.Result(
                        StatusCodes.Status412PreconditionFailed,
                        GatewayProblemCodes.PreconditionFailed);
                }

                if (existing is not null
                    && (existing.Enabled || existing.HasCredentials)
                    && (isBackendSwitch || newlyProvisionedOrRotated))
                {
                    await TryFailClosedLocallyAsync(
                        store,
                        activeStreams,
                        logger,
                        normalizedId,
                        request.Username,
                        existing,
                        actor,
                        skipPendingRevocation: isBackendSwitch);
                }

                if (newlyProvisionedOrRotated)
                {
                    await TryRollbackProvisionedUserAsync(
                        store,
                        provisioner,
                        logger,
                        normalizedId,
                        provisioned,
                        backend);
                }

                return GatewayProblem.Result(
                    StatusCodes.Status412PreconditionFailed,
                    GatewayProblemCodes.PreconditionFailed);
            }
            catch
            {
                if (existing is not null
                    && (existing.Enabled || existing.HasCredentials)
                    && (isBackendSwitch || newlyProvisionedOrRotated))
                {
                    await TryFailClosedLocallyAsync(
                        store,
                        activeStreams,
                        logger,
                        normalizedId,
                        request.Username,
                        existing,
                        actor,
                        skipPendingRevocation: isBackendSwitch);
                }

                if (newlyProvisionedOrRotated)
                {
                    await TryRollbackProvisionedUserAsync(
                        store,
                        provisioner,
                        logger,
                        normalizedId,
                        provisioned,
                        backend);
                }

                throw;
            }

            var listInvolved = existing?.EffectiveProviderList is not null
                || updated.EffectiveProviderList is not null;
            var shouldCancelStreams = isBackendSwitch || providerListChanged;
            if (coordinator is not null)
            {
                coordinator.ApplyUserUpdate(
                    updated,
                    cancelStreams: shouldCancelStreams,
                    previousBackendId: existing?.BackendId,
                    listInvolved: listInvolved);
            }
            else if (shouldCancelStreams)
            {
                activeStreams?.CancelUser(normalizedId);
            }

            httpContext.Response.Headers.ETag = FormatETag(updated.UpdatedAt);
            return Results.Ok(ToResponse(updated));
        }

        DisableUserResult disableResult;
        try
        {
            disableResult = await store.DisableUserAsync(
                new DisableUserCommand(
                    normalizedId,
                    request.Username,
                    request.BackendId,
                    request.StreamLimit,
                    actor,
                    IfMatch: ifMatch,
                    UpdateGroupId: request.HasGroupId,
                    GroupId: normalizedGroupId,
                    ReportedActor: reportedActor),
                cancellationToken);
        }
        catch (StorePreconditionFailedException)
        {
            return GatewayProblem.Result(
                StatusCodes.Status412PreconditionFailed,
                GatewayProblemCodes.PreconditionFailed);
        }

        activeStreams?.CancelUser(normalizedId);

        var disableFailure = await RevokePendingBackendsAsync(
            normalizedId,
            excludeBackendId: null,
            store,
            backendRegistry,
            provisioner,
            logger,
            cancellationToken);
        if (disableFailure is not null)
        {
            return disableFailure;
        }

        httpContext.Response.Headers.ETag = FormatETag(disableResult.User.UpdatedAt);
        return Results.Ok(ToResponse(disableResult.User));
    }

    private static async Task<IResult?> RevokePendingBackendsAsync(
        string siloUserId,
        string? excludeBackendId,
        IGatewayStore store,
        IBackendRegistry backendRegistry,
        IDispatcharrProvisioner provisioner,
        ILogger logger,
        CancellationToken cancellationToken,
        bool treatCancellationAsUnavailable = false)
    {
        Exception? firstFailure;
        try
        {
            firstFailure = await AutoEnableService.RevokePendingBackendsAsync(
                siloUserId,
                excludeBackendId,
                store,
                backendRegistry,
                provisioner,
                logger,
                cancellationToken);
        }
        catch (OperationCanceledException) when (treatCancellationAsUnavailable)
        {
            logger.LogWarning(
                "Pending backend revocation timed out or was canceled for user {SiloUserId}",
                siloUserId);
            return GatewayProblem.Result(
                StatusCodes.Status503ServiceUnavailable,
                GatewayProblemCodes.ProvisionerUnavailable);
        }

        return firstFailure switch
        {
            ProvisionerNotConfiguredException => GatewayProblem.Result(
                StatusCodes.Status503ServiceUnavailable,
                GatewayProblemCodes.ProvisionerNotConfigured),
            ProvisionerUnavailableException => GatewayProblem.Result(
                StatusCodes.Status503ServiceUnavailable,
                GatewayProblemCodes.ProvisionerUnavailable),
            _ => null,
        };
    }

    private static bool IsEquivalentExceptTimestampAndBackfill(
        StoredUserSummary existing,
        StoredUserSummary? current)
    {
        if (current is null)
        {
            return false;
        }

        var usernameCompatible =
            string.Equals(existing.Username, current.Username, StringComparison.Ordinal)
            || (string.IsNullOrWhiteSpace(existing.Username) && !string.IsNullOrWhiteSpace(current.Username));

        return usernameCompatible
            && existing.Enabled == current.Enabled
            && string.Equals(existing.BackendId, current.BackendId, StringComparison.Ordinal)
            && existing.DispatcharrUserId == current.DispatcharrUserId
            && string.Equals(existing.DispatcharrUsername, current.DispatcharrUsername, StringComparison.Ordinal)
            && existing.HasCredentials == current.HasCredentials
            && existing.StreamLimit == current.StreamLimit
            && string.Equals(existing.GroupId, current.GroupId, StringComparison.Ordinal)
            && Equals(existing.ProviderList, current.ProviderList)
            && existing.RevocationEpoch == current.RevocationEpoch;
    }

    private static async Task<Exception?> TryFailClosedLocallyAsync(
        IGatewayStore store,
        ActiveStreamRegistry? activeStreams,
        ILogger logger,
        string siloUserId,
        string? requestedUsername,
        StoredUserSummary existing,
        string actor,
        bool skipPendingRevocation)
    {
        try
        {
            await store.DisableUserAsync(
                new DisableUserCommand(
                    siloUserId,
                    requestedUsername,
                    existing.BackendId,
                    existing.StreamLimit,
                    actor,
                    SkipPendingRevocation: skipPendingRevocation),
                CancellationToken.None);
            activeStreams?.CancelUser(siloUserId);
            return null;
        }
        catch (Exception ex)
        {
            logger.LogError(
                ex,
                "Failed to fail closed local state for user {SiloUserId} after failed or canceled backend switch commit",
                siloUserId);
            return ex;
        }
    }

    private static async Task TryRollbackProvisionedUserAsync(
        IGatewayStore store,
        IDispatcharrProvisioner provisioner,
        ILogger logger,
        string siloUserId,
        DispatcharrProvisionedAccount provisioned,
        DispatcharrBackendConfig backend) =>
        await AutoEnableService.TryRollbackProvisionedUserAsync(
            store,
            provisioner,
            logger,
            siloUserId,
            provisioned,
            backend);

    private static IResult GetBackendsAsync(
        IBackendRegistry registry,
        IBackendStatusTracker tracker)
    {
        var backends = registry.GetAll()
            .Select(backend => ToBackendResponse(
                backend,
                tracker.GetStatus(backend.Id, backend.Name, backend.ChannelProfileId)))
            .ToList();

        return Results.Ok(new AdminBackendsResponse(backends));
    }

    private static async Task<IResult> RefreshBackendCatalogAsync(
        string backendId,
        HttpContext httpContext,
        [FromServices] IGatewayStore store,
        [FromServices] IBackendRegistry registry,
        [FromServices] IBackendStatusTracker tracker,
        [FromServices] IChannelCatalog catalog,
        CancellationToken cancellationToken)
    {
        var backend = registry.Find(backendId);
        if (backend is null)
        {
            return GatewayProblem.Result(
                StatusCodes.Status404NotFound,
                GatewayProblemCodes.UnknownBackend);
        }

        var result = await catalog.RefreshBackendAsync(backend.Id, cancellationToken);
        var actor = httpContext.User.FindFirst(SiloClaims.Username)?.Value
            ?? httpContext.User.FindFirst(SiloClaims.UserId)?.Value
            ?? "admin";
        var reportedActor = ReadReportedActor(httpContext.Request);

        await store.RecordAuditAsync(actor, "backend.catalog_refresh", backend.Id, reportedActor, cancellationToken);

        if (!result.Succeeded || result.Snapshot is null)
        {
            return GatewayProblem.Result(
                StatusCodes.Status503ServiceUnavailable,
                GatewayProblemCodes.BackendUnavailable);
        }

        var status = ToBackendResponse(
            backend,
            tracker.GetStatus(backend.Id, backend.Name, backend.ChannelProfileId));
        return Results.Ok(new AdminBackendRefreshResponse(
            backend.Id,
            result.Snapshot.ETag,
            result.Snapshot.Groups.Count,
            result.Snapshot.Channels.Count,
            result.Snapshot.Stale,
            status));
    }

    private static async Task<IResult> GetAuditAsync(
        int? limit,
        IGatewayStore store,
        CancellationToken cancellationToken)
    {
        var effectiveLimit = limit ?? DefaultAuditLimit;
        if (effectiveLimit is < 1 or > MaxAuditLimit)
        {
            return GatewayProblem.Result(
                StatusCodes.Status400BadRequest,
                GatewayProblemCodes.InvalidRequest);
        }

        var entries = await store.ListAuditAsync(effectiveLimit, cancellationToken);
        return Results.Ok(new AdminAuditResponse(entries));
    }

    private static async Task<IResult> PutUserGroupAsync(
        string siloUserId,
        SetUserGroupRequest request,
        HttpContext httpContext,
        [FromServices] ProviderListChangeCoordinator coordinator,
        CancellationToken cancellationToken)
    {
        var normalizedId = siloUserId?.Trim() ?? string.Empty;
        if (!IsValidSiloUserId(normalizedId) || !request.HasGroupId)
        {
            return GatewayProblem.Result(
                StatusCodes.Status400BadRequest,
                GatewayProblemCodes.InvalidRequest);
        }

        string? normalizedGroupId = null;
        if (request.GroupId is not null)
        {
            normalizedGroupId = request.GroupId.Trim();
            if (!IsValidGroupId(normalizedGroupId))
            {
                return GatewayProblem.Result(
                    StatusCodes.Status400BadRequest,
                    GatewayProblemCodes.InvalidRequest);
            }
        }

        var ifMatch = ParseIfMatch(httpContext.Request.Headers[HeaderNames.IfMatch]);
        var actor = ResolveActor(httpContext);
        var reportedActor = ReadReportedActor(httpContext.Request);

        var result = await coordinator.SetUserGroupAsync(
            new SetUserGroupCommand(
                normalizedId,
                normalizedGroupId,
                actor,
                IfMatch: ifMatch,
                ReportedActor: reportedActor),
            cancellationToken);

        if (result.Status != ProviderListChangeStatus.Ok || result.Value is null)
        {
            return MapProviderListFailure(httpContext, result.Status, result.Conflicts, GatewayProblemCodes.NotFound);
        }

        httpContext.Response.Headers.ETag = FormatETag(result.Value.UpdatedAt);
        return Results.Ok(ToResponse(result.Value, result.SyncPending));
    }

    private static async Task<IResult> PutUserProvidersAsync(
        string siloUserId,
        HttpContext httpContext,
        [FromServices] ProviderListChangeCoordinator coordinator,
        CancellationToken cancellationToken)
    {
        var normalizedId = siloUserId?.Trim() ?? string.Empty;
        if (!IsValidSiloUserId(normalizedId))
        {
            return GatewayProblem.Result(
                StatusCodes.Status400BadRequest,
                GatewayProblemCodes.InvalidRequest);
        }

        var ifMatchError = AdminConcurrency.RequireIfMatch(httpContext, out var ifMatch);
        if (ifMatchError is not null)
        {
            return ifMatchError;
        }

        var (bodyError, providerList) = await ReadProviderListBodyAsync(httpContext.Request, cancellationToken);
        if (bodyError is not null)
        {
            return bodyError;
        }

        var actor = ResolveActor(httpContext);
        var reportedActor = ReadReportedActor(httpContext.Request);

        var result = await coordinator.SetUserListAsync(
            new SetUserProviderListCommand(
                normalizedId,
                providerList,
                actor,
                IfMatch: ifMatch,
                ReportedActor: reportedActor),
            cancellationToken);

        if (result.Status != ProviderListChangeStatus.Ok || result.Value is null)
        {
            return MapProviderListFailure(httpContext, result.Status, result.Conflicts, GatewayProblemCodes.NotFound);
        }

        httpContext.Response.Headers.ETag = FormatETag(result.Value.UpdatedAt);
        return Results.Ok(ToResponse(result.Value, result.SyncPending));
    }

    private static async Task<IResult> GetGroupsAsync(
        IGatewayStore store,
        CancellationToken cancellationToken)
    {
        var groups = await store.ListGroupsAsync(cancellationToken);
        return Results.Ok(new AdminGroupsResponse(groups.Select(static group => ToResponse(group)).ToList()));
    }

    private static async Task<IResult> PostGroupAsync(
        UpsertStreamGroupRequest request,
        HttpContext httpContext,
        IGatewayStore store,
        CancellationToken cancellationToken)
    {
        var normalizedName = NormalizeGroupName(request.Name);
        if (normalizedName is null || request.StreamLimit is < 1 or > GatewayOptionsValidator.MaxAllowedStreams)
        {
            return GatewayProblem.Result(
                StatusCodes.Status400BadRequest,
                GatewayProblemCodes.InvalidRequest);
        }

        var actor = ResolveActor(httpContext);
        var reportedActor = ReadReportedActor(httpContext.Request);

        var created = await store.CreateGroupAsync(
            new CreateStreamGroupCommand(normalizedName, request.StreamLimit, actor, reportedActor),
            cancellationToken);

        httpContext.Response.Headers.ETag = FormatETag(created.UpdatedAt);
        return Results.Created($"{GatewayPaths.AdminPrefix}/api/groups/{created.Id}", ToResponse(created));
    }

    private static async Task<IResult> PutGroupAsync(
        string groupId,
        UpsertStreamGroupRequest request,
        HttpContext httpContext,
        IGatewayStore store,
        UserAdminLockProvider userLocks,
        CancellationToken cancellationToken)
    {
        var normalizedId = groupId?.Trim() ?? string.Empty;
        var normalizedName = NormalizeGroupName(request.Name);
        if (!IsValidGroupId(normalizedId)
            || normalizedName is null
            || request.StreamLimit is < 1 or > GatewayOptionsValidator.MaxAllowedStreams)
        {
            return GatewayProblem.Result(
                StatusCodes.Status400BadRequest,
                GatewayProblemCodes.InvalidRequest);
        }

        var actor = ResolveActor(httpContext);
        var reportedActor = ReadReportedActor(httpContext.Request);

        await using var groupLock = await userLocks.AcquireAsync([normalizedId], [], cancellationToken);

        var updated = await store.UpdateGroupAsync(
            new UpdateStreamGroupCommand(normalizedId, normalizedName, request.StreamLimit, actor, reportedActor),
            cancellationToken);

        if (updated is null)
        {
            return GatewayProblem.Result(
                StatusCodes.Status404NotFound,
                GatewayProblemCodes.GroupNotFound);
        }

        httpContext.Response.Headers.ETag = FormatETag(updated.UpdatedAt);
        return Results.Ok(ToResponse(updated));
    }

    private static async Task<IResult> PutGroupProvidersAsync(
        string groupId,
        HttpContext httpContext,
        [FromServices] ProviderListChangeCoordinator coordinator,
        CancellationToken cancellationToken)
    {
        var normalizedId = groupId?.Trim() ?? string.Empty;
        if (!IsValidGroupId(normalizedId))
        {
            return GatewayProblem.Result(
                StatusCodes.Status400BadRequest,
                GatewayProblemCodes.InvalidRequest);
        }

        var ifMatchError = AdminConcurrency.RequireIfMatch(httpContext, out var ifMatch);
        if (ifMatchError is not null)
        {
            return ifMatchError;
        }

        var (bodyError, providerList) = await ReadProviderListBodyAsync(httpContext.Request, cancellationToken);
        if (bodyError is not null)
        {
            return bodyError;
        }

        var actor = ResolveActor(httpContext);
        var reportedActor = ReadReportedActor(httpContext.Request);

        var result = await coordinator.SetGroupListAsync(
            new SetGroupProviderListCommand(
                normalizedId,
                providerList,
                actor,
                IfMatch: ifMatch,
                ReportedActor: reportedActor),
            cancellationToken);

        if (result.Status != ProviderListChangeStatus.Ok || result.Value is null)
        {
            return MapProviderListFailure(httpContext, result.Status, result.Conflicts, GatewayProblemCodes.GroupNotFound);
        }

        httpContext.Response.Headers.ETag = FormatETag(result.Value.UpdatedAt);
        return Results.Ok(ToResponse(result.Value));
    }

    private static async Task<IResult> DeleteGroupAsync(
        string groupId,
        HttpContext httpContext,
        [FromServices] ProviderListChangeCoordinator coordinator,
        CancellationToken cancellationToken)
    {
        var normalizedId = groupId?.Trim() ?? string.Empty;
        if (!IsValidGroupId(normalizedId))
        {
            return GatewayProblem.Result(
                StatusCodes.Status400BadRequest,
                GatewayProblemCodes.InvalidRequest);
        }

        var actor = ResolveActor(httpContext);
        var reportedActor = ReadReportedActor(httpContext.Request);

        var deleted = await coordinator.DeleteGroupAsync(normalizedId, actor, reportedActor, cancellationToken);
        if (!deleted)
        {
            return GatewayProblem.Result(
                StatusCodes.Status404NotFound,
                GatewayProblemCodes.GroupNotFound);
        }

        return Results.NoContent();
    }

    private static async Task<IResult> GetSettingsAsync(
        IGatewayStore store,
        CancellationToken cancellationToken)
    {
        var settings = await store.GetSettingsAsync(cancellationToken);
        return Results.Ok(settings);
    }

    private static async Task<IResult> PutSettingsAsync(
        UpdateGatewaySettingsRequest request,
        HttpContext httpContext,
        IGatewayStore store,
        IBackendRegistry backendRegistry,
        IAutoEnableService autoEnable,
        UserAdminLockProvider userLocks,
        CancellationToken cancellationToken)
    {
        if (request.DefaultStreamLimit is < 1 or > GatewayOptionsValidator.MaxAllowedStreams
            || request.AutoEnableAfterSiloUserId < 0)
        {
            return GatewayProblem.Result(
                StatusCodes.Status400BadRequest,
                GatewayProblemCodes.InvalidRequest);
        }

        var normalizedBackendId = string.IsNullOrWhiteSpace(request.DefaultBackendId)
            ? null
            : request.DefaultBackendId.Trim();

        if (request.AutoEnable && normalizedBackendId is null)
        {
            return GatewayProblem.Result(
                StatusCodes.Status400BadRequest,
                GatewayProblemCodes.InvalidRequest);
        }

        DispatcharrBackendConfig? defaultBackend = null;
        if (normalizedBackendId is not null)
        {
            defaultBackend = backendRegistry.Find(normalizedBackendId);
            if (defaultBackend is null)
            {
                return GatewayProblem.Result(
                    StatusCodes.Status400BadRequest,
                    GatewayProblemCodes.UnknownBackend);
            }
        }

        var normalizedGroupId = string.IsNullOrWhiteSpace(request.DefaultGroupId)
            ? null
            : request.DefaultGroupId.Trim();

        if (normalizedGroupId is not null && !IsValidGroupId(normalizedGroupId))
        {
            return GatewayProblem.Result(
                StatusCodes.Status400BadRequest,
                GatewayProblemCodes.InvalidRequest);
        }

        var actor = ResolveActor(httpContext);
        var reportedActor = ReadReportedActor(httpContext.Request);

        await using var groupLock = normalizedGroupId is not null
            ? await userLocks.AcquireAsync([normalizedGroupId], [], cancellationToken)
            : null;

        if (normalizedGroupId is not null)
        {
            var defaultGroup = await store.FindGroupAsync(normalizedGroupId, cancellationToken);
            if (defaultGroup is null)
            {
                return GatewayProblem.Result(
                    StatusCodes.Status400BadRequest,
                    GatewayProblemCodes.GroupNotFound);
            }

            if (defaultGroup.ProviderList is { } groupProviderList
                && (groupProviderList.AllowsNothing
                    || (defaultBackend is not null && !ProviderListChangeCoordinator.HasProviders(defaultBackend, groupProviderList))))
            {
                return GatewayProblem.Result(
                    StatusCodes.Status400BadRequest,
                    GatewayProblemCodes.InvalidProviders);
            }
        }

        var saved = await store.UpdateSettingsAsync(
            new UpdateGatewaySettingsCommand(
                request.AutoEnable,
                request.DefaultStreamLimit,
                normalizedBackendId,
                normalizedGroupId,
                request.AutoEnableAfterSiloUserId,
                actor,
                reportedActor),
            cancellationToken);

        autoEnable.InvalidateSettingsCache();

        return Results.Ok(saved);
    }

    internal static string ResolveActor(HttpContext httpContext) =>
        httpContext.User.FindFirst(SiloClaims.Username)?.Value
        ?? httpContext.User.FindFirst(SiloClaims.UserId)?.Value
        ?? "admin";

    internal static string? ReadReportedActor(HttpRequest request)
    {
        if (!request.Headers.TryGetValue(AdminActorHeaderName, out var values) || values.Count == 0)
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

    private static bool IsValidSiloUserId(string siloUserId) =>
        siloUserId.Length is > 0 and <= MaxUserIdLength
        && !siloUserId.Any(static ch => char.IsWhiteSpace(ch) || char.IsControl(ch));

    private static bool IsValidGroupId(string groupId) =>
        groupId.Length is > 0 and <= MaxGroupIdLength
        && !groupId.Any(static ch => char.IsWhiteSpace(ch) || char.IsControl(ch));

    private static string? NormalizeGroupName(string? name)
    {
        if (string.IsNullOrWhiteSpace(name))
        {
            return null;
        }

        var trimmed = name.Trim();
        if (trimmed.Length is 0 or > MaxGroupNameLength
            || trimmed.Any(char.IsControl))
        {
            return null;
        }

        return trimmed;
    }

    private static AdminUserResponse ToResponse(StoredUserSummary user, bool syncPending = false) =>
        new(
            user.SiloUserId,
            user.Username,
            user.Enabled,
            user.BackendId,
            user.DispatcharrUserId,
            user.DispatcharrUsername,
            user.HasCredentials,
            user.StreamLimit,
            user.RevocationEpoch,
            user.CreatedAt,
            user.UpdatedAt,
            syncPending || user.SyncPending,
            user.GroupId,
            user.GroupName,
            user.GroupLimit,
            user.GroupLimit is int groupLimit
                ? Math.Min(user.StreamLimit, groupLimit)
                : user.StreamLimit,
            ToProviderIds(user.ProviderList),
            ToProviderIds(user.EffectiveProviderList),
            ResolveProviderSource(user));

    private static AdminGroupResponse ToResponse(StreamGroupSummary group) =>
        new(
            group.Id,
            group.Name,
            group.StreamLimit,
            ToProviderIds(group.ProviderList),
            group.MemberCount,
            group.EnabledMemberCount,
            group.CreatedAt,
            group.UpdatedAt);

    private static AdminBackendResponse ToBackendResponse(
        DispatcharrBackendConfig backend,
        BackendHealthStatus status) =>
        new(
            status.Id,
            status.Name,
            status.ChannelProfileId,
            backend.Providers is { Count: > 0 } providers
                ? providers.Select(static provider => new AdminBackendProviderResponse(provider.Id, provider.Name)).ToList()
                : [],
            status.CatalogAgeSeconds,
            status.GuideAgeSeconds,
            status.CatalogStale,
            status.GuideStale,
            status.GuideParseErrors);

    /// <summary>
    /// Converts a stored list to the JSON field shape: null means unrestricted/inherit, while
    /// an unreadable stored list (<see cref="ProviderList.DenyAll"/>) becomes an empty array so it
    /// never appears unrestricted.
    /// </summary>
    private static IReadOnlyList<string>? ToProviderIds(ProviderList? list) =>
        list is null
            ? null
            : list.AllowsNothing
                ? []
                : list.Ids;

    private static string ResolveProviderSource(StoredUserSummary user) =>
        user.ProviderList is not null
            ? "user"
            : user.GroupProviderList is not null
                ? "group"
                : "default";

    private static async Task<(IResult? Error, ProviderList? List)> ReadProviderListBodyAsync(
        HttpRequest request,
        CancellationToken cancellationToken)
    {
        JsonDocument document;
        try
        {
            document = await JsonDocument.ParseAsync(request.Body, cancellationToken: cancellationToken);
        }
        catch (JsonException)
        {
            return (
                GatewayProblem.Result(StatusCodes.Status400BadRequest, GatewayProblemCodes.InvalidRequest),
                null);
        }

        using (document)
        {
            if (document.RootElement.ValueKind != JsonValueKind.Object
                || !document.RootElement.TryGetProperty("providers", out var providersElement))
            {
                return (
                    GatewayProblem.Result(StatusCodes.Status400BadRequest, GatewayProblemCodes.InvalidProviders),
                    null);
            }

            if (providersElement.ValueKind == JsonValueKind.Null)
            {
                return (null, null);
            }

            if (providersElement.ValueKind != JsonValueKind.Array)
            {
                return (
                    GatewayProblem.Result(StatusCodes.Status400BadRequest, GatewayProblemCodes.InvalidProviders),
                    null);
            }

            var count = providersElement.GetArrayLength();
            if (count == 0)
            {
                return (
                    GatewayProblem.Result(StatusCodes.Status400BadRequest, GatewayProblemCodes.InvalidProviders),
                    null);
            }

            var ids = new string[count];
            var index = 0;
            foreach (var element in providersElement.EnumerateArray())
            {
                if (element.ValueKind != JsonValueKind.String)
                {
                    return (
                        GatewayProblem.Result(StatusCodes.Status400BadRequest, GatewayProblemCodes.InvalidProviders),
                        null);
                }

                ids[index++] = element.GetString()!;
            }

            if (!ProviderList.TryCreate(ids, out var list))
            {
                return (
                    GatewayProblem.Result(StatusCodes.Status400BadRequest, GatewayProblemCodes.InvalidProviders),
                    null);
            }

            return (null, list);
        }
    }

    private static IResult MapProviderListFailure(
        HttpContext httpContext,
        ProviderListChangeStatus status,
        IReadOnlyList<ProviderListConflict> conflicts,
        string notFoundCode) =>
        status switch
        {
            ProviderListChangeStatus.NotFound => GatewayProblem.Result(
                StatusCodes.Status404NotFound,
                notFoundCode),
            ProviderListChangeStatus.Invalid => GatewayProblem.Result(
                StatusCodes.Status400BadRequest,
                GatewayProblemCodes.InvalidProviders),
            ProviderListChangeStatus.PreconditionFailed => GatewayProblem.Result(
                StatusCodes.Status412PreconditionFailed,
                GatewayProblemCodes.PreconditionFailed),
            ProviderListChangeStatus.Conflict => RecordingsConflictProblem(httpContext, conflicts),
            ProviderListChangeStatus.Unavailable => GatewayProblem.Result(
                StatusCodes.Status503ServiceUnavailable,
                GatewayProblemCodes.BackendUnavailable),
            _ => throw new InvalidOperationException($"Unexpected provider list change status: {status}."),
        };

    private static IResult RecordingsConflictProblem(
        HttpContext httpContext,
        IReadOnlyList<ProviderListConflict> conflicts)
    {
        var problem = GatewayProblem.Body(
            StatusCodes.Status409Conflict,
            GatewayProblemCodes.RecordingsConflict);
        var recordings = conflicts
            .Select(static conflict => new AdminRecordingConflictDto(
                conflict.Recording.Id,
                conflict.SiloUserId,
                conflict.Username,
                conflict.Recording.Title,
                conflict.Recording.ChannelName ?? string.Empty,
                conflict.Recording.StartTime,
                conflict.Recording.State))
            .ToList();

        httpContext.Response.Headers.CacheControl = "no-store";
        return Results.Json(
            new RecordingsConflictProblemBody(
                problem.Type,
                problem.Title,
                problem.Status,
                problem.Detail,
                problem.Code,
                recordings),
            contentType: GatewayProblem.ContentType,
            statusCode: StatusCodes.Status409Conflict);
    }

    internal static string FormatETag(string value) => $"\"{value}\"";

    private static string ComputeUsersETag(IReadOnlyList<StoredUserSummary> users)
    {
        using var hasher = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        WriteHashString(hasher, "admin-users-v3");
        WriteHashInt32(hasher, users.Count);
        for (var i = 0; i < users.Count; i++)
        {
            WriteHashString(hasher, users[i].SiloUserId);
            WriteHashString(hasher, users[i].UpdatedAt);
            WriteHashString(hasher, users[i].GroupId ?? string.Empty);
            WriteHashString(hasher, users[i].GroupName ?? string.Empty);
            WriteHashInt32(hasher, users[i].GroupLimit ?? 0);
            WriteHashInt32(hasher, users[i].SyncPending ? 1 : 0);
            WriteHashString(hasher, users[i].ProviderList?.ToString() ?? string.Empty);
            WriteHashString(hasher, users[i].GroupProviderList?.ToString() ?? string.Empty);
        }

        return Convert.ToHexStringLower(hasher.GetHashAndReset());
    }

    private static void WriteHashInt32(IncrementalHash hasher, int value)
    {
        Span<byte> buffer = stackalloc byte[sizeof(int)];
        BinaryPrimitives.WriteInt32LittleEndian(buffer, value);
        hasher.AppendData(buffer);
    }

    private static void WriteHashString(IncrementalHash hasher, string value)
    {
        var bytes = Encoding.UTF8.GetBytes(value);
        WriteHashInt32(hasher, bytes.Length);
        hasher.AppendData(bytes);
    }

    private static IfMatchCondition ParseIfMatch(StringValues headerValues)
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
}

public sealed class UpsertAdminUserRequest
{
    private string? _groupId;

    public string? Username { get; init; }
    public bool Enabled { get; init; }
    public string? BackendId { get; init; }
    public int? StreamLimit { get; init; }

    [JsonIgnore]
    public bool HasGroupId { get; private set; }

    [JsonPropertyName("groupId")]
    public string? GroupId
    {
        get => _groupId;
        init
        {
            _groupId = value;
            HasGroupId = true;
        }
    }
}

public sealed class SetUserGroupRequest
{
    private string? _groupId;

    [JsonIgnore]
    public bool HasGroupId { get; private set; }

    [JsonPropertyName("groupId")]
    public string? GroupId
    {
        get => _groupId;
        init
        {
            _groupId = value;
            HasGroupId = true;
        }
    }
}

public sealed record UpsertStreamGroupRequest(
    string? Name,
    int StreamLimit);

public sealed record UpdateGatewaySettingsRequest(
    bool AutoEnable,
    int DefaultStreamLimit,
    string? DefaultBackendId,
    string? DefaultGroupId,
    long AutoEnableAfterSiloUserId);

public sealed record AdminUserResponse(
    string SiloUserId,
    string Username,
    bool Enabled,
    string BackendId,
    int? DispatcharrUserId,
    string? DispatcharrUsername,
    bool HasCredentials,
    int StreamLimit,
    int RevocationEpoch,
    string CreatedAt,
    string UpdatedAt,
    bool SyncPending = false,
    string? GroupId = null,
    string? GroupName = null,
    int? GroupStreamLimit = null,
    int EffectiveStreamLimit = 1,
    IReadOnlyList<string>? Providers = null,
    IReadOnlyList<string>? EffectiveProviders = null,
    string ProviderSource = "default");

public sealed record AdminUsersResponse(IReadOnlyList<AdminUserResponse> Users);

public sealed record AdminGroupResponse(
    string Id,
    string Name,
    int StreamLimit,
    IReadOnlyList<string>? Providers,
    int MemberCount,
    int EnabledMemberCount,
    string CreatedAt,
    string UpdatedAt);

public sealed record AdminGroupsResponse(IReadOnlyList<AdminGroupResponse> Groups);

public sealed record AdminBackendProviderResponse(
    string Id,
    string Name);

public sealed record AdminBackendResponse(
    string Id,
    string Name,
    int ChannelProfileId,
    IReadOnlyList<AdminBackendProviderResponse> Providers,
    double? CatalogAgeSeconds,
    double? GuideAgeSeconds,
    bool CatalogStale,
    bool GuideStale,
    int GuideParseErrors);

public sealed record AdminBackendsResponse(IReadOnlyList<AdminBackendResponse> Backends);

public sealed record AdminBackendRefreshResponse(
    string BackendId,
    string Etag,
    int GroupCount,
    int ChannelCount,
    bool Stale,
    AdminBackendResponse Status);

public sealed record AdminRecordingConflictDto(
    string Id,
    string UserId,
    string Username,
    string? Title,
    string ChannelName,
    DateTimeOffset StartTime,
    string State);

public sealed record RecordingsConflictProblemBody(
    string Type,
    string Title,
    int Status,
    string Detail,
    string Code,
    IReadOnlyList<AdminRecordingConflictDto> Recordings);

public sealed record AdminAuditResponse(IReadOnlyList<AuditEntry> Entries);

/// <summary>
/// Ref-counted per-user async lock serializing admin mutations for the same
/// <c>siloUserId</c> without blocking independent users. Stream groups have locks of their own.
/// </summary>
public sealed class UserAdminLockProvider
{
    private readonly ConcurrentDictionary<LockKey, LockEntry> _locks = new();

    public ValueTask<IAsyncDisposable> AcquireAsync(
        string siloUserId,
        CancellationToken cancellationToken)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(siloUserId);
        return AcquireAsync(new LockKey(IsGroup: false, siloUserId), cancellationToken);
    }

    /// <summary>
    /// Locks several groups and users as one scope. Groups come before users, each sorted, so
    /// scopes cannot deadlock with each other or with a single user lock. Do not call this, or
    /// <see cref="AcquireAsync(string, CancellationToken)"/>, while already holding a lock.
    /// </summary>
    public async ValueTask<IAsyncDisposable> AcquireAsync(
        IEnumerable<string> groupIds,
        IEnumerable<string> siloUserIds,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(groupIds);
        ArgumentNullException.ThrowIfNull(siloUserIds);

        var keys = groupIds.Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal)
            .Select(static id => new LockKey(IsGroup: true, id))
            .Concat(siloUserIds.Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal)
                .Select(static id => new LockKey(IsGroup: false, id)))
            .ToArray();
        var scope = new Scope(keys.Length);
        try
        {
            foreach (var key in keys)
            {
                scope.Add(await AcquireAsync(key, cancellationToken));
            }

            return scope;
        }
        catch
        {
            await scope.DisposeAsync();
            throw;
        }
    }

    private async ValueTask<IAsyncDisposable> AcquireAsync(LockKey key, CancellationToken cancellationToken)
    {
        LockEntry entry;
        lock (_locks)
        {
            if (!_locks.TryGetValue(key, out entry!))
            {
                entry = new LockEntry();
                _locks[key] = entry;
            }

            entry.RefCount++;
        }

        try
        {
            await entry.Semaphore.WaitAsync(cancellationToken);
            return new Releaser(this, key, entry);
        }
        catch
        {
            ReleaseRef(key, entry, releaseSemaphore: false);
            throw;
        }
    }

    private void ReleaseRef(LockKey key, LockEntry entry, bool releaseSemaphore)
    {
        if (releaseSemaphore)
        {
            entry.Semaphore.Release();
        }

        lock (_locks)
        {
            entry.RefCount--;
            if (entry.RefCount == 0
                && _locks.TryGetValue(key, out var current)
                && ReferenceEquals(current, entry))
            {
                _locks.Remove(key, out _);
                entry.Semaphore.Dispose();
            }
        }
    }

    private sealed class LockEntry
    {
        public SemaphoreSlim Semaphore { get; } = new(1, 1);
        public int RefCount { get; set; }
    }

    private readonly record struct LockKey(bool IsGroup, string Id);

    private sealed class Scope(int capacity) : IAsyncDisposable
    {
        private readonly List<IAsyncDisposable> _locks = new(capacity);

        public void Add(IAsyncDisposable heldLock) => _locks.Add(heldLock);

        public async ValueTask DisposeAsync()
        {
            for (var i = _locks.Count - 1; i >= 0; i--)
            {
                await _locks[i].DisposeAsync();
            }
        }
    }

    private sealed class Releaser(UserAdminLockProvider owner, LockKey key, LockEntry entry) : IAsyncDisposable
    {
        private int _disposed;

        public ValueTask DisposeAsync()
        {
            if (Interlocked.Exchange(ref _disposed, 1) == 0)
            {
                owner.ReleaseRef(key, entry, releaseSemaphore: true);
            }

            return ValueTask.CompletedTask;
        }
    }
}

public sealed record ActiveStreamsResponse(int Active);
