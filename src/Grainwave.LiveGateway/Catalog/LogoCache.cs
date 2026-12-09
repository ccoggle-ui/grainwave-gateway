// SPDX-License-Identifier: AGPL-3.0-or-later
using System.Buffers.Binary;
using System.Collections.Concurrent;
using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using Grainwave.LiveGateway.Configuration;
using Grainwave.LiveGateway.Provisioning;
using Microsoft.Extensions.Options;

namespace Grainwave.LiveGateway.Catalog;

/// <summary>
/// Bounded 200 MB LRU disk cache and singleflight proxy for Dispatcharr channel logos
/// under <c>$DATA/logos</c>. Backends are isolated by a collision-safe directory key and
/// concurrent requests for the same cold logo coalesce to a single upstream fetch.
/// </summary>
public sealed class LogoCache : ILogoCache, IDisposable
{
    private static readonly byte[] FileMagic = "GWL1"u8.ToArray();
    private const int HeaderPrefixBytes = 4 + sizeof(ushort);
    private const int MaxContentTypeBytes = 256;

    private readonly IDispatcharrClient _client;
    private readonly TimeProvider _clock;
    private readonly ILogger<LogoCache> _logger;
    private readonly string _logosRoot;
    private readonly long _maxBytes;

    private readonly Lock _lruLock = new();
    private readonly LinkedList<CacheEntry> _lru = new();
    private readonly Dictionary<string, LinkedListNode<CacheEntry>> _entries = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, Lazy<Task<LogoFetchResult>>> _inFlight = new(StringComparer.Ordinal);
    private readonly CancellationTokenSource _shutdownCts = new();

    private long _totalBytes;
    private bool _initialized;
    private int _disposed;

    public LogoCache(
        IDispatcharrClient client,
        IOptions<GatewayOptions> gatewayOptions,
        IOptions<ChannelCatalogOptions> catalogOptions,
        TimeProvider clock,
        ILogger<LogoCache> logger)
    {
        _client = client ?? throw new ArgumentNullException(nameof(client));
        ArgumentNullException.ThrowIfNull(gatewayOptions);
        ArgumentNullException.ThrowIfNull(catalogOptions);
        _clock = clock ?? throw new ArgumentNullException(nameof(clock));
        _logger = logger ?? throw new ArgumentNullException(nameof(logger));

        _logosRoot = Path.GetFullPath(Path.Combine(gatewayOptions.Value.DataDir, "logos"));
        _maxBytes = Math.Max(0L, catalogOptions.Value.LogoCacheMaxBytes);
    }

    public long TotalCachedBytes
    {
        get
        {
            EnsureInitialized();
            lock (_lruLock)
            {
                return _totalBytes;
            }
        }
    }

    public int CachedCount
    {
        get
        {
            EnsureInitialized();
            lock (_lruLock)
            {
                return _entries.Count;
            }
        }
    }

    public async Task<LogoFetchResult> GetLogoAsync(
        DispatcharrBackendConfig backend,
        int logoId,
        CancellationToken cancellationToken = default)
    {
        ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
        ArgumentNullException.ThrowIfNull(backend);
        if (logoId <= 0)
        {
            return LogoFetchResult.NotFound();
        }

        EnsureInitialized();

        var filePath = GetCacheFilePath(backend.Id, logoId);
        if (await TryReadFromCacheAsync(filePath, cancellationToken) is { } cached)
        {
            return cached;
        }

        var created = default(Lazy<Task<LogoFetchResult>>)!;
        created = new Lazy<Task<LogoFetchResult>>(
            () => RunSingleflightAsync(backend, logoId, filePath, created),
            LazyThreadSafetyMode.ExecutionAndPublication);
        var singleflight = _inFlight.GetOrAdd(filePath, created);

        return await singleflight.Value.WaitAsync(cancellationToken);
    }

