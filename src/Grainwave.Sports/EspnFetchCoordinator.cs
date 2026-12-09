// SPDX-License-Identifier: AGPL-3.0-or-later
// Ported from W-Live TV (owner-authored)

using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging;

namespace Grainwave.Sports;

/// <summary>
/// Outcome status of an ESPN scoreboard or data fetch.
/// </summary>
public enum EspnFetchStatus
{
    /// <summary>Fresh or cached valid response containing one or more games.</summary>
    Ok,

    /// <summary>Fresh or cached valid response representing an empty slate (<c>{"events":[]}</c>).</summary>
    OkEmpty,

    /// <summary>Latest fetch could not complete; serving the previously cached good entry with its original age.</summary>
    Stale,

    /// <summary>Unavailable and no prior good entry is cached.</summary>
    Missing,
}

/// <summary>
/// Reason an ESPN fetch could not obtain fresh data.
/// </summary>
public enum EspnMissingReason
{
    /// <summary>No failure.</summary>
    None,

    /// <summary>ESPN enrichment is disabled globally or for the requested league.</summary>
    Disabled,

    /// <summary>The league is temporarily suspended after an HTTP 429 or 503 response.</summary>
    Suspended,

    /// <summary>The key is within its failure negative-cache window.</summary>
    NegativeCached,

    /// <summary>The per-request post-acquisition transport timeout expired.</summary>
    Timeout,

    /// <summary>The priority window deadline expired while the request was still running.</summary>
    DeadlineExceeded,

    /// <summary>The server returned an HTTP error or transport fault occurred.</summary>
    HttpError,

    /// <summary>The response body failed JSON or schema validation.</summary>
    InvalidSchema,

    /// <summary>The caller canceled the request.</summary>
    Canceled,
}

/// <summary>
/// Scheduling priority for outbound ESPN requests competing for the global rate budget.
/// </summary>
public enum EspnRequestPriority
{
    /// <summary>Interactive endpoints (enrichment, live score refresh, priority schedule build).</summary>
    Interactive = 0,

    /// <summary>Background schedule backfill beyond the priority window.</summary>
    Backfill = 1,
}

/// <summary>
/// Result for a single ESPN league, scoreboard group, and Eastern calendar date.
/// </summary>
/// <param name="League">The league requested.</param>
/// <param name="Group">The ESPN scoreboard group (empty when none).</param>
/// <param name="Date">The Eastern calendar date requested.</param>
/// <param name="Status">Outcome status.</param>
/// <param name="Games">Parsed games when <see cref="Status"/> is not <see cref="EspnFetchStatus.Missing"/>; otherwise <see langword="null"/>.</param>
/// <param name="AsOfUtc">UTC timestamp when the returned data was fetched from ESPN, if available.</param>
/// <param name="MissingReason">Failure or skip reason when not freshly succeeded.</param>
/// <param name="FailureDetail">Diagnostic failure summary for logging, if any.</param>
public sealed record EspnDayResult(
    League League,
    string Group,
    DateOnly Date,
    EspnFetchStatus Status,
    IReadOnlyList<ScheduledGame>? Games,
    DateTime? AsOfUtc,
    EspnMissingReason MissingReason = EspnMissingReason.None,
    string? FailureDetail = null);

/// <summary>
/// Result of fetching the synchronous ESPN priority window.
/// </summary>
/// <param name="Days">Per-key day results in the priority window.</param>
/// <param name="PriorityTimedOut">Whether the priority deadline elapsed before all priority requests finished.</param>
/// <param name="Health">Health snapshot at the time the priority window returned.</param>
public sealed record EspnWindowResult(
    IReadOnlyList<EspnDayResult> Days,
    bool PriorityTimedOut,
    EspnHealthSnapshot Health);

/// <summary>
/// Raw decompressed transport response returned by <see cref="LeagueScheduleService.SendBudgetedGetAsync"/>.
/// </summary>
/// <param name="IsSuccess">Whether HTTP 2xx completed and bytes were read.</param>
/// <param name="Body">Decompressed response payload when <see cref="IsSuccess"/> is <see langword="true"/>.</param>
/// <param name="FetchedUtc">UTC timestamp when the response completed.</param>
/// <param name="FailureReason">Failure classification when <see cref="IsSuccess"/> is <see langword="false"/>.</param>
/// <param name="StatusCode">HTTP status code when a response was received.</param>
/// <param name="FailureDetail">Short diagnostic detail for logging.</param>
public sealed record EspnRawResponse(
    bool IsSuccess,
    byte[]? Body,
    DateTime? FetchedUtc,
    EspnMissingReason FailureReason,
    int? StatusCode = null,
    string? FailureDetail = null);

