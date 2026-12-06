using System.Globalization;
using Jint;
using Jint.Native;
using Jint.Native.Object;
using Jint.Runtime;
using MongoDB.Bson;
using MongoDB.Driver;

namespace Kevsoft.MigrateMongo.Scripting;

/// <summary>
/// The database natives: writes, cursors, counts and commands, run through the <see cref="MigrationContext"/> so they're
/// tracked, use its session and show up in <c>show</c>. Every driver call is <see cref="BsonDocument"/>-typed, so it works
/// under Native AOT.
/// </summary>
internal sealed class MongoBridge(ScriptEngine engine, ScriptErrors errors, BsonMarshaller bson, EventLoop loop, MigrationContext context) : IDisposable
{
    private readonly ScriptErrors _errors = errors;
    private readonly BsonMarshaller _bson = bson;
    private readonly EventLoop _loop = loop;
    private readonly MigrationContext _context = context;
    private readonly Dictionary<int, IAsyncCursor<BsonDocument>> _cursors = [];
    private int _nextCursor;

    public void Register(JsObject n)
    {
        var context = _context;
        var database = context.Database;
        n.Set("databaseName", database.DatabaseNamespace.DatabaseName);

        _errors.Define(n, "write", a =>
        {
            var kind = a.Arg(0).AsString();
            var tracked = Track(context, a.Arg(1).AsString(), a.Arg(2));
            return Write(kind, tracked, a.Arg(3), a.Arg(4), a.Arg(5));
        });

        _errors.Define(n, "command", a =>
        {
            var command = _bson.RequiredDocument(a.Arg(0), "command needs a command document.");
            var tracked = Track(context, database, a.Arg(1));
            return _loop.Start(() => tracked.RunCommandAsync(command, cancellationToken: engine.Cancellation), _bson.FromBson);
        });

        _errors.Define(n, "adminCommand", a =>
        {
            var command = _bson.RequiredDocument(a.Arg(0), "adminCommand needs a command document.");
            var tracked = Track(context, database.Client.GetDatabase("admin"), a.Arg(1));
            return _loop.Start(() => tracked.RunCommandAsync(command, cancellationToken: engine.Cancellation), _bson.FromBson);
        });

        _errors.Define(n, "openCursor", a => OpenCursor(context, a.Arg(0).AsString(), a.Arg(1), a.Arg(2), a.Arg(3), a.Arg(4)));

        _errors.Define(n, "nextBatch", a =>
        {
            var handle = (int)a.Arg(0).AsNumber();
            if (!_cursors.TryGetValue(handle, out var cursor))
            {
                throw new JavaScriptException(engine.Jint.Intrinsics.Error, "The cursor is closed.");
            }

            return _loop.Start(async () => await cursor.MoveNextAsync(engine.Cancellation) ? cursor.Current.ToList() : null, batch =>
            {
                if (batch is null)
                {
                    CloseCursor(handle);
                    return JsValue.Null;
                }

                return new JsArray(engine.Jint, batch.Select(d => _bson.FromBson(d)).ToArray());
            });
        });

        _errors.Define(n, "closeCursor", a =>
        {
            CloseCursor((int)a.Arg(0).AsNumber());
            return JsValue.Undefined;
        });

        _errors.Define(n, "count", a =>
        {
            var collection = Collection(context, a.Arg(0));
            var filter = _bson.Document(a.Arg(1), "The filter");
            var options = _bson.Document(a.Arg(2), "The options");
            var countOptions = new CountOptions
            {
                Limit = options.TryGetValue("limit", out var limit) ? limit.ToInt64() : null,
                Skip = options.TryGetValue("skip", out var skip) ? skip.ToInt64() : null,
                Hint = options.GetValue("hint", null),
                Collation = Collation(options),
            };
            return _loop.Start(() => context.Session is { } session
                ? collection.CountDocumentsAsync(session, filter, countOptions, engine.Cancellation)
                : collection.CountDocumentsAsync(filter, countOptions, engine.Cancellation), count => new JsNumber(count));
        });

        _errors.Define(n, "estimatedCount", a =>
        {
            var collection = Collection(context, a.Arg(0));
            // The count command can't run in a transaction or see its writes, so count the documents in it instead.
            return _loop.Start(() => context.Session is { IsInTransaction: true } session
                ? collection.CountDocumentsAsync(session, FilterDefinition<BsonDocument>.Empty, null, engine.Cancellation)
                : collection.EstimatedDocumentCountAsync(null, engine.Cancellation), count => new JsNumber(count));
        });

        _errors.Define(n, "distinct", a =>
        {
            var collection = Collection(context, a.Arg(0));
            var field = a.Arg(1).IsString() ? a[1].AsString() : throw engine.TypeError("distinct needs a field name.");
            var filter = _bson.Document(a.Arg(2), "The filter");
            return _loop.Start(async () =>
            {
                using var cursor = context.Session is { } session
                    ? await collection.DistinctAsync<BsonValue>(session, field, filter, null, engine.Cancellation)
                    : await collection.DistinctAsync<BsonValue>(field, filter, null, engine.Cancellation);
                return await cursor.ToListAsync(engine.Cancellation);
            }, values => new JsArray(engine.Jint, values.Select(_bson.FromBson).ToArray()));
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
                    var document = _bson.RequiredDocument(a, "insertOne needs a document.");
                    EnsureId(document);
                    var acknowledged = Acknowledged(tracked);
                    return _loop.Start(async () =>
                    {
                        await tracked.InsertOneAsync(document, null, engine.Cancellation);
                        return document["_id"];
                    }, inserted => engine.Object(("acknowledged", acknowledged), ("insertedId", _bson.FromBson(inserted))));
                }

            case "insertMany":
                {
                    var documents = _bson.Documents(a, "The documents");
                    documents.ForEach(EnsureId);
                    var options = _bson.Document(b, "The options");
                    var insertOptions = new InsertManyOptions { IsOrdered = options.GetValue("ordered", true).ToBoolean() };
                    var acknowledged = Acknowledged(tracked);
                    return _loop.Start(async () =>
                    {
                        await tracked.InsertManyAsync(documents, insertOptions, engine.Cancellation);
                        return documents.Select(d => d["_id"]).ToList();
                    }, inserted => engine.Object(
                        ("acknowledged", acknowledged),
                        ("insertedCount", new JsNumber(inserted.Count)),
                        ("insertedIds", IdsByIndex(inserted.Select((id, index) => (index, id))))));
                }

            case "updateOne" or "updateMany":
                {
                    var filter = new BsonDocumentFilterDefinition<BsonDocument>(_bson.RequiredFilter(a, kind));
                    var update = Update(b);
                    var options = _bson.Document(c, "The options");
                    var updateOptions = new UpdateOptions
                    {
                        IsUpsert = options.GetValue("upsert", false).ToBoolean(),
                        Hint = options.GetValue("hint", null),
                        Collation = Collation(options),
                        ArrayFilters = options.TryGetValue("arrayFilters", out var arrayFilters)
                            ? arrayFilters.AsBsonArray.Select(f => (ArrayFilterDefinition)new BsonDocumentArrayFilterDefinition<BsonDocument>(f.AsBsonDocument)).ToList()
                            : null,
                    };
                    return _loop.Start(
                        () => kind == "updateOne"
                            ? tracked.UpdateOneAsync(filter, update, updateOptions, engine.Cancellation)
                            : tracked.UpdateManyAsync(filter, update, updateOptions, engine.Cancellation),
                        UpdateResult);
                }

            case "replaceOne":
                {
                    var filter = new BsonDocumentFilterDefinition<BsonDocument>(_bson.RequiredFilter(a, kind));
                    var replacement = _bson.RequiredDocument(b, "replaceOne needs a replacement document.");
                    var options = _bson.Document(c, "The options");
                    var replaceOptions = new ReplaceOptions
                    {
                        IsUpsert = options.GetValue("upsert", false).ToBoolean(),
                        Hint = options.GetValue("hint", null),
                        Collation = Collation(options),
                    };
                    return _loop.Start(() => tracked.ReplaceOneAsync(filter, replacement, replaceOptions, engine.Cancellation), UpdateResult);
                }

            case "deleteOne" or "deleteMany":
                {
                    var filter = new BsonDocumentFilterDefinition<BsonDocument>(_bson.RequiredFilter(a, kind));
                    var options = _bson.Document(b, "The options");
                    var deleteOptions = new DeleteOptions { Hint = options.GetValue("hint", null), Collation = Collation(options) };
                    return _loop.Start(
                        () => kind == "deleteOne"
                            ? tracked.DeleteOneAsync(filter, deleteOptions, engine.Cancellation)
                            : tracked.DeleteManyAsync(filter, deleteOptions, engine.Cancellation),
                        r => r.IsAcknowledged
                            ? engine.Object(("acknowledged", JsBoolean.True), ("deletedCount", new JsNumber(r.DeletedCount)))
                            : engine.Object(("acknowledged", JsBoolean.False), ("deletedCount", new JsNumber(0))));
                }

            case "bulkWrite":
                {
                    var requests = (_bson.ToBson(a) as BsonArray ?? throw engine.TypeError("bulkWrite needs an array of operations."))
                        .Select(WriteModel)
                        .ToList();
                    var inserts = requests
                        .Select((request, index) => (Index: index, Request: request))
                        .Where(r => r.Request is InsertOneModel<BsonDocument>)
                        .Select(r => (r.Index, ((InsertOneModel<BsonDocument>)r.Request).Document))
                        .ToList();
                    inserts.ForEach(i => EnsureId(i.Document));
                    var insertedIds = () => inserts.Select(i => (i.Index, Id: i.Document["_id"]));
                    var options = _bson.Document(b, "The options");
                    var bulkOptions = new BulkWriteOptions { IsOrdered = options.GetValue("ordered", true).ToBoolean() };
                    return _loop.Start(() => tracked.BulkWriteAsync(requests, bulkOptions, engine.Cancellation), r => r.IsAcknowledged
                        ? engine.Object(
                            ("acknowledged", JsBoolean.True),
                            ("insertedCount", new JsNumber(r.InsertedCount)),
                            ("matchedCount", new JsNumber(r.MatchedCount)),
                            ("modifiedCount", new JsNumber(r.IsModifiedCountAvailable ? r.ModifiedCount : 0)),
                            ("deletedCount", new JsNumber(r.DeletedCount)),
                            ("upsertedCount", new JsNumber(r.Upserts.Count)),
                            ("insertedIds", IdsByIndex(insertedIds())),
                            ("upsertedIds", IdsByIndex(r.Upserts.Select(u => (u.Index, u.Id)))))
                        : engine.Object(
                            ("acknowledged", JsBoolean.False),
                            ("insertedCount", new JsNumber(0)),
                            ("matchedCount", new JsNumber(0)),
                            ("modifiedCount", new JsNumber(0)),
                            ("deletedCount", new JsNumber(0)),
                            ("upsertedCount", new JsNumber(0)),
                            ("insertedIds", IdsByIndex(insertedIds())),
                            ("upsertedIds", IdsByIndex([]))));
                }

            case "createIndex":
                {
                    var keys = _bson.Document(a, "The index keys");
                    if (keys.ElementCount == 0)
                    {
                        throw engine.TypeError("createIndex needs the index keys, e.g. { email: 1 }.");
                    }

                    var options = _bson.Document(b, "The options");
                    var name = options.GetValue("name", null)?.AsString ?? string.Join("_", keys.Select(k => $"{k.Name}_{k.Value}"));
                    var index = new BsonDocument { { "key", keys }, { "name", name } };
                    index.AddRange(options.Where(e => e.Name != "name"));
                    return _loop.Start(() => tracked.CreateIndexAsync(index, engine.Cancellation), _ => new JsString(name));
                }

            case "dropIndex":
                {
                    var name = a.IsString() ? a.AsString() : throw engine.TypeError("dropIndex needs the index name.");
                    return _loop.Start(async () =>
                    {
                        await tracked.DropIndexAsync(name, cancellationToken: engine.Cancellation);
                        return true;
                    }, _ => JsValue.Undefined);
                }

            case "dropIndexes":
                return _loop.Start(async () =>
                {
                    await tracked.DropAllIndexesAsync(engine.Cancellation);
                    return true;
                }, _ => JsValue.Undefined);

            default:
                throw engine.TypeError($"Unknown write '{kind}'.");
        }
    }

