using System;
using System.Collections.Generic;
using System.IO;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace OpenIPC.Viewer.Plugins.Hosting;

// User's explicit on/off choices, in <appdata>/plugins.json. Absence of an entry
// means "no opinion" and defers to the manifest's enabledByDefault — that split
// is what lets an enterprise plugin ship disabled while still being switchable
// from the UI without rewriting its manifest.
public sealed class PluginEnablementStore
{
    private const string FileName = "plugins.json";

    private static readonly JsonSerializerOptions Options = new()
    {
        PropertyNameCaseInsensitive = true,
        WriteIndented = true,
    };

    private readonly string _path;
    private readonly Dictionary<string, bool> _choices = new(StringComparer.Ordinal);

    public PluginEnablementStore(string appDataDirectory)
    {
        _path = Path.Combine(appDataDirectory, FileName);
        Load();
    }

    public bool IsEnabled(string pluginId, bool enabledByDefault) =>
        _choices.TryGetValue(pluginId, out var choice) ? choice : enabledByDefault;

    public void SetEnabled(string pluginId, bool enabled)
    {
        _choices[pluginId] = enabled;
        Save();
    }

    private void Load()
    {
        if (!File.Exists(_path))
        {
            return;
        }

        try
        {
            var state = JsonSerializer.Deserialize<State>(File.ReadAllText(_path), Options);
            if (state?.Plugins is null)
            {
                return;
            }

            foreach (var (id, enabled) in state.Plugins)
            {
                _choices[id] = enabled;
            }
        }
        catch (Exception ex) when (ex is IOException or JsonException or UnauthorizedAccessException)
        {
            // A corrupt choices file must not block startup: fall back to
            // manifest defaults, and the next Save rewrites it cleanly.
        }
    }

    private void Save()
    {
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(_path)!);
            File.WriteAllText(_path, JsonSerializer.Serialize(new State { Plugins = _choices }, Options));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // Read-only app data — the choice still applies to this run.
        }
    }

    private sealed class State
    {
        [JsonPropertyName("plugins")]
        public Dictionary<string, bool>? Plugins { get; set; }
    }
}
