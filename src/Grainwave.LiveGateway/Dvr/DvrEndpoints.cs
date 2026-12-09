// SPDX-License-Identifier: AGPL-3.0-or-later
using System.Text.Json;
using Grainwave.LiveGateway.Auth;
using Grainwave.LiveGateway.Configuration;
using Grainwave.LiveGateway.Endpoints;
using Grainwave.LiveGateway.Storage;
using Grainwave.LiveGateway.Streams;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Options;

namespace Grainwave.LiveGateway.Dvr;

/// <summary>
/// Maps per-user DVR management endpoints (<c>/api/v1/recordings</c>) and the signed-token
/// recording playback relay (<c>/rec/{token}</c>, <c>/rec/{token}/index.m3u8</c>,
/// <c>/rec/{token}/seg/{segment}</c>). Series/recurring rules are intentionally not exposed.
/// </summary>
public static class DvrEndpoints
{
    public static IEndpointRouteBuilder MapDvrEndpoints(this IEndpointRouteBuilder endpoints)
    {
        var dvr = endpoints.MapGroup("/api/v1/recordings")
            .RequireAuthorization(GatewayPolicies.LiveTvUser);

        dvr.MapGet("", ListRecordingsAsync);
        dvr.MapPost("", CreateRecordingAsync);
        dvr.MapDelete("/{id}", DeleteRecordingAsync);
        dvr.MapPost("/{id}/play", PlayRecordingAsync);

        endpoints.MapGet("/rec/{token}", RelayFileAsync)
            .AllowAnonymous();
        endpoints.MapGet("/rec/{token}/index.m3u8", RelayPlaylistAsync)
            .AllowAnonymous();
        endpoints.MapGet("/rec/{token}/seg/{segment}", RelaySegmentAsync)
            .AllowAnonymous();

        return endpoints;
    }

    private static async Task<IResult> ListRecordingsAsync(
        HttpContext context,
        [FromServices] IUserStore userStore,
        [FromServices] DvrService dvrService,
        CancellationToken cancellationToken)
    {
        var user = await GatewayEndpoints.ResolveLiveTvUserAsync(context, userStore, cancellationToken);
        if (user is null)
        {
            return GatewayProblem.Result(StatusCodes.Status403Forbidden, SiloAuthFailureCodes.LiveTvNotEnabled);
        }

        var result = await dvrService.ListAsync(user, cancellationToken);
        if (result.Status != DvrOperationStatus.Ok || result.Value is null)
        {
            return MapError(result.Status);
        }

        context.Response.Headers.CacheControl = "private, no-store";
        return Results.Ok(new RecordingsListResponse(result.Value));
    }

    private static async Task<IResult> CreateRecordingAsync(
        HttpContext context,
        [FromServices] IUserStore userStore,
        [FromServices] DvrService dvrService,
        [FromServices] IOptions<Microsoft.AspNetCore.Http.Json.JsonOptions> jsonOptions,
        CancellationToken cancellationToken)
    {
        var user = await GatewayEndpoints.ResolveLiveTvUserAsync(context, userStore, cancellationToken);
        if (user is null)
        {
            return GatewayProblem.Result(StatusCodes.Status403Forbidden, SiloAuthFailureCodes.LiveTvNotEnabled);
        }

        CreateRecordingRequest? request;
        try
        {
            request = await JsonSerializer.DeserializeAsync<CreateRecordingRequest>(
                context.Request.Body,
                jsonOptions.Value.SerializerOptions,
                cancellationToken);
        }
        catch (Exception ex) when (ex is JsonException or NotSupportedException or InvalidOperationException)
        {
            return GatewayProblem.Result(StatusCodes.Status400BadRequest, GatewayProblemCodes.InvalidRequest);
        }

        if (request is null)
        {
            return GatewayProblem.Result(StatusCodes.Status400BadRequest, GatewayProblemCodes.InvalidRequest);
        }

        var result = await dvrService.CreateAsync(user, request, cancellationToken);
        if (result.Status != DvrOperationStatus.Created || result.Value is null)
        {
            return MapError(result.Status);
        }

        context.Response.Headers.CacheControl = "no-store";
        return Results.Created(
            $"{context.Request.PathBase}/api/v1/recordings/{Uri.EscapeDataString(result.Value.Id)}",
            result.Value);
    }

