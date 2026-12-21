// SPDX-License-Identifier: AGPL-3.0-or-later
using Grainwave.LiveGateway.Auth;
using Grainwave.LiveGateway.Storage;
using Microsoft.Extensions.Primitives;
using Microsoft.Net.Http.Headers;

namespace Grainwave.LiveGateway.Endpoints;

/// <summary>
/// Shared optimistic-concurrency helper for admin write endpoints. Reuses
/// <see cref="UserSyncEndpoints.ParseIfMatch"/> so strong-comparison parsing lives in one place.
/// </summary>
public static class AdminConcurrency
{
    /// <summary>
    /// Requires an <c>If-Match</c> header on an admin write request. Returns <see langword="null"/>
    /// with the parsed <paramref name="condition"/> when present, or a 428 Precondition Required
    /// problem result when the header is missing or blank. Callers compare
    /// <paramref name="condition"/> against the stored ETag and return 412 on mismatch.
    /// </summary>
    public static IResult? RequireIfMatch(HttpContext httpContext, out IfMatchCondition condition)
    {
        ArgumentNullException.ThrowIfNull(httpContext);

        var headerValues = httpContext.Request.Headers[HeaderNames.IfMatch];
        if (!HasNonWhitespaceValue(headerValues))
        {
            condition = IfMatchCondition.None;
            return GatewayProblem.Result(
                StatusCodes.Status428PreconditionRequired,
                GatewayProblemCodes.PreconditionRequired);
        }

        condition = UserSyncEndpoints.ParseIfMatch(headerValues);
        return null;
    }

    private static bool HasNonWhitespaceValue(StringValues headerValues)
    {
        foreach (var value in headerValues)
        {
            if (!string.IsNullOrWhiteSpace(value))
            {
                return true;
            }
        }

        return false;
    }
}
