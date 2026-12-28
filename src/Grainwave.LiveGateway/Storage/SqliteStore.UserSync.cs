// SPDX-License-Identifier: AGPL-3.0-or-later
using System.Buffers.Binary;
using System.Data;
using System.Data.Common;
using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using Dapper;
using Microsoft.Data.Sqlite;

namespace Grainwave.LiveGateway.Storage;

public sealed partial class SqliteStore
{
    public const int MaxSyncItems = 500;
    public const int MaxChannelOrderItems = 10_000;

    private enum ChannelListKind
    {
        Favorites,
        ChannelOrder,
    }

    public async Task<UserSyncCollection<string>> GetFavoritesAsync(
        string siloUserId,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(siloUserId);

        await using var connection = await OpenReadyConnectionAsync(cancellationToken);
        return await ReadChannelListCollectionAsync(
            connection,
            transaction: null,
            ChannelListKind.Favorites,
            siloUserId,
            cancellationToken);
    }

    public Task<UserSyncMutationResult<string>> PutFavoritesAsync(
        string siloUserId,
        IReadOnlyList<string> channelIds,
        IfMatchCondition ifMatch,
        CancellationToken cancellationToken = default) =>
        PutChannelListAsync(ChannelListKind.Favorites, siloUserId, channelIds, ifMatch, allowedChannelIds: null, cancellationToken);

    public Task<UserSyncMutationResult<string>> PutFavoritesAsync(
        string siloUserId,
        IReadOnlyList<string> channelIds,
        IfMatchCondition ifMatch,
        IReadOnlySet<int>? allowedChannelIds,
        CancellationToken cancellationToken = default) =>
        PutChannelListAsync(ChannelListKind.Favorites, siloUserId, channelIds, ifMatch, allowedChannelIds, cancellationToken);

    public async Task<UserSyncCollection<string>> GetChannelOrderAsync(
        string siloUserId,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(siloUserId);

        await using var connection = await OpenReadyConnectionAsync(cancellationToken);
        return await ReadChannelListCollectionAsync(
            connection,
            transaction: null,
            ChannelListKind.ChannelOrder,
            siloUserId,
            cancellationToken);
    }

    public Task<UserSyncMutationResult<string>> PutChannelOrderAsync(
        string siloUserId,
        IReadOnlyList<string> channelIds,
        IfMatchCondition ifMatch,
        CancellationToken cancellationToken = default) =>
        PutChannelListAsync(ChannelListKind.ChannelOrder, siloUserId, channelIds, ifMatch, allowedChannelIds: null, cancellationToken);

    public Task<UserSyncMutationResult<string>> PutChannelOrderAsync(
        string siloUserId,
        IReadOnlyList<string> channelIds,
        IfMatchCondition ifMatch,
        IReadOnlySet<int>? allowedChannelIds,
        CancellationToken cancellationToken = default) =>
        PutChannelListAsync(ChannelListKind.ChannelOrder, siloUserId, channelIds, ifMatch, allowedChannelIds, cancellationToken);

    public async Task<IReadOnlyList<UserFollow>> GetFollowsAsync(
        string siloUserId,
        CancellationToken cancellationToken = default)
    {
        var collection = await GetFollowsCollectionAsync(siloUserId, cancellationToken);
        return collection.Items;
    }

    public async Task<UserSyncCollection<UserFollow>> GetFollowsCollectionAsync(
        string siloUserId,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(siloUserId);

        await using var connection = await OpenReadyConnectionAsync(cancellationToken);
        return await ReadFollowsCollectionAsync(connection, transaction: null, siloUserId, cancellationToken);
    }

