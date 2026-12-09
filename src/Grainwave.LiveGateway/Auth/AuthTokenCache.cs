// SPDX-License-Identifier: AGPL-3.0-or-later
using System.Security.Cryptography;
using System.Text;
using Microsoft.Extensions.Caching.Memory;

namespace Grainwave.LiveGateway.Auth;

/// <summary>
/// Short-lived authentication cache. Keys are <c>SHA256(token)</c> hex so the raw
/// token is never a cache key or a log value. Entries also carry their own expiry
/// stamp, so a cache that evicts late can never serve an authentication decision
/// older than the configured TTL.
/// </summary>
public sealed class AuthTokenCache(IMemoryCache cache, TimeProvider clock)
{
    private const string KeyPrefix = "grainwave:silo-auth:";

    // Physical storage outlives the logical TTL so eviction is the cache's job and
    // staleness is decided by the stamp and the injectable clock.
    private static readonly TimeSpan StorageDuration =
        SiloAuthDefaults.SuccessCacheDuration + TimeSpan.FromMinutes(1);

    public static string Hash(string token) =>
        Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(token))).ToLowerInvariant();

    public bool TryGetSuccess(string tokenHash, out SiloAccount? account)
    {
        account = null;

        if (!TryGetEntry(tokenHash, out var entry) || entry.IsFailure || entry.Account is null)
        {
            return false;
        }

        account = entry.Account;
        return true;
    }

    public bool TryGetFailure(string tokenHash, out string? failureCode)
    {
        failureCode = null;

        if (!TryGetEntry(tokenHash, out var entry) || !entry.IsFailure)
        {
            return false;
        }

        failureCode = entry.FailureCode;
        return true;
    }

    public void StoreSuccess(string tokenHash, SiloAccount account) =>
        Store(tokenHash, new Entry(account, IsFailure: false));

    public void StoreFailure(string tokenHash, string failureCode) =>
        Store(tokenHash, new Entry(Account: null, IsFailure: true) { FailureCode = failureCode });

    private bool TryGetEntry(string tokenHash, out Entry entry)
    {
        entry = default!;

        if (!cache.TryGetValue(Key(tokenHash), out Entry? candidate) || candidate is null)
        {
            return false;
        }

        if (clock.GetUtcNow() >= candidate.ExpiresAt)
        {
            cache.Remove(Key(tokenHash));
            return false;
        }

        entry = candidate;
        return true;
    }

    private void Store(string tokenHash, Entry entry)
    {
        var ttl = entry.IsFailure
            ? SiloAuthDefaults.FailureCacheDuration
            : SiloAuthDefaults.SuccessCacheDuration;

        cache.Set(
            Key(tokenHash),
            entry with { ExpiresAt = clock.GetUtcNow().Add(ttl) },
            new MemoryCacheEntryOptions { AbsoluteExpirationRelativeToNow = StorageDuration });
    }

    private static string Key(string tokenHash) => KeyPrefix + tokenHash;

    private sealed record Entry(SiloAccount? Account, bool IsFailure)
    {
        public DateTimeOffset ExpiresAt { get; init; }

        /// <summary>
        /// The failure code to replay, so a cached impersonation denial stays a 403
        /// instead of collapsing into a generic 401.
        /// </summary>
        public string? FailureCode { get; init; }
    }
}
