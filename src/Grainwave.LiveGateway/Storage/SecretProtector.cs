// SPDX-License-Identifier: AGPL-3.0-or-later
using System.Security.Cryptography;
using System.Text;

namespace Grainwave.LiveGateway.Storage;

/// <summary>
/// Encrypts and authenticates stored secrets with AES-256-GCM.
/// Payload layout: <c>[version=1 (1B)][nonce (12B)][tag (16B)][ciphertext]</c>.
/// </summary>
public sealed class SecretProtector : IDisposable
{
    public const int KeySizeBytes = DataKeyProvider.KeySizeBytes;
    private const byte FormatVersion = 1;
    private const int NonceSizeBytes = 12;
    private const int TagSizeBytes = 16;
    private const int HeaderSizeBytes = 1 + NonceSizeBytes + TagSizeBytes;

    private static readonly UTF8Encoding StrictUtf8 = new(
        encoderShouldEmitUTF8Identifier: false,
        throwOnInvalidBytes: true);

    private readonly byte[] _key;
    private bool _disposed;

    [ActivatorUtilitiesConstructor]
    public SecretProtector(DataKeyProvider keyProvider)
        : this(keyProvider.LoadOrCreateKey(), takeOwnership: true)
    {
    }

    internal SecretProtector(ReadOnlySpan<byte> key)
        : this(key.ToArray(), takeOwnership: true)
    {
    }

    private SecretProtector(byte[] key, bool takeOwnership)
    {
        if (key.Length != KeySizeBytes)
        {
            if (takeOwnership)
            {
                CryptographicOperations.ZeroMemory(key);
            }

            throw new CryptographicException(
                $"AES-256-GCM key must be {KeySizeBytes} bytes, found {key.Length}.");
        }

        _key = key;
    }

    public byte[] Protect(string plaintext, string? associatedData = null)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        ArgumentNullException.ThrowIfNull(plaintext);

        var plaintextByteCount = StrictUtf8.GetByteCount(plaintext);
        var plaintextBytes = new byte[plaintextByteCount];
        var payload = new byte[HeaderSizeBytes + plaintextByteCount];
        var aadBytes = associatedData is null ? [] : StrictUtf8.GetBytes(associatedData);

        try
        {
            StrictUtf8.GetBytes(plaintext, plaintextBytes);

            payload[0] = FormatVersion;
            var nonce = payload.AsSpan(1, NonceSizeBytes);
            var tag = payload.AsSpan(1 + NonceSizeBytes, TagSizeBytes);
            var ciphertext = payload.AsSpan(HeaderSizeBytes);

            RandomNumberGenerator.Fill(nonce);

            using var aes = new AesGcm(_key, TagSizeBytes);
            aes.Encrypt(nonce, plaintextBytes, ciphertext, tag, aadBytes);

            return payload;
        }
        finally
        {
            CryptographicOperations.ZeroMemory(plaintextBytes);
        }
    }

    public string Unprotect(ReadOnlySpan<byte> payload, string? associatedData = null)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);

        if (payload.Length < HeaderSizeBytes || payload[0] != FormatVersion)
        {
            throw new CryptographicException("Encrypted secret payload is invalid or corrupted.");
        }

        var nonce = payload.Slice(1, NonceSizeBytes);
        var tag = payload.Slice(1 + NonceSizeBytes, TagSizeBytes);
        var ciphertext = payload[HeaderSizeBytes..];
        var plaintextBytes = new byte[ciphertext.Length];
        var aadBytes = associatedData is null ? [] : StrictUtf8.GetBytes(associatedData);

        try
        {
            using var aes = new AesGcm(_key, TagSizeBytes);
            aes.Decrypt(nonce, ciphertext, tag, plaintextBytes, aadBytes);
            return StrictUtf8.GetString(plaintextBytes);
        }
        catch (DecoderFallbackException exception)
        {
            throw new CryptographicException("Decrypted secret payload is not valid UTF-8.", exception);
        }
        finally
        {
            CryptographicOperations.ZeroMemory(plaintextBytes);
        }
    }

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        CryptographicOperations.ZeroMemory(_key);
    }
}