    public async Task<UserSyncMutationResult<UserFollow>> UpsertFollowAsync(
        string siloUserId,
        UserFollow follow,
        IfMatchCondition ifMatch,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(siloUserId);
        ArgumentNullException.ThrowIfNull(follow);
        ArgumentException.ThrowIfNullOrWhiteSpace(follow.TeamKey);
        ArgumentException.ThrowIfNullOrWhiteSpace(follow.League);
        ArgumentNullException.ThrowIfNull(ifMatch);

        await using var connection = await OpenReadyConnectionAsync(cancellationToken);
        await using var transaction = await connection.BeginTransactionAsync(IsolationLevel.Serializable, cancellationToken);

        var current = await ReadFollowsCollectionAsync(connection, transaction, siloUserId, cancellationToken);
        if (!ifMatch.Matches(current.ETag))
        {
            return new UserSyncMutationResult<UserFollow>(UserSyncMutationStatus.PreconditionFailed, null);
        }

        var teamKeys = await ReadTeamKeyIndexAsync(connection, transaction, [follow.League], cancellationToken);
        var canonical = teamKeys.Canonicalize(follow);
        if (current.Items.Any(item => teamKeys.Canonicalize(item) == canonical))
        {
            await transaction.CommitAsync(cancellationToken);
            return new UserSyncMutationResult<UserFollow>(UserSyncMutationStatus.Succeeded, current);
        }

        if (current.Items.Count >= MaxSyncItems)
        {
            return new UserSyncMutationResult<UserFollow>(UserSyncMutationStatus.LimitExceeded, null);
        }

        await connection.ExecuteAsync(
            new CommandDefinition(
                """
                INSERT INTO follows (silo_user_id, team_key, league)
                VALUES (@SiloUserId, @TeamKey, @League);
                """,
                new
                {
                    SiloUserId = siloUserId,
                    canonical.TeamKey,
                    canonical.League,
                },
                transaction: transaction,
                cancellationToken: cancellationToken));

        var updated = await ReadFollowsCollectionAsync(connection, transaction, siloUserId, cancellationToken);
        await transaction.CommitAsync(cancellationToken);
        return new UserSyncMutationResult<UserFollow>(UserSyncMutationStatus.Succeeded, updated);
    }

    public async Task<UserSyncMutationResult<UserFollow>> DeleteFollowAsync(
        string siloUserId,
        string teamKey,
        string league,
        IfMatchCondition ifMatch,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(siloUserId);
        ArgumentException.ThrowIfNullOrWhiteSpace(teamKey);
        ArgumentException.ThrowIfNullOrWhiteSpace(league);
        ArgumentNullException.ThrowIfNull(ifMatch);

        await using var connection = await OpenReadyConnectionAsync(cancellationToken);
        await using var transaction = await connection.BeginTransactionAsync(IsolationLevel.Serializable, cancellationToken);

        var current = await ReadFollowsCollectionAsync(connection, transaction, siloUserId, cancellationToken);
        if (!ifMatch.Matches(current.ETag))
        {
            return new UserSyncMutationResult<UserFollow>(UserSyncMutationStatus.PreconditionFailed, null);
        }

        var teamKeys = await ReadTeamKeyIndexAsync(connection, transaction, [league], cancellationToken);
        var canonical = teamKeys.Canonicalize(new UserFollow(teamKey, league));
        var matches = current.Items
            .Where(item => teamKeys.Canonicalize(item) == canonical)
            .Select(item => new { SiloUserId = siloUserId, item.TeamKey, item.League })
            .ToList();
        if (matches.Count == 0)
        {
            return new UserSyncMutationResult<UserFollow>(UserSyncMutationStatus.NotFound, null);
        }

        await connection.ExecuteAsync(
            new CommandDefinition(
                """
                DELETE FROM follows
                WHERE silo_user_id = @SiloUserId
                  AND team_key = @TeamKey
                  AND league = @League;
                """,
                matches,
                transaction: transaction,
                cancellationToken: cancellationToken));

        var updated = await ReadFollowsCollectionAsync(connection, transaction, siloUserId, cancellationToken);
        await transaction.CommitAsync(cancellationToken);
        return new UserSyncMutationResult<UserFollow>(UserSyncMutationStatus.Succeeded, updated);
    }

    public async Task<UserSyncCollection<UserReminder>> GetRemindersAsync(
        string siloUserId,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(siloUserId);

        await using var connection = await OpenReadyConnectionAsync(cancellationToken);
        return await ReadRemindersCollectionAsync(connection, transaction: null, siloUserId, cancellationToken);
    }

