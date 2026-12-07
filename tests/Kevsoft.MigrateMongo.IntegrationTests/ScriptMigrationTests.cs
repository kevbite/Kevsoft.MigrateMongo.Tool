using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using MongoDB.Bson;
using MongoDB.Driver;
using Shouldly;

namespace Kevsoft.MigrateMongo.IntegrationTests;

/// <summary>JavaScript migrations and collection definitions, run by the installed tool with no .NET project.</summary>
public sealed class ScriptMigrationTests(IntegrationEnvironment environment)
{
    [Fact]
    public async Task Up_applies_script_migrations_and_collection_definitions()
    {
        await using var workspace = ScriptWorkspace();

        var up = await workspace.RunAsync("up");

        up.ExitCode.ShouldBe(0, up.ToString());
        up.Output.ShouldContain($"Runner: Kevsoft.MigrateMongo {environment.PackageVersion}");
        up.Output.ShouldContain("info: normalised 2 of 3");
        up.Output.ShouldContain("Applied 3 migration(s) in batch 1 and changed 2 collection(s).");

        var states = workspace.Find("_migrations");
        states.Select(s => (s["_id"].AsString, s["name"].AsString, s["origin"].AsString, s["source"].AsString, s["transactional"].AsBoolean)).ShouldBe([
            ("20260201000001", "create-users", "migrations/20260201000001-create-users.js", "js", false),
            ("20260201000002", "seed-roles", "migrations/20260201000002-seed-roles.js", "js", true),
            ("20260201000003", "normalise-emails", "migrations/20260201000003-normalise-emails.js", "js", true),
        ]);
        states.ShouldAllBe(s => Regex.IsMatch(s["checksum"].AsString, "^sha256:[0-9a-f]{64}$"));
        states[2]["results"]["normalised"].ShouldBe(new BsonInt32(2));

        workspace.Find("users").ShouldBe([
            BsonDocument.Parse("""{ "_id": "ann", "email": "ann@example.com", "roles": ["admin"], "previousEmail": "ANN@Example.com" }"""),
            BsonDocument.Parse("""{ "_id": "bob", "email": "bob@example.com", "roles": ["reader"], "previousEmail": "bob@example.com " }"""),
            BsonDocument.Parse("""{ "_id": "cat", "email": "cat@example.com", "roles": ["reader"] }"""),
        ]);
        workspace.Find("roles").Select(r => r["_id"].AsString).ShouldBe(["admin", "reader"]);
        var userIndex = workspace.Database.GetCollection<BsonDocument>("users").Indexes.List(TestContext.Current.CancellationToken).ToList(cancellationToken: TestContext.Current.CancellationToken).Single(i => i["name"] == "email_unique");
        userIndex["unique"].AsBoolean.ShouldBeTrue();

        var orders = workspace.Database.ListCollections(new ListCollectionsOptions { Filter = new BsonDocument("name", "orders") }, TestContext.Current.CancellationToken).Single(cancellationToken: TestContext.Current.CancellationToken);
        orders["options"]["validator"].ShouldBe(BsonDocument.Parse("""{ "$jsonSchema": { "bsonType": "object", "required": ["customerId", "reference"] } }"""));
        orders["options"]["validationLevel"].AsString.ShouldBe("moderate");
        var orderIndexes = workspace.Database.GetCollection<BsonDocument>("orders").Indexes.List(TestContext.Current.CancellationToken).ToList(cancellationToken: TestContext.Current.CancellationToken).ToDictionary(i => i["name"].AsString);
        orderIndexes.Keys.Order(StringComparer.Ordinal).ShouldBe(["_id_", "customerId_1_createdAt_-1", "expiresAt_1", "reference_unique"]);
        orderIndexes["expiresAt_1"]["expireAfterSeconds"].ToInt64().ShouldBe(30 * 24 * 60 * 60);
        orderIndexes["reference_unique"]["unique"].AsBoolean.ShouldBeTrue();

        var openOrders = workspace.Database.ListCollections(new ListCollectionsOptions { Filter = new BsonDocument("name", "open_orders") }, TestContext.Current.CancellationToken).Single(cancellationToken: TestContext.Current.CancellationToken);
        openOrders["type"].AsString.ShouldBe("view");
        openOrders["options"]["viewOn"].AsString.ShouldBe("orders");
        openOrders["options"]["pipeline"].ShouldBe(BsonArray.Create(new[]
        {
            BsonDocument.Parse("""{ "$match": { "status": "open" } }"""),
            BsonDocument.Parse("""{ "$project": { "reference": 1, "customerId": 1 } }"""),
        }));

        var status = await workspace.RunAsync("status");
        status.ExitCode.ShouldBe(0, status.ToString());
        status.Output.ShouldContain("Database is up to date.");
    }

