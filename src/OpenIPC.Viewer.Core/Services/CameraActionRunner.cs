using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using OpenIPC.Viewer.Core.Entities;
using OpenIPC.Viewer.Core.Ssh;

namespace OpenIPC.Viewer.Core.Services;

/// <summary>
/// Opens a per-use SSH session and runs the action's command. A "run on all"
/// over a full 5×5 grid is bounded so it doesn't open 25 sockets at once —
/// OpenIPC devices have small connection backlogs.
/// </summary>
public sealed class CameraActionRunner : ICameraActionRunner
{
    private const int MaxConcurrency = 6;

    private readonly ISshSessionFactory _sessions;
    private readonly ISshEndpointResolver _resolver;

    public CameraActionRunner(ISshSessionFactory sessions, ISshEndpointResolver resolver)
    {
        _sessions = sessions;
        _resolver = resolver;
    }

    public async Task<CameraActionResult> RunAsync(CameraAction action, Camera camera, CancellationToken ct)
    {
        try
        {
            var endpoint = await _resolver.GetSshEndpointAsync(camera, ct).ConfigureAwait(false);
            if (endpoint is null)
                return CameraActionResult.Failed(camera.Id, "No SSH credentials configured for this camera.");

            await using var session = _sessions.Create();
            await session.ConnectAsync(endpoint, ct).ConfigureAwait(false);
            var result = await session.ExecAsync(action.Command, ct).ConfigureAwait(false);

            var error = result.Success
                ? null
                : string.IsNullOrWhiteSpace(result.StandardError)
                    ? $"Command exited with code {result.ExitCode}."
                    : result.StandardError.Trim();
            return new CameraActionResult(camera.Id, result.Success, result.ExitCode, result.StandardOutput, error);
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex)
        {
            return CameraActionResult.Failed(camera.Id, ex.Message);
        }
    }

    public async Task<IReadOnlyList<CameraActionResult>> RunManyAsync(
        CameraAction action, IReadOnlyList<Camera> cameras, CancellationToken ct)
    {
        if (cameras.Count == 0)
            return Array.Empty<CameraActionResult>();

        using var gate = new SemaphoreSlim(MaxConcurrency);
        var tasks = cameras.Select(async camera =>
        {
            await gate.WaitAsync(ct).ConfigureAwait(false);
            try { return await RunAsync(action, camera, ct).ConfigureAwait(false); }
            finally { gate.Release(); }
        });
        return await Task.WhenAll(tasks).ConfigureAwait(false);
    }
}
