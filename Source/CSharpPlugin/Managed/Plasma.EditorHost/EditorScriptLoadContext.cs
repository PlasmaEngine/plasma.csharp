using System.Reflection;
using System.Runtime.Loader;
using Plasma.EditorApi;

namespace Plasma.EditorHost;

/// Collectible AssemblyLoadContext for an editor script assembly (either a single package's
/// editor-scripts or the project's EditorScripts assembly). Shares Plasma.EditorApi from the
/// host ALC so attribute and base-type identity always matches.
public sealed class EditorScriptLoadContext : AssemblyLoadContext
{
    private static readonly Assembly s_sharedEditorApi = typeof(EditorContext).Assembly;
    private static readonly Assembly s_sharedEditorHost = typeof(EditorBootstrap).Assembly;

    private readonly string _shadowDirectory;
    private IReadOnlyList<EditorScriptLoadContext> _dependencyContexts;
    private readonly Dictionary<string, Assembly> _loadedByName = new(StringComparer.OrdinalIgnoreCase);
    private Assembly? _mainAssembly;

    public string ShadowDirectory => _shadowDirectory;
    public Assembly MainAssembly => _mainAssembly ?? throw new ObjectDisposedException(nameof(EditorScriptLoadContext));

    public EditorScriptLoadContext(
        string name,
        string sourceAssemblyPath,
        string shadowDirectory,
        IReadOnlyList<EditorScriptLoadContext>? dependencyContexts = null)
        : base(name, isCollectible: true)
    {
        _shadowDirectory = shadowDirectory;
        _dependencyContexts = dependencyContexts ?? [];

        Directory.CreateDirectory(_shadowDirectory);

        string sourceDir = Path.GetDirectoryName(Path.GetFullPath(sourceAssemblyPath))!;
        string fileName = Path.GetFileName(sourceAssemblyPath);
        string shadowDll = Path.Combine(_shadowDirectory, fileName);
        File.Copy(sourceAssemblyPath, shadowDll, overwrite: true);

        string sourcePdb = Path.ChangeExtension(sourceAssemblyPath, ".pdb");
        string shadowPdb = Path.ChangeExtension(shadowDll, ".pdb");
        if (File.Exists(sourcePdb))
            File.Copy(sourcePdb, shadowPdb, overwrite: true);

        foreach (string dll in Directory.EnumerateFiles(sourceDir, "*.dll"))
        {
            string dllName = Path.GetFileName(dll);
            if (string.Equals(dllName, fileName, StringComparison.OrdinalIgnoreCase))
                continue;
            if (string.Equals(dllName, "Plasma.EditorApi.dll", StringComparison.OrdinalIgnoreCase) ||
                string.Equals(dllName, "Plasma.EditorHost.dll", StringComparison.OrdinalIgnoreCase))
                continue;

            string dest = Path.Combine(_shadowDirectory, dllName);
            if (!File.Exists(dest))
                File.Copy(dll, dest, overwrite: true);
        }

        _mainAssembly = LoadFromAssemblyPath(shadowDll);
        string? asmName = _mainAssembly.GetName().Name;
        if (!string.IsNullOrEmpty(asmName))
            _loadedByName[asmName] = _mainAssembly;
    }

    internal void ReleaseAndUnload()
    {
        _mainAssembly = null;
        _loadedByName.Clear();
        _dependencyContexts = [];
        Unload();
    }

    internal bool TryGetLoadedAssembly(string simpleName, out Assembly? assembly)
        => _loadedByName.TryGetValue(simpleName, out assembly);

    protected override Assembly? Load(AssemblyName assemblyName)
    {
        if (AssemblyName.ReferenceMatchesDefinition(assemblyName, s_sharedEditorApi.GetName()))
            return s_sharedEditorApi;
        if (AssemblyName.ReferenceMatchesDefinition(assemblyName, s_sharedEditorHost.GetName()))
            return s_sharedEditorHost;

        string? name = assemblyName.Name;
        if (string.IsNullOrEmpty(name))
            return null;

        if (_loadedByName.TryGetValue(name, out Assembly? cached))
            return cached;

        foreach (var dep in _dependencyContexts)
        {
            if (dep.TryGetLoadedAssembly(name, out Assembly? depAsm) && depAsm != null)
                return depAsm;
        }

        string candidate = Path.Combine(_shadowDirectory, name + ".dll");
        if (File.Exists(candidate))
        {
            Assembly loaded = LoadFromAssemblyPath(candidate);
            _loadedByName[name] = loaded;
            return loaded;
        }

        return null;
    }
}
