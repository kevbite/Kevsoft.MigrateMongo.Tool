using Kevsoft.MigrateMongo.Scripting;
using Kevsoft.MigrateMongo.Tests.Abstractions;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using MongoDB.Bson;
using MongoDB.Bson.Serialization.Serializers;
using MongoDB.Driver;
using Shouldly;

namespace Kevsoft.MigrateMongo.Tests.Scripting;

public sealed class ScriptMigrationTests : IDisposable
{
    private readonly ScriptFolder _folder = new();

    public void Dispose() => _folder.Dispose();

    private static IMongoDatabase Shop(Func<string, object?> collectionMethod) =>
        DriverFake.Of<IMongoDatabase>(method => method.Name switch
        {
            "get_DatabaseNamespace" => new DatabaseNamespace("shop"),
            "GetCollection" => DriverFake.Of<IMongoCollection<BsonDocument>>(m => m.Name switch
            {
                "get_CollectionNamespace" => new CollectionNamespace("shop", "orders"),
                "get_DocumentSerializer" => BsonDocumentSerializer.Instance,
                "get_Settings" => new MongoCollectionSettings(),
                var name => collectionMethod(name),
            }),
            _ => throw new NotSupportedException(method.Name),
        });

    private MigrationContext Context(IMongoDatabase database, MigrationDirection direction = MigrationDirection.Up, ILogger? logger = null, IClientSessionHandle? session = null) =>
        new(database, session, logger ?? NullLogger.Instance, null!, new MigrationRunInfo("run-7", 3, direction, false, "staging"), new MigrationResults());

    private async Task<MigrationContext> Run(string code, IMongoDatabase? database = null, MigrationDirection direction = MigrationDirection.Up, ILogger? logger = null, IClientSessionHandle? session = null, string file = "migrations/20260101000000-test.js")
    {
        _folder.Write(file, code);
        var descriptor = (await _folder.LoadAsync()).Migrations.Single();
        var context = Context(database ?? Shop(name => throw new NotSupportedException(name)), direction, logger, session);
        var migration = descriptor.Create(null!);
        await (direction == MigrationDirection.Up
            ? migration.UpAsync(context, TestContext.Current.CancellationToken)
            : migration.DownAsync(context, TestContext.Current.CancellationToken));
        return context;
    }

    [Fact]
    public async Task Writes_are_converted_to_bson_tracked_and_return_driver_style_results()
    {
        var database = Shop(name => name == "UpdateManyAsync"
            ? Task.FromResult<UpdateResult>(new UpdateResult.Acknowledged(2, 2, null))
            : throw new NotSupportedException(name));

        var context = await Run("""
            import { ObjectId, Long, Decimal128 } from '@kevsoft/migrate-mongo';

            export async function up(db, context) {
              const result = await db.collection('orders', { label: 'archived' }).updateMany(
                {
                  status: 'complete', closedAt: { $lt: new Date(Date.UTC(2026, 0, 1)) }, owner: ObjectId('65f000000000000000000001'),
                  total: 1.5, count: 3, big: 9007199254740993n, long: Long('12'), price: Decimal128('9.99'), skip: undefined, code: /^A/i,
                },
                { $set: { archived: true, tags: ['a', null] } });
              context.results.set('matched', result.matchedCount);
              context.results.set('acknowledged', result.acknowledged);
            }
            """, database);

        var operation = context.Results.Operations.ShouldHaveSingleItem();
        (operation.Kind, operation.Collection, operation.Label).ShouldBe(("updateMany", "orders", "archived"));
        operation.Statement.ShouldBe(new BsonDocument
        {
            {
                "filter", new BsonDocument
                {
                    { "status", "complete" },
                    { "closedAt", new BsonDocument("$lt", new BsonDateTime(new DateTime(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc))) },
                    { "owner", new ObjectId("65f000000000000000000001") },
                    { "total", 1.5 },
                    { "count", 3 },
                    { "big", 9007199254740993L },
                    { "long", 12L },
                    { "price", new BsonDecimal128(Decimal128.Parse("9.99")) },
                    { "code", new BsonRegularExpression("^A", "i") },
                }
            },
            { "update", new BsonDocument("$set", new BsonDocument { { "archived", true }, { "tags", new BsonArray { "a", BsonNull.Value } } }) },
        });
        context.Results["matched"].ShouldBe(new BsonInt32(2));
        context.Results["acknowledged"].ShouldBe(BsonBoolean.True);
    }

