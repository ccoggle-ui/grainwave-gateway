// SPDX-License-Identifier: AGPL-3.0-or-later
using Grainwave.LiveGateway.Streams;

namespace Grainwave.LiveGateway.Dvr;

public sealed record CreateRecordingRequest(
    int ChannelId,
    string? ProgrammeId = null,
    string? Start = null,
    string? End = null,
    string? Title = null);

public sealed record RecordingDto(
    string Id,
    int ChannelId,
    string? ChannelName,
    DateTimeOffset Start,
    DateTimeOffset End,
    string Status,
    string? Title,
    string? SubTitle,
    string? Description,
    bool Playable);

public sealed record RecordingsListResponse(
    IReadOnlyList<RecordingDto> Recordings);

public sealed record RecordingPlayResponse(
    string Url,
    string Token,
    string Kind,
    DateTimeOffset ExpiresAt,
    string Variant = StreamVariants.Source);

public static class RecordingStatuses
{
    public const string Scheduled = "scheduled";
    public const string InProgress = "in_progress";
    public const string Completed = "completed";
    public const string Stopped = "stopped";
    public const string Failed = "failed";
}

public static class RecordingPlaybackKinds
{
    public const string File = "file";
    public const string Hls = "hls";
    public const string Fmp4 = "fmp4";
}
