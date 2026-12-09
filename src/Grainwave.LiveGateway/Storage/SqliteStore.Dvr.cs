// SPDX-License-Identifier: AGPL-3.0-or-later
using System.Globalization;
using Dapper;

namespace Grainwave.LiveGateway.Storage;

public sealed partial class SqliteStore
{
    public static string FormatRecordingKey(string backendId, int dispatcharrRecordingId)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(backendId);
        ArgumentOutOfRangeException.ThrowIfLessThanOrEqual(dispatcharrRecordingId, 0);
        return string.Create(CultureInfo.InvariantCulture, $"{backendId}:{dispatcharrRecordingId}");
    }

    public static bool TryParseRecordingKey(string? recordingKey, out string backendId, out int dispatcharrRecordingId)
    {
        backendId = string.Empty;
        dispatcharrRecordingId = 0;

        if (string.IsNullOrWhiteSpace(recordingKey))
        {
            return false;
        }

        var separator = recordingKey.LastIndexOf(':');
        if (separator <= 0 || separator >= recordingKey.Length - 1)
        {
            return false;
        }

        var parsedBackend = recordingKey[..separator];
        var parsedIdSpan = recordingKey.AsSpan(separator + 1);
        if (!int.TryParse(parsedIdSpan, NumberStyles.None, CultureInfo.InvariantCulture, out var parsedId)
            || parsedId <= 0)
        {
            return false;
        }

        backendId = parsedBackend;
        dispatcharrRecordingId = parsedId;
        return true;
    }

    public async Task<IReadOnlyList<RecordingOwnerRecord>> ListUserRecordingsAsync(
        string siloUserId,
        string backendId,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(siloUserId);
        ArgumentException.ThrowIfNullOrWhiteSpace(backendId);

        await using var connection = await OpenReadyConnectionAsync(cancellationToken);
        var rows = await connection.QueryAsync<RecordingOwnerRow>(
            new CommandDefinition(
                """
                SELECT dispatcharr_recording_id AS RecordingKey,
                       backend_id               AS BackendId,
                       silo_user_id             AS SiloUserId
                FROM recordings_owner
                WHERE silo_user_id = @SiloUserId
                  AND backend_id = @BackendId
                ORDER BY rowid ASC;
                """,
                new { SiloUserId = siloUserId, BackendId = backendId },
                cancellationToken: cancellationToken));

        var result = new List<RecordingOwnerRecord>();
        foreach (var row in rows)
        {
            if (TryExtractDispatcharrId(row.RecordingKey, row.BackendId, out var dispatcharrId))
            {
                result.Add(new RecordingOwnerRecord(row.RecordingKey, row.BackendId, dispatcharrId, row.SiloUserId));
            }
        }

        return result;
    }

    public async Task<RecordingOwnerRecord?> FindUserRecordingAsync(
        string recordingKey,
        string siloUserId,
        string backendId,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(recordingKey);
        ArgumentException.ThrowIfNullOrWhiteSpace(siloUserId);
        ArgumentException.ThrowIfNullOrWhiteSpace(backendId);

        await using var connection = await OpenReadyConnectionAsync(cancellationToken);
        var row = await connection.QuerySingleOrDefaultAsync<RecordingOwnerRow>(
            new CommandDefinition(
                """
                SELECT dispatcharr_recording_id AS RecordingKey,
                       backend_id               AS BackendId,
                       silo_user_id             AS SiloUserId
                FROM recordings_owner
                WHERE dispatcharr_recording_id = @RecordingKey
                  AND silo_user_id = @SiloUserId
                  AND backend_id = @BackendId;
                """,
                new { RecordingKey = recordingKey, SiloUserId = siloUserId, BackendId = backendId },
                cancellationToken: cancellationToken));

        if (row is null || !TryExtractDispatcharrId(row.RecordingKey, row.BackendId, out var dispatcharrId))
        {
            return null;
        }

        return new RecordingOwnerRecord(row.RecordingKey, row.BackendId, dispatcharrId, row.SiloUserId);
    }

    public Task<RecordingOwnerRecord?> FindUserRecordingByDispatcharrIdAsync(
        int dispatcharrRecordingId,
        string siloUserId,
        string backendId,
        CancellationToken cancellationToken = default)
    {
        if (dispatcharrRecordingId <= 0)
        {
            return Task.FromResult<RecordingOwnerRecord?>(null);
        }

        return FindUserRecordingAsync(
            FormatRecordingKey(backendId, dispatcharrRecordingId),
            siloUserId,
            backendId,
            cancellationToken);
    }

    public async Task AddRecordingOwnerAsync(
        string recordingKey,
        string backendId,
        string siloUserId,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(recordingKey);
        ArgumentException.ThrowIfNullOrWhiteSpace(backendId);
        ArgumentException.ThrowIfNullOrWhiteSpace(siloUserId);

        await using var connection = await OpenReadyConnectionAsync(cancellationToken);
        await connection.ExecuteAsync(
            new CommandDefinition(
                """
                INSERT INTO recordings_owner (dispatcharr_recording_id, backend_id, silo_user_id)
                VALUES (@RecordingKey, @BackendId, @SiloUserId);
                """,
                new { RecordingKey = recordingKey, BackendId = backendId, SiloUserId = siloUserId },
                cancellationToken: cancellationToken));
    }

    public async Task<bool> DeleteRecordingOwnerAsync(
        string recordingKey,
        string siloUserId,
        string backendId,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(recordingKey);
        ArgumentException.ThrowIfNullOrWhiteSpace(siloUserId);
        ArgumentException.ThrowIfNullOrWhiteSpace(backendId);

        await using var connection = await OpenReadyConnectionAsync(cancellationToken);
        var affected = await connection.ExecuteAsync(
            new CommandDefinition(
                """
                DELETE FROM recordings_owner
                WHERE dispatcharr_recording_id = @RecordingKey
                  AND silo_user_id = @SiloUserId
                  AND backend_id = @BackendId;
                """,
                new { RecordingKey = recordingKey, SiloUserId = siloUserId, BackendId = backendId },
                cancellationToken: cancellationToken));

        return affected > 0;
    }

    private static bool TryExtractDispatcharrId(string recordingKey, string expectedBackendId, out int dispatcharrId)
    {
        if (TryParseRecordingKey(recordingKey, out var parsedBackend, out dispatcharrId)
            && string.Equals(parsedBackend, expectedBackendId, StringComparison.Ordinal))
        {
            return true;
        }

        return int.TryParse(recordingKey, NumberStyles.None, CultureInfo.InvariantCulture, out dispatcharrId)
            && dispatcharrId > 0;
    }

    private sealed class RecordingOwnerRow
    {
        public string RecordingKey { get; init; } = string.Empty;
        public string BackendId { get; init; } = string.Empty;
        public string SiloUserId { get; init; } = string.Empty;
    }
}
