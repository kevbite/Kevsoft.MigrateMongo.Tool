using System.Globalization;
using System.Runtime.ExceptionServices;
using Jint;
using Jint.Native;
using Jint.Native.Object;
using Jint.Native.Promise;
using Jint.Runtime;
using Jint.Runtime.Interop;
using Microsoft.Extensions.Logging;
using MongoDB.Bson;
using MongoDB.Bson.IO;
using MongoDB.Driver;

namespace Kevsoft.MigrateMongo.Scripting;

/// <summary>A BSON value JavaScript has no type for (ObjectId, Decimal128, Long, UUID, ...), carried through as-is.</summary>
internal sealed class BsonBox(Engine engine, BsonValue value) : ObjectInstance(engine)
{
    public BsonValue Value { get; } = value;
}

/// <summary>
/// One Jint engine with the <c>@kevsoft/migrate-mongo</c> module. The bridge is reflection-free so it works under Native
/// AOT: every native function is a <see cref="ClrFunction"/>, every value is converted by hand, and every driver call is
/// <see cref="BsonDocument"/>-typed. Without a <see cref="MigrationContext"/> it can only load files (to discover
/// migrations and read collection definitions); with one, database calls run through the context, so they're tracked,
/// use its session and show up in <c>show</c>.
/// </summary>
internal sealed class ScriptHost : IDisposable
{
    private static readonly JsonWriterSettings LogJson = new() { OutputMode = JsonOutputMode.RelaxedExtendedJson, Indent = false };

    /// <summary><c>Number.MAX_SAFE_INTEGER</c>: larger integers can't be held exactly by a JavaScript number.</summary>
    private const long MaxSafeInteger = 9007199254740991;

    private readonly Engine _engine;
    private readonly string _root;
    private readonly MigrationContext? _context;
    private readonly CancellationToken _cancellation;
    private readonly List<(Task Task, Action Settle)> _pending = [];
    private readonly Dictionary<int, IAsyncCursor<BsonDocument>> _cursors = [];
    private readonly Dictionary<JsValue, Exception> _driverErrors = new(ReferenceEqualityComparer.Instance);
    private readonly Dictionary<JsValue, JsValue> _unhandled = new(ReferenceEqualityComparer.Instance);
    private readonly JsObject _boxPrototype;
    private readonly JsValue _settle;
    private readonly JsValue _makeError;
    private readonly JsValue _makeDate;
    private readonly JsValue _setPrototype;
    private readonly SnapshotModuleLoader _loader;
    private ObjectInstance? _runtime;
    private Task _last = Task.CompletedTask;
    private int _nextCursor;

    public ScriptHost(string root, MigrationContext? context, CancellationToken cancellation)
    {
        _root = Path.GetFullPath(root);
        _context = context;
        _cancellation = cancellation;
        _loader = new SnapshotModuleLoader(_root);
        _engine = new Engine(o =>
        {
            o.EnableModules(_loader);
            o.CancellationToken(cancellation);
        });

        _settle = _engine.Evaluate("(p, ok, fail) => { Promise.resolve(p).then(ok, fail); }");
        _makeError = _engine.Evaluate("(message, code, codeName) => { const e = new Error(message); if (code !== undefined) e.code = code; if (codeName !== undefined) e.codeName = codeName; return e; }");
        _makeDate = _engine.Evaluate("ms => new Date(ms)");
        _setPrototype = _engine.Evaluate("(o, p) => Object.setPrototypeOf(o, p)");
        _boxPrototype = BoxPrototype();

        _engine.SetValue("__mm", Natives());
        _engine.SetValue("console", Logger());
        _engine.Modules.Add(ScriptModule.Name, ScriptModule.Runtime);
        _engine.Advanced.PromiseRejectionTracker += (_, e) =>
        {
            if (e.Operation == PromiseRejectionOperation.Reject)
            {
                _unhandled[e.Promise] = e.Value ?? JsValue.Undefined;
            }
            else
            {
                _unhandled.Remove(e.Promise);
            }
        };
    }

    public ObjectInstance Runtime => _runtime ??= _engine.Modules.Import(ScriptModule.Name);

    /// <summary>
    /// Imports a file under the root, given its path relative to the root with forward slashes. With
    /// <paramref name="source"/>, that code (already JavaScript, see <see cref="ScriptSource.Read"/>) runs instead of what's
    /// on disk now; files it imports are still read from disk.
    /// </summary>
    public ObjectInstance Import(string file, string? source = null)
    {
        source ??= ScriptSource.Read(_root, file);
        return Run(file, () =>
        {
            if (ScriptSource.IsCommonJs(source, file))
            {
                var specifier = $"(commonjs)/{file}";
                _engine.Modules.Add(specifier, ScriptSource.WrapCommonJs(source));
                return _engine.Modules.Import(specifier);
            }

            _loader.Snapshot(Path.Combine(_root, file), source);
            return _engine.Modules.Import("./" + file);
        });
    }

    /// <summary>
    /// Calls <paramref name="function"/> and runs the event loop until the promise it returns settles and every database
    /// call the script started has finished, so nothing still runs once the migration has been recorded.
    /// </summary>
    public JsValue CallAndWait(string file, JsValue function, params JsValue[] arguments)
    {
        try
        {
            return Run(file, () => Await(file, _engine.Invoke(function, JsValue.Undefined, arguments)));
        }
        finally
        {
            // A failed call (even one that threw before returning a promise) can leave database calls queued or running.
            _last.GetAwaiter().GetResult();
        }
    }

    public JsValue Call(JsValue function, params JsValue[] arguments) => _engine.Invoke(function, JsValue.Undefined, arguments);

    public JsValue CreateDb() => Call(Runtime.Get("createDb"));

