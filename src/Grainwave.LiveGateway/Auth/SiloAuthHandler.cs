// SPDX-License-Identifier: AGPL-3.0-or-later
using System.Security.Claims;
using System.Text.Encodings.Web;
using Microsoft.AspNetCore.Authentication;
using Microsoft.Extensions.Options;

namespace Grainwave.LiveGateway.Auth;

/// <summary>
/// Validates a Silo token online against <c>/api/v2/account/me</c>. Accepted results
/// are cached for 60 seconds, rejections for 10 seconds, and a Silo outage answers
/// 503 instead of falling back to any cached decision.
/// </summary>
public sealed class SiloAuthHandler : AuthenticationHandler<AuthenticationSchemeOptions>
{
    private readonly ISiloAccountApi _api;
    private readonly AuthTokenCache _cache;

    public SiloAuthHandler(
        IOptionsMonitor<AuthenticationSchemeOptions> options,
        ILoggerFactory logger,
        UrlEncoder encoder,
        ISiloAccountApi api,
        AuthTokenCache cache)
        : base(options, logger, encoder)
    {
        _api = api;
        _cache = cache;
    }

    protected override async Task<AuthenticateResult> HandleAuthenticateAsync()
    {
        var token = ReadToken();
        if (token is null)
        {
            return AuthenticateResult.NoResult();
        }

        var tokenHash = AuthTokenCache.Hash(token);

        if (_cache.TryGetSuccess(tokenHash, out var cached) && cached is not null)
        {
            return Success(cached);
        }

        if (_cache.TryGetFailure(tokenHash, out var cachedFailure)
            && cachedFailure is not null)
        {
            return Fail(cachedFailure, CachedFailureReason(cachedFailure));
        }

        var result = await _api.GetAccountAsync(token, Context.RequestAborted);

        switch (result.Status)
        {
            case SiloAccountStatus.Valid when result.Account is not null:
                if (result.Account.Impersonation is not null)
                {
                    // An impersonated session is a full 403, and remembering it for the
                    // negative TTL keeps a client from retrying it in a tight loop. The
                    // denial code is cached with it so the replay stays a 403.
                    _cache.StoreFailure(tokenHash, SiloAuthFailureCodes.ImpersonationNotAllowed);
                    return Fail(
                        SiloAuthFailureCodes.ImpersonationNotAllowed,
                        "Impersonated sessions cannot use the Live TV gateway.");
                }

                _cache.StoreSuccess(tokenHash, result.Account);
                Logger.LogDebug(
                    "Silo token accepted for account {SiloUserId}",
                    result.Account.Id);
                return Success(result.Account);

            case SiloAccountStatus.Unauthorized:
                _cache.StoreFailure(tokenHash, SiloAuthFailureCodes.InvalidCredential);
                return Fail(SiloAuthFailureCodes.InvalidCredential, "Silo rejected the presented token.");

            default:
                // Never cached: a Silo 5xx or timeout is an outage, not a decision.
                Logger.LogWarning("Silo token validation failed: Silo is unavailable");
                return Fail(
                    SiloAuthFailureCodes.SiloUnavailable,
                    "Silo is unavailable, so the request could not be authenticated.");
        }
    }

    protected override Task HandleChallengeAsync(AuthenticationProperties properties)
    {
        var code = SiloAuthFailure.Get(Context) ?? SiloAuthFailureCodes.AuthenticationRequired;
        var status = code switch
        {
            SiloAuthFailureCodes.SiloUnavailable => StatusCodes.Status503ServiceUnavailable,
            SiloAuthFailureCodes.ImpersonationNotAllowed => StatusCodes.Status403Forbidden,
            SiloAuthFailureCodes.LiveTvNotEnabled => StatusCodes.Status403Forbidden,
            _ => StatusCodes.Status401Unauthorized,
        };

        return GatewayProblem.WriteAsync(Context, status, code, Context.RequestAborted);
    }

    protected override Task HandleForbiddenAsync(AuthenticationProperties properties)
    {
        var code = SiloAuthFailure.Get(Context) ?? SiloAuthFailureCodes.PermissionDenied;
        var status = code switch
        {
            SiloAuthFailureCodes.BackendUnavailable => StatusCodes.Status503ServiceUnavailable,
            _ => StatusCodes.Status403Forbidden,
        };

        return GatewayProblem.WriteAsync(
            Context,
            status,
            code,
            Context.RequestAborted);
    }

    /// <summary>
    /// Reads the bearer token from the Authorization header or the X-Silo-Token
    /// header. A token in the query string is never considered.
    /// </summary>
    private string? ReadToken()
    {
        var authorization = Request.Headers[SiloAuthDefaults.AuthorizationHeader].ToString();
        if (authorization.StartsWith(SiloAuthDefaults.BearerPrefix, StringComparison.OrdinalIgnoreCase))
        {
            var token = authorization[SiloAuthDefaults.BearerPrefix.Length..].Trim();
            if (token.Length > 0)
            {
                return token;
            }
        }

        var custom = Request.Headers[SiloAuthDefaults.TokenHeader].ToString().Trim();
        return custom.Length > 0 ? custom : null;
    }

    private AuthenticateResult Success(SiloAccount account)
    {
        var claims = new List<Claim>
        {
            new(SiloClaims.UserId, account.Id),
            new(SiloClaims.Username, account.Username),
            new(SiloClaims.Role, account.Role),
        };

        if (account.Impersonation is not null)
        {
            claims.Add(new Claim(SiloClaims.Impersonation, "active"));
        }

        var identity = new ClaimsIdentity(
            claims,
            SiloAuthDefaults.Scheme,
            SiloClaims.Username,
            SiloClaims.Role);

        return AuthenticateResult.Success(
            new AuthenticationTicket(new ClaimsPrincipal(identity), SiloAuthDefaults.Scheme));
    }

    private AuthenticateResult Fail(string code, string reason)
    {
        SiloAuthFailure.Set(Context, code);

        // Logs name the failure code only; the token and the headers never appear.
        Logger.LogInformation("Silo authentication failure: {FailureCode}", code);
        return AuthenticateResult.Fail(reason);
    }

    private static string CachedFailureReason(string code) => code switch
    {
        SiloAuthFailureCodes.ImpersonationNotAllowed =>
            "Impersonated sessions cannot use the Live TV gateway.",
        _ => "The Silo token was rejected.",
    };
}
