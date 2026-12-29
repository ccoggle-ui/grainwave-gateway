// SPDX-License-Identifier: AGPL-3.0-or-later
using System.Data;
using System.Data.Common;
using Dapper;
using Grainwave.LiveGateway.Backends;
using Microsoft.Data.Sqlite;

namespace Grainwave.LiveGateway.Storage;

public sealed partial class SqliteStore
{
    public async Task<StoredUserSummary?> SetUserGroupAsync(
        SetUserGroupCommand command,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(command);
        ArgumentException.ThrowIfNullOrWhiteSpace(command.SiloUserId);

        var targetGroupId = NormalizeNullableGroupId(command.GroupId);

        await using var connection = await OpenReadyConnectionAsync(cancellationToken);
        await using var transaction = await connection.BeginTransactionAsync(IsolationLevel.Serializable, cancellationToken);

        var existing = await connection.QuerySingleOrDefaultAsync<ExistingUserRow>(
            new CommandDefinition(
                """
                SELECT u.silo_user_id  AS SiloUserId,
                       u.updated_at    AS UpdatedAt,
                       u.group_id      AS GroupId,
                       u.provider_list AS ProviderList,
                       g.provider_list AS GroupProviderList
                FROM users u
                LEFT JOIN stream_groups g ON g.id = u.group_id
                WHERE u.silo_user_id = @SiloUserId;
                """,
                new { command.SiloUserId },
                transaction: transaction,
                cancellationToken: cancellationToken));

        if (existing is null)
        {
            return null;
        }

        if (command.IfMatch is { IsRequired: true } ifMatch
            && !ifMatch.MatchesExisting(existing.UpdatedAt))
        {
            throw new StorePreconditionFailedException();
        }

        var effectiveListChanged = await DoesGroupChangeAlterEffectiveProviderListAsync(
            connection,
            transaction,
            existing,
            targetGroupId,
            cancellationToken);

        var now = NowIso();
        try
        {
            await connection.ExecuteAsync(
                new CommandDefinition(
                    """
                    UPDATE users
                    SET group_id         = @GroupId,
                        revocation_epoch = revocation_epoch + @EpochDelta,
                        updated_at       = @UpdatedAt
                    WHERE silo_user_id = @SiloUserId;
                    """,
                    new
                    {
                        command.SiloUserId,
                        GroupId = targetGroupId,
                        EpochDelta = effectiveListChanged ? 1 : 0,
                        UpdatedAt = now,
                    },
                    transaction: transaction,
                    cancellationToken: cancellationToken));
        }
        catch (SqliteException ex) when (IsForeignKeyViolation(ex))
        {
            throw new StoreGroupNotFoundException();
        }

        await InsertAuditAsync(
            connection,
            transaction,
            now,
            command.Actor,
            "user.group_set",
            command.SiloUserId,
            cancellationToken,
            command.ReportedActor);

        var updated = await SelectUserSummaryAsync(
            connection,
            transaction,
            command.SiloUserId,
            cancellationToken)
            ?? throw new InvalidOperationException("Updated user row could not be loaded.");

        await transaction.CommitAsync(cancellationToken);
        return updated;
    }

