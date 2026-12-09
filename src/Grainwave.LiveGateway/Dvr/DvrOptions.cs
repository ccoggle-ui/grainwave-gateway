// SPDX-License-Identifier: AGPL-3.0-or-later
namespace Grainwave.LiveGateway.Dvr;

public sealed class DvrOptions
{
    public const int DefaultMaxRecordingsPerUser = 50;

    public int MaxRecordingsPerUser { get; set; } = DefaultMaxRecordingsPerUser;

    public TimeSpan MaxRecordingDuration { get; set; } = TimeSpan.FromHours(24);

    public int MaxPlaylistBytes { get; set; } = 2 * 1024 * 1024;
}