    public async Task<UserSyncMutationResult<UserReminder>> UpsertReminderAsync(
        string siloUserId,
        UserReminder reminder,
        IfMatchCondition ifMatch,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(siloUserId);
        ArgumentNullException.ThrowIfNull(reminder);
        ArgumentException.ThrowIfNullOrWhiteSpace(reminder.Kind);
        ArgumentException.ThrowIfNullOrWhiteSpace(reminder.RefId);
        ArgumentException.ThrowIfNullOrWhiteSpace(reminder.ChannelId);
        ArgumentException.ThrowIfNullOrWhiteSpace(reminder.Title);
        ArgumentNullException.ThrowIfNull(ifMatch);

        await using var connection = await OpenReadyConnectionAsync(cancellationToken);
        await using var transaction = await connection.BeginTransactionAsync(IsolationLevel.Serializable, cancellationToken);

        var current = await ReadRemindersCollectionAsync(connection, transaction, siloUserId, cancellationToken);
        if (!ifMatch.Matches(current.ETag))
        {
            return new UserSyncMutationResult<UserReminder>(UserSyncMutationStatus.PreconditionFailed, null);
        }

        var alreadyExists = current.Items.Any(item =>
            string.Equals(item.Kind, reminder.Kind, StringComparison.Ordinal)
            && string.Equals(item.RefId, reminder.RefId, StringComparison.Ordinal));

        if (!alreadyExists && current.Items.Count >= MaxSyncItems)
        {
            return new UserSyncMutationResult<UserReminder>(UserSyncMutationStatus.LimitExceeded, null);
        }

        var startUtcIso = reminder.StartUtc.ToUniversalTime().ToString("O", CultureInfo.InvariantCulture);
        await connection.ExecuteAsync(
            new CommandDefinition(
                """
                INSERT INTO reminders (silo_user_id, kind, ref_id, channel_id, start_utc, title)
                VALUES (@SiloUserId, @Kind, @RefId, @ChannelId, @StartUtc, @Title)
                ON CONFLICT(silo_user_id, kind, ref_id) DO UPDATE SET
                    channel_id = excluded.channel_id,
                    start_utc  = excluded.start_utc,
                    title      = excluded.title;
                """,
                new
                {
                    SiloUserId = siloUserId,
                    reminder.Kind,
                    reminder.RefId,
                    reminder.ChannelId,
                    StartUtc = startUtcIso,
                    reminder.Title,
                },
                transaction: transaction,
                cancellationToken: cancellationToken));

        var updated = await ReadRemindersCollectionAsync(connection, transaction, siloUserId, cancellationToken);
        await transaction.CommitAsync(cancellationToken);
        return new UserSyncMutationResult<UserReminder>(UserSyncMutationStatus.Succeeded, updated);
    }

    public async Task<UserSyncMutationResult<UserReminder>> DeleteReminderAsync(
        string siloUserId,
        string kind,
        string refId,
        IfMatchCondition ifMatch,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(siloUserId);
        ArgumentException.ThrowIfNullOrWhiteSpace(kind);
        ArgumentException.ThrowIfNullOrWhiteSpace(refId);
        ArgumentNullException.ThrowIfNull(ifMatch);

        await using var connection = await OpenReadyConnectionAsync(cancellationToken);
        await using var transaction = await connection.BeginTransactionAsync(IsolationLevel.Serializable, cancellationToken);

        var current = await ReadRemindersCollectionAsync(connection, transaction, siloUserId, cancellationToken);
        if (!ifMatch.Matches(current.ETag))
        {
            return new UserSyncMutationResult<UserReminder>(UserSyncMutationStatus.PreconditionFailed, null);
        }

        var affected = await connection.ExecuteAsync(
            new CommandDefinition(
                """
                DELETE FROM reminders
                WHERE silo_user_id = @SiloUserId
                  AND kind = @Kind
                  AND ref_id = @RefId;
                """,
                new
                {
                    SiloUserId = siloUserId,
                    Kind = kind,
                    RefId = refId,
                },
                transaction: transaction,
                cancellationToken: cancellationToken));

        if (affected == 0)
        {
            return new UserSyncMutationResult<UserReminder>(UserSyncMutationStatus.NotFound, null);
        }

        var updated = await ReadRemindersCollectionAsync(connection, transaction, siloUserId, cancellationToken);
        await transaction.CommitAsync(cancellationToken);
        return new UserSyncMutationResult<UserReminder>(UserSyncMutationStatus.Succeeded, updated);
    }

