// SPDX-License-Identifier: AGPL-3.0-or-later
using System.Collections.Concurrent;
using System.Data;
using System.Globalization;
using System.Reflection;
using System.Security.Cryptography;
using Dapper;
using Grainwave.LiveGateway.Auth;
using Grainwave.LiveGateway.Backends;
using Grainwave.LiveGateway.Catalog;
using Grainwave.LiveGateway.Configuration;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Options;

namespace Grainwave.LiveGateway.Storage;

/// <summary>
/// SQLite persistence backed by embedded, ordered SQL migrations and AES-256-GCM secret
/// encryption for per-user Dispatcharr credentials.
/// </summary>
public sealed partial class SqliteStore : IGatewayStore, IUserSyncStore, IRecordingOwnerStore, ISportsTeamStore, ISportsChannelOverridePersistence, IChannelGroupLayoutStore, IProviderCopyStore, IUserProviderSyncStore, IDisposable
{
    private const string MigrationResourcePrefix = "Grainwave.LiveGateway.Storage.Migrations.";

    private static readonly ConcurrentDictionary<string, SemaphoreSlim> InitLocks =
        new(StringComparer.OrdinalIgnoreCase);

    private readonly SecretProtector _protector;
    private readonly TimeProvider _clock;
    private readonly string _connectionString;
    private readonly SemaphoreSlim _initLock;
    private volatile bool _initialized;
    private bool _disposed;

    static SqliteStore()
    {
        SqlMapper.Settings.ApplyNullValues = true;
    }

    [ActivatorUtilitiesConstructor]
    public SqliteStore(
        IOptions<GatewayOptions> options,
        SecretProtector protector,
        TimeProvider clock)
        : this(Path.Combine(options.Value.DataDir, "grainwave.db"), protector, clock)
    {
    }

    internal SqliteStore(string databasePath, SecretProtector protector, TimeProvider clock)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(databasePath);

        DatabasePath = Path.GetFullPath(databasePath);
        _protector = protector ?? throw new ArgumentNullException(nameof(protector));
        _clock = clock ?? throw new ArgumentNullException(nameof(clock));