    public ObjectInstance CreateContext(string id, string name)
    {
        var context = _context ?? throw new InvalidOperationException("No migration context.");
        var results = new JsObject(_engine);
        Fn(results, "set", a =>
        {
            context.Results.Set(Key(a), ToBson(Arg(a, 1)));
            return JsValue.Undefined;
        });
        Fn(results, "get", a => context.Results[Key(a)] is { } value ? FromBson(value) : JsValue.Undefined);
        Fn(results, "increment", a => new JsNumber(context.Results.Increment(Key(a), Arg(a, 1).IsUndefined() ? 1 : (long)Arg(a, 1).AsNumber())));
        Fn(results, "remove", a => context.Results.Remove(Key(a)) ? JsBoolean.True : JsBoolean.False);
        Fn(results, "note", a =>
        {
            var level = Arg(a, 1).IsUndefined() ? "info" : Arg(a, 1).ToString();
            context.Results.Note(Arg(a, 0).ToString(), level switch
            {
                "info" => NoteLevel.Info,
                "warning" or "warn" => NoteLevel.Warning,
                _ => throw new JavaScriptException(_engine.Intrinsics.TypeError, $"A note's level must be 'info' or 'warning', not '{level}'."),
            });
            return JsValue.Undefined;
        });

        var run = new JsObject(_engine);
        run.Set("id", context.Run.RunId);
        run.Set("batch", context.Run.Batch);
        run.Set("direction", context.Run.Direction == MigrationDirection.Up ? "up" : "down");
        run.Set("transactional", context.Run.Transactional ? JsBoolean.True : JsBoolean.False);
        run.Set("environment", context.Run.Environment is null ? JsValue.Null : new JsString(context.Run.Environment));

        var migration = new JsObject(_engine);
        migration.Set("id", id);
        migration.Set("name", name);

        var result = new JsObject(_engine);
        result.Set("results", results);
        result.Set("logger", Logger());
        result.Set("run", run);
        result.Set("migration", migration);
        return result;

        string Key(JsValue[] a) => Arg(a, 0).IsString() ? a[0].AsString() : throw new JavaScriptException(_engine.Intrinsics.TypeError, "A result key must be a string.");
    }

    public void Dispose()
    {
        foreach (var cursor in _cursors.Values)
        {
            cursor.Dispose();
        }

        _cursors.Clear();
        _engine.Dispose();
    }

    /// <summary>
    /// Runs the event loop until <paramref name="value"/> (usually a promise) settles and, if it fulfils, until every
    /// outstanding database call has settled too, then returns what it settled with. A rejection nothing handled fails it.
    /// </summary>
    private JsValue Await(string file, JsValue value)
    {
        var done = false;
        var result = JsValue.Undefined;
        JsValue? error = null;
        var ok = new ClrFunction(_engine, "ok", (_, a) => { done = true; result = Arg(a, 0); return JsValue.Undefined; });
        var fail = new ClrFunction(_engine, "fail", (_, a) => { done = true; error = Arg(a, 0); return JsValue.Undefined; });
        _engine.Invoke(_settle, JsValue.Undefined, [value, ok, fail]);
        _engine.Advanced.ProcessTasks();

        // Calls that weren't awaited are settled too, so their callbacks run and their failures are seen.
        while (!done || (error is null && _pending.Count > 0))
        {
            if (_pending.Count == 0)
            {
                throw new JavaScriptException(_engine.Intrinsics.Error,
                    "The script is waiting for something that will never finish. Only database calls can be awaited.");
            }

            var finished = Task.WhenAny(_pending.Select(p => p.Task)).GetAwaiter().GetResult();
            var index = _pending.FindIndex(p => p.Task == finished);
            var pending = _pending[index];
            _pending.RemoveAt(index);
            pending.Settle();
            _engine.Advanced.ProcessTasks();
        }

        _cancellation.ThrowIfCancellationRequested();
        if (error is null && _unhandled.Count > 0)
        {
            error = _unhandled.Values.First();
            if (!_driverErrors.ContainsKey(error))
            {
                throw new ScriptException($"{file}: a promise was rejected and nothing handled it (is a call missing an await?): {Format(error)}");
            }
        }

        if (error is not null)
        {
            if (_driverErrors.TryGetValue(error, out var original))
            {
                // Rethrown as it is, so the runner still sees e.g. a transient transaction error and retries.
                ExceptionDispatchInfo.Capture(original).Throw();
            }

            throw new JavaScriptException(error);
        }

        return result;
    }

    private T Run<T>(string file, Func<T> action)
    {
        try
        {
            return action();
        }
        catch (JavaScriptException e)
        {
            throw new ScriptException(Describe(file, e), e);
        }
        catch (ExecutionCanceledException)
        {
            throw new OperationCanceledException(_cancellation);
        }
        catch (JintException e)
        {
            throw new ScriptException($"{file}: {e.Message}", e);
        }
        catch (Acornima.ParseErrorException e)
        {
            throw new ScriptException($"{RelativeLocation(e.SourceFile ?? file)}:{e.LineNumber}:{e.Column + 1}: {e.Description}", e);
        }
    }

    private string Describe(string file, JavaScriptException e)
    {
        var stack = e.JavaScriptStackTrace;
        var message = e.Error is ObjectInstance o && o.Get("message").IsString() && o.Get("name").IsString()
            ? $"{o.Get("name")}: {o.Get("message")}"
            : e.Message;
        if (string.IsNullOrWhiteSpace(stack))
        {
            var location = e.Location.SourceFile is { Length: > 0 } source ? $"{RelativeLocation(source)}:{e.Location.Start.Line}" : file;
            return $"{location}: {message}";
        }

        return $"{file}: {message}{Environment.NewLine}{RelativeLocation(stack.TrimEnd())}";
    }

    /// <summary>Shortens the absolute file URIs Jint reports to paths relative to the root.</summary>
    private string RelativeLocation(string text)
    {
        var rootUri = new Uri(_root.EndsWith(Path.DirectorySeparatorChar) ? _root : _root + Path.DirectorySeparatorChar).AbsoluteUri;
        var relative = text.Replace(rootUri, "", StringComparison.OrdinalIgnoreCase)
            .Replace(_root + Path.DirectorySeparatorChar, "", StringComparison.OrdinalIgnoreCase);
        return Path.DirectorySeparatorChar == '\\' ? relative.Replace('\\', '/') : relative;
    }

    private void Method(ObjectInstance target, string name, Func<JsValue, JsValue[], JsValue> body) =>
        target.Set(name, new ClrFunction(_engine, name, (self, a) => Guard(name, () => body(self, a))));

    private static JsValue Arg(JsValue[] arguments, int index) => arguments.Length > index ? arguments[index] : JsValue.Undefined;

    private void Fn(ObjectInstance target, string name, Func<JsValue[], JsValue> body) =>
        target.Set(name, new ClrFunction(_engine, name, (_, a) => Guard(name, () => body(a))));