    [Fact]
    public async Task Show_lists_what_a_script_did()
    {
        await using var workspace = ScriptWorkspace();
        (await workspace.RunAsync("up")).ExitCode.ShouldBe(0);

        var show = await workspace.RunAsync("show", "20260201000003");

        show.ExitCode.ShouldBe(0, show.ToString());
        show.Output.ShouldContain("Source    js migrations/20260201000003-normalise-emails.js");
        show.Output.ShouldContain("info     Checked 3 users.");
        show.Output.ShouldContain("1. bulkWrite users [normalise]  inserted 0 · matched 2 · modified 2 · deleted 0 · upserted 0");
        show.Output.ShouldContain("""{ kind: "updateOne", filter: { _id: "ann" }, update: { $set: { email: "ann@example.com", previousEmail: "ANN@Example.com" } } }""");
    }

    [Fact]
    public async Task Down_rolls_the_scripts_back()
    {
        await using var workspace = ScriptWorkspace();
        (await workspace.RunAsync("up")).ExitCode.ShouldBe(0);

        var down = await workspace.RunAsync("down", "--batch");

        down.ExitCode.ShouldBe(0, down.ToString());
        down.Output.ShouldContain("    restored  2");
        workspace.Find("_migrations").ShouldBeEmpty();
        workspace.Find("_migrations.history", sortBy: "at").Where(h => h["event"] != "reconciled").Select(h => (h["migrationId"].AsString, h["event"].AsString)).ShouldBe([
            ("20260201000001", "applied"),
            ("20260201000002", "applied"),
            ("20260201000003", "applied"),
            ("20260201000003", "rolledBack"),
            ("20260201000002", "rolledBack"),
            ("20260201000001", "rolledBack"),
        ]);
        workspace.CollectionNames().ShouldNotContain("users");
        workspace.Find("roles").ShouldBeEmpty();
    }

    [Fact]
    public async Task A_failing_script_rolls_its_transaction_back_and_reports_where()
    {
        await using var workspace = Workspace.Empty(environment);
        WriteScripts(workspace, "scripts", ("migrations/20260301000001-seed.js", """
            export async function up(db) {
              await db.collection('products').insertOne({ _id: 'widget' });
              await db.collection('products').insertOne({ _id: 'widget' });
            }
            """));
        WriteScriptConfig(workspace, "scripts");

        var up = await workspace.RunAsync("up");

        up.ExitCode.ShouldNotBe(0, up.ToString());
        (up.Output + up.Error).ShouldContain("E11000 duplicate key error");
        (up.Output + up.Error).ShouldContain("transaction aborted – changes not persisted");
        workspace.Find("products").ShouldBeEmpty();
        workspace.Find("_migrations").ShouldBeEmpty();
        var failed = workspace.Find("_migrations.history").ShouldHaveSingleItem();
        failed["event"].AsString.ShouldBe("failed");
        // Driver errors reach the engine as the driver's own exception, as they would from a C# migration.
        failed["error"].AsString.ShouldStartWith("MongoWriteException: ");
        failed["error"].AsString.ShouldContain("E11000 duplicate key error");
    }

    [Fact]
    public async Task A_script_error_points_at_the_file_and_line()
    {
        await using var workspace = Workspace.Empty(environment);
        WriteScripts(workspace, "scripts", ("migrations/20260301000001-broken.js", """
            export async function up(db) {
              const user = await db.collection('users').findOne({ _id: 'missing' });
              user.email.toLowerCase();
            }
            """));
        WriteScriptConfig(workspace, "scripts");

        var up = await workspace.RunAsync("up");

        up.ExitCode.ShouldNotBe(0, up.ToString());
        (up.Output + up.Error).ShouldContain("migrations/20260301000001-broken.js: TypeError:");
        (up.Output + up.Error).ShouldContain("migrations/20260301000001-broken.js:3");
    }

