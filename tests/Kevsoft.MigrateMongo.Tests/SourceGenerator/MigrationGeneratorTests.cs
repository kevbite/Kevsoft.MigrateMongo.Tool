using System.Collections.Immutable;
using System.Reflection;
using System.Runtime.Loader;
using Kevsoft.MigrateMongo.SourceGenerator;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.Diagnostics;
using MongoDB.Bson;
using MongoDB.Driver;
using Shouldly;

namespace Kevsoft.MigrateMongo.Tests.SourceGenerator;

public sealed class MigrationGeneratorTests
{
    private const string Usings = """
        using System.Threading;
        using System.Threading.Tasks;
        using Kevsoft.MigrateMongo;

        """;

    private const string Body = """
            public Task UpAsync(MigrationContext context, CancellationToken cancellationToken) => Task.CompletedTask;
            public Task DownAsync(MigrationContext context, CancellationToken cancellationToken) => Task.CompletedTask;
        """;

    [Fact]
    public async Task Valid_migrations_produce_no_diagnostics_and_are_registered_in_id_order()
    {
        var (diagnostics, assembly) = Run($$"""
            {{Usings}}
            namespace App;
            public sealed class Greeter { }

            [Migration("20260101000002", "second", Transaction = TransactionMode.Never)]
            public sealed class Second : IMigration
            {
                public Second(Greeter greeter) { }
            {{Body}}
            }

            [Migration("20260101000001", "first")]
            internal sealed class First : IMigration
            {
            {{Body}}
            }
            """);

        diagnostics.ShouldBeEmpty();
        var migrations = (await MigrationRegistry.ForAssembly(assembly!)!.LoadAsync(TestContext.Current.CancellationToken)).Migrations;
        migrations.Select(m => (m.Id, m.Name, m.Origin, m.Transaction)).ShouldBe([
            ("20260101000001", "first", "App.First", TransactionMode.Auto),
            ("20260101000002", "second", "App.Second", TransactionMode.Never),
        ]);
        migrations.ShouldAllBe(m => m.Source == "csharp" && m.Checksum.StartsWith("sha256:") && m.Checksum.Length == 71);
    }

    [Fact]
    public async Task Generated_factory_resolves_constructor_dependencies_from_services()
    {
        var (_, assembly) = Run($$"""
            {{Usings}}
            namespace App;
            public sealed class Greeter { }

            [Migration("20260101000001", "needs-greeter")]
            public sealed class NeedsGreeter : IMigration
            {
                public NeedsGreeter(Greeter greeter) => Greeter = greeter;
                public Greeter Greeter { get; }
            {{Body}}
            }
            """);

        var descriptor = (await MigrationRegistry.ForAssembly(assembly!)!.LoadAsync(TestContext.Current.CancellationToken)).Migrations.Single();
        var greeterType = assembly!.GetType("App.Greeter")!;
        var greeter = Activator.CreateInstance(greeterType)!;

        var instance = descriptor.Create(new Services(new() { [greeterType] = greeter }));
        instance.GetType().GetProperty("Greeter")!.GetValue(instance).ShouldBeSameAs(greeter);

        Should.Throw<InvalidOperationException>(() => descriptor.Create(new Services([]))).Message.ShouldContain("App.Greeter");
    }

    [Fact]
    public async Task Records_are_migrations_too()
    {
        var (diagnostics, assembly) = Run($$"""
            {{Usings}}
            namespace App;
            public sealed class Greeter { }

            [Migration("20260101000001", "positional")]
            public sealed record Positional(Greeter Greeter) : IMigration
            {
            {{Body}}
            }

            [Migration("20260101000002", "record-class")]
            internal record class Plain : IMigration
            {
            {{Body}}
            }
            """);

        diagnostics.ShouldBeEmpty();
        var migrations = (await MigrationRegistry.ForAssembly(assembly!)!.LoadAsync(TestContext.Current.CancellationToken)).Migrations;
        migrations.Select(m => (m.Id, m.Name, m.Origin)).ShouldBe([
            ("20260101000001", "positional", "App.Positional"),
            ("20260101000002", "record-class", "App.Plain"),
        ]);

        // The primary constructor's parameters are resolved from services, not the record's copy constructor.
        var greeterType = assembly!.GetType("App.Greeter")!;
        var greeter = Activator.CreateInstance(greeterType)!;
        var instance = migrations[0].Create(new Services(new() { [greeterType] = greeter }));
        instance.GetType().GetProperty("Greeter")!.GetValue(instance).ShouldBeSameAs(greeter);
    }