    private async Task<LogoFetchResult> RunSingleflightAsync(
        DispatcharrBackendConfig backend,
        int logoId,
        string filePath,
        Lazy<Task<LogoFetchResult>> entry)
    {
        try
        {
            return await FetchAndCacheAsync(backend, logoId, filePath);
        }
        finally
        {
            _inFlight.TryRemove(new KeyValuePair<string, Lazy<Task<LogoFetchResult>>>(filePath, entry));
        }
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
        {
            return;
        }

        _shutdownCts.Cancel();
        _shutdownCts.Dispose();
    }

    private void EnsureInitialized()
    {
        if (Volatile.Read(ref _initialized))
        {
            return;
        }

        List<string>? toDelete = null;
        lock (_lruLock)
        {
            if (_initialized)
            {
                return;
            }

            Directory.CreateDirectory(_logosRoot);
            var existing = new List<(string FullPath, long Size, DateTime LastWriteUtc)>();

            foreach (var path in Directory.EnumerateFiles(_logosRoot, "*.logo", SearchOption.AllDirectories))
            {
                try
                {
                    var info = new FileInfo(path);
                    if (!info.Exists)
                    {
                        continue;
                    }

                    existing.Add((Path.GetFullPath(info.FullName), info.Length, info.LastWriteTimeUtc));
                }
                catch (IOException)
                {
                    // Skip unreadable transient files.
                }
                catch (UnauthorizedAccessException)
                {
                    // Skip inaccessible files.
                }
            }

            existing.Sort(static (left, right) => left.LastWriteUtc.CompareTo(right.LastWriteUtc));

            foreach (var item in existing)
            {
                var entry = new CacheEntry(item.FullPath, item.Size);
                var node = _lru.AddLast(entry);
                _entries[item.FullPath] = node;
                _totalBytes += item.Size;
            }

            toDelete = EvictOverflowLocked(protectedPath: null);
            Volatile.Write(ref _initialized, true);
        }

        DeleteFilesBestEffort(toDelete);
    }

    private async Task<LogoFetchResult?> TryReadFromCacheAsync(
        string filePath,
        CancellationToken cancellationToken)
    {
        bool existsInIndex;
        lock (_lruLock)
        {
            existsInIndex = _entries.ContainsKey(filePath);
        }

        if (!existsInIndex)
        {
            return null;
        }

        byte[] raw;
        try
        {
            await using var stream = new FileStream(
                filePath,
                FileMode.Open,
                FileAccess.Read,
                FileShare.Read | FileShare.Delete,
                bufferSize: 16384,
                useAsync: true);
            raw = new byte[stream.Length];
            await stream.ReadExactlyAsync(raw, cancellationToken);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException or EndOfStreamException or IOException)
        {
            RemoveFromIndex(filePath);
            return null;
        }

        if (!TryDecodeRecord(raw, out var contentType, out var content))
        {
            RemoveFromIndex(filePath);
            TryDeleteFile(filePath);
            return null;
        }

        TouchEntry(filePath);
        return LogoFetchResult.Found(content, contentType);
    }

    private async Task<LogoFetchResult> FetchAndCacheAsync(
        DispatcharrBackendConfig backend,
        int logoId,
        string filePath)
    {
        var shutdownToken = _shutdownCts.Token;

        if (await TryReadFromCacheAsync(filePath, shutdownToken) is { } alreadyCached)
        {
            return alreadyCached;
        }

        DispatcharrLogoResult? fetched;
        try
        {
            fetched = await _client.GetLogoAsync(backend, logoId, shutdownToken);
        }
        catch (Exception ex) when (ex is DispatcharrClientException or HttpRequestException or IOException)
        {
            _logger.LogWarning(
                "Logo fetch failed for backend {BackendId} logo {LogoId}: {ErrorType}",
                backend.Id,
                logoId,
                ex.GetType().Name);
            return LogoFetchResult.Unavailable();
        }
        catch (OperationCanceledException) when (shutdownToken.IsCancellationRequested)
        {
            return LogoFetchResult.Unavailable();
        }

        if (fetched is null || fetched.Content.Length == 0)
        {
            return LogoFetchResult.NotFound();
        }

        var contentType = NormalizeContentType(fetched.ContentType);
        var encoded = EncodeRecord(contentType, fetched.Content);

        if (_maxBytes > 0 && encoded.Length <= _maxBytes)
        {
            await StoreOnDiskAsync(filePath, encoded, shutdownToken);
        }

        return LogoFetchResult.Found(fetched.Content, contentType);
    }

