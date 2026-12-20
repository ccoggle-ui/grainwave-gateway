// SPDX-License-Identifier: AGPL-3.0-or-later
using Grainwave.LiveGateway.Configuration;
using Grainwave.LiveGateway.Provisioning;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Options;

namespace Grainwave.LiveGateway.Auth;

/// <summary>
/// The two gateway policies. <c>LiveTvUser</c> requires an enabled allowlist row;
/// <c>SiloAdmin</c> requires the server-wide admin role, no impersonation, and a
/// request that arrived on an admin listener. The listener port is read from the
/// connection, never from the Host header.
/// </summary>
public static class GatewayPolicies
{
    public const string LiveTvUser = "LiveTvUser";
    public const string SiloAdmin = "SiloAdmin";

    public static void Add(AuthorizationOptions options)
    {
        options.AddPolicy(
            LiveTvUser,
            policy => policy
                .RequireAuthenticatedUser()
                .AddRequirements(new LiveTvUserRequirement()));

        options.AddPolicy(
            SiloAdmin,
            policy => policy
                .RequireAuthenticatedUser()
                .AddRequirements(new SiloAdminRequirement()));
    }
}

public sealed class LiveTvUserRequirement : IAuthorizationRequirement;

public sealed class SiloAdminRequirement : IAuthorizationRequirement;

/// <summary>
/// Allows only an account with an enabled row in the store. The row is published on
/// the request so <c>/me</c> answers from the same lookup the policy made.
/// </summary>
public sealed class LiveTvUserAuthorizationHandler(
    IUserStore store,
    IAutoEnableService autoEnable)
    : AuthorizationHandler<LiveTvUserRequirement>
{
    protected override async Task HandleRequirementAsync(
        AuthorizationHandlerContext context,
        LiveTvUserRequirement requirement)
    {
        var httpContext = context.Resource as HttpContext;
        var siloUserId = context.User.FindFirst(SiloClaims.UserId)?.Value;

        if (string.IsNullOrEmpty(siloUserId))
        {
            return;
        }

        var cancellationToken = httpContext?.RequestAborted ?? CancellationToken.None;
        var user = await store.FindAsync(siloUserId, cancellationToken);

        if (user is null)
        {
            var username = context.User.FindFirst(SiloClaims.Username)?.Value;
            var autoEnableResult = await autoEnable.TryAutoEnableAsync(
                siloUserId,
                username,
                cancellationToken);

            switch (autoEnableResult.Status)
            {
                case AutoEnableStatus.Enabled when autoEnableResult.User is not null:
                    user = autoEnableResult.User;
                    break;

                case AutoEnableStatus.BackendUnavailable:
                    if (httpContext is not null)
                    {
                        SiloAuthFailure.Set(httpContext, SiloAuthFailureCodes.BackendUnavailable);
                    }

                    return;

                default:
                    if (httpContext is not null)
                    {
                        SiloAuthFailure.Set(httpContext, SiloAuthFailureCodes.LiveTvNotEnabled);
                    }

                    return;
            }
        }
        else if (!user.Enabled)
        {
            if (httpContext is not null)
            {
                SiloAuthFailure.Set(httpContext, SiloAuthFailureCodes.LiveTvNotEnabled);
            }

            return;
        }

        httpContext?.Items[SiloAuthDefaults.LiveTvUserItemKey] = user;
        context.Succeed(requirement);
    }
}

/// <summary>
/// Allows the admin role only without impersonation and only on an admin listener.
/// A request that arrived on the public listener is refused regardless of Host.
/// </summary>
public sealed class SiloAdminAuthorizationHandler(IOptions<GatewayOptions> options)
    : AuthorizationHandler<SiloAdminRequirement>
{
    protected override Task HandleRequirementAsync(
        AuthorizationHandlerContext context,
        SiloAdminRequirement requirement)
    {
        var httpContext = context.Resource as HttpContext;
        if (httpContext is null)
        {
            // Without the request there is no listener identity to trust.
            return Task.CompletedTask;
        }

        if (context.User.Identity?.IsAuthenticated != true)
        {
            return Task.CompletedTask;
        }

        var role = context.User.FindFirst(SiloClaims.Role)?.Value;
        if (!string.Equals(role, SiloClaims.RoleAdmin, StringComparison.Ordinal))
        {
            SiloAuthFailure.Set(httpContext, SiloAuthFailureCodes.AdminRequired);
            return Task.CompletedTask;
        }

        if (context.User.HasClaim(claim => claim.Type == SiloClaims.Impersonation))
        {
            SiloAuthFailure.Set(httpContext, SiloAuthFailureCodes.ImpersonationNotAllowed);
            return Task.CompletedTask;
        }

        if (!options.Value.IsAdminPort(httpContext.Connection.LocalPort))
        {
            SiloAuthFailure.Set(httpContext, SiloAuthFailureCodes.AdminRequired);
            return Task.CompletedTask;
        }

        context.Succeed(requirement);
        return Task.CompletedTask;
    }
}
