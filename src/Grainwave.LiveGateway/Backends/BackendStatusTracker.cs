// SPDX-License-Identifier: AGPL-3.0-or-later
using System.Collections.Concurrent;

namespace Grainwave.LiveGateway.Backends;

/// <summary>
/// Runtime health snapshot for one configured Dispatcharr backend, consumed by
/// <c>GET /admin/api/backends</c> and updated by tasks 15 (catalog) and 16 (guide).
/// </summary>
public sealed record BackendHealthStatus(
    string Id,
    string Name,
    int ChannelProfileId,
    double? CatalogAgeSeconds,
    double? GuideAgeSeconds,
    bool CatalogStale,
    bool GuideStale,
    int GuideParseErrors);

public interface IBackendStatusTracker
{
    void RecordCatalogSuccess(string backendId, DateTimeOffset refreshedAtUtc);

    void RecordCatalogFailure(string backendId);

    void RecordGuideSuccess(string backendId, DateTimeOffset refreshedAtUtc, int parseErrors);

    void RecordGuideFailure(string backendId, int parseErrors = 0);

    BackendHealthStatus GetStatus(string backendId, string name, int channelProfileId);
}

public sealed class BackendStatusTracker(TimeProvider clock) : IBackendStatusTracker
{
    private readonly ConcurrentDictionary<string, BackendCounters> _backends =
        new(StringComparer.Ordinal);

    public void RecordCatalogSuccess(string backendId, DateTimeOffset refreshedAtUtc)
    {
        var entry = _backends.GetOrAdd(backendId, _ => new BackendCounters());
        lock (entry)
        {
            entry.CatalogLastUpdatedUtc = refreshedAtUtc;
            entry.CatalogStale = false;
        }
    }

    public void RecordCatalogFailure(string backendId)
    {
        var entry = _backends.GetOrAdd(backendId, _ => new BackendCounters());
        lock (entry)
        {
            entry.CatalogStale = true;
        }
    }

    public void RecordGuideSuccess(string backendId, DateTimeOffset refreshedAtUtc, int parseErrors)
    {
        var entry = _backends.GetOrAdd(backendId, _ => new BackendCounters());
        lock (entry)
        {
            entry.GuideLastUpdatedUtc = refreshedAtUtc;
            entry.GuideStale = false;
            entry.GuideParseErrors = Math.Max(0, parseErrors);
        }
    }

    public void RecordGuideFailure(string backendId, int parseErrors = 0)
    {
        var entry = _backends.GetOrAdd(backendId, _ => new BackendCounters());
        lock (entry)
        {
            entry.GuideStale = true;
            if (parseErrors > 0)
            {
                entry.GuideParseErrors = parseErrors;
            }
        }
    }

    public BackendHealthStatus GetStatus(string backendId, string name, int channelProfileId)
    {
        if (!_backends.TryGetValue(backendId, out var entry))
        {
            return new BackendHealthStatus(
                backendId,
                name,
                channelProfileId,
                CatalogAgeSeconds: null,
                GuideAgeSeconds: null,
                CatalogStale: false,
                GuideStale: false,
                GuideParseErrors: 0);
        }

        var now = clock.GetUtcNow();
        lock (entry)
        {
            return new BackendHealthStatus(
                backendId,
                name,
                channelProfileId,
                AgeSeconds(now, entry.CatalogLastUpdatedUtc),
                AgeSeconds(now, entry.GuideLastUpdatedUtc),
                entry.CatalogStale,
                entry.GuideStale,
                entry.GuideParseErrors);
        }
    }

    private static double? AgeSeconds(DateTimeOffset now, DateTimeOffset? updatedAt)
    {
        if (updatedAt is null)
        {
            return null;
        }

        var seconds = (now - updatedAt.Value).TotalSeconds;
        return Math.Max(0, Math.Round(seconds, 3));
    }

    private sealed class BackendCounters
    {
        public DateTimeOffset? CatalogLastUpdatedUtc { get; set; }

        public DateTimeOffset? GuideLastUpdatedUtc { get; set; }

        public bool CatalogStale { get; set; }

        public bool GuideStale { get; set; }

        public int GuideParseErrors { get; set; }
    }
}