    [Theory]
    [InlineData("[Migration(\"20260101000001\", \"a\")] public sealed class A { }", "MM0003")]
    [InlineData("[Migration(\"2026\", \"a\")] public sealed class A : IMigration { " + Body + " }", "MM0002")]
    [InlineData("[Migration(\"2026010100000x\", \"a\")] public sealed class A : IMigration { " + Body + " }", "MM0002")]
    [InlineData("[Migration(\"20260101000001\", \"a\")] public abstract class A : IMigration { " + Body + " }", "MM0004")]
    [InlineData("[Migration(\"20260101000001\", \"a\")] public sealed class A : IMigration { private A() { } " + Body + " }", "MM0004")]
    [InlineData("[Migration(\"20260101000001\", \" \")] public sealed class A : IMigration { " + Body + " }", "MM0005")]
    [InlineData("[Migration(\"2026\", \"a\")] public sealed record A : IMigration { " + Body + " }", "MM0002")]
    [InlineData("[Migration(\"20260101000001\", \"a\")] public sealed record A;", "MM0003")]
    public void Invalid_migrations_are_reported(string declaration, string expectedId)
    {
        var (diagnostics, _) = Run(Usings + "namespace App;\n" + declaration);

        diagnostics.Select(d => d.Id).ShouldBe([expectedId]);
        diagnostics.Single().Severity.ShouldBe(DiagnosticSeverity.Error);
    }

    [Theory]
    [InlineData("[Migration(\"20260101000001\", \"a\")] public sealed class A<T> : IMigration { " + Body + " }")]
    [InlineData("[Migration(\"20260101000001\", \"a\")] public sealed record A<T> : IMigration { " + Body + " }")]
    [InlineData("public class Outer<T> { [Migration(\"20260101000001\", \"a\")] public sealed class A : IMigration { " + Body + " } }")]
    public void Generic_migrations_report_a_diagnostic_without_invalid_generated_code(string declaration)
    {
        var cancellationToken = TestContext.Current.CancellationToken;
        var compilation = CreateCompilation(CSharpSyntaxTree.ParseText(Usings + "namespace App;\n" + declaration, cancellationToken: cancellationToken));

        CSharpGeneratorDriver.Create(new MigrationGenerator())
            .RunGeneratorsAndUpdateCompilation(compilation, out var output, out var diagnostics, cancellationToken);

        diagnostics.Select(d => d.Id).ShouldBe(["MM0013"]);
        diagnostics.Single().GetMessage().ShouldContain("cannot be a generic migration");
        output.GetDiagnostics(cancellationToken).Where(d => d.Severity == DiagnosticSeverity.Error).ShouldBeEmpty();
    }

    [Fact]
    public void MongoDB_operations_without_the_session_are_reported_for_transactional_migrations()
    {
        var diagnostics = Analyze($$"""
            {{Usings}}
            using MongoDB.Bson;
            using MongoDB.Driver;
            namespace App;
            [Migration("20260101000001", "writes")]
            public sealed class Writes : IMigration
            {
                private readonly IMongoCollection<BsonDocument> _collection = null!;
                private readonly IMongoDatabase _database = null!;

                public async Task UpAsync(MigrationContext context, CancellationToken cancellationToken)
                {
                    await _collection.InsertOneAsync(new BsonDocument("value", 1), cancellationToken: cancellationToken);
                    await _database.RunCommandAsync<BsonDocument>(new BsonDocument("ping", 1), cancellationToken: cancellationToken);
                    await _collection.InsertOneAsync(context.Session!, new BsonDocument("value", 2), cancellationToken: cancellationToken);
                }

                public Task DownAsync(MigrationContext context, CancellationToken cancellationToken) => Task.CompletedTask;
            }
            """);

        diagnostics.Select(d => d.Id).ShouldBe(["MM0012", "MM0012"]);
        diagnostics.Select(d => d.GetMessage()).ShouldBe([
            "Pass the migration session to 'InsertOneAsync' so the operation participates in the transaction",
            "Pass the migration session to 'RunCommandAsync' so the operation participates in the transaction",
        ]);
    }

