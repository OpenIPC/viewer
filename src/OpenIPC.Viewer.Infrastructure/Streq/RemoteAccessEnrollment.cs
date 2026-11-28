using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using OpenIPC.Viewer.Core.Entities;
using OpenIPC.Viewer.Core.Platform;
using OpenIPC.Viewer.Core.Streq;

namespace OpenIPC.Viewer.Infrastructure.Streq;

// B4 (partial) — coordinator-side enrollment + local camera↔nodeId binding.
// The SSH delivery of the token to the camera agent is intentionally absent: its
// command format is defined by the camera agent (Stream C), which doesn't exist
// yet. Until then we mint the token (for manual/agent use) and bind nodeId here.
public sealed class RemoteAccessEnrollment : IRemoteAccessEnrollment
{
    // Boxed default seed-network (spec §4.2). Used when the coordinator lists no
    // networks (it normally seeds net_default).
    private const string DefaultNetworkId = "net_default";

    private readonly IStreqClient _streq;
    private readonly ISecretsStore _secrets;

    public RemoteAccessEnrollment(IStreqClient streq, ISecretsStore secrets)
    {
        _streq = streq;
        _secrets = secrets;
    }

    public async Task<bool> IsConfiguredAsync(CancellationToken ct)
    {
        var url = await _secrets.GetAsync(StreqSecretKeys.ServerUrl, ct).ConfigureAwait(false);
        var bearer = await _secrets.GetAsync(StreqSecretKeys.Bearer, ct).ConfigureAwait(false);
        return !string.IsNullOrWhiteSpace(url) && !string.IsNullOrWhiteSpace(bearer);
    }

    public Task<string?> GetBoundNodeIdAsync(CameraId camera, CancellationToken ct) =>
        _secrets.GetAsync(StreqSecretKeys.CloudNodeId(camera.ToString()), ct);

    public async Task<EnrollmentToken> CreateEnrollmentTokenAsync(CancellationToken ct)
    {
        // Prefer the coordinator's first real network; fall back to the seed id.
        var networkId = DefaultNetworkId;
        var networks = await _streq.GetNetworksAsync(ct).ConfigureAwait(false);
        if (networks.Count > 0)
            networkId = networks.First().Id;

        return await _streq.CreateEnrollmentTokenAsync(networkId, ct).ConfigureAwait(false);
    }

    public Task BindAsync(CameraId camera, string nodeId, CancellationToken ct) =>
        _secrets.SetAsync(StreqSecretKeys.CloudNodeId(camera.ToString()), nodeId.Trim(), ct);

    public Task UnbindAsync(CameraId camera, CancellationToken ct) =>
        _secrets.RemoveAsync(StreqSecretKeys.CloudNodeId(camera.ToString()), ct);
}
