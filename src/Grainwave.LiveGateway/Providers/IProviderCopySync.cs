// SPDX-License-Identifier: AGPL-3.0-or-later
using Grainwave.LiveGateway.Backends;

namespace Grainwave.LiveGateway.Providers;

/// <summary>
/// Keeps the hidden Dispatcharr copy channels and the list profiles of each backend in line
/// with the effective provider lists of enabled users.
/// </summary>
public interface IProviderCopySync
{
    /// <summary>
    /// Raised when the Dispatcharr profile behind a list in use was created or replaced during a
    /// run. Dispatcharr takes a deleted profile away from its users, so they must be moved to the
    /// new one. It is also raised for a brand-new list whose users are already on the profile.
    /// </summary>
    event EventHandler<ProviderListProfileChangedEventArgs>? ListProfileChanged;

    /// <summary>
    /// Raised when a run changed which copies are handed out: once copies were found unusable and
    /// retired, and at the end of the run. Recordings may have to move.
    /// </summary>
    event EventHandler<ProviderCopiesChangedEventArgs>? CopiesChanged;

    /// <summary>
    /// Asks for a run on <paramref name="backendId"/>. Requests made while a run is going on are
    /// combined into one more run; a request during a back-off waits until it ends.
    /// </summary>
    void RequestSync(string backendId);

    /// <summary>Returns null for a backend that is not configured.</summary>
    ProviderCopySyncStatus? GetStatus(string backendId);
}

public sealed record ProviderListProfileChangedEventArgs(
    string BackendId,
    ProviderList List,
    int? PreviousProfileId,
    int ProfileId);

public sealed record ProviderCopiesChangedEventArgs(string BackendId);

/// <param name="Pending">A run is queued or going on.</param>
/// <param name="LastRunAtUtc">When the last run ended, whether it succeeded or not.</param>
/// <param name="LastError">What went wrong in the last run, without server text; null when it succeeded.</param>
/// <param name="BackoffUntilUtc">Set while runs are held back after repeated failures.</param>
public sealed record ProviderCopySyncStatus(
    string BackendId,
    bool Pending,
    DateTimeOffset? LastRunAtUtc,
    string? LastError,
    DateTimeOffset? BackoffUntilUtc,
    IReadOnlyList<ProviderCopyListStatus> Lists);

/// <param name="Wanted">Copies the list needs.</param>
/// <param name="Ready">How many of those are active.</param>
public sealed record ProviderCopyListStatus(
    ProviderList List,
    int? ProfileId,
    int Wanted,
    int Ready);