    /// <summary>.NET exceptions from a native function become JavaScript errors the script can catch.</summary>
    private JsValue Guard(string name, Func<JsValue> body)
    {
        try
        {
            return body();
        }
        catch (Exception e) when (e is not (JavaScriptException or JintException or OperationCanceledException))
        {
            throw new JavaScriptException(Error(e));
        }
    }

    private JsValue Error(Exception e)
    {
        // Write errors (e.g. a duplicate key, 11000) carry their code like the Node.js driver's errors do.
        var (code, codeName) = e switch
        {
            MongoCommandException command => ((int?)command.Code, command.CodeName),
            MongoWriteException { WriteError: { } write } => (write.Code, null),
            MongoWriteException { WriteConcernError: { } concern } => (concern.Code, concern.CodeName),
            MongoBulkWriteException { WriteErrors: [var write, ..] } => (write.Code, null),
            MongoBulkWriteException { WriteConcernError: { } concern } => (concern.Code, concern.CodeName),
            _ => ((int?)null, (string?)null),
        };
        var error = _engine.Invoke(_makeError, JsValue.Undefined, [
            new JsString(e.Message),
            code is { } c ? new JsNumber(c) : JsValue.Undefined,
            codeName is { Length: > 0 } name ? new JsString(name) : JsValue.Undefined,
        ]);
        if (e is MongoException)
        {
            _driverErrors[error] = e;
        }

        return error;
    }

    private JsObject Logger()
    {
        var logger = new JsObject(_engine);
        foreach (var (name, level) in new[]
                 {
                     ("log", LogLevel.Information), ("info", LogLevel.Information), ("debug", LogLevel.Debug),
                     ("warn", LogLevel.Warning), ("error", LogLevel.Error),
                 })
        {
            Fn(logger, name, a =>
            {
                if (_context is { } context && context.Logger.IsEnabled(level))
                {
                    var text = string.Join(" ", a.Select(Format));
                    Log.Message(context.Logger, level, text);
                }
                return JsValue.Undefined;
            });
        }

        return logger;
    }

    private string Format(JsValue value)
    {
        if (value.IsString())
        {
            return value.AsString();
        }

        if (value is ObjectInstance o && o.Get("stack") is { } stack && stack.IsString() && value is not BsonBox)
        {
            // Jint's stack has only the frames, where V8's starts with "Name: message".
            return $"{TypeConverter.ToString(o.Get("name"))}: {TypeConverter.ToString(o.Get("message"))}\n{RelativeLocation(stack.AsString().TrimEnd())}";
        }

        try
        {
            return ToBson(value) switch
            {
                BsonString s => s.Value,
                var bson => bson.ToJson(LogJson),
            };
        }
        catch (JavaScriptException)
        {
            return value.ToString();
        }
    }

    // ---- BSON values ----

    private JsObject BoxPrototype()
    {
        var prototype = new JsObject(_engine);
        Method(prototype, "toString", (self, _) => new JsString(Describe(Unbox(self))));
        Method(prototype, "toJSON", (self, _) => new JsString(Describe(Unbox(self))));
        Method(prototype, "toHexString", (self, _) => new JsString(Unbox(self).AsObjectId.ToString()));
        Method(prototype, "getTimestamp", (self, _) => _engine.Invoke(_makeDate, JsValue.Undefined,
            [new JsNumber(new DateTimeOffset(Unbox(self).AsObjectId.CreationTime).ToUnixTimeMilliseconds())]));
        Method(prototype, "toNumber", (self, _) => Unbox(self) switch
        {
            BsonInt64 l => new JsNumber(l.Value),
            BsonDecimal128 d => new JsNumber((double)d.Value),
            var other => throw new JavaScriptException(_engine.Intrinsics.TypeError, $"A {other.BsonType} has no number value."),
        });
        Method(prototype, "equals", (self, a) => a.Length > 0 && a[0] is BsonBox other && other.Value.Equals(Unbox(self))
            ? JsBoolean.True
            : JsBoolean.False);
        return prototype;

        static string Describe(BsonValue value) => value switch
        {
            BsonBinaryData { SubType: BsonBinarySubType.UuidStandard } uuid => uuid.ToGuid(GuidRepresentation.Standard).ToString(),
            BsonBinaryData binary => Convert.ToBase64String(binary.Bytes),
            BsonTimestamp timestamp => $"Timestamp({(uint)timestamp.Timestamp}, {(uint)timestamp.Increment})",
            _ => value.ToString() ?? "",
        };
    }

    private BsonValue Unbox(JsValue self) =>
        self is BsonBox box ? box.Value : throw new JavaScriptException(_engine.Intrinsics.TypeError, "Not a BSON value.");

    private BsonBox Box(BsonValue value)
    {
        var box = new BsonBox(_engine, value);
        _engine.Invoke(_setPrototype, JsValue.Undefined, [box, _boxPrototype]);
        return box;
    }

    /// <summary>
    /// JavaScript to BSON: whole numbers in the 32-bit range become Int32 and other numbers Double, as the Node.js driver
    /// stores them; BigInt becomes Int64, Date a UTC date, RegExp a regular expression; <c>undefined</c> properties are left out.
    /// </summary>
    public BsonValue ToBson(JsValue value) => ToBson(value, 0);

    private BsonValue ToBson(JsValue value, int depth)
    {
        if (depth > 100)
        {
            throw new JavaScriptException(_engine.Intrinsics.TypeError, "The value is nested too deeply (or refers to itself) to store in MongoDB.");
        }

        switch (value)
        {
            case BsonBox box:
                return box.Value;
            case JsDate date:
                return double.IsNaN(date.DateValue)
                    ? throw new JavaScriptException(_engine.Intrinsics.TypeError, "An invalid Date can't be stored in MongoDB.")
                    : new BsonDateTime((long)date.DateValue);
            case JsRegExp regex:
                // Only i, m and s mean the same to MongoDB; it rejects JavaScript-only flags such as g, y and d.
                return new BsonRegularExpression(regex.Source, new string("ims".Where(regex.Flags.Contains).ToArray()));
        }

        if (value.IsUndefined() || value.IsNull())
        {
            return BsonNull.Value;
        }

        if (value.IsBoolean())
        {
            return (BsonBoolean)value.AsBoolean();
        }

        if (value.IsString())
        {
            return new BsonString(value.AsString());
        }

        if (value.IsNumber())
        {
            var d = value.AsNumber();
            return d % 1 == 0 && d is >= int.MinValue and <= int.MaxValue && !(d == 0 && double.IsNegative(d))
                ? new BsonInt32((int)d)
                : new BsonDouble(d);
        }

        if (value.IsBigInt())
        {
            return new BsonInt64((long)TypeConverter.ToBigInt(value));
        }

        if (value.IsArray())
        {
            var array = value.AsArray();
            var result = new BsonArray();
            for (uint i = 0; i < array.Length; i++)
            {
                result.Add(ToBson(array.Get(i), depth + 1));
            }

            return result;
        }

        if (value is ObjectInstance o && !value.IsCallable())
        {
            var document = new BsonDocument();
            foreach (var key in o.GetOwnPropertyKeys(Types.String))
            {
                if (o.GetOwnProperty(key).Enumerable && o.Get(key) is var item && !item.IsUndefined())
                {
                    document[key.ToString()] = ToBson(item, depth + 1);
                }
            }

            return document;
        }

        throw new JavaScriptException(_engine.Intrinsics.TypeError, $"{(value.IsCallable() ? "A function" : value.ToString())} can't be stored in MongoDB.");
    }

