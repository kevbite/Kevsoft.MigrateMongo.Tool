using System.Text.RegularExpressions;
using Kevsoft.MigrateMongo.Scripting;
using Kevsoft.MigrateMongo.Tests.Abstractions;
using Microsoft.Extensions.Logging.Abstractions;
using MongoDB.Bson;
using MongoDB.Bson.Serialization;
using MongoDB.Bson.Serialization.Serializers;
using MongoDB.Driver;
using Shouldly;

namespace Kevsoft.MigrateMongo.Tests.Scripting;

/// <summary>
/// One test per database operation handler: the script calls the public API, and the test checks the driver call the
/// handler made from the named arguments the runtime passed, and the result the script got back.
/// </summary>
public sealed partial class DatabaseOperationsTests : IDisposable
{
    private static readonly RenderArgs<BsonDocument> Args = new(BsonDocumentSerializer.Instance, BsonSerializer.SerializerRegistry);

    private readonly ScriptFolder _folder = new();

    public void Dispose() => _folder.Dispose();

    [Fact]
    public async Task InsertOne_inserts_the_document_with_an_id()
    {
        var shop = new FakeShop((method, _) => method == "InsertOneAsync" ? Task.CompletedTask : null);

        var context = await Run("context.results.set('result', await db.collection('orders').insertOne({ total: 5 }));", shop);

        var document = (BsonDocument)shop.Single("InsertOneAsync")[0]!;
        document["total"].ShouldBe(new BsonInt32(5));
        context.Results["result"].ShouldBe(new BsonDocument { { "acknowledged", true }, { "insertedId", document["_id"].AsObjectId } });
        shop.Collections.ShouldBe(["orders"]);
    }

    [Fact]
    public async Task InsertMany_inserts_the_documents_with_the_ordered_option()
    {
        var shop = new FakeShop((method, _) => method == "InsertManyAsync" ? Task.CompletedTask : null);

        var context = await Run("context.results.set('result', await db.collection('orders').insertMany([{ _id: 1 }, { _id: 2 }], { ordered: false }));", shop);

        var call = shop.Single("InsertManyAsync");
        ((IEnumerable<BsonDocument>)call[0]!).Select(d => d["_id"].AsInt32).ShouldBe([1, 2]);
        ((InsertManyOptions)call[1]!).IsOrdered.ShouldBeFalse();
        context.Results["result"].ShouldBe(new BsonDocument
        {
            { "acknowledged", true }, { "insertedCount", 2 }, { "insertedIds", new BsonDocument { { "0", 1 }, { "1", 2 } } },
        });
    }

    [Fact]
    public async Task UpdateOne_passes_the_filter_update_and_options()
    {
        var shop = new FakeShop((method, _) => method == "UpdateOneAsync" ? Task.FromResult<UpdateResult>(new UpdateResult.Acknowledged(1, 1, null)) : null);

        var context = await Run("""
            context.results.set('result', await db.collection('orders').updateOne(
              { _id: 1 }, { $set: { 'items.$[i].done': true } }, { upsert: true, hint: 'by_id', arrayFilters: [{ 'i.sku': 'A' }] }));
            """, shop);

        var call = shop.Single("UpdateOneAsync");
        ((FilterDefinition<BsonDocument>)call[0]!).Render(Args).ShouldBe(new BsonDocument("_id", 1));
        ((UpdateDefinition<BsonDocument>)call[1]!).Render(Args).ShouldBe(new BsonDocument("$set", new BsonDocument("items.$[i].done", true)));
        var options = (UpdateOptions)call[2]!;
        (options.IsUpsert, options.Hint).ShouldBe((true, (BsonValue)"by_id"));
        options.ArrayFilters.ShouldHaveSingleItem().Render(BsonDocumentSerializer.Instance, BsonSerializer.SerializerRegistry)
            .ShouldBe(new BsonDocument("i.sku", "A"));
        context.Results["result"].ShouldBe(new BsonDocument
        {
            { "acknowledged", true }, { "matchedCount", 1 }, { "modifiedCount", 1 }, { "upsertedCount", 0 }, { "upsertedId", BsonNull.Value },
        });
    }