/// <summary>
/// Current health and suspension state of the ESPN fetcher.
/// </summary>
/// <param name="Enabled">Whether <see cref="SportsOptions.EnableEspnEnrichment"/> is enabled.</param>
/// <param name="LastSuccessUtc">UTC timestamp of the last successful ESPN HTTP response.</param>
/// <param name="LastErrorUtc">UTC timestamp of the last ESPN fetch error.</param>
/// <param name="SuspendedLeagues">Active league suspensions keyed by league id -> suspension expiry UTC.</param>
/// <param name="IsDegraded">Whether ESPN enrichment is currently degraded.</param>
/// <param name="EnrichmentStatus">Normalized contract state: <c>"on"</c>, <c>"off"</c>, or <c>"degraded"</c>.</param>
public sealed record EspnHealthSnapshot(
    bool Enabled,
    DateTime? LastSuccessUtc,
    DateTime? LastErrorUtc,
    IReadOnlyDictionary<string, DateTime> SuspendedLeagues,
    bool IsDegraded,
    string EnrichmentStatus);

/// <summary>
/// Coordinates ESPN outbound rate limiting, concurrency bounds, per-request post-acquisition timeouts,
/// single-flight deduplication, per-league Retry-After suspensions, and health tracking.
/// </summary>
internal sealed class EspnFetchCoordinator : IDisposable
{
    internal const int MaxRequestsPerMinute = 60;
    internal const int MaxConcurrentRequests = 8;
    internal static readonly TimeSpan DefaultRequestTimeout = TimeSpan.FromSeconds(6);
    internal static readonly TimeSpan DefaultRetryAfter = TimeSpan.FromSeconds(60);
    internal static readonly TimeSpan MaxRetryAfter = TimeSpan.FromHours(24);

    private readonly IHttpClientFactory _httpClientFactory;
    private readonly ILogger _logger;
    private readonly TimeProvider _timeProvider;
    private readonly Func<SportsOptions> _optionsProvider;
    private readonly TimeSpan _requestTimeout;
    private readonly EspnTokenBucket _tokenBucket;
    private readonly SemaphoreSlim _concurrencySemaphore = new(MaxConcurrentRequests, MaxConcurrentRequests);
    private readonly SingleFlightCoordinator _singleFlight;
    private readonly CancellationTokenSource _disposeCts = new();
    private readonly ConcurrentDictionary<string, DateTime> _leagueSuspensions = new(StringComparer.OrdinalIgnoreCase);
    private readonly object _healthGate = new();
    private readonly object _lifecycleGate = new();
    private DateTime? _lastSuccessUtc;
    private DateTime? _lastErrorUtc;
    private bool _priorityDegraded;
    private int _activeUsers = 1; // 1 for the coordinator itself; released after _disposeCts.Cancel() in Dispose()
    private volatile bool _disposed;

    public EspnFetchCoordinator(
        IHttpClientFactory httpClientFactory,
        ILogger logger,
        TimeProvider timeProvider,
        Func<SportsOptions> optionsProvider,
        TimeSpan? requestTimeout = null)
    {
        _httpClientFactory = httpClientFactory;
        _logger = logger;
        _timeProvider = timeProvider;
        _optionsProvider = optionsProvider;
        _requestTimeout = requestTimeout ?? DefaultRequestTimeout;
        _tokenBucket = new EspnTokenBucket(MaxRequestsPerMinute, MaxRequestsPerMinute / 60.0, timeProvider);
        _singleFlight = new SingleFlightCoordinator(_disposeCts.Token);
    }

    public CancellationToken ShutdownToken => _disposeCts.Token;

    public bool IsEnabledForLeague(string? leagueId, out SportsOptions options)
    {
        options = _optionsProvider();
        if (!options.EnableEspnEnrichment)
        {
            return false;
        }

        if (!string.IsNullOrEmpty(leagueId)
            && options.EspnDisabledLeagues.Any(id => string.Equals(id, leagueId, StringComparison.OrdinalIgnoreCase)))
        {
            return false;
        }

        return true;
    }