    [Fact]
    public async Task The_context_exposes_results_the_run_and_the_migration()
    {
        var context = await Run("""
            export async function up(db, context) {
              context.results.set('run', { id: context.run.id, batch: context.run.batch, direction: context.run.direction,
                transactional: context.run.transactional, environment: context.run.environment });
              context.results.set('migration', context.migration);
              context.results.set('database', db.databaseName);
              context.results.increment('seen');
              context.results.increment('seen', 4);
              context.results.set('gone', 1);
              context.results.remove('gone');
              context.results.set('previous', context.results.get('seen'));
              context.results.note('heads up', 'warning');
            }
            """);

        context.Results["run"].ShouldBe(BsonDocument.Parse("{ id: 'run-7', batch: 3, direction: 'up', transactional: false, environment: 'staging' }"));
        context.Results["migration"].ShouldBe(BsonDocument.Parse("{ id: '20260101000000', name: 'test' }"));
        context.Results["database"].ShouldBe(new BsonString("shop"));
        context.Results["seen"].ShouldBe(new BsonInt64(5));
        context.Results["gone"].ShouldBeNull();
        context.Results["previous"].ShouldBe(new BsonInt32(5));
        context.Results.Notes.Select(n => (n.Level, n.Message)).ShouldBe([(NoteLevel.Warning, "heads up")]);
    }

    [Fact]
    public async Task A_note_is_info_or_a_warning()
    {
        var error = await Should.ThrowAsync<ScriptException>(() => Run("export async function up(db, context) { context.results.note('heads up', 'warn'); }"));

        error.Message.ShouldContain("TypeError: A note's level must be 'info' or 'warning', not 'warn'.");
    }

    [Fact]
    public async Task Console_and_the_logger_write_to_the_migration_log()
    {
        var logger = new ListLogger();

        await Run("""
            export async function up(db, context) {
              console.log('hello', { a: 1, at: new Date(0) }, 2);
              context.logger.warn('careful');
              console.error(new Error('bad'));
            }
            """, logger: logger);

        logger.Entries[0].ShouldBe((LogLevel.Information, """hello { "a" : 1, "at" : { "$date" : "1970-01-01T00:00:00Z" } } 2"""));
        logger.Entries[1].ShouldBe((LogLevel.Warning, "careful"));
        logger.Entries[2].Level.ShouldBe(LogLevel.Error);
        logger.Entries[2].Message.ShouldStartWith("Error: bad\n    at up (migrations/20260101000000-test.js:4:");
    }

    [Fact]
    public async Task Down_runs_the_down_function()
    {
        var context = await Run("""
            export async function up(db, context) { context.results.set('ran', 'up'); }
            export async function down(db, context) { context.results.set('ran', context.run.direction); }
            """, direction: MigrationDirection.Down);

        context.Results["ran"].ShouldBe(new BsonString("down"));
    }

    [Fact]
    public async Task A_migration_without_down_cant_be_rolled_back()
    {
        var error = await Should.ThrowAsync<ScriptException>(() => Run("export async function up() {}", direction: MigrationDirection.Down));

        error.Message.ShouldStartWith("migrations/20260101000000-test.js has no down function");
    }

    [Fact]
    public async Task Errors_thrown_by_the_script_name_the_file()
    {
        var error = await Should.ThrowAsync<ScriptException>(() => Run("""
            export async function up() {
              throw new RangeError('out of range');
            }
            """));

        error.Message.ShouldStartWith("migrations/20260101000000-test.js: RangeError: out of range");
        error.Message.ShouldContain("migrations/20260101000000-test.js:2");
    }

