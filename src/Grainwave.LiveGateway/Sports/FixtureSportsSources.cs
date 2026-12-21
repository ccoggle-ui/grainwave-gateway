// SPDX-License-Identifier: AGPL-3.0-or-later

using System.Buffers.Binary;
using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using Grainwave.LiveGateway.Backends;
using Grainwave.LiveGateway.Catalog;
using Grainwave.Sports;
using Microsoft.Extensions.Logging;
using GatewayCatalogChannel = Grainwave.LiveGateway.Catalog.CatalogChannel;

namespace Grainwave.LiveGateway.Sports;

/// <summary>
/// Serves a <see cref="ChannelCatalogSnapshot"/> per configured backend from the captured
/// Dispatcharr channel page, so <see cref="SportsFixtureMode"/> needs no live backend.
/// </summary>
/// <remarks>
/// The capture holds one backend's channels. They are exposed under every configured backend id
/// because the sports layer keys channels by an encoded <c>"{backendId}:{channelId}"</c> id: two
/// fixture backends then produce two independently visible channel sets, which is exactly what
/// per-backend visibility needs to be exercised.
/// </remarks>
public sealed class FixtureChannelCatalog : IChannelCatalog
{
    private readonly SportsFixtureMode _mode;
    private readonly IBackendRegistry _backends;
    private readonly TimeProvider _clock;
    private readonly ILogger<FixtureChannelCatalog>? _logger;
    private readonly object _gate = new();
    private Dictionary<string, ChannelCatalogSnapshot> _snapshots = new(StringComparer.Ordinal);

    /// <inheritdoc />
    public event EventHandler<ChannelCatalogSnapshotChangedEventArgs>? SnapshotChanged;

    /// <summary>
    /// Initializes a new instance of the <see cref="FixtureChannelCatalog"/> class.
    /// </summary>
    /// <param name="mode">The resolved fixture mode.</param>
    /// <param name="backends">The configured backends the snapshots are published for.</param>
    /// <param name="clock">The clock used for the snapshot timestamp and ETag.</param>
    /// <param name="logger">Optional logger.</param>
    public FixtureChannelCatalog(
        SportsFixtureMode mode,
        IBackendRegistry backends,
        TimeProvider clock,
        ILogger<FixtureChannelCatalog>? logger = null)
    {
        ArgumentNullException.ThrowIfNull(mode);
        ArgumentNullException.ThrowIfNull(backends);
        ArgumentNullException.ThrowIfNull(clock);

        _mode = mode;
        _backends = backends;
        _clock = clock;
        _logger = logger;
    }

    /// <inheritdoc />
    public ChannelCatalogSnapshot? GetSnapshot(string backendId)
    {
        if (string.IsNullOrWhiteSpace(backendId) || !_backends.GetAll().Any(b => b.Id == backendId))
        {
            return null;
        }

        ChannelCatalogSnapshot? changedSnapshot = null;
        ChannelCatalogSnapshot? result;
        lock (_gate)
        {
            if (_snapshots.TryGetValue(backendId, out var cached))
            {
                return cached;
            }

            var channels = SportsFixtureFiles.ReadChannels(_mode.Directory!);
            if (channels.Count == 0)
            {
                _logger?.LogWarning(
                    "Sports fixture mode found no channels in {Directory}; the fixture catalog stays empty",
                    _mode.Directory);
                return null;
            }

            result = BuildSnapshot(backendId, channels, _clock.GetUtcNow());
            _snapshots[backendId] = result;
            changedSnapshot = result;
        }

        if (changedSnapshot is not null)
        {
            NotifySnapshotChanged(changedSnapshot);
        }

        return result;
    }

    /// <inheritdoc />
    public Task<ChannelCatalogSnapshot?> GetSnapshotAsync(
        string backendId,
        CancellationToken cancellationToken = default) =>
        Task.FromResult(GetSnapshot(backendId));

    /// <inheritdoc />
    public Task<CatalogRefreshResult> RefreshBackendAsync(
        string backendId,
        CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(backendId) || !_backends.GetAll().Any(b => b.Id == backendId))
        {
            return Task.FromResult(new CatalogRefreshResult(
                Succeeded: false,
                Snapshot: null,
                ErrorMessage: "fixture mode does not refresh from a backend"));
        }

