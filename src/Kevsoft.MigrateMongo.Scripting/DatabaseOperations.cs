using Jint.Native;

namespace Kevsoft.MigrateMongo.Scripting;

/// <summary>One database operation: given the named arguments the runtime passes, it starts the call and returns its promise.</summary>
internal delegate JsValue DatabaseOperation(JsValue arguments);

/// <summary>
/// The database operations the runtime calls by name, as <c>__mm.run(operation, { collection, filter, ... })</c>. Each
/// is a handler of its own (see <see cref="WriteOperations"/>, <see cref="ReadOperations"/> and
/// <see cref="CommandOperations"/>) that reads the arguments it needs by name, so adding an operation doesn't touch the others.
/// </summary>
internal sealed class DatabaseOperations(ScriptEngine engine)
{
    private readonly Dictionary<string, DatabaseOperation> _operations = new(StringComparer.Ordinal);

    /// <summary>The operations' names, as the runtime calls them.</summary>
    public IReadOnlyCollection<string> Names => _operations.Keys;

    public void Add(string name, DatabaseOperation operation) => _operations.Add(name, operation);

    public JsValue Run(string name, JsValue arguments) =>
        _operations.TryGetValue(name, out var operation)
            ? operation(arguments)
            : throw engine.TypeError($"Unknown database operation '{name}'.");
}
