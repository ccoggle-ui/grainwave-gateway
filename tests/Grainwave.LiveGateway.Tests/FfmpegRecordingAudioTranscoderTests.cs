// SPDX-License-Identifier: AGPL-3.0-or-later
using System.Diagnostics;
using System.Globalization;
using System.Net;
using System.Net.Http.Headers;
using Grainwave.LiveGateway.Dvr;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.Features;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Grainwave.LiveGateway.Tests;

/// <summary>Runs only where ffmpeg and ffprobe are on PATH; the gateway image has them, a bare CI runner may not.</summary>
public sealed class FfmpegFactAttribute : FactAttribute
{
    private static readonly bool Available = IsOnPath("ffmpeg") && IsOnPath("ffprobe");

    public FfmpegFactAttribute()
    {
        if (!Available)
        {
            Skip = "ffmpeg and ffprobe are not on PATH.";
        }
    }

    private static bool IsOnPath(string name) =>
        (Environment.GetEnvironmentVariable("PATH") ?? string.Empty)
            .Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries)
            .Any(dir => File.Exists(Path.Combine(dir, name)) || File.Exists(Path.Combine(dir, name + ".exe")));
}

/// <summary>Runs only where a shell script can stand in for ffmpeg.</summary>
public sealed class UnixFactAttribute : FactAttribute
{
    public UnixFactAttribute()
    {
        if (OperatingSystem.IsWindows())
        {
            Skip = "Needs a POSIX shell.";
        }
    }
}

/// <summary>
/// Real ffmpeg runs: playable AAC output, segment timestamps that survive, failures that
/// leave the response untouched, and no process left behind.
/// </summary>
public sealed class FfmpegRecordingAudioTranscoderTests : IDisposable
{
    private readonly string _tempDir = Directory.CreateTempSubdirectory("gw-ffmpeg-tests-").FullName;
    private readonly CapturingLogger _logger = new();

    public void Dispose() => Directory.Delete(_tempDir, recursive: true);

    [Fact]
    public async Task MissingBinary_IsUnavailable_AndLeavesTheResponseUntouched()
    {
        var transcoder = CreateTranscoder(Path.Combine(_tempDir, "no-such-ffmpeg"));
        var context = CreateContext(out var body);

        var status = await transcoder.TranscodeSegmentAsync(context, new MemoryStream([1]), CancellationToken.None);

        Assert.Equal(RecordingTranscodeStatus.Unavailable, status);
        Assert.Null(context.Response.ContentType);
        Assert.Equal(0, body.Length);
    }

    [Fact]
    public void Arguments_RestrictTheInputToTheProtocolItIsServedOver()
    {
        var file = FfmpegRecordingAudioTranscoder.BuildFileArguments(new Uri("http://127.0.0.1:1/nonce"), 0);
        var segment = FfmpegRecordingAudioTranscoder.BuildSegmentArguments();

        // Input options count only when they come before -i.
        Assert.Contains("-protocol_whitelist http,tcp -i http://127.0.0.1:1/nonce ", string.Join(' ', file), StringComparison.Ordinal);
        Assert.Contains("-protocol_whitelist pipe -f mpegts -i pipe:0 ", string.Join(' ', segment), StringComparison.Ordinal);
    }

    [Fact]
    public async Task RevokedBeforeFfmpegStarts_IsAborted_AndLeavesTheResponseUntouched()
    {
        var transcoder = CreateTranscoder(Path.Combine(_tempDir, "no-such-ffmpeg"));
        var context = CreateContext(out var body);

        var status = await transcoder.TranscodeFileToFmp4Async(
            context,
            (_, _) => Task.FromResult<HttpResponseMessage?>(null),
            0,
            new CancellationToken(canceled: true));

        Assert.Equal(RecordingTranscodeStatus.Aborted, status);
        Assert.Equal(0, body.Length);
    }