    [Fact]
    public async Task TypeScript_migrations_run_and_their_errors_point_at_the_ts_file()
    {
        _folder.Write("lib/greet.ts", "export const greet = (name: string): string => `hello ${name}`;");

        var context = await Run("""
            import { greet } from '../lib/greet.ts';
            import type { Db } from 'mongodb';
            export async function up(db: Db, context: any): Promise<void> {
              context.results.set('greeting', greet('ts') as string);
            }
            """, file: "migrations/20260101000000-test.ts");

        context.Results["greeting"].ShouldBe(new BsonString("hello ts"));

        var error = await Should.ThrowAsync<ScriptException>(() => Run("""
            interface Options {
              limit: number;
            }
            export async function up(): Promise<void> {
              const options: Options = { limit: 1 };
              throw new RangeError(`limit ${options.limit}`);
            }
            """, file: "migrations/20260101000000-test.ts"));

        error.Message.ShouldStartWith("migrations/20260101000000-test.ts: RangeError: limit 1");
        error.Message.ShouldContain("migrations/20260101000000-test.ts:6");
    }

    [Fact]
    public async Task Driver_errors_can_be_caught_or_reach_the_runner_unchanged()
    {
        var failure = new MongoException("not primary");
        failure.AddErrorLabel("TransientTransactionError");
        var database = Shop(name => name == "DeleteManyAsync"
            ? Task.FromException<DeleteResult>(failure)
            : throw new NotSupportedException(name));

        var caught = await Run("""
            export async function up(db, context) {
              try { await db.collection('orders').deleteMany({}); }
              catch (e) { context.results.set('caught', e.message); }
            }
            """, database);
        caught.Results["caught"].ShouldBe(new BsonString("not primary"));

        _folder.Dispose();
        using var other = new ScriptFolder().Write("migrations/1-x.js", "export async function up(db) { await db.collection('orders').deleteMany({}); }");
        var migration = (await other.LoadAsync()).Migrations.Single().Create(null!);
        var thrown = await Should.ThrowAsync<MongoException>(() => migration.UpAsync(Context(database), TestContext.Current.CancellationToken));
        thrown.ShouldBeSameAs(failure);
    }

    [Fact]
    public async Task Awaiting_something_that_never_finishes_fails_instead_of_hanging()
    {
        var error = await Should.ThrowAsync<ScriptException>(() => Run("export async function up() { await new Promise(() => {}); }"));

        error.Message.ShouldContain("The script is waiting for something that will never finish. Only database calls can be awaited.");
    }

    [Fact]
    public async Task Writes_that_arent_awaited_still_finish_before_the_migration_does()
    {
        var calls = 0;
        // A real delay: the write has to be still going when the script returns, and nothing marks that moment for a
        // signal to wait for. A slow machine can only make the write finish sooner relative to the script, so this can't
        // fail when the migration does wait; it can only miss it not waiting.
        var database = Shop(name => name == "InsertOneAsync"
            ? Task.Delay(50).ContinueWith(_ => Interlocked.Increment(ref calls), TaskScheduler.Default)
            : throw new NotSupportedException(name));

        var context = await Run("export async function up(db) { db.collection('orders').insertOne({ a: 1 }); }", database);

        calls.ShouldBe(1);
        context.Results.Operations.ShouldHaveSingleItem().Kind.ShouldBe("insertOne");
    }

    [Fact]
    public async Task A_cancelled_run_stops_the_script()
    {
        // The write cancels the run, so it's cancelled while the script runs, just before its endless loop.
        _folder.Write("migrations/1-forever.js", "export async function up(db) { db.collection('orders').insertOne({ a: 1 }); while (true) {} }");
        var migration = (await _folder.LoadAsync()).Migrations.Single().Create(null!);
        using var cancellation = new CancellationTokenSource();
        var database = Shop(name =>
        {
            cancellation.Cancel();
            return name == "InsertOneAsync" ? Task.CompletedTask : throw new NotSupportedException(name);
        });

        await Should.ThrowAsync<OperationCanceledException>(() => migration.UpAsync(Context(database), cancellation.Token));
    }

