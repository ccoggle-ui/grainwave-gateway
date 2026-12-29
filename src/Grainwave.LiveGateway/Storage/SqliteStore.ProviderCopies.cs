// SPDX-License-Identifier: AGPL-3.0-or-later
using System.Data;
using Dapper;
using Grainwave.LiveGateway.Backends;
using Grainwave.LiveGateway.Providers;

namespace Grainwave.LiveGateway.Storage;

public sealed partial class SqliteStore
{
    public Task<IReadOnlyList<ProviderCopyRecord>> ListActiveProviderCopiesAsync(
        string backendId,
        CancellationToken cancellationToken = default) =>
        ListProviderCopiesCoreAsync(backendId, activeOnly: true, cancellationToken);

    public Task<IReadOnlyList<ProviderCopyRecord>> ListProviderCopiesAsync(
        string backendId,
        CancellationToken cancellationToken = default) =>
        ListProviderCopiesCoreAsync(backendId, activeOnly: false, cancellationToken);

    public async Task<ProviderCopyRecord> UpsertActiveProviderCopyAsync(
        string backendId,
        int sourceChannelId,
        string streamKey,
        int copyChannelId,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(backendId);
        if (sourceChannelId <= 0)
        {
            throw new ArgumentOutOfRangeException(nameof(sourceChannelId));
        }

        ArgumentException.ThrowIfNullOrWhiteSpace(streamKey);
        if (copyChannelId <= 0)
        {
            throw new ArgumentOutOfRangeException(nameof(copyChannelId));
        }

        var normalizedBackendId = backendId.Trim();
        var normalizedStreamKey = streamKey.Trim();
        var now = NowIso();

        await using var connection = await OpenReadyConnectionAsync(cancellationToken);
        await connection.ExecuteAsync(
            new CommandDefinition(
                """
                INSERT INTO provider_copies (
                    backend_id,
                    source_channel_id,
                    stream_key,
                    copy_channel_id,
                    state,
                    updated_at)
                VALUES (
                    @BackendId,
                    @SourceChannelId,
                    @StreamKey,
                    @CopyChannelId,
                    'active',
                    @UpdatedAt)
                ON CONFLICT(backend_id, source_channel_id, stream_key) DO UPDATE SET
                    copy_channel_id = excluded.copy_channel_id,
                    state           = 'active',
                    updated_at      = excluded.updated_at;
                """,
                new
                {
                    BackendId = normalizedBackendId,
                    SourceChannelId = sourceChannelId,
                    StreamKey = normalizedStreamKey,
                    CopyChannelId = copyChannelId,
                    UpdatedAt = now,
                },
                cancellationToken: cancellationToken));

        return new ProviderCopyRecord(
            normalizedBackendId,
            sourceChannelId,
            normalizedStreamKey,
            copyChannelId,
            ProviderCopyStates.Active,
            now);
    }

