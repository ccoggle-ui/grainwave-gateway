// SPDX-License-Identifier: AGPL-3.0-or-later
using Grainwave.LiveGateway.Backends;

namespace Grainwave.LiveGateway.Auth;

/// <summary>
/// An allowlisted Live TV account. The row is owned by the store (task 13 backs it
/// with SQLite); this task only consumes it.
/// </summary>
public sealed record LiveTvUser(
    string SiloUserId,
    string Username,
    bool Enabled,
    string BackendId,
    int StreamLimit,
    string? GroupId = null,
    int? GroupLimit = null,
    ProviderList? EffectiveProviderList = null);

/// <summary>
/// Lookup for the Live TV allowlist. Implemented by the SQLite store in task 13; this
/// task registers an empty, fail-closed implementation and fakes it in tests.
/// </summary>
public interface IUserStore
{
    Task<LiveTvUser?> FindAsync(string siloUserId, CancellationToken cancellationToken = default);
}

/// <summary>
/// Fail-closed placeholder: with no store yet, no account is allowlisted, so every
/// Live TV request is refused rather than served from an implicit allowlist.
/// Task 13 replaces this registration with the SQLite-backed store.
/// </summary>
public sealed class EmptyUserStore : IUserStore
{
    public Task<LiveTvUser?> FindAsync(
        string siloUserId,
        CancellationToken cancellationToken = default) =>
        Task.FromResult<LiveTvUser?>(null);
}