    [Fact]
    public async Task UpdateMany_takes_an_aggregation_pipeline_as_the_update()
    {
        var shop = new FakeShop((method, _) => method == "UpdateManyAsync"
            ? Task.FromResult<UpdateResult>(new UpdateResult.Acknowledged(4, 3, new BsonInt32(9)))
            : null);

        var context = await Run("context.results.set('result', await db.collection('orders').updateMany({}, [{ $set: { total: { $sum: '$items.price' } } }]));", shop);

        var call = shop.Single("UpdateManyAsync");
        ((FilterDefinition<BsonDocument>)call[0]!).Render(Args).ShouldBe([]);
        ((UpdateDefinition<BsonDocument>)call[1]!).Render(Args)
            .ShouldBe(new BsonArray { new BsonDocument("$set", new BsonDocument("total", new BsonDocument("$sum", "$items.price"))) });
        context.Results["result"].ShouldBe(new BsonDocument
        {
            { "acknowledged", true }, { "matchedCount", 4 }, { "modifiedCount", 3 }, { "upsertedCount", 1 }, { "upsertedId", 9 },
        });
    }

    [Fact]
    public async Task ReplaceOne_passes_the_filter_replacement_and_options()
    {
        var shop = new FakeShop((method, _) => method == "ReplaceOneAsync"
            ? Task.FromResult<ReplaceOneResult>(new ReplaceOneResult.Acknowledged(1, 1, null))
            : null);

        await Run("await db.collection('orders').replaceOne({ _id: 1 }, { _id: 1, total: 9 }, { upsert: true, collation: { locale: 'en' } });", shop);

        var call = shop.Single("ReplaceOneAsync");
        ((FilterDefinition<BsonDocument>)call[0]!).Render(Args).ShouldBe(new BsonDocument("_id", 1));
        call[1].ShouldBe(new BsonDocument { { "_id", 1 }, { "total", 9 } });
        var options = (ReplaceOptions)call[2]!;
        (options.IsUpsert, options.Collation?.Locale).ShouldBe((true, "en"));
    }

    [Fact]
    public async Task DeleteOne_passes_the_filter_and_options()
    {
        var shop = new FakeShop((method, _) => method == "DeleteOneAsync" ? Task.FromResult<DeleteResult>(new DeleteResult.Acknowledged(1)) : null);

        var context = await Run("context.results.set('result', await db.collection('orders').deleteOne({ _id: 1 }, { hint: { _id: 1 } }));", shop);

        var call = shop.Single("DeleteOneAsync");
        ((FilterDefinition<BsonDocument>)call[0]!).Render(Args).ShouldBe(new BsonDocument("_id", 1));
        ((DeleteOptions)call[1]!).Hint.ShouldBe(new BsonDocument("_id", 1));
        context.Results["result"].ShouldBe(new BsonDocument { { "acknowledged", true }, { "deletedCount", 1 } });
    }

    [Fact]
    public async Task DeleteMany_passes_the_filter()
    {
        var shop = new FakeShop((method, _) => method == "DeleteManyAsync" ? Task.FromResult<DeleteResult>(new DeleteResult.Acknowledged(6)) : null);

        var context = await Run("context.results.set('deleted', (await db.collection('orders').deleteMany({ status: 'void' })).deletedCount);", shop);

        ((FilterDefinition<BsonDocument>)shop.Single("DeleteManyAsync")[0]!).Render(Args).ShouldBe(new BsonDocument("status", "void"));
        context.Results["deleted"].ShouldBe(new BsonInt32(6));
    }

