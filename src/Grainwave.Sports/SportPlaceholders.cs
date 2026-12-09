// SPDX-License-Identifier: AGPL-3.0-or-later
// Ported from W-Live TV (owner-authored)
// Ported from vantaflow/ultra-tv 837b94e7 (MIT), android-native/app/src/main/kotlin/com/ultratv/tv/nativeapp/data/sport/SportLogic.kt

using System.Text.RegularExpressions;

namespace Grainwave.Sports;

/// <summary>
/// Detects provider placeholder channels that carry no live event (e.g. "NO EVENT STREAMING NOW",
/// "No Events", "Event Offline").
/// </summary>
public static class SportPlaceholders
{
    private static readonly Regex Placeholder = new(
        @"\bno\s+(live\s+)?events?\b|\bno\s+(live\s+)?games?\b|\bevents?\s+(offline|not\s+(live|started))\b|\bno\s+stream(ing)?\b",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    /// <summary>
    /// Gets whether the channel name is an empty/offline event placeholder.
    /// </summary>
    public static bool IsPlaceholderChannel(string? name)
        => !string.IsNullOrWhiteSpace(name) && Placeholder.IsMatch(name);
}
