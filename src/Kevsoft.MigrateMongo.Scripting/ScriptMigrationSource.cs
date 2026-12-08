using Jint;
using Jint.Native;

namespace Kevsoft.MigrateMongo.Scripting;

/// <summary>
/// Migrations and collection definitions written in JavaScript or TypeScript: <c>migrations/*.js</c> (or <c>.ts</c>,
/// <c>.mts</c>) and <c>collections/*.js</c> (or <c>.ts</c>, <c>.mts</c>) under a root folder. They're discovered, ordered
/// and run with the same history, tracking and checks. TypeScript runs with its types erased
/// (see <see cref="ScriptFiles.IsTypeScript"/>).
/// </summary>
internal sealed class ScriptMigrationSource : IMigrationSource
{
    private readonly string _root;

    /// <param name="root">The folder holding <c>migrations/</c> and <c>collections/</c>. Scripts can only import files under it.</param>
    public ScriptMigrationSource(string root)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(root);
        _root = Path.GetFullPath(root);
    }

    /// <summary>The root folder, as a full path.</summary>
    public string Root => _root;

    /// <summary>
    /// Reads every migration and collection definition, running each file's top-level code (in an engine of its own) to
    /// see what it exports. Each call reads the files afresh.
    /// </summary>
    /// <exception cref="ScriptException">The root folder doesn't exist, or a script can't be loaded or doesn't export a migration or definition.</exception>
    public async ValueTask<MigrationSourceContents> LoadAsync(CancellationToken cancellationToken)
    {
        // A mistyped folder would otherwise look like one with no scripts, and `up` would quietly skip them all.
        if (!Directory.Exists(_root))
        {
            throw new ScriptException($"The scripts folder '{_root}' was not found.");
        }

        var migrations = await LoadMigrationsAsync(cancellationToken);
        var collections = await LoadCollectionsAsync(cancellationToken);
        return new MigrationSourceContents(migrations, collections);
    }

    private async Task<List<MigrationDescriptor>> LoadMigrationsAsync(CancellationToken cancellationToken)
    {
        var files = Files(ScriptFiles.MigrationsFolder);
        var ids = files.Select(f => (File: f, ParseFileName(f).Id)).ToList();
        var duplicate = ids.GroupBy(f => f.Id, StringComparer.Ordinal).FirstOrDefault(g => g.Count() > 1);
        if (duplicate is not null)
        {
            throw new ScriptException(
                $"Migration id '{duplicate.Key}' is used by more than one file ({string.Join(", ", duplicate.Select(d => d.File))}). " +
                "Each migration needs its own id; delete or rename one of them.");
        }

        var migrations = new List<MigrationDescriptor>();
        foreach (var file in files)
        {
            var (id, name) = ParseFileName(file);
            // Read once: the checksum, the transaction mode and the code that runs all come from this snapshot, so an edit
            // made after discovery (e.g. while waiting for the lock) can't run under the old checksum. TypeScript is
            // snapshotted with its types erased, so the checksum only covers code that runs.
            var text = await File.ReadAllTextAsync(Path.Combine(_root, file), cancellationToken);
            migrations.Add(await ScriptThread.Run(() => Describe(file, id, name, text, cancellationToken), cancellationToken));
        }

        return migrations;
    }

    private MigrationDescriptor Describe(string file, string id, string name, string text, CancellationToken cancellationToken)
    {
        var source = ScriptSource.Prepare(text, file);

        // Each file gets its own engine, as it does when it runs, so one file's globals can't change another's exports.
        using var host = new ScriptHost(_root, null, cancellationToken);
        var exports = ScriptMigration.Exports(host, file, source);
        var root = _root;
        return new MigrationDescriptor(
            id,
            name,
            ScriptFiles.SourceName,
            file,
            ScriptSource.Checksum(source, file),
            exports.Transaction,
            _ => new ScriptMigration(root, file, source, id, name));
    }

    private async Task<List<CollectionDescriptor>> LoadCollectionsAsync(CancellationToken cancellationToken)
    {
        var collections = new List<CollectionDescriptor>();
        foreach (var file in Files(ScriptFiles.CollectionsFolder))
        {
            var text = await File.ReadAllTextAsync(Path.Combine(_root, file), cancellationToken);
            collections.AddRange(await ScriptThread.Run(() => Describe(file, text, cancellationToken), cancellationToken));
        }

        return collections;
    }

    private List<CollectionDescriptor> Describe(string file, string text, CancellationToken cancellationToken)
    {
        var source = ScriptSource.Prepare(text, file);

        // Each file gets its own engine, so one file's globals can't change what another exports.
        using var host = new ScriptHost(_root, null, cancellationToken);
        var isDefinition = host.Runtime.Get("isDefinition");
        var module = host.Import(file, source);
        var definitions = new List<JsValue>();
        foreach (var key in module.GetOwnPropertyKeys())
        {
            var value = module.Get(key);
            if (value.IsArray())
            {
                var array = value.AsArray();
                for (uint i = 0; i < array.Length; i++)
                {
                    definitions.Add(array.Get(i));
                }
            }
            else
            {
                definitions.Add(value);
            }
        }

        definitions = definitions.Where(d => host.Call(isDefinition, d).AsBoolean()).ToList();
        if (definitions.Count == 0)
        {
            throw new ScriptException(
                $"{file} doesn't export a collection or view definition. Export one, e.g. " +
                "export default collection('orders', c => c.indexes.add({ customerId: 1 })), or an array of them.");
        }

        return definitions.Select(d => ScriptDefinitions.ToDescriptor(host.ToBson(d).AsBsonDocument, file)).ToList();
    }

    /// <summary>
    /// The scripts (<see cref="ScriptFiles.IsScript"/>) directly in a folder, relative to the root with forward slashes, in ordinal order.
    /// </summary>
    /// <exception cref="ScriptException">One of them is a link to a file outside the root.</exception>
    private List<string> Files(string folder)
    {
        var directory = Path.Combine(_root, folder);
        if (!Directory.Exists(directory))
        {
            return [];
        }

        var files = Directory.EnumerateFiles(directory, "*", SearchOption.TopDirectoryOnly)
            .Select(Path.GetFileName)
            .Where(f => f is not null && ScriptFiles.IsScript(f))
            .Select(f => $"{folder}/{f}")
            .Order(StringComparer.Ordinal)
            .ToList();

        // What runs is what's in the scripts folder, as for the files scripts import (see SnapshotModuleLoader).
        var outside = files.FirstOrDefault(f => !ScriptFiles.IsInside(_root, Path.Combine(_root, f)));
        if (outside is not null)
        {
            throw new ScriptException(
                $"{outside} is a link to a file outside the scripts folder '{_root}'. Scripts are only read from the scripts folder; " +
                "move the file into it, or point the tool at the folder the file is in.");
        }

        return files;
    }

    /// <summary>
    /// <c>migrations/20261014164028-add-email-index.js</c> (or <c>.ts</c>) is id <c>20261014164028</c>, name <c>add-email-index</c>.
    /// </summary>
    internal static (string Id, string Name) ParseFileName(string file)
    {
        var fileName = Path.GetFileNameWithoutExtension(file);
        var separator = fileName.IndexOfAny(['-', '_']);
        if (separator <= 0 || separator == fileName.Length - 1 || !fileName[..separator].All(char.IsAsciiDigit))
        {
            throw new ScriptException(
                $"{file}: a migration's file name must be its id (digits, e.g. a timestamp) then its name, " +
                "like 20261014164028-add-email-index.js. Use 'migrate-mongo create <name>' to make one, and keep helpers in another folder.");
        }

        return (fileName[..separator], fileName[(separator + 1)..]);
    }
}