    private static async Task<IResult> DeleteRecordingAsync(
        string id,
        HttpContext context,
        [FromServices] IUserStore userStore,
        [FromServices] DvrService dvrService,
        CancellationToken cancellationToken)
    {
        var user = await GatewayEndpoints.ResolveLiveTvUserAsync(context, userStore, cancellationToken);
        if (user is null)
        {
            return GatewayProblem.Result(StatusCodes.Status403Forbidden, SiloAuthFailureCodes.LiveTvNotEnabled);
        }

        var status = await dvrService.DeleteAsync(user, id, cancellationToken);
        return status == DvrOperationStatus.Ok
            ? Results.NoContent()
            : MapError(status);
    }

    private static async Task<IResult> PlayRecordingAsync(
        string id,
        HttpContext context,
        [FromServices] IUserStore userStore,
        [FromServices] DvrService dvrService,
        [FromServices] IOptions<GatewayOptions> gatewayOptions,
        CancellationToken cancellationToken)
    {
        var user = await GatewayEndpoints.ResolveLiveTvUserAsync(context, userStore, cancellationToken);
        if (user is null)
        {
            return GatewayProblem.Result(StatusCodes.Status403Forbidden, SiloAuthFailureCodes.LiveTvNotEnabled);
        }

        var streamBase = gatewayOptions.Value.StreamBaseUrl?.TrimEnd('/')
            ?? $"{context.Request.Scheme}://{context.Request.Host}{context.Request.PathBase}";

        var result = await dvrService.IssuePlayTokenAsync(user, id, streamBase, cancellationToken);
        if (result.Status != DvrOperationStatus.Ok || result.Value is null)
        {
            return MapError(result.Status);
        }

        context.Response.Headers.CacheControl = "no-store";
        return Results.Ok(result.Value);
    }

    private static async Task<IResult> RelayFileAsync(
        string token,
        HttpContext context,
        [FromServices] RecordingTokenCodec tokenCodec,
        [FromServices] IStreamAccountDirectory accounts,
        [FromServices] IRecordingOwnerStore ownerStore,
        [FromServices] ActiveStreamRegistry activeStreams,
        [FromServices] RecordingRelay relay,
        [FromServices] TimeProvider clock,
        CancellationToken cancellationToken)
    {
        var (error, claims, account) = await ValidatePlaybackTokenAsync(
            token,
            tokenCodec,
            accounts,
            ownerStore,
            clock,
            cancellationToken);
        if (error is not null || claims is null || account is null)
        {
            return error!;
        }

        // Recording file transfers (full-file or Range) are long-lived relays and count as one
        // stream against the user's stream_limit and the global GRAINWAVE_MAX_STREAMS cap.
        var registrationResult = activeStreams.TryRegister(
            account.SiloUserId,
            account.StreamLimit,
            claims.DispatcharrRecordingId);
        if (registrationResult.Status != StreamRegistrationStatus.Registered
            || registrationResult.Registration is null)
        {
            await WriteLimitReachedAsync(context, registrationResult.Status);
            return Results.Empty;
        }

        await using (registrationResult.Registration)
        {
            var postCheckError = await ConfirmPlaybackAuthorizationAsync(
                claims,
                accounts,
                ownerStore,
                registrationResult.Registration,
                cancellationToken);
            if (postCheckError is not null)
            {
                return postCheckError;
            }

            using var linked = CancellationTokenSource.CreateLinkedTokenSource(
                cancellationToken,
                registrationResult.Registration.CancellationToken);
            await relay.RelayFileAsync(context, claims, token, linked.Token);
            return Results.Empty;
        }
    }