    public async Task<InsertRetiredProviderCopyResult> InsertRetiredProviderCopyAsync(
        string backendId,
        int sourceChannelId,
        string streamKey,
        int copyChannelId,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(backendId);
        if (sourceChannelId <= 0)
        {
            throw new ArgumentOutOfRangeException(nameof(sourceChannelId));
        }

        ArgumentException.ThrowIfNullOrWhiteSpace(streamKey);
        if (copyChannelId <= 0)
        {
            throw new ArgumentOutOfRangeException(nameof(copyChannelId));
        }

        var normalizedBackendId = backendId.Trim();
        var normalizedStreamKey = streamKey.Trim();

        await using var connection = await OpenReadyConnectionAsync(cancellationToken);
        await using var transaction = await connection.BeginTransactionAsync(IsolationLevel.Serializable, cancellationToken);

        var keyExists = await connection.ExecuteScalarAsync<long>(
            new CommandDefinition(
                """
                SELECT EXISTS (
                    SELECT 1
                    FROM provider_copies
                    WHERE backend_id = @BackendId
                      AND source_channel_id = @SourceChannelId
                      AND stream_key = @StreamKey
                );
                """,
                new
                {
                    BackendId = normalizedBackendId,
                    SourceChannelId = sourceChannelId,
                    StreamKey = normalizedStreamKey,
                },
                transaction: transaction,
                cancellationToken: cancellationToken)) != 0;

        var copyIdExists = await connection.ExecuteScalarAsync<long>(
            new CommandDefinition(
                """
                SELECT EXISTS (
                    SELECT 1
                    FROM provider_copies
                    WHERE backend_id = @BackendId
                      AND copy_channel_id = @CopyChannelId
                );
                """,
                new
                {
                    BackendId = normalizedBackendId,
                    CopyChannelId = copyChannelId,
                },
                transaction: transaction,
                cancellationToken: cancellationToken)) != 0;

        if (keyExists && copyIdExists)
        {
            return InsertRetiredProviderCopyResult.KeyAndCopyIdAlreadyRecorded;
        }

        if (keyExists)
        {
            return InsertRetiredProviderCopyResult.KeyAlreadyRecorded;
        }

        if (copyIdExists)
        {
            return InsertRetiredProviderCopyResult.CopyIdAlreadyRecorded;
        }

        var now = NowIso();
        await connection.ExecuteAsync(
            new CommandDefinition(
                """
                INSERT INTO provider_copies (
                    backend_id,
                    source_channel_id,
                    stream_key,
                    copy_channel_id,
                    state,
                    updated_at)
                VALUES (
                    @BackendId,
                    @SourceChannelId,
                    @StreamKey,
                    @CopyChannelId,
                    'retired',
                    @UpdatedAt);
                """,
                new
                {
                    BackendId = normalizedBackendId,
                    SourceChannelId = sourceChannelId,
                    StreamKey = normalizedStreamKey,
                    CopyChannelId = copyChannelId,
                    UpdatedAt = now,
                },
                transaction: transaction,
                cancellationToken: cancellationToken));

        await transaction.CommitAsync(cancellationToken);
        return InsertRetiredProviderCopyResult.Inserted;
    }

    public async Task<bool> RetireProviderCopyAsync(
        string backendId,
        int copyChannelId,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(backendId);
        if (copyChannelId <= 0)
        {
            throw new ArgumentOutOfRangeException(nameof(copyChannelId));
        }

        var now = NowIso();
        await using var connection = await OpenReadyConnectionAsync(cancellationToken);
        var affected = await connection.ExecuteAsync(
            new CommandDefinition(
                """
                UPDATE provider_copies
                SET state      = 'retired',
                    updated_at = @UpdatedAt
                WHERE backend_id = @BackendId
                  AND copy_channel_id = @CopyChannelId
                  AND state = 'active';
                """,
                new
                {
                    BackendId = backendId.Trim(),
                    CopyChannelId = copyChannelId,
                    UpdatedAt = now,
                },
                cancellationToken: cancellationToken));

        return affected > 0;
    }

    public async Task<bool> DeleteProviderCopyAsync(
        string backendId,
        int copyChannelId,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(backendId);
        if (copyChannelId <= 0)
        {
            throw new ArgumentOutOfRangeException(nameof(copyChannelId));
        }

        await using var connection = await OpenReadyConnectionAsync(cancellationToken);
        var affected = await connection.ExecuteAsync(
            new CommandDefinition(
                """
                DELETE FROM provider_copies
                WHERE backend_id = @BackendId
                  AND copy_channel_id = @CopyChannelId
                  AND state = 'retired';
                """,
                new
                {
                    BackendId = backendId.Trim(),
                    CopyChannelId = copyChannelId,
                },
                cancellationToken: cancellationToken));

        return affected > 0;
    }

    public async Task<bool> RekeyRetiredProviderCopyAsync(
        string backendId,
        int copyChannelId,
        string newStreamKey,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(backendId);
        if (copyChannelId <= 0)
        {
            throw new ArgumentOutOfRangeException(nameof(copyChannelId));
        }

        ArgumentException.ThrowIfNullOrWhiteSpace(newStreamKey);

        await using var connection = await OpenReadyConnectionAsync(cancellationToken);
        var affected = await connection.ExecuteAsync(
            new CommandDefinition(
                """
                UPDATE provider_copies
                SET stream_key = @StreamKey
                WHERE backend_id = @BackendId
                  AND copy_channel_id = @CopyChannelId
                  AND state = 'retired'
                  AND NOT EXISTS (
                      SELECT 1
                      FROM provider_copies other
                      WHERE other.backend_id = provider_copies.backend_id
                        AND other.source_channel_id = provider_copies.source_channel_id
                        AND other.stream_key = @StreamKey
                  );
                """,
                new
                {
                    BackendId = backendId.Trim(),
                    CopyChannelId = copyChannelId,
                    StreamKey = newStreamKey.Trim(),
                },
                cancellationToken: cancellationToken));

        return affected > 0;
    }

