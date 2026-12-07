using Kevsoft.MigrateMongo.Config;
using Kevsoft.MigrateMongo.Protocol;
using Kevsoft.MigrateMongo.Runner;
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
    public async Task A_source_that_cant_load_is_reported_with_its_message_only()
    {
        var config = new ResolvedConfig { MongoUrl = "mongodb://localhost", DatabaseName = "app" };
        var options = new MigrateMongoRunnerOptions
        {
            SourceResolver = new FixedResolver(new RunSource(new FailingSource(new MigrationSourceException("Can't load scripts.")), "Nothing here.")),
        };

        var result = await MigrateMongoRunner.ExecuteAsync("up", new CommandArguments(), config, null,
            options, null, new RecordingSink(), CancellationToken.None);

        result.ExitCode.ShouldBe(1);
        result.Message.ShouldBe("Can't load scripts.");
    }

    [Fact]
    public async Task A_compiled_source_that_fails_to_load_ends_in_a_failed_result()
    {
        var config = new ResolvedConfig { MongoUrl = "mongodb://localhost", DatabaseName = "app" };
        var options = new MigrateMongoRunnerOptions { Sources = { new FailingSource(new InvalidOperationException("The registry is broken.")) } };

        var result = await MigrateMongoRunner.ExecuteAsync("up", new CommandArguments(), config, null,
            options, null, new RecordingSink(), CancellationToken.None);

        (result.ExitCode, result.Message).ShouldBe((1, "InvalidOperationException: The registry is broken."));
    }

    [Fact]
    public async Task A_connection_string_in_an_unexpected_error_is_reported_without_its_password()
    {
        var config = new ResolvedConfig { MongoUrl = "mongodb://localhost", DatabaseName = "app" };
        var loading = new MigrateMongoRunnerOptions { Sources = { new FailingSource(new InvalidOperationException("No route to mongodb://deploy:s3cret@db.internal/app")) } };
        var resolving = new MigrateMongoRunnerOptions { SourceResolver = new ThrowingResolver(new InvalidOperationException("No route to mongodb://deploy:s3cret@db.internal/app")) };

        var whileLoading = await MigrateMongoRunner.ExecuteAsync("up", new CommandArguments(), config, null, loading, null, new RecordingSink(), CancellationToken.None);
        var whileResolving = await MigrateMongoRunner.ExecuteAsync("up", new CommandArguments(), config, null, resolving, null, new RecordingSink(), CancellationToken.None);

        whileLoading.Message.ShouldBe("InvalidOperationException: No route to mongodb://<redacted>@db.internal/app");
        whileResolving.Message.ShouldBe("InvalidOperationException: No route to mongodb://<redacted>@db.internal/app");
    }

    [Fact]
    public async Task An_empty_source_warns_with_its_message()
    {
        var config = new ResolvedConfig { MongoUrl = "mongodb://[", DatabaseName = "app" };
        var sink = new RecordingSink();
        var options = new MigrateMongoRunnerOptions { SourceResolver = new FixedResolver(new RunSource(new EmptySource(), "Nothing here.")) };

        await MigrateMongoRunner.ExecuteAsync("up", new CommandArguments(), config, null, options, null, sink, CancellationToken.None);

        sink.Events.ShouldContain(e => e.Type == EventTypes.Log && e.Level == "warning" && e.Message == "Nothing here.");
    }

    [Fact]
    public async Task A_config_the_resolver_refuses_fails_before_anything_loads()
    {
        var config = new ResolvedConfig { MongoUrl = "mongodb://localhost", DatabaseName = "app" };
        var sink = new RecordingSink();
        var options = new MigrateMongoRunnerOptions { SourceResolver = new RefusingResolver("Not for this runner.") };

        var result = await MigrateMongoRunner.ExecuteAsync("up", new CommandArguments(), config, null, options, null, sink, CancellationToken.None);

        (result.ExitCode, result.Message).ShouldBe((1, "Not for this runner."));
        sink.Events.ShouldBeEmpty();
    }

    private sealed class FixedResolver(RunSource source) : IRunSourceResolver
    {
        public RunSource Resolve(ResolvedConfig config) => source;
    }

    private sealed class ThrowingResolver(Exception exception) : IRunSourceResolver
    {
        public RunSource Resolve(ResolvedConfig config) => throw exception;
    }

    private sealed class RefusingResolver(string message) : IRunSourceResolver
    {
        public RunSource Resolve(ResolvedConfig config) => throw new ConfigException(message);
    }

    private sealed class EmptySource : IMigrationSource
    {
        public ValueTask<MigrationSourceContents> LoadAsync(CancellationToken cancellationToken) => new(MigrationSourceContents.Empty);
    }

    private sealed class FailingSource(Exception exception) : IMigrationSource
    {
        public ValueTask<MigrationSourceContents> LoadAsync(CancellationToken cancellationToken) => throw exception;
    }
}
