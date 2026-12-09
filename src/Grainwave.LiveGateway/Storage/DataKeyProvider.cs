// SPDX-License-Identifier: AGPL-3.0-or-later
using System.Security.Cryptography;
using Grainwave.LiveGateway.Configuration;
using Microsoft.Extensions.Options;

namespace Grainwave.LiveGateway.Storage;

/// <summary>
/// Loads the 32-byte AES-256-GCM key from <c>GRAINWAVE_DATA_KEY_FILE</c> (defaulting to
/// <c>$GRAINWAVE_DATA_DIR/data.key</c>), creating it with mode 0600 on first run when absent.
/// </summary>
public sealed class DataKeyProvider(IOptions<GatewayOptions> options)
{
    public const int KeySizeBytes = 32;

    public string KeyFilePath { get; } = ResolvePath(options.Value);

    public byte[] LoadOrCreateKey() => LoadOrCreateKey(KeyFilePath);

    public static byte[] LoadOrCreateKey(string keyFilePath)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(keyFilePath);

        var fullPath = Path.GetFullPath(keyFilePath);
        if (File.Exists(fullPath))
        {
            return ReadValidatedKey(fullPath);
        }

        var directory = Path.GetDirectoryName(fullPath);
        if (!string.IsNullOrEmpty(directory))
        {
            Directory.CreateDirectory(directory);
        }

        var key = RandomNumberGenerator.GetBytes(KeySizeBytes);
        var tempPath = Path.Combine(
            directory ?? ".",
            $".{Path.GetFileName(fullPath)}.{Guid.NewGuid():N}.tmp");

        try
        {
            WriteNewKeyFile(tempPath, key);

            try
            {
                File.Move(tempPath, fullPath, overwrite: false);
                return key;
            }
            catch (IOException) when (File.Exists(fullPath))
            {
                CryptographicOperations.ZeroMemory(key);
                return ReadValidatedKey(fullPath);
            }
        }
        finally
        {
            if (File.Exists(tempPath))
            {
                try
                {
                    File.Delete(tempPath);
                }
                catch (IOException)
                {
                    // Best-effort temp cleanup.
                }
            }
        }
    }

    private static byte[] ReadValidatedKey(string fullPath)
    {
        var bytes = File.ReadAllBytes(fullPath);
        if (bytes.Length != KeySizeBytes)
        {
            CryptographicOperations.ZeroMemory(bytes);
            throw new CryptographicException(
                $"Data encryption key must be {KeySizeBytes} bytes, found {bytes.Length}.");
        }

        return bytes;
    }

    private static void WriteNewKeyFile(string path, byte[] key)
    {
        var streamOptions = new FileStreamOptions
        {
            Mode = FileMode.CreateNew,
            Access = FileAccess.Write,
            Share = FileShare.None,
        };

        if (!OperatingSystem.IsWindows())
        {
            streamOptions.UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite;
        }

        using var stream = new FileStream(path, streamOptions);
        stream.Write(key);
        stream.Flush(flushToDisk: true);
    }

    private static string ResolvePath(GatewayOptions options) =>
        string.IsNullOrWhiteSpace(options.DataKeyFile)
            ? Path.Combine(options.DataDir, "data.key")
            : options.DataKeyFile;
}
