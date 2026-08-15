using System;
using System.Diagnostics;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging;

namespace OpenIPC.Viewer.Sip.Calls;

// Runs the ffmpeg legs that pull the camera and push RTP into the call. One
// process per direction of media (see FfmpegArgs for why), both disposable
// together with the call.
public sealed class CameraMediaBridge : IAsyncDisposable
{
    private readonly string _ffmpegPath;
    private readonly ILogger _log;
    private Process? _video;
    private Process? _audio;

    public CameraMediaBridge(string? ffmpegPathOverride, ILogger log)
    {
        _ffmpegPath = string.IsNullOrWhiteSpace(ffmpegPathOverride) ? ResolveDefault() : ffmpegPathOverride;
        _log = log;
    }

    public void Start(string rtspUrl, NegotiatedMedia media, int localVideoPort, int audioRelayLoopbackPort)
    {
        ArgumentNullException.ThrowIfNull(media);

        if (media.HasVideo)
        {
            _video = Spawn(
                FfmpegArgs.BuildVideo(rtspUrl, media.RemoteAddress, media.RemoteVideoPort, localVideoPort),
                "video");
        }

        _audio = Spawn(FfmpegArgs.BuildAudio(rtspUrl, audioRelayLoopbackPort, media.ALaw), "audio");
    }

    private Process Spawn(string arguments, string leg)
    {
        var process = new Process
        {
            StartInfo = new ProcessStartInfo(_ffmpegPath, arguments)
            {
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardError = true,
                RedirectStandardInput = true,
            },
            EnableRaisingEvents = true,
        };

        // ffmpeg says everything on stderr. At warning level it is quiet unless
        // something is actually wrong, which is exactly what we want in a log
        // shared with the rest of the app.
        process.ErrorDataReceived += (_, e) =>
        {
            if (!string.IsNullOrWhiteSpace(e.Data))
            {
                _log.LogWarning("SIP media {Leg}: {Message}", leg, e.Data);
            }
        };

        process.Exited += (_, _) =>
        {
            // A camera without a microphone kills the audio leg immediately;
            // that is expected and must not read as a broken call.
            _log.LogDebug("SIP media {Leg} ended with code {Code}", leg, SafeExitCode(process));
        };

        process.Start();
        process.BeginErrorReadLine();
        _log.LogInformation("SIP media {Leg} started (pid {Pid})", leg, process.Id);
        return process;
    }

    private static int? SafeExitCode(Process process)
    {
        try
        {
            return process.ExitCode;
        }
        catch (InvalidOperationException)
        {
            return null;
        }
    }

    // Same resolution order as the recorder: the binary we ship, then PATH.
    private static string ResolveDefault()
    {
        var rid = OperatingSystem.IsWindows() ? "win-x64"
            : OperatingSystem.IsLinux() ? "linux-x64"
            : OperatingSystem.IsMacOS() ? "osx-x64"
            : null;

        if (rid is not null)
        {
            var exe = OperatingSystem.IsWindows() ? "ffmpeg.exe" : "ffmpeg";
            var bundled = Path.Combine(AppContext.BaseDirectory, "runtimes", rid, "native", exe);
            if (File.Exists(bundled))
            {
                return bundled;
            }
        }

        return "ffmpeg";
    }

    public async ValueTask DisposeAsync()
    {
        foreach (var process in new[] { _video, _audio })
        {
            if (process is null)
            {
                continue;
            }

            try
            {
                if (!process.HasExited)
                {
                    // ffmpeg exits cleanly on 'q' but only when it owns a
                    // console; killing the tree is what actually works headless.
                    process.Kill(entireProcessTree: true);
                    await process.WaitForExitAsync(new CancellationTokenSource(TimeSpan.FromSeconds(3)).Token)
                        .ConfigureAwait(false);
                }
            }
            catch (Exception ex) when (ex is InvalidOperationException or OperationCanceledException or SystemException)
            {
                _log.LogDebug(ex, "SIP media process teardown");
            }
            finally
            {
                process.Dispose();
            }
        }

        _video = null;
        _audio = null;
    }
}
