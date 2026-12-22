// SPDX-License-Identifier: AGPL-3.0-or-later
using System.Data;
using System.Globalization;
using Dapper;
using Grainwave.LiveGateway.Sports;
using Grainwave.Sports;
using Microsoft.Data.Sqlite;

namespace Grainwave.LiveGateway.Storage;

public sealed partial class SqliteStore
{
    /// <summary>
    /// Prefix of the <c>schema_migrations</c> ids that mark a league's follows as migrated. The rows
    /// need the ESPN catalogue, so this migration cannot be one of the embedded SQL files.
    /// </summary>
    private const string FollowMigrationIdPrefix = "follows_espn_ids:";

    public async Task<StoredSportsTeamCatalog> GetSportsTeamCatalogAsync(
        CancellationToken cancellationToken = default)
    {
        await using var connection = await OpenReadyConnectionAsync(cancellationToken);

        var revision = await connection.QuerySingleOrDefaultAsync<long?>(
            new CommandDefinition(
                "SELECT revision FROM sports_team_catalog_state WHERE id = 1;",
                cancellationToken: cancellationToken)) ?? 0L;

        var rows = await connection.QueryAsync<SportsTeamRow>(
            new CommandDefinition(
                """
                SELECT league             AS League,
                       espn_id            AS EspnId,
                       display_name       AS DisplayName,
                       short_display_name AS ShortDisplayName,
                       abbreviation       AS Abbreviation,
                       location           AS Location,
                       nickname           AS Nickname,
                       color              AS Color,
                       alt_color          AS AltColor,
                       logo               AS Logo,
                       fetched_at         AS FetchedAt
                FROM sports_teams
                ORDER BY league ASC, espn_id ASC;
                """,
                cancellationToken: cancellationToken));

        var teams = rows.Select(static row => new StoredSportsTeam(
            row.League,
            row.EspnId,
            row.DisplayName,
            row.ShortDisplayName,
            row.Abbreviation,
            row.Location,
            row.Nickname,
            row.Color,
            row.AltColor,
            row.Logo,
            ParseTimestamp(row.FetchedAt))).ToList();

        return new StoredSportsTeamCatalog(revision, teams);
    }

