// SPDX-License-Identifier: AGPL-3.0-or-later
using System.Buffers;
using System.ComponentModel;
using System.Diagnostics;
using System.Globalization;
using System.Text;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Grainwave.LiveGateway.Dvr;

/// <summary>
/// Runs one ffmpeg process per request (<c>-c:v copy -c:a aac</c>) and streams its output.
/// <para>
/// The process never receives a credential: completed files are read through a
/// <see cref="LoopbackRecordingSourceProxy"/>, segments through standard input, and the
/// child environment is an allowlist. The process is always dead before a method returns,
/// whether the transcode finished, failed, was revoked, or lost its client.
/// </para>
/// </summary>
public sealed class FfmpegRecordingAudioTranscoder(
    IOptions<DvrOptions> options,
    ILogger<FfmpegRecordingAudioTranscoder> logger) : IRecordingAudioTranscoder
{
    private const int MaxStderrBytes = 8 * 1024;
    private const int MaxLoggedStderrChars = 512;
    private const int ErrorFileNotFound = 2;

    private static readonly TimeSpan ExitTimeout = TimeSpan.FromSeconds(5);
    private static readonly TimeSpan PipeTimeout = TimeSpan.FromSeconds(1);

    // Everything else is withheld, notably http_proxy, which would route the loopback URL
    // and its nonce to another host.
    private static readonly string[] InheritedEnvironment =
        ["PATH", "LD_LIBRARY_PATH", "SystemRoot", "TEMP", "TMP", "TMPDIR"];

    private static readonly string[] AudioTranscodeArguments =
    [
        "-map", "0:v:0",
        "-map", "0:a:0?",
        "-c:v", "copy",
        "-c:a", "aac",
        "-b:a", "192k",
        "-ac", "2",
        "-ar", "48000",
    ];

    private int _activeProcessCount;

    /// <summary>Processes started and not yet confirmed dead.</summary>
    internal int ActiveProcessCount => Volatile.Read(ref _activeProcessCount);

    public async Task<RecordingTranscodeStatus> TranscodeFileToFmp4Async(
        HttpContext context,
        RecordingSourceOpener openSource,
        double startSeconds,
        CancellationToken cancellationToken)
    {
        LoopbackRecordingSourceProxy startedProxy;
        try
        {
            startedProxy = await LoopbackRecordingSourceProxy.StartAsync(openSource, cancellationToken);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            return RecordingTranscodeStatus.Aborted;
        }

        await using var proxy = startedProxy;
        return await RunAsync(
            context,
            BuildFileArguments(proxy.SourceUri, startSeconds),
            "video/mp4",
            input: null,
            proxy,
            cancellationToken);
    }

    public Task<RecordingTranscodeStatus> TranscodeSegmentAsync(
        HttpContext context,
        Stream source,
        CancellationToken cancellationToken) =>
        RunAsync(context, BuildSegmentArguments(), "video/mp2t", source, proxy: null, cancellationToken);

    // The container is left to ffmpeg to detect, but nothing inside the recording may make it
    // open a local file or another protocol.
    internal static IReadOnlyList<string> BuildFileArguments(Uri source, double startSeconds)
    {
        string[] seek = startSeconds > 0
            ? ["-ss", startSeconds.ToString("0.###", CultureInfo.InvariantCulture)]
            : [];
        return
        [
            "-hide_banner", "-loglevel", "error",
            .. seek,
            "-protocol_whitelist", "http,tcp",
            "-i", source.AbsoluteUri,
            .. AudioTranscodeArguments,
            "-f", "mp4",
            "-movflags", "frag_keyframe+empty_moov+default_base_moof",
            "pipe:1",
        ];
    }

    // -copyts through -mpegts_copyts keep each segment on the recording's own timeline, so
    // independently transcoded segments still join up in the player.
    internal static IReadOnlyList<string> BuildSegmentArguments() =>
    [
        "-hide_banner", "-loglevel", "error",
        "-copyts",
        "-protocol_whitelist", "pipe",
        "-f", "mpegts",
        "-i", "pipe:0",
        .. AudioTranscodeArguments,
        "-avoid_negative_ts", "disabled",
        "-mpegts_copyts", "1",
        "-f", "mpegts",
        "pipe:1",
    ];

    private async Task<RecordingTranscodeStatus> RunAsync(
        HttpContext context,
        IReadOnlyList<string> arguments,
        string contentType,
        Stream? input,
        LoopbackRecordingSourceProxy? proxy,
        CancellationToken cancellationToken)
    {
        using var process = new Process { StartInfo = CreateStartInfo(arguments) };
        try
        {
            process.Start();
        }
        catch (Win32Exception ex)
        {
            logger.LogWarning("Unable to start ffmpeg for a recording: error {ErrorCode}", ex.NativeErrorCode);
            return ex.NativeErrorCode == ErrorFileNotFound
                ? RecordingTranscodeStatus.Unavailable
                : RecordingTranscodeStatus.Failed;
        }

        Interlocked.Increment(ref _activeProcessCount);
        using var inputCancellation = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        var stderrTask = DrainStderrAsync(process.StandardError.BaseStream);
        var inputTask = FeedInputAsync(process.StandardInput, input, inputCancellation.Token);
        try
        {
            // Killing the process closes its pipes, which unblocks a pipe read that does not
            // observe the token itself.
            using var killOnCancel = cancellationToken.UnsafeRegister(
                static state => TryKill((Process)state!),
                process);

            var started = await CopyOutputAsync(context, process.StandardOutput.BaseStream, contentType, cancellationToken);
            if (cancellationToken.IsCancellationRequested)
            {
                return RecordingTranscodeStatus.Aborted;
            }

            var exited = await WaitForExitAsync(process);
            if (!exited)
            {
                // It closed its output but still holds stdin open, which can block the feed.
                TryKill(process);
            }

            await inputCancellation.CancelAsync();
            var inputComplete = await AwaitPipeAsync(inputTask, exited, fallback: false)
                && proxy is not { SourceFailed: true };
            if (started && exited && inputComplete && process.ExitCode == 0)
            {
                return RecordingTranscodeStatus.Completed;
            }

            // A stop or revocation can land while ffmpeg winds down; that is not an ffmpeg failure.
            if (cancellationToken.IsCancellationRequested)
            {
                return RecordingTranscodeStatus.Aborted;
            }

            logger.LogWarning(
                "ffmpeg recording transcode failed (exit {ExitCode}, source complete {InputComplete}, output started {Started}): {Error}",
                exited ? process.ExitCode : null,
                inputComplete,
                started,
                SanitizeStderr(await AwaitPipeAsync(stderrTask, exited, string.Empty), proxy?.SourceUri));
            if (!started)
            {
                return RecordingTranscodeStatus.Failed;
            }

            // The 200 is already out. Break the connection so the player retries instead of
            // treating a truncated body as the end of the recording.
            context.Abort();
            return RecordingTranscodeStatus.Aborted;
        }
        catch (Exception ex) when (ex is OperationCanceledException or IOException)
        {
            // The client or the stream slot went away mid-transfer.
            return RecordingTranscodeStatus.Aborted;
        }
        finally
        {
            // The caller releases the stream slot only once this returns, so nothing here may
            // wait without a bound on a process that survived the kill.
            await inputCancellation.CancelAsync();
            TryKill(process);
            var exited = await WaitForExitAsync(process);
            if (exited)
            {
                Interlocked.Decrement(ref _activeProcessCount);
            }
            else
            {
                logger.LogError("ffmpeg process {ProcessId} did not exit after being killed", process.Id);
            }

            await AwaitPipeAsync(inputTask, exited, fallback: false);
            await AwaitPipeAsync(stderrTask, exited, string.Empty);
        }
    }

    private ProcessStartInfo CreateStartInfo(IReadOnlyList<string> arguments)
    {
        var startInfo = new ProcessStartInfo
        {
            FileName = options.Value.FfmpegPath,
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
        };
        foreach (var argument in arguments)
        {
            startInfo.ArgumentList.Add(argument);
        }

        startInfo.Environment.Clear();
        foreach (var name in InheritedEnvironment)
        {
            if (Environment.GetEnvironmentVariable(name) is { } value)
            {
                startInfo.Environment[name] = value;
            }
        }

        return startInfo;
    }

    /// <summary>Streams ffmpeg's output, sending the 200 with the first bytes. False when there was no output at all.</summary>
    private static async Task<bool> CopyOutputAsync(
        HttpContext context,
        Stream output,
        string contentType,
        CancellationToken cancellationToken)
    {
        var response = context.Response;
        var started = false;
        var buffer = ArrayPool<byte>.Shared.Rent(RecordingRelay.CopyBufferBytes);
        try
        {
            int read;
            while ((read = await output.ReadAsync(buffer, cancellationToken)) > 0)
            {
                if (!started)
                {
                    response.StatusCode = StatusCodes.Status200OK;
                    response.ContentType = contentType;
                    response.Headers.CacheControl = "no-store";
                    response.Headers["X-Accel-Buffering"] = "no";
                    started = true;
                }

                await response.Body.WriteAsync(buffer.AsMemory(0, read), cancellationToken);
                await response.Body.FlushAsync(cancellationToken);
            }

            return started;
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(buffer);
        }
    }

    /// <summary>
    /// Copies <paramref name="source"/> to ffmpeg and closes its input. False when the source
    /// broke off early; ffmpeg closing its input first is left to its exit code to judge.
    /// </summary>
    private static async Task<bool> FeedInputAsync(StreamWriter stdin, Stream? source, CancellationToken cancellationToken)
    {
        var buffer = ArrayPool<byte>.Shared.Rent(RecordingRelay.CopyBufferBytes);
        try
        {
            while (source is not null)
            {
                int read;
                try
                {
                    read = await source.ReadAsync(buffer, cancellationToken);
                }
                catch (Exception ex) when (ex is IOException or HttpRequestException or OperationCanceledException)
                {
                    return false;
                }

                if (read == 0)
                {
                    break;
                }

                await stdin.BaseStream.WriteAsync(buffer.AsMemory(0, read), cancellationToken);
            }

            return true;
        }
        catch (Exception ex) when (ex is IOException or OperationCanceledException)
        {
            return true;
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(buffer);
            try
            {
                stdin.Close();
            }
            catch (IOException)
            {
                // ffmpeg already closed its end.
            }
        }
    }

    /// <summary>Reads stderr to its end so ffmpeg never blocks on it, keeping only the first bytes.</summary>
    private static async Task<string> DrainStderrAsync(Stream stderr)
    {
        var kept = new byte[MaxStderrBytes];
        var discard = new byte[1024];
        var length = 0;
        try
        {
            while (true)
            {
                var target = length < kept.Length ? kept.AsMemory(length) : discard;
                var read = await stderr.ReadAsync(target);
                if (read == 0)
                {
                    break;
                }

                if (length < kept.Length)
                {
                    length += read;
                }
            }
        }
        catch (IOException)
        {
            // The process was killed.
        }

        return Encoding.UTF8.GetString(kept, 0, length);
    }

    private static string SanitizeStderr(string stderr, Uri? sourceUri)
    {
        var text = sourceUri is null
            ? stderr
            : stderr.Replace(sourceUri.AbsoluteUri, "[source]", StringComparison.OrdinalIgnoreCase)
                .Replace(sourceUri.AbsolutePath, "[source]", StringComparison.OrdinalIgnoreCase);
        text = string.Concat(text.Select(static ch => char.IsControl(ch) ? ' ' : ch)).Trim();
        return text.Length <= MaxLoggedStderrChars ? text : text[..MaxLoggedStderrChars];
    }

    /// <summary>
    /// Awaits a pipe pump. A dead process has closed its pipes, so the pump ends by itself;
    /// one still running may never end it, so that wait gives up with <paramref name="fallback"/>.
    /// </summary>
    private static async Task<T> AwaitPipeAsync<T>(Task<T> pump, bool processExited, T fallback)
    {
        if (!processExited && await Task.WhenAny(pump, Task.Delay(PipeTimeout)) != pump)
        {
            return fallback;
        }

        return await pump;
    }

    private static async Task<bool> WaitForExitAsync(Process process)
    {
        using var timeout = new CancellationTokenSource(ExitTimeout);
        try
        {
            await process.WaitForExitAsync(timeout.Token);
            return true;
        }
        catch (OperationCanceledException)
        {
            return false;
        }
    }

    private static void TryKill(Process process)
    {
        try
        {
            if (!process.HasExited)
            {
                process.Kill(entireProcessTree: true);
            }
        }
        catch (Exception ex) when (ex is InvalidOperationException or Win32Exception or AggregateException)
        {
            // It exited between the check and the kill.
        }
    }
}