    public async Task<SetUserProviderListResult?> SetUserProviderListAsync(
        SetUserProviderListCommand command,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(command);
        ArgumentException.ThrowIfNullOrWhiteSpace(command.SiloUserId);
        if (command.ProviderList is { AllowsNothing: true })
        {
            throw new ArgumentException("A deny-all provider list cannot be stored.", nameof(command));
        }

        await using var connection = await OpenReadyConnectionAsync(cancellationToken);
        await using var transaction = await connection.BeginTransactionAsync(IsolationLevel.Serializable, cancellationToken);

        var existing = await connection.QuerySingleOrDefaultAsync<ExistingUserRow>(
            new CommandDefinition(
                """
                SELECT u.silo_user_id  AS SiloUserId,
                       u.updated_at    AS UpdatedAt,
                       u.group_id      AS GroupId,
                       u.provider_list AS ProviderList,
                       g.provider_list AS GroupProviderList
                FROM users u
                LEFT JOIN stream_groups g ON g.id = u.group_id
                WHERE u.silo_user_id = @SiloUserId;
                """,
                new { command.SiloUserId },
                transaction: transaction,
                cancellationToken: cancellationToken));

        if (existing is null)
        {
            return null;
        }

        if (command.IfMatch is { IsRequired: true } ifMatch
            && !ifMatch.MatchesExisting(existing.UpdatedAt))
        {
            throw new StorePreconditionFailedException();
        }

        var oldUserList = ProviderList.ParseStored(existing.ProviderList);
        var groupList = ProviderList.ParseStored(existing.GroupProviderList);
        var oldEffective = ProviderList.ResolveEffective(oldUserList, groupList);
        var newEffective = ProviderList.ResolveEffective(command.ProviderList, groupList);
        var effectiveChanged = !Equals(oldEffective, newEffective);

        var now = NowIso();
        await connection.ExecuteAsync(
            new CommandDefinition(
                """
                UPDATE users
                SET provider_list    = @ProviderList,
                    revocation_epoch = revocation_epoch + @EpochDelta,
                    updated_at       = @UpdatedAt
                WHERE silo_user_id = @SiloUserId;
                """,
                new
                {
                    command.SiloUserId,
                    ProviderList = command.ProviderList?.ToJson(),
                    EpochDelta = effectiveChanged ? 1 : 0,
                    UpdatedAt = now,
                },
                transaction: transaction,
                cancellationToken: cancellationToken));

        await InsertAuditAsync(
            connection,
            transaction,
            now,
            command.Actor,
            "user.provider_list_set",
            command.SiloUserId,
            cancellationToken,
            command.ReportedActor);

        var updated = await SelectUserSummaryAsync(
            connection,
            transaction,
            command.SiloUserId,
            cancellationToken)
            ?? throw new InvalidOperationException("Updated user row could not be loaded.");

        await transaction.CommitAsync(cancellationToken);

        IReadOnlyList<string> affected = effectiveChanged ? [existing.SiloUserId] : [];
        return new SetUserProviderListResult(updated, affected);
    }

    public async Task<SetGroupProviderListResult?> SetGroupProviderListAsync(
        SetGroupProviderListCommand command,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(command);
        ArgumentException.ThrowIfNullOrWhiteSpace(command.GroupId);
        if (command.ProviderList is { AllowsNothing: true })
        {
            throw new ArgumentException("A deny-all provider list cannot be stored.", nameof(command));
        }

        var id = command.GroupId.Trim();

        await using var connection = await OpenReadyConnectionAsync(cancellationToken);
        await using var transaction = await connection.BeginTransactionAsync(IsolationLevel.Serializable, cancellationToken);

        var existing = await connection.QuerySingleOrDefaultAsync<ExistingGroupProviderListRow>(
            new CommandDefinition(
                """
                SELECT id            AS Id,
                       updated_at    AS UpdatedAt,
                       provider_list AS ProviderList
                FROM stream_groups
                WHERE id = @Id;
                """,
                new { Id = id },
                transaction: transaction,
                cancellationToken: cancellationToken));

        if (existing is null)
        {
            return null;
        }

        if (command.IfMatch is { IsRequired: true } ifMatch
            && !ifMatch.MatchesExisting(existing.UpdatedAt))
        {
            throw new StorePreconditionFailedException();
        }

        var oldGroupList = ProviderList.ParseStored(existing.ProviderList);
        var newGroupList = command.ProviderList;
        var now = NowIso();

        await connection.ExecuteAsync(
            new CommandDefinition(
                """
                UPDATE stream_groups
                SET provider_list = @ProviderList,
                    updated_at    = @UpdatedAt
                WHERE id = @Id;
                """,
                new
                {
                    Id = id,
                    ProviderList = newGroupList?.ToJson(),
                    UpdatedAt = now,
                },
                transaction: transaction,
                cancellationToken: cancellationToken));

        var affectedUserIds = new List<string>();
        if (!Equals(oldGroupList, newGroupList))
        {
            var members = await connection.QueryAsync<GroupMemberProviderListRow>(
                new CommandDefinition(
                    """
                    SELECT silo_user_id  AS SiloUserId,
                           provider_list AS ProviderList
                    FROM users
                    WHERE group_id = @Id
                    ORDER BY silo_user_id ASC;
                    """,
                    new { Id = id },
                    transaction: transaction,
                    cancellationToken: cancellationToken));

            foreach (var member in members)
            {
                var userList = ProviderList.ParseStored(member.ProviderList);
                var oldEffective = ProviderList.ResolveEffective(userList, oldGroupList);
                var newEffective = ProviderList.ResolveEffective(userList, newGroupList);
                if (!Equals(oldEffective, newEffective))
                {
                    affectedUserIds.Add(member.SiloUserId);
                }
            }

            foreach (var userId in affectedUserIds)
            {
                await connection.ExecuteAsync(
                    new CommandDefinition(
                        """
                        UPDATE users
                        SET revocation_epoch = revocation_epoch + 1,
                            updated_at       = @UpdatedAt
                        WHERE silo_user_id = @SiloUserId;
                        """,
                        new
                        {
                            SiloUserId = userId,
                            UpdatedAt = now,
                        },
                        transaction: transaction,
                        cancellationToken: cancellationToken));
            }
        }

        await InsertAuditAsync(
            connection,
            transaction,
            now,
            command.Actor,
            "group.provider_list_set",
            id,
            cancellationToken,
            command.ReportedActor);

        var summary = await SelectGroupSummaryAsync(connection, transaction, id, cancellationToken)
            ?? throw new InvalidOperationException("Updated stream group could not be loaded.");

        await transaction.CommitAsync(cancellationToken);
        return new SetGroupProviderListResult(summary, affectedUserIds);
    }

