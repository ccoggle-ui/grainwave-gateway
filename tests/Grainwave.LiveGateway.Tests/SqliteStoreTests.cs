// SPDX-License-Identifier: AGPL-3.0-or-later
using System.Security.Cryptography;
using System.Text;
using Dapper;
using Grainwave.LiveGateway.Backends;
using Grainwave.LiveGateway.Configuration;
using Grainwave.LiveGateway.Storage;
using Grainwave.LiveGateway.Streams;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Options;

namespace Grainwave.LiveGateway.Tests;

/// <summary>
/// Task 13 persistence contract: ordered idempotent SQLite migrations, 32-byte key
/// creation and validation, AES-256-GCM encryption round-trips, tamper/wrong-key
/// failure, secret zeroing on disable, epoch bumps, and username backfill.
/// </summary>
public sealed class SqliteStoreTests : IDisposable
{
    private readonly string _tempDir;

    public SqliteStoreTests()
    {
        _tempDir = Path.Combine(
            Path.GetTempPath(),
            $"grainwave-sqlite-tests-{Guid.NewGuid():N}");
        Directory.CreateDirectory(_tempDir);
    }

    [Fact]
    public async Task Migrations_AreIdempotentAndCreateAllSpecifiedTables()
    {
        var dbPath = Path.Combine(_tempDir, "grainwave.db");
        var keyPath = Path.Combine(_tempDir, "data.key");
        using var protector = CreateProtector(keyPath);
        using var store = new SqliteStore(dbPath, protector, TimeProvider.System);

        await store.InitializeAsync();
        await store.InitializeAsync();

        await using var connection = new SqliteConnection($"Data Source={dbPath}");
        await connection.OpenAsync();

        var tables = (await connection.QueryAsync<string>(
                "SELECT name FROM sqlite_master WHERE type = 'table';"))
            .ToHashSet(StringComparer.Ordinal);

        foreach (var expected in new[]
                 {
                     "schema_migrations",
                     "users",
                     "favorites",
                     "channel_order",
                     "follows",
                     "reminders",
                     "recordings_owner",
                     "audit",
                     "pending_backend_revocations",
                     "pending_auth_revocations",
                     "stream_groups",
                     "gateway_settings",
                     "sports_teams",
                     "sports_team_catalog_state",
                     "sports_channel_overrides",
                     "channel_group_layouts",
                     "provider_copies",
                 })
        {
            Assert.Contains(expected, tables);
        }

        var userColumns = (await connection.QueryAsync<string>(
                "SELECT name FROM pragma_table_info('users');"))
            .ToHashSet(StringComparer.Ordinal);

        foreach (var expectedColumn in new[]
                 {
                     "silo_user_id",
                     "username",
                     "enabled",
                     "backend_id",
                     "dispatcharr_user_id",
                     "dispatcharr_username",
                     "api_key_enc",
                     "xc_password_enc",
                     "stream_limit",
                     "revocation_epoch",
                     "created_at",
                     "updated_at",
                     "group_id",
                     "provider_list",
                 })
        {
            Assert.Contains(expectedColumn, userColumns);
        }

        var groupColumns = (await connection.QueryAsync<string>(
                "SELECT name FROM pragma_table_info('stream_groups');"))
            .ToHashSet(StringComparer.Ordinal);
        Assert.Contains("provider_list", groupColumns);

        var recordingColumns = (await connection.QueryAsync<string>(
                "SELECT name FROM pragma_table_info('recordings_owner');"))
            .ToHashSet(StringComparer.Ordinal);
        Assert.Contains("source_channel_id", recordingColumns);

        var pendingColumns = (await connection.QueryAsync<string>(
                "SELECT name FROM pragma_table_info('pending_backend_revocations');"))
            .ToHashSet(StringComparer.Ordinal);

        foreach (var expectedColumn in new[]
                 {
                     "silo_user_id",
                     "backend_id",
                     "dispatcharr_user_id",
                     "dispatcharr_username",
                     "created_at",
                     "updated_at",
                 })
        {
            Assert.Contains(expectedColumn, pendingColumns);
        }

        var migrationIds = (await connection.QueryAsync<string>(
                "SELECT id FROM schema_migrations ORDER BY id ASC;"))
            .ToList();
        Assert.Equal(
            [
                "001_initial.sql",
                "002_pending_backend_revocations.sql",
                "003_pending_backend_revocations_nullable_id.sql",
                "004_pending_auth_revocations.sql",
                "005_stream_groups.sql",
                "006_sports_teams.sql",
                "007_sports_channel_overrides.sql",
                "008_channel_group_layout.sql",
                "009_recording_padding.sql",
                "010_provider_lists.sql",
            ],
            migrationIds);
    }

    [Fact]
    public async Task Migrations_UpgradeExistingV1DatabasePreservingUsersAndRevocationEpoch()
    {
        var dbPath = Path.Combine(_tempDir, "upgrade-v1.db");
        var keyPath = Path.Combine(_tempDir, "upgrade.key");
        using var protector = CreateProtector(keyPath);

        var initialSql = ReadEmbeddedMigrationSql("001_initial.sql");
        await using (var seedConn = new SqliteConnection($"Data Source={dbPath}"))
        {
            await seedConn.OpenAsync();
            await seedConn.ExecuteAsync(
                """
                CREATE TABLE schema_migrations (
                    id         TEXT PRIMARY KEY,
                    applied_at TEXT NOT NULL
                );
                """);
            await seedConn.ExecuteAsync(initialSql);
            await seedConn.ExecuteAsync(
                "INSERT INTO schema_migrations (id, applied_at) VALUES ('001_initial.sql', '2026-12-01T00:00:00Z');");

            var apiEnc = protector.Protect("legacy-api-key", "42:api_key");
            var xcEnc = protector.Protect("legacy-xc-pass", "42:xc_password");
            await seedConn.ExecuteAsync(
                """
                INSERT INTO users (
                    silo_user_id, username, enabled, backend_id, dispatcharr_user_id,
                    dispatcharr_username, api_key_enc, xc_password_enc, stream_limit,
                    revocation_epoch, created_at, updated_at)
                VALUES (
                    '42', 'alice', 1, 'main', 501,
                    'grainwave_42', @ApiEnc, @XcEnc, 3,
                    3, '2026-12-01T00:00:00Z', '2026-12-01T00:00:00Z');
                """,
                new { ApiEnc = apiEnc, XcEnc = xcEnc });
        }

        using var store = new SqliteStore(dbPath, protector, TimeProvider.System);
        await store.InitializeAsync();
        await store.InitializeAsync();

        var user = await store.FindUserAsync("42");
        Assert.NotNull(user);
        Assert.True(user.Enabled);
        Assert.Equal("main", user.BackendId);
        Assert.Equal(3, user.RevocationEpoch);

        var secrets = await store.GetUserSecretsAsync("42");
        Assert.NotNull(secrets);
        Assert.Equal("legacy-api-key", secrets.ApiKey);
        Assert.Equal("legacy-xc-pass", secrets.XcPassword);

        Assert.Empty(await store.ListPendingBackendRevocationsAsync("42"));

        await using var checkConn = new SqliteConnection($"Data Source={dbPath}");
        await checkConn.OpenAsync();
        var migrationIds = (await checkConn.QueryAsync<string>(
                "SELECT id FROM schema_migrations ORDER BY id ASC;"))
            .ToList();
        Assert.Equal(
            [
                "001_initial.sql",
                "002_pending_backend_revocations.sql",
                "003_pending_backend_revocations_nullable_id.sql",
                "004_pending_auth_revocations.sql",
                "005_stream_groups.sql",
                "006_sports_teams.sql",
                "007_sports_channel_overrides.sql",
                "008_channel_group_layout.sql",
                "009_recording_padding.sql",
                "010_provider_lists.sql",
            ],
            migrationIds);
    }