    [Fact]
    public void MongoDB_extension_operations_without_the_session_are_reported()
    {
        var diagnostics = Analyze($$"""
            {{Usings}}
            using MongoDB.Bson;
            using MongoDB.Driver;
            namespace App;
            [Migration("20260101000001", "reads")]
            public sealed class Reads : IMigration
            {
                private readonly IMongoCollection<BsonDocument> _collection = null!;
                public Task UpAsync(MigrationContext context, CancellationToken cancellationToken)
                {
                    _ = _collection.Find(new BsonDocument("value", 1));
                    _ = _collection.Find(context.Session!, new BsonDocument("value", 1));
                    return Task.CompletedTask;
                }
                public Task DownAsync(MigrationContext context, CancellationToken cancellationToken) => Task.CompletedTask;
            }
            """);

        diagnostics.Select(d => d.Id).ShouldBe(["MM0012"]);
        diagnostics.Single().GetMessage().ShouldBe("Pass the migration session to 'Find' so the operation participates in the transaction");
    }

    [Fact]
    public void Only_operations_proven_to_run_without_the_migration_session_are_exempt()
    {
        var diagnostics = Analyze($$"""
            {{Usings}}
            using MongoDB.Bson;
            using MongoDB.Driver;
            namespace App;
            [Migration("20260101000001", "writes")]
            public sealed class Writes : IMigration
            {
                private readonly IMongoCollection<BsonDocument> _collection = null!;
                public async Task UpAsync(MigrationContext context, CancellationToken cancellationToken)
                {
                    if (context.Session is null)
                    {
                        await _collection.InsertOneAsync(new BsonDocument("guarded", 1));
                        _ = _collection.Find(new BsonDocument("guarded", 1));
                    }
                    else
                        await _collection.InsertOneAsync(context.Session, new BsonDocument("session", 1));
                    if (context.Session != null)
                        await _collection.InsertOneAsync(context.Session, new BsonDocument("session", 2));
                    else
                        await _collection.InsertOneAsync(new BsonDocument("guarded", 2));
                    if (context.Session is null && !cancellationToken.IsCancellationRequested)
                        await _collection.InsertOneAsync(new BsonDocument("guarded", 3));
                    if ((context.Session) is not null)
                        await _collection.InsertOneAsync(context.Session, new BsonDocument("session", 3));
                    else
                        await _collection.InsertOneAsync(new BsonDocument("guarded", 4));
                    if (context.Session is null || cancellationToken.IsCancellationRequested)
                        await _collection.InsertOneAsync(new BsonDocument("not-proven", 1));
                    if (context.Session is not null)
                        await _collection.InsertOneAsync(new BsonDocument("not-proven", 2));
                    await _collection.InsertOneAsync(new BsonDocument("unguarded", 1));
                }
                public Task DownAsync(MigrationContext context, CancellationToken cancellationToken) => Task.CompletedTask;
            }
            """);

        diagnostics.Select(d => d.Id).ShouldBe(["MM0012", "MM0012", "MM0012"]);
        diagnostics.Select(d => d.Location.SourceTree!.GetText().ToString(d.Location.SourceSpan)).ShouldBe([
            "_collection.InsertOneAsync(new BsonDocument(\"not-proven\", 1))",
            "_collection.InsertOneAsync(new BsonDocument(\"not-proven\", 2))",
            "_collection.InsertOneAsync(new BsonDocument(\"unguarded\", 1))",
        ]);
    }

