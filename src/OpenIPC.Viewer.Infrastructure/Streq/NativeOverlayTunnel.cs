using System;
using System.Collections.Concurrent;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging;
using OpenIPC.Viewer.Core.RemoteAccess;
using OpenIPC.Viewer.Core.Streq;

namespace OpenIPC.Viewer.Infrastructure.Streq;

/// <summary>
/// Managed P/Invoke wrapper over the <c>streq_wg</c> (<c>wireguard-go</c> + gVisor <c>netstack</c>)
/// shared library (Stream D / CLOUD-27). Degrades gracefully (<see cref="IsUp"/> = <c>false</c>)
/// when the native library is not present so <see cref="CameraTunnelBroker"/> falls back to the
/// cloud WebSocket tunnel.
/// </summary>
public sealed class NativeOverlayTunnel : IOverlayTunnel, IDisposable
{
    private const string LibraryName = "streq_wg";

    private readonly ILogger<NativeOverlayTunnel> _logger;
    private readonly ConcurrentDictionary<string, TunnelEndpoint> _forwards = new(StringComparer.Ordinal);
    private readonly object _gate = new();
    private int _handle;
    private bool _disposed;

    public NativeOverlayTunnel(ILogger<NativeOverlayTunnel> logger)
    {
        _logger = logger;
    }

    public bool IsUp
    {
        get
        {
            lock (_gate)
                return !_disposed && _handle > 0;
        }
    }

    /// <summary>
    /// Brings up the in-process WireGuard overlay using the device's base64 private key and the
    /// coordinator's join material. Returns <c>false</c> if the native library is absent or fails.
    /// </summary>
    public bool TryStart(string devicePrivateKeyBase64, StreqJoinMaterial join, int mtu = 1280)
    {
        var uapi = BuildUapiConfig(devicePrivateKeyBase64, join);
        lock (_gate)
        {
            if (_disposed)
                return false;
            StopLocked();

            try
            {
                var h = NativeMethods.streq_wg_open(uapi, join.OverlayIp, mtu);
                if (h <= 0)
                {
                    _logger.LogWarning("streq_wg_open failed with code {Code}.", h);
                    return false;
                }
                _handle = h;
                _logger.LogInformation("Userspace WireGuard overlay up at {OverlayIp}.", join.OverlayIp);
                return true;
            }
            catch (DllNotFoundException)
            {
                _logger.LogDebug("Native {Lib} library not bundled; direct overlay disabled.", LibraryName);
                return false;
            }
            catch (EntryPointNotFoundException ex)
            {
                _logger.LogWarning(ex, "Incompatible {Lib} native library.", LibraryName);
                return false;
            }
        }
    }

    public Task<TunnelEndpoint?> OpenTcpForwardAsync(string overlayIp, int port, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(overlayIp) || port <= 0 || port > 65535)
            return Task.FromResult<TunnelEndpoint?>(null);

        var key = $"{overlayIp}:{port}";
        if (_forwards.TryGetValue(key, out var existing))
            return Task.FromResult<TunnelEndpoint?>(existing);

        lock (_gate)
        {
            if (_disposed || _handle <= 0)
                return Task.FromResult<TunnelEndpoint?>(null);

            if (_forwards.TryGetValue(key, out existing))
                return Task.FromResult<TunnelEndpoint?>(existing);

            var localPort = NativeMethods.streq_wg_forward_tcp(_handle, overlayIp, port);
            if (localPort <= 0)
                return Task.FromResult<TunnelEndpoint?>(null);

            var endpoint = new TunnelEndpoint("127.0.0.1", localPort);
            _forwards[key] = endpoint;
            return Task.FromResult<TunnelEndpoint?>(endpoint);
        }
    }

    /// <summary>Formats a standard WireGuard UAPI <c>set=1</c> configuration from join material.</summary>
    public static string BuildUapiConfig(string devicePrivateKeyBase64, StreqJoinMaterial join)
    {
        if (string.IsNullOrWhiteSpace(devicePrivateKeyBase64))
            throw new ArgumentException("Private key is empty.", nameof(devicePrivateKeyBase64));
        if (join is null)
            throw new ArgumentNullException(nameof(join));
        if (string.IsNullOrWhiteSpace(join.HubPublicKey))
            throw new ArgumentException("Hub public key is missing.", nameof(join));
        if (string.IsNullOrWhiteSpace(join.HubEndpoint))
            throw new ArgumentException("Hub endpoint is missing.", nameof(join));

        var privHex = Base64KeyToHex(devicePrivateKeyBase64, nameof(devicePrivateKeyBase64));
        var hubHex = Base64KeyToHex(join.HubPublicKey, nameof(join));

        var sb = new StringBuilder(256);
        sb.Append("private_key=").Append(privHex).Append('\n');
        sb.Append("public_key=").Append(hubHex).Append('\n');
        sb.Append("endpoint=").Append(join.HubEndpoint.Trim()).Append('\n');

        var allowed = !string.IsNullOrWhiteSpace(join.NetworkSubnet)
            ? join.NetworkSubnet
            : !string.IsNullOrWhiteSpace(join.AllowedIps)
                ? join.AllowedIps
                : $"{join.OverlayIp}/32";
        sb.Append("allowed_ip=").Append(allowed.Trim()).Append('\n');

        if (!string.IsNullOrWhiteSpace(join.HubOverlayIp))
            sb.Append("allowed_ip=").Append(join.HubOverlayIp.Trim()).Append("/32\n");

        sb.Append("persistent_keepalive_interval=25\n");
        return sb.ToString();
    }

    private static string Base64KeyToHex(string b64, string paramName)
    {
        byte[] raw;
        try { raw = Convert.FromBase64String(b64.Trim()); }
        catch (FormatException ex) { throw new ArgumentException("Key is not valid base64.", paramName, ex); }
        if (raw.Length != 32)
            throw new ArgumentException("WireGuard key must be 32 bytes.", paramName);
        return Convert.ToHexString(raw).ToLowerInvariant();
    }

    private void StopLocked()
    {
        _forwards.Clear();
        if (_handle > 0)
        {
            try { NativeMethods.streq_wg_close(_handle); }
            catch (DllNotFoundException) { }
            _handle = 0;
        }
    }

    public void Dispose()
    {
        lock (_gate)
        {
            if (_disposed) return;
            _disposed = true;
            StopLocked();
        }
    }

    private static class NativeMethods
    {
        [DllImport(LibraryName, CallingConvention = CallingConvention.Cdecl, CharSet = CharSet.Ansi)]
        internal static extern int streq_wg_open(string uapiConfig, string localIp, int mtu);

        [DllImport(LibraryName, CallingConvention = CallingConvention.Cdecl, CharSet = CharSet.Ansi)]
        internal static extern int streq_wg_forward_tcp(int handle, string targetIp, int targetPort);

        [DllImport(LibraryName, CallingConvention = CallingConvention.Cdecl)]
        internal static extern void streq_wg_close(int handle);
    }
}
