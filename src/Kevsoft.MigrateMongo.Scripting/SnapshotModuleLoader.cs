using Jint;
using Jint.Runtime.Modules;

namespace Kevsoft.MigrateMongo.Scripting;

/// <summary>
/// Loads modules from under the root, except files given a snapshot of their source, which load that instead. TypeScript
/// files (imported with their extension, as in Node.js: <c>import { x } from './helper.ts'</c>) load with their types erased.
/// This is the script's only way to read a file: a specifier must resolve to a file under the root, also once links are
/// followed, and only modules the engine registered (<c>@kevsoft/migrate-mongo</c>) can be imported by name.
/// </summary>
internal sealed class SnapshotModuleLoader(string root) : DefaultModuleLoader(root, restrictToBasePath: true), IModuleLoader
{
    private readonly Dictionary<string, string> _snapshots = new(OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal);
    private readonly string _root = Path.GetFullPath(root);

    public void Snapshot(string path, string source) => _snapshots[Path.GetFullPath(path)] = source;

    // The base class refuses a path outside the root (`../..`, an absolute path, a file:, http: or node: URL), comparing
    // the path as written. A link under the root can still lead outside it, so the path is checked again with links
    // followed. A name (`fs`, `lodash`) the engine didn't register is refused here too: the base class would only say
    // that it can't load it, with advice for the host.
    public override ResolvedSpecifier Resolve(string? referencingModuleLocation, ModuleRequest moduleRequest)
    {
        var resolved = base.Resolve(referencingModuleLocation, moduleRequest);
        if (resolved.Type == SpecifierType.Bare && !ScriptEngine.IsRegistered(resolved.Key))
        {
            throw new ModuleResolutionException(
                $"Only '{ScriptModule.Name}' and files in the scripts folder (paths starting ./ or ../) can be imported",
                moduleRequest.Specifier, referencingModuleLocation, null);
        }

        if (resolved.Uri is { IsFile: true } uri && !ScriptFiles.IsInside(_root, uri.LocalPath))
        {
            throw new ModuleResolutionException(
                "Can't import a link to a file outside the scripts folder",
                moduleRequest.Specifier, referencingModuleLocation, uri.LocalPath);
        }

        return resolved;
    }

    // Jint reports anything LoadModuleContents throws as "Could not load module", so TypeScript is erased here first, where
    // an error in it (an enum, say) can reach the user with its file, line and column.
    Module IModuleLoader.LoadModule(Engine engine, ResolvedSpecifier resolved)
    {
        if (resolved.Uri is { IsFile: true } uri && Path.GetFullPath(uri.LocalPath) is var path
            && !_snapshots.ContainsKey(path) && ScriptFiles.IsTypeScript(path) && File.Exists(path))
        {
            Snapshot(path, TypeScriptEraser.Erase(File.ReadAllText(path), Path.GetRelativePath(_root, path).Replace('\\', '/')));
        }

        return LoadModule(engine, resolved);
    }

    protected override string LoadModuleContents(Engine engine, ResolvedSpecifier resolved) =>
        resolved.Uri is { IsFile: true } uri && _snapshots.TryGetValue(Path.GetFullPath(uri.LocalPath), out var source)
            ? source
            : base.LoadModuleContents(engine, resolved);
}
