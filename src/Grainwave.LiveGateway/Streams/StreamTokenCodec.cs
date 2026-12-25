// SPDX-License-Identifier: AGPL-3.0-or-later
using System.Buffers.Text;
using System.Globalization;
using System.Security.Cryptography;
using System.Text;

namespace Grainwave.LiveGateway.Streams;

/// <summary>
/// The claims carried by a stream token:
/// <c>v1|uid|backend|channel|epoch|exp</c>, or <c>v2|uid|backend|channel|epoch|exp|variant</c>
/// when the stream is a transcoded variant. The epoch is the user's
/// <c>revocation_epoch</c> at issue time, so disabling a user invalidates every token
/// minted before the disable without keeping a revocation list. A <c>v1</c> token means
/// <see cref="StreamVariants.Source"/>, and a source token is still issued as <c>v1</c>, so
/// tokens stay valid across a rollback to a gateway that knows only <c>v1</c>.
/// </summary>
public sealed record StreamToken(
    string SiloUserId,
    string BackendId,
    int ChannelId,
    int RevocationEpoch,
    long ExpiresAtUnixSeconds,
    string Variant = StreamVariants.Source,
    bool IsHls = false);

public enum StreamTokenValidationStatus
{
    Valid,
    Malformed,
    InvalidSignature,
    Expired,
}

public sealed record StreamTokenValidationResult(
    StreamTokenValidationStatus Status,
    StreamToken? Token)
{
    public bool IsValid => Status == StreamTokenValidationStatus.Valid && Token is not null;

    public static StreamTokenValidationResult Success(StreamToken token) =>
        new(StreamTokenValidationStatus.Valid, token);

    public static StreamTokenValidationResult Fail(StreamTokenValidationStatus status) =>
        new(status, null);
}

/// <summary>
/// Issues and validates the short-lived stream tokens used by
/// <c>GET /livetv/stream/{token}.ts</c>. A token is
/// <c>base64url(payload) + "." + base64url(HMAC-SHA256(payload))</c>; the signature is
/// checked with <see cref="CryptographicOperations.FixedTimeEquals"/> before any field is
/// parsed, so malformed or forged payloads never reach the parser.
/// </summary>
public sealed class StreamTokenCodec : IDisposable
{
    /// <summary>Token lifetime; short because clients request a fresh one per tune.</summary>
    public const int LifetimeSeconds = 300;

    /// <summary>An HLS session token lives as long as a cast session may, since a Cast receiver cannot refresh its playlist URL.</summary>
    public const int HlsLifetimeSeconds = 8 * 60 * 60;

    public const int KeySizeBytes = StreamSigningKeyProvider.KeySizeBytes;

    private const string Version = "v1";
    private const string VariantVersion = "v2";
    private const string HlsVersion = "h1";
    private const char FieldSeparator = '|';
    private const int FieldCount = 6;
    private const int VariantFieldCount = 7;
    private const int SignatureSizeBytes = 32;
    private const int MaxTokenChars = 1024;
    private const int MaxUserIdLength = 128;
    private const int MaxBackendIdLength = 64;

    private static readonly UTF8Encoding StrictUtf8 = new(
        encoderShouldEmitUTF8Identifier: false,
        throwOnInvalidBytes: true);

    private readonly byte[] _key;
    private bool _disposed;

    public StreamTokenCodec(StreamSigningKeyProvider keyProvider)
        : this(keyProvider.LoadOrCreateKey())
    {
    }

    internal StreamTokenCodec(byte[] key)
    {
        ArgumentNullException.ThrowIfNull(key);
        if (key.Length != KeySizeBytes)
        {
            throw new ArgumentException(
                $"A stream signing key must be {KeySizeBytes} bytes.",
                nameof(key));
        }

        _key = key;
    }

    public string Issue(StreamToken token)
    {
        ArgumentNullException.ThrowIfNull(token);
        ObjectDisposedException.ThrowIf(_disposed, this);

        ValidateClaims(token);

        var transcoded = StreamVariants.IsTranscoded(token.Variant) || token.IsHls;
        var fields = new List<string>(VariantFieldCount)
        {
            token.IsHls ? HlsVersion : transcoded ? VariantVersion : Version,
            token.SiloUserId,
            token.BackendId,
            token.ChannelId.ToString(CultureInfo.InvariantCulture),
            token.RevocationEpoch.ToString(CultureInfo.InvariantCulture),
            token.ExpiresAtUnixSeconds.ToString(CultureInfo.InvariantCulture),
        };
        if (transcoded)
        {
            fields.Add(token.Variant);
        }

        var payload = string.Join(FieldSeparator, fields);

        var payloadBytes = Encoding.UTF8.GetBytes(payload);
        var signature = HMACSHA256.HashData(_key, payloadBytes);

        return Base64Url.EncodeToString(payloadBytes) + "." + Base64Url.EncodeToString(signature);
    }

    public StreamTokenValidationResult Validate(string? token, long nowUnixSeconds) =>
        ValidateCore(token, nowUnixSeconds, ignoreExpiry: false);

