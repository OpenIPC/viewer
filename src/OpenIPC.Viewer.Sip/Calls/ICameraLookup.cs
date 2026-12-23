using System;
using System.Threading;
using System.Threading.Tasks;
using OpenIPC.Viewer.Core.Entities;
using OpenIPC.Viewer.Core.Services;

namespace OpenIPC.Viewer.Sip.Calls;

// Everything a call needs to know about a camera. Flattened on purpose: the
// call path has no business carrying the whole Camera entity around, and this
// keeps CallManager testable without standing up the host's repositories.
public sealed record CameraCallTarget(string Name, Uri Rtsp, string? Username, string? Password);

public interface ICameraLookup
{
    Task<CameraCallTarget?> GetAsync(Guid cameraId, CancellationToken ct);
}

// Fallback for a head that composes no camera directory (a bare or test host).
// The gateway then still registers phones and answers OPTIONS; calls simply find
// no camera and are answered 404 instead of the whole plugin failing to start.
public sealed class NullCameraLookup : ICameraLookup
{
    public Task<CameraCallTarget?> GetAsync(Guid cameraId, CancellationToken ct) =>
        Task.FromResult<CameraCallTarget?>(null);
}

// The real one: the host's camera directory, which already merges the database,
// the secrets store and the access-config filtering.
public sealed class CameraDirectoryLookup : ICameraLookup
{
    private readonly CameraDirectoryService _cameras;
    private readonly bool _preferSubStream;

    public CameraDirectoryLookup(CameraDirectoryService cameras, bool preferSubStream)
    {
        _cameras = cameras;
        _preferSubStream = preferSubStream;
    }

    public async Task<CameraCallTarget?> GetAsync(Guid cameraId, CancellationToken ct)
    {
        var camera = await _cameras.GetAsync(new CameraId(cameraId), ct).ConfigureAwait(false);
        if (camera is null)
        {
            return null;
        }

        var credentials = await _cameras.GetCredentialsAsync(camera.Id, ct).ConfigureAwait(false);

        // Sub-stream by default: a phone screen does not need the main stream,
        // and the sub-stream is the one more likely to be H.264 rather than H.265.
        var rtsp = _preferSubStream ? camera.RtspSubUri ?? camera.RtspMainUri : camera.RtspMainUri;

        return new CameraCallTarget(camera.Name, rtsp, credentials?.Username, credentials?.Password);
    }
}
