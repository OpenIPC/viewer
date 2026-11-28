using System;
using System.Threading;
using System.Threading.Tasks;
using OpenIPC.Viewer.Core.Entities;

namespace OpenIPC.Viewer.Core.Timelapse;

/// <summary>
/// No-op fallback registered on heads without ffmpeg (mobile) so the interface
/// always resolves. <see cref="IsSupported"/> is false → the UI hides timelapse
/// controls. The desktop head overrides this with the real ffmpeg service.
/// </summary>
public sealed class NullTimelapseService : ITimelapseService
{
    public bool IsSupported => false;
    public bool IsCapturing(CameraId id) => false;
    public int FrameCount(CameraId id) => 0;
    public void StartCapture(Camera camera, int intervalSeconds) { }
    public Task StopCaptureAsync(CameraId id) => Task.CompletedTask;
    public Task AssembleAsync(CameraId id, int outputFps, string destinationPath, IProgress<double>? progress, CancellationToken ct) =>
        Task.CompletedTask;
    public event Action? Changed { add { } remove { } }
}
