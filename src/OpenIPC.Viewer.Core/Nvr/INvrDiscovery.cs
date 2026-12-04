using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;

namespace OpenIPC.Viewer.Core.Nvr;

/// <summary>
/// Discovers OpenIPC NVR servers advertising <c>_nvr._tcp</c> on the local network via mDNS.
/// </summary>
public interface INvrDiscovery
{
    /// <summary>
    /// Probes the local network for <paramref name="timeout"/> and returns discovered NVR servers.
    /// </summary>
    Task<IReadOnlyList<DiscoveredNvrServer>> DiscoverAsync(TimeSpan timeout, CancellationToken ct);
}