    [Fact]
    public async Task BulkWrite_makes_a_write_model_of_each_operation()
    {
        var shop = new FakeShop((method, _) => method == "BulkWriteAsync"
            ? Task.FromResult<BulkWriteResult<BsonDocument>>(
                new BulkWriteResult<BsonDocument>.Acknowledged(3, 1, 2, 1, 1, Array.Empty<WriteModel<BsonDocument>>(), []))
            : null);

        var context = await Run("""
            context.results.set('result', await db.collection('orders').bulkWrite([
              { insertOne: { document: { _id: 1 } } },
              { updateOne: { filter: { _id: 2 }, update: { $set: { a: 1 } }, upsert: true } },
              { deleteMany: { filter: { status: 'void' } } },
            ], { ordered: false }));
            """, shop);

        var call = shop.Single("BulkWriteAsync");
        var models = ((IEnumerable<WriteModel<BsonDocument>>)call[0]!).ToList();
        models.Select(m => m.GetType()).ShouldBe([typeof(InsertOneModel<BsonDocument>), typeof(UpdateOneModel<BsonDocument>), typeof(DeleteManyModel<BsonDocument>)]);
        ((UpdateOneModel<BsonDocument>)models[1]).IsUpsert.ShouldBeTrue();
        ((BulkWriteOptions)call[1]!).IsOrdered.ShouldBeFalse();
        context.Results["result"]!["insertedIds"].ShouldBe(new BsonDocument("0", 1));
        context.Results["result"]!["deletedCount"].ShouldBe(new BsonInt32(2));
    }

    [Fact]
    public async Task CreateIndex_runs_createIndexes_with_the_keys_and_options()
    {
        var shop = new FakeShop((method, _) => method == "db.RunCommandAsync" ? Task.FromResult(new BsonDocument("ok", 1)) : null);

        var context = await Run("context.results.set('name', await db.collection('orders').createIndex({ email: 1 }, { unique: true }));", shop);

        Command(shop.Single("db.RunCommandAsync")).ShouldBe(BsonDocument.Parse(
            "{ createIndexes: 'orders', indexes: [{ key: { email: 1 }, name: 'email_1', unique: true }] }"));
        context.Results["name"].ShouldBe(new BsonString("email_1"));
        context.Results.Operations.ShouldHaveSingleItem().Kind.ShouldBe("createIndex");
    }

    [Fact]
    public async Task DropIndex_drops_the_named_index()
    {
        var shop = new FakeShop((method, _) => method switch
        {
            "indexes.ListAsync" => Cursor(new BsonDocument { { "name", "email_1" }, { "key", new BsonDocument("email", 1) } }),
            "indexes.DropOneAsync" => Task.CompletedTask,
            _ => null,
        });

        var context = await Run("context.results.set('dropped', await db.collection('orders').dropIndex('email_1'));", shop);

        shop.Single("indexes.DropOneAsync")[0].ShouldBe("email_1");
        context.Results["dropped"].ShouldBe(BsonBoolean.True);
    }

    [Fact]
    public async Task DropIndexes_drops_every_index()
    {
        var shop = new FakeShop((method, _) => method switch
        {
            "indexes.ListAsync" => Cursor(new BsonDocument("name", "_id_"), new BsonDocument("name", "email_1")),
            "indexes.DropAllAsync" => Task.CompletedTask,
            _ => null,
        });

        var context = await Run("context.results.set('dropped', await db.collection('orders').dropIndexes());", shop);

        shop.Single("indexes.DropAllAsync");
        context.Results["dropped"].ShouldBe(BsonBoolean.True);
    }

    [Fact]
    public async Task Find_passes_the_filter_and_the_cursors_options()
    {
        var shop = new FakeShop((method, _) => method == "FindAsync" ? Cursor(new BsonDocument("_id", 1), new BsonDocument("_id", 2)) : null);

        var context = await Run("""
            const rows = await db.collection('orders').find({ status: 'open' }, { projection: { _id: 1 } }).sort({ total: -1 }).limit(2).toArray();
            context.results.set('ids', rows.map(r => r._id));
            """, shop);

        var call = shop.Single("FindAsync");
        ((FilterDefinition<BsonDocument>)call[0]!).Render(Args).ShouldBe(new BsonDocument("status", "open"));
        var options = (FindOptions<BsonDocument, BsonDocument>)call[1]!;
        options.Sort.Render(Args).ShouldBe(new BsonDocument("total", -1));
        options.Projection.Render(Args).Document.ShouldBe(new BsonDocument("_id", 1));
        options.Limit.ShouldBe(2);
        context.Results["ids"].ShouldBe(new BsonArray { 1, 2 });
    }