    public bool TryGetLeagueSuspension(string leagueId, out DateTime untilUtc)
    {
        var now = _timeProvider.GetUtcNow().UtcDateTime;
        if (_leagueSuspensions.TryGetValue(leagueId, out untilUtc))
        {
            if (now < untilUtc)
            {
                return true;
            }

            _leagueSuspensions.TryRemove(new KeyValuePair<string, DateTime>(leagueId, untilUtc));
        }

        untilUtc = default;
        return false;
    }

    public void RecordSuccess(DateTime utcNow)
    {
        lock (_healthGate)
        {
            if (_lastSuccessUtc is null || utcNow > _lastSuccessUtc.Value)
            {
                _lastSuccessUtc = utcNow;
            }
        }
    }

    public void RecordError(DateTime utcNow)
    {
        lock (_healthGate)
        {
            if (_lastErrorUtc is null || utcNow > _lastErrorUtc.Value)
            {
                _lastErrorUtc = utcNow;
            }
        }
    }

    public void SetPriorityDegraded(bool degraded)
    {
        lock (_healthGate)
        {
            _priorityDegraded = degraded;
        }
    }

    public EspnHealthSnapshot GetHealth()
    {
        var options = _optionsProvider();
        var now = _timeProvider.GetUtcNow().UtcDateTime;

        var activeSuspensions = new Dictionary<string, DateTime>(StringComparer.OrdinalIgnoreCase);
        foreach (var kvp in _leagueSuspensions)
        {
            if (now < kvp.Value)
            {
                activeSuspensions[kvp.Key] = kvp.Value;
            }
            else
            {
                _leagueSuspensions.TryRemove(kvp);
            }
        }

        DateTime? lastSuccess;
        DateTime? lastError;
        bool priorityDegraded;
        lock (_healthGate)
        {
            lastSuccess = _lastSuccessUtc;
            lastError = _lastErrorUtc;
            priorityDegraded = _priorityDegraded;
        }

        if (!options.EnableEspnEnrichment)
        {
            return new EspnHealthSnapshot(
                Enabled: false,
                LastSuccessUtc: lastSuccess,
                LastErrorUtc: lastError,
                SuspendedLeagues: activeSuspensions,
                IsDegraded: false,
                EnrichmentStatus: "off");
        }

        var isDegraded = priorityDegraded
            || activeSuspensions.Count > 0
            || (lastError.HasValue && (!lastSuccess.HasValue || lastError.Value > lastSuccess.Value));

        return new EspnHealthSnapshot(
            Enabled: true,
            LastSuccessUtc: lastSuccess,
            LastErrorUtc: lastError,
            SuspendedLeagues: activeSuspensions,
            IsDegraded: isDegraded,
            EnrichmentStatus: isDegraded ? "degraded" : "on");
    }

    public async Task<T> RunSingleFlightAsync<T>(
        string key,
        Func<CancellationToken, Task<T>> action,
        CancellationToken cancellationToken,
        bool keepRunningOnCallerCancel = false)
    {
        if (!TryEnterOperation())
        {
            throw new ObjectDisposedException(nameof(EspnFetchCoordinator));
        }

        try
        {
            return await _singleFlight.RunAsync(key, action, cancellationToken, keepRunningOnCallerCancel).ConfigureAwait(false);
        }
        finally
        {
            ExitOperation();
        }
    }