    [Fact]
    public void A_different_or_reassigned_context_does_not_suppress_the_warning()
    {
        var diagnostics = Analyze($$"""
            {{Usings}}
            using MongoDB.Bson;
            using MongoDB.Driver;
            namespace App;
            [Migration("20260101000001", "writes")]
            public sealed class Writes : IMigration
            {
                private readonly IMongoCollection<BsonDocument> _collection = null!;
                private readonly MigrationContext _other = null!;
                public async Task UpAsync(MigrationContext context, CancellationToken cancellationToken)
                {
                    if (_other.Session is null)
                        await _collection.InsertOneAsync(new BsonDocument("other", 1));
                    if (context.Session is null)
                    {
                        context = _other;
                        await _collection.InsertOneAsync(new BsonDocument("reassigned", 1));
                    }
                }
                public async Task DownAsync(MigrationContext context, CancellationToken cancellationToken)
                {
                    context = _other;
                    if (context.Session is null)
                        await _collection.InsertOneAsync(new BsonDocument("reassigned-before-guard", 1));
                }
            }
            """);

        diagnostics.Select(d => d.Id).ShouldBe(["MM0012", "MM0012", "MM0012"]);
    }

    [Theory]
    [InlineData("TransactionMode.Never", 0)]
    [InlineData("TransactionMode.Always", 1)]
    public void Migration_transaction_mode_controls_session_diagnostics(string mode, int expectedCount)
    {
        var diagnostics = Analyze($$"""
            {{Usings}}
            using MongoDB.Bson;
            using MongoDB.Driver;
            namespace App;
            [Migration("20260101000001", "writes", Transaction = {{mode}})]
            public sealed class Writes : IMigration
            {
                private readonly IMongoCollection<BsonDocument> _collection = null!;
                public Task UpAsync(MigrationContext context, CancellationToken cancellationToken) =>
                    _collection.InsertOneAsync(new BsonDocument("value", 1), cancellationToken: cancellationToken);
                public Task DownAsync(MigrationContext context, CancellationToken cancellationToken) => Task.CompletedTask;
            }
            """);

        diagnostics.Length.ShouldBe(expectedCount);
        if (expectedCount > 0)
        {
            diagnostics.Single().Id.ShouldBe("MM0012");
        }
    }

    [Fact]
    public void Operations_outside_migrations_are_not_reported()
    {
        var diagnostics = Analyze("""
            using System.Threading;
            using System.Threading.Tasks;
            using MongoDB.Bson;
            using MongoDB.Driver;
            namespace App;
            public sealed class DatabaseWork
            {
                private readonly IMongoCollection<BsonDocument> _collection = null!;
                public Task RunAsync(CancellationToken cancellationToken) =>
                    _collection.InsertOneAsync(new BsonDocument("value", 1), cancellationToken: cancellationToken);
            }
            """);

        diagnostics.ShouldBeEmpty();
    }

    [Fact]
    public void Diagnostics_point_at_the_migrations_name()
    {
        var source = Usings + "namespace App;\n[Migration(\"20260101000001\", \"a\")]\npublic sealed class Broken { }\n";

        var (diagnostics, _) = Run(source);

        var location = diagnostics.Single().Location;
        source.Substring(location.SourceSpan.Start, location.SourceSpan.Length).ShouldBe("Broken");
        var span = location.GetLineSpan().Span;
        source.ReplaceLineEndings("\n").Split('\n')[span.Start.Line][span.Start.Character..span.End.Character].ShouldBe("Broken");
    }