    [Fact]
    public async Task Init_js_create_and_up()
    {
        await using var workspace = Workspace.Empty(environment);

        var init = await workspace.RunAsync("init", "--js", "--project", "db");

        init.ExitCode.ShouldBe(0, init.ToString());
        var config = File.ReadAllText(workspace.ConfigPath);
        config.ShouldContain("scripts: db");
        config.ShouldNotContain("project:");
        Directory.Exists(workspace.PathOf("db", "migrations")).ShouldBeTrue();
        Directory.Exists(workspace.PathOf("db", "collections")).ShouldBeTrue();
        File.ReadAllText(workspace.PathOf("db", "jsconfig.json")).ShouldContain("\"types\": [\"@kevsoft/migrate-mongo/globals\"]");
        var packageJson = File.ReadAllText(workspace.PathOf("db", "package.json"));
        packageJson.ShouldContain("\"typecheck\": \"tsc -p jsconfig.json\"");
        packageJson.ShouldContain("\"@kevsoft/migrate-mongo\": \"^");
        // The config isn't next to package.json, where npm runs scripts, so there are no migrate:* scripts.
        packageJson.ShouldNotContain("migrate:up");
        File.WriteAllText(workspace.ConfigPath, config.Replace("databaseName: db", $"databaseName: {workspace.DatabaseName}"));
        var environmentVariables = new Dictionary<string, string?> { ["MONGODB_URL"] = environment.MongoUrl };

        var empty = await workspace.RunAsync(["status"], environmentVariables);
        empty.ExitCode.ShouldBe(0, empty.ToString());
        empty.Output.ShouldContain("No migrations or collection definitions were found in");

        var create = await workspace.RunAsync("create", "AddProducts");
        create.ExitCode.ShouldBe(0, create.ToString());
        var migrationFile = Directory.GetFiles(workspace.PathOf("db", "migrations")).ShouldHaveSingleItem();
        var match = Regex.Match(Path.GetFileName(migrationFile), @"^(\d{14})-add-products\.js$");
        match.Success.ShouldBeTrue(migrationFile);
        var source = File.ReadAllText(migrationFile);
        source.ShouldContain("import { defineMigration } from '@kevsoft/migrate-mongo';");
        File.WriteAllText(migrationFile, source.Replace(
            "throw new Error('Not implemented yet.');",
            "await db.collection('products').insertOne({ _id: 'widget' }); return;"));

        var up = await workspace.RunAsync(["up"], environmentVariables);

        up.ExitCode.ShouldBe(0, up.ToString());
        workspace.Find("products").ShouldBe([new BsonDocument("_id", "widget")]);
        workspace.Find("_migrations").ShouldHaveSingleItem()["_id"].AsString.ShouldBe(match.Groups[1].Value);
    }

    [Fact]
    public async Task Scaffolded_scripts_type_check_with_typescript()
    {
        Assert.SkipWhen(FindOnPath("npm") is null, "npm isn't installed.");
        await using var workspace = Workspace.Empty(environment);
        (await workspace.RunAsync("init", "--js")).ExitCode.ShouldBe(0);
        (await workspace.RunAsync("create", "AddProducts")).ExitCode.ShouldBe(0);
        WriteScripts(workspace, ".", ("collections/orders.js", """
            // @ts-check
            import { collection, view } from '@kevsoft/migrate-mongo';
            export const orders = collection('orders', c => {
              c.indexes.add({ reference: 1 }, { unique: true }).prune = 'drop';
              c.options.capped({ maxSize: 1024 * 1024 });
            });
            export const open = view('open_orders', { on: 'orders' }, v => v.pipeline([{ $match: { open: true } }]));
            """));
        UseLocalNpmPackage(workspace);

        var npm = FindOnPath("npm")!;
        var install = await ProcessHelper.RunAsync(npm, ["install", "--no-audit", "--no-fund"], workspace.Directory, null, TimeSpan.FromMinutes(5));
        install.ExitCode.ShouldBe(0, install.ToString());
        var check = await ProcessHelper.RunAsync(npm, ["run", "typecheck"], workspace.Directory, null, TimeSpan.FromMinutes(2));
        check.ExitCode.ShouldBe(0, check.ToString());

        WriteScripts(workspace, ".", ("migrations/20990101000000-mistakes.js", """
            // @ts-check
            import { defineMigration } from '@kevsoft/migrate-mongo';
            export default defineMigration({
              async up(db, context) {
                context.results.sett('x', 1);
                (await db.collection('users').countDocuments()).toUpperCase();
              },
            });
            """));
        var mistakes = await ProcessHelper.RunAsync(npm, ["run", "typecheck"], workspace.Directory, null, TimeSpan.FromMinutes(2));

        mistakes.ExitCode.ShouldNotBe(0);
        mistakes.Output.ShouldContain("Property 'sett' does not exist on type 'MigrationResults'");
        mistakes.Output.ShouldContain("Property 'toUpperCase' does not exist on type 'number'");

        // A TypeScript migration added to a JavaScript project is checked too.
        WriteScripts(workspace, ".", ("migrations/20990101000001-typed.ts", "export const count: number = 'one';"));
        var mixed = await ProcessHelper.RunAsync(npm, ["run", "typecheck"], workspace.Directory, null, TimeSpan.FromMinutes(2));
        mixed.Output.ShouldContain("migrations/20990101000001-typed.ts");
        mixed.Output.ShouldContain("Type 'string' is not assignable to type 'number'");
    }