    public async Task<EspnRawResponse> SendBudgetedGetAsync(
        string leagueId,
        string url,
        CancellationToken cancellationToken,
        EspnRequestPriority priority = EspnRequestPriority.Interactive)
    {
        if (!TryEnterOperation())
        {
            throw new ObjectDisposedException(nameof(EspnFetchCoordinator));
        }

        try
        {
            if (!IsEnabledForLeague(leagueId, out _))
            {
                return new EspnRawResponse(false, null, null, EspnMissingReason.Disabled);
            }

            if (!string.IsNullOrEmpty(leagueId) && TryGetLeagueSuspension(leagueId, out _))
            {
                return new EspnRawResponse(false, null, null, EspnMissingReason.Suspended);
            }

            using var linkedCallerCts = CancellationTokenSource.CreateLinkedTokenSource(_disposeCts.Token, cancellationToken);
            var callerCt = linkedCallerCts.Token;

            // Wait on the global token bucket and concurrency semaphore BEFORE starting the 6 s transport deadline.
            await _tokenBucket.AcquireAsync(priority, callerCt).ConfigureAwait(false);
            await _concurrencySemaphore.WaitAsync(callerCt).ConfigureAwait(false);
            try
            {
                // Re-check after queueing in case another in-flight request suspended the league or config changed.
                if (!IsEnabledForLeague(leagueId, out _))
                {
                    return new EspnRawResponse(false, null, null, EspnMissingReason.Disabled);
                }

                if (!string.IsNullOrEmpty(leagueId) && TryGetLeagueSuspension(leagueId, out _))
                {
                    return new EspnRawResponse(false, null, null, EspnMissingReason.Suspended);
                }

                using var requestTimeoutCts = new CancellationTokenSource(_requestTimeout, _timeProvider);
                using var transportCts = CancellationTokenSource.CreateLinkedTokenSource(callerCt, requestTimeoutCts.Token);

                try
                {
                    var client = _httpClientFactory.CreateClient(EspnHttpClient.Name);
                    using var request = new HttpRequestMessage(HttpMethod.Get, url);
                    using var response = await client
                        .SendAsync(request, HttpCompletionOption.ResponseHeadersRead, transportCts.Token)
                        .ConfigureAwait(false);

                    var now = _timeProvider.GetUtcNow();
                    if (response.StatusCode == HttpStatusCode.TooManyRequests
                        || response.StatusCode == HttpStatusCode.ServiceUnavailable)
                    {
                        var retryDelay = ParseRetryAfterDelay(response, now);
                        if (!string.IsNullOrEmpty(leagueId))
                        {
                            SuspendLeague(leagueId, now.UtcDateTime + retryDelay);
                        }

                        RecordError(now.UtcDateTime);
                        return new EspnRawResponse(
                            false,
                            null,
                            null,
                            EspnMissingReason.Suspended,
                            (int)response.StatusCode,
                            $"HTTP {(int)response.StatusCode} (Retry-After {retryDelay.TotalSeconds:0}s)");
                    }

                    if (!response.IsSuccessStatusCode)
                    {
                        RecordError(now.UtcDateTime);
                        return new EspnRawResponse(
                            false,
                            null,
                            null,
                            EspnMissingReason.HttpError,
                            (int)response.StatusCode,
                            $"HTTP {(int)response.StatusCode}");
                    }

                    var rawBytes = await response.Content.ReadAsByteArrayAsync(transportCts.Token).ConfigureAwait(false);
                    var body = Decompress(rawBytes);
                    return new EspnRawResponse(true, body, _timeProvider.GetUtcNow().UtcDateTime, EspnMissingReason.None, (int)response.StatusCode);
                }
                catch (OperationCanceledException) when (callerCt.IsCancellationRequested)
                {
                    throw;
                }
                catch (OperationCanceledException)
                {
                    var nowUtc = _timeProvider.GetUtcNow().UtcDateTime;
                    RecordError(nowUtc);
                    return new EspnRawResponse(false, null, null, EspnMissingReason.Timeout, FailureDetail: "Timeout");
                }
                catch (Exception ex) when (ex is HttpRequestException or IOException or InvalidDataException)
                {
                    var nowUtc = _timeProvider.GetUtcNow().UtcDateTime;
                    RecordError(nowUtc);
                    return new EspnRawResponse(false, null, null, EspnMissingReason.HttpError, FailureDetail: ex.GetType().Name);
                }
            }
            finally
            {
                _concurrencySemaphore.Release();
            }
        }
        finally
        {
            ExitOperation();
        }
    }

    // ESPN sends gzip whether or not it was asked for.
    internal static byte[] Decompress(byte[] bytes)
    {
        // Fixtures written by Windows PowerShell carry a UTF-8 BOM.
        if (bytes.Length >= 3 && bytes[0] == 0xEF && bytes[1] == 0xBB && bytes[2] == 0xBF)
        {
            bytes = bytes[3..];
        }

        if (bytes.Length < 2 || bytes[0] != 0x1f || bytes[1] != 0x8b)
        {
            return bytes;
        }

        using var input = new GZipStream(new MemoryStream(bytes), CompressionMode.Decompress);
        using var output = new MemoryStream();
        input.CopyTo(output);
        return output.ToArray();
    }

