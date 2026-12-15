using System;
using System.Collections.Generic;
using System.IO;
using System.Text.Json;
using System.Threading;
using System.Threading.Channels;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging.Abstractions;
using OpenIPC.Viewer.Core.RemoteAccess;
using OpenIPC.Viewer.Infrastructure.Streq;
using Xunit;

namespace OpenIPC.Viewer.Infrastructure.Tests;

public sealed class OutOfProcessOverlayLibraryTests
{
    private static bool RuntimesHelperOnly(string path) =>
        path.Contains("runtimes", StringComparison.Ordinal)
        && path.EndsWith(OutOfProcessOverlayLibrary.HelperFileName, StringComparison.Ordinal);

    [Fact]
    public async Task ProbeAvailabilityAsync_returns_NotBundled_when_helper_missing()
    {
        var starts = 0;
        using var lib = new OutOfProcessOverlayLibrary(
            "/app",
            _ => false,
            _ =>
            {
                starts++;
                return null;
            });

        var result = await lib.ProbeAvailabilityAsync(forceRetry: false, CancellationToken.None);

        Assert.Equal(NativeOverlayAvailability.NotBundled, result);
        Assert.Equal(NativeOverlayAvailability.NotBundled, lib.Availability);
        Assert.False(lib.IsAvailable);
        Assert.Equal(0, starts);
    }

    [Fact]
    public async Task ProbeAvailabilityAsync_returns_LoadFailed_when_helper_fails_ping_and_supports_retry()
    {
        var shouldFail = true;
        var starts = 0;
        var availableSeen = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var lib = new OutOfProcessOverlayLibrary(
            "/app",
            RuntimesHelperOnly,
            _ =>
            {
                starts++;
                if (shouldFail)
                    return new FakeHelperTransport((_, _) => null); // simulates immediate helper EOF
                return new FakeHelperTransport((id, op) => op switch
                {
                    "ping" => Reply(id, true, 1),
                    "quit" => Reply(id, true, 0),
                    _ => Reply(id, false, -99),
                });
            },
            pingTimeout: TimeSpan.FromMilliseconds(200),
            controlTimeout: TimeSpan.FromMilliseconds(500));

        lib.AvailabilityChanged += (_, _) =>
        {
            if (lib.Availability == NativeOverlayAvailability.Available)
                availableSeen.TrySetResult();
        };

        var first = await lib.ProbeAvailabilityAsync(forceRetry: false, CancellationToken.None);
        Assert.Equal(NativeOverlayAvailability.LoadFailed, first);
        Assert.False(lib.IsAvailable);

        // Non-forced probe returns cached LoadFailed without respawning.
        var cached = await lib.ProbeAvailabilityAsync(forceRetry: false, CancellationToken.None);
        Assert.Equal(NativeOverlayAvailability.LoadFailed, cached);
        Assert.Equal(1, starts);

        // Forced retry respawns and succeeds.
        shouldFail = false;
        var retried = await lib.ProbeAvailabilityAsync(forceRetry: true, CancellationToken.None);
        Assert.Equal(NativeOverlayAvailability.Available, retried);
        Assert.True(lib.IsAvailable);
        Assert.Equal(2, starts);
        await availableSeen.Task.WaitAsync(TimeSpan.FromSeconds(2));
    }