    /// <summary>
    /// BSON to JavaScript, as the Node.js driver returns it: Int64 becomes a number when it's a safe integer (and stays a
    /// <c>Long</c> otherwise, so it isn't rounded), dates a Date, and BSON types JavaScript has no equivalent for keep their type.
    /// </summary>
    public JsValue FromBson(BsonValue value) => value.BsonType switch
    {
        BsonType.Document => FromDocument(value.AsBsonDocument),
        BsonType.Array => new JsArray(_engine, value.AsBsonArray.Select(FromBson).ToArray()),
        BsonType.Int32 => new JsNumber(value.AsInt32),
        BsonType.Int64 => value.AsInt64 is >= -MaxSafeInteger and <= MaxSafeInteger ? new JsNumber(value.AsInt64) : Box(value),
        BsonType.Double => new JsNumber(value.AsDouble),
        BsonType.String => new JsString(value.AsString),
        BsonType.Boolean => value.AsBoolean ? JsBoolean.True : JsBoolean.False,
        BsonType.Null or BsonType.Undefined => JsValue.Null,
        BsonType.DateTime => _engine.Invoke(_makeDate, JsValue.Undefined, [new JsNumber(value.AsBsonDateTime.MillisecondsSinceEpoch)]),
        _ => Box(value),
    };

    private JsObject FromDocument(BsonDocument document)
    {
        var o = new JsObject(_engine);
        foreach (var element in document)
        {
            o.Set(element.Name, FromBson(element.Value));
        }

        return o;
    }

    private BsonDocument Document(JsValue value, string what) => value.IsUndefined() || value.IsNull()
        ? []
        : ToBson(value) as BsonDocument ?? throw new JavaScriptException(_engine.Intrinsics.TypeError, $"{what} must be an object.");

    /// <summary>
    /// A document the operation can't do without. A missing one fails rather than becoming <c>{}</c>, which would turn a
    /// filter into "every document" or a replacement into an empty document.
    /// </summary>
    private BsonDocument RequiredDocument(JsValue value, string what) => value.IsUndefined() || value.IsNull()
        ? throw new JavaScriptException(_engine.Intrinsics.TypeError, what)
        : Document(value, what);

    private BsonDocument RequiredFilter(JsValue value, string kind) =>
        RequiredDocument(value, $"{kind} needs a filter; pass {{}} to match every document.");

    private List<BsonDocument> Documents(JsValue value, string what) =>
        ToBson(value) is BsonArray array && array.All(d => d is BsonDocument)
            ? array.Select(d => d.AsBsonDocument).ToList()
            : throw new JavaScriptException(_engine.Intrinsics.TypeError, $"{what} must be an array of objects.");

    // ---- Natives ----

    private JsObject Natives()
    {
        var n = new JsObject(_engine);
        Fn(n, "objectId", a => Box(Arg(a, 0).IsNull() ? ObjectId.GenerateNewId() : ObjectId.Parse(a[0].AsString())));
        Fn(n, "objectIdFromTime", a => Box(ObjectIdFromTime((long)Arg(a, 0).AsNumber())));
        Fn(n, "decimal128", a => Box(new BsonDecimal128(Decimal128.Parse(Arg(a, 0).AsString()))));
        Fn(n, "long", a => long.TryParse(Arg(a, 0).AsString(), NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out var value)
            ? Box(new BsonInt64(value))
            : throw new JavaScriptException(_engine.Intrinsics.TypeError, $"Long('{a[0].AsString()}'): not a 64-bit integer."));
        Fn(n, "uuid", a => Box(new BsonBinaryData(Arg(a, 0).IsNull() ? Guid.NewGuid() : Guid.Parse(a[0].AsString()), GuidRepresentation.Standard)));
        Fn(n, "timestamp", a => Box(new BsonTimestamp(((long)(uint)Arg(a, 0).AsNumber() << 32) | (uint)Arg(a, 1).AsNumber())));

        if (_context is not null)
        {
            AddDatabaseNatives(n, _context);
        }

        return n;
    }

