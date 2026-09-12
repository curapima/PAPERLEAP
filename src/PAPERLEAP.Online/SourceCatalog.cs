using System.Reflection;
using System.Runtime.Loader;

namespace PAPERLEAP.Online;

/// <summary>Discovers independently built .Source.dll plugins; one directory per plugin.</summary>
public sealed class SourceCatalog : IDisposable
{
    private readonly List<IComicSource> _sources = [];
    private readonly List<string> _errors = [];
    public IReadOnlyList<IComicSource> Sources => _sources;
    public IReadOnlyList<string> Errors => _errors;

    public SourceCatalog(IEnumerable<IComicSource> bundled, string pluginDirectory)
    {
        _sources.AddRange(bundled);
        if (!Directory.Exists(pluginDirectory)) return;
        var externalIds = new HashSet<string>(StringComparer.Ordinal);
        foreach (var file in Directory.EnumerateFiles(pluginDirectory, "*.Source.dll", SearchOption.AllDirectories))
        {
            try
            {
                var context = new SourceLoadContext(Path.GetFullPath(file));
                using var stream = File.OpenRead(file);
                var assembly = context.LoadFromStream(stream);
                foreach (var type in assembly.GetExportedTypes().Where(type =>
                             !type.IsAbstract && typeof(IComicSource).IsAssignableFrom(type)))
                {
                    var source = (IComicSource)Activator.CreateInstance(type)!;
                    if (string.IsNullOrWhiteSpace(source.Id) || !externalIds.Add(source.Id))
                    {
                        source.Dispose();
                        throw new InvalidDataException("漫画源 ID 为空或重复。");
                    }
                    var bundledIndex = _sources.FindIndex(s => s.Id == source.Id);
                    if (bundledIndex >= 0)
                    {
                        _sources[bundledIndex].Dispose();
                        _sources[bundledIndex] = source;
                    }
                    else _sources.Add(source);
                }
            }
            catch (Exception exception)
            {
                _errors.Add($"{Path.GetFileName(file)}：{exception.GetBaseException().Message}");
            }
        }
    }

    public void Dispose()
    {
        foreach (var source in _sources) source.Dispose();
    }

    private sealed class SourceLoadContext(string pluginPath) : AssemblyLoadContext
    {
        private readonly AssemblyDependencyResolver _resolver = new(pluginPath);
        protected override Assembly? Load(AssemblyName assemblyName)
        {
            // Use the host's interface assembly so plugin objects implement the same contract.
            if (assemblyName.Name == typeof(IComicSource).Assembly.GetName().Name)
                return typeof(IComicSource).Assembly;
            var path = _resolver.ResolveAssemblyToPath(assemblyName);
            if (path is null)
            {
                var sibling = Path.Combine(Path.GetDirectoryName(pluginPath)!, assemblyName.Name + ".dll");
                if (File.Exists(sibling)) path = sibling;
            }
            return path is null ? null : LoadFromAssemblyPath(path);
        }
        protected override nint LoadUnmanagedDll(string name)
        {
            var path = _resolver.ResolveUnmanagedDllToPath(name);
            return path is null ? 0 : LoadUnmanagedDllFromPath(path);
        }
    }
}