    /// <summary>
    /// Whether an insert is acknowledged: always in a transaction (it commits with majority write concern), otherwise as
    /// the collection's write concern says (<c>w: 0</c> isn't).
    /// </summary>
    private JsBoolean Acknowledged(TrackedCollection<BsonDocument> tracked) =>
        _context.Session is { IsInTransaction: true } || tracked.Collection.Settings.WriteConcern is not { IsAcknowledged: false }
            ? JsBoolean.True
            : JsBoolean.False;

    // An unacknowledged (w: 0) write reports zero counts, as the Node.js driver does, so every typed field is present.
    private JsObject UpdateResult(UpdateResult r) => r.IsAcknowledged
        ? engine.Object(
            ("acknowledged", JsBoolean.True),
            ("matchedCount", new JsNumber(r.MatchedCount)),
            ("modifiedCount", new JsNumber(r.IsModifiedCountAvailable ? r.ModifiedCount : 0)),
            ("upsertedCount", new JsNumber(r.UpsertedId is null ? 0 : 1)),
            ("upsertedId", r.UpsertedId is null ? JsValue.Null : _bson.FromBson(r.UpsertedId)))
        : engine.Object(
            ("acknowledged", JsBoolean.False),
            ("matchedCount", new JsNumber(0)),
            ("modifiedCount", new JsNumber(0)),
            ("upsertedCount", new JsNumber(0)),
            ("upsertedId", JsValue.Null));