    private void SuspendLeague(string leagueId, DateTime untilUtc)
    {
        _leagueSuspensions.AddOrUpdate(
            leagueId,
            untilUtc,
            (_, existing) => existing > untilUtc ? existing : untilUtc);
        _logger.LogWarning("ESPN rate-limited or unavailable for {LeagueId}; suspending until {UntilUtc:O}", leagueId, untilUtc);
    }

    private static TimeSpan ParseRetryAfterDelay(HttpResponseMessage response, DateTimeOffset now)
    {
        var retryAfter = response.Headers.RetryAfter;
        if (retryAfter?.Delta is { } delta && delta > TimeSpan.Zero)
        {
            return delta > MaxRetryAfter ? MaxRetryAfter : delta;
        }

        if (retryAfter?.Date is { } date)
        {
            var diff = date - now;
            if (diff > TimeSpan.Zero)
            {
                return diff > MaxRetryAfter ? MaxRetryAfter : diff;
            }
        }

        return DefaultRetryAfter;
    }

    private bool TryEnterOperation()
    {
        lock (_lifecycleGate)
        {
            if (_disposed)
            {
                return false;
            }

            _activeUsers++;
            return true;
        }
    }

    private void ExitOperation()
    {
        bool shouldDisposeResources;
        lock (_lifecycleGate)
        {
            _activeUsers--;
            shouldDisposeResources = _activeUsers == 0;
        }

        if (shouldDisposeResources)
        {
            DisposeOwnedResources();
        }
    }

    private void DisposeOwnedResources()
    {
        _tokenBucket.Dispose();
        _concurrencySemaphore.Dispose();
        _disposeCts.Dispose();
    }

    public void Dispose()
    {
        lock (_lifecycleGate)
        {
            if (_disposed)
            {
                return;
            }

            _disposed = true;
        }

        // _activeUsers still includes the coordinator's own count (1),
        // so _disposeCts cannot be disposed while Cancel() is running.
        _disposeCts.Cancel();

        bool shouldDisposeResources;
        lock (_lifecycleGate)
        {
            _activeUsers--;
            shouldDisposeResources = _activeUsers == 0;
        }

        if (shouldDisposeResources)
        {
            DisposeOwnedResources();
        }
    }
}

/// <summary>
/// Thread-safe bounded LRU cache with O(1) lookup, update, and tail eviction.
/// </summary>
internal sealed class BoundedLruCache<TKey, TValue> where TKey : notnull
{
    private readonly int _capacity;
    private readonly object _gate = new();
    private readonly Dictionary<TKey, LinkedListNode<(TKey Key, TValue Value)>> _map;
    private readonly LinkedList<(TKey Key, TValue Value)> _list = new();

    public BoundedLruCache(int capacity, IEqualityComparer<TKey>? comparer = null)
    {
        if (capacity <= 0)
        {
            throw new ArgumentOutOfRangeException(nameof(capacity));
        }

        _capacity = capacity;
        _map = new Dictionary<TKey, LinkedListNode<(TKey, TValue)>>(capacity, comparer);
    }

    public int Count
    {
        get
        {
            lock (_gate)
            {
                return _map.Count;
            }
        }
    }

    public bool TryGet(TKey key, out TValue value)
    {
        lock (_gate)
        {
            if (_map.TryGetValue(key, out var node))
            {
                _list.Remove(node);
                _list.AddFirst(node);
                value = node.Value.Value;
                return true;
            }

            value = default!;
            return false;
        }
    }

    public bool TryPeek(TKey key, out TValue value)
    {
        lock (_gate)
        {
            if (_map.TryGetValue(key, out var node))
            {
                value = node.Value.Value;
                return true;
            }

            value = default!;
            return false;
        }
    }

    public void Set(TKey key, TValue value)
    {
        lock (_gate)
        {
            if (_map.TryGetValue(key, out var existing))
            {
                existing.Value = (key, value);
                _list.Remove(existing);
                _list.AddFirst(existing);
                return;
            }

            var node = new LinkedListNode<(TKey, TValue)>((key, value));
            _list.AddFirst(node);
            _map[key] = node;

            while (_map.Count > _capacity && _list.Last is { } tail)
            {
                _list.RemoveLast();
                _map.Remove(tail.Value.Key);
            }
        }
    }
}