    private async Task StoreOnDiskAsync(
        string filePath,
        byte[] encoded,
        CancellationToken cancellationToken)
    {
        var directory = Path.GetDirectoryName(filePath)!;
        Directory.CreateDirectory(directory);

        var tempPath = Path.Combine(directory, $"{Guid.NewGuid():N}.tmp");
        try
        {
            await File.WriteAllBytesAsync(tempPath, encoded, cancellationToken);
            File.Move(tempPath, filePath, overwrite: true);

            var nowUtc = _clock.GetUtcNow().UtcDateTime;
            TrySetLastWriteTime(filePath, nowUtc);
        }
        catch (OperationCanceledException)
        {
            TryDeleteFile(tempPath);
            throw;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            TryDeleteFile(tempPath);
            _logger.LogWarning(
                ex,
                "Failed to persist cached logo at {Path}",
                filePath);
            return;
        }

        List<string>? toDelete;
        lock (_lruLock)
        {
            if (_entries.TryGetValue(filePath, out var existingNode))
            {
                _totalBytes -= existingNode.Value.SizeBytes;
                existingNode.Value.SizeBytes = encoded.LongLength;
                _totalBytes += encoded.LongLength;
                _lru.Remove(existingNode);
                _lru.AddLast(existingNode);
            }
            else
            {
                var node = _lru.AddLast(new CacheEntry(filePath, encoded.LongLength));
                _entries[filePath] = node;
                _totalBytes += encoded.LongLength;
            }

            toDelete = EvictOverflowLocked(protectedPath: filePath);
        }

        DeleteFilesBestEffort(toDelete);
    }

    private void TouchEntry(string filePath)
    {
        lock (_lruLock)
        {
            if (_entries.TryGetValue(filePath, out var node))
            {
                _lru.Remove(node);
                _lru.AddLast(node);
            }
        }

        TrySetLastWriteTime(filePath, _clock.GetUtcNow().UtcDateTime);
    }

    private void RemoveFromIndex(string filePath)
    {
        lock (_lruLock)
        {
            if (_entries.Remove(filePath, out var node))
            {
                _totalBytes = Math.Max(0L, _totalBytes - node.Value.SizeBytes);
                _lru.Remove(node);
            }
        }
    }

    private List<string>? EvictOverflowLocked(string? protectedPath)
    {
        if (_totalBytes <= _maxBytes)
        {
            return null;
        }

        List<string>? toDelete = null;
        var current = _lru.First;
        while (_totalBytes > _maxBytes && current is not null)
        {
            var next = current.Next;
            if (protectedPath is not null
                && string.Equals(current.Value.FilePath, protectedPath, StringComparison.Ordinal))
            {
                current = next;
                continue;
            }

            _lru.Remove(current);
            _entries.Remove(current.Value.FilePath);
            _totalBytes = Math.Max(0L, _totalBytes - current.Value.SizeBytes);
            (toDelete ??= []).Add(current.Value.FilePath);
            current = next;
        }

        return toDelete;
    }

    private string GetCacheFilePath(string backendId, int logoId)
    {
        var backendFolder = GetBackendDirectoryName(backendId);
        var fullPath = Path.GetFullPath(Path.Combine(
            _logosRoot,
            backendFolder,
            $"{logoId.ToString(CultureInfo.InvariantCulture)}.logo"));

        if (!fullPath.StartsWith(_logosRoot + Path.DirectorySeparatorChar, StringComparison.Ordinal))
        {
            throw new InvalidOperationException("Resolved logo cache path escapes the cache root.");
        }

        return fullPath;
    }