    [Fact]
    public async Task Operations_round_trip_over_json_rpc_and_recover_after_transport_failure()
    {
        var failNext = false;
        var spawned = 0;
        using var lib = new OutOfProcessOverlayLibrary(
            "/app",
            RuntimesHelperOnly,
            _ =>
            {
                spawned++;
                return new FakeHelperTransport((id, op) =>
                {
                    if (failNext)
                        throw new IOException("broken pipe");
                    return op switch
                    {
                        "ping" => Reply(id, true, 1),
                        "open" => Reply(id, true, 7),
                        "forward_tcp" => Reply(id, true, 43210),
                        "probe_tcp" => Reply(id, true, 1),
                        "ipc_set" => Reply(id, true, 1),
                        "peer_handshake" => $$$"""{"id":{{{id}}},"ok":true,"code":1700000420,"rx_bytes":98765}""",
                        "close" => Reply(id, true, 0),
                        "quit" => Reply(id, true, 0),
                        _ => Reply(id, false, -99),
                    };
                });
            },
            pingTimeout: TimeSpan.FromSeconds(1),
            controlTimeout: TimeSpan.FromSeconds(1));

        Assert.Equal(NativeOverlayAvailability.Available, await lib.ProbeAvailabilityAsync(false, CancellationToken.None));
        var h = lib.Open("private_key=00\n", "10.80.1.2", 1280);
        Assert.True(h > 0);
        Assert.Equal(43210, lib.ForwardTcp(h, "10.80.1.3", 554));
        Assert.Equal(1, lib.ProbeTcp(h, "10.80.1.3", 554, 1500));
        Assert.Equal(1, lib.IpcSet(h, "public_key=aa\n"));
        Assert.Equal(1700000420L, lib.GetPeerHandshake(h, "aa", out var rxBytes));
        Assert.Equal(98765L, rxBytes);

        // Simulate helper crash mid-call -> transitions to LoadFailed and returns negative error code.
        failNext = true;
        Assert.Equal(-10, lib.ForwardTcp(h, "10.80.1.3", 554));
        Assert.Equal(NativeOverlayAvailability.LoadFailed, lib.Availability);

        // Forced retry respawns the helper cleanly.
        failNext = false;
        Assert.Equal(NativeOverlayAvailability.Available, await lib.ProbeAvailabilityAsync(true, CancellationToken.None));
        Assert.Equal(2, spawned);
    }

    [Fact]
    public async Task Stalled_helper_times_out_and_Dispose_completes_promptly()
    {
        FakeHelperTransport? activeTransport = null;
        using var lib = new OutOfProcessOverlayLibrary(
            "/app",
            RuntimesHelperOnly,
            _ =>
            {
                activeTransport = new FakeHelperTransport((id, op) => op switch
                {
                    "ping" => Reply(id, true, 1),
                    "open" => Reply(id, true, 1),
                    _ => FakeHelperTransport.StallSentinel, // never replies
                });
                return activeTransport;
            },
            pingTimeout: TimeSpan.FromMilliseconds(300),
            controlTimeout: TimeSpan.FromMilliseconds(200));

        Assert.Equal(NativeOverlayAvailability.Available, await lib.ProbeAvailabilityAsync(false, CancellationToken.None));
        var h = lib.Open("private_key=00\n", "10.80.1.2", 1280);
        Assert.True(h > 0);

        // Stalled forward_tcp must time out promptly, abort the helper, and mark LoadFailed.
        Assert.Equal(-10, lib.ForwardTcp(h, "10.80.1.3", 554));
        Assert.Equal(NativeOverlayAvailability.LoadFailed, lib.Availability);
        Assert.True(activeTransport!.WasAborted);

        // Dispose must not block even if the helper never replies to quit.
        var disposeTask = Task.Run(() => lib.Dispose());
        await disposeTask.WaitAsync(TimeSpan.FromSeconds(2));
    }

    [Fact]
    public async Task Idle_helper_exit_invalidates_active_tunnel_and_notifies_observers_asynchronously()
    {
        FakeHelperTransport? activeTransport = null;
        using var lib = new OutOfProcessOverlayLibrary(
            "/app",
            RuntimesHelperOnly,
            _ =>
            {
                activeTransport = new FakeHelperTransport((id, op) => op switch
                {
                    "ping" => Reply(id, true, 1),
                    "open" => Reply(id, true, 1),
                    "quit" => Reply(id, true, 0),
                    _ => Reply(id, true, 1),
                });
                return activeTransport;
            });

        using var tunnel = new NativeOverlayTunnel(NullLogger<NativeOverlayTunnel>.Instance, lib);
        var notifiedDown = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        tunnel.AvailabilityChanged += (_, _) =>
        {
            if (!tunnel.IsUp && tunnel.NativeAvailability == NativeOverlayAvailability.LoadFailed)
                notifiedDown.TrySetResult(true);
        };

        Assert.Equal(NativeOverlayAvailability.Available, await tunnel.ProbeNativeAvailabilityAsync(false, CancellationToken.None));
        Assert.True(tunnel.TryStart(
            Convert.ToBase64String(new byte[32]),
            new OpenIPC.Viewer.Core.Streq.StreqJoinMaterial(
                Kind: "Wireguard",
                OverlayIp: "10.80.1.2",
                HubEndpoint: "1.2.3.4:51820",
                HubPublicKey: Convert.ToBase64String(new byte[32]),
                NetworkSubnet: "10.80.0.0/16",
                HubOverlayIp: "10.80.1.1")));
        Assert.True(tunnel.IsUp);

        // Simulate idle child exit with no RPC in flight.
        activeTransport!.SimulateUnexpectedExit();

        Assert.True(await notifiedDown.Task.WaitAsync(TimeSpan.FromSeconds(2)));
        Assert.False(tunnel.IsUp);
        Assert.Equal(NativeOverlayAvailability.LoadFailed, tunnel.NativeAvailability);
    }

