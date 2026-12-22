// SPDX-License-Identifier: AGPL-3.0-or-later
using System.Collections.Concurrent;
using System.Data;
using System.Security.Cryptography;
using System.Text.Json;
using Dapper;
using Grainwave.LiveGateway.Catalog;
using Microsoft.Data.Sqlite;

namespace Grainwave.LiveGateway.Storage;

public sealed partial class SqliteStore
{
    private static readonly JsonSerializerOptions ChannelGroupLayoutJsonOptions = new(JsonSerializerDefaults.Web)
    {
        WriteIndented = false,
    };

    private static readonly string EmptyChannelGroupLayoutJson =
        JsonSerializer.Serialize(ChannelGroupLayoutDocument.Empty, ChannelGroupLayoutJsonOptions);

    private readonly ConcurrentDictionary<string, StoredChannelGroupLayout> _channelGroupLayouts =
        new(StringComparer.Ordinal);

    private volatile bool _channelGroupLayoutsLoaded;

    public async Task<StoredChannelGroupLayout> GetLayoutAsync(
        string backendId,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(backendId);
        var normalizedBackendId = backendId.Trim();

        await using var connection = await OpenReadyConnectionAsync(cancellationToken);
        var row = await SelectChannelGroupLayoutRowAsync(
            connection,
            transaction: null,
            normalizedBackendId,
            cancellationToken);

        var stored = row is null
            ? CreateEmptyChannelGroupLayout(normalizedBackendId)
            : MaterializeChannelGroupLayout(row);

        if (row is not null)
        {
            CacheChannelGroupLayout(stored);
        }

        return stored;
    }

    public StoredChannelGroupLayout GetLayoutSnapshot(string backendId)
    {
        if (string.IsNullOrWhiteSpace(backendId))
        {
            return CreateEmptyChannelGroupLayout(string.Empty);
        }

        var normalizedBackendId = backendId.Trim();
        if (!_channelGroupLayoutsLoaded)
        {
            InitializeAsync(CancellationToken.None).GetAwaiter().GetResult();
        }

        return _channelGroupLayouts.TryGetValue(normalizedBackendId, out var cached)
            ? cached
            : CreateEmptyChannelGroupLayout(normalizedBackendId);
    }

    public Task<ChannelGroupLayoutPutResult> PutLayoutAsync(
        string backendId,
        ChannelGroupLayoutDocument document,
        long expectedRevision,
        IReadOnlySet<int>? knownRawGroupIds = null,
        string? actor = null,
        string? reportedActor = null,
        CancellationToken cancellationToken = default)
    {
        if (expectedRevision < 0)
        {
            throw new ArgumentOutOfRangeException(nameof(expectedRevision), "Expected revision must be non-negative.");
        }

        return PutLayoutCoreAsync(
            backendId,
            document,
            expectedRevision,
            ifMatch: null,
            knownRawGroupIds,
            actor,
            reportedActor,
            cancellationToken);
    }

    public Task<ChannelGroupLayoutPutResult> PutLayoutAsync(
        string backendId,
        ChannelGroupLayoutDocument document,
        IfMatchCondition ifMatch,
        IReadOnlySet<int>? knownRawGroupIds = null,
        string? actor = null,
        string? reportedActor = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(ifMatch);

        return PutLayoutCoreAsync(
            backendId,
            document,
            expectedRevision: null,
            ifMatch,
            knownRawGroupIds,
            actor,
            reportedActor,
            cancellationToken);
    }

    private async Task LoadChannelGroupLayoutsCacheAsync(
        SqliteConnection connection,
        CancellationToken cancellationToken)
    {
        var rows = await connection.QueryAsync<ChannelGroupLayoutRow>(
            new CommandDefinition(
                """
                SELECT backend_id        AS BackendId,
                       revision          AS Revision,
                       next_synthetic_id AS NextSyntheticId,
                       document_json     AS DocumentJson,
                       updated_at        AS UpdatedAt
                FROM channel_group_layouts;
                """,
                cancellationToken: cancellationToken));

        foreach (var row in rows)
        {
            CacheChannelGroupLayout(MaterializeChannelGroupLayout(row));
        }

        _channelGroupLayoutsLoaded = true;
    }

    private async Task<ChannelGroupLayoutPutResult> PutLayoutCoreAsync(
        string backendId,
        ChannelGroupLayoutDocument document,
        long? expectedRevision,
        IfMatchCondition? ifMatch,
        IReadOnlySet<int>? knownRawGroupIds,
        string? actor,
        string? reportedActor,
        CancellationToken cancellationToken)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(backendId);
        var normalizedBackendId = backendId.Trim();

        await using var connection = await OpenReadyConnectionAsync(cancellationToken);
        await using var transaction = await connection.BeginTransactionAsync(IsolationLevel.Serializable, cancellationToken);

        var existingRow = await SelectChannelGroupLayoutRowAsync(
            connection,
            transaction,
            normalizedBackendId,
            cancellationToken);