    private static string GetBackendDirectoryName(string backendId)
    {
        Span<char> slug = stackalloc char[Math.Min(backendId.Length, 32)];
        var slugLen = 0;
        foreach (var ch in backendId)
        {
            if (slugLen >= slug.Length)
            {
                break;
            }

            slug[slugLen++] = (ch is >= 'a' and <= 'z' or >= 'A' and <= 'Z' or >= '0' and <= '9' or '-' or '_')
                ? char.ToLowerInvariant(ch)
                : '_';
        }

        var hashBytes = SHA256.HashData(Encoding.UTF8.GetBytes(backendId));
        var shortHash = Convert.ToHexStringLower(hashBytes.AsSpan(0, 6));
        return slugLen > 0
            ? $"{slug[..slugLen]}-{shortHash}"
            : $"backend-{shortHash}";
    }

    private static string NormalizeContentType(string? contentType)
    {
        if (string.IsNullOrWhiteSpace(contentType))
        {
            return "application/octet-stream";
        }

        var trimmed = contentType.Trim();
        return Encoding.UTF8.GetByteCount(trimmed) <= MaxContentTypeBytes
            ? trimmed
            : "application/octet-stream";
    }

    private static byte[] EncodeRecord(string contentType, byte[] content)
    {
        var typeBytes = Encoding.UTF8.GetBytes(contentType);
        var buffer = new byte[HeaderPrefixBytes + typeBytes.Length + content.Length];
        FileMagic.CopyTo(buffer, 0);
        BinaryPrimitives.WriteUInt16LittleEndian(buffer.AsSpan(4, sizeof(ushort)), (ushort)typeBytes.Length);
        typeBytes.CopyTo(buffer, HeaderPrefixBytes);
        content.CopyTo(buffer, HeaderPrefixBytes + typeBytes.Length);
        return buffer;
    }

    private static bool TryDecodeRecord(byte[] raw, out string contentType, out byte[] content)
    {
        contentType = string.Empty;
        content = [];

        if (raw.Length < HeaderPrefixBytes || !raw.AsSpan(0, 4).SequenceEqual(FileMagic))
        {
            return false;
        }

        var typeLength = BinaryPrimitives.ReadUInt16LittleEndian(raw.AsSpan(4, sizeof(ushort)));
        if (typeLength == 0 || typeLength > MaxContentTypeBytes || raw.Length < HeaderPrefixBytes + typeLength)
        {
            return false;
        }

        contentType = Encoding.UTF8.GetString(raw, HeaderPrefixBytes, typeLength);
        var payloadOffset = HeaderPrefixBytes + typeLength;
        content = raw[payloadOffset..];
        return content.Length > 0;
    }

    private static void DeleteFilesBestEffort(List<string>? paths)
    {
        if (paths is null)
        {
            return;
        }

        foreach (var path in paths)
        {
            TryDeleteFile(path);
        }
    }

    private static void TryDeleteFile(string path)
    {
        try
        {
            File.Delete(path);
        }
        catch (IOException)
        {
            // Best-effort cleanup.
        }
        catch (UnauthorizedAccessException)
        {
            // Best-effort cleanup.
        }
    }

    private static void TrySetLastWriteTime(string path, DateTime utcNow)
    {
        try
        {
            File.SetLastWriteTimeUtc(path, utcNow);
        }
        catch (IOException)
        {
            // Best-effort LRU timestamp update.
        }
        catch (UnauthorizedAccessException)
        {
            // Best-effort LRU timestamp update.
        }
    }

    private sealed class CacheEntry(string filePath, long sizeBytes)
    {
        public string FilePath { get; } = filePath;

        public long SizeBytes { get; set; } = sizeBytes;
    }
}
