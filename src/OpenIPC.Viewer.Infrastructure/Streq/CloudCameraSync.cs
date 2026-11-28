using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging;
using OpenIPC.Viewer.Core.Entities;
using OpenIPC.Viewer.Core.Persistence;
using OpenIPC.Viewer.Core.Platform;
using OpenIPC.Viewer.Core.Services;
using OpenIPC.Viewer.Core.Streq;

namespace OpenIPC.Viewer.Infrastructure.Streq;

// The account's cameras, brought into the list without anyone typing them in.
//
// The node id is the identity, and it lives where it always has — the cam:{id}:cloud:nodeId secret —
// so a camera added by hand and bound to its node is the same camera to this code as one it imported,
// and is never added twice. What tells the two apart is the imported marker, and only it: the sync
// removes what it added and nothing else.
//
// Which nodes count is decided by two lists, not one. GET /nodes alone is not "the account's cameras":
// for the instance owner it is every node on the instance, other people's included. GET /devices is
// scoped strictly to what the account owns or was granted, with the verbs it may use — so a node is
// imported only when a device of the account's names it and allows `view`. And the registry keeps a
// node forever, re-enrolments and test runs included, so only nodes heard from within the last 30
// days are kept: a camera switched off for a week stays in the list, one abandoned last month goes.
//
// An imported camera is called what the cloud calls it — the owner's name from the panel, else the
// node's own — and keeps following it: renamed in the panel, renamed here on the next pass. Until
// somebody renames it in this app; then the name is theirs, and the cloud no longer touches it.
//
// An imported camera has no LAN address and no RTSP password. The first is a placeholder host that
// never resolves (CloudCameraAddress); the second is why such a camera plays through the relay, where
// the coordinator holds the password, until somebody enters one here (RemoteAccessRouter).
public sealed class CloudCameraSync : ICloudCameraSync
{
    private const int DefaultRtspPort = 554;
    private const int DefaultHttpPort = 80;

    /// <summary>How long a node may stay silent and still be in the list.</summary>
    public static readonly TimeSpan StaleAfter = TimeSpan.FromDays(30);

    private readonly IStreqClient _streq;
    private readonly ICameraRepository _cameras;
    private readonly CameraDirectoryService _directory;
    private readonly ISecretsStore _secrets;
    private readonly ILogger<CloudCameraSync> _logger;
    private readonly Func<string, string> _nameFor;
    private readonly Func<DateTimeOffset> _now;

    // Sign-in, app start and the timer can all ask at once, and two passes interleaved would both see
    // a node as missing and both add it.
    private readonly SemaphoreSlim _gate = new(1, 1);

    public CloudCameraSync(
        IStreqClient streq,
        ICameraRepository cameras,
        CameraDirectoryService directory,
        ISecretsStore secrets,
        ILogger<CloudCameraSync> logger,
        Func<string, string>? nameFor = null,
        Func<DateTimeOffset>? now = null)
    {
        _streq = streq;
        _cameras = cameras;
        _directory = directory;
        _secrets = secrets;
        _logger = logger;
        // What to call a camera that gave itself no name, given a short tag of its node id. The words
        // are the app's to choose (and to translate); this layer has no strings of its own.
        _nameFor = nameFor ?? (tag => $"Camera {tag}");
        _now = now ?? (() => DateTimeOffset.UtcNow);
    }