    private void AddDatabaseNatives(JsObject n, MigrationContext context)
    {
        var database = context.Database;
        n.Set("databaseName", database.DatabaseNamespace.DatabaseName);

        Fn(n, "write", a =>
        {
            var kind = Arg(a, 0).AsString();
            var tracked = Track(context, Arg(a, 1).AsString(), Arg(a, 2));
            return Write(kind, tracked, Arg(a, 3), Arg(a, 4), Arg(a, 5));
        });

        Fn(n, "command", a =>
        {
            var command = RequiredDocument(Arg(a, 0), "command needs a command document.");
            var tracked = Track(context, database, Arg(a, 1));
            return Async(() => tracked.RunCommandAsync(command, cancellationToken: _cancellation), FromBson);
        });

        Fn(n, "adminCommand", a =>
        {
            var command = RequiredDocument(Arg(a, 0), "adminCommand needs a command document.");
            var tracked = Track(context, database.Client.GetDatabase("admin"), Arg(a, 1));
            return Async(() => tracked.RunCommandAsync(command, cancellationToken: _cancellation), FromBson);
        });

        Fn(n, "openCursor", a => OpenCursor(context, Arg(a, 0).AsString(), Arg(a, 1), Arg(a, 2), Arg(a, 3), Arg(a, 4)));

        Fn(n, "nextBatch", a =>
        {
            var handle = (int)Arg(a, 0).AsNumber();
            if (!_cursors.TryGetValue(handle, out var cursor))
            {
                throw new JavaScriptException(_engine.Intrinsics.Error, "The cursor is closed.");
            }

            return Async(async () => await cursor.MoveNextAsync(_cancellation) ? cursor.Current.ToList() : null, batch =>
            {
                if (batch is null)
                {
                    CloseCursor(handle);
                    return JsValue.Null;
                }

                return new JsArray(_engine, batch.Select(d => FromBson(d)).ToArray());
            });
        });

        Fn(n, "closeCursor", a =>
        {
            CloseCursor((int)Arg(a, 0).AsNumber());
            return JsValue.Undefined;
        });

        Fn(n, "count", a =>
        {
            var collection = Collection(context, Arg(a, 0));
            var filter = Document(Arg(a, 1), "The filter");
            var options = Document(Arg(a, 2), "The options");
            var countOptions = new CountOptions
            {
                Limit = options.TryGetValue("limit", out var limit) ? limit.ToInt64() : null,
                Skip = options.TryGetValue("skip", out var skip) ? skip.ToInt64() : null,
                Hint = options.GetValue("hint", null),
                Collation = Collation(options),
            };
            return Async(() => context.Session is { } session
                ? collection.CountDocumentsAsync(session, filter, countOptions, _cancellation)
                : collection.CountDocumentsAsync(filter, countOptions, _cancellation), count => new JsNumber(count));
        });

        Fn(n, "estimatedCount", a =>
        {
            var collection = Collection(context, Arg(a, 0));
            // The count command can't run in a transaction or see its writes, so count the documents in it instead.
            return Async(() => context.Session is { IsInTransaction: true } session
                ? collection.CountDocumentsAsync(session, FilterDefinition<BsonDocument>.Empty, null, _cancellation)
                : collection.EstimatedDocumentCountAsync(null, _cancellation), count => new JsNumber(count));
        });

        Fn(n, "distinct", a =>
        {
            var collection = Collection(context, Arg(a, 0));
            var field = Arg(a, 1).IsString() ? a[1].AsString() : throw new JavaScriptException(_engine.Intrinsics.TypeError, "distinct needs a field name.");
            var filter = Document(Arg(a, 2), "The filter");
            return Async(async () =>
            {
                using var cursor = context.Session is { } session
                    ? await collection.DistinctAsync<BsonValue>(session, field, filter, null, _cancellation)
                    : await collection.DistinctAsync<BsonValue>(field, filter, null, _cancellation);
                return await cursor.ToListAsync(_cancellation);
            }, values => new JsArray(_engine, values.Select(FromBson).ToArray()));
        });
    }

    private static IMongoCollection<BsonDocument> Collection(MigrationContext context, JsValue name) =>
        context.Database.GetCollection<BsonDocument>(name.AsString());

    private static TrackedCollection<BsonDocument> Track(MigrationContext context, string name, JsValue options)
    {
        var (label, capture) = Tracking(options);
        return context.Track(context.Database.GetCollection<BsonDocument>(name), label, capture);
    }

    private static TrackedDatabase Track(MigrationContext context, IMongoDatabase database, JsValue options)
    {
        var (label, capture) = Tracking(options);
        return context.Track(database, label, capture);
    }

    private static (string? Label, bool Capture) Tracking(JsValue options)
    {
        if (options is not ObjectInstance o)
        {
            return (null, true);
        }

        var label = o.Get("label");
        var capture = o.Get("captureStatement");
        return (label.IsUndefined() || label.IsNull() ? null : label.ToString(), capture.IsUndefined() || capture.AsBoolean());
    }

    private static Collation? Collation(BsonDocument options) =>
        options.TryGetValue("collation", out var collation) ? MongoDB.Driver.Collation.FromBsonDocument(collation.AsBsonDocument) : null;

