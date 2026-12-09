// SPDX-License-Identifier: AGPL-3.0-or-later
using System.Security.Cryptography;
using Grainwave.LiveGateway.Configuration;
using Grainwave.LiveGateway.Storage;
using Microsoft.Extensions.Options;

namespace Grainwave.LiveGateway.Streams;

/// <summary>
/// Loads the 32-byte HMAC-SHA256 key that signs stream tokens from
/// <c>GRAINWAVE_SIGNING_KEY_FILE</c> (defaulting to
/// <c>$GRAINWAVE_DATA_DIR/stream-signing.key</c>), creating it with mode 0600 on first
/// run. The signing key is separate from the data-encryption key so rotating one never
/// exposes the other.
/// </summary>
public sealed class StreamSigningKeyProvider(IOptions<GatewayOptions> options)
{
    public const int KeySizeBytes = 32;

    public string KeyFilePath { get; } = ResolvePath(options.Value);

    public byte[] LoadOrCreateKey()
    {
        var fullPath = Path.GetFullPath(KeyFilePath);
        if (!File.Exists(fullPath))
        {
            // DataKeyProvider owns the atomic create-with-0600 dance; the key material and
            // layout are identical, only the lookup path and the error text differ.
            return DataKeyProvider.LoadOrCreateKey(fullPath);
        }

        var bytes = File.ReadAllBytes(fullPath);
        if (bytes.Length != KeySizeBytes)
        {
            CryptographicOperations.ZeroMemory(bytes);
            throw new CryptographicException(
                $"Stream signing key must be {KeySizeBytes} bytes, found {bytes.Length}.");
        }

        return bytes;
    }

    private static string ResolvePath(GatewayOptions options) =>
        string.IsNullOrWhiteSpace(options.SigningKeyFile)
            ? Path.Combine(options.DataDir, "stream-signing.key")
            : options.SigningKeyFile;
}