    [Fact]
    public async Task Restarted_helper_reusing_raw_handle_rejects_stale_managed_handle()
    {
        FakeHelperTransport? activeTransport = null;
        using var lib = new OutOfProcessOverlayLibrary(
            "/app",
            RuntimesHelperOnly,
            _ =>
            {
                activeTransport = new FakeHelperTransport((id, op) => op switch
                {
                    "ping" => Reply(id, true, 1),
                    "open" => Reply(id, true, 1), // every new helper starts raw handle IDs at 1
                    "forward_tcp" => Reply(id, true, 41234),
                    "quit" => Reply(id, true, 0),
                    _ => Reply(id, true, 1),
                });
                return activeTransport;
            });

        Assert.Equal(NativeOverlayAvailability.Available, await lib.ProbeAvailabilityAsync(false, CancellationToken.None));
        var oldHandle = lib.Open("private_key=00\n", "10.80.1.2", 1280);
        Assert.True(oldHandle > 0);

        // Crash and restart helper; new helper also allocates raw handle 1.
        activeTransport!.SimulateUnexpectedExit();
        Assert.Equal(NativeOverlayAvailability.Available, await lib.ProbeAvailabilityAsync(true, CancellationToken.None));
        var newHandle = lib.Open("private_key=00\n", "10.80.1.2", 1280);
        Assert.True(newHandle > 0);
        Assert.NotEqual(oldHandle, newHandle);

        // Stale managed handle must be rejected without touching the new helper.
        Assert.Equal(-2, lib.ForwardTcp(oldHandle, "10.80.1.3", 554));
        Assert.Equal(41234, lib.ForwardTcp(newHandle, "10.80.1.3", 554));
    }

    [Fact]
    public async Task Concurrent_probe_does_not_block_healthy_camera_probe()
    {
        var slowProbeStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseSlowProbe = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        using var lib = new OutOfProcessOverlayLibrary(
            "/app",
            RuntimesHelperOnly,
            _ => new FakeHelperTransport((id, op, targetIp) =>
            {
                if (op == "probe_tcp" && targetIp == "10.80.1.99")
                {
                    slowProbeStarted.TrySetResult();
                    releaseSlowProbe.Task.Wait(TimeSpan.FromSeconds(5));
                    return Reply(id, true, -5);
                }
                return op switch
                {
                    "ping" => Reply(id, true, 1),
                    "open" => Reply(id, true, 1),
                    "probe_tcp" => Reply(id, true, 1),
                    "quit" => Reply(id, true, 0),
                    _ => Reply(id, true, 1),
                };
            }));

        Assert.Equal(NativeOverlayAvailability.Available, await lib.ProbeAvailabilityAsync(false, CancellationToken.None));
        var h = lib.Open("private_key=00\n", "10.80.1.2", 1280);

        var slowTask = Task.Run(() => lib.ProbeTcp(h, "10.80.1.99", 554, 3000));
        await slowProbeStarted.Task.WaitAsync(TimeSpan.FromSeconds(2));

        // Healthy camera probe finishes while the slow probe is still blocked.
        var fastTask = Task.Run(() => lib.ProbeTcp(h, "10.80.1.10", 554, 3000));
        Assert.Equal(1, await fastTask.WaitAsync(TimeSpan.FromSeconds(2)));

        releaseSlowProbe.TrySetResult();
        Assert.Equal(-5, await slowTask.WaitAsync(TimeSpan.FromSeconds(2)));
    }