    [Fact]
    public void Editing_a_migrations_file_without_changing_the_migration_reuses_the_generated_source()
    {
        var ct = TestContext.Current.CancellationToken;
        var parseOptions = new CSharpParseOptions(LanguageVersion.Latest);
        var source = Usings + "namespace App;\n[Migration(\"20260101000001\", \"a\")] public sealed class A : IMigration { " + Body + " }\n";
        var tree = CSharpSyntaxTree.ParseText(source, parseOptions, "M20260101000001_A.cs", cancellationToken: ct);
        var compilation = CreateCompilation(tree);
        GeneratorDriver driver = CSharpGeneratorDriver.Create(
            [new MigrationGenerator().AsSourceGenerator()],
            parseOptions: parseOptions,
            driverOptions: new GeneratorDriverOptions(IncrementalGeneratorOutputKind.None, trackIncrementalGeneratorSteps: true));
        driver = driver.RunGenerators(compilation, ct);

        // The edit gives the file a new syntax tree, but the migration and its position are unchanged.
        var edited = CSharpSyntaxTree.ParseText(source + "// A comment after the migration.\n", parseOptions, tree.FilePath, cancellationToken: ct);
        driver = driver.RunGenerators(compilation.ReplaceSyntaxTree(tree, edited), ct);

        var output = driver.GetRunResult().Results.Single().TrackedOutputSteps.SelectMany(s => s.Value).SelectMany(s => s.Outputs);
        output.ShouldNotBeEmpty();
        output.ShouldAllBe(o => o.Reason == IncrementalStepRunReason.Cached);
    }

    [Fact]
    public void Duplicate_ids_are_reported_on_every_duplicate()
    {
        var (diagnostics, _) = Run($$"""
            {{Usings}}
            namespace App;
            [Migration("20260101000001", "a")] public sealed class A : IMigration { {{Body}} }
            [Migration("20260101000001", "b")] public sealed class B : IMigration { {{Body}} }
            """);

        diagnostics.Select(d => d.Id).ShouldBe(["MM0001", "MM0001"]);
    }

    [Fact]
    public async Task Collection_definitions_are_registered_by_name_alongside_migrations()
    {
        var (diagnostics, assembly) = Run($$"""
            {{Usings}}
            using MongoDB.Bson;
            using MongoDB.Driver;
            namespace App;
            public sealed class Greeter { }

            [ManagedCollection("users")]
            public sealed class Users : ICollectionDefinition<BsonDocument>
            {
                public Users(Greeter greeter) { }
                public void Define(CollectionBuilder<BsonDocument> collection) =>
                    collection.Indexes.Add(k => k.Ascending("email"), new CreateIndexOptions<BsonDocument> { Unique = true });
            }

            [ManagedCollection("orders")]
            internal sealed class Orders : ICollectionDefinition<BsonDocument>
            {
                public void Define(CollectionBuilder<BsonDocument> collection) => collection.Indexes.Add(k => k.Ascending("status"));
            }
            """);

        diagnostics.ShouldBeEmpty();
        var (migrations, collections) = await MigrationRegistry.ForAssembly(assembly!)!.LoadAsync(TestContext.Current.CancellationToken);
        migrations.ShouldBeEmpty();
        collections.Select(c => (c.Name, c.Source, c.Origin)).ShouldBe([("orders", "csharp", "App.Orders"), ("users", "csharp", "App.Users")]);

        var greeterType = assembly!.GetType("App.Greeter")!;
        using var client = new MongoDB.Driver.MongoClient("mongodb://localhost:27017");
        var database = client.GetDatabase("generated");
        var users = collections.Single(c => c.Name == "users").Declare(new Services(new() { [greeterType] = Activator.CreateInstance(greeterType)! }), database);
        users.Indexes.ShouldHaveSingleItem().Options.ShouldBe(new MongoDB.Bson.BsonDocument("unique", true));
        Should.Throw<InvalidOperationException>(() => collections.Single(c => c.Name == "users").Declare(new Services([]), database))
            .Message.ShouldBe("Unable to resolve service 'App.Greeter' for collection definition 'App.Users'. Register it in the runner's service configuration.");
    }

