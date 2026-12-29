// SPDX-License-Identifier: AGPL-3.0-or-later
using System.Buffers.Binary;
using System.Collections.Frozen;
using System.Collections.Immutable;
using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using Grainwave.LiveGateway.Storage;

namespace Grainwave.LiveGateway.Providers;

public static class ProviderCopyStates
{
    public const string Active = "active";
    public const string Retired = "retired";
}

/// <summary>
/// Single definition of <c>provider_copies.stream_key</c>: ordered stream ids joined with commas.
/// </summary>
public static class ProviderStreamKey
{
    private const string ReplacedPrefix = "replaced:";

    /// <summary>
    /// A key for a retired copy whose real key belongs to another row or cannot be formatted.
    /// It is unique per copy channel and never equals a key made from stream ids, so the old
    /// channel stays tracked until it is deleted without blocking a new copy.
    /// </summary>
    public static string ForReplacedCopy(int copyChannelId) =>
        ReplacedPrefix + copyChannelId.ToString(CultureInfo.InvariantCulture);

    public static bool IsReplacedCopy(string streamKey)
    {
        ArgumentNullException.ThrowIfNull(streamKey);
        return streamKey.StartsWith(ReplacedPrefix, StringComparison.Ordinal);
    }

    public static string Format(ReadOnlySpan<int> streamIds)
    {
        if (streamIds.IsEmpty)
        {
            throw new ArgumentException("A stream key requires at least one stream id.", nameof(streamIds));
        }

        if (streamIds.Length == 1)
        {
            return streamIds[0].ToString(CultureInfo.InvariantCulture);
        }

        var builder = new StringBuilder(streamIds.Length * 6);
        for (var i = 0; i < streamIds.Length; i++)
        {
            if (i > 0)
            {
                builder.Append(',');
            }

            builder.Append(streamIds[i].ToString(CultureInfo.InvariantCulture));
        }

        return builder.ToString();
    }

    public static string Format(IReadOnlyList<int> streamIds)
    {
        ArgumentNullException.ThrowIfNull(streamIds);
        if (streamIds.Count == 0)
        {
            throw new ArgumentException("A stream key requires at least one stream id.", nameof(streamIds));
        }

        if (streamIds.Count == 1)
        {
            return streamIds[0].ToString(CultureInfo.InvariantCulture);
        }

        var builder = new StringBuilder(streamIds.Count * 6);
        for (var i = 0; i < streamIds.Count; i++)
        {
            if (i > 0)
            {
                builder.Append(',');
            }

            builder.Append(streamIds[i].ToString(CultureInfo.InvariantCulture));
        }

        return builder.ToString();
    }
}

public readonly record struct ChannelStreamRef(
    int StreamId,
    int? M3uAccountId);

public sealed record ChannelStreamsEntry(
    int ChannelId,
    double? ChannelNumber,
    ImmutableArray<ChannelStreamRef> Streams);

public sealed class ChannelStreamIndexSnapshot
{
    internal ChannelStreamIndexSnapshot(
        string backendId,
        long version,
        DateTimeOffset refreshedAtUtc,
        bool stale,
        FrozenDictionary<int, ChannelStreamsEntry> channels,
        string fingerprint)
    {
        BackendId = backendId;
        Version = version;
        RefreshedAtUtc = refreshedAtUtc;
        Stale = stale;
        Channels = channels;
        Fingerprint = fingerprint;
    }

    public string BackendId { get; }

    public long Version { get; }

    public DateTimeOffset RefreshedAtUtc { get; }

    public bool Stale { get; }

    public FrozenDictionary<int, ChannelStreamsEntry> Channels { get; }

    internal string Fingerprint { get; }

    internal ChannelStreamIndexSnapshot WithStale(bool stale) =>
        Stale == stale
            ? this
            : new ChannelStreamIndexSnapshot(BackendId, Version, RefreshedAtUtc, stale, Channels, Fingerprint);

    public static ChannelStreamIndexSnapshot Create(
        string backendId,
        long version,
        DateTimeOffset refreshedAtUtc,
        IReadOnlyDictionary<int, ChannelStreamsEntry> channels,
        bool stale = false)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(backendId);
        ArgumentNullException.ThrowIfNull(channels);

