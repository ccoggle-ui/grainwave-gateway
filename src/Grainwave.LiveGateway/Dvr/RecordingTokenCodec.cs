// SPDX-License-Identifier: AGPL-3.0-or-later
using System.Buffers.Text;
using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using Grainwave.LiveGateway.Streams;

namespace Grainwave.LiveGateway.Dvr;

/// <summary>
/// The claims carried by a signed recording playback token:
/// <c>v1|rec|uid|backend|recordingId|epoch|exp</c>. Distinct in kind and arity from
/// <see cref="StreamToken"/> (<c>v1|uid|backend|channel|epoch|exp</c>), so a stream token
/// can never validate as a recording token or vice versa.
/// </summary>
public sealed record RecordingToken(
    string SiloUserId,
    string BackendId,
    int DispatcharrRecordingId,
    int RevocationEpoch,
    long ExpiresAtUnixSeconds);

public enum RecordingTokenValidationStatus
{
    Valid,
    Malformed,
    InvalidSignature,
    Expired,
}

public sealed record RecordingTokenValidationResult(
    RecordingTokenValidationStatus Status,
    RecordingToken? Token)
{
    public bool IsValid => Status == RecordingTokenValidationStatus.Valid && Token is not null;

    public static RecordingTokenValidationResult Success(RecordingToken token) =>
        new(RecordingTokenValidationStatus.Valid, token);

    public static RecordingTokenValidationResult Fail(RecordingTokenValidationStatus status) =>
        new(status, null);
}

/// <summary>
/// Issues and validates short-lived HMAC-SHA256 tokens for DVR recording playback routes
/// (<c>/livetv/rec/{token}</c>, <c>/livetv/rec/{token}/index.m3u8</c>,
/// <c>/livetv/rec/{token}/seg/{segment}</c>). Uses the same signing key as
/// <see cref="StreamTokenCodec"/> and authenticates with
/// <see cref="CryptographicOperations.FixedTimeEquals"/> before parsing any field.
/// </summary>
public sealed class RecordingTokenCodec : IDisposable
{
    /// <summary>Short-lived token lifetime matching <see cref="StreamTokenCodec.LifetimeSeconds"/>.</summary>
    public const int LifetimeSeconds = StreamTokenCodec.LifetimeSeconds;

    public const string TokenKind = "rec";

    private const string Version = "v1";
    private const char FieldSeparator = '|';
    private const int FieldCount = 7;
    private const int SignatureSizeBytes = 32;
    private const int MaxTokenChars = 1024;
    private const int MaxUserIdLength = 128;
    private const int MaxBackendIdLength = 64;

    private static readonly UTF8Encoding StrictUtf8 = new(
        encoderShouldEmitUTF8Identifier: false,
        throwOnInvalidBytes: true);

    private readonly byte[] _key;
    private bool _disposed;

    public RecordingTokenCodec(StreamSigningKeyProvider keyProvider)
        : this(keyProvider.LoadOrCreateKey())
    {
    }

    internal RecordingTokenCodec(byte[] key)
    {
        ArgumentNullException.ThrowIfNull(key);
        if (key.Length != StreamTokenCodec.KeySizeBytes)
        {
            throw new ArgumentException(
                $"A signing key must be {StreamTokenCodec.KeySizeBytes} bytes.",
                nameof(key));
        }

        _key = key;
    }

    public string Issue(RecordingToken token)
    {
        ArgumentNullException.ThrowIfNull(token);
        ObjectDisposedException.ThrowIf(_disposed, this);

        ValidateClaims(token);

        var payload = string.Join(
            FieldSeparator,
            Version,
            TokenKind,
            token.SiloUserId,
            token.BackendId,
            token.DispatcharrRecordingId.ToString(CultureInfo.InvariantCulture),
            token.RevocationEpoch.ToString(CultureInfo.InvariantCulture),
            token.ExpiresAtUnixSeconds.ToString(CultureInfo.InvariantCulture));

        var payloadBytes = Encoding.UTF8.GetBytes(payload);
        var signature = HMACSHA256.HashData(_key, payloadBytes);

        return Base64Url.EncodeToString(payloadBytes) + "." + Base64Url.EncodeToString(signature);
    }