        var builder = new SqliteConnectionStringBuilder
        {
            DataSource = DatabasePath,
            Mode = SqliteOpenMode.ReadWriteCreate,
            Pooling = true,
        };
        _connectionString = builder.ToString();
        _initLock = InitLocks.GetOrAdd(DatabasePath, _ => new SemaphoreSlim(1, 1));
    }

    public string DatabasePath { get; }

    public async Task InitializeAsync(CancellationToken cancellationToken = default)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);

        if (_initialized)
        {
            return;
        }

        await _initLock.WaitAsync(cancellationToken);
        try
        {
            if (_initialized)
            {
                return;
            }

            var directory = Path.GetDirectoryName(DatabasePath);
            if (!string.IsNullOrEmpty(directory))
            {
                Directory.CreateDirectory(directory);
            }

            await using var connection = new SqliteConnection(_connectionString);
            await connection.OpenAsync(cancellationToken);
            await ConfigureConnectionAsync(connection, enableWal: true, cancellationToken);

            await connection.ExecuteAsync(
                new CommandDefinition(
                    """
                    CREATE TABLE IF NOT EXISTS schema_migrations (
                        id         TEXT PRIMARY KEY,
                        applied_at TEXT NOT NULL
                    );
                    """,
                    cancellationToken: cancellationToken));

            var applied = (await connection.QueryAsync<string>(
                    new CommandDefinition(
                        "SELECT id FROM schema_migrations;",
                        cancellationToken: cancellationToken)))
                .ToHashSet(StringComparer.Ordinal);

            foreach (var migration in LoadMigrations())
            {
                if (applied.Contains(migration.Id))
                {
                    continue;
                }

                await using var transaction = await connection.BeginTransactionAsync(cancellationToken);
                await connection.ExecuteAsync(
                    new CommandDefinition(migration.Sql, transaction: transaction, cancellationToken: cancellationToken));

                await connection.ExecuteAsync(
                    new CommandDefinition(
                        "INSERT INTO schema_migrations (id, applied_at) VALUES (@Id, @AppliedAt);",
                        new { Id = migration.Id, AppliedAt = NowIso() },
                        transaction: transaction,
                        cancellationToken: cancellationToken));

                await transaction.CommitAsync(cancellationToken);
            }

            await LoadChannelGroupLayoutsCacheAsync(connection, cancellationToken);
            _initialized = true;
        }
        finally
        {
            _initLock.Release();
        }
    }

    public async Task<LiveTvUser?> FindAsync(
        string siloUserId,
        CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(siloUserId))
        {
            return null;
        }

        await using var connection = await OpenReadyConnectionAsync(cancellationToken);
        var row = await connection.QuerySingleOrDefaultAsync<UserAuthRow>(
            new CommandDefinition(
                """
                SELECT u.silo_user_id AS SiloUserId,
                       u.username     AS Username,
                       CASE
                           WHEN u.enabled <> 0
                            AND NOT EXISTS (
                                SELECT 1
                                FROM pending_auth_revocations par
                                WHERE par.silo_user_id = u.silo_user_id
                            )
                            AND NOT EXISTS (
                                SELECT 1
                                FROM pending_backend_revocations pbr
                                WHERE pbr.silo_user_id = u.silo_user_id
                            )
                           THEN 1
                           ELSE 0
                       END            AS Enabled,
                       u.backend_id   AS BackendId,
                       u.stream_limit  AS StreamLimit,
                       u.group_id      AS GroupId,
                       g.stream_limit  AS GroupLimit,
                       u.provider_list AS ProviderList,
                       g.provider_list AS GroupProviderList
                FROM users u
                LEFT JOIN stream_groups g ON g.id = u.group_id
                WHERE u.silo_user_id = @SiloUserId;
                """,
                new { SiloUserId = siloUserId },
                cancellationToken: cancellationToken));

        return row is null
            ? null
            : new LiveTvUser(
                row.SiloUserId,
                row.Username,
                row.Enabled != 0,
                row.BackendId,
                row.StreamLimit,
                row.GroupId,
                row.GroupLimit,
                ProviderList.ResolveEffective(
                    ProviderList.ParseStored(row.ProviderList),
                    ProviderList.ParseStored(row.GroupProviderList)));
    }

    public async Task<bool> BackfillUsernameAsync(
        string siloUserId,
        string username,
        CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(siloUserId) || string.IsNullOrWhiteSpace(username))
        {
            return false;
        }

        await using var connection = await OpenReadyConnectionAsync(cancellationToken);
        var affected = await connection.ExecuteAsync(
            new CommandDefinition(
                """
                UPDATE users
                SET username = @Username
                WHERE silo_user_id = @SiloUserId
                  AND trim(username) = '';
                """,
                new
                {
                    SiloUserId = siloUserId,
                    Username = username.Trim(),
                },
                cancellationToken: cancellationToken));

        return affected > 0;
    }

    public async Task<IReadOnlyList<StoredUserSummary>> ListUsersAsync(
        CancellationToken cancellationToken = default)
    {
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
                ORDER BY u.created_at ASC, u.silo_user_id ASC;
                """,
                cancellationToken: cancellationToken));

        return rows.Select(MapSummary).ToList();
    }

    public async Task<StoredUserSummary?> FindUserAsync(
        string siloUserId,
        CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(siloUserId))
        {
            return null;
        }

        await using var connection = await OpenReadyConnectionAsync(cancellationToken);
        return await SelectUserSummaryAsync(connection, transaction: null, siloUserId, cancellationToken);
    }

    public async Task<StoredUserSecrets?> GetUserSecretsAsync(
        string siloUserId,
        CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(siloUserId))
        {
            return null;
        }

        await using var connection = await OpenReadyConnectionAsync(cancellationToken);
        var row = await connection.QuerySingleOrDefaultAsync<UserSecretsRow>(
            new CommandDefinition(
                """
                SELECT silo_user_id         AS SiloUserId,
                       dispatcharr_user_id  AS DispatcharrUserId,
                       dispatcharr_username AS DispatcharrUsername,
                       api_key_enc          AS ApiKeyEnc,
                       xc_password_enc      AS XcPasswordEnc
                FROM users
                WHERE silo_user_id = @SiloUserId;
                """,
                new { SiloUserId = siloUserId },
                cancellationToken: cancellationToken));

        if (row is null)
        {
            return null;
        }

        var apiKey = row.ApiKeyEnc is null
            ? null
            : _protector.Unprotect(row.ApiKeyEnc, SecretAad(siloUserId, "api_key"));
        var xcPassword = row.XcPasswordEnc is null
            ? null
            : _protector.Unprotect(row.XcPasswordEnc, SecretAad(siloUserId, "xc_password"));

        return new StoredUserSecrets(
            row.SiloUserId,
            row.DispatcharrUserId,
            row.DispatcharrUsername,
            apiKey,
            xcPassword);
    }

    public async Task<StoredUserSummary> UpsertEnabledUserAsync(
        UpsertEnabledUserCommand command,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(command);
        ArgumentException.ThrowIfNullOrWhiteSpace(command.SiloUserId);
        ArgumentException.ThrowIfNullOrWhiteSpace(command.BackendId);
        ArgumentException.ThrowIfNullOrWhiteSpace(command.DispatcharrUsername);

        await using var connection = await OpenReadyConnectionAsync(cancellationToken);
        await using var transaction = await connection.BeginTransactionAsync(IsolationLevel.Serializable, cancellationToken);

        var existing = await connection.QuerySingleOrDefaultAsync<ExistingUserRow>(
            new CommandDefinition(
                """
                SELECT u.silo_user_id         AS SiloUserId,
                       u.username             AS Username,
                       u.enabled              AS Enabled,
                       u.backend_id           AS BackendId,
                       u.dispatcharr_user_id  AS DispatcharrUserId,
                       u.dispatcharr_username AS DispatcharrUsername,
                       u.api_key_enc          AS ApiKeyEnc,
                       u.xc_password_enc      AS XcPasswordEnc,
                       u.stream_limit         AS StreamLimit,
                       u.revocation_epoch     AS RevocationEpoch,
                       u.created_at           AS CreatedAt,
                       u.updated_at           AS UpdatedAt,
                       u.group_id             AS GroupId,
                       u.provider_list        AS ProviderList,
                       g.provider_list        AS GroupProviderList
                FROM users u
                LEFT JOIN stream_groups g ON g.id = u.group_id
                WHERE u.silo_user_id = @SiloUserId;
                """,
                new { command.SiloUserId },
                transaction: transaction,
                cancellationToken: cancellationToken));

        if (command.IfMatch is { IsRequired: true } ifMatch
            && !ifMatch.MatchesExisting(existing?.UpdatedAt))
        {
            throw new StorePreconditionFailedException();
        }

        if (command.InsertOnly && existing is not null)
        {
            throw new StoreUserAlreadyExistsException();
        }

        var effectiveGroupId = command.UpdateGroupId
            ? NormalizeNullableGroupId(command.GroupId)
            : existing?.GroupId;
        var groupChanged = command.UpdateGroupId
            && !string.Equals(existing?.GroupId, effectiveGroupId, StringComparison.Ordinal);
        var effectiveListChanged = groupChanged
            && await DoesGroupChangeAlterEffectiveProviderListAsync(
                connection,
                transaction,
                existing,
                effectiveGroupId,
                cancellationToken);

        if (command.MetadataOnly)
        {
            if (existing is not { Enabled: 1 }
                || !string.Equals(existing.BackendId, command.BackendId, StringComparison.Ordinal)
                || existing.ApiKeyEnc is null
                || existing.XcPasswordEnc is null
                || existing.DispatcharrUserId is not int existingDispatcharrUserId
                || string.IsNullOrWhiteSpace(existing.DispatcharrUsername))
            {
                throw new InvalidOperationException(
                    "Metadata-only update requires an existing enabled user with stored credentials on the same backend.");
            }

            var metadataNow = NowIso();
            var metadataUsername = ResolveUsername(command.Username, existing.Username);

            try
            {
                await connection.ExecuteAsync(
                    new CommandDefinition(
                        """
                        UPDATE users
                        SET username         = @Username,
                            stream_limit     = @StreamLimit,
                            group_id         = @GroupId,
                            revocation_epoch = revocation_epoch + @EpochDelta,
                            updated_at       = @UpdatedAt
                        WHERE silo_user_id = @SiloUserId;
                        """,
                        new
                        {
                            command.SiloUserId,
                            Username = metadataUsername,
                            command.StreamLimit,
                            GroupId = effectiveGroupId,
                            EpochDelta = effectiveListChanged ? 1 : 0,
                            UpdatedAt = metadataNow,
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
                metadataNow,
                command.Actor,
                "user.update",
                command.SiloUserId,
                cancellationToken,
                command.ReportedActor);

            if (groupChanged)
            {
                await InsertAuditAsync(
                    connection,
                    transaction,
                    metadataNow,
                    command.Actor,
                    "user.group_set",
                    command.SiloUserId,
                    cancellationToken,
                    command.ReportedActor);
            }

            var metadataSummary = await SelectUserSummaryAsync(
                connection,
                transaction,
                command.SiloUserId,
                cancellationToken)
                ?? throw new InvalidOperationException("Updated user row could not be loaded.");

            await transaction.CommitAsync(cancellationToken);

            return metadataSummary;
        }

        var apiKeyEnc = command.ApiKey is not null
            ? _protector.Protect(command.ApiKey, SecretAad(command.SiloUserId, "api_key"))
            : existing?.ApiKeyEnc;
        var xcPasswordEnc = command.XcPassword is not null
            ? _protector.Protect(command.XcPassword, SecretAad(command.SiloUserId, "xc_password"))
            : existing?.XcPasswordEnc;

        if (apiKeyEnc is null || xcPasswordEnc is null)
        {
            throw new CryptographicException(
                "Enabling a user requires provisioned Dispatcharr API key and XC password.");
        }

        var now = NowIso();
        var createdAt = existing?.CreatedAt ?? now;
        var backendChanged = existing is { Enabled: 1 }
            && !string.IsNullOrWhiteSpace(existing.BackendId)
            && !string.Equals(existing.BackendId, command.BackendId, StringComparison.Ordinal);
        var epoch = existing is null
            ? 0
            : existing.RevocationEpoch + (effectiveListChanged || backendChanged ? 1 : 0);
        var effectiveUsername = ResolveUsername(command.Username, existing?.Username);
        var action = command.AuditAction ?? (existing is { Enabled: 1 } ? "user.update" : "user.enable");

        try
        {
            await connection.ExecuteAsync(
                new CommandDefinition(
                    """
                    INSERT INTO users (
                        silo_user_id,
                        username,
                        enabled,
                        backend_id,
                        dispatcharr_user_id,
                        dispatcharr_username,
                        api_key_enc,
                        xc_password_enc,
                        stream_limit,
                        revocation_epoch,
                        created_at,
                        updated_at,
                        group_id,
                        synced_provider_list)
                    VALUES (
                        @SiloUserId,
                        @Username,
                        1,
                        @BackendId,
                        @DispatcharrUserId,
                        @DispatcharrUsername,
                        @ApiKeyEnc,
                        @XcPasswordEnc,
                        @StreamLimit,
                        @RevocationEpoch,
                        @CreatedAt,
                        @UpdatedAt,
                        @GroupId,
                        @SyncedProviderList)
                    ON CONFLICT(silo_user_id) DO UPDATE SET
                        username             = excluded.username,
                        enabled              = 1,
                        backend_id           = excluded.backend_id,
                        dispatcharr_user_id  = excluded.dispatcharr_user_id,
                        dispatcharr_username = excluded.dispatcharr_username,
                        api_key_enc          = excluded.api_key_enc,
                        xc_password_enc      = excluded.xc_password_enc,
                        stream_limit         = excluded.stream_limit,
                        revocation_epoch     = excluded.revocation_epoch,
                        updated_at           = excluded.updated_at,
                        group_id             = excluded.group_id,
                        synced_provider_list = excluded.synced_provider_list;
                    """,
                    new
                    {
                        command.SiloUserId,
                        Username = effectiveUsername,
                        command.BackendId,
                        command.DispatcharrUserId,
                        command.DispatcharrUsername,
                        ApiKeyEnc = apiKeyEnc,
                        XcPasswordEnc = xcPasswordEnc,
                        command.StreamLimit,
                        RevocationEpoch = epoch,
                        CreatedAt = createdAt,
                        UpdatedAt = now,
                        GroupId = effectiveGroupId,
                        SyncedProviderList = FormatSyncedProviderList(command.SyncedProviderList),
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
            action,
            command.SiloUserId,
            cancellationToken,
            command.ReportedActor);

        if (groupChanged && !command.InsertOnly)
        {
            await InsertAuditAsync(
                connection,
                transaction,
                now,
                command.Actor,
                "user.group_set",
                command.SiloUserId,
                cancellationToken,
                command.ReportedActor);
        }

        await DeletePendingBackendRevocationAsync(
            connection,
            transaction,
            command.SiloUserId,
            command.BackendId,
            cancellationToken);

        await DeletePendingAuthRevocationAsync(
            connection,
            transaction,
            command.SiloUserId,
            cancellationToken);

        var summary = await SelectUserSummaryAsync(
            connection,
            transaction,
            command.SiloUserId,
            cancellationToken)
            ?? throw new InvalidOperationException("Updated user row could not be loaded.");

        await transaction.CommitAsync(cancellationToken);

        return summary;
    }

    public async Task<DisableUserResult> DisableUserAsync(
        DisableUserCommand command,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(command);
        ArgumentException.ThrowIfNullOrWhiteSpace(command.SiloUserId);

        await using var connection = await OpenReadyConnectionAsync(cancellationToken);
        await using var transaction = await connection.BeginTransactionAsync(IsolationLevel.Serializable, cancellationToken);

        var existing = await connection.QuerySingleOrDefaultAsync<ExistingUserRow>(
            new CommandDefinition(
                """
                SELECT u.silo_user_id         AS SiloUserId,
                       u.username             AS Username,
                       u.enabled              AS Enabled,
                       u.backend_id           AS BackendId,
                       u.dispatcharr_user_id  AS DispatcharrUserId,
                       u.dispatcharr_username AS DispatcharrUsername,
                       u.api_key_enc          AS ApiKeyEnc,
                       u.xc_password_enc      AS XcPasswordEnc,
                       u.stream_limit         AS StreamLimit,
                       u.revocation_epoch     AS RevocationEpoch,
                       u.created_at           AS CreatedAt,
                       u.updated_at           AS UpdatedAt,
                       u.group_id             AS GroupId,
                       u.provider_list        AS ProviderList,
                       g.provider_list        AS GroupProviderList
                FROM users u
                LEFT JOIN stream_groups g ON g.id = u.group_id
                WHERE u.silo_user_id = @SiloUserId;
                """,
                new { command.SiloUserId },
                transaction: transaction,
                cancellationToken: cancellationToken));

        if (command.IfMatch is { IsRequired: true } ifMatch
            && !ifMatch.MatchesExisting(existing?.UpdatedAt))
        {
            throw new StorePreconditionFailedException();
        }

        var now = NowIso();
        var createdAt = existing?.CreatedAt ?? now;
        var wasEnabled = existing is { Enabled: 1 };
        var effectiveUsername = ResolveUsername(command.Username, existing?.Username);
        // Preserve existing backend identity across disable/retry so a changed requested
        // backendId cannot overwrite the backend holding active remote credentials.
        var effectiveBackendId = !string.IsNullOrWhiteSpace(existing?.BackendId)
            ? existing.BackendId
            : command.BackendId?.Trim() ?? string.Empty;
        var effectiveStreamLimit = command.StreamLimit ?? existing?.StreamLimit ?? 1;
        var effectiveGroupId = command.UpdateGroupId
            ? NormalizeNullableGroupId(command.GroupId)
            : existing?.GroupId;
        var groupChanged = command.UpdateGroupId
            && !string.Equals(existing?.GroupId, effectiveGroupId, StringComparison.Ordinal);
        var effectiveListChanged = groupChanged
            && await DoesGroupChangeAlterEffectiveProviderListAsync(
                connection,
                transaction,
                existing,
                effectiveGroupId,
                cancellationToken);
        var newEpoch = existing is null
            ? 0
            : existing.RevocationEpoch + (wasEnabled || effectiveListChanged ? 1 : 0);

        try
        {
            await connection.ExecuteAsync(
                new CommandDefinition(
                    """
                    INSERT INTO users (
                        silo_user_id,
                        username,
                        enabled,
                        backend_id,
                        dispatcharr_user_id,
                        dispatcharr_username,
                        api_key_enc,
                        xc_password_enc,
                        stream_limit,
                        revocation_epoch,
                        created_at,
                        updated_at,
                        group_id)
                    VALUES (
                        @SiloUserId,
                        @Username,
                        0,
                        @BackendId,
                        @DispatcharrUserId,
                        @DispatcharrUsername,
                        NULL,
                        NULL,
                        @StreamLimit,
                        @RevocationEpoch,
                        @CreatedAt,
                        @UpdatedAt,
                        @GroupId)
                    ON CONFLICT(silo_user_id) DO UPDATE SET
                        username         = excluded.username,
                        enabled          = 0,
                        backend_id       = excluded.backend_id,
                        api_key_enc      = NULL,
                        xc_password_enc  = NULL,
                        stream_limit     = excluded.stream_limit,
                        revocation_epoch = excluded.revocation_epoch,
                        updated_at       = excluded.updated_at,
                        group_id         = excluded.group_id;
                    """,
                    new
                    {
                        command.SiloUserId,
                        Username = effectiveUsername,
                        BackendId = effectiveBackendId,
                        DispatcharrUserId = existing?.DispatcharrUserId,
                        DispatcharrUsername = existing?.DispatcharrUsername,
                        StreamLimit = effectiveStreamLimit,
                        RevocationEpoch = newEpoch,
                        CreatedAt = createdAt,
                        UpdatedAt = now,
                        GroupId = effectiveGroupId,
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
            wasEnabled ? "user.disable" : "user.upsert_disabled",
            command.SiloUserId,
            cancellationToken,
            command.ReportedActor);

        if (groupChanged)
        {
            await InsertAuditAsync(
                connection,
                transaction,
                now,
                command.Actor,
                "user.group_set",
                command.SiloUserId,
                cancellationToken,
                command.ReportedActor);
        }

        if (!command.SkipPendingRevocation
            && (wasEnabled || existing?.ApiKeyEnc is not null || existing?.XcPasswordEnc is not null)
            && existing?.DispatcharrUserId is int previousDispatcharrUserId
            && !string.IsNullOrWhiteSpace(existing.BackendId))
        {
            await UpsertPendingBackendRevocationAsync(
                connection,
                transaction,
                command.SiloUserId,
                existing.BackendId,
                previousDispatcharrUserId,
                existing.DispatcharrUsername,
                now,
                cancellationToken);
        }

        await DeletePendingAuthRevocationAsync(
            connection,
            transaction,
            command.SiloUserId,
            cancellationToken);

        var summary = await SelectUserSummaryAsync(
            connection,
            transaction,
            command.SiloUserId,
            cancellationToken)
            ?? throw new InvalidOperationException("Updated user row could not be loaded.");

        await transaction.CommitAsync(cancellationToken);

        return new DisableUserResult(
            summary,
            existing?.DispatcharrUserId,
            existing?.DispatcharrUsername,
            existing?.BackendId,
            wasEnabled);
    }

    public async Task<int?> GetRevocationEpochAsync(
        string siloUserId,
        CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(siloUserId))
        {
            return null;
        }

        await using var connection = await OpenReadyConnectionAsync(cancellationToken);
        return await connection.QuerySingleOrDefaultAsync<int?>(
            new CommandDefinition(
                "SELECT revocation_epoch FROM users WHERE silo_user_id = @SiloUserId;",
                new { SiloUserId = siloUserId },
                cancellationToken: cancellationToken));
    }

    public async Task<IReadOnlyList<PendingBackendRevocation>> ListPendingBackendRevocationsAsync(
        string siloUserId,
        CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(siloUserId))
        {
            return [];
        }

        await using var connection = await OpenReadyConnectionAsync(cancellationToken);
        var rows = await connection.QueryAsync<PendingBackendRevocationRow>(
            new CommandDefinition(
                """
                SELECT silo_user_id         AS SiloUserId,
                       backend_id           AS BackendId,
                       dispatcharr_user_id  AS DispatcharrUserId,
                       dispatcharr_username AS DispatcharrUsername,
                       created_at           AS CreatedAt,
                       updated_at           AS UpdatedAt
                FROM pending_backend_revocations
                WHERE silo_user_id = @SiloUserId
                ORDER BY created_at ASC, backend_id ASC;
                """,
                new { SiloUserId = siloUserId },
                cancellationToken: cancellationToken));

        return rows.Select(static row => new PendingBackendRevocation(
                row.SiloUserId,
                row.BackendId,
                row.DispatcharrUserId,
                row.DispatcharrUsername,
                row.CreatedAt,
                row.UpdatedAt))
            .ToList();
    }

    public async Task RecordPendingBackendRevocationAsync(
        string siloUserId,
        string backendId,
        int? dispatcharrUserId,
        string? dispatcharrUsername,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(siloUserId);
        ArgumentException.ThrowIfNullOrWhiteSpace(backendId);
        if (dispatcharrUserId is <= 0)
        {
            throw new ArgumentOutOfRangeException(nameof(dispatcharrUserId));
        }

        var normalizedUsername = string.IsNullOrWhiteSpace(dispatcharrUsername)
            ? null
            : dispatcharrUsername.Trim();
        if (dispatcharrUserId is null && normalizedUsername is null)
        {
            throw new ArgumentException(
                "Either dispatcharrUserId or dispatcharrUsername must be provided.",
                nameof(dispatcharrUsername));
        }

        await using var connection = await OpenReadyConnectionAsync(cancellationToken);
        await UpsertPendingBackendRevocationAsync(
            connection,
            transaction: null,
            siloUserId,
            backendId,
            dispatcharrUserId,
            normalizedUsername,
            NowIso(),
            cancellationToken);
    }

    public async Task ClearPendingBackendRevocationAsync(
        string siloUserId,
        string backendId,
        CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(siloUserId) || string.IsNullOrWhiteSpace(backendId))
        {
            return;
        }

        await using var connection = await OpenReadyConnectionAsync(cancellationToken);
        await DeletePendingBackendRevocationAsync(
            connection,
            transaction: null,
            siloUserId,
            backendId,
            cancellationToken);
    }

    public async Task<bool> HasPendingAuthRevocationAsync(
        string siloUserId,
        CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(siloUserId))
        {
            return false;
        }

        await using var connection = await OpenReadyConnectionAsync(cancellationToken);
        var exists = await connection.QuerySingleOrDefaultAsync<int?>(
            new CommandDefinition(
                """
                SELECT 1
                FROM pending_auth_revocations
                WHERE silo_user_id = @SiloUserId
                LIMIT 1;
                """,
                new { SiloUserId = siloUserId },
                cancellationToken: cancellationToken));

        return exists.HasValue;
    }

    public async Task RecordPendingAuthRevocationAsync(
        string siloUserId,
        string reason,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(siloUserId);
        ArgumentException.ThrowIfNullOrWhiteSpace(reason);

        await using var connection = await OpenReadyConnectionAsync(cancellationToken);
        var timestamp = NowIso();
        await connection.ExecuteAsync(
            new CommandDefinition(
                """
                INSERT INTO pending_auth_revocations (
                    silo_user_id,
                    reason,
                    created_at,
                    updated_at)
                VALUES (
                    @SiloUserId,
                    @Reason,
                    @Timestamp,
                    @Timestamp)
                ON CONFLICT(silo_user_id) DO UPDATE SET
                    reason     = excluded.reason,
                    updated_at = excluded.updated_at;
                """,
                new
                {
                    SiloUserId = siloUserId,
                    Reason = reason.Trim(),
                    Timestamp = timestamp,
                },
                cancellationToken: cancellationToken));
    }

    public async Task ClearPendingAuthRevocationAsync(
        string siloUserId,
        CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(siloUserId))
        {
            return;
        }

        await using var connection = await OpenReadyConnectionAsync(cancellationToken);
        await DeletePendingAuthRevocationAsync(
            connection,
            transaction: null,
            siloUserId,
            cancellationToken);
    }

    public Task RecordAuditAsync(
        string actor,
        string action,
        string target,
        CancellationToken cancellationToken = default) =>
        RecordAuditAsync(actor, action, target, reportedActor: null, cancellationToken);

    public async Task RecordAuditAsync(
        string actor,
        string action,
        string target,
        string? reportedActor,
        CancellationToken cancellationToken = default)
    {
        await using var connection = await OpenReadyConnectionAsync(cancellationToken);
        await InsertAuditAsync(
            connection,
            transaction: null,
            NowIso(),
            actor,
            action,
            target,
            cancellationToken,
            reportedActor);
    }

    public async Task<IReadOnlyList<AuditEntry>> ListAuditAsync(
        int limit = 100,
        CancellationToken cancellationToken = default)
    {
        var bounded = Math.Clamp(limit, 1, 1000);
        await using var connection = await OpenReadyConnectionAsync(cancellationToken);
        var rows = await connection.QueryAsync<AuditEntry>(
            new CommandDefinition(
                """
                SELECT id             AS Id,
                       ts             AS Ts,
                       actor          AS Actor,
                       action         AS Action,
                       target         AS Target,
                       reported_actor AS ReportedActor
                FROM audit
                ORDER BY id DESC
                LIMIT @Limit;
                """,
                new { Limit = bounded },
                cancellationToken: cancellationToken));

        return rows.ToList();
    }

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        using var poolHandle = new SqliteConnection(_connectionString);
        SqliteConnection.ClearPool(poolHandle);
    }

    private async Task<SqliteConnection> OpenReadyConnectionAsync(CancellationToken cancellationToken)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);

        if (!_initialized)
        {
            await InitializeAsync(cancellationToken);
        }

        var connection = new SqliteConnection(_connectionString);
        try
        {
            await connection.OpenAsync(cancellationToken);
            await ConfigureConnectionAsync(connection, enableWal: false, cancellationToken);
            return connection;
        }
        catch
        {
            await connection.DisposeAsync();
            throw;
        }
    }

    private static Task ConfigureConnectionAsync(
        SqliteConnection connection,
        bool enableWal,
        CancellationToken cancellationToken)
    {
        var sql = enableWal
            ? "PRAGMA journal_mode = WAL; PRAGMA synchronous = NORMAL; PRAGMA foreign_keys = ON; PRAGMA busy_timeout = 5000;"
            : "PRAGMA foreign_keys = ON; PRAGMA busy_timeout = 5000;";

        return connection.ExecuteAsync(new CommandDefinition(sql, cancellationToken: cancellationToken));
    }

    private static Task InsertAuditAsync(
        SqliteConnection connection,
        System.Data.Common.DbTransaction? transaction,
        string timestamp,
        string actor,
        string action,
        string target,
        CancellationToken cancellationToken,
        string? reportedActor = null)
    {
        return connection.ExecuteAsync(
            new CommandDefinition(
                """
                INSERT INTO audit (ts, actor, action, target, reported_actor)
                VALUES (@Ts, @Actor, @Action, @Target, @ReportedActor);
                """,
                new
                {
                    Ts = timestamp,
                    Actor = string.IsNullOrWhiteSpace(actor) ? "unknown" : actor.Trim(),
                    Action = action,
                    Target = target,
                    ReportedActor = string.IsNullOrWhiteSpace(reportedActor) ? null : reportedActor.Trim(),
                },
                transaction: transaction,
                cancellationToken: cancellationToken));
    }

    private static Task UpsertPendingBackendRevocationAsync(
        SqliteConnection connection,
        System.Data.Common.DbTransaction? transaction,
        string siloUserId,
        string backendId,
        int? dispatcharrUserId,
        string? dispatcharrUsername,
        string timestamp,
        CancellationToken cancellationToken)
    {
        return connection.ExecuteAsync(
            new CommandDefinition(
                """
                INSERT INTO pending_backend_revocations (
                    silo_user_id,
                    backend_id,
                    dispatcharr_user_id,
                    dispatcharr_username,
                    created_at,
                    updated_at)
                VALUES (
                    @SiloUserId,
                    @BackendId,
                    @DispatcharrUserId,
                    @DispatcharrUsername,
                    @Timestamp,
                    @Timestamp)
                ON CONFLICT(silo_user_id, backend_id) DO UPDATE SET
                    dispatcharr_user_id  = COALESCE(excluded.dispatcharr_user_id, pending_backend_revocations.dispatcharr_user_id),
                    dispatcharr_username = COALESCE(excluded.dispatcharr_username, pending_backend_revocations.dispatcharr_username),
                    updated_at           = excluded.updated_at;
                """,
                new
                {
                    SiloUserId = siloUserId,
                    BackendId = backendId,
                    DispatcharrUserId = dispatcharrUserId,
                    DispatcharrUsername = dispatcharrUsername,
                    Timestamp = timestamp,
                },
                transaction: transaction,
                cancellationToken: cancellationToken));
    }

    private static Task DeletePendingBackendRevocationAsync(
        SqliteConnection connection,
        System.Data.Common.DbTransaction? transaction,
        string siloUserId,
        string backendId,
        CancellationToken cancellationToken)
    {
        return connection.ExecuteAsync(
            new CommandDefinition(
                """
                DELETE FROM pending_backend_revocations
                WHERE silo_user_id = @SiloUserId
                  AND backend_id = @BackendId;
                """,
                new
                {
                    SiloUserId = siloUserId,
                    BackendId = backendId,
                },
                transaction: transaction,
                cancellationToken: cancellationToken));
    }

    private static Task DeletePendingAuthRevocationAsync(
        SqliteConnection connection,
        System.Data.Common.DbTransaction? transaction,
        string siloUserId,
        CancellationToken cancellationToken)
    {
        return connection.ExecuteAsync(
            new CommandDefinition(
                """
                DELETE FROM pending_auth_revocations
                WHERE silo_user_id = @SiloUserId;
                """,
                new { SiloUserId = siloUserId },
                transaction: transaction,
                cancellationToken: cancellationToken));
    }

    private static string SecretAad(string siloUserId, string field) => $"{siloUserId}:{field}";

    private static string ResolveUsername(string? requested, string? existing)
    {
        if (!string.IsNullOrWhiteSpace(requested))
        {
            return requested.Trim();
        }

        if (!string.IsNullOrWhiteSpace(existing))
        {
            return existing.Trim();
        }

        return string.Empty;
    }

    private string NowIso() =>
        _clock.GetUtcNow().ToUniversalTime().ToString("O", CultureInfo.InvariantCulture);

    private static StoredUserSummary MapSummary(UserSummaryRow row) =>
        new(
            row.SiloUserId,
            row.Username,
            row.Enabled != 0,
            row.BackendId,
            row.DispatcharrUserId,
            row.DispatcharrUsername,
            row.HasCredentials != 0,
            row.StreamLimit,
            row.RevocationEpoch,
            row.CreatedAt,
            row.UpdatedAt,
            row.GroupId,
            row.GroupName,
            row.GroupLimit,
            ProviderList.ParseStored(row.ProviderList),
            ProviderList.ParseStored(row.GroupProviderList),
            ProviderList.ParseStored(row.SyncedProviderList));

    private static IReadOnlyList<(string Id, string Sql)> LoadMigrations()
    {
        // Reserved next numbers live in ReservedMigrations (007-008) without no-op .sql files.
        var assembly = typeof(SqliteStore).Assembly;
        var resourceNames = assembly.GetManifestResourceNames()
            .Where(name => name.StartsWith(MigrationResourcePrefix, StringComparison.Ordinal)
                && name.EndsWith(".sql", StringComparison.OrdinalIgnoreCase))
            .OrderBy(name => name, StringComparer.Ordinal)
            .ToList();

        if (resourceNames.Count == 0)
        {
            throw new InvalidOperationException("No embedded SQL migrations were found.");
        }

        var migrations = new List<(string Id, string Sql)>(resourceNames.Count);
        foreach (var resourceName in resourceNames)
        {
            using var stream = assembly.GetManifestResourceStream(resourceName)
                ?? throw new InvalidOperationException($"Missing embedded migration '{resourceName}'.");
            using var reader = new StreamReader(stream);
            var id = resourceName[MigrationResourcePrefix.Length..];
            migrations.Add((id, reader.ReadToEnd()));
        }

        return migrations;
    }

    private sealed class UserAuthRow
    {
        public string SiloUserId { get; init; } = string.Empty;
        public string Username { get; init; } = string.Empty;
        public long Enabled { get; init; }
        public string BackendId { get; init; } = string.Empty;
        public int StreamLimit { get; init; }
        public string? GroupId { get; init; }
        public int? GroupLimit { get; init; }
        public string? ProviderList { get; init; }
        public string? GroupProviderList { get; init; }
    }

    private sealed class UserSummaryRow
    {
        public string SiloUserId { get; init; } = string.Empty;
        public string Username { get; init; } = string.Empty;
        public long Enabled { get; init; }
        public string BackendId { get; init; } = string.Empty;
        public int? DispatcharrUserId { get; init; }
        public string? DispatcharrUsername { get; init; }
        public long HasCredentials { get; init; }
        public int StreamLimit { get; init; }
        public int RevocationEpoch { get; init; }
        public string CreatedAt { get; init; } = string.Empty;
        public string UpdatedAt { get; init; } = string.Empty;
        public string? GroupId { get; init; }
        public string? GroupName { get; init; }
        public int? GroupLimit { get; init; }
        public string? ProviderList { get; init; }
        public string? GroupProviderList { get; init; }
        public string? SyncedProviderList { get; init; }
    }

    private sealed class UserSecretsRow
    {
        public string SiloUserId { get; init; } = string.Empty;
        public int? DispatcharrUserId { get; init; }
        public string? DispatcharrUsername { get; init; }
        public byte[]? ApiKeyEnc { get; init; }
        public byte[]? XcPasswordEnc { get; init; }
    }

    private sealed class ExistingUserRow
    {
        public string SiloUserId { get; init; } = string.Empty;
        public string Username { get; init; } = string.Empty;
        public long Enabled { get; init; }
        public string BackendId { get; init; } = string.Empty;
        public int? DispatcharrUserId { get; init; }
        public string? DispatcharrUsername { get; init; }
        public byte[]? ApiKeyEnc { get; init; }
        public byte[]? XcPasswordEnc { get; init; }
        public int StreamLimit { get; init; }
        public int RevocationEpoch { get; init; }
        public string CreatedAt { get; init; } = string.Empty;
        public string UpdatedAt { get; init; } = string.Empty;
        public string? GroupId { get; init; }
        public string? ProviderList { get; init; }
        public string? GroupProviderList { get; init; }
    }

    private sealed class PendingBackendRevocationRow
    {
        public string SiloUserId { get; init; } = string.Empty;
        public string BackendId { get; init; } = string.Empty;
        public int? DispatcharrUserId { get; init; }
        public string? DispatcharrUsername { get; init; }
        public string CreatedAt { get; init; } = string.Empty;
        public string UpdatedAt { get; init; } = string.Empty;
    }
}
