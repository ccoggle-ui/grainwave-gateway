// SPDX-License-Identifier: AGPL-3.0-or-later
using System.Buffers.Binary;
using System.Collections.Frozen;
using System.Collections.Immutable;
using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Grainwave.LiveGateway.Backends;
using Grainwave.LiveGateway.Configuration;
using Grainwave.LiveGateway.Provisioning;
using Microsoft.Extensions.Options;

namespace Grainwave.LiveGateway.Catalog;

/// <summary>
/// Shared per-backend channel and group catalog. Each configured Dispatcharr backend runs an
/// independent 10-minute refresh loop (plus admin on-demand refreshes) using its service
/// account, publishing immutable snapshots keyed by a deterministic SHA-1 ETag and retaining
/// the last snapshot marked stale when a backend fails.
/// </summary>
public sealed class ChannelCatalog : IChannelCatalog, IHostedService, IAsyncDisposable, IDisposable
{
    private readonly FrozenDictionary<string, BackendState> _backends;
    private readonly IDispatcharrClient _client;
    private readonly IBackendStatusTracker _statusTracker;
    private readonly TimeProvider _clock;
    private readonly ILogger<ChannelCatalog> _logger;
    private readonly string _pathBase;
    private readonly ChannelCatalogOptions _catalogOptions;

    private CancellationTokenSource? _shutdownCts;
    private Task[] _workerTasks = [];
    private int _started;
    private int _disposed;

    public event EventHandler<ChannelCatalogSnapshotChangedEventArgs>? SnapshotChanged;

    public ChannelCatalog(
        IBackendRegistry backendRegistry,
        IDispatcharrClient client,
        IBackendStatusTracker statusTracker,
        IOptions<GatewayOptions> gatewayOptions,
        IOptions<ChannelCatalogOptions> catalogOptions,
        TimeProvider clock,
        ILogger<ChannelCatalog> logger)
    {
        ArgumentNullException.ThrowIfNull(backendRegistry);
        _client = client ?? throw new ArgumentNullException(nameof(client));
        _statusTracker = statusTracker ?? throw new ArgumentNullException(nameof(statusTracker));
        ArgumentNullException.ThrowIfNull(gatewayOptions);
        ArgumentNullException.ThrowIfNull(catalogOptions);
        _clock = clock ?? throw new ArgumentNullException(nameof(clock));
        _logger = logger ?? throw new ArgumentNullException(nameof(logger));

        _pathBase = gatewayOptions.Value.PathBase;
        _catalogOptions = catalogOptions.Value;

        _backends = backendRegistry.GetAll()
            .ToFrozenDictionary(
                static backend => backend.Id,
                static backend => new BackendState(backend),
                StringComparer.Ordinal);
    }

    public async Task StartAsync(CancellationToken cancellationToken)
    {
        ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);

        if (_backends.Count == 0)
        {
            Volatile.Write(ref _started, 1);
            return;
        }

        _shutdownCts = new CancellationTokenSource();
        var stoppingToken = _shutdownCts.Token;

        var workers = new Task[_backends.Count];
        var initialTasks = new Task[_backends.Count];
        var index = 0;

        foreach (var state in _backends.Values)
        {
            workers[index] = RunBackendLoopAsync(state, stoppingToken);
            initialTasks[index] = state.InitialAttemptCompleted.Task;
            index++;
        }

        _workerTasks = workers;
        Volatile.Write(ref _started, 1);