    [Fact]
    public async Task Records_can_be_collection_definitions()
    {
        var (diagnostics, assembly) = Run($$"""
            {{Usings}}
            using MongoDB.Bson;
            namespace App;

            [ManagedCollection("users")]
            public sealed record Users : ICollectionDefinition<BsonDocument>
            {
                {{DefineBody}}
            }
            """);

        diagnostics.ShouldBeEmpty();
        (await MigrationRegistry.ForAssembly(assembly!)!.LoadAsync(TestContext.Current.CancellationToken)).Collections.Select(c => (c.Name, c.Origin)).ShouldBe([("users", "App.Users")]);
    }

    [Theory]
    [InlineData("[ManagedCollection(\"users\")] public sealed class A { }", "MM0006")]
    [InlineData("[ManagedCollection(\"\")] public sealed class A : ICollectionDefinition<BsonDocument> { " + DefineBody + " }", "MM0007")]
    [InlineData("[ManagedCollection(\"system.users\")] public sealed class A : ICollectionDefinition<BsonDocument> { " + DefineBody + " }", "MM0007")]
    [InlineData("[ManagedCollection(\"a$b\")] public sealed class A : ICollectionDefinition<BsonDocument> { " + DefineBody + " }", "MM0007")]
    [InlineData("[ManagedCollection(\"users\")] public abstract class A : ICollectionDefinition<BsonDocument> { " + DefineBody + " }", "MM0008")]
    public void Invalid_collection_definitions_are_reported(string declaration, string expectedId)
    {
        var (diagnostics, _) = Run(Usings + "using MongoDB.Bson;\nnamespace App;\n" + declaration);

        diagnostics.Select(d => d.Id).ShouldBe([expectedId]);
    }

    [Fact]
    public void A_collection_defined_twice_is_reported_on_both()
    {
        var (diagnostics, _) = Run($$"""
            {{Usings}}
            using MongoDB.Bson;
            namespace App;
            [ManagedCollection("users")] public sealed class A : ICollectionDefinition<BsonDocument> { {{DefineBody}} }
            [ManagedCollection("users")] public sealed class B : ICollectionDefinition<BsonDocument> { {{DefineBody}} }
            """);

        diagnostics.Select(d => d.Id).ShouldBe(["MM0009", "MM0009"]);
    }

    private const string DefineBody = "public void Define(CollectionBuilder<BsonDocument> collection) { }";

    private const string ViewBody = "public void Define(ViewBuilder<BsonDocument> view) { }";

    [Fact]
    public async Task View_definitions_are_registered_with_the_collection_they_read_from()
    {
        var (diagnostics, assembly) = Run($$"""
            {{Usings}}
            using MongoDB.Bson;
            namespace App;
            [ManagedCollection("orders")] public sealed class Orders : ICollectionDefinition<BsonDocument> { {{DefineBody}} }

            [ManagedView("open_orders", on: "orders")]
            public sealed class OpenOrders : IViewDefinition<BsonDocument>
            {
                public void Define(ViewBuilder<BsonDocument> view) => view.Pipeline("[{ \"$match\": { \"status\": \"open\" } }]");
            }
            """);

        diagnostics.ShouldBeEmpty();
        var collections = (await MigrationRegistry.ForAssembly(assembly!)!.LoadAsync(TestContext.Current.CancellationToken)).Collections;
        collections.Select(c => (c.Name, c.Origin, c.ViewOn)).ShouldBe([("open_orders", "App.OpenOrders", "orders"), ("orders", "App.Orders", (string?)null)]);

        using var client = new MongoDB.Driver.MongoClient("mongodb://localhost:27017");
        var database = client.GetDatabase("generated");
        var view = collections[0].Declare(new Services([]), database).View.ShouldNotBeNull();
        (view.ViewOn, view.Pipeline.ShouldHaveSingleItem()).ShouldBe(("orders", MongoDB.Bson.BsonDocument.Parse("""{ "$match": { "status": "open" } }""")));
    }

