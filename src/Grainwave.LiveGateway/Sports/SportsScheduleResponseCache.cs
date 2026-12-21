// SPDX-License-Identifier: AGPL-3.0-or-later

namespace Grainwave.LiveGateway.Sports;

/// <summary>
/// A fully built, pre-serialized sports payload kept for a short window so a screen that
/// re-opens within <see cref="SportsScheduleResponseCache.Ttl"/> costs one dictionary lookup.
/// </summary>
/// <param name="Token">The payload's weak ETag token.</param>
/// <param name="Utf8Bytes">The serialized UTF-8 JSON.</param>
/// <param name="GzipBytes">The gzip-compressed UTF-8 JSON.</param>
public sealed record CachedSportsPayload(string Token, byte[] Utf8Bytes, byte[] GzipBytes);

/// <summary>
/// Bounded, short-lived cache for the per-backend sports schedule response.
/// </summary>
/// <remarks>
/// The schedule is identical for every user on one backend and one followed-team set, so the
/// key includes the backend, the caller's visible-channel hash, the follow hash and the query
/// parameters. Nothing is cached for longer than <see cref="Ttl"/>, which keeps scores and
/// availability at most half a minute behind the live refresh.
/// </remarks>
public sealed class SportsScheduleResponseCache
{
    /// <summary>How long a cached schedule stays valid.</summary>
    public static readonly TimeSpan Ttl = TimeSpan.FromSeconds(30);

    /// <summary>How many distinct schedule responses are kept at most.</summary>
    public const int MaxEntries = 256;

    private readonly object _gate = new();
    private readonly Dictionary<string, (CachedSportsPayload Payload, DateTimeOffset ExpiresAt)> _entries =
        new(StringComparer.Ordinal);
    private readonly TimeProvider _clock;

    /// <summary>
    /// Initializes a new instance of the <see cref="SportsScheduleResponseCache"/> class.
    /// </summary>
    /// <param name="clock">The clock, so tests can advance past the TTL.</param>
    public SportsScheduleResponseCache(TimeProvider clock)
    {
        ArgumentNullException.ThrowIfNull(clock);
        _clock = clock;
    }

    /// <summary>Gets the number of entries currently held, expired ones included.</summary>
    public int Count
    {
        get
        {
            lock (_gate)
            {
                return _entries.Count;
            }
        }
    }

    /// <summary>
    /// Looks up a cached payload.
    /// </summary>
    /// <param name="key">The cache key.</param>
    /// <param name="payload">The cached payload, when the entry is still valid.</param>
    /// <returns><see langword="true"/> when a fresh entry was found.</returns>
    public bool TryGet(string key, out CachedSportsPayload payload)
    {
        ArgumentException.ThrowIfNullOrEmpty(key);

        lock (_gate)
        {
            if (_entries.TryGetValue(key, out var entry) && entry.ExpiresAt > _clock.GetUtcNow())
            {
                payload = entry.Payload;
                return true;
            }
        }

        payload = null!;
        return false;
    }

    /// <summary>
    /// Stores a payload for <see cref="Ttl"/>.
    /// </summary>
    /// <param name="key">The cache key.</param>
    /// <param name="payload">The payload to cache.</param>
    public void Set(string key, CachedSportsPayload payload)
    {
        ArgumentException.ThrowIfNullOrEmpty(key);
        ArgumentNullException.ThrowIfNull(payload);

        var now = _clock.GetUtcNow();
        lock (_gate)
        {
            if (_entries.Count >= MaxEntries)
            {
                PruneLocked(now);
            }

            _entries[key] = (payload, now + Ttl);
        }
    }

    /// <summary>
    /// Removes all cached schedule responses.
    /// </summary>
    public void Clear()
    {
        lock (_gate)
        {
            _entries.Clear();
        }
    }

    private void PruneLocked(DateTimeOffset now)
    {
        var expired = new List<string>();
        foreach (var (key, entry) in _entries)
        {
            if (entry.ExpiresAt <= now)
            {
                expired.Add(key);
            }
        }

        foreach (var key in expired)
        {
            _entries.Remove(key);
        }

        // Still full of live entries: drop the ones closest to expiring.
        while (_entries.Count >= MaxEntries)
        {
            var oldestKey = _entries.MinBy(static entry => entry.Value.ExpiresAt).Key;
            _entries.Remove(oldestKey);
        }
    }
}
