using System;
using System.Collections.Generic;
using System.IO;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using OpenIPC.Viewer.Core.RemoteAccess;
using OpenIPC.Viewer.Infrastructure.Streq;
using Xunit;

namespace OpenIPC.Viewer.Infrastructure.Tests;

public sealed class OutOfProcessOverlayLibraryTests
{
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
        var changes = new List<NativeOverlayAvailability>();
        using var lib = new OutOfProcessOverlayLibrary(
            "/app",
            p => p.Contains("runtimes", StringComparison.Ordinal) && p.EndsWith(OutOfProcessOverlayLibrary.HelperFileName, StringComparison.Ordinal),
            _ =>
            {
                starts++;
                if (shouldFail)
                    return new FakeHelperTransport(_ => null); // simulates immediate helper crash
                return new FakeHelperTransport(req => req switch
                {
                    "ping" => """{"ok":true,"code":1}""",
                    "quit" => """{"ok":true,"code":0}""",
                    _ => """{"ok":false,"code":-99}""",
                });
            });
        lib.AvailabilityChanged += (_, _) => changes.Add(lib.Availability);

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
        Assert.Equal(new[] { NativeOverlayAvailability.LoadFailed, NativeOverlayAvailability.Available }, changes);
    }

    [Fact]
    public async Task Operations_round_trip_over_json_rpc_and_recover_after_transport_failure()
    {
        var failNext = false;
        var spawned = 0;
        using var lib = new OutOfProcessOverlayLibrary(
            "/app",
            p => p.EndsWith(OutOfProcessOverlayLibrary.HelperFileName, StringComparison.Ordinal),
            _ =>
            {
                spawned++;
                return new FakeHelperTransport(op =>
                {
                    if (failNext)
                        throw new IOException("broken pipe");
                    return op switch
                    {
                        "ping" => """{"ok":true,"code":1}""",
                        "open" => """{"ok":true,"code":7}""",
                        "forward_tcp" => """{"ok":true,"code":43210}""",
                        "probe_tcp" => """{"ok":true,"code":1}""",
                        "ipc_set" => """{"ok":true,"code":1}""",
                        "peer_handshake" => """{"ok":true,"code":1700000420,"rx_bytes":98765}""",
                        "close" => """{"ok":true,"code":0}""",
                        "quit" => """{"ok":true,"code":0}""",
                        _ => """{"ok":false,"code":-99}""",
                    };
                });
            });

        Assert.Equal(NativeOverlayAvailability.Available, await lib.ProbeAvailabilityAsync(false, CancellationToken.None));
        Assert.Equal(7, lib.Open("private_key=00\n", "10.80.1.2", 1280));
        Assert.Equal(43210, lib.ForwardTcp(7, "10.80.1.3", 554));
        Assert.Equal(1, lib.ProbeTcp(7, "10.80.1.3", 554, 1500));
        Assert.Equal(1, lib.IpcSet(7, "public_key=aa\n"));
        Assert.Equal(1700000420L, lib.GetPeerHandshake(7, "aa", out var rxBytes));
        Assert.Equal(98765L, rxBytes);
        lib.Close(7);

        // Simulate helper crash mid-call -> transitions to LoadFailed and returns negative error code.
        failNext = true;
        Assert.Equal(-10, lib.ForwardTcp(7, "10.80.1.3", 554));
        Assert.Equal(NativeOverlayAvailability.LoadFailed, lib.Availability);

        // Forced retry respawns the helper cleanly.
        failNext = false;
        Assert.Equal(NativeOverlayAvailability.Available, await lib.ProbeAvailabilityAsync(true, CancellationToken.None));
        Assert.Equal(2, spawned);
    }

    private sealed class FakeHelperTransport : OutOfProcessOverlayLibrary.IHelperTransport
    {
        private readonly Func<string, string?> _handler;
        private bool _disposed;

        public FakeHelperTransport(Func<string, string?> handler) => _handler = handler;

        public bool IsAlive => !_disposed;

        public string? ExchangeLine(string requestLine)
        {
            using var doc = JsonDocument.Parse(requestLine);
            var op = doc.RootElement.GetProperty("op").GetString() ?? "";
            return _handler(op);
        }

        public void Dispose() => _disposed = true;
    }
}