    public async Task<IReadOnlyList<StreamGroupSummary>> ListGroupsAsync(
        CancellationToken cancellationToken = default)
    {
        await using var connection = await OpenReadyConnectionAsync(cancellationToken);
        var rows = await connection.QueryAsync<StreamGroupRow>(
            new CommandDefinition(
                """
                SELECT g.id                                                          AS Id,
                       g.name                                                        AS Name,
                       g.stream_limit                                                AS StreamLimit,
                       COUNT(u.silo_user_id)                                         AS MemberCount,
                       COALESCE(SUM(CASE WHEN u.enabled <> 0 THEN 1 ELSE 0 END), 0)  AS EnabledMemberCount,
                       g.created_at                                                  AS CreatedAt,
                       g.updated_at                                                  AS UpdatedAt,
                       g.provider_list                                               AS ProviderList
                FROM stream_groups g
                LEFT JOIN users u ON u.group_id = g.id
                GROUP BY g.id, g.name, g.stream_limit, g.created_at, g.updated_at, g.provider_list
                ORDER BY g.name ASC, g.id ASC;
                """,
                cancellationToken: cancellationToken));

        return rows.Select(MapGroupSummary).ToList();
    }

    public async Task<StreamGroupSummary?> FindGroupAsync(
        string groupId,
        CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(groupId))
        {
            return null;
        }

