// SPDX-License-Identifier: AGPL-3.0-or-later
namespace Grainwave.LiveGateway.Streams;

/// <summary>
/// The named versions of a channel a client can ask for. <see cref="Source"/> is the
/// provider stream as it arrives. The others are Dispatcharr Output Profiles (a transcode
/// applied before delivery) that a backend lists under <c>outputProfiles</c> in
/// <c>GRAINWAVE_BACKENDS_FILE</c>; a client asks for one when its decoder cannot play the
/// source.
/// </summary>
public static class StreamVariants
{
    public const string Source = "source";
    public const string P720At60 = "p720_60";
    public const string P1080At30 = "p1080_30";
    public const string P720At30 = "p720_30";

    private static readonly string[] Transcoded = [P720At60, P1080At30, P720At30];

    /// <summary>The variant names a backend may map to an Output Profile.</summary>
    public static IReadOnlyList<string> Names => Transcoded;

    /// <summary>True for a name this gateway knows, including <see cref="Source"/>.</summary>
    public static bool IsKnown(string? variant) =>
        variant is not null
        && (string.Equals(variant, Source, StringComparison.Ordinal)
            || Array.IndexOf(Transcoded, variant) >= 0);

    public static bool IsTranscoded(string variant) =>
        !string.Equals(variant, Source, StringComparison.Ordinal);
}
