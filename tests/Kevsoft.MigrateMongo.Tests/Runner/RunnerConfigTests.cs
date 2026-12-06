using Kevsoft.MigrateMongo.Config;
using Kevsoft.MigrateMongo.Protocol;
using Kevsoft.MigrateMongo.Tests.Engine;
using Shouldly;

namespace Kevsoft.MigrateMongo.Tests.Runner;

public sealed class RunnerConfigTests
{
    [Theory]
    [InlineData("FAIL", "warn", "Config setting 'indexes.onRebuild' must be allow or fail.")]
    [InlineData("allow", "FAIL", "Config setting 'validators.onInvalidDocuments' must be warn or fail.")]
    public async Task Invalid_policy_returns_failure_before_connecting(string rebuild, string invalidDocuments, string message)
    {
        var config = new ResolvedConfig
        {
            MongoUrl = "mongodb://[",
            DatabaseName = "app",
            IndexesOnRebuild = rebuild,
            ValidatorsOnInvalidDocuments = invalidDocuments,
        };

        var result = await MigrateMongoRunner.ExecuteAsync("up", new CommandArguments(), config, null,
            new MigrateMongoRunnerOptions(), null, new RecordingSink(), CancellationToken.None);

        result.ExitCode.ShouldBe(1);
        result.Message.ShouldBe(message);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("Migrations")]
    public async Task A_csharp_runner_refuses_a_config_with_scripts(string? project)
    {
        var config = new ResolvedConfig { MongoUrl = "mongodb://localhost", DatabaseName = "app", Project = project, Scripts = "scripts" };

        var result = await MigrateMongoRunner.ExecuteAsync("up", new CommandArguments(), config, null,
            new MigrateMongoRunnerOptions(), null, new RecordingSink(), CancellationToken.None);

        result.ExitCode.ShouldBe(1);
        result.Message.ShouldBe(
            "The config sets 'scripts', which a C# runner can't run; run it with the migrate-mongo tool, or remove 'scripts' for a C# project.");
    }

    [Fact]
    public async Task A_scripts_loader_failure_is_reported_with_its_message_only()
    {
        var config = new ResolvedConfig { MongoUrl = "mongodb://localhost", DatabaseName = "app", Scripts = "scripts" };
        var options = new MigrateMongoRunnerOptions
        {
            ScriptsLoader = new ScriptsLoader
            {
                CreateSource = (folder, _) => throw new MigrationSourceException($"Can't load {folder}."),
                NothingFoundMessage = folder => $"Nothing in {folder}.",
            },
        };

        var result = await MigrateMongoRunner.ExecuteAsync("up", new CommandArguments(), config, null,
            options, null, new RecordingSink(), CancellationToken.None);

        result.ExitCode.ShouldBe(1);
        result.Message.ShouldBe("Can't load scripts.");
    }

    [Fact]
    public async Task An_empty_scripts_folder_warns_with_the_loaders_message()
    {
        var config = new ResolvedConfig { MongoUrl = "mongodb://[", DatabaseName = "app", Scripts = "scripts" };
        var sink = new RecordingSink();
        var options = new MigrateMongoRunnerOptions
        {
            ScriptsLoader = new ScriptsLoader
            {
                CreateSource = (_, _) => new EmptySource(),
                NothingFoundMessage = folder => $"Nothing in {folder}.",
            },
        };

        await MigrateMongoRunner.ExecuteAsync("up", new CommandArguments(), config, null, options, null, sink, CancellationToken.None);

        sink.Events.ShouldContain(e => e.Type == EventTypes.Log && e.Level == "warning" && e.Message == "Nothing in scripts.");
    }

    private sealed class EmptySource : IMigrationSource
    {
        public IReadOnlyCollection<MigrationDescriptor> GetMigrations() => [];
    }
}