    /// <summary>
    /// Validates a token's format and HMAC signature without checking expiry. Used for
    /// live-pause hand-over, because a running <c>.ts</c> stream outlives its 300 s ticket.
    /// </summary>
    public StreamTokenValidationResult ValidateIgnoringExpiry(string? token) =>
        ValidateCore(token, nowUnixSeconds: 0, ignoreExpiry: true);

    private StreamTokenValidationResult ValidateCore(string? token, long nowUnixSeconds, bool ignoreExpiry)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);

        if (string.IsNullOrEmpty(token) || token.Length > MaxTokenChars)
        {
            return StreamTokenValidationResult.Fail(StreamTokenValidationStatus.Malformed);
        }

        var separator = token.IndexOf('.', StringComparison.Ordinal);
        if (separator <= 0 || separator == token.Length - 1)
        {
            return StreamTokenValidationResult.Fail(StreamTokenValidationStatus.Malformed);
        }

        var payloadPart = token[..separator];
        var signaturePart = token[(separator + 1)..];
        if (payloadPart.Contains('.', StringComparison.Ordinal)
            || signaturePart.Contains('.', StringComparison.Ordinal))
        {
            return StreamTokenValidationResult.Fail(StreamTokenValidationStatus.Malformed);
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
            return StreamTokenValidationResult.Fail(StreamTokenValidationStatus.Malformed);
        }

        if (signature.Length != SignatureSizeBytes)
        {
            return StreamTokenValidationResult.Fail(StreamTokenValidationStatus.Malformed);
        }

        // Authenticate before parsing: no field of an unverified payload is trusted.
        var expected = HMACSHA256.HashData(_key, payloadBytes);
        if (!CryptographicOperations.FixedTimeEquals(expected, signature))
        {
            return StreamTokenValidationResult.Fail(StreamTokenValidationStatus.InvalidSignature);
        }

        string text;
        try
        {
            text = StrictUtf8.GetString(payloadBytes);
        }
        catch (DecoderFallbackException)
        {
            return StreamTokenValidationResult.Fail(StreamTokenValidationStatus.Malformed);
        }

        var fields = text.Split(FieldSeparator);
        var variant = StreamVariants.Source;
        var isHls = false;
        if (fields.Length == FieldCount && string.Equals(fields[0], Version, StringComparison.Ordinal))
        {
            // A v1 token is a source stream.
        }
        else if (fields.Length == VariantFieldCount
            && string.Equals(fields[0], VariantVersion, StringComparison.Ordinal)
            && StreamVariants.IsKnown(fields[6])
            && StreamVariants.IsTranscoded(fields[6]))
        {
            variant = fields[6];
        }
        else if (fields.Length == VariantFieldCount
            && string.Equals(fields[0], HlsVersion, StringComparison.Ordinal)
            && StreamVariants.IsKnown(fields[6]))
        {
            variant = fields[6];
            isHls = true;
        }
        else
        {
            return StreamTokenValidationResult.Fail(StreamTokenValidationStatus.Malformed);
        }

        var siloUserId = fields[1];
        var backendId = fields[2];
        if (!IsUsableIdentifier(siloUserId, MaxUserIdLength)
            || !IsUsableIdentifier(backendId, MaxBackendIdLength)
            || !int.TryParse(fields[3], NumberStyles.None, CultureInfo.InvariantCulture, out var channelId)
            || channelId <= 0
            || !int.TryParse(fields[4], NumberStyles.None, CultureInfo.InvariantCulture, out var epoch)
            || epoch < 0
            || !long.TryParse(fields[5], NumberStyles.None, CultureInfo.InvariantCulture, out var expiresAt))
        {
            return StreamTokenValidationResult.Fail(StreamTokenValidationStatus.Malformed);
        }

        if (!ignoreExpiry && expiresAt <= nowUnixSeconds)
        {
            return StreamTokenValidationResult.Fail(StreamTokenValidationStatus.Expired);
        }

        return StreamTokenValidationResult.Success(
            new StreamToken(siloUserId, backendId, channelId, epoch, expiresAt, variant, isHls));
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

    private static void ValidateClaims(StreamToken token)
    {
        if (!IsUsableIdentifier(token.SiloUserId, MaxUserIdLength))
        {
            throw new ArgumentException("The Silo user id is not usable in a stream token.", nameof(token));
        }

        if (!IsUsableIdentifier(token.BackendId, MaxBackendIdLength))
        {
            throw new ArgumentException("The backend id is not usable in a stream token.", nameof(token));
        }

        if (token.ChannelId <= 0)
        {
            throw new ArgumentException("The channel id must be positive.", nameof(token));
        }

        if (token.RevocationEpoch < 0)
        {
            throw new ArgumentException("The revocation epoch must not be negative.", nameof(token));
        }

        if (!StreamVariants.IsKnown(token.Variant))
        {
            throw new ArgumentException("The stream variant is not known.", nameof(token));
        }
    }

    private static bool IsUsableIdentifier(string value, int maxLength) =>
        value.Length is > 0
        && value.Length <= maxLength
        && !value.Contains(FieldSeparator, StringComparison.Ordinal)
        && !value.Any(static ch => char.IsControl(ch) || char.IsWhiteSpace(ch));
}
