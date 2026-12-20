// SPDX-License-Identifier: AGPL-3.0-or-later
using System.Buffers.Binary;
using System.Collections.Frozen;
using System.Collections.Immutable;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Grainwave.LiveGateway.Backends;
using Grainwave.LiveGateway.Catalog;
using Grainwave.LiveGateway.Provisioning;
using Microsoft.Extensions.Options;

namespace Grainwave.LiveGateway.Guide;

/// <summary>
/// Shared per-backend windowed EPG cache. Each configured Dispatcharr backend runs an
/// independent 15-minute refresh loop pulling <c>now - 2h .. now + 48h</c> from
/// <c>/api/epg/grid/</c>, indexing sorted per-channel arrays under a 150 MB per-backend
/// budget, and retaining the last snapshot marked stale when a backend fails.
/// </summary>
public sealed class GuideCache : IGuideCache, IHostedService, IAsyncDisposable, IDisposable
{
    private readonly FrozenDictionary<string, BackendState> _backends;
    private readonly IChannelCatalog _catalog;
    private readonly IDispatcharrClient _client;
    private readonly IBackendStatusTracker _statusTracker;
    private readonly GuideCacheOptions _options;
    private readonly TimeProvider _clock;
    private readonly ILogger<GuideCache> _logger;
    private readonly Lock _lifecycleLock = new();
    private readonly CancellationTokenSource _disposeCts = new();

    private CancellationTokenSource? _shutdownCts;
    private Task[] _workerTasks = [];
    private Task? _stopWorkersTask;
    private Task? _disposeTask;
    private TaskCompletionSource<bool>? _allRefreshesCompleted;
    private int _activeRefreshes;
    private int _started;
    private int _disposed;

    public GuideCache(
        IBackendRegistry backendRegistry,
        IChannelCatalog catalog,
        IDispatcharrClient client,
        IBackendStatusTracker statusTracker,
        IOptions<GuideCacheOptions> options,
        TimeProvider clock,
        ILogger<GuideCache> logger)
    {
        ArgumentNullException.ThrowIfNull(backendRegistry);
        _catalog = catalog ?? throw new ArgumentNullException(nameof(catalog));
        _client = client ?? throw new ArgumentNullException(nameof(client));
        _statusTracker = statusTracker ?? throw new ArgumentNullException(nameof(statusTracker));
        ArgumentNullException.ThrowIfNull(options);
        _clock = clock ?? throw new ArgumentNullException(nameof(clock));
        _logger = logger ?? throw new ArgumentNullException(nameof(logger));

        _options = options.Value;
        _backends = backendRegistry.GetAll()
            .ToFrozenDictionary(
                static backend => backend.Id,
                static backend => new BackendState(backend),
                StringComparer.Ordinal);
    }

    public event EventHandler<GuideRefreshedEventArgs>? GuideRefreshed;

    public async Task StartAsync(CancellationToken cancellationToken)
    {
        Task[] initialTasks;
        lock (_lifecycleLock)
        {
            ObjectDisposedException.ThrowIf(_disposed != 0, this);

            if (_shutdownCts is not null)
            {
                return;
            }

            if (_backends.Count == 0)
            {
                Volatile.Write(ref _started, 1);
                return;
            }

            _shutdownCts = new CancellationTokenSource();
            var stoppingToken = _shutdownCts.Token;

            var workers = new Task[_backends.Count];
            initialTasks = new Task[_backends.Count];
            var index = 0;

            foreach (var state in _backends.Values)
            {
                workers[index] = Task.Run(() => RunBackendLoopAsync(state, stoppingToken), CancellationToken.None);
                initialTasks[index] = state.InitialAttemptCompleted.Task;
                index++;
            }

            _workerTasks = workers;
            _stopWorkersTask = null;
            Volatile.Write(ref _started, 1);
        }

        var allInitial = Task.WhenAll(initialTasks);
        if (_options.StartupWaitTimeout > TimeSpan.Zero)
        {
            var delayTask = Task.Delay(_options.StartupWaitTimeout, cancellationToken);
            var completed = await Task.WhenAny(allInitial, delayTask).ConfigureAwait(false);
            if (completed == delayTask)
            {
                cancellationToken.ThrowIfCancellationRequested();
            }
        }
    }

