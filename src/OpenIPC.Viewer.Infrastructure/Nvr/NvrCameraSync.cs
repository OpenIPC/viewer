using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging;
using OpenIPC.Viewer.Core.Entities;
using OpenIPC.Viewer.Core.Nvr;
using OpenIPC.Viewer.Core.Persistence;
using OpenIPC.Viewer.Core.Platform;
using OpenIPC.Viewer.Core.Services;

namespace OpenIPC.Viewer.Infrastructure.Nvr;

/// <summary>
/// Synchronizes cameras from a configured OpenIPC NVR server into the local
/// camera repository using NVR's proxied <c>client-stream</c> RTSP endpoints.
/// Only cameras imported by this service are modified or removed.
/// </summary>
public sealed class NvrCameraSync : INvrCameraSync
{
    private readonly INvrClient _nvr;
    private readonly ICameraRepository _cameras;
    private readonly CameraDirectoryService _directory;
    private readonly ISecretsStore _secrets;
    private readonly ILogger<NvrCameraSync> _logger;
    private readonly SemaphoreSlim _gate = new(1, 1);

    public NvrCameraSync(
        INvrClient nvr,
        ICameraRepository cameras,
        CameraDirectoryService directory,
        ISecretsStore secrets,
        ILogger<NvrCameraSync> logger)
    {
        _nvr = nvr;
        _cameras = cameras;
        _directory = directory;
        _secrets = secrets;
        _logger = logger;
    }