        ChannelCatalogSnapshot? changedSnapshot = null;
        ChannelCatalogSnapshot? snapshot;
        bool succeeded;
        lock (_gate)
        {
            var channels = SportsFixtureFiles.ReadChannels(_mode.Directory!);
            if (channels.Count == 0)
            {
                _logger?.LogWarning(
                    "Sports fixture mode found no channels in {Directory}; the fixture catalog stays empty",
                    _mode.Directory);
                _snapshots.TryGetValue(backendId, out snapshot);
                succeeded = false;
            }
            else
            {
                snapshot = BuildSnapshot(backendId, channels, _clock.GetUtcNow());
                _snapshots.TryGetValue(backendId, out var previous);
                var etagChanged = !string.Equals(previous?.ETag, snapshot.ETag, StringComparison.Ordinal);
                _snapshots[backendId] = snapshot;
                if (etagChanged)
                {
                    changedSnapshot = snapshot;
                }

                succeeded = true;
            }
        }

        if (changedSnapshot is not null)
        {
            NotifySnapshotChanged(changedSnapshot);
        }

        return Task.FromResult(new CatalogRefreshResult(
            Succeeded: succeeded,
            Snapshot: snapshot,
            ErrorMessage: "fixture mode does not refresh from a backend"));
    }

    private static ChannelCatalogSnapshot BuildSnapshot(
        string backendId,
        IReadOnlyList<FixtureChannel> channels,
        DateTimeOffset refreshedAt)
    {
        var groups = channels
            .Select(static channel => channel.GroupId)
            .Distinct()
            .Order()
            .Select((id, index) => new CatalogGroup(id, id.ToString(CultureInfo.InvariantCulture), index))
            .ToList();

        var mappedChannels = channels
            .Select(channel => new GatewayCatalogChannel(
                channel.Id,
                channel.Uuid ?? string.Empty,
                channel.Number,
                channel.Name,
                channel.TvgId,
                null,
                channel.GroupId,
                channel.LogoId,
                null))
            .ToList();

        var etag = ComputeFixtureETag(backendId, groups, mappedChannels);

        return new ChannelCatalogSnapshot(
            backendId,
            etag,
            refreshedAt,
            stale: false,
            groups,
            mappedChannels);
    }

    private static string ComputeFixtureETag(
        string backendId,
        IReadOnlyList<CatalogGroup> groups,
        IReadOnlyList<GatewayCatalogChannel> channels)
    {
        using var hasher = IncrementalHash.CreateHash(HashAlgorithmName.SHA1);
        WriteString(hasher, backendId);
        WriteInt32(hasher, groups.Count);
        foreach (var group in groups)
        {
            WriteInt32(hasher, group.Id);
            WriteString(hasher, group.Name);
            WriteInt32(hasher, group.Order);
        }

        WriteInt32(hasher, channels.Count);
        foreach (var channel in channels)
        {
            WriteInt32(hasher, channel.Id);
            WriteString(hasher, channel.Uuid);
            WriteNullableDouble(hasher, channel.Number);
            WriteString(hasher, channel.Name);
            WriteString(hasher, channel.TvgId);
            WriteInt32(hasher, channel.GroupId);
            WriteNullableInt32(hasher, channel.LogoId);
        }

        Span<byte> digest = stackalloc byte[SHA1.HashSizeInBytes];
        hasher.GetHashAndReset(digest);
        return $"fixture-{Convert.ToHexStringLower(digest)}";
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

        var bytes = Encoding.UTF8.GetBytes(value);
        WriteInt32(hasher, bytes.Length);
        if (bytes.Length > 0)
        {
            hasher.AppendData(bytes);
        }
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
                _logger?.LogWarning(
                    ex,
                    "SnapshotChanged subscriber threw while handling fixture refresh for backend {BackendId}",
                    snapshot.BackendId);
            }
        }
    }
}

/// <summary>
/// Adapts the captured Dispatcharr channel page and EPG grid to <see cref="IGameGuideSource"/>,
/// so the game index builds in fixture mode exactly as it does against the shared caches.
/// </summary>
public sealed class FixtureGameGuideSource : IGameGuideSource
{
    private readonly SportsFixtureMode _mode;
    private readonly IBackendRegistry _backends;
    private readonly ILogger<FixtureGameGuideSource>? _logger;
    private readonly object _gate = new();
    private IReadOnlyList<FixtureChannel>? _channels;
    private IReadOnlyDictionary<string, List<FixtureProgramme>>? _programmesByTvgId;