    public async Task StopAsync(CancellationToken cancellationToken)
    {
        Task stopTask;
        lock (_lifecycleLock)
        {
            stopTask = EnsureStopWorkersTaskLocked();
        }

        try
        {
            await stopTask.WaitAsync(cancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            // Host shutdown timeout expired; Dispose/DisposeAsync still awaits stopTask before disposing locks.
        }
    }

    public GuideBackendSnapshot? GetSnapshot(string backendId)
    {
        if (string.IsNullOrWhiteSpace(backendId) || !_backends.TryGetValue(backendId, out var state))
        {
            return null;
        }

        return Volatile.Read(ref state.Snapshot);
    }

    public async Task<GuideBackendSnapshot?> GetSnapshotAsync(
        string backendId,
        CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(backendId) || !_backends.TryGetValue(backendId, out var state))
        {
            return null;
        }

        var snapshot = Volatile.Read(ref state.Snapshot);
        if (snapshot is not null)
        {
            return snapshot;
        }

        if (Volatile.Read(ref _started) != 0 && !state.InitialAttemptCompleted.Task.IsCompleted)
        {
            await state.InitialAttemptCompleted.Task.WaitAsync(cancellationToken);
            snapshot = Volatile.Read(ref state.Snapshot);
        }

        return snapshot;
    }

    public IReadOnlyList<GuideProgramme> GetChannelProgrammes(
        string backendId,
        int channelId,
        DateTimeOffset start,
        DateTimeOffset end)
    {
        var snapshot = GetSnapshot(backendId);
        return snapshot is null ? [] : snapshot.GetChannelProgrammes(channelId, start, end);
    }

    public IReadOnlyDictionary<int, IReadOnlyList<GuideProgramme>> QueryWindow(
        string backendId,
        DateTimeOffset start,
        DateTimeOffset end,
        IReadOnlyList<int> channelIds)
    {
        ArgumentNullException.ThrowIfNull(channelIds);

        var snapshot = GetSnapshot(backendId);
        if (snapshot is not null)
        {
            return snapshot.QueryWindow(start, end, channelIds);
        }

        var empty = new Dictionary<int, IReadOnlyList<GuideProgramme>>(channelIds.Count);
        foreach (var channelId in channelIds)
        {
            empty[channelId] = [];
        }

        return empty;
    }

    public IEnumerable<ChannelGuideProgrammes> EnumerateWindow(
        string backendId,
        DateTimeOffset start,
        DateTimeOffset end)
    {
        var snapshot = GetSnapshot(backendId);
        return snapshot is null ? [] : snapshot.EnumerateWindow(start, end);
    }

    public (GuideProgramme? Current, GuideProgramme? Next) GetCurrentAndNext(
        string backendId,
        int channelId,
        DateTimeOffset asOf)
    {
        var snapshot = GetSnapshot(backendId);
        return snapshot is null ? (null, null) : snapshot.GetCurrentAndNext(channelId, asOf);
    }

    public Task<GuideRefreshResult> RefreshBackendAsync(
        string backendId,
        CancellationToken cancellationToken = default)
    {
        ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);

        if (string.IsNullOrWhiteSpace(backendId) || !_backends.TryGetValue(backendId, out var state))
        {
            return Task.FromResult(new GuideRefreshResult(
                Succeeded: false,
                Snapshot: null,
                ParseErrors: 0,
                ErrorMessage: $"Unknown backend '{backendId}'."));
        }