        await using var connection = await OpenReadyConnectionAsync(cancellationToken);
        return await SelectGroupSummaryAsync(connection, transaction: null, groupId.Trim(), cancellationToken);
    }

    public async Task<StreamGroupSummary> CreateGroupAsync(
        CreateStreamGroupCommand command,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(command);
        ArgumentException.ThrowIfNullOrWhiteSpace(command.Name);

        var now = NowIso();
        var id = Guid.NewGuid().ToString("N");
        var name = command.Name.Trim();

        await using var connection = await OpenReadyConnectionAsync(cancellationToken);
        await using var transaction = await connection.BeginTransactionAsync(IsolationLevel.Serializable, cancellationToken);

        try
        {
            await connection.ExecuteAsync(
                new CommandDefinition(
                    """
                    INSERT INTO stream_groups (id, name, stream_limit, created_at, updated_at)
                    VALUES (@Id, @Name, @StreamLimit, @CreatedAt, @UpdatedAt);
                    """,
                    new
                    {
                        Id = id,
                        Name = name,
                        command.StreamLimit,
                        CreatedAt = now,
                        UpdatedAt = now,
                    },
                    transaction: transaction,
                    cancellationToken: cancellationToken));
        }
        catch (SqliteException ex) when (IsUniqueViolation(ex))
        {
            throw new StoreGroupNameTakenException();
        }

        await InsertAuditAsync(
            connection,
            transaction,
            now,
            command.Actor,
            "group.create",
            id,
            cancellationToken,
            command.ReportedActor);

        await transaction.CommitAsync(cancellationToken);

        return new StreamGroupSummary(
            id,
            name,
            command.StreamLimit,
            MemberCount: 0,
            EnabledMemberCount: 0,
            CreatedAt: now,
            UpdatedAt: now);
    }

    public async Task<StreamGroupSummary?> UpdateGroupAsync(
        UpdateStreamGroupCommand command,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(command);
        ArgumentException.ThrowIfNullOrWhiteSpace(command.Id);
        ArgumentException.ThrowIfNullOrWhiteSpace(command.Name);

        var id = command.Id.Trim();
        var name = command.Name.Trim();
        var now = NowIso();

        await using var connection = await OpenReadyConnectionAsync(cancellationToken);
        await using var transaction = await connection.BeginTransactionAsync(IsolationLevel.Serializable, cancellationToken);

        int affected;
        try
        {
            affected = await connection.ExecuteAsync(
                new CommandDefinition(
                    """
                    UPDATE stream_groups
                    SET name         = @Name,
                        stream_limit = @StreamLimit,
                        updated_at   = @UpdatedAt
                    WHERE id = @Id;
                    """,
                    new
                    {
                        Id = id,
                        Name = name,
                        command.StreamLimit,
                        UpdatedAt = now,
                    },
                    transaction: transaction,
                    cancellationToken: cancellationToken));
        }
        catch (SqliteException ex) when (IsUniqueViolation(ex))
        {
            throw new StoreGroupNameTakenException();
        }

        if (affected == 0)
        {
            return null;
        }

        await InsertAuditAsync(
            connection,
            transaction,
            now,
            command.Actor,
            "group.update",
            id,
            cancellationToken,
            command.ReportedActor);

        var summary = await SelectGroupSummaryAsync(connection, transaction, id, cancellationToken)
            ?? throw new InvalidOperationException("Updated stream group could not be loaded.");

        await transaction.CommitAsync(cancellationToken);
        return summary;
    }

    public async Task<bool> DeleteGroupAsync(
        string groupId,
        string actor,
        string? reportedActor = null,
        CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(groupId))
        {
            return false;
        }

        var id = groupId.Trim();
        var now = NowIso();

        await using var connection = await OpenReadyConnectionAsync(cancellationToken);
        await using var transaction = await connection.BeginTransactionAsync(IsolationLevel.Serializable, cancellationToken);

        int affected;
        try
        {
            affected = await connection.ExecuteAsync(
                new CommandDefinition(
                    "DELETE FROM stream_groups WHERE id = @Id;",
                    new { Id = id },
                    transaction: transaction,
                    cancellationToken: cancellationToken));
        }
        catch (SqliteException ex) when (IsForeignKeyViolation(ex))
        {
            throw new StoreGroupInUseException();
        }

        if (affected == 0)
        {
            return false;
        }

        await InsertAuditAsync(
            connection,
            transaction,
            now,
            actor,
            "group.delete",
            id,
            cancellationToken,
            reportedActor);

        await transaction.CommitAsync(cancellationToken);
        return true;
    }

    public async Task<GatewaySettings> GetSettingsAsync(
        CancellationToken cancellationToken = default)
    {
        await using var connection = await OpenReadyConnectionAsync(cancellationToken);
        var row = await connection.QuerySingleOrDefaultAsync<GatewaySettingsRow>(
            new CommandDefinition(
                """
                SELECT auto_enable                    AS AutoEnable,
                       default_stream_limit           AS DefaultStreamLimit,
                       default_backend_id             AS DefaultBackendId,
                       default_group_id               AS DefaultGroupId,
                       auto_enable_after_silo_user_id AS AutoEnableAfterSiloUserId,
                       updated_at                     AS UpdatedAt
                FROM gateway_settings
                WHERE id = 1;
                """,
                cancellationToken: cancellationToken));

        return row is null
            ? new GatewaySettings(false, 1, null, null, 0, NowIso())
            : MapSettings(row);
    }

    public async Task<GatewaySettings> UpdateSettingsAsync(
        UpdateGatewaySettingsCommand command,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(command);

        var now = NowIso();
        var defaultBackendId = string.IsNullOrWhiteSpace(command.DefaultBackendId)
            ? null
            : command.DefaultBackendId.Trim();
        var defaultGroupId = NormalizeNullableGroupId(command.DefaultGroupId);

        await using var connection = await OpenReadyConnectionAsync(cancellationToken);
        await using var transaction = await connection.BeginTransactionAsync(IsolationLevel.Serializable, cancellationToken);

        try
        {
            await connection.ExecuteAsync(
                new CommandDefinition(
                    """
                    INSERT INTO gateway_settings (
                        id,
                        auto_enable,
                        default_stream_limit,
                        default_backend_id,
                        default_group_id,
                        auto_enable_after_silo_user_id,
                        updated_at)
                    VALUES (
                        1,
                        @AutoEnable,
                        @DefaultStreamLimit,
                        @DefaultBackendId,
                        @DefaultGroupId,
                        @AutoEnableAfterSiloUserId,
                        @UpdatedAt)
                    ON CONFLICT(id) DO UPDATE SET
                        auto_enable                    = excluded.auto_enable,
                        default_stream_limit           = excluded.default_stream_limit,
                        default_backend_id             = excluded.default_backend_id,
                        default_group_id               = excluded.default_group_id,
                        auto_enable_after_silo_user_id = excluded.auto_enable_after_silo_user_id,
                        updated_at                     = excluded.updated_at;
                    """,
                    new
                    {
                        AutoEnable = command.AutoEnable ? 1 : 0,
                        command.DefaultStreamLimit,
                        DefaultBackendId = defaultBackendId,
                        DefaultGroupId = defaultGroupId,
                        command.AutoEnableAfterSiloUserId,
                        UpdatedAt = now,
                    },
                    transaction: transaction,
                    cancellationToken: cancellationToken));
        }
        catch (SqliteException ex) when (IsForeignKeyViolation(ex))
        {
            throw new StoreGroupNotFoundException();
        }

        await InsertAuditAsync(
            connection,
            transaction,
            now,
            command.Actor,
            "settings.update",
            "gateway_settings",
            cancellationToken,
            command.ReportedActor);

        await transaction.CommitAsync(cancellationToken);

        return new GatewaySettings(
            command.AutoEnable,
            command.DefaultStreamLimit,
            defaultBackendId,
            defaultGroupId,
            command.AutoEnableAfterSiloUserId,
            now);
    }

    private static async Task<StoredUserSummary?> SelectUserSummaryAsync(
        SqliteConnection connection,
        DbTransaction? transaction,
        string siloUserId,
        CancellationToken cancellationToken)
    {
        var row = await connection.QuerySingleOrDefaultAsync<UserSummaryRow>(
            new CommandDefinition(
                """
                SELECT u.silo_user_id         AS SiloUserId,
                       u.username             AS Username,
                       u.enabled              AS Enabled,
                       u.backend_id           AS BackendId,
                       u.dispatcharr_user_id  AS DispatcharrUserId,
                       u.dispatcharr_username AS DispatcharrUsername,
                       CASE WHEN u.api_key_enc IS NOT NULL AND u.xc_password_enc IS NOT NULL THEN 1 ELSE 0 END AS HasCredentials,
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
                WHERE u.silo_user_id = @SiloUserId;
                """,
                new { SiloUserId = siloUserId },
                transaction: transaction,
                cancellationToken: cancellationToken));

        return row is null ? null : MapSummary(row);
    }

    private static async Task<StreamGroupSummary?> SelectGroupSummaryAsync(
        SqliteConnection connection,
        DbTransaction? transaction,
        string groupId,
        CancellationToken cancellationToken)
    {
        var row = await connection.QuerySingleOrDefaultAsync<StreamGroupRow>(
            new CommandDefinition(
                """
                SELECT g.id                                                          AS Id,
                       g.name                                                        AS Name,
                       g.stream_limit                                                AS StreamLimit,
                       COUNT(u.silo_user_id)                                         AS MemberCount,
                       COALESCE(SUM(CASE WHEN u.enabled <> 0 THEN 1 ELSE 0 END), 0)  AS EnabledMemberCount,
                       g.created_at                                                  AS CreatedAt,
                       g.updated_at                                                  AS UpdatedAt,
                       g.provider_list                                               AS ProviderList
                FROM stream_groups g
                LEFT JOIN users u ON u.group_id = g.id
                WHERE g.id = @Id
                GROUP BY g.id, g.name, g.stream_limit, g.created_at, g.updated_at, g.provider_list;
                """,
                new { Id = groupId },
                transaction: transaction,
                cancellationToken: cancellationToken));

        return row is null ? null : MapGroupSummary(row);
    }

    private static async Task<bool> DoesGroupChangeAlterEffectiveProviderListAsync(
        SqliteConnection connection,
        DbTransaction transaction,
        ExistingUserRow? existing,
        string? targetGroupId,
        CancellationToken cancellationToken)
    {
        if (existing is null
            || string.Equals(existing.GroupId, targetGroupId, StringComparison.Ordinal))
        {
            return false;
        }

        if (ProviderList.ParseStored(existing.ProviderList) is not null)
        {
            return false;
        }

        var oldGroupList = ProviderList.ParseStored(existing.GroupProviderList);
        var newGroupList = await SelectGroupProviderListAsync(
            connection,
            transaction,
            targetGroupId,
            cancellationToken);

        return !Equals(oldGroupList, newGroupList);
    }

    private static async Task<ProviderList?> SelectGroupProviderListAsync(
        SqliteConnection connection,
        DbTransaction transaction,
        string? groupId,
        CancellationToken cancellationToken)
    {
        if (groupId is null)
        {
            return null;
        }

        var raw = await connection.QuerySingleOrDefaultAsync<string?>(
            new CommandDefinition(
                "SELECT provider_list FROM stream_groups WHERE id = @Id;",
                new { Id = groupId },
                transaction: transaction,
                cancellationToken: cancellationToken));

        return ProviderList.ParseStored(raw);
    }

    private static string? NormalizeNullableGroupId(string? groupId) =>
        string.IsNullOrWhiteSpace(groupId) ? null : groupId.Trim();

    private static bool IsForeignKeyViolation(SqliteException ex) =>
        ex.SqliteExtendedErrorCode == 787
        || (ex.SqliteErrorCode == 19
            && ex.Message.Contains("FOREIGN KEY constraint failed", StringComparison.OrdinalIgnoreCase));

    private static bool IsUniqueViolation(SqliteException ex) =>
        ex.SqliteExtendedErrorCode is 2067 or 1555
        || (ex.SqliteErrorCode == 19
            && ex.Message.Contains("UNIQUE constraint failed", StringComparison.OrdinalIgnoreCase));

    private static StreamGroupSummary MapGroupSummary(StreamGroupRow row) =>
        new(
            row.Id,
            row.Name,
            row.StreamLimit,
            checked((int)row.MemberCount),
            checked((int)row.EnabledMemberCount),
            row.CreatedAt,
            row.UpdatedAt,
            ProviderList.ParseStored(row.ProviderList));

    private static GatewaySettings MapSettings(GatewaySettingsRow row) =>
        new(
            row.AutoEnable != 0,
            row.DefaultStreamLimit,
            row.DefaultBackendId,
            row.DefaultGroupId,
            row.AutoEnableAfterSiloUserId,
            row.UpdatedAt);

    private sealed class StreamGroupRow
    {
        public string Id { get; init; } = string.Empty;
        public string Name { get; init; } = string.Empty;
        public int StreamLimit { get; init; }
        public long MemberCount { get; init; }
        public long EnabledMemberCount { get; init; }
        public string CreatedAt { get; init; } = string.Empty;
        public string UpdatedAt { get; init; } = string.Empty;
        public string? ProviderList { get; init; }
    }

    private sealed class ExistingGroupProviderListRow
    {
        public string Id { get; init; } = string.Empty;
        public string UpdatedAt { get; init; } = string.Empty;
        public string? ProviderList { get; init; }
    }

    private sealed class GroupMemberProviderListRow
    {
        public string SiloUserId { get; init; } = string.Empty;
        public string? ProviderList { get; init; }
    }

    private sealed class GatewaySettingsRow
    {
        public long AutoEnable { get; init; }
        public int DefaultStreamLimit { get; init; }
        public string? DefaultBackendId { get; init; }
        public string? DefaultGroupId { get; init; }
        public long AutoEnableAfterSiloUserId { get; init; }
        public string UpdatedAt { get; init; } = string.Empty;
    }
}