    [Fact]
    public async Task Migrations_UpgradeExistingV2DatabaseAllowsNullDispatcharrUserIdAndPreservesRows()
    {
        var dbPath = Path.Combine(_tempDir, "upgrade-v2.db");
        var keyPath = Path.Combine(_tempDir, "upgrade-v2.key");
        using var protector = CreateProtector(keyPath);

        var initialSql = ReadEmbeddedMigrationSql("001_initial.sql");
        var v2Sql = ReadEmbeddedMigrationSql("002_pending_backend_revocations.sql");
        await using (var seedConn = new SqliteConnection($"Data Source={dbPath}"))
        {
            await seedConn.OpenAsync();
            await seedConn.ExecuteAsync(
                """
                CREATE TABLE schema_migrations (
                    id         TEXT PRIMARY KEY,
                    applied_at TEXT NOT NULL
                );
                """);
            await seedConn.ExecuteAsync(initialSql);
            await seedConn.ExecuteAsync(v2Sql);
            await seedConn.ExecuteAsync(
                """
                INSERT INTO schema_migrations (id, applied_at)
                VALUES ('001_initial.sql', '2026-12-01T00:00:00Z'),
                       ('002_pending_backend_revocations.sql', '2026-12-02T00:00:00Z');
                """);
            await seedConn.ExecuteAsync(
                """
                INSERT INTO pending_backend_revocations (
                    silo_user_id, backend_id, dispatcharr_user_id, dispatcharr_username, created_at, updated_at)
                VALUES (
                    '42', 'secondary', 502, 'grainwave_42', '2026-12-02T00:00:00Z', '2026-12-02T00:00:00Z');
                """);
        }

        using var store = new SqliteStore(dbPath, protector, TimeProvider.System);
        await store.InitializeAsync();
        await store.InitializeAsync();

        await store.RecordPendingBackendRevocationAsync("42", "tertiary", null, "grainwave_42");

        var pending = await store.ListPendingBackendRevocationsAsync("42");
        Assert.Equal(2, pending.Count);
        Assert.Equal("secondary", pending[0].BackendId);
        Assert.Equal(502, pending[0].DispatcharrUserId);
        Assert.Equal("grainwave_42", pending[0].DispatcharrUsername);
        Assert.Equal("tertiary", pending[1].BackendId);
        Assert.Null(pending[1].DispatcharrUserId);
        Assert.Equal("grainwave_42", pending[1].DispatcharrUsername);

        await using var checkConn = new SqliteConnection($"Data Source={dbPath}");
        await checkConn.OpenAsync();
        var migrationIds = (await checkConn.QueryAsync<string>(
                "SELECT id FROM schema_migrations ORDER BY id ASC;"))
            .ToList();
        Assert.Equal(
            [
                "001_initial.sql",
                "002_pending_backend_revocations.sql",
                "003_pending_backend_revocations_nullable_id.sql",
                "004_pending_auth_revocations.sql",
                "005_stream_groups.sql",
                "006_sports_teams.sql",
                "007_sports_channel_overrides.sql",
                "008_channel_group_layout.sql",
                "009_recording_padding.sql",
                "010_provider_lists.sql",
            ],
            migrationIds);
    }

    [Fact]
    public async Task PendingAuthRevocations_FailClosedOnFindAsyncAndClearAtomicallyOnUpsertOrDisable()
    {
        var dbPath = Path.Combine(_tempDir, "pending-auth.db");
        var keyPath = Path.Combine(_tempDir, "pending-auth.key");
        using var protector = CreateProtector(keyPath);
        using var store = new SqliteStore(dbPath, protector, TimeProvider.System);
        await store.InitializeAsync();

        await store.UpsertEnabledUserAsync(new UpsertEnabledUserCommand(
            "42", "alice", "main", 2, 501, "grainwave_42", "k1", "x1", "root"));

        var enabled = await store.FindAsync("42");
        Assert.NotNull(enabled);
        Assert.True(enabled.Enabled);

        // Recording pending_auth_revocations fails FindAsync closed even while users.enabled = 1.
        await store.RecordPendingAuthRevocationAsync("42", "backend_switch");
        Assert.True(await store.HasPendingAuthRevocationAsync("42"));
        var blockedByAuthIntent = await store.FindAsync("42");
        Assert.NotNull(blockedByAuthIntent);
        Assert.False(blockedByAuthIntent.Enabled);

        // Failed DisableUserAsync (blocked by trigger) rolls back and keeps pending_auth_revocations intact.
        await using (var conn = new SqliteConnection($"Data Source={dbPath}"))
        {
            await conn.OpenAsync();
            await conn.ExecuteAsync(
                """
                CREATE TRIGGER block_users_update
                BEFORE UPDATE ON users
                BEGIN
                    SELECT RAISE(ABORT, 'blocked');
                END;
                """);
        }

        await Assert.ThrowsAsync<SqliteException>(() =>
            store.DisableUserAsync(new DisableUserCommand("42", "alice", "main", 2, "root")));
        Assert.True(await store.HasPendingAuthRevocationAsync("42"));
        Assert.False((await store.FindAsync("42"))!.Enabled);

        // Dropping trigger and committing UpsertEnabledUserAsync clears pending_auth_revocations atomically.
        await using (var conn = new SqliteConnection($"Data Source={dbPath}"))
        {
            await conn.OpenAsync();
            await conn.ExecuteAsync("DROP TRIGGER block_users_update;");
        }

        await store.UpsertEnabledUserAsync(new UpsertEnabledUserCommand(
            "42", "alice", "secondary", 2, 502, "grainwave_42", "k2", "x2", "root"));
        Assert.False(await store.HasPendingAuthRevocationAsync("42"));
        Assert.True((await store.FindAsync("42"))!.Enabled);

        // DisableUserAsync clears pending_auth_revocations atomically while persisting users.enabled = 0.
        await store.RecordPendingAuthRevocationAsync("42", "backend_switch");
        await store.DisableUserAsync(new DisableUserCommand("42", "alice", "secondary", 2, "root"));
        Assert.False(await store.HasPendingAuthRevocationAsync("42"));
        Assert.False((await store.FindAsync("42"))!.Enabled);

        // Read failure on pending_auth_revocations surfaces SqliteException instead of swallowing.
        await using (var conn = new SqliteConnection($"Data Source={dbPath}"))
        {
            await conn.OpenAsync();
            await conn.ExecuteAsync("DROP TABLE pending_auth_revocations;");
        }

        await Assert.ThrowsAsync<SqliteException>(() => store.FindAsync("42"));
    }

