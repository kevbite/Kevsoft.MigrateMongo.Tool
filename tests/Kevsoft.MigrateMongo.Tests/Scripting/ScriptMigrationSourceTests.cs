using Kevsoft.MigrateMongo.Scripting;
using MongoDB.Bson;
using MongoDB.Driver;
using Shouldly;

namespace Kevsoft.MigrateMongo.Tests.Scripting;

public sealed class ScriptMigrationSourceTests : IDisposable
{
    private static readonly IMongoDatabase Database = new MongoClient("mongodb://localhost:27017").GetDatabase("scripts");
    private readonly ScriptFolder _folder = new();

    public void Dispose() => _folder.Dispose();

    [Fact]
    public async Task Migrations_are_read_from_named_exports_define_migration_and_common_js()
    {
        _folder
            .Write("migrations/20260101000000-add-users.js", """
                export async function up(db) {}
                export async function down(db) {}
                export const transaction = 'never';
                """)
            .Write("migrations/20260102000000_backfill_orders.js", """
                import { defineMigration } from '@kevsoft/migrate-mongo';
                export default defineMigration({ transaction: 'always', async up(db, context) {} });
                """)
            .Write("migrations/20260103000000-ported.js", """
                const { defineMigration } = require('@kevsoft/migrate-mongo');
                module.exports = { async up(db) {}, async down(db) {} };
                """)
            .Write("migrations/README.md", "not a script");

        var migrations = (await _folder.LoadAsync()).Migrations;

        migrations.Select(m => (m.Id, m.Name, m.Source, m.Origin, m.Transaction)).ShouldBe([
            ("20260101000000", "add-users", "js", "migrations/20260101000000-add-users.js", TransactionMode.Never),
            ("20260102000000", "backfill_orders", "js", "migrations/20260102000000_backfill_orders.js", TransactionMode.Always),
            ("20260103000000", "ported", "js", "migrations/20260103000000-ported.js", TransactionMode.Auto),
        ]);
    }

    [Fact]
    public async Task A_migrations_globals_dont_change_what_a_later_migration_exports()
    {
        _folder
            .Write("migrations/1-a.js", "globalThis.mode = 'never'; export async function up() {}")
            .Write("migrations/2-b.js", "export async function up() {} export const transaction = globalThis.mode ?? 'always';");

        var migrations = (await _folder.LoadAsync()).Migrations;

        migrations.Select(m => (m.Id, m.Transaction)).ShouldBe([("1", TransactionMode.Auto), ("2", TransactionMode.Always)]);
    }

    [Fact]
    public async Task A_collection_files_globals_dont_change_what_a_later_file_exports()
    {
        _folder
            .Write("collections/a.js", "import { collection } from '@kevsoft/migrate-mongo'; globalThis.name = 'leaked'; export default collection('customers', c => {});")
            .Write("collections/b.js", "import { collection } from '@kevsoft/migrate-mongo'; export default collection(globalThis.name ?? 'orders', c => {});");

        var collections = (await _folder.LoadAsync()).Collections;

        collections.Select(c => c.Name).ShouldBe(["customers", "orders"]);
    }

    [Fact]
    public async Task No_folders_means_no_migrations_or_collections()
    {
        var (migrations, collections) = await _folder.LoadAsync();

        migrations.ShouldBeEmpty();
        collections.ShouldBeEmpty();
    }

    [Fact]
    public async Task The_checksum_ignores_whitespace_and_comments_but_not_code()
    {
        static async Task<string> Checksum(string code)
        {
            using var folder = new ScriptFolder().Write("migrations/1-a.js", code);
            return (await folder.LoadAsync()).Migrations.Single().Checksum;
        }

        var original = await Checksum("export async function up(db) { await db.collection('a').deleteMany({}); }");

        original.ShouldStartWith("sha256:");
        (await Checksum("""
            // Clears out a
            export async function up(db) {
                /* everything */
                await db.collection('a').deleteMany({});
            }
            """)).ShouldBe(original);
        (await Checksum("export async function up(db) { await db.collection('b').deleteMany({}); }")).ShouldNotBe(original);
    }