/// <summary>
/// Ref-counted single-flight coordinator: concurrent callers share one execution, an independently canceled
/// caller exits immediately without canceling the shared work while other callers remain, and if every caller
/// cancels (unless detached), the shared token cancels before consuming transport resources.
/// </summary>
internal sealed class SingleFlightCoordinator
{
    private readonly object _gate = new();
    private readonly Dictionary<string, ISingleFlightEntry> _entries = new(StringComparer.Ordinal);
    private readonly CancellationToken _shutdownToken;

    public SingleFlightCoordinator(CancellationToken shutdownToken)
    {
        _shutdownToken = shutdownToken;
    }

    public async Task<T> RunAsync<T>(
        string key,
        Func<CancellationToken, Task<T>> action,
        CancellationToken callerCt,
        bool keepRunningOnCallerCancel = false)
    {
        callerCt.ThrowIfCancellationRequested();

        SingleFlightEntry<T> entry;
        var shouldStart = false;
        lock (_gate)
        {
            if (_entries.TryGetValue(key, out var raw)
                && raw is SingleFlightEntry<T> existing
                && !existing.IsOrphaned)
            {
                entry = existing;
                entry.AddCaller(keepRunningOnCallerCancel);
            }
            else
            {
                entry = new SingleFlightEntry<T>(_shutdownToken, keepRunningOnCallerCancel);
                _entries[key] = entry;
                shouldStart = true;
            }
        }

        if (shouldStart)
        {
            entry.Start(action, () =>
            {
                lock (_gate)
                {
                    if (_entries.TryGetValue(key, out var current) && ReferenceEquals(current, entry))
                    {
                        _entries.Remove(key);
                    }
                }
            });
        }

        var released = 0;
        void ReleaseOnce()
        {
            if (Interlocked.Exchange(ref released, 1) != 0)
            {
                return;
            }

            bool cancelOrphan;
            lock (_gate)
            {
                cancelOrphan = entry.ReleaseCaller();
                if (cancelOrphan && _entries.TryGetValue(key, out var current) && ReferenceEquals(current, entry))
                {
                    _entries.Remove(key);
                }
            }

            if (cancelOrphan)
            {
                entry.CancelShared();
            }
        }

        using var callerReg = callerCt.CanBeCanceled
            ? callerCt.Register(static s => ((Action)s!).Invoke(), (Action)ReleaseOnce)
            : default;

        try
        {
            return await entry.Task.WaitAsync(callerCt).ConfigureAwait(false);
        }
        finally
        {
            ReleaseOnce();
        }
    }

    private interface ISingleFlightEntry
    {
    }

    private sealed class SingleFlightEntry<T> : ISingleFlightEntry
    {
        private readonly CancellationTokenSource _sharedCts;
        private readonly TaskCompletionSource<T> _tcs = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private int _activeCallers = 1;
        private bool _keepRunning;
        private bool _orphaned;

        public SingleFlightEntry(CancellationToken shutdownToken, bool keepRunning)
        {
            _sharedCts = CancellationTokenSource.CreateLinkedTokenSource(shutdownToken);
            _keepRunning = keepRunning;
        }

        public bool IsOrphaned => _orphaned;

        public Task<T> Task => _tcs.Task;

        public void AddCaller(bool keepRunning)
        {
            _activeCallers++;
            if (keepRunning)
            {
                _keepRunning = true;
            }
        }

        public bool ReleaseCaller()
        {
            _activeCallers--;
            if (_activeCallers <= 0 && !_keepRunning && !_tcs.Task.IsCompleted)
            {
                _orphaned = true;
                return true;
            }

            return false;
        }

        public void CancelShared()
        {
            try
            {
                _sharedCts.Cancel();
            }
            catch (ObjectDisposedException)
            {
            }
        }

        public void Start(Func<CancellationToken, Task<T>> action, Action onCompleted)
        {
            _ = RunCoreAsync(action, onCompleted);
        }

        private async Task RunCoreAsync(Func<CancellationToken, Task<T>> action, Action onCompleted)
        {
            try
            {
                var result = await action(_sharedCts.Token).ConfigureAwait(false);
                _tcs.TrySetResult(result);
            }
            catch (OperationCanceledException oce)
            {
                _tcs.TrySetCanceled(oce.CancellationToken);
            }
            catch (Exception ex)
            {
                _tcs.TrySetException(ex);
            }
            finally
            {
                onCompleted();
                _sharedCts.Dispose();
            }
        }
    }
}

