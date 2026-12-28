// SPDX-License-Identifier: AGPL-3.0-or-later
namespace Grainwave.LiveGateway.Providers;

/// <summary>
/// Per-backend index of channel numbers and ordered Dispatcharr streams for backends with
/// configured providers. Refreshed every 2 minutes only while at least one enabled user on
/// the backend has an effective provider list; snapshots older than 10 minutes are treated
/// as unavailable.
/// </summary>
public interface IChannelStreamIndex
{
    event EventHandler<ChannelStreamIndexChangedEventArgs>? SnapshotChanged;

    event EventHandler<ChannelStreamIndexRefreshCompletedEventArgs>? RefreshCompleted;

    ChannelStreamIndexSnapshot? GetSnapshot(string backendId);

    Task<ChannelStreamIndexSnapshot?> GetSnapshotAsync(
        string backendId,
        CancellationToken cancellationToken = default);

    Task<ChannelStreamIndexRefreshResult> RefreshBackendAsync(
        string backendId,
        CancellationToken cancellationToken = default);
}
