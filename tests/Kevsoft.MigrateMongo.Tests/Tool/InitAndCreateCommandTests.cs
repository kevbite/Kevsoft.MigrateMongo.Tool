using System.Text.Json;
using Kevsoft.MigrateMongo.Cli;
using Kevsoft.MigrateMongo.Protocol;
using Kevsoft.MigrateMongo.Tests.Engine;
using Kevsoft.MigrateMongo.Tool;
using Shouldly;

namespace Kevsoft.MigrateMongo.Tests.Tool;

/// <summary><c>init</c> and <c>create</c> for JavaScript, TypeScript and C# projects, in a temporary folder.</summary>
public sealed class InitAndCreateCommandTests : IDisposable
{
    private static readonly DateTime Now = new(2026, 12, 6, 10, 30, 0, DateTimeKind.Utc);

    private readonly string _root = Path.Combine(Path.GetTempPath(), "mm-tool-" + Guid.NewGuid().ToString("N"), "shop");
    private readonly StringWriter _output = new();
    private readonly StringWriter _error = new();

    public InitAndCreateCommandTests() => Directory.CreateDirectory(_root);

    public void Dispose()
    {
        _output.Dispose();
        _error.Dispose();
        try
        {
            Directory.Delete(Path.GetDirectoryName(_root)!, recursive: true);
        }
        catch (IOException)
        {
        }
    }

    [Fact]
    public async Task Init_js_sets_up_a_javascript_project()
    {
        (await Run(new CliInvocation { Command = "init", Js = true })).ShouldBe(ExitCodes.Success);

        Read("migrate-mongo.yaml").ShouldContain("scripts: .   # holds migrations/ and collections/");
        Read("migrate-mongo.yaml").ShouldContain("databaseName: shop");
        Directory.Exists(Path.Combine(_root, "migrations")).ShouldBeTrue();
        Directory.Exists(Path.Combine(_root, "collections")).ShouldBeTrue();
        File.Exists(Path.Combine(_root, "jsconfig.json")).ShouldBeTrue();
        File.Exists(Path.Combine(_root, "tsconfig.json")).ShouldBeFalse();
        Read("package.json").ShouldContain("\"@kevsoft/migrate-mongo\"");
        _output.ToString().ShouldContain("Created migrate-mongo.yaml");
    }

    [Fact]
    public async Task Init_ts_sets_up_a_typescript_project()
    {
        (await Run(new CliInvocation { Command = "init", Ts = true })).ShouldBe(ExitCodes.Success);

        File.Exists(Path.Combine(_root, "tsconfig.json")).ShouldBeTrue();
        File.Exists(Path.Combine(_root, "jsconfig.json")).ShouldBeFalse();
        Read("migrate-mongo.yaml").ShouldContain("scripts: .");
    }

    [Fact]
    public async Task Init_sets_up_a_csharp_project_for_the_sdks_target_framework()
    {
        (await Run(new CliInvocation { Command = "init" })).ShouldBe(ExitCodes.Success);

        Read("migrate-mongo.yaml").ShouldContain("project: Migrations");
        Read("Migrations/Migrations.csproj").ShouldContain("<TargetFramework>net12.0</TargetFramework>");
        File.Exists(Path.Combine(_root, "Migrations", "Program.cs")).ShouldBeTrue();
        File.Exists(Path.Combine(_root, "Migrations", ".editorconfig")).ShouldBeTrue();
        Directory.Exists(Path.Combine(_root, "Migrations", "Migrations")).ShouldBeTrue();
    }

    [Fact]
    public async Task Init_leaves_an_existing_config_alone()
    {
        await File.WriteAllTextAsync(Path.Combine(_root, "migrate-mongo.yaml"), "project: Elsewhere\n", TestContext.Current.CancellationToken);

        (await Run(new CliInvocation { Command = "init", Js = true })).ShouldBe(ExitCodes.Failure);

        _error.ToString().ShouldContain("migrate-mongo.yaml already exists.");
        Read("migrate-mongo.yaml").ShouldBe("project: Elsewhere\n");
    }

    [Fact]
    public async Task Create_names_a_javascript_migration_after_the_time()
    {
        await Run(new CliInvocation { Command = "init", Js = true });

        (await Run(new CliInvocation { Command = "create", Name = "AddEmailIndex" })).ShouldBe(ExitCodes.Success);

        Read("migrations/20261206103000-add-email-index.js").ShouldContain("export default defineMigration(");
        _output.ToString().ShouldContain($"Created {Path.Combine("migrations", "20261206103000-add-email-index.js")}");
    }

    [Fact]
    public async Task Create_makes_typescript_migrations_in_a_typescript_project()
    {
        await Run(new CliInvocation { Command = "init", Ts = true });

        await Run(new CliInvocation { Command = "create", Name = "AddEmailIndex" });

        File.Exists(Path.Combine(_root, "migrations", "20261206103000-add-email-index.ts")).ShouldBeTrue();
    }

    [Fact]
    public async Task Create_makes_a_csharp_migration_in_the_project()
    {
        await Run(new CliInvocation { Command = "init" });

        await Run(new CliInvocation { Command = "create", Name = "AddEmailIndex" });

        var migration = Read("Migrations/Migrations/M20261206103000_AddEmailIndex.cs");
        migration.ShouldContain("namespace Migrations.Migrations;");
        migration.ShouldContain("\"20261206103000\"");
    }

    [Fact]
    public async Task Create_steps_past_a_second_another_migration_has()
    {
        await Run(new CliInvocation { Command = "init", Js = true });
        await Run(new CliInvocation { Command = "create", Name = "First" });

        (await Run(new CliInvocation { Command = "create", Name = "Second", Json = true })).ShouldBe(ExitCodes.Success);

        File.Exists(Path.Combine(_root, "migrations", "20261206103001-second.js")).ShouldBeTrue();
        var result = JsonSerializer.Deserialize(_output.ToString().Trim().Split('\n')[^1], ProtocolJsonContext.Default.RunnerEvent)!.Result!;
        result.Applied.ShouldBe(["20261206103001"]);
    }

    private Task<int> Run(CliInvocation invocation) =>
        new ToolCommands(new ToolEnvironment
        {
            WorkingDirectory = _root,
            Time = new FixedTime(Now),
            Output = _output,
            Error = _error,
            TargetFramework = _ => Task.FromResult("net12.0"),
        }).RunAsync(invocation, TestContext.Current.CancellationToken);

    private string Read(string file) => File.ReadAllText(Path.Combine(_root, file));
}