    private JsValue Write(string kind, TrackedCollection<BsonDocument> tracked, JsValue a, JsValue b, JsValue c)
    {
        switch (kind)
        {
            case "insertOne":
                {
                    var document = RequiredDocument(a, "insertOne needs a document.");
                    var id = EnsureId(document);
                    var acknowledged = Acknowledged(tracked);
                    return Async(async () =>
                    {
                        await tracked.InsertOneAsync(document, null, _cancellation);
                        return id;
                    }, inserted => Result(("acknowledged", acknowledged), ("insertedId", FromBson(inserted))));
                }

            case "insertMany":
                {
                    var documents = Documents(a, "The documents");
                    var ids = documents.Select(EnsureId).ToList();
                    var options = Document(b, "The options");
                    var insertOptions = new InsertManyOptions { IsOrdered = options.GetValue("ordered", true).ToBoolean() };
                    var acknowledged = Acknowledged(tracked);
                    return Async(async () =>
                    {
                        await tracked.InsertManyAsync(documents, insertOptions, _cancellation);
                        return ids;
                    }, inserted => Result(
                        ("acknowledged", acknowledged),
                        ("insertedCount", new JsNumber(inserted.Count)),
                        ("insertedIds", IdsByIndex(inserted.Select((id, index) => (index, id))))));
                }

            case "updateOne" or "updateMany":
                {
                    var filter = new BsonDocumentFilterDefinition<BsonDocument>(RequiredFilter(a, kind));
                    var update = Update(b);
                    var options = Document(c, "The options");
                    var updateOptions = new UpdateOptions
                    {
                        IsUpsert = options.GetValue("upsert", false).ToBoolean(),
                        Hint = options.GetValue("hint", null),
                        Collation = Collation(options),
                        ArrayFilters = options.TryGetValue("arrayFilters", out var arrayFilters)
                            ? arrayFilters.AsBsonArray.Select(f => (ArrayFilterDefinition)new BsonDocumentArrayFilterDefinition<BsonDocument>(f.AsBsonDocument)).ToList()
                            : null,
                    };
                    return Async(
                        () => kind == "updateOne"
                            ? tracked.UpdateOneAsync(filter, update, updateOptions, _cancellation)
                            : tracked.UpdateManyAsync(filter, update, updateOptions, _cancellation),
                        UpdateResult);
                }

            case "replaceOne":
                {
                    var filter = new BsonDocumentFilterDefinition<BsonDocument>(RequiredFilter(a, kind));
                    var replacement = RequiredDocument(b, "replaceOne needs a replacement document.");
                    var options = Document(c, "The options");
                    var replaceOptions = new ReplaceOptions
                    {
                        IsUpsert = options.GetValue("upsert", false).ToBoolean(),
                        Hint = options.GetValue("hint", null),
                        Collation = Collation(options),
                    };
                    return Async(() => tracked.ReplaceOneAsync(filter, replacement, replaceOptions, _cancellation), UpdateResult);
                }

            case "deleteOne" or "deleteMany":
                {
                    var filter = new BsonDocumentFilterDefinition<BsonDocument>(RequiredFilter(a, kind));
                    var options = Document(b, "The options");
                    var deleteOptions = new DeleteOptions { Hint = options.GetValue("hint", null), Collation = Collation(options) };
                    return Async(
                        () => kind == "deleteOne"
                            ? tracked.DeleteOneAsync(filter, deleteOptions, _cancellation)
                            : tracked.DeleteManyAsync(filter, deleteOptions, _cancellation),
                        r => r.IsAcknowledged
                            ? Result(("acknowledged", JsBoolean.True), ("deletedCount", new JsNumber(r.DeletedCount)))
                            : Result(("acknowledged", JsBoolean.False), ("deletedCount", new JsNumber(0))));
                }

            case "bulkWrite":
                {
                    var requests = (ToBson(a) as BsonArray ?? throw new JavaScriptException(_engine.Intrinsics.TypeError, "bulkWrite needs an array of operations."))
                        .Select(WriteModel)
                        .ToList();
                    var insertedIds = requests
                        .Select((request, index) => (Index: index, Request: request))
                        .Where(r => r.Request is InsertOneModel<BsonDocument>)
                        .Select(r => (r.Index, Id: EnsureId(((InsertOneModel<BsonDocument>)r.Request).Document)))
                        .ToList();
                    var options = Document(b, "The options");
                    var bulkOptions = new BulkWriteOptions { IsOrdered = options.GetValue("ordered", true).ToBoolean() };
                    return Async(() => tracked.BulkWriteAsync(requests, bulkOptions, _cancellation), r => r.IsAcknowledged
                        ? Result(
                            ("acknowledged", JsBoolean.True),
                            ("insertedCount", new JsNumber(r.InsertedCount)),
                            ("matchedCount", new JsNumber(r.MatchedCount)),
                            ("modifiedCount", new JsNumber(r.IsModifiedCountAvailable ? r.ModifiedCount : 0)),
                            ("deletedCount", new JsNumber(r.DeletedCount)),
                            ("upsertedCount", new JsNumber(r.Upserts.Count)),
                            ("insertedIds", IdsByIndex(insertedIds)),
                            ("upsertedIds", IdsByIndex(r.Upserts.Select(u => (u.Index, u.Id)))))
                        : Result(
                            ("acknowledged", JsBoolean.False),
                            ("insertedCount", new JsNumber(0)),
                            ("matchedCount", new JsNumber(0)),
                            ("modifiedCount", new JsNumber(0)),
                            ("deletedCount", new JsNumber(0)),
                            ("upsertedCount", new JsNumber(0)),
                            ("insertedIds", IdsByIndex(insertedIds)),
                            ("upsertedIds", IdsByIndex([]))));
                }

            case "createIndex":
                {
                    var keys = Document(a, "The index keys");
                    if (keys.ElementCount == 0)
                    {
                        throw new JavaScriptException(_engine.Intrinsics.TypeError, "createIndex needs the index keys, e.g. { email: 1 }.");
                    }

                    var options = Document(b, "The options");
                    var name = options.GetValue("name", null)?.AsString ?? string.Join("_", keys.Select(k => $"{k.Name}_{k.Value}"));
                    var index = new BsonDocument { { "key", keys }, { "name", name } };
                    index.AddRange(options.Where(e => e.Name != "name"));
                    return Async(() => tracked.CreateIndexAsync(index, _cancellation), _ => new JsString(name));
                }

            case "dropIndex":
                {
                    var name = a.IsString() ? a.AsString() : throw new JavaScriptException(_engine.Intrinsics.TypeError, "dropIndex needs the index name.");
                    return Async(async () =>
                    {
                        await tracked.DropIndexAsync(name, cancellationToken: _cancellation);
                        return true;
                    }, _ => JsValue.Undefined);
                }

            case "dropIndexes":
                return Async(async () =>
                {
                    await tracked.DropAllIndexesAsync(_cancellation);
                    return true;
                }, _ => JsValue.Undefined);

            default:
                throw new JavaScriptException(_engine.Intrinsics.TypeError, $"Unknown write '{kind}'.");
        }
    }

    /// <summary>
    /// Whether an insert is acknowledged: always in a transaction (it commits with majority write concern), otherwise as
    /// the collection's write concern says (<c>w: 0</c> isn't).
    /// </summary>
    private JsBoolean Acknowledged(TrackedCollection<BsonDocument> tracked) =>
        _context?.Session is { IsInTransaction: true } || tracked.Collection.Settings.WriteConcern is not { IsAcknowledged: false }
            ? JsBoolean.True
            : JsBoolean.False;

    // An unacknowledged (w: 0) write reports zero counts, as the Node.js driver does, so every typed field is present.
    private JsObject UpdateResult(UpdateResult r) => r.IsAcknowledged
        ? Result(
            ("acknowledged", JsBoolean.True),
            ("matchedCount", new JsNumber(r.MatchedCount)),
            ("modifiedCount", new JsNumber(r.IsModifiedCountAvailable ? r.ModifiedCount : 0)),
            ("upsertedCount", new JsNumber(r.UpsertedId is null ? 0 : 1)),
            ("upsertedId", r.UpsertedId is null ? JsValue.Null : FromBson(r.UpsertedId)))
        : Result(
            ("acknowledged", JsBoolean.False),
            ("matchedCount", new JsNumber(0)),
            ("modifiedCount", new JsNumber(0)),
            ("upsertedCount", new JsNumber(0)),
            ("upsertedId", JsValue.Null));