        var frozen = channels is FrozenDictionary<int, ChannelStreamsEntry> alreadyFrozen
            ? alreadyFrozen
            : channels.ToFrozenDictionary();
        var fingerprint = ComputeFingerprint(backendId, frozen);
        return new ChannelStreamIndexSnapshot(backendId, version, refreshedAtUtc, stale, frozen, fingerprint);
    }

    internal static string ComputeFingerprint(
        string backendId,
        IReadOnlyDictionary<int, ChannelStreamsEntry> channels)
    {
        var ordered = new ChannelStreamsEntry[channels.Count];
        var index = 0;
        foreach (var entry in channels.Values)
        {
            ordered[index++] = entry;
        }

        Array.Sort(ordered, static (left, right) => left.ChannelId.CompareTo(right.ChannelId));

        using var hasher = IncrementalHash.CreateHash(HashAlgorithmName.SHA1);
        WriteString(hasher, backendId);
        WriteInt32(hasher, ordered.Length);

        foreach (var entry in ordered)
        {
            WriteInt32(hasher, entry.ChannelId);
            WriteNullableDouble(hasher, entry.ChannelNumber);
            WriteInt32(hasher, entry.Streams.Length);
            foreach (var stream in entry.Streams)
            {
                WriteInt32(hasher, stream.StreamId);
                WriteNullableInt32(hasher, stream.M3uAccountId);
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

    private static void WriteString(IncrementalHash hasher, string value)
    {
        var byteCount = Encoding.UTF8.GetByteCount(value);
        WriteInt32(hasher, byteCount);
        if (byteCount == 0)
        {
            return;
        }

        if (byteCount <= 256)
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
}

public sealed record ChannelStreamIndexRefreshResult(
    bool Succeeded,
    ChannelStreamIndexSnapshot? Snapshot,
    string? ErrorMessage);

public sealed record ChannelStreamIndexChangedEventArgs(
    string BackendId,
    long Version,
    DateTimeOffset RefreshedAtUtc);

public sealed record ChannelStreamIndexRefreshCompletedEventArgs(
    string BackendId,
    bool Succeeded,
    long? Version,
    DateTimeOffset AttemptedAtUtc);

public enum ProviderResolutionStatus
{
    Allowed,
    Denied,
    TemporarilyUnavailable,
}

public sealed record ProviderChannelResolution(
    ProviderResolutionStatus Status,
    int? UpstreamChannelId,
    bool UsesCopy,
    string? StreamKey)
{
    /// <summary>
    /// Set on a <see cref="ProviderResolutionStatus.Denied"/> answer when the channel has allowed
    /// streams but the copy holding them does not exist yet.
    /// </summary>
    public bool CopyMissing { get; init; }

    public bool IsAllowed => Status == ProviderResolutionStatus.Allowed;

    public bool IsTemporarilyUnavailable => Status == ProviderResolutionStatus.TemporarilyUnavailable;

    public static ProviderChannelResolution Source(int sourceChannelId) =>
        new(ProviderResolutionStatus.Allowed, sourceChannelId, UsesCopy: false, StreamKey: null);

    public static ProviderChannelResolution Copy(int copyChannelId, string streamKey) =>
        new(ProviderResolutionStatus.Allowed, copyChannelId, UsesCopy: true, StreamKey: streamKey);

    public static ProviderChannelResolution Denied { get; } =
        new(ProviderResolutionStatus.Denied, UpstreamChannelId: null, UsesCopy: false, StreamKey: null);

    public static ProviderChannelResolution DeniedUntilCopied { get; } = Denied with { CopyMissing = true };

    public static ProviderChannelResolution TemporarilyUnavailable { get; } =
        new(ProviderResolutionStatus.TemporarilyUnavailable, UpstreamChannelId: null, UsesCopy: false, StreamKey: null);
}

public sealed record WantedProviderCopy(
    int SourceChannelId,
    string StreamKey,
    ImmutableArray<int> OrderedStreamIds);

public sealed record AllowedSourceChannels(
    IReadOnlySet<int> SourceChannelIds,
    long SnapshotVersion,
    string CopiesVersion,
    bool IndexAvailable)
{
    public static AllowedSourceChannels Denied { get; } =
        new(FrozenSet<int>.Empty, SnapshotVersion: 0, CopiesVersion: string.Empty, IndexAvailable: true);

    public static AllowedSourceChannels Unavailable { get; } =
        new(FrozenSet<int>.Empty, SnapshotVersion: 0, CopiesVersion: string.Empty, IndexAvailable: false);
}

/// <summary>
/// Immutable active-copy lookup keyed by <c>(source_channel_id, stream_key)</c> with a
/// deterministic version fingerprint for read-endpoint caching.
/// </summary>
public sealed class ProviderCopyIndex
{
    public const string EmptyVersion = "empty";

    public static ProviderCopyIndex Empty { get; } =
        new(FrozenDictionary<(int SourceChannelId, string StreamKey), int>.Empty, EmptyVersion);

    private readonly FrozenDictionary<(int SourceChannelId, string StreamKey), int> _copies;

    private ProviderCopyIndex(
        FrozenDictionary<(int SourceChannelId, string StreamKey), int> copies,
        string version)
    {
        _copies = copies;
        Version = version;
    }

    public string Version { get; }

    public int Count => _copies.Count;

    public bool TryGetCopyChannelId(int sourceChannelId, string streamKey, out int copyChannelId) =>
        _copies.TryGetValue((sourceChannelId, streamKey), out copyChannelId);

    public static ProviderCopyIndex Create(
        IReadOnlyList<ProviderCopyRecord>? records,
        string? precomputedVersion = null)
    {
        if (records is null || records.Count == 0)
        {
            return Empty;
        }

        var map = new Dictionary<(int SourceChannelId, string StreamKey), int>(records.Count);
        foreach (var record in records)
        {
            if (IsUsableActiveCopy(record))
            {
                map[(record.SourceChannelId, record.StreamKey)] = record.CopyChannelId;
            }
        }

        if (map.Count == 0)
        {
            return Empty;
        }

        var version = precomputedVersion ?? ComputeVersion(records);
        return new ProviderCopyIndex(map.ToFrozenDictionary(), version);
    }

    public static string ComputeVersion(IReadOnlyList<ProviderCopyRecord>? records)
    {
        if (records is null || records.Count == 0)
        {
            return EmptyVersion;
        }

        var activeCount = 0;
        var sorted = true;
        ProviderCopyRecord? previous = null;

        for (var i = 0; i < records.Count; i++)
        {
            var record = records[i];
            if (!IsUsableActiveCopy(record))
            {
                continue;
            }

            activeCount++;
            if (previous is not null && CompareCopyOrder(previous, record) > 0)
            {
                sorted = false;
            }

            previous = record;
        }

        if (activeCount == 0)
        {
            return EmptyVersion;
        }

        using var hasher = IncrementalHash.CreateHash(HashAlgorithmName.SHA1);
        WriteInt32(hasher, activeCount);

        if (sorted)
        {
            for (var i = 0; i < records.Count; i++)
            {
                var record = records[i];
                if (IsUsableActiveCopy(record))
                {
                    HashRecord(hasher, record);
                }
            }
        }
        else
        {
            var ordered = new List<ProviderCopyRecord>(activeCount);
            for (var i = 0; i < records.Count; i++)
            {
                var record = records[i];
                if (IsUsableActiveCopy(record))
                {
                    ordered.Add(record);
                }
            }

            ordered.Sort(CompareCopyOrder);
            for (var i = 0; i < ordered.Count; i++)
            {
                HashRecord(hasher, ordered[i]);
            }
        }

        Span<byte> digest = stackalloc byte[SHA1.HashSizeInBytes];
        hasher.GetHashAndReset(digest);
        return Convert.ToHexStringLower(digest);
    }

    internal static bool TryFindActiveCopy(
        IReadOnlyList<ProviderCopyRecord>? records,
        int sourceChannelId,
        string streamKey,
        out int copyChannelId)
    {
        if (records is not null)
        {
            for (var i = 0; i < records.Count; i++)
            {
                var record = records[i];
                if (IsUsableActiveCopy(record)
                    && record.SourceChannelId == sourceChannelId
                    && string.Equals(record.StreamKey, streamKey, StringComparison.Ordinal))
                {
                    copyChannelId = record.CopyChannelId;
                    return true;
                }
            }
        }

        copyChannelId = 0;
        return false;
    }

    private static bool IsUsableActiveCopy(ProviderCopyRecord record) =>
        record is not null
        && record.SourceChannelId > 0
        && record.CopyChannelId > 0
        && !string.IsNullOrEmpty(record.StreamKey)
        && string.Equals(record.State, ProviderCopyStates.Active, StringComparison.Ordinal);

    private static int CompareCopyOrder(ProviderCopyRecord left, ProviderCopyRecord right)
    {
        var sourceCompare = left.SourceChannelId.CompareTo(right.SourceChannelId);
        if (sourceCompare != 0)
        {
            return sourceCompare;
        }

        var keyCompare = StringComparer.Ordinal.Compare(left.StreamKey, right.StreamKey);
        return keyCompare != 0 ? keyCompare : left.CopyChannelId.CompareTo(right.CopyChannelId);
    }

    private static void HashRecord(IncrementalHash hasher, ProviderCopyRecord record)
    {
        WriteInt32(hasher, record.SourceChannelId);
        WriteInt32(hasher, record.CopyChannelId);
        var byteCount = Encoding.UTF8.GetByteCount(record.StreamKey);
        WriteInt32(hasher, byteCount);
        if (byteCount <= 256)
        {
            Span<byte> buf = stackalloc byte[byteCount];
            Encoding.UTF8.GetBytes(record.StreamKey, buf);
            hasher.AppendData(buf);
        }
        else
        {
            hasher.AppendData(Encoding.UTF8.GetBytes(record.StreamKey));
        }
    }

    private static void WriteInt32(IncrementalHash hasher, int value)
    {
        Span<byte> buf = stackalloc byte[sizeof(int)];
        BinaryPrimitives.WriteInt32LittleEndian(buf, value);
        hasher.AppendData(buf);
    }
}
