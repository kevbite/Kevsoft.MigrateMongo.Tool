using Jint;
using Jint.Native;
using Jint.Runtime;

namespace Kevsoft.MigrateMongo.Scripting;

/// <summary>
/// The database natives: <c>run</c>, which calls a <see cref="DatabaseOperations"/> handler by name, and
/// <c>nextBatch</c> and <c>closeCursor</c>, which read the cursors the reads open. Everything runs through the
/// <see cref="MigrationContext"/>, so it's tracked, uses its session and shows up in <c>show</c>. Every driver call is
/// <see cref="MongoDB.Bson.BsonDocument"/>-typed, so it works under Native AOT.
/// </summary>
internal sealed class MongoBridge
{
    private readonly ScriptEngine _engine;
    private readonly ScriptErrors _errors;
    private readonly BsonMarshaller _bson;
    private readonly EventLoop _loop;
    private readonly MigrationContext _context;
    private readonly CursorTable _cursors;
    private readonly DatabaseOperations _operations;

    /// <summary>
    /// Builds the operation table. <paramref name="cursors"/> is where the reads keep the cursors they open; whoever made
    /// it closes what's left.
    /// </summary>
    public MongoBridge(ScriptEngine engine, ScriptErrors errors, BsonMarshaller bson, EventLoop loop, MigrationContext context, CursorTable cursors)
    {
        _engine = engine;
        _errors = errors;
        _bson = bson;
        _loop = loop;
        _context = context;
        _cursors = cursors;
        _operations = new DatabaseOperations(engine);
        new WriteOperations(engine, bson, loop, context).Register(_operations);
        new ReadOperations(engine, bson, loop, context, cursors).Register(_operations);
        new CommandOperations(engine, bson, loop, context).Register(_operations);
    }

    /// <summary>The database operations' names, as the runtime calls them.</summary>
    public IReadOnlyCollection<string> Operations => _operations.Names;

    public void Register(JsObject n)
    {
        n.Set("databaseName", _context.Database.DatabaseNamespace.DatabaseName);
        _errors.Define(n, "run", a => _operations.Run(a.Arg(0).IsString() ? a[0].AsString() : "", a.Arg(1)));

        _errors.Define(n, "nextBatch", a =>
        {
            var handle = (int)a.Arg(0).AsNumber();
            if (!_cursors.TryGet(handle, out var cursor))
            {
                throw new JavaScriptException(_engine.Jint.Intrinsics.Error, "The cursor is closed.");
            }

            return _loop.Start(async () => await cursor.MoveNextAsync(_engine.Cancellation) ? cursor.Current.ToList() : null, batch =>
            {
                if (batch is null)
                {
                    _cursors.Close(handle);
                    return JsValue.Null;
                }

                return new JsArray(_engine.Jint, batch.Select(d => _bson.FromBson(d)).ToArray());
            });
        });

        _errors.Define(n, "closeCursor", a =>
        {
            _cursors.Close((int)a.Arg(0).AsNumber());
            return JsValue.Undefined;
        });
    }
}