    [Fact]
    public async Task Init_ts_create_type_check_and_up()
    {
        Assert.SkipWhen(FindOnPath("npm") is null, "npm isn't installed.");
        await using var workspace = Workspace.Empty(environment);
        var init = await workspace.RunAsync("init", "--ts");
        init.ExitCode.ShouldBe(0, init.ToString());
        File.ReadAllText(workspace.PathOf("tsconfig.json")).ShouldContain("\"erasableSyntaxOnly\": true");
        File.ReadAllText(workspace.PathOf("package.json")).ShouldContain("\"migrate:up\": \"migrate-mongo up\"");
        File.WriteAllText(workspace.ConfigPath, File.ReadAllText(workspace.ConfigPath).Replace("databaseName: ", $"databaseName: {workspace.DatabaseName} #"));

        var create = await workspace.RunAsync("create", "AddProducts");
        create.ExitCode.ShouldBe(0, create.ToString());
        var migrationFile = Directory.GetFiles(workspace.PathOf("migrations")).ShouldHaveSingleItem();
        migrationFile.ShouldEndWith("-add-products.ts");
        File.ReadAllText(migrationFile).ShouldStartWith("import { defineMigration } from '@kevsoft/migrate-mongo';");
        WriteScripts(workspace, ".",
            ("lib/products.ts", """
                export interface Product { _id: string; price: number }
                export const products: readonly Product[] = [{ _id: 'widget', price: 5 }];
                """),
            (Path.GetRelativePath(workspace.Directory, migrationFile), """
                import { defineMigration, type Db, type MigrationContext } from '@kevsoft/migrate-mongo';
                import { products, type Product } from '../lib/products.ts';

                export default defineMigration({
                  async up(db: Db, context: MigrationContext): Promise<void> {
                    const result = await db.collection('products').insertMany(products as Product[]);
                    context.results.set('inserted', result.insertedCount satisfies number);
                  },
                });
                """));
        UseLocalNpmPackage(workspace);
        var npm = FindOnPath("npm")!;
        var install = await ProcessHelper.RunAsync(npm, ["install", "--no-audit", "--no-fund"], workspace.Directory, null, TimeSpan.FromMinutes(5));
        install.ExitCode.ShouldBe(0, install.ToString());
        var check = await ProcessHelper.RunAsync(npm, ["run", "typecheck"], workspace.Directory, null, TimeSpan.FromMinutes(2));
        check.ExitCode.ShouldBe(0, check.ToString());

        var up = await workspace.RunAsync(["up"], new Dictionary<string, string?> { ["MONGODB_URL"] = environment.MongoUrl });

        up.ExitCode.ShouldBe(0, up.ToString());
        workspace.Find("products").ShouldHaveSingleItem()["_id"].AsString.ShouldBe("widget");

        // TypeScript that the tool can't run by removing types is a type check error too, in .mts files as well.
        WriteScripts(workspace, ".", ("migrations/20990101000000-status.mts", """
            enum Status { Active }
            export async function up() {}
            """));
        var enumCheck = await ProcessHelper.RunAsync(npm, ["run", "typecheck"], workspace.Directory, null, TimeSpan.FromMinutes(2));
        enumCheck.ExitCode.ShouldNotBe(0);
        enumCheck.Output.ShouldContain("This syntax is not allowed when 'erasableSyntaxOnly' is enabled.");
        var enumUp = await workspace.RunAsync(["up"], new Dictionary<string, string?> { ["MONGODB_URL"] = environment.MongoUrl });
        enumUp.ExitCode.ShouldNotBe(0);
        enumUp.Output.ShouldContain("migrations/20990101000000-status.mts:1:1:");

        // A JavaScript migration added to a TypeScript project is checked too.
        WriteScripts(workspace, ".", ("migrations/20990101000001-untyped.js", """
            import { defineMigration } from '@kevsoft/migrate-mongo';
            export default defineMigration({ async up(db, context) { context.results.sett('x', 1); } });
            """));
        var mixed = await ProcessHelper.RunAsync(npm, ["run", "typecheck"], workspace.Directory, null, TimeSpan.FromMinutes(2));
        mixed.Output.ShouldContain("migrations/20990101000001-untyped.js");
        mixed.Output.ShouldContain("Property 'sett' does not exist on type 'MigrationResults'");
    }

