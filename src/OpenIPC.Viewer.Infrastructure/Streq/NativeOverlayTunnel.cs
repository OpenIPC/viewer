using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Net;
using System.Net.Sockets;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging;
using OpenIPC.Viewer.Core.RemoteAccess;
using OpenIPC.Viewer.Core.Streq;

namespace OpenIPC.Viewer.Infrastructure.Streq;

internal interface INativeOverlayLibrary
{
    bool IsAvailable { get; }
    NativeOverlayAvailability Availability => IsAvailable
        ? NativeOverlayAvailability.Available
        : NativeOverlayAvailability.NotBundled;
    Task<NativeOverlayAvailability> ProbeAvailabilityAsync(bool forceRetry, CancellationToken ct) =>
        Task.FromResult(Availability);
    event EventHandler? AvailabilityChanged { add { } remove { } }
    int Open(string uapiConfig, string localIp, int mtu);
    int ForwardTcp(int handle, string targetIp, int targetPort);
    int ProbeTcp(int handle, string targetIp, int targetPort, int timeoutMs);
    int IpcSet(int handle, string uapiConfig);
    long GetPeerHandshake(int handle, string peerPublicKeyHex, out long rxBytes);
    void Close(int handle);
}

/// <summary>
/// Managed P/Invoke wrapper over the <c>streq_wg</c> (<c>wireguard-go</c> + gVisor <c>netstack</c>)
/// shared library (Stream D / CLOUD-27). Degrades gracefully (<see cref="IsUp"/> = <c>false</c>)
/// when the native library is not present so <see cref="CameraTunnelBroker"/> falls back to the
/// cloud WebSocket tunnel.
/// </summary>
public sealed class NativeOverlayTunnel : IOverlayTunnel, IOverlayP2pDriver, IDisposable
{
    private const string LibraryName = "streq_wg";
    private const int DefaultProbeTimeoutMs = 3000;

    private readonly ILogger<NativeOverlayTunnel> _logger;
    private readonly INativeOverlayLibrary _native;
    private readonly int _probeTimeoutMs;
    private readonly ConcurrentDictionary<string, TunnelEndpoint> _forwards = new(StringComparer.Ordinal);
    private readonly object _gate = new();
    private int _handle;
    private long _sessionEpoch;
    private int _listenPort;
    private bool _disposed;

    public NativeOverlayTunnel(
        ILogger<NativeOverlayTunnel> logger,
        IOverlayNativePackageProbe? packageProbe = null)
        : this(logger, ConfigureDefaultLibrary(logger, packageProbe), DefaultProbeTimeoutMs)
    {
    }

    private static INativeOverlayLibrary ConfigureDefaultLibrary(
        ILogger<NativeOverlayTunnel> logger,
        IOverlayNativePackageProbe? packageProbe)
    {
        // On Linux desktop, run wireguard-go out-of-process via streq-wg-helper instead of
        // dlopen'ing a Go c-shared library into CoreCLR (avoids Go/CoreCLR signal-stack and
        // glibc >= 2.40 TLS collisions in CoreCLR's GC thread-suspension handler).
        if (OperatingSystem.IsLinux() && !OperatingSystem.IsAndroid())
        {
            OutOfProcessOverlayLibrary.Instance.ConfigureLogger(logger);
            return OutOfProcessOverlayLibrary.Instance;
        }

        if (packageProbe is not null)
            PInvokeNativeOverlayLibrary.ConfigurePackageProbe(packageProbe.IsNativeLibraryPackaged);
        return PInvokeNativeOverlayLibrary.Instance;
    }

    internal NativeOverlayTunnel(
        ILogger<NativeOverlayTunnel> logger,
        INativeOverlayLibrary native,
        int probeTimeoutMs = DefaultProbeTimeoutMs)
    {
        _logger = logger;
        _native = native;
        _probeTimeoutMs = probeTimeoutMs > 0 ? probeTimeoutMs : DefaultProbeTimeoutMs;
        _native.AvailabilityChanged += OnNativeAvailabilityChanged;
    }

