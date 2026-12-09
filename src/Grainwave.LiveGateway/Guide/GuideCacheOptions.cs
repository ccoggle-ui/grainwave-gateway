// SPDX-License-Identifier: AGPL-3.0-or-later
namespace Grainwave.LiveGateway.Guide;

public sealed class GuideCacheOptions
{
    public const long DefaultMaxMemoryBytesPerBackend = 150L * 1024 * 1024;
    public const int DefaultMaxDescriptionCharsWhenOverBudget = 280;
    public const int DefaultMaxChannelIds = 400;
    public static readonly TimeSpan DefaultMaxQuerySpan = TimeSpan.FromHours(12);
    public static readonly TimeSpan DefaultWindowDuration = TimeSpan.FromHours(3);

    public TimeSpan RefreshInterval { get; set; } = TimeSpan.FromMinutes(15);

    public TimeSpan Lookback { get; set; } = TimeSpan.FromHours(2);

    public TimeSpan Lookahead { get; set; } = TimeSpan.FromHours(48);

    public TimeSpan StartupWaitTimeout { get; set; } = TimeSpan.FromSeconds(2);

    public long MaxMemoryBytesPerBackend { get; set; } = DefaultMaxMemoryBytesPerBackend;

    public int MaxDescriptionCharsWhenOverBudget { get; set; } = DefaultMaxDescriptionCharsWhenOverBudget;

    public int MaxChannelIds { get; set; } = DefaultMaxChannelIds;

    public TimeSpan MaxQuerySpan { get; set; } = DefaultMaxQuerySpan;

    public TimeSpan DefaultQueryWindow { get; set; } = DefaultWindowDuration;
}
