// SPDX-License-Identifier: AGPL-3.0-or-later
using System.Globalization;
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
/// <c>/rec/{token}/seg/{segment}</c>). The same three routes under <c>/rec/{token}/aac</c>
/// serve the recording with its audio re-encoded to AAC-LC for browsers. Series/recurring
/// rules are intentionally not exposed.
/// </summary>
public static class DvrEndpoints
{
    public static IEndpointRouteBuilder MapDvrEndpoints(this IEndpointRouteBuilder endpoints)
    {
        var dvr = endpoints.MapGroup("/api/v1/recordings")
            .RequireAuthorization(GatewayPolicies.LiveTvUser);

        dvr.MapGet("", ListRecordingsAsync);
        dvr.MapPost("", CreateRecordingAsync);
        dvr.MapPost("/{id}/stop", StopRecordingAsync);
        dvr.MapDelete("/{id}", DeleteRecordingAsync);
        dvr.MapPost("/{id}/play", PlayRecordingAsync);

        endpoints.MapGet("/rec/{token}", RelayFileAsync)
            .AllowAnonymous();
        endpoints.MapGet("/rec/{token}/index.m3u8", RelayPlaylistAsync)
            .AllowAnonymous();
        endpoints.MapGet("/rec/{token}/seg/{segment}", RelaySegmentAsync)
            .AllowAnonymous();

        endpoints.MapGet("/rec/{token}/aac", RelayAacFileAsync)
            .AllowAnonymous();
        endpoints.MapGet("/rec/{token}/aac/index.m3u8", RelayAacPlaylistAsync)
            .AllowAnonymous();
        endpoints.MapGet("/rec/{token}/aac/seg/{segment}", RelayAacSegmentAsync)
            .AllowAnonymous();

        // Ends a DVR HLS session at once so its stream slot is free, instead of waiting out the
        // idle sweep. The session URL is the credential, as for the GET routes.
        endpoints.MapDelete("/rec/{token}/index.m3u8", EndHlsSessionAsync)
            .AllowAnonymous();
        endpoints.MapDelete("/rec/{token}/aac/index.m3u8", EndAacHlsSessionAsync)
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

    private static async Task<IResult> StopRecordingAsync(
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

        var result = await dvrService.StopAsync(user, id, cancellationToken);
        if (result.Status != DvrOperationStatus.Ok || result.Value is null)
        {
            return MapError(result.Status);
        }

        context.Response.Headers.CacheControl = "no-store";
        return Results.Ok(result.Value);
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
        CancellationToken cancellationToken,
        [FromQuery] string? variant = null)
    {
        var user = await GatewayEndpoints.ResolveLiveTvUserAsync(context, userStore, cancellationToken);
        if (user is null)
        {
            return GatewayProblem.Result(StatusCodes.Status403Forbidden, SiloAuthFailureCodes.LiveTvNotEnabled);
        }

        var streamBase = gatewayOptions.Value.StreamBaseUrl?.TrimEnd('/')
            ?? $"{context.Request.Scheme}://{context.Request.Host}{context.Request.PathBase}";

        var result = await dvrService.IssuePlayTokenAsync(user, id, streamBase, variant, cancellationToken);
        if (result.Status != DvrOperationStatus.Ok || result.Value is null)
        {
            return MapError(result.Status);
        }

        context.Response.Headers.CacheControl = "no-store";
        return Results.Ok(result.Value);
    }

    private const int MaxRegistrationAttempts = 3;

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
        // stream against the user, stream group, and global GRAINWAVE_MAX_STREAMS limits.
        var (registration, acquireError) = await TryAcquireRecordingStreamAsync(
            context,
            claims,
            account,
            accounts,
            ownerStore,
            activeStreams,
            StreamTranscodeKind.None,
            cancellationToken);
        if (registration is null)
        {
            return acquireError!;
        }

        var promotedToHlsSession = false;
        try
        {
            using var linked = CancellationTokenSource.CreateLinkedTokenSource(
                cancellationToken,
                registration.CancellationToken);
            promotedToHlsSession = await relay.RelayFileAsync(context, claims, token, registration, linked.Token);
            return Results.Empty;
        }
        finally
        {
            if (!promotedToHlsSession)
            {
                await registration.DisposeAsync();
            }
        }
    }