    [UnixFact]
    public async Task ProcessThatClosesItsOutputButNeverReadsItsInput_IsKilled_AndDoesNotHang()
    {
        if (OperatingSystem.IsWindows())
        {
            return;
        }

        var script = Path.Combine(_tempDir, "stuck-ffmpeg");
        await File.WriteAllTextAsync(script, "#!/bin/sh\nexec sleep 60 >&-\n");
        File.SetUnixFileMode(script, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        var transcoder = CreateTranscoder(script);

        // Far more than a pipe holds, so the feed is blocked writing it.
        var status = await transcoder
            .TranscodeSegmentAsync(CreateContext(out _), new MemoryStream(new byte[8 * 1024 * 1024]), CancellationToken.None)
            .WaitAsync(TimeSpan.FromSeconds(20));

        Assert.Equal(RecordingTranscodeStatus.Failed, status);
        Assert.Equal(0, transcoder.ActiveProcessCount);
    }

    [FfmpegFact]
    public async Task File_BecomesFmp4WithStereoAac_FromTheRequestedStart()
    {
        // MP2 audio stands in for any codec the browser cannot play.
        var source = await GenerateAsync("source.mkv", "-c:a", "mp2");
        var transcoder = CreateTranscoder();
        var context = CreateContext(out var body);

        var status = await transcoder.TranscodeFileToFmp4Async(context, OpenFile(source), startSeconds: 6, CancellationToken.None);

        Assert.Equal(RecordingTranscodeStatus.Completed, status);
        Assert.Equal("video/mp4", context.Response.ContentType);
        Assert.Equal("no-store", context.Response.Headers.CacheControl);
        Assert.Equal("no", context.Response.Headers["X-Accel-Buffering"]);
        var output = await SaveAsync(body, "out.mp4");
        Assert.Equal("aac,LC,48000,2", await ProbeAsync(output, "a:0", "stream=codec_name,profile,sample_rate,channels"));
        Assert.Equal("h264", await ProbeAsync(output, "v:0", "stream=codec_name"));
        var duration = double.Parse(await ProbeAsync(output, null, "format=duration"), CultureInfo.InvariantCulture);
        Assert.InRange(duration, 5.5, 7.1);
        Assert.Equal(0, transcoder.ActiveProcessCount);
    }

    [FfmpegFact]
    public async Task Segment_KeepsItsPlaceOnTheRecordingTimeline()
    {
        var source = await GenerateAsync("source.ts", "-c:a", "mp2", "-output_ts_offset", "3600");
        var transcoder = CreateTranscoder();
        var context = CreateContext(out var body);

        await using var input = File.OpenRead(source);
        var status = await transcoder.TranscodeSegmentAsync(context, input, CancellationToken.None);

        Assert.Equal(RecordingTranscodeStatus.Completed, status);
        Assert.Equal("video/mp2t", context.Response.ContentType);
        var output = await SaveAsync(body, "out.ts");
        Assert.StartsWith("aac", await ProbeAsync(output, "a:0", "stream=codec_name"), StringComparison.Ordinal);
        foreach (var stream in new[] { "v:0", "a:0" })
        {
            Assert.Equal(await StartTimeAsync(source, stream), await StartTimeAsync(output, stream), tolerance: 0.05);
        }
    }

    [FfmpegFact]
    public async Task UnreadableSource_FailsWithoutStartingTheResponse_AndLogsNoSourceUrl()
    {
        var garbage = Path.Combine(_tempDir, "garbage.mkv");
        await File.WriteAllBytesAsync(garbage, new byte[4096]);
        var transcoder = CreateTranscoder();

        var fileContext = CreateContext(out var fileBody);
        Assert.Equal(
            RecordingTranscodeStatus.Failed,
            await transcoder.TranscodeFileToFmp4Async(fileContext, OpenFile(garbage), 0, CancellationToken.None));
        Assert.Equal(0, fileBody.Length);

        var segmentContext = CreateContext(out var segmentBody);
        await using var input = File.OpenRead(garbage);
        Assert.Equal(
            RecordingTranscodeStatus.Failed,
            await transcoder.TranscodeSegmentAsync(segmentContext, input, CancellationToken.None));
        Assert.Equal(0, segmentBody.Length);

        Assert.Equal(2, _logger.Messages.Count);
        Assert.DoesNotContain(_logger.Messages, message => message.Contains("127.0.0.1", StringComparison.Ordinal));
        Assert.Equal(0, transcoder.ActiveProcessCount);
    }

    [FfmpegFact]
    public async Task Cancellation_KillsFfmpeg_EvenWhileItsSourceIsStalled()
    {
        var bytes = await File.ReadAllBytesAsync(await GenerateAsync("source.ts", "-c:a", "mp2"));
        var transcoder = CreateTranscoder();
        var stalled = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var cancellation = new CancellationTokenSource();

        var file = transcoder.TranscodeFileToFmp4Async(
            CreateContext(out _),
            (_, _) => Task.FromResult<HttpResponseMessage?>(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StreamContent(new StallingStream(bytes, stalled)),
            }),
            0,
            cancellation.Token);
        var segment = transcoder.TranscodeSegmentAsync(
            CreateContext(out _),
            new StallingStream(bytes, new TaskCompletionSource()),
            cancellation.Token);
        await stalled.Task.WaitAsync(TimeSpan.FromSeconds(10));
        Assert.Equal(2, transcoder.ActiveProcessCount);

        await cancellation.CancelAsync();

        Assert.Equal(RecordingTranscodeStatus.Aborted, await file.WaitAsync(TimeSpan.FromSeconds(10)));
        Assert.Equal(RecordingTranscodeStatus.Aborted, await segment.WaitAsync(TimeSpan.FromSeconds(10)));
        Assert.Equal(0, transcoder.ActiveProcessCount);
    }

