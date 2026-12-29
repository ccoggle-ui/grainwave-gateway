// SPDX-License-Identifier: AGPL-3.0-or-later
using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;

namespace Grainwave.LiveGateway.Providers;

/// <summary>
/// Names of copy channels: <c>&lt;source name&gt; [gw &lt;source id&gt; &lt;hash of stream_key&gt;]</c>. The marker
/// is what identifies a copy that was created but not recorded before a crash.
/// </summary>
public static partial class ProviderCopyChannelName
{
    /// <summary>The Dispatcharr channel group that holds every copy and nothing else.</summary>
    public const string GroupName = "Grainwave provider copies";

    internal const int MaxLength = 254;

    public static string Format(string sourceName, int sourceChannelId, string streamKey)
    {
        ArgumentNullException.ThrowIfNull(sourceName);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(sourceChannelId);
        ArgumentException.ThrowIfNullOrWhiteSpace(streamKey);

        var hash = Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(streamKey)).AsSpan(0, 4));
        var marker = string.Create(CultureInfo.InvariantCulture, $" [gw {sourceChannelId} {hash}]");

        var length = Math.Min(sourceName.Length, MaxLength - marker.Length);
        if (length < sourceName.Length && char.IsHighSurrogate(sourceName[length - 1]))
        {
            length--;
        }

        return string.Concat(sourceName.AsSpan(0, length), marker);
    }

    public static bool TryParseSourceChannelId(string? name, out int sourceChannelId)
    {
        sourceChannelId = 0;
        if (name is null)
        {
            return false;
        }

        var match = Marker().Match(name);
        return match.Success
            && int.TryParse(match.Groups[1].ValueSpan, NumberStyles.None, CultureInfo.InvariantCulture, out sourceChannelId)
            && sourceChannelId > 0;
    }

    [GeneratedRegex(@" \[gw ([0-9]{1,10}) [0-9a-f]{8}\]\z", RegexOptions.CultureInvariant)]
    private static partial Regex Marker();
}
