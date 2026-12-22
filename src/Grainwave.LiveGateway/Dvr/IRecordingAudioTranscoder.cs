// SPDX-License-Identifier: AGPL-3.0-or-later
namespace Grainwave.LiveGateway.Dvr;

/// <summary>
/// Opens the upstream recording file with an optional, already validated single
/// <c>Range</c> header. Returns null when the backend cannot be reached. The backend URL
/// and API key stay inside the delegate, so nothing that holds one can leak them.
/// </summary>
public delegate Task<HttpResponseMessage?> RecordingSourceOpener(
    string? rangeHeader,
    CancellationToken cancellationToken);

public enum RecordingTranscodeStatus
{
    /// <summary>The whole transcoded body was written.</summary>
    Completed,

    /// <summary>The transcoder binary is missing. Nothing was written to the response.</summary>
    Unavailable,

    /// <summary>The transcoder produced no output. Nothing was written to the response.</summary>
    Failed,

    /// <summary>The client left, the stream was revoked, or the transcode broke after output had started.</summary>
    Aborted,
}

/// <summary>
/// Copies recorded video and re-encodes its audio to stereo AAC-LC, which every browser
/// decodes. Writes the success status, headers and body itself, starting only once the
/// first output bytes exist, and leaves the response untouched for the caller to answer
/// when it returns <see cref="RecordingTranscodeStatus.Unavailable"/> or
/// <see cref="RecordingTranscodeStatus.Failed"/>.
/// </summary>
public interface IRecordingAudioTranscoder
{
    /// <summary>Streams a completed recording as fragmented MP4 from <paramref name="startSeconds"/>.</summary>
    Task<RecordingTranscodeStatus> TranscodeFileToFmp4Async(
        HttpContext context,
        RecordingSourceOpener openSource,
        double startSeconds,
        CancellationToken cancellationToken);

    /// <summary>Streams one in-progress MPEG-TS segment as MPEG-TS, keeping its timestamps.</summary>
    Task<RecordingTranscodeStatus> TranscodeSegmentAsync(
        HttpContext context,
        Stream source,
        CancellationToken cancellationToken);
}