    /// <summary>
    /// The owner's decision: a checksum covers the migration's own file, not the files it imports, so a change to a shared
    /// helper doesn't flag every migration that uses it (wiki/concepts/Safety.md, "What a checksum covers").
    /// </summary>
    [Fact]
    public async Task The_checksum_covers_the_migrations_own_file_and_not_what_it_imports()
    {
        using var folder = new ScriptFolder()
            .Write("lib/roles.js", "export const role = 'admin';")
            .Write("migrations/1-a.js", "import { role } from '../lib/roles.js';\nexport async function up(db) { await db.collection('a').insertOne({ role }); }");
        var original = (await folder.LoadAsync()).Migrations.Single().Checksum;

        folder.Write("lib/roles.js", "export const role = 'owner';");

        (await folder.LoadAsync()).Migrations.Single().Checksum.ShouldBe(original);
    }

    [Fact]
    public async Task The_checksum_sees_line_breaks_that_change_what_runs_but_not_semicolon_style()
    {
        static async Task<string> Checksum(string code)
        {
            using var folder = new ScriptFolder().Write("migrations/1-a.js", code);
            return (await folder.LoadAsync()).Migrations.Single().Checksum;
        }

        var deletes = await Checksum("export async function up(db) { return db.collection('a').deleteMany({}); }");

        (await Checksum("export async function up(db) { return\ndb.collection('a').deleteMany({}); }")).ShouldNotBe(deletes);
        (await Checksum("const a = 1;\nconst b = 2;\nexport async function up() {}")).ShouldBe(await Checksum("const a = 1\nconst b = 2\nexport async function up() {}"));
    }

    [Theory]
    [InlineData("migrations/1-a.js")]
    [InlineData("migrations/1-a.ts")]
    public async Task Checksums_dont_change_with_line_endings_even_inside_template_literals(string file)
    {
        async Task<string> Checksum(string code)
        {
            using var folder = new ScriptFolder().Write(file, code);
            return (await folder.LoadAsync()).Migrations.Single().Checksum;
        }

        // JavaScript reads a CR LF or a lone CR in a template literal as LF, so converting the file changes nothing that runs.
        const string lf = "export async function up(db) {\n  await db.collection('a').insertOne({ text: `one\ntwo\nthree` });\n}\n";

        var original = await Checksum(lf);

        (await Checksum(lf.Replace("\n", "\r\n", StringComparison.Ordinal))).ShouldBe(original);
        (await Checksum(lf.Replace("\n", "\r", StringComparison.Ordinal))).ShouldBe(original);
        // An escaped line break is a different string from a real one, and so is a different one.
        (await Checksum(lf.Replace("one\ntwo", "one\\r\\ntwo", StringComparison.Ordinal))).ShouldNotBe(original);
        (await Checksum(lf.Replace("one\ntwo", "one\n\ntwo", StringComparison.Ordinal))).ShouldNotBe(original);
    }

    [Fact]
    public async Task A_missing_root_is_an_error_rather_than_no_scripts()
    {
        var error = await Should.ThrowAsync<ScriptException>(
            () => new ScriptMigrationSource(Path.Combine(_folder.Root, "missing")).LoadAsync(TestContext.Current.CancellationToken).AsTask());

        error.Message.ShouldContain("The scripts folder");
        error.Message.ShouldContain("missing");
    }

    [Fact]
    public async Task Loading_scripts_can_be_cancelled()
    {
        _folder.Write("migrations/1-forever.js", "while (true) {} export async function up() {}");
        // A real 200ms: top-level code has nothing to call that could signal it has started. If it's slow to start, the
        // cancel comes before the loop does, which still passes; it can't fail when cancelling works.
        using var cancellation = new CancellationTokenSource(TimeSpan.FromMilliseconds(200));

        await Should.ThrowAsync<OperationCanceledException>(() => new ScriptMigrationSource(_folder.Root).LoadAsync(cancellation.Token).AsTask());
    }

    [Fact]
    public async Task Runaway_recursion_in_top_level_code_fails_loading_with_a_range_error()
    {
        _folder.Write("migrations/1-deep.js", """
            function deeper(n) { return deeper(n + 1) + 1; }
            deeper(0);
            export async function up() {}
            """);

        var error = await Should.ThrowAsync<ScriptException>(() => _folder.LoadAsync());

        error.Message.ShouldContain("migrations/1-deep.js");
        error.Message.ShouldContain("RangeError");
        error.Message.ShouldContain("Maximum call stack size exceeded");
    }