    [Fact]
    public async Task PendingBackendRevocations_RoundTripAndClearOnUpsertOrExplicitClear()
    {
        var dbPath = Path.Combine(_tempDir, "pending.db");
        var keyPath = Path.Combine(_tempDir, "pending.key");
        using var protector = CreateProtector(keyPath);
        using var store = new SqliteStore(dbPath, protector, TimeProvider.System);
        await store.InitializeAsync();

        await store.RecordPendingBackendRevocationAsync("42", "secondary", 502, "grainwave_42");
        await store.RecordPendingBackendRevocationAsync("42", "secondary", 503, null);
        // Pre-call intent with null ID must preserve a previously discovered ID via COALESCE.
        await store.RecordPendingBackendRevocationAsync("42", "secondary", null, "grainwave_42");
        await store.RecordPendingBackendRevocationAsync("42", "tertiary", null, "grainwave_42");

        var pending = await store.ListPendingBackendRevocationsAsync("42");
        Assert.Equal(2, pending.Count);
        Assert.Equal("secondary", pending[0].BackendId);
        Assert.Equal(503, pending[0].DispatcharrUserId);
        Assert.Equal("grainwave_42", pending[0].DispatcharrUsername);
        Assert.Equal("tertiary", pending[1].BackendId);
        Assert.Null(pending[1].DispatcharrUserId);
        Assert.Equal("grainwave_42", pending[1].DispatcharrUsername);

        // Enabling on secondary atomically clears secondary while preserving tertiary.
        await store.UpsertEnabledUserAsync(new UpsertEnabledUserCommand(
            "42",
            "alice",
            "secondary",
            2,
            503,
            "grainwave_42",
            "key-2",
            "xc-2",
            "root"));

        pending = await store.ListPendingBackendRevocationsAsync("42");
        var remaining = Assert.Single(pending);
        Assert.Equal("tertiary", remaining.BackendId);

        // Disabling adds secondary while keeping tertiary until explicitly cleared.
        await store.DisableUserAsync(new DisableUserCommand("42", null, null, null, "root"));
        pending = await store.ListPendingBackendRevocationsAsync("42");
        Assert.Equal(new[] { "secondary", "tertiary" }, pending.Select(p => p.BackendId).OrderBy(x => x).ToArray());

        await store.ClearPendingBackendRevocationAsync("42", "secondary");
        await store.ClearPendingBackendRevocationAsync("42", "tertiary");
        Assert.Empty(await store.ListPendingBackendRevocationsAsync("42"));
    }

    [Fact]
    public void DataKeyProvider_Creates32ByteKeyWhenAbsentAndRejectsInvalidSize()
    {
        var keyPath = Path.Combine(_tempDir, "nested", "data.key");
        var options = Options.Create(new GatewayOptions
        {
            SiloBaseUrl = "http://127.0.0.1:8095",
            DataDir = _tempDir,
            DataKeyFile = keyPath,
        });

        var provider = new DataKeyProvider(options);
        var first = provider.LoadOrCreateKey();
        var second = provider.LoadOrCreateKey();

        Assert.True(File.Exists(keyPath));
        Assert.Equal(32, first.Length);
        Assert.Equal(first, second);

        if (!OperatingSystem.IsWindows())
        {
            var mode = File.GetUnixFileMode(keyPath);
            Assert.Equal(UnixFileMode.UserRead | UnixFileMode.UserWrite, mode);
        }

        var badKeyPath = Path.Combine(_tempDir, "bad.key");
        File.WriteAllBytes(badKeyPath, new byte[16]);
        var badProvider = new DataKeyProvider(Options.Create(new GatewayOptions
        {
            SiloBaseUrl = "http://127.0.0.1:8095",
            DataDir = _tempDir,
            DataKeyFile = badKeyPath,
        }));

        Assert.Throws<CryptographicException>(() => badProvider.LoadOrCreateKey());
    }

    [Fact]
    public void SecretProtector_RoundTripsAndRejectsWrongKeyOrTampering()
    {
        var keyA = RandomNumberGenerator.GetBytes(32);
        var keyB = RandomNumberGenerator.GetBytes(32);
        using var protectorA = new SecretProtector(keyA);
        using var protectorB = new SecretProtector(keyB);

        var encrypted = protectorA.Protect("super-secret-xc-password", "42:xc_password");

        Assert.Equal(
            "super-secret-xc-password",
            protectorA.Unprotect(encrypted, "42:xc_password"));

        Assert.ThrowsAny<CryptographicException>(
            () => protectorB.Unprotect(encrypted, "42:xc_password"));

        Assert.ThrowsAny<CryptographicException>(
            () => protectorA.Unprotect(encrypted, "99:xc_password"));

        var tampered = encrypted.ToArray();
        tampered[^1] ^= 0xFF;
        Assert.ThrowsAny<CryptographicException>(
            () => protectorA.Unprotect(tampered, "42:xc_password"));

        var truncated = encrypted.AsSpan(0, 10).ToArray();
        Assert.ThrowsAny<CryptographicException>(
            () => protectorA.Unprotect(truncated, "42:xc_password"));
    }

