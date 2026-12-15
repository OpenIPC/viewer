using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Threading;
using System.Threading.Tasks;
using OpenIPC.Viewer.Core.RemoteAccess;

namespace OpenIPC.Viewer.Infrastructure.Streq;

/// <summary>
/// Out-of-process <see cref="INativeOverlayLibrary"/> backed by the standalone pure-Go
/// <c>streq-wg-helper</c> executable over line-delimited JSON-RPC on stdin/stdout.
/// Used on Linux desktop so the Go runtime is never <c>dlopen</c>'d into .NET CoreCLR
/// (avoiding Go/CoreCLR signal-stack collisions and glibc &gt;= 2.40 TLS faults in
/// CoreCLR's GC thread-suspension handler).
/// </summary>
internal sealed class OutOfProcessOverlayLibrary : INativeOverlayLibrary, IDisposable
{
    internal const string HelperFileName = "streq-wg-helper";

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingDefault,
    };

    internal static readonly OutOfProcessOverlayLibrary Instance = new(
        AppContext.BaseDirectory,
        File.Exists,
        ProcessHelperTransport.Start);

    static OutOfProcessOverlayLibrary()
    {
        AppDomain.CurrentDomain.ProcessExit += (_, _) => Instance.Dispose();
    }

    private readonly string _baseDirectory;
    private readonly Func<string, bool> _fileExists;
    private readonly Func<string, IHelperTransport?> _startTransport;
    private readonly object _probeGate = new();
    private readonly object _rpcGate = new();
    private volatile int _availability = (int)NativeOverlayAvailability.Unknown;
    private Task<NativeOverlayAvailability>? _inFlightProbe;
    private IHelperTransport? _transport;
    private bool _disposed;

    internal OutOfProcessOverlayLibrary(
        string baseDirectory,
        Func<string, bool> fileExists,
        Func<string, IHelperTransport?> startTransport)
    {
        _baseDirectory = baseDirectory;
        _fileExists = fileExists ?? throw new ArgumentNullException(nameof(fileExists));
        _startTransport = startTransport ?? throw new ArgumentNullException(nameof(startTransport));
    }

    public NativeOverlayAvailability Availability => (NativeOverlayAvailability)_availability;

    public bool IsAvailable => Availability == NativeOverlayAvailability.Available;

    public event EventHandler? AvailabilityChanged;

    public Task<NativeOverlayAvailability> ProbeAvailabilityAsync(bool forceRetry, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();

        var current = Availability;
        if (current == NativeOverlayAvailability.Available && IsTransportAlive())
            return Task.FromResult(NativeOverlayAvailability.Available);
        if (!forceRetry && current != NativeOverlayAvailability.Unknown && current != NativeOverlayAvailability.Available)
            return Task.FromResult(current);

        Task<NativeOverlayAvailability> task;
        lock (_probeGate)
        {
            current = Availability;
            if (current == NativeOverlayAvailability.Available && IsTransportAlive())
                return Task.FromResult(NativeOverlayAvailability.Available);
            if (!forceRetry && current != NativeOverlayAvailability.Unknown && current != NativeOverlayAvailability.Available)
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

    private bool IsTransportAlive()
    {
        lock (_rpcGate)
            return _transport is { IsAlive: true };
    }

    private NativeOverlayAvailability RunProbe()
    {
        var result = ProbeCore();
        PublishAvailability(result, clearInFlight: true);
        return result;
    }

    private NativeOverlayAvailability ProbeCore()
    {
        lock (_rpcGate)
        {
            if (_disposed)
                return NativeOverlayAvailability.NotBundled;

            if (_transport is { IsAlive: true })
                return NativeOverlayAvailability.Available;

            DisposeTransportLocked();

            var sawBundledFile = false;
            foreach (var candidate in CandidatePaths(_baseDirectory))
            {
                if (!_fileExists(candidate))
                    continue;

                sawBundledFile = true;
                var transport = TryStartAndPing(candidate);
                if (transport is not null)
                {
                    _transport = transport;
                    return NativeOverlayAvailability.Available;
                }
            }

            return sawBundledFile
                ? NativeOverlayAvailability.LoadFailed
                : NativeOverlayAvailability.NotBundled;
        }
    }

    private IHelperTransport? TryStartAndPing(string binaryPath)
    {
        IHelperTransport? transport = null;
        try
        {
            transport = _startTransport(binaryPath);
            if (transport is null)
                return null;

            var resp = SendOnTransport(transport, new HelperRequest { Op = "ping" });
            if (resp is { Ok: true, Code: 1 })
                return transport;
        }
        catch
        {
            // Fall through to cleanup and report LoadFailed.
        }

        try { transport?.Dispose(); }
        catch { /* best effort */ }
        return null;
    }

    public int Open(string uapiConfig, string localIp, int mtu)
    {
        var resp = Send(new HelperRequest
        {
            Op = "open",
            UapiConfig = uapiConfig,
            LocalIP = localIp,
            Mtu = mtu,
        });
        return resp is { Ok: true } ? (int)resp.Code : -10;
    }

    public int ForwardTcp(int handle, string targetIp, int targetPort)
    {
        var resp = Send(new HelperRequest
        {
            Op = "forward_tcp",
            Handle = handle,
            TargetIP = targetIp,
            TargetPort = targetPort,
        });
        return resp is { Ok: true } ? (int)resp.Code : -10;
    }

    public int ProbeTcp(int handle, string targetIp, int targetPort, int timeoutMs)
    {
        var resp = Send(new HelperRequest
        {
            Op = "probe_tcp",
            Handle = handle,
            TargetIP = targetIp,
            TargetPort = targetPort,
            TimeoutMs = timeoutMs,
        });
        return resp is { Ok: true } ? (int)resp.Code : -10;
    }

    public int IpcSet(int handle, string uapiConfig)
    {
        var resp = Send(new HelperRequest
        {
            Op = "ipc_set",
            Handle = handle,
            UapiConfig = uapiConfig,
        });
        return resp is { Ok: true } ? (int)resp.Code : -10;
    }

    public long GetPeerHandshake(int handle, string peerPublicKeyHex, out long rxBytes)
    {
        rxBytes = 0;
        var resp = Send(new HelperRequest
        {
            Op = "peer_handshake",
            Handle = handle,
            PeerPubKey = peerPublicKeyHex,
        });
        if (resp is not { Ok: true })
            return -10;
        rxBytes = resp.RxBytes;
        return resp.Code;
    }

    public void Close(int handle)
    {
        _ = Send(new HelperRequest
        {
            Op = "close",
            Handle = handle,
        }, markFailedOnError: false);
    }

    private HelperResponse? Send(HelperRequest request, bool markFailedOnError = true)
    {
        var transportFailed = false;
        HelperResponse? response = null;

        lock (_rpcGate)
        {
            if (_disposed || _transport is not { IsAlive: true } transport)
                return null;

            try
            {
                response = SendOnTransport(transport, request);
                if (response is null)
                {
                    DisposeTransportLocked();
                    transportFailed = markFailedOnError;
                }
            }
            catch
            {
                DisposeTransportLocked();
                transportFailed = markFailedOnError;
            }
        }

        if (transportFailed)
            PublishAvailability(NativeOverlayAvailability.LoadFailed, clearInFlight: false);

        return response;
    }

    private static HelperResponse? SendOnTransport(IHelperTransport transport, HelperRequest request)
    {
        var line = JsonSerializer.Serialize(request, JsonOptions);
        var reply = transport.ExchangeLine(line);
        if (string.IsNullOrWhiteSpace(reply))
            return null;
        return JsonSerializer.Deserialize<HelperResponse>(reply, JsonOptions);
    }

    private void PublishAvailability(NativeOverlayAvailability next, bool clearInFlight)
    {
        NativeOverlayAvailability previous;
        lock (_probeGate)
        {
            previous = (NativeOverlayAvailability)Interlocked.Exchange(ref _availability, (int)next);
            if (clearInFlight)
                _inFlightProbe = null;
        }
        if (previous != next)
            AvailabilityChanged?.Invoke(this, EventArgs.Empty);
    }

    private void DisposeTransportLocked()
    {
        if (_transport is null)
            return;
        try { _transport.Dispose(); }
        catch { /* best effort */ }
        _transport = null;
    }

    public void Dispose()
    {
        lock (_rpcGate)
        {
            if (_disposed)
                return;
            _disposed = true;
            if (_transport is { IsAlive: true } t)
            {
                try { _ = SendOnTransport(t, new HelperRequest { Op = "quit" }); }
                catch { /* best effort */ }
            }
            DisposeTransportLocked();
        }
    }

    internal static IEnumerable<string> CandidatePaths(string baseDirectory)
    {
        if (string.IsNullOrWhiteSpace(baseDirectory))
            yield break;

        var rid = CurrentLinuxRid();
        if (rid is not null)
            yield return Path.Combine(baseDirectory, "runtimes", rid, "native", HelperFileName);

        yield return Path.Combine(baseDirectory, HelperFileName);
    }

    private static string? CurrentLinuxRid()
    {
        var arch = RuntimeInformation.ProcessArchitecture switch
        {
            Architecture.X64 => "x64",
            Architecture.Arm64 => "arm64",
            Architecture.Arm => "arm",
            _ => null,
        };
        return arch is null ? null : $"linux-{arch}";
    }

    internal interface IHelperTransport : IDisposable
    {
        bool IsAlive { get; }
        string? ExchangeLine(string requestLine);
    }

    private sealed class ProcessHelperTransport : IHelperTransport
    {
        private static readonly Encoding Utf8NoBom = new UTF8Encoding(encoderShouldEmitUTF8Identifier: false);

        private readonly Process _process;
        private readonly StreamWriter _stdin;
        private readonly StreamReader _stdout;

        private ProcessHelperTransport(Process process)
        {
            _process = process;
            _stdin = new StreamWriter(process.StandardInput.BaseStream, Utf8NoBom) { AutoFlush = true };
            _stdout = new StreamReader(process.StandardOutput.BaseStream, Utf8NoBom);
        }

        public static IHelperTransport? Start(string binaryPath)
        {
            var psi = new ProcessStartInfo
            {
                FileName = binaryPath,
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardInput = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
            };

            var process = Process.Start(psi);
            if (process is null)
                return null;

            // Drain stderr asynchronously so the helper can never block on a full pipe.
            process.BeginErrorReadLine();
            return new ProcessHelperTransport(process);
        }

        public bool IsAlive
        {
            get
            {
                try { return !_process.HasExited; }
                catch { return false; }
            }
        }

        public string? ExchangeLine(string requestLine)
        {
            _stdin.WriteLine(requestLine);
            return _stdout.ReadLine();
        }

        public void Dispose()
        {
            try { _stdin.Dispose(); } catch { }
            try { _stdout.Dispose(); } catch { }
            try
            {
                if (!_process.HasExited && !_process.WaitForExit(500))
                    _process.Kill(entireProcessTree: true);
            }
            catch { }
            try { _process.Dispose(); } catch { }
        }
    }

    private sealed class HelperRequest
    {
        [JsonPropertyName("op")] public string Op { get; set; } = "";
        [JsonPropertyName("handle")] public int Handle { get; set; }
        [JsonPropertyName("uapi_config")] public string? UapiConfig { get; set; }
        [JsonPropertyName("local_ip")] public string? LocalIP { get; set; }
        [JsonPropertyName("mtu")] public int Mtu { get; set; }
        [JsonPropertyName("target_ip")] public string? TargetIP { get; set; }
        [JsonPropertyName("target_port")] public int TargetPort { get; set; }
        [JsonPropertyName("timeout_ms")] public int TimeoutMs { get; set; }
        [JsonPropertyName("peer_pub_key")] public string? PeerPubKey { get; set; }
    }

    private sealed class HelperResponse
    {
        [JsonPropertyName("ok")] public bool Ok { get; set; }
        [JsonPropertyName("code")] public long Code { get; set; }
        [JsonPropertyName("rx_bytes")] public long RxBytes { get; set; }
    }
}
