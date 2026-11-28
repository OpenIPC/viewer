using System.Collections.Generic;
using System.IO;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging;
using OpenIPC.Viewer.Core.Platform;
using OpenIPC.Viewer.Core.Streq;

namespace OpenIPC.Viewer.Infrastructure.Streq;

/// <summary>
/// Pinned cloud node keys in <c>streq_node_keys.json</c> under the app data dir, next to the SSH
/// known hosts and built the same way: loaded once, writes serialized through a lock, replaced via a
/// temp file so a crash mid-write cannot leave half a file.
/// </summary>
public sealed class JsonFileNodeKeyStore : INodeKeyStore
{
    private static readonly JsonSerializerOptions JsonOpts = new() { WriteIndented = true };

    private readonly string _path;
    private readonly ILogger<JsonFileNodeKeyStore> _logger;
    private readonly object _gate = new();
    private Dictionary<string, string>? _map;

    public JsonFileNodeKeyStore(IFileSystem fs, ILogger<JsonFileNodeKeyStore> logger)
    {
        _path = Path.Combine(fs.AppDataDir.FullName, "streq_node_keys.json");
        _logger = logger;
    }

    public Task<string?> GetAsync(string nodeId, CancellationToken ct)
    {
        lock (_gate)
        {
            return Task.FromResult(Load().TryGetValue(nodeId, out var v) ? v : null);
        }
    }

    public Task SetAsync(string nodeId, string fingerprint, CancellationToken ct)
    {
        lock (_gate)
        {
            var map = Load();
            map[nodeId] = fingerprint;
            Save(map);
        }
        return Task.CompletedTask;
    }

    public Task RemoveAsync(string nodeId, CancellationToken ct)
    {
        lock (_gate)
        {
            var map = Load();
            if (map.Remove(nodeId))
                Save(map);
        }
        return Task.CompletedTask;
    }

    private Dictionary<string, string> Load()
    {
        if (_map is not null)
            return _map;
        try
        {
            if (File.Exists(_path))
            {
                using var stream = File.OpenRead(_path);
                _map = JsonSerializer.Deserialize<Dictionary<string, string>>(stream, JsonOpts);
            }
        }
        catch (System.Exception ex)
        {
            _logger.LogWarning(ex, "Failed to read streq_node_keys.json — starting empty");
        }
        return _map ??= new Dictionary<string, string>();
    }

    private void Save(Dictionary<string, string> map)
    {
        try
        {
            var tmp = _path + ".tmp";
            using (var stream = File.Create(tmp))
                JsonSerializer.Serialize(stream, map, JsonOpts);
            File.Move(tmp, _path, overwrite: true);
        }
        catch (System.Exception ex)
        {
            _logger.LogWarning(ex, "Failed to write streq_node_keys.json");
        }
    }
}