    private JsObject UpdateResult(ReplaceOneResult r) => r.IsAcknowledged
        ? Result(
            ("acknowledged", JsBoolean.True),
            ("matchedCount", new JsNumber(r.MatchedCount)),
            ("modifiedCount", new JsNumber(r.IsModifiedCountAvailable ? r.ModifiedCount : 0)),
            ("upsertedCount", new JsNumber(r.UpsertedId is null ? 0 : 1)),
            ("upsertedId", r.UpsertedId is null ? JsValue.Null : FromBson(r.UpsertedId)))
        : Result(
            ("acknowledged", JsBoolean.False),
            ("matchedCount", new JsNumber(0)),
            ("modifiedCount", new JsNumber(0)),
            ("upsertedCount", new JsNumber(0)),
            ("upsertedId", JsValue.Null));

    private UpdateDefinition<BsonDocument> Update(JsValue value) => ToBson(value) switch
    {
        BsonArray stages when stages.All(s => s is BsonDocument) =>
            new PipelineUpdateDefinition<BsonDocument>(PipelineDefinition<BsonDocument, BsonDocument>.Create(stages.Select(s => s.AsBsonDocument))),
        BsonDocument document => new BsonDocumentUpdateDefinition<BsonDocument>(document),
        _ => throw new JavaScriptException(_engine.Intrinsics.TypeError, "The update must be an update document or an aggregation pipeline."),
    };

    private WriteModel<BsonDocument> WriteModel(BsonValue operation)
    {
        if (operation is not BsonDocument { ElementCount: 1 } document || document.GetElement(0).Value is not BsonDocument body)
        {
            throw new JavaScriptException(_engine.Intrinsics.TypeError, "Each bulkWrite operation must be like { insertOne: { document } } or { updateOne: { filter, update } }.");
        }

        var kind = document.GetElement(0).Name;
        var upsert = body.GetValue("upsert", false).ToBoolean();
        var hint = body.GetValue("hint", null);
        var collation = Collation(body);
        // A missing filter fails rather than defaulting to {}, which would update, replace or delete every document.
        BsonDocumentFilterDefinition<BsonDocument> FilterOf() => body.GetValue("filter", null) is BsonDocument filter
            ? new BsonDocumentFilterDefinition<BsonDocument>(filter)
            : throw new JavaScriptException(_engine.Intrinsics.TypeError, $"bulkWrite {kind} needs a filter; pass {{}} to match every document.");
        UpdateDefinition<BsonDocument> UpdateOf() => body.GetValue("update", null) switch
        {
            BsonArray stages => new PipelineUpdateDefinition<BsonDocument>(PipelineDefinition<BsonDocument, BsonDocument>.Create(stages.Select(s => s.AsBsonDocument))),
            BsonDocument update => new BsonDocumentUpdateDefinition<BsonDocument>(update),
            _ => throw new JavaScriptException(_engine.Intrinsics.TypeError, $"bulkWrite {kind} needs an update."),
        };
        List<ArrayFilterDefinition>? ArrayFiltersOf() => body.TryGetValue("arrayFilters", out var filters)
            ? filters.AsBsonArray.Select(f => (ArrayFilterDefinition)new BsonDocumentArrayFilterDefinition<BsonDocument>(f.AsBsonDocument)).ToList()
            : null;

        return kind switch
        {
            "insertOne" => new InsertOneModel<BsonDocument>(body.GetValue("document", null) as BsonDocument
                                                            ?? throw new JavaScriptException(_engine.Intrinsics.TypeError, "bulkWrite insertOne needs a document.")),
            "updateOne" => new UpdateOneModel<BsonDocument>(FilterOf(), UpdateOf()) { IsUpsert = upsert, Hint = hint, Collation = collation, ArrayFilters = ArrayFiltersOf() },
            "updateMany" => new UpdateManyModel<BsonDocument>(FilterOf(), UpdateOf()) { IsUpsert = upsert, Hint = hint, Collation = collation, ArrayFilters = ArrayFiltersOf() },
            "replaceOne" => new ReplaceOneModel<BsonDocument>(FilterOf(), body.GetValue("replacement", null) as BsonDocument
                                                                      ?? throw new JavaScriptException(_engine.Intrinsics.TypeError, "bulkWrite replaceOne needs a replacement."))
            {
                IsUpsert = upsert,
                Hint = hint,
                Collation = collation,
            },
            "deleteOne" => new DeleteOneModel<BsonDocument>(FilterOf()) { Hint = hint, Collation = collation },
            "deleteMany" => new DeleteManyModel<BsonDocument>(FilterOf()) { Hint = hint, Collation = collation },
            _ => throw new JavaScriptException(_engine.Intrinsics.TypeError, $"Unknown bulkWrite operation '{kind}'."),
        };
    }

    /// <summary>Ids keyed by the index of the operation or document they're from, as the Node.js driver returns them.</summary>
    private JsObject IdsByIndex(IEnumerable<(int Index, BsonValue Id)> ids)
    {
        var result = new JsObject(_engine);
        foreach (var (index, id) in ids)
        {
            result.Set(index.ToString(CultureInfo.InvariantCulture), FromBson(id));
        }

        return result;
    }

    /// <summary>
    /// Gives the document the id the driver would: it replaces a missing <c>_id</c> or an empty ObjectId, so the id
    /// is known before the write and is the one stored.
    /// </summary>
    private static BsonValue EnsureId(BsonDocument document)
    {
        if (!document.TryGetValue("_id", out var id))
        {
            id = ObjectId.GenerateNewId();
            document.InsertAt(0, new BsonElement("_id", id));
        }
        else if (id is BsonObjectId { Value: var objectId } && objectId == ObjectId.Empty)
        {
            id = ObjectId.GenerateNewId();
            document["_id"] = id;
        }

        return id;
    }

    /// <summary>Like the Node.js driver's <c>ObjectId.createFromTime</c>: the timestamp (big-endian) then eight zero bytes.</summary>
    private static ObjectId ObjectIdFromTime(long seconds)
    {
        var bytes = new byte[12];
        System.Buffers.Binary.BinaryPrimitives.WriteUInt32BigEndian(bytes, unchecked((uint)seconds));
        return new ObjectId(bytes);
    }