    public async Task<ReplaceLeagueTeamsResult> ReplaceLeagueTeamsAsync(
        string league,
        IReadOnlyList<StoredSportsTeam> teams,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(league);
        ArgumentNullException.ThrowIfNull(teams);

        var normalizedLeague = league.Trim().ToLowerInvariant();
        var incoming = teams
            .Select(t => t with { League = normalizedLeague })
            .OrderBy(static t => t.EspnId, StringComparer.Ordinal)
            .ToList();

        var fetchedAtIso = incoming.Count > 0
            ? incoming.Max(static t => t.FetchedAt).ToUniversalTime().ToString("O", CultureInfo.InvariantCulture)
            : NowIso();

        await using var connection = await OpenReadyConnectionAsync(cancellationToken);
        await using var transaction = await connection.BeginTransactionAsync(IsolationLevel.Serializable, cancellationToken);

        var currentRevision = await connection.QuerySingleOrDefaultAsync<long?>(
            new CommandDefinition(
                "SELECT revision FROM sports_team_catalog_state WHERE id = 1;",
                transaction: transaction,
                cancellationToken: cancellationToken)) ?? 0L;

        var existingRows = (await connection.QueryAsync<SportsTeamRow>(
            new CommandDefinition(
                """
                SELECT league             AS League,
                       espn_id            AS EspnId,
                       display_name       AS DisplayName,
                       short_display_name AS ShortDisplayName,
                       abbreviation       AS Abbreviation,
                       location           AS Location,
                       nickname           AS Nickname,
                       color              AS Color,
                       alt_color          AS AltColor,
                       logo               AS Logo,
                       fetched_at         AS FetchedAt
                FROM sports_teams
                WHERE league = @League
                ORDER BY espn_id ASC;
                """,
                new { League = normalizedLeague },
                transaction: transaction,
                cancellationToken: cancellationToken))).ToList();

        var changed = !TeamContentEquals(existingRows, incoming);
        if (!changed)
        {
            if (existingRows.Count > 0)
            {
                await connection.ExecuteAsync(
                    new CommandDefinition(
                        "UPDATE sports_teams SET fetched_at = @FetchedAt WHERE league = @League;",
                        new { League = normalizedLeague, FetchedAt = fetchedAtIso },
                        transaction: transaction,
                        cancellationToken: cancellationToken));
            }

            await transaction.CommitAsync(cancellationToken);
            return new ReplaceLeagueTeamsResult(currentRevision, Changed: false);
        }

        await connection.ExecuteAsync(
            new CommandDefinition(
                "DELETE FROM sports_teams WHERE league = @League;",
                new { League = normalizedLeague },
                transaction: transaction,
                cancellationToken: cancellationToken));

        if (incoming.Count > 0)
        {
            const string insertSql = """
                INSERT INTO sports_teams (
                    league,
                    espn_id,
                    display_name,
                    short_display_name,
                    abbreviation,
                    location,
                    nickname,
                    color,
                    alt_color,
                    logo,
                    fetched_at)
                VALUES (
                    @League,
                    @EspnId,
                    @DisplayName,
                    @ShortDisplayName,
                    @Abbreviation,
                    @Location,
                    @Nickname,
                    @Color,
                    @AltColor,
                    @Logo,
                    @FetchedAt);
                """;

            var parameters = incoming.Select(t => new
            {
                League = normalizedLeague,
                t.EspnId,
                t.DisplayName,
                t.ShortDisplayName,
                t.Abbreviation,
                t.Location,
                t.Nickname,
                t.Color,
                t.AltColor,
                t.Logo,
                FetchedAt = t.FetchedAt.ToUniversalTime().ToString("O", CultureInfo.InvariantCulture),
            });

            await connection.ExecuteAsync(
                new CommandDefinition(insertSql, parameters, transaction: transaction, cancellationToken: cancellationToken));
        }

        var nextRevision = currentRevision + 1;
        await connection.ExecuteAsync(
            new CommandDefinition(
                """
                INSERT INTO sports_team_catalog_state (id, revision, updated_at)
                VALUES (1, @Revision, @UpdatedAt)
                ON CONFLICT(id) DO UPDATE SET
                    revision   = excluded.revision,
                    updated_at = excluded.updated_at;
                """,
                new { Revision = nextRevision, UpdatedAt = NowIso() },
                transaction: transaction,
                cancellationToken: cancellationToken));

        await transaction.CommitAsync(cancellationToken);
        return new ReplaceLeagueTeamsResult(nextRevision, Changed: true);
    }

    public async Task<int> MigrateFollowKeysAsync(CancellationToken cancellationToken = default)
    {
        await using var connection = await OpenReadyConnectionAsync(cancellationToken);
        await using var transaction = await connection.BeginTransactionAsync(IsolationLevel.Serializable, cancellationToken);

        // Each league counts on its own: ESPN may have answered for only some of them so far.
        var leagues = (await connection.QueryAsync<string>(
            new CommandDefinition(
                """
                SELECT DISTINCT league
                FROM sports_teams
                WHERE @Prefix || league NOT IN (SELECT id FROM schema_migrations);
                """,
                new { Prefix = FollowMigrationIdPrefix },
                transaction: transaction,
                cancellationToken: cancellationToken))).ToList();
        if (leagues.Count == 0)
        {
            return 0;
        }

        var teamKeys = await ReadTeamKeyIndexAsync(connection, transaction, leagues, cancellationToken);
        var follows = await connection.QueryAsync<StoredFollowRow>(
            new CommandDefinition(
                """
                SELECT rowid        AS RowId,
                       silo_user_id AS SiloUserId,
                       team_key     AS TeamKey,
                       league       AS League
                FROM follows
                ORDER BY rowid ASC;
                """,
                transaction: transaction,
                cancellationToken: cancellationToken));

        var changed = 0;
        foreach (var sameTeam in follows.GroupBy(row =>
                     (row.SiloUserId, Follow: teamKeys.Canonicalize(new UserFollow(row.TeamKey, row.League)))))
        {
            // The oldest row stays, so the user's follow order does not change.
            var kept = sameTeam.First();
            var duplicates = sameTeam.Skip(1).Select(static row => new { row.RowId }).ToList();
            if (duplicates.Count > 0)
            {
                changed += await connection.ExecuteAsync(
                    new CommandDefinition(
                        "DELETE FROM follows WHERE rowid = @RowId;",
                        duplicates,
                        transaction: transaction,
                        cancellationToken: cancellationToken));
            }

            var canonical = sameTeam.Key.Follow;
            if (canonical != new UserFollow(kept.TeamKey, kept.League))
            {
                changed += await connection.ExecuteAsync(
                    new CommandDefinition(
                        "UPDATE follows SET team_key = @TeamKey, league = @League WHERE rowid = @RowId;",
                        new { canonical.TeamKey, canonical.League, kept.RowId },
                        transaction: transaction,
                        cancellationToken: cancellationToken));
            }
        }

        var appliedAt = NowIso();
        await connection.ExecuteAsync(
            new CommandDefinition(
                "INSERT INTO schema_migrations (id, applied_at) VALUES (@Id, @AppliedAt);",
                leagues.Select(league => new { Id = FollowMigrationIdPrefix + league, AppliedAt = appliedAt }),
                transaction: transaction,
                cancellationToken: cancellationToken));

        await transaction.CommitAsync(cancellationToken);
        return changed;
    }