    private static async Task<IResult> RelayPlaylistAsync(
        string token,
        HttpContext context,
        [FromServices] RecordingTokenCodec tokenCodec,
        [FromServices] IStreamAccountDirectory accounts,
        [FromServices] IRecordingOwnerStore ownerStore,
        [FromServices] RecordingRelay relay,
        [FromServices] TimeProvider clock,
        CancellationToken cancellationToken)
    {
        // HLS playlist fetches are short, bounded text reads and do not consume a stream slot.
        var (error, claims, _) = await ValidatePlaybackTokenAsync(
            token,
            tokenCodec,
            accounts,
            ownerStore,
            clock,
            cancellationToken);
        if (error is not null || claims is null)
        {
            return error!;
        }

        await relay.RelayPlaylistAsync(context, claims, token, cancellationToken);
        return Results.Empty;
    }

    private static async Task<IResult> RelaySegmentAsync(
        string token,
        string segment,
        HttpContext context,
        [FromServices] RecordingTokenCodec tokenCodec,
        [FromServices] IStreamAccountDirectory accounts,
        [FromServices] IRecordingOwnerStore ownerStore,
        [FromServices] ActiveStreamRegistry activeStreams,
        [FromServices] RecordingRelay relay,
        [FromServices] TimeProvider clock,
        CancellationToken cancellationToken)
    {
        var (error, claims, account) = await ValidatePlaybackTokenAsync(
            token,
            tokenCodec,
            accounts,
            ownerStore,
            clock,
            cancellationToken);
        if (error is not null || claims is null || account is null)
        {
            return error!;
        }

        // HLS segments are short-lived transfers: admit them under a separate per-user and
        // global concurrent-segment cap (reusing StreamRegistration for revocation and disposal)
        // so players fetching segments concurrently neither exhaust upstream connections nor
        // consume long-lived stream slots.
        var perUserSegmentLimit = (int)Math.Min(int.MaxValue, Math.Max(4L, account.StreamLimit * 4L));
        var globalSegmentLimit = (int)Math.Min(int.MaxValue, Math.Max(16L, activeStreams.MaxStreams * 4L));
        var registrationResult = activeStreams.TryRegisterDvrSegment(
            account.SiloUserId,
            claims.DispatcharrRecordingId,
            perUserSegmentLimit,
            globalSegmentLimit);
        if (registrationResult.Status != StreamRegistrationStatus.Registered
            || registrationResult.Registration is null)
        {
            await WriteLimitReachedAsync(context, registrationResult.Status);
            return Results.Empty;
        }

        await using (registrationResult.Registration)
        {
            var postCheckError = await ConfirmPlaybackAuthorizationAsync(
                claims,
                accounts,
                ownerStore,
                registrationResult.Registration,
                cancellationToken);
            if (postCheckError is not null)
            {
                return postCheckError;
            }

            using var linked = CancellationTokenSource.CreateLinkedTokenSource(
                cancellationToken,
                registrationResult.Registration.CancellationToken);
            await relay.RelaySegmentAsync(context, claims, segment, linked.Token);
            return Results.Empty;
        }
    }

    private static async Task<(IResult? Error, RecordingToken? Claims, StreamAccount? Account)> ValidatePlaybackTokenAsync(
        string rawToken,
        RecordingTokenCodec tokenCodec,
        IStreamAccountDirectory accounts,
        IRecordingOwnerStore ownerStore,
        TimeProvider clock,
        CancellationToken cancellationToken)
    {
        var validation = tokenCodec.Validate(rawToken, clock.GetUtcNow().ToUnixTimeSeconds());
        if (!validation.IsValid || validation.Token is not { } claims)
        {
            return (
                GatewayProblem.Result(StatusCodes.Status401Unauthorized, SiloAuthFailureCodes.InvalidCredential),
                null,
                null);
        }

        var account = await accounts.FindAsync(claims.SiloUserId, cancellationToken);
        if (!IsAccountAuthorizedForRecordingToken(account, claims))
        {
            return (
                GatewayProblem.Result(StatusCodes.Status401Unauthorized, SiloAuthFailureCodes.InvalidCredential),
                null,
                null);
        }

        var owner = await ownerStore.FindUserRecordingByDispatcharrIdAsync(
            claims.DispatcharrRecordingId,
            claims.SiloUserId,
            claims.BackendId,
            cancellationToken);
        if (owner is null)
        {
            return (
                GatewayProblem.Result(StatusCodes.Status404NotFound, GatewayProblemCodes.NotFound),
                null,
                null);
        }

        return (null, claims, account);
    }