    private JsValue OpenCursor(MigrationContext context, string kind, JsValue collectionName, JsValue a, JsValue b, JsValue tracking)
    {
        var session = context.Session;
        Func<Task<IAsyncCursor<BsonDocument>>> open;
        switch (kind)
        {
            case "find":
                {
                    var collection = Collection(context, collectionName);
                    var filter = new BsonDocumentFilterDefinition<BsonDocument>(Document(a, "The filter"));
                    var options = Document(b, "The options");
                    var findOptions = new FindOptions<BsonDocument, BsonDocument>
                    {
                        Sort = options.TryGetValue("sort", out var sort) ? new BsonDocumentSortDefinition<BsonDocument>(sort.AsBsonDocument) : null,
                        Projection = options.TryGetValue("projection", out var projection)
                            ? new BsonDocumentProjectionDefinition<BsonDocument, BsonDocument>(projection.AsBsonDocument)
                            : null,
                        Skip = options.TryGetValue("skip", out var skip) ? skip.ToInt32() : null,
                        Limit = options.TryGetValue("limit", out var limit) ? limit.ToInt32() : null,
                        BatchSize = options.TryGetValue("batchSize", out var batchSize) ? batchSize.ToInt32() : null,
                        Hint = options.GetValue("hint", null),
                        Collation = Collation(options),
                    };
                    open = () => session is null
                        ? collection.FindAsync(filter, findOptions, _cancellation)
                        : collection.FindAsync(session, filter, findOptions, _cancellation);
                    break;
                }

            case "aggregate":
                {
                    var collection = Collection(context, collectionName);
                    var stages = Documents(a, "The pipeline");
                    var pipeline = PipelineDefinition<BsonDocument, BsonDocument>.Create(stages);
                    var options = Document(b, "The options");
                    if (stages is [.., var last] && last.ElementCount > 0 && last.GetElement(0).Name is "$out" or "$merge")
                    {
                        // A pipeline that writes is run as a tracked command, so it's recorded like every other write.
                        var command = new BsonDocument
                        {
                            { "aggregate", collectionName.AsString() },
                            { "pipeline", new BsonArray(stages) },
                            { "cursor", new BsonDocument() },
                        };
                        command.AddRange(options.Where(o => o.Name is "allowDiskUse" or "hint" or "collation" or "let"));
                        var tracked = Track(context, context.Database, tracking);
                        open = async () =>
                        {
                            await tracked.RunCommandAsync(command, cancellationToken: _cancellation);
                            return EmptyCursor.Instance;
                        };
                        break;
                    }

                    var aggregateOptions = new AggregateOptions
                    {
                        AllowDiskUse = options.TryGetValue("allowDiskUse", out var allowDiskUse) ? allowDiskUse.ToBoolean() : null,
                        BatchSize = options.TryGetValue("batchSize", out var batchSize) ? batchSize.ToInt32() : null,
                        Hint = options.GetValue("hint", null),
                        Collation = Collation(options),
                        Let = options.TryGetValue("let", out var let) ? let.AsBsonDocument : null,
                    };
                    open = () => session is null
                        ? collection.AggregateAsync(pipeline, aggregateOptions, _cancellation)
                        : collection.AggregateAsync(session, pipeline, aggregateOptions, _cancellation);
                    break;
                }

            case "listIndexes":
                {
                    var collection = Collection(context, collectionName);
                    open = () => session is null
                        ? collection.Indexes.ListAsync(_cancellation)
                        : collection.Indexes.ListAsync(session, _cancellation);
                    break;
                }

            case "listCollections":
                {
                    var options = Document(b, "The options");
                    var unknown = options.Names.Where(name => name != "batchSize").ToList();
                    if (unknown.Count > 0)
                    {
                        throw new JavaScriptException(_engine.Intrinsics.TypeError,
                            $"Unknown listCollections option(s): {string.Join(", ", unknown)}. Use nameOnly or batchSize.");
                    }

                    var listOptions = new ListCollectionsOptions
                    {
                        Filter = new BsonDocumentFilterDefinition<BsonDocument>(Document(a, "The filter")),
                        BatchSize = options.TryGetValue("batchSize", out var batchSize) ? batchSize.ToInt32() : null,
                    };
                    open = () => session is null
                        ? context.Database.ListCollectionsAsync(listOptions, _cancellation)
                        : context.Database.ListCollectionsAsync(session, listOptions, _cancellation);
                    break;
                }

            default:
                throw new JavaScriptException(_engine.Intrinsics.TypeError, $"Unknown cursor '{kind}'.");
        }

        return Async(open, cursor =>
        {
            var handle = ++_nextCursor;
            _cursors[handle] = cursor;
            return new JsNumber(handle);
        });
    }

    private void CloseCursor(int handle)
    {
        if (_cursors.Remove(handle, out var cursor))
        {
            cursor.Dispose();
        }
    }

    /// <summary>
    /// Starts <paramref name="operation"/> after the previous one finishes, so a session is never used concurrently, and
    /// returns a promise that settles (on the script's thread, in <see cref="Await"/>) with what <paramref name="map"/> makes of the result.
    /// </summary>
    private JsValue Async<T>(Func<Task<T>> operation, Func<T, JsValue> map)
    {
        // LazyCancellation: a cancelled call still waits for the one before it, so _last only finishes when they all have.
        var task = _last.ContinueWith(_ => operation(), _cancellation, TaskContinuationOptions.LazyCancellation, TaskScheduler.Default).Unwrap();
        _last = task.ContinueWith(_ => { }, CancellationToken.None, TaskContinuationOptions.None, TaskScheduler.Default);
        var (promise, resolve, reject) = _engine.Advanced.RegisterPromise();
        _pending.Add((task, () =>
        {
            if (task.IsCompletedSuccessfully)
            {
                resolve(Guard("result", () => map(task.Result)));
            }
            else
            {
                reject(Error(task.Exception?.GetBaseException() ?? new OperationCanceledException(_cancellation)));
            }
        }
        ));
        return promise;
    }

    private JsObject Result(params (string Name, JsValue Value)[] properties)
    {
        var o = new JsObject(_engine);
        foreach (var (name, value) in properties)
        {
            o.Set(name, value);
        }

        return o;
    }
}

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
            && !_snapshots.ContainsKey(path) && ScriptMigrationSource.IsTypeScriptFile(path) && File.Exists(path))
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

internal sealed class EmptyCursor : IAsyncCursor<BsonDocument>
{
    public static readonly EmptyCursor Instance = new();

    public IEnumerable<BsonDocument> Current => [];

    public bool MoveNext(CancellationToken cancellationToken = default) => false;

    public Task<bool> MoveNextAsync(CancellationToken cancellationToken = default) => Task.FromResult(false);

    public void Dispose()
    {
    }
}

internal static partial class Log
{
    [LoggerMessage(Message = "{Message}")]
    public static partial void Message(ILogger logger, LogLevel level, string message);
}
