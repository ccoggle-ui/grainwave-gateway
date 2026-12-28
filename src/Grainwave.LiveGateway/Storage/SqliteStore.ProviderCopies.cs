// SPDX-License-Identifier: AGPL-3.0-or-later
using Dapper;

namespace Grainwave.LiveGateway.Storage;

public sealed partial class SqliteStore
{
    public async Task<IReadOnlyList<ProviderCopyRecord>> ListActiveProviderCopiesAsync(
        string backendId,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(backendId);

        await using var connection = await OpenReadyConnectionAsync(cancellationToken);
        var rows = await connection.QueryAsync<ProviderCopyRow>(
            new CommandDefinition(
                """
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
                """,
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

    private sealed class ProviderCopyRow
    {
        public string BackendId { get; init; } = string.Empty;
        public int SourceChannelId { get; init; }
        public string StreamKey { get; init; } = string.Empty;
        public int CopyChannelId { get; init; }
        public string State { get; init; } = string.Empty;
        public string UpdatedAt { get; init; } = string.Empty;
    }
}