    private static async Task<IResult> RelayAacFileAsync(
        string token,
        HttpContext context,
        [FromServices] RecordingTokenCodec tokenCodec,
        [FromServices] IStreamAccountDirectory accounts,
        [FromServices] IRecordingOwnerStore ownerStore,
        [FromServices] ActiveStreamRegistry activeStreams,
        [FromServices] RecordingRelay relay,
        [FromServices] IRecordingAudioTranscoder audioTranscoder,
        [FromServices] IOptions<DvrOptions> dvrOptions,
        [FromServices] TimeProvider clock,
        CancellationToken cancellationToken,
        [FromQuery] string? start = null)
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

        if (!TryParseStartSeconds(start, dvrOptions.Value.MaxStartOffset, out var startSeconds))
        {
            return GatewayProblem.Result(StatusCodes.Status400BadRequest, GatewayProblemCodes.InvalidRequest);
        }

        var (registration, acquireError) = await TryAcquireRecordingStreamAsync(
            context,
            claims,
            account,
            accounts,
            ownerStore,
            activeStreams,
            StreamTranscodeKind.Audio,
            cancellationToken);
        if (registration is null)
        {
            return acquireError!;
        }

        // Returning the result out of this block frees the slot before a refusal is written.
        await using (registration)
        {
            using var linked = CancellationTokenSource.CreateLinkedTokenSource(
                cancellationToken,
                registration.CancellationToken);
            return await relay.RelayAacFileAsync(context, claims, startSeconds, audioTranscoder, linked.Token);
        }
    }

    private static bool TryParseStartSeconds(string? value, TimeSpan maximum, out double seconds)
    {
        seconds = 0;
        return value is null
            || (double.TryParse(value, NumberStyles.Float, CultureInfo.InvariantCulture, out seconds)
                && double.IsFinite(seconds)
                && seconds >= 0
                && seconds <= maximum.TotalSeconds);
    }

    private static Task<IResult> RelayPlaylistAsync(
        string token,
        HttpContext context,
        [FromServices] RecordingTokenCodec tokenCodec,
        [FromServices] IStreamAccountDirectory accounts,
        [FromServices] IRecordingOwnerStore ownerStore,
        [FromServices] ActiveStreamRegistry activeStreams,
        [FromServices] RecordingRelay relay,
        [FromServices] TimeProvider clock,
        CancellationToken cancellationToken) =>
        RelayPlaylistCoreAsync(
            token,
            context,
            tokenCodec,
            accounts,
            ownerStore,
            activeStreams,
            relay,
            clock,
            transcodeAudio: false,
            cancellationToken);

    private static Task<IResult> RelayAacPlaylistAsync(
        string token,
        HttpContext context,
        [FromServices] RecordingTokenCodec tokenCodec,
        [FromServices] IStreamAccountDirectory accounts,
        [FromServices] IRecordingOwnerStore ownerStore,
        [FromServices] ActiveStreamRegistry activeStreams,
        [FromServices] RecordingRelay relay,
        [FromServices] TimeProvider clock,
        CancellationToken cancellationToken) =>
        RelayPlaylistCoreAsync(
            token,
            context,
            tokenCodec,
            accounts,
            ownerStore,
            activeStreams,
            relay,
            clock,
            transcodeAudio: true,
            cancellationToken);

    private static async Task<IResult> RelayPlaylistCoreAsync(
        string token,
        HttpContext context,
        RecordingTokenCodec tokenCodec,
        IStreamAccountDirectory accounts,
        IRecordingOwnerStore ownerStore,
        ActiveStreamRegistry activeStreams,
        RecordingRelay relay,
        TimeProvider clock,
        bool transcodeAudio,
        CancellationToken cancellationToken)
    {
        // DVR HLS sessions hold one stream slot per recording session token until idle sweep,
        // and follow a /hls -> /file/ redirect under that counted slot.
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

        await relay.RelayPlaylistAsync(
            context,
            claims,
            token,
            ct => TryAcquireRecordingStreamAsync(
                context,
                claims,
                account,
                accounts,
                ownerStore,
                activeStreams,
                transcodeAudio ? StreamTranscodeKind.Audio : StreamTranscodeKind.None,
                ct),
            cancellationToken,
            transcodeAudio);
        return Results.Empty;
    }

    private static Task<IResult> EndHlsSessionAsync(
        string token,
        [FromServices] RecordingTokenCodec tokenCodec,
        [FromServices] RecordingRelay relay,
        [FromServices] TimeProvider clock) =>
        EndHlsSessionCoreAsync(token, tokenCodec, relay, clock, transcodeAudio: false);

    private static Task<IResult> EndAacHlsSessionAsync(
        string token,
        [FromServices] RecordingTokenCodec tokenCodec,
        [FromServices] RecordingRelay relay,
        [FromServices] TimeProvider clock) =>
        EndHlsSessionCoreAsync(token, tokenCodec, relay, clock, transcodeAudio: true);

    private static async Task<IResult> EndHlsSessionCoreAsync(
        string token,
        RecordingTokenCodec tokenCodec,
        RecordingRelay relay,
        TimeProvider clock,
        bool transcodeAudio)
    {
        if (!tokenCodec.Validate(token, clock.GetUtcNow().ToUnixTimeSeconds()).IsValid)
        {
            return GatewayProblem.Result(StatusCodes.Status401Unauthorized, SiloAuthFailureCodes.InvalidCredential);
        }

        await relay.EndHlsSessionAsync(token, transcodeAudio);
        return Results.NoContent();
    }

    private static Task<IResult> RelaySegmentAsync(
        string token,
        string segment,
        HttpContext context,
        [FromServices] RecordingTokenCodec tokenCodec,
        [FromServices] IStreamAccountDirectory accounts,
        [FromServices] IRecordingOwnerStore ownerStore,
        [FromServices] ActiveStreamRegistry activeStreams,
        [FromServices] RecordingRelay relay,
        [FromServices] TimeProvider clock,
        CancellationToken cancellationToken) =>
        RelaySegmentCoreAsync(
            token,
            segment,
            context,
            tokenCodec,
            accounts,
            ownerStore,
            activeStreams,
            relay,
            clock,
            audioTranscoder: null,
            cancellationToken);

    private static Task<IResult> RelayAacSegmentAsync(
        string token,
        string segment,
        HttpContext context,
        [FromServices] RecordingTokenCodec tokenCodec,
        [FromServices] IStreamAccountDirectory accounts,
        [FromServices] IRecordingOwnerStore ownerStore,
        [FromServices] ActiveStreamRegistry activeStreams,
        [FromServices] RecordingRelay relay,
        [FromServices] IRecordingAudioTranscoder audioTranscoder,
        [FromServices] TimeProvider clock,
        CancellationToken cancellationToken) =>
        RelaySegmentCoreAsync(
            token,
            segment,
            context,
            tokenCodec,
            accounts,
            ownerStore,
            activeStreams,
            relay,
            clock,
            audioTranscoder,
            cancellationToken);

    private static async Task<IResult> RelaySegmentCoreAsync(
        string token,
        string segment,
        HttpContext context,
        RecordingTokenCodec tokenCodec,
        IStreamAccountDirectory accounts,
        IRecordingOwnerStore ownerStore,
        ActiveStreamRegistry activeStreams,
        RecordingRelay relay,
        TimeProvider clock,
        IRecordingAudioTranscoder? audioTranscoder,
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

        // Strict accounting: every DVR HLS segment transfer must execute inside a counted
        // DVR HLS session (reusing the active session for this token or lazily acquiring one
        // after an idle sweep), while still enforcing the per-user/per-group/global concurrent
        // segment cap on the short-lived segment transfer itself.
        await relay.RelaySegmentAsync(
            context,
            claims,
            token,
            segment,
            ct => TryAcquireRecordingStreamAsync(
                context,
                claims,
                account,
                accounts,
                ownerStore,
                activeStreams,
                audioTranscoder is null ? StreamTranscodeKind.None : StreamTranscodeKind.Audio,
                ct),
            ct => TryAcquireRecordingSegmentAsync(
                context,
                claims,
                account,
                accounts,
                ownerStore,
                activeStreams,
                ct),
            cancellationToken,
            audioTranscoder);
        return Results.Empty;
    }

    private static async Task<(StreamRegistration? Registration, IResult? Error)> TryAcquireRecordingStreamAsync(
        HttpContext context,
        RecordingToken claims,
        StreamAccount initialAccount,
        IStreamAccountDirectory accounts,
        IRecordingOwnerStore ownerStore,
        ActiveStreamRegistry activeStreams,
        StreamTranscodeKind transcodeKind,
        CancellationToken cancellationToken)
    {
        var currentAccount = initialAccount;
        var lastChangeWasGroup = false;

        for (var attempt = 0; attempt < MaxRegistrationAttempts; attempt++)
        {
            var registrationResult = activeStreams.TryRegister(
                currentAccount.SiloUserId,
                currentAccount.StreamLimit,
                claims.DispatcharrRecordingId,
                transcodeKind: transcodeKind,
                groupId: currentAccount.GroupId,
                groupStreamLimit: currentAccount.GroupLimit);
            if (registrationResult.Status != StreamRegistrationStatus.Registered
                || registrationResult.Registration is null)
            {
                await WriteLimitReachedAsync(context, registrationResult.Status);
                return (null, Results.Empty);
            }

            var owned = registrationResult.Registration;
            var handedOff = false;
            try
            {
                var (postCheckError, confirmedAccount) = await ConfirmPlaybackAuthorizationAsync(
                    claims,
                    accounts,
                    ownerStore,
                    owned,
                    cancellationToken);
                if (postCheckError is not null || confirmedAccount is null)
                {
                    return (null, postCheckError!);
                }

                if (HasSameEnforcementLimits(currentAccount, confirmedAccount))
                {
                    handedOff = true;
                    return (owned, null);
                }

                lastChangeWasGroup = !string.Equals(currentAccount.GroupId, confirmedAccount.GroupId, StringComparison.Ordinal)
                    || currentAccount.GroupLimit != confirmedAccount.GroupLimit;
                currentAccount = confirmedAccount;
            }
            finally
            {
                if (!handedOff)
                {
                    await owned.DisposeAsync();
                }
            }
        }

        await WriteLimitReachedAsync(
            context,
            lastChangeWasGroup
                ? StreamRegistrationStatus.GroupLimitReached
                : StreamRegistrationStatus.UserLimitReached);
        return (null, Results.Empty);
    }

    private static async Task<(StreamRegistration? Registration, IResult? Error)> TryAcquireRecordingSegmentAsync(
        HttpContext context,
        RecordingToken claims,
        StreamAccount initialAccount,
        IStreamAccountDirectory accounts,
        IRecordingOwnerStore ownerStore,
        ActiveStreamRegistry activeStreams,
        CancellationToken cancellationToken)
    {
        var currentAccount = initialAccount;
        var lastChangeWasGroup = false;
        var globalSegmentLimit = (int)Math.Min(int.MaxValue, Math.Max(16L, activeStreams.MaxStreams * 4L));

        for (var attempt = 0; attempt < MaxRegistrationAttempts; attempt++)
        {
            var perUserSegmentLimit = (int)Math.Min(int.MaxValue, Math.Max(4L, currentAccount.StreamLimit * 4L));
            int? groupSegmentLimit = currentAccount.GroupId is not null && currentAccount.GroupLimit is int groupLimit
                ? (int)Math.Min(int.MaxValue, Math.Max(4L, groupLimit * 4L))
                : null;

            var registrationResult = activeStreams.TryRegisterDvrSegment(
                currentAccount.SiloUserId,
                claims.DispatcharrRecordingId,
                perUserSegmentLimit,
                globalSegmentLimit,
                currentAccount.GroupId,
                groupSegmentLimit);
            if (registrationResult.Status != StreamRegistrationStatus.Registered
                || registrationResult.Registration is null)
            {
                await WriteLimitReachedAsync(context, registrationResult.Status);
                return (null, Results.Empty);
            }

            var owned = registrationResult.Registration;
            var handedOff = false;
            try
            {
                var (postCheckError, confirmedAccount) = await ConfirmPlaybackAuthorizationAsync(
                    claims,
                    accounts,
                    ownerStore,
                    owned,
                    cancellationToken);
                if (postCheckError is not null || confirmedAccount is null)
                {
                    return (null, postCheckError!);
                }

                if (HasSameEnforcementLimits(currentAccount, confirmedAccount))
                {
                    handedOff = true;
                    return (owned, null);
                }

                lastChangeWasGroup = !string.Equals(currentAccount.GroupId, confirmedAccount.GroupId, StringComparison.Ordinal)
                    || currentAccount.GroupLimit != confirmedAccount.GroupLimit;
                currentAccount = confirmedAccount;
            }
            finally
            {
                if (!handedOff)
                {
                    await owned.DisposeAsync();
                }
            }
        }

        await WriteLimitReachedAsync(
            context,
            lastChangeWasGroup
                ? StreamRegistrationStatus.GroupLimitReached
                : StreamRegistrationStatus.UserLimitReached);
        return (null, Results.Empty);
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

    private static async Task<(IResult? Error, StreamAccount? Account)> ConfirmPlaybackAuthorizationAsync(
        RecordingToken claims,
        IStreamAccountDirectory accounts,
        IRecordingOwnerStore ownerStore,
        StreamRegistration registration,
        CancellationToken cancellationToken)
    {
        // Post-registration re-check closes the race between ValidatePlaybackTokenAsync and
        // TryRegister: if an admin disabled/switched the user, changed their group/limits,
        // or the owner deleted the recording before registration entered the registry, this
        // read observes it; if after, CancelUser/CancelRecording already cancelled or will
        // cancel this registration.
        var confirmedAccount = await accounts.FindAsync(claims.SiloUserId, cancellationToken);
        if (!IsAccountAuthorizedForRecordingToken(confirmedAccount, claims)
            || registration.IsCancellationRequested)
        {
            return (GatewayProblem.Result(StatusCodes.Status401Unauthorized, SiloAuthFailureCodes.InvalidCredential), null);
        }

        var confirmedOwner = await ownerStore.FindUserRecordingByDispatcharrIdAsync(
            claims.DispatcharrRecordingId,
            claims.SiloUserId,
            claims.BackendId,
            cancellationToken);
        if (confirmedOwner is null || registration.IsCancellationRequested)
        {
            return (GatewayProblem.Result(StatusCodes.Status404NotFound, GatewayProblemCodes.NotFound), null);
        }

        return (null, confirmedAccount);
    }

    private static bool IsAccountAuthorizedForRecordingToken(StreamAccount? account, RecordingToken claims) =>
        account is not null
        && account.Enabled
        && string.Equals(account.BackendId, claims.BackendId, StringComparison.Ordinal)
        && account.RevocationEpoch == claims.RevocationEpoch;

    private static bool HasSameEnforcementLimits(StreamAccount initial, StreamAccount confirmed) =>
        string.Equals(initial.GroupId, confirmed.GroupId, StringComparison.Ordinal)
        && initial.GroupLimit == confirmed.GroupLimit
        && initial.StreamLimit == confirmed.StreamLimit;

    private static Task WriteLimitReachedAsync(HttpContext context, StreamRegistrationStatus status)
    {
        var reason = status switch
        {
            StreamRegistrationStatus.UserLimitReached => StreamRelayError.UserLimitReached,
            StreamRegistrationStatus.GroupLimitReached => StreamRelayError.GroupLimitReached,
            StreamRegistrationStatus.TranscodeLimitReached => StreamRelayError.TranscodeLimitReached,
            StreamRegistrationStatus.AudioTranscodeLimitReached => StreamRelayError.AudioTranscodeLimitReached,
            _ => StreamRelayError.GlobalLimitReached,
        };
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
        DvrOperationStatus.NotActive =>
            GatewayProblem.Result(StatusCodes.Status409Conflict, GatewayProblemCodes.RecordingNotActive),
        DvrOperationStatus.CatalogUnavailable =>
            GatewayProblem.Result(StatusCodes.Status503ServiceUnavailable, GatewayProblemCodes.CatalogUnavailable),
        _ =>
            GatewayProblem.Result(StatusCodes.Status503ServiceUnavailable, GatewayProblemCodes.BackendUnavailable),
    };
}