    /// <summary>
    /// True when the native <c>streq_wg</c> shared library has been loaded and cached on this host.
    /// Non-blocking: reads only the published availability state.
    /// </summary>
    public bool IsNativeAvailable => _native.IsAvailable;

    /// <summary>
    /// Published availability state of the native <c>streq_wg</c> shared library (non-blocking).
    /// </summary>
    public NativeOverlayAvailability NativeAvailability => _native.Availability;

    /// <summary>Raised when <see cref="NativeAvailability"/> changes after a background probe or retry.</summary>
    public event EventHandler? AvailabilityChanged;

    /// <summary>
    /// Runs (or awaits) an off-UI-thread availability probe for the native <c>streq_wg</c> library.
    /// Successful handles are cached for the process lifetime; failed probes can be retried when
    /// <paramref name="forceRetry"/> is <c>true</c>.
    /// </summary>
    public Task<NativeOverlayAvailability> ProbeNativeAvailabilityAsync(bool forceRetry, CancellationToken ct) =>
        _native.ProbeAvailabilityAsync(forceRetry, ct);

    private void OnNativeAvailabilityChanged(object? sender, EventArgs e)
    {
        if (!_native.IsAvailable)
        {
            lock (_gate)
            {
                if (_handle > 0)
                {
                    _handle = 0;
                    _listenPort = 0;
                    _sessionEpoch++;
                    _forwards.Clear();
                }
            }
        }

        AvailabilityChanged?.Invoke(this, EventArgs.Empty);
    }

    public bool IsUp
    {
        get
        {
            lock (_gate)
                return !_disposed && _handle > 0;
        }
    }

    public long SessionEpoch
    {
        get
        {
            lock (_gate)
                return _sessionEpoch;
        }
    }

    public int ListenPort
    {
        get
        {
            lock (_gate)
                return _listenPort;
        }
    }