    [Fact]
    public async Task Runaway_recursion_in_up_fails_the_migration_with_a_range_error()
    {
        var error = await Should.ThrowAsync<ScriptException>(() => Run("""
            function deeper(n) { return deeper(n + 1) + 1; }
            export async function up() { deeper(0); }
            """));

        error.Message.ShouldContain("RangeError");
        error.Message.ShouldContain("Maximum call stack size exceeded");
        // Thousands of frames of deeper, shown once with a count: the message is stored with the migration's history.
        error.Message.Split('\n').Length.ShouldBeLessThan(12);
        error.Message.ShouldMatch(@"\(the frame above \d+ more times\)");
        error.Message.ShouldContain("at up (");
        error.ToString().Length.ShouldBeLessThan(5_000);
    }

    [Fact]
    public async Task An_error_shows_at_most_ten_frames_of_its_stack()
    {
        // a1 calls a2, and so on to a12, which throws: 15 frames with up and the module's.
        var chain = string.Join("\n", Enumerable.Range(1, 12).Select(i =>
            $"function a{i}() {{ const r = {(i < 12 ? $"a{i + 1}()" : "(() => { throw new Error('deep'); })()")}; return r; }}"));
        var error = await Should.ThrowAsync<ScriptException>(() => Run(chain + "\nexport async function up() { a1(); }"));

        var lines = error.Message.Split('\n');
        lines.Count(l => l.TrimStart().StartsWith("at ", StringComparison.Ordinal)).ShouldBe(10);
        lines[^1].Trim().ShouldBe("... 5 more frames");
    }

    [Fact]
    public async Task A_script_can_catch_runaway_recursion_and_carry_on()
    {
        var context = await Run("""
            function deeper(n) { return deeper(n + 1) + 1; }
            export async function up(db, context) {
              try { deeper(0); } catch (e) { context.results.set('caught', e instanceof RangeError); }
            }
            """);

        context.Results["caught"].ShouldBe(BsonBoolean.True);
    }

    [Fact]
    public async Task Deep_but_finite_recursion_still_runs()
    {
        // Node.js manages about 10,000 frames of a function like this; a migration that recurses a few thousand deep (over
        // a nested document, say) must keep working.
        var context = await Run("""
            function depth(n) { return n === 0 ? 0 : 1 + depth(n - 1); }
            export async function up(db, context) { context.results.set('depth', depth(5000)); }
            """);

        context.Results["depth"].ShouldBe(new BsonInt32(5000));
    }

    [Fact]
    public async Task Bson_helpers_round_trip_through_documents()
    {
        var context = await Run("""
            import { ObjectId, UUID, Timestamp } from '@kevsoft/migrate-mongo';

            export async function up(db, context) {
              const id = ObjectId.createFromTime(1700000000);
              context.results.set('values', {
                id: ObjectId('65f000000000000000000001'),
                hex: String(ObjectId('65f000000000000000000001')),
                valid: ObjectId.isValid('65f000000000000000000001'),
                invalid: ObjectId.isValid('nope'),
                seconds: id.getTimestamp().getTime() / 1000,
                same: ObjectId('65f000000000000000000001').equals(ObjectId('65f000000000000000000001')),
                uuid: UUID('0f8fad5b-d9cb-469f-a165-70867728950e'),
                uuidText: String(UUID('0f8fad5b-d9cb-469f-a165-70867728950e')),
                ts: Timestamp({ t: 5, i: 2 }),
              });
            }
            """);

        context.Results["values"].ShouldBe(new BsonDocument
        {
            { "id", new ObjectId("65f000000000000000000001") },
            { "hex", "65f000000000000000000001" },
            { "valid", true },
            { "invalid", false },
            { "seconds", 1700000000 },
            { "same", true },
            { "uuid", new BsonBinaryData(Guid.Parse("0f8fad5b-d9cb-469f-a165-70867728950e"), GuidRepresentation.Standard) },
            { "uuidText", "0f8fad5b-d9cb-469f-a165-70867728950e" },
            { "ts", new BsonTimestamp(5, 2) },
        });
    }

