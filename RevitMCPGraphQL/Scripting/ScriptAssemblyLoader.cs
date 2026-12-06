using System.IO;
using System.Reflection;
#if NET
using System.Runtime.Loader;
#endif

namespace RevitMCPGraphQL.Scripting;

/// <summary>
/// Loads script / user assemblies from bytes (never locks the file, so a DLL can be rebuilt and re-run at once).
/// On .NET (Revit 2025+) each run gets a collectible AssemblyLoadContext that is unloaded afterwards.
/// On .NET Framework (Revit 2024) assemblies are loaded from bytes into the AppDomain (cannot be unloaded).
/// </summary>
internal sealed class ScriptAssemblyLoader : IDisposable
{
    private readonly string? _probeDirectory;
#if NET
    private readonly ScriptLoadContext _alc;
#endif

    public ScriptAssemblyLoader(string? probeDirectory)
    {
        _probeDirectory = probeDirectory;
#if NET
        _alc = new ScriptLoadContext(probeDirectory);
#endif
    }

    public Assembly LoadFromBytes(byte[] image, byte[]? pdb = null)
    {
#if NET
        using var ms = new MemoryStream(image);
        using var pdbStream = pdb == null ? null : new MemoryStream(pdb);
        return _alc.LoadFromStream(ms, pdbStream);
#else
        return pdb == null ? Assembly.Load(image) : Assembly.Load(image, pdb);
#endif
    }

    public Assembly LoadFromFile(string path)
    {
        var bytes = File.ReadAllBytes(path);
        var pdbPath = Path.ChangeExtension(path, ".pdb");
        var pdb = File.Exists(pdbPath) ? File.ReadAllBytes(pdbPath) : null;
#if !NET
        AppDomain.CurrentDomain.AssemblyResolve += ResolveFromProbeDirectory;
#endif
        return LoadFromBytes(bytes, pdb);
    }

#if !NET
    private Assembly? ResolveFromProbeDirectory(object? sender, ResolveEventArgs e)
    {
        if (_probeDirectory == null) return null;
        var name = new AssemblyName(e.Name).Name;
        var loaded = AppDomain.CurrentDomain.GetAssemblies().FirstOrDefault(a => a.GetName().Name == name);
        if (loaded != null) return loaded;
        var candidate = Path.Combine(_probeDirectory, name + ".dll");
        return File.Exists(candidate) ? Assembly.Load(File.ReadAllBytes(candidate)) : null;
    }
#endif

    public void Dispose()
    {
#if NET
        _alc.Unload();
#else
        AppDomain.CurrentDomain.AssemblyResolve -= ResolveFromProbeDirectory;
#endif
    }

#if NET
    private sealed class ScriptLoadContext : AssemblyLoadContext
    {
        private readonly string? _probeDirectory;
        private readonly AssemblyLoadContext _hostContext;

        public ScriptLoadContext(string? probeDirectory) : base("RevitMCP script", isCollectible: true)
        {
            _probeDirectory = probeDirectory;
            // The add-in may live in its own (isolated) context in Revit 2026+: share its assemblies with scripts.
            _hostContext = GetLoadContext(typeof(ScriptAssemblyLoader).Assembly) ?? Default;
        }

        protected override Assembly? Load(AssemblyName name)
        {
            // 1) Already loaded by the add-in or Revit -> share it (same type identity, e.g. ScriptContext).
            var shared = _hostContext.Assemblies.FirstOrDefault(a => AssemblyName.ReferenceMatchesDefinition(name, a.GetName()))
                         ?? Default.Assemblies.FirstOrDefault(a => AssemblyName.ReferenceMatchesDefinition(name, a.GetName()));
            if (shared != null) return shared;

            // 2) Dependency shipped next to the user's DLL -> load from bytes (no file lock).
            if (_probeDirectory != null)
            {
                var candidate = Path.Combine(_probeDirectory, name.Name + ".dll");
                if (File.Exists(candidate))
                {
                    using var ms = new MemoryStream(File.ReadAllBytes(candidate));
                    return LoadFromStream(ms);
                }
            }

            // 3) Let the host context resolve it (it knows the add-in folder), else fall back to default.
            try { return _hostContext.LoadFromAssemblyName(name); }
            catch { return null; }
        }
    }
#endif
}