    private async Task<UserSyncMutationResult<string>> PutChannelListAsync(
        ChannelListKind kind,
        string siloUserId,
        IReadOnlyList<string> channelIds,
        IfMatchCondition ifMatch,
        IReadOnlySet<int>? allowedChannelIds,
        CancellationToken cancellationToken)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(siloUserId);
        ArgumentNullException.ThrowIfNull(channelIds);
        ArgumentNullException.ThrowIfNull(ifMatch);

        var maxItems = kind == ChannelListKind.ChannelOrder ? MaxChannelOrderItems : MaxSyncItems;
        if (channelIds.Count > maxItems)
        {
            return new UserSyncMutationResult<string>(UserSyncMutationStatus.LimitExceeded, null);
        }

        var seen = new HashSet<string>(channelIds.Count, StringComparer.Ordinal);
        var normalized = new List<string>(channelIds.Count);
        foreach (var channelId in channelIds)
        {
            if (string.IsNullOrWhiteSpace(channelId))
            {
                throw new ArgumentException("Channel IDs cannot be null or whitespace.", nameof(channelIds));
            }

            var trimmed = channelId.Trim();
            if (!seen.Add(trimmed))
            {
                throw new ArgumentException($"Duplicate channel ID '{trimmed}'.", nameof(channelIds));
            }

            normalized.Add(trimmed);
        }

        await using var connection = await OpenReadyConnectionAsync(cancellationToken);
        await using var transaction = await connection.BeginTransactionAsync(IsolationLevel.Serializable, cancellationToken);

        var current = await ReadChannelListCollectionAsync(connection, transaction, kind, siloUserId, cancellationToken);
        if (!ifMatch.Matches(current.ETag))
        {
            return new UserSyncMutationResult<string>(UserSyncMutationStatus.PreconditionFailed, null);
        }

        var toStore = allowedChannelIds is null
            ? normalized
            : MergeChannelListPreservingHidden(current.Items, normalized, allowedChannelIds);

        if (toStore.Count > maxItems)
        {
            return new UserSyncMutationResult<string>(UserSyncMutationStatus.LimitExceeded, null);
        }

        var deleteSql = kind == ChannelListKind.Favorites
            ? "DELETE FROM favorites WHERE silo_user_id = @SiloUserId;"
            : "DELETE FROM channel_order WHERE silo_user_id = @SiloUserId;";

        await connection.ExecuteAsync(
            new CommandDefinition(deleteSql, new { SiloUserId = siloUserId }, transaction: transaction, cancellationToken: cancellationToken));

        if (toStore.Count > 0)
        {
            var insertSql = kind == ChannelListKind.Favorites
                ? "INSERT INTO favorites (silo_user_id, channel_id, position) VALUES (@SiloUserId, @ChannelId, @Position);"
                : "INSERT INTO channel_order (silo_user_id, channel_id, position) VALUES (@SiloUserId, @ChannelId, @Position);";

            var rows = new ChannelListInsertRow[toStore.Count];
            for (var i = 0; i < toStore.Count; i++)
            {
                rows[i] = new ChannelListInsertRow(siloUserId, toStore[i], i);
            }

            await connection.ExecuteAsync(
                new CommandDefinition(insertSql, rows, transaction: transaction, cancellationToken: cancellationToken));
        }

