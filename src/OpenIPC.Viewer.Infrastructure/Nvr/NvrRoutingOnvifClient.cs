using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using OpenIPC.Viewer.Core.Nvr;
using OpenIPC.Viewer.Core.Onvif;

namespace OpenIPC.Viewer.Infrastructure.Nvr;

/// <summary>
/// Decorates <see cref="IOnvifClient"/> to route PTZ operations for OpenIPC NVR cameras
/// (identified by <c>profileToken = "nvr:&lt;uuid&gt;"</c>) through <see cref="INvrClient"/>.
/// All non-NVR cameras pass straight through to the underlying ONVIF SOAP client.
/// </summary>
public sealed class NvrRoutingOnvifClient : IOnvifClient
{
    private static readonly PtzCapabilities NoPtzCapabilities = PtzCapabilities.ContinuousOnly with
    {
        SupportsContinuousPanTilt = false,
        SupportsContinuousZoom = false
    };

    private readonly IOnvifClient _inner;
    private readonly INvrClient _nvr;

    public NvrRoutingOnvifClient(IOnvifClient inner, INvrClient nvr)
    {
        _inner = inner;
        _nvr = nvr;
    }

    public Task<OnvifCapabilities> GetCapabilitiesAsync(OnvifEndpoint endpoint, CancellationToken ct) =>
        _inner.GetCapabilitiesAsync(endpoint, ct);

    public Task<OnvifDeviceInfo> GetDeviceInformationAsync(OnvifEndpoint endpoint, CancellationToken ct) =>
        _inner.GetDeviceInformationAsync(endpoint, ct);

    public Task<IReadOnlyList<MediaProfile>> GetProfilesAsync(OnvifEndpoint endpoint, CancellationToken ct) =>
        _inner.GetProfilesAsync(endpoint, ct);

    public Task<Uri> GetStreamUriAsync(OnvifEndpoint endpoint, string profileToken, CancellationToken ct) =>
        _inner.GetStreamUriAsync(endpoint, profileToken, ct);

    public Task<Uri?> GetSnapshotUriAsync(OnvifEndpoint endpoint, string profileToken, CancellationToken ct) =>
        _inner.GetSnapshotUriAsync(endpoint, profileToken, ct);

    public async Task ContinuousMoveAsync(
        OnvifEndpoint endpoint, string profileToken, PtzVelocity velocity, TimeSpan? timeout, CancellationToken ct)
    {
        if (!NvrCameraTokens.TryParse(profileToken, out var nvrId))
        {
            await _inner.ContinuousMoveAsync(endpoint, profileToken, velocity, timeout, ct).ConfigureAwait(false);
            return;
        }

        var durationMs = timeout.HasValue
            ? Math.Clamp((int)timeout.Value.TotalMilliseconds, 100, 5000)
            : 350;
        await _nvr.MovePtzAsync(nvrId, velocity.PanX, velocity.TiltY, velocity.Zoom, durationMs, ct).ConfigureAwait(false);
    }

    public Task StopPtzAsync(OnvifEndpoint endpoint, string profileToken, CancellationToken ct) =>
        NvrCameraTokens.TryParse(profileToken, out var nvrId)
            ? _nvr.StopPtzAsync(nvrId, ct)
            : _inner.StopPtzAsync(endpoint, profileToken, ct);

    public async Task<IReadOnlyList<PtzPreset>> GetPresetsAsync(
        OnvifEndpoint endpoint, string profileToken, CancellationToken ct)
    {
        if (!NvrCameraTokens.TryParse(profileToken, out var nvrId))
            return await _inner.GetPresetsAsync(endpoint, profileToken, ct).ConfigureAwait(false);

        var presets = await _nvr.GetPtzPresetsAsync(nvrId, ct).ConfigureAwait(false);
        var list = new List<PtzPreset>(presets.Count);
        foreach (var p in presets)
            list.Add(new PtzPreset(p.Token, p.Name));
        return list;
    }