    /// <summary>
    /// Brings up the in-process WireGuard overlay using the device's base64 private key and the
    /// coordinator's join material. Returns <c>false</c> if validation fails, the native library is
    /// absent, or native startup fails.
    /// </summary>
    public bool TryStart(string devicePrivateKeyBase64, StreqJoinMaterial join, int mtu = 1280, int listenPort = 0)
    {
        string uapi;
        try
        {
            uapi = BuildUapiConfig(devicePrivateKeyBase64, join, listenPort);
        }
        catch (ArgumentException ex)
        {
            _logger.LogWarning("Cannot start userspace WireGuard overlay: {Reason}", ex.Message);
            return false;
        }

        lock (_gate)
        {
            if (_disposed)
                return false;
            StopLocked();

            try
            {
                var h = _native.Open(uapi, join.OverlayIp.Trim(), mtu);
                if (h <= 0)
                {
                    _logger.LogWarning("streq_wg_open failed with code {Code}.", h);
                    return false;
                }
                _handle = h;
                _sessionEpoch++;
                _listenPort = listenPort > 0 ? listenPort : 0;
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

    public async Task<TunnelEndpoint?> OpenTcpForwardAsync(string overlayIp, int port, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();

        if (string.IsNullOrWhiteSpace(overlayIp) || port <= 0 || port > 65535)
            return null;

        int handle;
        long epoch;
        lock (_gate)
        {
            if (_disposed || _handle <= 0)
                return null;
            handle = _handle;
            epoch = _sessionEpoch;
        }

        // Verify the peer actually accepts TCP inside the overlay before returning a direct
        // endpoint (even if a local forwarder was previously cached), so unreachable cameras
        // fall back to the cloud WebSocket tunnel.
        int probeResult;
        try
        {
            probeResult = await Task.Run(
                () => _native.ProbeTcp(handle, overlayIp, port, _probeTimeoutMs),
                ct).WaitAsync(ct).ConfigureAwait(false);
        }
        catch (DllNotFoundException)
        {
            return null;
        }
        catch (EntryPointNotFoundException ex)
        {
            _logger.LogWarning(ex, "Incompatible {Lib} native library (missing probe).", LibraryName);
            return null;
        }

        if (probeResult <= 0)
        {
            _logger.LogDebug(
                "Overlay peer {OverlayIp}:{Port} unreachable (probe code {Code}); declining direct forward.",
                overlayIp, port, probeResult);
            return null;
        }

        var key = $"{overlayIp}:{port}";

        lock (_gate)
        {
            ct.ThrowIfCancellationRequested();

            if (_disposed || _handle != handle || _sessionEpoch != epoch)
                return null;

            if (_forwards.TryGetValue(key, out var existing))
                return existing;

            int localPort;
            try
            {
                localPort = _native.ForwardTcp(handle, overlayIp, port);
            }
            catch (DllNotFoundException)
            {
                return null;
            }
            catch (EntryPointNotFoundException ex)
            {
                _logger.LogWarning(ex, "Incompatible {Lib} native library.", LibraryName);
                return null;
            }

            if (localPort <= 0)
                return null;

            var endpoint = new TunnelEndpoint("127.0.0.1", localPort);
            _forwards[key] = endpoint;
            return endpoint;
        }
    }

    public bool TryStagePeerProbe(long expectedEpoch, string peerPublicKeyBase64, string endpoint)
    {
        if (!TryParseCanonicalEndpoint(endpoint, out var canonicalEndpoint))
            return false;

        string pubHex;
        try { pubHex = Base64KeyToHex(peerPublicKeyBase64, nameof(peerPublicKeyBase64)); }
        catch (ArgumentException) { return false; }

        // Stage the peer with an aggressive 1s keepalive and NO allowed_ip so wireguard-go sends
        // an authenticated handshake initiation to the candidate without stealing the /32 route
        // from the working hub path.
        var uapi = new StringBuilder(144)
            .Append("public_key=").Append(pubHex).Append('\n')
            .Append("endpoint=").Append(canonicalEndpoint).Append('\n')
            .Append("replace_allowed_ips=true\n")
            .Append("persistent_keepalive_interval=1\n")
            .ToString();

        lock (_gate)
        {
            if (_disposed || _handle <= 0 || _sessionEpoch != expectedEpoch)
                return false;
            try
            {
                return _native.IpcSet(_handle, uapi) > 0;
            }
            catch (DllNotFoundException) { return false; }
            catch (EntryPointNotFoundException) { return false; }
        }
    }

    public bool TrySetDirectPeer(long expectedEpoch, string peerPublicKeyBase64, string peerOverlayIp, string endpoint)
    {
        if (!TryParseCanonicalEndpoint(endpoint, out var canonicalEndpoint)
            || !TryParseCanonicalIpv4(peerOverlayIp, out var canonicalIp))
            return false;

        string pubHex;
        try { pubHex = Base64KeyToHex(peerPublicKeyBase64, nameof(peerPublicKeyBase64)); }
        catch (ArgumentException) { return false; }

        var uapi = new StringBuilder(160)
            .Append("public_key=").Append(pubHex).Append('\n')
            .Append("endpoint=").Append(canonicalEndpoint).Append('\n')
            .Append("replace_allowed_ips=true\n")
            .Append("allowed_ip=").Append(canonicalIp).Append("/32\n")
            .Append("persistent_keepalive_interval=25\n")
            .ToString();

        lock (_gate)
        {
            if (_disposed || _handle <= 0 || _sessionEpoch != expectedEpoch)
                return false;
            try
            {
                return _native.IpcSet(_handle, uapi) > 0;
            }
            catch (DllNotFoundException) { return false; }
            catch (EntryPointNotFoundException) { return false; }
        }
    }

    public bool TryRemovePeer(long expectedEpoch, string peerPublicKeyBase64)
    {
        string pubHex;
        try { pubHex = Base64KeyToHex(peerPublicKeyBase64, nameof(peerPublicKeyBase64)); }
        catch (ArgumentException) { return false; }

        var uapi = $"public_key={pubHex}\nremove=true\n";
        lock (_gate)
        {
            if (_disposed || _handle <= 0 || _sessionEpoch != expectedEpoch)
                return false;
            try
            {
                return _native.IpcSet(_handle, uapi) > 0;
            }
            catch (DllNotFoundException) { return false; }
            catch (EntryPointNotFoundException) { return false; }
        }
    }

    public OverlayPeerHandshake? TryGetPeerHandshake(long expectedEpoch, string peerPublicKeyBase64)
    {
        string pubHex;
        try { pubHex = Base64KeyToHex(peerPublicKeyBase64, nameof(peerPublicKeyBase64)); }
        catch (ArgumentException) { return null; }

        lock (_gate)
        {
            if (_disposed || _handle <= 0 || _sessionEpoch != expectedEpoch)
                return null;
            try
            {
                var sec = _native.GetPeerHandshake(_handle, pubHex, out var rxBytes);
                if (sec < 0)
                    return null;
                DateTimeOffset? last = sec > 0 ? DateTimeOffset.FromUnixTimeSeconds(sec) : null;
                return new OverlayPeerHandshake(last, rxBytes);
            }
            catch (DllNotFoundException) { return null; }
            catch (EntryPointNotFoundException) { return null; }
        }
    }

    internal static bool TryParseCanonicalEndpoint(string? raw, out string canonical)
    {
        canonical = "";
        if (string.IsNullOrWhiteSpace(raw) || ContainsControlChars(raw))
            return false;
        if (!IPEndPoint.TryParse(raw.Trim(), out var ep) || ep.Port is <= 0 or > 65535)
            return false;
        canonical = ep.ToString();
        return true;
    }

    internal static bool TryParseCanonicalIpv4(string? raw, out string canonical)
    {
        canonical = "";
        if (string.IsNullOrWhiteSpace(raw) || ContainsControlChars(raw))
            return false;
        if (!IPAddress.TryParse(raw.Trim(), out var ip) || ip.AddressFamily != AddressFamily.InterNetwork)
            return false;
        canonical = ip.ToString();
        return true;
    }

    private static bool ContainsControlChars(string s)
    {
        foreach (var ch in s)
        {
            if (char.IsControl(ch))
                return true;
        }
        return false;
    }

    /// <summary>Formats a standard WireGuard UAPI <c>set=1</c> configuration from join material.</summary>
    public static string BuildUapiConfig(string devicePrivateKeyBase64, StreqJoinMaterial join, int listenPort = 0)
    {
        if (string.IsNullOrWhiteSpace(devicePrivateKeyBase64))
            throw new ArgumentException("Private key is empty.", nameof(devicePrivateKeyBase64));
        if (join is null)
            throw new ArgumentNullException(nameof(join));
        if (string.IsNullOrWhiteSpace(join.OverlayIp))
            throw new ArgumentException("Overlay IP is missing.", nameof(join));
        if (string.IsNullOrWhiteSpace(join.HubPublicKey))
            throw new ArgumentException("Hub public key is missing.", nameof(join));
        if (string.IsNullOrWhiteSpace(join.HubEndpoint))
            throw new ArgumentException("Hub endpoint is missing.", nameof(join));

        var rawRoutes = !string.IsNullOrWhiteSpace(join.NetworkSubnet)
            ? join.NetworkSubnet
            : join.AllowedIps;

        var routes = ParseRoutes(rawRoutes);
        if (routes.Count == 0)
            throw new ArgumentException(
                "Join material does not provide any camera routes (NetworkSubnet or AllowedIps).",
                nameof(join));

        var privHex = Base64KeyToHex(devicePrivateKeyBase64, nameof(devicePrivateKeyBase64));
        var hubHex = Base64KeyToHex(join.HubPublicKey, nameof(join));

        var sb = new StringBuilder(256);
        sb.Append("private_key=").Append(privHex).Append('\n');
        if (listenPort > 0 && listenPort <= 65535)
            sb.Append("listen_port=").Append(listenPort).Append('\n');
        sb.Append("public_key=").Append(hubHex).Append('\n');
        sb.Append("endpoint=").Append(join.HubEndpoint.Trim()).Append('\n');

        foreach (var route in routes)
            sb.Append("allowed_ip=").Append(route).Append('\n');

        if (!string.IsNullOrWhiteSpace(join.HubOverlayIp))
        {
            var hubRoute = $"{join.HubOverlayIp.Trim()}/32";
            if (!routes.Contains(hubRoute))
                sb.Append("allowed_ip=").Append(hubRoute).Append('\n');
        }

        sb.Append("persistent_keepalive_interval=25\n");
        return sb.ToString();
    }

    private static List<string> ParseRoutes(string? raw)
    {
        var result = new List<string>();
        if (string.IsNullOrWhiteSpace(raw))
            return result;

        foreach (var part in raw.Split(',', StringSplitOptions.RemoveEmptyEntries))
        {
            var trimmed = part.Trim();
            if (trimmed.Length > 0 && !result.Contains(trimmed))
                result.Add(trimmed);
        }
        return result;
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

    /// <summary>Tears down the active native overlay handle without disposing this instance.</summary>
    public void Stop()
    {
        lock (_gate)
        {
            if (_disposed) return;
            StopLocked();
        }
    }

    private void StopLocked()
    {
        _forwards.Clear();
        _listenPort = 0;
        if (_handle > 0)
        {
            _sessionEpoch++;
            try { _native.Close(_handle); }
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
        _native.AvailabilityChanged -= OnNativeAvailabilityChanged;
    }

    // Restrict fallback native loading and P/Invoke's default search to trusted directories
    // (assembly directory and SafeDirectories, excluding the current working directory and PATH).
    internal const DllImportSearchPath TrustedSearchPaths =
        DllImportSearchPath.AssemblyDirectory | DllImportSearchPath.SafeDirectories;

    internal delegate bool TryLoadDirectDelegate(string libraryPath, out IntPtr handle);
    internal delegate bool TryLoadFallbackDelegate(
        string libraryName, Assembly assembly, DllImportSearchPath? searchPath, out IntPtr handle);

    internal sealed class LibraryResolver
    {
        private readonly string _baseDirectory;
        private readonly Func<string, bool> _fileExists;
        private readonly TryLoadDirectDelegate _tryLoadDirect;
        private readonly TryLoadFallbackDelegate _tryLoadFallback;
        private readonly object _loadGate = new();
        private Func<bool>? _isPackaged;
        private IntPtr _loadedHandle;

        internal LibraryResolver(
            string baseDirectory,
            Func<string, bool> fileExists,
            TryLoadDirectDelegate tryLoadDirect,
            TryLoadFallbackDelegate tryLoadFallback,
            Func<bool>? isPackaged = null)
        {
            _baseDirectory = baseDirectory;
            _fileExists = fileExists;
            _tryLoadDirect = tryLoadDirect;
            _tryLoadFallback = tryLoadFallback;
            _isPackaged = isPackaged;
        }

        internal void SetPackageProbe(Func<bool>? isPackaged)
        {
            lock (_loadGate)
                _isPackaged = isPackaged;
        }

        // Probe availability using the same cached loader as P/Invoke and keep any loaded handle
        // for the process lifetime: streq_wg is a Go -buildmode=c-shared library whose runtime
        // starts background OS threads (sysmon/GC) and installs signal handlers on dlopen and does
        // not support dlclose. Calling NativeLibrary.Free unmaps executable pages while Go threads
        // are still running, causing an immediate SIGSEGV on Linux.
        // Failed probes leave _loadedHandle == IntPtr.Zero so a later explicit retry can succeed.
        internal NativeOverlayAvailability Probe()
        {
            lock (_loadGate)
            {
                if (_loadedHandle != IntPtr.Zero)
                    return NativeOverlayAvailability.Available;

                var sawBundledFile = false;
                foreach (var candidate in PInvokeNativeOverlayLibrary.CandidatePaths(_baseDirectory))
                {
                    if (_fileExists(candidate))
                    {
                        sawBundledFile = true;
                        if (_tryLoadDirect(candidate, out var direct) && direct != IntPtr.Zero)
                        {
                            _loadedHandle = direct;
                            return NativeOverlayAvailability.Available;
                        }
                    }
                }

                if (_tryLoadFallback(LibraryName, typeof(NativeOverlayTunnel).Assembly, TrustedSearchPaths, out var fallback)
                    && fallback != IntPtr.Zero)
                {
                    _loadedHandle = fallback;
                    return NativeOverlayAvailability.Available;
                }

                var isPresent = sawBundledFile || (_isPackaged?.Invoke() == true);
                return isPresent
                    ? NativeOverlayAvailability.LoadFailed
                    : NativeOverlayAvailability.NotBundled;
            }
        }

        internal IntPtr Resolve(string libraryName, Assembly assembly, DllImportSearchPath? searchPath)
        {
            if (!string.Equals(libraryName, LibraryName, StringComparison.Ordinal))
                return IntPtr.Zero;

            lock (_loadGate)
            {
                if (_loadedHandle != IntPtr.Zero)
                    return _loadedHandle;

                foreach (var candidate in PInvokeNativeOverlayLibrary.CandidatePaths(_baseDirectory))
                {
                    if (_fileExists(candidate) && _tryLoadDirect(candidate, out var direct) && direct != IntPtr.Zero)
                    {
                        _loadedHandle = direct;
                        return direct;
                    }
                }

                // Always enforce TrustedSearchPaths rather than forwarding an unrestricted caller
                // searchPath (such as null or LegacyBehavior), so CWD and PATH are never searched.
                if (_tryLoadFallback(libraryName, assembly, TrustedSearchPaths, out var fallback) && fallback != IntPtr.Zero)
                {
                    _loadedHandle = fallback;
                    return fallback;
                }

                return IntPtr.Zero;
            }
        }
    }

    internal sealed class PInvokeNativeOverlayLibrary : INativeOverlayLibrary
    {
        private static readonly LibraryResolver DefaultResolver = new(
            AppContext.BaseDirectory,
            File.Exists,
            NativeLibrary.TryLoad,
            NativeLibrary.TryLoad);

        internal static readonly PInvokeNativeOverlayLibrary Instance = new(DefaultResolver);

        internal static void ConfigurePackageProbe(Func<bool>? isPackaged) =>
            DefaultResolver.SetPackageProbe(isPackaged);

        private readonly LibraryResolver _resolver;
        private readonly object _probeGate = new();
        private volatile int _availability = (int)NativeOverlayAvailability.Unknown;
        private Task<NativeOverlayAvailability>? _inFlightProbe;

        static PInvokeNativeOverlayLibrary()
        {
            try
            {
                NativeLibrary.SetDllImportResolver(typeof(NativeOverlayTunnel).Assembly, ResolveLibrary);
            }
            catch (InvalidOperationException)
            {
                // Another component already registered a resolver for this assembly.
            }
        }

        internal PInvokeNativeOverlayLibrary(LibraryResolver resolver)
        {
            _resolver = resolver ?? throw new ArgumentNullException(nameof(resolver));
        }

        public NativeOverlayAvailability Availability => (NativeOverlayAvailability)_availability;

        public bool IsAvailable => Availability == NativeOverlayAvailability.Available;

        public event EventHandler? AvailabilityChanged;

        public Task<NativeOverlayAvailability> ProbeAvailabilityAsync(bool forceRetry, CancellationToken ct)
        {
            ct.ThrowIfCancellationRequested();

            var current = Availability;
            if (current == NativeOverlayAvailability.Available)
                return Task.FromResult(NativeOverlayAvailability.Available);
            if (!forceRetry && current != NativeOverlayAvailability.Unknown)
                return Task.FromResult(current);

            Task<NativeOverlayAvailability> task;
            lock (_probeGate)
            {
                current = Availability;
                if (current == NativeOverlayAvailability.Available)
                    return Task.FromResult(NativeOverlayAvailability.Available);
                if (!forceRetry && current != NativeOverlayAvailability.Unknown)
                    return Task.FromResult(current);

                if (_inFlightProbe is { IsCompleted: false } existing)
                {
                    task = existing;
                }
                else
                {
                    task = Task.Run(RunProbe);
                    _inFlightProbe = task;
                }
            }

            return ct.CanBeCanceled ? task.WaitAsync(ct) : task;
        }

        private NativeOverlayAvailability RunProbe()
        {
            var result = _resolver.Probe();
            NativeOverlayAvailability previous;
            lock (_probeGate)
            {
                previous = (NativeOverlayAvailability)Interlocked.Exchange(ref _availability, (int)result);
                _inFlightProbe = null;
            }
            if (previous != result)
                AvailabilityChanged?.Invoke(this, EventArgs.Empty);
            return result;
        }

        public int Open(string uapiConfig, string localIp, int mtu) =>
            NativeMethods.streq_wg_open(uapiConfig, localIp, mtu);

        public int ForwardTcp(int handle, string targetIp, int targetPort) =>
            NativeMethods.streq_wg_forward_tcp(handle, targetIp, targetPort);

        public int ProbeTcp(int handle, string targetIp, int targetPort, int timeoutMs) =>
            NativeMethods.streq_wg_probe_tcp(handle, targetIp, targetPort, timeoutMs);

        public int IpcSet(int handle, string uapiConfig) =>
            NativeMethods.streq_wg_ipc_set(handle, uapiConfig);

        public long GetPeerHandshake(int handle, string peerPublicKeyHex, out long rxBytes) =>
            NativeMethods.streq_wg_peer_handshake(handle, peerPublicKeyHex, out rxBytes);

        public void Close(int handle) =>
            NativeMethods.streq_wg_close(handle);

        internal static IntPtr ResolveLibrary(string libraryName, Assembly assembly, DllImportSearchPath? searchPath) =>
            DefaultResolver.Resolve(libraryName, assembly, searchPath);

        internal static IEnumerable<string> CandidatePaths(string baseDirectory)
        {
            if (string.IsNullOrWhiteSpace(baseDirectory))
                yield break;

            var fileName = OperatingSystem.IsWindows()
                ? "streq_wg.dll"
                : OperatingSystem.IsMacOS()
                    ? "libstreq_wg.dylib"
                    : "libstreq_wg.so";

            var rid = CurrentRid();
            if (rid is not null)
                yield return Path.Combine(baseDirectory, "runtimes", rid, "native", fileName);

            yield return Path.Combine(baseDirectory, fileName);
        }

        private static string? CurrentRid()
        {
            var arch = RuntimeInformation.ProcessArchitecture switch
            {
                Architecture.X64 => "x64",
                Architecture.Arm64 => "arm64",
                Architecture.Arm => "arm",
                _ => null,
            };
            if (arch is null)
                return null;

            if (OperatingSystem.IsWindows()) return $"win-{arch}";
            if (OperatingSystem.IsAndroid()) return $"android-{arch}";
            if (OperatingSystem.IsLinux()) return $"linux-{arch}";
            if (OperatingSystem.IsMacOS()) return $"osx-{arch}";
            return null;
        }
    }

    private static class NativeMethods
    {
        [DllImport(LibraryName, CallingConvention = CallingConvention.Cdecl, CharSet = CharSet.Ansi)]
        [DefaultDllImportSearchPaths(TrustedSearchPaths)]
        internal static extern int streq_wg_open(string uapiConfig, string localIp, int mtu);

        [DllImport(LibraryName, CallingConvention = CallingConvention.Cdecl, CharSet = CharSet.Ansi)]
        [DefaultDllImportSearchPaths(TrustedSearchPaths)]
        internal static extern int streq_wg_forward_tcp(int handle, string targetIp, int targetPort);

        [DllImport(LibraryName, CallingConvention = CallingConvention.Cdecl, CharSet = CharSet.Ansi)]
        [DefaultDllImportSearchPaths(TrustedSearchPaths)]
        internal static extern int streq_wg_probe_tcp(int handle, string targetIp, int targetPort, int timeoutMs);

        [DllImport(LibraryName, CallingConvention = CallingConvention.Cdecl, CharSet = CharSet.Ansi)]
        [DefaultDllImportSearchPaths(TrustedSearchPaths)]
        internal static extern int streq_wg_ipc_set(int handle, string uapiConfig);

        [DllImport(LibraryName, CallingConvention = CallingConvention.Cdecl, CharSet = CharSet.Ansi)]
        [DefaultDllImportSearchPaths(TrustedSearchPaths)]
        internal static extern long streq_wg_peer_handshake(int handle, string peerPubKeyHex, out long outRxBytes);

        [DllImport(LibraryName, CallingConvention = CallingConvention.Cdecl)]
        [DefaultDllImportSearchPaths(TrustedSearchPaths)]
        internal static extern void streq_wg_close(int handle);
    }
}
