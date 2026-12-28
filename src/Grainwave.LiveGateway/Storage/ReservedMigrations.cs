// SPDX-License-Identifier: AGPL-3.0-or-later
namespace Grainwave.LiveGateway.Storage;

/// <summary>
/// Reserves the next embedded SQLite migration numbers across parallel feature tracks so they
/// do not collide.
/// </summary>
/// <remarks>
/// No-op <c>.sql</c> placeholder files are intentionally not placed in <c>Storage/Migrations/</c>:
/// <see cref="SqliteStore"/> records each applied filename in <c>schema_migrations</c>, so an
/// existing database that ran a no-op placeholder would skip the real DDL when a track replaces it.
/// Each track adds its real migration file using its reserved prefix below.
/// </remarks>
internal static class ReservedMigrations
{
    /// <summary>Implemented by <c>Storage/Migrations/006_sports_teams.sql</c>.</summary>
    public const string SportsTeams = "006_sports_teams.sql";

    /// <summary>Implemented by <c>Storage/Migrations/007_sports_channel_overrides.sql</c>.</summary>
    public const string SportsChannelOverrides = "007_sports_channel_overrides.sql";

    /// <summary>Implemented by <c>Storage/Migrations/008_channel_group_layout.sql</c>.</summary>
    public const string ChannelGroupLayout = "008_channel_group_layout.sql";

    /// <summary>Implemented by <c>Storage/Migrations/009_recording_padding.sql</c>.</summary>
    public const string RecordingPadding = "009_recording_padding.sql";

    /// <summary>Implemented by <c>Storage/Migrations/010_provider_lists.sql</c>.</summary>
    public const string ProviderLists = "010_provider_lists.sql";
}