        var currentRevision = existingRow?.Revision ?? 0;
        var nextSyntheticId = existingRow?.NextSyntheticId ?? -1;
        var currentETag = existingRow is null
            ? ComputeChannelGroupLayoutETag(normalizedBackendId, 0, EmptyChannelGroupLayoutJson)
            : ComputeChannelGroupLayoutETag(normalizedBackendId, existingRow.Revision, existingRow.DocumentJson);

        if (expectedRevision.HasValue && currentRevision != expectedRevision.Value)
        {
            return ChannelGroupLayoutPutResult.Conflict(currentRevision, currentETag);
        }

        if (ifMatch is not null && !ifMatch.Matches(currentETag))
        {
            return ChannelGroupLayoutPutResult.Conflict(currentRevision, currentETag);
        }

        var existingDocument = existingRow is null
            ? ChannelGroupLayoutDocument.Empty
            : DeserializeLayoutDocument(existingRow.DocumentJson);

        var preservedPositiveTargets = CollectPositiveTargets(existingDocument);
        var validation = ChannelGroupLayoutValidator.ValidateAndNormalize(
            document,
            knownRawGroupIds,
            preservedPositiveTargets);
        if (!validation.IsValid)
        {
            return ChannelGroupLayoutPutResult.ValidationFailed(validation.Errors);
        }

        var existingActiveMergedIds = new HashSet<int>();
        foreach (var existingMerged in existingDocument.MergedGroups)
        {
            if (existingMerged.Id is int id && id < 0)
            {
                existingActiveMergedIds.Add(id);
            }
        }

        var (finalDocument, updatedNextSyntheticId) = AllocateSyntheticIds(
            validation.Document!,
            existingActiveMergedIds,
            nextSyntheticId);

        var newRevision = checked(currentRevision + 1);
        var documentJson = JsonSerializer.Serialize(finalDocument, ChannelGroupLayoutJsonOptions);
        var now = NowIso();

        await connection.ExecuteAsync(
            new CommandDefinition(
                """
                INSERT INTO channel_group_layouts (
                    backend_id,
                    revision,
                    next_synthetic_id,
                    document_json,
                    updated_at)
                VALUES (
                    @BackendId,
                    @Revision,
                    @NextSyntheticId,
                    @DocumentJson,
                    @UpdatedAt)
                ON CONFLICT(backend_id) DO UPDATE SET
                    revision          = excluded.revision,
                    next_synthetic_id = excluded.next_synthetic_id,
                    document_json     = excluded.document_json,
                    updated_at        = excluded.updated_at;
                """,
                new
                {
                    BackendId = normalizedBackendId,
                    Revision = newRevision,
                    NextSyntheticId = updatedNextSyntheticId,
                    DocumentJson = documentJson,
                    UpdatedAt = now,
                },
                transaction: transaction,
                cancellationToken: cancellationToken));

        if (!string.IsNullOrWhiteSpace(actor))
        {
            var renames = finalDocument.Groups.Count(static g => g.DisplayName is not null);
            var merges = finalDocument.Groups.Count(static g => g.MergeTargetId is not null);
            var mergedGroups = finalDocument.MergedGroups.Count;
            var rules = finalDocument.NameRules.Count;
            var auditTarget =
                $"{normalizedBackendId} (renames={renames}, merges={merges}, mergedGroups={mergedGroups}, rules={rules})";

            await InsertAuditAsync(
                connection,
                transaction,
                now,
                actor,
                "group_layout.update",
                auditTarget,
                cancellationToken,
                reportedActor);
        }

        await transaction.CommitAsync(cancellationToken);

        var saved = new StoredChannelGroupLayout(
            normalizedBackendId,
            finalDocument,
            newRevision,
            ComputeChannelGroupLayoutETag(normalizedBackendId, newRevision, documentJson),
            now);