/// <summary>
/// Priority-aware, <see cref="TimeProvider"/>-driven token bucket with immediate caller cancellation
/// that releases no tokens to canceled waiters.
/// </summary>
internal sealed class EspnTokenBucket : IDisposable
{
    private readonly int _capacity;
    private readonly double _tokensPerSecond;
    private readonly TimeProvider _timeProvider;
    private readonly object _gate = new();
    private readonly LinkedList<Waiter> _interactiveWaiters = new();
    private readonly LinkedList<Waiter> _backfillWaiters = new();
    private ITimer? _timer;
    private double _tokens;
    private DateTimeOffset _lastRefill;
    private bool _disposed;

    public EspnTokenBucket(int capacity, double tokensPerSecond, TimeProvider timeProvider)
    {
        _capacity = capacity;
        _tokensPerSecond = tokensPerSecond;
        _timeProvider = timeProvider;
        _tokens = capacity;
        _lastRefill = timeProvider.GetUtcNow();
    }

    public Task AcquireAsync(EspnRequestPriority priority, CancellationToken cancellationToken)
    {
        if (cancellationToken.IsCancellationRequested)
        {
            return Task.FromCanceled(cancellationToken);
        }

        Waiter waiter;
        LinkedList<Waiter> targetQueue;
        lock (_gate)
        {
            if (_disposed)
            {
                return Task.FromException(new ObjectDisposedException(nameof(EspnTokenBucket)));
            }

            RefillLocked();

            var canBypassQueue = priority == EspnRequestPriority.Interactive
                ? _interactiveWaiters.Count == 0
                : _interactiveWaiters.Count == 0 && _backfillWaiters.Count == 0;

            if (canBypassQueue && _tokens + 1e-9 >= 1.0)
            {
                _tokens = Math.Max(0.0, _tokens - 1.0);
                return Task.CompletedTask;
            }

            waiter = new Waiter(new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously));
            targetQueue = priority == EspnRequestPriority.Interactive ? _interactiveWaiters : _backfillWaiters;
            waiter.Node = targetQueue.AddLast(waiter);
            ScheduleTimerLocked();
        }

        if (cancellationToken.CanBeCanceled)
        {
            var registration = cancellationToken.Register(static state =>
            {
                var (bucket, w, list, ct) = ((EspnTokenBucket, Waiter, LinkedList<Waiter>, CancellationToken))state!;
                bucket.CancelWaiter(w, list, ct);
            }, (this, waiter, targetQueue, cancellationToken));

            waiter.SetRegistration(registration);
        }