    [Theory]
    [InlineData("migrations/1-deep.js")]
    [InlineData("migrations/1-deep.ts")]
    public async Task Deeply_nested_code_fails_loading_with_the_file_named(string file)
    {
        _folder.Write(file, "const x = " + new string('(', 200_000) + "1" + new string(')', 200_000) + ";\nexport async function up() {}");

        var error = await Should.ThrowAsync<ScriptException>(() => _folder.LoadAsync());

        error.Message.ShouldStartWith(file + ":");
        error.Message.ShouldContain("nested too deeply");
    }

    [Fact]
    public async Task Helpers_can_be_imported_from_inside_the_root()
    {
        _folder
            .Write("lib/names.js", "export const transaction = 'never';")
            .Write("migrations/1-uses-helper.js", """
                import { transaction as mode } from '../lib/names.js';
                export const transaction = mode;
                export async function up() {}
                """);

        (await _folder.LoadAsync()).Migrations.Single().Transaction.ShouldBe(TransactionMode.Never);
    }

    [Fact]
    public async Task TypeScript_migrations_and_helpers_run_with_their_types_erased()
    {
        _folder
            .Write("lib/modes.ts", """
                export type Mode = 'auto' | 'always' | 'never';
                export const never: Mode = 'never';
                """)
            .Write("lib/types.d.ts", "this isn't code")
            .Write("migrations/20260101000000-typed.ts", """
                import type { Db } from 'mongodb';
                import { never, type Mode } from '../lib/modes.ts';
                interface Options { mode: Mode }
                const options: Options = { mode: never };
                export const transaction = options.mode as Mode;
                export async function up(db: Db): Promise<void> {}
                """)
            .Write("migrations/20260102000000-module.mts", "export async function up(db: unknown) {}")
            .Write("migrations/20260103000000-skipped.d.ts", "export declare function up(): void;");

        var migrations = (await _folder.LoadAsync()).Migrations;

        migrations.Select(m => (m.Id, m.Name, m.Origin, m.Transaction)).ShouldBe([
            ("20260101000000", "typed", "migrations/20260101000000-typed.ts", TransactionMode.Never),
            ("20260102000000", "module", "migrations/20260102000000-module.mts", TransactionMode.Auto),
        ]);
    }

    [Fact]
    public async Task TypeScript_collection_definitions_are_loaded()
    {
        _folder.Write("collections/users.ts", """
            import { collection } from '@kevsoft/migrate-mongo';
            const unique: { unique: boolean } = { unique: true };
            export default collection('users', c => c.indexes.add({ email: 1 }, unique));
            """);

        var descriptor = (await _folder.LoadAsync()).Collections.ShouldHaveSingleItem();

        (descriptor.Name, descriptor.Origin).ShouldBe(("users", "collections/users.ts"));
    }

    [Fact]
    public async Task Adding_types_to_a_migration_keeps_its_checksum()
    {
        static async Task<string> Checksum(string file, string code)
        {
            using var folder = new ScriptFolder().Write(file, code);
            return (await folder.LoadAsync()).Migrations.Single().Checksum;
        }

        var js = await Checksum("migrations/1-a.js", """
            const name = 'a';
            export async function up(db) { await db.collection(name).deleteMany({}); }
            """);

        (await Checksum("migrations/1-a.ts", """
            import type { Db } from 'mongodb';
            type Name = string;
            const name: Name = 'a' as const;
            export async function up(db: Db): Promise<void> { await db.collection(name)!.deleteMany({}); }
            """)).ShouldBe(js);
        (await Checksum("migrations/1-a.ts", """
            const name: string = 'b';
            export async function up(db: Db): Promise<void> { await db.collection(name).deleteMany({}); }
            """)).ShouldNotBe(js);
    }