        CacheChannelGroupLayout(saved);
        return ChannelGroupLayoutPutResult.Succeeded(saved);
    }

    private static (ChannelGroupLayoutDocument Document, int NextSyntheticId) AllocateSyntheticIds(
        ChannelGroupLayoutDocument normalized,
        HashSet<int> existingActiveMergedIds,
        int nextSyntheticId)
    {
        if (normalized.MergedGroups.Count == 0)
        {
            return (normalized, nextSyntheticId);
        }

        var remappedIds = new Dictionary<int, int>();
        var allocatedMergedGroups = new List<MergedChannelGroup>(normalized.MergedGroups.Count);

        foreach (var merged in normalized.MergedGroups)
        {
            if (merged.Id is int existingId && existingActiveMergedIds.Contains(existingId))
            {
                allocatedMergedGroups.Add(merged);
                continue;
            }

            if (nextSyntheticId >= 0)
            {
                throw new InvalidOperationException("Synthetic merged group ID allocator must stay negative.");
            }

            var allocatedId = nextSyntheticId;
            nextSyntheticId = checked(nextSyntheticId - 1);

            if (merged.Id is int draftId)
            {
                remappedIds[draftId] = allocatedId;
            }

            allocatedMergedGroups.Add(merged with { Id = allocatedId });
        }

        var finalGroups = normalized.Groups;
        var finalRules = normalized.NameRules;

        if (remappedIds.Count > 0)
        {
            if (normalized.Groups.Count > 0)
            {
                var updatedGroups = new List<ChannelGroupOverride>(normalized.Groups.Count);
                foreach (var group in normalized.Groups)
                {
                    if (group.MergeTargetId is int target && remappedIds.TryGetValue(target, out var mappedTarget))
                    {
                        updatedGroups.Add(group with { MergeTargetId = mappedTarget });
                    }
                    else
                    {
                        updatedGroups.Add(group);
                    }
                }

                finalGroups = updatedGroups;
            }

            if (normalized.NameRules.Count > 0)
            {
                var updatedRules = new List<ChannelGroupNameRule>(normalized.NameRules.Count);
                foreach (var rule in normalized.NameRules)
                {
                    if (remappedIds.TryGetValue(rule.MergeTargetId, out var mappedTarget))
                    {
                        updatedRules.Add(rule with { MergeTargetId = mappedTarget });
                    }
                    else
                    {
                        updatedRules.Add(rule);
                    }
                }

                finalRules = updatedRules;
            }
        }

        return (
            new ChannelGroupLayoutDocument(finalGroups, allocatedMergedGroups, finalRules),
            nextSyntheticId);
    }

    private static HashSet<int> CollectPositiveTargets(ChannelGroupLayoutDocument document)
    {
        var targets = new HashSet<int>();
        foreach (var group in document.Groups)
        {
            if (group.MergeTargetId is int target && target > 0)
            {
                targets.Add(target);
            }
        }

        foreach (var rule in document.NameRules)
        {
            if (rule.MergeTargetId > 0)
            {
                targets.Add(rule.MergeTargetId);
            }
        }

        return targets;
    }

    private static Task<ChannelGroupLayoutRow?> SelectChannelGroupLayoutRowAsync(
        SqliteConnection connection,
        System.Data.Common.DbTransaction? transaction,
        string backendId,
        CancellationToken cancellationToken) =>
        connection.QuerySingleOrDefaultAsync<ChannelGroupLayoutRow>(
            new CommandDefinition(
                """
                SELECT backend_id        AS BackendId,
                       revision          AS Revision,
                       next_synthetic_id AS NextSyntheticId,
                       document_json     AS DocumentJson,
                       updated_at        AS UpdatedAt
                FROM channel_group_layouts
                WHERE backend_id = @BackendId;
                """,
                new { BackendId = backendId },
                transaction: transaction,
                cancellationToken: cancellationToken));

    private static StoredChannelGroupLayout CreateEmptyChannelGroupLayout(string backendId) =>
        new(
            backendId,
            ChannelGroupLayoutDocument.Empty,
            Revision: 0,
            ETag: ComputeChannelGroupLayoutETag(backendId, 0, EmptyChannelGroupLayoutJson),
            UpdatedAt: null);

    private static StoredChannelGroupLayout MaterializeChannelGroupLayout(ChannelGroupLayoutRow row) =>
        new(
            row.BackendId,
            DeserializeLayoutDocument(row.DocumentJson),
            row.Revision,
            ComputeChannelGroupLayoutETag(row.BackendId, row.Revision, row.DocumentJson),
            row.UpdatedAt);

    private static ChannelGroupLayoutDocument DeserializeLayoutDocument(string documentJson)
    {
        var parsed = JsonSerializer.Deserialize<ChannelGroupLayoutDocument>(
            documentJson,
            ChannelGroupLayoutJsonOptions);

        return parsed is null
            ? ChannelGroupLayoutDocument.Empty
            : new ChannelGroupLayoutDocument(
                parsed.Groups ?? [],
                parsed.MergedGroups ?? [],
                parsed.NameRules ?? []);
    }

    private void CacheChannelGroupLayout(StoredChannelGroupLayout layout) =>
        _channelGroupLayouts.AddOrUpdate(
            layout.BackendId,
            layout,
            (_, existing) => layout.Revision >= existing.Revision ? layout : existing);

    private static string ComputeChannelGroupLayoutETag(
        string backendId,
        long revision,
        string documentJson)
    {
        using var hasher = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        WriteHashString(hasher, "channel-group-layout-v1");
        WriteHashString(hasher, backendId);
        WriteHashInt64(hasher, revision);
        WriteHashString(hasher, documentJson);
        return Convert.ToHexStringLower(hasher.GetHashAndReset());
    }

    private sealed class ChannelGroupLayoutRow
    {
        public string BackendId { get; init; } = string.Empty;
        public long Revision { get; init; }
        public int NextSyntheticId { get; init; } = -1;
        public string DocumentJson { get; init; } = EmptyChannelGroupLayoutJson;
        public string UpdatedAt { get; init; } = string.Empty;
    }
}