    private JsObject UpdateResult(ReplaceOneResult r) => r.IsAcknowledged
        ? engine.Object(
            ("acknowledged", JsBoolean.True),
            ("matchedCount", new JsNumber(r.MatchedCount)),
            ("modifiedCount", new JsNumber(r.IsModifiedCountAvailable ? r.ModifiedCount : 0)),
            ("upsertedCount", new JsNumber(r.UpsertedId is null ? 0 : 1)),
            ("upsertedId", r.UpsertedId is null ? JsValue.Null : _bson.FromBson(r.UpsertedId)))
        : engine.Object(
            ("acknowledged", JsBoolean.False),
            ("matchedCount", new JsNumber(0)),
            ("modifiedCount", new JsNumber(0)),
            ("upsertedCount", new JsNumber(0)),
            ("upsertedId", JsValue.Null));

    private UpdateDefinition<BsonDocument> Update(JsValue value) => _bson.ToBson(value) switch
    {
        BsonArray stages when stages.All(s => s is BsonDocument) =>
            new PipelineUpdateDefinition<BsonDocument>(PipelineDefinition<BsonDocument, BsonDocument>.Create(stages.Select(s => s.AsBsonDocument))),
        BsonDocument document => new BsonDocumentUpdateDefinition<BsonDocument>(document),
        _ => throw engine.TypeError("The update must be an update document or an aggregation pipeline."),
    };