    [Fact]
    public async Task Aggregate_passes_the_pipeline_and_options()
    {
        var shop = new FakeShop((method, _) => method == "AggregateAsync" ? Cursor(new BsonDocument { { "_id", "A" }, { "total", 3 } }) : null);

        var context = await Run("""
            const rows = await db.collection('orders').aggregate([{ $group: { _id: '$sku', total: { $sum: 1 } } }], { allowDiskUse: true }).toArray();
            context.results.set('rows', rows);
            """, shop);

        var call = shop.Single("AggregateAsync");
        ((PipelineDefinition<BsonDocument, BsonDocument>)call[0]!).Render(Args).Documents
            .ShouldBe([BsonDocument.Parse("{ $group: { _id: '$sku', total: { $sum: 1 } } }")]);
        ((AggregateOptions)call[1]!).AllowDiskUse.ShouldBe(true);
        context.Results["rows"].ShouldBe(new BsonArray { new BsonDocument { { "_id", "A" }, { "total", 3 } } });
    }

    [Fact]
    public async Task ListIndexes_reads_the_collections_indexes()
    {
        var shop = new FakeShop((method, _) => method == "indexes.ListAsync"
            ? Cursor(new BsonDocument("name", "_id_"), new BsonDocument("name", "email_1"))
            : null);

        var context = await Run("context.results.set('names', (await db.collection('orders').listIndexes().toArray()).map(i => i.name));", shop);

        shop.Single("indexes.ListAsync");
        context.Results["names"].ShouldBe(new BsonArray { "_id_", "email_1" });
    }

    [Fact]
    public async Task ListCollections_passes_the_filter_and_batch_size()
    {
        var shop = new FakeShop((method, _) => method == "db.ListCollectionsAsync"
            ? Cursor(new BsonDocument { { "name", "orders" }, { "type", "collection" }, { "options", new BsonDocument() } })
            : null);

        var context = await Run("context.results.set('collections', await db.listCollections({ name: 'orders' }, { nameOnly: true, batchSize: 5 }).toArray());", shop);

        var options = (ListCollectionsOptions)shop.Single("db.ListCollectionsAsync")[0]!;
        options.Filter.Render(Args).ShouldBe(new BsonDocument("name", "orders"));
        options.BatchSize.ShouldBe(5);
        context.Results["collections"].ShouldBe(new BsonArray { new BsonDocument { { "name", "orders" }, { "type", "collection" } } });
    }

    [Fact]
    public async Task CountDocuments_passes_the_filter_and_options()
    {
        var shop = new FakeShop((method, _) => method == "CountDocumentsAsync" ? Task.FromResult(3L) : null);

        var context = await Run("context.results.set('count', await db.collection('orders').countDocuments({ status: 'open' }, { limit: 10, skip: 1 }));", shop);

        var call = shop.Single("CountDocumentsAsync");
        ((FilterDefinition<BsonDocument>)call[0]!).Render(Args).ShouldBe(new BsonDocument("status", "open"));
        var options = (CountOptions)call[1]!;
        (options.Limit, options.Skip).ShouldBe((10L, 1L));
        context.Results["count"].ShouldBe(new BsonInt32(3));
    }

    [Fact]
    public async Task EstimatedDocumentCount_asks_for_the_estimate()
    {
        var shop = new FakeShop((method, _) => method == "EstimatedDocumentCountAsync" ? Task.FromResult(42L) : null);

        var context = await Run("context.results.set('count', await db.collection('orders').estimatedDocumentCount());", shop);

        shop.Single("EstimatedDocumentCountAsync");
        context.Results["count"].ShouldBe(new BsonInt32(42));
    }