    [Fact]
    public async Task Long_values_stay_numbers_unless_a_number_cant_hold_them_exactly()
    {
        var context = await Run("""
            import { Long } from '@kevsoft/migrate-mongo';

            export async function up(db, context) {
              context.results.set('small', Long('12'));
              context.results.set('big', Long('9007199254740993'));
              context.results.set('types', [typeof context.results.get('small'), typeof context.results.get('big')]);
              context.results.set('bigBack', context.results.get('big'));
            }
            """);

        context.Results["types"].ShouldBe(new BsonArray { "number", "object" });
        context.Results["bigBack"].ShouldBe(new BsonInt64(9007199254740993));
    }

    [Fact]
    public async Task Long_and_timestamp_cover_their_whole_range()
    {
        var context = await Run("""
            import { Long, Timestamp } from '@kevsoft/migrate-mongo';

            export async function up(db, context) {
              context.results.set('values', [
                String(Long.fromNumber(9e18)),
                String(Long.fromNumber(-(2 ** 63))),
                String(Long(-12)),
                String(Long('-9223372036854775808')),
                String(Timestamp({ t: 4294967295, i: 2147483648 })),
              ]);
            }
            """);

        context.Results["values"].ShouldBe(new BsonArray
        {
            "9000000000000000000", "-9223372036854775808", "-12", "-9223372036854775808", "Timestamp(4294967295, 2147483648)",
        });
    }

    [Theory]
    [InlineData("Long.fromNumber(1e21)", "RangeError: Long.fromNumber(1e+21): outside the range of a 64-bit integer.")]
    [InlineData("Long(1.5)", "RangeError: Long(1.5): not a whole number; use Long.fromNumber to drop the fraction.")]
    [InlineData("Long('9223372036854775808')", "TypeError: Long('9223372036854775808'): not a 64-bit integer.")]
    [InlineData("Timestamp({ t: 4294967296, i: 0 })", "RangeError: Timestamp t must be a whole number from 0 to 4294967295, not 4294967296.")]
    [InlineData("Timestamp({ t: 1, i: -1 })", "RangeError: Timestamp i must be a whole number from 0 to 4294967295, not -1.")]
    public async Task Long_and_timestamp_refuse_values_they_cant_hold(string code, string message)
    {
        var error = await Should.ThrowAsync<ScriptException>(() => Run($$"""
            import { Long, Timestamp } from '@kevsoft/migrate-mongo';
            export async function up() { {{code}}; }
            """));

        error.Message.ShouldContain(message);
    }

    [Fact]
    public async Task Object_ids_from_a_time_have_only_the_timestamp()
    {
        var context = await Run("""
            import { ObjectId } from '@kevsoft/migrate-mongo';

            export async function up(db, context) {
              context.results.set('ids', [ObjectId.createFromTime(1700000000).toHexString(), ObjectId.createFromTime(1700000000).toHexString()]);
            }
            """);

        context.Results["ids"].ShouldBe(new BsonArray { "6553f1000000000000000000", "6553f1000000000000000000" });
    }

    [Fact]
    public async Task A_failed_write_that_wasnt_awaited_fails_the_migration()
    {
        var failure = new MongoException("not primary");
        var database = Shop(name => name == "InsertOneAsync" ? Task.FromException(failure) : throw new NotSupportedException(name));

        var thrown = await Should.ThrowAsync<MongoException>(() => Run("export async function up(db) { db.collection('orders').insertOne({ a: 1 }); }", database));

        thrown.ShouldBeSameAs(failure);
    }

    [Fact]
    public async Task Calls_that_werent_awaited_still_run_their_callbacks_and_can_handle_their_own_errors()
    {
        var database = Shop(name => name switch
        {
            "InsertOneAsync" => Task.FromException(new MongoException("duplicate")),
            "DeleteManyAsync" => Task.FromResult<DeleteResult>(new DeleteResult.Acknowledged(4)),
            _ => throw new NotSupportedException(name),
        });

        var context = await Run("""
            export async function up(db, context) {
              db.collection('orders').insertOne({ a: 1 }).catch(e => context.results.set('caught', e.message));
              db.collection('orders').deleteMany({}).then(r => context.results.set('deleted', r.deletedCount));
            }
            """, database);

        context.Results["caught"].ShouldBe(new BsonString("duplicate"));
        context.Results["deleted"].ShouldBe(new BsonInt32(4));
    }