    private static async Task<IResult?> ConfirmPlaybackAuthorizationAsync(
        RecordingToken claims,
        IStreamAccountDirectory accounts,
        IRecordingOwnerStore ownerStore,
        StreamRegistration registration,
        CancellationToken cancellationToken)
    {
        // Post-registration re-check closes the race between ValidatePlaybackTokenAsync and
        // TryRegister: if an admin disabled/switched the user or the owner deleted the
        // recording before registration entered the registry, this read observes it; if after,
        // CancelUser/CancelRecording already cancelled or will cancel this registration.
        var confirmedAccount = await accounts.FindAsync(claims.SiloUserId, cancellationToken);
        if (!IsAccountAuthorizedForRecordingToken(confirmedAccount, claims)
            || registration.IsCancellationRequested)
        {
            return GatewayProblem.Result(StatusCodes.Status401Unauthorized, SiloAuthFailureCodes.InvalidCredential);
        }

        var confirmedOwner = await ownerStore.FindUserRecordingByDispatcharrIdAsync(
            claims.DispatcharrRecordingId,
            claims.SiloUserId,
            claims.BackendId,
            cancellationToken);
        if (confirmedOwner is null || registration.IsCancellationRequested)
        {
            return GatewayProblem.Result(StatusCodes.Status404NotFound, GatewayProblemCodes.NotFound);
        }

        return null;
    }

    private static bool IsAccountAuthorizedForRecordingToken(StreamAccount? account, RecordingToken claims) =>
        account is not null
        && account.Enabled
        && string.Equals(account.BackendId, claims.BackendId, StringComparison.Ordinal)
        && account.RevocationEpoch == claims.RevocationEpoch;

    private static Task WriteLimitReachedAsync(HttpContext context, StreamRegistrationStatus status)
    {
        var reason = status == StreamRegistrationStatus.UserLimitReached
            ? StreamRelayError.UserLimitReached
            : StreamRelayError.GlobalLimitReached;
        return StreamRelay.WriteJsonAsync(
            context,
            StatusCodes.Status429TooManyRequests,
            new StreamRelayError(reason));
    }

    private static IResult MapError(DvrOperationStatus status) => status switch
    {
        DvrOperationStatus.InvalidRequest =>
            GatewayProblem.Result(StatusCodes.Status400BadRequest, GatewayProblemCodes.InvalidRequest),
        DvrOperationStatus.NotFound =>
            GatewayProblem.Result(StatusCodes.Status404NotFound, GatewayProblemCodes.NotFound),
        DvrOperationStatus.Forbidden =>
            GatewayProblem.Result(StatusCodes.Status403Forbidden, SiloAuthFailureCodes.LiveTvNotEnabled),
        DvrOperationStatus.LimitReached =>
            GatewayProblem.Result(StatusCodes.Status409Conflict, GatewayProblemCodes.RecordingLimitReached),
        DvrOperationStatus.Conflict =>
            GatewayProblem.Result(StatusCodes.Status409Conflict, GatewayProblemCodes.RecordingConflict),
        DvrOperationStatus.CatalogUnavailable =>
            GatewayProblem.Result(StatusCodes.Status503ServiceUnavailable, GatewayProblemCodes.CatalogUnavailable),
        _ =>
            GatewayProblem.Result(StatusCodes.Status503ServiceUnavailable, GatewayProblemCodes.BackendUnavailable),
    };
}
