// SPDX-License-Identifier: AGPL-3.0-or-later
namespace Grainwave.LiveGateway.Guide;

/// <summary>
/// Read-only per-backend EPG query index consumed by the guide endpoints,
/// search (task 17), and sports game index (task 28).
/// </summary>
public interface IGuideIndex
{
    event EventHandler<GuideRefreshedEventArgs>? GuideRefreshed;

    GuideBackendSnapshot? GetSnapshot(string backendId);

    Task<GuideBackendSnapshot?> GetSnapshotAsync(
        string backendId,
        CancellationToken cancellationToken = default);

    IReadOnlyList<GuideProgramme> GetChannelProgrammes(
        string backendId,
        int channelId,
        DateTimeOffset start,
        DateTimeOffset end);

    IReadOnlyDictionary<int, IReadOnlyList<GuideProgramme>> QueryWindow(
        string backendId,
        DateTimeOffset start,
        DateTimeOffset end,
        IReadOnlyList<int> channelIds);

    IEnumerable<ChannelGuideProgrammes> EnumerateWindow(
        string backendId,
        DateTimeOffset start,
        DateTimeOffset end);

    (GuideProgramme? Current, GuideProgramme? Next) GetCurrentAndNext(
        string backendId,
        int channelId,
        DateTimeOffset asOf);
}

public interface IGuideCache : IGuideIndex
{
    Task<GuideRefreshResult> RefreshBackendAsync(
        string backendId,
        CancellationToken cancellationToken = default);
}