    [Fact]
    public async Task Adding_a_type_import_or_a_type_after_a_function_keeps_a_migrations_checksum()
    {
        static async Task<string> Checksum(string file, string code)
        {
            using var folder = new ScriptFolder().Write(file, code);
            return (await folder.LoadAsync()).Migrations.Single().Checksum;
        }

        var js = await Checksum("migrations/1-a.js", """
            import { defineMigration } from '@kevsoft/migrate-mongo';
            function name() { return 'a'; }
            (name)();
            export default defineMigration({ async up(db) { await db.collection(name()).deleteMany({}); } });
            """);

        (await Checksum("migrations/1-a.ts", """
            import { defineMigration, type Db } from '@kevsoft/migrate-mongo';
            function name(): string { return 'a'; }
            interface Unused {}
            (name)();
            export default defineMigration({ async up(db: Db) { await db.collection(name()).deleteMany({}); } });
            """)).ShouldBe(js);
    }

    [Fact]
    public async Task A_migration_id_used_by_a_js_and_a_ts_file_is_an_error()
    {
        _folder
            .Write("migrations/20260101000000-a.js", "export async function up() {}")
            .Write("migrations/20260101000000-a.ts", "export async function up() {}");

        var error = await Should.ThrowAsync<ScriptException>(() => _folder.LoadAsync());

        error.Message.ShouldStartWith(
            "Migration id '20260101000000' is used by more than one file (migrations/20260101000000-a.js, migrations/20260101000000-a.ts).");
    }

    [Theory]
    [InlineData("migrations/1-enum.ts", "export async function up() {}\n\nenum Color { Red }",
        "migrations/1-enum.ts:3:1: TypeScript enums aren't supported")]
    [InlineData("migrations/1-syntax.ts", "export async function up(db: Db) {\n  let x: number = ;\n}", "migrations/1-syntax.ts:2:19: ")]
    [InlineData("migrations/1-imports-enum.ts", "import { x } from '../lib/bad.ts';\nexport async function up() {}",
        "lib/bad.ts:2:3: TypeScript enums aren't supported")]
    public async Task TypeScript_errors_point_at_the_ts_file(string file, string code, string message)
    {
        _folder
            .Write("lib/bad.ts", "export const x = 1;\n  enum E { A }")
            .Write(file, code);

        var error = await Should.ThrowAsync<ScriptException>(() => _folder.LoadAsync());

        error.Message.ShouldContain(message);
    }

    [Fact]
    public async Task Columns_in_syntax_errors_count_from_one()
    {
        _folder.Write("migrations/1-syntax.js", "export async function up() {\n  let = ;\n}");

        var error = await Should.ThrowAsync<ScriptException>(() => _folder.LoadAsync());

        error.Message.ShouldStartWith("migrations/1-syntax.js:2:3: ");
    }

    [Theory]
    [InlineData("migrations/add-users.js", "export async function up() {}", "migrations/add-users.js: a migration's file name must be its id")]
    [InlineData("migrations/1-no-up.js", "export async function down() {}", "migrations/1-no-up.js doesn't export an up function")]
    [InlineData("migrations/1-bad-down.js", "export async function up() {} export const down = 1;", "migrations/1-bad-down.js: down must be a function.")]
    [InlineData("migrations/1-bad-mode.js", "export async function up() {} export const transaction = 'sometimes';",
        "migrations/1-bad-mode.js: transaction must be 'auto', 'always' or 'never', not sometimes.")]
    [InlineData("migrations/1-syntax.js", "export async function up( {", "migrations/1-syntax.js:1:")]
    [InlineData("migrations/1-throws.js", "throw new TypeError('not today'); export async function up() {}", "TypeError: not today")]
    public async Task Invalid_migrations_are_reported_with_their_file(string file, string code, string message)
    {
        _folder.Write(file, code);

        var error = await Should.ThrowAsync<ScriptException>(() => _folder.LoadAsync());

        error.Message.ShouldContain(message);
    }

    [Fact]
    public async Task Scripts_cant_import_files_outside_the_root()
    {
        using var outside = new ScriptFolder().Write("secret.js", "export const transaction = 'never';");
        _folder.Write("migrations/1-escape.js", $$"""
            import { transaction } from '{{new Uri(Path.Combine(outside.Root, "secret.js")).AbsoluteUri}}';
            export async function up() {}
            """);

        await Should.ThrowAsync<ScriptException>(() => _folder.LoadAsync());
    }

