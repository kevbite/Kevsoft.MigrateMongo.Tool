using Jint.Native;
using Jint.Native.Object;
using MongoDB.Bson;

namespace Kevsoft.MigrateMongo.Scripting;

/// <summary>
/// One script file's engine with the <c>@kevsoft/migrate-mongo</c> module, composed from its parts: the
/// <see cref="ScriptEngine"/> (Jint and its options), <see cref="ScriptErrors"/>, the <see cref="BsonMarshaller"/>, the
/// <see cref="EventLoop"/>, the <see cref="ScriptConsole"/> and, given a <see cref="MigrationContext"/>, the
/// <see cref="MongoBridge"/>. Without a context it can only load files (to discover migrations and read collection
/// definitions); with one, database calls run through the context, so they're tracked, use its session and show up in
/// <c>show</c>.
/// </summary>
internal sealed class ScriptHost : IDisposable
{
    private readonly ScriptEngine _engine;
    private readonly ScriptErrors _errors;
    private readonly BsonMarshaller _bson;
    private readonly EventLoop _loop;
    private readonly ScriptConsole _console;
    private readonly MigrationContext? _context;
    private readonly CursorTable? _cursors;
    private readonly JsObject _natives;
    private ObjectInstance? _runtime;

    public ScriptHost(string root, MigrationContext? context, CancellationToken cancellation)
    {
        _engine = new ScriptEngine(root, cancellation);
        _errors = new ScriptErrors(_engine);
        _bson = new BsonMarshaller(_engine, _errors);
        _console = new ScriptConsole(_engine, _errors, _bson, context?.Logger);
        _loop = new EventLoop(_engine, _errors, _console.Format);
        _context = context;

        var natives = _natives = new JsObject(_engine.Jint);
        natives.Set("api", ScriptApi.ToJavaScript(_engine));
        BsonTypeNatives.Register(natives, _engine, _errors, _bson);
        if (context is not null)
        {
            _cursors = new CursorTable();
            new MongoBridge(_engine, _errors, _bson, _loop, context, _cursors).Register(natives);
        }

        _engine.Install(natives, _console.Create());
    }

    /// <summary>The <c>@kevsoft/migrate-mongo</c> module's exports.</summary>
    public ObjectInstance Runtime => _runtime ??= _engine.ImportRuntime();

    /// <summary>
    /// Imports a file under the root, given its path relative to the root with forward slashes. With
    /// <paramref name="source"/>, that code (already JavaScript, see <see cref="ScriptSource.Read"/>) runs instead of what's
    /// on disk now; files it imports are still read from disk.
    /// </summary>
    public ObjectInstance Import(string file, string? source = null)
    {
        source ??= ScriptSource.Read(_engine.Root, file);
        return _errors.Run(file, () => _engine.Import(file, source));
    }

    /// <summary>
    /// Calls <paramref name="function"/> and runs the event loop until the promise it returns settles and every database
    /// call the script started has finished, so nothing still runs once the migration has been recorded.
    /// </summary>
    public JsValue CallAndWait(string file, JsValue function, params JsValue[] arguments)
    {
        try
        {
            return _errors.Run(file, () => _loop.Await(file, _engine.Call(function, arguments)));
        }
        finally
        {
            // A failed call (even one that threw before returning a promise) can leave database calls queued or running.
            _loop.WaitForCalls();
        }
    }

    public JsValue Call(JsValue function, params JsValue[] arguments) => _engine.Call(function, arguments);

    /// <summary>
    /// The <c>db</c> a migration's <c>up</c> and <c>down</c> receive. The runtime hands the host what only the host
    /// calls through <c>__mm.host</c> rather than exporting it, so scripts can't import it.
    /// </summary>
    public JsValue CreateDb()
    {
        _ = Runtime;
        return Call(((ObjectInstance)_natives.Get("host")).Get("createDb"));
    }

    /// <summary>The <c>context</c> a migration's <c>up</c> and <c>down</c> receive.</summary>
    public ObjectInstance CreateContext(string id, string name) =>
        new MigrationContextBridge(_engine, _errors, _bson, _console)
            .Create(_context ?? throw new InvalidOperationException("No migration context."), id, name);

    /// <inheritdoc cref="BsonMarshaller.ToBson(JsValue)"/>
    public BsonValue ToBson(JsValue value) => _bson.ToBson(value);

    public void Dispose()
    {
        _cursors?.Dispose();
        _engine.Dispose();
    }
}
