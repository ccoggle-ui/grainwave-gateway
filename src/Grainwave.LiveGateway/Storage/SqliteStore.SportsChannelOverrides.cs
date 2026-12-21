// SPDX-License-Identifier: AGPL-3.0-or-later
using System.Data;
using System.Globalization;
using Dapper;

namespace Grainwave.LiveGateway.Storage;

public sealed partial class SqliteStore
{
    public async Task<IReadOnlyList<StoredSportsChannelOverrideDocument>> ListSportsChannelOverrideDocumentsAsync(
        CancellationToken cancellationToken = default)
    {
        await using var connection = await OpenReadyConnectionAsync(cancellationToken);
        var rows = await connection.QueryAsync<SportsChannelOverrideRow>(
            new CommandDefinition(
                """
                SELECT backend_id AS BackendId,
                       revision   AS Revision,
                       document   AS Document,
                       updated_at AS UpdatedAt,
                       updated_by AS UpdatedBy
                FROM sports_channel_overrides
                ORDER BY backend_id ASC;
                """,
                cancellationToken: cancellationToken));

        return rows.Select(static row => new StoredSportsChannelOverrideDocument(
            row.BackendId,
            row.Revision,
            row.Document,
            row.UpdatedAt,
            row.UpdatedBy)).ToList();
    }

    public async Task<StoredSportsChannelOverrideDocument?> GetSportsChannelOverrideDocumentAsync(
        string backendId,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(backendId);

        await using var connection = await OpenReadyConnectionAsync(cancellationToken);
        var row = await connection.QuerySingleOrDefaultAsync<SportsChannelOverrideRow>(
            new CommandDefinition(
                """
                SELECT backend_id AS BackendId,
                       revision   AS Revision,
                       document   AS Document,
                       updated_at AS UpdatedAt,
                       updated_by AS UpdatedBy
                FROM sports_channel_overrides
                WHERE backend_id = @BackendId;
                """,
                new { BackendId = backendId },
                cancellationToken: cancellationToken));

        return row is null
            ? null
            : new StoredSportsChannelOverrideDocument(
                row.BackendId,
                row.Revision,
                row.Document,
                row.UpdatedAt,
                row.UpdatedBy);
    }

    public async Task<ReplaceSportsChannelOverridesResult> ReplaceSportsChannelOverridesAsync(
        ReplaceSportsChannelOverridesCommand command,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(command);
        ArgumentException.ThrowIfNullOrWhiteSpace(command.BackendId);
        ArgumentNullException.ThrowIfNull(command.DocumentJson);

        await using var connection = await OpenReadyConnectionAsync(cancellationToken);
        await using var transaction = await connection.BeginTransactionAsync(IsolationLevel.Serializable, cancellationToken);

        var existing = await connection.QuerySingleOrDefaultAsync<SportsChannelOverrideRow>(
            new CommandDefinition(
                """
                SELECT backend_id AS BackendId,
                       revision   AS Revision,
                       document   AS Document,
                       updated_at AS UpdatedAt,
                       updated_by AS UpdatedBy
                FROM sports_channel_overrides
                WHERE backend_id = @BackendId;
                """,
                new { command.BackendId },
                transaction: transaction,
                cancellationToken: cancellationToken));

        var currentRevision = existing?.Revision ?? 0L;
        var currentETag = currentRevision.ToString(CultureInfo.InvariantCulture);

        if (command.IfMatch is { IsRequired: true } ifMatch && !ifMatch.Matches(currentETag))
        {
            return new ReplaceSportsChannelOverridesResult(
                PreconditionFailed: true,
                currentRevision,
                existing?.Document ?? "[]");
        }

        var nextRevision = currentRevision + 1;
        var now = NowIso();
        var actor = string.IsNullOrWhiteSpace(command.Actor) ? "unknown" : command.Actor.Trim();

        await connection.ExecuteAsync(
            new CommandDefinition(
                """
                INSERT INTO sports_channel_overrides (
                    backend_id,
                    revision,
                    document,
                    updated_at,
                    updated_by)
                VALUES (
                    @BackendId,
                    @Revision,
                    @Document,
                    @UpdatedAt,
                    @UpdatedBy)
                ON CONFLICT(backend_id) DO UPDATE SET
                    revision   = excluded.revision,
                    document   = excluded.document,
                    updated_at = excluded.updated_at,
                    updated_by = excluded.updated_by;
                """,
                new
                {
                    command.BackendId,
                    Revision = nextRevision,
                    Document = command.DocumentJson,
                    UpdatedAt = now,
                    UpdatedBy = actor,
                },
                transaction: transaction,
                cancellationToken: cancellationToken));

        await InsertAuditAsync(
            connection,
            transaction,
            now,
            actor,
            "sports_channels.update",
            command.AuditSummary,
            cancellationToken,
            command.ReportedActor);

        await transaction.CommitAsync(cancellationToken);

        return new ReplaceSportsChannelOverridesResult(
            PreconditionFailed: false,
            nextRevision,
            command.DocumentJson);
    }

    private sealed class SportsChannelOverrideRow
    {
        public string BackendId { get; init; } = string.Empty;
        public long Revision { get; init; }
        public string Document { get; init; } = "[]";
        public string UpdatedAt { get; init; } = string.Empty;
        public string? UpdatedBy { get; init; }
    }
}
