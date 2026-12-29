// SPDX-License-Identifier: AGPL-3.0-or-later
using Grainwave.LiveGateway.Streams;

namespace Grainwave.LiveGateway.Dvr;

public sealed record CreateRecordingRequest(
    int ChannelId,
    string? ProgrammeId = null,
    string? Start = null,
    string? End = null,
    string? Title = null,
    int? PadStartMinutes = null,
    int? PadEndMinutes = null);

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
    bool Playable,
    DateTimeOffset RecordStart,
    DateTimeOffset RecordEnd,
    string? Notice = null);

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

public static class RecordingNotices
{
    public const string StartsLate = "starts_late";
    public const string PaddingShortened = "padding_shortened";
}

public static class RecordingPlaybackKinds
{
    public const string File = "file";
    public const string Hls = "hls";
    public const string Fmp4 = "fmp4";
}

public sealed record ConflictingRecordingSummary(
    string Id,
    string? Title,
    int SourceChannelId,
    DateTimeOffset StartTime,
    string State);

public enum ProviderListRecordingCheckStatus
{
    Ok,
    Unavailable,
}

public sealed record ProviderListRecordingCheckResult(
    ProviderListRecordingCheckStatus Status,
    IReadOnlyList<ConflictingRecordingSummary> Recordings)
{
    public bool IsUnavailable => Status == ProviderListRecordingCheckStatus.Unavailable;

    public static ProviderListRecordingCheckResult Ok(IReadOnlyList<ConflictingRecordingSummary> recordings) =>
        new(ProviderListRecordingCheckStatus.Ok, recordings);

    public static ProviderListRecordingCheckResult Unavailable { get; } =
        new(ProviderListRecordingCheckStatus.Unavailable, []);
}

public enum UpstreamChannelRecordingUsage
{
    None,
    InUse,
    Unknown,
}

public sealed record LimitedRecordingReconcileResult(
    int Moved,
    int Cancelled,
    int Deferred,
    int InProgressMismatched,
    int Failed)
{
    public static LimitedRecordingReconcileResult Empty { get; } = new(0, 0, 0, 0, 0);
}