    [Fact]
    public async Task A_promise_rejection_nothing_handles_fails_the_migration()
    {
        var error = await Should.ThrowAsync<ScriptException>(() => Run("export async function up() { Promise.reject(new Error('lost')); }"));

        error.Message.ShouldContain("migrations/20260101000000-test.js: a promise was rejected and nothing handled it");
        error.Message.ShouldContain("Error: lost");
    }

    [Fact]
    public async Task Writes_queued_before_a_synchronous_throw_finish_before_the_migration_fails()
    {
        var calls = 0;
        // A real delay, for the reason in Writes_that_arent_awaited_still_finish_before_the_migration_does.
        var database = Shop(name => name == "InsertOneAsync"
            ? Task.Delay(100).ContinueWith(_ => Interlocked.Increment(ref calls), TaskScheduler.Default)
            : throw new NotSupportedException(name));

        await Should.ThrowAsync<ScriptException>(() => Run("""
            export function up(db) {
              db.collection('orders').insertOne({ a: 1 });
              throw new Error('boom');
            }
            """, database));

        calls.ShouldBe(1);
    }

    [Fact]
    public async Task A_renamed_collection_keeps_its_tracking_options()
    {
        var admin = DriverFake.Of<IMongoDatabase>(m => m.Name == "RunCommandAsync"
            ? Task.FromResult(new BsonDocument("ok", 1))
            : throw new NotSupportedException(m.Name));
        var client = DriverFake.Of<IMongoClient>(m => m.Name == "GetDatabase" ? admin : throw new NotSupportedException(m.Name));
        var database = DriverFake.Of<IMongoDatabase>(method => method.Name switch
        {
            "get_DatabaseNamespace" => new DatabaseNamespace("shop"),
            "get_Client" => client,
            "GetCollection" => DriverFake.Of<IMongoCollection<BsonDocument>>(m => m.Name switch
            {
                "get_CollectionNamespace" => new CollectionNamespace("shop", "archive"),
                "get_DocumentSerializer" => BsonDocumentSerializer.Instance,
                "get_Settings" => new MongoCollectionSettings(),
                "DeleteManyAsync" => Task.FromResult<DeleteResult>(new DeleteResult.Acknowledged(1)),
                var name => throw new NotSupportedException(name),
            }),
            _ => throw new NotSupportedException(method.Name),
        });

        var context = await Run("""
            export async function up(db) {
              const archive = await db.collection('orders', { label: 'private', captureStatement: false }).rename('archive');
              await archive.deleteMany({ email: 'ann@example.com' });
            }
            """, database);

        var delete = context.Results.Operations.Single(o => o.Kind == "deleteMany");
        delete.Label.ShouldBe("private");
        delete.Statement.ShouldBeNull();
    }

    [Fact]
    public async Task CommonJS_migrations_can_export_with_bracketed_properties()
    {
        var context = await Run("""
            const { ObjectId } = require('@kevsoft/migrate-mongo');
            exports['up'] = async (db, context) => { context.results.set('ran', String(ObjectId('65f000000000000000000001'))); };
            exports['down'] = async () => {};
            """);

        context.Results["ran"].ShouldBe(new BsonString("65f000000000000000000001"));
    }

    [Theory]
    [InlineData("export async function up(db, context) { context.results.set('ran', 'discovered'); }", "export async function up(db, context) { context.results.set('ran', 'edited'); }")]
    [InlineData("module.exports = { async up(db, context) { context.results.set('ran', 'discovered'); } };", "module.exports = { async up(db, context) { context.results.set('ran', 'edited'); } };")]
    public async Task A_migration_edited_after_discovery_runs_the_code_that_was_checksummed(string discovered, string edited)
    {
        _folder.Write("migrations/20260101000000-test.js", discovered);
        var descriptor = (await _folder.LoadAsync()).Migrations.Single();
        _folder.Write("migrations/20260101000000-test.js", edited);
        var context = Context(Shop(name => throw new NotSupportedException(name)));

        await descriptor.Create(null!).UpAsync(context, TestContext.Current.CancellationToken);

        context.Results["ran"].ShouldBe(new BsonString("discovered"));
    }

