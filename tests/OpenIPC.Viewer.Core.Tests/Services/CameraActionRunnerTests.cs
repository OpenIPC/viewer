using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using OpenIPC.Viewer.Core.Entities;
using OpenIPC.Viewer.Core.Services;
using OpenIPC.Viewer.Core.Ssh;
using Xunit;

namespace OpenIPC.Viewer.Core.Tests.Services;

public sealed class CameraActionRunnerTests
{
    private static readonly CameraAction Action =
        new(default, null, "Open door", "gpio set 0", null, RequireConfirmation: true, SortOrder: 0);

    [Fact]
    public async Task RunAsync_Success_CapturesOutput()
    {
        var factory = new FakeFactory(_ => new FakeSession(new CommandResult(0, "ok", "")));
        var runner = new CameraActionRunner(factory, new FakeResolver(HasEndpoint: true));

        var result = await runner.RunAsync(Action, Cam(), CancellationToken.None);

        Assert.True(result.Success);
        Assert.Equal(0, result.ExitCode);
        Assert.Equal("ok", result.Output);
        Assert.Null(result.Error);
        Assert.True(factory.Created.Single().Disposed);
    }

    [Fact]
    public async Task RunAsync_NonZeroExit_ReportsStderr()
    {
        var factory = new FakeFactory(_ => new FakeSession(new CommandResult(1, "", "no such pin")));
        var runner = new CameraActionRunner(factory, new FakeResolver(HasEndpoint: true));

        var result = await runner.RunAsync(Action, Cam(), CancellationToken.None);

        Assert.False(result.Success);
        Assert.Equal(1, result.ExitCode);
        Assert.Equal("no such pin", result.Error);
    }

    [Fact]
    public async Task RunAsync_NoCredentials_FailsWithoutOpeningSession()
    {
        var factory = new FakeFactory(_ => throw new InvalidOperationException("should not create"));
        var runner = new CameraActionRunner(factory, new FakeResolver(HasEndpoint: false));

        var result = await runner.RunAsync(Action, Cam(), CancellationToken.None);

        Assert.False(result.Success);
        Assert.Null(result.ExitCode);
        Assert.Contains("credential", result.Error, StringComparison.OrdinalIgnoreCase);
        Assert.Empty(factory.Created);
    }

    [Fact]
    public async Task RunAsync_ConnectThrows_ReturnsFailureNotException()
    {
        var factory = new FakeFactory(_ => new FakeSession(connectError: new TimeoutException("unreachable")));
        var runner = new CameraActionRunner(factory, new FakeResolver(HasEndpoint: true));

        var result = await runner.RunAsync(Action, Cam(), CancellationToken.None);

        Assert.False(result.Success);
        Assert.Equal("unreachable", result.Error);
    }

    [Fact]
    public async Task RunManyAsync_OneResultPerCamera_InOrder()
    {
        var factory = new FakeFactory(_ => new FakeSession(new CommandResult(0, "ok", "")));
        var runner = new CameraActionRunner(factory, new FakeResolver(HasEndpoint: true));
        var cams = new[] { Cam(), Cam(), Cam() };

        var results = await runner.RunManyAsync(Action, cams, CancellationToken.None);

        Assert.Equal(cams.Select(c => c.Id), results.Select(r => r.CameraId));
        Assert.All(results, r => Assert.True(r.Success));
    }

    [Fact]
    public async Task RunManyAsync_Empty_ReturnsEmpty()
    {
        var factory = new FakeFactory(_ => throw new InvalidOperationException());
        var runner = new CameraActionRunner(factory, new FakeResolver(HasEndpoint: true));

        var results = await runner.RunManyAsync(Action, Array.Empty<Camera>(), CancellationToken.None);

        Assert.Empty(results);
    }

    private static Camera Cam() => new(
        CameraId.New(), null, "cam", "10.0.0.5", null, 80,
        new Uri("rtsp://10.0.0.5/main"), null,
        null, null, false, null, null, null, true, false, false, 0,
        DateTime.UtcNow, DateTime.UtcNow);

    private sealed class FakeResolver : ISshEndpointResolver
    {
        private readonly bool _hasEndpoint;
        public FakeResolver(bool HasEndpoint) => _hasEndpoint = HasEndpoint;

        public Task<SshEndpoint?> GetSshEndpointAsync(Camera camera, CancellationToken ct) =>
            Task.FromResult(_hasEndpoint
                ? new SshEndpoint(camera.Host, 22, "root", new SshAuth.Password("x"))
                : null);
    }

    private sealed class FakeFactory : ISshSessionFactory
    {
        private readonly Func<int, FakeSession> _make;
        public List<FakeSession> Created { get; } = new();
        public FakeFactory(Func<int, FakeSession> make) => _make = make;

        public ISshSession Create()
        {
            var session = _make(Created.Count);
            Created.Add(session);
            return session;
        }
    }

    private sealed class FakeSession : ISshSession
    {
        private readonly CommandResult _result;
        private readonly Exception? _connectError;
        public bool Disposed { get; private set; }

        public FakeSession(CommandResult? result = null, Exception? connectError = null)
        {
            _result = result ?? new CommandResult(0, "", "");
            _connectError = connectError;
        }

        public Task ConnectAsync(SshEndpoint endpoint, CancellationToken ct) =>
            _connectError is null ? Task.CompletedTask : Task.FromException(_connectError);

        public Task<CommandResult> ExecAsync(string command, CancellationToken ct) =>
            Task.FromResult(_result);

        public ValueTask DisposeAsync()
        {
            Disposed = true;
            return ValueTask.CompletedTask;
        }

        public Task<ISshShell> OpenShellAsync(uint columns, uint rows, CancellationToken ct) =>
            throw new NotSupportedException();
        public IAsyncEnumerable<RemoteEntry> ListAsync(string path, CancellationToken ct) =>
            throw new NotSupportedException();
        public Task DownloadAsync(string remotePath, string localPath, IProgress<long>? progress, CancellationToken ct) =>
            throw new NotSupportedException();
        public Task UploadAsync(string localPath, string remotePath, IProgress<long>? progress, CancellationToken ct) =>
            throw new NotSupportedException();
        public Task DeleteAsync(string remotePath, CancellationToken ct) =>
            throw new NotSupportedException();
        public Task CreateDirectoryAsync(string remotePath, CancellationToken ct) =>
            throw new NotSupportedException();
    }
}