    public async Task<IReadOnlyList<ProviderList>> ListEffectiveProviderListsAsync(
        string backendId,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(backendId);

        await using var connection = await OpenReadyConnectionAsync(cancellationToken);
        var rows = await connection.QueryAsync<UserEffectiveProviderListRow>(
            new CommandDefinition(
                """
                SELECT DISTINCT
                       u.provider_list AS ProviderList,
                       g.provider_list AS GroupProviderList
                FROM users u
                LEFT JOIN stream_groups g ON g.id = u.group_id
                WHERE u.backend_id = @BackendId
                  AND u.enabled <> 0
                  AND (u.provider_list IS NOT NULL OR g.provider_list IS NOT NULL);
                """,
                new { BackendId = backendId.Trim() },
                cancellationToken: cancellationToken));

        var seen = new HashSet<ProviderList>();
        var result = new List<ProviderList>();
        foreach (var row in rows)
        {
            var effective = ProviderList.ResolveEffective(
                ProviderList.ParseStored(row.ProviderList),
                ProviderList.ParseStored(row.GroupProviderList));
            if (effective is not null && seen.Add(effective))
            {
                result.Add(effective);
            }
        }

        result.Sort(static (left, right) => StringComparer.Ordinal.Compare(left.ToString(), right.ToString()));
        return result;
    }

    public async Task<bool> HasEnabledUserWithProviderListAsync(
        string backendId,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(backendId);

        await using var connection = await OpenReadyConnectionAsync(cancellationToken);
        var exists = await connection.ExecuteScalarAsync<long>(
            new CommandDefinition(
                """
                SELECT EXISTS (
                    SELECT 1
                    FROM users u
                    LEFT JOIN stream_groups g ON g.id = u.group_id
                    WHERE u.backend_id = @BackendId
                      AND u.enabled <> 0
                      AND (u.provider_list IS NOT NULL OR g.provider_list IS NOT NULL)
                );
                """,
                new { BackendId = backendId.Trim() },
                cancellationToken: cancellationToken));

        return exists != 0;
    }

    private async Task<IReadOnlyList<ProviderCopyRecord>> ListProviderCopiesCoreAsync(
        string backendId,
        bool activeOnly,
        CancellationToken cancellationToken)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(backendId);

        var sql = activeOnly
            ? """
              SELECT backend_id        AS BackendId,
                     source_channel_id AS SourceChannelId,
                     stream_key        AS StreamKey,
                     copy_channel_id   AS CopyChannelId,
                     state             AS State,
                     updated_at        AS UpdatedAt
              FROM provider_copies
              WHERE backend_id = @BackendId
                AND state = 'active'
              ORDER BY source_channel_id ASC, stream_key ASC;
              """
            : """
              SELECT backend_id        AS BackendId,
                     source_channel_id AS SourceChannelId,
                     stream_key        AS StreamKey,
                     copy_channel_id   AS CopyChannelId,
                     state             AS State,
                     updated_at        AS UpdatedAt
              FROM provider_copies
              WHERE backend_id = @BackendId
              ORDER BY source_channel_id ASC, stream_key ASC;
              """;

        await using var connection = await OpenReadyConnectionAsync(cancellationToken);
        var rows = await connection.QueryAsync<ProviderCopyRow>(
            new CommandDefinition(
                sql,
                new { BackendId = backendId.Trim() },
                cancellationToken: cancellationToken));

        var result = new List<ProviderCopyRecord>();
        foreach (var row in rows)
        {
            result.Add(new ProviderCopyRecord(
                row.BackendId,
                row.SourceChannelId,
                row.StreamKey,
                row.CopyChannelId,
                row.State,
                row.UpdatedAt));
        }

        return result;
    }

    private sealed class ProviderCopyRow
    {
        public string BackendId { get; init; } = string.Empty;
        public int SourceChannelId { get; init; }
        public string StreamKey { get; init; } = string.Empty;
        public int CopyChannelId { get; init; }
        public string State { get; init; } = string.Empty;
        public string UpdatedAt { get; init; } = string.Empty;
    }

    private sealed class UserEffectiveProviderListRow
    {
        public string? ProviderList { get; init; }
        public string? GroupProviderList { get; init; }
    }
}