        var updated = new UserSyncCollection<string>(
            toStore,
            ComputeChannelListETag(kind, siloUserId, toStore));
        await transaction.CommitAsync(cancellationToken);
        return new UserSyncMutationResult<string>(UserSyncMutationStatus.Succeeded, updated);
    }

    /// <summary>
    /// Merges an incoming favorites or channel-order write for a provider-limited user: visible
    /// ids come from <paramref name="requested"/> in request order, while each stored id hidden
    /// by <paramref name="allowedChannelIds"/> stays directly after the nearest preceding stored
    /// id still present in the result (or at the start if none remain).
    /// </summary>
    internal static List<string> MergeChannelListPreservingHidden(
        IReadOnlyList<string> stored,
        IReadOnlyList<string> requested,
        IReadOnlySet<int> allowedChannelIds)
    {
        var visibleFromRequest = new List<string>(requested.Count);
        var visibleFromRequestSet = new HashSet<string>(requested.Count, StringComparer.Ordinal);
        for (var i = 0; i < requested.Count; i++)
        {
            var id = requested[i];
            if (IsVisibleChannelId(id, allowedChannelIds) && visibleFromRequestSet.Add(id))
            {
                visibleFromRequest.Add(id);
            }
        }

        List<string>? leadingHidden = null;
        Dictionary<string, List<string>>? hiddenAfter = null;
        string? lastPresentVisible = null;
        var hiddenCount = 0;

        for (var i = 0; i < stored.Count; i++)
        {
            var id = stored[i];
            if (IsVisibleChannelId(id, allowedChannelIds))
            {
                if (visibleFromRequestSet.Contains(id))
                {
                    lastPresentVisible = id;
                }
            }
            else
            {
                hiddenCount++;
                if (lastPresentVisible is null)
                {
                    leadingHidden ??= [];
                    leadingHidden.Add(id);
                }
                else
                {
                    hiddenAfter ??= new Dictionary<string, List<string>>(StringComparer.Ordinal);
                    if (!hiddenAfter.TryGetValue(lastPresentVisible, out var bucket))
                    {
                        bucket = [];
                        hiddenAfter[lastPresentVisible] = bucket;
                    }

                    bucket.Add(id);
                }
            }
        }

        if (hiddenCount == 0)
        {
            return visibleFromRequest;
        }

        var merged = new List<string>(visibleFromRequest.Count + hiddenCount);
        if (leadingHidden is not null)
        {
            merged.AddRange(leadingHidden);
        }

        for (var i = 0; i < visibleFromRequest.Count; i++)
        {
            var visibleId = visibleFromRequest[i];
            merged.Add(visibleId);
            if (hiddenAfter is not null && hiddenAfter.TryGetValue(visibleId, out var attached))
            {
                merged.AddRange(attached);
            }
        }

        return merged;
    }

    private static bool IsVisibleChannelId(string channelId, IReadOnlySet<int> allowedChannelIds) =>
        channelId.Length > 0
        && channelId[0] != '0'
        && int.TryParse(channelId, NumberStyles.None, CultureInfo.InvariantCulture, out var numericId)
        && numericId > 0
        && allowedChannelIds.Contains(numericId);

    private static async Task<UserSyncCollection<string>> ReadChannelListCollectionAsync(
        SqliteConnection connection,
        DbTransaction? transaction,
        ChannelListKind kind,
        string siloUserId,
        CancellationToken cancellationToken)
    {
        var sql = kind == ChannelListKind.Favorites
            ? """
              SELECT channel_id
              FROM favorites
              WHERE silo_user_id = @SiloUserId
              ORDER BY position ASC, rowid ASC;
              """
            : """
              SELECT channel_id
              FROM channel_order
              WHERE silo_user_id = @SiloUserId
              ORDER BY position ASC, rowid ASC;
              """;

        var items = (await connection.QueryAsync<string>(
                new CommandDefinition(
                    sql,
                    new { SiloUserId = siloUserId },
                    transaction: transaction,
                    cancellationToken: cancellationToken)))
            .ToList();

        return new UserSyncCollection<string>(
            items,
            ComputeChannelListETag(kind, siloUserId, items));
    }

    private static async Task<UserSyncCollection<UserFollow>> ReadFollowsCollectionAsync(
        SqliteConnection connection,
        DbTransaction? transaction,
        string siloUserId,
        CancellationToken cancellationToken)
    {
        var rows = (await connection.QueryAsync<FollowRow>(
                new CommandDefinition(
                    """
                    SELECT team_key AS TeamKey,
                           league   AS League
                    FROM follows
                    WHERE silo_user_id = @SiloUserId
                    ORDER BY rowid ASC;
                    """,
                    new { SiloUserId = siloUserId },
                    transaction: transaction,
                    cancellationToken: cancellationToken)))
            .Select(static r => new UserFollow(r.TeamKey, r.League))
            .ToList();

        return new UserSyncCollection<UserFollow>(
            rows,
            ComputeFollowsETag(siloUserId, rows));
    }

    private static async Task<UserSyncCollection<UserReminder>> ReadRemindersCollectionAsync(
        SqliteConnection connection,
        DbTransaction? transaction,
        string siloUserId,
        CancellationToken cancellationToken)
    {
        var rows = (await connection.QueryAsync<ReminderRow>(
                new CommandDefinition(
                    """
                    SELECT kind       AS Kind,
                           ref_id     AS RefId,
                           channel_id AS ChannelId,
                           start_utc  AS StartUtc,
                           title      AS Title
                    FROM reminders
                    WHERE silo_user_id = @SiloUserId
                    ORDER BY start_utc ASC, kind ASC, ref_id ASC;
                    """,
                    new { SiloUserId = siloUserId },
                    transaction: transaction,
                    cancellationToken: cancellationToken)))
            .Select(static r => new UserReminder(
                r.Kind,
                r.RefId,
                r.ChannelId,
                DateTimeOffset.Parse(r.StartUtc, CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind).ToUniversalTime(),
                r.Title))
            .ToList();

        return new UserSyncCollection<UserReminder>(
            rows,
            ComputeRemindersETag(siloUserId, rows));
    }

    private static string ComputeChannelListETag(
        ChannelListKind kind,
        string siloUserId,
        IReadOnlyList<string> channelIds)
    {
        using var hasher = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        WriteHashString(hasher, kind == ChannelListKind.Favorites ? "favorites-v1" : "channel-order-v1");
        WriteHashString(hasher, siloUserId);
        WriteHashInt32(hasher, channelIds.Count);
        for (var i = 0; i < channelIds.Count; i++)
        {
            WriteHashString(hasher, channelIds[i]);
        }

        return Convert.ToHexStringLower(hasher.GetHashAndReset());
    }

    private static string ComputeFollowsETag(
        string siloUserId,
        IReadOnlyList<UserFollow> follows)
    {
        using var hasher = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        WriteHashString(hasher, "follows-v1");
        WriteHashString(hasher, siloUserId);
        WriteHashInt32(hasher, follows.Count);
        for (var i = 0; i < follows.Count; i++)
        {
            WriteHashString(hasher, follows[i].TeamKey);
            WriteHashString(hasher, follows[i].League);
        }

        return Convert.ToHexStringLower(hasher.GetHashAndReset());
    }

    private static string ComputeRemindersETag(
        string siloUserId,
        IReadOnlyList<UserReminder> reminders)
    {
        using var hasher = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        WriteHashString(hasher, "reminders-v1");
        WriteHashString(hasher, siloUserId);
        WriteHashInt32(hasher, reminders.Count);
        for (var i = 0; i < reminders.Count; i++)
        {
            var r = reminders[i];
            WriteHashString(hasher, r.Kind);
            WriteHashString(hasher, r.RefId);
            WriteHashString(hasher, r.ChannelId);
            WriteHashInt64(hasher, r.StartUtc.UtcTicks);
            WriteHashString(hasher, r.Title);
        }

        return Convert.ToHexStringLower(hasher.GetHashAndReset());
    }

    private static void WriteHashInt32(IncrementalHash hasher, int value)
    {
        Span<byte> buffer = stackalloc byte[sizeof(int)];
        BinaryPrimitives.WriteInt32LittleEndian(buffer, value);
        hasher.AppendData(buffer);
    }

    private static void WriteHashInt64(IncrementalHash hasher, long value)
    {
        Span<byte> buffer = stackalloc byte[sizeof(long)];
        BinaryPrimitives.WriteInt64LittleEndian(buffer, value);
        hasher.AppendData(buffer);
    }

    private static void WriteHashString(IncrementalHash hasher, string value)
    {
        var bytes = Encoding.UTF8.GetBytes(value);
        WriteHashInt32(hasher, bytes.Length);
        hasher.AppendData(bytes);
    }

    private sealed record ChannelListInsertRow(string SiloUserId, string ChannelId, int Position);

    private sealed class FollowRow
    {
        public string TeamKey { get; init; } = string.Empty;
        public string League { get; init; } = string.Empty;
    }

    private sealed class ReminderRow
    {
        public string Kind { get; init; } = string.Empty;
        public string RefId { get; init; } = string.Empty;
        public string ChannelId { get; init; } = string.Empty;
        public string StartUtc { get; init; } = string.Empty;
        public string Title { get; init; } = string.Empty;
    }
}
