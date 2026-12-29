// SPDX-License-Identifier: AGPL-3.0-or-later
using System.Data;
using Dapper;
using Grainwave.LiveGateway.Backends;

namespace Grainwave.LiveGateway.Storage;

public sealed partial class SqliteStore
{
    /// <summary>Not a valid list, so it reads back as <see cref="ProviderList.DenyAll"/>.</summary>
    private const string UnknownSyncedProviderList = "?";

    public async Task<IReadOnlyList<StoredUserSummary>> ListUsersPendingProviderSyncAsync(
        string backendId,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(backendId);

        // Equal text means an equal list, so the usual case needs no rows and no parsing. Text
        // that differs may still be the same list; SyncPending decides.
        await using var connection = await OpenReadyConnectionAsync(cancellationToken);
        var rows = await connection.QueryAsync<UserSummaryRow>(
            new CommandDefinition(
                """
                SELECT u.silo_user_id         AS SiloUserId,
                       u.username             AS Username,
                       u.enabled              AS Enabled,
                       u.backend_id           AS BackendId,
                       u.dispatcharr_user_id  AS DispatcharrUserId,
                       u.dispatcharr_username AS DispatcharrUsername,
                       1                      AS HasCredentials,
                       u.stream_limit         AS StreamLimit,
                       u.revocation_epoch     AS RevocationEpoch,
                       u.created_at           AS CreatedAt,
                       u.updated_at           AS UpdatedAt,
                       u.group_id             AS GroupId,
                       g.name                 AS GroupName,
                       g.stream_limit         AS GroupLimit,
                       u.provider_list        AS ProviderList,
                       g.provider_list        AS GroupProviderList,
                       u.synced_provider_list AS SyncedProviderList
                FROM users u
                LEFT JOIN stream_groups g ON g.id = u.group_id
                WHERE u.backend_id = @BackendId
                  AND u.enabled <> 0
                  AND u.api_key_enc IS NOT NULL
                  AND u.xc_password_enc IS NOT NULL
                  AND u.synced_provider_list IS NOT COALESCE(u.provider_list, g.provider_list)
                  AND NOT EXISTS (
                      SELECT 1 FROM pending_auth_revocations par WHERE par.silo_user_id = u.silo_user_id)
                  AND NOT EXISTS (
                      SELECT 1 FROM pending_backend_revocations pbr WHERE pbr.silo_user_id = u.silo_user_id)
                ORDER BY u.silo_user_id ASC;
                """,
                new { BackendId = backendId.Trim() },
                cancellationToken: cancellationToken));

        return rows.Select(MapSummary).Where(static user => user.SyncPending).ToList();
    }

    public async Task<bool> SetSyncedProviderListAsync(
        string siloUserId,
        string backendId,
        ProviderList? pushedList,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(siloUserId);
        ArgumentException.ThrowIfNullOrWhiteSpace(backendId);

        await using var connection = await OpenReadyConnectionAsync(cancellationToken);
        var affected = await connection.ExecuteAsync(
            new CommandDefinition(
                """
                UPDATE users
                SET synced_provider_list = @SyncedProviderList
                WHERE silo_user_id = @SiloUserId
                  AND backend_id = @BackendId;
                """,
                new
                {
                    SiloUserId = siloUserId,
                    BackendId = backendId,
                    SyncedProviderList = FormatSyncedProviderList(pushedList),
                },
                cancellationToken: cancellationToken));

        return affected > 0;
    }

    public async Task MarkUserProviderSyncUnknownAsync(
        string siloUserId,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(siloUserId);

        await using var connection = await OpenReadyConnectionAsync(cancellationToken);
        await connection.ExecuteAsync(
            new CommandDefinition(
                "UPDATE users SET synced_provider_list = @Unknown WHERE silo_user_id = @SiloUserId;",
                new { SiloUserId = siloUserId, Unknown = UnknownSyncedProviderList },
                cancellationToken: cancellationToken));
    }

    public async Task<int> MarkProviderListSyncUnknownAsync(
        string backendId,
        ProviderList effectiveList,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(backendId);
        ArgumentNullException.ThrowIfNull(effectiveList);

        await using var connection = await OpenReadyConnectionAsync(cancellationToken);
        await using var transaction = await connection.BeginTransactionAsync(IsolationLevel.Serializable, cancellationToken);
        var rows = await connection.QueryAsync<ExistingUserRow>(
            new CommandDefinition(
                """
                SELECT u.silo_user_id  AS SiloUserId,
                       u.provider_list AS ProviderList,
                       g.provider_list AS GroupProviderList
                FROM users u
                LEFT JOIN stream_groups g ON g.id = u.group_id
                WHERE u.backend_id = @BackendId
                  AND u.enabled <> 0
                  AND (u.provider_list IS NOT NULL OR g.provider_list IS NOT NULL);
                """,
                new { BackendId = backendId.Trim() },
                transaction: transaction,
                cancellationToken: cancellationToken));

        var userIds = rows
            .Where(row => effectiveList.Equals(ProviderList.ResolveEffective(
                ProviderList.ParseStored(row.ProviderList),
                ProviderList.ParseStored(row.GroupProviderList))))
            .Select(static row => row.SiloUserId)
            .ToList();
        foreach (var userId in userIds)
        {
            await connection.ExecuteAsync(
                new CommandDefinition(
                    "UPDATE users SET synced_provider_list = @Unknown WHERE silo_user_id = @SiloUserId;",
                    new { SiloUserId = userId, Unknown = UnknownSyncedProviderList },
                    transaction: transaction,
                    cancellationToken: cancellationToken));
        }

        await transaction.CommitAsync(cancellationToken);
        return userIds.Count;
    }

    private static string? FormatSyncedProviderList(ProviderList? list) =>
        list is { AllowsNothing: true } ? UnknownSyncedProviderList : list?.ToJson();
}