        return waiter.Tcs.Task;
    }

    private void RefillLocked()
    {
        var now = _timeProvider.GetUtcNow();
        var elapsed = (now - _lastRefill).TotalSeconds;
        if (elapsed > 0)
        {
            _tokens = Math.Min(_capacity, _tokens + elapsed * _tokensPerSecond);
            _lastRefill = now;
        }
    }

    private void ScheduleTimerLocked()
    {
        var secondsNeeded = Math.Max(0.0, (1.0 - _tokens) / _tokensPerSecond);
        var ticks = Math.Max(1L, (long)Math.Ceiling(secondsNeeded * TimeSpan.TicksPerSecond));
        var delay = TimeSpan.FromTicks(ticks);

        if (_timer is null)
        {
            _timer = _timeProvider.CreateTimer(static s => ((EspnTokenBucket)s!).OnTimerTick(), this, delay, Timeout.InfiniteTimeSpan);
        }
        else
        {
            _timer.Change(delay, Timeout.InfiniteTimeSpan);
        }
    }

    private void OnTimerTick()
    {
        List<Waiter>? ready = null;
        lock (_gate)
        {
            if (_disposed)
            {
                return;
            }

            RefillLocked();
            while (_tokens + 1e-9 >= 1.0)
            {
                var next = DequeueActiveWaiterLocked();
                if (next is null)
                {
                    break;
                }

                _tokens = Math.Max(0.0, _tokens - 1.0);
                ready ??= new List<Waiter>();
                ready.Add(next);
            }

            if (_interactiveWaiters.Count > 0 || _backfillWaiters.Count > 0)
            {
                ScheduleTimerLocked();
            }
            else
            {
                _timer?.Change(Timeout.InfiniteTimeSpan, Timeout.InfiniteTimeSpan);
            }
        }

        if (ready is not null)
        {
            foreach (var w in ready)
            {
                w.Complete();
            }
        }
    }

    private Waiter? DequeueActiveWaiterLocked()
    {
        while (_interactiveWaiters.First is { } node)
        {
            _interactiveWaiters.RemoveFirst();
            node.Value.Node = null;
            if (!node.Value.Canceled)
            {
                node.Value.Completed = true;
                return node.Value;
            }
        }

        while (_backfillWaiters.First is { } node)
        {
            _backfillWaiters.RemoveFirst();
            node.Value.Node = null;
            if (!node.Value.Canceled)
            {
                node.Value.Completed = true;
                return node.Value;
            }
        }

        return null;
    }

    private void CancelWaiter(Waiter waiter, LinkedList<Waiter> queue, CancellationToken ct)
    {
        var shouldCancel = false;
        lock (_gate)
        {
            if (!waiter.Completed && !waiter.Canceled)
            {
                waiter.Canceled = true;
                shouldCancel = true;
                if (waiter.Node is { } node && node.List == queue)
                {
                    queue.Remove(node);
                    waiter.Node = null;
                }

                if (_interactiveWaiters.Count == 0 && _backfillWaiters.Count == 0)
                {
                    _timer?.Change(Timeout.InfiniteTimeSpan, Timeout.InfiniteTimeSpan);
                }
            }
        }

        if (shouldCancel)
        {
            waiter.Cancel(ct);
        }
    }

    public void Dispose()
    {
        List<Waiter>? remaining = null;
        lock (_gate)
        {
            if (_disposed)
            {
                return;
            }

            _disposed = true;
            _timer?.Dispose();
            _timer = null;

            remaining = new List<Waiter>(_interactiveWaiters.Count + _backfillWaiters.Count);
            DrainToList(_interactiveWaiters, remaining);
            DrainToList(_backfillWaiters, remaining);
        }

        foreach (var waiter in remaining)
        {
            waiter.Cancel(CancellationToken.None);
        }
    }

    private static void DrainToList(LinkedList<Waiter> queue, List<Waiter> dest)
    {
        while (queue.First is { } node)
        {
            queue.RemoveFirst();
            node.Value.Node = null;
            node.Value.Canceled = true;
            dest.Add(node.Value);
        }
    }

    private sealed class Waiter
    {
        private readonly object _regGate = new();
        private CancellationTokenRegistration _registration;
        private bool _hasRegistration;
        private bool _settled;

        public Waiter(TaskCompletionSource tcs)
        {
            Tcs = tcs;
        }

        public TaskCompletionSource Tcs { get; }

        public LinkedListNode<Waiter>? Node { get; set; }

        public bool Completed { get; set; }

        public bool Canceled { get; set; }

        public void SetRegistration(CancellationTokenRegistration registration)
        {
            var disposeImmediately = false;
            lock (_regGate)
            {
                if (_settled)
                {
                    disposeImmediately = true;
                }
                else
                {
                    _registration = registration;
                    _hasRegistration = true;
                }
            }

            if (disposeImmediately)
            {
                registration.Dispose();
            }
        }

        public void Complete()
        {
            Tcs.TrySetResult();
            if (TryMarkSettledAndTakeRegistration(out var registration))
            {
                registration.Dispose();
            }
        }

        public void Cancel(CancellationToken ct)
        {
            if (ct.CanBeCanceled)
            {
                Tcs.TrySetCanceled(ct);
            }
            else
            {
                Tcs.TrySetCanceled();
            }

            if (TryMarkSettledAndTakeRegistration(out var registration))
            {
                registration.Dispose();
            }
        }

        private bool TryMarkSettledAndTakeRegistration(out CancellationTokenRegistration registration)
        {
            lock (_regGate)
            {
                if (_settled)
                {
                    registration = default;
                    return false;
                }

                _settled = true;
                if (_hasRegistration)
                {
                    registration = _registration;
                    _registration = default;
                    _hasRegistration = false;
                    return true;
                }

                registration = default;
                return false;
            }
        }
    }
}