    /// <summary>Points package.json at the npm package in this repository, as this version isn't published.</summary>
    private void UseLocalNpmPackage(Workspace workspace)
    {
        var path = workspace.PathOf("package.json");
        var package = JsonNode.Parse(File.ReadAllText(path))!.AsObject();
        package["devDependencies"]!["@kevsoft/migrate-mongo"] = "file:" + Path.Combine(environment.RepositoryRoot, "npm", "migrate-mongo").Replace('\\', '/');
        File.WriteAllText(path, package.ToJsonString());
    }

    [Fact]
    public async Task Create_refuses_js_and_ts_together()
    {
        await using var workspace = ScriptWorkspace();

        var create = await workspace.RunAsync("create", "AddThing", "--js", "--ts");

        create.ExitCode.ShouldNotBe(0);
        (create.Output + create.Error).ShouldContain("Use either --js or --ts, not both.");
    }

    [Fact]
    public async Task Runner_is_refused_for_scripts()
    {
        await using var workspace = ScriptWorkspace();

        var status = await workspace.RunAsync("status", "--runner", "some-runner");

        status.ExitCode.ShouldNotBe(0);
        (status.Output + status.Error).ShouldContain("--runner is for C# projects");
    }

    [Fact]
    public async Task Bundle_says_scripts_dont_need_one()
    {
        await using var workspace = ScriptWorkspace();

        var bundle = await workspace.RunAsync("bundle");

        bundle.ExitCode.ShouldNotBe(0);
        (bundle.Output + bundle.Error).ShouldContain("JavaScript migrations run with the tool itself");
    }

    [Fact]
    public async Task A_script_can_tell_write_errors_apart_by_their_code()
    {
        await using var workspace = Workspace.Empty(environment);
        WriteScripts(workspace, "scripts", ("migrations/20260301000001-seed.js", """
            export const transaction = 'never';
            export async function up(db, context) {
              await db.collection('products').insertOne({ _id: 'widget' });
              try {
                await db.collection('products').insertOne({ _id: 'widget' });
              } catch (e) {
                context.results.set('code', e.code);
              }
            }
            """));
        WriteScriptConfig(workspace, "scripts");

        var up = await workspace.RunAsync("up");

        up.ExitCode.ShouldBe(0, up.ToString());
        workspace.Find("_migrations").ShouldHaveSingleItem()["results"]["code"].ToInt32().ShouldBe(11000);
    }

    [Fact]
    public async Task A_script_sees_bulk_write_ids_and_collection_names()
    {
        await using var workspace = Workspace.Empty(environment);
        WriteScripts(workspace, "scripts", ("migrations/20260301000001-seed.js", """
            export const transaction = 'never';
            export async function up(db, context) {
              const products = db.collection('products');
              const result = await products.bulkWrite([
                { insertOne: { document: { _id: 'widget' } } },
                { updateOne: { filter: { _id: 'gadget' }, update: { $set: { n: 1 } }, upsert: true } },
                { insertOne: { document: { _id: 'gizmo' } } },
              ]);
              context.results.set('insertedIds', result.insertedIds);
              context.results.set('upsertedIds', result.upsertedIds);
              context.results.set('dbName', products.dbName);
              context.results.set('names', await db.listCollections({ name: 'products' }, { nameOnly: true }).toArray());
              try { await db.listCollections({}, { authorizedCollections: true }).toArray(); }
              catch (e) { context.results.set('error', `${e.name}: ${e.message}`); }
            }
            """));
        WriteScriptConfig(workspace, "scripts");

        var up = await workspace.RunAsync("up");

        up.ExitCode.ShouldBe(0, up.ToString());
        var results = workspace.Find("_migrations").ShouldHaveSingleItem()["results"].AsBsonDocument;
        results["insertedIds"].ShouldBe(new BsonDocument { { "0", "widget" }, { "2", "gizmo" } });
        results["upsertedIds"].ShouldBe(new BsonDocument("1", "gadget"));
        results["dbName"].AsString.ShouldBe(workspace.DatabaseName);
        results["names"].ShouldBe(new BsonArray { new BsonDocument { { "name", "products" }, { "type", "collection" } } });
        results["error"].AsString.ShouldBe("TypeError: Unknown listCollections option(s): authorizedCollections. Use nameOnly or batchSize.");
    }