    public Task GotoPresetAsync(OnvifEndpoint endpoint, string profileToken, string presetToken, CancellationToken ct) =>
        NvrCameraTokens.TryParse(profileToken, out var nvrId)
            ? _nvr.GotoPtzPresetAsync(nvrId, presetToken, ct)
            : _inner.GotoPresetAsync(endpoint, profileToken, presetToken, ct);

    public Task<string> SetPresetAsync(OnvifEndpoint endpoint, string profileToken, string name, CancellationToken ct) =>
        NvrCameraTokens.TryParse(profileToken, out _)
            ? throw new NotSupportedException("Creating PTZ presets is not supported by the OpenIPC NVR API.")
            : _inner.SetPresetAsync(endpoint, profileToken, name, ct);

    public Task RemovePresetAsync(OnvifEndpoint endpoint, string profileToken, string presetToken, CancellationToken ct) =>
        NvrCameraTokens.TryParse(profileToken, out _)
            ? throw new NotSupportedException("Removing PTZ presets is not supported by the OpenIPC NVR API.")
            : _inner.RemovePresetAsync(endpoint, profileToken, presetToken, ct);

    public async Task<PtzCapabilities> GetPtzCapabilitiesAsync(
        OnvifEndpoint endpoint, string profileToken, CancellationToken ct)
    {
        if (!NvrCameraTokens.TryParse(profileToken, out var nvrId))
            return await _inner.GetPtzCapabilitiesAsync(endpoint, profileToken, ct).ConfigureAwait(false);

        var status = await _nvr.GetPtzStatusAsync(nvrId, ct).ConfigureAwait(false);
        return status.SupportsPtz ? PtzCapabilities.ContinuousOnly : NoPtzCapabilities;
    }

    public async Task RelativeMoveAsync(
        OnvifEndpoint endpoint, string profileToken, PtzVelocity step, float speed, CancellationToken ct)
    {
        if (!NvrCameraTokens.TryParse(profileToken, out var nvrId))
        {
            await _inner.RelativeMoveAsync(endpoint, profileToken, step, speed, ct).ConfigureAwait(false);
            return;
        }

        await _nvr.MovePtzAsync(
            nvrId,
            step.PanX * speed,
            step.TiltY * speed,
            step.Zoom * speed,
            durationMs: 350,
            ct).ConfigureAwait(false);
    }

    public async Task<PtzStatus> GetPtzStatusAsync(OnvifEndpoint endpoint, string profileToken, CancellationToken ct)
    {
        if (!NvrCameraTokens.TryParse(profileToken, out var nvrId))
            return await _inner.GetPtzStatusAsync(endpoint, profileToken, ct).ConfigureAwait(false);

        var status = await _nvr.GetPtzStatusAsync(nvrId, ct).ConfigureAwait(false);
        return new PtzStatus(
            Pan: (float)status.Pan,
            Tilt: (float)status.Tilt,
            Zoom: (float)status.Zoom,
            PanTilt: PtzMoveState.Unknown,
            ZoomState: PtzMoveState.Unknown,
            UtcTime: DateTime.UtcNow);
    }

    public Task GotoHomeAsync(OnvifEndpoint endpoint, string profileToken, float speed, CancellationToken ct) =>
        NvrCameraTokens.TryParse(profileToken, out _)
            ? throw new NotSupportedException("PTZ Home is not supported by the OpenIPC NVR API.")
            : _inner.GotoHomeAsync(endpoint, profileToken, speed, ct);

    public Task SetHomeAsync(OnvifEndpoint endpoint, string profileToken, CancellationToken ct) =>
        NvrCameraTokens.TryParse(profileToken, out _)
            ? throw new NotSupportedException("Setting PTZ Home is not supported by the OpenIPC NVR API.")
            : _inner.SetHomeAsync(endpoint, profileToken, ct);
}