    [Theory]
    [InlineData("await orders.updateMany(undefined, { $set: { a: 1 } });", "updateMany needs a filter; pass {} to match every document.")]
    [InlineData("await orders.updateOne(null, { $set: { a: 1 } });", "updateOne needs a filter; pass {} to match every document.")]
    [InlineData("await orders.deleteMany(null);", "deleteMany needs a filter; pass {} to match every document.")]
    [InlineData("await orders.deleteMany();", "deleteMany needs a filter; pass {} to match every document.")]
    [InlineData("await orders.deleteOne(undefined);", "deleteOne needs a filter; pass {} to match every document.")]
    [InlineData("await orders.replaceOne({ _id: 1 });", "replaceOne needs a replacement document.")]
    [InlineData("await orders.replaceOne(undefined, { a: 1 });", "replaceOne needs a filter; pass {} to match every document.")]
    [InlineData("await orders.insertOne();", "insertOne needs a document.")]
    [InlineData("await orders.bulkWrite([{ deleteMany: {} }]);", "bulkWrite deleteMany needs a filter; pass {} to match every document.")]
    [InlineData("await orders.bulkWrite([{ updateOne: { update: { $set: { a: 1 } } } }]);", "bulkWrite updateOne needs a filter; pass {} to match every document.")]
    public async Task A_write_missing_its_filter_or_document_fails_instead_of_matching_everything(string write, string message)
    {
        var context = await Run($$"""
            export async function up(db, context) {
              const orders = db.collection('orders');
              try { {{write}} } catch (e) { context.results.set('error', `${e.name}: ${e.message}`); }
            }
            """);

        context.Results["error"].ShouldBe(new BsonString("TypeError: " + message));
        context.Results.Operations.ShouldBeEmpty();
    }

    [Fact]
    public async Task Regular_expressions_keep_only_the_flags_MongoDB_supports()
    {
        var database = Shop(name => name == "DeleteManyAsync"
            ? Task.FromResult<DeleteResult>(new DeleteResult.Acknowledged(0))
            : throw new NotSupportedException(name));

        var context = await Run("export async function up(db) { await db.collection('orders').deleteMany({ code: /^a/gimsyu }); }", database);

        context.Results.Operations.ShouldHaveSingleItem().Statement.ShouldBe(
            new BsonDocument("filter", new BsonDocument("code", new BsonRegularExpression("^a", "ims"))));
    }

    [Fact]
    public async Task An_estimated_count_in_a_transaction_counts_the_documents_instead()
    {
        var session = DriverFake.Of<IClientSessionHandle>(m => m.Name == "get_IsInTransaction" ? true : throw new NotSupportedException(m.Name));
        var database = Shop(name => name == "CountDocumentsAsync" ? Task.FromResult(7L) : throw new NotSupportedException(name));

        var context = await Run(
            "export async function up(db, context) { context.results.set('count', await db.collection('orders').estimatedDocumentCount()); }",
            database,
            session: session);

        context.Results["count"].ShouldBe(new BsonInt32(7));
    }

