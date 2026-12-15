using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging;
using OpenIPC.Viewer.Core.RemoteAccess;

namespace OpenIPC.Viewer.Infrastructure.Streq;

/// <summary>
/// Out-of-process <see cref="INativeOverlayLibrary"/> backed by the standalone pure-Go
/// <c>streq-wg-helper</c> executable over multiplexed line-delimited JSON-RPC on stdin/stdout.
/// Used on Linux desktop so the Go runtime is never <c>dlopen</c>'d into .NET CoreCLR
/// (avoiding Go/CoreCLR signal-stack collisions and glibc &gt;= 2.40 TLS faults in
/// CoreCLR's GC thread-suspension handler).
/// </summary>
internal sealed class OutOfProcessOverlayLibrary : INativeOverlayLibrary, IDisposable
{
    internal const string HelperFileName = "streq-wg-helper";

    private static readonly TimeSpan DefaultPingTimeout = TimeSpan.FromSeconds(3);
    private static readonly TimeSpan DefaultControlTimeout = TimeSpan.FromSeconds(5);
    private static readonly TimeSpan ProbeHeadroom = TimeSpan.FromSeconds(2);
    private static readonly TimeSpan QuitTimeout = TimeSpan.FromMilliseconds(250);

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
    private readonly TimeSpan _pingTimeout;
    private readonly TimeSpan _controlTimeout;
    private readonly object _stateGate = new();
    private readonly ConcurrentDictionary<int, ManagedHandle> _handles = new();

    private ILogger? _logger;
    private volatile int _availability = (int)NativeOverlayAvailability.Unknown;
    private Task<NativeOverlayAvailability>? _inFlightProbe;
    private HelperSession? _activeSession;
    private long _nextGeneration;
    private int _nextManagedHandle;
    private bool _disposed;

    internal OutOfProcessOverlayLibrary(
        string baseDirectory,
        Func<string, bool> fileExists,
        Func<string, IHelperTransport?> startTransport,
        ILogger? logger = null,
        TimeSpan? pingTimeout = null,
        TimeSpan? controlTimeout = null)
    {
        _baseDirectory = baseDirectory;
        _fileExists = fileExists ?? throw new ArgumentNullException(nameof(fileExists));
        _startTransport = startTransport ?? throw new ArgumentNullException(nameof(startTransport));
        _logger = logger;
        _pingTimeout = pingTimeout ?? DefaultPingTimeout;
        _controlTimeout = controlTimeout ?? DefaultControlTimeout;
    }

    internal void ConfigureLogger(ILogger? logger)
    {
        if (logger is not null)
            Volatile.Write(ref _logger, logger);
    }

    public NativeOverlayAvailability Availability => (NativeOverlayAvailability)_availability;

    public bool IsAvailable => Availability == NativeOverlayAvailability.Available;

    public event EventHandler? AvailabilityChanged;

