using System;
using System.Threading;
using System.Threading.Tasks;
using Avalonia.Threading;
using CommunityToolkit.Mvvm.Messaging;
using Microsoft.Extensions.Logging;
using OpenIPC.Viewer.App.Messages;
using OpenIPC.Viewer.Core.Entities;
using OpenIPC.Viewer.Core.Majestic;
using OpenIPC.Viewer.Core.Onvif;
using OpenIPC.Viewer.Core.RemoteAccess;
using OpenIPC.Viewer.Core.Services;
using OpenIPC.Viewer.Core.Streq;

namespace OpenIPC.Viewer.App.Services;

/// <summary>
/// What the editor's "Connect" learns about a camera — ONVIF profile and PTZ, whether it runs
/// Majestic — learned instead through the cloud tunnel, for a camera that has no address of its own.
/// </summary>
/// <remarks>
/// "Connect" dials the address in the form, and a camera imported from the cloud has only a
/// placeholder there, so for it the probe could never succeed and PTZ stayed hidden for good. This
/// runs after its login is saved: that is the moment the tunnel has something to authenticate with.
/// </remarks>
public sealed class CloudCameraProbe
{
    private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(15);

    private readonly ICameraEndpoints _endpoints;
    private readonly OnvifProbeService _onvif;
    private readonly IMajesticClient _majestic;
    private readonly CameraDirectoryService _directory;
    private readonly ILogger<CloudCameraProbe> _logger;

    public CloudCameraProbe(
        ICameraEndpoints endpoints,
        OnvifProbeService onvif,
        IMajesticClient majestic,
        CameraDirectoryService directory,
        ILogger<CloudCameraProbe> logger)
    {
        _endpoints = endpoints;
        _onvif = onvif;
        _majestic = majestic;
        _directory = directory;
        _logger = logger;
    }

    /// <summary>
    /// Probes in the background and tells the lists to reload when anything was learned. A camera
    /// that is not cloud-only, or has no login yet, is left alone.
    /// </summary>
    public void Start(Camera camera, CameraCredentials? credentials)
    {
        if (credentials is null || !CloudCameraAddress.IsCloudOnly(camera.Host))
            return;
        _ = RunAsync(camera, credentials);
    }

    private async Task RunAsync(Camera camera, CameraCredentials credentials)
    {
        using var cts = new CancellationTokenSource(Timeout);
        var onvif = ProbeOnvifAsync(camera, credentials, cts.Token);
        var majestic = ProbeMajesticAsync(camera, cts.Token);
        var learned = await onvif.ConfigureAwait(false) | await majestic.ConfigureAwait(false);
        if (learned)
            Dispatcher.UIThread.Post(() => WeakReferenceMessenger.Default.Send(new ConfigImportedMessage()));
    }

    private async Task<bool> ProbeOnvifAsync(Camera camera, CameraCredentials credentials, CancellationToken ct)
    {
        try
        {
            var at = await _endpoints.ResolveAsync(camera, TunnelService.Onvif, ct).ConfigureAwait(false);
            // No tunnel came back: the resolver answers with the camera's own address, which for this
            // camera is the placeholder, and there is nothing to ask.
            if (CloudCameraAddress.IsCloudOnly(at.Host))
                return false;

            var probe = await _onvif
                .ProbeAsync(OnvifEndpoint.FromHost(at.Host, at.Port, credentials), ct)
                .ConfigureAwait(false);
            await _directory.SaveOnvifMetadataAsync(camera.Id, probe, ct).ConfigureAwait(false);
            _logger.LogInformation("ONVIF found on cloud camera {Camera} through the tunnel (PTZ: {Ptz}).", camera.Id, probe.HasPtz);
            return true;
        }
        catch (Exception ex)
        {
            // A camera without ONVIF, or with ONVIF behind a different login, is an ordinary camera
            // without PTZ — nothing to show anyone.
            _logger.LogInformation(ex, "No ONVIF through the tunnel for cloud camera {Camera}.", camera.Id);
            return false;
        }
    }

    private async Task<bool> ProbeMajesticAsync(Camera camera, CancellationToken ct)
    {
        try
        {
            var at = await _endpoints.ResolveAsync(camera, TunnelService.Http, ct).ConfigureAwait(false);
            if (CloudCameraAddress.IsCloudOnly(at.Host))
                return false;
            if (!await _majestic.PingAsync(new MajesticEndpoint(at.Host, at.Port, null), ct).ConfigureAwait(false))
                return false;
            await _directory.SetIsMajesticAsync(camera.Id, true, ct).ConfigureAwait(false);
            return true;
        }
        catch (Exception ex)
        {
            _logger.LogInformation(ex, "No Majestic through the tunnel for cloud camera {Camera}.", camera.Id);
            return false;
        }
    }
}
