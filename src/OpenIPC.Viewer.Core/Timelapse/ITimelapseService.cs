using System;
using System.Threading;
using System.Threading.Tasks;
using OpenIPC.Viewer.Core.Entities;

namespace OpenIPC.Viewer.Core.Timelapse;

/// <summary>
/// Private (product) timelapse: periodically grabs a still for a camera and
/// archives it to disk, then assembles the archived frames into an MP4 via
/// ffmpeg. Independent of the grid "stills" display — it grabs its own frames on
/// its own interval so a timelapse keeps recording whether or not the tile is
/// shown. Capture state is in-memory (a run ends on app exit); the frames on
/// disk persist and can be assembled at any time.
/// </summary>
public interface ITimelapseService
{
    /// <summary>False on heads without ffmpeg (mobile) / in builds without the
    /// feature — the UI hides the timelapse controls then.</summary>
    bool IsSupported { get; }

    bool IsCapturing(CameraId id);

    /// <summary>Number of frames archived on disk for the camera.</summary>
    int FrameCount(CameraId id);

    /// <summary>Begins periodic capture (no-op if already running for the camera).</summary>
    void StartCapture(Camera camera, int intervalSeconds);

    Task StopCaptureAsync(CameraId id);

    /// <summary>
    /// Assembles the camera's archived frames (chronological) into an MP4 at
    /// <paramref name="outputFps"/> playback rate, written to
    /// <paramref name="destinationPath"/>.
    /// </summary>
    Task AssembleAsync(CameraId id, int outputFps, string destinationPath, IProgress<double>? progress, CancellationToken ct);

    /// <summary>Raised (on a background thread) when capture state or frame count changes.</summary>
    event Action? Changed;
}