    [Fact]
    public async Task Delayed_failure_from_retired_transport_cannot_overwrite_healthy_replacement()
    {
        var transports = new List<FakeHelperTransport>();
        using var lib = new OutOfProcessOverlayLibrary(
            "/app",
            RuntimesHelperOnly,
            _ =>
            {
                var t = new FakeHelperTransport((id, op) => op switch
                {
                    "ping" => Reply(id, true, 1),
                    "quit" => Reply(id, true, 0),
                    _ => Reply(id, true, 1),
                });
                transports.Add(t);
                return t;
            });

        Assert.Equal(NativeOverlayAvailability.Available, await lib.ProbeAvailabilityAsync(false, CancellationToken.None));
        var first = transports[0];

        // Force a replacement transport while the first is retired.
        first.SimulateUnexpectedExit();
        Assert.Equal(NativeOverlayAvailability.Available, await lib.ProbeAvailabilityAsync(true, CancellationToken.None));
        Assert.Equal(2, transports.Count);

        // Late exit event from retired transport must not flip availability back to LoadFailed.
        first.FireExitAgain();
        Assert.Equal(NativeOverlayAvailability.Available, lib.Availability);
        Assert.True(lib.IsAvailable);
    }

    private static string Reply(long id, bool ok, long code) =>
        $$$"""{"id":{{{id}}},"ok":{{{(ok ? "true" : "false")}}},"code":{{{code}}}}""";

    private sealed class FakeHelperTransport : OutOfProcessOverlayLibrary.IHelperTransport
    {
        public const string StallSentinel = "__STALL__";

        private readonly Func<long, string, string?, string?> _handler;
        private readonly Channel<string?> _replies = Channel.CreateUnbounded<string?>();
        private int _alive = 1;

        public bool WasAborted { get; private set; }
        public string? DiagnosticSummary => "fake";
        public event Action? Exited;

        public FakeHelperTransport(Func<long, string, string?> handler)
            : this((id, op, _) => handler(id, op))
        {
        }

        public FakeHelperTransport(Func<long, string, string?, string?> handler) => _handler = handler;

        public bool IsAlive => Volatile.Read(ref _alive) != 0;

        public void WriteLine(string requestLine)
        {
            if (!IsAlive)
                throw new IOException("closed");

            using var doc = JsonDocument.Parse(requestLine);
            var id = doc.RootElement.TryGetProperty("id", out var idEl) ? idEl.GetInt64() : 0;
            var op = doc.RootElement.GetProperty("op").GetString() ?? "";
            var targetIp = doc.RootElement.TryGetProperty("target_ip", out var ipEl) ? ipEl.GetString() : null;

            if (op == "probe_tcp")
            {
                // Mirror Go helper's concurrent probe_tcp execution.
                _ = Task.Run(() =>
                {
                    var reply = _handler(id, op, targetIp);
                    if (reply != StallSentinel)
                        _replies.Writer.TryWrite(reply);
                });
                return;
            }

            var syncReply = _handler(id, op, targetIp);
            if (syncReply != StallSentinel)
                _replies.Writer.TryWrite(syncReply);
        }

        public async Task<string?> ReadLineAsync(CancellationToken ct)
        {
            try
            {
                return await _replies.Reader.ReadAsync(ct).ConfigureAwait(false);
            }
            catch (ChannelClosedException)
            {
                return null;
            }
        }

        public void SimulateUnexpectedExit()
        {
            Volatile.Write(ref _alive, 0);
            _replies.Writer.TryComplete();
            Exited?.Invoke();
        }

        public void FireExitAgain() => Exited?.Invoke();

        public void Abort()
        {
            WasAborted = true;
            Volatile.Write(ref _alive, 0);
            _replies.Writer.TryComplete();
        }

        public void Dispose() => Abort();
    }
}