    [Fact]
    public async Task Store_EncryptsSecretsDetectsTamperingBumpsEpochAndBackfillsUsername()
    {
        var dbPath = Path.Combine(_tempDir, "grainwave.db");
        var keyPath = Path.Combine(_tempDir, "data.key");
        using var protector = CreateProtector(keyPath);
        using var store = new SqliteStore(dbPath, protector, TimeProvider.System);
        await store.InitializeAsync();

        var enabled = await store.UpsertEnabledUserAsync(new UpsertEnabledUserCommand(
            SiloUserId: "42",
            Username: "",
            BackendId: "main",
            StreamLimit: 3,
            DispatcharrUserId: 1001,
            DispatcharrUsername: "grainwave_42",
            ApiKey: "da-api-key-secret",
            XcPassword: "da-xc-pass-secret",
            Actor: "root"));

        Assert.True(enabled.Enabled);
        Assert.True(enabled.HasCredentials);
        Assert.Equal(0, enabled.RevocationEpoch);

        // Plaintext credentials must never sit unencrypted in SQLite or its WAL.
        foreach (var path in new[] { dbPath, $"{dbPath}-wal" })
        {
            if (!File.Exists(path))
            {
                continue;
            }

            await using var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
            using var ms = new MemoryStream();
            await fs.CopyToAsync(ms);
            var rawText = Encoding.UTF8.GetString(ms.ToArray());
            Assert.DoesNotContain("da-api-key-secret", rawText, StringComparison.Ordinal);
            Assert.DoesNotContain("da-xc-pass-secret", rawText, StringComparison.Ordinal);
        }

        var decrypted = await store.GetUserSecretsAsync("42");
        Assert.NotNull(decrypted);
        Assert.Equal("da-api-key-secret", decrypted.ApiKey);
        Assert.Equal("da-xc-pass-secret", decrypted.XcPassword);

        // Blank username backfills once and preserves once populated.
        Assert.True(await store.BackfillUsernameAsync("42", "alice"));
        Assert.False(await store.BackfillUsernameAsync("42", "ignored-rename"));
        var found = await store.FindAsync("42");
        Assert.NotNull(found);
        Assert.Equal("alice", found.Username);

        // Tampering ciphertext in SQLite must throw CryptographicException on read.
        await using (var conn = new SqliteConnection($"Data Source={dbPath}"))
        {
            await conn.OpenAsync();
            var cipher = await conn.ExecuteScalarAsync<byte[]>(
                "SELECT api_key_enc FROM users WHERE silo_user_id = '42';");
            Assert.NotNull(cipher);
            cipher[^1] ^= 0x01;
            await conn.ExecuteAsync(
                "UPDATE users SET api_key_enc = @Cipher WHERE silo_user_id = '42';",
                new { Cipher = cipher });
        }

        await Assert.ThrowsAnyAsync<CryptographicException>(() => store.GetUserSecretsAsync("42"));

        // Disabling clears encrypted secrets, preserves backend identity, and bumps revocation_epoch.
        var disabled = await store.DisableUserAsync(new DisableUserCommand(
            SiloUserId: "42",
            Username: null,
            BackendId: "secondary",
            StreamLimit: null,
            Actor: "root"));

        Assert.True(disabled.WasEnabled);
        Assert.False(disabled.User.Enabled);
        Assert.False(disabled.User.HasCredentials);
        Assert.Equal("main", disabled.User.BackendId);
        Assert.Equal("main", disabled.PreviousBackendId);
        Assert.Equal(1, disabled.User.RevocationEpoch);
        Assert.Equal(1, await store.GetRevocationEpochAsync("42"));

        var clearedSecrets = await store.GetUserSecretsAsync("42");
        Assert.NotNull(clearedSecrets);
        Assert.Null(clearedSecrets.ApiKey);
        Assert.Null(clearedSecrets.XcPassword);

        var audit = await store.ListAuditAsync(10);
        Assert.Equal(2, audit.Count);
        Assert.Equal("user.disable", audit[0].Action);
        Assert.Equal("user.enable", audit[1].Action);
    }

    [Fact]
    public async Task Migrations_UpgradeExistingV4DatabasePreservesUsersWithNullGroupIdAndSeedsSettings()
    {
        var dbPath = Path.Combine(_tempDir, "upgrade-v4.db");
        var keyPath = Path.Combine(_tempDir, "upgrade-v4.key");
        using var protector = CreateProtector(keyPath);

        await using (var seedConn = new SqliteConnection($"Data Source={dbPath}"))
        {
            await seedConn.OpenAsync();
            await seedConn.ExecuteAsync(
                """
                CREATE TABLE schema_migrations (
                    id         TEXT PRIMARY KEY,
                    applied_at TEXT NOT NULL
                );
                """);
            foreach (var id in new[]
                     {
                         "001_initial.sql",
                         "002_pending_backend_revocations.sql",
                         "003_pending_backend_revocations_nullable_id.sql",
                         "004_pending_auth_revocations.sql",
                     })
            {
                await seedConn.ExecuteAsync(ReadEmbeddedMigrationSql(id));
                await seedConn.ExecuteAsync(
                    "INSERT INTO schema_migrations (id, applied_at) VALUES (@Id, '2026-12-01T00:00:00Z');",
                    new { Id = id });
            }

            await seedConn.ExecuteAsync(
                """
                INSERT INTO users (
                    silo_user_id, username, enabled, backend_id, dispatcharr_user_id,
                    dispatcharr_username, api_key_enc, xc_password_enc, stream_limit,
                    revocation_epoch, created_at, updated_at)
                VALUES (
                    '42', 'alice', 1, 'main', 501,
                    'grainwave_42', @ApiEnc, @XcEnc, 3,
                    2, '2026-12-01T00:00:00Z', '2026-12-01T00:00:00Z');
                """,
                new
                {
                    ApiEnc = protector.Protect("legacy-api-key", "42:api_key"),
                    XcEnc = protector.Protect("legacy-xc-pass", "42:xc_password"),
                });
        }

        using var store = new SqliteStore(dbPath, protector, TimeProvider.System);
        await store.InitializeAsync();
        await store.InitializeAsync();

        var summary = await store.FindUserAsync("42");
        Assert.NotNull(summary);
        Assert.True(summary.Enabled);
        Assert.Equal(3, summary.StreamLimit);
        Assert.Null(summary.GroupId);
        Assert.Null(summary.GroupName);
        Assert.Null(summary.GroupLimit);

        var liveUser = await store.FindAsync("42");
        Assert.NotNull(liveUser);
        Assert.Null(liveUser.GroupId);
        Assert.Null(liveUser.GroupLimit);

        var settings = await store.GetSettingsAsync();
        Assert.False(settings.AutoEnable);
        Assert.Equal(1, settings.DefaultStreamLimit);
        Assert.Null(settings.DefaultBackendId);
        Assert.Null(settings.DefaultGroupId);
        Assert.Equal(0, settings.AutoEnableAfterSiloUserId);
        Assert.False(string.IsNullOrWhiteSpace(settings.UpdatedAt));

        // Assigning a group populates GroupId and GroupLimit on both LiveTvUser and StoredUserSummary.
        var group = await store.CreateGroupAsync(new CreateStreamGroupCommand("Smith household", 2, "root"));
        var updated = await store.SetUserGroupAsync(new SetUserGroupCommand("42", group.Id, "root", ReportedActor: "alice-admin"));
        Assert.NotNull(updated);
        Assert.Equal(group.Id, updated.GroupId);
        Assert.Equal("Smith household", updated.GroupName);
        Assert.Equal(2, updated.GroupLimit);

        var liveWithGroup = await store.FindAsync("42");
        Assert.NotNull(liveWithGroup);
        Assert.Equal(group.Id, liveWithGroup.GroupId);
        Assert.Equal(2, liveWithGroup.GroupLimit);

        var audit = await store.ListAuditAsync(5);
        Assert.Equal("user.group_set", audit[0].Action);
        Assert.Equal("alice-admin", audit[0].ReportedActor);
    }