    [FfmpegFact]
    public async Task BackendDroppingTheSource_IsNotACompleteTranscode()
    {
        var bytes = await File.ReadAllBytesAsync(await GenerateAsync("source.ts", "-c:a", "mp2"));
        var transcoder = CreateTranscoder();
        HttpResponseMessage Dropped() => new(HttpStatusCode.OK)
        {
            Content = new StreamContent(new StallingStream(bytes[..(bytes.Length / 2)], stalled: null)),
        };

        var fileContext = CreateContext(out _);
        var file = await transcoder.TranscodeFileToFmp4Async(
            fileContext,
            (_, _) => Task.FromResult<HttpResponseMessage?>(Dropped()),
            0,
            CancellationToken.None);
        var segment = await transcoder.TranscodeSegmentAsync(
            CreateContext(out _),
            await Dropped().Content.ReadAsStreamAsync(),
            CancellationToken.None);

        Assert.NotEqual(RecordingTranscodeStatus.Completed, file);
        Assert.NotEqual(RecordingTranscodeStatus.Completed, segment);
        Assert.Equal(0, transcoder.ActiveProcessCount);
    }

    private FfmpegRecordingAudioTranscoder CreateTranscoder(string ffmpegPath = "ffmpeg") =>
        new(Options.Create(new DvrOptions { FfmpegPath = ffmpegPath }), _logger);

    private static HttpContext CreateContext(out MemoryStream body)
    {
        body = new MemoryStream();
        var context = new DefaultHttpContext();
        context.Features.Set<IHttpResponseBodyFeature>(new StreamResponseBodyFeature(body));
        return context;
    }

    /// <summary>Serves a file the way Dispatcharr does, Range included, so ffmpeg can seek in it.</summary>
    private static RecordingSourceOpener OpenFile(string path) => (range, _) =>
    {
        var bytes = File.ReadAllBytes(path);
        var start = range is null ? 0 : (int)RangeHeaderValue.Parse(range).Ranges.Single().From!.Value;
        var response = new HttpResponseMessage(range is null ? HttpStatusCode.OK : HttpStatusCode.PartialContent)
        {
            Content = new ByteArrayContent(bytes, start, bytes.Length - start),
        };
        if (range is not null)
        {
            response.Content.Headers.ContentRange = new ContentRangeHeaderValue(start, bytes.Length - 1, bytes.Length);
        }

        return Task.FromResult<HttpResponseMessage?>(response);
    };

    /// <summary>Twelve seconds of H.264 with a keyframe every second.</summary>
    private async Task<string> GenerateAsync(string name, params string[] outputArguments)
    {
        var path = Path.Combine(_tempDir, name);
        await RunToolAsync(
            "ffmpeg",
            [
                "-hide_banner", "-loglevel", "error",
                "-f", "lavfi", "-i", "testsrc=size=320x180:rate=30",
                "-f", "lavfi", "-i", "sine=frequency=440:sample_rate=48000",
                "-t", "12", "-c:v", "libx264", "-preset", "ultrafast", "-g", "30", "-pix_fmt", "yuv420p",
                .. outputArguments,
                path,
            ]);
        return path;
    }

    private async Task<string> SaveAsync(MemoryStream body, string name)
    {
        var path = Path.Combine(_tempDir, name);
        await File.WriteAllBytesAsync(path, body.ToArray());
        return path;
    }

    private static async Task<double> StartTimeAsync(string path, string stream) =>
        double.Parse(await ProbeAsync(path, stream, "stream=start_time"), CultureInfo.InvariantCulture);

    /// <summary>First ffprobe line: an MPEG-TS stream is listed once per program and once overall.</summary>
    private static async Task<string> ProbeAsync(string path, string? stream, string entries)
    {
        string[] selection = stream is null ? [] : ["-select_streams", stream];
        var output = await RunToolAsync(
            "ffprobe",
            ["-v", "error", .. selection, "-show_entries", entries, "-of", "csv=p=0", path]);
        return output.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)[0];
    }

    private static async Task<string> RunToolAsync(string tool, IEnumerable<string> arguments)
    {
        using var process = Process.Start(new ProcessStartInfo(tool, arguments)
        {
            RedirectStandardOutput = true,
            UseShellExecute = false,
            CreateNoWindow = true,
        })!;
        var output = await process.StandardOutput.ReadToEndAsync();
        await process.WaitForExitAsync();
        Assert.Equal(0, process.ExitCode);
        return output;
    }

    /// <summary>
    /// Yields its bytes and then either hangs until cancelled, signalling first, or, without a
    /// signal, breaks like a dropped backend connection.
    /// </summary>
    private sealed class StallingStream(byte[] bytes, TaskCompletionSource? stalled) : MemoryStream(bytes)
    {
        // Not seekable, so HttpContent cannot work out a length and announce the end.
        public override bool CanSeek => false;

        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            var read = Read(buffer.Span);
            if (read > 0)
            {
                return read;
            }

            if (stalled is null)
            {
                throw new IOException("backend dropped the connection");
            }

            stalled.TrySetResult();
            await Task.Delay(Timeout.Infinite, cancellationToken);
            return 0;
        }
    }

    private sealed class CapturingLogger : ILogger<FfmpegRecordingAudioTranscoder>
    {
        public List<string> Messages { get; } = [];

        public IDisposable? BeginScope<TState>(TState state)
            where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(
            LogLevel logLevel,
            EventId eventId,
            TState state,
            Exception? exception,
            Func<TState, Exception?, string> formatter)
        {
            lock (Messages)
            {
                Messages.Add(formatter(state, exception));
            }
        }
    }
}
