using System;
using System.Net;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging;
using OpenIPC.Viewer.Core.Entities;
using OpenIPC.Viewer.Core.Majestic;
using OpenIPC.Viewer.Core.Onvif;
using OpenIPC.Viewer.Core.RemoteAccess;
using OpenIPC.Viewer.Core.Services;
using OpenIPC.Viewer.Core.Snapshots;

namespace OpenIPC.Viewer.Devices.Snapshots;

/// <summary>
/// Grabs a still over HTTP without a decoder. Two sources, tried in order:
/// Majestic's <c>/image.jpg</c> (full-res, ~50-100 ms) for OpenIPC cameras, then
/// the ONVIF <c>GetSnapshotUri</c> endpoint for everything else. Only a camera
/// that offers neither falls back to the RTSP live view / placeholder.
/// <para>
/// The address is resolved through <see cref="ICameraEndpoints"/> rather than read off the camera
/// record, so a still comes back from outside the LAN too — which is the difference between a
/// library that shows what its cameras are looking at and one that shows a grey box the moment you
/// leave the house. Without a resolver (tests, a head with no cloud) it dials the camera directly,
/// which is what it did before.
/// </para>
/// </summary>
public sealed class HttpSnapshotFrameSource : ISnapshotFrameSource, IDisposable
{
    private static readonly TimeSpan GrabTimeout = TimeSpan.FromSeconds(5);

    private readonly IMajesticClient _majestic;
    private readonly IOnvifClient _onvif;
    private readonly ICameraCredentialsProvider _credentials;
    private readonly ICameraEndpoints? _endpoints;
    private readonly ILogger<HttpSnapshotFrameSource> _logger;
    private readonly HttpClient _http;

    public HttpSnapshotFrameSource(
        IMajesticClient majestic,
        IOnvifClient onvif,
        ICameraCredentialsProvider credentials,
        ILogger<HttpSnapshotFrameSource> logger,
        ICameraEndpoints? endpoints = null)
    {
        _majestic = majestic;
        _onvif = onvif;
        _credentials = credentials;
        _endpoints = endpoints;
        _logger = logger;
        // Per-request credentials are attached by rebuilding the handler is too
        // expensive; instead a CredentialCache is set per request below via a
        // fresh handler only when needed. The shared client covers the common
        // case of an unauthenticated snapshot URL (many cameras embed the
        // credentials in the URI that GetSnapshotUri returns).
        _http = new HttpClient(new HttpClientHandler { AllowAutoRedirect = true })
        {
            Timeout = GrabTimeout,
        };
    }

    // Majestic always has /image.jpg; an ONVIF camera usually advertises a
    // snapshot endpoint. Both are cheap enough for a wall of thumbnails.
    public bool Supports(Camera camera) => camera.IsMajestic || camera.OnvifPort is not null;

    public async Task<byte[]?> GrabAsync(Camera camera, CancellationToken ct, int? maxWidth = null)
    {
        var creds = await ResolveCredentialsAsync(camera, ct).ConfigureAwait(false);

        // Known Majestic, or nothing better to try. The flag is only learned by opening the camera
        // once (the page probes and persists it), so a list that trusted it would show a grey box
        // for every OpenIPC camera nobody had opened yet — and /image.jpg on firmware that has none
        // is a 404 that costs less than the thumbnail is worth.
        if (camera.IsMajestic || camera.OnvifPort is null)
        {
            try
            {
                var at = await ResolveAsync(camera, TunnelService.Http, camera.HttpPort, ct).ConfigureAwait(false);
                var endpoint = new MajesticEndpoint(at.Host, at.Port, creds);
                using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
                cts.CancelAfter(GrabTimeout);

                // A width is worth asking for and not worth insisting on: firmware that does not
                // take the parameter answers with an error rather than a smaller picture, and a
                // thumbnail the caller scales itself beats no thumbnail at all.
                var bytes = maxWidth is null
                    ? null
                    : await TrySnapshotAsync(endpoint, new MajesticSnapshotOptions(maxWidth), cts.Token).ConfigureAwait(false);
                bytes ??= await TrySnapshotAsync(endpoint, new MajesticSnapshotOptions(), cts.Token).ConfigureAwait(false);
                if (bytes is { Length: > 0 })
                    return bytes;
            }
            catch (Exception ex)
            {
                _logger.LogDebug(ex, "Majestic snapshot grab failed for {Camera}", camera.Name);
            }
        }

        return camera.OnvifPort is { } port
            ? await GrabViaOnvifAsync(camera, port, creds, ct).ConfigureAwait(false)
            : null;
    }

