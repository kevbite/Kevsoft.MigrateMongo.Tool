using Jint.Native;
using MongoDB.Bson;
using MongoDB.Driver;

namespace Kevsoft.MigrateMongo.Scripting;

/// <summary>
/// Reads, one handler each: the cursors (<c>find</c>, <c>aggregate</c>, <c>listIndexes</c>, <c>listCollections</c>),
/// which open a cursor in the <see cref="CursorTable"/> and return its handle for <c>nextBatch</c>, and the counts and
/// <c>distinct</c>, which return their result. They use the context's session but aren't recorded, except an aggregation
/// that ends in <c>$out</c> or <c>$merge</c>, which writes.
/// </summary>
internal sealed class ReadOperations(ScriptEngine engine, BsonMarshaller bson, EventLoop loop, MigrationContext context, CursorTable cursors)
{
    public void Register(DatabaseOperations operations)
    {
        operations.Add("find", Find);
        operations.Add("aggregate", Aggregate);
        operations.Add("listIndexes", ListIndexes);
        operations.Add("listCollections", ListCollections);
        operations.Add("countDocuments", CountDocuments);
        operations.Add("estimatedDocumentCount", EstimatedDocumentCount);
        operations.Add("distinct", Distinct);
    }

    /// <summary><c>{ collection, filter, options: { sort, projection, skip, limit, batchSize, hint, collation } }</c></summary>
    private JsValue Find(JsValue arguments)
    {
        var collection = Collection(arguments);
        var filter = new BsonDocumentFilterDefinition<BsonDocument>(bson.Document(arguments.Named("filter"), "The filter"));
        var options = bson.Document(arguments.Named("options"), "The options");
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
            Collation = DriverOptions.Collation(options),
        };
        return Open(() => context.Session is { } session
            ? collection.FindAsync(session, filter, findOptions, engine.Cancellation)
            : collection.FindAsync(filter, findOptions, engine.Cancellation));
    }

    /// <summary><c>{ collection, tracking, pipeline, options: { allowDiskUse, batchSize, hint, collation, let } }</c></summary>
    private JsValue Aggregate(JsValue arguments)
    {
        var name = DriverOptions.CollectionName(engine, arguments);
        var stages = bson.Documents(arguments.Named("pipeline"), "The pipeline");
        var options = bson.Document(arguments.Named("options"), "The options");
        if (stages is [.., var last] && last.ElementCount > 0 && last.GetElement(0).Name is "$out" or "$merge")
        {
            // A pipeline that writes is run as a tracked command, so it's recorded like every other write.
            var command = new BsonDocument
            {
                { "aggregate", name },
                { "pipeline", new BsonArray(stages) },
                { "cursor", new BsonDocument() },
            };
            command.AddRange(options.Where(o => o.Name is "allowDiskUse" or "hint" or "collation" or "let"));
            var database = DriverOptions.Track(context, context.Database, arguments.Named("tracking"));
            return Open(async () =>
            {
                await database.RunCommandAsync(command, cancellationToken: engine.Cancellation);
                return EmptyCursor.Instance;
            });
        }

        var collection = context.Database.GetCollection<BsonDocument>(name);
        var pipeline = PipelineDefinition<BsonDocument, BsonDocument>.Create(stages);
        var aggregateOptions = new AggregateOptions
        {
            AllowDiskUse = options.TryGetValue("allowDiskUse", out var allowDiskUse) ? allowDiskUse.ToBoolean() : null,
            BatchSize = options.TryGetValue("batchSize", out var batchSize) ? batchSize.ToInt32() : null,
            Hint = options.GetValue("hint", null),
            Collation = DriverOptions.Collation(options),
            Let = options.TryGetValue("let", out var let) ? let.AsBsonDocument : null,
        };
        return Open(() => context.Session is { } session
            ? collection.AggregateAsync(session, pipeline, aggregateOptions, engine.Cancellation)
            : collection.AggregateAsync(pipeline, aggregateOptions, engine.Cancellation));
    }

    /// <summary><c>{ collection }</c></summary>
    private JsValue ListIndexes(JsValue arguments)
    {
        var collection = Collection(arguments);
        return Open(() => context.Session is { } session
            ? collection.Indexes.ListAsync(session, engine.Cancellation)
            : collection.Indexes.ListAsync(engine.Cancellation));
    }

    /// <summary><c>{ filter, options: { batchSize } }</c></summary>
    private JsValue ListCollections(JsValue arguments)
    {
        var options = bson.Document(arguments.Named("options"), "The options");
        var unknown = options.Names.Where(name => name != "batchSize").ToList();
        if (unknown.Count > 0)
        {
            throw engine.TypeError($"Unknown listCollections option(s): {string.Join(", ", unknown)}. Use nameOnly or batchSize.");
        }

        var listOptions = new ListCollectionsOptions
        {
            Filter = new BsonDocumentFilterDefinition<BsonDocument>(bson.Document(arguments.Named("filter"), "The filter")),
            BatchSize = options.TryGetValue("batchSize", out var batchSize) ? batchSize.ToInt32() : null,
        };
        return Open(() => context.Session is { } session
            ? context.Database.ListCollectionsAsync(session, listOptions, engine.Cancellation)
            : context.Database.ListCollectionsAsync(listOptions, engine.Cancellation));
    }

    /// <summary><c>{ collection, filter, options: { limit, skip, hint, collation } }</c></summary>
    private JsValue CountDocuments(JsValue arguments)
    {
        var collection = Collection(arguments);
        var filter = bson.Document(arguments.Named("filter"), "The filter");
        var options = bson.Document(arguments.Named("options"), "The options");
        var countOptions = new CountOptions
        {
            Limit = options.TryGetValue("limit", out var limit) ? limit.ToInt64() : null,
            Skip = options.TryGetValue("skip", out var skip) ? skip.ToInt64() : null,
            Hint = options.GetValue("hint", null),
            Collation = DriverOptions.Collation(options),
        };
        return loop.Start(() => context.Session is { } session
            ? collection.CountDocumentsAsync(session, filter, countOptions, engine.Cancellation)
            : collection.CountDocumentsAsync(filter, countOptions, engine.Cancellation), count => new JsNumber(count));
    }

    /// <summary><c>{ collection }</c></summary>
    private JsValue EstimatedDocumentCount(JsValue arguments)
    {
        var collection = Collection(arguments);
        // The count command can't run in a transaction or see its writes, so count the documents in it instead.
        return loop.Start(() => context.Session is { IsInTransaction: true } session
            ? collection.CountDocumentsAsync(session, FilterDefinition<BsonDocument>.Empty, null, engine.Cancellation)
            : collection.EstimatedDocumentCountAsync(null, engine.Cancellation), count => new JsNumber(count));
    }

    /// <summary><c>{ collection, field, filter }</c></summary>
    private JsValue Distinct(JsValue arguments)
    {
        var collection = Collection(arguments);
        var field = arguments.NamedString("field") ?? throw engine.TypeError("distinct needs a field name.");
        var filter = bson.Document(arguments.Named("filter"), "The filter");
        return loop.Start(async () =>
        {
            using var cursor = context.Session is { } session
                ? await collection.DistinctAsync<BsonValue>(session, field, filter, null, engine.Cancellation)
                : await collection.DistinctAsync<BsonValue>(field, filter, null, engine.Cancellation);
            return await cursor.ToListAsync(engine.Cancellation);
        }, values => new JsArray(engine.Jint, values.Select(bson.FromBson).ToArray()));
    }

    private IMongoCollection<BsonDocument> Collection(JsValue arguments) =>
        context.Database.GetCollection<BsonDocument>(DriverOptions.CollectionName(engine, arguments));

    private JsValue Open(Func<Task<IAsyncCursor<BsonDocument>>> open) => loop.Start(open, cursor => new JsNumber(cursors.Add(cursor)));
}