    private static async Task<SportsTeamKeyIndex> ReadTeamKeyIndexAsync(
        SqliteConnection connection,
        System.Data.Common.DbTransaction transaction,
        IReadOnlyList<string> leagues,
        CancellationToken cancellationToken)
    {
        var teams = await connection.QueryAsync<SportsTeamRow>(
            new CommandDefinition(
                """
                SELECT league             AS League,
                       espn_id            AS EspnId,
                       display_name       AS DisplayName,
                       short_display_name AS ShortDisplayName,
                       abbreviation       AS Abbreviation
                FROM sports_teams
                WHERE league IN @Leagues;
                """,
                new { Leagues = leagues.Select(static league => league.Trim().ToLowerInvariant()) },
                transaction: transaction,
                cancellationToken: cancellationToken));

        return new SportsTeamKeyIndex(teams.Select(static row => new SportsTeam(
            row.League,
            row.EspnId,
            row.DisplayName,
            row.ShortDisplayName,
            row.Abbreviation,
            row.Location,
            row.Nickname,
            row.Color,
            row.AltColor,
            row.Logo)));
    }

    private static bool TeamContentEquals(
        IReadOnlyList<SportsTeamRow> existing,
        IReadOnlyList<StoredSportsTeam> incoming)
    {
        if (existing.Count != incoming.Count)
        {
            return false;
        }

        for (var i = 0; i < existing.Count; i++)
        {
            var left = existing[i];
            var right = incoming[i];
            if (!string.Equals(left.EspnId, right.EspnId, StringComparison.Ordinal)
                || !string.Equals(left.DisplayName, right.DisplayName, StringComparison.Ordinal)
                || !string.Equals(left.ShortDisplayName, right.ShortDisplayName, StringComparison.Ordinal)
                || !string.Equals(left.Abbreviation, right.Abbreviation, StringComparison.Ordinal)
                || !string.Equals(left.Location, right.Location, StringComparison.Ordinal)
                || !string.Equals(left.Nickname, right.Nickname, StringComparison.Ordinal)
                || !string.Equals(left.Color, right.Color, StringComparison.Ordinal)
                || !string.Equals(left.AltColor, right.AltColor, StringComparison.Ordinal)
                || !string.Equals(left.Logo, right.Logo, StringComparison.Ordinal))
            {
                return false;
            }
        }

        return true;
    }

    private static DateTimeOffset ParseTimestamp(string? value)
        => DateTimeOffset.TryParse(
            value,
            CultureInfo.InvariantCulture,
            DateTimeStyles.AdjustToUniversal | DateTimeStyles.AssumeUniversal,
            out var parsed)
            ? parsed
            : DateTimeOffset.MinValue;

    private sealed class StoredFollowRow
    {
        public long RowId { get; init; }
        public string SiloUserId { get; init; } = string.Empty;
        public string TeamKey { get; init; } = string.Empty;
        public string League { get; init; } = string.Empty;
    }

    private sealed class SportsTeamRow
    {
        public string League { get; init; } = string.Empty;
        public string EspnId { get; init; } = string.Empty;
        public string DisplayName { get; init; } = string.Empty;
        public string ShortDisplayName { get; init; } = string.Empty;
        public string Abbreviation { get; init; } = string.Empty;
        public string Location { get; init; } = string.Empty;
        public string Nickname { get; init; } = string.Empty;
        public string? Color { get; init; }
        public string? AltColor { get; init; }
        public string? Logo { get; init; }
        public string FetchedAt { get; init; } = string.Empty;
    }
}
