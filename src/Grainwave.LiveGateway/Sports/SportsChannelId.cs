// SPDX-License-Identifier: AGPL-3.0-or-later

using System.Globalization;

namespace Grainwave.LiveGateway.Sports;

/// <summary>
/// Encodes and decodes the channel ids the sports game index carries, so one index can cover
/// several Dispatcharr backends without a backend field on every channel record.
/// </summary>
/// <remarks>
/// The encoded form is <c>"{backendId}:{dispatcharrChannelId}"</c>. The sports endpoints decode
/// it to filter a game's channels down to the caller's backend.
/// </remarks>
public static class SportsChannelId
{
    /// <summary>The separator between the backend id and the Dispatcharr channel id.</summary>
    public const char Separator = ':';

    /// <summary>
    /// Encodes a backend channel id.
    /// </summary>
    /// <param name="backendId">The backend id.</param>
    /// <param name="channelId">The Dispatcharr channel id.</param>
    /// <returns>The encoded id the sports layer passes around.</returns>
    public static string Encode(string backendId, int channelId)
        => string.Concat(
            backendId,
            Separator.ToString(),
            channelId.ToString(CultureInfo.InvariantCulture));

    /// <summary>
    /// Decodes an encoded backend channel id.
    /// </summary>
    /// <param name="encoded">The encoded id.</param>
    /// <param name="backendId">The backend id, when decoding succeeds.</param>
    /// <param name="channelId">The Dispatcharr channel id, when decoding succeeds.</param>
    /// <returns><see langword="true"/> when <paramref name="encoded"/> was well formed.</returns>
    public static bool TryDecode(string? encoded, out string backendId, out int channelId)
    {
        backendId = string.Empty;
        channelId = 0;

        if (string.IsNullOrWhiteSpace(encoded))
        {
            return false;
        }

        var separator = encoded.IndexOf(Separator);
        if (separator <= 0 || separator == encoded.Length - 1)
        {
            return false;
        }

        if (!int.TryParse(encoded[(separator + 1)..], NumberStyles.Integer, CultureInfo.InvariantCulture, out var id))
        {
            return false;
        }

        backendId = encoded[..separator];
        channelId = id;
        return true;
    }
}
