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
        var userIndex = workspace.Database.GetCollection<BsonDocument>("users").Indexes.List().ToList().Single(i => i["name"] == "email_unique");
        userIndex["unique"].AsBoolean.ShouldBeTrue();

        var orders = workspace.Database.ListCollections(new ListCollectionsOptions { Filter = new BsonDocument("name", "orders") }).Single();
        orders["options"]["validator"].ShouldBe(BsonDocument.Parse("""{ "$jsonSchema": { "bsonType": "object", "required": ["customerId", "reference"] } }"""));
        orders["options"]["validationLevel"].AsString.ShouldBe("moderate");
        var orderIndexes = workspace.Database.GetCollection<BsonDocument>("orders").Indexes.List().ToList().ToDictionary(i => i["name"].AsString);
        orderIndexes.Keys.Order(StringComparer.Ordinal).ShouldBe(["_id_", "customerId_1_createdAt_-1", "expiresAt_1", "reference_unique"]);
        orderIndexes["expiresAt_1"]["expireAfterSeconds"].ToInt64().ShouldBe(30 * 24 * 60 * 60);
        orderIndexes["reference_unique"]["unique"].AsBoolean.ShouldBeTrue();

        var openOrders = workspace.Database.ListCollections(new ListCollectionsOptions { Filter = new BsonDocument("name", "open_orders") }).Single();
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
    public async Task Csharp_and_javascript_migrations_run_in_one_timeline()
    {
        await using var workspace = Workspace.FromFixture(environment, "BasicMigrations");
        WriteScripts(workspace, "scripts",
            ("migrations/20260101000004-tag-admins.js", """
                export async function up(db) {
                  await db.collection('users').updateMany({ roles: 'admin' }, { $set: { tagged: true } });
                }
                """),
            ("collections/audit.js", """
                import { collection } from '@kevsoft/migrate-mongo';
                export default collection('audit', c => c.indexes.add({ at: 1 }));
                """));
        File.AppendAllText(workspace.ConfigPath, $"{Environment.NewLine}scripts: scripts{Environment.NewLine}");

        var up = await workspace.RunAsync("up");

        up.ExitCode.ShouldBe(0, up.ToString());
        workspace.Find("_migrations").Select(s => (s["_id"].AsString, s["source"].AsString)).ShouldBe([
            ("20260101000001", "csharp"),
            ("20260101000002", "csharp"),
            ("20260101000003", "csharp"),
            ("20260101000004", "js"),
        ]);
        workspace.Find("users").ShouldHaveSingleItem()["tagged"].AsBoolean.ShouldBeTrue();
        workspace.Database.GetCollection<BsonDocument>("audit").Indexes.List().ToList().Select(i => i["name"].AsString).ShouldContain("at_1");

        var create = await workspace.RunAsync("create", "AddAuditTrail", "--js");
        create.ExitCode.ShouldBe(0, create.ToString());
        Directory.GetFiles(workspace.PathOf("scripts", "migrations"), "*-add-audit-trail.js").ShouldHaveSingleItem();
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
    public async Task A_mixed_project_bundle_carries_the_scripts_of_every_environment()
    {
        await using var workspace = Workspace.FromFixture(environment, "BasicMigrations");
        WriteScripts(workspace, "scripts",
            ("migrations/20260101000004-tag-admins.js", """
                export async function up(db) {
                  await db.collection('users').updateMany({ roles: 'admin' }, { $set: { tagged: true } });
                }
                """),
            ("node_modules/ignored/index.js", "export {};"));
        File.AppendAllText(workspace.ConfigPath, $"{Environment.NewLine}environments:{Environment.NewLine}  prod:{Environment.NewLine}    scripts: scripts{Environment.NewLine}");
        // Left over from an earlier bundle of a script that's since been deleted.
        WriteScripts(workspace, Path.Combine("out", "scripts"), ("migrations/20260101000005-deleted.js", "export async function up() { throw new Error('stale'); }"));

        var bundle = await workspace.RunAsync("bundle", "-o", "out");

        bundle.ExitCode.ShouldBe(0, bundle.ToString());
        File.Exists(workspace.PathOf("out", "scripts", "migrations", "20260101000004-tag-admins.js")).ShouldBeTrue();
        File.Exists(workspace.PathOf("out", "scripts", "migrations", "20260101000005-deleted.js")).ShouldBeFalse();
        Directory.Exists(workspace.PathOf("out", "scripts", "node_modules")).ShouldBeFalse();

        var executable = workspace.PathOf("out", OperatingSystem.IsWindows() ? "BasicMigrations.exe" : "BasicMigrations");
        var up = await ProcessHelper.RunAsync(executable, ["up", "--env", "prod"], workspace.PathOf("out"), new Dictionary<string, string?> { ["NO_COLOR"] = "1" }, TimeSpan.FromMinutes(2));

        up.ExitCode.ShouldBe(0, up.ToString());
        workspace.Find("_migrations").Select(s => (s["_id"].AsString, s["source"].AsString)).ShouldBe([
            ("20260101000001", "csharp"),
            ("20260101000002", "csharp"),
            ("20260101000003", "csharp"),
            ("20260101000004", "js"),
        ]);
        workspace.Find("users").ShouldHaveSingleItem()["tagged"].AsBoolean.ShouldBeTrue();
    }

    [Theory]
    [InlineData("../elsewhere", "out", "is outside the folder of migrate-mongo.yaml, so a bundle can't carry it")]
    [InlineData("ABSOLUTE", "out", "is an absolute path, which won't exist where the bundle is deployed")]
    [InlineData("scripts", "scripts", "overlaps scripts: scripts, so the scripts would be copied into themselves")]
    [InlineData(".", "out", "is the folder of migrate-mongo.yaml itself")]
    public async Task Bundle_refuses_scripts_it_cant_carry(string scripts, string output, string message)
    {
        await using var workspace = Workspace.FromFixture(environment, "BasicMigrations");
        Directory.CreateDirectory(workspace.PathOf("scripts"));
        if (scripts == "ABSOLUTE")
        {
            scripts = workspace.PathOf("scripts");
        }

        File.AppendAllText(workspace.ConfigPath, $"{Environment.NewLine}scripts: '{scripts}'{Environment.NewLine}");

        var bundle = await workspace.RunAsync("bundle", "-o", output);

        bundle.ExitCode.ShouldNotBe(0);
        (bundle.Output + bundle.Error).ShouldContain(message);
        File.Exists(workspace.PathOf(output, OperatingSystem.IsWindows() ? "BasicMigrations.exe" : "BasicMigrations")).ShouldBeFalse();
    }

    [Fact]
    public async Task Bundle_refuses_an_output_where_one_environments_copy_would_replace_anothers_scripts()
    {
        await using var workspace = Workspace.FromFixture(environment, "BasicMigrations");
        WriteScripts(workspace, "scripts", ("migrations/20260101000001-base.js", "export async function up() {}"));
        WriteScripts(workspace, Path.Combine("out", "scripts"), ("migrations/20260101000002-prod.js", "export async function up() {}"));
        File.AppendAllText(workspace.ConfigPath, $"{Environment.NewLine}scripts: scripts{Environment.NewLine}environments:{Environment.NewLine}  prod:{Environment.NewLine}    scripts: out/scripts{Environment.NewLine}");

        var bundle = await workspace.RunAsync("bundle", "-o", "out");

        bundle.ExitCode.ShouldNotBe(0);
        (bundle.Output + bundle.Error).ShouldContain("overlaps scripts (environment prod): out/scripts (the copy of scripts: scripts), so the scripts would be copied into themselves");
        File.Exists(workspace.PathOf("out", "scripts", "migrations", "20260101000002-prod.js")).ShouldBeTrue();
        File.Exists(workspace.PathOf("out", OperatingSystem.IsWindows() ? "BasicMigrations.exe" : "BasicMigrations")).ShouldBeFalse();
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
    public async Task Create_picks_ids_unused_by_both_csharp_and_javascript_migrations()
    {
        await using var workspace = Workspace.FromFixture(environment, "BasicMigrations");
        File.AppendAllText(workspace.ConfigPath, $"{Environment.NewLine}scripts: scripts{Environment.NewLine}");
        var start = DateTime.UtcNow.AddSeconds(-5);
        var taken = Enumerable.Range(0, 120).Select(s => start.AddSeconds(s).ToString("yyyyMMddHHmmss", System.Globalization.CultureInfo.InvariantCulture)).ToList();

        WriteScripts(workspace, "scripts", [.. taken.Select((id, i) => ($"migrations/{id}-placeholder{(i % 2 == 0 ? ".js" : ".ts")}", "export async function up() {}"))]);
        var csharp = await workspace.RunAsync("create", "AddOrders");
        csharp.ExitCode.ShouldBe(0, csharp.ToString());
        var csharpId = Regex.Match(Path.GetFileName(Directory.GetFiles(workspace.PathOf("BasicMigrations", "Migrations"), "*_AddOrders.cs").Single()), @"^M(\d{14})_").Groups[1].Value;
        taken.ShouldNotContain(csharpId);

        Directory.Delete(workspace.PathOf("scripts", "migrations"), recursive: true);
        foreach (var id in taken)
        {
            File.WriteAllText(workspace.PathOf("BasicMigrations", "Migrations", $"M{id}_Placeholder.cs"), "");
        }

        var script = await workspace.RunAsync("create", "AddAudit", "--js");
        script.ExitCode.ShouldBe(0, script.ToString());
        var scriptId = Path.GetFileName(Directory.GetFiles(workspace.PathOf("scripts", "migrations"), "*-add-audit.js").Single())[..14];
        taken.ShouldNotContain(scriptId);

        // Script ids are taken by .ts files as well as .js ones.
        foreach (var file in Directory.GetFiles(workspace.PathOf("BasicMigrations", "Migrations"), "M*_Placeholder.cs"))
        {
            File.Delete(file);
        }

        WriteScripts(workspace, "scripts", [.. taken.Select(id => ($"migrations/{id}-placeholder.ts", "export async function up() {}"))]);
        var typeScript = await workspace.RunAsync("create", "AddReports", "--ts");
        typeScript.ExitCode.ShouldBe(0, typeScript.ToString());
        var typeScriptId = Path.GetFileName(Directory.GetFiles(workspace.PathOf("scripts", "migrations"), "*-add-reports.ts").Single())[..14];
        taken.ShouldNotContain(typeScriptId);
    }

    [Fact]
    public async Task A_runner_too_old_for_scripts_is_refused_rather_than_skipping_them()
    {
        await using var workspace = ScriptWorkspace();
        const string handshake = """{"protocol":[1],"library":"0.2.0","driver":"3.12.0","runtime":"10.0.0"}""";
        string runner;
        if (OperatingSystem.IsWindows())
        {
            runner = workspace.PathOf("old-runner.cmd");
            File.WriteAllText(runner, $"@echo {handshake}\r\n");
        }
        else
        {
            runner = workspace.PathOf("old-runner");
            File.WriteAllText(runner, $"#!/bin/sh\necho '{handshake}'\n");
            File.SetUnixFileMode(runner, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        }

        var status = await workspace.RunAsync("status", "--runner", runner);

        status.ExitCode.ShouldBe(5, status.ToString());
        (status.Output + status.Error).ShouldContain("can't run JavaScript migrations");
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