    public Task<NativeOverlayAvailability> ProbeAvailabilityAsync(bool forceRetry, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();

        Task<NativeOverlayAvailability> task;
        lock (_stateGate)
        {
            var current = (NativeOverlayAvailability)_availability;
            if (current == NativeOverlayAvailability.Available && _activeSession is { IsAlive: true })
                return Task.FromResult(NativeOverlayAvailability.Available);
            if (!forceRetry && current is NativeOverlayAvailability.NotBundled or NativeOverlayAvailability.LoadFailed)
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
        var log = Volatile.Read(ref _logger);
        HelperSession? started = null;
        var sawBundledFile = false;

        try
        {
            foreach (var candidate in CandidatePaths(_baseDirectory))
            {
                if (!_fileExists(candidate))
                    continue;

                sawBundledFile = true;
                started = TryStartAndPing(candidate, log);
                if (started is not null)
                    break;
            }
        }
        catch (Exception ex)
        {
            log?.LogWarning(ex, "Unexpected failure while probing {Helper}.", HelperFileName);
        }

        NativeOverlayAvailability result;
        bool changed;
        HelperSession? retired = null;
        bool disposeStarted = false;

        lock (_stateGate)
        {
            if (_disposed)
            {
                disposeStarted = started is not null;
                result = NativeOverlayAvailability.NotBundled;
                changed = false;
                _inFlightProbe = null;
            }
            else if (started is not null)
            {
                retired = _activeSession;
                _activeSession = started;
                result = NativeOverlayAvailability.Available;
                changed = SwapAvailabilityLocked(result);
                _inFlightProbe = null;
            }
            else if (_activeSession is { IsAlive: true })
            {
                result = NativeOverlayAvailability.Available;
                changed = SwapAvailabilityLocked(result);
                _inFlightProbe = null;
            }
            else
            {
                result = sawBundledFile
                    ? NativeOverlayAvailability.LoadFailed
                    : NativeOverlayAvailability.NotBundled;
                changed = SwapAvailabilityLocked(result);
                _inFlightProbe = null;
            }
        }

        if (disposeStarted)
            started?.Dispose(sendQuit: false);

        if (retired is not null)
        {
            EvictHandlesForGeneration(retired.Generation);
            retired.Dispose(sendQuit: true);
        }

        if (changed)
            DispatchAvailabilityChanged();

        return result;
    }

    private HelperSession? TryStartAndPing(string candidatePath, ILogger? log)
    {
        IHelperTransport? transport = null;
        try
        {
            transport = _startTransport(candidatePath);
            if (transport is null)
            {
                log?.LogWarning("Failed to start {Helper} at '{Path}': process did not launch.", HelperFileName, candidatePath);
                return null;
            }
        }
        catch (Exception ex)
        {
            log?.LogWarning(ex, "Failed to start {Helper} at '{Path}'.", HelperFileName, candidatePath);
            return null;
        }

        var generation = Interlocked.Increment(ref _nextGeneration);
        var session = new HelperSession(generation, candidatePath, transport, OnSessionFaulted);
        var resp = session.SendSync(new HelperRequest { Op = "ping" }, _pingTimeout);
        if (resp is { Ok: true, Code: 1 } && session.IsAlive)
            return session;

        log?.LogWarning(
            "{Helper} handshake failed at '{Path}' ({Diagnostics}).",
            HelperFileName,
            candidatePath,
            transport.DiagnosticSummary ?? "no response");
        session.Dispose(sendQuit: false);
        return null;
    }

    public int Open(string uapiConfig, string localIp, int mtu)
    {
        var session = GetActiveSession();
        if (session is null)
            return -10;

        var resp = session.SendSync(
            new HelperRequest
            {
                Op = "open",
                UapiConfig = uapiConfig,
                LocalIP = localIp,
                Mtu = mtu,
            },
            _controlTimeout);

        if (resp is not { Ok: true })
            return -10;

        var rawHandle = (int)resp.Code;
        if (rawHandle <= 0)
            return rawHandle;

        var managedHandle = AllocateManagedHandle();
        _handles[managedHandle] = new ManagedHandle(session.Generation, rawHandle);

        // If the session faulted concurrently while Open was completing, evict the stale mapping.
        if (!session.IsAlive || !ReferenceEquals(GetActiveSession(), session))
        {
            _handles.TryRemove(managedHandle, out _);
            return -10;
        }

        return managedHandle;
    }

    public int ForwardTcp(int handle, string targetIp, int targetPort)
    {
        if (!TryResolveHandle(handle, out var session, out var rawHandle))
            return -2;

        var resp = session.SendSync(
            new HelperRequest
            {
                Op = "forward_tcp",
                Handle = rawHandle,
                TargetIP = targetIp,
                TargetPort = targetPort,
            },
            _controlTimeout);
        return resp is { Ok: true } ? (int)resp.Code : -10;
    }

    public int ProbeTcp(int handle, string targetIp, int targetPort, int timeoutMs)
    {
        if (!TryResolveHandle(handle, out var session, out var rawHandle))
            return -2;

        var clampedMs = timeoutMs <= 0 ? 3000 : Math.Min(timeoutMs, 30_000);
        var rpcTimeout = TimeSpan.FromMilliseconds(clampedMs) + ProbeHeadroom;

        var resp = session.SendSync(
            new HelperRequest
            {
                Op = "probe_tcp",
                Handle = rawHandle,
                TargetIP = targetIp,
                TargetPort = targetPort,
                TimeoutMs = clampedMs,
            },
            rpcTimeout);
        return resp is { Ok: true } ? (int)resp.Code : -10;
    }

    public int IpcSet(int handle, string uapiConfig)
    {
        if (!TryResolveHandle(handle, out var session, out var rawHandle))
            return -2;

        var resp = session.SendSync(
            new HelperRequest
            {
                Op = "ipc_set",
                Handle = rawHandle,
                UapiConfig = uapiConfig,
            },
            _controlTimeout);
        return resp is { Ok: true } ? (int)resp.Code : -10;
    }

    public long GetPeerHandshake(int handle, string peerPublicKeyHex, out long rxBytes)
    {
        rxBytes = 0;
        if (!TryResolveHandle(handle, out var session, out var rawHandle))
            return -2;

        var resp = session.SendSync(
            new HelperRequest
            {
                Op = "peer_handshake",
                Handle = rawHandle,
                PeerPubKey = peerPublicKeyHex,
            },
            _controlTimeout);
        if (resp is not { Ok: true })
            return -10;
        rxBytes = resp.RxBytes;
        return resp.Code;
    }

    public void Close(int handle)
    {
        if (!_handles.TryRemove(handle, out var mapping))
            return;

        var session = GetActiveSession();
        if (session is null || session.Generation != mapping.Generation)
            return;

        _ = session.SendSync(
            new HelperRequest
            {
                Op = "close",
                Handle = mapping.RawHandle,
            },
            _controlTimeout,
            faultOnFailure: false);
    }

    private HelperSession? GetActiveSession()
    {
        lock (_stateGate)
            return _disposed ? null : _activeSession;
    }

    private bool TryResolveHandle(int managedHandle, out HelperSession session, out int rawHandle)
    {
        session = null!;
        rawHandle = 0;
        if (!_handles.TryGetValue(managedHandle, out var mapping))
            return false;

        var current = GetActiveSession();
        if (current is null || current.Generation != mapping.Generation || !current.IsAlive)
            return false;

        session = current;
        rawHandle = mapping.RawHandle;
        return true;
    }

    private int AllocateManagedHandle()
    {
        int id;
        do
        {
            id = Interlocked.Increment(ref _nextManagedHandle);
        } while (id <= 0);
        return id;
    }

    private void OnSessionFaulted(HelperSession faultedSession, string reason)
    {
        bool changed = false;
        bool wasActive = false;

        lock (_stateGate)
        {
            if (_disposed || !ReferenceEquals(_activeSession, faultedSession))
                return;

            wasActive = true;
            _activeSession = null;
            changed = SwapAvailabilityLocked(NativeOverlayAvailability.LoadFailed);
        }

        if (wasActive)
        {
            EvictHandlesForGeneration(faultedSession.Generation);
            var log = Volatile.Read(ref _logger);
            log?.LogWarning(
                "{Helper} at '{Path}' faulted ({Reason}; {Diagnostics}).",
                HelperFileName,
                faultedSession.CandidatePath,
                reason,
                faultedSession.DiagnosticSummary ?? "no diagnostics");
        }

        if (changed)
            DispatchAvailabilityChanged();
    }

    private void EvictHandlesForGeneration(long generation)
    {
        foreach (var kv in _handles)
        {
            if (kv.Value.Generation == generation)
                _handles.TryRemove(kv.Key, out _);
        }
    }

    private bool SwapAvailabilityLocked(NativeOverlayAvailability next)
    {
        var previous = (NativeOverlayAvailability)Interlocked.Exchange(ref _availability, (int)next);
        return previous != next;
    }

    // Dispatch subscriber notifications off the caller's stack so a failed RPC invoked while
    // NativeOverlayTunnel holds _gate can never deadlock with StreqOverlayService._stateLock.
    private void DispatchAvailabilityChanged()
    {
        var handler = AvailabilityChanged;
        if (handler is null)
            return;

        ThreadPool.UnsafeQueueUserWorkItem(
            static state =>
            {
                var (sender, h) = state;
                try { h(sender, EventArgs.Empty); }
                catch { /* subscribers own their error handling */ }
            },
            (this, handler),
            preferLocal: false);
    }

    public void Dispose()
    {
        HelperSession? session;
        lock (_stateGate)
        {
            if (_disposed)
                return;
            _disposed = true;
            session = _activeSession;
            _activeSession = null;
        }

        _handles.Clear();
        session?.Dispose(sendQuit: true);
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

    private readonly record struct ManagedHandle(long Generation, int RawHandle);

    internal interface IHelperTransport : IDisposable
    {
        bool IsAlive { get; }
        string? DiagnosticSummary { get; }
        event Action? Exited;
        void WriteLine(string requestLine);
        Task<string?> ReadLineAsync(CancellationToken ct);
        void Abort();
    }

    private sealed class HelperSession
    {
        private readonly IHelperTransport _transport;
        private readonly Action<HelperSession, string> _onFaulted;
        private readonly object _writeGate = new();
        private readonly ConcurrentDictionary<long, TaskCompletionSource<HelperResponse?>> _pending = new();
        private readonly CancellationTokenSource _readCts = new();
        private long _nextRequestId;
        private int _closed;

        public long Generation { get; }
        public string CandidatePath { get; }
        public string? DiagnosticSummary => _transport.DiagnosticSummary;
        public bool IsAlive => Volatile.Read(ref _closed) == 0 && _transport.IsAlive;

        public HelperSession(
            long generation,
            string candidatePath,
            IHelperTransport transport,
            Action<HelperSession, string> onFaulted)
        {
            Generation = generation;
            CandidatePath = candidatePath;
            _transport = transport;
            _onFaulted = onFaulted;
            _transport.Exited += OnTransportExited;
            _ = Task.Run(ReadLoopAsync);
        }

        public HelperResponse? SendSync(HelperRequest request, TimeSpan timeout, bool faultOnFailure = true)
        {
            if (!IsAlive)
            {
                if (faultOnFailure)
                    Fault("helper already exited");
                return null;
            }

            var id = Interlocked.Increment(ref _nextRequestId);
            request.Id = id;

            var tcs = new TaskCompletionSource<HelperResponse?>(TaskCreationOptions.RunContinuationsAsynchronously);
            _pending[id] = tcs;

            try
            {
                var line = JsonSerializer.Serialize(request, JsonOptions);
                lock (_writeGate)
                {
                    if (Volatile.Read(ref _closed) != 0)
                    {
                        _pending.TryRemove(id, out _);
                        return null;
                    }
                    _transport.WriteLine(line);
                }
            }
            catch (Exception ex)
            {
                _pending.TryRemove(id, out _);
                if (faultOnFailure)
                    Fault($"write failed: {ex.GetType().Name}");
                return null;
            }

            try
            {
                if (tcs.Task.Wait(timeout))
                {
                    var resp = tcs.Task.Result;
                    if (resp is null && faultOnFailure)
                        Fault("helper closed stdout");
                    return resp;
                }

                _pending.TryRemove(id, out _);
                if (faultOnFailure)
                    Fault($"request '{request.Op}' timed out after {(int)timeout.TotalMilliseconds}ms");
                return null;
            }
            catch
            {
                _pending.TryRemove(id, out _);
                if (faultOnFailure)
                    Fault($"request '{request.Op}' failed");
                return null;
            }
        }

        private async Task ReadLoopAsync()
        {
            try
            {
                while (!_readCts.IsCancellationRequested)
                {
                    var line = await _transport.ReadLineAsync(_readCts.Token).ConfigureAwait(false);
                    if (line is null)
                    {
                        Fault("stdout EOF");
                        return;
                    }

                    if (string.IsNullOrWhiteSpace(line))
                        continue;

                    HelperResponse? resp;
                    try
                    {
                        resp = JsonSerializer.Deserialize<HelperResponse>(line, JsonOptions);
                    }
                    catch
                    {
                        continue;
                    }

                    if (resp is null)
                        continue;

                    if (resp.Id != 0 && _pending.TryRemove(resp.Id, out var tcs))
                    {
                        tcs.TrySetResult(resp);
                    }
                    else if (resp.Id == 0 && _pending.Count == 1)
                    {
                        // Backwards-compatible fallback for responses without an explicit id.
                        foreach (var kv in _pending)
                        {
                            if (_pending.TryRemove(kv.Key, out var single))
                                single.TrySetResult(resp);
                            break;
                        }
                    }
                }
            }
            catch (OperationCanceledException)
            {
                // Normal shutdown via Dispose.
            }
            catch (Exception ex)
            {
                Fault($"stdout read error: {ex.GetType().Name}");
            }
        }

        private void OnTransportExited() => Fault("helper process exited");

        private void Fault(string reason)
        {
            if (Interlocked.Exchange(ref _closed, 1) != 0)
                return;

            _transport.Exited -= OnTransportExited;
            CancelPendingAndAbort();
            _onFaulted(this, reason);
        }

        public void Dispose(bool sendQuit)
        {
            if (Interlocked.Exchange(ref _closed, 1) != 0)
                return;

            _transport.Exited -= OnTransportExited;

            if (sendQuit && _transport.IsAlive)
            {
                // Best-effort quit with a short bounded wait so Dispose never stalls process exit.
                try
                {
                    var quitReq = new HelperRequest { Id = Interlocked.Increment(ref _nextRequestId), Op = "quit" };
                    var tcs = new TaskCompletionSource<HelperResponse?>(TaskCreationOptions.RunContinuationsAsynchronously);
                    _pending[quitReq.Id] = tcs;
                    if (Monitor.TryEnter(_writeGate, 100))
                    {
                        try { _transport.WriteLine(JsonSerializer.Serialize(quitReq, JsonOptions)); }
                        finally { Monitor.Exit(_writeGate); }
                        _ = tcs.Task.Wait(QuitTimeout);
                    }
                }
                catch { /* best effort */ }
            }

            CancelPendingAndAbort();
        }

        private void CancelPendingAndAbort()
        {
            try { _readCts.Cancel(); } catch { }
            foreach (var kv in _pending)
            {
                if (_pending.TryRemove(kv.Key, out var tcs))
                    tcs.TrySetResult(null);
            }
            try { _transport.Abort(); } catch { }
            try { _transport.Dispose(); } catch { }
            try { _readCts.Dispose(); } catch { }
        }
    }

    private sealed class ProcessHelperTransport : IHelperTransport
    {
        private const int MaxStderrLines = 8;
        private const int MaxStderrLineChars = 256;
        private static readonly Encoding Utf8NoBom = new UTF8Encoding(encoderShouldEmitUTF8Identifier: false);

        private readonly Process _process;
        private readonly StreamWriter _stdin;
        private readonly StreamReader _stdout;
        private readonly object _stderrGate = new();
        private readonly Queue<string> _stderrTail = new(MaxStderrLines);
        private int _aborted;

        public event Action? Exited;

        private ProcessHelperTransport(Process process)
        {
            _process = process;
            _stdin = new StreamWriter(process.StandardInput.BaseStream, Utf8NoBom) { AutoFlush = true };
            _stdout = new StreamReader(process.StandardOutput.BaseStream, Utf8NoBom);

            _process.EnableRaisingEvents = true;
            _process.Exited += (_, _) => Exited?.Invoke();
            _process.ErrorDataReceived += OnErrorDataReceived;
            _process.BeginErrorReadLine();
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

            return new ProcessHelperTransport(process);
        }

        public bool IsAlive
        {
            get
            {
                if (Volatile.Read(ref _aborted) != 0)
                    return false;
                try { return !_process.HasExited; }
                catch { return false; }
            }
        }

        public string? DiagnosticSummary
        {
            get
            {
                string? exitPart = null;
                try
                {
                    if (_process.HasExited)
                        exitPart = $"exitCode={_process.ExitCode}";
                }
                catch { }

                string? stderrPart = null;
                lock (_stderrGate)
                {
                    if (_stderrTail.Count > 0)
                        stderrPart = "stderr=" + string.Join(" | ", _stderrTail);
                }

                if (exitPart is not null && stderrPart is not null)
                    return $"{exitPart}, {stderrPart}";
                return exitPart ?? stderrPart;
            }
        }

        private void OnErrorDataReceived(object sender, DataReceivedEventArgs e)
        {
            if (string.IsNullOrWhiteSpace(e.Data))
                return;

            var sanitized = e.Data.Trim();
            if (sanitized.Length > MaxStderrLineChars)
                sanitized = sanitized[..MaxStderrLineChars] + "...";

            lock (_stderrGate)
            {
                if (_stderrTail.Count >= MaxStderrLines)
                    _stderrTail.Dequeue();
                _stderrTail.Enqueue(sanitized);
            }
        }

        public void WriteLine(string requestLine) => _stdin.WriteLine(requestLine);

        public Task<string?> ReadLineAsync(CancellationToken ct) => _stdout.ReadLineAsync(ct).AsTask();

        public void Abort()
        {
            if (Interlocked.Exchange(ref _aborted, 1) != 0)
                return;

            try { _stdin.Dispose(); } catch { }
            try
            {
                if (!_process.HasExited)
                    _process.Kill(entireProcessTree: true);
            }
            catch { }
            try { _stdout.Dispose(); } catch { }
        }

        public void Dispose()
        {
            Abort();
            try
            {
                if (!_process.HasExited)
                    _process.WaitForExit(200);
            }
            catch { }
            try { _process.Dispose(); } catch { }
        }
    }

    private sealed class HelperRequest
    {
        [JsonPropertyName("id")] public long Id { get; set; }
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
        [JsonPropertyName("id")] public long Id { get; set; }
        [JsonPropertyName("ok")] public bool Ok { get; set; }
        [JsonPropertyName("code")] public long Code { get; set; }
        [JsonPropertyName("rx_bytes")] public long RxBytes { get; set; }
    }
}