    [Fact]
    public void ProviderList_ValidatesSerializesComparesWithOrderAndSurfacesCorruptAsDenyAll()
    {
        var a = ProviderList.Create(["xtream", "bluefire"]);
        var aCopy = ProviderList.ParseJson(a.ToJson());
        var reversed = ProviderList.Create(["bluefire", "xtream"]);

        Assert.Equal("""["xtream","bluefire"]""", a.ToJson());
        Assert.Equal(["xtream", "bluefire"], a.Ids);
        Assert.Equal(2, a.Count);
        Assert.False(a.AllowsNothing);

        Assert.Equal(a, aCopy);
        Assert.True(a == aCopy);
        Assert.Equal(a.GetHashCode(), aCopy.GetHashCode());

        Assert.NotEqual(a, reversed);
        Assert.True(a != reversed);

        Assert.False(ProviderList.TryCreate([], out _));
        Assert.False(ProviderList.TryCreate(["xtream", "xtream"], out _));
        Assert.False(ProviderList.TryCreate([""], out _));
        Assert.False(ProviderList.TryCreate(["   "], out _));
        Assert.False(ProviderList.TryCreate([" xtream "], out _));
        Assert.Throws<ArgumentException>(() => ProviderList.Create([]));

        // Case-distinct ids are allowed (Ordinal).
        Assert.True(ProviderList.TryCreate(["xtream", "Xtream"], out var caseDistinct));
        Assert.Equal(["xtream", "Xtream"], caseDistinct.Ids);

        Assert.Null(ProviderList.ParseStored(null));
        Assert.Equal(a, ProviderList.ParseStored("""["xtream", "bluefire"]"""));

        foreach (var corrupt in new[]
                 {
                     "",
                     "   ",
                     "[]",
                     "not-json",
                     "null",
                     "{}",
                     "\"xtream\"",
                     "[123]",
                     "[null]",
                     "[\"\"]",
                     "[\"xtream\",\"xtream\"]",
                 })
        {
            Assert.False(ProviderList.TryParseJson(corrupt, out _));
            var parsed = ProviderList.ParseStored(corrupt);
            Assert.NotNull(parsed);
            Assert.True(parsed.AllowsNothing);
            Assert.Empty(parsed.Ids);
            Assert.Equal(ProviderList.DenyAll, parsed);
        }

        Assert.Throws<InvalidOperationException>(() => ProviderList.DenyAll.ToJson());
        Assert.NotEqual(ProviderList.DenyAll, a);
    }