    /// <summary>
    /// The operations that only had unit tests against a fake: distinct, db.command, the index operations, renaming, and
    /// the arrayFilters and hint options, run by the tool against the server. A hint naming no index fails on the
    /// server, which shows the hint got there.
    /// </summary>
    [Fact]
    public async Task A_script_reads_indexes_runs_commands_renames_and_passes_hints_and_array_filters()
    {
        await using var workspace = Workspace.Empty(environment);
        WriteScripts(workspace, "scripts", ("migrations/20260301000001-tidy.js", """
            export const transaction = 'never';
            export async function up(db, context) {
              const r = context.results;
              const orders = db.collection('orders');
              await orders.insertMany([
                { _id: 1, status: 'open', region: 'eu', items: [{ sku: 'a', qty: 1 }, { sku: 'b', qty: 2 }] },
                { _id: 2, status: 'paid', region: 'eu', items: [{ sku: 'b', qty: 3 }] },
                { _id: 3, status: 'open', region: 'us', items: [] },
              ]);
              await orders.createIndex({ status: 1 }, { name: 'by_status' });
              await orders.createIndex({ region: 1 }, { name: 'by_region' });

              r.set('distinct', (await orders.distinct('status', { region: 'eu' })).sort());
              r.set('command', (await db.command({ count: 'orders', query: { status: 'open' } })).n);
              r.set('indexes', (await orders.listIndexes().toArray()).map(i => i.name).sort());
              r.set('exists', [await orders.indexExists('by_status'), await orders.indexExists(['by_status', 'by_region']), await orders.indexExists('missing')]);

              const zeroed = await orders.updateMany({}, { $set: { 'items.$[i].qty': 0 } }, { arrayFilters: [{ 'i.sku': 'b' }] });
              r.set('arrayFilters', zeroed.modifiedCount);

              r.set('hinted', await orders.countDocuments({ status: 'open' }, { hint: 'by_status' }));
              await orders.updateOne({ _id: 3 }, { $set: { hinted: true } }, { hint: { status: 1 } });
              try { await orders.deleteMany({ status: 'paid' }, { hint: 'no_such_index' }); r.set('badHint', 'accepted'); }
              catch (e) { r.set('badHint', e.message); }

              await orders.dropIndex('by_status');
              r.set('afterDropIndex', await orders.indexExists('by_status'));
              await orders.dropIndexes();
              r.set('afterDropIndexes', (await orders.listIndexes().toArray()).map(i => i.name));

              const archived = await db.renameCollection('orders', 'archived_orders');
              r.set('renamed', archived.collectionName);
              await db.collection('spare').insertOne({ _id: 'x' });
              await db.collection('spare').rename('archived_orders', { dropTarget: true });
            }
            """));
        WriteScriptConfig(workspace, "scripts");

        var up = await workspace.RunAsync("up");

        up.ExitCode.ShouldBe(0, up.ToString());
        var results = workspace.Find("_migrations").ShouldHaveSingleItem()["results"].AsBsonDocument;
        results["distinct"].ShouldBe(new BsonArray { "open", "paid" });
        results["command"].ToInt32().ShouldBe(2);
        results["indexes"].ShouldBe(new BsonArray { "_id_", "by_region", "by_status" });
        results["exists"].ShouldBe(new BsonArray { true, true, false });
        results["arrayFilters"].ToInt32().ShouldBe(2);
        results["hinted"].ToInt32().ShouldBe(2);
        results["badHint"].AsString.ShouldContain("hint");
        results["afterDropIndex"].AsBoolean.ShouldBeFalse();
        results["afterDropIndexes"].ShouldBe(new BsonArray { "_id_" });
        results["renamed"].AsString.ShouldBe("archived_orders");

        workspace.CollectionNames().ShouldNotContain("orders");
        workspace.CollectionNames().ShouldNotContain("spare");
        // rename with dropTarget replaced the archived orders with the spare collection.
        workspace.Find("archived_orders").ShouldBe([new BsonDocument("_id", "x")]);
    }

