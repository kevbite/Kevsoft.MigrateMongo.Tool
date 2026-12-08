using System.Globalization;
using Jint.Native;
using MongoDB.Bson;
using MongoDB.Driver;

namespace Kevsoft.MigrateMongo.Scripting;

/// <summary>
/// A collection's writes (inserts, updates, replaces, deletes, bulk writes and index changes), one handler each. They run
/// through the context's <see cref="TrackedCollection{T}"/>, so they're recorded with the collection's label, and return
/// results shaped like the Node.js driver's. Every handler reads <c>collection</c> and <c>tracking</c> as well as its own
/// arguments.
/// </summary>
internal sealed class WriteOperations(ScriptEngine engine, BsonMarshaller bson, EventLoop loop, MigrationContext context)
{
    public void Register(DatabaseOperations operations)
    {
        operations.Add("insertOne", InsertOne);
        operations.Add("insertMany", InsertMany);
        operations.Add("updateOne", UpdateOne);
        operations.Add("updateMany", UpdateMany);
        operations.Add("replaceOne", ReplaceOne);
        operations.Add("deleteOne", DeleteOne);
        operations.Add("deleteMany", DeleteMany);
        operations.Add("bulkWrite", BulkWrite);
        operations.Add("createIndex", CreateIndex);
        operations.Add("dropIndex", DropIndex);
        operations.Add("dropIndexes", DropIndexes);
    }

    /// <summary><c>{ document }</c></summary>
    private JsValue InsertOne(JsValue arguments)
    {
        var collection = Collection(arguments);
        var document = bson.RequiredDocument(arguments.Named("document"), "insertOne needs a document.");
        EnsureId(document);
        var acknowledged = Acknowledged(collection);
        return loop.Start(async () =>
        {
            await collection.InsertOneAsync(document, null, engine.Cancellation);
            return document["_id"];
        }, inserted => engine.Object(("acknowledged", acknowledged), ("insertedId", bson.FromBson(inserted))));
    }

    /// <summary><c>{ documents, options: { ordered } }</c></summary>
    private JsValue InsertMany(JsValue arguments)
    {
        var collection = Collection(arguments);
        var documents = bson.Documents(arguments.Named("documents"), "The documents");
        documents.ForEach(EnsureId);
        var options = bson.Document(arguments.Named("options"), "The options");
        var insertOptions = new InsertManyOptions { IsOrdered = options.GetValue("ordered", true).ToBoolean() };
        var acknowledged = Acknowledged(collection);
        return loop.Start(async () =>
        {
            await collection.InsertManyAsync(documents, insertOptions, engine.Cancellation);
            return documents.Select(d => d["_id"]).ToList();
        }, inserted => engine.Object(
            ("acknowledged", acknowledged),
            ("insertedCount", new JsNumber(inserted.Count)),
            ("insertedIds", IdsByIndex(inserted.Select((id, index) => (index, id))))));
    }

    /// <summary><c>{ filter, update, options: { upsert, hint, collation, arrayFilters } }</c></summary>
    private JsValue UpdateOne(JsValue arguments)
    {
        var (collection, filter, update, options) = UpdateArguments(arguments, "updateOne");
        return loop.Start(() => collection.UpdateOneAsync(filter, update, options, engine.Cancellation), UpdateResult);
    }

    /// <summary><c>{ filter, update, options: { upsert, hint, collation, arrayFilters } }</c></summary>
    private JsValue UpdateMany(JsValue arguments)
    {
        var (collection, filter, update, options) = UpdateArguments(arguments, "updateMany");
        return loop.Start(() => collection.UpdateManyAsync(filter, update, options, engine.Cancellation), UpdateResult);
    }

    /// <summary><c>{ filter, replacement, options: { upsert, hint, collation } }</c></summary>
    private JsValue ReplaceOne(JsValue arguments)
    {
        var collection = Collection(arguments);
        var filter = Filter(arguments, "replaceOne");
        var replacement = bson.RequiredDocument(arguments.Named("replacement"), "replaceOne needs a replacement document.");
        var options = bson.Document(arguments.Named("options"), "The options");
        var replaceOptions = new ReplaceOptions
        {
            IsUpsert = options.GetValue("upsert", false).ToBoolean(),
            Hint = options.GetValue("hint", null),
            Collation = DriverOptions.Collation(options),
        };
        return loop.Start(() => collection.ReplaceOneAsync(filter, replacement, replaceOptions, engine.Cancellation), UpdateResult);
    }

