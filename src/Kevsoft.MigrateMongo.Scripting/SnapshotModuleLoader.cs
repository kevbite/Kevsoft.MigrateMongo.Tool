using Jint;

namespace Kevsoft.MigrateMongo.Scripting;

/// <summary>
/// Loads modules from under the root, except files given a snapshot of their source, which load that instead. TypeScript
/// files (imported with their extension, as in Node.js: <c>import { x } from './helper.ts'</c>) load with their types erased.
/// </summary>
internal sealed class SnapshotModuleLoader(string root) : Jint.Runtime.Modules.DefaultModuleLoader(root, restrictToBasePath: true), Jint.Runtime.Modules.IModuleLoader
{
    private readonly Dictionary<string, string> _snapshots = new(OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal);
    private readonly string _root = Path.GetFullPath(root);

    public void Snapshot(string path, string source) => _snapshots[Path.GetFullPath(path)] = source;

    // Jint reports anything LoadModuleContents throws as "Could not load module", so TypeScript is erased here first, where
    // an error in it (an enum, say) can reach the user with its file, line and column.
    Jint.Runtime.Modules.Module Jint.Runtime.Modules.IModuleLoader.LoadModule(Engine engine, Jint.Runtime.Modules.ResolvedSpecifier resolved)
    {
        if (resolved.Uri is { IsFile: true } uri && Path.GetFullPath(uri.LocalPath) is var path
            && !_snapshots.ContainsKey(path) && ScriptFiles.IsTypeScript(path) && File.Exists(path))
        {
            Snapshot(path, TypeScriptEraser.Erase(File.ReadAllText(path), Path.GetRelativePath(_root, path).Replace('\\', '/')));
        }

        return LoadModule(engine, resolved);
    }

    protected override string LoadModuleContents(Engine engine, Jint.Runtime.Modules.ResolvedSpecifier resolved) =>
        resolved.Uri is { IsFile: true } uri && _snapshots.TryGetValue(Path.GetFullPath(uri.LocalPath), out var source)
            ? source
            : base.LoadModuleContents(engine, resolved);
}
