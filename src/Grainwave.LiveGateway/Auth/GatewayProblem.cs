// SPDX-License-Identifier: AGPL-3.0-or-later
using Microsoft.AspNetCore.Http;

namespace Grainwave.LiveGateway.Auth;

/// <summary>
/// RFC 9457 problem responses for authentication and authorization failures. The
/// <c>type</c> is a gateway-controlled URN and its final segment repeats the
/// <c>code</c> so clients can switch on either member, mirroring Silo's convention of
/// a stable final path segment.
/// </summary>
public static class GatewayProblem
{
    public const string ContentType = "application/problem+json";

    private const string TypeOrigin = "urn:grainwave:problem:";

    public static GatewayProblemBody Body(int status, string code) =>
        new(
            TypeOrigin + code,
            TitleFor(code),
            status,
            DetailFor(code),
            code);

    public static IResult Result(int status, string code) => new ProblemResult(status, code);

    public static Task WriteAsync(HttpContext context, int status, string code, CancellationToken cancellationToken)
    {
        context.Response.StatusCode = status;
        if (status == StatusCodes.Status401Unauthorized)
        {
            context.Response.Headers.WWWAuthenticate = "Bearer";
        }
        context.Response.Headers.CacheControl = "no-store";

        return context.Response.WriteAsJsonAsync(
            Body(status, code),
            options: null,
            contentType: ContentType,
            cancellationToken: cancellationToken);
    }

    private static string TitleFor(string code) => code switch
    {
        SiloAuthFailureCodes.AuthenticationRequired => "Authentication required",
        SiloAuthFailureCodes.InvalidCredential => "Invalid credential",
        SiloAuthFailureCodes.ImpersonationNotAllowed => "Impersonation not allowed",
        SiloAuthFailureCodes.SiloUnavailable => "Silo unavailable",
        SiloAuthFailureCodes.LiveTvNotEnabled => "Live TV not enabled",
        SiloAuthFailureCodes.AdminRequired => "Admin access required",
        SiloAuthFailureCodes.RateLimited => "Too many failed authentication attempts",
        GatewayProblemCodes.SecretUnreadable => "Stored secret unreadable",
        GatewayProblemCodes.UnknownBackend => "Unknown backend",
        GatewayProblemCodes.InvalidRequest => "Invalid request",
        GatewayProblemCodes.ProvisionerNotConfigured => "Provisioner not configured",
        GatewayProblemCodes.ProvisionerUnavailable => "Provisioner unavailable",
        GatewayProblemCodes.CatalogUnavailable => "Channel catalog unavailable",
        GatewayProblemCodes.GuideUnavailable => "Guide unavailable",
        GatewayProblemCodes.BackendUnavailable => "Backend unavailable",
        GatewayProblemCodes.PreconditionFailed => "Precondition failed",
        GatewayProblemCodes.PreconditionRequired => "Precondition required",
        GatewayProblemCodes.NotFound => "Resource not found",
        GatewayProblemCodes.SportsNotReady => "Sports schedule not ready",
        GatewayProblemCodes.GameNotFound => "Game not found",
        GatewayProblemCodes.CsrfRejected => "Cross-site request rejected",
        GatewayProblemCodes.RecordingLimitReached => "Recording limit reached",
        GatewayProblemCodes.RecordingConflict => "Recording time conflict",
        GatewayProblemCodes.RecordingCompleted => "Recording completed",
        GatewayProblemCodes.RecordingInProgress => "Recording in progress",
        GatewayProblemCodes.RecordingNotActive => "Recording not active",
        GatewayProblemCodes.GroupNotFound => "Stream group not found",
        GatewayProblemCodes.GroupNameTaken => "Stream group name already taken",
        GatewayProblemCodes.GroupHasMembers => "Stream group is in use",
        GatewayProblemCodes.Conflict => "Resource conflict",
        GatewayProblemCodes.ReplacesInvalid => "Invalid replacement token",
        GatewayProblemCodes.InvalidProviders => "Invalid providers",
        GatewayProblemCodes.RecordingsConflict => "Recordings conflict",
        _ => "Permission denied",
    };

