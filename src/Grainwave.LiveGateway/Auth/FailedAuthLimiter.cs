// SPDX-License-Identifier: AGPL-3.0-or-later
using System.Collections.Concurrent;
using System.Globalization;
using Microsoft.AspNetCore.Http;

namespace Grainwave.LiveGateway.Auth;

/// <summary>
/// Meters failed authentication responses per client address in fixed one-minute
/// windows. An attempt reserves budget before the request runs and releases it again
/// when the response is not 401/403, so the reservation is the admission decision: a
/// simultaneous burst can never pass a check that a later record was meant to enforce.
/// </summary>
public sealed class FailedAuthLimiter(TimeProvider clock)
{
    private const int PruneThreshold = 4096;

    private readonly ConcurrentDictionary<string, Window> _windows =
        new(StringComparer.Ordinal);

    private long _lastPrunedWindowId = long.MinValue;

    /// <summary>
    /// Reserves one attempt for <paramref name="clientKey"/>. Returns false when the
    /// client has already spent its failed-attempt budget in the current window;
    /// <paramref name="reservation"/> is always populated so the caller can answer 429
    /// with the time left in that window.
    /// </summary>
    public bool TryBegin(string clientKey, out FailedAuthReservation reservation)
    {
        reservation = default;

        while (true)
        {
            var now = clock.GetUtcNow();
            var windowId = WindowId(now);
            var window = _windows.GetOrAdd(clientKey, _ => new Window(windowId));

            lock (window)
            {
                // A prune sweep may have dropped this instance between the lookup and the
                // lock. Re-register instead of counting into a detached window.
                if (!_windows.TryGetValue(clientKey, out var registered)
                    || !ReferenceEquals(registered, window))
                {
                    _windows.TryAdd(clientKey, window);
                    continue;
                }

                if (window.Id < windowId)
                {
                    window.Id = windowId;
                    window.Count = 0;
                }
                else if (window.Id > windowId)
                {
                    // This reading is stale: another attempt already opened a newer window
                    // while this one was in flight. Never move the window backward, because
                    // that would clear the newer minute's spent budget. Count against the
                    // window that is actually open and refresh only the Retry-After clock.
                    windowId = window.Id;
                    now = clock.GetUtcNow();
                }

                reservation = new FailedAuthReservation(
                    clientKey,
                    windowId,
                    SecondsLeftInWindow(now));

                if (window.Count >= SiloAuthDefaults.MaxFailedAuthPerMinute)
                {
                    return false;
                }

                window.Count++;
            }

            PruneStale(windowId);
            return true;
        }
    }

    /// <summary>
    /// Returns the budget held by a reservation whose response was not an authentication
    /// failure. A window that has already rolled over is left alone.
    /// </summary>
    public void Release(in FailedAuthReservation reservation)
    {
        if (!_windows.TryGetValue(reservation.ClientKey, out var window))
        {
            return;
        }

        lock (window)
        {
            if (window.Id == reservation.WindowId && window.Count > 0)
            {
                window.Count--;
            }
        }
    }

    private static long WindowId(DateTimeOffset now) => now.ToUnixTimeSeconds() / 60;

    private static int SecondsLeftInWindow(DateTimeOffset now)
    {
        var secondsLeft = 60 - (int)(now.ToUnixTimeSeconds() % 60);
        return secondsLeft is > 0 and <= 60 ? secondsLeft : 60;
    }

    // Runs at most once per window so a request flood cannot turn every call into a
    // full sweep. A window is dropped only when the lock still shows it belongs to an
    // earlier minute, and TryBegin re-registers an instance a sweep removed mid-flight.
    private void PruneStale(long currentWindowId)
    {
        if (_windows.Count <= PruneThreshold
            || Interlocked.Read(ref _lastPrunedWindowId) >= currentWindowId)
        {
            return;
        }

        foreach (var (key, window) in _windows)
        {
            lock (window)
            {
                if (window.Id < currentWindowId
                    && _windows.TryGetValue(key, out var registered)
                    && ReferenceEquals(registered, window))
                {
                    _windows.TryRemove(key, out _);
                }
            }
        }

        Interlocked.Exchange(ref _lastPrunedWindowId, currentWindowId);
    }

    private sealed class Window(long id)
    {
        public long Id { get; set; } = id;

        public int Count { get; set; }
    }
}

/// <summary>One attempt's claim on a client's failed-authentication budget.</summary>
public readonly record struct FailedAuthReservation(
    string ClientKey,
    long WindowId,
    int RetryAfterSeconds);

/// <summary>
/// Rejects a client address that has spent its failed-authentication budget, and holds
/// a reservation for every other request until its response is known.
/// </summary>
public sealed class FailedAuthRateLimitMiddleware(
    RequestDelegate next,
    FailedAuthLimiter limiter)
{
    public async Task InvokeAsync(HttpContext context)
    {
        // Health and info are unauthenticated probes that can never produce a failed-auth
        // response, so metering them only lets an attacker's spent budget (or, behind a
        // proxy, another client's budget) take the gateway's own health check offline.
        if (IsUnauthenticatedProbe(context.Request.Path))
        {
            await next(context);
            return;
        }

        var clientKey = context.Connection.RemoteIpAddress?.ToString() ?? "unknown";

        if (!limiter.TryBegin(clientKey, out var reservation))
        {
            context.Response.Headers.RetryAfter =
                reservation.RetryAfterSeconds.ToString(CultureInfo.InvariantCulture);
            await GatewayProblem.WriteAsync(
                context,
                StatusCodes.Status429TooManyRequests,
                SiloAuthFailureCodes.RateLimited,
                context.RequestAborted);
            return;
        }

        try
        {
            await next(context);
        }
        finally
        {
            if (context.Response.StatusCode is not (StatusCodes.Status401Unauthorized
                or StatusCodes.Status403Forbidden))
            {
                limiter.Release(reservation);
            }
        }
    }

    // Paths are compared without the public path base, which the listener middleware
    // strips before this one runs; route matching is case-insensitive.
    private static bool IsUnauthenticatedProbe(PathString path) =>
        path.Equals(new PathString("/healthz"), StringComparison.OrdinalIgnoreCase)
        || path.Equals(new PathString("/api/v1/info"), StringComparison.OrdinalIgnoreCase);
}