    [Fact]
    public async Task Distinct_passes_the_field_and_filter()
    {
        var shop = new FakeShop((method, _) => method == "DistinctAsync"
            ? Task.FromResult<IAsyncCursor<BsonValue>>(new ListCursor<BsonValue>("open", "void"))
            : null);

        var context = await Run("context.results.set('statuses', await db.collection('orders').distinct('status', { total: { $gt: 0 } }));", shop);

        var call = shop.Single("DistinctAsync");
        ((FieldDefinition<BsonDocument, BsonValue>)call[0]!).Render(Args).FieldName.ShouldBe("status");
        ((FilterDefinition<BsonDocument>)call[1]!).Render(Args).ShouldBe(BsonDocument.Parse("{ total: { $gt: 0 } }"));
        context.Results["statuses"].ShouldBe(new BsonArray { "open", "void" });
    }

    [Fact]
    public async Task Command_runs_against_the_migrations_database()
    {
        var shop = new FakeShop((method, _) => method == "db.RunCommandAsync" ? Task.FromResult(new BsonDocument("ok", 1)) : null);

        var context = await Run("context.results.set('reply', await db.command({ ping: 1 }, { label: 'health' }));", shop);

        Command(shop.Single("db.RunCommandAsync")).ShouldBe(new BsonDocument("ping", 1));
        context.Results["reply"].ShouldBe(new BsonDocument("ok", 1));
        context.Results.Operations.ShouldHaveSingleItem().Label.ShouldBe("health");
    }

    [Fact]
    public async Task AdminCommand_runs_against_admin()
    {
        var shop = new FakeShop((method, _) => method == "admin.RunCommandAsync" ? Task.FromResult(new BsonDocument("ok", 1)) : null);

        await Run("await db.renameCollection('orders', 'archive', { dropTarget: true });", shop);

        Command(shop.Single("admin.RunCommandAsync"))
            .ShouldBe(new BsonDocument { { "renameCollection", "shop.orders" }, { "to", "shop.archive" }, { "dropTarget", true } });
    }

    [Fact]
    public async Task An_unknown_operation_is_a_clear_error()
    {
        var error = await Should.ThrowAsync<ScriptException>(() => Run("await globalThis.__mm.run('nope', {});", new FakeShop((_, _) => null)));

        error.Message.ShouldContain("TypeError: Unknown database operation 'nope'.");
    }

    [Fact]
    public void Every_operation_the_runtime_calls_has_a_handler_and_every_handler_is_called()
    {
        var called = RuntimeOperation().Matches(ScriptModule.Runtime).Select(m => m.Groups["name"].Value).ToHashSet();
        using var engine = new ScriptEngine(_folder.Root, TestContext.Current.CancellationToken);
        var errors = new ScriptErrors(engine);
        var bson = new BsonMarshaller(engine, errors);
        using var cursors = new CursorTable();

        var bridge = new MongoBridge(engine, errors, bson, new EventLoop(engine, errors, v => v.ToString()), Context(new FakeShop((_, _) => null)), cursors);

        called.ShouldNotBeEmpty();
        bridge.Operations.Order(StringComparer.Ordinal).ShouldBe(called.Order(StringComparer.Ordinal));
    }

    /// <summary>
    /// Every operation has a test of its own (above), named after it: <c>insertOne</c> is tested by a method whose name
    /// starts <c>InsertOne_</c>. A new operation needs one too.
    /// </summary>
    [Fact]
    public void Every_operation_has_a_test_named_after_it()
    {
        var tested = typeof(DatabaseOperationsTests).GetMethods()
            .Where(m => m.IsDefined(typeof(FactAttribute), inherit: true))
            .Select(m => m.Name.Split('_')[0])
            .ToHashSet(StringComparer.Ordinal);

        var operations = RuntimeOperation().Matches(ScriptModule.Runtime).Select(m => m.Groups["name"].Value).Distinct().ToList();

        operations.Count.ShouldBeGreaterThan(15);
        operations.Where(o => !tested.Contains(char.ToUpperInvariant(o[0]) + o[1..]))
            .ShouldBeEmpty("Each database operation needs a test here named after it, e.g. InsertOne_inserts_the_document_with_an_id.");
    }

    // n.run('command', ...) and the collection's this.#run('insertOne', ...).
    [GeneratedRegex(@"(?:n\.run|this\.#run)\('(?<name>\w+)'")]
    private static partial Regex RuntimeOperation();