    /// <summary><c>{ filter, options: { hint, collation } }</c></summary>
    private JsValue DeleteOne(JsValue arguments)
    {
        var (collection, filter, options) = DeleteArguments(arguments, "deleteOne");
        return loop.Start(() => collection.DeleteOneAsync(filter, options, engine.Cancellation), DeleteResult);
    }

    /// <summary><c>{ filter, options: { hint, collation } }</c></summary>
    private JsValue DeleteMany(JsValue arguments)
    {
        var (collection, filter, options) = DeleteArguments(arguments, "deleteMany");
        return loop.Start(() => collection.DeleteManyAsync(filter, options, engine.Cancellation), DeleteResult);
    }

    /// <summary><c>{ operations, options: { ordered } }</c></summary>
    private JsValue BulkWrite(JsValue arguments)
    {
        var collection = Collection(arguments);
        var requests = (bson.ToBson(arguments.Named("operations")) as BsonArray ?? throw engine.TypeError("bulkWrite needs an array of operations."))
            .Select(WriteModel)
            .ToList();
        var inserts = requests
            .Select((request, index) => (Index: index, Request: request))
            .Where(r => r.Request is InsertOneModel<BsonDocument>)
            .Select(r => (r.Index, ((InsertOneModel<BsonDocument>)r.Request).Document))
            .ToList();
        inserts.ForEach(i => EnsureId(i.Document));
        var insertedIds = () => inserts.Select(i => (i.Index, Id: i.Document["_id"]));
        var options = bson.Document(arguments.Named("options"), "The options");
        var bulkOptions = new BulkWriteOptions { IsOrdered = options.GetValue("ordered", true).ToBoolean() };
        return loop.Start(() => collection.BulkWriteAsync(requests, bulkOptions, engine.Cancellation), r => r.IsAcknowledged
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

    /// <summary><c>{ keys, options }</c>, where the options are the <c>createIndexes</c> index options (<c>name</c>, <c>unique</c>, ...).</summary>
    private JsValue CreateIndex(JsValue arguments)
    {
        var collection = Collection(arguments);
        var keys = bson.Document(arguments.Named("keys"), "The index keys");
        if (keys.ElementCount == 0)
        {
            throw engine.TypeError("createIndex needs the index keys, e.g. { email: 1 }.");
        }

        var options = bson.Document(arguments.Named("options"), "The options");
        var name = options.GetValue("name", null)?.AsString ?? string.Join("_", keys.Select(k => $"{k.Name}_{k.Value}"));
        var index = new BsonDocument { { "key", keys }, { "name", name } };
        index.AddRange(options.Where(e => e.Name != "name"));
        return loop.Start(() => collection.CreateIndexAsync(index, engine.Cancellation), _ => new JsString(name));
    }

    /// <summary><c>{ name }</c></summary>
    private JsValue DropIndex(JsValue arguments)
    {
        var collection = Collection(arguments);
        var name = arguments.NamedString("name") ?? throw engine.TypeError("dropIndex needs the index name.");
        return loop.Start(async () =>
        {
            await collection.DropIndexAsync(name, cancellationToken: engine.Cancellation);
            return true;
        }, _ => JsValue.Undefined);
    }

    /// <summary><c>{}</c></summary>
    private JsValue DropIndexes(JsValue arguments)
    {
        var collection = Collection(arguments);
        return loop.Start(async () =>
        {
            await collection.DropAllIndexesAsync(engine.Cancellation);
            return true;
        }, _ => JsValue.Undefined);
    }

    private TrackedCollection<BsonDocument> Collection(JsValue arguments) =>
        DriverOptions.Track(context, DriverOptions.CollectionName(engine, arguments), arguments.Named("tracking"));

    private BsonDocumentFilterDefinition<BsonDocument> Filter(JsValue arguments, string operation) =>
        new(bson.RequiredFilter(arguments.Named("filter"), operation));

    private (TrackedCollection<BsonDocument>, FilterDefinition<BsonDocument>, UpdateDefinition<BsonDocument>, UpdateOptions) UpdateArguments(
        JsValue arguments, string operation)
    {
        var collection = Collection(arguments);
        var filter = Filter(arguments, operation);
        var update = Update(arguments.Named("update"));
        var options = bson.Document(arguments.Named("options"), "The options");
        return (collection, filter, update, new UpdateOptions
        {
            IsUpsert = options.GetValue("upsert", false).ToBoolean(),
            Hint = options.GetValue("hint", null),
            Collation = DriverOptions.Collation(options),
            ArrayFilters = DriverOptions.ArrayFilters(options),
        });
    }

    private (TrackedCollection<BsonDocument>, FilterDefinition<BsonDocument>, DeleteOptions) DeleteArguments(JsValue arguments, string operation)
    {
        var collection = Collection(arguments);
        var filter = Filter(arguments, operation);
        var options = bson.Document(arguments.Named("options"), "The options");
        return (collection, filter, new DeleteOptions { Hint = options.GetValue("hint", null), Collation = DriverOptions.Collation(options) });
    }

    /// <summary>
    /// Whether an insert is acknowledged: always in a transaction (it commits with majority write concern), otherwise as
    /// the collection's write concern says (<c>w: 0</c> isn't).
    /// </summary>
    private JsBoolean Acknowledged(TrackedCollection<BsonDocument> collection) =>
        context.Session is { IsInTransaction: true } || collection.Collection.Settings.WriteConcern is not { IsAcknowledged: false }
            ? JsBoolean.True
            : JsBoolean.False;

    // An unacknowledged (w: 0) write reports zero counts, as the Node.js driver does, so every typed field is present.
    private JsObject UpdateResult(UpdateResult r) => r.IsAcknowledged
        ? UpdateResult(true, r.MatchedCount, r.IsModifiedCountAvailable ? r.ModifiedCount : 0, r.UpsertedId)
        : UpdateResult(false, 0, 0, null);

    private JsObject UpdateResult(ReplaceOneResult r) => r.IsAcknowledged
        ? UpdateResult(true, r.MatchedCount, r.IsModifiedCountAvailable ? r.ModifiedCount : 0, r.UpsertedId)
        : UpdateResult(false, 0, 0, null);

    private JsObject UpdateResult(bool acknowledged, long matched, long modified, BsonValue? upsertedId) => engine.Object(
        ("acknowledged", acknowledged ? JsBoolean.True : JsBoolean.False),
        ("matchedCount", new JsNumber(matched)),
        ("modifiedCount", new JsNumber(modified)),
        ("upsertedCount", new JsNumber(upsertedId is null ? 0 : 1)),
        ("upsertedId", upsertedId is null ? JsValue.Null : bson.FromBson(upsertedId)));

    private JsObject DeleteResult(DeleteResult r) => r.IsAcknowledged
        ? engine.Object(("acknowledged", JsBoolean.True), ("deletedCount", new JsNumber(r.DeletedCount)))
        : engine.Object(("acknowledged", JsBoolean.False), ("deletedCount", new JsNumber(0)));

    private UpdateDefinition<BsonDocument> Update(JsValue value) => bson.ToBson(value) switch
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
        var collation = DriverOptions.Collation(body);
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

        return kind switch
        {
            "insertOne" => new InsertOneModel<BsonDocument>(body.GetValue("document", null) as BsonDocument
                                                            ?? throw engine.TypeError("bulkWrite insertOne needs a document.")),
            "updateOne" => new UpdateOneModel<BsonDocument>(FilterOf(), UpdateOf())
            {
                IsUpsert = upsert,
                Hint = hint,
                Collation = collation,
                ArrayFilters = DriverOptions.ArrayFilters(body),
            },
            "updateMany" => new UpdateManyModel<BsonDocument>(FilterOf(), UpdateOf())
            {
                IsUpsert = upsert,
                Hint = hint,
                Collation = collation,
                ArrayFilters = DriverOptions.ArrayFilters(body),
            },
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
            result.Set(index.ToString(CultureInfo.InvariantCulture), bson.FromBson(id));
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
}
