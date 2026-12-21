// SPDX-License-Identifier: AGPL-3.0-or-later
namespace Grainwave.LiveGateway.Streams;

/// <summary>The transcode concurrency pool a stream variant draws from.</summary>
public enum StreamTranscodeKind
{
    None,
    Video,
    Audio,
}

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
    public const string Aac = "aac";

    private static readonly string[] Transcoded = [P720At60, P1080At30, P720At30, Aac];

    /// <summary>The variant names a backend may map to an Output Profile.</summary>
    public static IReadOnlyList<string> Names => Transcoded;

    /// <summary>True for a name this gateway knows, including <see cref="Source"/>.</summary>
    public static bool IsKnown(string? variant) =>
        variant is not null
        && (string.Equals(variant, Source, StringComparison.Ordinal)
            || Array.IndexOf(Transcoded, variant) >= 0);

    public static bool IsTranscoded(string variant) =>
        !string.Equals(variant, Source, StringComparison.Ordinal);

    /// <summary>
    /// Returns the transcode cap pool enforced for <paramref name="variant"/>:
    /// <see cref="StreamTranscodeKind.Audio"/> for <see cref="Aac"/>,
    /// <see cref="StreamTranscodeKind.Video"/> for video variants, and
    /// <see cref="StreamTranscodeKind.None"/> for <see cref="Source"/> or unknown names.
    /// </summary>
    public static StreamTranscodeKind TranscodeKindFor(string variant) => variant switch
    {
        Source => StreamTranscodeKind.None,
        Aac => StreamTranscodeKind.Audio,
        P720At60 or P1080At30 or P720At30 => StreamTranscodeKind.Video,
        _ => StreamTranscodeKind.None,
    };
}