    private static BsonDocument Command(object?[] call) => ((BsonDocumentCommand<BsonDocument>)call[0]!).Document;

    private static Task<IAsyncCursor<BsonDocument>> Cursor(params BsonDocument[] documents) =>
        Task.FromResult<IAsyncCursor<BsonDocument>>(new ListCursor<BsonDocument>(documents));

    private static MigrationContext Context(FakeShop shop) =>
        new(shop.Database, null, NullLogger.Instance, null!, new MigrationRunInfo("run-1", 1, MigrationDirection.Up, false, null), new MigrationResults());

    private async Task<MigrationContext> Run(string body, FakeShop shop)
    {
        _folder.Write("migrations/20260101000000-test.js", $"export async function up(db, context) {{\n{body}\n}}");
        var migration = (await _folder.LoadAsync()).Migrations.Single().Create(null!);
        var context = Context(shop);
        await migration.UpAsync(context, TestContext.Current.CancellationToken);
        return context;
    }

    /// <summary>
    /// A database named <c>shop</c> whose driver calls are recorded and answered by a function, given the method's name:
    /// a collection's own (<c>InsertOneAsync</c>), or prefixed with <c>db.</c>, <c>admin.</c> or <c>indexes.</c>. A
    /// call the function answers with <see langword="null"/> isn't expected, and fails.
    /// </summary>
    private sealed class FakeShop
    {
        private readonly Func<string, object?[], object?> _answer;
        private readonly List<(string Method, object?[] Arguments)> _calls = [];

        public FakeShop(Func<string, object?[], object?> answer)
        {
            _answer = answer;
            var admin = DriverFake.Of<IMongoDatabase>((m, a) => m.Name == "get_DatabaseNamespace" ? new DatabaseNamespace("admin") : Record("admin." + m.Name, a));
            var client = DriverFake.Of<IMongoClient>((m, a) => m.Name == "GetDatabase" && (string)a[0]! == "admin" ? admin : Record("client." + m.Name, a));
            Database = DriverFake.Of<IMongoDatabase>((m, a) => m.Name switch
            {
                "get_DatabaseNamespace" => new DatabaseNamespace("shop"),
                "get_Client" => client,
                "GetCollection" => Collection((string)a[0]!),
                _ => Record("db." + m.Name, a),
            });
        }

        public IMongoDatabase Database { get; }

        /// <summary>The collections the operations asked the database for.</summary>
        public List<string> Collections { get; } = [];

        /// <summary>The arguments of the one call made to <paramref name="method"/>.</summary>
        public object?[] Single(string method) => _calls.Where(c => c.Method == method).ShouldHaveSingleItem().Arguments;

        private IMongoCollection<BsonDocument> Collection(string name)
        {
            Collections.Add(name);
            var indexes = DriverFake.Of<IMongoIndexManager<BsonDocument>>((m, a) => Record("indexes." + m.Name, a));
            return DriverFake.Of<IMongoCollection<BsonDocument>>((m, a) => m.Name switch
            {
                "get_CollectionNamespace" => new CollectionNamespace("shop", name),
                "get_DocumentSerializer" => BsonDocumentSerializer.Instance,
                "get_Settings" => new MongoCollectionSettings(),
                "get_Database" => Database,
                "get_Indexes" => indexes,
                _ => Record(m.Name, a),
            });
        }

        private object Record(string method, object?[] arguments)
        {
            _calls.Add((method, arguments));
            return _answer(method, arguments) ?? throw new NotSupportedException(method);
        }
    }

    private sealed class ListCursor<T>(params T[] items) : IAsyncCursor<T>
    {
        private bool _read;

        public IEnumerable<T> Current => items;

        public bool MoveNext(CancellationToken cancellationToken = default)
        {
            var first = !_read;
            _read = true;
            return first && items.Length > 0;
        }

        public Task<bool> MoveNextAsync(CancellationToken cancellationToken = default) => Task.FromResult(MoveNext(cancellationToken));

        public void Dispose()
        {
        }
    }
}