    private static string DetailFor(string code) => code switch
    {
        SiloAuthFailureCodes.AuthenticationRequired =>
            "Supply a Silo token in the Authorization or X-Silo-Token header.",
        SiloAuthFailureCodes.InvalidCredential =>
            "Silo rejected the presented token.",
        SiloAuthFailureCodes.ImpersonationNotAllowed =>
            "Impersonated sessions cannot use the Live TV gateway.",
        SiloAuthFailureCodes.SiloUnavailable =>
            "The Silo server could not be reached, so the request was not authenticated.",
        SiloAuthFailureCodes.LiveTvNotEnabled =>
            "Live TV is not enabled for this account.",
        SiloAuthFailureCodes.AdminRequired =>
            "This operation requires the server-wide admin role on the admin listener.",
        SiloAuthFailureCodes.RateLimited =>
            "Too many failed authentication responses; retry after the current minute.",
        GatewayProblemCodes.SecretUnreadable =>
            "A stored credential could not be decrypted or authenticated.",
        GatewayProblemCodes.UnknownBackend =>
            "The specified backendId does not match any configured backend.",
        GatewayProblemCodes.InvalidRequest =>
            "One or more request parameters or fields are invalid.",
        GatewayProblemCodes.ProvisionerNotConfigured =>
            "Dispatcharr provisioning is not configured in this gateway build.",
        GatewayProblemCodes.ProvisionerUnavailable =>
            "The Dispatcharr provisioning service failed to complete the request.",
        GatewayProblemCodes.CatalogUnavailable =>
            "No channel catalog snapshot is currently available for this backend.",
        GatewayProblemCodes.GuideUnavailable =>
            "No guide snapshot is currently available for this backend.",
        GatewayProblemCodes.BackendUnavailable =>
            "The configured Dispatcharr backend could not be reached.",
        GatewayProblemCodes.PreconditionFailed =>
            "The resource changed since the supplied ETag; reload and retry.",
        GatewayProblemCodes.PreconditionRequired =>
            "Supply an If-Match header with the current ETag.",
        GatewayProblemCodes.NotFound =>
            "The requested item was not found.",
        GatewayProblemCodes.SportsNotReady =>
            "No sports schedule is published yet; retry shortly while the gateway builds it.",
        GatewayProblemCodes.GameNotFound =>
            "The requested game id or alias is not in the current sports schedule.",
        GatewayProblemCodes.CsrfRejected =>
            "Admin API requests require the X-Grainwave-Admin: 1 header and a matching Origin.",
        GatewayProblemCodes.RecordingLimitReached =>
            "The per-user recording limit has been reached; delete an existing recording first.",
        GatewayProblemCodes.RecordingConflict =>
            "This recording overlaps one of your existing scheduled or active recordings.",
        GatewayProblemCodes.RecordingCompleted =>
            "The recording has finished; request playback again to get its fMP4 stream.",
        GatewayProblemCodes.RecordingInProgress =>
            "The recording is still in progress; request playback again to get its HLS playlist.",
        GatewayProblemCodes.RecordingNotActive =>
            "Only an in-progress recording can be stopped.",
        GatewayProblemCodes.GroupNotFound =>
            "The specified stream group does not exist.",
        GatewayProblemCodes.GroupNameTaken =>
            "Another stream group already uses that name.",
        GatewayProblemCodes.GroupHasMembers =>
            "The stream group cannot be deleted while users or default settings reference it.",
        GatewayProblemCodes.Conflict =>
            "The operation conflicts with an existing resource constraint.",
        GatewayProblemCodes.ReplacesInvalid =>
            "The replacement stream token is not valid for this user, channel, and backend.",
        GatewayProblemCodes.InvalidProviders =>
            "The provider list is invalid or references a provider not configured on the target backend.",
        GatewayProblemCodes.RecordingsConflict =>
            "Scheduled or active recordings conflict with the requested provider list change.",
        _ => "The request was not authorized.",
    };

    private sealed class ProblemResult(int status, string code) : IResult
    {
        public Task ExecuteAsync(HttpContext httpContext) =>
            WriteAsync(httpContext, status, code, httpContext.RequestAborted);
    }
}

public static class GatewayProblemCodes
{
    public const string SecretUnreadable = "secret_unreadable";
    public const string UnknownBackend = "unknown_backend";
    public const string InvalidRequest = "invalid_request";
    public const string ProvisionerNotConfigured = "provisioner_not_configured";
    public const string ProvisionerUnavailable = "provisioner_unavailable";
    public const string CatalogUnavailable = "catalog_unavailable";
    public const string GuideUnavailable = "guide_unavailable";
    public const string BackendUnavailable = "backend_unavailable";
    public const string PreconditionFailed = "precondition_failed";
    public const string PreconditionRequired = "precondition_required";
    public const string NotFound = "not_found";
    public const string SportsNotReady = "sports_not_ready";
    public const string GameNotFound = "game_not_found";
    public const string CsrfRejected = "csrf_rejected";
    public const string RecordingLimitReached = "recording_limit_reached";
    public const string RecordingConflict = "recording_conflict";
    public const string RecordingCompleted = "recording_completed";
    public const string RecordingInProgress = "recording_in_progress";
    public const string RecordingNotActive = "recording_not_active";
    public const string GroupNotFound = "group_not_found";
    public const string GroupNameTaken = "group_name_taken";
    public const string GroupHasMembers = "group_has_members";
    public const string Conflict = "conflict";
    public const string ReplacesInvalid = "replaces_invalid";
    public const string InvalidProviders = "invalid_providers";
    public const string RecordingsConflict = "recordings_conflict";
}

public sealed record GatewayProblemBody(
    string Type,
    string Title,
    int Status,
    string Detail,
    string Code);