    [Fact]
    public async Task Collection_definitions_render_like_the_csharp_builders()
    {
        _folder.Write("collections/orders.js", """
            import { collection } from '@kevsoft/migrate-mongo';

            export default collection('orders', c => {
              c.indexes.prune = 'hide';
              c.indexes.onRebuild = 'fail';
              c.indexes
                .add({ reference: 1 }, { name: 'reference_unique', unique: true })
                .add({ closedAt: 1 }, { expireAfter: '30d', onRebuild: 'allow' })
                .add({ companyId: 1, status: -1 }, { partialFilterExpression: { status: 'open' }, collation: { locale: 'en', strength: 2 } })
                .add({ title: 'text' }, { weights: { title: 5 }, default_language: 'french' })
                .ignore('adhoc_*');
              c.searchIndexes.prune = 'drop';
              c.searchIndexes
                .add('default', { mappings: { dynamic: true } })
                .addVector('embeddings', { fields: [{ type: 'vector', path: 'embedding', numDimensions: 3, similarity: 'cosine' }] })
                .ignore('legacy');
              c.options.changeStreamPreAndPostImages();
              c.options.onUnchangeable = 'skip';
              c.validator
                .jsonSchema({ required: ['reference'], properties: { reference: { bsonType: 'string' } } })
                .level('moderate')
                .action('errorAndLog');
            });
            """);

        var descriptor = (await _folder.LoadAsync()).Collections.ShouldHaveSingleItem();
        var declaration = descriptor.Declare(null!, Database);

        (descriptor.Name, descriptor.Source, descriptor.Origin, descriptor.IsView).ShouldBe(("orders", "js", "collections/orders.js", false));
        declaration.Prune.ShouldBe(IndexPrune.Hide);
        declaration.OnRebuild.ShouldBe(IndexRebuild.Fail);
        declaration.Ignored.ShouldBe(["adhoc_*"]);
        declaration.Indexes.Select(i => (i.Keys, i.Options, i.OnRebuild)).ShouldBe([
            (new BsonDocument("reference", 1), new BsonDocument { { "name", "reference_unique" }, { "unique", true } }, null),
            (new BsonDocument("closedAt", 1), new BsonDocument("expireAfterSeconds", 2592000L), IndexRebuild.Allow),
            (
                new BsonDocument { { "companyId", 1 }, { "status", -1 } },
                new BsonDocument
                {
                    { "collation", new BsonDocument { { "locale", "en" }, { "strength", 2 } } },
                    { "partialFilterExpression", new BsonDocument("status", "open") },
                },
                (IndexRebuild?)null),
            (new BsonDocument("title", "text"), new BsonDocument { { "weights", new BsonDocument("title", 5) }, { "default_language", "french" } }, null),
        ]);
        declaration.SearchPrune.ShouldBe(SearchIndexPrune.Drop);
        declaration.SearchIgnored.ShouldBe(["legacy"]);
        declaration.SearchIndexes.Select(i => (i.Name, i.Type, i.Definition)).ShouldBe([
            ("default", "search", BsonDocument.Parse("{ mappings: { dynamic: true } }")),
            ("embeddings", "vectorSearch", BsonDocument.Parse("{ fields: [{ type: 'vector', path: 'embedding', numDimensions: 3, similarity: 'cosine' }] }")),
        ]);
        declaration.Options.ShouldBe(BsonDocument.Parse("{ changeStreamPreAndPostImages: { enabled: true } }"));
        declaration.OnUnchangeable.ShouldBe(UnchangeableOption.Skip);
        var validator = declaration.Validator.ShouldNotBeNull();
        validator.Validator.ShouldBe(BsonDocument.Parse("{ $jsonSchema: { required: ['reference'], properties: { reference: { bsonType: 'string' } } } }"));
        (validator.Level, validator.Action).ShouldBe(("moderate", "errorAndLog"));
    }

