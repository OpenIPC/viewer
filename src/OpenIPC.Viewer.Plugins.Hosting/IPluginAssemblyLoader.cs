using System;
using System.IO;
using System.Linq;
using System.Reflection;

namespace OpenIPC.Viewer.Plugins.Hosting;

// The one step of loading that touches the runtime. Behind an interface so the
// host's rules (manifest, integrity, enablement, error isolation) can be tested
// without building real plugin DLLs in the test run.
public interface IPluginAssemblyLoader
{
    // Returns the plugin instance, or null with a reason. Never throws.
    IViewerPlugin? Load(string entryAssemblyPath, string pluginId, out string error);
}

public sealed class AssemblyLoadContextPluginLoader : IPluginAssemblyLoader
{
    public IViewerPlugin? Load(string entryAssemblyPath, string pluginId, out string error)
    {
        try
        {
            if (!File.Exists(entryAssemblyPath))
            {
                error = $"entry assembly not found: {Path.GetFileName(entryAssemblyPath)}";
                return null;
            }

            var context = new PluginLoadContext(entryAssemblyPath, $"plugin:{pluginId}");
            var assembly = context.LoadFromAssemblyPath(entryAssemblyPath);

            var types = assembly.GetTypes()
                .Where(t => typeof(IViewerPlugin).IsAssignableFrom(t) && t is { IsAbstract: false, IsPublic: true })
                .ToList();

            if (types.Count == 0)
            {
                error = $"no public {nameof(IViewerPlugin)} implementation in {Path.GetFileName(entryAssemblyPath)}";
                return null;
            }

            if (types.Count > 1)
            {
                error = $"{types.Count} {nameof(IViewerPlugin)} implementations found; expected exactly one";
                return null;
            }

            if (Activator.CreateInstance(types[0]) is not IViewerPlugin plugin)
            {
                error = $"could not instantiate {types[0].FullName}";
                return null;
            }

            error = string.Empty;
            return plugin;
        }
        catch (Exception ex) when (ex is BadImageFormatException or FileLoadException or ReflectionTypeLoadException
                                       or TypeLoadException or MissingMethodException or TargetInvocationException
                                       or IOException or NotSupportedException)
        {
            error = $"{ex.GetType().Name}: {ex.Message}";
            return null;
        }
    }
}