    [Theory]
    [InlineData("[ManagedView(\"v\", \"orders\")] public sealed class A : ICollectionDefinition<BsonDocument> { " + DefineBody + " }", "MM0010")]
    [InlineData("[ManagedView(\"v\", \"\")] public sealed class A : IViewDefinition<BsonDocument> { " + ViewBody + " }", "MM0007")]
    [InlineData("[ManagedView(\"orders\", \"x\")] public sealed class A : IViewDefinition<BsonDocument> { " + ViewBody + " }\n" +
                "[ManagedCollection(\"orders\")] public sealed class B : ICollectionDefinition<BsonDocument> { " + DefineBody + " }", "MM0009,MM0009")]
    [InlineData("[ManagedView(\"a\", \"b\")] public sealed class A : IViewDefinition<BsonDocument> { " + ViewBody + " }\n" +
                "[ManagedView(\"b\", \"a\")] public sealed class B : IViewDefinition<BsonDocument> { " + ViewBody + " }", "MM0011,MM0011")]
    public void Invalid_view_definitions_are_reported(string declaration, string expectedIds)
    {
        var (diagnostics, _) = Run(Usings + "using MongoDB.Bson;\nnamespace App;\n" + declaration);

        diagnostics.Select(d => d.Id).ShouldBe(expectedIds.Split(','));
    }

    [Fact]
    public void A_cycle_of_views_names_the_chain()
    {
        var (diagnostics, _) = Run($$"""
            {{Usings}}
            using MongoDB.Bson;
            namespace App;
            [ManagedView("a", "b")] public sealed class A : IViewDefinition<BsonDocument> { {{ViewBody}} }
            [ManagedView("b", "c")] public sealed class B : IViewDefinition<BsonDocument> { {{ViewBody}} }
            [ManagedView("c", "a")] public sealed class C : IViewDefinition<BsonDocument> { {{ViewBody}} }
            """);

        diagnostics.Select(d => d.GetMessage(System.Globalization.CultureInfo.InvariantCulture)).ShouldBe([
            "View 'a' is part of a cycle of views: a → b → c → a",
            "View 'b' is part of a cycle of views: b → c → a → b",
            "View 'c' is part of a cycle of views: c → a → b → c",
        ]);
    }

    [Fact]
    public async Task Checksum_ignores_whitespace_and_comments_but_not_code()
    {
        var original = await Checksum("""
            [Migration("20260101000001", "a")]
            public sealed class A : IMigration
            {
                public Task UpAsync(MigrationContext context, CancellationToken cancellationToken) => Task.CompletedTask;
                public Task DownAsync(MigrationContext context, CancellationToken cancellationToken) => Task.CompletedTask;
            }
            """);
        var reformatted = await Checksum("""
            // Explains the migration.
            [Migration("20260101000001", "a")]
            public sealed class A : IMigration {
                /* up */ public Task UpAsync(MigrationContext context,   CancellationToken cancellationToken)
                    => Task.CompletedTask;

                public Task DownAsync(MigrationContext context, CancellationToken cancellationToken) => Task.CompletedTask; // down
            }
            """);
        var changed = await Checksum("""
            [Migration("20260101000001", "a")]
            public sealed class A : IMigration
            {
                public Task UpAsync(MigrationContext context, CancellationToken cancellationToken) => Task.Delay(1);
                public Task DownAsync(MigrationContext context, CancellationToken cancellationToken) => Task.CompletedTask;
            }
            """);

        reformatted.ShouldBe(original);
        changed.ShouldNotBe(original);
    }

    /// <summary>
    /// The owner's decision: a checksum covers the <c>[Migration]</c> class, not code it calls elsewhere, so a change to a
    /// shared helper doesn't flag every migration that uses it (wiki/concepts/Safety.md, "What a checksum covers").
    /// </summary>
    [Fact]
    public async Task Checksum_covers_the_migration_class_and_not_code_it_calls()
    {
        const string migration = """
            [Migration("20260101000001", "a")]
            public sealed class A : IMigration
            {
                public Task UpAsync(MigrationContext context, CancellationToken cancellationToken) => Helper.RunAsync();
                public Task DownAsync(MigrationContext context, CancellationToken cancellationToken) => Task.CompletedTask;
            }

            """;

        var original = await Checksum(migration + "public static class Helper { public static Task RunAsync() => Task.CompletedTask; }");
        var helperChanged = await Checksum(migration + "public static class Helper { public static Task RunAsync() => Task.Delay(1); }");

        helperChanged.ShouldBe(original);
    }