        return RefreshStateAsync(state, cancellationToken, throwIfDisposed: true);
    }

    public ValueTask DisposeAsync() => new(DisposeCoreAsync());

    public void Dispose() => DisposeCoreAsync().GetAwaiter().GetResult();

    private Task EnsureStopWorkersTaskLocked()
    {
        if (_stopWorkersTask is not null)
        {
            return _stopWorkersTask;
        }

        var cts = _shutdownCts;
        _shutdownCts = null;

        var workers = _workerTasks;
        _workerTasks = [];

        _stopWorkersTask = cts is null && workers.Length == 0
            ? Task.CompletedTask
            : ShutdownWorkersAsync(cts, workers);
        return _stopWorkersTask;
    }

    private static async Task ShutdownWorkersAsync(CancellationTokenSource? cts, Task[] workers)
    {
        try
        {
            if (cts is not null)
            {
                await cts.CancelAsync().ConfigureAwait(false);
            }

            if (workers.Length > 0)
            {
                await Task.WhenAll(workers).ConfigureAwait(false);
            }
        }
        finally
        {
            cts?.Dispose();
        }
    }

    private Task DisposeCoreAsync()
    {
        lock (_lifecycleLock)
        {
            if (_disposeTask is not null)
            {
                return _disposeTask;
            }

            Volatile.Write(ref _disposed, 1);
            var stopTask = EnsureStopWorkersTaskLocked();
            TaskCompletionSource<bool>? refreshesCompleted = null;
            if (_activeRefreshes > 0)
            {
                refreshesCompleted = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
                _allRefreshesCompleted = refreshesCompleted;
            }

            _disposeTask = CompleteDisposeAsync(stopTask, refreshesCompleted);
            return _disposeTask;
        }
    }

    private async Task CompleteDisposeAsync(
        Task stopTask,
        TaskCompletionSource<bool>? refreshesCompleted)
    {
        try
        {
            await _disposeCts.CancelAsync().ConfigureAwait(false);
            await stopTask.ConfigureAwait(false);
            if (refreshesCompleted is not null)
            {
                await refreshesCompleted.Task.ConfigureAwait(false);
            }
        }
        finally
        {
            foreach (var state in _backends.Values)
            {
                state.RefreshLock.Dispose();
            }

            _disposeCts.Dispose();
        }
    }

    private bool TryBeginRefresh()
    {
        lock (_lifecycleLock)
        {
            if (_disposed != 0)
            {
                return false;
            }

            _activeRefreshes++;
            return true;
        }
    }

    private void EndRefresh()
    {
        lock (_lifecycleLock)
        {
            _activeRefreshes--;
            if (_disposed != 0 && _activeRefreshes == 0)
            {
                _allRefreshesCompleted?.TrySetResult(true);
            }
        }
    }

    private async Task RunBackendLoopAsync(BackendState state, CancellationToken stoppingToken)
    {
        try
        {
            try
            {
                await RefreshStateAsync(state, stoppingToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested || Volatile.Read(ref _disposed) != 0)
            {
                return;
            }
            catch (Exception ex)
            {
                _logger.LogError(
                    ex,
                    "Unexpected error during initial guide cache refresh for backend {BackendId}",
                    state.Backend.Id);
            }
            finally
            {
                state.InitialAttemptCompleted.TrySetResult(true);
            }

            if (_options.RefreshInterval <= TimeSpan.Zero)
            {
                return;
            }

            using var timer = new PeriodicTimer(_options.RefreshInterval, _clock);
            while (await timer.WaitForNextTickAsync(stoppingToken).ConfigureAwait(false))
            {
                try
                {
                    await RefreshStateAsync(state, stoppingToken).ConfigureAwait(false);
                }
                catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested || Volatile.Read(ref _disposed) != 0)
                {
                    break;
                }
                catch (Exception ex)
                {
                    _logger.LogError(
                        ex,
                        "Unexpected error during periodic guide cache refresh for backend {BackendId}",
                        state.Backend.Id);
                }
            }
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested || Volatile.Read(ref _disposed) != 0)
        {
            // Normal shutdown.
        }
    }

    private async Task<GuideRefreshResult> RefreshStateAsync(
        BackendState state,
        CancellationToken cancellationToken,
        bool throwIfDisposed = false)
    {
        if (!TryBeginRefresh())
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (throwIfDisposed)
            {
                throw new ObjectDisposedException(nameof(GuideCache));
            }

            return new GuideRefreshResult(
                Succeeded: false,
                Snapshot: GetSnapshot(state.Backend.Id),
                ParseErrors: 0,
                ErrorMessage: "Guide cache is disposed.");
        }

        CancellationTokenSource? linkedCts = null;
        try
        {
            var effectiveToken = _disposeCts.Token;
            if (cancellationToken.CanBeCanceled)
            {
                linkedCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, _disposeCts.Token);
                effectiveToken = linkedCts.Token;
            }

            await state.RefreshLock.WaitAsync(effectiveToken).ConfigureAwait(false);
            try
            {
                var catalogSnapshot = await _catalog.GetSnapshotAsync(state.Backend.Id, effectiveToken).ConfigureAwait(false);
                if (catalogSnapshot is null)
                {
                    var previousWithoutCatalog = MarkStaleIfPresent(state);
                    _statusTracker.RecordGuideFailure(state.Backend.Id);
                    return new GuideRefreshResult(
                        Succeeded: false,
                        previousWithoutCatalog,
                        ParseErrors: 0,
                        ErrorMessage: "Channel catalog snapshot is unavailable.");
                }

                var refreshedAt = _clock.GetUtcNow();
                var windowStart = refreshedAt - _options.Lookback;
                var windowEnd = refreshedAt + _options.Lookahead;

                var grid = await _client.GetGridAsync(
                    state.Backend,
                    windowStart,
                    windowEnd,
                    state.Backend.ChannelProfileId,
                    effectiveToken).ConfigureAwait(false);

                var snapshot = BuildSnapshot(
                    state.Backend,
                    catalogSnapshot,
                    grid,
                    windowStart,
                    windowEnd,
                    refreshedAt);

                Volatile.Write(ref state.Snapshot, snapshot);
                _statusTracker.RecordGuideSuccess(state.Backend.Id, refreshedAt, snapshot.ParseErrors);

                _logger.LogDebug(
                    "Refreshed guide cache for backend {BackendId}: {ChannelCount} channels with programmes, {ProgrammeCount} entries, {ParseErrors} parse errors, {EstimatedBytes} bytes (truncated={Truncated})",
                    state.Backend.Id,
                    snapshot.TrackedChannelCount,
                    snapshot.ProgrammeCount,
                    snapshot.ParseErrors,
                    snapshot.EstimatedMemoryBytes,
                    snapshot.DescriptionsTruncated);

                NotifyGuideRefreshed(state.Backend.Id, snapshot.ETag, refreshedAt);
                return new GuideRefreshResult(Succeeded: true, snapshot, snapshot.ParseErrors, ErrorMessage: null);
            }
            catch (OperationCanceledException) when (effectiveToken.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception ex) when (ex is DispatcharrClientException or HttpRequestException or IOException or JsonException)
            {
                var previous = MarkStaleIfPresent(state);
                _statusTracker.RecordGuideFailure(state.Backend.Id);
                _logger.LogWarning(
                    "Guide cache refresh failed for backend {BackendId}: {ErrorType}",
                    state.Backend.Id,
                    ex.GetType().Name);

                return new GuideRefreshResult(Succeeded: false, previous, ParseErrors: 0, ex.Message);
            }
            finally
            {
                state.RefreshLock.Release();
            }
        }
        finally
        {
            linkedCts?.Dispose();
            EndRefresh();
        }
    }

    private static GuideBackendSnapshot? MarkStaleIfPresent(BackendState state)
    {
        var previous = Volatile.Read(ref state.Snapshot);
        if (previous is not null && !previous.Stale)
        {
            previous = previous with { Stale = true };
            Volatile.Write(ref state.Snapshot, previous);
        }

        return previous;
    }

    private void NotifyGuideRefreshed(string backendId, string etag, DateTimeOffset refreshedAt)
    {
        var handler = GuideRefreshed;
        if (handler is null)
        {
            return;
        }

        var args = new GuideRefreshedEventArgs(backendId, etag, refreshedAt);
        foreach (var subscriber in handler.GetInvocationList())
        {
            try
            {
                ((EventHandler<GuideRefreshedEventArgs>)subscriber)(this, args);
            }
            catch (Exception ex)
            {
                _logger.LogWarning(
                    ex,
                    "GuideRefreshed subscriber threw while handling refresh for backend {BackendId}",
                    backendId);
            }
        }
    }

    private GuideBackendSnapshot BuildSnapshot(
        DispatcharrBackendConfig backend,
        ChannelCatalogSnapshot catalogSnapshot,
        DispatcharrGridResult grid,
        DateTimeOffset windowStart,
        DateTimeOffset windowEnd,
        DateTimeOffset refreshedAt)
    {
        var channelsByKey = BuildChannelKeyIndex(catalogSnapshot.Channels);
        var orderedChannelIdsBuilder = ImmutableArray.CreateBuilder<int>(catalogSnapshot.Channels.Count);
        foreach (var ch in catalogSnapshot.Channels)
        {
            orderedChannelIdsBuilder.Add(ch.Id);
        }

        var orderedChannelIds = orderedChannelIdsBuilder.ToImmutable();
        var perChannelLists = new Dictionary<int, List<GuideProgramme>>();
        var parseErrors = Math.Max(0, grid.ParseErrors);

        foreach (var raw in grid.Programs)
        {
            if (raw.EndTime <= raw.StartTime)
            {
                parseErrors++;
                continue;
            }

            if (string.IsNullOrWhiteSpace(raw.TvgId))
            {
                continue;
            }

            var key = raw.TvgId.Trim();
            if (!channelsByKey.TryGetValue(key, out var targetChannelIds))
            {
                continue;
            }

            var categories = NormalizeCategories(raw.Categories);
            var titleMarkers = GuideTitleMarkers.StripTrailingMarkers(raw.Title ?? string.Empty);
            var programme = new GuideProgramme(
                raw.Id ?? string.Empty,
                raw.StartTime.ToUniversalTime(),
                raw.EndTime.ToUniversalTime(),
                titleMarkers.Title,
                raw.SubTitle,
                raw.Description,
                categories,
                raw.IsLive || titleMarkers.IsLive,
                raw.IsNew || titleMarkers.IsNew,
                raw.IsPremiere || titleMarkers.IsPremiere);

            foreach (var channelId in targetChannelIds)
            {
                if (!perChannelLists.TryGetValue(channelId, out var list))
                {
                    list = [];
                    perChannelLists[channelId] = list;
                }

                list.Add(programme);
            }
        }

        foreach (var list in perChannelLists.Values)
        {
            SortAndDeduplicateInPlace(list);
        }

        var estimatedBytes = EstimateSnapshotBytes(orderedChannelIds.Length, perChannelLists);
        var descriptionsTruncated = false;
        var truncatedCount = 0;

        if (_options.MaxMemoryBytesPerBackend > 0 && estimatedBytes > _options.MaxMemoryBytesPerBackend)
        {
            var maxDescChars = Math.Max(0, _options.MaxDescriptionCharsWhenOverBudget);
            var truncatedByReference = new Dictionary<GuideProgramme, GuideProgramme>(ReferenceEqualityComparer.Instance);

            foreach (var list in perChannelLists.Values)
            {
                for (var i = 0; i < list.Count; i++)
                {
                    var current = list[i];
                    if (current.Description is null || current.Description.Length <= maxDescChars)
                    {
                        continue;
                    }

                    if (!truncatedByReference.TryGetValue(current, out var shortened))
                    {
                        shortened = current with
                        {
                            Description = maxDescChars == 0 ? null : current.Description[..maxDescChars],
                        };
                        truncatedByReference[current] = shortened;
                        truncatedCount++;
                    }

                    list[i] = shortened;
                }
            }

            descriptionsTruncated = truncatedCount > 0;
            var originalBytes = estimatedBytes;
            estimatedBytes = EstimateSnapshotBytes(orderedChannelIds.Length, perChannelLists);

            _logger.LogWarning(
                "Guide cache for backend {BackendId} exceeded {BudgetBytes} bytes ({OriginalBytes} bytes); truncated {TruncatedCount} descriptions beyond {MaxChars} chars -> {EstimatedBytes} bytes",
                backend.Id,
                _options.MaxMemoryBytesPerBackend,
                originalBytes,
                truncatedCount,
                maxDescChars,
                estimatedBytes);
        }

        var totalProgrammes = 0;
        var tracksBuilder = new Dictionary<int, ChannelGuideTrack>(perChannelLists.Count);
        foreach (var (channelId, list) in perChannelLists)
        {
            if (list.Count == 0)
            {
                continue;
            }

            var programmes = list.ToArray();
            var prefixMaxEndTicks = new long[programmes.Length];
            var maxEnd = long.MinValue;
            for (var i = 0; i < programmes.Length; i++)
            {
                var endTicks = programmes[i].End.UtcTicks;
                if (endTicks > maxEnd)
                {
                    maxEnd = endTicks;
                }

                prefixMaxEndTicks[i] = maxEnd;
            }

            tracksBuilder[channelId] = new ChannelGuideTrack(programmes, prefixMaxEndTicks);
            totalProgrammes += programmes.Length;
        }

        var tracks = tracksBuilder.ToFrozenDictionary();
        var etag = ComputeSha1ETag(backend.Id, orderedChannelIds, tracks);

        return new GuideBackendSnapshot(
            backend.Id,
            etag,
            refreshedAt,
            windowStart.ToUniversalTime(),
            windowEnd.ToUniversalTime(),
            stale: false,
            parseErrors,
            estimatedBytes,
            descriptionsTruncated,
            truncatedCount,
            orderedChannelIds,
            totalProgrammes,
            tracks);
    }

    private static Dictionary<string, List<int>> BuildChannelKeyIndex(IReadOnlyList<CatalogChannel> channels)
    {
        var map = new Dictionary<string, List<int>>(channels.Count * 2, StringComparer.OrdinalIgnoreCase);

        foreach (var channel in channels)
        {
            if (!string.IsNullOrWhiteSpace(channel.TvgId))
            {
                AddChannelMapping(map, channel.TvgId.Trim(), channel.Id);
            }

            if (!string.IsNullOrWhiteSpace(channel.Uuid))
            {
                AddChannelMapping(map, channel.Uuid.Trim(), channel.Id);
            }
        }

        return map;
    }

    private static void AddChannelMapping(Dictionary<string, List<int>> map, string key, int channelId)
    {
        if (!map.TryGetValue(key, out var list))
        {
            list = [channelId];
            map[key] = list;
            return;
        }

        if (!list.Contains(channelId))
        {
            list.Add(channelId);
        }
    }

    private static ImmutableArray<string> NormalizeCategories(IReadOnlyList<string>? categories)
    {
        if (categories is null || categories.Count == 0)
        {
            return [];
        }

        if (categories is ImmutableArray<string> immutable)
        {
            return immutable;
        }

        return [.. categories];
    }

    private static void SortAndDeduplicateInPlace(List<GuideProgramme> list)
    {
        if (list.Count <= 1)
        {
            return;
        }

        list.Sort(static (left, right) =>
        {
            var startCompare = left.Start.UtcTicks.CompareTo(right.Start.UtcTicks);
            if (startCompare != 0)
            {
                return startCompare;
            }

            var endCompare = left.End.UtcTicks.CompareTo(right.End.UtcTicks);
            if (endCompare != 0)
            {
                return endCompare;
            }

            return StringComparer.Ordinal.Compare(left.Id, right.Id);
        });

        var writeIndex = 1;
        for (var readIndex = 1; readIndex < list.Count; readIndex++)
        {
            var prev = list[writeIndex - 1];
            var current = list[readIndex];
            var sameSlotAndId = current.Start.UtcTicks == prev.Start.UtcTicks
                && current.End.UtcTicks == prev.End.UtcTicks
                && !string.IsNullOrEmpty(current.Id)
                && string.Equals(current.Id, prev.Id, StringComparison.Ordinal);

            if (!sameSlotAndId)
            {
                list[writeIndex++] = current;
            }
        }

        if (writeIndex < list.Count)
        {
            list.RemoveRange(writeIndex, list.Count - writeIndex);
        }
    }

    private static long EstimateSnapshotBytes(
        int orderedChannelCount,
        Dictionary<int, List<GuideProgramme>> perChannelLists)
    {
        const long objectOverhead = 24;
        const long programmeRecordBaseBytes = 88;
        const long trackBaseBytes = 96;

        long total = 128 + 24 + (orderedChannelCount * 4L);
        var seenProgrammes = new HashSet<GuideProgramme>(ReferenceEqualityComparer.Instance);

        foreach (var list in perChannelLists.Values)
        {
            if (list.Count == 0)
            {
                continue;
            }

            // ChannelGuideTrack + GuideProgramme[] refs (8 B) + long[] PrefixMaxEndTicks (8 B).
            total += trackBaseBytes + (objectOverhead * 2) + (list.Count * 16L);

            foreach (var programme in list)
            {
                if (!seenProgrammes.Add(programme))
                {
                    continue;
                }

                total += programmeRecordBaseBytes
                    + EstimateStringBytes(programme.Id)
                    + EstimateStringBytes(programme.Title)
                    + EstimateStringBytes(programme.SubTitle)
                    + EstimateStringBytes(programme.Description);

                if (programme.Category.Length > 0)
                {
                    total += objectOverhead + (programme.Category.Length * 8L);
                    foreach (var cat in programme.Category)
                    {
                        total += EstimateStringBytes(cat);
                    }
                }
            }
        }

        return total;
    }

    private static long EstimateStringBytes(string? value)
    {
        if (value is null)
        {
            return 0;
        }

        // CLR string header/length/null terminator (~26 bytes) + UTF-16 payload rounded to 8 bytes.
        return 26L + (((value.Length * 2L) + 7L) & ~7L);
    }

    private static string ComputeSha1ETag(
        string backendId,
        ImmutableArray<int> orderedChannelIds,
        FrozenDictionary<int, ChannelGuideTrack> tracks)
    {
        using var hasher = IncrementalHash.CreateHash(HashAlgorithmName.SHA1);
        WriteString(hasher, backendId);

        WriteInt32(hasher, orderedChannelIds.Length);
        foreach (var channelId in orderedChannelIds)
        {
            WriteInt32(hasher, channelId);
            if (!tracks.TryGetValue(channelId, out var track))
            {
                WriteInt32(hasher, 0);
                continue;
            }

            var programmes = track.Programmes;
            WriteInt32(hasher, programmes.Length);
            foreach (var programme in programmes)
            {
                WriteString(hasher, programme.Id);
                WriteInt64(hasher, programme.Start.UtcTicks);
                WriteInt64(hasher, programme.End.UtcTicks);
                WriteString(hasher, programme.Title);
                WriteString(hasher, programme.SubTitle);
                WriteString(hasher, programme.Description);
                WriteInt32(hasher, programme.Category.Length);
                foreach (var cat in programme.Category)
                {
                    WriteString(hasher, cat);
                }

                Span<byte> flagBytes =
                [
                    programme.IsLive ? (byte)1 : (byte)0,
                    programme.IsNew ? (byte)1 : (byte)0,
                    programme.IsPremiere ? (byte)1 : (byte)0,
                ];
                hasher.AppendData(flagBytes);
            }
        }

        Span<byte> digest = stackalloc byte[SHA1.HashSizeInBytes];
        hasher.GetHashAndReset(digest);
        return Convert.ToHexStringLower(digest);
    }

    private static void WriteInt32(IncrementalHash hasher, int value)
    {
        Span<byte> buf = stackalloc byte[sizeof(int)];
        BinaryPrimitives.WriteInt32LittleEndian(buf, value);
        hasher.AppendData(buf);
    }

    private static void WriteInt64(IncrementalHash hasher, long value)
    {
        Span<byte> buf = stackalloc byte[sizeof(long)];
        BinaryPrimitives.WriteInt64LittleEndian(buf, value);
        hasher.AppendData(buf);
    }

    private static void WriteString(IncrementalHash hasher, string? value)
    {
        if (value is null)
        {
            WriteInt32(hasher, -1);
            return;
        }

        var byteCount = Encoding.UTF8.GetByteCount(value);
        WriteInt32(hasher, byteCount);
        if (byteCount == 0)
        {
            return;
        }

        if (byteCount <= 512)
        {
            Span<byte> buf = stackalloc byte[byteCount];
            Encoding.UTF8.GetBytes(value, buf);
            hasher.AppendData(buf);
        }
        else
        {
            hasher.AppendData(Encoding.UTF8.GetBytes(value));
        }
    }

    private sealed class BackendState(DispatcharrBackendConfig backend)
    {
        public DispatcharrBackendConfig Backend { get; } = backend;

        public SemaphoreSlim RefreshLock { get; } = new(1, 1);

        public TaskCompletionSource<bool> InitialAttemptCompleted { get; } =
            new(TaskCreationOptions.RunContinuationsAsynchronously);

        public GuideBackendSnapshot? Snapshot;
    }
}