    /// <summary>An update with arrayFilters and a hint, in a transaction: only the array elements the filter matches change.</summary>
    [Fact]
    public async Task Array_filters_and_hints_change_only_what_they_match()
    {
        await using var workspace = Workspace.Empty(environment);
        WriteScripts(workspace, "scripts", ("migrations/20260301000001-zero.js", """
            export async function up(db) {
              const orders = db.collection('orders');
              await orders.updateMany({}, { $set: { 'items.$[i].qty': 0 } }, { arrayFilters: [{ 'i.sku': 'b' }], hint: { _id: 1 } });
            }
            """));
        WriteScriptConfig(workspace, "scripts");
        await workspace.Database.GetCollection<BsonDocument>("orders").InsertManyAsync([
            BsonDocument.Parse("{ _id: 1, items: [{ sku: 'a', qty: 1 }, { sku: 'b', qty: 2 }] }"),
            BsonDocument.Parse("{ _id: 2, items: [{ sku: 'b', qty: 3 }, { sku: 'b', qty: 4 }] }"),
        ], cancellationToken: TestContext.Current.CancellationToken);

        var up = await workspace.RunAsync("up");

        up.ExitCode.ShouldBe(0, up.ToString());
        workspace.Find("orders").ShouldBe([
            BsonDocument.Parse("{ _id: 1, items: [{ sku: 'a', qty: 1 }, { sku: 'b', qty: 0 }] }"),
            BsonDocument.Parse("{ _id: 2, items: [{ sku: 'b', qty: 0 }, { sku: 'b', qty: 0 }] }"),
        ]);
    }

    [Fact]
    public async Task An_empty_id_is_replaced_and_the_stored_id_is_returned()
    {
        await using var workspace = Workspace.Empty(environment);
        WriteScripts(workspace, "scripts", ("migrations/20260301000001-seed.js", """
            import { ObjectId, UUID } from '@kevsoft/migrate-mongo';
            export async function up(db, context) {
              const emptyObjectId = () => new ObjectId('000000000000000000000000');
              const emptyUuid = () => new UUID('00000000-0000-0000-0000-000000000000');
              const products = db.collection('products');
              const ids = [];
              for (const [n, empty] of [[1, emptyObjectId], [4, emptyUuid]]) {
                ids.push((await products.insertOne({ _id: empty(), n })).insertedId);
                ids.push((await products.insertMany([{ _id: empty(), n: n + 1 }])).insertedIds[0]);
                ids.push((await products.bulkWrite([{ insertOne: { document: { _id: empty(), n: n + 2 } } }])).insertedIds[0]);
              }
              context.results.set('ids', ids);
            }
            """));
        WriteScriptConfig(workspace, "scripts");

        var up = await workspace.RunAsync("up");

        up.ExitCode.ShouldBe(0, up.ToString());
        var returned = workspace.Find("_migrations").ShouldHaveSingleItem()["results"]["ids"].AsBsonArray;
        var stored = workspace.Find("products").OrderBy(p => p["n"].AsInt32).Select(p => p["_id"]).ToList();
        returned.ShouldBe(stored);
        stored.Count.ShouldBe(6);
        stored.Take(3).ShouldAllBe(id => id.AsObjectId != ObjectId.Empty);
        stored.Skip(3).ShouldAllBe(id => id.AsGuid != Guid.Empty);
    }

    [Fact]
    public async Task Init_js_creates_the_folder_for_a_config_kept_elsewhere()
    {
        await using var workspace = Workspace.Empty(environment);

        var init = await workspace.RunAsync("init", "--js", "--project", "db", "--file", "config/migrate-mongo.yaml");

        init.ExitCode.ShouldBe(0, init.ToString());
        File.ReadAllText(workspace.PathOf("config", "migrate-mongo.yaml")).ShouldContain("scripts: ../db");
    }