        var allInitial = Task.WhenAll(initialTasks);
        if (_catalogOptions.StartupWaitTimeout > TimeSpan.Zero)
        {
            var delayTask = Task.Delay(_catalogOptions.StartupWaitTimeout, cancellationToken);
            var completed = await Task.WhenAny(allInitial, delayTask);
            if (completed == delayTask)
            {
                cancellationToken.ThrowIfCancellationRequested();
            }
        }
    }

    public async Task StopAsync(CancellationToken cancellationToken)
    {
        var cts = Interlocked.Exchange(ref _shutdownCts, null);
        if (cts is null)
        {
            return;
        }

        await cts.CancelAsync();

        if (_workerTasks.Length > 0)
        {
            var allStopped = Task.WhenAll(_workerTasks);
            try
            {
                await allStopped.WaitAsync(cancellationToken);
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                // Host shutdown timeout expired; proceed with disposal.
            }
        }

        cts.Dispose();
    }

    public ChannelCatalogSnapshot? GetSnapshot(string backendId)
    {
        if (string.IsNullOrWhiteSpace(backendId) || !_backends.TryGetValue(backendId, out var state))
        {
            return null;
        }

        return Volatile.Read(ref state.Snapshot);
    }

    public async Task<ChannelCatalogSnapshot?> GetSnapshotAsync(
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

    public Task<CatalogRefreshResult> RefreshBackendAsync(
        string backendId,
        CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(backendId) || !_backends.TryGetValue(backendId, out var state))
        {
            return Task.FromResult(new CatalogRefreshResult(
                Succeeded: false,
                Snapshot: null,
                ErrorMessage: $"Unknown backend '{backendId}'."));
        }

        return RefreshStateAsync(state, cancellationToken);
    }

    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
        {
            return;
        }

        await StopAsync(CancellationToken.None);
        foreach (var state in _backends.Values)
        {
            state.RefreshLock.Dispose();
        }
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
        {
            return;
        }

        var cts = Interlocked.Exchange(ref _shutdownCts, null);
        if (cts is not null)
        {
            cts.Cancel();
            cts.Dispose();
        }

        foreach (var state in _backends.Values)
        {
            state.RefreshLock.Dispose();
        }
    }

    private async Task RunBackendLoopAsync(BackendState state, CancellationToken stoppingToken)
    {
        try
        {
            try
            {
                await RefreshStateAsync(state, stoppingToken);
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                return;
            }
            catch (Exception ex)
            {
                _logger.LogError(
                    ex,
                    "Unexpected error during initial channel catalog refresh for backend {BackendId}",
                    state.Backend.Id);
            }
            finally
            {
                state.InitialAttemptCompleted.TrySetResult(true);
            }

            if (_catalogOptions.RefreshInterval <= TimeSpan.Zero)
            {
                return;
            }

            using var timer = new PeriodicTimer(_catalogOptions.RefreshInterval, _clock);
            while (await timer.WaitForNextTickAsync(stoppingToken))
            {
                try
                {
                    await RefreshStateAsync(state, stoppingToken);
                }
                catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
                {
                    break;
                }
                catch (Exception ex)
                {
                    _logger.LogError(
                        ex,
                        "Unexpected error during periodic channel catalog refresh for backend {BackendId}",
                        state.Backend.Id);
                }
            }
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
        {
            // Normal shutdown.
        }
    }

    private async Task<CatalogRefreshResult> RefreshStateAsync(
        BackendState state,
        CancellationToken cancellationToken)
    {
        ChannelCatalogSnapshot? changedSnapshot = null;
        CatalogRefreshResult result;

        await state.RefreshLock.WaitAsync(cancellationToken);
        try
        {
            var categories = await _client.GetCategoriesAsync(state.Backend, cancellationToken);
            var channels = await _client.GetChannelsAsync(
                state.Backend,
                state.Backend.ChannelProfileId,
                cancellationToken);

            var refreshedAt = _clock.GetUtcNow();
            var snapshot = BuildSnapshot(state.Backend, categories, channels, refreshedAt);
            var previous = Volatile.Read(ref state.Snapshot);
            var etagChanged = !string.Equals(previous?.ETag, snapshot.ETag, StringComparison.Ordinal);
            Volatile.Write(ref state.Snapshot, snapshot);
            _statusTracker.RecordCatalogSuccess(state.Backend.Id, refreshedAt);

            if (etagChanged)
            {
                changedSnapshot = snapshot;
            }

            _logger.LogDebug(
                "Refreshed channel catalog for backend {BackendId}: {GroupCount} groups, {ChannelCount} channels",
                state.Backend.Id,
                snapshot.Groups.Count,
                snapshot.Channels.Count);

            result = new CatalogRefreshResult(Succeeded: true, snapshot, ErrorMessage: null);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex) when (ex is DispatcharrClientException or HttpRequestException or IOException or JsonException)
        {
            var previous = Volatile.Read(ref state.Snapshot);
            if (previous is not null && !previous.Stale)
            {
                previous = previous with { Stale = true };
                Volatile.Write(ref state.Snapshot, previous);
            }

            _statusTracker.RecordCatalogFailure(state.Backend.Id);
            _logger.LogWarning(
                "Channel catalog refresh failed for backend {BackendId}: {ErrorType}",
                state.Backend.Id,
                ex.GetType().Name);

            result = new CatalogRefreshResult(Succeeded: false, previous, ex.Message);
        }
        finally
        {
            state.RefreshLock.Release();
        }

        if (changedSnapshot is not null)
        {
            NotifySnapshotChanged(changedSnapshot);
        }

        return result;
    }

    private void NotifySnapshotChanged(ChannelCatalogSnapshot snapshot)
    {
        var handler = SnapshotChanged;
        if (handler is null)
        {
            return;
        }

        var args = new ChannelCatalogSnapshotChangedEventArgs(
            snapshot.BackendId,
            snapshot.ETag,
            snapshot.RefreshedAtUtc);
        foreach (var subscriber in handler.GetInvocationList())
        {
            try
            {
                ((EventHandler<ChannelCatalogSnapshotChangedEventArgs>)subscriber)(this, args);
            }
            catch (Exception ex)
            {
                _logger.LogWarning(
                    ex,
                    "SnapshotChanged subscriber threw while handling refresh for backend {BackendId}",
                    snapshot.BackendId);
            }
        }
    }

    private ChannelCatalogSnapshot BuildSnapshot(
        DispatcharrBackendConfig backend,
        IReadOnlyList<DispatcharrCategory> categories,
        IReadOnlyList<DispatcharrChannel> rawChannels,
        DateTimeOffset refreshedAt)
    {
        var channelsList = new List<CatalogChannel>(rawChannels.Count);
        foreach (var raw in rawChannels)
        {
            if (raw.HiddenFromOutput)
            {
                continue;
            }

            var number = raw.EffectiveChannelNumber ?? raw.ChannelNumber;
            if (number.HasValue && number.Value == 0.0)
            {
                number = 0.0;
            }

            var name = !string.IsNullOrEmpty(raw.EffectiveName)
                ? raw.EffectiveName
                : raw.Name ?? string.Empty;

            var tvgId = !string.IsNullOrWhiteSpace(raw.EffectiveTvgId)
                ? raw.EffectiveTvgId
                : string.IsNullOrWhiteSpace(raw.TvgId)
                    ? null
                    : raw.TvgId;

            var epgDataId = raw.EffectiveEpgDataId is > 0
                ? raw.EffectiveEpgDataId
                : raw.EpgDataId is > 0
                    ? raw.EpgDataId
                    : null;

            var groupId = raw.EffectiveChannelGroupId is > 0
                ? raw.EffectiveChannelGroupId.Value
                : raw.ChannelGroupId ?? 0;

            var logoId = raw.EffectiveLogoId is > 0
                ? raw.EffectiveLogoId
                : raw.LogoId is > 0
                    ? raw.LogoId
                    : null;

            var logoUrl = logoId is int validLogoId
                ? BuildLogoUrl(backend.Id, validLogoId)
                : null;

            channelsList.Add(new CatalogChannel(
                raw.Id,
                raw.Uuid ?? string.Empty,
                number,
                name,
                tvgId,
                epgDataId,
                groupId,
                logoId,
                logoUrl));
        }

        channelsList.Sort(static (left, right) =>
        {
            var leftNumber = left.Number ?? double.MaxValue;
            var rightNumber = right.Number ?? double.MaxValue;
            var numberCompare = leftNumber.CompareTo(rightNumber);
            if (numberCompare != 0)
            {
                return numberCompare;
            }

            var nameCompare = StringComparer.Ordinal.Compare(left.Name, right.Name);
            return nameCompare != 0 ? nameCompare : left.Id.CompareTo(right.Id);
        });

        var channelCountsByGroup = new Dictionary<int, int>();
        foreach (var channel in channelsList)
        {
            channelCountsByGroup[channel.GroupId] = channelCountsByGroup.GetValueOrDefault(channel.GroupId) + 1;
        }

        var seenGroups = new HashSet<int>();
        var groupsBuilder = ImmutableArray.CreateBuilder<CatalogGroup>(channelCountsByGroup.Count);
        var order = 0;

        foreach (var category in categories)
        {
            if (!seenGroups.Add(category.Id))
            {
                continue;
            }

            if (!channelCountsByGroup.TryGetValue(category.Id, out var channelCount) || channelCount <= 0)
            {
                continue;
            }

            groupsBuilder.Add(new CatalogGroup(
                category.Id,
                category.Name ?? string.Empty,
                order++,
                channelCount));
        }

        var groups = groupsBuilder.ToImmutable();
        var channels = channelsList.ToImmutableArray();
        var etag = ComputeSha1ETag(backend.Id, groups, channels);

        return new ChannelCatalogSnapshot(
            backend.Id,
            etag,
            refreshedAt,
            stale: false,
            groups,
            channels);
    }

    private string BuildLogoUrl(string backendId, int logoId)
    {
        var prefix = _pathBase == "/" ? string.Empty : _pathBase;
        return $"{prefix}/api/v1/logos/{Uri.EscapeDataString(backendId)}/{logoId.ToString(CultureInfo.InvariantCulture)}";
    }

    private static string ComputeSha1ETag(
        string backendId,
        ImmutableArray<CatalogGroup> groups,
        ImmutableArray<CatalogChannel> channels)
    {
        using var hasher = IncrementalHash.CreateHash(HashAlgorithmName.SHA1);
        WriteString(hasher, backendId);

        WriteInt32(hasher, groups.Length);
        foreach (var group in groups)
        {
            WriteInt32(hasher, group.Id);
            WriteString(hasher, group.Name);
            WriteInt32(hasher, group.Order);
        }

        WriteInt32(hasher, channels.Length);
        foreach (var channel in channels)
        {
            WriteInt32(hasher, channel.Id);
            WriteString(hasher, channel.Uuid);
            WriteNullableDouble(hasher, channel.Number);
            WriteString(hasher, channel.Name);
            WriteString(hasher, channel.TvgId);
            WriteNullableInt32(hasher, channel.EpgDataId);
            WriteInt32(hasher, channel.GroupId);
            WriteNullableInt32(hasher, channel.LogoId);
            WriteString(hasher, channel.LogoUrl);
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

    private static void WriteNullableInt32(IncrementalHash hasher, int? value)
    {
        if (value.HasValue)
        {
            Span<byte> buf = stackalloc byte[1 + sizeof(int)];
            buf[0] = 1;
            BinaryPrimitives.WriteInt32LittleEndian(buf[1..], value.Value);
            hasher.AppendData(buf);
        }
        else
        {
            ReadOnlySpan<byte> absent = [0];
            hasher.AppendData(absent);
        }
    }

    private static void WriteNullableDouble(IncrementalHash hasher, double? value)
    {
        if (value.HasValue)
        {
            Span<byte> buf = stackalloc byte[1 + sizeof(long)];
            buf[0] = 1;
            var normalized = value.Value == 0.0 ? 0.0 : value.Value;
            BinaryPrimitives.WriteInt64LittleEndian(buf[1..], BitConverter.DoubleToInt64Bits(normalized));
            hasher.AppendData(buf);
        }
        else
        {
            ReadOnlySpan<byte> absent = [0];
            hasher.AppendData(absent);
        }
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

        public ChannelCatalogSnapshot? Snapshot;
    }
}
