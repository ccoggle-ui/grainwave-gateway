// SPDX-License-Identifier: AGPL-3.0-or-later

using System.Collections.Concurrent;
using System.Collections.Frozen;
using System.Text.Json;
using System.Text.Json.Serialization;
using Grainwave.LiveGateway.Storage;
using Grainwave.Sports;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace Grainwave.LiveGateway.Sports;

/// <summary>
/// One persisted override entry inside a backend's sports channel overrides document.
/// </summary>
public sealed record SportsChannelOverrideEntry(
    string ChannelId,
    string ChannelName,
    string Kind,
    string? League = null,
    string? TeamId = null,
    string? NetworkKey = null,
    string? Label = null)
{
    public SportsChannelOverride ToClassifierOverride() => Kind switch
    {
        SportsChannelOverrideKinds.Team => SportsChannelOverride.ForTeam(League!, TeamId!, Label),
        SportsChannelOverrideKinds.Network => SportsChannelOverride.ForNetwork(NetworkKey!, Label),
        SportsChannelOverrideKinds.Excluded => SportsChannelOverride.NotSports(),
        _ => throw new InvalidOperationException($"Unsupported override kind '{Kind}'."),
    };
}

/// <summary>Canonical wire/storage strings for <see cref="SportsChannelOverrideEntry.Kind"/>.</summary>
public static class SportsChannelOverrideKinds
{
    public const string Team = "team";
    public const string Network = "network";
    public const string Excluded = "excluded";
}

/// <summary>
/// Full per-backend overrides document with its monotonic revision.
/// </summary>
public sealed record SportsChannelOverrideDocument(
    long Revision,
    IReadOnlyList<SportsChannelOverrideEntry> Overrides)
{
    public static SportsChannelOverrideDocument Empty { get; } = new(0L, []);
}

/// <summary>
/// In-memory classifier-ready view of a backend's sports channel overrides.
/// Supports tuple deconstruction as <c>(revision, overrides)</c>.
/// </summary>
public sealed record SportsChannelOverrideSnapshot(
    long Revision,
    IReadOnlyDictionary<string, SportsChannelOverride> Overrides)
{
    public static SportsChannelOverrideSnapshot Empty { get; } =
        new(0L, FrozenDictionary<string, SportsChannelOverride>.Empty);
}

/// <summary>
/// Result of replacing a backend's sports channel overrides document.
/// </summary>
public sealed record SportsChannelOverrideWriteResult(
    bool PreconditionFailed,
    SportsChannelOverrideDocument Document);

/// <summary>
/// Read-only in-memory access to per-backend sports channel overrides for the classifier
/// and link-source layer.
/// </summary>
public interface ISportsChannelOverrideStore
{
    /// <summary>
    /// Gets the current revision and classifier override map for <paramref name="backendId"/>
    /// from memory. Returns revision 0 and an empty map when no document has been stored.
    /// </summary>
    SportsChannelOverrideSnapshot GetSnapshot(string backendId);
}