    [Fact]
    public async Task Migrations_UpgradeExisting009DatabasePreservesRowsAndEnforcesProviderCopiesConstraints()
    {
        var dbPath = Path.Combine(_tempDir, "upgrade-v9.db");
        var keyPath = Path.Combine(_tempDir, "upgrade-v9.key");
        using var protector = CreateProtector(keyPath);

        await using (var seedConn = new SqliteConnection($"Data Source={dbPath}"))
        {
            await seedConn.OpenAsync();
            await seedConn.ExecuteAsync(
                """
                CREATE TABLE schema_migrations (
                    id         TEXT PRIMARY KEY,
                    applied_at TEXT NOT NULL
                );
                """);

            foreach (var id in new[]
                     {
                         "001_initial.sql",
                         "002_pending_backend_revocations.sql",
                         "003_pending_backend_revocations_nullable_id.sql",
                         "004_pending_auth_revocations.sql",
                         "005_stream_groups.sql",
                         "006_sports_teams.sql",
                         "007_sports_channel_overrides.sql",
                         "008_channel_group_layout.sql",
                         "009_recording_padding.sql",
                     })
            {
                await seedConn.ExecuteAsync(ReadEmbeddedMigrationSql(id));
                await seedConn.ExecuteAsync(
                    "INSERT INTO schema_migrations (id, applied_at) VALUES (@Id, '2026-12-20T00:00:00Z');",
                    new { Id = id });
            }

            await seedConn.ExecuteAsync(
                """
                INSERT INTO stream_groups (id, name, stream_limit, created_at, updated_at)
                VALUES ('grp-1', 'Family', 3, '2026-12-20T00:00:00Z', '2026-12-20T00:00:00Z');
                INSERT INTO users (
                    silo_user_id, username, enabled, backend_id, dispatcharr_user_id,
                    dispatcharr_username, api_key_enc, xc_password_enc, stream_limit,
                    revocation_epoch, created_at, updated_at, group_id)
                VALUES (
                    '42', 'alice', 1, 'boxd', 501,
                    'grainwave_42', @ApiEnc, @XcEnc, 2,
                    4, '2026-12-20T00:00:00Z', '2026-12-20T00:00:00Z', 'grp-1');
                INSERT INTO recordings_owner (dispatcharr_recording_id, backend_id, silo_user_id)
                VALUES ('boxd:77', 'boxd', '42');
                """,
                new
                {
                    ApiEnc = protector.Protect("k1", "42:api_key"),
                    XcEnc = protector.Protect("x1", "42:xc_password"),
                });
        }

        using var store = new SqliteStore(dbPath, protector, TimeProvider.System);
        await store.InitializeAsync();
        await store.InitializeAsync();

        var group = await store.FindGroupAsync("grp-1");
        Assert.NotNull(group);
        Assert.Equal("Family", group.Name);
        Assert.Null(group.ProviderList);

        var user = await store.FindUserAsync("42");
        Assert.NotNull(user);
        Assert.Equal("alice", user.Username);
        Assert.Equal(4, user.RevocationEpoch);
        Assert.Equal("grp-1", user.GroupId);
        Assert.Null(user.ProviderList);
        Assert.Null(user.GroupProviderList);
        Assert.Null(user.EffectiveProviderList);

        var rec = await store.FindUserRecordingAsync("boxd:77", "42", "boxd");
        Assert.NotNull(rec);
        Assert.Equal(77, rec.DispatcharrRecordingId);

        await using var conn = new SqliteConnection($"Data Source={dbPath}");
        await conn.OpenAsync();

        // Older image inserts omitting the new nullable columns continue to work.
        await conn.ExecuteAsync(
            """
            INSERT INTO stream_groups (id, name, stream_limit, created_at, updated_at)
            VALUES ('grp-old', 'Legacy', 2, '2026-12-21T00:00:00Z', '2026-12-21T00:00:00Z');
            INSERT INTO users (
                silo_user_id, username, enabled, backend_id, stream_limit,
                revocation_epoch, created_at, updated_at, group_id)
            VALUES (
                '43', 'bob', 1, 'boxd', 2,
                0, '2026-12-21T00:00:00Z', '2026-12-21T00:00:00Z', 'grp-old');
            INSERT INTO recordings_owner (dispatcharr_recording_id, backend_id, silo_user_id)
            VALUES ('boxd:78', 'boxd', '43');
            """);

        var sourceChannelId = await conn.ExecuteScalarAsync<int?>(
            "SELECT source_channel_id FROM recordings_owner WHERE dispatcharr_recording_id = 'boxd:77';");
        Assert.Null(sourceChannelId);

        // provider_copies enforces both unique constraints and the state CHECK constraint.
        await conn.ExecuteAsync(
            """
            INSERT INTO provider_copies (
                backend_id, source_channel_id, stream_key, copy_channel_id, state, updated_at)
            VALUES ('boxd', 100, '10,20', 9001, 'active', '2026-12-28T00:00:00Z');
            """);

        await Assert.ThrowsAsync<SqliteException>(() => conn.ExecuteAsync(
            """
            INSERT INTO provider_copies (
                backend_id, source_channel_id, stream_key, copy_channel_id, state, updated_at)
            VALUES ('boxd', 100, '10,20', 9002, 'retired', '2026-12-28T00:00:00Z');
            """));

        await Assert.ThrowsAsync<SqliteException>(() => conn.ExecuteAsync(
            """
            INSERT INTO provider_copies (
                backend_id, source_channel_id, stream_key, copy_channel_id, state, updated_at)
            VALUES ('boxd', 101, '10', 9001, 'active', '2026-12-28T00:00:00Z');
            """));

        await Assert.ThrowsAsync<SqliteException>(() => conn.ExecuteAsync(
            """
            INSERT INTO provider_copies (
                backend_id, source_channel_id, stream_key, copy_channel_id, state, updated_at)
            VALUES ('boxd', 102, '30', 9003, 'pending', '2026-12-28T00:00:00Z');
            """));
    }

    [Fact]
    public async Task ProviderLists_PrecedenceUserOverGroupOverNull_AndCorruptTextAllowsNothing()
    {
        var dbPath = Path.Combine(_tempDir, "provider-precedence.db");
        var keyPath = Path.Combine(_tempDir, "provider-precedence.key");
        using var protector = CreateProtector(keyPath);
        using var store = new SqliteStore(dbPath, protector, TimeProvider.System);
        await store.InitializeAsync();
        var directory = new GatewayStoreStreamAccountDirectory(store);

        var group = await store.CreateGroupAsync(new CreateStreamGroupCommand("Group 1", 4, "root"));
        await store.UpsertEnabledUserAsync(new UpsertEnabledUserCommand(
            "42", "alice", "boxd", 2, 501, "grainwave_42", "k1", "x1", "root",
            UpdateGroupId: true, GroupId: group.Id));

        // 1. Both null -> effective list is null (default / unrestricted).
        Assert.Null((await store.FindGroupAsync(group.Id))!.ProviderList);
        Assert.Null((await store.FindUserAsync("42"))!.EffectiveProviderList);
        Assert.Null((await store.FindAsync("42"))!.EffectiveProviderList);
        Assert.Null((await directory.FindAsync("42"))!.EffectiveProviderList);

        // 2. Group list set, user list null -> group list applies.
        var groupList = ProviderList.Create(["bluefire", "xtream"]);
        await store.SetGroupProviderListAsync(new SetGroupProviderListCommand(group.Id, groupList, "root"));

        var loadedGroup = await store.FindGroupAsync(group.Id);
        Assert.Equal(groupList, loadedGroup!.ProviderList);
        Assert.Equal(groupList, (await store.ListGroupsAsync()).Single(g => g.Id == group.Id).ProviderList);

        var summaryFromGroup = await store.FindUserAsync("42");
        Assert.Null(summaryFromGroup!.ProviderList);
        Assert.Equal(groupList, summaryFromGroup.GroupProviderList);
        Assert.Equal(groupList, summaryFromGroup.EffectiveProviderList);
        Assert.Equal(groupList, (await store.FindAsync("42"))!.EffectiveProviderList);
        Assert.Equal(groupList, (await directory.FindAsync("42"))!.EffectiveProviderList);

        // 3. User list set -> user list wins over group list.
        var userList = ProviderList.Create(["primehub-backup"]);
        await store.SetUserProviderListAsync(new SetUserProviderListCommand("42", userList, "root"));

        var summaryFromUser = await store.FindUserAsync("42");
        Assert.Equal(userList, summaryFromUser!.ProviderList);
        Assert.Equal(groupList, summaryFromUser.GroupProviderList);
        Assert.Equal(userList, summaryFromUser.EffectiveProviderList);
        Assert.Equal(userList, (await store.ListUsersAsync()).Single(u => u.SiloUserId == "42").EffectiveProviderList);
        Assert.Equal(userList, (await store.FindAsync("42"))!.EffectiveProviderList);
        Assert.Equal(userList, (await directory.FindAsync("42"))!.EffectiveProviderList);

        // 4. Corrupt text in users.provider_list surfaces as DenyAll (not null and not group list).
        await using (var conn = new SqliteConnection($"Data Source={dbPath}"))
        {
            await conn.OpenAsync();
            await conn.ExecuteAsync(
                "UPDATE users SET provider_list = '{corrupt' WHERE silo_user_id = '42';");
        }

        var corruptUserSummary = await store.FindUserAsync("42");
        Assert.NotNull(corruptUserSummary!.ProviderList);
        Assert.True(corruptUserSummary.ProviderList.AllowsNothing);
        Assert.Equal(ProviderList.DenyAll, corruptUserSummary.EffectiveProviderList);
        Assert.Equal(ProviderList.DenyAll, (await store.FindAsync("42"))!.EffectiveProviderList);
        Assert.Equal(ProviderList.DenyAll, (await directory.FindAsync("42"))!.EffectiveProviderList);

        // 5. Corrupt text in stream_groups.provider_list with NULL user list surfaces as DenyAll (never null).
        await using (var conn = new SqliteConnection($"Data Source={dbPath}"))
        {
            await conn.OpenAsync();
            await conn.ExecuteAsync(
                """
                UPDATE users SET provider_list = NULL WHERE silo_user_id = '42';
                UPDATE stream_groups SET provider_list = '[]' WHERE id = @GroupId;
                """,
                new { GroupId = group.Id });
        }

        var corruptGroup = await store.FindGroupAsync(group.Id);
        Assert.NotNull(corruptGroup!.ProviderList);
        Assert.True(corruptGroup.ProviderList.AllowsNothing);

        var fromCorruptGroup = await store.FindUserAsync("42");
        Assert.Null(fromCorruptGroup!.ProviderList);
        Assert.Equal(ProviderList.DenyAll, fromCorruptGroup.GroupProviderList);
        Assert.Equal(ProviderList.DenyAll, fromCorruptGroup.EffectiveProviderList);
        Assert.Equal(ProviderList.DenyAll, (await store.FindAsync("42"))!.EffectiveProviderList);
        Assert.Equal(ProviderList.DenyAll, (await directory.FindAsync("42"))!.EffectiveProviderList);
    }

