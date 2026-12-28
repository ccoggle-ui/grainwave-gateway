// SPDX-License-Identifier: AGPL-3.0-or-later
namespace Grainwave.LiveGateway.Providers;

public sealed class ChannelStreamIndexOptions
{
    public TimeSpan RefreshInterval { get; set; } = TimeSpan.FromMinutes(2);

    public TimeSpan MaxSnapshotAge { get; set; } = TimeSpan.FromMinutes(10);

    public TimeSpan StartupWaitTimeout { get; set; } = TimeSpan.FromSeconds(2);
}
