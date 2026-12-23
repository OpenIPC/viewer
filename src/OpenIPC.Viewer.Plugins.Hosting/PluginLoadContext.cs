using System.Reflection;
using System.Runtime.Loader;

namespace OpenIPC.Viewer.Plugins.Hosting;

// One load context per plugin, so two plugins can ship different versions of
// the same helper library without a fight.
//
// The critical rule is the opposite of isolation: contract assemblies must NOT
// be loaded twice, or the plugin's IViewerPlugin would be a *different type*
// from ours and the cast would fail with a maddening "unable to cast X to X".
// So anything the default context already has (our Core/Abstractions, the
// Microsoft.Extensions.* stack, the BCL) is deliberately resolved from there,
// and only what the plugin brings privately loads into this context.
internal sealed class PluginLoadContext : AssemblyLoadContext
{
    private readonly AssemblyDependencyResolver _resolver;

    public PluginLoadContext(string entryAssemblyPath, string name)
        : base(name, isCollectible: false)
    {
        _resolver = new AssemblyDependencyResolver(entryAssemblyPath);
    }

    protected override Assembly? Load(AssemblyName assemblyName)
    {
        if (assemblyName.Name is null)
        {
            return null;
        }

        foreach (var loaded in Default.Assemblies)
        {
            if (string.Equals(loaded.GetName().Name, assemblyName.Name, System.StringComparison.Ordinal))
            {
                return loaded;
            }
        }

        var path = _resolver.ResolveAssemblyToPath(assemblyName);
        return path is null ? null : LoadFromAssemblyPath(path);
    }

    protected override nint LoadUnmanagedDll(string unmanagedDllName)
    {
        var path = _resolver.ResolveUnmanagedDllToPath(unmanagedDllName);
        return path is null ? nint.Zero : LoadUnmanagedDllFromPath(path);
    }
}