    [Fact]
    public async Task ProviderLists_EpochBumpsOnlyForAffectedUsersAndNotOnEqualGroupMoves()
    {
        var dbPath = Path.Combine(_tempDir, "provider-epochs.db");
        var keyPath = Path.Combine(_tempDir, "provider-epochs.key");
        using var protector = CreateProtector(keyPath);
        using var store = new SqliteStore(dbPath, protector, TimeProvider.System);
        await store.InitializeAsync();

        var groupA = await store.CreateGroupAsync(new CreateStreamGroupCommand("Group A", 4, "root"));
        var groupB = await store.CreateGroupAsync(new CreateStreamGroupCommand("Group B", 4, "root"));
        var groupC = await store.CreateGroupAsync(new CreateStreamGroupCommand("Group C", 4, "root"));

        var listXtreamBluefire = ProviderList.Create(["xtream", "bluefire"]);
        var listBluefireXtream = ProviderList.Create(["bluefire", "xtream"]);
        var listPrimehub = ProviderList.Create(["primehub-backup"]);

        // Alice inherits from Group A; Bob is in Group A with his own list; Carol is in Group C.
        await store.UpsertEnabledUserAsync(new UpsertEnabledUserCommand(
            "42", "alice", "boxd", 2, 501, "grainwave_42", "k1", "x1", "root",
            UpdateGroupId: true, GroupId: groupA.Id));
        await store.UpsertEnabledUserAsync(new UpsertEnabledUserCommand(
            "43", "bob", "boxd", 2, 502, "grainwave_43", "k2", "x2", "root",
            UpdateGroupId: true, GroupId: groupA.Id));
        await store.UpsertEnabledUserAsync(new UpsertEnabledUserCommand(
            "44", "carol", "boxd", 2, 503, "grainwave_44", "k3", "x3", "root",
            UpdateGroupId: true, GroupId: groupC.Id));

        // DenyAll cannot be stored via user or group write methods.
        await Assert.ThrowsAsync<ArgumentException>(() =>
            store.SetUserProviderListAsync(new SetUserProviderListCommand("42", ProviderList.DenyAll, "root")));
        await Assert.ThrowsAsync<ArgumentException>(() =>
            store.SetGroupProviderListAsync(new SetGroupProviderListCommand(groupA.Id, ProviderList.DenyAll, "root")));

        // Setting Bob's own list bumps only Bob (0 -> 1).
        var bobSet = await store.SetUserProviderListAsync(
            new SetUserProviderListCommand("43", listPrimehub, "root"));
        Assert.NotNull(bobSet);
        Assert.Equal(["43"], bobSet.AffectedUserIds);
        Assert.Equal(1, bobSet.User.RevocationEpoch);
        Assert.Equal(0, await store.GetRevocationEpochAsync("42"));
        Assert.Equal(0, await store.GetRevocationEpochAsync("44"));

        // Setting Group A's list bumps Alice (0 -> 1), NOT Bob (own list) and NOT Carol (other group).
        var groupASet = await store.SetGroupProviderListAsync(
            new SetGroupProviderListCommand(groupA.Id, listXtreamBluefire, "root"));
        Assert.NotNull(groupASet);
        Assert.Equal(["42"], groupASet.AffectedUserIds);
        Assert.Equal(1, await store.GetRevocationEpochAsync("42"));
        Assert.Equal(1, await store.GetRevocationEpochAsync("43"));
        Assert.Equal(0, await store.GetRevocationEpochAsync("44"));

        // Re-setting Group A to the exact same list affects nobody.
        var groupASame = await store.SetGroupProviderListAsync(
            new SetGroupProviderListCommand(groupA.Id, ProviderList.Create(["xtream", "bluefire"]), "root"));
        Assert.NotNull(groupASame);
        Assert.Empty(groupASame.AffectedUserIds);
        Assert.Equal(1, await store.GetRevocationEpochAsync("42"));

        // Changing only the order on Group A bumps Alice (1 -> 2), still not Bob.
        var groupAReordered = await store.SetGroupProviderListAsync(
            new SetGroupProviderListCommand(groupA.Id, listBluefireXtream, "root"));
        Assert.NotNull(groupAReordered);
        Assert.Equal(["42"], groupAReordered.AffectedUserIds);
        Assert.Equal(2, await store.GetRevocationEpochAsync("42"));
        Assert.Equal(1, await store.GetRevocationEpochAsync("43"));

        // Setting Alice's own list equal to Group A's current list does NOT bump epoch.
        var aliceEqualToGroup = await store.SetUserProviderListAsync(
            new SetUserProviderListCommand("42", listBluefireXtream, "root"));
        Assert.NotNull(aliceEqualToGroup);
        Assert.Empty(aliceEqualToGroup.AffectedUserIds);
        Assert.Equal(2, aliceEqualToGroup.User.RevocationEpoch);

        // Clearing Alice's own list back to NULL keeps the same effective list -> no bump.
        var aliceBackToNull = await store.SetUserProviderListAsync(
            new SetUserProviderListCommand("42", null, "root"));
        Assert.NotNull(aliceBackToNull);
        Assert.Empty(aliceBackToNull.AffectedUserIds);
        Assert.Equal(2, aliceBackToNull.User.RevocationEpoch);

        // Give Group B the exact same list as Group A -> moving Alice A -> B does NOT bump.
        await store.SetGroupProviderListAsync(
            new SetGroupProviderListCommand(groupB.Id, listBluefireXtream, "root"));

        var aliceToB = await store.SetUserGroupAsync(new SetUserGroupCommand("42", groupB.Id, "root"));
        Assert.NotNull(aliceToB);
        Assert.Equal(groupB.Id, aliceToB.GroupId);
        Assert.Equal(2, aliceToB.RevocationEpoch);

        // Moving Alice from Group B (listBluefireXtream) to Group C (null) DOES bump (2 -> 3).
        var aliceToC = await store.SetUserGroupAsync(new SetUserGroupCommand("42", groupC.Id, "root"));
        Assert.NotNull(aliceToC);
        Assert.Equal(groupC.Id, aliceToC.GroupId);
        Assert.Equal(3, aliceToC.RevocationEpoch);

        // Moving Bob (who has his own list) from Group A to Group C does NOT bump.
        var bobToC = await store.SetUserGroupAsync(new SetUserGroupCommand("43", groupC.Id, "root"));
        Assert.NotNull(bobToC);
        Assert.Equal(1, bobToC.RevocationEpoch);

        // UpsertEnabledUserAsync (MetadataOnly) changing group with different list bumps epoch (3 -> 4).
        var aliceMetaMove = await store.UpsertEnabledUserAsync(new UpsertEnabledUserCommand(
            "42", "alice", "boxd", 2, 501, "grainwave_42", null, null, "root",
            MetadataOnly: true, UpdateGroupId: true, GroupId: groupB.Id));
        Assert.Equal(4, aliceMetaMove.RevocationEpoch);

        // UpsertEnabledUserAsync (MetadataOnly) moving to equal-list Group A does NOT bump.
        var aliceMetaEqual = await store.UpsertEnabledUserAsync(new UpsertEnabledUserCommand(
            "42", "alice", "boxd", 2, 501, "grainwave_42", null, null, "root",
            MetadataOnly: true, UpdateGroupId: true, GroupId: groupA.Id));
        Assert.Equal(4, aliceMetaEqual.RevocationEpoch);

        // UpsertEnabledUserAsync (full upsert) moving to Group C (null) bumps epoch (4 -> 5).
        var aliceFullMove = await store.UpsertEnabledUserAsync(new UpsertEnabledUserCommand(
            "42", "alice", "boxd", 2, 501, "grainwave_42", "k1b", "x1b", "root",
            UpdateGroupId: true, GroupId: groupC.Id));
        Assert.Equal(5, aliceFullMove.RevocationEpoch);

        // DisableUserAsync on an already-disabled user bumps epoch on group move only when effective list changes.
        var disabledOnce = await store.DisableUserAsync(new DisableUserCommand("42", null, null, null, "root"));
        Assert.Equal(6, disabledOnce.User.RevocationEpoch);

        var disabledMoveSame = await store.DisableUserAsync(new DisableUserCommand(
            "42", null, null, null, "root", UpdateGroupId: true, GroupId: null));
        Assert.Equal(6, disabledMoveSame.User.RevocationEpoch);

        var disabledMoveDifferent = await store.DisableUserAsync(new DisableUserCommand(
            "42", null, null, null, "root", UpdateGroupId: true, GroupId: groupA.Id));
        Assert.Equal(7, disabledMoveDifferent.User.RevocationEpoch);

        // Atomicity: a failure while bumping member epochs rolls back the group list write too.
        await using (var conn = new SqliteConnection($"Data Source={dbPath}"))
        {
            await conn.OpenAsync();
            await conn.ExecuteAsync(
                """
                CREATE TRIGGER block_provider_epoch_bump
                BEFORE UPDATE ON users
                BEGIN
                    SELECT RAISE(ABORT, 'blocked');
                END;
                """);
        }

        await Assert.ThrowsAsync<SqliteException>(() =>
            store.SetGroupProviderListAsync(new SetGroupProviderListCommand(groupA.Id, listPrimehub, "root")));

        Assert.Equal(listBluefireXtream, (await store.FindGroupAsync(groupA.Id))!.ProviderList);
        Assert.Equal(7, await store.GetRevocationEpochAsync("42"));
    }

    public void Dispose()
    {
        SqliteConnection.ClearAllPools();
        if (Directory.Exists(_tempDir))
        {
            try
            {
                Directory.Delete(_tempDir, recursive: true);
            }
            catch (IOException)
            {
                // Best-effort temp cleanup.
            }
        }
    }

    private SecretProtector CreateProtector(string keyPath) =>
        new(new DataKeyProvider(Options.Create(new GatewayOptions
        {
            SiloBaseUrl = "http://127.0.0.1:8095",
            DataDir = _tempDir,
            DataKeyFile = keyPath,
        })));

    private static string ReadEmbeddedMigrationSql(string migrationId)
    {
        var assembly = typeof(SqliteStore).Assembly;
        var resourceName = $"Grainwave.LiveGateway.Storage.Migrations.{migrationId}";
        using var stream = assembly.GetManifestResourceStream(resourceName)
            ?? throw new InvalidOperationException($"Missing embedded migration '{resourceName}'.");
        using var reader = new StreamReader(stream);
        return reader.ReadToEnd();
    }
}
