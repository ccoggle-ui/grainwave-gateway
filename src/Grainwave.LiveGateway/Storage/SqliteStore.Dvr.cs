// SPDX-License-Identifier: AGPL-3.0-or-later
using System.Globalization;
using Dapper;
using Grainwave.LiveGateway.Backends;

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
                       silo_user_id             AS SiloUserId,
                       programme_start          AS ProgrammeStart,
                       programme_end            AS ProgrammeEnd,
                       pad_start_minutes        AS PadStartMinutes,
                       pad_end_minutes          AS PadEndMinutes,
                       source_channel_id        AS SourceChannelId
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
                result.Add(MapRecordingOwner(row, dispatcharrId));
            }
        }

        return result;
    }

    public async Task<IReadOnlyList<LimitedUserRecordingOwner>> ListLimitedUserRecordingsForBackendAsync(
        string backendId,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(backendId);

        await using var connection = await OpenReadyConnectionAsync(cancellationToken);
        var rows = await connection.QueryAsync<LimitedRecordingOwnerRow>(
            new CommandDefinition(
                """
                SELECT r.dispatcharr_recording_id AS RecordingKey,
                       r.backend_id               AS BackendId,
                       r.silo_user_id             AS SiloUserId,
                       r.programme_start          AS ProgrammeStart,
                       r.programme_end            AS ProgrammeEnd,
                       r.pad_start_minutes        AS PadStartMinutes,
                       r.pad_end_minutes          AS PadEndMinutes,
                       r.source_channel_id        AS SourceChannelId,
                       u.username                 AS Username,
                       u.provider_list            AS ProviderList,
                       g.provider_list            AS GroupProviderList
                FROM recordings_owner r
                INNER JOIN users u ON u.silo_user_id = r.silo_user_id
                LEFT JOIN stream_groups g ON g.id = u.group_id
                WHERE r.backend_id = @BackendId
                  AND u.backend_id = @BackendId
                  AND u.enabled <> 0
                  AND (u.provider_list IS NOT NULL OR g.provider_list IS NOT NULL)
                ORDER BY r.silo_user_id ASC, r.rowid ASC;
                """,
                new { BackendId = backendId },
                cancellationToken: cancellationToken));

        var result = new List<LimitedUserRecordingOwner>();
        foreach (var row in rows)
        {
            if (!TryExtractDispatcharrId(row.RecordingKey, row.BackendId, out var dispatcharrId))
            {
                continue;
            }

            var effectiveList = ProviderList.ResolveEffective(
                ProviderList.ParseStored(row.ProviderList),
                ProviderList.ParseStored(row.GroupProviderList));
            if (effectiveList is null)
            {
                continue;
            }

            result.Add(new LimitedUserRecordingOwner(
                MapRecordingOwner(row, dispatcharrId),
                row.Username,
                effectiveList));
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
                       silo_user_id             AS SiloUserId,
                       programme_start          AS ProgrammeStart,
                       programme_end            AS ProgrammeEnd,
                       pad_start_minutes        AS PadStartMinutes,
                       pad_end_minutes          AS PadEndMinutes,
                       source_channel_id        AS SourceChannelId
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

        return MapRecordingOwner(row, dispatcharrId);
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

    public Task AddRecordingOwnerAsync(
        string recordingKey,
        string backendId,
        string siloUserId,
        CancellationToken cancellationToken = default) =>
        AddRecordingOwnerAsync(
            recordingKey,
            backendId,
            siloUserId,
            programmeStart: null,
            programmeEnd: null,
            padStartMinutes: null,
            padEndMinutes: null,
            cancellationToken);

    public Task AddRecordingOwnerAsync(
        string recordingKey,
        string backendId,
        string siloUserId,
        DateTimeOffset? programmeStart,
        DateTimeOffset? programmeEnd,
        int? padStartMinutes,
        int? padEndMinutes,
        CancellationToken cancellationToken = default) =>
        AddRecordingOwnerAsync(
            recordingKey,
            backendId,
            siloUserId,
            programmeStart,
            programmeEnd,
            padStartMinutes,
            padEndMinutes,
            sourceChannelId: null,
            cancellationToken);

    public async Task AddRecordingOwnerAsync(
        string recordingKey,
        string backendId,
        string siloUserId,
        DateTimeOffset? programmeStart,
        DateTimeOffset? programmeEnd,
        int? padStartMinutes,
        int? padEndMinutes,
        int? sourceChannelId,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(recordingKey);
        ArgumentException.ThrowIfNullOrWhiteSpace(backendId);
        ArgumentException.ThrowIfNullOrWhiteSpace(siloUserId);

        await using var connection = await OpenReadyConnectionAsync(cancellationToken);
        await connection.ExecuteAsync(
            new CommandDefinition(
                """
                INSERT INTO recordings_owner (
                    dispatcharr_recording_id,
                    backend_id,
                    silo_user_id,
                    programme_start,
                    programme_end,
                    pad_start_minutes,
                    pad_end_minutes,
                    source_channel_id)
                VALUES (
                    @RecordingKey,
                    @BackendId,
                    @SiloUserId,
                    @ProgrammeStart,
                    @ProgrammeEnd,
                    @PadStartMinutes,
                    @PadEndMinutes,
                    @SourceChannelId);
                """,
                new
                {
                    RecordingKey = recordingKey,
                    BackendId = backendId,
                    SiloUserId = siloUserId,
                    ProgrammeStart = FormatOptionalUtc(programmeStart),
                    ProgrammeEnd = FormatOptionalUtc(programmeEnd),
                    PadStartMinutes = padStartMinutes,
                    PadEndMinutes = padEndMinutes,
                    SourceChannelId = sourceChannelId,
                },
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

    public async Task<bool> SetRecordingSourceChannelIdIfNullAsync(
        string recordingKey,
        string siloUserId,
        string backendId,
        int sourceChannelId,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(recordingKey);
        ArgumentException.ThrowIfNullOrWhiteSpace(siloUserId);
        ArgumentException.ThrowIfNullOrWhiteSpace(backendId);
        ArgumentOutOfRangeException.ThrowIfLessThanOrEqual(sourceChannelId, 0);

        await using var connection = await OpenReadyConnectionAsync(cancellationToken);
        var affected = await connection.ExecuteAsync(
            new CommandDefinition(
                """
                UPDATE recordings_owner
                SET source_channel_id = @SourceChannelId
                WHERE dispatcharr_recording_id = @RecordingKey
                  AND silo_user_id = @SiloUserId
                  AND backend_id = @BackendId
                  AND source_channel_id IS NULL;
                """,
                new
                {
                    RecordingKey = recordingKey,
                    SiloUserId = siloUserId,
                    BackendId = backendId,
                    SourceChannelId = sourceChannelId,
                },
                cancellationToken: cancellationToken));

        return affected > 0;
    }

    private static RecordingOwnerRecord MapRecordingOwner(RecordingOwnerRow row, int dispatcharrId) =>
        new(
            row.RecordingKey,
            row.BackendId,
            dispatcharrId,
            row.SiloUserId,
            ParseOptionalUtc(row.ProgrammeStart),
            ParseOptionalUtc(row.ProgrammeEnd),
            row.PadStartMinutes,
            row.PadEndMinutes,
            row.SourceChannelId);

    private static string? FormatOptionalUtc(DateTimeOffset? value) =>
        value?.ToUniversalTime().ToString("O", CultureInfo.InvariantCulture);

    private static DateTimeOffset? ParseOptionalUtc(string? value) =>
        !string.IsNullOrWhiteSpace(value)
        && DateTimeOffset.TryParse(
            value,
            CultureInfo.InvariantCulture,
            DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal,
            out var parsed)
            ? parsed
            : null;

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

    private class RecordingOwnerRow
    {
        public string RecordingKey { get; init; } = string.Empty;
        public string BackendId { get; init; } = string.Empty;
        public string SiloUserId { get; init; } = string.Empty;
        public string? ProgrammeStart { get; init; }
        public string? ProgrammeEnd { get; init; }
        public int? PadStartMinutes { get; init; }
        public int? PadEndMinutes { get; init; }
        public int? SourceChannelId { get; init; }
    }

    private sealed class LimitedRecordingOwnerRow : RecordingOwnerRow
    {
        public string Username { get; init; } = string.Empty;
        public string? ProviderList { get; init; }
        public string? GroupProviderList { get; init; }
    }
}