    public async Task<CloudCameraSyncResult> SyncAsync(CancellationToken ct)
    {
        await _gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            if (string.IsNullOrWhiteSpace(await _secrets.GetAsync(StreqSecretKeys.Bearer, ct).ConfigureAwait(false)))
                return CloudCameraSyncResult.None;

            IReadOnlyList<StreqNode> nodes;
            IReadOnlyList<StreqDevice> devices;
            try
            {
                nodes = await _streq.GetNodesAsync(networkId: null, ct).ConfigureAwait(false);
                devices = await _streq.GetDevicesAsync(ct).ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                // Offline, an expired session, a coordinator having a bad minute: none of these say
                // the account lost its cameras, so nothing is touched.
                _logger.LogInformation(ex, "Cloud camera sync skipped: the node list could not be read.");
                return CloudCameraSyncResult.None;
            }

            var viewable = new HashSet<string>(StringComparer.Ordinal);
            foreach (var device in devices)
                if (device.Actions?.Any(a => string.Equals(a, "View", StringComparison.OrdinalIgnoreCase)) == true)
                    foreach (var nodeId in device.Nodes ?? Array.Empty<string>())
                        viewable.Add(nodeId);

            var watchable = new Dictionary<string, StreqNode>(StringComparer.Ordinal);
            foreach (var node in nodes)
                if (viewable.Contains(node.Id) && IsWatchable(node) && IsAlive(node))
                    watchable[node.Id] = node;

            var local = await ReadBindingsAsync(ct).ConfigureAwait(false);
            var bound = new HashSet<string>(local.Select(b => b.NodeId), StringComparer.Ordinal);

            var added = 0;
            foreach (var node in watchable.Values)
            {
                if (bound.Contains(node.Id))
                    continue;
                await ImportAsync(node, ct).ConfigureAwait(false);
                added++;
            }

            var removed = 0;
            foreach (var binding in local)
            {
                if (!binding.Imported)
                    continue;
                if (watchable.TryGetValue(binding.NodeId, out var node))
                {
                    await FollowCloudNameAsync(binding.Camera, node, ct).ConfigureAwait(false);
                    continue;
                }
                await RemoveAsync(binding.Camera, ct).ConfigureAwait(false);
                removed++;
            }

            if (added > 0 || removed > 0)
                _logger.LogInformation("Cloud camera sync: {Added} added, {Removed} removed.", added, removed);
            return new CloudCameraSyncResult(added, removed);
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

    /// <summary>
    /// A camera this app can play: it has an address in the overlay, or an edge that fronts it.
    /// </summary>
    /// <remarks>
    /// Edges, desktops and apps are nodes but not cameras. A stock camera that dialled the cloud by
    /// itself is a camera with neither — it is reachable only through the cloud's signalling, which
    /// hands it to a browser, and nothing here speaks that yet. Importing it would put a tile on
    /// screen that can never play.
    /// </remarks>
    private static bool IsWatchable(StreqNode node) =>
        string.Equals(node.Kind, "Camera", StringComparison.OrdinalIgnoreCase)
        && (!string.IsNullOrWhiteSpace(node.OverlayIp) || node.Capabilities?.FrontedBy is not null);

    /// <summary>Heard from within <see cref="StaleAfter"/>.</summary>
    /// <remarks>
    /// A null <c>lastSeenAt</c> means "never" only on a coordinator that sends the field; an older one
    /// sends none for anybody. <c>State</c> settles it: a node never heard from is <c>Offline</c>, and
    /// nothing else is — so a null on a node that is not Offline is a coordinator that cannot say,
    /// and such a node is kept rather than guessed away.
    /// </remarks>
    private bool IsAlive(StreqNode node)
    {
        if (node.LastSeenAt is { } seen)
            return _now() - seen <= StaleAfter;
        return !string.Equals(node.State, "Offline", StringComparison.OrdinalIgnoreCase);
    }

    private string NameOf(StreqNode node) => StreqNodeNames.DisplayName(node, _nameFor);

    // The cloud's name, for as long as the camera still carries the name the sync gave it.
    //
    // Which name that was is remembered (StreqSecretKeys.CloudName). Cameras imported before it was
    // remembered carry one of the names an earlier version could have given — the whole node id
    // (the first version), the node's hostname or the short tag (the next one) — and those count as
    // the sync's too. Anything else somebody typed, and a camera somebody renamed is theirs.
    private async Task FollowCloudNameAsync(Camera camera, StreqNode node, CancellationToken ct)
    {
        var key = StreqSecretKeys.CloudName(camera.Id.ToString());
        var given = await _secrets.GetAsync(key, ct).ConfigureAwait(false);
        var name = NameOf(node);

        var ours = given is not null
            ? string.Equals(camera.Name, given, StringComparison.Ordinal)
            : string.Equals(camera.Name, node.Id, StringComparison.Ordinal)
              || string.Equals(camera.Name, name, StringComparison.Ordinal)
              || string.Equals(camera.Name, LegacyNameOf(node), StringComparison.Ordinal);
        if (!ours)
            return;

        if (!string.Equals(camera.Name, name, StringComparison.Ordinal))
            await _cameras.UpdateAsync(camera with { Name = name, UpdatedAt = DateTime.UtcNow }, ct).ConfigureAwait(false);
        if (!string.Equals(given, name, StringComparison.Ordinal))
            await _secrets.SetAsync(key, name, ct).ConfigureAwait(false);
    }

    // What an import before the owner's name existed would have called this node.
    private string LegacyNameOf(StreqNode node) =>
        string.IsNullOrWhiteSpace(node.Hostname) ? _nameFor(StreqNodeNames.ShortTag(node.Id)) : node.Hostname!.Trim();

    private async Task ImportAsync(StreqNode node, CancellationToken ct)
    {
        var host = CloudCameraAddress.HostFor(node.Id);
        var rtspPort = PortOf(node, "Rtsp") ?? DefaultRtspPort;
        var request = new NewCameraRequest(
            Name: NameOf(node),
            Host: host,
            HttpPort: PortOf(node, "Http") ?? DefaultHttpPort,
            OnvifPort: PortOf(node, "Onvif"),
            // Majestic's main stream. The path only matters once the camera is reached through the
            // tunnel with a login of its own; until then the relay plays whatever the coordinator
            // provisioned, and this URI is never dialled.
            RtspMainUri: new Uri($"rtsp://{host}:{rtspPort}/stream0"),
            RtspSubUri: null,
            Credentials: null,
            SshPort: PortOf(node, "Ssh"));

        var id = await _directory.AddAsync(request, ct).ConfigureAwait(false);
        await _secrets.SetAsync(StreqSecretKeys.CloudNodeId(id.ToString()), node.Id, ct).ConfigureAwait(false);
        await _secrets.SetAsync(StreqSecretKeys.CloudImported(id.ToString()), "1", ct).ConfigureAwait(false);
        await _secrets.SetAsync(StreqSecretKeys.CloudName(id.ToString()), request.Name, ct).ConfigureAwait(false);

        // Into the grid as well, not only the library: a camera that turns up somewhere the person
        // does not look has not turned up.
        await _directory.SetIncludedInGridAsync(id, included: true, ct).ConfigureAwait(false);
    }

    private async Task RemoveAsync(Camera camera, CancellationToken ct)
    {
        await _directory.RemoveAsync(camera.Id, ct).ConfigureAwait(false);
        await _secrets.RemoveAsync(StreqSecretKeys.CloudNodeId(camera.Id.ToString()), ct).ConfigureAwait(false);
        await _secrets.RemoveAsync(StreqSecretKeys.CloudImported(camera.Id.ToString()), ct).ConfigureAwait(false);
        await _secrets.RemoveAsync(StreqSecretKeys.CloudName(camera.Id.ToString()), ct).ConfigureAwait(false);
    }

    // Every camera on this install, not the signed-in user's subset: a node bound to a camera the
    // current access-config user cannot see is still bound, and importing it again would be a second
    // copy of the same camera.
    private async Task<List<Binding>> ReadBindingsAsync(CancellationToken ct)
    {
        var result = new List<Binding>();
        foreach (var camera in await _cameras.GetAllAsync(ct).ConfigureAwait(false))
        {
            var id = camera.Id.ToString();
            var nodeId = await _secrets.GetAsync(StreqSecretKeys.CloudNodeId(id), ct).ConfigureAwait(false);
            if (string.IsNullOrWhiteSpace(nodeId))
                continue;
            var imported = await _secrets.GetAsync(StreqSecretKeys.CloudImported(id), ct).ConfigureAwait(false);
            result.Add(new Binding(camera, nodeId!.Trim(), imported is not null));
        }
        return result;
    }

    private static int? PortOf(StreqNode node, string kind) =>
        node.Capabilities?.Services?
            .FirstOrDefault(s => string.Equals(s.Kind, kind, StringComparison.OrdinalIgnoreCase))?
            .Port;

    private sealed record Binding(Camera Camera, string NodeId, bool Imported);
}
