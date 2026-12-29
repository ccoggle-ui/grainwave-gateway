// SPDX-License-Identifier: AGPL-3.0-or-later
namespace Grainwave.LiveGateway.Providers;

public sealed class ProviderCopySyncOptions
{
    /// <summary>Runs without an index refresh, so clean-up goes on after the last list is removed.</summary>
    public TimeSpan TimerInterval { get; set; } = TimeSpan.FromMinutes(10);

    /// <summary>Shortest time between two channel creations on one backend (5 a second).</summary>
    public TimeSpan MinCreateInterval { get; set; } = TimeSpan.FromMilliseconds(200);

    /// <summary>Copies created between two profile updates.</summary>
    public int CreateBatchSize { get; set; } = 25;

    /// <summary>Failures in a row that stop a run and start the back-off.</summary>
    public int MaxConsecutiveFailures { get; set; } = 3;

    /// <summary>Rejected channels (HTTP 400) in a row that count as a backend failure after all.</summary>
    public int MaxConsecutiveRejections { get; set; } = 10;

    public IReadOnlyList<TimeSpan> BackoffDelays { get; set; } =
    [
        TimeSpan.FromMinutes(1),
        TimeSpan.FromMinutes(2),
        TimeSpan.FromMinutes(5),
        TimeSpan.FromMinutes(10),
    ];

    /// <summary>How long no list may want an active copy before it is retired.</summary>
    public TimeSpan RetireAfter { get; set; } = TimeSpan.FromMinutes(30);

    /// <summary>How long a copy stays retired before its channel may be deleted.</summary>
    public TimeSpan DeleteAfter { get; set; } = TimeSpan.FromMinutes(30);

    /// <summary>How long no list may use a profile before it is emptied.</summary>
    public TimeSpan EmptyProfileAfter { get; set; } = TimeSpan.FromMinutes(60);

    public int MaxDeletesPerRun { get; set; } = 100;

    /// <summary>Refreshes in a row that must be small before a much smaller channel list is believed.</summary>
    public int SmallSnapshotConfirmations { get; set; } = 3;
}