    private async Task<byte[]?> GrabViaOnvifAsync(Camera camera, int port, CameraCredentials? creds, CancellationToken ct)
    {
        try
        {
            using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            cts.CancelAfter(GrabTimeout);

            var at = await ResolveAsync(camera, TunnelService.Onvif, port, ct).ConfigureAwait(false);
            var endpoint = OnvifEndpoint.FromHost(at.Host, at.Port, creds);
            var profiles = await _onvif.GetProfilesAsync(endpoint, cts.Token).ConfigureAwait(false);
            if (profiles.Count == 0)
                return null;

            var uri = await _onvif
                .GetSnapshotUriAsync(endpoint, profiles[0].Token, cts.Token)
                .ConfigureAwait(false);
            if (uri is null)
                return null;

            return await DownloadAsync(
                await ReaddressAsync(uri, camera, cts.Token).ConfigureAwait(false),
                creds,
                cts.Token).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            _logger.LogDebug(ex, "ONVIF snapshot grab failed for {Camera}", camera.Name);
            return null;
        }
    }

    // Snapshot endpoints are commonly Digest-protected, so authenticate through
    // a per-call handler with a CredentialCache rather than a fixed header — the
    // shared client cannot carry one camera's credentials for all of them.
    private async Task<byte[]?> DownloadAsync(Uri uri, CameraCredentials? creds, CancellationToken ct)
    {
        if (creds is null || string.IsNullOrEmpty(creds.Username))
        {
            using var anonymous = await _http.GetAsync(uri, ct).ConfigureAwait(false);
            return anonymous.IsSuccessStatusCode
                ? await anonymous.Content.ReadAsByteArrayAsync(ct).ConfigureAwait(false)
                : null;
        }

        var cache = new CredentialCache
        {
            { new Uri(uri.GetLeftPart(UriPartial.Authority)), "Digest", new NetworkCredential(creds.Username, creds.Password) },
            { new Uri(uri.GetLeftPart(UriPartial.Authority)), "Basic", new NetworkCredential(creds.Username, creds.Password) },
        };
        using var handler = new HttpClientHandler { Credentials = cache, AllowAutoRedirect = true };
        using var client = new HttpClient(handler) { Timeout = GrabTimeout };
        using var response = await client.GetAsync(uri, ct).ConfigureAwait(false);
        return response.IsSuccessStatusCode
            ? await response.Content.ReadAsByteArrayAsync(ct).ConfigureAwait(false)
            : null;
    }

    private async Task<byte[]?> TrySnapshotAsync(MajesticEndpoint endpoint, MajesticSnapshotOptions options, CancellationToken ct)
    {
        try
        {
            var bytes = await _majestic.SnapshotJpegAsync(endpoint, options, ct).ConfigureAwait(false);
            return bytes is { Length: > 0 } ? bytes : null;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger.LogDebug(ex, "Majestic snapshot at width {Width} failed", options.Width);
            return null;
        }
    }

    // Where this service actually answers: the camera's own address on the LAN, a loopback port
    // through the cloud otherwise. With no resolver wired the camera's address stands.
    private async Task<TunnelEndpoint> ResolveAsync(Camera camera, TunnelService service, int lanPort, CancellationToken ct)
    {
        if (_endpoints is null)
            return new TunnelEndpoint(camera.Host, lanPort);

        try
        {
            return await _endpoints.ResolveAsync(camera, service, ct, lanPort).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger.LogDebug(ex, "Endpoint resolve failed for {Camera}; using its LAN address.", camera.Name);
            return new TunnelEndpoint(camera.Host, lanPort);
        }
    }

    // A camera's ONVIF answer names itself by the address it has on its own network, which is not
    // an address this device can necessarily dial. When that is the case the still has to go the
    // same way the ONVIF call just went; anything else (a snapshot on some other host, or a port
    // the camera does not front) is left exactly as the camera gave it.
    private async Task<Uri> ReaddressAsync(Uri uri, Camera camera, CancellationToken ct)
    {
        if (!string.Equals(uri.Host, camera.Host, StringComparison.OrdinalIgnoreCase))
            return uri;

        var port = uri.IsDefaultPort ? 80 : uri.Port;
        if (port != camera.HttpPort)
            return uri;

        var at = await ResolveAsync(camera, TunnelService.Http, port, ct).ConfigureAwait(false);
        return string.Equals(at.Host, camera.Host, StringComparison.OrdinalIgnoreCase) && at.Port == port
            ? uri
            : new UriBuilder(uri) { Host = at.Host, Port = at.Port }.Uri;
    }

    private async Task<CameraCredentials?> ResolveCredentialsAsync(Camera camera, CancellationToken ct)
    {
        try
        {
            return await _credentials.GetCredentialsAsync(camera.Id, ct).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            _logger.LogDebug(ex, "Credential lookup failed for {Camera}", camera.Name);
            return null;
        }
    }

    public void Dispose() => _http.Dispose();
}