    private WriteModel<BsonDocument> WriteModel(BsonValue operation)
    {
        if (operation is not BsonDocument { ElementCount: 1 } document || document.GetElement(0).Value is not BsonDocument body)
        {
            throw engine.TypeError("Each bulkWrite operation must be like { insertOne: { document } } or { updateOne: { filter, update } }.");
        }

        var kind = document.GetElement(0).Name;
        var upsert = body.GetValue("upsert", false).ToBoolean();
        var hint = body.GetValue("hint", null);
        var collation = Collation(body);
        // A missing filter fails rather than defaulting to {}, which would update, replace or delete every document.
        BsonDocumentFilterDefinition<BsonDocument> FilterOf() => body.GetValue("filter", null) is BsonDocument filter
            ? new BsonDocumentFilterDefinition<BsonDocument>(filter)
            : throw engine.TypeError($"bulkWrite {kind} needs a filter; pass {{}} to match every document.");
        UpdateDefinition<BsonDocument> UpdateOf() => body.GetValue("update", null) switch
        {
            BsonArray stages => new PipelineUpdateDefinition<BsonDocument>(PipelineDefinition<BsonDocument, BsonDocument>.Create(stages.Select(s => s.AsBsonDocument))),
            BsonDocument update => new BsonDocumentUpdateDefinition<BsonDocument>(update),
            _ => throw engine.TypeError($"bulkWrite {kind} needs an update."),
        };
        List<ArrayFilterDefinition>? ArrayFiltersOf() => body.TryGetValue("arrayFilters", out var filters)
            ? filters.AsBsonArray.Select(f => (ArrayFilterDefinition)new BsonDocumentArrayFilterDefinition<BsonDocument>(f.AsBsonDocument)).ToList()
            : null;

        return kind switch
        {
            "insertOne" => new InsertOneModel<BsonDocument>(body.GetValue("document", null) as BsonDocument
                                                            ?? throw engine.TypeError("bulkWrite insertOne needs a document.")),
            "updateOne" => new UpdateOneModel<BsonDocument>(FilterOf(), UpdateOf()) { IsUpsert = upsert, Hint = hint, Collation = collation, ArrayFilters = ArrayFiltersOf() },
            "updateMany" => new UpdateManyModel<BsonDocument>(FilterOf(), UpdateOf()) { IsUpsert = upsert, Hint = hint, Collation = collation, ArrayFilters = ArrayFiltersOf() },
            "replaceOne" => new ReplaceOneModel<BsonDocument>(FilterOf(), body.GetValue("replacement", null) as BsonDocument
                                                                      ?? throw engine.TypeError("bulkWrite replaceOne needs a replacement."))
            {
                IsUpsert = upsert,
                Hint = hint,
                Collation = collation,
            },
            "deleteOne" => new DeleteOneModel<BsonDocument>(FilterOf()) { Hint = hint, Collation = collation },
            "deleteMany" => new DeleteManyModel<BsonDocument>(FilterOf()) { Hint = hint, Collation = collation },
            _ => throw engine.TypeError($"Unknown bulkWrite operation '{kind}'."),
        };
    }

