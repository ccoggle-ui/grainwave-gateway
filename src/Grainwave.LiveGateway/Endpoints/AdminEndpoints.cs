// SPDX-License-Identifier: AGPL-3.0-or-later
using System.Buffers.Binary;
using System.Collections.Concurrent;
using System.Runtime.ExceptionServices;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Serialization;
using Grainwave.LiveGateway.Auth;
using Grainwave.LiveGateway.Backends;
using Grainwave.LiveGateway.Catalog;
using Grainwave.LiveGateway.Configuration;
using Grainwave.LiveGateway.Provisioning;
using Grainwave.LiveGateway.Storage;
using Grainwave.LiveGateway.Streams;
using Microsoft.AspNetCore.Mvc;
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
        adminApi.MapGet("/groups", GetGroupsAsync);
        adminApi.MapPost("/groups", PostGroupAsync);
        adminApi.MapPut("/groups/{groupId}", PutGroupAsync);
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

        await using var userLock = await userLocks.AcquireAsync(normalizedId, cancellationToken);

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

            if (effectiveProviderList is not null && backend.Providers is not { Count: > 0 })
            {
                return GatewayProblem.Result(
                    StatusCodes.Status400BadRequest,
                    GatewayProblemCodes.InvalidRequest);
            }

            var providerListChanged = existing is not null
                && !Equals(effectiveProviderList, existing.EffectiveProviderList);

            var isBackendSwitch = existing is not null
                && !string.IsNullOrWhiteSpace(existing.BackendId)
                && !string.Equals(existing.BackendId, backend.Id, StringComparison.Ordinal);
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
            var effectiveUsername = !string.IsNullOrWhiteSpace(request.Username)
                ? request.Username.Trim()
                : existing?.Username ?? string.Empty;

            var canRecordPreCallIntent = DispatcharrProvisioner.TryBuildGrainwaveUsername(
                normalizedId,
                out var deterministicUsername)
                && (existingDispatcharrUsername is null
                    || string.Equals(existingDispatcharrUsername, deterministicUsername, StringComparison.Ordinal));

            if (!isBackendSwitch)
            {
                if (!providerListChanged
                    && existing is { Enabled: true }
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
                                cancellationToken);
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
                            }
                        }
                        catch (Exception ex) when (ex is ProvisionerNotConfiguredException or ProvisionerUnavailableException)
                        {
                            syncPending = true;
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

                // Drain any pending revocations left on other backends before touching the current backend.
                var preRevokeFailure = await RevokePendingBackendsAsync(
                    normalizedId,
                    excludeBackendId: backend.Id,
                    store,
                    backendRegistry,
                    provisioner,
                    logger,
                    cancellationToken);
                if (preRevokeFailure is not null)
                {
                    return preRevokeFailure;
                }
            }

            var hadPriorPendingForTarget = false;
            if (canRecordPreCallIntent)
            {
                var priorPending = await store.ListPendingBackendRevocationsAsync(normalizedId, cancellationToken);
                hadPriorPendingForTarget = priorPending.Any(p => string.Equals(p.BackendId, backend.Id, StringComparison.Ordinal));

                // Persist durable pre-call intent before any remote provisioning side effect
                // so client cancellation or process crash can still discover and revoke credentials.
                await store.RecordPendingBackendRevocationAsync(
                    normalizedId,
                    backend.Id,
                    existingDispatcharrUserId,
                    deterministicUsername,
                    cancellationToken);
            }

            var shouldRecordPendingAuth = existing is not null && (existing.Enabled || existing.HasCredentials);
            var hadPriorPendingAuth = false;
            if (shouldRecordPendingAuth)
            {
                hadPriorPendingAuth = await store.HasPendingAuthRevocationAsync(normalizedId, cancellationToken);
                // Persist durable fail-closed authorization intent before any remote mutation
                // so a subsequent users-table write failure or switch rollback failure cannot
                // leave a locally authorized user across requests or restarts.
                await store.RecordPendingAuthRevocationAsync(
                    normalizedId,
                    isBackendSwitch ? "backend_switch" : "user_update",
                    cancellationToken);
            }

            if (canRecordPreCallIntent || shouldRecordPendingAuth)
            {
                activeStreams?.CancelUser(normalizedId);
            }

            if (pushesOtherList)
            {
                await syncStore.MarkUserProviderSyncUnknownAsync(normalizedId, cancellationToken);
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
                    cancellationToken);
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
                        cancellationToken);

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
                updated = await store.UpsertEnabledUserAsync(upsertCommand, cancellationToken);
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

                        if (isBackendSwitch)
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

            if (isBackendSwitch)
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
        CancellationToken cancellationToken)
    {
        var firstFailure = await AutoEnableService.RevokePendingBackendsAsync(
            siloUserId,
            excludeBackendId,
            store,
            backendRegistry,
            provisioner,
            logger,
            cancellationToken);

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
            .Select(backend => tracker.GetStatus(backend.Id, backend.Name, backend.ChannelProfileId))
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

        var status = tracker.GetStatus(backend.Id, backend.Name, backend.ChannelProfileId);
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
        IGatewayStore store,
        UserAdminLockProvider userLocks,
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

        await using var userLock = await userLocks.AcquireAsync(normalizedId, cancellationToken);

        var updated = await store.SetUserGroupAsync(
            new SetUserGroupCommand(
                normalizedId,
                normalizedGroupId,
                actor,
                IfMatch: ifMatch,
                ReportedActor: reportedActor),
            cancellationToken);

        if (updated is null)
        {
            return GatewayProblem.Result(
                StatusCodes.Status404NotFound,
                GatewayProblemCodes.NotFound);
        }

        httpContext.Response.Headers.ETag = FormatETag(updated.UpdatedAt);
        return Results.Ok(ToResponse(updated));
    }

    private static async Task<IResult> GetGroupsAsync(
        IGatewayStore store,
        CancellationToken cancellationToken)
    {
        var groups = await store.ListGroupsAsync(cancellationToken);
        return Results.Ok(new AdminGroupsResponse(groups));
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

        return Results.Created($"{GatewayPaths.AdminPrefix}/api/groups/{created.Id}", created);
    }

    private static async Task<IResult> PutGroupAsync(
        string groupId,
        UpsertStreamGroupRequest request,
        HttpContext httpContext,
        IGatewayStore store,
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

        var updated = await store.UpdateGroupAsync(
            new UpdateStreamGroupCommand(normalizedId, normalizedName, request.StreamLimit, actor, reportedActor),
            cancellationToken);

        if (updated is null)
        {
            return GatewayProblem.Result(
                StatusCodes.Status404NotFound,
                GatewayProblemCodes.GroupNotFound);
        }

        return Results.Ok(updated);
    }

    private static async Task<IResult> DeleteGroupAsync(
        string groupId,
        HttpContext httpContext,
        IGatewayStore store,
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

        var deleted = await store.DeleteGroupAsync(normalizedId, actor, reportedActor, cancellationToken);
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

        if (normalizedBackendId is not null && backendRegistry.Find(normalizedBackendId) is null)
        {
            return GatewayProblem.Result(
                StatusCodes.Status400BadRequest,
                GatewayProblemCodes.UnknownBackend);
        }

        var normalizedGroupId = string.IsNullOrWhiteSpace(request.DefaultGroupId)
            ? null
            : request.DefaultGroupId.Trim();

        if (normalizedGroupId is not null)
        {
            if (!IsValidGroupId(normalizedGroupId))
            {
                return GatewayProblem.Result(
                    StatusCodes.Status400BadRequest,
                    GatewayProblemCodes.InvalidRequest);
            }

            if (await store.FindGroupAsync(normalizedGroupId, cancellationToken) is null)
            {
                return GatewayProblem.Result(
                    StatusCodes.Status400BadRequest,
                    GatewayProblemCodes.GroupNotFound);
            }
        }

        var actor = ResolveActor(httpContext);
        var reportedActor = ReadReportedActor(httpContext.Request);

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
            syncPending,
            user.GroupId,
            user.GroupName,
            user.GroupLimit,
            user.GroupLimit is int groupLimit
                ? Math.Min(user.StreamLimit, groupLimit)
                : user.StreamLimit);

    internal static string FormatETag(string value) => $"\"{value}\"";

    private static string ComputeUsersETag(IReadOnlyList<StoredUserSummary> users)
    {
        using var hasher = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        WriteHashString(hasher, "admin-users-v2");
        WriteHashInt32(hasher, users.Count);
        for (var i = 0; i < users.Count; i++)
        {
            WriteHashString(hasher, users[i].SiloUserId);
            WriteHashString(hasher, users[i].UpdatedAt);
            WriteHashString(hasher, users[i].GroupId ?? string.Empty);
            WriteHashString(hasher, users[i].GroupName ?? string.Empty);
            WriteHashInt32(hasher, users[i].GroupLimit ?? 0);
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
    int EffectiveStreamLimit = 1);

public sealed record AdminUsersResponse(IReadOnlyList<AdminUserResponse> Users);

public sealed record AdminGroupsResponse(IReadOnlyList<StreamGroupSummary> Groups);

public sealed record AdminBackendsResponse(IReadOnlyList<BackendHealthStatus> Backends);

public sealed record AdminBackendRefreshResponse(
    string BackendId,
    string Etag,
    int GroupCount,
    int ChannelCount,
    bool Stale,
    BackendHealthStatus Status);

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
