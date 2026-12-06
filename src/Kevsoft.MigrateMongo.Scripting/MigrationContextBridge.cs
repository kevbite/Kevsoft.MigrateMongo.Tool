using Jint;
using Jint.Native;
using Jint.Native.Object;

namespace Kevsoft.MigrateMongo.Scripting;

/// <summary>
/// The <c>context</c> a migration's <c>up</c> and <c>down</c> receive: <c>results</c> (backed by the run's
/// <see cref="MigrationResults"/>), <c>logger</c>, and what's known about the run and the migration.
/// </summary>
internal sealed class MigrationContextBridge(ScriptEngine engine, ScriptErrors errors, BsonMarshaller bson, ScriptConsole console)
{
    public ObjectInstance Create(MigrationContext context, string id, string name)
    {
        var run = context.Run;
        return engine.Object(
            ("results", Results(context.Results)),
            ("logger", console.Create()),
            ("run", engine.Object(
                ("id", run.RunId),
                ("batch", run.Batch),
                ("direction", run.Direction == MigrationDirection.Up ? "up" : "down"),
                ("transactional", run.Transactional ? JsBoolean.True : JsBoolean.False),
                ("environment", run.Environment is null ? JsValue.Null : new JsString(run.Environment)))),
            ("migration", engine.Object(("id", id), ("name", name))));
    }

    private JsObject Results(MigrationResults results)
    {
        var o = new JsObject(engine.Jint);
        errors.Define(o, "set", a =>
        {
            results.Set(Key(a), bson.ToBson(a.Arg(1)));
            return JsValue.Undefined;
        });
        errors.Define(o, "get", a => results[Key(a)] is { } value ? bson.FromBson(value) : JsValue.Undefined);
        errors.Define(o, "increment", a => new JsNumber(results.Increment(Key(a), a.Arg(1).IsUndefined() ? 1 : (long)a.Arg(1).AsNumber())));
        errors.Define(o, "remove", a => results.Remove(Key(a)) ? JsBoolean.True : JsBoolean.False);
        errors.Define(o, "note", a =>
        {
            var level = a.Arg(1).IsUndefined() ? "info" : a.Arg(1).ToString();
            results.Note(a.Arg(0).ToString(), level switch
            {
                "info" => NoteLevel.Info,
                "warning" or "warn" => NoteLevel.Warning,
                _ => throw engine.TypeError($"A note's level must be 'info' or 'warning', not '{level}'."),
            });
            return JsValue.Undefined;
        });
        return o;

        string Key(JsValue[] a) => a.Arg(0).IsString() ? a[0].AsString() : throw engine.TypeError("A result key must be a string.");
    }
}