    /// <summary>Ids keyed by the index of the operation or document they're from, as the Node.js driver returns them.</summary>
    private JsObject IdsByIndex(IEnumerable<(int Index, BsonValue Id)> ids)
    {
        var result = new JsObject(engine.Jint);
        foreach (var (index, id) in ids)
        {
            result.Set(index.ToString(CultureInfo.InvariantCulture), _bson.FromBson(id));
        }

        return result;
    }

    /// <summary>
    /// Gives a document without an <c>_id</c> an ObjectId, as the Node.js driver does. The driver may still replace an
    /// empty id (e.g. an all-zero ObjectId or UUID) while writing, so inserted ids are read from the documents afterwards.
    /// </summary>
    private static void EnsureId(BsonDocument document)
    {
        if (!document.Contains("_id"))
        {
            document.InsertAt(0, new BsonElement("_id", ObjectId.GenerateNewId()));
        }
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
                    var filter = new BsonDocumentFilterDefinition<BsonDocument>(_bson.Document(a, "The filter"));
                    var options = _bson.Document(b, "The options");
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
                        ? collection.FindAsync(filter, findOptions, engine.Cancellation)
                        : collection.FindAsync(session, filter, findOptions, engine.Cancellation);
                    break;
                }

            case "aggregate":
                {
                    var collection = Collection(context, collectionName);
                    var stages = _bson.Documents(a, "The pipeline");
                    var pipeline = PipelineDefinition<BsonDocument, BsonDocument>.Create(stages);
                    var options = _bson.Document(b, "The options");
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
                            await tracked.RunCommandAsync(command, cancellationToken: engine.Cancellation);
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
                        ? collection.AggregateAsync(pipeline, aggregateOptions, engine.Cancellation)
                        : collection.AggregateAsync(session, pipeline, aggregateOptions, engine.Cancellation);
                    break;
                }

            case "listIndexes":
                {
                    var collection = Collection(context, collectionName);
                    open = () => session is null
                        ? collection.Indexes.ListAsync(engine.Cancellation)
                        : collection.Indexes.ListAsync(session, engine.Cancellation);
                    break;
                }

            case "listCollections":
                {
                    var options = _bson.Document(b, "The options");
                    var unknown = options.Names.Where(name => name != "batchSize").ToList();
                    if (unknown.Count > 0)
                    {
                        throw engine.TypeError($"Unknown listCollections option(s): {string.Join(", ", unknown)}. Use nameOnly or batchSize.");
                    }

                    var listOptions = new ListCollectionsOptions
                    {
                        Filter = new BsonDocumentFilterDefinition<BsonDocument>(_bson.Document(a, "The filter")),
                        BatchSize = options.TryGetValue("batchSize", out var batchSize) ? batchSize.ToInt32() : null,
                    };
                    open = () => session is null
                        ? context.Database.ListCollectionsAsync(listOptions, engine.Cancellation)
                        : context.Database.ListCollectionsAsync(session, listOptions, engine.Cancellation);
                    break;
                }

            default:
                throw engine.TypeError($"Unknown cursor '{kind}'.");
        }

        return _loop.Start(open, cursor =>
        {
            var handle = ++_nextCursor;
            _cursors[handle] = cursor;
            return new JsNumber(handle);
        });
    }

    public void Dispose()
    {
        foreach (var cursor in _cursors.Values)
        {
            cursor.Dispose();
        }

        _cursors.Clear();
    }

    private void CloseCursor(int handle)
    {
        if (_cursors.Remove(handle, out var cursor))
        {
            cursor.Dispose();
        }
    }
}