    [Fact]
    public async Task Checksum_doesnt_change_with_line_endings_in_multi_line_strings()
    {
        const string lf = "[Migration(\"20260101000001\", \"a\")]\npublic sealed class A : IMigration\n{\n" +
            "    private const string Verbatim = @\"one\ntwo\";\n" +
            "    private const string Raw = \"\"\"\n        three\n        four\n        \"\"\";\n" +
            "    private static string Interpolated(int n) => $$\"\"\"\n        {{n}}\n        five\n        \"\"\";\n" +
            "    public Task UpAsync(MigrationContext context, CancellationToken cancellationToken) => Task.CompletedTask;\n" +
            "    public Task DownAsync(MigrationContext context, CancellationToken cancellationToken) => Task.CompletedTask;\n}\n";

        var original = await Checksum(lf);

        (await Checksum(lf.Replace("\n", "\r\n", StringComparison.Ordinal))).ShouldBe(original);
        (await Checksum(lf.Replace("one\ntwo", "one\n\ntwo", StringComparison.Ordinal))).ShouldNotBe(original);
    }

    private static async Task<string> Checksum(string declaration)
    {
        var (diagnostics, assembly) = Run(Usings + "namespace App;\n" + declaration);
        diagnostics.ShouldBeEmpty();
        return (await MigrationRegistry.ForAssembly(assembly!)!.LoadAsync(TestContext.Current.CancellationToken)).Migrations.Single().Checksum;
    }

    private static CSharpCompilation CreateCompilation(params SyntaxTree[] trees)
    {
        var references = ((string)AppContext.GetData("TRUSTED_PLATFORM_ASSEMBLIES")!)
            .Split(Path.PathSeparator)
            .Select(p => MetadataReference.CreateFromFile(p))
            .Append(MetadataReference.CreateFromFile(typeof(IMigration).Assembly.Location))
            .Append(MetadataReference.CreateFromFile(typeof(IMongoDatabase).Assembly.Location))
            .Append(MetadataReference.CreateFromFile(typeof(BsonDocument).Assembly.Location))
            .ToList();

        return CSharpCompilation.Create(
            "Generated_" + Guid.NewGuid().ToString("N"),
            trees,
            references,
            new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary, nullableContextOptions: NullableContextOptions.Enable));
    }

    private static ImmutableArray<Diagnostic> Analyze(string source)
    {
        var compilation = CreateCompilation(CSharpSyntaxTree.ParseText(source, new CSharpParseOptions(LanguageVersion.Latest)));
        return compilation
            .WithAnalyzers(ImmutableArray.Create<DiagnosticAnalyzer>(new MigrationSessionAnalyzer()))
            .GetAnalyzerDiagnosticsAsync()
            .GetAwaiter()
            .GetResult();
    }

    private static (IReadOnlyList<Diagnostic> GeneratorDiagnostics, Assembly? Assembly) Run(string source)
    {
        var compilation = CreateCompilation(CSharpSyntaxTree.ParseText(source, new CSharpParseOptions(LanguageVersion.Latest)));

        CSharpGeneratorDriver.Create(new MigrationGenerator())
            .RunGeneratorsAndUpdateCompilation(compilation, out var output, out var generatorDiagnostics);

        if (generatorDiagnostics.Length > 0)
        {
            return (generatorDiagnostics, null);
        }

        using var stream = new MemoryStream();
        var emit = output.Emit(stream);
        emit.Success.ShouldBeTrue(string.Join(Environment.NewLine, emit.Diagnostics));
        stream.Position = 0;
        var context = AssemblyLoadContext.Default;
        return ([], context.LoadFromStream(stream));
    }

    private sealed class Services(Dictionary<Type, object> services) : IServiceProvider
    {
        public object? GetService(Type serviceType) => services.GetValueOrDefault(serviceType);
    }
}
