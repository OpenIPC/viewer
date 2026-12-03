using System;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging;
using OpenIPC.Viewer.Core.Entities;
using OpenIPC.Viewer.Core.Nvr;
using OpenIPC.Viewer.Core.Platform;
using OpenIPC.Viewer.Core.Snapshots;

namespace OpenIPC.Viewer.Infrastructure.Nvr;

/// <summary>
/// Routes HTTP still/snapshot requests for OpenIPC NVR cameras through the NVR API
/// (<c>/preview?w=...</c> for low-cost grid stills, <c>/snapshot</c> for full-res),
/// falling back to the inner direct-to-camera frame source for all other cameras.
/// </summary>
public sealed class NvrSnapshotFrameSource : ISnapshotFrameSource
{
    private readonly ISnapshotFrameSource _inner;
    private readonly INvrClient _nvr;
    private readonly ISecretsStore _secrets;
    private readonly ILogger<NvrSnapshotFrameSource> _logger;

    public NvrSnapshotFrameSource(
        ISnapshotFrameSource inner,
        INvrClient nvr,
        ISecretsStore secrets,
        ILogger<NvrSnapshotFrameSource> logger)
    {
        _inner = inner;
        _nvr = nvr;
        _secrets = secrets;
        _logger = logger;
    }

    public bool Supports(Camera camera) =>
        NvrCameraTokens.TryParse(camera.OnvifProfileToken, out _) || _inner.Supports(camera);

    public async Task<byte[]?> GrabAsync(Camera camera, CancellationToken ct, int? maxWidth = null)
    {
        var nvrCameraId = await ResolveNvrCameraIdAsync(camera, ct).ConfigureAwait(false);
        if (nvrCameraId is null)
            return await _inner.GrabAsync(camera, ct, maxWidth).ConfigureAwait(false);

        try
        {
            if (maxWidth is > 0 and <= 640)
            {
                var preview = await _nvr.GetPreviewAsync(nvrCameraId, maxWidth.Value, ct).ConfigureAwait(false);
                if (preview.Length > 0)
                    return preview;
            }

            var snapshot = await _nvr.GetSnapshotAsync(nvrCameraId, ct).ConfigureAwait(false);
            return snapshot.Length > 0 ? snapshot : null;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger.LogDebug(ex, "OpenIPC NVR snapshot/preview grab failed for {Camera} ({NvrId})", camera.Name, nvrCameraId);
            return null;
        }
    }

    private async Task<string?> ResolveNvrCameraIdAsync(Camera camera, CancellationToken ct)
    {
        if (NvrCameraTokens.TryParse(camera.OnvifProfileToken, out var tokenId))
            return tokenId;

        var stored = await _secrets.GetAsync(NvrSecretKeys.NvrCameraId(camera.Id.ToString()), ct).ConfigureAwait(false);
        return string.IsNullOrWhiteSpace(stored) ? null : stored;
    }
}