    [Fact]
    public async Task Collection_options_take_durations_as_strings_or_seconds()
    {
        _folder
            .Write("collections/metrics.js", """
                import { collection } from '@kevsoft/migrate-mongo';
                export default collection('metrics', c => c.options
                  .timeSeries('at', { meta: 'sensor', bucketMaxSpan: '1h', bucketRounding: 3600 })
                  .expireAfter('1d12h'));
                """)
            .Write("collections/events.js", """
                import { collection } from '@kevsoft/migrate-mongo';
                export default collection('events', c => c.options.capped({ maxSize: 1048576, maxDocuments: 1000 }));
                """)
            .Write("collections/sessions.js", """
                import { collection } from '@kevsoft/migrate-mongo';
                export default collection('sessions', c => {
                  c.options.clustered({ expireAfter: '2w' }).collation({ locale: 'en' });
                  c.options.onConvertToCapped = 'fail';
                });
                """);

        var declarations = (await _folder.LoadAsync()).Collections.ToDictionary(c => c.Name, c => c.Declare(null!, Database));

        declarations["metrics"].Options.ShouldBe(BsonDocument.Parse(
            "{ timeseries: { timeField: 'at', metaField: 'sensor', bucketMaxSpanSeconds: 3600, bucketRoundingSeconds: 3600 }, expireAfterSeconds: NumberLong(129600) }"));
        declarations["events"].Options.ShouldBe(BsonDocument.Parse("{ capped: true, size: NumberLong(1048576), max: NumberLong(1000) }"));
        declarations["sessions"].Options.ShouldBe(BsonDocument.Parse(
            "{ clusteredIndex: { key: { _id: 1 }, unique: true }, expireAfterSeconds: NumberLong(1209600), collation: { locale: 'en' } }"));
        declarations["sessions"].OnConvertToCapped.ShouldBe(ConvertToCapped.Fail);
    }

    [Fact]
    public async Task A_file_can_export_several_definitions_including_views()
    {
        _folder.Write("collections/customers.js", """
            import { collection, view } from '@kevsoft/migrate-mongo';

            export const customers = collection('customers', c => c.indexes.add({ email: 1 }, { unique: true }));
            export default [
              view('activeCustomers', { on: 'customers' }, v => v
                .pipeline([{ $match: { active: true } }, { $project: { email: 1 } }])
                .collation({ locale: 'en', strength: 2 })),
            ];
            export const notADefinition = 42;
            """);

        var descriptors = (await _folder.LoadAsync()).Collections;

        descriptors.Select(d => (d.Name, d.ViewOn)).ShouldBe([("customers", null), ("activeCustomers", "customers")], ignoreOrder: true);
        var view = descriptors.Single(d => d.IsView).Declare(null!, Database).View.ShouldNotBeNull();
        view.ViewOn.ShouldBe("customers");
        view.Pipeline.ShouldBe([BsonDocument.Parse("{ $match: { active: true } }"), BsonDocument.Parse("{ $project: { email: 1 } }")]);
        view.Collation.ShouldBe(BsonDocument.Parse("{ locale: 'en', strength: 2 }"));
    }

    [Theory]
    [InlineData("export const x = 1;", "collections/bad.js doesn't export a collection or view definition")]
    [InlineData("import { collection } from '@kevsoft/migrate-mongo'; export default collection('a', c => { c.indexes.prune = 'sometimes'; });",
        "indexes.prune must be 'report' or 'hide' or 'drop', not 'sometimes'.")]
    [InlineData("import { collection } from '@kevsoft/migrate-mongo'; export default collection('a', c => c.indexes.add({ a: 1 }, { uniq: true }));",
        "Unknown index option(s): uniq.")]
    [InlineData("import { collection } from '@kevsoft/migrate-mongo'; export default collection('a', c => c.options.expireAfter('soon'));",
        "expireAfter")]
    [InlineData("import { view } from '@kevsoft/migrate-mongo'; export default view('v', {}, v => v);", "view('v') needs the collection or view it reads from")]
    public async Task Invalid_definitions_are_reported_with_their_file(string code, string message)
    {
        _folder.Write("collections/bad.js", code);

        var error = await Should.ThrowAsync<ScriptException>(() => _folder.LoadAsync());

        error.Message.ShouldContain(message);
        error.Message.ShouldContain("collections/bad.js");
    }

    [Fact]
    public async Task Time_series_bucketing_needs_both_spans()
    {
        _folder.Write("collections/metrics.js", """
            import { collection } from '@kevsoft/migrate-mongo';
            export default collection('metrics', c => c.options.timeSeries('at', { bucketMaxSpan: '1h' }));
            """);

        var descriptor = (await _folder.LoadAsync()).Collections.Single();

        Should.Throw<ScriptException>(() => descriptor.Declare(null!, Database)).Message
            .ShouldBe("collections/metrics.js: collection 'metrics': timeSeries takes a granularity, or both bucketMaxSpan and bucketRounding.");
    }
}
