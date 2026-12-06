using Jint;
using Jint.Native;
using Jint.Native.Object;

namespace Kevsoft.MigrateMongo.Scripting;

/// <summary>One JavaScript migration. Each run loads it into a new engine, so a retried transaction starts afresh.</summary>
internal sealed class ScriptMigration(string root, string file, string source, string id, string name) : IMigration
{
    public Task UpAsync(MigrationContext context, CancellationToken cancellationToken) => RunAsync("up", context, cancellationToken);

    public Task DownAsync(MigrationContext context, CancellationToken cancellationToken) => RunAsync("down", context, cancellationToken);

    private Task RunAsync(string direction, MigrationContext context, CancellationToken cancellationToken) =>
        // Jint runs on one thread, and the script waits on database calls synchronously, so give it a thread of its own.
        Task.Factory.StartNew(() =>
        {
            using var host = new ScriptHost(root, context, cancellationToken);
            var exports = Exports(host, file, source);
            var function = direction == "up" ? exports.Up : exports.Down
                ?? throw new ScriptException($"{file} has no down function, so it can't be rolled back. Export one: export async function down(db, context) {{ ... }}");
            host.CallAndWait(file, function, host.CreateDb(), host.CreateContext(id, name));
        }, cancellationToken, TaskCreationOptions.LongRunning, TaskScheduler.Default);

    internal sealed record MigrationExports(JsValue Up, JsValue? Down, TransactionMode Transaction);

    /// <summary>
    /// A migration exports <c>up</c> (and optionally <c>down</c> and <c>transaction</c>) by name, or as a default export
    /// object (<c>export default defineMigration({ up, down })</c>, or CommonJS <c>module.exports = { up, down }</c>).
    /// </summary>
    internal static MigrationExports Exports(ScriptHost host, string file, string source)
    {
        ObjectInstance module = host.Import(file, source);
        if (module.Get("default") is ObjectInstance defaultExport && defaultExport.Get("up").IsCallable())
        {
            module = defaultExport;
        }

        var up = module.Get("up");
        if (!up.IsCallable())
        {
            throw new ScriptException($"{file} doesn't export an up function. Export one: export async function up(db, context) {{ ... }}");
        }

        var down = module.Get("down");
        if (!down.IsUndefined() && !down.IsCallable())
        {
            throw new ScriptException($"{file}: down must be a function.");
        }

        var transaction = module.Get("transaction");
        var mode = transaction.IsUndefined()
            ? TransactionMode.Auto
            : transaction.IsString() ? transaction.AsString() switch
            {
                "auto" => TransactionMode.Auto,
                "always" => TransactionMode.Always,
                "never" => TransactionMode.Never,
                _ => (TransactionMode?)null,
            } : null;

        return new MigrationExports(up, down.IsUndefined() ? null : down,
            mode ?? throw new ScriptException($"{file}: transaction must be 'auto', 'always' or 'never', not {transaction}."));
    }
}