    [Fact]
    public async Task Create_picks_ids_unused_by_javascript_and_typescript_migrations()
    {
        await using var workspace = Workspace.Empty(environment);
        WriteScriptConfig(workspace, "scripts");
        var start = DateTime.UtcNow.AddSeconds(-5);
        var taken = Enumerable.Range(0, 120).Select(s => start.AddSeconds(s).ToString("yyyyMMddHHmmss", System.Globalization.CultureInfo.InvariantCulture)).ToList();

        // Ids are taken by .ts files as well as .js ones.
        WriteScripts(workspace, "scripts", [.. taken.Select((id, i) => ($"migrations/{id}-placeholder{(i % 2 == 0 ? ".js" : ".ts")}", "export async function up() {}"))]);
        var create = await workspace.RunAsync("create", "AddAudit", "--js");

        create.ExitCode.ShouldBe(0, create.ToString());
        var id = Path.GetFileName(Directory.GetFiles(workspace.PathOf("scripts", "migrations"), "*-add-audit.js").Single())[..14];
        taken.ShouldNotContain(id);
    }


    [Fact]
    public async Task Create_uses_a_script_migration_template()
    {
        await using var workspace = Workspace.Empty(environment);
        WriteScriptConfig(workspace, "scripts");
        File.AppendAllText(workspace.ConfigPath, "\nmigrationTemplate: templates/migration.cs.template\n");

        var csharp = await workspace.RunAsync("create", "AddAudit");
        csharp.ExitCode.ShouldNotBe(0);
        (csharp.Output + csharp.Error).ShouldContain("isn't a JavaScript or TypeScript template; name it like migration.js.template or migration.ts.template.");

        File.WriteAllText(workspace.ConfigPath, File.ReadAllText(workspace.ConfigPath).Replace("migration.cs.template", "migration.ts.template"));
        WriteScripts(workspace, ".", ("templates/migration.ts.template", """
            // {{className}} ({{id}})
            export const name = '{{name}}';
            export async function up(): Promise<void> {}
            """));

        var mismatch = await workspace.RunAsync("create", "AddAudit", "--js");
        mismatch.ExitCode.ShouldNotBe(0);
        (mismatch.Output + mismatch.Error).ShouldContain("--js doesn't match the TypeScript migrationTemplate");

        var create = await workspace.RunAsync("create", "AddAudit");

        create.ExitCode.ShouldBe(0, create.ToString());
        var file = Directory.GetFiles(workspace.PathOf("scripts", "migrations")).ShouldHaveSingleItem();
        var id = Path.GetFileName(file)[..14];
        Path.GetFileName(file).ShouldBe($"{id}-add-audit.ts");
        File.ReadAllText(file).ShouldBe($$"""
            // AddAudit ({{id}})
            export const name = 'add-audit';
            export async function up(): Promise<void> {}
            """);

        var minimal = await workspace.RunAsync("create", "AddMore", "--js", "--minimal");
        minimal.ExitCode.ShouldBe(0, minimal.ToString());
        Directory.GetFiles(workspace.PathOf("scripts", "migrations"), "*-add-more.js").ShouldHaveSingleItem();
    }


    private Workspace ScriptWorkspace()
    {
        var workspace = Workspace.Empty(environment);
        workspace.AddFixture("ScriptMigrations");
        WriteScriptConfig(workspace, "ScriptMigrations");
        return workspace;
    }

    private void WriteScriptConfig(Workspace workspace, string scripts) =>
        workspace.WriteConfigFile($"""
            scripts: {scripts}
            mongodb:
              url: {environment.MongoUrl}
              databaseName: {workspace.DatabaseName}
            lockWaitTimeout: 5
            """);

    private static void WriteScripts(Workspace workspace, string root, params (string Path, string Content)[] files)
    {
        foreach (var (path, content) in files)
        {
            var full = workspace.PathOf([root, .. path.Split('/')]);
            Directory.CreateDirectory(Path.GetDirectoryName(full)!);
            File.WriteAllText(full, content);
        }
    }

    private static string? FindOnPath(string command)
    {
        var names = OperatingSystem.IsWindows() ? new[] { command + ".cmd", command + ".exe" } : [command];
        return (Environment.GetEnvironmentVariable("PATH") ?? "")
            .Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries)
            .SelectMany(directory => names.Select(name => Path.Combine(directory, name)))
            .FirstOrDefault(File.Exists);
    }
}