/// <summary>
/// SQLite-backed store with an in-memory snapshot cache per backend for sports channel overrides.
/// </summary>
public sealed class SportsChannelOverrideStore : ISportsChannelOverrideStore
{
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        PropertyNameCaseInsensitive = true,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
    };

    private readonly ISportsChannelOverridePersistence _persistence;
    private readonly ILogger<SportsChannelOverrideStore> _logger;
    private readonly ConcurrentDictionary<string, CachedBackendDocument> _cache = new(StringComparer.Ordinal);
    private readonly SemaphoreSlim _loadLock = new(1, 1);
    private volatile bool _loaded;

    public SportsChannelOverrideStore(
        ISportsChannelOverridePersistence persistence,
        ILogger<SportsChannelOverrideStore> logger)
    {
        ArgumentNullException.ThrowIfNull(persistence);
        ArgumentNullException.ThrowIfNull(logger);
        _persistence = persistence;
        _logger = logger;
    }

    /// <inheritdoc />
    public SportsChannelOverrideSnapshot GetSnapshot(string backendId)
    {
        if (string.IsNullOrWhiteSpace(backendId))
        {
            return SportsChannelOverrideSnapshot.Empty;
        }

        return _cache.TryGetValue(backendId, out var cached)
            ? cached.Snapshot
            : SportsChannelOverrideSnapshot.Empty;
    }

    /// <summary>
    /// Ensures stored override documents have been loaded from SQLite into memory at least once.
    /// </summary>
    public async Task EnsureLoadedAsync(CancellationToken cancellationToken = default)
    {
        if (_loaded)
        {
            return;
        }

        await _loadLock.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            if (_loaded)
            {
                return;
            }

            await LoadAllLockedAsync(cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            _loadLock.Release();
        }
    }

    /// <summary>
    /// Loads all stored override documents from SQLite into memory.
    /// </summary>
    public async Task LoadAllAsync(CancellationToken cancellationToken = default)
    {
        await _loadLock.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            await LoadAllLockedAsync(cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            _loadLock.Release();
        }
    }

    private async Task LoadAllLockedAsync(CancellationToken cancellationToken)
    {
        var rows = await _persistence
            .ListSportsChannelOverrideDocumentsAsync(cancellationToken)
            .ConfigureAwait(false);

        foreach (var row in rows)
        {
            var entries = DeserializeEntries(row.BackendId, row.DocumentJson);
            CacheDocument(row.BackendId, BuildCached(row.Revision, entries));
        }

        _loaded = true;
    }

    /// <summary>
    /// Returns the full override document (including channel names and labels) for <paramref name="backendId"/>.
    /// </summary>
    public async Task<SportsChannelOverrideDocument> GetDocumentAsync(
        string backendId,
        CancellationToken cancellationToken = default)
        => (await GetDocumentAndSnapshotAsync(backendId, cancellationToken).ConfigureAwait(false)).Document;

    /// <summary>
    /// Returns the full override document and matching classifier snapshot from a single
    /// consistent cache entry for <paramref name="backendId"/>.
    /// </summary>
    public async Task<(SportsChannelOverrideDocument Document, SportsChannelOverrideSnapshot Snapshot)> GetDocumentAndSnapshotAsync(
        string backendId,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(backendId);

        if (_cache.TryGetValue(backendId, out var cached))
        {
            return (cached.Document, cached.Snapshot);
        }

        if (_loaded)
        {
            return (SportsChannelOverrideDocument.Empty, SportsChannelOverrideSnapshot.Empty);
        }

        var stored = await _persistence
            .GetSportsChannelOverrideDocumentAsync(backendId, cancellationToken)
            .ConfigureAwait(false);

        if (stored is null)
        {
            if (_cache.TryGetValue(backendId, out var raced))
            {
                return (raced.Document, raced.Snapshot);
            }

            return (SportsChannelOverrideDocument.Empty, SportsChannelOverrideSnapshot.Empty);
        }

        var entries = DeserializeEntries(backendId, stored.DocumentJson);
        var winner = CacheDocument(backendId, BuildCached(stored.Revision, entries));
        return (winner.Document, winner.Snapshot);
    }

    /// <summary>
    /// Atomically replaces the override document for <paramref name="backendId"/> in SQLite,
    /// records an audit entry, and updates the in-memory cache on success.
    /// </summary>
    public async Task<SportsChannelOverrideWriteResult> ReplaceDocumentAsync(
        string backendId,
        IReadOnlyList<SportsChannelOverrideEntry> entries,
        IfMatchCondition ifMatch,
        string actor,
        string? reportedActor = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(backendId);
        ArgumentNullException.ThrowIfNull(entries);
        ArgumentNullException.ThrowIfNull(ifMatch);

        var sorted = entries
            .OrderBy(static e => e.ChannelId, StringComparer.Ordinal)
            .ToList();

        var json = JsonSerializer.Serialize(sorted, JsonOptions);
        var teamCount = 0;
        var networkCount = 0;
        var excludedCount = 0;
        foreach (var entry in sorted)
        {
            switch (entry.Kind)
            {
                case SportsChannelOverrideKinds.Team:
                    teamCount++;
                    break;
                case SportsChannelOverrideKinds.Network:
                    networkCount++;
                    break;
                case SportsChannelOverrideKinds.Excluded:
                    excludedCount++;
                    break;
            }
        }

        // Placeholder revision in summary is populated once we know the committed revision;
        // keep it concise and deterministic from the entries being saved.
        var auditSummary =
            $"{backendId}: {sorted.Count} overrides ({teamCount} team, {networkCount} network, {excludedCount} excluded)";

        var result = await _persistence.ReplaceSportsChannelOverridesAsync(
            new ReplaceSportsChannelOverridesCommand(
                backendId,
                json,
                ifMatch,
                actor,
                auditSummary,
                reportedActor),
            cancellationToken).ConfigureAwait(false);

        if (result.PreconditionFailed)
        {
            var currentEntries = DeserializeEntries(backendId, result.DocumentJson);
            var currentCached = BuildCached(result.Revision, currentEntries);
            CacheDocument(backendId, currentCached);
            return new SportsChannelOverrideWriteResult(PreconditionFailed: true, currentCached.Document);
        }

        var updated = BuildCached(result.Revision, sorted);
        CacheDocument(backendId, updated);
        return new SportsChannelOverrideWriteResult(PreconditionFailed: false, updated.Document);
    }

    private CachedBackendDocument CacheDocument(string backendId, CachedBackendDocument candidate) =>
        _cache.AddOrUpdate(
            backendId,
            candidate,
            (_, existing) => candidate.Document.Revision >= existing.Document.Revision ? candidate : existing);

    private IReadOnlyList<SportsChannelOverrideEntry> DeserializeEntries(string backendId, string json)
    {
        if (string.IsNullOrWhiteSpace(json))
        {
            return [];
        }

        try
        {
            return JsonSerializer.Deserialize<List<SportsChannelOverrideEntry>>(json, JsonOptions) ?? [];
        }
        catch (JsonException ex)
        {
            _logger.LogWarning(
                ex,
                "Could not parse stored sports channel overrides JSON for backend {BackendId}; treating as empty",
                backendId);
            return [];
        }
    }

    private static CachedBackendDocument BuildCached(
        long revision,
        IReadOnlyList<SportsChannelOverrideEntry> entries)
    {
        var sorted = entries
            .OrderBy(static e => e.ChannelId, StringComparer.Ordinal)
            .ToArray();

        var map = new Dictionary<string, SportsChannelOverride>(sorted.Length, StringComparer.Ordinal);
        foreach (var entry in sorted)
        {
            map[entry.ChannelId] = entry.ToClassifierOverride();
        }

        var document = new SportsChannelOverrideDocument(revision, sorted);
        var snapshot = new SportsChannelOverrideSnapshot(revision, map.ToFrozenDictionary(StringComparer.Ordinal));
        return new CachedBackendDocument(document, snapshot);
    }

    private sealed record CachedBackendDocument(
        SportsChannelOverrideDocument Document,
        SportsChannelOverrideSnapshot Snapshot);
}

/// <summary>
/// Loads persisted sports channel overrides into memory once at host startup.
/// </summary>
public sealed class SportsChannelOverrideLoaderHostedService(
    SportsChannelOverrideStore store,
    ILogger<SportsChannelOverrideLoaderHostedService> logger) : IHostedService
{
    public async Task StartAsync(CancellationToken cancellationToken)
    {
        try
        {
            await store.EnsureLoadedAsync(cancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "Could not load sports channel overrides at startup; starting empty");
        }
    }

    public Task StopAsync(CancellationToken cancellationToken) => Task.CompletedTask;
}