    /// <summary>
    /// Initializes a new instance of the <see cref="FixtureGameGuideSource"/> class.
    /// </summary>
    /// <param name="mode">The resolved fixture mode.</param>
    /// <param name="backends">The configured backends the channels are published for.</param>
    /// <param name="logger">Optional logger.</param>
    public FixtureGameGuideSource(
        SportsFixtureMode mode,
        IBackendRegistry backends,
        ILogger<FixtureGameGuideSource>? logger = null)
    {
        ArgumentNullException.ThrowIfNull(mode);
        ArgumentNullException.ThrowIfNull(backends);

        _mode = mode;
        _backends = backends;
        _logger = logger;
    }

    /// <inheritdoc />
    public IReadOnlyList<GameGuideChannel> GetChannels()
    {
        var fixtures = GetFixtureChannels();
        if (fixtures.Count == 0)
        {
            return Array.Empty<GameGuideChannel>();
        }

        var channels = new List<GameGuideChannel>(fixtures.Count * Math.Max(_backends.GetAll().Count, 1));
        foreach (var backend in _backends.GetAll())
        {
            for (var index = 0; index < fixtures.Count; index++)
            {
                var channel = fixtures[index];
                channels.Add(new GameGuideChannel(
                    SportsChannelId.Encode(backend.Id, channel.Id),
                    channel.Number?.ToString("0.###", CultureInfo.InvariantCulture) ?? string.Empty,
                    channel.Name,
                    null,
                    channel.TvgId,
                    null,
                    index));
            }
        }

        return channels;
    }

    /// <inheritdoc />
    public IReadOnlyList<GameGuideProgramme> GetProgrammes(DateTimeOffset fromUtc, DateTimeOffset toUtc)
    {
        if (toUtc <= fromUtc)
        {
            return Array.Empty<GameGuideProgramme>();
        }

        var fixtures = GetFixtureChannels();
        var byTvgId = GetProgrammesByTvgId();
        var programmes = new List<GameGuideProgramme>();
        foreach (var backend in _backends.GetAll())
        {
            foreach (var channel in fixtures)
            {
                if (string.IsNullOrEmpty(channel.TvgId)
                    || !byTvgId.TryGetValue(channel.TvgId, out var rows))
                {
                    continue;
                }

                var channelId = SportsChannelId.Encode(backend.Id, channel.Id);
                foreach (var row in rows)
                {
                    if (row.StartUtc >= toUtc || row.EndUtc <= fromUtc)
                    {
                        continue;
                    }

                    programmes.Add(new GameGuideProgramme(
                        channelId,
                        row.Title,
                        row.SubTitle,
                        row.Description,
                        row.StartUtc,
                        row.EndUtc,
                        Categories: null,
                        IsLive: row.IsLive));
                }
            }
        }

        return programmes;
    }

    private IReadOnlyList<FixtureChannel> GetFixtureChannels()
    {
        lock (_gate)
        {
            if (_channels is null)
            {
                _channels = SportsFixtureFiles.ReadChannels(_mode.Directory!);
                if (_channels.Count == 0)
                {
                    _logger?.LogWarning(
                        "Sports fixture mode found no channels in {Directory}; the game index stays empty",
                        _mode.Directory);
                }
            }

            return _channels;
        }
    }

    private IReadOnlyDictionary<string, List<FixtureProgramme>> GetProgrammesByTvgId()
    {
        lock (_gate)
        {
            if (_programmesByTvgId is not null)
            {
                return _programmesByTvgId;
            }

            var index = new Dictionary<string, List<FixtureProgramme>>(StringComparer.OrdinalIgnoreCase);
            foreach (var programme in SportsFixtureFiles.ReadProgrammes(_mode.Directory!))
            {
                if (string.IsNullOrWhiteSpace(programme.TvgId))
                {
                    continue;
                }

                if (!index.TryGetValue(programme.TvgId, out var list))
                {
                    list = new List<FixtureProgramme>(8);
                    index[programme.TvgId] = list;
                }

                list.Add(programme);
            }

            _programmesByTvgId = index;
            return index;
        }
    }
}