    public RecordingTokenValidationResult Validate(string? token, long nowUnixSeconds)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);

        if (string.IsNullOrEmpty(token) || token.Length > MaxTokenChars)
        {
            return RecordingTokenValidationResult.Fail(RecordingTokenValidationStatus.Malformed);
        }

        var separator = token.IndexOf('.', StringComparison.Ordinal);
        if (separator <= 0 || separator == token.Length - 1)
        {
            return RecordingTokenValidationResult.Fail(RecordingTokenValidationStatus.Malformed);
        }

        var payloadPart = token[..separator];
        var signaturePart = token[(separator + 1)..];
        if (payloadPart.Contains('.', StringComparison.Ordinal)
            || signaturePart.Contains('.', StringComparison.Ordinal))
        {
            return RecordingTokenValidationResult.Fail(RecordingTokenValidationStatus.Malformed);
        }

        byte[] payloadBytes;
        byte[] signature;
        try
        {
            payloadBytes = Base64Url.DecodeFromChars(payloadPart);
            signature = Base64Url.DecodeFromChars(signaturePart);
        }
        catch (FormatException)
        {
            return RecordingTokenValidationResult.Fail(RecordingTokenValidationStatus.Malformed);
        }

        if (signature.Length != SignatureSizeBytes)
        {
            return RecordingTokenValidationResult.Fail(RecordingTokenValidationStatus.Malformed);
        }

        // Authenticate before parsing: no field of an unverified payload is trusted.
        var expected = HMACSHA256.HashData(_key, payloadBytes);
        if (!CryptographicOperations.FixedTimeEquals(expected, signature))
        {
            return RecordingTokenValidationResult.Fail(RecordingTokenValidationStatus.InvalidSignature);
        }

        string text;
        try
        {
            text = StrictUtf8.GetString(payloadBytes);
        }
        catch (DecoderFallbackException)
        {
            return RecordingTokenValidationResult.Fail(RecordingTokenValidationStatus.Malformed);
        }

        var fields = text.Split(FieldSeparator);
        if (fields.Length != FieldCount
            || !string.Equals(fields[0], Version, StringComparison.Ordinal)
            || !string.Equals(fields[1], TokenKind, StringComparison.Ordinal))
        {
            return RecordingTokenValidationResult.Fail(RecordingTokenValidationStatus.Malformed);
        }

        var siloUserId = fields[2];
        var backendId = fields[3];
        if (!IsUsableIdentifier(siloUserId, MaxUserIdLength)
            || !IsUsableIdentifier(backendId, MaxBackendIdLength)
            || !int.TryParse(fields[4], NumberStyles.None, CultureInfo.InvariantCulture, out var recordingId)
            || recordingId <= 0
            || !int.TryParse(fields[5], NumberStyles.None, CultureInfo.InvariantCulture, out var epoch)
            || epoch < 0
            || !long.TryParse(fields[6], NumberStyles.None, CultureInfo.InvariantCulture, out var expiresAt))
        {
            return RecordingTokenValidationResult.Fail(RecordingTokenValidationStatus.Malformed);
        }

        if (expiresAt <= nowUnixSeconds)
        {
            return RecordingTokenValidationResult.Fail(RecordingTokenValidationStatus.Expired);
        }

        return RecordingTokenValidationResult.Success(
            new RecordingToken(siloUserId, backendId, recordingId, epoch, expiresAt));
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

    private static void ValidateClaims(RecordingToken token)
    {
        if (!IsUsableIdentifier(token.SiloUserId, MaxUserIdLength))
        {
            throw new ArgumentException("The Silo user id is not usable in a recording token.", nameof(token));
        }

        if (!IsUsableIdentifier(token.BackendId, MaxBackendIdLength))
        {
            throw new ArgumentException("The backend id is not usable in a recording token.", nameof(token));
        }

        if (token.DispatcharrRecordingId <= 0)
        {
            throw new ArgumentException("The recording id must be positive.", nameof(token));
        }

        if (token.RevocationEpoch < 0)
        {
            throw new ArgumentException("The revocation epoch must not be negative.", nameof(token));
        }
    }

    private static bool IsUsableIdentifier(string value, int maxLength) =>
        value.Length is > 0
        && value.Length <= maxLength
        && !value.Contains(FieldSeparator, StringComparison.Ordinal)
        && !value.Any(static ch => char.IsControl(ch) || char.IsWhiteSpace(ch));
}
