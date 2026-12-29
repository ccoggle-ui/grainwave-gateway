// SPDX-License-Identifier: AGPL-3.0-or-later
using Grainwave.LiveGateway.Backends;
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
    string State,
    string? ChannelName = null);

/// <summary>Finds the recordings that stand in the way of a provider list change.</summary>
public interface IProviderListRecordingCheck
{
    /// <summary>
    /// Returns the recordings that cannot follow the user to <paramref name="proposedEffectiveList"/>:
    /// one that is running, or about to start, on a channel the list would not use, one whose
    /// channel has no allowed stream, and one that starts soon while its copy does not exist yet.
    /// Other scheduled recordings are moved by the recording reconciler, and removing a list never conflicts
    /// because a recording on a copy still works. The caller holds the user's
    /// <see cref="Endpoints.UserAdminLockProvider"/> lock so that no recording is created meanwhile.
    /// </summary>
    Task<ProviderListRecordingCheckResult> FindConflictingRecordingsForProviderListAsync(
        string siloUserId,
        string backendId,
        ProviderList? proposedEffectiveList,
        CancellationToken cancellationToken = default);
}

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

public sealed record LimitedRecordingReconcileResult(
    int Moved,
    int Cancelled,
    int Deferred,
    int InProgressMismatched,
    int Failed)
{
    /// <summary>
    /// A recording that starts soon could not be judged or moved, or waits for its copy, so the
    /// next index refresh may be too late for it.
    /// </summary>
    public bool RetrySoon { get; init; }

    public static LimitedRecordingReconcileResult Empty { get; } = new(0, 0, 0, 0, 0);
}