    [Fact]
    public async Task Inserts_with_an_unacknowledged_write_concern_say_so()
    {
        var database = DriverFake.Of<IMongoDatabase>(method => method.Name switch
        {
            "get_DatabaseNamespace" => new DatabaseNamespace("shop"),
            "GetCollection" => DriverFake.Of<IMongoCollection<BsonDocument>>(m => m.Name switch
            {
                "get_CollectionNamespace" => new CollectionNamespace("shop", "orders"),
                "get_DocumentSerializer" => BsonDocumentSerializer.Instance,
                "get_Settings" => new MongoCollectionSettings { WriteConcern = WriteConcern.Unacknowledged },
                "InsertOneAsync" or "InsertManyAsync" => Task.CompletedTask,
                "UpdateOneAsync" => Task.FromResult<UpdateResult>(UpdateResult.Unacknowledged.Instance),
                "DeleteOneAsync" => Task.FromResult<DeleteResult>(DeleteResult.Unacknowledged.Instance),
                "BulkWriteAsync" => Task.FromResult<BulkWriteResult<BsonDocument>>(
                    new BulkWriteResult<BsonDocument>.Unacknowledged(2, Array.Empty<WriteModel<BsonDocument>>())),
                var name => throw new NotSupportedException(name),
            }),
            _ => throw new NotSupportedException(method.Name),
        });

        var context = await Run("""
            export async function up(db, context) {
              const orders = db.collection('orders');
              context.results.set('one', await orders.insertOne({ _id: 1 }));
              context.results.set('many', await orders.insertMany([{ _id: 2 }]));
              context.results.set('update', await orders.updateOne({ _id: 1 }, { $set: { n: 1 } }));
              context.results.set('delete', await orders.deleteOne({ _id: 2 }));
              context.results.set('bulk', await orders.bulkWrite([
                { insertOne: { document: { _id: 3 } } },
                { deleteOne: { filter: { _id: 1 } } },
              ]));
            }
            """, database);

        context.Results["one"].ShouldBe(new BsonDocument { { "acknowledged", false }, { "insertedId", 1 } });
        context.Results["many"].ShouldBe(new BsonDocument { { "acknowledged", false }, { "insertedCount", 1 }, { "insertedIds", new BsonDocument("0", 2) } });
        context.Results["update"].ShouldBe(new BsonDocument
        {
            { "acknowledged", false }, { "matchedCount", 0 }, { "modifiedCount", 0 }, { "upsertedCount", 0 }, { "upsertedId", BsonNull.Value },
        });
        context.Results["delete"].ShouldBe(new BsonDocument { { "acknowledged", false }, { "deletedCount", 0 } });
        context.Results["bulk"].ShouldBe(new BsonDocument
        {
            { "acknowledged", false }, { "insertedCount", 0 }, { "matchedCount", 0 }, { "modifiedCount", 0 }, { "deletedCount", 0 },
            { "upsertedCount", 0 }, { "insertedIds", new BsonDocument("0", 3) }, { "upsertedIds", new BsonDocument() },
        });
    }

    [Fact]
    public async Task An_aggregation_that_writes_with_merge_runs_as_a_recorded_command()
    {
        var database = DriverFake.Of<IMongoDatabase>(method => method.Name switch
        {
            "get_DatabaseNamespace" => new DatabaseNamespace("shop"),
            "GetCollection" => DriverFake.Of<IMongoCollection<BsonDocument>>(m => m.Name switch
            {
                "get_CollectionNamespace" => new CollectionNamespace("shop", "orders"),
                "get_DocumentSerializer" => BsonDocumentSerializer.Instance,
                "get_Settings" => new MongoCollectionSettings(),
                var name => throw new NotSupportedException(name),
            }),
            "RunCommandAsync" => Task.FromResult(new BsonDocument("ok", 1)),
            _ => throw new NotSupportedException(method.Name),
        });

        var context = await Run("""
            export async function up(db, context) {
              const rows = await db.collection('orders', { label: 'totals' })
                .aggregate([{ $group: { _id: '$customerId', total: { $sum: '$total' } } }, { $merge: { into: 'totals' } }], { allowDiskUse: true })
                .toArray();
              context.results.set('rows', rows.length);
            }
            """, database);

        context.Results["rows"].ShouldBe(new BsonInt32(0));
        var operation = context.Results.Operations.ShouldHaveSingleItem();
        (operation.Kind, operation.Collection, operation.Label).ShouldBe(("runCommand", "orders", "totals"));
        operation.Statement.ShouldBe(new BsonDocument("command", BsonDocument.Parse("""
            {
              aggregate: 'orders',
              pipeline: [{ $group: { _id: '$customerId', total: { $sum: '$total' } } }, { $merge: { into: 'totals' } }],
              cursor: {},
              allowDiskUse: true
            }
            """)));
    }

    private sealed class ListLogger : ILogger
    {
        public List<(LogLevel Level, string Message)> Entries { get; } = [];

        public IDisposable? BeginScope<TState>(TState state)
            where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter) =>
            Entries.Add((logLevel, formatter(state, exception)));
    }
}
