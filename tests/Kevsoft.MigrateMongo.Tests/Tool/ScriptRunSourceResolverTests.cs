using Kevsoft.MigrateMongo.Config;
using Kevsoft.MigrateMongo.Protocol;
using Kevsoft.MigrateMongo.Scripting;
using Kevsoft.MigrateMongo.Tests.Engine;
using Kevsoft.MigrateMongo.Tests.Scripting;
using Kevsoft.MigrateMongo.Tool;
using Shouldly;

namespace Kevsoft.MigrateMongo.Tests.Tool;

public sealed class ScriptRunSourceResolverTests : IDisposable
{
    private readonly ScriptFolder _folder = new();

    public void Dispose() => _folder.Dispose();

    [Fact]
    public void A_scripts_project_runs_its_scripts()
    {
        var source = new ScriptRunSourceResolver().Resolve(new ResolvedConfig { Scripts = _folder.Root });

        source.Source.ShouldBeOfType<ScriptMigrationSource>().Root.ShouldBe(_folder.Root);
        source.NothingFoundMessage.ShouldBe(
            $"No migrations or collection definitions were found in {_folder.Root}. Add scripts to its migrations/ and " +
            "collections/ folders, e.g. with 'migrate-mongo create <name>'.");
    }

    [Fact]
    public void A_csharp_project_is_refused()
    {
        Should.Throw<ConfigException>(() => new ScriptRunSourceResolver().Resolve(new ResolvedConfig { Project = "Migrations" }))
            .Message.ShouldStartWith("The config doesn't set 'scripts'.");
        Should.Throw<ConfigException>(() => new ScriptRunSourceResolver().Resolve(new ResolvedConfig { Project = "Migrations", Scripts = _folder.Root }))
            .Message.ShouldBe("Set either 'project' (C# migrations) or 'scripts' (JavaScript or TypeScript migrations), not both.");
    }

    [Fact]
    public async Task The_tool_runner_warns_about_an_empty_scripts_folder()
    {
        var config = new ResolvedConfig { MongoUrl = "mongodb://[", DatabaseName = "app", Scripts = _folder.Root };
        var sink = new RecordingSink();

        await MigrateMongoRunner.ExecuteAsync("up", new CommandArguments(), config, null,
            new MigrateMongoRunnerOptions { SourceResolver = new ScriptRunSourceResolver() }, null, sink, TestContext.Current.CancellationToken);

        sink.Events.ShouldContain(e => e.Type == EventTypes.Log && e.Level == "warning" && e.Message!.StartsWith("No migrations or collection definitions were found in "));
    }
}
