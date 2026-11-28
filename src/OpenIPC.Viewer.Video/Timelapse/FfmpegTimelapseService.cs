using System;
using System.Collections.Concurrent;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging;
using OpenIPC.Viewer.Core.Entities;
using OpenIPC.Viewer.Core.Platform;
using OpenIPC.Viewer.Core.Snapshots;
using OpenIPC.Viewer.Core.Timelapse;
using OpenIPC.Viewer.Video.Pipeline;

namespace OpenIPC.Viewer.Video.Timelapse;

/// <summary>
/// Archives stills to <c>AppData/timelapse/&lt;cameraId&gt;/</c> on an interval
/// (via <see cref="ISnapshotFrameSource"/>) and stitches them into an MP4 with
/// ffmpeg — same subprocess/path strategy as the clip exporter. Timestamped
/// filenames sort chronologically, so assembly is a concat of the sorted frames.
/// </summary>
public sealed class FfmpegTimelapseService : ITimelapseService
{
    private readonly ISnapshotFrameSource _frameSource;
    private readonly IFileSystem _fs;
    private readonly ILogger<FfmpegTimelapseService> _logger;
    private readonly string _ffmpegPath;

    private sealed record Capture(CancellationTokenSource Cts, Task Loop);
    private readonly ConcurrentDictionary<CameraId, Capture> _captures = new();

    public event Action? Changed;

    public FfmpegTimelapseService(
        ISnapshotFrameSource frameSource,
        IFileSystem fs,
        ILoggerFactory loggerFactory,
        string? ffmpegPathOverride = null)
    {
        _frameSource = frameSource;
        _fs = fs;
        _logger = loggerFactory.CreateLogger<FfmpegTimelapseService>();
        _ffmpegPath = !string.IsNullOrWhiteSpace(ffmpegPathOverride) ? ffmpegPathOverride! : ResolveDefaultFfmpeg();
    }

    public bool IsSupported => true;

    public bool IsCapturing(CameraId id) => _captures.ContainsKey(id);

    public int FrameCount(CameraId id)
    {
        var dir = FramesDir(id);
        return Directory.Exists(dir) ? Directory.EnumerateFiles(dir, "*.jpg").Count() : 0;
    }

    public void StartCapture(Camera camera, int intervalSeconds)
    {
        var cts = new CancellationTokenSource();
        var capture = new Capture(cts, Task.Run(() => CaptureLoopAsync(camera, Math.Max(1, intervalSeconds), cts.Token)));
        if (!_captures.TryAdd(camera.Id, capture))
        {
            cts.Cancel();
            cts.Dispose();
            return; // already running
        }
        Changed?.Invoke();
    }

    public async Task StopCaptureAsync(CameraId id)
    {
        if (!_captures.TryRemove(id, out var capture))
            return;
        capture.Cts.Cancel();
        try { await capture.Loop.ConfigureAwait(false); }
        catch (Exception ex) { _logger.LogDebug(ex, "Timelapse loop ended with error for {Camera}", id); }
        capture.Cts.Dispose();
        Changed?.Invoke();
    }

    private async Task CaptureLoopAsync(Camera camera, int intervalSeconds, CancellationToken ct)
    {
        var dir = FramesDir(camera.Id);
        Directory.CreateDirectory(dir);
        var interval = TimeSpan.FromSeconds(intervalSeconds);

        while (!ct.IsCancellationRequested)
        {
            try
            {
                var bytes = await _frameSource.GrabAsync(camera, ct).ConfigureAwait(false);
                if (bytes is { Length: > 0 })
                {
                    // Sortable, collision-free timestamp (UTC, ms). Sorting these
                    // names == chronological order for assembly.
                    var name = DateTime.UtcNow.ToString("yyyyMMdd_HHmmss_fff", CultureInfo.InvariantCulture) + ".jpg";
                    await File.WriteAllBytesAsync(Path.Combine(dir, name), bytes, ct).ConfigureAwait(false);
                    Changed?.Invoke();
                }
            }
            catch (OperationCanceledException) { break; }
            catch (Exception ex)
            {
                _logger.LogDebug(ex, "Timelapse frame grab failed for {Camera}", camera.Name);
            }

            try { await Task.Delay(interval, ct).ConfigureAwait(false); }
            catch (OperationCanceledException) { break; }
        }
    }

    public async Task AssembleAsync(CameraId id, int outputFps, string destinationPath, IProgress<double>? progress, CancellationToken ct)
    {
        var dir = FramesDir(id);
        var frames = Directory.Exists(dir)
            ? Directory.EnumerateFiles(dir, "*.jpg").OrderBy(f => f, StringComparer.Ordinal).ToList()
            : new System.Collections.Generic.List<string>();
        if (frames.Count == 0)
            throw new InvalidOperationException("No timelapse frames to assemble for this camera.");

        var fps = Math.Clamp(outputFps, 1, 60);
        var perFrame = (1.0 / fps).ToString("0.####", CultureInfo.InvariantCulture);

        // concat demuxer list — path with forward slashes so it parses on Windows.
        var listPath = Path.Combine(dir, "_concat.txt");
        using (var w = new StreamWriter(listPath, append: false))
        {
            foreach (var f in frames)
            {
                await w.WriteLineAsync($"file '{f.Replace('\\', '/')}'").ConfigureAwait(false);
                await w.WriteLineAsync($"duration {perFrame}").ConfigureAwait(false);
            }
            // concat quirk: the last image needs a trailing `file` to be shown.
            await w.WriteLineAsync($"file '{frames[^1].Replace('\\', '/')}'").ConfigureAwait(false);
        }

        Directory.CreateDirectory(Path.GetDirectoryName(destinationPath)!);

        var psi = new ProcessStartInfo(_ffmpegPath)
        {
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true,
        };
        foreach (var a in new[]
        {
            "-hide_banner", "-y",
            "-f", "concat", "-safe", "0", "-i", listPath,
            "-vsync", "vfr",
            "-c:v", "libx264", "-pix_fmt", "yuv420p",
            "-movflags", "+faststart",
            destinationPath,
        })
            psi.ArgumentList.Add(a);

        var proc = Process.Start(psi)
            ?? throw new InvalidOperationException("Failed to launch ffmpeg (check PATH)");

        var total = frames.Count;
        var stderr = Task.Run(async () =>
        {
            string? line;
            var seen = 0;
            while ((line = await proc.StandardError.ReadLineAsync().ConfigureAwait(false)) is not null)
            {
                if (line.Contains("frame=", StringComparison.Ordinal))
                {
                    seen++;
                    progress?.Report(Math.Clamp((double)seen / Math.Max(1, total), 0, 1));
                }
            }
        }, ct);

        await proc.WaitForExitAsync(ct).ConfigureAwait(false);
        await stderr.ConfigureAwait(false);
        try { File.Delete(listPath); } catch { /* best-effort cleanup */ }

        if (proc.ExitCode != 0)
            throw new InvalidOperationException($"ffmpeg exited with code {proc.ExitCode} assembling the timelapse.");
        progress?.Report(1.0);
    }

    private string FramesDir(CameraId id) =>
        Path.Combine(_fs.AppDataDir.FullName, "timelapse", id.ToString());

    private static string ResolveDefaultFfmpeg()
    {
        var (rid, exe) = RuntimeIds.Current();
        if (rid is not null)
        {
            var bundled = Path.Combine(AppContext.BaseDirectory, "runtimes", rid, "native", exe);
            if (File.Exists(bundled)) return bundled;
        }
        return "ffmpeg";
    }
}