    public async Task<NvrCameraSyncResult> SyncAsync(CancellationToken ct)
    {
        await _gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            var serverUrl = NvrClient.NormalizeBaseUrl(
                await _secrets.GetAsync(NvrSecretKeys.ServerUrl, ct).ConfigureAwait(false) ?? string.Empty);
            var apiKey = await _secrets.GetAsync(NvrSecretKeys.ApiKey, ct).ConfigureAwait(false);
            var username = await _secrets.GetAsync(NvrSecretKeys.Username, ct).ConfigureAwait(false);
            if (serverUrl.Length == 0 || (string.IsNullOrWhiteSpace(apiKey) && string.IsNullOrWhiteSpace(username)))
                return NvrCameraSyncResult.None;

            IReadOnlyList<NvrCamera> remoteCameras;
            try
            {
                remoteCameras = await _nvr.GetCamerasAsync(ct).ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                _logger.LogInformation(ex, "OpenIPC NVR camera sync skipped: could not list cameras.");
                return NvrCameraSyncResult.Failed(ex.Message);
            }

            var fallbackHost = TryExtractHost(serverUrl);
            var playable = new Dictionary<string, (NvrCamera Camera, ResolvedStream Stream)>(StringComparer.Ordinal);
            var confirmedNoChannel = new HashSet<string>(StringComparer.Ordinal);
            var transientErrors = new HashSet<string>(StringComparer.Ordinal);

            // Newer OpenIPC NVR servers return inline `stream` objects when queried with ?streams=1.
            // If at least one camera carries `stream`, the server supports it and any camera without
            // `stream` genuinely has no external RTSP channel (zero per-camera requests).
            // Otherwise fall back to per-camera /client-stream for older servers.
            var hasInlineStreams = remoteCameras.Any(c => c.Stream is not null);
            if (hasInlineStreams)
            {
                foreach (var cam in remoteCameras)
                {
                    if (cam.Stream is null)
                    {
                        confirmedNoChannel.Add(cam.Id);
                        continue;
                    }

                    var resolved = TryResolveInlineStream(cam.Stream, fallbackHost);
                    if (resolved is null)
                    {
                        confirmedNoChannel.Add(cam.Id);
                        continue;
                    }
                    playable[cam.Id] = (cam, resolved);
                }
            }
            else
            {
                foreach (var cam in remoteCameras)
                {
                    try
                    {
                        var stream = await _nvr.GetClientStreamAsync(cam.Id, ct).ConfigureAwait(false);
                        if (stream is null)
                        {
                            confirmedNoChannel.Add(cam.Id);
                            continue;
                        }
                        var resolved = TryResolveClientStream(stream, fallbackHost);
                        if (resolved is null)
                        {
                            confirmedNoChannel.Add(cam.Id);
                            continue;
                        }
                        playable[cam.Id] = (cam, resolved);
                    }
                    catch (Exception ex) when (ex is not OperationCanceledException)
                    {
                        transientErrors.Add(cam.Id);
                        _logger.LogWarning(ex, "OpenIPC NVR client-stream failed for camera {CameraId} ({Name}).", cam.Id, cam.Name);
                    }
                }
            }
            var skippedNoChannel = confirmedNoChannel.Count;

            var localBindings = await ReadBindingsAsync(ct).ConfigureAwait(false);
            var localByNvrId = new Dictionary<string, LocalBinding>(StringComparer.Ordinal);
            foreach (var binding in localBindings)
                localByNvrId[binding.NvrCameraId] = binding;

            var added = 0;
            var updated = 0;
            foreach (var (nvrCam, stream) in playable.Values)
            {
                if (!localByNvrId.TryGetValue(nvrCam.Id, out var existing))
                {
                    await ImportAsync(nvrCam, stream.Host, stream.MainUri, stream.SubUri, stream.Credentials, ct).ConfigureAwait(false);
                    added++;
                }
                else if (existing.Imported)
                {
                    if (await SyncExistingAsync(existing.Camera, nvrCam, stream.Host, stream.MainUri, stream.SubUri, stream.Credentials, ct).ConfigureAwait(false))
                        updated++;
                }
            }

            var removed = 0;
            var remoteIds = new HashSet<string>(remoteCameras.Select(c => c.Id), StringComparer.Ordinal);
            foreach (var binding in localBindings)
            {
                if (!binding.Imported)
                    continue;
                // Remove when the camera was deleted from NVR or its external RTSP channel
                // was confirmed removed (409), while retaining it on transient API/network errors.
                if (!playable.ContainsKey(binding.NvrCameraId)
                    && !transientErrors.Contains(binding.NvrCameraId)
                    && (!remoteIds.Contains(binding.NvrCameraId) || confirmedNoChannel.Contains(binding.NvrCameraId)))
                {
                    await RemoveAsync(binding.Camera, ct).ConfigureAwait(false);
                    removed++;
                }
            }

            if (added > 0 || updated > 0 || removed > 0 || skippedNoChannel > 0)
            {
                _logger.LogInformation(
                    "OpenIPC NVR sync: {Added} added, {Updated} updated, {Removed} removed, {Skipped} without external RTSP channel.",
                    added, updated, removed, skippedNoChannel);
            }

            return new NvrCameraSyncResult(added, updated, removed, skippedNoChannel, playable.Count);
        }
        finally
        {
            _gate.Release();
        }
    }

    public async Task<int> RemoveImportedAsync(CancellationToken ct)
    {
        await _gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            var removed = 0;
            foreach (var binding in await ReadBindingsAsync(ct).ConfigureAwait(false))
            {
                if (!binding.Imported)
                    continue;
                await RemoveAsync(binding.Camera, ct).ConfigureAwait(false);
                removed++;
            }
            return removed;
        }
        finally
        {
            _gate.Release();
        }
    }

    private async Task ImportAsync(
        NvrCamera nvrCam,
        string host,
        Uri mainUri,
        Uri? subUri,
        CameraCredentials? creds,
        CancellationToken ct)
    {
        var req = new NewCameraRequest(
            Name: nvrCam.Name,
            Host: host,
            HttpPort: 80,
            OnvifPort: null,
            RtspMainUri: mainUri,
            RtspSubUri: subUri,
            Credentials: creds);

        var id = await _directory.AddAsync(req, ct).ConfigureAwait(false);
        var added = await _cameras.GetAsync(id, ct).ConfigureAwait(false);
        var profileToken = NvrCameraTokens.Format(nvrCam.Id);
        if (added is not null)
        {
            await _cameras.UpdateAsync(
                added with
                {
                    OnvifProfileToken = profileToken,
                    HasPtz = nvrCam.HasPtz,
                    FirmwareVersion = nvrCam.Firmware,
                    UpdatedAt = DateTime.UtcNow
                },
                ct).ConfigureAwait(false);
        }

        var idStr = id.ToString();
        await _secrets.SetAsync(NvrSecretKeys.NvrCameraId(idStr), nvrCam.Id, ct).ConfigureAwait(false);
        await _secrets.SetAsync(NvrSecretKeys.NvrImported(idStr), "1", ct).ConfigureAwait(false);
        await _secrets.SetAsync(NvrSecretKeys.NvrName(idStr), nvrCam.Name, ct).ConfigureAwait(false);
    }

    private async Task<bool> SyncExistingAsync(
        Camera local,
        NvrCamera nvrCam,
        string host,
        Uri mainUri,
        Uri? subUri,
        CameraCredentials? creds,
        CancellationToken ct)
    {
        var idStr = local.Id.ToString();
        var nameKey = NvrSecretKeys.NvrName(idStr);
        var lastSyncedName = await _secrets.GetAsync(nameKey, ct).ConfigureAwait(false);

        // Follow remote renames only while the camera still carries the name we last gave it.
        var targetName = lastSyncedName is null || string.Equals(local.Name, lastSyncedName, StringComparison.Ordinal)
            ? nvrCam.Name
            : local.Name;

        var needsCredentialClear = creds is null
            && (local.UsernameRef is not null || local.PasswordRef is not null);

        var profileToken = NvrCameraTokens.Format(nvrCam.Id);
        var changed = !string.Equals(local.Name, targetName, StringComparison.Ordinal)
            || !string.Equals(local.Host, host, StringComparison.OrdinalIgnoreCase)
            || !Uri.Equals(local.RtspMainUri, mainUri)
            || !Uri.Equals(local.RtspSubUri, subUri)
            || !string.Equals(local.OnvifProfileToken, profileToken, StringComparison.Ordinal)
            || local.HasPtz != nvrCam.HasPtz
            || !string.Equals(local.FirmwareVersion, nvrCam.Firmware, StringComparison.Ordinal)
            || needsCredentialClear;

        if (changed)
        {
            await _directory.UpdateAsync(
                local.Id,
                new UpdateCameraRequest(
                    Name: targetName,
                    Host: host,
                    HttpPort: local.HttpPort,
                    OnvifPort: local.OnvifPort,
                    RtspMainUri: mainUri,
                    RtspSubUri: subUri,
                    Credentials: creds,
                    GroupId: local.GroupId,
                    StreamQualityOverride: local.StreamQualityOverride,
                    SshPort: local.SshPort,
                    Analytics: local.Analytics),
                ct).ConfigureAwait(false);

            if (needsCredentialClear)
                await _directory.ClearCredentialsAsync(local.Id, ct).ConfigureAwait(false);

            var refreshed = await _cameras.GetAsync(local.Id, ct).ConfigureAwait(false);
            if (refreshed is not null
                && (!string.Equals(refreshed.OnvifProfileToken, profileToken, StringComparison.Ordinal)
                    || refreshed.HasPtz != nvrCam.HasPtz
                    || !string.Equals(refreshed.FirmwareVersion, nvrCam.Firmware, StringComparison.Ordinal)))
            {
                await _cameras.UpdateAsync(
                    refreshed with
                    {
                        OnvifProfileToken = profileToken,
                        HasPtz = nvrCam.HasPtz,
                        FirmwareVersion = nvrCam.Firmware,
                        UpdatedAt = DateTime.UtcNow
                    },
                    ct).ConfigureAwait(false);
            }
        }
        else if (creds is not null)
        {
            // Keep rotated external RTSP credentials fresh even if the URI stayed the same.
            await _directory.UpdateAsync(
                local.Id,
                new UpdateCameraRequest(
                    Name: local.Name,
                    Host: local.Host,
                    HttpPort: local.HttpPort,
                    OnvifPort: local.OnvifPort,
                    RtspMainUri: local.RtspMainUri,
                    RtspSubUri: local.RtspSubUri,
                    Credentials: creds,
                    GroupId: local.GroupId,
                    StreamQualityOverride: local.StreamQualityOverride,
                    SshPort: local.SshPort,
                    Analytics: local.Analytics),
                ct).ConfigureAwait(false);
        }

        if (!string.Equals(lastSyncedName, nvrCam.Name, StringComparison.Ordinal))
            await _secrets.SetAsync(nameKey, nvrCam.Name, ct).ConfigureAwait(false);

        return changed;
    }

    private async Task RemoveAsync(Camera camera, CancellationToken ct)
    {
        var idStr = camera.Id.ToString();
        await _directory.RemoveAsync(camera.Id, ct).ConfigureAwait(false);
        await _secrets.RemoveAsync(NvrSecretKeys.NvrCameraId(idStr), ct).ConfigureAwait(false);
        await _secrets.RemoveAsync(NvrSecretKeys.NvrImported(idStr), ct).ConfigureAwait(false);
        await _secrets.RemoveAsync(NvrSecretKeys.NvrName(idStr), ct).ConfigureAwait(false);
    }

    private async Task<List<LocalBinding>> ReadBindingsAsync(CancellationToken ct)
    {
        var all = await _cameras.GetAllAsync(ct).ConfigureAwait(false);
        var list = new List<LocalBinding>();
        foreach (var cam in all)
        {
            var idStr = cam.Id.ToString();
            var nvrId = await _secrets.GetAsync(NvrSecretKeys.NvrCameraId(idStr), ct).ConfigureAwait(false);
            if (string.IsNullOrWhiteSpace(nvrId))
                continue;
            var imported = string.Equals(
                await _secrets.GetAsync(NvrSecretKeys.NvrImported(idStr), ct).ConfigureAwait(false),
                "1",
                StringComparison.Ordinal);
            list.Add(new LocalBinding(cam, nvrId!, imported));
        }
        return list;
    }

    private static ResolvedStream? TryResolveInlineStream(NvrCameraStream stream, string fallbackHost)
    {
        if (!Uri.TryCreate(stream.MainUrl, UriKind.Absolute, out var mainRaw))
            return null;

        var host = ResolveStreamHost(mainRaw.Host, fallbackHost);
        if (host.Length == 0)
            return null;

        var port = mainRaw.Port > 0 ? mainRaw.Port : (stream.Port > 0 ? stream.Port : 9784);
        var mainUri = BuildRtspUri(host, port, mainRaw.PathAndQuery);

        Uri? subUri = null;
        if (!string.IsNullOrWhiteSpace(stream.SubUrl) && Uri.TryCreate(stream.SubUrl, UriKind.Absolute, out var subRaw))
        {
            var subPort = subRaw.Port > 0 ? subRaw.Port : port;
            subUri = BuildRtspUri(host, subPort, subRaw.PathAndQuery);
        }

        var creds = !string.IsNullOrWhiteSpace(stream.Username)
            ? new CameraCredentials(stream.Username!, stream.Password ?? string.Empty)
            : null;

        return new ResolvedStream(host, mainUri, subUri, creds);
    }

    private static ResolvedStream? TryResolveClientStream(NvrClientStream stream, string fallbackHost)
    {
        var host = ResolveStreamHost(stream.ServerIp, fallbackHost);
        if (host.Length == 0)
            return null;

        var mainUri = BuildRtspUri(host, stream.Port, stream.MainPath);
        var subUri = string.IsNullOrWhiteSpace(stream.SubPath)
            ? null
            : BuildRtspUri(host, stream.Port, stream.SubPath!);
        var creds = !string.IsNullOrWhiteSpace(stream.Username)
            ? new CameraCredentials(stream.Username!, stream.Password ?? string.Empty)
            : null;

        return new ResolvedStream(host, mainUri, subUri, creds);
    }

    private static string ResolveStreamHost(string? serverIp, string fallbackHost)
    {
        var ip = (serverIp ?? string.Empty).Trim();
        if (ip.Length == 0
            || string.Equals(ip, "localhost", StringComparison.OrdinalIgnoreCase)
            || string.Equals(ip, "127.0.0.1", StringComparison.Ordinal)
            || string.Equals(ip, "0.0.0.0", StringComparison.Ordinal))
        {
            return fallbackHost;
        }
        return ip;
    }

    private static string TryExtractHost(string url) =>
        Uri.TryCreate(url, UriKind.Absolute, out var uri) ? uri.Host : string.Empty;

    private static Uri BuildRtspUri(string host, int port, string path)
    {
        var normalizedPath = path.StartsWith('/') ? path : "/" + path;
        return new Uri($"rtsp://{host}:{port}{normalizedPath}", UriKind.Absolute);
    }

    private sealed record ResolvedStream(string Host, Uri MainUri, Uri? SubUri, CameraCredentials? Credentials);

    private sealed record LocalBinding(Camera Camera, string NvrCameraId, bool Imported);
}
